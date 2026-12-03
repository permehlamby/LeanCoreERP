using FinanceCore.Core.Commands;
using FinanceCore.Core.Masters;
using FinanceCore.Core.Posting;
using Npgsql;

namespace FinanceCore.Data;

/// <summary>
/// ic-deliveries:post and ic-deliveries:reverse (11, 6.7, ADR-016; permission ic.deliver, F-IMPL-144): the sales delivery of the seller and the purchase receipt of the buyer over the two orders of an
/// ic-orders:create, posted in one transaction on the paths of sales-deliveries:post and purchase-receipts:post. The buyer's receipt is valued at the order price, the seller's stock leaves at its own cost;
/// the journals of both carry no intercompany marker (11, 6.7). Lot or serial is the same on both sides. The link row ic_delivery_link (migration 0079) joins the two documents; a reversal reverses both
/// with the same reason and is a link row of its own. The sides are posted in company order. The rules of the single-company commands apply to both sides.
/// </summary>
public sealed class IcDeliveryCommands(NpgsqlDataSource source)
{
    private readonly FulfilmentCommands _fulfilment = new(source);

    private static CommandResult<T> Reject<T>(CommandError e) => CommandResult<T>.Rejected([e]);

    private static CommandError Error(string code, string phase, string path, params (string Key, object? Value)[] p) => JournalDocumentPoster.Error(code, phase, path, p);

    private sealed record Link(Guid IcDeliveryId, Guid IcTransactionId, Guid SalesCompany, Guid Delivery, Guid PurchaseCompany, Guid Receipt, Guid? ReversalOf);

    public async Task<CommandResult<IcDeliveryResult>> PostAsync(Guid tenantId, CommandContext ctx, PostIcDeliveryRequest req, CancellationToken ct = default)
    {
        if (!ctx.Permissions.Contains(IcDeliveryRules.Permission)) return Reject<IcDeliveryResult>(Error("AUTH.PERMISSION_MISSING", "P0", "", ("permission", IcDeliveryRules.Permission)));
        var errors = MasterSupport.ValidateContext(ctx);
        void Invalid(string path, string reason) => errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", path, ("reason", reason)));
        if (ctx.IdempotencyKey is { Length: > 90 }) Invalid("idempotency_key", "at most 90 characters (the sides add #1 and #2)");
        if (req.IcTransactionId == Guid.Empty) Invalid("ic_transaction_id", "required");
        if (req.Lines is null or { Count: 0 }) errors.Add(Error("SCHEMA.REQUIRED_FIELD_MISSING", "P1", "lines"));
        for (int i = 0; i < (req.Lines?.Count ?? 0); i++)
        {
            IcDeliveryLineInput l = req.Lines![i];
            if (string.IsNullOrWhiteSpace(l.LineRef) || l.LineRef.Length > 100) Invalid($"lines[{i}]/line_ref", "required, at most 100 characters");
            else if (req.Lines.Take(i).Any(x => x.LineRef == l.LineRef)) errors.Add(Error("SCHEMA.DUPLICATE_LINE_REF", "P1", $"lines[{i}]/line_ref", ("line_ref", l.LineRef)));
            if (l.OrderLineNo < 1) Invalid($"lines[{i}]/order_line_no", "1 or more");
            if (l.Quantity <= 0m || Math.Round(l.Quantity, 6) != l.Quantity) Invalid($"lines[{i}]/quantity", "more than 0, at most 6 fraction digits");
            if (string.IsNullOrWhiteSpace(l.UnitCode)) Invalid($"lines[{i}]/unit_code", "required");
        }
        if (req.SourceDocumentRef?.Length > 100) Invalid("source_document_ref", "at most 100 characters");
        if (errors.Count > 0) return CommandResult<IcDeliveryResult>.Rejected(errors);
        byte[] fingerprint = IcDeliveryRules.Fingerprint(req);

        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Stock, ct: ct);
                CommandSupport.EarlierCommand? earlier = await CommandSupport.FindEarlierAsync(tx, tenantId, ctx.IdempotencyKey, ct);
                if (earlier is not null)
                {
                    if (!earlier.Fingerprint.AsSpan().SequenceEqual(fingerprint)) return Reject<IcDeliveryResult>(Error("IDEMPOTENCY.KEY_REUSED_DIFFERENT_REQUEST", "P1", "idempotency_key"));
                    return earlier.EntityId is null
                        ? CommandResult<IcDeliveryResult>.Failed(Error("SYSTEM.REPLAY_RESULT_MISSING", "P1", ""))
                        : CommandResult<IcDeliveryResult>.Ok(await LoadAsync(tx, tenantId, earlier.EntityId.Value, ct), earlier.CommandLogId, replay: true);
                }
                return await PostCoreAsync(tx, tenantId, ctx, req, fingerprint, ct);
            }
            catch (FulfilmentCommands.CoverRejection ex) { return Reject<IcDeliveryResult>(ex.Error); }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation && ex.TableName == "command_log" && attempt == 0) { }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable) { return CommandResult<IcDeliveryResult>.Failed(new CommandError("SYSTEM.LOCK_TIMEOUT", "P7", "", null, true)); }
            catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure) { return CommandResult<IcDeliveryResult>.Failed(new CommandError("SYSTEM.CONFLICT", "P7", "", null, true)); }
        }
    }

    private async Task<CommandResult<IcDeliveryResult>> PostCoreAsync(TenantTransaction tx, Guid tenantId, CommandContext ctx, PostIcDeliveryRequest req, byte[] fingerprint, CancellationToken ct)
    {
        Guid salesCompany, salesOrder, purchaseCompany, purchaseOrder;
        await using (var cmd = tx.Command("select sales_company_id, sales_order_id, purchase_company_id, purchase_order_id from core.ic_order_link where tenant_id = @t and ic_transaction_id = @i"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("i", req.IcTransactionId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return Reject<IcDeliveryResult>(Error("ORDER.IC_ORDER_PAIR_NOT_FOUND", "P2", "ic_transaction_id", ("ic_transaction_id", req.IcTransactionId)));
            salesCompany = r.GetGuid(0); salesOrder = r.GetGuid(1); purchaseCompany = r.GetGuid(2); purchaseOrder = r.GetGuid(3);
        }
        var salesLines = req.Lines.Select(l => (l.LineRef, salesOrder, l.OrderLineNo, l.Quantity, l.UnitCode, l.SellerWarehouseId, l.SellerLocationId, l.Tracking)).ToList();
        var purchaseLines = req.Lines.Select(l => (l.LineRef, purchaseOrder, l.OrderLineNo, l.Quantity, l.UnitCode, l.BuyerWarehouseId, l.BuyerLocationId, l.Tracking)).ToList();

        FulfilmentResult? delivery = null, receipt = null;
        foreach (bool salesSide in new[] { true, false }.OrderBy(s => s ? salesCompany : purchaseCompany))
        {
            int position = salesSide ? 1 : 2;
            var sideCtx = ctx with { IdempotencyKey = IcDeliveryRules.SideKey(ctx.IdempotencyKey, position) };
            var result = salesSide
                ? await _fulfilment.PostSideAsync(tx, true, tenantId, sideCtx, salesCompany, req.DeliveryDate, req.SellerWarehouseId, req.SourceDocumentRef, salesLines, fingerprint, ct)
                : await _fulfilment.PostSideAsync(tx, false, tenantId, sideCtx, purchaseCompany, req.DeliveryDate, req.BuyerWarehouseId, req.SourceDocumentRef, purchaseLines, fingerprint, ct);
            if (result.Status != CommandStatus.Ok)
                return CommandResult<IcDeliveryResult>.Rejected(result.Errors.Select(e => e with { Path = (salesSide ? "sales_delivery" : "purchase_receipt") + e.Path }).ToList()) with { Status = result.Status };
            if (salesSide) delivery = result.Value!; else receipt = result.Value!;
        }
        Guid icDeliveryId = Guid.NewGuid();
        await InsertLinkAsync(tx, tenantId, ctx, icDeliveryId, req.IcTransactionId, salesCompany, delivery!.DocumentId, purchaseCompany, receipt!.DocumentId, null, ct);
        Guid logId = await CommandSupport.WriteLogAsync(tx, tenantId, null, ctx, "ic-deliveries:post", fingerprint, "IC_DELIVERY", icDeliveryId, ct);
        await tx.CommitAsync(ct);   // the deferred checks of both sides
        return CommandResult<IcDeliveryResult>.Ok(new IcDeliveryResult(icDeliveryId, req.IcTransactionId, delivery, receipt), logId);
    }

    public async Task<CommandResult<ReversedIcDelivery>> ReverseAsync(Guid tenantId, CommandContext ctx, ReverseIcDeliveryRequest req, CancellationToken ct = default)
    {
        if (!ctx.Permissions.Contains(IcDeliveryRules.Permission)) return Reject<ReversedIcDelivery>(Error("AUTH.PERMISSION_MISSING", "P0", "", ("permission", IcDeliveryRules.Permission)));
        var errors = MasterSupport.ValidateContext(ctx);
        if (ctx.IdempotencyKey is { Length: > 90 }) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "idempotency_key", ("reason", "at most 90 characters (the sides add #1 and #2)")));
        if (req.IcDeliveryId == Guid.Empty) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "ic_delivery_id", ("reason", "required")));
        if (errors.Count > 0) return CommandResult<ReversedIcDelivery>.Rejected(errors);
        if (string.IsNullOrWhiteSpace(req.ReasonCode)) return Reject<ReversedIcDelivery>(Error("REVERSAL.REASON_REQUIRED", "P1", "/reason_code"));
        if (!ReversalRules.ExternalReasons.Contains(req.ReasonCode)) return Reject<ReversedIcDelivery>(Error("REVERSAL.REASON_NOT_ALLOWED", "P1", "/reason_code", ("allowed_values", ReversalRules.ExternalReasons)));
        byte[] fingerprint = IcDeliveryRules.Fingerprint(req);

        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Stock, ct: ct);
                CommandSupport.EarlierCommand? earlier = await CommandSupport.FindEarlierAsync(tx, tenantId, ctx.IdempotencyKey, ct);
                if (earlier is not null)
                {
                    if (!earlier.Fingerprint.AsSpan().SequenceEqual(fingerprint)) return Reject<ReversedIcDelivery>(Error("IDEMPOTENCY.KEY_REUSED_DIFFERENT_REQUEST", "P1", "idempotency_key"));
                    if (earlier.EntityId is null) return CommandResult<ReversedIcDelivery>.Failed(Error("SYSTEM.REPLAY_RESULT_MISSING", "P1", ""));
                    var back = await LoadAsync(tx, tenantId, earlier.EntityId.Value, ct);
                    return CommandResult<ReversedIcDelivery>.Ok(new ReversedIcDelivery(back.IcDeliveryId, req.IcDeliveryId, back.IcTransactionId, back.Delivery, back.Receipt), earlier.CommandLogId, replay: true);
                }
                return await ReverseCoreAsync(tx, tenantId, ctx, req, fingerprint, ct);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation && ex.TableName == "command_log" && attempt == 0) { }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable) { return CommandResult<ReversedIcDelivery>.Failed(new CommandError("SYSTEM.LOCK_TIMEOUT", "P7", "", null, true)); }
            catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure) { return CommandResult<ReversedIcDelivery>.Failed(new CommandError("SYSTEM.CONFLICT", "P7", "", null, true)); }
        }
    }

    private async Task<CommandResult<ReversedIcDelivery>> ReverseCoreAsync(TenantTransaction tx, Guid tenantId, CommandContext ctx, ReverseIcDeliveryRequest req, byte[] fingerprint, CancellationToken ct)
    {
        Link? original = await ReadLinkAsync(tx, tenantId, req.IcDeliveryId, ct);
        if (original is null) return Reject<ReversedIcDelivery>(Error("REVERSAL.NOT_FOUND", "P2", "ic_delivery_id"));
        if (original.ReversalOf is not null) return Reject<ReversedIcDelivery>(Error("REVERSAL.TYPE_NOT_REVERSIBLE", "P2", "ic_delivery_id", ("reason", "a reversal document is not reversed")));
        await using (var cmd = tx.Command("select 1 from core.ic_delivery_link where tenant_id = @t and reversal_of_ic_delivery_id = @i"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("i", req.IcDeliveryId);
            if (await cmd.ExecuteScalarAsync(ct) is not null) return Reject<ReversedIcDelivery>(Error("REVERSAL.ALREADY_REVERSED", "P2", "ic_delivery_id"));
        }
        FulfilmentResult? delivery = null, receipt = null;
        foreach (bool salesSide in new[] { true, false }.OrderBy(s => s ? original.SalesCompany : original.PurchaseCompany))
        {
            var sideCtx = ctx with { IdempotencyKey = IcDeliveryRules.SideKey(ctx.IdempotencyKey, salesSide ? 1 : 2) };
            var sideReq = salesSide
                ? new ReverseFulfilmentRequest(original.SalesCompany, original.Delivery, req.ReasonCode, req.PostingDate)
                : new ReverseFulfilmentRequest(original.PurchaseCompany, original.Receipt, req.ReasonCode, req.PostingDate);
            var result = await _fulfilment.ReverseSideAsync(tx, salesSide, tenantId, sideCtx, sideReq, fingerprint, ct);
            if (result.Status != CommandStatus.Ok)
                return CommandResult<ReversedIcDelivery>.Rejected(result.Errors.Select(e => e with { Path = (salesSide ? "sales_delivery" : "purchase_receipt") + e.Path }).ToList()) with { Status = result.Status };
            if (salesSide) delivery = result.Value!; else receipt = result.Value!;
        }
        Guid icDeliveryId = Guid.NewGuid();
        await InsertLinkAsync(tx, tenantId, ctx, icDeliveryId, original.IcTransactionId, original.SalesCompany, delivery!.DocumentId, original.PurchaseCompany, receipt!.DocumentId, original.IcDeliveryId, ct);
        Guid logId = await CommandSupport.WriteLogAsync(tx, tenantId, null, ctx, "ic-deliveries:reverse", fingerprint, "IC_DELIVERY", icDeliveryId, ct);
        await tx.CommitAsync(ct);
        return CommandResult<ReversedIcDelivery>.Ok(new ReversedIcDelivery(icDeliveryId, original.IcDeliveryId, original.IcTransactionId, delivery, receipt), logId);
    }

    private static async Task InsertLinkAsync(TenantTransaction tx, Guid tenantId, CommandContext ctx, Guid id, Guid icId, Guid salesCompany, Guid delivery, Guid purchaseCompany, Guid receipt, Guid? reversalOf, CancellationToken ct)
    {
        await using var cmd = tx.Command(
            "insert into core.ic_delivery_link (tenant_id, ic_delivery_id, ic_transaction_id, sales_company_id, delivery_id, purchase_company_id, receipt_id, reversal_of_ic_delivery_id, created_by, correlation_id, idempotency_key) " +
            "values (@t, @id, @ic, @sc, @d, @pc, @r, @rev, @by, @corr, @k)");
        cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("id", id); cmd.Parameters.AddWithValue("ic", icId); cmd.Parameters.AddWithValue("sc", salesCompany); cmd.Parameters.AddWithValue("d", delivery);
        cmd.Parameters.AddWithValue("pc", purchaseCompany); cmd.Parameters.AddWithValue("r", receipt);
        cmd.Parameters.Add(new NpgsqlParameter("rev", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)reversalOf ?? DBNull.Value });
        cmd.Parameters.AddWithValue("by", ctx.Actor); cmd.Parameters.AddWithValue("corr", ctx.CorrelationId); cmd.Parameters.AddWithValue("k", ctx.IdempotencyKey);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<Link?> ReadLinkAsync(TenantTransaction tx, Guid tenantId, Guid icDeliveryId, CancellationToken ct)
    {
        await using var cmd = tx.Command("select ic_delivery_id, ic_transaction_id, sales_company_id, delivery_id, purchase_company_id, receipt_id, reversal_of_ic_delivery_id from core.ic_delivery_link where tenant_id = @t and ic_delivery_id = @i");
        cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("i", icDeliveryId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new Link(r.GetGuid(0), r.GetGuid(1), r.GetGuid(2), r.GetGuid(3), r.GetGuid(4), r.GetGuid(5), r.IsDBNull(6) ? null : r.GetGuid(6)) : null;
    }

    private static async Task<IcDeliveryResult> LoadAsync(TenantTransaction tx, Guid tenantId, Guid icDeliveryId, CancellationToken ct)
    {
        Link link = (await ReadLinkAsync(tx, tenantId, icDeliveryId, ct))!;
        return new IcDeliveryResult(link.IcDeliveryId, link.IcTransactionId,
            await FulfilmentCommands.LoadSideAsync(tx, true, tenantId, link.SalesCompany, link.Delivery, ct), await FulfilmentCommands.LoadSideAsync(tx, false, tenantId, link.PurchaseCompany, link.Receipt, ct));
    }
}
