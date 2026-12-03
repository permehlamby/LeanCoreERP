using FinanceCore.Core.Commands;
using FinanceCore.Core.Masters;
using FinanceCore.Core.Reads;
using Npgsql;
using NpgsqlTypes;

namespace FinanceCore.Data;

/// <summary>
/// invoice-issue-records:list (09, 4.2, 12, 11, permission read.ledger, F-IMPL-141): the evidence of which file went out and when, oldest first by (issued_at, issue_id). Filters: company, kind, the link record,
/// the journal document, the channel, a range of issued_at and the SHA-256 of the file. One repeatable-read transaction of the read role, an offset cursor signed and bound to the resource.
/// </summary>
public sealed class InvoiceIssueReads(NpgsqlDataSource source)
{
    private static CommandError Error(string code, string phase, string path, params (string Key, object? Value)[] p) => JournalDocumentPoster.Error(code, phase, path, p);

    private static CommandResult<InvoiceIssueRecordList> Reject(CommandError e) => CommandResult<InvoiceIssueRecordList>.Rejected([e]);

    public async Task<CommandResult<InvoiceIssueRecordList>> ListAsync(Guid tenantId, CommandContext ctx, ListInvoiceIssueRecordsRequest req, CancellationToken ct = default)
    {
        if (!ctx.Permissions.Contains(LedgerReads.Permission)) return Reject(Error("AUTH.PERMISSION_MISSING", "P0", "", ("permission", LedgerReads.Permission)));
        int limit = req.Limit ?? ReadRules.DefaultLimit;
        if (limit is < 1 or > ReadRules.MaxLimit) return Reject(Error("READ.LIMIT_EXCEEDED", "P1", "limit", ("max", ReadRules.MaxLimit)));
        if (!ReadRules.TryDecodeCursor(req.Cursor, "iss", out long after)) return Reject(Error("READ.CURSOR_INVALID", "P1", "cursor"));
        if (req.InvoiceKind is not null && !InvoiceIssueRules.Kinds.Contains(req.InvoiceKind)) return Reject(Error("READ.INVALID_FILTER", "P1", "invoice_kind", ("field", "invoice_kind"), ("allowed", InvoiceIssueRules.Kinds)));
        if (req.DeliveryChannel is not null && !InvoiceIssueRules.Channels.Contains(req.DeliveryChannel)) return Reject(Error("READ.INVALID_FILTER", "P1", "delivery_channel", ("field", "delivery_channel"), ("allowed", InvoiceIssueRules.Channels)));
        byte[]? sha = null;
        if (req.DocumentSha256 is not null && (sha = InvoiceIssueRules.ParseSha256(req.DocumentSha256)) is null) return Reject(Error("READ.INVALID_FILTER", "P1", "document_sha256", ("field", "document_sha256")));
        if (req.IssuedFrom is { } f && req.IssuedTo is { } to && f > to) return Reject(Error("READ.INVALID_FILTER", "P1", "issued_to", ("field", "issued_to")));

        await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Read, ct: ct, snapshot: true);
        var items = new List<InvoiceIssueRecordRead>();
        await using (var cmd = tx.Command(
            "select issue_id, company_id, invoice_kind, invoice_id, document_id, format, document_reference, encode(document_sha256, 'hex'), issued_at, delivery_channel, recorded_by, source_system " +
            "from core.invoice_issue_record where tenant_id = @t and (@c::uuid is null or company_id = @c) and (@k::text is null or invoice_kind = @k) and (@i::uuid is null or invoice_id = @i) " +
            "and (@d::uuid is null or document_id = @d) and (@ch::text is null or delivery_channel = @ch) and (@f::timestamptz is null or issued_at >= @f) and (@to::timestamptz is null or issued_at <= @to) " +
            "and (@h::bytea is null or document_sha256 = @h) order by issued_at, issue_id offset @o limit @n"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("o", after); cmd.Parameters.AddWithValue("n", limit + 1);
            cmd.Parameters.Add(new NpgsqlParameter("c", NpgsqlDbType.Uuid) { Value = (object?)req.CompanyId ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("k", NpgsqlDbType.Text) { Value = (object?)req.InvoiceKind ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("i", NpgsqlDbType.Uuid) { Value = (object?)req.InvoiceId ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("d", NpgsqlDbType.Uuid) { Value = (object?)req.DocumentId ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("ch", NpgsqlDbType.Text) { Value = (object?)req.DeliveryChannel ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("f", NpgsqlDbType.TimestampTz) { Value = (object?)req.IssuedFrom?.UtcDateTime ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("to", NpgsqlDbType.TimestampTz) { Value = (object?)req.IssuedTo?.UtcDateTime ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("h", NpgsqlDbType.Bytea) { Value = (object?)sha ?? DBNull.Value });
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                items.Add(new InvoiceIssueRecordRead(
                    r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetGuid(3), r.IsDBNull(4) ? null : r.GetGuid(4), r.GetString(5), r.GetString(6), r.GetString(7),
                    new DateTimeOffset(r.GetDateTime(8), TimeSpan.Zero), r.GetString(9), r.GetString(10), r.GetString(11)));
        }
        string? next = null;
        if (items.Count > limit) { items.RemoveAt(limit); next = ReadRules.EncodeCursor("iss", after + limit); }
        return CommandResult<InvoiceIssueRecordList>.Ok(new InvoiceIssueRecordList(items, new ReadPage(next, limit)), Guid.Empty);
    }
}
