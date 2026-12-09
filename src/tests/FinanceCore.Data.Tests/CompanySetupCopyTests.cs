using FinanceCore.Core.Commands;
using FinanceCore.Core.Masters;

namespace FinanceCore.Data.Tests;

/// <summary>companies:copy-setup (07, 11.4a, F-IMPL-163): permission, the dry run that writes nothing, the copy of accounts and number series to a DRAFT company, the
/// create-only second run and the refusal of a target that is not in DRAFT.</summary>
[Collection("db")]
public class CompanySetupCopyTests
{
    private static string Describe<T>(CommandResult<T> r) => r.Status + ": " + string.Join(", ", r.Errors.Select(e => $"{e.Code} {e.Path}"));
    private static Dictionary<string, object?> D(params (string, object?)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);

    private static async Task<Guid> NewDraftCompany(TestTenant t, string key, string code)
    {
        var r = await new OrganisationCommands(t.App).CreateCompanyAsync(t.TenantId, t.Context(key, "write.config"),
            new(D(("company_code", code), ("legal_name", "Kopi " + code), ("country_code", "DK"), ("local_currency", "DKK")), null, null, null));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        return r.Value!.EntityId;
    }

    private static async Task SeedSourceAsync(TestTenant t)
    {
        var accounts = new GlAccountCommands(t.App);
        foreach (var (no, type) in new[] { ("1000", "ASSET"), ("3000", "REVENUE") })
        {
            var r = await accounts.CreateAsync(t.TenantId, t.Context("acc" + no, "write.config"), new(t.CompanyId, D(
                ("account_no", no), ("name", "Konto " + no), ("account_type", type), ("open_item_mode", "NONE"), ("revalue_flag", false), ("tax_code_rule", "OPTIONAL"), ("valid_from", "2020-01-01"))));
            Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        }
        await t.ExecuteAsync("insert into core.number_series (tenant_id, company_id, series_code, description, prefix, include_fiscal_year, separator, number_length, is_legal) " +
                             "values (@t, @c, 'SRC-JRN', 'Kopiserie', 'K', true, '-', 6, true)", ("t", t.TenantId), ("c", t.CompanyId));
    }

    private static CopyCompanySetupRequest Req(Guid source, Guid target, bool dry = false) => new(source, target, new DateOnly(2026, 1, 1), DryRun: dry);

    [Fact]
    public async Task ADryRunReportsWhatWouldBeCreatedAndWritesNothing()
    {
        var t = await TestTenant.CreateAsync();
        await SeedSourceAsync(t);
        Guid target = await NewDraftCompany(t, "c1", "COPY1");
        var r = await new CompanySetupCopier(t.App).CopyAsync(t.TenantId, t.Context("dry", CompanySetupCopier.Permission), Req(t.CompanyId, target, dry: true));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        Assert.True(r.Value!.DryRun);
        Assert.Contains(r.Value.Items, i => i.EntityType == "GL_ACCOUNT" && i.Key == "1000" && i.Action == "WOULD_CREATE");
        Assert.Contains(r.Value.Items, i => i.EntityType == "NUMBER_SERIES" && i.Key == "SRC-JRN" && i.Action == "WOULD_CREATE");
        Assert.Null(r.Value.CopyId);
        Assert.Equal(0L, await t.ScalarAsync<long>("select count(*) from core.gl_account where tenant_id = @t and company_id = @c", ("t", t.TenantId), ("c", target)));
        Assert.Equal(0L, await t.ScalarAsync<long>("select count(*) from core.company_setup_copy where tenant_id = @t", ("t", t.TenantId)));
    }

    [Fact]
    public async Task TheCopyCreatesAccountsAndSeriesRecordsItAndASecondRunSkipsWhatExists()
    {
        var t = await TestTenant.CreateAsync();
        await SeedSourceAsync(t);
        Guid target = await NewDraftCompany(t, "c1", "COPY2");
        var copier = new CompanySetupCopier(t.App);
        var first = await copier.CopyAsync(t.TenantId, t.Context("copy1", CompanySetupCopier.Permission), Req(t.CompanyId, target));
        Assert.True(first.Status == CommandStatus.Ok, Describe(first));
        Assert.Contains(first.Value!.Items, i => i.EntityType == "GL_ACCOUNT" && i.Key == "3000" && i.Action == "CREATED");
        Assert.NotNull(first.Value.CopyId);
        Assert.Equal(2L, await t.ScalarAsync<long>("select count(*) from core.gl_account where tenant_id = @t and company_id = @c", ("t", t.TenantId), ("c", target)));
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.number_series where tenant_id = @t and company_id = @c and series_code = 'SRC-JRN'", ("t", t.TenantId), ("c", target)));
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.company_setup_copy where tenant_id = @t and target_company_id = @c", ("t", t.TenantId), ("c", target)));

        var second = await copier.CopyAsync(t.TenantId, t.Context("copy2", CompanySetupCopier.Permission), Req(t.CompanyId, target));
        Assert.True(second.Status == CommandStatus.Ok, Describe(second));
        Assert.DoesNotContain(second.Value!.Items, i => i.Action == "CREATED" && i.EntityType is "GL_ACCOUNT" or "NUMBER_SERIES");
        Assert.Equal(2L, await t.ScalarAsync<long>("select count(*) from core.gl_account where tenant_id = @t and company_id = @c", ("t", t.TenantId), ("c", target)));
    }

    [Fact]
    public async Task APermissionIsRequiredAndTheTargetMustBeADraftOfAnotherCompany()
    {
        var t = await TestTenant.CreateReadyAsync();   // the company of the tenant is ACTIVE
        Guid draft = await NewDraftCompany(t, "c1", "COPY3");
        var copier = new CompanySetupCopier(t.App);
        var denied = await copier.CopyAsync(t.TenantId, t.Context("p1", "write.config"), Req(draft, t.CompanyId));
        Assert.Contains("AUTH.PERMISSION_MISSING", denied.Errors.Select(e => e.Code));
        var active = await copier.CopyAsync(t.TenantId, t.Context("p2", CompanySetupCopier.Permission), Req(draft, t.CompanyId));
        Assert.Contains("SCHEMA.INVALID_VALUE", active.Errors.Select(e => e.Code));
        var same = await copier.CopyAsync(t.TenantId, t.Context("p3", CompanySetupCopier.Permission), Req(draft, draft));
        Assert.Contains("SCHEMA.INVALID_VALUE", same.Errors.Select(e => e.Code));
        var missing = await copier.CopyAsync(t.TenantId, t.Context("p4", CompanySetupCopier.Permission), Req(draft, Guid.NewGuid()));
        Assert.Contains("COMPANY.NOT_FOUND", missing.Errors.Select(e => e.Code));
    }
}
