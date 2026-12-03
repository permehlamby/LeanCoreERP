using System.Globalization;
using FinanceCore.Core.Commands;
using FinanceCore.Core.Masters;
using FinanceCore.Core.Migration;
using Npgsql;
using NpgsqlTypes;

namespace FinanceCore.Data;

/// <summary>
/// The stock in a migration batch (13, 5, 6.4): STOCK_OPENING_LINE records are checked against the items, warehouses and locations of the company when they are staged, summed per INVENTORY
/// account by the reconciliation, and posted by the STOCK chunk of the commit as STOCK_OPENING stock documents (movement OPENING_IN, cost source MIGRATION, value and FIFO layer date as
/// supplied, the derived journal debit inventory credit MIGRATION_CLEARING). The chunk runs as the stock role because the migration role may not move the STOCK head. The rollback
/// reverses the documents through the stock reversal with the batch as its owner (the mirror is a STOCK_REVERSAL document, not a second STOCK_OPENING, which 13, B4 names and
/// the stock_document check forbids).
/// </summary>
public sealed partial class MigrationCommands
{
    private sealed record StockItem(Guid ItemId, Guid GroupId, string ItemType, string BaseUnit, int Scale, string Status, bool Active, string TrackingMode, string? Valuation, bool Activated);

    /// <summary>A stock opening record resolved against the master data: the ids, the account that the inventory role resolves to for it, and the values.</summary>
    private sealed record PlannedStockLine(
        string LegacyRef, StockItem Item, string ItemNo, Guid WarehouseId, Guid? LocationId, string? TrackingNo, DateOnly? ExpiryDate, string Status, decimal Quantity, decimal ValueLc,
        DateOnly? LayerDate, string? ReceiptLegacyRef, Guid? AccountId, string? AccountNo);

    /// <summary>The master data lookups of a batch, read once per call (items by number, warehouses and locations by code, the inventory account of an item group and warehouse).</summary>
    private sealed class StockLookups(TenantTransaction tx, Guid tenantId, Guid companyId, DateOnly cutover)
    {
        private readonly Dictionary<string, StockItem?> items = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Guid?> warehouses = new(StringComparer.Ordinal);
        private readonly Dictionary<(Guid, string), (Guid? Id, string? Type)> locations = [];
        private readonly Dictionary<(Guid, Guid), (Guid? Id, string? No)> accounts = [];

        public async Task<StockItem?> ItemAsync(string itemNo, CancellationToken ct)
        {
            if (items.TryGetValue(itemNo, out StockItem? known)) return known;
            await using var cmd = tx.Command(
                "select i.item_id, i.item_group_id, i.item_type, i.base_unit, i.quantity_scale, i.status, i.active, i.tracking_mode, c.valuation_method, coalesce(c.active, false) from core.item i " +
                "left join core.item_company c on c.tenant_id = i.tenant_id and c.company_id = @c and c.item_id = i.item_id where i.tenant_id = @t and i.item_no = @n");
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("n", itemNo);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            return items[itemNo] = await r.ReadAsync(ct)
                ? new StockItem(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3).Trim(), r.GetInt16(4), r.GetString(5), r.GetBoolean(6), r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8), r.GetBoolean(9))
                : null;
        }

        public async Task<Guid?> WarehouseAsync(string code, CancellationToken ct)
        {
            if (warehouses.TryGetValue(code, out Guid? known)) return known;
            await using var cmd = tx.Command("select warehouse_id from core.warehouse where tenant_id = @t and company_id = @c and code = @n and active");
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("n", code);
            return warehouses[code] = await cmd.ExecuteScalarAsync(ct) is Guid id ? id : null;
        }

        public async Task<(Guid? Id, string? Type)> LocationAsync(Guid warehouse, string code, CancellationToken ct)
        {
            if (locations.TryGetValue((warehouse, code), out var known)) return known;
            await using var cmd = tx.Command("select location_id, location_type from core.warehouse_location where tenant_id = @t and company_id = @c and warehouse_id = @w and location_code = @n and active");
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("w", warehouse); cmd.Parameters.AddWithValue("n", code);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            return locations[(warehouse, code)] = await r.ReadAsync(ct) ? (r.GetGuid(0), r.GetString(1).Trim()) : (null, null);
        }

        /// <summary>The account of the INVENTORY role for the group of the item and the warehouse at the cutover date (10, 3.9), with its number.</summary>
        public async Task<(Guid? Id, string? No)> InventoryAccountAsync(StockItem item, Guid warehouse, CancellationToken ct)
        {
            if (accounts.TryGetValue((item.ItemId, warehouse), out var known)) return known;
            var match = await AccountDeterminationResolver.ResolveAsync(tx, tenantId, companyId, "INVENTORY", item.GroupId, warehouse, null, item.ItemId, cutover, ct);
            if (match is null) return accounts[(item.ItemId, warehouse)] = (null, null);
            await using var cmd = tx.Command("select account_no from core.gl_account where tenant_id = @t and company_id = @c and account_id = @a");
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("a", match.AccountId);
            return accounts[(item.ItemId, warehouse)] = (match.AccountId, await cmd.ExecuteScalarAsync(ct) as string);
        }
    }

    /// <summary>The checks of a STOCK_OPENING_LINE against the master data of the company (13, 5.1, 6.4).</summary>
    private static async Task<List<CommandError>> CheckStockLineAsync(StockLookups lookups, BatchRow batch, StockOpeningLinePayload p, CancellationToken ct)
    {
        var errors = new List<CommandError>();
        void Bad(string path, string code, string reason) => errors.Add(Error(code, "P2", path, ("reason", reason)));
        StockItem? item = await lookups.ItemAsync(p.ItemNo!, ct);
        if (item is null) { Bad("/item_no", "CONFIG.INVALID_REFERENCE", "no item with this number"); return errors; }
        if (!item.Active || item.Status != "ACTIVE" || item.ItemType != "GOODS" || !item.Activated)
            Bad("/item_no", "CONFIG.INVALID_REFERENCE", "an active, stocked item that the company has activated");
        else if (item.Valuation is not ("MOVING_AVERAGE" or "FIFO")) Bad("/item_no", "CONFIG.INVALID_REFERENCE", "the item company has no valuation method");
        Guid? warehouse = await lookups.WarehouseAsync(p.WarehouseCode!, ct);
        if (warehouse is null) Bad("/warehouse_code", "CONFIG.INVALID_REFERENCE", "no active warehouse of the company with this code");
        string? locationType = null;
        if (warehouse is not null && p.LocationCode is not null)
        {
            (Guid? location, locationType) = await lookups.LocationAsync(warehouse.Value, p.LocationCode, ct);
            if (location is null) Bad("/location_code", "CONFIG.INVALID_REFERENCE", "no active location of the warehouse with this code");
        }
        string status = p.StockStatus ?? "AVAILABLE";
        if (locationType == "QUARANTINE" && status == "AVAILABLE") Bad("/stock_status", "INVENTORY.LOCATION_STATUS_MISMATCH", "stock in a QUARANTINE location is not AVAILABLE");
        if (item.Active && item.Activated && item.Valuation is "MOVING_AVERAGE" or "FIFO")
        {
            if (Math.Round(p.BaseQuantity!.Value, item.Scale) != p.BaseQuantity) Bad("/base_quantity", "INVENTORY.QUANTITY_SCALE_EXCEEDED", $"the item has {item.Scale} fraction digits");
            bool fifo = item.Valuation == "FIFO";
            if (fifo && p.LayerDate is null) Bad("/layer_date", "SCHEMA.REQUIRED_FIELD_MISSING", "a FIFO item has one record per layer, with its layer date");
            if (!fifo && p.LayerDate is not null) Bad("/layer_date", "SCHEMA.INVALID_VALUE", "only a FIFO item has layers");
            if (!fifo && p.ReceiptLegacyRef is not null) Bad("/receipt_legacy_ref", "SCHEMA.INVALID_VALUE", "only a FIFO item has the synthetic layer of a receipt");
            if (p.LayerDate is { } layerDate && layerDate > batch.CutoverDate) Bad("/layer_date", "SCHEMA.INVALID_VALUE", "a layer is not dated after the cutover date");
            if (item.TrackingMode == "NONE" && p.TrackingNo is not null) Bad("/tracking_no", "SCHEMA.INVALID_VALUE", "the item has no tracking");
            if (item.TrackingMode != "NONE" && p.TrackingNo is null) Bad("/tracking_no", "INVENTORY.TRACKING_REQUIRED", $"the item is tracked by {item.TrackingMode}");
            if (item.TrackingMode == "SERIAL" && p.BaseQuantity != 1m) Bad("/base_quantity", "INVENTORY.SERIAL_QUANTITY_INVALID", "a serial number is one unit");
            if (p.ExpiryDate is not null && item.TrackingMode != "LOT") Bad("/expiry_date", "SCHEMA.INVALID_VALUE", "only a lot has an expiry date");
            if (warehouse is not null && (await lookups.InventoryAccountAsync(item, warehouse.Value, ct)).Id is null)
                Bad("/item_no", "INVENTORY.ACCOUNT_DETERMINATION_MISSING", "no INVENTORY account for the item group and warehouse at the cutover date");
        }
        return errors;
    }

    /// <summary>The accounts that an INVENTORY determination of the company names: the balance of such an account comes only from the stock lines (13, 6.2), never from an opening balance record.</summary>
    private static async Task<HashSet<string>> ReadInventoryAccountNosAsync(TenantTransaction tx, Guid tenantId, Guid companyId, CancellationToken ct)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        await using var cmd = tx.Command(
            "select distinct a.account_no from core.account_determination d join core.gl_account a on a.tenant_id = d.tenant_id and a.company_id = d.company_id and a.account_id = d.account_id " +
            "where d.tenant_id = @t and d.company_id = @c and d.role_code = 'INVENTORY'");
        cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) result.Add(r.GetString(0));
        return result;
    }

    /// <summary>The current STOCK_OPENING_LINE records resolved against the master data, in the order that the layers need: per cost key by layer date, then by legacy reference.</summary>
    private static async Task<List<PlannedStockLine>> PlanStockLinesAsync(TenantTransaction tx, Guid tenantId, BatchRow batch, IReadOnlyList<CurrentRecord> records, CancellationToken ct)
    {
        var lookups = new StockLookups(tx, tenantId, batch.CompanyId, batch.CutoverDate);
        var lines = new List<PlannedStockLine>();
        foreach (CurrentRecord rec in records.Where(r => r.Type == RecordTypes.StockOpeningLine))
        {
            var p = (StockOpeningLinePayload)rec.Payload;
            StockItem? item = await lookups.ItemAsync(p.ItemNo!, ct);
            Guid? warehouse = await lookups.WarehouseAsync(p.WarehouseCode!, ct);
            if (item is null || warehouse is null) continue;   // a record that no longer resolves is caught by the check of the chunk
            Guid? location = p.LocationCode is null ? null : (await lookups.LocationAsync(warehouse.Value, p.LocationCode, ct)).Id;
            var (accountId, accountNo) = await lookups.InventoryAccountAsync(item, warehouse.Value, ct);
            lines.Add(new PlannedStockLine(rec.LegacyRef, item, p.ItemNo!, warehouse.Value, location, p.TrackingNo, p.ExpiryDate, p.StockStatus ?? "AVAILABLE", p.BaseQuantity!.Value, p.ValueLc!.Value,
                p.LayerDate, p.ReceiptLegacyRef, accountId, accountNo));
        }
        return lines.OrderBy(l => l.Item.ItemId).ThenBy(l => l.WarehouseId).ThenBy(l => l.TrackingNo, StringComparer.Ordinal).ThenBy(l => l.LayerDate ?? DateOnly.MinValue)
            .ThenBy(l => l.LegacyRef, StringComparer.Ordinal).ToList();
    }

    /// <summary>The STOCK chunk (13, 6.4, 7): the opening lines of the batch as STOCK_OPENING documents of at most migration_document_max_lines movements, in one transaction of the stock role.</summary>
    private async Task<ChunkFailure?> RunStockChunkAsync(Guid tenantId, CommandContext ctx, Guid batchId, int chunkNo, CancellationToken ct)
    {
        try
        {
            await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Stock, ct: ct);
            BatchRow batch = (await ReadBatchAsync(tx, tenantId, batchId, false, ct))!;
            var company = await JournalDocumentPoster.ReadCompanyAsync(tx, tenantId, batch.CompanyId, ct);
            if (company is null || company.Status != "DRAFT") return new ChunkFailure("MIGRATION.COMPANY_NOT_DRAFT");
            int maxLines;
            await using (var cmd = tx.Command("select migration_document_max_lines from core.tenant_setting where tenant_id = @t"))
            {
                cmd.Parameters.AddWithValue("t", tenantId);
                maxLines = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct) ?? 5000, CultureInfo.InvariantCulture);
            }
            // a chunk that is repeated after a failure posts nothing twice: its transaction rolled back, so the lines are still all to be posted
            var records = await ReadCurrentRecordsAsync(tx, tenantId, batchId, ct);
            var lines = await PlanStockLinesAsync(tx, tenantId, batch, records, ct);
            var stock = new StockCommands(source);
            int posted = 0, size = Math.Max(1, maxLines - 1);
            for (int from = 0; from < lines.Count; from += size)
            {
                var part = lines.Skip(from).Take(size).ToList();
                var request = new PostStockDocumentRequest(batch.CompanyId, "OPENING", batch.CutoverDate, batch.CutoverDate,
                    part.Select(l => new StockLineInput(l.LegacyRef, l.Item.ItemId, l.WarehouseId, l.Quantity, l.Item.BaseUnit, l.LocationId, null, null, null, null,
                        l.TrackingNo is null ? null : new StockTracking(l.TrackingNo, l.ExpiryDate), l.Status)).ToList(),
                    SourceDocumentRef: $"{batch.SourceSystem}:{batchId:D}");
                var opening = part.Select((l, i) => (i, new OpeningLine(l.ValueLc, l.LayerDate ?? batch.CutoverDate, l.ReceiptLegacyRef))).ToDictionary(x => x.i, x => x.Item2);
                string key = ctx.IdempotencyKey.Length > 70 ? ctx.IdempotencyKey[..70] : ctx.IdempotencyKey;
                var options = new StockPostOptions("migration-batches:commit", WriteLog: false, Commit: false, null, null, Opening: opening, AllowDraftCompany: true);
                var result = await stock.PostCoreAsync(tx, tenantId, ctx with { IdempotencyKey = $"{key}#{chunkNo}.S{posted + 1}" }, request, [], ct, options);
                if (result.Status != CommandStatus.Ok)
                    return new ChunkFailure(string.Join(",", (result.Errors ?? []).Select(e => e.Code).DefaultIfEmpty("the stock posting failed without an error")));
                StockDocumentResult doc = result.Value!;
                await using (var cmd = tx.Command(
                    "insert into core.migration_stock_document (tenant_id, batch_id, company_id, stock_document_id, journal_document_id, chunk_no) values (@t, @b, @c, @d, @j, @n)"))
                {
                    cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("b", batchId); cmd.Parameters.AddWithValue("c", batch.CompanyId); cmd.Parameters.AddWithValue("d", doc.StockDocumentId);
                    cmd.Parameters.Add(new NpgsqlParameter("j", NpgsqlDbType.Uuid) { Value = (object?)doc.JournalDocumentId ?? DBNull.Value });
                    cmd.Parameters.AddWithValue("n", chunkNo);
                    await cmd.ExecuteNonQueryAsync(ct);
                }
                foreach (StockMovementResult m in doc.Movements.Where(m => m.MovementType == "OPENING_IN"))
                {
                    await using var cmd = tx.Command(
                        "insert into core.legacy_id_map (tenant_id, source_system, entity_type, legacy_id, core_id, batch_id, mapped_by) values (@t, @s, 'STOCK_OPENING_LINE', @l, @core, @b, @by)");
                    cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("s", batch.SourceSystem); cmd.Parameters.AddWithValue("l", m.LineRef!);
                    cmd.Parameters.AddWithValue("core", $"{doc.StockDocumentId:D}/{m.LineNo}"); cmd.Parameters.AddWithValue("b", batchId); cmd.Parameters.AddWithValue("by", ctx.Actor);
                    await cmd.ExecuteNonQueryAsync(ct);
                }
                posted++;
            }
            await using (var cmd = tx.Command(
                "update core.migration_commit_chunk set status = 'DONE', document_count = @n, started_at = coalesce(started_at, now()), completed_at = now(), failure_codes = null where tenant_id = @t and batch_id = @b and chunk_no = @c"))
            {
                cmd.Parameters.AddWithValue("n", posted); cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("b", batchId); cmd.Parameters.AddWithValue("c", chunkNo);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);   // the deferred checks: balance per journal, chains, movement counts
            return null;
        }
        catch (PostgresException ex) when (ex.SqlState is not (PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure))
        {
            return new ChunkFailure("DB." + ex.SqlState + ": " + ex.MessageText);
        }
    }

    /// <summary>The stock documents of a batch that are still posted, newest first (the rollback reverses them, 13, 7).</summary>
    private static async Task<List<Guid>> ReadPostedStockDocumentsAsync(TenantTransaction tx, Guid tenantId, Guid batchId, CancellationToken ct)
    {
        var ids = new List<Guid>();
        await using var cmd = tx.Command(
            "select s.stock_document_id from core.migration_stock_document l join core.stock_document s on s.tenant_id = l.tenant_id and s.company_id = l.company_id and s.stock_document_id = l.stock_document_id " +
            "where l.tenant_id = @t and l.batch_id = @b and s.status = 'posted' order by s.chain_seq desc");
        cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("b", batchId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) ids.Add(r.GetGuid(0));
        return ids;
    }

    /// <summary>One stock document of a batch reversed by the rollback: the mirror stock document and its journal, in one transaction of the stock role.</summary>
    private async Task<ChunkFailure?> ReverseBatchStockDocumentAsync(Guid tenantId, CommandContext ctx, Guid companyId, Guid batchId, Guid stockDocumentId, int no, CancellationToken ct)
    {
        try
        {
            await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Stock, ct: ct);
            string key = ctx.IdempotencyKey.Length > 70 ? ctx.IdempotencyKey[..70] : ctx.IdempotencyKey;
            var options = new StockReverseOptions("migration-batches:rollback", WriteLog: false, Commit: true, AllowDerived: false, null, AllowOpening: true, AllowDraftCompany: true);
            var result = await new StockCommands(source).ReverseCoreAsync(tx, tenantId, ctx with { IdempotencyKey = $"{key}#RS{no}" }, companyId, stockDocumentId, "CORRECTION", null, [], ct, options);
            return result.Status == CommandStatus.Ok ? null : new ChunkFailure(string.Join(",", (result.Errors ?? []).Select(e => e.Code).DefaultIfEmpty("the stock reversal failed without an error")));
        }
        catch (PostgresException ex) when (ex.SqlState is not (PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure))
        {
            return new ChunkFailure("DB." + ex.SqlState + ": " + ex.MessageText);
        }
    }
}
