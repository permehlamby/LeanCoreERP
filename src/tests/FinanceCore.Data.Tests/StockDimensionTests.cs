using FinanceCore.Core.Commands;
using static FinanceCore.Data.Tests.StockTests;

namespace FinanceCore.Data.Tests;

/// <summary>The dimension defaults of the derived journal of a stock document (10, 7, Q14, F-IMPL-139).</summary>
[Collection("db")]
public class StockDimensionTests
{
    private static string Describe<T>(CommandResult<T> r) => RevaluationTests.Describe(r);
    private static string[] Codes<T>(CommandResult<T> r) => RevaluationTests.Codes(r);

    private static Task<Guid> TypeAsync(TestTenant t, string role) =>
        t.ScalarAsync<Guid>("select dimension_type_id from core.dimension_type where tenant_id = @t and standard_role = @r", ("r", role));

    private static async Task<Guid> ValueAsync(TestTenant t, string role, string code, string validFrom = "2026-01-01", bool active = true)
    {
        Guid id = Guid.NewGuid(), type = await TypeAsync(t, role);
        await t.ExecuteAsync(
            "insert into core.dimension_value (tenant_id, dimension_value_id, dimension_type_id, value_code, name, valid_from, active, created_by, updated_by) values (@t, @v, @ty, @code, @code, @f::date, @a, 'x', 'x')",
            ("v", id), ("ty", type), ("code", code + "-" + id.ToString("N")[..6]), ("f", validFrom), ("a", active));
        return id;
    }

    private static async Task RuleAsync(TestTenant t, Guid account, string role, string rule) =>
        await t.ExecuteAsync(
            "insert into core.account_dimension_rule (tenant_id, company_id, account_id, dimension_type_id, rule, created_by, updated_by) values (@t, @c, @a, @ty, @r, 'x', 'x')",
            ("a", account), ("ty", await TypeAsync(t, role)), ("r", rule));

    private static async Task<Guid?> LineAsync(TestTenant t, Guid journal, Guid account, string column) =>
        await t.ScalarAsync<string>($"select coalesce({column}::text, '') from core.journal_line where tenant_id = @t and document_id = @d and account_id = @a", ("d", journal), ("a", account)) is { Length: > 0 } text ? Guid.Parse(text) : null;

    [Fact]
    public async Task TheDerivedJournalTakesTheDimensionsOfTheWarehouseThenTheItemGroupUnlessTheAccountForbidsThem()
    {
        var s = await SetupAsync();
        var t = s.T;
        Guid ccWarehouse = await ValueAsync(t, "COST_CENTER", "CC-W"), ccGroup = await ValueAsync(t, "COST_CENTER", "CC-G"), pcGroup = await ValueAsync(t, "PROFIT_CENTER", "PC-G"), buWarehouse = await ValueAsync(t, "BUSINESS_UNIT", "BU-W");
        await t.ExecuteAsync("update core.warehouse set default_cost_center_id = @cc, default_business_unit_id = @bu where tenant_id = @t and warehouse_id = @w", ("cc", ccWarehouse), ("bu", buWarehouse), ("w", s.Warehouse));
        await t.ExecuteAsync("update core.item_group set default_cost_center_id = @cc, default_profit_center_id = @pc where tenant_id = @t and item_group_id = @g", ("cc", ccGroup), ("pc", pcGroup), ("g", s.Group));
        await RuleAsync(t, s.GrIr, "BUSINESS_UNIT", "FORBIDDEN");

        var receipt = await PostAsync(s, "r1", Doc(s, "RECEIPT", "2026-03-10", null, Line(s, 10, 12.5m)));
        Guid journal = receipt.JournalDocumentId!.Value;
        // per dimension: the warehouse default wins, the item group fills the dimension the warehouse has none for
        Assert.Equal((ccWarehouse, pcGroup, buWarehouse), (await LineAsync(t, journal, s.Inventory, "cost_center_id"), await LineAsync(t, journal, s.Inventory, "profit_center_id"), await LineAsync(t, journal, s.Inventory, "business_unit_id")));
        // the account that forbids a business unit gets none, the others are copied
        Assert.Equal((ccWarehouse, pcGroup, (Guid?)null), (await LineAsync(t, journal, s.GrIr, "cost_center_id"), await LineAsync(t, journal, s.GrIr, "profit_center_id"), await LineAsync(t, journal, s.GrIr, "business_unit_id")));
        Assert.Null(await LineAsync(t, journal, s.Inventory, "project_id"));
    }

    [Fact]
    public async Task AMandatoryDimensionWithoutADefaultAndAnInvalidDefaultRejectTheStockDocument()
    {
        var s = await SetupAsync();
        var t = s.T;
        await RuleAsync(t, s.Inventory, "COST_CENTER", "MANDATORY");

        var refused = await s.Cmds.PostAsync(t.TenantId, Stock(t, "r1"), Doc(s, "RECEIPT", "2026-03-10", null, Line(s, 10, 12.5m)));
        Assert.Contains("ACCOUNT_RULE.DIMENSION_REQUIRED", Codes(refused));

        Guid early = await ValueAsync(t, "COST_CENTER", "CC-LATE", validFrom: "2026-06-01");
        await t.ExecuteAsync("update core.item_group set default_cost_center_id = @cc where tenant_id = @t and item_group_id = @g", ("cc", early), ("g", s.Group));
        var invalid = await s.Cmds.PostAsync(t.TenantId, Stock(t, "r2"), Doc(s, "RECEIPT", "2026-03-10", null, Line(s, 10, 12.5m)));
        Assert.Contains("ACCOUNT_RULE.DIMENSION_VALUE_INVALID", Codes(invalid));

        var ok = await s.Cmds.PostAsync(t.TenantId, Stock(t, "r3"), Doc(s, "RECEIPT", "2026-06-10", null, Line(s, 10, 12.5m)));
        Assert.True(ok.Status == CommandStatus.Ok, Describe(ok));
        Assert.Equal(early, await LineAsync(t, ok.Value!.JournalDocumentId!.Value, s.Inventory, "cost_center_id"));
        Assert.Equal(0L, await t.ScalarAsync<long>("select count(*) from core.stock_document where tenant_id = @t and posting_date = date '2026-03-10'"));
    }
}
