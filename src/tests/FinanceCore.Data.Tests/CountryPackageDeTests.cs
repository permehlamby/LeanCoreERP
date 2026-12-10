using FinanceCore.Core.Commands;
using FinanceCore.Core.Masters;

namespace FinanceCore.Data.Tests;

/// <summary>
/// The DE package (18, 9, country-packages/DE) applied to a company: the VAT content by business type, the frequencies that Germany allows (MONTHLY and
/// QUARTERLY, no YEARLY), the core content with the German retention rule. The test company is a DK company of the test tenant, so the apply is given a
/// company of country DE (the check of the package is against the company it is given). Not run in the build that wrote it (no database available).
/// </summary>
[Collection("db")]
public class CountryPackageDeTests
{
    private static string PackagesDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "country-packages", "DE"))) return Path.Combine(dir.FullName, "country-packages");
        throw new DirectoryNotFoundException("country-packages/DE was not found above " + AppContext.BaseDirectory);
    }

    private static CompanyInfo Company(TestTenant t, string country = "DE") => new(t.CompanyId, "C1", "Test GmbH", country, "ACTIVE", null);

    private static PackageInputs Inputs(int profile = 1, string filing = "QUARTERLY", decimal? proRata = null, string? ecList = "QUARTERLY") =>
        new("DE123456789", filing, ecList, "REPLACEMENT", profile, false, new DateOnly(2026, 1, 1), "EUR", ProRataRatePct: proRata);

    private static Task<PackageApplyResult> Apply(TestTenant t, PackageInputs inputs, string country = "DE", string package = "DE") =>
        new CountryPackageApplier(TestTenant.AdminSource).ApplyVatAsync(t.TenantId, Company(t, country), PackagesDirectory(), package, inputs);

    private static int Count(PackageApplyResult r, string type, string action = "CREATED") => r.Items.Count(i => i.EntityType == type && i.Action == action);

    [Fact]
    public async Task TheCodesOfBusinessTypeOneAreAppliedWithBoxesKeyRulesAndTheSettlementRole()
    {
        var t = await TestTenant.CreateReadyAsync();
        var r = await Apply(t, Inputs());
        Assert.Equal(("DE", "DRAFT"), (r.PackageCode, r.State));
        Assert.Equal((9, 9, 22, 2, 1, 1, 1), (Count(r, "TAX_CODE"), Count(r, "TAX_CODE_VERSION"), Count(r, "TAX_RETURN_BOX"), Count(r, "TAX_CLASS"),
            Count(r, "VAT_REGISTRATION"), Count(r, "VAT_DEDUCTION_KEY"), Count(r, "ACCOUNT_ROLE_ASSIGNMENT")));
        Assert.Equal(3, Count(r, "TAX_DETERMINATION_RULE"));                // sales and purchase DE to DE and the journal rule
        Assert.Equal(0, Count(r, "VAT_DEDUCTION_RATE"));

        Assert.Equal("QUARTERLY/EUR/DE/QUARTERLY", await t.ScalarAsync<string>("select filing_frequency || '/' || return_currency || '/' || country_code || '/' || ec_list_frequency from core.company_vat_registration where tenant_id = @t", ("t", t.TenantId)));
        Assert.Equal("1780", await t.ScalarAsync<string>("select a.account_no from core.account_role_assignment r join core.gl_account a on a.tenant_id = r.tenant_id and a.account_id = r.account_id where r.tenant_id = @t and r.role_code = 'VAT_SETTLEMENT' and r.vat_registration_id is not null", ("t", t.TenantId)));
        Assert.Equal("U19", await t.ScalarAsync<string>("select c.code from core.tax_determination_rule r join core.tax_code c on c.tenant_id = r.tenant_id and c.tax_code_id = r.tax_code_id where r.tenant_id = @t and r.transaction_type = 'SALES'", ("t", t.TenantId)));
        Assert.Equal("V19", await t.ScalarAsync<string>("select c.code from core.tax_determination_rule r join core.tax_code c on c.tenant_id = r.tenant_id and c.tax_code_id = r.tax_code_id where r.tenant_id = @t and r.transaction_type = 'PURCHASE'", ("t", t.TenantId)));
        Assert.Equal("DE_KZ81,DE_T_OUT19", await t.ScalarAsync<string>("select string_agg(b.box_code, ',' order by b.box_code) from core.tax_code_version_box b join core.tax_code c on c.tenant_id = b.tenant_id and c.tax_code_id = b.tax_code_id where b.tenant_id = @t and c.code = 'U19'", ("t", t.TenantId)));
        Assert.Equal(0L, await t.ScalarAsync<long>("select count(*) from core.tax_code where tenant_id = @t and (code like 'UIG%' or code like 'UEX%' or code like 'IGE%' or code like 'E__')", ("t", t.TenantId)));

        var again = await Apply(t, Inputs());
        Assert.True(again.Items.All(i => i.Action != "CREATED"), string.Join(";", again.Items.Where(i => i.Action == "CREATED").Select(i => i.ItemId)));
    }

    [Fact]
    public async Task AllCodesOfBusinessTypeFourAreAppliedWithAnInitialRateOfTheKey()
    {
        var t = await TestTenant.CreateReadyAsync();
        var r = await Apply(t, Inputs(profile: 4, proRata: 80m));
        Assert.Equal(23, Count(r, "TAX_CODE"));
        Assert.Equal(23, Count(r, "TAX_CODE_VERSION"));
        Assert.Equal(11L, await t.ScalarAsync<long>("select count(*) from core.tax_determination_rule where tenant_id = @t", ("t", t.TenantId)));
        Assert.Equal(1, Count(r, "VAT_DEDUCTION_RATE"));
        Assert.Equal(80m, await t.ScalarAsync<decimal>("select rate_pct from core.vat_deduction_rate where tenant_id = @t and key_code = 'PRO_RATA'", ("t", t.TenantId)));
        Assert.Equal(2L, await t.ScalarAsync<long>("select count(*) from core.tax_code_version where tenant_id = @t and deduction_key = 'PRO_RATA'", ("t", t.TenantId)));
        Assert.Equal(4L, await t.ScalarAsync<long>("select count(*) from core.tax_code_version where tenant_id = @t and reverse_charge and reverse_charge_account_id is not null", ("t", t.TenantId)));
    }

    [Fact]
    public async Task GermanyHasMonthlyAndQuarterlyReturnsOnlyAndTheInputsAreChecked()
    {
        var t = await TestTenant.CreateReadyAsync();
        async Task<string> Refused(Func<Task> action) => (await Assert.ThrowsAsync<ProvisioningException>(action)).Code;
        Assert.Equal("PACKAGE.INPUT_INVALID", await Refused(() => Apply(t, Inputs(filing: "YEARLY"))));
        Assert.Equal("PACKAGE.INPUT_INVALID", await Refused(() => Apply(t, Inputs(filing: "HALF_YEARLY"))));
        Assert.Equal("PACKAGE.COUNTRY_MISMATCH", await Refused(() => Apply(t, Inputs(), country: "DK")));
        Assert.Equal("PACKAGE.INPUT_INVALID", await Refused(() => Apply(t, Inputs() with { VatId = " " })));
        Assert.Equal(0L, await t.ScalarAsync<long>("select count(*) from core.tax_code where tenant_id = @t", ("t", t.TenantId)));

        var monthly = await Apply(t, Inputs(filing: "MONTHLY"));
        Assert.Equal("MONTHLY", await t.ScalarAsync<string>("select filing_frequency from core.company_vat_registration where tenant_id = @t", ("t", t.TenantId)));
        Assert.Equal(1, Count(monthly, "VAT_REGISTRATION"));

        await t.ExecuteAsync("update platform.tenant set purpose = 'PRODUCTION' where tenant_id = @t", ("t", t.TenantId));
        Assert.Equal("PACKAGE.NOT_RELEASED", await Refused(() => Apply(t, Inputs())));
    }

    [Fact]
    public async Task TheChartRolesDeterminationSeriesAndTheGermanRetentionRuleAreAppliedOnceAndNeverChanged()
    {
        var t = await TestTenant.CreateReadyAsync();
        var applier = new CountryPackageApplier(TestTenant.AdminSource);
        Task<PackageApplyResult> ApplyCore() => applier.ApplyCoreAsync(t.TenantId, Company(t), PackagesDirectory(), "DE", new CorePackageInputs(new DateOnly(2026, 1, 1)));
        var r = await ApplyCore();
        Assert.Equal(120, Count(r, "GL_ACCOUNT"));
        Assert.Equal(5, Count(r, "PAYMENT_TERMS"));
        Assert.Equal("1400", await t.ScalarAsync<string>("select standard_account_code from core.gl_account where tenant_id = @t and company_id = @c and account_no = '1400'", ("t", t.TenantId), ("c", t.CompanyId)));
        Assert.Equal("3400", await t.ScalarAsync<string>("select standard_account_code from core.gl_account where tenant_id = @t and company_id = @c and account_no = '3400-V'", ("t", t.TenantId), ("c", t.CompanyId)));
        Assert.Equal(12L, await t.ScalarAsync<long>("select count(distinct role_code) from core.account_determination where tenant_id = @t and company_id = @c", ("t", t.TenantId), ("c", t.CompanyId)));
        Assert.Equal("3980", await t.ScalarAsync<string>("select a.account_no from core.account_determination d join core.gl_account a on a.tenant_id = d.tenant_id and a.account_id = d.account_id where d.tenant_id = @t and d.company_id = @c and d.role_code = 'INVENTORY'", ("t", t.TenantId), ("c", t.CompanyId)));
        Assert.Equal("2150-1", await t.ScalarAsync<string>("select a.account_no from core.account_role_assignment r join core.gl_account a on a.tenant_id = r.tenant_id and a.account_id = r.account_id where r.tenant_id = @t and r.company_id = @c and r.role_code = 'FX_REALISED'", ("t", t.TenantId), ("c", t.CompanyId)));
        // the German retention rule: ten years from the end of the calendar year of the record (ADR-198), eight for invoices issued
        Assert.Equal("10/CALENDAR_YEAR_END_OF_RECORD", await t.ScalarAsync<string>("select retention_years || '/' || start_event from core.retention_rule where tenant_id = @t and company_id = @c and country_code = 'DE' and record_class = 'LEDGER'", ("t", t.TenantId), ("c", t.CompanyId)));
        Assert.Equal("8", await t.ScalarAsync<string>("select retention_years::text from core.retention_rule where tenant_id = @t and company_id = @c and country_code = 'DE' and record_class = 'INVOICE_ISSUE'", ("t", t.TenantId), ("c", t.CompanyId)));
        Assert.Equal(10L, await t.ScalarAsync<long>("select count(*) from core.retention_rule where tenant_id = @t and company_id = @c and country_code = 'DE'", ("t", t.TenantId), ("c", t.CompanyId)));
        Assert.Equal((long)r.Items.Count, await t.ScalarAsync<long>("select count(*) from core.applied_config_package_item where tenant_id = @t and applied_id = @a", ("t", t.TenantId), ("a", r.AppliedId)));

        var again = await ApplyCore();
        Assert.True(again.Items.All(i => i.Action != "CREATED"), string.Join(";", again.Items.Where(i => i.Action == "CREATED").Select(i => i.ItemId)));
    }
}
