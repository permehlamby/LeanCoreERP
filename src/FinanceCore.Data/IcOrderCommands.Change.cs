using FinanceCore.Core.Commands;
using FinanceCore.Core.Masters;
using Npgsql;

namespace FinanceCore.Data;

/// <summary>
/// ic-orders:change (11, 6.7, ADR-016; permission ic.order, F-IMPL-147): one change of both orders of a pair in one transaction. The orders are changed on the path of sales-orders:change and
/// purchase-orders:change (the rules of 4.4: progress, invoiced lines, tolerances), each with its own expected version, in company order. A line change is applied to both lines so that the pair stays
/// equal; the warehouse of each side is its own field. A rejected side rejects the pair. The single-company change commands reject an order of a pair (ORDER.IC_PAIR_CHANGE_REQUIRED).
/// </summary>
public sealed partial class IcOrderCommands
{
    private const string ChangeName = "ic-orders:change";

    private static CommandResult<IcOrderResult> RejectChange(CommandError e) => CommandResult<IcOrderResult>.Rejected([e]);

    /// <summary>The line fields of one side: warehouse_id is the seller's, buyer_warehouse_id the buyer's (the purchase line's warehouse_id), the rest is common.</summary>
    private static IReadOnlyDictionary<string, object?> SideFields(IReadOnlyDictionary<string, object?> fields, bool sales)
    {
        var side = new Dictionary<string, object?>();
        foreach (var (name, value) in fields)
        {
            if (name == IcOrderRules.BuyerWarehouseField) { if (!sales) side["warehouse_id"] = value; }
            else if (name == "warehouse_id") { if (sales) side[name] = value; }
            else side[name] = value;
        }
        return side;
    }

    public async Task<CommandResult<IcOrderResult>> ChangeAsync(Guid tenantId, CommandContext ctx, ChangeIcOrderRequest req, CancellationToken ct = default)
    {
        if (!ctx.Permissions.Contains(IcOrderRules.Permission)) return RejectChange(Error("AUTH.PERMISSION_MISSING", "P0", "", ("permission", IcOrderRules.Permission)));
        var errors = MasterSupport.ValidateContext(ctx);
        if (ctx.IdempotencyKey is { Length: > 90 }) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "idempotency_key", ("reason", "at most 90 characters (the sides add #1 and #2)")));
        if (req.IcTransactionId == Guid.Empty) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "ic_transaction_id", ("reason", "required")));
        if (req.SalesExpectedVersion < 1) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "sales_expected_version", ("reason", "required")));
        if (req.PurchaseExpectedVersion < 1) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "purchase_expected_version", ("reason", "required")));
        foreach (string name in req.Fields?.Keys ?? [])
            if (name is not ("header_text" or IcOrderRules.DeliveryDateField)) errors.Add(Error("SCHEMA.UNKNOWN_FIELD", "P1", "fields/" + name));
        if (errors.Count > 0) return CommandResult<IcOrderResult>.Rejected(errors);

        // the two changes in the shape of 6.1, checked against the registries of both kinds
        ChangeOrderRequest SideRequest(bool sales) => new(Guid.Empty, sales ? req.SalesExpectedVersion : req.PurchaseExpectedVersion, IcOrderRules.SideHeader(req.Fields, sales),
            req.Lines?.Select(l => new LineChange(l.LineNo, SideFields(l.Fields, sales))).ToList());
        var sideCtx = new[] { ctx with { IdempotencyKey = IcOrderRules.SideKey(ctx.IdempotencyKey, 1) }, ctx with { IdempotencyKey = IcOrderRules.SideKey(ctx.IdempotencyKey, 2) } };
        var salesShape = OrderCommands.ValidateChange(OrderKind.Sales, sideCtx[0], SideRequest(true) with { Id = req.IcTransactionId });
        var purchaseShape = OrderCommands.ValidateChange(OrderKind.Purchase, sideCtx[1], SideRequest(false) with { Id = req.IcTransactionId });
        errors.AddRange(salesShape.Errors.Select(e => e with { Path = "sales_order" + e.Path }));
        errors.AddRange(purchaseShape.Errors.Select(e => e with { Path = "purchase_order" + e.Path }));
        if (errors.Count > 0) return CommandResult<IcOrderResult>.Rejected(errors);
        byte[] fingerprint = IcOrderChangeRules.Fingerprint(req);

        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Order, ct: ct);
                CommandSupport.EarlierCommand? earlier = await CommandSupport.FindEarlierAsync(tx, tenantId, ctx.IdempotencyKey, ct);
                if (earlier is not null)
                {
                    if (!earlier.Fingerprint.AsSpan().SequenceEqual(fingerprint)) return RejectChange(Error("IDEMPOTENCY.KEY_REUSED_DIFFERENT_REQUEST", "P1", "idempotency_key"));
                    return CommandResult<IcOrderResult>.Ok(await LoadAsync(tx, tenantId, req.IcTransactionId, ct), earlier.CommandLogId, replay: true);
                }

                Guid salesCompany, salesOrder, purchaseCompany, purchaseOrder;
                await using (var cmd = tx.Command("select sales_company_id, sales_order_id, purchase_company_id, purchase_order_id from core.ic_order_link where tenant_id = @t and ic_transaction_id = @i"))
                {
                    cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("i", req.IcTransactionId);
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    if (!await r.ReadAsync(ct)) return RejectChange(Error("ORDER.IC_ORDER_PAIR_NOT_FOUND", "P2", "ic_transaction_id", ("ic_transaction_id", req.IcTransactionId)));
                    salesCompany = r.GetGuid(0); salesOrder = r.GetGuid(1); purchaseCompany = r.GetGuid(2); purchaseOrder = r.GetGuid(3);
                }
                // company order: the order rows are locked in the same order by every IC command
                foreach (int side in new[] { 0, 1 }.OrderBy(i => i == 0 ? salesCompany : purchaseCompany))
                {
                    var (kind, shape, label, id) = side == 0 ? (OrderKind.Sales, salesShape, "sales_order", salesOrder) : (OrderKind.Purchase, purchaseShape, "purchase_order", purchaseOrder);
                    var sideReq = SideRequest(side == 0) with { Id = id };
                    var result = await _orders.ChangeCoreAsync(tx, kind, tenantId, sideCtx[side], sideReq, shape.Header, shape.Lines, OrderRules.Fingerprint(kind.Resource + ":change", sideReq), ct, owned: false);
                    if (result.Status != CommandStatus.Ok)
                        return CommandResult<IcOrderResult>.Rejected(result.Errors.Select(e => e with { Path = label + e.Path }).ToList()) with { Status = result.Status };
                }
                Guid logId = await CommandSupport.WriteLogAsync(tx, tenantId, null, ctx, ChangeName, fingerprint, "IC_ORDER", req.IcTransactionId, ct);
                IcOrderResult back = await LoadAsync(tx, tenantId, req.IcTransactionId, ct);
                await tx.CommitAsync(ct);
                return CommandResult<IcOrderResult>.Ok(back, logId);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation && ex.TableName == "command_log" && attempt == 0) { }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable) { return CommandResult<IcOrderResult>.Failed(new CommandError("SYSTEM.LOCK_TIMEOUT", "P7", "", null, true)); }
            catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure) { return CommandResult<IcOrderResult>.Failed(new CommandError("SYSTEM.CONFLICT", "P7", "", null, true)); }
        }
    }
}
