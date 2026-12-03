using FinanceCore.Core.Commands;
using FinanceCore.Core.Masters;
using Npgsql;

namespace FinanceCore.Data;

/// <summary>
/// ic-orders:cancel and ic-orders:close-line (11, 6.7, 4.4; permission ic.order, F-IMPL-148): a line or both orders of a pair ended in one transaction, on the paths of the :cancel and :close-line
/// commands of the single-company orders (nothing delivered or invoiced is cancelled), each side with its own expected version, in company order. A rejected side rejects the pair.
/// </summary>
public sealed partial class IcOrderCommands
{
    public Task<CommandResult<IcOrderResult>> CancelAsync(Guid tenantId, CommandContext ctx, CancelIcOrderRequest req, CancellationToken ct = default) =>
        EndAsync(tenantId, ctx, req.IcTransactionId, req.SalesExpectedVersion, req.PurchaseExpectedVersion, req.LineNo, req.ReasonCode, "CANCELLED", "ic-orders:cancel", IcOrderEndRules.Fingerprint(req), ct);

    public Task<CommandResult<IcOrderResult>> CloseLineAsync(Guid tenantId, CommandContext ctx, CloseIcOrderLineRequest req, CancellationToken ct = default) =>
        EndAsync(tenantId, ctx, req.IcTransactionId, req.SalesExpectedVersion, req.PurchaseExpectedVersion, req.LineNo, req.ReasonCode, "CLOSED", "ic-orders:close-line", IcOrderEndRules.Fingerprint(req), ct);

    private async Task<CommandResult<IcOrderResult>> EndAsync(
        Guid tenantId, CommandContext ctx, Guid icId, long salesVersion, long purchaseVersion, int? lineNo, string reason, string target, string command, byte[] fingerprint, CancellationToken ct)
    {
        if (!ctx.Permissions.Contains(IcOrderRules.Permission)) return RejectChange(Error("AUTH.PERMISSION_MISSING", "P0", "", ("permission", IcOrderRules.Permission)));
        var errors = new List<CommandError>();
        if (ctx.IdempotencyKey is { Length: > 90 }) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "idempotency_key", ("reason", "at most 90 characters (the sides add #1 and #2)")));
        if (icId == Guid.Empty) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "ic_transaction_id", ("reason", "required")));
        var sideCtx = new[] { ctx with { IdempotencyKey = IcOrderRules.SideKey(ctx.IdempotencyKey, 1) }, ctx with { IdempotencyKey = IcOrderRules.SideKey(ctx.IdempotencyKey, 2) } };
        errors.AddRange(OrderCommands.ValidateEnd(sideCtx[0], icId, salesVersion, lineNo, reason, target).Select(e => e with { Path = "sales_order" + e.Path }));
        errors.AddRange(OrderCommands.ValidateEnd(sideCtx[1], icId, purchaseVersion, lineNo, reason, target).Where(e => e.Path.StartsWith("/expected_version")).Select(e => e with { Path = "purchase_order" + e.Path }));
        if (errors.Count > 0) return CommandResult<IcOrderResult>.Rejected(errors);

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
                foreach (int side in new[] { 0, 1 }.OrderBy(i => i == 0 ? salesCompany : purchaseCompany))
                {
                    var (kind, label, id, version) = side == 0 ? (OrderKind.Sales, "sales_order", salesOrder, salesVersion) : (OrderKind.Purchase, "purchase_order", purchaseOrder, purchaseVersion);
                    var result = await _orders.EndLinesCoreAsync(tx, kind, tenantId, sideCtx[side], id, version, lineNo, reason, target, command, fingerprint, ct, owned: false);
                    if (result.Status != CommandStatus.Ok)
                        return CommandResult<IcOrderResult>.Rejected(result.Errors.Select(e => e with { Path = label + e.Path }).ToList()) with { Status = result.Status };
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
