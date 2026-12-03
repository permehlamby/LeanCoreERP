using FinanceCore.Core.Commands;
using FinanceCore.Core.Masters;
using FinanceCore.Core.Posting;
using Npgsql;

namespace FinanceCore.Data;

/// <summary>
/// ic-invoices:reverse (11, 6.7, ADR-016; permission ic.invoice): the AR invoice of the seller and the AP invoice of the buyer that one ic-invoices:create posted are reversed in one transaction of the
/// clearing role, on the paths of sales-invoices:reverse and purchase-invoices:reverse (mirror journals with the marker, the automatic clearing of the open items, the restored invoiced quantity of
/// both orders). The buyer's invoice is the one posted under the side key #2 of the key that posted the seller's (#1). The sides are reversed in company order with the side keys of the command.
/// A side that is not reversible (cleared receivable or payable, a credit note) rejects the pair.
/// </summary>
public sealed partial class IcInvoiceCommands
{
    private const string ReverseName = "ic-invoices:reverse";

    private static CommandResult<ReversedIcInvoice> RejectReverse(CommandError e) => CommandResult<ReversedIcInvoice>.Rejected([e]);

    public async Task<CommandResult<ReversedIcInvoice>> ReverseAsync(Guid tenantId, CommandContext ctx, ReverseIcInvoiceRequest req, CancellationToken ct = default)
    {
        if (!ctx.Permissions.Contains(IcInvoiceRules.Permission)) return RejectReverse(Error("AUTH.PERMISSION_MISSING", "P0", "", ("permission", IcInvoiceRules.Permission)));
        var errors = MasterSupport.ValidateContext(ctx);
        if (ctx.IdempotencyKey is { Length: > 90 }) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "idempotency_key", ("reason", "at most 90 characters (the sides add #1 and #2)")));
        if (req.IcTransactionId == Guid.Empty) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "ic_transaction_id", ("reason", "required")));
        if (req.SalesInvoiceId == Guid.Empty) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "sales_invoice_id", ("reason", "required")));
        if (errors.Count > 0) return CommandResult<ReversedIcInvoice>.Rejected(errors);
        if (string.IsNullOrWhiteSpace(req.ReasonCode)) return RejectReverse(Error("REVERSAL.REASON_REQUIRED", "P1", "/reason_code"));
        if (!ReversalRules.ExternalReasons.Contains(req.ReasonCode)) return RejectReverse(Error("REVERSAL.REASON_NOT_ALLOWED", "P1", "/reason_code", ("allowed_values", ReversalRules.ExternalReasons)));
        byte[] fingerprint = IcInvoiceReverseRules.Fingerprint(req);

        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Clearing, ct: ct);
                CommandSupport.EarlierCommand? earlier = await CommandSupport.FindEarlierAsync(tx, tenantId, ctx.IdempotencyKey, ct);
                if (earlier is not null)
                {
                    if (!earlier.Fingerprint.AsSpan().SequenceEqual(fingerprint)) return RejectReverse(Error("IDEMPOTENCY.KEY_REUSED_DIFFERENT_REQUEST", "P1", "idempotency_key"));
                    return CommandResult<ReversedIcInvoice>.Ok(await LoadReversedAsync(tx, tenantId, req, ctx.IdempotencyKey, ct), earlier.CommandLogId, replay: true);
                }
                return await ReverseCoreAsync(tx, tenantId, ctx, req, fingerprint, ct);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation && ex.TableName == "command_log" && attempt == 0) { }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable) { return CommandResult<ReversedIcInvoice>.Failed(new CommandError("SYSTEM.LOCK_TIMEOUT", "P7", "", null, true)); }
            catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure) { return CommandResult<ReversedIcInvoice>.Failed(new CommandError("SYSTEM.CONFLICT", "P7", "", null, true)); }
        }
    }

    /// <summary>The pair of companies and the buyer's invoice that belongs to the seller's: null when the sales invoice is not one that ic-invoices:create posted for the order pair.</summary>
    private static async Task<(Guid SalesCompany, Guid PurchaseCompany, Guid PurchaseInvoice)?> FindPairAsync(TenantTransaction tx, Guid tenantId, ReverseIcInvoiceRequest req, CancellationToken ct)
    {
        Guid salesCompany, purchaseCompany;
        await using (var cmd = tx.Command("select sales_company_id, purchase_company_id from core.ic_order_link where tenant_id = @t and ic_transaction_id = @i"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("i", req.IcTransactionId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return null;
            salesCompany = r.GetGuid(0); purchaseCompany = r.GetGuid(1);
        }
        string key;
        await using (var cmd = tx.Command("select idempotency_key from core.sales_invoice where tenant_id = @t and company_id = @c and sales_invoice_id = @i and ic_transaction_id = @ic and invoice_kind = 'INVOICE'"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", salesCompany); cmd.Parameters.AddWithValue("i", req.SalesInvoiceId); cmd.Parameters.AddWithValue("ic", req.IcTransactionId);
            if (await cmd.ExecuteScalarAsync(ct) is not string k || !k.EndsWith("#1", StringComparison.Ordinal)) return null;
            key = k[..^2];
        }
        await using (var cmd = tx.Command("select purchase_invoice_id from core.purchase_invoice where tenant_id = @t and company_id = @c and idempotency_key = @k and ic_transaction_id = @ic"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", purchaseCompany); cmd.Parameters.AddWithValue("k", IcInvoiceRules.SideKey(key, 2)); cmd.Parameters.AddWithValue("ic", req.IcTransactionId);
            return await cmd.ExecuteScalarAsync(ct) is Guid p ? (salesCompany, purchaseCompany, p) : null;
        }
    }

    private async Task<CommandResult<ReversedIcInvoice>> ReverseCoreAsync(TenantTransaction tx, Guid tenantId, CommandContext ctx, ReverseIcInvoiceRequest req, byte[] fingerprint, CancellationToken ct)
    {
        var pair = await FindPairAsync(tx, tenantId, req, ct);
        if (pair is null) return RejectReverse(Error("REVERSAL.NOT_FOUND", "P2", "sales_invoice_id"));
        var (salesCompany, purchaseCompany, purchaseInvoice) = pair.Value;

        ReversedSalesInvoice? sales = null; ReversedPurchaseInvoice? purchase = null;
        foreach (bool salesSide in new[] { true, false }.OrderBy(s => s ? salesCompany : purchaseCompany))
        {
            if (salesSide)
            {
                var result = await _sales.ReverseInternalAsync(tenantId, ctx with { IdempotencyKey = IcInvoiceRules.SideKey(ctx.IdempotencyKey, 1) }, new ReverseSalesInvoiceRequest(salesCompany, req.SalesInvoiceId, req.ReasonCode, req.PostingDate), tx, fingerprint, ct);
                if (result.Status != CommandStatus.Ok) return CommandResult<ReversedIcInvoice>.Rejected(result.Errors.Select(e => e with { Path = "sales_invoice" + e.Path }).ToList()) with { Status = result.Status };
                sales = result.Value!;
            }
            else
            {
                var result = await _purchase.ReverseInternalAsync(tenantId, ctx with { IdempotencyKey = IcInvoiceRules.SideKey(ctx.IdempotencyKey, 2) }, new ReversePurchaseInvoiceRequest(purchaseCompany, purchaseInvoice, req.ReasonCode, req.PostingDate),
                    PurchaseInvoiceCommands.InvoiceReversal, ct, tx, fingerprint);
                if (result.Status != CommandStatus.Ok) return CommandResult<ReversedIcInvoice>.Rejected(result.Errors.Select(e => e with { Path = "purchase_invoice" + e.Path }).ToList()) with { Status = result.Status };
                purchase = result.Value!;
            }
        }
        Guid logId = await CommandSupport.WriteLogAsync(tx, tenantId, null, ctx, ReverseName, fingerprint, "IC_INVOICE", req.IcTransactionId, ct);
        await tx.CommitAsync(ct);   // the deferred checks of both sides
        return CommandResult<ReversedIcInvoice>.Ok(new ReversedIcInvoice(req.IcTransactionId, sales!, purchase!), logId);
    }

    private static async Task<ReversedIcInvoice> LoadReversedAsync(TenantTransaction tx, Guid tenantId, ReverseIcInvoiceRequest req, string key, CancellationToken ct)
    {
        var (salesCompany, purchaseCompany, purchaseInvoice) = (await FindPairAsync(tx, tenantId, req, ct))!.Value;
        async Task<(Guid MirrorId, PostedDocument Doc)> MirrorAsync(string table, string idColumn, Guid company, string sideKey)
        {
            Guid id, journal;
            await using (var cmd = tx.Command($"select {idColumn}, journal_document_id from core.{table} where tenant_id = @t and company_id = @c and idempotency_key = @k"))
            {
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", company); cmd.Parameters.AddWithValue("k", sideKey);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                await r.ReadAsync(ct);
                id = r.GetGuid(0); journal = r.GetGuid(1);
            }
            return (id, (await LedgerReader.LoadDocumentAsync(tx, tenantId, journal, ct))!);
        }
        var (sid, sdoc) = await MirrorAsync("sales_invoice", "sales_invoice_id", salesCompany, IcInvoiceRules.SideKey(key, 1));
        var (pid, pdoc) = await MirrorAsync("purchase_invoice", "purchase_invoice_id", purchaseCompany, IcInvoiceRules.SideKey(key, 2));
        return new ReversedIcInvoice(req.IcTransactionId, new ReversedSalesInvoice(req.SalesInvoiceId, sid, sdoc.DocumentId, sdoc.DocumentNumber, sdoc.RowHash),
            new ReversedPurchaseInvoice(purchaseInvoice, pid, pdoc.DocumentId, pdoc.DocumentNumber, pdoc.RowHash, null));
    }
}
