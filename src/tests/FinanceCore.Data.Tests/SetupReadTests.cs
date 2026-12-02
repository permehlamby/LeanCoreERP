using FinanceCore.Core.Commands;
using FinanceCore.Core.Masters;

namespace FinanceCore.Data.Tests;

/// <summary>The set-up reads (09, 3): the lists and gets of companies, ledgers, accounts, calendar, numbering, roles, rates and the tax set-up that a caller needs to post.</summary>
[Collection("db")]
public class SetupReadTests
{
    private static string Describe<T>(CommandResult<T> r) => r.Status + ": " + string.Join(", ", r.Errors.Select(e => $"{e.Code} {e.Path}"));
    private static string[] Codes<T>(CommandResult<T> r) => r.Errors.Select(e => e.Code).ToArray();
    private static MasterReadSpec Spec(string resource) => MasterReads.SetupSpecs.Single(s => s.Resource == resource);

    [Fact]
    public async Task EveryColumnThatASpecNamesIsAColumnOfItsTableAndTheActiveFlagMatches()
    {
        var t = await TestTenant.CreateReadyAsync();
        foreach (MasterReadSpec s in MasterReads.SetupSpecs)
        {
            string columns = await t.ScalarAsync<string>("select string_agg(column_name::text, ',') from information_schema.columns where table_schema = 'core' and table_name = @tbl", ("tbl", s.Table));
            var have = columns.Split(',').ToHashSet();
            Assert.True(have.Contains("tenant_id"), s.Resource + ": tenant_id");
            Assert.True(have.Contains(s.IdColumn), s.Resource + ": id " + s.IdColumn);
            foreach (string f in s.Filterable) Assert.True(have.Contains(f), s.Resource + ": filter " + f);
            foreach (string o in s.OrderBy.Split(',', StringSplitOptions.TrimEntries)) Assert.True(have.Contains(o), s.Resource + ": order " + o);
            Assert.True(have.Contains("active") == !s.NoActiveFlag, s.Resource + ": active flag");
        }
    }

    [Fact]
    public async Task EveryResourceListsWithoutAnError()
    {
        var t = await TestTenant.CreateReadyAsync();
        var reads = new MasterReads(t.App);
        foreach (MasterReadSpec s in MasterReads.SetupSpecs)
        {
            var list = await reads.ListAsync(t.TenantId, t.Context("l-" + s.Resource, MasterReads.Permission), s, new());
            Assert.True(list.Status == CommandStatus.Ok, s.Resource + " " + Describe(list));
        }
    }

    [Fact]
    public async Task ACallerFindsTheCompanyTheAccountsTheCalendarAndTheSeriesItNeedsToPost()
    {
        var t = await TestTenant.CreateReadyAsync();
        var reads = new MasterReads(t.App);
        CommandContext Ctx(string k) => t.Context(k, MasterReads.Permission);

        var companies = await reads.ListAsync(t.TenantId, Ctx("c"), Spec("companies"), new());
        Assert.True(companies.Status == CommandStatus.Ok, Describe(companies));
        var company = Assert.Single(companies.Value!.Items);
        Assert.Equal(t.CompanyId, company.GetProperty("company_id").GetGuid());
        Assert.False(company.TryGetProperty("tenant_id", out _));
        Assert.Equal("ACTIVE", company.GetProperty("status").GetString());

        var ledgers = await reads.ListAsync(t.TenantId, Ctx("l"), Spec("ledgers"), new(new Dictionary<string, string> { ["company_id"] = t.CompanyId.ToString("D") }));
        Assert.True(ledgers.Value!.Items.Count >= 1);
        Assert.Contains(ledgers.Value.Items, i => i.GetProperty("is_default").GetBoolean());

        // the chart of accounts: list by account number, then get the same row by its id
        var accounts = await reads.ListAsync(t.TenantId, Ctx("a"), Spec("gl-accounts"), new(new Dictionary<string, string> { ["company_id"] = t.CompanyId.ToString("D"), ["account_no"] = "1000" }));
        Assert.True(accounts.Status == CommandStatus.Ok, Describe(accounts));
        var account = Assert.Single(accounts.Value!.Items);
        Guid accountId = account.GetProperty("account_id").GetGuid();
        var one = await reads.GetAsync(t.TenantId, Ctx("a1"), Spec("gl-accounts"), new(accountId));
        Assert.Equal("1000", one.Value!.Row.GetProperty("account_no").GetString());

        // the year and its twelve regular periods, all open
        var years = await reads.ListAsync(t.TenantId, Ctx("y"), Spec("fiscal-years"), new(new Dictionary<string, string> { ["company_id"] = t.CompanyId.ToString("D") }));
        Assert.Equal(2026, Assert.Single(years.Value!.Items).GetProperty("fiscal_year").GetInt32());
        var periods = await reads.ListAsync(t.TenantId, Ctx("p"), Spec("fiscal-periods"), new(new Dictionary<string, string> { ["company_id"] = t.CompanyId.ToString("D"), ["fiscal_year"] = "2026", ["period_type"] = "REGULAR" }));
        Assert.Equal(12, periods.Value!.Items.Count);
        Assert.Equal(Enumerable.Range(1, 12), periods.Value.Items.Select(i => i.GetProperty("period_no").GetInt32()));
        Assert.All(periods.Value.Items, i => Assert.Equal("OPEN", i.GetProperty("status").GetString()));

        // the numbering: a series and the assignment of the journal type
        var assignments = await reads.ListAsync(t.TenantId, Ctx("n"), Spec("number-series-assignments"), new(new Dictionary<string, string> { ["company_id"] = t.CompanyId.ToString("D"), ["document_type"] = "JOURNAL" }));
        Assert.True(assignments.Status == CommandStatus.Ok, Describe(assignments));
        var series = await reads.ListAsync(t.TenantId, Ctx("s"), Spec("number-series"), new(new Dictionary<string, string> { ["company_id"] = t.CompanyId.ToString("D") }));
        Assert.True(series.Value!.Items.Count >= 1);
    }

    [Fact]
    public async Task AResourceWithACompositeKeyHasNoGetAndAFilterOnAnUnknownColumnIsRefused()
    {
        Assert.True(Spec("fiscal-years").NoGet);
        Assert.True(Spec("fiscal-periods").NoGet);
        Assert.True(Spec("tax-return-boxes").NoGet);
        Assert.False(Spec("gl-accounts").NoGet);

        var t = await TestTenant.CreateReadyAsync();
        var reads = new MasterReads(t.App);
        var bad = await reads.ListAsync(t.TenantId, t.Context("bad", MasterReads.Permission), Spec("gl-accounts"), new(new Dictionary<string, string> { ["name"] = "x" }));
        Assert.Equal(["READ.INVALID_FILTER"], Codes(bad));
        var tooMany = await reads.ListAsync(t.TenantId, t.Context("big", MasterReads.Permission), Spec("gl-accounts"), new(Limit: 501));
        Assert.Equal(["READ.LIMIT_EXCEEDED"], Codes(tooMany));
    }

    [Fact]
    public async Task ThePermissionIsReadConfigAndAnotherTenantsRowsAreNeverShown()
    {
        var t = await TestTenant.CreateReadyAsync();
        var other = await TestTenant.CreateReadyAsync();
        var reads = new MasterReads(t.App);

        var denied = await reads.ListAsync(t.TenantId, t.Context("d", "read.ledger"), Spec("gl-accounts"), new());
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(denied));

        var mine = await reads.ListAsync(t.TenantId, t.Context("m", MasterReads.Permission), Spec("gl-accounts"), new(Limit: 500));
        Assert.All(mine.Value!.Items, i => Assert.Equal(t.CompanyId, i.GetProperty("company_id").GetGuid()));
        Guid foreignAccount = Guid.Parse(await other.ScalarAsync<string>("select account_id::text from core.gl_account where tenant_id = @t and account_no = '1000' limit 1"));
        var get = await reads.GetAsync(t.TenantId, t.Context("g", MasterReads.Permission), Spec("gl-accounts"), new(foreignAccount));
        Assert.Equal(["READ.NOT_FOUND"], Codes(get));
    }

    [Fact]
    public async Task ExchangeRatesAreListedByPairAndType()
    {
        var t = await TestTenant.CreateReadyAsync();
        var reads = new MasterReads(t.App);
        var rates = await reads.ListAsync(t.TenantId, t.Context("r", MasterReads.Permission), Spec("exchange-rates"), new(new Dictionary<string, string> { ["from_currency"] = "DKK", ["to_currency"] = "EUR" }));
        Assert.True(rates.Status == CommandStatus.Ok, Describe(rates));
        Assert.All(rates.Value!.Items, i => Assert.Equal("DKK", i.GetProperty("from_currency").GetString()));
        Assert.All(rates.Value.Items, i => Assert.True(decimal.Parse(i.GetProperty("rate").GetRawText().Trim('"'), System.Globalization.CultureInfo.InvariantCulture) > 0));
    }
}
