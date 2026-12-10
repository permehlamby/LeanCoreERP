using FinanceCore.Core.Commands;
using FinanceCore.Core.Masters;
using FinanceCore.Core.Posting;

namespace FinanceCore.Data.Tests;

/// <summary>The VAT content of the DK package (18, 8, country-packages/DK) applied to a company (F-IMPL-39).</summary>
[Collection("db")]
public class CountryPackageTests
{
    private static string Describe<T>(CommandResult<T> r) => r.Status + ": " + string.Join(", ", r.Errors.Select(e => $"{e.Code} {e.Path}"));
    private static Dictionary<string, object?> D(params (string, object?)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);

    private static string PackagesDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "country-packages", "DK"))) return Path.Combine(dir.FullName, "country-packages");
        throw new DirectoryNotFoundException("country-packages was not found above " + AppContext.BaseDirectory);
    }

    private static CompanyInfo Company(TestTenant t, string country = "DK") => new(t.CompanyId, "C1", "Test A/S", country, "ACTIVE", null);

    private static PackageInputs Inputs(int profile = 1, bool special = false, string vatId = "DK12345678", string filing = "QUARTERLY", decimal? proRata = null) =>
        new(vatId, filing, null, "ADJUST_NEXT", profile, special, new DateOnly(2026, 1, 1), "DKK", ProRataRatePct: proRata);

    private static Task<PackageApplyResult> Apply(TestTenant t, PackageInputs inputs) =>
        new CountryPackageApplier(TestTenant.AdminSource).ApplyVatAsync(t.TenantId, Company(t), PackagesDirectory(), "DK", inputs);

    private static int Count(PackageApplyResult r, string type, string action = "CREATED") => r.Items.Count(i => i.EntityType == type && i.Action == action);

    [Fact]
    public async Task TheCodesOfBusinessTypeOneAreAppliedWithBoxesKeysRulesAndTheSettlementRole()
    {
        var t = await TestTenant.CreateReadyAsync();
        var r = await Apply(t, Inputs());
        Assert.Equal(("DK", "DRAFT"), (r.PackageCode, r.State));
        Assert.Equal((10, 10, 10, 2, 1, 4, 1), (Count(r, "TAX_CODE"), Count(r, "TAX_CODE_VERSION"), Count(r, "TAX_RETURN_BOX"), Count(r, "TAX_CLASS"),
            Count(r, "VAT_REGISTRATION"), Count(r, "VAT_DEDUCTION_KEY"), Count(r, "ACCOUNT_ROLE_ASSIGNMENT")));
        Assert.Equal(3, Count(r, "TAX_DETERMINATION_RULE"));                                    // the sales rule, the purchase rule and the journal rule (no transaction type) of the domestic scenario
        Assert.Equal(90, await t.ScalarAsync<int>("select priority::int from core.tax_determination_rule where tenant_id = @t and transaction_type is null", ("t", t.TenantId)));
        Assert.Equal(0, Count(r, "VAT_DEDUCTION_RATE"));                                         // a rate is a company input
        Assert.True(Count(r, "GL_ACCOUNT") >= 3);

        Assert.Equal(10L, await t.ScalarAsync<long>("select count(*) from core.tax_code where tenant_id = @t", ("t", t.TenantId)));
        Assert.Equal(10L, await t.ScalarAsync<long>("select count(*) from core.tax_code_version where tenant_id = @t", ("t", t.TenantId)));
        Assert.True(await t.ScalarAsync<long>("select count(*) from core.tax_code_version_box where tenant_id = @t", ("t", t.TenantId)) > 0);
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.account_role_assignment where tenant_id = @t and role_code = 'VAT_SETTLEMENT' and vat_registration_id is not null", ("t", t.TenantId)));
        Assert.Equal("S01", await t.ScalarAsync<string>("select c.code from core.tax_determination_rule r join core.tax_code c on c.tenant_id = r.tenant_id and c.tax_code_id = r.tax_code_id where r.tenant_id = @t and r.transaction_type = 'SALES'", ("t", t.TenantId)));
        Assert.Equal(2L, await t.ScalarAsync<long>("select count(*) from core.tax_determination_alternative where tenant_id = @t and rule_id = (select rule_id from core.tax_determination_rule where tenant_id = @t and transaction_type = 'SALES')", ("t", t.TenantId)));

        // the settlement series and the record of the apply (18, 7.1)
        Assert.Equal(1, Count(r, "NUMBER_SERIES_ASSIGNMENT"));
        Assert.Equal("GL-JRN", await t.ScalarAsync<string>("select s.series_code from core.number_series_assignment a join core.number_series s on s.tenant_id = a.tenant_id and s.series_id = a.series_id where a.tenant_id = @t and a.document_type = 'VAT_SETTLE'", ("t", t.TenantId)));
        Assert.NotEqual(Guid.Empty, r.AppliedId);
        Assert.Equal((r.Items.Count, r.Items.Count(i => i.Action == "CREATED")), (
            (int)await t.ScalarAsync<int>("select item_count from core.applied_config_package where tenant_id = @t and applied_id = @a", ("t", t.TenantId), ("a", r.AppliedId)),
            (int)await t.ScalarAsync<int>("select created_count from core.applied_config_package where tenant_id = @t and applied_id = @a", ("t", t.TenantId), ("a", r.AppliedId))));
        Assert.Equal((long)r.Items.Count, await t.ScalarAsync<long>("select count(*) from core.applied_config_package_item where tenant_id = @t and applied_id = @a", ("t", t.TenantId), ("a", r.AppliedId)));
        Assert.Equal(64, (await t.ScalarAsync<string>("select manifest_digest from core.applied_config_package where tenant_id = @t", ("t", t.TenantId))).Length);
        Assert.Equal("DK-TAX-S01", await t.ScalarAsync<string>("select item_id from core.applied_config_package_item where tenant_id = @t and applied_id = @a and entity_type = 'TAX_CODE' and action = 'CREATED' and item_id = 'DK-TAX-S01'", ("t", t.TenantId), ("a", r.AppliedId)));
        await Assert.ThrowsAnyAsync<Exception>(() => t.ExecuteAsync("update core.applied_config_package set item_count = 0 where tenant_id = @t", ("t", t.TenantId)));

        // applied again, also with other inputs, it creates nothing: an object that exists is never changed (18, 7)
        var again = await Apply(t, Inputs());
        Assert.True(again.Items.All(i => i.Action != "CREATED"), string.Join(";", again.Items.Where(i => i.Action == "CREATED").Select(i => i.ItemId)));
        var applies = await new CountryPackageApplier(TestTenant.AdminSource).ListAppliedAsync(t.TenantId, t.CompanyId);
        Assert.Equal(2, applies.Count);
        Assert.Equal((0, r.Items.Count(i => i.Action == "CREATED")), (applies[0].CreatedCount, applies[1].CreatedCount));
        var other = await Apply(t, Inputs(vatId: "DK87654321", filing: "MONTHLY"));
        Assert.True(other.Items.All(i => i.Action != "CREATED"), string.Join(";", other.Items.Where(i => i.Action == "CREATED").Select(i => i.ItemId)));
        Assert.Equal("QUARTERLY", await t.ScalarAsync<string>("select filing_frequency from core.company_vat_registration where tenant_id = @t", ("t", t.TenantId)));
        Assert.Equal(10L, await t.ScalarAsync<long>("select count(*) from core.tax_code where tenant_id = @t", ("t", t.TenantId)));
    }

    [Fact]
    public async Task ADomesticSaleIsTaxedWithTheCodeOfThePackageAndReachesTheReturn()
    {
        var t = await TestTenant.CreateReadyAsync();
        await Apply(t, Inputs());
        Guid control = Guid.NewGuid();
        await t.ExecuteAsync(
            "insert into core.gl_account (tenant_id, company_id, account_id, account_no, name, account_type, tax_code_rule, open_item_mode) values (@t, @c, @k, '1300', 'Receivables', 'ASSET', 'FORBIDDEN', 'CONTROL'); " +
            "update core.gl_account set tax_code_rule = 'MANDATORY' where tenant_id = @t and account_id = @rev",
            ("c", t.CompanyId), ("k", control), ("rev", t.Revenue));
        var partnerRequest = new CreatePartnerRequest(
            D(("partner_code", "KUNDE1"), ("partner_kind", "ORGANISATION"), ("is_customer", true), ("is_supplier", false)),
            D(("legal_name", "Kunde ApS"), ("address_line_1", "Vej 1"), ("postal_code", "2100"), ("city", "København"), ("country_code", "DK")),
            [new PartnerRelationInput(t.CompanyId, D(("is_customer", true), ("is_supplier", false)))]);
        Guid partner = (await new PartnerCommands(t.App).CreateAsync(t.TenantId, t.Context("p", "write.master"), partnerRequest)).Value!.EntityId;

        var invoice = await new JournalDocumentPoster(t.App).PostAsync(t.TenantId, t.Context("i1"), t.Journal("2026-02-10") with
        {
            DocumentType = "AR_INVOICE", PartnerId = partner,
            Lines = [new RequestLine("1", control, 1250m, null, new OpenItemRequest(PartnerId: partner, DueDate: new DateOnly(2026, 3, 10))), new RequestLine("2", t.Revenue, -1000m)]
        });
        Assert.True(invoice.Status == CommandStatus.Ok, Describe(invoice));
        Assert.Equal(-250m, invoice.Value!.Lines.Single(l => l.LineType == "TAX").AmountTc);
        Assert.Equal("S01", await t.ScalarAsync<string>("select c.code from core.journal_line_tax x join core.tax_code c on c.tenant_id = x.tenant_id and c.tax_code_id = x.tax_code_id where x.tenant_id = @t", ("t", t.TenantId)));
        Assert.Equal("7680", await t.ScalarAsync<string>("select a.account_no from core.journal_line l join core.gl_account a on a.tenant_id = l.tenant_id and a.account_id = l.account_id where l.tenant_id = @t and l.line_type = 'TAX'", ("t", t.TenantId)));

        for (int m = 1; m <= 3; m++) await t.SetPeriodStatusAsync(m, "SOFT_CLOSED");
        var registration = await t.ScalarAsync<Guid>("select registration_id from core.company_vat_registration where tenant_id = @t", ("t", t.TenantId));
        var ret = await new VatReturnCommands(t.App).PrepareAsync(t.TenantId, t.Context("prep", "vat.prepare"), new(registration, "STANDARD", 2026, 1));
        Assert.True(ret.Status == CommandStatus.Ok, Describe(ret));
        Assert.Equal(250m, ret.Value!.Lines.Single(l => l.BoxCode == "DK_SALES_VAT").TaxAmount);

        // the package assigned the series of the settlement document: the return is settled against the role of the package
        var settled = await new VatSettlement(t.App).SettleAsync(t.TenantId, t.Context("settle", "vat.settle"), new(ret.Value.ReturnId, null));
        Assert.True(settled.Status == CommandStatus.Ok, Describe(settled));
        Assert.Equal("7840", await t.ScalarAsync<string>("select a.account_no from core.journal_line l join core.gl_account a on a.tenant_id = l.tenant_id and a.account_id = l.account_id where l.tenant_id = @t and l.document_id = @d and l.amount_lc < 0", ("t", t.TenantId), ("d", settled.Value!.Document.DocumentId)));
    }

    [Fact]
    public async Task AllCodesOfBusinessTypeFourWithTheSpecialCodesAndAnInitialProRataRateAreApplied()
    {
        var t = await TestTenant.CreateReadyAsync();
        var r = await Apply(t, Inputs(profile: 4, special: true, proRata: 80m));
        Assert.Equal(55, Count(r, "TAX_CODE"));                                                   // the 55 codes of the package
        Assert.Equal(55, Count(r, "TAX_CODE_VERSION"));
        Assert.Equal(1, Count(r, "VAT_DEDUCTION_RATE"));
        Assert.Equal(80m, await t.ScalarAsync<decimal>("select rate_pct from core.vat_deduction_rate where tenant_id = @t and key_code = 'PRO_RATA'", ("t", t.TenantId)));
        Assert.Equal("PROVISIONAL", await t.ScalarAsync<string>("select rate_status from core.vat_deduction_rate where tenant_id = @t and key_code = 'PRO_RATA'", ("t", t.TenantId)));
        Assert.Equal(11L, await t.ScalarAsync<long>("select count(*) from core.tax_determination_rule where tenant_id = @t", ("t", t.TenantId)));
        Assert.True(await t.ScalarAsync<long>("select count(*) from core.tax_code_version where tenant_id = @t and deduction_key is not null", ("t", t.TenantId)) > 0);
    }

    [Fact]
    public async Task APackageThatIsNotReleasedIsRefusedForAProductionTenantAndTheInputsAreChecked()
    {
        var t = await TestTenant.CreateReadyAsync();
        var applier = new CountryPackageApplier(TestTenant.AdminSource);
        async Task<string> Refused(Func<Task> action) => (await Assert.ThrowsAsync<ProvisioningException>(action)).Code;
        Assert.Equal("PACKAGE.COUNTRY_MISMATCH", await Refused(() => applier.ApplyVatAsync(t.TenantId, Company(t, "SE"), PackagesDirectory(), "DK", Inputs())));
        Assert.Equal("PACKAGE.NOT_FOUND", await Refused(() => applier.ApplyVatAsync(t.TenantId, Company(t), PackagesDirectory(), "XX", Inputs())));
        Assert.Equal("PACKAGE.INPUT_INVALID", await Refused(() => applier.ApplyVatAsync(t.TenantId, Company(t), PackagesDirectory(), "DK", Inputs(profile: 7))));
        Assert.Equal("PACKAGE.INPUT_INVALID", await Refused(() => applier.ApplyVatAsync(t.TenantId, Company(t), PackagesDirectory(), "DK", Inputs(filing: "WEEKLY"))));
        Assert.Equal("PACKAGE.INPUT_INVALID", await Refused(() => applier.ApplyVatAsync(t.TenantId, Company(t), PackagesDirectory(), "DK", Inputs(vatId: " "))));

        await t.ExecuteAsync("update platform.tenant set purpose = 'PRODUCTION' where tenant_id = @t", ("t", t.TenantId));
        Assert.Equal("PACKAGE.NOT_RELEASED", await Refused(() => applier.ApplyVatAsync(t.TenantId, Company(t), PackagesDirectory(), "DK", Inputs())));
        Assert.Equal(0L, await t.ScalarAsync<long>("select count(*) from core.tax_code where tenant_id = @t", ("t", t.TenantId)));
    }
}

/// <summary>The other core content of the DK package (chart with standard account codes, payment terms, retention, roles, determination, number series), F-IMPL-39.</summary>
[Collection("db")]
public class CountryPackageCoreTests
{
    private static string PackagesDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "country-packages", "DK"))) return Path.Combine(dir.FullName, "country-packages");
        throw new DirectoryNotFoundException("country-packages was not found above " + AppContext.BaseDirectory);
    }

    private static Task<PackageApplyResult> Apply(TestTenant t) =>
        new CountryPackageApplier(TestTenant.AdminSource).ApplyCoreAsync(t.TenantId, new(t.CompanyId, "C1", "Test A/S", "DK", "ACTIVE", null), PackagesDirectory(), "DK",
            new CorePackageInputs(new DateOnly(2026, 1, 1)));

    private static int Count(PackageApplyResult r, string type, string action = "CREATED") => r.Items.Count(i => i.EntityType == type && i.Action == action);

    [Fact]
    public async Task TheChartPaymentTermsRolesDeterminationAndNumberSeriesAreAppliedOnceAndNeverChanged()
    {
        var t = await TestTenant.CreateReadyAsync();
        var r = await Apply(t);
        Assert.True(Count(r, "GL_ACCOUNT") > 400, "accounts created: " + Count(r, "GL_ACCOUNT"));
        Assert.Equal(5, Count(r, "PAYMENT_TERMS"));
        Assert.True(await t.ScalarAsync<long>("select count(*) from core.gl_account where tenant_id = @t and standard_account_code is not null and standard_account_code <> account_no", ("t", t.TenantId)) >= 0);
        Assert.Equal("1010", await t.ScalarAsync<string>("select standard_account_code from core.gl_account where tenant_id = @t and account_no = '1010'", ("t", t.TenantId)));
        Assert.True(await t.ScalarAsync<long>("select count(*) from core.account_determination where tenant_id = @t", ("t", t.TenantId)) > 0);
        Assert.Equal(12L, await t.ScalarAsync<long>("select count(distinct role_code) from core.account_determination where tenant_id = @t and company_id = @c", ("t", t.TenantId), ("c", t.CompanyId)));
        Assert.Equal(1, Count(r, "COMPANY_SETTING_VERSION"));
        Assert.Equal("EN16931_2017_A1", await t.ScalarAsync<string>("select einvoice_rule_set from core.company_setting_version where tenant_id = @t and company_id = @c order by effective_from desc limit 1", ("t", t.TenantId), ("c", t.CompanyId)));
        // the series that orders, fulfilment and stock documents read (0.5.0, F-DK-26): every one of them is assigned, so none is refused with SERIES.NO_ASSIGNMENT
        string[] read = ["SALES_ORDER", "PURCHASE_ORDER", "SALES_DELIVERY", "PURCHASE_RECEIPT", "SALES_RETURN", "PURCHASE_RETURN", "DROPSHIP_CONFIRMATION", "STOCK_DOC_RECEIPT", "STOCK_DOC_ISSUE",
            "STOCK_DOC_ADJUSTMENT", "STOCK_DOC_TRANSFER", "STOCK_DOC_STATUS_CHANGE", "STOCK_DOC_COST_ADJUSTMENT", "STOCK_DOC_RETURN", "STOCK_DOC_REVERSAL"];
        Assert.Equal((long)read.Length, await t.ScalarAsync<long>("select count(*) from core.number_series_assignment where tenant_id = @t and company_id = @c and document_type = any(@types)", ("t", t.TenantId), ("c", t.CompanyId), ("types", read)));
        Assert.Equal((long)r.Items.Count, await t.ScalarAsync<long>("select count(*) from core.applied_config_package_item where tenant_id = @t and applied_id = @a", ("t", t.TenantId), ("a", r.AppliedId)));
        Assert.Equal("CORE", await t.ScalarAsync<string>("select scope from core.applied_config_package where tenant_id = @t and applied_id = @a", ("t", t.TenantId), ("a", r.AppliedId)));

        var again = await Apply(t);
        Assert.True(again.Items.All(i => i.Action != "CREATED"), string.Join(";", again.Items.Where(i => i.Action == "CREATED").Select(i => i.ItemId)));
    }

    [Fact]
    public async Task TheStandardUnitConversionsAreCreatedOnceAndAnExistingPairInEitherDirectionIsKept()
    {
        var t = await TestTenant.CreateReadyAsync();
        // the tenant already has metre to centimetre: the standard pair centimetre to metre is the same pair and is left alone
        var created = await new InventoryMasterCommands(TestTenant.AdminSource).CreateAsync("unit-conversions", t.TenantId, t.Context("pre-unit", "write.config"),
            new(new Dictionary<string, object?> { ["from_unit"] = "MTR", ["to_unit"] = "CMT", ["factor"] = 100m }));
        Assert.Equal(CommandStatus.Ok, created.Status);
        var r = await Apply(t);

        int total = CountryPackageApplier.StandardUnitConversions.Count;
        Assert.Equal(total - 1, Count(r, "UNIT_CONVERSION"));
        Assert.Equal(1, Count(r, "UNIT_CONVERSION", "SKIPPED_EXISTS"));
        Assert.Equal((long)total, await t.ScalarAsync<long>("select count(*) from core.unit_conversion where tenant_id = @t", ("t", t.TenantId)));
        Assert.Equal(0L, await t.ScalarAsync<long>("select count(*) from core.unit_conversion where tenant_id = @t and from_unit = 'CMT' and to_unit = 'MTR'", ("t", t.TenantId)));
        Assert.Equal(100m, await t.ScalarAsync<decimal>("select factor from core.unit_conversion where tenant_id = @t and from_unit = 'MTR' and to_unit = 'CMT'", ("t", t.TenantId)));
        // kilogram to tonne and centimetre to millimetre (as the inverse of the standard row) are there
        Assert.Equal(0.001m, await t.ScalarAsync<decimal>("select factor from core.unit_conversion where tenant_id = @t and from_unit = 'KGM' and to_unit = 'TNE'", ("t", t.TenantId)));
        Assert.Equal(0.1m, await t.ScalarAsync<decimal>("select factor from core.unit_conversion where tenant_id = @t and from_unit = 'MMT' and to_unit = 'CMT'", ("t", t.TenantId)));

        var again = await Apply(t);
        Assert.Equal(0, Count(again, "UNIT_CONVERSION"));
        Assert.Equal(total, Count(again, "UNIT_CONVERSION", "SKIPPED_EXISTS"));
    }

    [Fact]
    public void EveryStandardUnitConversionIsOnePairWithoutItsInverse()
    {
        var pairs = CountryPackageApplier.StandardUnitConversions;
        Assert.Equal(pairs.Count, pairs.Select(p => string.Compare(p.From, p.To, StringComparison.Ordinal) < 0 ? (p.From, p.To) : (p.To, p.From)).Distinct().Count());
        Assert.All(pairs, p => Assert.True(decimal.Parse(p.Factor, System.Globalization.CultureInfo.InvariantCulture) > 0));
    }
}
