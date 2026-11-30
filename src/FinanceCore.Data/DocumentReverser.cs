using System.Globalization;
using System.Text.Json;
using FinanceCore.Core.Commands;
using FinanceCore.Core.Hashing;
using FinanceCore.Core.Posting;
using Npgsql;
using NpgsqlTypes;

namespace FinanceCore.Data;

/// <summary>
/// journal-documents:reverse (06, 5.3): a new document of type REVERSAL that mirrors every line of the original 1:1 with the
/// opposite sign (same line_no, same rates and currencies, reversed_line_no set, no recomputation, 02 Q8), with its own number
/// and chain node. The original gets status reversed and reversed_by_document_id (S columns). Only documents that the posting
/// command made (origin EXTERNAL, allow-listed type) can be reversed here. The check for cleared lines (ADR-039) and the mirror
/// open items wait for the open item tables.
/// Locks (04, 6.3): number counter, LEDGER head, the original document row, period rows in share mode, outbox_head last.
/// </summary>
public sealed class DocumentReverser(NpgsqlDataSource source)
{
    public const string CommandName = "journal-documents:reverse";
    public const string Permission = "journal.reverse";
    public const string MirrorType = "REVERSAL";

    /// <summary>The reversal of a document that another command owns (a VAT_SETTLE document, 08, 7.3a): the mirror keeps the type, is system generated
    /// and has the origin of the original. Precheck runs after the original is found and before its status is looked at, After in the transaction of
    /// the mirror, once the original is marked reversed.</summary>
    internal sealed record ReverseMode(
        string CommandName, string MirrorType, string Origin,
        Func<TenantTransaction, LedgerReader.StoredDocument, CancellationToken, Task<CommandError?>> Precheck,
        Func<TenantTransaction, Guid, CancellationToken, Task> After, Func<byte[]?>? DetailDigest = null,
        Func<TenantTransaction, LedgerReader.StoredDocument, DateOnly, int, int, DateTime, long, byte[], CancellationToken, Task<(long Seq, byte[] Hash)>>? ResetClearings = null,
        Func<TenantTransaction, Guid, Task<byte[]?>>? DetailDigestAsync = null);

    public async Task<CommandResult<PostedDocument>> ReverseAsync(
        Guid tenantId, CommandContext ctx, ReverseDocumentRequest req, CancellationToken ct = default)
    {
        if (!ctx.Permissions.Contains(Permission))
            return Reject(JournalDocumentPoster.Error("AUTH.PERMISSION_MISSING", "P0", "", ("permission", Permission)));

        var shape = new List<CommandError>();
        void Invalid(string path, string reason) => shape.Add(JournalDocumentPoster.Error("SCHEMA.INVALID_VALUE", "P1", path, ("reason", reason)));
        if (string.IsNullOrWhiteSpace(ctx.IdempotencyKey) || ctx.IdempotencyKey.Length > 100) Invalid("idempotency_key", "required, at most 100 characters");
        if (string.IsNullOrWhiteSpace(ctx.CorrelationId) || ctx.CorrelationId.Length > 100) Invalid("correlation_id", "required, at most 100 characters");
        if (string.IsNullOrWhiteSpace(ctx.Actor) || ctx.Actor.Length > 100) Invalid("actor", "required, at most 100 characters");
        if (req.DocumentId == Guid.Empty) Invalid("document_id", "required");
        if (req.ReasonText?.Length > 500) Invalid("reason_text", "at most 500 characters");
        if (shape.Count > 0) return CommandResult<PostedDocument>.Rejected(shape);

        if (string.IsNullOrWhiteSpace(req.ReasonCode))
            return Reject(JournalDocumentPoster.Error("REVERSAL.REASON_REQUIRED", "P1", "reason_code"));
        if (!ReversalRules.ExternalReasons.Contains(req.ReasonCode))
            return Reject(JournalDocumentPoster.Error("REVERSAL.REASON_NOT_ALLOWED", "P1", "reason_code",
                ("allowed_values", ReversalRules.ExternalReasons)));

        byte[] fingerprint = ReversalRules.Fingerprint(req);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return await ReverseOnceAsync(tenantId, ctx, req, fingerprint, ct);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation && ex.TableName == "command_log" && attempt == 0)
            {
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
            {
                return CommandResult<PostedDocument>.Failed(new CommandError("SYSTEM.LOCK_TIMEOUT", "P7", "", null, true));
            }
            catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure)
            {
                return CommandResult<PostedDocument>.Failed(new CommandError("SYSTEM.CONFLICT", "P7", "", null, true));
            }
        }
    }

    /// <summary>The reversal of a document of another owner (08, 7.3a). The caller has checked the shape and the permission.</summary>
    internal async Task<CommandResult<PostedDocument>> ReverseOwnedAsync(
        Guid tenantId, CommandContext ctx, ReverseDocumentRequest req, byte[] fingerprint, ReverseMode mode, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return await ReverseOnceAsync(tenantId, ctx, req, fingerprint, ct, mode);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation && ex.TableName == "command_log" && attempt == 0)
            {
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
            {
                return CommandResult<PostedDocument>.Failed(new CommandError("SYSTEM.LOCK_TIMEOUT", "P7", "", null, true));
            }
            catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure)
            {
                return CommandResult<PostedDocument>.Failed(new CommandError("SYSTEM.CONFLICT", "P7", "", null, true));
            }
        }
    }

    private async Task<CommandResult<PostedDocument>> ReverseOnceAsync(
        Guid tenantId, CommandContext ctx, ReverseDocumentRequest req, byte[] fingerprint, CancellationToken ct, ReverseMode? mode = null)
    {
        string cmdName = mode?.CommandName ?? CommandName, mirrorType = mode?.MirrorType ?? MirrorType;
        // A document with open item lines is reversed together with the automatic clearing of its mirror (03, 5.7, B3), which only the
        // clearing role may write. That a document has open item lines never changes, so it is read before the role is chosen.
        bool hasOpenItems;
        await using (TenantTransaction probe = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Read, ct: ct))
        await using (var cmd = probe.Command("select exists (select 1 from core.journal_line_open_item where tenant_id = @t and document_id = @d)"))
        {
            cmd.Parameters.AddWithValue("t", tenantId);
            cmd.Parameters.AddWithValue("d", req.DocumentId);
            hasOpenItems = (bool)(await cmd.ExecuteScalarAsync(ct))!;
        }
        await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, hasOpenItems ? CommandRole.Clearing : CommandRole.Post, ct: ct);

        // Idempotency
        CommandSupport.EarlierCommand? earlier = await CommandSupport.FindEarlierAsync(tx, tenantId, ctx.IdempotencyKey, ct);
        if (earlier is not null)
        {
            if (!earlier.Fingerprint.AsSpan().SequenceEqual(fingerprint))
                return Reject(JournalDocumentPoster.Error("IDEMPOTENCY.KEY_REUSED_DIFFERENT_REQUEST", "P1", "idempotency_key"));
            PostedDocument? replay = earlier.EntityId is null ? null : await LedgerReader.LoadDocumentAsync(tx, tenantId, earlier.EntityId.Value, ct);
            return replay is null
                ? CommandResult<PostedDocument>.Failed(JournalDocumentPoster.Error("SYSTEM.REPLAY_RESULT_MISSING", "P1", ""))
                : CommandResult<PostedDocument>.Ok(replay, earlier.CommandLogId, replay: true);
        }

        return await ReverseCoreAsync(tx, tenantId, ctx, req, fingerprint, ct, mode, owned: true);
    }

    /// <summary>The reversal in a transaction that the caller opened (an IC pair reverses both sides in one, 06, 5.5): with owned false there is no command log row and no commit, the caller writes and commits.</summary>
    internal async Task<CommandResult<PostedDocument>> ReverseCoreAsync(
        TenantTransaction tx, Guid tenantId, CommandContext ctx, ReverseDocumentRequest req, byte[] fingerprint, CancellationToken ct, ReverseMode? mode, bool owned)
    {
        string cmdName = mode?.CommandName ?? CommandName, mirrorType = mode?.MirrorType ?? MirrorType;
        // P2 and P6: the original
        var found = await LedgerReader.ReadDocumentsAsync(tx, tenantId, req.DocumentId, null, null, ct);
        if (found.Count == 0)
            return Reject(JournalDocumentPoster.Error("REVERSAL.NOT_FOUND", "P2", "document_id"));
        LedgerReader.StoredDocument original = found[0];
        string type = (string)original.Header["document_type"]!;
        Guid companyId = (Guid)original.Header["company_id"]!;
        Guid ledgerId = (Guid)original.Header["ledger_id"]!;

        if (mode is not null)
        {
            if (type != mirrorType || (string)original.Header["origin"]! != mode.Origin)
                return Reject(JournalDocumentPoster.Error("REVERSAL.TYPE_NOT_REVERSIBLE", "P2", "document_id", ("document_type", type)));
            if (await mode.Precheck(tx, original, ct) is { } refused) return Reject(refused);
        }
        else if (original.Header["ic_transaction_id"] is not null)
            // one side of an intercompany pair is never reversed alone (06, 6.1, ADR-016): the owning command reverses both
            return Reject(JournalDocumentPoster.Error("REVERSAL.TYPE_NOT_REVERSIBLE", "P2", "document_id", ("document_type", type), ("owning_command", "intercompany-documents:reverse")));
        else if (!ReversalRules.ReversibleTypes.Contains(type) || (string)original.Header["origin"]! != "EXTERNAL")
            return Reject(JournalDocumentPoster.Error("REVERSAL.TYPE_NOT_REVERSIBLE", "P2", "document_id",
                ("document_type", type), ("owning_command", ReversalRules.OwningCommand(type))));
        if (original.Status != "posted")
            return Reject(JournalDocumentPoster.Error("REVERSAL.ALREADY_REVERSED", "P2", "document_id"));

        JournalDocumentPoster.CompanyRow? company = await JournalDocumentPoster.ReadCompanyAsync(tx, tenantId, companyId, ct);
        if (company is null || company.Status != "ACTIVE")
            return Reject(JournalDocumentPoster.Error("COMPANY.NOT_ACTIVE", "P2", "document_id", ("status", company?.Status)));

        DateOnly reversalDate = req.ReversalDate ?? (DateOnly)original.Header["posting_date"]!;
        var errors = new List<CommandError>();
        var warnings = new List<CommandError>();

        JournalDocumentPoster.SeriesRow? series = await JournalDocumentPoster.ReadSeriesAsync(tx, tenantId, companyId, mirrorType, reversalDate, ledgerId, ct);
        if (series is null)
            errors.Add(JournalDocumentPoster.Error("SERIES.NO_ASSIGNMENT", "P2", "reversal_date",
                ("document_type", mirrorType), ("ledger_id", ledgerId), ("posting_date", reversalDate)));

        // P3: the reversal date must be postable. The core never moves it (06, 5.3, Q8).
        JournalDocumentPoster.PeriodCheck period = await JournalDocumentPoster.CheckPeriodAsync(tx, tenantId, companyId, reversalDate, ctx, false, ct);
        errors.AddRange(period.Errors.Select(e => e with { Path = "reversal_date" }));
        warnings.AddRange(period.Warnings);
        if (errors.Count > 0) return CommandResult<PostedDocument>.Rejected(errors);

        // P7: counter, LEDGER head, the original, period rows
        int fiscalYear = period.FiscalYear!.Value;
        long lastNumber;
        await using (var cmd = tx.Command(
            "select last_number from core.number_range_counter " +
            "where tenant_id = @t and company_id = @c and series_id = @s and fiscal_year = @y for update"))
        {
            cmd.Parameters.AddWithValue("t", tenantId);
            cmd.Parameters.AddWithValue("c", companyId);
            cmd.Parameters.AddWithValue("s", series!.SeriesId);
            cmd.Parameters.AddWithValue("y", fiscalYear);
            object? value = await cmd.ExecuteScalarAsync(ct);
            if (value is null)
                return Reject(JournalDocumentPoster.Error("LIMIT.NUMBER_COUNTER_MISSING", "P7", "reversal_date",
                    ("series_code", series.SeriesCode), ("fiscal_year", fiscalYear)));
            lastNumber = Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }
        long sequenceNo = lastNumber + 1;
        await using (var cmd = tx.Command(
            "update core.number_range_counter set last_number = @n, updated_at = now() " +
            "where tenant_id = @t and company_id = @c and series_id = @s and fiscal_year = @y"))
        {
            cmd.Parameters.AddWithValue("n", sequenceNo);
            cmd.Parameters.AddWithValue("t", tenantId);
            cmd.Parameters.AddWithValue("c", companyId);
            cmd.Parameters.AddWithValue("s", series.SeriesId);
            cmd.Parameters.AddWithValue("y", fiscalYear);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        long headSeq; byte[] headHash;
        await using (var cmd = tx.Command(
            "select last_seq, last_hash from core.chain_head " +
            "where tenant_id = @t and company_id = @c and chain_type = 'LEDGER' and scope_key = @k for update"))
        {
            cmd.Parameters.AddWithValue("t", tenantId);
            cmd.Parameters.AddWithValue("c", companyId);
            cmd.Parameters.AddWithValue("k", ledgerId.ToString("D"));
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct))
                return CommandResult<PostedDocument>.Failed(JournalDocumentPoster.Error("SYSTEM.CHAIN_HEAD_MISSING", "P7", "", ("ledger_id", ledgerId)));
            headSeq = r.GetInt64(0); headHash = (byte[])r[1];
        }
        // The CLEARING head follows the LEDGER head (04, 6.3) when the mirror's open items are cleared against the original ones
        long clearingSeq = 0; byte[] clearingHash = [];
        if (original.OpenItems.Count > 0)
            (clearingSeq, clearingHash, _) = await CommandSupport.LockOrCreateHeadAsync(
                tx, tenantId, companyId, ClearingHash2.ChainType, "", LedgerHash2.Genesis(tenantId, companyId, ClearingHash2.ChainType, ""), ct);

        // The original, locked, and its status read again: two reversals of one document are serialised by the head above,
        // the second one sees status reversed here.
        string status;
        await using (var cmd = tx.Command(
            "select status from core.journal_document where tenant_id = @t and company_id = @c and document_id = @d for update"))
        {
            cmd.Parameters.AddWithValue("t", tenantId);
            cmd.Parameters.AddWithValue("c", companyId);
            cmd.Parameters.AddWithValue("d", req.DocumentId);
            status = (string)(await cmd.ExecuteScalarAsync(ct))!;
        }
        if (status != "posted") return Reject(JournalDocumentPoster.Error("REVERSAL.ALREADY_REVERSED", "P7", "document_id"));

        JournalDocumentPoster.PeriodCheck recheck = await JournalDocumentPoster.CheckPeriodAsync(tx, tenantId, companyId, reversalDate, ctx, true, ct);
        if (recheck.Errors.Count > 0)
            return CommandResult<PostedDocument>.Rejected(recheck.Errors.Select(e => e with { Path = "reversal_date" }).ToList());
        int periodNo = recheck.PeriodNo!.Value;

        // An owning command that cleared items of the original itself (the GR/IR match of a purchase invoice) resets those clearings first, under the CLEARING head, so that the items are open again
        if (mode?.ResetClearings is { } resetClearings && original.OpenItems.Count > 0)
        {
            DateTime resetAt = DateTime.UtcNow;
            resetAt = new DateTime(resetAt.Ticks - resetAt.Ticks % 10, DateTimeKind.Utc);
            (clearingSeq, clearingHash) = await resetClearings(tx, original, reversalDate, fiscalYear, periodNo, resetAt, clearingSeq, clearingHash, ct);
            // the reset of a clearing with a difference document posted the mirror of that document: the LEDGER head has moved (it is still locked by this transaction)
            await using var headCmd = tx.Command("select last_seq, last_hash from core.chain_head where tenant_id = @t and company_id = @c and chain_type = 'LEDGER' and scope_key = @k");
            headCmd.Parameters.AddWithValue("t", tenantId); headCmd.Parameters.AddWithValue("c", companyId); headCmd.Parameters.AddWithValue("k", ledgerId.ToString("D"));
            await using var headReader = await headCmd.ExecuteReaderAsync(ct);
            await headReader.ReadAsync(ct);
            headSeq = headReader.GetInt64(0); headHash = (byte[])headReader[1];
        }

        // The open items of the original, sorted by key (04, 6.3), and none of them may be cleared in any amount (ADR-039)
        if (original.OpenItems.Count > 0)
        {
            var cleared = new List<int>();
            await using (var cmd = tx.Command(
                "select line_no from core.journal_line_open_item where tenant_id = @t and company_id = @c and document_id = @d " +
                "and (clearing_status <> 'OPEN' or cleared_amount_tc <> 0 or cleared_amount_lc <> 0 or cleared_amount_gc <> 0 or coalesce(cleared_amount_rc, 0) <> 0) " +
                "order by line_no"))
            {
                // the rows are locked first, in key order, by the select below
                await using (var lockCmd = tx.Command(
                    "select line_no from core.journal_line_open_item where tenant_id = @t and company_id = @c and document_id = @d order by line_no for update"))
                {
                    lockCmd.Parameters.AddWithValue("t", tenantId); lockCmd.Parameters.AddWithValue("c", companyId); lockCmd.Parameters.AddWithValue("d", req.DocumentId);
                    await using var lr = await lockCmd.ExecuteReaderAsync(ct);
                    while (await lr.ReadAsync(ct)) { }
                }
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("d", req.DocumentId);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) cleared.Add(r.GetInt32(0));
            }
            if (cleared.Count > 0)
                return Reject(JournalDocumentPoster.Error("REVERSAL.HAS_CLEARED_LINES", "P6", "document_id", ("line_nos", cleared.ToArray())));
        }

        // The mirror: opposite sign, everything else of the line as it was
        Guid mirrorId = Guid.NewGuid();
        DateTime now = DateTime.UtcNow;
        DateTime postedAt = new(now.Ticks - now.Ticks % 10, DateTimeKind.Utc);
        long chainSeq = headSeq + 1;
        string number = PostingRules.FormatNumber(series.Prefix, series.IncludeFiscalYear, series.Separator, series.NumberLength, fiscalYear, sequenceNo);
        string currency = (string)original.Header["transaction_currency"]!;

        byte[]? detailDigest = mode?.DetailDigestAsync is { } digestAsync ? await digestAsync(tx, mirrorId) : mode?.DetailDigest?.Invoke();
        var header = new Dictionary<string, object?>
        {
            ["tenant_id"] = tenantId, ["company_id"] = companyId, ["document_id"] = mirrorId, ["ledger_id"] = ledgerId,
            ["document_type"] = mirrorType, ["is_system_generated"] = mode is not null, ["number_series_id"] = series.SeriesId,
            ["fiscal_year"] = fiscalYear, ["sequence_no"] = sequenceNo, ["document_number"] = number, ["fiscal_period"] = periodNo,
            ["soft_close_override"] = recheck.SoftCloseOverride, ["migration_batch_id"] = null, ["detail_digest"] = detailDigest,
            ["document_date"] = reversalDate, ["posting_date"] = reversalDate, ["posted_at"] = postedAt, ["transaction_currency"] = currency,
            ["reversal_of_document_id"] = req.DocumentId, ["reversal_reason_code"] = req.ReasonCode, ["auto_reversal_date"] = null,
            ["ic_transaction_id"] = original.Header["ic_transaction_id"], ["ic_counterpart_company_id"] = original.Header["ic_counterpart_company_id"], ["origin"] = mode?.Origin ?? "EXTERNAL",
            ["source_system"] = ctx.SourceSystem, ["source_document_ref"] = null, ["idempotency_key"] = ctx.IdempotencyKey,
            ["command_name"] = cmdName, ["posted_by"] = ctx.Actor, ["correlation_id"] = ctx.CorrelationId,
            ["hash_version"] = (long)LedgerHash2.Version
        };

        var mirrorLines = new List<Dictionary<string, object?>>();
        var lineHashes = new List<byte[]>();
        foreach (var o in original.Lines.OrderBy(l => (int)l["line_no"]!))
        {
            decimal? Neg(string key) => o[key] is decimal d ? -d : null;
            var m = new Dictionary<string, object?>
            {
                ["tenant_id"] = tenantId, ["company_id"] = companyId, ["document_id"] = mirrorId, ["line_no"] = o["line_no"],
                ["ledger_id"] = ledgerId, ["line_type"] = o["line_type"], ["account_id"] = o["account_id"],
                ["posting_date"] = reversalDate, ["fiscal_year"] = fiscalYear, ["fiscal_period"] = periodNo,
                ["reversed_line_no"] = o["line_no"], ["tax_code_id"] = o["tax_code_id"],
                ["amount_tc"] = Neg("amount_tc"), ["amount_lc"] = Neg("amount_lc"), ["currency_lc"] = o["currency_lc"],
                ["rate_lc"] = o["rate_lc"], ["rate_lc_table"] = o["rate_lc_table"],
                ["amount_gc"] = Neg("amount_gc"), ["currency_gc"] = o["currency_gc"], ["rate_gc"] = o["rate_gc"], ["rate_gc_table"] = o["rate_gc_table"],
                ["amount_rc"] = Neg("amount_rc"), ["currency_rc"] = o["currency_rc"], ["rate_rc"] = o["rate_rc"], ["rate_rc_table"] = o["rate_rc_table"],
                ["rate_type"] = o["rate_type"], ["rate_date"] = o["rate_date"], ["ic_counterpart_company_id"] = o["ic_counterpart_company_id"]
            };
            mirrorLines.Add(m);
            int lineNo = (int)o["line_no"]!;
            lineHashes.Add(LedgerHash2.LineHash(new HashedLine(m,
                Tax: original.Taxes.TryGetValue(lineNo, out var originalTax) ? TaxRows.MirrorTax(originalTax, mirrorId) : null,
                TaxBases: original.TaxBases.TryGetValue(lineNo, out var originalBases) ? originalBases.Select(b => TaxRows.MirrorBase(b, mirrorId)).ToList() : null,
                OpenItem: original.OpenItems.TryGetValue(lineNo, out var oi)
                ? new Dictionary<string, object?>
                {
                    ["tenant_id"] = tenantId, ["company_id"] = companyId, ["document_id"] = mirrorId, ["line_no"] = lineNo,
                    ["partner_id"] = oi["partner_id"], ["legacy_document_date"] = null, ["legacy_posting_date"] = null, ["legacy_document_ref"] = null
                }
                : null)));
        }
        byte[] rowHash = LedgerHash2.RowHash(header, chainSeq, headHash, LedgerHash2.LineDigest(lineHashes));

        await InsertDocumentAsync(tx, tenantId, companyId, ctx, req, mirrorId, ledgerId, series.SeriesId, fiscalYear, periodNo, sequenceNo,
            number, recheck.SoftCloseOverride, postedAt, currency, reversalDate, chainSeq, headHash, rowHash, mirrorType, mode is not null, mode?.Origin ?? "EXTERNAL", cmdName, detailDigest, original.Header["ic_transaction_id"] as Guid?, original.Header["ic_counterpart_company_id"] as Guid?, ct);
        if (await LegalSnapshots.WriteAsync(tx, tenantId, companyId, mirrorId, fiscalYear, reversalDate, postedAt, ct, copyFromDocumentId: req.DocumentId) is { } noSnapshot)
            return Reject(noSnapshot);
        foreach (var m in mirrorLines) await InsertLineAsync(tx, m, req.DocumentId, ct);
        // the tax rows of the mirror: the same determination with the opposite amounts (02, 7). The tax date stays the date of the original.
        foreach (var (taxLineNo, tax) in original.Taxes.OrderBy(t => t.Key))
        {
            await TaxRows.InsertTaxAsync(tx, TaxRows.MirrorTax(tax, mirrorId), ct);
            foreach (var b in original.TaxBases.GetValueOrDefault(taxLineNo) ?? []) await TaxRows.InsertBaseAsync(tx, TaxRows.MirrorBase(b, mirrorId), ct);
        }
        await CopyFreeDimensionsAsync(tx, tenantId, companyId, req.DocumentId, mirrorId, ct);
        // The mirror's open items start OPEN with nothing cleared. The automatic clearing below clears them (03, 5.7, B3).
        foreach (var m in mirrorLines.Where(m => original.OpenItems.ContainsKey((int)m["line_no"]!)))
        {
            await using var cmd = tx.Command(
                "insert into core.journal_line_open_item (tenant_id, company_id, document_id, line_no, partner_id, due_date, cleared_amount_rc) values (@t, @c, @d, @n, @p, @due, @rc)");
            // the mirror carries the due date of the original: it is mandatory on a control account and has no other meaning for a mirror
            cmd.Parameters.Add(new NpgsqlParameter("due", NpgsqlDbType.Date) { Value = (object?)original.OpenItemDueDates[(int)m["line_no"]!] ?? DBNull.Value });
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId);
            cmd.Parameters.AddWithValue("d", mirrorId); cmd.Parameters.AddWithValue("n", (int)m["line_no"]!);
            cmd.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Uuid) { Value = (object?)original.OpenItems[(int)m["line_no"]!]["partner_id"] ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("rc", NpgsqlDbType.Numeric) { Value = m["amount_rc"] is null ? DBNull.Value : 0m });
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await using (var cmd = tx.Command(
            "update core.chain_head set last_seq = @s, last_hash = @h, hash_version = @v, updated_at = now() " +
            "where tenant_id = @t and company_id = @c and chain_type = 'LEDGER' and scope_key = @k"))
        {
            cmd.Parameters.AddWithValue("s", chainSeq);
            cmd.Parameters.AddWithValue("h", rowHash);
            cmd.Parameters.AddWithValue("v", (short)LedgerHash2.Version);
            cmd.Parameters.AddWithValue("t", tenantId);
            cmd.Parameters.AddWithValue("c", companyId);
            cmd.Parameters.AddWithValue("k", ledgerId.ToString("D"));
            await cmd.ExecuteNonQueryAsync(ct);
        }

        // The S columns of the original
        await using (var cmd = tx.Command(
            "update core.journal_document set status = 'reversed', reversed_by_document_id = @m " +
            "where tenant_id = @t and company_id = @c and document_id = @d and status = 'posted'"))
        {
            cmd.Parameters.AddWithValue("m", mirrorId);
            cmd.Parameters.AddWithValue("t", tenantId);
            cmd.Parameters.AddWithValue("c", companyId);
            cmd.Parameters.AddWithValue("d", req.DocumentId);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        // The automatic clearing of the mirror open items against their originals: one clearing per account and partner of the open item
        // lines, method REVERSAL, dated like the mirror, no document, no legal number (03, 5.7, B3)
        var autoClearings = await ClearOpenItemsAsync(
            tx, tenantId, companyId, ctx, original, mirrorId, mirrorLines, reversalDate, fiscalYear, periodNo, postedAt, clearingSeq, clearingHash, ct);

        if (mode is not null) await mode.After(tx, mirrorId, ct);

        Guid logId = owned ? await CommandSupport.WriteLogAsync(tx, tenantId, companyId, ctx, cmdName, fingerprint, "DOCUMENT", mirrorId, ct) : Guid.Empty;

        string rowHashHex = Canonical.FormatHex32(rowHash);
        await CommandSupport.WriteOutboxAsync(tx, tenantId, companyId, ctx, "ledger.document_reversed", "DOCUMENT",
            $"{companyId:D}/{req.DocumentId:D}", "REVERSED", postedAt, isAudit: true,
            JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["chain_type"] = "LEDGER", ["scope"] = ledgerId.ToString("D"), ["chain_seq"] = chainSeq, ["row_hash"] = rowHashHex
            }),
            JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["document_type"] = mirrorType, ["posting_date"] = reversalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["period"] = periodNo, ["ledger_ids"] = new[] { ledgerId.ToString("D") }, ["ledger_seq"] = chainSeq
            }), ct);

        foreach (var ac in autoClearings)
        {
            await CommandSupport.WriteOutboxAsync(tx, tenantId, companyId, ctx, "clearing.posted", "CLEARING", $"{companyId:D}/{ac.ClearingId:D}", "POSTED",
                postedAt, isAudit: true,
                JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["chain_type"] = "CLEARING", ["scope"] = "", ["chain_seq"] = ac.Seq, ["row_hash"] = Canonical.FormatHex32(ac.RowHash)
                }),
                JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["clearing_id"] = ac.ClearingId, ["partner_id"] = ac.PartnerId, ["account_id"] = ac.AccountId, ["items"] = ac.Items.Count
                }), ct);
            foreach (var item in ac.Items)
                await CommandSupport.WriteOutboxAsync(tx, tenantId, companyId, ctx, "open_item.cleared", "OPEN_ITEM",
                    $"{companyId:D}/{item.DocumentId:D}/{item.LineNo}", "CLEARED", postedAt, isAudit: false, null,
                    JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["account_id"] = ac.AccountId, ["partner_id"] = ac.PartnerId, ["due_date"] = null,
                        ["amount_tc"] = item.Tc.ToString("F4", CultureInfo.InvariantCulture), ["currency"] = item.Currency,
                        ["clearing_id"] = ac.ClearingId, ["status"] = "CLEARED"
                    }), ct);
        }

        if (owned) await tx.CommitAsync(ct);   // runs the deferred checks: balance, lines present, chain link and head, outbox position

        var lines = mirrorLines.Select(m => new PostedLine(
            (int)m["line_no"]!, null, (Guid)m["account_id"]!, (string)m["line_type"]!,
            (decimal)m["amount_tc"]!, (decimal)m["amount_lc"]!, (string)m["currency_lc"]!, (decimal)m["rate_lc"]!,
            (decimal)m["amount_gc"]!, (string)m["currency_gc"]!, (decimal)m["rate_gc"]!,
            (decimal?)m["amount_rc"], (string?)m["currency_rc"], (decimal?)m["rate_rc"], (string)m["rate_type"]!, (DateOnly)m["rate_date"]!)).ToList();
        var posted = new PostedDocument(mirrorId, companyId, ledgerId, mirrorType, number, sequenceNo, fiscalYear, periodNo, reversalDate,
            reversalDate, currency, "posted", recheck.SoftCloseOverride, chainSeq, rowHashHex, Canonical.FormatHex32(headHash), LedgerHash2.Version, lines);
        warnings.AddRange(recheck.Warnings.Where(w => warnings.All(x => x.Code != w.Code)));
        return CommandResult<PostedDocument>.Ok(posted, logId, warnings);
    }

    internal sealed record AutoItem(Guid DocumentId, int LineNo, string Currency, decimal Tc, decimal Lc, decimal Gc, decimal? Rc);
    internal sealed record AutoClearing(Guid ClearingId, long Seq, byte[] RowHash, Guid AccountId, Guid? PartnerId, List<AutoItem> Items);

    /// <summary>
    /// The automatic clearing at reversal (03, 5.7, B3): per account and partner of the open item lines one clearing of method REVERSAL with
    /// an item for every original line and one for every mirror line, each for its full line amounts. The mirror reverses the lines 1:1, so
    /// the items net to zero in every currency and no difference can arise. The clearings take the next nodes of the CLEARING chain.
    /// </summary>
    internal static async Task<List<AutoClearing>> ClearOpenItemsAsync(
        TenantTransaction tx, Guid tenantId, Guid companyId, CommandContext ctx, LedgerReader.StoredDocument original, Guid mirrorId,
        List<Dictionary<string, object?>> mirrorLines, DateOnly date, int fiscalYear, int periodNo, DateTime clearedAt, long headSeq, byte[] headHash, CancellationToken ct,
        string? commandName = null)
    {
        string cmdName = commandName ?? CommandName;
        var result = new List<AutoClearing>();
        if (original.OpenItems.Count == 0) return result;
        string currency = (string)original.Header["transaction_currency"]!;
        var groups = original.Lines.Where(l => original.OpenItems.ContainsKey((int)l["line_no"]!))
            .GroupBy(l => ((Guid)l["account_id"]!, (Guid?)original.OpenItems[(int)l["line_no"]!]["partner_id"]))
            .OrderBy(g => g.Key.Item1).ThenBy(g => g.Key.Item2);
        long seq = headSeq; byte[] prev = headHash; int n = 0;
        Guid originalId = (Guid)original.Header["document_id"]!;
        foreach (var g in groups)
        {
            n++;
            seq++;
            Guid clearingId = Guid.NewGuid();
            // the key of a clearing is unique, and one reversal can write several: the key of the command with the number of the group
            string baseKey = ctx.IdempotencyKey.Length > 90 ? ctx.IdempotencyKey[..90] : ctx.IdempotencyKey;
            CommandContext gctx = ctx with { IdempotencyKey = $"{baseKey}#{n}" };
            var items = new List<AutoItem>();
            foreach (var l in g.OrderBy(l => (int)l["line_no"]!))
                items.Add(new AutoItem(originalId, (int)l["line_no"]!, currency, (decimal)l["amount_tc"]!, (decimal)l["amount_lc"]!, (decimal)l["amount_gc"]!, (decimal?)l["amount_rc"]));
            foreach (var l in g.OrderBy(l => (int)l["line_no"]!))
                items.Add(new AutoItem(mirrorId, (int)l["line_no"]!, currency, -(decimal)l["amount_tc"]!, -(decimal)l["amount_lc"]!, -(decimal)l["amount_gc"]!,
                    l["amount_rc"] is decimal rc ? -rc : null));

            var body = new Dictionary<string, object?>
            {
                ["clearing_id"] = clearingId, ["clearing_type"] = "CLEAR", ["clearing_date"] = date, ["fiscal_year"] = fiscalYear, ["fiscal_period"] = periodNo,
                ["cleared_at"] = clearedAt, ["account_id"] = g.Key.Item1, ["partner_id"] = g.Key.Item2, ["document_id"] = null, ["reset_of_clearing_id"] = null,
                ["clearing_method"] = "REVERSAL", ["matching_ref"] = null, ["source_system"] = ctx.SourceSystem, ["idempotency_key"] = gctx.IdempotencyKey,
                ["command_name"] = cmdName, ["cleared_by"] = ctx.Actor, ["correlation_id"] = ctx.CorrelationId
            };
            var itemRows = items.Select((i, k) => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
            {
                ["tenant_id"] = tenantId, ["company_id"] = companyId, ["clearing_id"] = clearingId, ["item_no"] = k + 1, ["clearing_date"] = date,
                ["open_item_document_id"] = i.DocumentId, ["open_item_line_no"] = i.LineNo, ["currency_tc"] = i.Currency,
                ["cleared_amount_tc"] = i.Tc, ["cleared_amount_lc"] = i.Lc, ["cleared_amount_gc"] = i.Gc, ["cleared_amount_rc"] = i.Rc
            }).ToList();
            byte[] rowHash = ClearingHash2.RowHash(tenantId, companyId, seq, prev, body, ClearingHash2.ItemsDigest(itemRows), null);

            var synthetic = new PostClearingRequest(companyId, g.Key.Item1, g.Key.Item2, date, "REVERSAL", null, null, []);
            await ClearingPoster.InsertClearingAsync(tx, tenantId, synthetic, gctx, clearingId, null, seq, fiscalYear, periodNo, clearedAt, prev, rowHash, "CLEAR", null, cmdName, ct);
            for (int k = 0; k < items.Count; k++)
            {
                AutoItem i = items[k];
                await ClearingPoster.InsertItemAsync(tx, tenantId, synthetic, clearingId, k + 1, i.DocumentId, i.LineNo, i.Currency, i.Tc, i.Lc, i.Gc, i.Rc, ct);
                // every item clears its line in full, so the open item is CLEARED with the amounts of its line
                await ClearingPoster.UpdateOpenItemAsync(tx, tenantId, companyId, i.DocumentId, i.LineNo, clearingId, "CLEARED", i.Tc, i.Lc, i.Gc, i.Rc, ct);
            }
            await ClearingPoster.MoveHeadAsync(tx, tenantId, companyId, "CLEARING", "", seq, rowHash, ClearingHash2.Version, ct);
            result.Add(new AutoClearing(clearingId, seq, rowHash, g.Key.Item1, g.Key.Item2, items));
            prev = rowHash;
        }
        return result;
    }

    private static async Task InsertDocumentAsync(
        TenantTransaction tx, Guid tenantId, Guid companyId, CommandContext ctx, ReverseDocumentRequest req, Guid mirrorId, Guid ledgerId,
        Guid seriesId, int fiscalYear, int period, long sequenceNo, string number, bool softOverride, DateTime postedAt, string currency,
        DateOnly reversalDate, long chainSeq, byte[] prevHash, byte[] rowHash, string mirrorType, bool system, string origin, string commandName, byte[]? detailDigest, Guid? icTransaction, Guid? icCounterpart, CancellationToken ct)
    {
        await using var cmd = tx.Command(
            "insert into core.journal_document (tenant_id, company_id, document_id, ledger_id, document_type, is_system_generated, " +
            "number_series_id, fiscal_year, sequence_no, document_number, fiscal_period, soft_close_override, document_date, posting_date, " +
            "posted_at, transaction_currency, reversal_of_document_id, reversal_reason_code, origin, source_system, idempotency_key, " +
            "command_name, posted_by, correlation_id, chain_seq, prev_hash, row_hash, hash_version, detail_digest, ic_transaction_id, ic_counterpart_company_id) " +
            "values (@t, @c, @id, @l, @dt, @sys, @s, @fy, @seq, @num, @fp, @soft, @dd, @pd, @at, @tc, @orig, @reason, @origin, @src, @key, " +
            "@cmd, @by, @corr, @cs, @prev, @row, @hv, @detail, @icx, @icc)");
        cmd.Parameters.Add(new NpgsqlParameter("icx", NpgsqlDbType.Uuid) { Value = (object?)icTransaction ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("icc", NpgsqlDbType.Uuid) { Value = (object?)icCounterpart ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("detail", NpgsqlDbType.Bytea) { Value = (object?)detailDigest ?? DBNull.Value });
        cmd.Parameters.AddWithValue("t", tenantId);
        cmd.Parameters.AddWithValue("c", companyId);
        cmd.Parameters.AddWithValue("id", mirrorId);
        cmd.Parameters.AddWithValue("l", ledgerId);
        cmd.Parameters.AddWithValue("dt", mirrorType);
        cmd.Parameters.AddWithValue("sys", system);
        cmd.Parameters.AddWithValue("origin", origin);
        cmd.Parameters.AddWithValue("s", seriesId);
        cmd.Parameters.AddWithValue("fy", fiscalYear);
        cmd.Parameters.AddWithValue("seq", sequenceNo);
        cmd.Parameters.AddWithValue("num", number);
        cmd.Parameters.AddWithValue("fp", period);
        cmd.Parameters.AddWithValue("soft", softOverride);
        cmd.Parameters.AddWithValue("dd", reversalDate);
        cmd.Parameters.AddWithValue("pd", reversalDate);
        cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = postedAt });
        cmd.Parameters.AddWithValue("tc", currency);
        cmd.Parameters.AddWithValue("orig", req.DocumentId);
        cmd.Parameters.AddWithValue("reason", req.ReasonCode);
        cmd.Parameters.AddWithValue("src", ctx.SourceSystem);
        cmd.Parameters.AddWithValue("key", ctx.IdempotencyKey);
        cmd.Parameters.AddWithValue("cmd", commandName);
        cmd.Parameters.AddWithValue("by", ctx.Actor);
        cmd.Parameters.AddWithValue("corr", ctx.CorrelationId);
        cmd.Parameters.AddWithValue("cs", chainSeq);
        cmd.Parameters.AddWithValue("prev", prevHash);
        cmd.Parameters.AddWithValue("row", rowHash);
        cmd.Parameters.AddWithValue("hv", (short)LedgerHash2.Version);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>The mirror carries the dimensions of the lines it reverses as they stand now (02, 5.3): the typed ones come with the line insert, the free ones are copied here.
    /// Nothing is checked again: a value may have been closed since the original was posted, and a reversal must still go through.</summary>
    private static async Task CopyFreeDimensionsAsync(TenantTransaction tx, Guid tenantId, Guid companyId, Guid originalId, Guid mirrorId, CancellationToken ct)
    {
        await using var cmd = tx.Command(
            "insert into core.journal_line_dimension (tenant_id, company_id, document_id, line_no, dimension_type_id, dimension_value_id) " +
            "select d.tenant_id, d.company_id, @m, ml.line_no, d.dimension_type_id, d.dimension_value_id " +
            "from core.journal_line_dimension d join core.journal_line ml on ml.tenant_id = d.tenant_id and ml.company_id = d.company_id " +
            "and ml.document_id = @m and ml.reversed_line_no = d.line_no " +
            "where d.tenant_id = @t and d.company_id = @c and d.document_id = @o");
        cmd.Parameters.AddWithValue("t", tenantId);
        cmd.Parameters.AddWithValue("c", companyId);
        cmd.Parameters.AddWithValue("o", originalId);
        cmd.Parameters.AddWithValue("m", mirrorId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task InsertLineAsync(TenantTransaction tx, Dictionary<string, object?> m, Guid originalId, CancellationToken ct)
    {
        await using var cmd = tx.Command(
            "insert into core.journal_line (tenant_id, company_id, document_id, line_no, ledger_id, line_type, account_id, posting_date, " +
            "fiscal_year, fiscal_period, reversed_line_no, tax_code_id, amount_tc, amount_lc, currency_lc, rate_lc, rate_lc_table, " +
            "amount_gc, currency_gc, rate_gc, rate_gc_table, amount_rc, currency_rc, rate_rc, rate_rc_table, rate_type, rate_date, " +
            "ic_counterpart_company_id, cost_center_id, project_id, profit_center_id, business_unit_id) " +
            "values (@t, @c, @d, @n, @l, @lt, @a, @pd, @fy, @fp, @rev, @tax, @tc, @lc, @clc, @rlc, @rlct, @gc, @cgc, @rgc, @rgct, @rc, @crc, @rrc, @rrct, " +
            "@rt, @rd, @ic, " + string.Join(", ", new[] { "cost_center_id", "project_id", "profit_center_id", "business_unit_id" }.Select(c =>
                $"(select o.{c} from core.journal_line o where o.tenant_id = @t and o.company_id = @c and o.document_id = @orig and o.line_no = @rev)")) + ")");
        cmd.Parameters.AddWithValue("orig", originalId);
        void Add(string name, string key, NpgsqlDbType type) =>
            cmd.Parameters.Add(new NpgsqlParameter(name, type) { Value = m[key] ?? DBNull.Value });
        Add("t", "tenant_id", NpgsqlDbType.Uuid); Add("c", "company_id", NpgsqlDbType.Uuid); Add("d", "document_id", NpgsqlDbType.Uuid);
        Add("n", "line_no", NpgsqlDbType.Integer); Add("l", "ledger_id", NpgsqlDbType.Uuid); Add("lt", "line_type", NpgsqlDbType.Text);
        Add("a", "account_id", NpgsqlDbType.Uuid); Add("pd", "posting_date", NpgsqlDbType.Date); Add("fy", "fiscal_year", NpgsqlDbType.Integer);
        Add("fp", "fiscal_period", NpgsqlDbType.Integer); Add("rev", "reversed_line_no", NpgsqlDbType.Integer);
        Add("tax", "tax_code_id", NpgsqlDbType.Uuid); Add("tc", "amount_tc", NpgsqlDbType.Numeric); Add("lc", "amount_lc", NpgsqlDbType.Numeric);
        Add("clc", "currency_lc", NpgsqlDbType.Text); Add("rlc", "rate_lc", NpgsqlDbType.Numeric); Add("rlct", "rate_lc_table", NpgsqlDbType.Numeric);
        Add("gc", "amount_gc", NpgsqlDbType.Numeric); Add("cgc", "currency_gc", NpgsqlDbType.Text); Add("rgc", "rate_gc", NpgsqlDbType.Numeric);
        Add("rgct", "rate_gc_table", NpgsqlDbType.Numeric); Add("rc", "amount_rc", NpgsqlDbType.Numeric); Add("crc", "currency_rc", NpgsqlDbType.Text);
        Add("rrc", "rate_rc", NpgsqlDbType.Numeric); Add("rrct", "rate_rc_table", NpgsqlDbType.Numeric);
        Add("rt", "rate_type", NpgsqlDbType.Text); Add("rd", "rate_date", NpgsqlDbType.Date); Add("ic", "ic_counterpart_company_id", NpgsqlDbType.Uuid);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static CommandResult<PostedDocument> Reject(CommandError error) => CommandResult<PostedDocument>.Rejected([error]);
}
