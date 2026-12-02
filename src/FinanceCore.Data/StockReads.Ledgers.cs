using FinanceCore.Core.Commands;
using FinanceCore.Core.Masters;
using FinanceCore.Core.Reads;
using Npgsql;
using NpgsqlTypes;

namespace FinanceCore.Data;

/// <summary>
/// stock-ledgers:query, stock-valuations:query and lot-traces:query (10, 8, F-IMPL-135). All three sum the movements by posting date (6.3, C1): the stored running columns are returned beside the
/// cumulative sums but are right only for the present. One repeatable-read transaction of the read role.
/// </summary>
public sealed partial class StockReads
{
    private static readonly string[] ValuationGroups = ["ITEM", "ITEM_GROUP", "WAREHOUSE"];
    private static readonly string[] InFlow = ["RECEIPT", "TRANSFER_IN", "ADJUST_IN", "RETURN_IN", "OPENING_IN", "STATUS_IN"];

    private static NpgsqlParameter Opt(string name, NpgsqlDbType type, object? value) => new(name, type) { Value = value ?? DBNull.Value };

    public async Task<CommandResult<StockLedgerResult>> LedgerAsync(Guid tenantId, CommandContext ctx, StockLedgerRequest req, CancellationToken ct = default)
    {
        if (Denied(ctx) is { } denied) return Reject<StockLedgerResult>(denied);
        if (req.CompanyId == Guid.Empty) return Reject<StockLedgerResult>(Error("SCHEMA.INVALID_VALUE", "P1", "company_id", ("reason", "required")));
        if (req.ItemId == Guid.Empty) return Reject<StockLedgerResult>(Error("SCHEMA.INVALID_VALUE", "P1", "item_id", ("reason", "required")));
        int limit = req.Limit ?? ReadRules.DefaultLimit;
        if (limit is < 1 or > ReadRules.MaxLimit) return Reject<StockLedgerResult>(Error("READ.LIMIT_EXCEEDED", "P1", "limit", ("max", ReadRules.MaxLimit)));
        if (!ReadRules.TryDecodeCursor(req.Cursor, "stl", out long after)) return Reject<StockLedgerResult>(Error("READ.CURSOR_INVALID", "P1", "cursor"));
        if (req.DateFrom is { } f && req.DateTo is { } t0 && f > t0) return Reject<StockLedgerResult>(Error("READ.INVALID_FILTER", "P1", "date_to", ("field", "date_to")));

        await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Read, ct: ct, snapshot: true);
        const string keyFilter = "m.tenant_id = @t and m.company_id = @c and m.item_id = @i and (@w::uuid is null or m.warehouse_id = @w) " +
            "and (@l::uuid is null or m.location_id = @l) and (@k::uuid is null or m.tracking_id = @k)";
        void Bind(NpgsqlCommand cmd)
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", req.CompanyId); cmd.Parameters.AddWithValue("i", req.ItemId);
            cmd.Parameters.Add(Opt("w", NpgsqlDbType.Uuid, req.WarehouseId)); cmd.Parameters.Add(Opt("l", NpgsqlDbType.Uuid, req.LocationId)); cmd.Parameters.Add(Opt("k", NpgsqlDbType.Uuid, req.TrackingId));
            cmd.Parameters.Add(Opt("from", NpgsqlDbType.Date, req.DateFrom)); cmd.Parameters.Add(Opt("to", NpgsqlDbType.Date, req.DateTo));
        }

        await using (var exists = tx.Command("select 1 from core.item where tenant_id = @t and item_id = @i"))
        {
            exists.Parameters.AddWithValue("t", tenantId); exists.Parameters.AddWithValue("i", req.ItemId);
            if (await exists.ExecuteScalarAsync(ct) is null) return Reject<StockLedgerResult>(Error("READ.NOT_FOUND", "P2", "item_id"));
        }

        decimal openingQty = 0, openingValue = 0;
        await using (var cmd = tx.Command($"select coalesce(sum(m.base_quantity), 0), coalesce(sum(m.value_lc), 0) from core.stock_movement m where {keyFilter} and @from::date is not null and m.posting_date < @from"))
        {
            Bind(cmd);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            openingQty = r.GetDecimal(0); openingValue = r.GetDecimal(1);
        }

        var rows = new List<StockLedgerRow>();
        await using (var cmd = tx.Command(
            "select * from (select m.stock_document_id, d.document_number, d.document_type, m.line_no, m.movement_type, m.posting_date, m.warehouse_id, m.location_id, m.tracking_id, m.stock_status, " +
            "m.base_quantity, m.value_lc, @oq + sum(m.base_quantity) over w, @ov + sum(m.value_lc) over w, m.stock_qty_after, m.cost_qty_after, m.cost_value_after_lc, d.source_document_ref, " +
            "row_number() over w as rn " +
            "from core.stock_movement m join core.stock_document d on d.tenant_id = m.tenant_id and d.company_id = m.company_id and d.stock_document_id = m.stock_document_id " +
            $"where {keyFilter} and (@from::date is null or m.posting_date >= @from) and (@to::date is null or m.posting_date <= @to) " +
            "window w as (order by m.posting_date, m.chain_seq, m.line_no)) x where rn > @o order by rn limit @n"))
        {
            Bind(cmd);
            cmd.Parameters.AddWithValue("oq", openingQty); cmd.Parameters.AddWithValue("ov", openingValue);
            cmd.Parameters.AddWithValue("o", after); cmd.Parameters.AddWithValue("n", limit + 1);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                rows.Add(new StockLedgerRow(
                    r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetString(4), DateOnly.FromDateTime(r.GetDateTime(5)), r.GetGuid(6), r.IsDBNull(7) ? null : r.GetGuid(7),
                    r.IsDBNull(8) ? null : r.GetGuid(8), r.GetString(9), r.GetDecimal(10), r.GetDecimal(11), r.GetDecimal(12), r.GetDecimal(13), r.GetDecimal(14), r.GetDecimal(15), r.GetDecimal(16),
                    r.IsDBNull(17) ? null : r.GetString(17)));
        }
        string? next = null;
        if (rows.Count > limit) { rows.RemoveAt(limit); next = ReadRules.EncodeCursor("stl", after + limit); }
        return CommandResult<StockLedgerResult>.Ok(new StockLedgerResult(req.ItemId, openingQty, openingValue, rows, new ReadPage(next, limit)), Guid.Empty);
    }

    public async Task<CommandResult<StockValuationResult>> ValuationAsync(Guid tenantId, CommandContext ctx, StockValuationRequest req, CancellationToken ct = default)
    {
        if (Denied(ctx) is { } denied) return Reject<StockValuationResult>(denied);
        if (req.CompanyId == Guid.Empty) return Reject<StockValuationResult>(Error("SCHEMA.INVALID_VALUE", "P1", "company_id", ("reason", "required")));
        string group = req.GroupBy ?? "ITEM";
        if (!ValuationGroups.Contains(group)) return Reject<StockValuationResult>(Error("READ.INVALID_FILTER", "P1", "group_by", ("field", "group_by"), ("allowed", ValuationGroups)));
        DateOnly asOf = req.AsOfDate ?? DateOnly.FromDateTime(DateTime.UtcNow);

        await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Read, ct: ct, snapshot: true);
        string key = group switch { "ITEM" => "m.item_id", "WAREHOUSE" => "m.warehouse_id", _ => "i.item_group_id" };
        var rows = new List<StockValuationRow>();
        await using (var cmd = tx.Command(
            $"select {key}, sum(m.base_quantity), sum(m.value_lc) from core.stock_movement m join core.item i on i.tenant_id = m.tenant_id and i.item_id = m.item_id " +
            "where m.tenant_id = @t and m.company_id = @c and m.posting_date <= @d and (@i::uuid is null or m.item_id = @i) and (@w::uuid is null or m.warehouse_id = @w) " +
            $"and (@g::uuid is null or i.item_group_id = @g) group by {key} having sum(m.base_quantity) <> 0 or sum(m.value_lc) <> 0 order by {key}"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", req.CompanyId); cmd.Parameters.AddWithValue("d", asOf);
            cmd.Parameters.Add(Opt("i", NpgsqlDbType.Uuid, req.ItemId)); cmd.Parameters.Add(Opt("w", NpgsqlDbType.Uuid, req.WarehouseId)); cmd.Parameters.Add(Opt("g", NpgsqlDbType.Uuid, req.ItemGroupId));
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) rows.Add(new StockValuationRow(group, r.GetGuid(0), r.GetDecimal(1), r.GetDecimal(2)));
        }

        decimal stockValue;
        await using (var cmd = tx.Command("select coalesce(sum(value_lc), 0) from core.stock_movement where tenant_id = @t and company_id = @c and posting_date <= @d"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", req.CompanyId); cmd.Parameters.AddWithValue("d", asOf);
            stockValue = (decimal)(await cmd.ExecuteScalarAsync(ct))!;
        }

        // the INVENTORY accounts of account determination that are valid at the date, and the balance of each by posting date
        var accounts = new List<InventoryAccountBalance>();
        await using (var cmd = tx.Command(
            "select a.account_id, a.account_no, coalesce((select sum(l.amount_lc) from core.journal_line l where l.tenant_id = a.tenant_id and l.company_id = a.company_id and l.account_id = a.account_id and l.posting_date <= @d), 0) " +
            "from core.gl_account a where a.tenant_id = @t and a.company_id = @c and a.account_id in (" +
            "select account_id from core.account_determination where tenant_id = @t and company_id = @c and role_code = 'INVENTORY' and valid_from <= @d and (valid_to is null or valid_to >= @d)) order by a.account_no"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", req.CompanyId); cmd.Parameters.AddWithValue("d", asOf);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) accounts.Add(new InventoryAccountBalance(r.GetGuid(0), r.GetString(1), r.GetDecimal(2)));
        }
        decimal gl = accounts.Sum(a => a.BalanceLc);
        return CommandResult<StockValuationResult>.Ok(
            new StockValuationResult(asOf, group, rows, rows.Sum(x => x.ValueLc), new StockReconciliation(stockValue, gl, stockValue - gl, accounts)), Guid.Empty);
    }

    public async Task<CommandResult<LotTraceResult>> LotTraceAsync(Guid tenantId, CommandContext ctx, LotTraceRequest req, CancellationToken ct = default)
    {
        if (Denied(ctx) is { } denied) return Reject<LotTraceResult>(denied);
        if (req.CompanyId == Guid.Empty) return Reject<LotTraceResult>(Error("SCHEMA.INVALID_VALUE", "P1", "company_id", ("reason", "required")));
        if (req.ItemId == Guid.Empty) return Reject<LotTraceResult>(Error("SCHEMA.INVALID_VALUE", "P1", "item_id", ("reason", "required")));
        if (req.TrackingId is null && string.IsNullOrWhiteSpace(req.TrackingNo)) return Reject<LotTraceResult>(Error("SCHEMA.INVALID_VALUE", "P1", "tracking_id", ("reason", "tracking_id or tracking_no is required")));
        if (req.Direction is not (null or "IN" or "OUT")) return Reject<LotTraceResult>(Error("READ.INVALID_FILTER", "P1", "direction", ("field", "direction"), ("allowed", new[] { "IN", "OUT" })));

        await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Read, ct: ct, snapshot: true);
        Guid trackingId; string no, kind, status; DateOnly? expiry; string? supplier;
        await using (var cmd = tx.Command(
            "select tracking_id, tracking_no, kind, status, expiry_date, supplier_ref from core.item_tracking where tenant_id = @t and item_id = @i and (tracking_id = @k or tracking_no = @n)"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("i", req.ItemId);
            cmd.Parameters.Add(Opt("k", NpgsqlDbType.Uuid, req.TrackingId)); cmd.Parameters.Add(Opt("n", NpgsqlDbType.Text, req.TrackingNo));
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return Reject<LotTraceResult>(Error("READ.NOT_FOUND", "P2", "tracking_id"));
            trackingId = r.GetGuid(0); no = r.GetString(1); kind = r.GetString(2); status = r.GetString(3);
            expiry = r.IsDBNull(4) ? null : DateOnly.FromDateTime(r.GetDateTime(4)); supplier = r.IsDBNull(5) ? null : r.GetString(5);
        }

        var moves = new List<LotTraceMovement>();
        decimal onHand = 0;
        await using (var cmd = tx.Command(
            "select m.stock_document_id, d.document_number, d.document_type, m.line_no, m.movement_type, m.posting_date, m.warehouse_id, m.stock_status, m.base_quantity, m.value_lc, d.source_document_ref, m.source_line_ref, m.movement_type = any(@in) " +
            "from core.stock_movement m join core.stock_document d on d.tenant_id = m.tenant_id and d.company_id = m.company_id and d.stock_document_id = m.stock_document_id " +
            "where m.tenant_id = @t and m.company_id = @c and m.item_id = @i and m.tracking_id = @k order by m.posting_date, m.chain_seq, m.line_no"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", req.CompanyId); cmd.Parameters.AddWithValue("i", req.ItemId); cmd.Parameters.AddWithValue("k", trackingId);
            cmd.Parameters.AddWithValue("in", InFlow);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                decimal qty = r.GetDecimal(8);
                onHand += qty;
                string direction = r.GetBoolean(12) ? "IN" : "OUT";
                if (req.Direction is not null && req.Direction != direction) continue;
                moves.Add(new LotTraceMovement(
                    direction, r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetString(4), DateOnly.FromDateTime(r.GetDateTime(5)), r.GetGuid(6), r.GetString(7), qty, r.GetDecimal(9),
                    r.IsDBNull(10) ? null : r.GetString(10), r.IsDBNull(11) ? null : r.GetString(11)));
            }
        }
        return CommandResult<LotTraceResult>.Ok(new LotTraceResult(trackingId, no, kind, status, expiry, supplier, onHand, moves), Guid.Empty);
    }
}
