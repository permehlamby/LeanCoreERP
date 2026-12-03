using System.Text.Json;
using FinanceCore.Core.Commands;
using FinanceCore.Core.Masters;
using FinanceCore.Core.Migration;

namespace FinanceCore.Data.Tests;

/// <summary>The stock of a migration batch (13, 6.4): STOCK_OPENING_LINE records, the STOCK chunk, the reconciliation per INVENTORY account, the seal and the rollback.</summary>
[Collection("db")]
public class MigrationStockTests
{
    private static string Describe<T>(CommandResult<T> r) => RevaluationTests.Describe(r);
    private static string[] Codes<T>(CommandResult<T> r) => RevaluationTests.Codes(r);
    private static CommandContext Manage(TestTenant t, string key) => t.Context(key, "migration.manage");
    private static CommandContext Stage(TestTenant t, string key) => t.Context(key, "migration.stage");
    private static CommandContext Commit(TestTenant t, string key) => t.Context(key, "migration.commit");
    private static JsonElement J(object o) => JsonSerializer.SerializeToElement(o);
    private static Dictionary<string, object?> D(params (string, object?)[] f) => StockTests.D(f);

    private sealed record Setup(TestTenant T, MigrationCommands Cmds);

    /// <summary>A DRAFT DKK company with the migration roles and series, the stock series of the opening and its reversal, an INVENTORY determination, a moving average item, a FIFO item and a warehouse.</summary>
    private static async Task<Setup> SetupAsync()
    {
        var t = await TestTenant.CreateAsync(bare: true);
        await t.ExecuteAsync("""
            insert into core.gl_account (tenant_id, company_id, account_id, account_no, name, account_type, tax_code_rule, open_item_mode) values
              (@t, @c, gen_random_uuid(), '1400', 'Inventory', 'ASSET', 'FORBIDDEN', 'NONE'),
              (@t, @c, gen_random_uuid(), '1800', 'Migration clearing', 'ASSET', 'FORBIDDEN', 'NONE'),
              (@t, @c, gen_random_uuid(), '1810', 'History result', 'EQUITY', 'FORBIDDEN', 'NONE'),
              (@t, @c, gen_random_uuid(), '2000', 'Share capital', 'EQUITY', 'FORBIDDEN', 'NONE');
            insert into core.account_role_assignment (tenant_id, company_id, role_code, account_id, effective_from)
              select @t, @c, v.role, g.account_id, timestamptz '2026-01-01 00:00:00+00' from (values ('MIGRATION_CLEARING', '1800'), ('HISTORY_RESULT', '1810')) v(role, no)
              join core.gl_account g on g.tenant_id = @t and g.company_id = @c and g.account_no = v.no;
            insert into core.number_series (tenant_id, company_id, series_id, series_code, prefix, include_fiscal_year, separator, number_length, is_legal)
              values (@t, @c, gen_random_uuid(), 'MIG', 'MG', true, '-', 6, false), (@t, @c, gen_random_uuid(), 'STK', 'SD', true, '-', 5, false), (@t, @c, gen_random_uuid(), 'STJ', 'SJ', true, '-', 5, false);
            insert into core.number_series_assignment (tenant_id, company_id, document_type, series_id, effective_from, created_by)
              select @t, @c, ty, (select series_id from core.number_series where tenant_id = @t and series_code = 'MIG'), date '2026-01-01', 'test' from unnest(array['OPENING', 'OPENING_ITEMS']) ty;
            insert into core.number_series_assignment (tenant_id, company_id, document_type, series_id, effective_from, created_by)
              select @t, @c, ty, (select series_id from core.number_series where tenant_id = @t and series_code = 'STK'), date '2026-01-01', 'test' from unnest(array['STOCK_DOC_OPENING', 'STOCK_DOC_REVERSAL']) ty;
            insert into core.number_series_assignment (tenant_id, company_id, document_type, series_id, effective_from, created_by)
              select @t, @c, ty, (select series_id from core.number_series where tenant_id = @t and series_code = 'STJ'), date '2026-01-01', 'test' from unnest(array['STOCK_OPENING', 'STOCK_REVERSAL']) ty;
            """);
        var year = await new FiscalYearOpener(t.App).OpenAsync(t.TenantId, t.Context("year", "period.admin"), new(t.CompanyId, 2026));
        Assert.True(year.Status == CommandStatus.Ok, Describe(year));
        Guid inventory = await t.ScalarAsync<Guid>("select account_id from core.gl_account where tenant_id = @t and company_id = @c and account_no = '1400'", ("c", t.CompanyId));
        Guid group = await StockTests.MasterAsync(t, "item-groups", "grp", D(("code", "FG"), ("name", "Goods")));
        Guid ma = await StockTests.MasterAsync(t, "items", "item1", D(("item_no", "A-100"), ("name", "Widget"), ("item_type", "GOODS"), ("base_unit", "C62"), ("quantity_scale", 0), ("item_group_id", group)));
        Guid fifo = await StockTests.MasterAsync(t, "items", "item2", D(("item_no", "F-200"), ("name", "Gadget"), ("item_type", "GOODS"), ("base_unit", "C62"), ("quantity_scale", 0), ("item_group_id", group)));
        await StockTests.MasterAsync(t, "item-companies", "ic1", D(("company_id", t.CompanyId), ("item_id", ma), ("valuation_method", "MOVING_AVERAGE")));
        await StockTests.MasterAsync(t, "item-companies", "ic2", D(("company_id", t.CompanyId), ("item_id", fifo), ("valuation_method", "FIFO")));
        await StockTests.MasterAsync(t, "warehouses", "wh", D(("company_id", t.CompanyId), ("code", "MAIN"), ("name", "Main"), ("country_code", "DK")));
        var det = await new AccountDeterminationCommands(t.App).CreateAsync(t.TenantId, t.Context("det-inv", "write.config"),
            new(t.CompanyId, D(("role_code", "INVENTORY"), ("valid_from", "2026-01-01"), ("priority", 1), ("account_id", inventory))));
        Assert.True(det.Status == CommandStatus.Ok, Describe(det));
        return new Setup(t, new MigrationCommands(t.App));
    }

    private static StageRecordInput Bal(string account, decimal lc, decimal gc) =>
        new(RecordTypes.OpeningBalance, "BAL-" + account, J(new { account_no = account, balance_lc = lc, balance_gc = gc, balance_rc = gc }));

    private static StageRecordInput StockLine(string @ref, string item, decimal qty, decimal value, string? layerDate = null, string? receiptRef = null) =>
        new(RecordTypes.StockOpeningLine, @ref, J(new { item_no = item, warehouse_code = "MAIN", base_quantity = qty, value_lc = value, layer_date = layerDate, receipt_legacy_ref = receiptRef }));

    private static ControlTotalInput Tb(string account, decimal lc, decimal gc) => new(ControlKinds.TbByAccount, account, null, lc, gc, gc);

    /// <summary>Stock of 250 (the moving average item 125, the FIFO item two layers of 50 and 75), bank 8000 and share capital of 8250.</summary>
    private static StageRecordInput[] GoodRecords() =>
    [
        Bal("1000", 8000m, 1072m), Bal("2000", -8250m, -1105.5m),
        StockLine("S-MA", "A-100", 10m, 125m), StockLine("S-F1", "F-200", 5m, 50m, "2025-11-01", "REC-1"), StockLine("S-F2", "F-200", 5m, 75m, "2026-02-01")
    ];

    private static ControlTotalInput[] GoodTotals() =>
        [Tb("1000", 8000m, 1072m), Tb("2000", -8250m, -1105.5m), Tb("1400", 250m, 33.5m), new(ControlKinds.StockValueByAccount, "1400", null, 250m, 33.5m, 33.5m)];

    private static async Task<Guid> OpenAsync(Setup s, string key = "open")
    {
        var open = await s.Cmds.OpenAsync(s.T.TenantId, Manage(s.T, key), new(s.T.CompanyId, DateOnly.Parse("2026-04-01"), "LEGACY"));
        Assert.True(open.Status == CommandStatus.Ok, Describe(open));
        return open.Value!.BatchId;
    }

    private static async Task<Guid> ReadyBatchAsync(Setup s, StageRecordInput[]? records = null, ControlTotalInput[]? totals = null, string key = "")
    {
        var t = s.T;
        Guid batch = await OpenAsync(s, "open" + key);
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.DeclareTotalsAsync(t.TenantId, Manage(t, "totals" + key), new(batch, totals ?? GoodTotals()))).Status);
        var staged = await s.Cmds.StageAsync(t.TenantId, Stage(t, "stage" + key), new(batch, records ?? GoodRecords()));
        Assert.True(staged.Status == CommandStatus.Ok, Describe(staged));
        Assert.True(staged.Value!.Records!.All(r => r.Status == "VALID"), string.Join("; ", staged.Value.Records!.SelectMany(r => r.Errors.Select(e => r.LegacyRef + " " + e.Code + " " + e.Path))));
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.ValidateAsync(t.TenantId, Manage(t, "validate" + key), new(batch))).Status);
        var rec = await s.Cmds.ReconcileAsync(t.TenantId, Manage(t, "reconcile" + key), new(batch));
        Assert.True(rec.Status == CommandStatus.Ok && rec.Value!.Status == "RECONCILED", Describe(rec) + " " + string.Join("; ", rec.Value?.Reconciliation?.Where(r => r.Result == "FAIL").Select(r => r.CheckCode + " " + r.Key) ?? []));
        return batch;
    }

    private static async Task<decimal> Balance(TestTenant t, string accountNo) =>
        await t.ScalarAsync<decimal>("select coalesce(sum(l.amount_lc), 0) from core.journal_line l join core.gl_account a on a.tenant_id = l.tenant_id and a.company_id = l.company_id and a.account_id = l.account_id " +
            "where l.tenant_id = @t and l.company_id = @c and a.account_no = @n", ("c", t.CompanyId), ("n", accountNo));

    private static async Task AssertChainsOk(TestTenant t)
    {
        foreach (string chain in new[] { "LEDGER", "STOCK" })
        {
            var v = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("verify-" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(v.Status == CommandStatus.Ok && v.Value!.Ok, chain + " " + Describe(v) + " " + string.Join("; ", v.Value?.Breaks.Select(b => $"{b.Code} {b.ChainSeq}") ?? []));
        }
    }

    [Fact]
    public async Task TheStockOfABatchIsPostedAsAStockOpeningDocumentWithItsLayersAndSealsAtTheDeclaredTrialBalance()
    {
        var s = await SetupAsync();
        var t = s.T;
        Guid batch = await ReadyBatchAsync(s);

        var committed = await s.Cmds.CommitAsync(t.TenantId, Commit(t, "commit"), new(batch));
        Assert.True(committed.Status == CommandStatus.Ok, Describe(committed));
        Assert.Equal("COMMITTED", committed.Value!.Status);
        Assert.Equal([("OPENING_GL", "DONE"), ("OPEN_ITEMS", "DONE"), ("STOCK", "DONE")], committed.Value.Chunks!.Select(c => (c.Area, c.Status)).ToArray());

        // one STOCK_OPENING document with the three movements of the supplied values, cost source MIGRATION
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.stock_document where tenant_id = @t and document_type = 'STOCK_OPENING' and status = 'posted'"));
        Assert.Equal(3L, await t.ScalarAsync<long>("select count(*) from core.stock_movement where tenant_id = @t and movement_type = 'OPENING_IN' and cost_source = 'MIGRATION'"));
        Assert.Equal(250m, await t.ScalarAsync<decimal>("select sum(value_lc) from core.stock_movement where tenant_id = @t and movement_type = 'OPENING_IN'"));
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.migration_stock_document where tenant_id = @t and batch_id = @b", ("b", batch)));
        Assert.Equal(3L, await t.ScalarAsync<long>("select count(*) from core.legacy_id_map where tenant_id = @t and batch_id = @b and entity_type = 'STOCK_OPENING_LINE'", ("b", batch)));
        // the FIFO item has one layer per record with the supplied date, in layer date order, and the first one carries the receipt reference
        Assert.Equal(["2025-11-01|1|REC-1", "2026-02-01|2|"], await LayersAsync(t));
        Assert.Equal(0L, await t.ScalarAsync<long>("select count(*) from core.stock_cost_layer l join core.item i on i.tenant_id = l.tenant_id and i.item_id = l.item_id where l.tenant_id = @t and i.item_no = 'A-100'"));
        // the derived journal is a STOCK_OPENING document of origin STOCK: inventory against MIGRATION_CLEARING, which nets to zero with the other chunks
        Assert.Equal(("STOCK_OPENING", "STOCK"), (await t.ScalarAsync<string>("select document_type from core.journal_document where tenant_id = @t and document_type = 'STOCK_OPENING'"),
            await t.ScalarAsync<string>("select origin from core.journal_document where tenant_id = @t and document_type = 'STOCK_OPENING'")));
        Assert.Equal(250m, await Balance(t, "1400"));
        Assert.Equal(0m, await Balance(t, "1800"));
        Assert.Equal("DRAFT", await t.ScalarAsync<string>("select status from core.company where tenant_id = @t and company_id = @c", ("c", t.CompanyId)));
        await AssertChainsOk(t);

        var sealedBatch = await s.Cmds.SealAsync(t.TenantId, Commit(t, "seal"), new(batch));
        Assert.True(sealedBatch.Status == CommandStatus.Ok, Describe(sealedBatch));
        Assert.Equal("SEALED", sealedBatch.Value!.Status);
    }

    private static async Task<string[]> LayersAsync(TestTenant t)
    {
        await using var admin = await t.OpenAdminAsync();
        await using var cmd = admin.CreateCommand();
        cmd.CommandText = "select layer_date, layer_seq, coalesce(receipt_legacy_ref, '') from core.stock_cost_layer where tenant_id = @t order by layer_seq";
        cmd.Parameters.AddWithValue("t", t.TenantId);
        var list = new List<string>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add($"{r.GetFieldValue<DateOnly>(0):yyyy-MM-dd}|{r.GetInt64(1)}|{r.GetString(2)}");
        return list.ToArray();
    }

    [Fact]
    public async Task AStockRecordIsCheckedAgainstTheItemTheWarehouseAndTheInventoryAccount()
    {
        var s = await SetupAsync();
        var t = s.T;
        Guid batch = await OpenAsync(s);
        async Task<string[]> Check(StageRecordInput rec)
        {
            var staged = await s.Cmds.StageAsync(t.TenantId, Stage(t, "st-" + Guid.NewGuid().ToString("N")[..8]), new(batch, [rec]));
            Assert.True(staged.Status == CommandStatus.Ok, Describe(staged));
            return staged.Value!.Records![0].Errors.Select(e => e.Code + " " + e.Path).ToArray();
        }
        Assert.Empty(await Check(StockLine("OK-1", "A-100", 3m, 30m)));
        Assert.Equal(["CONFIG.INVALID_REFERENCE /item_no"], await Check(StockLine("E-1", "NOPE", 1m, 1m)));
        Assert.Equal(["SCHEMA.REQUIRED_FIELD_MISSING /layer_date"], await Check(StockLine("E-2", "F-200", 1m, 1m)));
        Assert.Equal(["SCHEMA.INVALID_VALUE /layer_date"], await Check(StockLine("E-3", "A-100", 1m, 1m, "2026-01-01")));
        Assert.Equal(["SCHEMA.INVALID_VALUE /receipt_legacy_ref"], await Check(StockLine("E-4", "A-100", 1m, 1m, null, "REC-X")));
        Assert.Equal(["SCHEMA.INVALID_VALUE /layer_date"], await Check(StockLine("E-5", "F-200", 1m, 1m, "2026-05-01")));
        Assert.Equal(["INVENTORY.QUANTITY_SCALE_EXCEEDED /base_quantity"], await Check(StockLine("E-6", "A-100", 1.5m, 1m)));
        var badWarehouse = new StageRecordInput(RecordTypes.StockOpeningLine, "E-7", J(new { item_no = "A-100", warehouse_code = "NOWHERE", base_quantity = 1m, value_lc = 1m }));
        Assert.Equal(["CONFIG.INVALID_REFERENCE /warehouse_code"], await Check(badWarehouse));
        var negative = new StageRecordInput(RecordTypes.StockOpeningLine, "E-8", J(new { item_no = "A-100", warehouse_code = "MAIN", base_quantity = -1m, value_lc = 1m }));
        Assert.Equal(["SCHEMA.INVALID_VALUE /base_quantity"], await Check(negative));
        // the balance of an INVENTORY account comes from the stock lines, not from an opening balance
        Assert.Equal(["SCHEMA.INVALID_VALUE /account_no"], await Check(Bal("1400", 10m, 1.34m)));
    }

    [Fact]
    public async Task TheReconciliationComparesTheStockWithTheDeclaredBalanceAndTheDeclaredStockValue()
    {
        var s = await SetupAsync();
        var t = s.T;
        // the declared trial balance of the inventory account is not what the lines add up to
        Guid batch = await OpenAsync(s);
        await s.Cmds.DeclareTotalsAsync(t.TenantId, Manage(t, "totals"), new(batch,
            [Tb("1000", 8000m, 1072m), Tb("2000", -8240m, -1104.16m), Tb("1400", 240m, 32.16m), new(ControlKinds.StockValueByAccount, "1400", null, 250m, 33.5m, 33.5m)]));
        await s.Cmds.StageAsync(t.TenantId, Stage(t, "stage"), new(batch, GoodRecords()));
        await s.Cmds.ValidateAsync(t.TenantId, Manage(t, "validate"), new(batch));
        var rec = await s.Cmds.ReconcileAsync(t.TenantId, Manage(t, "reconcile"), new(batch));
        Assert.Equal("VALIDATED", rec.Value!.Status);
        var failed = rec.Value.Reconciliation!.Where(r => r.Result == "FAIL").Select(r => r.CheckCode).ToArray();
        Assert.Contains("STOCK_VS_TB", failed);
        Assert.DoesNotContain("STOCK_VS_DECLARED", failed);   // the declared stock value is 250, what the lines add up to
        Assert.Equal(["MIGRATION.RECONCILIATION_MISSING"], Codes(await s.Cmds.CommitAsync(t.TenantId, Commit(t, "commit"), new(batch))));
    }

    [Fact]
    public async Task ARollbackReversesTheStockDocumentsAndTheLegacyIdsAndAFreshBatchCanOpenTheStockAgain()
    {
        var s = await SetupAsync();
        var t = s.T;
        Guid batch = await ReadyBatchAsync(s);
        var committed = await s.Cmds.CommitAsync(t.TenantId, Commit(t, "commit"), new(batch));
        Assert.True(committed.Status == CommandStatus.Ok, Describe(committed));
        Assert.Equal(250m, await Balance(t, "1400"));

        var rolled = await s.Cmds.RollbackAsync(t.TenantId, Commit(t, "rollback"), new(batch));
        Assert.True(rolled.Status == CommandStatus.Ok, Describe(rolled));
        Assert.Equal("ROLLED_BACK", rolled.Value!.Status);
        Assert.Equal(0m, await Balance(t, "1400"));
        Assert.Equal(0m, await Balance(t, "1800"));
        Assert.Equal(("reversed", 1L), (await t.ScalarAsync<string>("select status from core.stock_document where tenant_id = @t and document_type = 'STOCK_OPENING'"),
            await t.ScalarAsync<long>("select count(*) from core.stock_document where tenant_id = @t and document_type = 'STOCK_REVERSAL'")));
        Assert.Equal(0L, await t.ScalarAsync<long>("select count(*) from core.legacy_id_map where tenant_id = @t"));
        // nothing is left on any cost key
        Assert.Equal(0m, await t.ScalarAsync<decimal>("select coalesce(sum(base_quantity), 0) from core.stock_movement where tenant_id = @t"));
        Assert.Equal(0m, await t.ScalarAsync<decimal>("select coalesce(sum(value_lc), 0) from core.stock_movement where tenant_id = @t"));
        await AssertChainsOk(t);

        // a new batch maps the same legacy ids again and posts the stock again
        Guid second = await ReadyBatchAsync(s, key: "2");
        var again = await s.Cmds.CommitAsync(t.TenantId, Commit(t, "commit2"), new(second));
        Assert.True(again.Status == CommandStatus.Ok, Describe(again));
        Assert.Equal(250m, await Balance(t, "1400"));
        Assert.Equal(3L, await t.ScalarAsync<long>("select count(*) from core.legacy_id_map where tenant_id = @t and batch_id = @b", ("b", second)));
        await AssertChainsOk(t);
    }
}
