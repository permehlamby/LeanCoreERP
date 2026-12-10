using FinanceCore.Core.Commands;
using FinanceCore.Core.Masters;

namespace FinanceCore.Data.Tests;

/// <summary>
/// The SE package (18, 9, country-packages/SE) applied to a company: the VAT content by business type, the frequencies that Sweden allows (YEARLY, no
/// HALF_YEARLY), the core content with the Swedish retention rule. The test company is a DK company of the test tenant, so the apply is given a company of
/// country SE (the check of the package is against the company it is given) and the chart numbers of the test tenant are the ones that clash (none do).
/// </summary>
[Collection("db")]
public class CountryPackageSeTests
{
    private static string PackagesDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "country-packages", "SE"))) return Path.Combine(dir.FullName, "country-packages");
        throw new DirectoryNotFoundException("country-packages/SE was not found above " + AppContext.BaseDirectory);
    }

    private static CompanyInfo Company(TestTenant t, string country = "SE") => new(t.CompanyId, "C1", "Test AB", country, "ACTIVE", null);

    private static PackageInputs Inputs(int profile = 1, string filing = "QUARTERLY", decimal? proRata = null, string? ecList = "QUARTERLY") =>
        new("SE556677889901", filing, ecList, "REPLACEMENT", profile, false, new DateOnly(2026, 1, 1), "SEK", ProRataRatePct: proRata);

    private static Task<PackageApplyResult> Apply(TestTenant t, PackageInputs inputs, string country = "SE", string package = "SE") =>
        new CountryPackageApplier(TestTenant.AdminSource).ApplyVatAsync(t.TenantId, Company(t, country), PackagesDirectory(), package, inputs);

    private static int Count(PackageApplyResult r, string type, string action = "CREATED") => r.Items.Count(i => i.EntityType == type && i.Action == action);

    [Fact]
    public async Task TheCodesOfBusinessTypeOneAreAppliedWithBoxesKeyRulesAndTheSettlementRole()
    {
        var t = await TestTenant.CreateReadyAsync();
        var r = await Apply(t, Inputs());
        Assert.Equal(("SE", "DRAFT"), (r.PackageCode, r.State));
        Assert.Equal((14, 14, 25, 2, 1, 1, 1), (Count(r, "TAX_CODE"), Count(r, "TAX_CODE_VERSION"), Count(r, "TAX_RETURN_BOX"), Count(r, "TAX_CLASS"),
            Count(r, "VAT_REGISTRATION"), Count(r, "VAT_DEDUCTION_KEY"), Count(r, "ACCOUNT_ROLE_ASSIGNMENT")));
        Assert.Equal(3, Count(r, "TAX_DETERMINATION_RULE"));                // sales and purchase SE to SE and the journal rule: the EU, import and export rules need codes of the types 3 and 4
        Assert.Equal(0, Count(r, "VAT_DEDUCTION_RATE"));                    // a rate is a company input

        var registration = await t.ScalarAsync<string>("select filing_frequency || '/' || return_currency || '/' || country_code || '/' || ec_list_frequency from core.company_vat_registration where tenant_id = @t", ("t", t.TenantId));
        Assert.Equal("QUARTERLY/SEK/SE/QUARTERLY", registration);
        Assert.Equal("2650", await t.ScalarAsync<string>("select a.account_no from core.account_role_assignment r join core.gl_account a on a.tenant_id = r.tenant_id and a.account_id = r.account_id where r.tenant_id = @t and r.role_code = 'VAT_SETTLEMENT' and r.vat_registration_id is not null", ("t", t.TenantId)));
        Assert.Equal("U25", await t.ScalarAsync<string>("select c.code from core.tax_determination_rule r join core.tax_code c on c.tenant_id = r.tenant_id and c.tax_code_id = r.tax_code_id where r.tenant_id = @t and r.transaction_type = 'SALES'", ("t", t.TenantId)));
        Assert.Equal("I25", await t.ScalarAsync<string>("select c.code from core.tax_determination_rule r join core.tax_code c on c.tenant_id = r.tenant_id and c.tax_code_id = r.tax_code_id where r.tenant_id = @t and r.transaction_type = 'PURCHASE'", ("t", t.TenantId)));
        // the output VAT of the 25 per cent code lands on the account of the package, the base and the VAT in the rutor 05 and 10
        Assert.Equal("2611", await t.ScalarAsync<string>("select a.account_no from core.tax_code_version v join core.tax_code c on c.tenant_id = v.tenant_id and c.tax_code_id = v.tax_code_id join core.gl_account a on a.tenant_id = v.tenant_id and a.account_id = v.vat_account_id where v.tenant_id = @t and c.code = 'U25'", ("t", t.TenantId)));
        Assert.Equal("SE_R05,SE_R10", await t.ScalarAsync<string>("select string_agg(b.box_code, ',' order by b.box_code) from core.tax_code_version_box b join core.tax_code c on c.tenant_id = b.tenant_id and c.tax_code_id = b.tax_code_id where b.tenant_id = @t and c.code = 'U25'", ("t", t.TenantId)));
        // a business type that trades in Sweden only has no foreign-trade code
        Assert.Equal(0L, await t.ScalarAsync<long>("select count(*) from core.tax_code where tenant_id = @t and (code like 'UEU%' or code like 'IEU%' or code like 'IMP%')", ("t", t.TenantId)));

        var again = await Apply(t, Inputs());
        Assert.True(again.Items.All(i => i.Action != "CREATED"), string.Join(";", again.Items.Where(i => i.Action == "CREATED").Select(i => i.ItemId)));
    }

    [Fact]
    public async Task AllCodesOfBusinessTypeFourAreAppliedWithAnInitialRateOfTheKey()
    {
        var t = await TestTenant.CreateReadyAsync();
        var r = await Apply(t, Inputs(profile: 4, proRata: 80m));
        Assert.Equal(33, Count(r, "TAX_CODE"));
        Assert.Equal(33, Count(r, "TAX_CODE_VERSION"));
        Assert.Equal(11L, await t.ScalarAsync<long>("select count(*) from core.tax_determination_rule where tenant_id = @t", ("t", t.TenantId)));
        Assert.Equal(1, Count(r, "VAT_DEDUCTION_RATE"));
        Assert.Equal(80m, await t.ScalarAsync<decimal>("select rate_pct from core.vat_deduction_rate where tenant_id = @t and key_code = 'PRO_RATA'", ("t", t.TenantId)));
        Assert.Equal(3L, await t.ScalarAsync<long>("select count(*) from core.tax_code_version where tenant_id = @t and deduction_key = 'PRO_RATA'", ("t", t.TenantId)));
        // the reverse-charge codes carry the counter account of the input side
        Assert.Equal(10L, await t.ScalarAsync<long>("select count(*) from core.tax_code_version where tenant_id = @t and reverse_charge and reverse_charge_account_id is not null", ("t", t.TenantId)));
    }

    [Fact]
    public async Task SwedenHasAYearlyReturnAndNoHalfYearlyOneAndTheInputsAreChecked()
    {
        var t = await TestTenant.CreateReadyAsync();
        async Task<string> Refused(Func<Task> action) => (await Assert.ThrowsAsync<ProvisioningException>(action)).Code;
        Assert.Equal("PACKAGE.INPUT_INVALID", await Refused(() => Apply(t, Inputs(filing: "HALF_YEARLY"))));          // SE does not allow it, though the core has it
        Assert.Equal("PACKAGE.INPUT_INVALID", await Refused(() => Apply(t, Inputs(filing: "WEEKLY"))));
        Assert.Equal("PACKAGE.COUNTRY_MISMATCH", await Refused(() => Apply(t, Inputs(), country: "DK")));
        Assert.Equal("PACKAGE.INPUT_INVALID", await Refused(() => Apply(t, Inputs() with { VatId = " " })));
        // the DK package has no yearly return
        Assert.Equal("PACKAGE.INPUT_INVALID", await Refused(() => Apply(t, Inputs(filing: "YEARLY") with { LocalCurrency = "DKK" }, country: "DK", package: "DK")));
        Assert.Equal(0L, await t.ScalarAsync<long>("select count(*) from core.tax_code where tenant_id = @t", ("t", t.TenantId)));

        var yearly = await Apply(t, Inputs(filing: "YEARLY"));
        Assert.Equal("YEARLY", await t.ScalarAsync<string>("select filing_frequency from core.company_vat_registration where tenant_id = @t", ("t", t.TenantId)));
        Assert.Equal(1, Count(yearly, "VAT_REGISTRATION"));

        await t.ExecuteAsync("update platform.tenant set purpose = 'PRODUCTION' where tenant_id = @t", ("t", t.TenantId));
        Assert.Equal("PACKAGE.NOT_RELEASED", await Refused(() => Apply(t, Inputs())));
    }

    [Fact]
    public async Task TheChartRolesDeterminationSeriesAndTheSwedishRetentionRuleAreAppliedOnceAndNeverChanged()
    {
        var t = await TestTenant.CreateReadyAsync();
        var applier = new CountryPackageApplier(TestTenant.AdminSource);
        Task<PackageApplyResult> ApplyCore() => applier.ApplyCoreAsync(t.TenantId, Company(t), PackagesDirectory(), "SE", new CorePackageInputs(new DateOnly(2026, 1, 1)));
        var r = await ApplyCore();
        Assert.True(Count(r, "GL_ACCOUNT") > 250, "accounts created: " + Count(r, "GL_ACCOUNT"));
        Assert.Equal(5, Count(r, "PAYMENT_TERMS"));
        Assert.Equal("1510", await t.ScalarAsync<string>("select standard_account_code from core.gl_account where tenant_id = @t and company_id = @c and account_no = '1510'", ("t", t.TenantId), ("c", t.CompanyId)));
        Assert.Equal("3740", await t.ScalarAsync<string>("select standard_account_code from core.gl_account where tenant_id = @t and company_id = @c and account_no = '3740-1'", ("t", t.TenantId), ("c", t.CompanyId)));
        Assert.Equal(12L, await t.ScalarAsync<long>("select count(distinct role_code) from core.account_determination where tenant_id = @t and company_id = @c", ("t", t.TenantId), ("c", t.CompanyId)));
        Assert.Equal("1460", await t.ScalarAsync<string>("select a.account_no from core.account_determination d join core.gl_account a on a.tenant_id = d.tenant_id and a.account_id = d.account_id where d.tenant_id = @t and d.company_id = @c and d.role_code = 'INVENTORY'", ("t", t.TenantId), ("c", t.CompanyId)));
        Assert.Equal("7960-1", await t.ScalarAsync<string>("select a.account_no from core.account_role_assignment r join core.gl_account a on a.tenant_id = r.tenant_id and a.account_id = r.account_id where r.tenant_id = @t and r.company_id = @c and r.role_code = 'FX_REALISED'", ("t", t.TenantId), ("c", t.CompanyId)));
        // the Swedish retention rule: seven years from the end of the calendar year of the fiscal year end (ADR-198)
        Assert.Equal("7/CALENDAR_YEAR_END_OF_FISCAL_YEAR", await t.ScalarAsync<string>("select retention_years || '/' || start_event from core.retention_rule where tenant_id = @t and company_id = @c and country_code = 'SE' and record_class = 'LEDGER'", ("t", t.TenantId), ("c", t.CompanyId)));
        Assert.Equal(9L, await t.ScalarAsync<long>("select count(*) from core.retention_rule where tenant_id = @t and company_id = @c and country_code = 'SE'", ("t", t.TenantId), ("c", t.CompanyId)));
        string[] read = ["SALES_ORDER", "PURCHASE_ORDER", "SALES_DELIVERY", "PURCHASE_RECEIPT", "SALES_RETURN", "PURCHASE_RETURN", "DROPSHIP_CONFIRMATION", "STOCK_DOC_RECEIPT", "STOCK_DOC_ISSUE",
            "STOCK_DOC_ADJUSTMENT", "STOCK_DOC_TRANSFER", "STOCK_DOC_STATUS_CHANGE", "STOCK_DOC_COST_ADJUSTMENT", "STOCK_DOC_RETURN", "STOCK_DOC_REVERSAL"];
        Assert.Equal((long)read.Length, await t.ScalarAsync<long>("select count(*) from core.number_series_assignment where tenant_id = @t and company_id = @c and document_type = any(@types)", ("t", t.TenantId), ("c", t.CompanyId), ("types", read)));
        Assert.Equal((long)r.Items.Count, await t.ScalarAsync<long>("select count(*) from core.applied_config_package_item where tenant_id = @t and applied_id = @a", ("t", t.TenantId), ("a", r.AppliedId)));

        var again = await ApplyCore();
        Assert.True(again.Items.All(i => i.Action != "CREATED"), string.Join(";", again.Items.Where(i => i.Action == "CREATED").Select(i => i.ItemId)));
    }
}
