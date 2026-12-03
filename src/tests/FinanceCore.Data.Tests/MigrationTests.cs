using System.Text.Json;
using FinanceCore.Core.Commands;
using FinanceCore.Core.Masters;
using FinanceCore.Core.Migration;

namespace FinanceCore.Data.Tests;

/// <summary>The migration batch (13): opening balances and open items of a DRAFT company, from the open to the seal.</summary>
[Collection("db")]
public class MigrationTests
{
    private static string Describe<T>(CommandResult<T> r) => RevaluationTests.Describe(r);
    private static string[] Codes<T>(CommandResult<T> r) => RevaluationTests.Codes(r);
    private static CommandContext Manage(TestTenant t, string key) => t.Context(key, "migration.manage");
    private static CommandContext Stage(TestTenant t, string key) => t.Context(key, "migration.stage");
    private static CommandContext Commit(TestTenant t, string key) => t.Context(key, "migration.commit");
    private static JsonElement J(object o) => JsonSerializer.SerializeToElement(o);

    private sealed record Setup(TestTenant T, MigrationCommands Cmds);

    /// <summary>A DRAFT DKK company (group and reporting currency EUR) with its accounts, the two migration roles, the series of the migration documents, the year 2026 and a partner.</summary>
    private static async Task<Setup> SetupAsync(bool series = true, bool roles = true)
    {
        var t = await TestTenant.CreateAsync(bare: true);
        await t.ExecuteAsync("""
            insert into core.gl_account (tenant_id, company_id, account_id, account_no, name, account_type, tax_code_rule, open_item_mode) values
              (@t, @c, gen_random_uuid(), '1300', 'Receivables', 'ASSET', 'FORBIDDEN', 'CONTROL'),
              (@t, @c, gen_random_uuid(), '1900', 'Bank clearing', 'ASSET', 'FORBIDDEN', 'GL_OPEN_ITEM'),
              (@t, @c, gen_random_uuid(), '1800', 'Migration clearing', 'ASSET', 'FORBIDDEN', 'NONE'),
              (@t, @c, gen_random_uuid(), '1810', 'History result', 'EQUITY', 'FORBIDDEN', 'NONE'),
              (@t, @c, gen_random_uuid(), '2000', 'Share capital', 'EQUITY', 'FORBIDDEN', 'NONE');
            insert into core.account_role_assignment (tenant_id, company_id, role_code, account_id, effective_from)
              select @t, @c, v.role, g.account_id, timestamptz '2026-01-01 00:00:00+00' from (values ('MIGRATION_CLEARING', '1800'), ('HISTORY_RESULT', '1810')) v(role, no)
              join core.gl_account g on g.tenant_id = @t and g.company_id = @c and g.account_no = v.no where @roles;
            """, ("roles", roles));
        if (series)
            await t.ExecuteAsync("""
                insert into core.number_series (tenant_id, company_id, series_id, series_code, prefix, include_fiscal_year, separator, number_length, is_legal)
                  values (@t, @c, gen_random_uuid(), 'MIG', 'MG', true, '-', 6, false);
                insert into core.number_series_assignment (tenant_id, company_id, document_type, series_id, effective_from, created_by)
                  select @t, @c, ty, (select series_id from core.number_series where tenant_id = @t and series_code = 'MIG'), date '2026-01-01', 'test'
                  from unnest(array['OPENING', 'OPENING_ITEMS']) ty;
                """);
        var year = await new FiscalYearOpener(t.App).OpenAsync(t.TenantId, t.Context("year", "period.admin"), new(t.CompanyId, 2026));
        Assert.True(year.Status == CommandStatus.Ok, Describe(year));
        var partner = await new PartnerCommands(t.App).CreateAsync(t.TenantId, t.Context("partner", "write.master"), new CreatePartnerRequest(
            new Dictionary<string, object?> { ["partner_code"] = "ACME", ["partner_kind"] = "ORGANISATION", ["is_customer"] = true },
            new Dictionary<string, object?> { ["legal_name"] = "Acme A/S", ["country_code"] = "DK" },
            [new PartnerRelationInput(t.CompanyId, new Dictionary<string, object?> { ["is_customer"] = true })]));
        Assert.True(partner.Status == CommandStatus.Ok, Describe(partner));
        return new Setup(t, new MigrationCommands(t.App));
    }

    private static OpenBatchRequest OpenReq(TestTenant t, string date = "2026-04-01") => new(t.CompanyId, DateOnly.Parse(date), "LEGACY");

    private static StageRecordInput Bal(string account, decimal lc, decimal gc, string? @ref = null) =>
        new(RecordTypes.OpeningBalance, @ref ?? "BAL-" + account, J(new { account_no = account, balance_lc = lc, balance_gc = gc, balance_rc = gc }));

    private static StageRecordInput Item(string @ref, string account, string? partner, string ccy, decimal tc, decimal lc, decimal gc, string due = "2026-04-15") =>
        new(partner is null ? RecordTypes.GlOpenItem : RecordTypes.OpenItem, @ref, J(new
        {
            account_no = account, partner_code = partner, document_date = "2026-03-01", posting_date = "2026-03-02", due_date = due, currency = ccy,
            amount_tc = tc, amount_lc = lc, amount_gc = gc, amount_rc = gc, legacy_document_ref = @ref
        }));

    private static ControlTotalInput Tb(string account, decimal lc, decimal gc) => new(ControlKinds.TbByAccount, account, null, lc, gc, gc);
    private static ControlTotalInput Items(string account, decimal lc, decimal gc) => new(ControlKinds.OpenItemsByAccount, account, null, lc, gc, gc);

    /// <summary>A consistent opening: bank 8000, receivables 1900 (DKK 1200 and USD 100 at 7.00), a GL open item of 100 and share capital of 10000.</summary>
    private static StageRecordInput[] GoodRecords() =>
    [
        Bal("1000", 8000m, 1072m), Bal("2000", -10000m, -1340.2m),
        Item("INV-1", "1300", "ACME", "DKK", 1200m, 1200m, 160.8m), Item("INV-2", "1300", "ACME", "USD", 100m, 700m, 94m), Item("GL-1", "1900", null, "DKK", 100m, 100m, 13.4m)
    ];

    private static ControlTotalInput[] GoodTotals() =>
        [Tb("1000", 8000m, 1072m), Tb("2000", -10000m, -1340.2m), Tb("1300", 1900m, 254.8m), Tb("1900", 100m, 13.4m), Items("1300", 1900m, 254.8m), Items("1900", 100m, 13.4m)];

    private static async Task<Guid> ReadyBatchAsync(Setup s, StageRecordInput[]? records = null, ControlTotalInput[]? totals = null)
    {
        var t = s.T;
        var open = await s.Cmds.OpenAsync(t.TenantId, Manage(t, "open"), OpenReq(t));
        Assert.True(open.Status == CommandStatus.Ok, Describe(open));
        Guid batch = open.Value!.BatchId;
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.DeclareTotalsAsync(t.TenantId, Manage(t, "totals"), new(batch, totals ?? GoodTotals()))).Status);
        var staged = await s.Cmds.StageAsync(t.TenantId, Stage(t, "stage"), new(batch, records ?? GoodRecords()));
        Assert.True(staged.Status == CommandStatus.Ok, Describe(staged));
        Assert.True(staged.Value!.Records!.All(r => r.Status == "VALID"), string.Join("; ", staged.Value.Records!.SelectMany(r => r.Errors.Select(e => r.LegacyRef + " " + e.Code + " " + e.Path))));
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.ValidateAsync(t.TenantId, Manage(t, "validate"), new(batch))).Status);
        var rec = await s.Cmds.ReconcileAsync(t.TenantId, Manage(t, "reconcile"), new(batch));
        Assert.True(rec.Status == CommandStatus.Ok && rec.Value!.Status == "RECONCILED", Describe(rec) + " " + string.Join("; ", rec.Value?.Reconciliation?.Where(r => r.Result == "FAIL").Select(r => r.CheckCode + " " + r.Key) ?? []));
        return batch;
    }

    private static async Task AssertLedgerOk(TestTenant t)
    {
        var v = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("verify", "chain.verify"), new(t.CompanyId, "LEDGER"));
        Assert.True(v.Status == CommandStatus.Ok && v.Value!.Ok, Describe(v) + " " + string.Join("; ", v.Value?.Breaks.Select(b => $"{b.Code} {b.ChainSeq}") ?? []));
    }

    [Fact]
    public async Task ABatchGoesFromOpenToSealedAndLeavesTheLedgerAtTheDeclaredTrialBalance()
    {
        var s = await SetupAsync();
        var t = s.T;
        Guid batch = await ReadyBatchAsync(s);

        var committed = await s.Cmds.CommitAsync(t.TenantId, Commit(t, "commit"), new(batch));
        Assert.True(committed.Status == CommandStatus.Ok, Describe(committed));
        Assert.Equal(("COMMITTED", 3), (committed.Value!.Status, committed.Value.Documents));   // the opening, the DKK items and the USD items
        Assert.Equal([("OPENING_GL", "DONE"), ("OPEN_ITEMS", "DONE")], committed.Value.Chunks!.Select(c => (c.Area, c.Status)).ToArray());

        Assert.Equal(3L, await t.ScalarAsync<long>("select count(*) from core.journal_document where tenant_id = @t and origin = 'MIGRATION' and migration_batch_id = @b", ("b", batch)));
        Assert.Equal(new[] { "OPENING", "OPENING_ITEMS", "OPENING_ITEMS" }, await Types(t));
        Assert.Equal("USD", await t.ScalarAsync<string>("select transaction_currency from core.journal_document where tenant_id = @t and document_type = 'OPENING_ITEMS' and transaction_currency <> 'DKK'"));
        Assert.Equal(3L, await t.ScalarAsync<long>("select count(*) from core.journal_line_open_item where tenant_id = @t"));
        Assert.Equal("ACME", await t.ScalarAsync<string>("select p.partner_code from core.journal_line_open_item o join core.business_partner p on p.tenant_id = o.tenant_id and p.partner_id = o.partner_id where o.tenant_id = @t and o.legacy_document_ref = 'INV-1'"));
        Assert.Equal(0m, await Balance(t, "1800"));                   // MIGRATION_CLEARING nets to zero
        Assert.Equal(8000m, await Balance(t, "1000"));
        Assert.Equal(1900m, await Balance(t, "1300"));
        Assert.Equal(-10000m, await Balance(t, "2000"));
        Assert.Equal("DRAFT", await t.ScalarAsync<string>("select status from core.company where tenant_id = @t and company_id = @c", ("c", t.CompanyId)));
        Assert.Equal(0L, await t.ScalarAsync<long>("select count(*) from core.outbox_event where tenant_id = @t and event_type like 'ledger.%'"));   // no event per record or document
        await AssertLedgerOk(t);

        var sealedBatch = await s.Cmds.SealAsync(t.TenantId, Commit(t, "seal"), new(batch));
        Assert.True(sealedBatch.Status == CommandStatus.Ok, Describe(sealedBatch));
        Assert.Equal("SEALED", sealedBatch.Value!.Status);
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.outbox_event where tenant_id = @t and event_type = 'migration.sealed'"));
        Assert.Equal(5L, await t.ScalarAsync<long>("select count(*) from core.outbox_event where tenant_id = @t and event_type = 'migration.batch_status_changed'"));   // open, validated, reconciled, committing, committed
        Assert.True(await t.ScalarAsync<long>("select count(*) from core.chain_anchor where tenant_id = @t and anchor_state = 'PENDING'") >= 1);
        Assert.Equal(["MIGRATION.BATCH_STATUS_INVALID"], Codes(await s.Cmds.SealAsync(t.TenantId, Commit(t, "seal2"), new(batch))));
        Assert.Equal(["MIGRATION.ABORT_NOT_ALLOWED"], Codes(await s.Cmds.AbortAsync(t.TenantId, Manage(t, "abort"), new(batch))));
        // the replay of the seal
        Assert.True((await s.Cmds.SealAsync(t.TenantId, Commit(t, "seal"), new(batch))).IdempotentReplay);
    }

    private static async Task<string[]> Types(TestTenant t)
    {
        await using var admin = await t.OpenAdminAsync();
        await using var cmd = new Npgsql.NpgsqlCommand("select document_type from core.journal_document where tenant_id = @t order by chain_seq", admin);
        cmd.Parameters.AddWithValue("t", t.TenantId);
        var list = new List<string>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add(r.GetString(0));
        return list.ToArray();
    }

    private static Task<decimal> Balance(TestTenant t, string account) => t.ScalarAsync<decimal>(
        "select coalesce(sum(l.amount_lc), 0) from core.journal_line l join core.gl_account a on a.tenant_id = l.tenant_id and a.account_id = l.account_id where l.tenant_id = @t and a.account_no = @n", ("n", account));

    [Fact]
    public async Task RecordsAreValidatedOnReceiptAndAFixSupersedesTheBadRecord()
    {
        var s = await SetupAsync();
        var t = s.T;
        var batch = (await s.Cmds.OpenAsync(t.TenantId, Manage(t, "open"), OpenReq(t))).Value!.BatchId;
        var bad = new[]
        {
            Bal("8888", 1m, 1m),                                            // no such account
            Bal("1300", 1m, 1m),                                            // a subledger account takes no balance
            Item("INV-1", "1300", "NOBODY", "DKK", 10m, 10m, 1.3m),         // no such partner
            Item("INV-2", "1300", "ACME", "XXX", 10m, 10m, 1.3m),           // currency not enabled
            Item("INV-3", "1900", "ACME", "DKK", 10m, 10m, 1.3m),           // a GL open item has no partner (shape)
            Item("INV-4", "1300", "ACME", "DKK", 10m, -10m, 1.3m),          // the signs disagree
            new(RecordTypes.OpeningBalance, "BAL-X", J(new { account_no = "1000", surprise = 1 }))   // an unknown field
        };
        var staged = await s.Cmds.StageAsync(t.TenantId, Stage(t, "stage"), new(batch, bad));
        Assert.True(staged.Status == CommandStatus.Ok, Describe(staged));
        Assert.All(staged.Value!.Records!, r => Assert.Equal("INVALID", r.Status));
        Assert.Equal(7, staged.Value.InvalidCount);
        Assert.Contains("ACCOUNT.NOT_FOUND", staged.Value.Records![0].Errors.Select(e => e.Code));
        Assert.Contains("MASTER.PARTNER_NOT_FOUND", staged.Value.Records![2].Errors.Select(e => e.Code));
        Assert.Contains("CONFIG.CURRENCY_NOT_ENABLED", staged.Value.Records![3].Errors.Select(e => e.Code));
        Assert.Equal(["MIGRATION.RECORDS_INVALID"], Codes(await s.Cmds.ValidateAsync(t.TenantId, Manage(t, "validate"), new(batch))));

        // a record with the same type and legacy_ref supersedes the earlier one
        var fixes = bad.Select(b => b.RecordType == RecordTypes.OpeningBalance ? Bal("1000", 1m, 1m, b.LegacyRef) : Item(b.LegacyRef, "1300", "ACME", "DKK", 10m, 10m, 1.3m)).ToArray();
        var fixedRecords = await s.Cmds.StageAsync(t.TenantId, Stage(t, "fix"), new(batch, fixes));
        Assert.Equal(0, fixedRecords.Value!.InvalidCount);
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.ValidateAsync(t.TenantId, Manage(t, "validate2"), new(batch))).Status);

        Assert.Equal(["MIGRATION.RECORD_TYPE_INVALID"], Codes(await s.Cmds.StageAsync(t.TenantId, Stage(t, "t"), new(batch, [new("OPEN_SALES_ORDER_LINE", "x", J(new { }))]))));
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await s.Cmds.StageAsync(t.TenantId, Manage(t, "p"), new(batch, GoodRecords()))));
        Assert.Equal(["MIGRATION.CONTROL_KIND_INVALID"], Codes(await s.Cmds.DeclareTotalsAsync(t.TenantId, Manage(t, "k"), new(batch, [new("STOCK_QTY_BY_ITEM", "x", null, 1m, 1m, 1m)]))));
    }

    [Fact]
    public async Task AReconciliationThatFailsBlocksTheCommitAndAChangedRecordNeedsANewOne()
    {
        var s = await SetupAsync();
        var t = s.T;
        var batch = (await s.Cmds.OpenAsync(t.TenantId, Manage(t, "open"), OpenReq(t))).Value!.BatchId;
        // the open items of 1300 are 1 DKK short of the declared balance, and the trial balance does not net to zero
        var totals = GoodTotals().Select(x => x.Key1 == "1300" && x.ControlKind == ControlKinds.TbByAccount ? x with { AmountLc = 1901m } : x).ToArray();
        await s.Cmds.DeclareTotalsAsync(t.TenantId, Manage(t, "totals"), new(batch, totals));
        await s.Cmds.StageAsync(t.TenantId, Stage(t, "stage"), new(batch, GoodRecords()));
        await s.Cmds.ValidateAsync(t.TenantId, Manage(t, "validate"), new(batch));

        var failed = await s.Cmds.ReconcileAsync(t.TenantId, Manage(t, "r1"), new(batch));
        Assert.Equal("VALIDATED", failed.Value!.Status);
        var failing = failed.Value.Reconciliation!.Where(r => r.Result == "FAIL").Select(r => r.CheckCode).ToArray();
        Assert.Contains("TB_BALANCES", failing);
        Assert.Contains("OPEN_ITEMS_VS_TB", failing);
        Assert.Contains("ZERO_TOLERANCE", failing);
        Assert.Equal(["MIGRATION.RECONCILIATION_MISSING"], Codes(await s.Cmds.CommitAsync(t.TenantId, Commit(t, "c1"), new(batch))));

        // the corrected total passes, and a record staged afterwards takes the batch back to OPEN
        await s.Cmds.DeclareTotalsAsync(t.TenantId, Manage(t, "totals2"), new(batch, [Tb("1300", 1900m, 254.8m)]));
        Assert.Equal("RECONCILED", (await s.Cmds.ReconcileAsync(t.TenantId, Manage(t, "r2"), new(batch))).Value!.Status);
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.migration_batch where tenant_id = @t and status = 'RECONCILED' and accepted_reconciliation_id is not null"));
        var restaged = await s.Cmds.StageAsync(t.TenantId, Stage(t, "stage2"), new(batch, [Bal("1000", 8000m, 1072m)]));
        Assert.Equal("OPEN", restaged.Value!.Status);
        Assert.Equal(["MIGRATION.RECONCILIATION_MISSING"], Codes(await s.Cmds.CommitAsync(t.TenantId, Commit(t, "c2"), new(batch))));
    }

    [Fact]
    public async Task AChunkThatFailsIsResumedAfterTheFix()
    {
        var s = await SetupAsync(series: false);
        var t = s.T;
        Guid batch = await ReadyBatchAsync(s);

        var failed = await s.Cmds.CommitAsync(t.TenantId, Commit(t, "c1"), new(batch));
        Assert.Equal(["MIGRATION.CHUNK_FAILED"], Codes(failed));
        Assert.Equal("SERIES.NO_ASSIGNMENT", failed.Errors[0].Params!["failure_codes"]);
        Assert.Equal("COMMITTING", await t.ScalarAsync<string>("select status from core.migration_batch where tenant_id = @t and batch_id = @b", ("b", batch)));
        Assert.Equal("FAILED", await t.ScalarAsync<string>("select status from core.migration_commit_chunk where tenant_id = @t and batch_id = @b and chunk_no = 1", ("b", batch)));
        Assert.Equal(0L, await t.ScalarAsync<long>("select count(*) from core.journal_document where tenant_id = @t"));   // nothing was posted: a chunk is atomic

        await t.ExecuteAsync("""
            insert into core.number_series (tenant_id, company_id, series_id, series_code, prefix, include_fiscal_year, separator, number_length, is_legal)
              values (@t, @c, gen_random_uuid(), 'MIG', 'MG', true, '-', 6, false);
            insert into core.number_series_assignment (tenant_id, company_id, document_type, series_id, effective_from, created_by)
              select @t, @c, ty, (select series_id from core.number_series where tenant_id = @t and series_code = 'MIG'), date '2026-01-01', 'test' from unnest(array['OPENING', 'OPENING_ITEMS']) ty;
            insert into core.number_range_counter (tenant_id, company_id, series_id, fiscal_year, last_number)
              select @t, @c, series_id, 2026, 0 from core.number_series where tenant_id = @t and series_code = 'MIG';
            """);
        var resumed = await s.Cmds.CommitAsync(t.TenantId, Commit(t, "c2"), new(batch));
        Assert.True(resumed.Status == CommandStatus.Ok, Describe(resumed));
        Assert.Equal(("COMMITTED", 3), (resumed.Value!.Status, resumed.Value.Documents));
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.SealAsync(t.TenantId, Commit(t, "seal"), new(batch))).Status);
        await AssertLedgerOk(t);
    }

    [Fact]
    public async Task OpeningABatchChecksTheCompanyTheCutoverTheRolesAndTheOtherBatches()
    {
        var s = await SetupAsync();
        var t = s.T;
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await s.Cmds.OpenAsync(t.TenantId, t.Context("a"), OpenReq(t))));
        Assert.Equal(["MIGRATION.CUTOVER_NOT_PERIOD_START"], Codes(await s.Cmds.OpenAsync(t.TenantId, Manage(t, "b"), OpenReq(t, "2026-04-15"))));
        Assert.Equal(["MIGRATION.CUTOVER_YEAR_NOT_OPEN"], Codes(await s.Cmds.OpenAsync(t.TenantId, Manage(t, "c"), OpenReq(t, "2030-01-01"))));
        Assert.Equal(["SCHEMA.INVALID_VALUE"], Codes(await s.Cmds.OpenAsync(t.TenantId, Manage(t, "d"), new(t.CompanyId, new DateOnly(2026, 4, 1), " "))));

        var open = await s.Cmds.OpenAsync(t.TenantId, Manage(t, "open"), OpenReq(t));
        Assert.Equal(("OPEN", 0), (open.Value!.Status, open.Value.RecordCount));
        Assert.True((await s.Cmds.OpenAsync(t.TenantId, Manage(t, "open"), OpenReq(t))).IdempotentReplay);
        Assert.Equal(["MIGRATION.BATCH_EXISTS"], Codes(await s.Cmds.OpenAsync(t.TenantId, Manage(t, "open2"), OpenReq(t))));

        // an aborted batch frees the company, and nothing but the S columns of a batch ever changes
        Assert.Equal("ABORTED", (await s.Cmds.AbortAsync(t.TenantId, Manage(t, "abort"), new(open.Value.BatchId))).Value!.Status);
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.OpenAsync(t.TenantId, Manage(t, "open3"), OpenReq(t))).Status);
        await Assert.ThrowsAnyAsync<Exception>(() => t.ExecuteAsync("update core.migration_batch set cutover_date = date '2026-05-01' where tenant_id = @t"));

        var ready = await TestTenant.CreateReadyAsync();
        Assert.Equal(["MIGRATION.COMPANY_NOT_DRAFT"], Codes(await new MigrationCommands(ready.App).OpenAsync(ready.TenantId, Manage(ready, "o"), OpenReq(ready))));

        var noRole = await SetupAsync(roles: false);
        Assert.Equal(["CONFIG.ROLE_NOT_ASSIGNED"], Codes(await noRole.Cmds.OpenAsync(noRole.T.TenantId, Manage(noRole.T, "o"), OpenReq(noRole.T))));
    }

    private static CommandContext As(TestTenant t, string actor, string key, params string[] permissions) =>
        new(key, "corr-" + key, actor, new HashSet<string>(permissions));

    private static async Task<string> StatusOf(TestTenant t, Guid batch) =>
        await t.ScalarAsync<string>("select status from core.migration_batch where tenant_id = @t and batch_id = @b", ("b", batch));

    [Fact]
    public async Task AProductionTenantNeedsASecondIdentityForTheCommitAndTheSeal()
    {
        var s = await SetupAsync();
        var t = s.T;
        Guid batch = await ReadyBatchAsync(s);
        await t.ExecuteAsync("update platform.tenant set purpose = 'PRODUCTION' where tenant_id = @t");

        // nothing is requested yet, and a request that is not there cannot be approved
        Assert.Equal(["MIGRATION.NO_PENDING_REQUEST"], Codes(await s.Cmds.ApproveAsync(t.TenantId, Commit(t, "a0"), new(batch))));

        var request = await s.Cmds.CommitAsync(t.TenantId, Commit(t, "c1"), new(batch));
        Assert.True(request.Status == CommandStatus.Ok, Describe(request));
        Assert.Equal(("COMMIT", "tester", "RECONCILED"), (request.Value!.PendingApproval, request.Value.RequestedBy, request.Value.Status));
        Assert.Empty(request.Value.Chunks!);
        Assert.Equal(0L, await t.ScalarAsync<long>("select count(*) from core.journal_document where tenant_id = @t"));
        Assert.Equal("COMMIT", (await s.Cmds.CommitAsync(t.TenantId, Commit(t, "c2"), new(batch))).Value!.PendingApproval);   // a second call only repeats the request
        Assert.Equal(["MIGRATION.APPROVER_NOT_DISTINCT"], Codes(await s.Cmds.ApproveAsync(t.TenantId, Commit(t, "a1"), new(batch))));
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await s.Cmds.ApproveAsync(t.TenantId, As(t, "second", "a2", "migration.manage"), new(batch))));

        var committed = await s.Cmds.ApproveAsync(t.TenantId, As(t, "second", "a3", "migration.commit"), new(batch));
        Assert.True(committed.Status == CommandStatus.Ok, Describe(committed));
        Assert.Equal(("COMMITTED", 3, null), (committed.Value!.Status, committed.Value.Documents, committed.Value.PendingApproval));
        Assert.Equal("second", await t.ScalarAsync<string>("select commit_approved_by from core.migration_batch where tenant_id = @t and batch_id = @b", ("b", batch)));
        Assert.True((await s.Cmds.ApproveAsync(t.TenantId, As(t, "second", "a3", "migration.commit"), new(batch))).IdempotentReplay);

        var sealRequest = await s.Cmds.SealAsync(t.TenantId, Commit(t, "s1"), new(batch));
        Assert.Equal(("SEAL", "COMMITTED"), (sealRequest.Value!.PendingApproval, sealRequest.Value.Status));
        Assert.Equal(["MIGRATION.APPROVER_NOT_DISTINCT"], Codes(await s.Cmds.ApproveAsync(t.TenantId, Commit(t, "a4"), new(batch))));
        var sealedBatch = await s.Cmds.ApproveAsync(t.TenantId, As(t, "second", "a5", "migration.commit"), new(batch));
        Assert.True(sealedBatch.Status == CommandStatus.Ok && sealedBatch.Value!.Status == "SEALED", Describe(sealedBatch));
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.outbox_event where tenant_id = @t and event_type = 'migration.sealed'"));
        Assert.Equal("second", await t.ScalarAsync<string>("select seal_approved_by from core.migration_batch where tenant_id = @t and batch_id = @b", ("b", batch)));
        // the database holds the rule too: an approver is never the requester
        await Assert.ThrowsAnyAsync<Exception>(() => t.ExecuteAsync("update core.migration_batch set seal_approved_by = seal_requested_by where tenant_id = @t"));
    }

    [Fact]
    public async Task ARequestIsCancelledByAChangedRecordAndOtherTenantsNeedNoApproval()
    {
        var s = await SetupAsync();
        var t = s.T;
        Guid batch = await ReadyBatchAsync(s);
        await t.ExecuteAsync("update platform.tenant set purpose = 'PRODUCTION' where tenant_id = @t");
        Assert.Equal("COMMIT", (await s.Cmds.CommitAsync(t.TenantId, Commit(t, "c1"), new(batch))).Value!.PendingApproval);

        // a changed record takes the batch back to OPEN and the request with it (13, Q13)
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.StageAsync(t.TenantId, Stage(t, "restage"), new(batch, [Bal("2000", -10000m, -1340.2m, "BAL-2000")]))).Status);
        Assert.Equal("OPEN", await StatusOf(t, batch));
        Assert.Equal(0L, await t.ScalarAsync<long>("select count(*) from core.migration_batch where tenant_id = @t and batch_id = @b and commit_requested_by is not null", ("b", batch)));
        Assert.Equal(["MIGRATION.NO_PENDING_REQUEST"], Codes(await s.Cmds.ApproveAsync(t.TenantId, As(t, "second", "a1", "migration.commit"), new(batch))));

        // a rehearsal tenant needs one identity, and there is nothing to approve
        await t.ExecuteAsync("update platform.tenant set purpose = 'REHEARSAL' where tenant_id = @t");
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.ValidateAsync(t.TenantId, Manage(t, "v2"), new(batch))).Status);
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.ReconcileAsync(t.TenantId, Manage(t, "r2"), new(batch))).Status);
        var direct = await s.Cmds.CommitAsync(t.TenantId, Commit(t, "c3"), new(batch));
        Assert.Equal(("COMMITTED", null), (direct.Value!.Status, direct.Value.PendingApproval));
        Assert.Equal(["MIGRATION.NO_PENDING_REQUEST"], Codes(await s.Cmds.ApproveAsync(t.TenantId, As(t, "second", "a2", "migration.commit"), new(batch))));
    }

    [Fact]
    public async Task ARollbackReversesEveryDocumentOfTheBatchAndFreesTheCompanyForANewBatch()
    {
        var s = await SetupAsync();
        var t = s.T;
        Guid batch = await ReadyBatchAsync(s);
        Assert.Equal(["MIGRATION.ROLLBACK_NOT_ALLOWED"], Codes(await s.Cmds.RollbackAsync(t.TenantId, Commit(t, "early"), new(batch))));   // nothing is committed
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await s.Cmds.RollbackAsync(t.TenantId, Manage(t, "x"), new(batch))));
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.CommitAsync(t.TenantId, Commit(t, "commit"), new(batch))).Status);
        Assert.Equal(1900m, await Balance(t, "1300"));

        var rolled = await s.Cmds.RollbackAsync(t.TenantId, Commit(t, "rollback"), new(batch));
        Assert.True(rolled.Status == CommandStatus.Ok, Describe(rolled));
        Assert.Equal(("ROLLED_BACK", 3), (rolled.Value!.Status, rolled.Value.Documents));
        Assert.True((await s.Cmds.RollbackAsync(t.TenantId, Commit(t, "rollback"), new(batch))).IdempotentReplay);

        // the mirrors keep the type, carry the reason CORRECTION, the origin and the batch, and the originals are marked reversed
        Assert.Equal(6L, await t.ScalarAsync<long>("select count(*) from core.journal_document where tenant_id = @t and migration_batch_id = @b and origin = 'MIGRATION'", ("b", batch)));
        Assert.Equal(3L, await t.ScalarAsync<long>(
            "select count(*) from core.journal_document m join core.journal_document o on o.tenant_id = m.tenant_id and o.document_id = m.reversal_of_document_id " +
            "where m.tenant_id = @t and m.reversal_reason_code = 'CORRECTION' and m.document_type = o.document_type and m.migration_batch_id = @b and o.status = 'reversed' and o.reversed_by_document_id = m.document_id", ("b", batch)));
        foreach (string account in new[] { "1000", "1300", "1900", "2000", "1800" }) Assert.Equal(0m, await Balance(t, account));
        // the open items of the originals and of the mirrors are cleared against each other: none stays open
        Assert.Equal(6L, await t.ScalarAsync<long>("select count(*) from core.journal_line_open_item where tenant_id = @t and clearing_status = 'CLEARED'"));
        Assert.Equal(0L, await t.ScalarAsync<long>("select count(*) from core.journal_line_open_item where tenant_id = @t and clearing_status <> 'CLEARED'"));
        Assert.Equal(3L, await t.ScalarAsync<long>("select count(*) from core.clearing where tenant_id = @t and clearing_method = 'REVERSAL' and command_name = 'migration-batches:rollback'"));
        Assert.Equal(0L, await t.ScalarAsync<long>("select count(*) from core.outbox_event where tenant_id = @t and event_type like 'ledger.%'"));
        await AssertLedgerOk(t);
        var clearingChain = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("verify2", "chain.verify"), new(t.CompanyId, "CLEARING"));
        Assert.True(clearingChain.Status == CommandStatus.Ok && clearingChain.Value!.Ok, Describe(clearingChain));
        Assert.Equal("ROLLED_BACK", await StatusOf(t, batch));
        Assert.Equal(["MIGRATION.ROLLBACK_NOT_ALLOWED"], Codes(await s.Cmds.RollbackAsync(t.TenantId, Commit(t, "again"), new(batch))));
        Assert.Equal(["MIGRATION.ABORT_NOT_ALLOWED"], Codes(await s.Cmds.AbortAsync(t.TenantId, Manage(t, "abort"), new(batch))));

        // a new batch can be opened, staged and committed: the targeting sees the ledger at zero
        var second = await s.Cmds.OpenAsync(t.TenantId, Manage(t, "open2"), OpenReq(t));
        Assert.True(second.Status == CommandStatus.Ok, Describe(second));
        Guid batch2 = second.Value!.BatchId;
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.DeclareTotalsAsync(t.TenantId, Manage(t, "totals2"), new(batch2, GoodTotals()))).Status);
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.StageAsync(t.TenantId, Stage(t, "stage2"), new(batch2, GoodRecords()))).Status);
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.ValidateAsync(t.TenantId, Manage(t, "validate2"), new(batch2))).Status);
        Assert.Equal("RECONCILED", (await s.Cmds.ReconcileAsync(t.TenantId, Manage(t, "reconcile2"), new(batch2))).Value!.Status);
        var again = await s.Cmds.CommitAsync(t.TenantId, Commit(t, "commit2"), new(batch2));
        Assert.True(again.Status == CommandStatus.Ok, Describe(again));
        Assert.Equal(8000m, await Balance(t, "1000"));
        Assert.Equal(1900m, await Balance(t, "1300"));
        Assert.Equal(0m, await Balance(t, "1800"));
        var sealed2 = await s.Cmds.SealAsync(t.TenantId, Commit(t, "seal2"), new(batch2));
        Assert.True(sealed2.Status == CommandStatus.Ok && sealed2.Value!.Status == "SEALED", Describe(sealed2));
        Assert.Equal(["MIGRATION.ROLLBACK_NOT_ALLOWED"], Codes(await s.Cmds.RollbackAsync(t.TenantId, Commit(t, "late"), new(batch2))));   // the seal is final
        await AssertLedgerOk(t);
    }

    [Fact]
    public async Task TheBatchTheRecordsAndTheRunsCanBeReadWithReadAudit()
    {
        var s = await SetupAsync();
        var t = s.T;
        Guid batch = await ReadyBatchAsync(s);
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.CommitAsync(t.TenantId, Commit(t, "commit"), new(batch))).Status);
        var reads = new MigrationReads(t.App);
        CommandContext Audit(string key) => t.Context(key, "read.audit");

        var detail = await reads.GetBatchAsync(t.TenantId, Audit("g1"), new(batch));
        Assert.True(detail.Status == CommandStatus.Ok, Describe(detail));
        var d = detail.Value!;
        Assert.Equal(("COMMITTED", "LEGACY", 5, 0, 3), (d.Batch.Status, d.Batch.SourceSystem, d.RecordCount, d.InvalidCount, d.Documents));
        Assert.Equal(6, d.ControlTotals.Count);
        Assert.Equal([("OPENING_GL", "DONE"), ("OPEN_ITEMS", "DONE")], d.Chunks.Select(c => (c.Area, c.Status)).ToArray());
        var run = Assert.Single(d.Reconciliations);
        Assert.Equal((0, d.Batch.AcceptedReconciliationId), (run.Failures, (Guid?)run.ReconciliationId));
        Assert.NotNull(d.Batch.CommittedAt);

        var list = await reads.ListBatchesAsync(t.TenantId, Audit("l1"), new(t.CompanyId, "COMMITTED"));
        Assert.Equal([batch], list.Value!.Items.Select(i => i.BatchId).ToArray());
        Assert.Empty((await reads.ListBatchesAsync(t.TenantId, Audit("l2"), new(Status: "SEALED"))).Value!.Items);
        Assert.Equal(["READ.INVALID_FILTER"], Codes(await reads.ListBatchesAsync(t.TenantId, Audit("l3"), new(Status: "NOPE"))));

        var records = await reads.ListRecordsAsync(t.TenantId, Audit("r1"), new(batch, Limit: 2));
        Assert.Equal((2, true), (records.Value!.Items.Count, records.Value.Page.NextCursor is not null));
        Assert.Equal("OPENING_BALANCE", records.Value.Items[0].RecordType);
        Assert.Equal("1000", records.Value.Items[0].Payload.GetProperty("account_no").GetString());
        var rest = await reads.ListRecordsAsync(t.TenantId, Audit("r2"), new(batch, Limit: 10, Cursor: records.Value.Page.NextCursor));
        Assert.Equal((3, null), (rest.Value!.Items.Count, rest.Value.Page.NextCursor));
        Assert.Equal(2, (await reads.ListRecordsAsync(t.TenantId, Audit("r3"), new(batch, RecordType: "OPEN_ITEM"))).Value!.Items.Count);
        Assert.Empty((await reads.ListRecordsAsync(t.TenantId, Audit("r4"), new(batch, Status: "INVALID"))).Value!.Items);

        Assert.Equal(["READ.NOT_FOUND"], Codes(await reads.GetBatchAsync(t.TenantId, Audit("g2"), new(Guid.NewGuid()))));
        Assert.Equal(["READ.NOT_FOUND"], Codes(await reads.ListRecordsAsync(t.TenantId, Audit("r5"), new(Guid.NewGuid()))));
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await reads.GetBatchAsync(t.TenantId, t.Context("g3", "read.ledger"), new(batch))));
        Assert.Equal(["READ.CURSOR_INVALID"], Codes(await reads.ListRecordsAsync(t.TenantId, Audit("r6"), new(batch, Cursor: "garbage"))));
    }

    private static StageRecordInput LegacyTax(string @ref, object payload) => new(RecordTypes.LegacyTaxSummary, @ref, J(payload));

    private static object LegacyBox(string box, decimal @base, decimal tax, string? account = null, decimal? ledger = null, int period = 2, string vatId = "DK12345678") => new
    {
        registration_vat_id = vatId, fiscal_year = 2026, vat_period_no = period, return_type = "STANDARD", box_code = box, base_amount = @base, tax_amount = tax,
        vat_account_no = account, ledger_lc = ledger, ledger_gc = ledger is null ? (decimal?)null : Math.Round(ledger.Value * 0.134m, 2), ledger_rc = ledger is null ? (decimal?)null : Math.Round(ledger.Value * 0.134m, 2)
    };

    [Fact]
    public async Task TheLegacyTaxOfAPartialVatPeriodIsStagedReconciledCommittedAndRolledBack()
    {
        var s = await SetupAsync();
        var t = s.T;
        await t.ExecuteAsync("insert into core.gl_account (tenant_id, company_id, account_id, account_no, name, account_type, tax_code_rule, open_item_mode) values (@t, @c, gen_random_uuid(), '2700', 'VAT payable', 'LIABILITY', 'FORBIDDEN', 'NONE'), " +
            "(@t, @c, gen_random_uuid(), '1000', 'Bank', 'ASSET', 'FORBIDDEN', 'NONE') on conflict do nothing");
        var reg = await new TaxCommands(t.App).CreateRegistrationAsync(t.TenantId, t.Context("reg", "write.config"), new(new Dictionary<string, object?>
        {
            ["company_id"] = t.CompanyId, ["country_code"] = "DK", ["vat_id"] = "DK12345678", ["scheme"] = "STANDARD", ["filing_frequency"] = "QUARTERLY",
            ["correction_method"] = "ADJUST_NEXT", ["return_currency"] = "DKK", ["valid_from"] = "2026-01-01"
        }));
        Assert.True(reg.Status == CommandStatus.Ok, Describe(reg));

        // the cutover is the first of May: inside the second quarter, which is the VAT period of the legacy tax
        var open = await s.Cmds.OpenAsync(t.TenantId, Manage(t, "open"), OpenReq(t, "2026-05-01"));
        Assert.True(open.Status == CommandStatus.Ok, Describe(open));
        Guid batch = open.Value!.BatchId;
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.DeclareTotalsAsync(t.TenantId, Manage(t, "totals"), new(batch, [Tb("1000", 250m, 33.5m), Tb("2700", -250m, -33.5m)]))).Status);

        // the checks of a record: the registration, the period, the keys of the return type
        var bad = await s.Cmds.StageAsync(t.TenantId, Stage(t, "stage-bad"), new(batch,
        [
            LegacyTax("L-REG", LegacyBox("B2", -1000m, -250m, vatId: "DK99999999")),
            LegacyTax("L-PERIOD", LegacyBox("B2", -1000m, -250m, period: 1)),
            LegacyTax("L-NOBOX", new { registration_vat_id = "DK12345678", fiscal_year = 2026, vat_period_no = 2, return_type = "STANDARD", base_amount = 1m, tax_amount = 1m }),
            LegacyTax("L-ACCOUNT", LegacyBox("B2", -1000m, -250m, account: "NOPE", ledger: -250m))
        ]));
        Assert.True(bad.Status == CommandStatus.Ok, Describe(bad));
        string[][] codes = bad.Value!.Records!.Select(r => r.Errors.Select(e => e.Code).ToArray()).ToArray();
        Assert.Equal(["VAT.NO_REGISTRATION"], codes[0]);
        Assert.Equal(["MIGRATION.LEGACY_TAX_PERIOD_INVALID"], codes[1]);
        Assert.Equal(["SCHEMA.INVALID_VALUE"], codes[2]);
        Assert.Equal(["ACCOUNT.NOT_FOUND"], codes[3]);

        // a ledger amount that differs from the declared balance of the VAT account fails the reconciliation; the same record again supersedes it
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.StageAsync(t.TenantId, Stage(t, "stage-1"), new(batch,
        [
            Bal("1000", 250m, 33.5m), Bal("2700", -250m, -33.5m),
            LegacyTax("L-B1", LegacyBox("B1", 1000m, 0m)), LegacyTax("L-B2", LegacyBox("B2", -1000m, -250m, "2700", -200m))
        ]))).Status);
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.StageAsync(t.TenantId, Stage(t, "stage-2"), new(batch, [LegacyTax("L-REG", LegacyBox("B2", 0m, 0m)), LegacyTax("L-PERIOD", LegacyBox("B2", 0m, 0m)), LegacyTax("L-NOBOX", LegacyBox("B3", 0m, 0m)), LegacyTax("L-ACCOUNT", LegacyBox("B4", 0m, 0m))]))).Status);
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.ValidateAsync(t.TenantId, Manage(t, "validate"), new(batch))).Status);
        var failed = await s.Cmds.ReconcileAsync(t.TenantId, Manage(t, "rec-1"), new(batch));
        Assert.Equal("VALIDATED", failed.Value!.Status);
        Assert.Contains(failed.Value.Reconciliation!, r => r is { CheckCode: "VAT_VS_TB", Key: "2700", Result: "FAIL" });
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.StageAsync(t.TenantId, Stage(t, "stage-3"), new(batch, [LegacyTax("L-B2", LegacyBox("B2", -1000m, -250m, "2700", -250m))]))).Status);
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.ValidateAsync(t.TenantId, Manage(t, "validate-2"), new(batch))).Status);
        var good = await s.Cmds.ReconcileAsync(t.TenantId, Manage(t, "rec-2"), new(batch));
        Assert.True(good.Value!.Status == "RECONCILED", Describe(good) + " " + string.Join("; ", good.Value.Reconciliation!.Where(r => r.Result == "FAIL").Select(r => r.CheckCode + " " + r.Key)));
        Assert.DoesNotContain(good.Value.Reconciliation!, r => r.CheckCode == "VAT_VS_TB");

        // the commit has a chunk for the legacy tax and writes one row per current record, not yet reported
        var committed = await s.Cmds.CommitAsync(t.TenantId, Commit(t, "commit"), new(batch));
        Assert.True(committed.Status == CommandStatus.Ok, Describe(committed));
        Assert.Equal(["OPENING_GL", "OPEN_ITEMS", "LEGACY_TAX"], committed.Value!.Chunks!.Select(c => c.Area).ToArray());
        Assert.Equal(6, await t.ScalarAsync<int>("select count(*) from core.legacy_tax_summary where tenant_id = @t and batch_id = @b and reported_in_return_id is null", ("b", batch)));   // the two real rows and the four zero rows that replaced the invalid records
        Assert.Equal(-250m, await t.ScalarAsync<decimal>("select ledger_lc from core.legacy_tax_summary where tenant_id = @t and batch_id = @b and legacy_ref = 'L-B2'", ("b", batch)));
        Assert.Equal(("STANDARD", "BOX", 2, "DKK"), (
            await t.ScalarAsync<string>("select return_type from core.legacy_tax_summary where tenant_id = @t and box_code = 'B1'"), await t.ScalarAsync<string>("select row_type from core.legacy_tax_summary where tenant_id = @t and box_code = 'B1'"),
            await t.ScalarAsync<int>("select vat_period_no from core.legacy_tax_summary where tenant_id = @t and box_code = 'B1'"), (await t.ScalarAsync<string>("select currency_code from core.legacy_tax_summary where tenant_id = @t and box_code = 'B1'")).Trim()));

        // a row keeps its values; the rollback removes the rows of the batch with its documents
        await Assert.ThrowsAnyAsync<Exception>(() => t.ExecuteAsync("update core.legacy_tax_summary set base_amount = 1 where tenant_id = @t and box_code = 'B1'"));
        var rolled = await s.Cmds.RollbackAsync(t.TenantId, Commit(t, "rollback"), new(batch));
        Assert.True(rolled.Status == CommandStatus.Ok && rolled.Value!.Status == "ROLLED_BACK", Describe(rolled));
        Assert.Equal(0, await t.ScalarAsync<int>("select count(*) from core.legacy_tax_summary where tenant_id = @t"));
    }

    [Fact]
    public async Task TheFirstReturnReportsTheLegacyTaxRowsAndTheSettlementClearsTheLegacyVatBalance()
    {
        var s = await SetupAsync();
        var t = s.T;
        await t.ExecuteAsync("insert into core.gl_account (tenant_id, company_id, account_id, account_no, name, account_type, tax_code_rule, open_item_mode) values " +
            "(@t, @c, gen_random_uuid(), '2700', 'VAT payable', 'LIABILITY', 'FORBIDDEN', 'NONE'), (@t, @c, gen_random_uuid(), '2790', 'VAT settlement', 'LIABILITY', 'FORBIDDEN', 'NONE'), " +
            "(@t, @c, gen_random_uuid(), '1000', 'Bank', 'ASSET', 'FORBIDDEN', 'NONE') on conflict do nothing; " +
            "insert into core.number_series (tenant_id, company_id, series_id, series_code, prefix, include_fiscal_year, separator, number_length, is_legal) values (@t, @c, '00000000-0000-0000-0000-0000000000a1', 'VS', 'VS', true, '-', 6, true); " +
            "insert into core.number_series_assignment (tenant_id, company_id, document_type, series_id, effective_from, created_by) values (@t, @c, 'VAT_SETTLE', '00000000-0000-0000-0000-0000000000a1', date '2026-01-01', 'test'); " +
            "insert into core.number_range_counter (tenant_id, company_id, series_id, fiscal_year, last_number) values (@t, @c, '00000000-0000-0000-0000-0000000000a1', 2026, 0)");
        var tax = new TaxCommands(t.App);
        foreach (string box in new[] { "B1", "B2" })
            Assert.Equal(CommandStatus.Ok, (await tax.CreateBoxAsync(t.TenantId, t.Context("box-" + box, "write.config"), new("DK", "STANDARD", box, new Dictionary<string, object?> { ["name"] = "Box " + box }))).Status);
        var reg = await tax.CreateRegistrationAsync(t.TenantId, t.Context("reg", "write.config"), new(new Dictionary<string, object?>
        {
            ["company_id"] = t.CompanyId, ["country_code"] = "DK", ["vat_id"] = "DK12345678", ["scheme"] = "STANDARD", ["filing_frequency"] = "QUARTERLY",
            ["correction_method"] = "ADJUST_NEXT", ["return_currency"] = "DKK", ["valid_from"] = "2026-04-01"
        }));
        Assert.True(reg.Status == CommandStatus.Ok, Describe(reg));
        Guid settlement = await t.ScalarAsync<Guid>("select account_id from core.gl_account where tenant_id = @t and company_id = @c and account_no = '2790'", ("c", t.CompanyId));
        var role = await new AccountRoleAssigner(t.App).AssignAsync(t.TenantId, t.Context("role", "write.config"), new(t.CompanyId, "VAT_SETTLEMENT", settlement, VatRegistrationId: reg.Value!.EntityId));
        Assert.True(role.Status == CommandStatus.Ok, Describe(role));

        var open = await s.Cmds.OpenAsync(t.TenantId, Manage(t, "open"), OpenReq(t, "2026-05-01"));
        Guid batch = open.Value!.BatchId;
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.DeclareTotalsAsync(t.TenantId, Manage(t, "totals"), new(batch, [Tb("1000", 250m, 33.5m), Tb("2700", -250m, -33.5m)]))).Status);
        var staged = await s.Cmds.StageAsync(t.TenantId, Stage(t, "stage"), new(batch,
            [Bal("1000", 250m, 33.5m), Bal("2700", -250m, -33.5m), LegacyTax("L-B1", LegacyBox("B1", 1000m, 0m)), LegacyTax("L-B2", LegacyBox("B2", -1000m, -250m, "2700", -250m))]));
        Assert.True(staged.Value!.Records!.All(r => r.Status == "VALID"), Describe(staged));
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.ValidateAsync(t.TenantId, Manage(t, "validate"), new(batch))).Status);
        Assert.Equal("RECONCILED", (await s.Cmds.ReconcileAsync(t.TenantId, Manage(t, "reconcile"), new(batch))).Value!.Status);
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.CommitAsync(t.TenantId, Commit(t, "commit"), new(batch))).Status);
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.SealAsync(t.TenantId, Commit(t, "seal"), new(batch))).Status);
        Assert.Equal(-250m, await Balance(t, "2700"));
        await t.ExecuteAsync("alter table core.company disable trigger all; update core.company set status = 'ACTIVE' where tenant_id = @t and company_id = @c; alter table core.company enable trigger all");
        foreach (int m in new[] { 4, 5, 6 }) await t.SetPeriodStatusAsync(m, "SOFT_CLOSED");

        // the return of the quarter shows the legacy rows, apart from the tax lines, and marks them as reported
        var vat = new VatReturnCommands(t.App);
        var prepared = await vat.PrepareAsync(t.TenantId, t.Context("prep", "vat.prepare"), new(reg.Value.EntityId, "STANDARD", 2026, 2));
        Assert.True(prepared.Status == CommandStatus.Ok, Describe(prepared));
        var b1 = prepared.Value!.Lines.Single(l => l.BoxCode == "B1");
        var b2 = prepared.Value.Lines.Single(l => l.BoxCode == "B2");
        Assert.Equal((1000m, 0m, 1000m, 0m, 1), (b1.BaseAmount, b1.TaxAmount, b1.LegacyBaseAmount, b1.LegacyTaxAmount, b1.LineCount));
        Assert.Equal((-1000m, -250m, -1000m, -250m), (b2.BaseAmount, b2.TaxAmount, b2.LegacyBaseAmount, b2.LegacyTaxAmount));
        Assert.Equal(0, prepared.Value.TaxLineCount);
        Assert.Equal(2, await t.ScalarAsync<int>("select count(*) from core.legacy_tax_summary where tenant_id = @t and reported_in_return_id = @r", ("r", prepared.Value.ReturnId)));
        var read = await vat.GetAsync(t.TenantId, t.Context("get", "vat.read"), prepared.Value.ReturnId);
        Assert.Equal(-250m, read.Value!.Lines.Single(l => l.BoxCode == "B2").LegacyTaxAmount);
        var chain = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("verify-vat", "chain.verify"), new(t.CompanyId, "VAT_RETURN"));
        Assert.True(chain.Status == CommandStatus.Ok && chain.Value!.Ok, Describe(chain) + " " + string.Join("; ", chain.Value?.Breaks.Select(b => b.Code + " " + b.Detail) ?? []));

        // the settlement clears the VAT account of the legacy tax against the settlement account
        var settled = await new VatSettlement(t.App).SettleAsync(t.TenantId, t.Context("settle", "vat.settle"), new(prepared.Value.ReturnId, null));
        Assert.True(settled.Status == CommandStatus.Ok, Describe(settled));
        Assert.Equal(0m, await Balance(t, "2700"));
        Assert.Equal(-250m, await Balance(t, "2790"));
    }
}
