using System.Globalization;
using System.Text.Json;
using FinanceCore.Core.Commands;
using FinanceCore.Core.Hashing;
using FinanceCore.Core.Masters;
using FinanceCore.Core.Posting;
using Npgsql;
using NpgsqlTypes;

namespace FinanceCore.Data;

/// <summary>
/// Returns of dropship confirmations (11, 5.4, 5.6), first slice: a line of sales-returns:post or purchase-returns:post names the confirmation it returns (the line has no delivery or receipt line and
/// the return no stock document). The sales return carries the derived DROPSHIP_COST journal (Dr DROPSHIP_CLEARING as a GL open item, Cr COGS, at the share of the value of the confirmation that the
/// quantity is), whose detail_digest is the row hash of the return; the purchase return is a record of the goods that went back to the supplier and posts nothing. Both are nodes of the FULFILMENT chain
/// and each side is capped by the confirmed quantity less what that side has returned. The reversal inserts a mirror return (and, for the sales side, reverses the journal through the reverser).
/// Not built: the pair rule of 5.6 (a reversal of one side reverses the other), the automatic clearing of the debit item against the credit of the confirmation, the credit note by return.
/// </summary>
public sealed partial class ReturnCommands
{
    private sealed record DConf(
        Guid Id, Guid OrderId, int OrderLineNo, Guid Item, decimal Base, decimal Value, Guid Party, string Status, bool IsMirror, string Currency, decimal ValueTc, Guid? Journal = null, decimal ValueGc = 0m, decimal? ValueRc = null);

    private sealed record DWork(int Index, In Input, DConf Conf, decimal BaseQty, decimal Value, Guid CogsAccount, Guid ClearingAccount, decimal ValueTc = 0m, decimal ValueGc = 0m, decimal? ValueRc = null);

    private static Dictionary<string, object?> DLineRow(Guid tenantId, Guid companyId, Guid documentId, int lineNo, DWork w, decimal sign) => new()
    {
        ["tenant_id"] = tenantId, ["company_id"] = companyId, ["document_id"] = documentId, ["line_no"] = lineNo, ["source_document_id"] = w.Conf.Id, ["source_line_no"] = 1L, ["order_id"] = w.Conf.OrderId,
        ["order_line_no"] = (long)w.Conf.OrderLineNo, ["item_id"] = w.Conf.Item, ["quantity"] = sign * w.Input.Quantity, ["unit_code"] = w.Input.UnitCode, ["base_quantity"] = sign * w.BaseQty,
        ["reason_code"] = w.Input.ReasonCode, ["disposition"] = "AVAILABLE", ["warehouse_id"] = null, ["location_id"] = null, ["tracking_id"] = null, ["stock_status"] = "AVAILABLE",
        ["stock_document_line_no"] = null, ["value_lc"] = sign * w.Value, ["dropship_confirmation_id"] = w.Conf.Id
    };

    private static Dictionary<string, object?> DBody(
        Kind kind, Guid id, Guid seriesId, int fiscalYear, long sequenceNo, string number, DateOnly date, Guid party, Guid? journalId, Guid? reversalOf, string? reason, CommandContext ctx, DateTime at,
        string? sourceRef, string command, int lineCount, byte[] lineDigest) => new()
    {
        ["document_id"] = id, ["document_type"] = kind.DocumentType, ["number_series_id"] = seriesId, ["fiscal_year"] = fiscalYear, ["sequence_no"] = sequenceNo, ["document_number"] = number,
        ["document_date"] = date, ["partner_id"] = party, ["warehouse_id"] = null, ["reference_1"] = null, ["reference_2"] = null, ["stock_document_id"] = journalId, ["reversal_of_id"] = reversalOf,
        ["reason_code"] = reason, ["origin"] = "LIVE", ["migration_batch_id"] = null, ["source_system"] = ctx.SourceSystem, ["source_document_ref"] = sourceRef, ["posted_at"] = at,
        ["idempotency_key"] = ctx.IdempotencyKey, ["command_name"] = command, ["posted_by"] = ctx.Actor, ["correlation_id"] = ctx.CorrelationId, ["line_count"] = lineCount, ["line_digest"] = lineDigest,
        ["hash_version"] = FulfilmentHash2.Version
    };

    private async Task<CommandResult<FulfilmentResult>> PostDropshipCoreAsync(
        TenantTransaction tx, Kind kind, Guid tenantId, CommandContext ctx, Guid companyId, DateOnly date, string? sourceRef, Guid? pairedReturnId, List<In> lines, byte[] fingerprint, CancellationToken ct)
    {
        var errors = new List<CommandError>();
        var confs = new Dictionary<Guid, DConf>();
        for (int i = 0; i < lines.Count; i++)
        {
            Guid id = lines[i].ConfirmationId!.Value;
            await using var cmd = tx.Command(
                $"select {(kind.Sales ? "sales_order_id, sales_order_line_no, customer_partner_id" : "purchase_order_id, purchase_order_line_no, supplier_partner_id")}, item_id, base_quantity, value_lc, status, reversal_of_confirmation_id is not null, " +
                "(select d.transaction_currency from core.journal_document d where d.tenant_id = x.tenant_id and d.document_id = x.journal_document_id), " +
                "(select sum(l.amount_tc) from core.journal_line l where l.tenant_id = x.tenant_id and l.document_id = x.journal_document_id and l.amount_tc > 0), x.journal_document_id, " +
                "(select sum(l.amount_gc) from core.journal_line l where l.tenant_id = x.tenant_id and l.document_id = x.journal_document_id and l.amount_tc > 0), " +
                "(select sum(l.amount_rc) from core.journal_line l where l.tenant_id = x.tenant_id and l.document_id = x.journal_document_id and l.amount_tc > 0) " +
                "from core.dropship_confirmation x where x.tenant_id = @t and x.company_id = @c and x.dropship_confirmation_id = @i");
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("i", id);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) { errors.Add(Error("CONFIG.INVALID_REFERENCE", "P2", $"/lines/{i}/dropship_confirmation_id", ("confirmation_id", id))); continue; }
            var c = new DConf(id, r.GetGuid(0), r.GetInt32(1), r.GetGuid(3), r.GetDecimal(4), r.GetDecimal(5), r.GetGuid(2), r.GetString(6), r.GetBoolean(7), r.IsDBNull(8) ? "" : r.GetString(8).Trim(), r.IsDBNull(9) ? 0m : r.GetDecimal(9), r.IsDBNull(10) ? null : r.GetGuid(10), r.IsDBNull(11) ? 0m : r.GetDecimal(11), r.IsDBNull(12) ? null : r.GetDecimal(12));
            if (c.Status != "posted" || c.IsMirror) errors.Add(Error("CONFIG.INVALID_REFERENCE", "P2", $"/lines/{i}/dropship_confirmation_id", ("reason", "a posted confirmation that is not a reversal")));
            else confs[id] = c;
        }
        if (errors.Count > 0) return CommandResult<FulfilmentResult>.Rejected(errors);
        var parties = confs.Values.Select(c => c.Party).Distinct().ToList();
        if (parties.Count != 1) return Reject(Error("SCHEMA.INVALID_VALUE", "P2", "/lines", ("reason", "the lines of one return belong to one " + (kind.Sales ? "customer" : "supplier"))));
        Guid party = parties[0];
        await using (var cmd = tx.Command("select restriction_status from core.business_partner where tenant_id = @t and partner_id = @p"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("p", party);
            if (await cmd.ExecuteScalarAsync(ct) as string == "RESTRICTED") return Reject(Error("MASTER.PARTNER_RESTRICTED", "P2", "/lines", ("partner_id", party)));
        }

        // position 1 of the lock order: the order rows, sorted; the returnable quantities are read under this lock
        await using (var cmd = tx.Command(
            $"select {kind.Order.IdColumn} from core.{kind.Order.HeaderTable} where tenant_id = @t and company_id = @c and {kind.Order.IdColumn} = any(@ids) order by {kind.Order.IdColumn} for update"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("ids", confs.Values.Select(c => c.OrderId).Distinct().Order().ToArray());
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) { }
        }
        var company = (await JournalDocumentPoster.ReadCompanyAsync(tx, tenantId, companyId, ct))!;
        int lcScale = 2;
        await using (var cmd = tx.Command("select minor_units from platform.ref_currency where currency_code = @c"))
        {
            cmd.Parameters.AddWithValue("c", company.LocalCurrency);
            lcScale = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct) ?? 2, CultureInfo.InvariantCulture);
        }
        string? groupCurrency = kind.Sales ? await ClearingPoster.ReadGroupCurrencyAsync(tx, tenantId, companyId, date, ct) : null;
        int groupScale = groupCurrency is null ? 2 : await DropshipCommands.ScaleAsync(tx, groupCurrency, ct);
        int reportingScale = company.ReportingCurrency is null ? 2 : await DropshipCommands.ScaleAsync(tx, company.ReportingCurrency, ct);
        var work = new List<DWork>();
        for (int i = 0; i < lines.Count; i++)
        {
            In l = lines[i];
            string p = $"/lines/{i}";
            DConf c = confs[l.ConfirmationId!.Value];
            if (l.Disposition is not (null or "AVAILABLE")) { errors.Add(Error("LIMIT.RETURN_DISPOSITION_NOT_BUILT", "P2", p + "/disposition", ("disposition", l.Disposition))); continue; }
            string baseUnit; int scale; Guid itemGroup;
            await using (var cmd = tx.Command("select base_unit, quantity_scale, item_group_id from core.item where tenant_id = @t and item_id = @i"))
            {
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("i", c.Item);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                await r.ReadAsync(ct);
                baseUnit = r.GetString(0).Trim(); scale = r.GetInt16(1); itemGroup = r.GetGuid(2);
            }
            decimal? factor = await OrderCommands.FactorAsync(tx, tenantId, c.Item, l.UnitCode, baseUnit, ct);
            if (factor is null) { errors.Add(Error("INVENTORY.UNIT_CONVERSION_MISSING", "P2", p + "/unit_code", ("item_id", c.Item), ("unit_code", l.UnitCode))); continue; }
            decimal baseQty = l.Quantity * factor.Value;
            if (Math.Round(baseQty, scale) != baseQty) { errors.Add(Error("INVENTORY.QUANTITY_SCALE_EXCEEDED", "P1", p + "/quantity", ("base_quantity", baseQty), ("quantity_scale", scale))); continue; }
            decimal returned, takenValue;
            await using (var cmd = tx.Command($"select coalesce(sum(base_quantity), 0), coalesce(sum(value_lc), 0) from core.{kind.Line} where tenant_id = @t and company_id = @c and dropship_confirmation_id = @i"))
            {
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("i", c.Id);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                await r.ReadAsync(ct);
                returned = r.GetDecimal(0); takenValue = r.GetDecimal(1);
            }
            decimal returnable = Math.Max(0m, c.Base - returned);
            if (baseQty > returnable) { errors.Add(Error("ORDER.RETURN_EXCEEDS_DELIVERED", "P4", p + "/quantity", ("base_quantity", baseQty), ("returnable", returnable), ("returned", returned))); continue; }
            // the value is the share of the value of the confirmation, the return that completes it takes what is left (5.4)
            decimal value = returned + baseQty == c.Base ? c.Value - takenValue : Math.Round(c.Value * baseQty / c.Base, lcScale, MidpointRounding.AwayFromZero);
            // a confirmation in a foreign currency (13.2cb): the journal of the return is in that currency, the transaction value is the cumulative share (the return that completes the confirmation takes the rest),
            // the local value stays the book value of the confirmation
            decimal valueTc = value;
            if (c.Currency != "" && c.Currency != company.LocalCurrency)
            {
                int tcScale = await DropshipCommands.ScaleAsync(tx, c.Currency, ct);
                decimal Cumulative(decimal quantity) => quantity == c.Base ? c.ValueTc : Math.Round(c.ValueTc * quantity / c.Base, tcScale, MidpointRounding.AwayFromZero);
                valueTc = Cumulative(returned + baseQty) - Cumulative(returned);
            }
            // the group and reporting amounts are the cumulative share of those of the confirmation, so that the debit item of the return clears against its credit item in every currency
            decimal valueGc = 0m; decimal? valueRc = null;
            if (kind.Sales && groupCurrency is not null)
            {
                decimal CumG(decimal quantity) => quantity == c.Base ? c.ValueGc : Math.Round(c.ValueGc * quantity / c.Base, groupScale, MidpointRounding.AwayFromZero);
                valueGc = CumG(returned + baseQty) - CumG(returned);
                if (c.ValueRc is { } confirmationRc && company.ReportingCurrency is not null)
                {
                    decimal CumR(decimal quantity) => quantity == c.Base ? confirmationRc : Math.Round(confirmationRc * quantity / c.Base, reportingScale, MidpointRounding.AwayFromZero);
                    valueRc = CumR(returned + baseQty) - CumR(returned);
                }
            }
            Guid cogs = Guid.Empty, clearing = Guid.Empty;
            if (kind.Sales)
            {
                var a1 = await AccountDeterminationResolver.ResolveAsync(tx, tenantId, companyId, "COGS", itemGroup, null, null, c.Item, date, ct);
                var a2 = await AccountDeterminationResolver.ResolveAsync(tx, tenantId, companyId, "DROPSHIP_CLEARING", itemGroup, null, null, c.Item, date, ct);
                if (a1 is null || a2 is null) { errors.Add(Error("INVENTORY.ACCOUNT_DETERMINATION_MISSING", "P5", p, ("role_code", a1 is null ? "COGS" : "DROPSHIP_CLEARING"), ("item_id", c.Item))); continue; }
                cogs = a1.AccountId; clearing = a2.AccountId;
            }
            work.Add(new DWork(i, l, c, baseQty, value, cogs, clearing, valueTc, valueGc, valueRc));
        }
        if (errors.Count > 0) return CommandResult<FulfilmentResult>.Rejected(errors);

        // the pair (11, 5.6, 13.2cf): the return of the other side that this return completes, posted, not reversed, not in a pair, with the same confirmations and quantities
        if (pairedReturnId is { } other)
        {
            Kind otherKind = kind.Sales ? PurchaseKind : SalesKind;
            string? otherStatus = null; bool otherMirror = false;
            await using (var cmd = tx.Command($"select status, reversal_of_return_id is not null from core.{otherKind.Header} where tenant_id = @t and company_id = @c and return_id = @i for update"))
            {
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("i", other);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                if (await r.ReadAsync(ct)) { otherStatus = r.GetString(0); otherMirror = r.GetBoolean(1); }
            }
            if (otherStatus != "posted" || otherMirror) return Reject(Error("CONFIG.INVALID_REFERENCE", "P2", "/paired_return_id", ("reason", "a posted " + (kind.Sales ? "purchase" : "sales") + " return that is not a reversal")));
            await using (var cmd = tx.Command("select exists (select 1 from core.dropship_return_pair where tenant_id = @t and company_id = @c and (sales_return_id = @i or purchase_return_id = @i))"))
            {
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("i", other);
                if ((bool)(await cmd.ExecuteScalarAsync(ct))!) return Reject(Error("SCHEMA.INVALID_VALUE", "P2", "/paired_return_id", ("reason", "the return is in a pair already")));
            }
            var theirs = new Dictionary<Guid, decimal>();
            await using (var cmd = tx.Command($"select dropship_confirmation_id, base_quantity from core.{otherKind.Line} where tenant_id = @t and company_id = @c and return_id = @i and dropship_confirmation_id is not null"))
            {
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("i", other);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) theirs[r.GetGuid(0)] = r.GetDecimal(1);
            }
            var ours = work.ToDictionary(w => w.Conf.Id, w => w.BaseQty);
            if (theirs.Count != ours.Count || ours.Any(o => !theirs.TryGetValue(o.Key, out decimal q) || q != o.Value))
                return Reject(Error("SCHEMA.INVALID_VALUE", "P2", "/paired_return_id", ("reason", "the pair returns the same confirmations in the same quantities")));
        }

        int fiscalYear;
        await using (var cmd = tx.Command("select fiscal_year from core.fiscal_year where tenant_id = @t and company_id = @c and start_date <= @d and end_date >= @d"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("d", date);
            if (await cmd.ExecuteScalarAsync(ct) is not int year) return Reject(Error("SYSTEM.FISCAL_YEAR_MISSING", "P2", "/date", ("date", date)));
            fiscalYear = year;
        }
        Guid ledger = await ClearingPoster.ReadDefaultLedgerAsync(tx, tenantId, companyId, ct) ?? Guid.Empty;
        var series = await JournalDocumentPoster.ReadSeriesAsync(tx, tenantId, companyId, kind.SeriesType, date, ledger, ct);
        if (series is null) return Reject(Error("SERIES.NO_ASSIGNMENT", "P2", "/date", ("document_type", kind.SeriesType), ("posting_date", date)));
        long? last = await ClearingPoster.LockCounterAsync(tx, tenantId, companyId, series.SeriesId, fiscalYear, ct);
        if (last is null) return Reject(Error("LIMIT.NUMBER_COUNTER_MISSING", "P7", "/date", ("series_code", series.SeriesCode), ("fiscal_year", fiscalYear)));
        long sequenceNo = last.Value + 1;
        await using (var cmd = tx.Command("update core.number_range_counter set last_number = @n, updated_at = now() where tenant_id = @t and company_id = @c and series_id = @s and fiscal_year = @y"))
        {
            cmd.Parameters.AddWithValue("n", sequenceNo); cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId);
            cmd.Parameters.AddWithValue("s", series.SeriesId); cmd.Parameters.AddWithValue("y", fiscalYear);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        string number = PostingRules.FormatNumber(series.Prefix, series.IncludeFiscalYear, series.Separator, series.NumberLength, fiscalYear, sequenceNo);
        Guid documentId = Guid.NewGuid(), journalId = kind.Sales ? Guid.NewGuid() : Guid.Empty;
        DateTime at = Now();
        long chainSeq = 0; byte[] prev = [], rowHash = [], lineDigest = [];
        var lineRows = work.Select((w, k) => DLineRow(tenantId, companyId, documentId, k + 1, w, 1m)).ToList();

        (long Seq, byte[] Hash) clearingHead = (0, []);
        async Task<byte[]?> BuildNodeAsync()
        {
            // lock order of 11, 9: the CLEARING head (the debit item of the return is cleared against the confirmation) before the FULFILMENT head
            if (kind.Sales) { (long cs, byte[] ch, _) = await CommandSupport.LockOrCreateHeadAsync(tx, tenantId, companyId, ClearingHash2.ChainType, "", LedgerHash2.Genesis(tenantId, companyId, ClearingHash2.ChainType, ""), ct); clearingHead = (cs, ch); }
            (long seq, byte[] hash, _) = await CommandSupport.LockOrCreateHeadAsync(tx, tenantId, companyId, FulfilmentHash2.ChainType, "", LedgerHash2.Genesis(tenantId, companyId, FulfilmentHash2.ChainType, ""), ct);
            chainSeq = seq + 1; prev = hash;
            lineDigest = FulfilmentHash2.ReturnLineDigest(lineRows);
            var body = DBody(kind, documentId, series.SeriesId, fiscalYear, sequenceNo, number, date, party, kind.Sales ? journalId : null, null, null, ctx, at, sourceRef, kind.Command, lineRows.Count, lineDigest);
            rowHash = FulfilmentHash2.RowHash(tenantId, companyId, chainSeq, prev, body);
            return rowHash;
        }

        async Task InsertAsync(TenantTransaction t, Guid? journal)
        {
            await using (var cmd = t.Command(
                $"insert into core.{kind.Header} (tenant_id, company_id, return_id, return_number, number_series_id, fiscal_year, sequence_no, return_date, {kind.PartyColumn}, journal_document_id, source_system, source_document_ref, " +
                "posted_at, posted_by, correlation_id, idempotency_key, line_count, chain_seq, prev_hash, row_hash, line_digest, hash_version) values (@t, @c, @id, @num, @s, @fy, @seq, @d, @party, @j, @src, @ref, @at, @by, " +
                "@corr, @key, @n, @cs, @prev, @row, @ld, 2)"))
            {
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("id", documentId); cmd.Parameters.AddWithValue("num", number);
                cmd.Parameters.AddWithValue("s", series.SeriesId); cmd.Parameters.AddWithValue("fy", fiscalYear); cmd.Parameters.AddWithValue("seq", sequenceNo); cmd.Parameters.AddWithValue("d", date);
                cmd.Parameters.AddWithValue("party", party); cmd.Parameters.AddWithValue("src", ctx.SourceSystem); cmd.Parameters.AddWithValue("by", ctx.Actor); cmd.Parameters.AddWithValue("corr", ctx.CorrelationId);
                cmd.Parameters.AddWithValue("key", ctx.IdempotencyKey); cmd.Parameters.AddWithValue("n", lineRows.Count); cmd.Parameters.AddWithValue("cs", chainSeq); cmd.Parameters.AddWithValue("prev", prev);
                cmd.Parameters.AddWithValue("row", rowHash); cmd.Parameters.AddWithValue("ld", lineDigest);
                cmd.Parameters.Add(new NpgsqlParameter("j", NpgsqlDbType.Uuid) { Value = (object?)journal ?? DBNull.Value });
                cmd.Parameters.Add(new NpgsqlParameter("ref", NpgsqlDbType.Text) { Value = (object?)sourceRef ?? DBNull.Value });
                cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = at });
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await InsertDropshipLinesAsync(t, kind, tenantId, companyId, documentId, lineRows, ct);
            if (pairedReturnId is { } partner)
            {
                await using var pairCmd = t.Command("insert into core.dropship_return_pair (tenant_id, company_id, sales_return_id, purchase_return_id, created_by) values (@t, @c, @s, @p, @by)");
                pairCmd.Parameters.AddWithValue("t", tenantId); pairCmd.Parameters.AddWithValue("c", companyId); pairCmd.Parameters.AddWithValue("s", kind.Sales ? documentId : partner);
                pairCmd.Parameters.AddWithValue("p", kind.Sales ? partner : documentId); pairCmd.Parameters.AddWithValue("by", ctx.Actor);
                await pairCmd.ExecuteNonQueryAsync(ct);
            }
            await ClearingPoster.MoveHeadAsync(t, tenantId, companyId, FulfilmentHash2.ChainType, "", chainSeq, rowHash, FulfilmentHash2.Version, ct);
            await CommandSupport.WriteOutboxAsync(t, tenantId, companyId, ctx, "return.posted", kind.Sales ? "SALES_RETURN" : "PURCHASE_RETURN", $"{companyId:D}/{documentId:D}", "POSTED", at, isAudit: true,
                JsonSerializer.Serialize(new Dictionary<string, object?> { ["chain_type"] = "FULFILMENT", ["scope"] = "", ["chain_seq"] = chainSeq, ["row_hash"] = Canonical.FormatHex32(rowHash) }),
                JsonSerializer.Serialize(new Dictionary<string, object?> { ["number"] = number, ["partner_id"] = party, ["lines"] = lineRows.Count, ["journal_document_id"] = journal }), ct);
        }

        Guid? journalOut = null;
        if (kind.Sales)
        {
            var journalLines = new List<RequestLine>();
            var localAmounts = new Dictionary<string, decimal>();
            var groupAmounts = new Dictionary<string, (decimal Gc, decimal? Rc)>();
            // one currency per return (the lines of a return belong to one customer, but their confirmations may differ in currency)
            var currencies = work.Select(w => w.Conf.Currency is "" ? company.LocalCurrency : w.Conf.Currency).Distinct().ToList();
            if (currencies.Count != 1) return Reject(Error("SCHEMA.INVALID_VALUE", "P2", "/lines", ("reason", "the confirmations of one return are in one currency"), ("currencies", string.Join(",", currencies))));
            string journalCurrency = currencies[0];
            foreach (DWork w in work)
            {
                journalLines.Add(new RequestLine($"C{w.Index}", w.ClearingAccount, w.ValueTc, OpenItem: new OpenItemRequest(null, date)));
                journalLines.Add(new RequestLine($"G{w.Index}", w.CogsAccount, -w.ValueTc));
                // the book value of the confirmation, whatever the rate of the return date
                if (journalCurrency != company.LocalCurrency) { localAmounts[$"C{w.Index}"] = w.Value; localAmounts[$"G{w.Index}"] = -w.Value; }
                if (groupCurrency is not null) { groupAmounts[$"C{w.Index}"] = (w.ValueGc, w.ValueRc); groupAmounts[$"G{w.Index}"] = (-w.ValueGc, -w.ValueRc); }
            }
            var journal = new PostJournalDocumentRequest(companyId, null, "DROPSHIP_COST", date, date, journalCurrency, null, null, sourceRef, journalLines, null);
            var embedding = new JournalDocumentPoster.PostEmbedding(kind.Command, "ORDER", null, null, WriteLog: false, Commit: false, async (t, posted, _) => { await InsertAsync(t, posted.DocumentId); await ClearDropshipReturnAsync(t, tenantId, companyId, ctx, kind.Command, work, posted, date, clearingHead.Seq, clearingHead.Hash, ct); }, journalId, _ => BuildNodeAsync(),
                LocalAmounts: localAmounts.Count > 0 ? localAmounts : null, GroupAmounts: groupAmounts.Count > 0 ? groupAmounts : null);
            CommandContext journalCtx = ctx with { IdempotencyKey = (ctx.IdempotencyKey.Length > 90 ? ctx.IdempotencyKey[..90] : ctx.IdempotencyKey) + "#J" };
            var postedJournal = await new JournalDocumentPoster(source).PostCoreAsync(tx, tenantId, journalCtx, journal, fingerprint, embedding, ct);
            if (postedJournal.Status != CommandStatus.Ok) return CommandResult<FulfilmentResult>.Rejected(postedJournal.Errors.ToList());
            journalOut = postedJournal.Value!.DocumentId;
        }
        else
        {
            await BuildNodeAsync();
            await InsertAsync(tx, null);
        }
        Guid logId = await CommandSupport.WriteLogAsync(tx, tenantId, companyId, ctx, kind.Command, fingerprint, kind.Sales ? "SALES_RETURN" : "PURCHASE_RETURN", documentId, ct);
        FulfilmentResult result = await LoadDropshipAsync(tx, kind, tenantId, companyId, documentId, ct);
        result = result with { Lines = result.Lines.Select(l => l with { LineRef = work[l.LineNo - 1].Input.LineRef }).ToList() };
        await tx.CommitAsync(ct);   // the deferred checks: the chains, the journal, the outbox position
        return CommandResult<FulfilmentResult>.Ok(result, logId);
    }

    /// <summary>
    /// The debit item of a sales return of a dropship confirmation (Dr DROPSHIP_CLEARING) is cleared against the credit item of the confirmation when that item still holds the share (13.2cc): one clearing of
    /// method AUTO_MATCH per return line, the items net to zero in every currency because the return takes the transaction, local, group and reporting share of the confirmation. When the supplier invoice
    /// has cleared the credit item already, the debit item stays open for a credit note.
    /// </summary>
    private static async Task ClearDropshipReturnAsync(
        TenantTransaction t, Guid tenantId, Guid companyId, CommandContext ctx, string command, List<DWork> work, PostedDocument journal, DateOnly date, long headSeq, byte[] headHash, CancellationToken ct)
    {
        var debits = journal.Lines.Where(l => l.AmountTc > 0m).OrderBy(l => l.LineNo).ToList();
        int number = 0;
        for (int k = 0; k < work.Count; k++)
        {
            DWork w = work[k];
            if (w.Conf.Journal is not { } confirmationJournal) continue;
            PostedLine debit = debits[k];
            // the credit item of the confirmation, locked: its amounts less the cleared amounts must hold the share in every currency
            int line; decimal tc, lc, gc, cTc, cLc, cGc; decimal? rc, cRc;
            await using (var cmd = t.Command(
                "select l.line_no, l.amount_tc, l.amount_lc, l.amount_gc, l.amount_rc, oi.cleared_amount_tc, oi.cleared_amount_lc, oi.cleared_amount_gc, oi.cleared_amount_rc from core.journal_line_open_item oi " +
                "join core.journal_line l on l.tenant_id = oi.tenant_id and l.company_id = oi.company_id and l.document_id = oi.document_id and l.line_no = oi.line_no " +
                "where oi.tenant_id = @t and oi.company_id = @c and oi.document_id = @d and l.account_id = @a and l.amount_tc < 0 for update of oi"))
            {
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("d", confirmationJournal); cmd.Parameters.AddWithValue("a", w.ClearingAccount);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct)) continue;
                line = r.GetInt32(0); tc = r.GetDecimal(1); lc = r.GetDecimal(2); gc = r.GetDecimal(3); rc = r.IsDBNull(4) ? null : r.GetDecimal(4);
                cTc = r.GetDecimal(5); cLc = r.GetDecimal(6); cGc = r.GetDecimal(7); cRc = r.IsDBNull(8) ? null : r.GetDecimal(8);
            }
            // the credit amounts are negative and so are the cleared amounts of the item: what is left is the line amount less the cleared amount
            if (-(tc - cTc) < debit.AmountTc || -(lc - cLc) < debit.AmountLc || -(gc - cGc) < debit.AmountGc || (rc is not null && debit.AmountRc is { } dr && -(rc.Value - (cRc ?? 0m)) < dr)) continue;
            number++;
            Guid clearingId = Guid.NewGuid();
            DateTime at = Now();
            long seq = headSeq + 1;
            string baseKey = ctx.IdempotencyKey.Length > 90 ? ctx.IdempotencyKey[..90] : ctx.IdempotencyKey;
            CommandContext cctx = ctx with { IdempotencyKey = $"{baseKey}#K{number}" };
            string matchingRef = journal.DocumentId.ToString("D");
            var items = new List<(Guid Doc, int Line, decimal Tc, decimal Lc, decimal Gc, decimal? Rc)>
            {
                (journal.DocumentId, debit.LineNo, debit.AmountTc, debit.AmountLc, debit.AmountGc, debit.AmountRc),
                (confirmationJournal, line, -debit.AmountTc, -debit.AmountLc, -debit.AmountGc, debit.AmountRc is null ? null : -debit.AmountRc)
            };
            var body = new Dictionary<string, object?>
            {
                ["clearing_id"] = clearingId, ["clearing_type"] = "CLEAR", ["clearing_date"] = date, ["fiscal_year"] = journal.FiscalYear, ["fiscal_period"] = journal.FiscalPeriod, ["cleared_at"] = at,
                ["account_id"] = w.ClearingAccount, ["partner_id"] = null, ["document_id"] = null, ["reset_of_clearing_id"] = null, ["clearing_method"] = "AUTO_MATCH", ["matching_ref"] = matchingRef,
                ["source_system"] = ctx.SourceSystem, ["idempotency_key"] = cctx.IdempotencyKey, ["command_name"] = command, ["cleared_by"] = ctx.Actor, ["correlation_id"] = ctx.CorrelationId
            };
            var itemRows = items.Select((i, n) => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
            {
                ["tenant_id"] = tenantId, ["company_id"] = companyId, ["clearing_id"] = clearingId, ["item_no"] = n + 1, ["clearing_date"] = date, ["open_item_document_id"] = i.Doc, ["open_item_line_no"] = i.Line,
                ["currency_tc"] = journal.TransactionCurrency, ["cleared_amount_tc"] = i.Tc, ["cleared_amount_lc"] = i.Lc, ["cleared_amount_gc"] = i.Gc, ["cleared_amount_rc"] = i.Rc
            }).ToList();
            byte[] rowHash = ClearingHash2.RowHash(tenantId, companyId, seq, headHash, body, ClearingHash2.ItemsDigest(itemRows), null);
            var synthetic = new PostClearingRequest(companyId, w.ClearingAccount, null, date, "AUTO_MATCH", matchingRef, null, []);
            await ClearingPoster.InsertClearingAsync(t, tenantId, synthetic, cctx, clearingId, null, seq, journal.FiscalYear, journal.FiscalPeriod, at, headHash, rowHash, "CLEAR", null, command, ct);
            for (int n = 0; n < items.Count; n++)
                await ClearingPoster.InsertItemAsync(t, tenantId, synthetic, clearingId, n + 1, items[n].Doc, items[n].Line, journal.TransactionCurrency, items[n].Tc, items[n].Lc, items[n].Gc, items[n].Rc, ct);
            await ClearingPoster.UpdateOpenItemAsync(t, tenantId, companyId, journal.DocumentId, debit.LineNo, clearingId, "CLEARED", debit.AmountTc, debit.AmountLc, debit.AmountGc, debit.AmountRc, ct);
            decimal nTc = cTc - debit.AmountTc, nLc = cLc - debit.AmountLc, nGc = cGc - debit.AmountGc; decimal? nRc = rc is null ? null : (cRc ?? 0m) - (debit.AmountRc ?? 0m);
            await ClearingPoster.UpdateOpenItemAsync(t, tenantId, companyId, confirmationJournal, line, clearingId, nTc == tc && nLc == lc ? "CLEARED" : "PARTIAL", nTc, nLc, nGc, nRc, ct);
            await ClearingPoster.MoveHeadAsync(t, tenantId, companyId, ClearingHash2.ChainType, "", seq, rowHash, ClearingHash2.Version, ct);
            await CommandSupport.WriteOutboxAsync(t, tenantId, companyId, ctx, "clearing.posted", "CLEARING", $"{companyId:D}/{clearingId:D}", "POSTED", at, isAudit: true,
                JsonSerializer.Serialize(new Dictionary<string, object?> { ["chain_type"] = "CLEARING", ["scope"] = "", ["chain_seq"] = seq, ["row_hash"] = Canonical.FormatHex32(rowHash) }),
                JsonSerializer.Serialize(new Dictionary<string, object?> { ["clearing_id"] = clearingId, ["partner_id"] = null, ["account_id"] = w.ClearingAccount, ["items"] = items.Count }), ct);
            headSeq = seq; headHash = rowHash;
        }
    }

    private static async Task InsertDropshipLinesAsync(TenantTransaction t, Kind kind, Guid tenantId, Guid companyId, Guid documentId, List<Dictionary<string, object?>> lineRows, CancellationToken ct)
    {
        foreach (var row in lineRows)
        {
            await using var cmd = t.Command(
                $"insert into core.{kind.Line} (tenant_id, company_id, return_id, line_no, {kind.SourceOrderId}, {kind.SourceOrderLine}, item_id, quantity, unit_code, base_quantity, reason_code, disposition, " +
                "stock_status, value_lc, dropship_confirmation_id) values (@t, @c, @id, @n, @o, @ol, @i, @q, @u, @bq, @rc, 'AVAILABLE', 'AVAILABLE', @v, @dc)");
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("id", documentId); cmd.Parameters.AddWithValue("n", Convert.ToInt32(row["line_no"], CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("o", row["order_id"]!); cmd.Parameters.AddWithValue("ol", Convert.ToInt32(row["order_line_no"], CultureInfo.InvariantCulture)); cmd.Parameters.AddWithValue("i", row["item_id"]!);
            cmd.Parameters.AddWithValue("q", row["quantity"]!); cmd.Parameters.AddWithValue("u", row["unit_code"]!); cmd.Parameters.AddWithValue("bq", row["base_quantity"]!); cmd.Parameters.AddWithValue("rc", row["reason_code"]!);
            cmd.Parameters.AddWithValue("v", row["value_lc"]!); cmd.Parameters.AddWithValue("dc", row["dropship_confirmation_id"]!);
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    private static async Task<FulfilmentResult> LoadAnyAsync(TenantTransaction tx, Kind kind, Guid tenantId, Guid companyId, Guid id, CancellationToken ct)
    {
        await using (var cmd = tx.Command($"select exists (select 1 from core.{kind.Line} where tenant_id = @t and company_id = @c and return_id = @i and dropship_confirmation_id is not null)"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("i", id);
            if ((bool)(await cmd.ExecuteScalarAsync(ct))!) return await LoadDropshipAsync(tx, kind, tenantId, companyId, id, ct);
        }
        return await LoadAsync(tx, kind, tenantId, companyId, id, null, ct);
    }

    private static async Task<FulfilmentResult> LoadDropshipAsync(TenantTransaction tx, Kind kind, Guid tenantId, Guid companyId, Guid id, CancellationToken ct)
    {
        string number; long seq; byte[] hash; Guid? journal;
        await using (var cmd = tx.Command($"select return_number, chain_seq, row_hash, journal_document_id from core.{kind.Header} where tenant_id = @t and company_id = @c and return_id = @i"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("i", id);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            number = r.GetString(0); seq = r.GetInt64(1); hash = (byte[])r[2]; journal = r.IsDBNull(3) ? null : r.GetGuid(3);
        }
        var raw = new List<(int, Guid, int, decimal, decimal?, Guid)>();
        await using (var cmd = tx.Command($"select line_no, {kind.SourceOrderId}, {kind.SourceOrderLine}, base_quantity, value_lc, dropship_confirmation_id from core.{kind.Line} where tenant_id = @t and company_id = @c and return_id = @i order by line_no"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("i", id);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) raw.Add((r.GetInt32(0), r.GetGuid(1), r.GetInt32(2), r.GetDecimal(3), r.IsDBNull(4) ? null : r.GetDecimal(4), r.GetGuid(5)));
        }
        var lines = new List<FulfilmentLineResult>();
        foreach (var (no, order, orderLine, bq, value, confirmation) in raw)
        {
            decimal returned, confirmed;
            await using (var cmd = tx.Command($"select coalesce(sum(base_quantity), 0) from core.{kind.Line} where tenant_id = @t and company_id = @c and dropship_confirmation_id = @i"))
            {
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("i", confirmation);
                returned = (decimal)(await cmd.ExecuteScalarAsync(ct))!;
            }
            await using (var cmd = tx.Command("select base_quantity from core.dropship_confirmation where tenant_id = @t and company_id = @c and dropship_confirmation_id = @i"))
            {
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("i", confirmation);
                confirmed = (decimal)(await cmd.ExecuteScalarAsync(ct))!;
            }
            lines.Add(new FulfilmentLineResult(no, "", order, orderLine, bq, value, null, returned, Math.Max(0m, confirmed - returned)));
        }
        return new FulfilmentResult(id, number, seq, Canonical.FormatHex32(hash), null, journal, lines);
    }

    /// <summary>The reversal of a dropship return (5.6): a mirror return with the negative quantities and values, a node of the FULFILMENT chain, and for a sales return the mirror of its journal.</summary>
    private async Task<CommandResult<FulfilmentResult>> ReverseDropshipAsync(
        TenantTransaction tx, Kind kind, string commandName, Guid tenantId, CommandContext ctx, ReverseReturnRequest req, byte[] fingerprint, Guid party, Guid? journal, DateOnly date, CancellationToken ct, bool finish = true)
    {
        Guid companyId = req.CompanyId, originalId = req.ReturnId;
        var original = new List<(int LineNo, Guid Conf, Guid OrderId, int OrderLine, Guid Item, decimal Qty, string Unit, decimal Base, string Reason, decimal Value)>();
        await using (var cmd = tx.Command(
            $"select line_no, dropship_confirmation_id, {kind.SourceOrderId}, {kind.SourceOrderLine}, item_id, quantity, unit_code, base_quantity, reason_code, value_lc from core.{kind.Line} where tenant_id = @t and company_id = @c and return_id = @i order by line_no"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("i", originalId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) original.Add((r.GetInt32(0), r.GetGuid(1), r.GetGuid(2), r.GetInt32(3), r.GetGuid(4), r.GetDecimal(5), r.GetString(6).Trim(), r.GetDecimal(7), r.GetString(8).Trim(), r.IsDBNull(9) ? 0m : r.GetDecimal(9)));
        }
        await using (var cmd = tx.Command(
            $"select {kind.Order.IdColumn} from core.{kind.Order.HeaderTable} where tenant_id = @t and company_id = @c and {kind.Order.IdColumn} = any(@ids) order by {kind.Order.IdColumn} for update"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("ids", original.Select(l => l.OrderId).Distinct().Order().ToArray());
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) { }
        }
        await using (var cmd = tx.Command($"select status from core.{kind.Header} where tenant_id = @t and company_id = @c and return_id = @i for update"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("i", originalId);
            if ((string?)await cmd.ExecuteScalarAsync(ct) != "posted") return Reject(Error("ORDER.RETURN_ALREADY_REVERSED", "P7", "/return_id"));
        }
        int fiscalYear;
        await using (var cmd = tx.Command("select fiscal_year from core.fiscal_year where tenant_id = @t and company_id = @c and start_date <= @d and end_date >= @d"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("d", date);
            if (await cmd.ExecuteScalarAsync(ct) is not int year) return Reject(Error("SYSTEM.FISCAL_YEAR_MISSING", "P2", "/posting_date", ("date", date)));
            fiscalYear = year;
        }
        Guid ledger = await ClearingPoster.ReadDefaultLedgerAsync(tx, tenantId, companyId, ct) ?? Guid.Empty;
        var series = await JournalDocumentPoster.ReadSeriesAsync(tx, tenantId, companyId, kind.SeriesType, date, ledger, ct);
        if (series is null) return Reject(Error("SERIES.NO_ASSIGNMENT", "P2", "/posting_date", ("document_type", kind.SeriesType), ("posting_date", date)));
        long? last = await ClearingPoster.LockCounterAsync(tx, tenantId, companyId, series.SeriesId, fiscalYear, ct);
        if (last is null) return Reject(Error("LIMIT.NUMBER_COUNTER_MISSING", "P7", "/posting_date", ("series_code", series.SeriesCode), ("fiscal_year", fiscalYear)));
        long sequenceNo = last.Value + 1;
        await using (var cmd = tx.Command("update core.number_range_counter set last_number = @n, updated_at = now() where tenant_id = @t and company_id = @c and series_id = @s and fiscal_year = @y"))
        {
            cmd.Parameters.AddWithValue("n", sequenceNo); cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId);
            cmd.Parameters.AddWithValue("s", series.SeriesId); cmd.Parameters.AddWithValue("y", fiscalYear);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        string number = PostingRules.FormatNumber(series.Prefix, series.IncludeFiscalYear, series.Separator, series.NumberLength, fiscalYear, sequenceNo);
        Guid mirrorId = Guid.NewGuid();
        DateTime at = Now();
        string baseKey = ctx.IdempotencyKey.Length > 90 ? ctx.IdempotencyKey[..90] : ctx.IdempotencyKey;
        long chainSeq = 0; byte[] prev = [], rowHash = [], lineDigest = [];
        var lineRows = original.Select((l, k) => new Dictionary<string, object?>
        {
            ["tenant_id"] = tenantId, ["company_id"] = companyId, ["document_id"] = mirrorId, ["line_no"] = (long)(k + 1), ["source_document_id"] = l.Conf, ["source_line_no"] = 1L, ["order_id"] = l.OrderId,
            ["order_line_no"] = (long)l.OrderLine, ["item_id"] = l.Item, ["quantity"] = -l.Qty, ["unit_code"] = l.Unit, ["base_quantity"] = -l.Base, ["reason_code"] = l.Reason, ["disposition"] = "AVAILABLE",
            ["warehouse_id"] = null, ["location_id"] = null, ["tracking_id"] = null, ["stock_status"] = "AVAILABLE", ["stock_document_line_no"] = null, ["value_lc"] = -l.Value, ["dropship_confirmation_id"] = l.Conf
        }).ToList();

        async Task<byte[]?> NodeAsync(TenantTransaction t, Guid? mirrorJournal)
        {
            (long seq, byte[] hash, _) = await CommandSupport.LockOrCreateHeadAsync(t, tenantId, companyId, FulfilmentHash2.ChainType, "", LedgerHash2.Genesis(tenantId, companyId, FulfilmentHash2.ChainType, ""), ct);
            chainSeq = seq + 1; prev = hash;
            lineDigest = FulfilmentHash2.ReturnLineDigest(lineRows);
            rowHash = FulfilmentHash2.RowHash(tenantId, companyId, chainSeq, prev, DBody(kind, mirrorId, series.SeriesId, fiscalYear, sequenceNo, number, date, party, mirrorJournal, originalId, req.ReasonCode, ctx, at, null, commandName, lineRows.Count, lineDigest));
            return rowHash;
        }
        async Task AfterAsync(TenantTransaction t, Guid? mirrorJournal, CancellationToken token)
        {
            await using (var cmd = t.Command(
                $"insert into core.{kind.Header} (tenant_id, company_id, return_id, return_number, number_series_id, fiscal_year, sequence_no, return_date, {kind.PartyColumn}, journal_document_id, reversal_of_return_id, reason_code, source_system, " +
                "posted_at, posted_by, correlation_id, idempotency_key, line_count, chain_seq, prev_hash, row_hash, line_digest, hash_version) values (@t, @c, @id, @num, @s, @fy, @seq, @d, @party, @j, @orig, @reason, @src, @at, @by, " +
                "@corr, @key, @n, @cs, @prev, @row, @ld, 2)"))
            {
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("id", mirrorId); cmd.Parameters.AddWithValue("num", number);
                cmd.Parameters.AddWithValue("s", series.SeriesId); cmd.Parameters.AddWithValue("fy", fiscalYear); cmd.Parameters.AddWithValue("seq", sequenceNo); cmd.Parameters.AddWithValue("d", date);
                cmd.Parameters.AddWithValue("party", party); cmd.Parameters.AddWithValue("orig", originalId); cmd.Parameters.AddWithValue("reason", req.ReasonCode); cmd.Parameters.AddWithValue("src", ctx.SourceSystem);
                cmd.Parameters.AddWithValue("by", ctx.Actor); cmd.Parameters.AddWithValue("corr", ctx.CorrelationId); cmd.Parameters.AddWithValue("key", ctx.IdempotencyKey); cmd.Parameters.AddWithValue("n", lineRows.Count);
                cmd.Parameters.AddWithValue("cs", chainSeq); cmd.Parameters.AddWithValue("prev", prev); cmd.Parameters.AddWithValue("row", rowHash); cmd.Parameters.AddWithValue("ld", lineDigest);
                cmd.Parameters.Add(new NpgsqlParameter("j", NpgsqlDbType.Uuid) { Value = (object?)mirrorJournal ?? DBNull.Value });
                cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = at });
                await cmd.ExecuteNonQueryAsync(token);
            }
            await InsertDropshipLinesAsync(t, kind, tenantId, companyId, mirrorId, lineRows, token);
            await using (var cmd = t.Command($"update core.{kind.Header} set status = 'reversed' where tenant_id = @t and company_id = @c and return_id = @i"))
            {
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("i", originalId);
                await cmd.ExecuteNonQueryAsync(token);
            }
            await ClearingPoster.MoveHeadAsync(t, tenantId, companyId, FulfilmentHash2.ChainType, "", chainSeq, rowHash, FulfilmentHash2.Version, token);
            await CommandSupport.WriteOutboxAsync(t, tenantId, companyId, ctx, "return.reversed", kind.Sales ? "SALES_RETURN" : "PURCHASE_RETURN", $"{companyId:D}/{mirrorId:D}", "REVERSED", at, isAudit: true,
                JsonSerializer.Serialize(new Dictionary<string, object?> { ["chain_type"] = "FULFILMENT", ["scope"] = "", ["chain_seq"] = chainSeq, ["row_hash"] = Canonical.FormatHex32(rowHash) }),
                JsonSerializer.Serialize(new Dictionary<string, object?> { ["number"] = number, ["reversal_of"] = originalId, ["reason_code"] = req.ReasonCode, ["journal_document_id"] = mirrorJournal }), token);
        }

        if (journal is { } originalJournal)
        {
            var mode = new DocumentReverser.ReverseMode(commandName, "DROPSHIP_COST", "ORDER", (_, _, _) => Task.FromResult<CommandError?>(null),
                async (t, mirrorJournal, token) => await AfterAsync(t, mirrorJournal, token), null,
                // the clearing of the debit item against the confirmation is reset first, under the CLEARING head (13.2cc)
                async (t, original, rdate, fy, period, at2, seq, hash, token) =>
                {
                    var clearings = new List<Guid>();
                    await using (var cmd = t.Command(
                        "select distinct c.clearing_id from core.clearing_item ci join core.clearing c on c.tenant_id = ci.tenant_id and c.company_id = ci.company_id and c.clearing_id = ci.clearing_id " +
                        "where ci.tenant_id = @t and ci.company_id = @c and ci.open_item_document_id = @d and c.clearing_type = 'CLEAR' and not exists (select 1 from core.clearing r where r.tenant_id = c.tenant_id and r.company_id = c.company_id and r.reset_of_clearing_id = c.clearing_id)"))
                    {
                        cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("d", originalJournal);
                        await using var rd = await cmd.ExecuteReaderAsync(token);
                        while (await rd.ReadAsync(token)) clearings.Add(rd.GetGuid(0));
                    }
                    int n = 0;
                    foreach (Guid clearing in clearings.Order())
                        (seq, hash) = await PurchaseInvoiceCommands.ResetClearingAsync(t, tenantId, companyId, ctx, clearing, originalId, commandName, ++n, rdate, fy, period, at2, seq, hash, token);
                    return (seq, hash);
                },
                async (t, mirrorJournal) => await NodeAsync(t, mirrorJournal));
            CommandContext journalCtx = ctx with { IdempotencyKey = baseKey + "#J" };
            var reversed = await new DocumentReverser(source).ReverseCoreAsync(tx, tenantId, journalCtx, new ReverseDocumentRequest(originalJournal, date, req.ReasonCode, null), fingerprint, ct, mode, owned: false);
            if (reversed.Status != CommandStatus.Ok) return CommandResult<FulfilmentResult>.Rejected(reversed.Errors.ToList()) with { Status = reversed.Status };
        }
        else
        {
            await NodeAsync(tx, null);
            await AfterAsync(tx, null, ct);
        }
        // the reversal of one side of a pair leaves the log, the commit and the result to the caller, which reverses the other side in the same transaction
        if (!finish) return CommandResult<FulfilmentResult>.Ok(await LoadDropshipAsync(tx, kind, tenantId, companyId, mirrorId, ct), Guid.Empty);
        Guid logId = await CommandSupport.WriteLogAsync(tx, tenantId, companyId, ctx, commandName, fingerprint, kind.Sales ? "SALES_RETURN" : "PURCHASE_RETURN", mirrorId, ct);
        FulfilmentResult result = await LoadDropshipAsync(tx, kind, tenantId, companyId, mirrorId, ct);
        await tx.CommitAsync(ct);
        return CommandResult<FulfilmentResult>.Ok(result, logId);
    }

    /// <summary>
    /// The dropship pair (11, 5.6, 13.2cf): a return that is in a pair with a posted return of the other side is reversed together with it in one transaction, the sales return first (the lock order of the
    /// order rows is sales, then purchase). Either command needs both permissions. A return of a confirmation without a pair, or whose partner is reversed already, is reversed alone.
    /// </summary>
    private async Task<CommandResult<FulfilmentResult>> ReverseDropshipPairedAsync(
        TenantTransaction tx, Kind kind, string commandName, Guid tenantId, CommandContext ctx, ReverseReturnRequest req, byte[] fingerprint, Guid party, Guid? journal, DateOnly date, CancellationToken ct)
    {
        Guid companyId = req.CompanyId;
        Guid? partner = null;
        await using (var cmd = tx.Command($"select {(kind.Sales ? "purchase_return_id" : "sales_return_id")} from core.dropship_return_pair where tenant_id = @t and company_id = @c and {(kind.Sales ? "sales_return_id" : "purchase_return_id")} = @i"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("i", req.ReturnId);
            partner = await cmd.ExecuteScalarAsync(ct) as Guid?;
        }
        Kind otherKind = kind.Sales ? PurchaseKind : SalesKind;
        string? otherStatus = null; Guid otherParty = Guid.Empty; Guid? otherJournal = null; DateOnly otherDate = default;
        if (partner is { } p)
        {
            await using var cmd = tx.Command($"select status, {otherKind.PartyColumn}, journal_document_id, return_date from core.{otherKind.Header} where tenant_id = @t and company_id = @c and return_id = @i");
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("i", p);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct)) { otherStatus = r.GetString(0); otherParty = r.GetGuid(1); otherJournal = r.IsDBNull(2) ? null : r.GetGuid(2); otherDate = DateOnly.FromDateTime(r.GetDateTime(3)); }
        }
        Guid salesReturn = kind.Sales ? req.ReturnId : partner ?? Guid.Empty;
        // a sales return that a supplier credit note by return credits is reversed after the credit note (11, 5.6, 13.2ce)
        await using (var cmd = tx.Command("select exists (select 1 from core.purchase_invoice_line where tenant_id = @t and company_id = @c and return_id = @r group by return_line_no having sum(base_quantity) <> 0)"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("r", salesReturn);
            if (kind.Sales || partner is not null)
                if ((await cmd.ExecuteScalarAsync(ct)) is true) return Reject(Error("ORDER.RETURN_CREDITED", "P6", "/return_id", ("reason", "the credit note is reversed first")));
        }
        if (partner is null || otherStatus != "posted") return await ReverseDropshipAsync(tx, kind, commandName, tenantId, ctx, req, fingerprint, party, journal, date, ct);

        if (!ctx.Permissions.Contains(otherKind.Permission)) return Reject(Error("AUTH.PERMISSION_MISSING", "P0", "", ("permission", otherKind.Permission), ("reason", "the reversal of a pair needs both return permissions")));
        string baseKey = ctx.IdempotencyKey.Length > 90 ? ctx.IdempotencyKey[..90] : ctx.IdempotencyKey;
        CommandContext partnerCtx = ctx with { IdempotencyKey = baseKey + "#P" };
        var partnerReq = req with { ReturnId = partner.Value };
        string salesCommand = "sales-returns:reverse", purchaseCommand = "purchase-returns:reverse";
        CommandResult<FulfilmentResult> own, other;
        if (kind.Sales)
        {
            own = await ReverseDropshipAsync(tx, kind, salesCommand, tenantId, ctx, req, fingerprint, party, journal, date, ct, finish: false);
            if (own.Status != CommandStatus.Ok) return own;
            other = await ReverseDropshipAsync(tx, otherKind, purchaseCommand, tenantId, partnerCtx, partnerReq, fingerprint, otherParty, otherJournal, req.PostingDate ?? otherDate, ct, finish: false);
        }
        else
        {
            other = await ReverseDropshipAsync(tx, otherKind, salesCommand, tenantId, partnerCtx, partnerReq, fingerprint, otherParty, otherJournal, req.PostingDate ?? otherDate, ct, finish: false);
            if (other.Status != CommandStatus.Ok) return other;
            own = await ReverseDropshipAsync(tx, kind, purchaseCommand, tenantId, ctx, req, fingerprint, party, journal, date, ct, finish: false);
        }
        if (own.Status != CommandStatus.Ok) return own;
        if (other.Status != CommandStatus.Ok) return other;
        Guid logId = await CommandSupport.WriteLogAsync(tx, tenantId, companyId, ctx, commandName, fingerprint, kind.Sales ? "SALES_RETURN" : "PURCHASE_RETURN", own.Value!.DocumentId, ct);
        await tx.CommitAsync(ct);   // the deferred checks: the chains, the journal, the clearing, the outbox position
        return CommandResult<FulfilmentResult>.Ok(own.Value, logId);
    }
}
