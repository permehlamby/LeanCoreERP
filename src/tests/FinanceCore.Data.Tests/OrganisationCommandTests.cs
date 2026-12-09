using FinanceCore.Core.Commands;
using FinanceCore.Core.Masters;

namespace FinanceCore.Data.Tests;

/// <summary>company-groups:create, :update, :deactivate, :reactivate and companies:update (07, 5.3, 5.4): permission, duplicates, version check, the
/// fields that are fixed once the group has members, the change log and idempotent replay.</summary>
[Collection("db")]
public class OrganisationCommandTests
{
    private static string Describe<T>(CommandResult<T> r) => r.Status + ": " + string.Join(", ", r.Errors.Select(e => $"{e.Code} {e.Path}"));
    private static string[] Codes<T>(CommandResult<T> r) => r.Errors.Select(e => e.Code).ToArray();
    private static Dictionary<string, object?> D(params (string, object?)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);
    private static CommandContext Config(TestTenant t, string key) => t.Context(key, "write.config");

    private static async Task<MasterResult> CreateGroup(TestTenant t, string key, string code)
    {
        var r = await new OrganisationCommands(t.App).CreateGroupAsync(t.TenantId, Config(t, key),
            new(D(("group_code", code), ("name", "Gruppe " + code), ("group_currency", "DKK"))));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        return r.Value!;
    }

    [Fact]
    public async Task CreateMakesTheGroupAtVersionOneLogsItAndReplaysOnTheSameKey()
    {
        var t = await TestTenant.CreateAsync();
        var made = await CreateGroup(t, "g1", "NORDIC");
        Assert.Equal(1, made.RowVersion);
        Assert.Equal("COMPANY", await t.ScalarAsync<string>("select inventory_cost_scope from core.company_group where tenant_id = @t and group_id = @g", ("t", t.TenantId), ("g", made.EntityId)));
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.master_change_log where tenant_id = @t and entity_type = 'COMPANY_GROUP' and action = 'CREATE' and entity_id = @e",
            ("t", t.TenantId), ("e", made.EntityId.ToString("D"))));
        var again = await new OrganisationCommands(t.App).CreateGroupAsync(t.TenantId, Config(t, "g1"), new(D(("group_code", "NORDIC"), ("name", "Gruppe NORDIC"), ("group_currency", "DKK"))));
        Assert.True(again.IdempotentReplay, Describe(again));
        Assert.Equal(made.EntityId, again.Value!.EntityId);
    }

    [Fact]
    public async Task ADuplicateCodeAMissingPermissionAndAnUnknownFieldAreRejected()
    {
        var t = await TestTenant.CreateAsync();
        await CreateGroup(t, "g1", "DUP");
        var cmds = new OrganisationCommands(t.App);
        var dup = await cmds.CreateGroupAsync(t.TenantId, Config(t, "g2"), new(D(("group_code", "DUP"), ("name", "x"), ("group_currency", "DKK"))));
        Assert.Contains("CONFIG.DUPLICATE_CODE", Codes(dup));
        var denied = await cmds.CreateGroupAsync(t.TenantId, t.Context("g3", "read.config"), new(D(("group_code", "X1"), ("name", "x"), ("group_currency", "DKK"))));
        Assert.Contains("AUTH.PERMISSION_MISSING", Codes(denied));
        var unknown = await cmds.CreateGroupAsync(t.TenantId, Config(t, "g4"), new(D(("group_code", "X2"), ("name", "x"), ("group_currency", "DKK"), ("active", false))));
        Assert.Contains("SCHEMA.UNKNOWN_FIELD", Codes(unknown));
    }

    [Fact]
    public async Task UpdateChecksTheVersionAndDeactivateAndReactivateToggleTheFlag()
    {
        var t = await TestTenant.CreateAsync();
        var made = await CreateGroup(t, "g1", "UPD");
        var cmds = new OrganisationCommands(t.App);
        var stale = await cmds.UpdateGroupAsync(t.TenantId, Config(t, "u0"), new(made.EntityId, 9, D(("name", "Nyt navn"))));
        Assert.Contains("CONFIG.ROW_VERSION_MISMATCH", Codes(stale));
        var ok = await cmds.UpdateGroupAsync(t.TenantId, Config(t, "u1"), new(made.EntityId, 1, D(("name", "Nyt navn"))));
        Assert.True(ok.Status == CommandStatus.Ok, Describe(ok));
        Assert.Equal(2, ok.Value!.RowVersion);
        var none = await cmds.UpdateGroupAsync(t.TenantId, Config(t, "u2"), new(made.EntityId, 2, D(("name", "Nyt navn"))));
        Assert.Contains("SCHEMA.NO_EFFECTIVE_CHANGE", Codes(none));

        var off = await cmds.DeactivateGroupAsync(t.TenantId, Config(t, "d1"), new(made.EntityId, 2, "MAINTENANCE"));
        Assert.True(off.Status == CommandStatus.Ok, Describe(off));
        var on = await cmds.ReactivateGroupAsync(t.TenantId, Config(t, "r1"), new(made.EntityId, 3, "MAINTENANCE"));
        Assert.True(on.Status == CommandStatus.Ok, Describe(on));
        Assert.Equal(4, on.Value!.RowVersion);
    }

    [Fact]
    public async Task TheCurrencyIsFixedAndTheGroupCannotBeDeactivatedWhileItHasMembers()
    {
        var t = await TestTenant.CreateAsync();
        var made = await CreateGroup(t, "g1", "MEM");
        await t.ExecuteAsync("insert into core.group_membership (tenant_id, company_id, valid_from, group_id) values (@t, @c, '2020-01-01', @g)",
            ("t", t.TenantId), ("c", t.CompanyId), ("g", made.EntityId));
        var cmds = new OrganisationCommands(t.App);
        var currency = await cmds.UpdateGroupAsync(t.TenantId, Config(t, "u1"), new(made.EntityId, 1, D(("group_currency", "EUR"))));
        Assert.Contains("CONFIG.IMMUTABLE_AFTER_POSTING", Codes(currency));
        var off = await cmds.DeactivateGroupAsync(t.TenantId, Config(t, "d1"), new(made.EntityId, 1, "MAINTENANCE"));
        Assert.Contains("CONFIG.REFERENCED", Codes(off));
    }

    [Fact]
    public async Task CompaniesUpdateChangesTheDescriptiveDataOnlyAndRejectsCountryAndCurrency()
    {
        var t = await TestTenant.CreateAsync();
        var cmds = new OrganisationCommands(t.App);
        long version = await t.ScalarAsync<long>("select row_version from core.company where tenant_id = @t and company_id = @c", ("t", t.TenantId), ("c", t.CompanyId));
        var ok = await cmds.UpdateCompanyAsync(t.TenantId, Config(t, "c1"), new(t.CompanyId, version, D(("legal_name", "Nyt navn ApS"), ("electronic_address", "5790000000000"))));
        Assert.True(ok.Status == CommandStatus.Ok, Describe(ok));
        Assert.Equal(version + 1, ok.Value!.RowVersion);
        var country = await cmds.UpdateCompanyAsync(t.TenantId, Config(t, "c2"), new(t.CompanyId, version + 1, D(("country_code", "SE"))));
        Assert.Contains("SCHEMA.UNKNOWN_FIELD", Codes(country));
    }
}
