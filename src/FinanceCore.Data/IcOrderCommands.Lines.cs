using FinanceCore.Core.Commands;
using FinanceCore.Core.Masters;
using Npgsql;

namespace FinanceCore.Data;

/// <summary>
/// ic-orders:add-line and ic-orders:change-line-dates (11, 6.7, ADR-016; permission ic.order, F-IMPL-152): a line added to both orders of a pair, or the dates of lines changed in both, in one transaction on the
/// paths of sales-orders:add-line / purchase-orders:add-line and :change-line-dates (the rules of 4.4), each side with its own expected version, in company order. A new line gets the same line number on both
/// sides (the pair has equal lines). A rejected side rejects the pair.
/// </summary>
public sealed partial class IcOrderCommands
{
    public async Task<CommandResult<IcOrderResult>> AddLineAsync(Guid tenantId, CommandContext ctx, AddIcOrderLineRequest req, CancellationToken ct = default)
    {
        if (!ctx.Permissions.Contains(IcOrderRules.Permission)) return RejectChange(Error("AUTH.PERMISSION_MISSING", "P0", "", ("permission", IcOrderRules.Permission)));
        var errors = new List<CommandError>();
        if (ctx.IdempotencyKey is { Length: > 90 }) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "idempotency_key", ("reason", "at most 90 characters (the sides add #1 and #2)")));
        if (req.IcTransactionId == Guid.Empty) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "ic_transaction_id", ("reason", "required")));
        if (req.Line is null) { errors.Add(Error("SCHEMA.REQUIRED_FIELD_MISSING", "P1", "line")); return CommandResult<IcOrderResult>.Rejected(errors); }
        var sideCtx = new[] { ctx with { IdempotencyKey = IcOrderRules.SideKey(ctx.IdempotencyKey, 1) }, ctx with { IdempotencyKey = IcOrderRules.SideKey(ctx.IdempotencyKey, 2) } };
        var salesReq = new AddOrderLineRequest(req.IcTransactionId, req.SalesExpectedVersion, IcOrderRules.SalesLine(req.Line));
        var purchaseReq = new AddOrderLineRequest(req.IcTransactionId, req.PurchaseExpectedVersion, IcOrderRules.PurchaseLine(req.Line));
        var sales = OrderCommands.ValidateAddLine(OrderKind.Sales, sideCtx[0], salesReq);
        var purchase = OrderCommands.ValidateAddLine(OrderKind.Purchase, sideCtx[1], purchaseReq);
        errors.AddRange(sales.Errors.Select(e => e with { Path = "sales_order" + e.Path }));
        errors.AddRange(purchase.Errors.Where(e => !sales.Errors.Any(s => s.Code == e.Code && s.Path == e.Path) || e.Path.StartsWith("/expected_version")).Select(e => e with { Path = "purchase_order" + e.Path }));
        if (errors.Count > 0) return CommandResult<IcOrderResult>.Rejected(errors);

        return await PairAsync(tenantId, ctx, req.IcTransactionId, IcOrderLineRules.Fingerprint(req), "ic-orders:add-line", (tx, side, id, sideContext) =>
            side == 0
                ? _orders.AddLineCoreAsync(tx, OrderKind.Sales, tenantId, sideContext, salesReq with { Id = id }, sales.Patches, OrderRules.Fingerprint("sales-orders:add-line", salesReq with { Id = id }), ct, owned: false)
                : _orders.AddLineCoreAsync(tx, OrderKind.Purchase, tenantId, sideContext, purchaseReq with { Id = id }, purchase.Patches, OrderRules.Fingerprint("purchase-orders:add-line", purchaseReq with { Id = id }), ct, owned: false), sideCtx, ct);
    }

    public async Task<CommandResult<IcOrderResult>> ChangeLineDatesAsync(Guid tenantId, CommandContext ctx, ChangeIcOrderLineDatesRequest req, CancellationToken ct = default)
    {
        if (!ctx.Permissions.Contains(IcOrderRules.Permission)) return RejectChange(Error("AUTH.PERMISSION_MISSING", "P0", "", ("permission", IcOrderRules.Permission)));
        var errors = new List<CommandError>();
        if (ctx.IdempotencyKey is { Length: > 90 }) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "idempotency_key", ("reason", "at most 90 characters (the sides add #1 and #2)")));
        if (req.IcTransactionId == Guid.Empty) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "ic_transaction_id", ("reason", "required")));
        var sideCtx = new[] { ctx with { IdempotencyKey = IcOrderRules.SideKey(ctx.IdempotencyKey, 1) }, ctx with { IdempotencyKey = IcOrderRules.SideKey(ctx.IdempotencyKey, 2) } };
        var salesReq = new ChangeLineDatesRequest(req.IcTransactionId, req.SalesExpectedVersion, req.Lines);
        var purchaseReq = new ChangeLineDatesRequest(req.IcTransactionId, req.PurchaseExpectedVersion, req.Lines);
        var sales = OrderCommands.ValidateLineDates(OrderKind.Sales, sideCtx[0], salesReq);
        var purchase = OrderCommands.ValidateLineDates(OrderKind.Purchase, sideCtx[1], purchaseReq);
        if (sales.Promise is not null) return RejectChange(sales.Promise);
        errors.AddRange(sales.Errors.Select(e => e with { Path = "sales_order" + e.Path }));
        errors.AddRange(purchase.Errors.Where(e => e.Path.StartsWith("/expected_version")).Select(e => e with { Path = "purchase_order" + e.Path }));
        if (errors.Count > 0) return CommandResult<IcOrderResult>.Rejected(errors);

        return await PairAsync(tenantId, ctx, req.IcTransactionId, IcOrderLineRules.Fingerprint(req), "ic-orders:change-line-dates", (tx, side, id, sideContext) =>
            side == 0
                ? _orders.ChangeLineDatesCoreAsync(tx, OrderKind.Sales, tenantId, sideContext, salesReq with { Id = id }, sales.Work, OrderRules.Fingerprint("sales-orders:change-line-dates", salesReq with { Id = id }), ct, owned: false)
                : _orders.ChangeLineDatesCoreAsync(tx, OrderKind.Purchase, tenantId, sideContext, purchaseReq with { Id = id }, purchase.Work, OrderRules.Fingerprint("purchase-orders:change-line-dates", purchaseReq with { Id = id }), ct, owned: false), sideCtx, ct);
    }

    /// <summary>One transaction over both orders of a pair in company order: replay by the key of the command, the sides, the log row of the pair, one commit.</summary>
    private async Task<CommandResult<IcOrderResult>> PairAsync(
        Guid tenantId, CommandContext ctx, Guid icId, byte[] fingerprint, string command, Func<TenantTransaction, int, Guid, CommandContext, Task<CommandResult<OrderResult>>> side, CommandContext[] sideCtx, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Order, ct: ct);
                CommandSupport.EarlierCommand? earlier = await CommandSupport.FindEarlierAsync(tx, tenantId, ctx.IdempotencyKey, ct);
                if (earlier is not null)
                {
                    if (!earlier.Fingerprint.AsSpan().SequenceEqual(fingerprint)) return RejectChange(Error("IDEMPOTENCY.KEY_REUSED_DIFFERENT_REQUEST", "P1", "idempotency_key"));
                    return CommandResult<IcOrderResult>.Ok(await LoadAsync(tx, tenantId, icId, ct), earlier.CommandLogId, replay: true);
                }
                Guid salesCompany, salesOrder, purchaseCompany, purchaseOrder;
                await using (var cmd = tx.Command("select sales_company_id, sales_order_id, purchase_company_id, purchase_order_id from core.ic_order_link where tenant_id = @t and ic_transaction_id = @i"))
                {
                    cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("i", icId);
                    await using var r = await cmd.ExecuteReaderAsync(ct);
                    if (!await r.ReadAsync(ct)) return RejectChange(Error("ORDER.IC_ORDER_PAIR_NOT_FOUND", "P2", "ic_transaction_id", ("ic_transaction_id", icId)));
                    salesCompany = r.GetGuid(0); salesOrder = r.GetGuid(1); purchaseCompany = r.GetGuid(2); purchaseOrder = r.GetGuid(3);
                }
                foreach (int s in new[] { 0, 1 }.OrderBy(i => i == 0 ? salesCompany : purchaseCompany))
                {
                    var result = await side(tx, s, s == 0 ? salesOrder : purchaseOrder, sideCtx[s]);
                    if (result.Status != CommandStatus.Ok)
                        return CommandResult<IcOrderResult>.Rejected(result.Errors.Select(e => e with { Path = (s == 0 ? "sales_order" : "purchase_order") + e.Path }).ToList()) with { Status = result.Status };
                }
                Guid logId = await CommandSupport.WriteLogAsync(tx, tenantId, null, ctx, command, fingerprint, "IC_ORDER", icId, ct);
                IcOrderResult back = await LoadAsync(tx, tenantId, icId, ct);
                await tx.CommitAsync(ct);
                return CommandResult<IcOrderResult>.Ok(back, logId);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation && ex.TableName == "command_log" && attempt == 0) { }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable) { return CommandResult<IcOrderResult>.Failed(new CommandError("SYSTEM.LOCK_TIMEOUT", "P7", "", null, true)); }
            catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure) { return CommandResult<IcOrderResult>.Failed(new CommandError("SYSTEM.CONFLICT", "P7", "", null, true)); }
        }
    }
}
