using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using FinanceCore.Core.Commands;
using FinanceCore.Core.Hashing;
using FinanceCore.Core.Masters;
using Npgsql;
using NpgsqlTypes;

namespace FinanceCore.Data;

/// <summary>
/// The cost adjustment of a purchase invoice (11, 7.2; 10, 5.6, 6.6). A stock line whose invoice value differs from the receipt value posts the difference: the part on hand to INVENTORY and the
/// part consumed to COGS (moving average: on hand is the lesser of the matched quantity and the quantity of the cost key). The on-hand part is a COST_ADJUST movement of a STOCK_COST_ADJUSTMENT
/// document that uses the journal document of the invoice as its derived journal (external journal mode). The stock document binds the digest of the link records, the journal document binds the
/// digest of that digest and the row hash of the stock document (ADR-052 extended); the journal id is allocated first, so there is no circle.
/// </summary>
public sealed partial class PurchaseInvoiceCommands
{
    private const string StockSeriesKey = "STOCK_DOC_COST_ADJUSTMENT";

    /// <summary>One COST_ADJUST line to post: the item, where its stock is, the on-hand part (signed) and the line reference of the invoice or credit line.</summary>
    private sealed record AdjItem(Guid Item, Guid Warehouse, Guid? Location, decimal OnHand, string LineRef, decimal? OnHandTc = null, AdjKey? Key = null);

    /// <summary>The cost key of an adjustment of a lot, a FIFO item or the cost scope WAREHOUSE (F-IMPL-137): the lot, the cost warehouse and the FIFO layer that takes the on-hand part.</summary>
    private sealed record AdjKey(Guid? Tracking, Guid? CostWarehouse, (Guid Doc, int Line)? Layer);

    private sealed record StockDraft(
        Guid StockId, Guid JournalId, long ChainSeq, byte[] Prev, byte[] RowHash, long SequenceNo, string Number, int FiscalYear, int PeriodNo, bool SoftOverride, Guid SeriesId, DateTime At,
        byte[] LinkDigest, byte[] MovementDigest, List<Dictionary<string, object?>> Movements, string DocType = "STOCK_COST_ADJUSTMENT", string? ReasonCode = null, Guid? ReversalOf = null, string Command = "purchase-invoices:post",
        Dictionary<int, (Guid Doc, int Line)>? Layers = null);

    private static async Task<(decimal Qty, decimal Value)> CostBalanceAsync(TenantTransaction tx, Guid tenantId, Guid companyId, Guid itemId, CancellationToken ct)
    {
        await using var cmd = tx.Command(
            "select cost_qty_after, cost_value_after_lc from core.stock_movement where tenant_id = @t and company_id = @c and item_id = @i and cost_warehouse_id is null and tracking_id is null " +
            "order by chain_seq desc, line_no desc limit 1");
        cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("i", itemId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? (r.GetDecimal(0), r.GetDecimal(1)) : (0m, 0m);
    }

    private static async Task<decimal> StockBalanceAsync(TenantTransaction tx, Guid tenantId, Guid companyId, Guid itemId, Guid warehouseId, Guid? locationId, CancellationToken ct)
    {
        await using var cmd = tx.Command(
            "select stock_qty_after from core.stock_movement where tenant_id = @t and company_id = @c and item_id = @i and warehouse_id = @w and location_id is not distinct from @l::uuid " +
            "and tracking_id is null and stock_status = 'AVAILABLE' order by chain_seq desc, line_no desc limit 1");
        cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("i", itemId); cmd.Parameters.AddWithValue("w", warehouseId);
        cmd.Parameters.Add(new NpgsqlParameter("l", NpgsqlDbType.Uuid) { Value = (object?)locationId ?? DBNull.Value });
        return await cmd.ExecuteScalarAsync(ct) is decimal d ? d : 0m;
    }

    private static async Task<(decimal Qty, decimal Value)> CostBalanceKeyedAsync(TenantTransaction tx, Guid tenantId, Guid companyId, Guid itemId, Guid? costWarehouse, Guid? tracking, CancellationToken ct)
    {
        await using var cmd = tx.Command(
            "select cost_qty_after, cost_value_after_lc from core.stock_movement where tenant_id = @t and company_id = @c and item_id = @i and cost_warehouse_id is not distinct from @cw::uuid " +
            "and tracking_id is not distinct from @tr::uuid order by chain_seq desc, line_no desc limit 1");
        cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("i", itemId);
        cmd.Parameters.Add(new NpgsqlParameter("cw", NpgsqlDbType.Uuid) { Value = (object?)costWarehouse ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("tr", NpgsqlDbType.Uuid) { Value = (object?)tracking ?? DBNull.Value });
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? (r.GetDecimal(0), r.GetDecimal(1)) : (0m, 0m);
    }

    private static async Task<decimal> StockBalanceKeyedAsync(TenantTransaction tx, Guid tenantId, Guid companyId, Guid itemId, Guid warehouseId, Guid? locationId, Guid? tracking, CancellationToken ct)
    {
        await using var cmd = tx.Command(
            "select stock_qty_after from core.stock_movement where tenant_id = @t and company_id = @c and item_id = @i and warehouse_id = @w and location_id is not distinct from @l::uuid " +
            "and tracking_id is not distinct from @tr::uuid and stock_status = 'AVAILABLE' order by chain_seq desc, line_no desc limit 1");
        cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("i", itemId); cmd.Parameters.AddWithValue("w", warehouseId);
        cmd.Parameters.Add(new NpgsqlParameter("l", NpgsqlDbType.Uuid) { Value = (object?)locationId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("tr", NpgsqlDbType.Uuid) { Value = (object?)tracking ?? DBNull.Value });
        return await cmd.ExecuteScalarAsync(ct) is decimal d ? d : 0m;
    }

    /// <summary>
    /// The cost key of the movement of a receipt line (F-IMPL-137): null for the plain key (moving average, no lot, no cost warehouse), where the first-slice rules hold. For a FIFO item the key names
    /// the layer of the receipt line and the quantity left in it, for the others the quantity of the cost key.
    /// </summary>
    private static async Task<(Guid Warehouse, Guid? Location, AdjKey Key, decimal OnHandQuantity)?> KeyedMovementAsync(
        TenantTransaction tx, Guid tenantId, Guid companyId, Guid itemId, ReceiptLine receipt, Dictionary<(Guid, Guid?, Guid?), (decimal Qty, decimal Value)> keyedCost, CancellationToken ct)
    {
        if (receipt.StockDocumentId is not { } doc) return null;
        Guid warehouse; Guid? location, tracking, costWarehouse; string valuation;
        await using (var cmd = tx.Command(
            "select m.warehouse_id, m.location_id, m.tracking_id, m.cost_warehouse_id, coalesce(c.valuation_method, 'MOVING_AVERAGE') from core.stock_movement m " +
            "left join core.item_company c on c.tenant_id = m.tenant_id and c.company_id = m.company_id and c.item_id = m.item_id " +
            "where m.tenant_id = @t and m.company_id = @c and m.stock_document_id = @s and m.line_no = @n"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("s", doc); cmd.Parameters.AddWithValue("n", receipt.StockDocumentLineNo ?? -1);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return null;
            warehouse = r.GetGuid(0); location = r.IsDBNull(1) ? null : r.GetGuid(1); tracking = r.IsDBNull(2) ? null : r.GetGuid(2); costWarehouse = r.IsDBNull(3) ? null : r.GetGuid(3); valuation = r.GetString(4).Trim();
        }
        if (valuation != "FIFO" && tracking is null && costWarehouse is null) return null;
        var ckey = (itemId, costWarehouse, tracking);
        if (!keyedCost.ContainsKey(ckey)) keyedCost[ckey] = await CostBalanceKeyedAsync(tx, tenantId, companyId, itemId, costWarehouse, tracking, ct);
        decimal onHand; (Guid, int)? layer = null;
        if (valuation == "FIFO")
        {
            await using var cmd = tx.Command(
                "select l.quantity_base - coalesce((select sum(x.quantity_base) from core.stock_layer_consumption x where x.tenant_id = l.tenant_id and x.company_id = l.company_id and x.layer_doc_id = l.stock_document_id and x.layer_line_no = l.line_no), 0) " +
                "from core.stock_cost_layer l where l.tenant_id = @t and l.company_id = @c and l.stock_document_id = @d and l.line_no = @n");
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("d", doc); cmd.Parameters.AddWithValue("n", receipt.StockDocumentLineNo ?? -1);
            onHand = await cmd.ExecuteScalarAsync(ct) is decimal rem ? rem : 0m;
            if (onHand > 0m) layer = (doc, receipt.StockDocumentLineNo!.Value);
        }
        else onHand = Math.Max(keyedCost[ckey].Qty, 0m);
        return (warehouse, location, new AdjKey(tracking, costWarehouse, layer), onHand);
    }

    /// <summary>The warehouse and location of the movement of a receipt line: where the stock of the receipt is, so where its cost adjustment goes.</summary>
    private static async Task<(Guid Warehouse, Guid? Location)?> MovementPlaceAsync(TenantTransaction tx, Guid tenantId, Guid companyId, ReceiptLine receipt, CancellationToken ct)
    {
        await using var cmd = tx.Command("select warehouse_id, location_id from core.stock_movement where tenant_id = @t and company_id = @c and stock_document_id = @s and line_no = @n");
        cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("s", receipt.StockDocumentId!.Value); cmd.Parameters.AddWithValue("n", receipt.StockDocumentLineNo ?? -1);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? (r.GetGuid(0), r.IsDBNull(1) ? null : r.GetGuid(1)) : null;
    }

    /// <summary>
    /// Under the LEDGER lock of the poster: the number and the STOCK head, the cost state read again (it must equal what the split was made from, else the caller retries), the movements and the
    /// row hash of the stock document. Nothing is written but the number counter.
    /// </summary>
    private static async Task<StockDraft> PrepareStockAsync(
        TenantTransaction tx, Guid tenantId, Guid companyId, CommandContext ctx, Guid stockId, Guid journalId, DateOnly invoiceDate, DateOnly postingDate, string currency, List<AdjItem> adjustments,
        Dictionary<Guid, (decimal Qty, decimal Value)> costRead, byte[] linkDigest, CancellationToken ct, string commandName = CommandName,
        Dictionary<(Guid, Guid?, Guid?), (decimal Qty, decimal Value)>? keyedCost = null)
    {
        var recheck = await JournalDocumentPoster.CheckPeriodAsync(tx, tenantId, companyId, postingDate, ctx, true, ct);
        if (recheck.Errors.Count > 0) throw new MatchRejection(recheck.Errors[0]);
        Guid ledgerId = await ClearingPoster.ReadDefaultLedgerAsync(tx, tenantId, companyId, ct) ?? Guid.Empty;
        var series = await JournalDocumentPoster.ReadSeriesAsync(tx, tenantId, companyId, StockSeriesKey, postingDate, ledgerId, ct)
            ?? throw new MatchRejection(Error("SERIES.NO_ASSIGNMENT", "P2", "/lines", ("document_type", StockSeriesKey), ("posting_date", postingDate)));
        int fiscalYear = recheck.FiscalYear!.Value, periodNo = recheck.PeriodNo!.Value;
        long sequenceNo;
        await using (var cmd = tx.Command("update core.number_range_counter set last_number = last_number + 1, updated_at = now() where tenant_id = @t and company_id = @c and series_id = @s and fiscal_year = @y returning last_number"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("s", series.SeriesId); cmd.Parameters.AddWithValue("y", fiscalYear);
            sequenceNo = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        }
        string number = Core.Posting.PostingRules.FormatNumber(series.Prefix, series.IncludeFiscalYear, series.Separator, series.NumberLength, fiscalYear, sequenceNo);
        // the lock order of 11, 9: the CLEARING head before the STOCK head, as the reversal takes them
        await CommandSupport.LockOrCreateHeadAsync(tx, tenantId, companyId, ClearingHash2.ChainType, "", LedgerHash2.Genesis(tenantId, companyId, ClearingHash2.ChainType, ""), ct);
        (long headSeq, byte[] prev, _) = await CommandSupport.LockOrCreateHeadAsync(tx, tenantId, companyId, StockHash2.ChainType, "", LedgerHash2.Genesis(tenantId, companyId, StockHash2.ChainType, ""), ct);

        // a price difference is a cost adjustment of the cost key without lot or serial and without a warehouse, at moving average: FIFO layers, tracked items and the cost scope WAREHOUSE are not built here
        if (adjustments.Any(a => a.Key is null))
        {
            string scope = await StockCommands.ReadCostScopeAsync(tx, tenantId, companyId, postingDate, ct);
            await using var guard = tx.Command("select exists (select 1 from core.item i join core.item_company c on c.tenant_id = i.tenant_id and c.company_id = @c and c.item_id = i.item_id where i.tenant_id = @t and i.item_id = any(@ids) and (i.tracking_mode <> 'NONE' or c.valuation_method <> 'MOVING_AVERAGE'))");
            guard.Parameters.AddWithValue("t", tenantId); guard.Parameters.AddWithValue("c", companyId); guard.Parameters.AddWithValue("ids", adjustments.Where(a => a.Key is null).Select(a => a.Item).Distinct().ToArray());
            if (scope == "WAREHOUSE" || (bool)(await guard.ExecuteScalarAsync(ct))!)
                throw new MatchRejection(Error("LIMIT.STOCK_COST_ADJUSTMENT_KEY_NOT_BUILT", "P2", "/lines", ("reason", "a cost adjustment of a FIFO or tracked item or with the cost scope WAREHOUSE")));
        }

        // the cost state under the lock must be the one the split was made from
        var cost = new Dictionary<(Guid, Guid?, Guid?), (decimal Qty, decimal Value)>();
        foreach (var (item, before) in costRead)
        {
            var now = await CostBalanceAsync(tx, tenantId, companyId, item, ct);
            if (now != before) throw new MatchRejection(new CommandError("SYSTEM.CONFLICT", "P7", "", null, true));
            cost[(item, null, null)] = now;
        }
        foreach (var (key, before) in keyedCost ?? [])
        {
            var now = await CostBalanceKeyedAsync(tx, tenantId, companyId, key.Item1, key.Item2, key.Item3, ct);
            if (now != before) throw new MatchRejection(new CommandError("SYSTEM.CONFLICT", "P7", "", null, true));
            cost[key] = now;
        }

        DateTime at = DateTime.UtcNow;
        at = new DateTime(at.Ticks - at.Ticks % 10, DateTimeKind.Utc);
        long chainSeq = headSeq + 1;
        var movements = new List<Dictionary<string, object?>>();
        var layers = new Dictionary<int, (Guid Doc, int Line)>();
        foreach (AdjItem k in adjustments)
            {
                var ckey = (k.Item, k.Key?.CostWarehouse, k.Key?.Tracking);
                var (costQty, costValue) = cost[ckey];
                costValue += k.OnHand;
                cost[ckey] = (costQty, costValue);
                decimal stockQty = k.Key is null ? await StockBalanceAsync(tx, tenantId, companyId, k.Item, k.Warehouse, k.Location, ct) : await StockBalanceKeyedAsync(tx, tenantId, companyId, k.Item, k.Warehouse, k.Location, k.Key.Tracking, ct);
                string baseUnit;
                await using (var cmd = tx.Command("select base_unit from core.item where tenant_id = @t and item_id = @i"))
                {
                    cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("i", k.Item);
                    baseUnit = ((string)(await cmd.ExecuteScalarAsync(ct))!).Trim();
                }
                if (k.Key?.Layer is { } lay) layers[movements.Count + 1] = lay;
                movements.Add(new Dictionary<string, object?>
                {
                    ["tenant_id"] = tenantId, ["company_id"] = companyId, ["stock_document_id"] = stockId, ["line_no"] = movements.Count + 1, ["chain_seq"] = chainSeq, ["movement_type"] = "COST_ADJUST",
                    ["cost_source"] = "INVOICE", ["valuation_ref_document_id"] = null, ["valuation_ref_line_no"] = null, ["posting_date"] = postingDate, ["item_id"] = k.Item,
                    ["warehouse_id"] = k.Warehouse, ["location_id"] = k.Location, ["tracking_id"] = k.Key?.Tracking, ["stock_status"] = "AVAILABLE", ["quantity"] = 0m, ["unit_code"] = baseUnit, ["base_quantity"] = 0m,
                    ["value_lc"] = k.OnHand, ["unit_cost_lc"] = null, ["value_tc"] = k.OnHandTc ?? k.OnHand, ["currency_tc"] = currency, ["cost_warehouse_id"] = k.Key?.CostWarehouse, ["cost_qty_after"] = costQty,
                    ["cost_value_after_lc"] = costValue, ["stock_qty_after"] = stockQty, ["lot_expired"] = false, ["count_ref"] = null, ["expected_book_quantity"] = null,
                    ["source_line_ref"] = k.LineRef, ["reversal_of_line_no"] = null
                });
            }
        byte[] movementDigest = StockHash2.MovementDigest(movements.Select(m => (IReadOnlyDictionary<string, object?>)m).ToList());
        var body = new Dictionary<string, object?>
        {
            ["stock_document_id"] = stockId, ["document_type"] = "STOCK_COST_ADJUSTMENT", ["number_series_id"] = series.SeriesId, ["fiscal_year"] = fiscalYear, ["sequence_no"] = sequenceNo,
            ["document_number"] = number, ["fiscal_period"] = periodNo, ["document_date"] = invoiceDate, ["posting_date"] = postingDate, ["posted_at"] = at, ["reason_code"] = null,
            ["reversal_of_stock_document_id"] = null, ["journal_document_id"] = journalId, ["soft_close_override"] = recheck.SoftCloseOverride, ["currency_tc"] = currency,
            ["source_system"] = ctx.SourceSystem, ["source_document_ref"] = null, ["idempotency_key"] = ctx.IdempotencyKey, ["command_name"] = commandName, ["posted_by"] = ctx.Actor,
            ["correlation_id"] = ctx.CorrelationId, ["movement_count"] = movements.Count, ["detail_digest"] = linkDigest, ["movement_digest"] = movementDigest, ["hash_version"] = StockHash2.Version
        };
        byte[] rowHash = StockHash2.RowHash(tenantId, companyId, chainSeq, prev, body);
        return new StockDraft(stockId, journalId, chainSeq, prev, rowHash, sequenceNo, number, fiscalYear, periodNo, recheck.SoftCloseOverride, series.SeriesId, at, linkDigest, movementDigest, movements, Command: commandName, Layers: layers);
    }

    /// <summary>The journal document binds the digest of the link records and the row hash of the stock document (a digest of digests).</summary>
    private static byte[] CombinedDigest(byte[] linkDigest, byte[] stockRowHash) => SHA256.HashData([.. linkDigest, .. stockRowHash]);

    private static async Task InsertStockAsync(TenantTransaction tx, Guid tenantId, Guid companyId, CommandContext ctx, StockDraft d, DateOnly invoiceDate, DateOnly postingDate, string currency, CancellationToken ct)
    {
        await using (var cmd = tx.Command(
            "insert into core.stock_document (tenant_id, company_id, stock_document_id, document_type, number_series_id, fiscal_year, sequence_no, document_number, fiscal_period, document_date, " +
            "posting_date, posted_at, journal_document_id, soft_close_override, currency_tc, source_system, idempotency_key, command_name, posted_by, correlation_id, movement_count, detail_digest, " +
            "movement_digest, chain_seq, prev_hash, row_hash, hash_version, reason_code, reversal_of_stock_document_id) values (@t, @c, @id, @type, @s, @fy, @seq, @num, @fp, @dd, @pd, @at, @j, @soft, @tc, @src, @key, @cmdname, @by, @corr, " +
            "@n, @det, @md, @cs, @prev, @row, 2, @reason, @rev)"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("id", d.StockId); cmd.Parameters.AddWithValue("type", d.DocType); cmd.Parameters.AddWithValue("s", d.SeriesId);
            cmd.Parameters.Add(new NpgsqlParameter("reason", NpgsqlDbType.Text) { Value = (object?)d.ReasonCode ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("rev", NpgsqlDbType.Uuid) { Value = (object?)d.ReversalOf ?? DBNull.Value });
            cmd.Parameters.AddWithValue("fy", d.FiscalYear); cmd.Parameters.AddWithValue("seq", d.SequenceNo); cmd.Parameters.AddWithValue("num", d.Number); cmd.Parameters.AddWithValue("fp", d.PeriodNo);
            cmd.Parameters.AddWithValue("dd", invoiceDate); cmd.Parameters.AddWithValue("pd", postingDate); cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = d.At });
            cmd.Parameters.AddWithValue("j", d.JournalId); cmd.Parameters.AddWithValue("soft", d.SoftOverride); cmd.Parameters.AddWithValue("tc", currency); cmd.Parameters.AddWithValue("src", ctx.SourceSystem);
            cmd.Parameters.AddWithValue("key", ctx.IdempotencyKey); cmd.Parameters.AddWithValue("cmdname", d.Command); cmd.Parameters.AddWithValue("by", ctx.Actor); cmd.Parameters.AddWithValue("corr", ctx.CorrelationId);
            cmd.Parameters.AddWithValue("n", d.Movements.Count); cmd.Parameters.AddWithValue("det", d.LinkDigest); cmd.Parameters.AddWithValue("md", d.MovementDigest); cmd.Parameters.AddWithValue("cs", d.ChainSeq);
            cmd.Parameters.AddWithValue("prev", d.Prev); cmd.Parameters.AddWithValue("row", d.RowHash);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        foreach (var m in d.Movements)
        {
            await using var cmd = tx.Command(
                "insert into core.stock_movement (tenant_id, company_id, stock_document_id, line_no, chain_seq, movement_type, cost_source, posting_date, item_id, warehouse_id, location_id, tracking_id, cost_warehouse_id, stock_status, " +
                "quantity, unit_code, base_quantity, value_lc, unit_cost_lc, value_tc, currency_tc, cost_qty_after, cost_value_after_lc, stock_qty_after, lot_expired, source_line_ref, reversal_of_line_no) " +
                "values (@t, @c, @d, @n, @cs, 'COST_ADJUST', 'INVOICE', @pd, @i, @w, @l, @tr, @cw, 'AVAILABLE', 0, @u, 0, @v, null, @vt, @ct, @cq, @cv, @sq, false, @ref, @rl)");
            cmd.Parameters.Add(new NpgsqlParameter("rl", NpgsqlDbType.Integer) { Value = m["reversal_of_line_no"] ?? DBNull.Value });
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("d", d.StockId); cmd.Parameters.AddWithValue("n", m["line_no"]!);
            cmd.Parameters.AddWithValue("cs", d.ChainSeq); cmd.Parameters.AddWithValue("pd", postingDate); cmd.Parameters.AddWithValue("i", m["item_id"]!); cmd.Parameters.AddWithValue("w", m["warehouse_id"]!);
            cmd.Parameters.Add(new NpgsqlParameter("l", NpgsqlDbType.Uuid) { Value = m["location_id"] ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("tr", NpgsqlDbType.Uuid) { Value = m["tracking_id"] ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("cw", NpgsqlDbType.Uuid) { Value = m["cost_warehouse_id"] ?? DBNull.Value });
            cmd.Parameters.AddWithValue("u", m["unit_code"]!); cmd.Parameters.AddWithValue("v", m["value_lc"]!); cmd.Parameters.AddWithValue("vt", m["value_tc"]!); cmd.Parameters.AddWithValue("ct", currency); cmd.Parameters.AddWithValue("cq", m["cost_qty_after"]!);
            cmd.Parameters.AddWithValue("cv", m["cost_value_after_lc"]!); cmd.Parameters.AddWithValue("sq", m["stock_qty_after"]!); cmd.Parameters.AddWithValue("ref", m["source_line_ref"]!);
            await cmd.ExecuteNonQueryAsync(ct);
            if (d.Layers is { } layerMap && layerMap.TryGetValue((int)m["line_no"]!, out var layer) && (decimal)m["value_lc"]! != 0m)
            {
                // a FIFO layer takes the on-hand part into its value (10, 4.3, as the landed costs do)
                await using var adj = tx.Command(
                    "insert into core.stock_layer_adjustment (tenant_id, company_id, stock_document_id, line_no, layer_doc_id, layer_line_no, value_lc) values (@t, @c, @d, @n, @ld, @ll, @v)");
                adj.Parameters.AddWithValue("t", tenantId); adj.Parameters.AddWithValue("c", companyId); adj.Parameters.AddWithValue("d", d.StockId); adj.Parameters.AddWithValue("n", m["line_no"]!);
                adj.Parameters.AddWithValue("ld", layer.Doc); adj.Parameters.AddWithValue("ll", layer.Line); adj.Parameters.AddWithValue("v", m["value_lc"]!);
                await adj.ExecuteNonQueryAsync(ct);
            }
        }
        await ClearingPoster.MoveHeadAsync(tx, tenantId, companyId, StockHash2.ChainType, "", d.ChainSeq, d.RowHash, StockHash2.Version, ct);
        await CommandSupport.WriteOutboxAsync(tx, tenantId, companyId, ctx, "stock.document_posted", "STOCK_DOCUMENT", $"{companyId:D}/{d.StockId:D}", "POSTED", d.At, isAudit: true,
            JsonSerializer.Serialize(new Dictionary<string, object?> { ["chain_type"] = "STOCK", ["scope"] = "", ["chain_seq"] = d.ChainSeq, ["row_hash"] = Canonical.FormatHex32(d.RowHash) }),
            JsonSerializer.Serialize(new Dictionary<string, object?> { ["document_type"] = d.DocType, ["posting_date"] = postingDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ["movement_count"] = d.Movements.Count, ["journal_document_id"] = d.JournalId }), ct);
        foreach (var last in d.Movements.GroupBy(m => ((Guid)m["item_id"]!, (Guid)m["warehouse_id"]!, (Guid?)m["location_id"])).Select(g => g.Last()))
            await CommandSupport.WriteOutboxAsync(tx, tenantId, companyId, ctx, "stock.balance_changed", "STOCK_BALANCE", $"{companyId:D}/{(Guid)last["item_id"]!:D}/{(Guid)last["warehouse_id"]!:D}", "CHANGED", d.At, isAudit: false, null,
                JsonSerializer.Serialize(new Dictionary<string, object?> { ["item_id"] = last["item_id"], ["warehouse_id"] = last["warehouse_id"], ["location_id"] = last["location_id"], ["quantity_after"] = last["stock_qty_after"] }), ct);
    }
}
