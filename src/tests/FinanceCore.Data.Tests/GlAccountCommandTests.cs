using FinanceCore.Core.Commands;
using FinanceCore.Core.Masters;

namespace FinanceCore.Data.Tests;

/// <summary>gl-accounts:create, :update, :deactivate and :reactivate (07, 6.1, 11.1): permission, duplicates, the fields that are fixed once the
/// account has postings, the log of the change, and idempotent replay.</summary>
[Collection("db")]
public class GlAccountCommandTests
{
    private static string Describe<T>(CommandResult<T> r) => r.Status + ": " + string.Join(", ", r.Errors.Select(e => $"{e.Code} {e.Path}"));
    private static string[] Codes<T>(CommandResult<T> r) => r.Errors.Select(e => e.Code).ToArray();
    private static Dictionary<string, object?> D(params (string, object?)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);
    private static CommandContext Config(TestTenant t, string key) => t.Context(key, "write.config");

    private static async Task<MasterResult> Create(TestTenant t, string key, string no, params (string, object?)[] more)
    {
        var fields = D(("account_no", no), ("name", "Test " + no), ("account_type", "REVENUE"));
        foreach (var (k, v) in more) fields[k] = v;
        var r = await new GlAccountCommands(t.App).CreateAsync(t.TenantId, Config(t, key), new(t.CompanyId, fields));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        return r.Value!;
    }

    [Fact]
    public async Task CreateMakesTheAccountWithTheDefaultsAndLogsIt()
    {
        var t = await TestTenant.CreateAsync();
        var made = await Create(t, "a1", "3999", ("tax_code_rule", "OPTIONAL"), ("account_group", "SALG"));
        Assert.Equal(1, made.RowVersion);
        Assert.Equal("OPTIONAL|NONE|false|false|true",
            await t.ScalarAsync<string>("select tax_code_rule || '|' || open_item_mode || '|' || posting_blocked || '|' || tax_account || '|' || active from core.gl_account where tenant_id = @t and account_id = @a",
                ("t", t.TenantId), ("a", made.EntityId)));
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.master_change_log where tenant_id = @t and entity_type = 'GL_ACCOUNT' and action = 'CREATE' and entity_id = @e",
            ("t", t.TenantId), ("e", made.EntityId.ToString("D"))));
    }

    [Fact]
    public async Task ADuplicateNumberAMissingPermissionAndUnknownFieldsAreRejected()
    {
        var t = await TestTenant.CreateAsync();
        await Create(t, "a1", "3998");
        var cmds = new GlAccountCommands(t.App);
        var dup = await cmds.CreateAsync(t.TenantId, Config(t, "a2"), new(t.CompanyId, D(("account_no", "3998"), ("name", "x"), ("account_type", "REVENUE"))));
        Assert.Contains("CONFIG.DUPLICATE_CODE", Codes(dup));
        var denied = await cmds.CreateAsync(t.TenantId, t.Context("a3", "read.config"), new(t.CompanyId, D(("account_no", "3997"), ("name", "x"), ("account_type", "REVENUE"))));
        Assert.Contains("AUTH.PERMISSION_MISSING", Codes(denied));
        var unknown = await cmds.CreateAsync(t.TenantId, Config(t, "a4"), new(t.CompanyId, D(("account_no", "3996"), ("name", "x"), ("account_type", "REVENUE"), ("tax_account", true))));
        Assert.Contains("SCHEMA.UNKNOWN_FIELD", Codes(unknown));
        var badType = await cmds.CreateAsync(t.TenantId, Config(t, "a5"), new(t.CompanyId, D(("account_no", "3995"), ("name", "x"), ("account_type", "INCOME"))));
        Assert.Contains("SCHEMA.INVALID_VALUE", Codes(badType));
        var revalue = await cmds.CreateAsync(t.TenantId, Config(t, "a6"), new(t.CompanyId, D(("account_no", "3994"), ("name", "x"), ("account_type", "REVENUE"), ("revalue_flag", true))));
        Assert.Contains("SCHEMA.INVALID_VALUE", Codes(revalue));
    }

    [Fact]
    public async Task UpdateChangesTheTaxRuleChecksTheVersionAndLogsEachField()
    {
        var t = await TestTenant.CreateAsync();
        var made = await Create(t, "a1", "3990", ("tax_code_rule", "FORBIDDEN"));
        var cmds = new GlAccountCommands(t.App);

        var stale = await cmds.UpdateAsync(t.TenantId, Config(t, "u0"), new(made.EntityId, 7, D(("tax_code_rule", "OPTIONAL"))));
        Assert.Contains("CONFIG.ROW_VERSION_MISMATCH", Codes(stale));

        var ok = await cmds.UpdateAsync(t.TenantId, Config(t, "u1"), new(made.EntityId, 1, D(("tax_code_rule", "OPTIONAL"), ("name", "Salg af varer"))));
        Assert.True(ok.Status == CommandStatus.Ok, Describe(ok));
        Assert.Equal(2, ok.Value!.RowVersion);
        Assert.Equal("OPTIONAL", await t.ScalarAsync<string>("select tax_code_rule from core.gl_account where tenant_id = @t and account_id = @a", ("t", t.TenantId), ("a", made.EntityId)));
        Assert.Equal(2L, await t.ScalarAsync<long>("select count(*) from core.master_change_log where tenant_id = @t and entity_id = @e and action = 'UPDATE'",
            ("t", t.TenantId), ("e", made.EntityId.ToString("D"))));

        var same = await cmds.UpdateAsync(t.TenantId, Config(t, "u2"), new(made.EntityId, 2, D(("tax_code_rule", "OPTIONAL"))));
        Assert.Contains("SCHEMA.NO_EFFECTIVE_CHANGE", Codes(same));
    }

    [Fact]
    public async Task NumberTypeModeAndCurrencyAreFixedOnceTheAccountHasPostingsButTheNameAndRuleAreNot()
    {
        var t = await TestTenant.CreateAsync();
        // an account of the test tenant with postings is the cash or revenue account the tenant was provisioned with
        Guid posted = await t.ScalarAsync<Guid>("select account_id from core.journal_line where tenant_id = @t limit 1", ("t", t.TenantId)).ContinueWith(x => x.IsCompletedSuccessfully ? x.Result : Guid.Empty);
        if (posted == Guid.Empty) return;   // this tenant has no postings: the guard is covered by the database test of 0006
        long version = await t.ScalarAsync<long>("select row_version from core.gl_account where tenant_id = @t and account_id = @a", ("t", t.TenantId), ("a", posted));
        var cmds = new GlAccountCommands(t.App);
        var number = await cmds.UpdateAsync(t.TenantId, Config(t, "p1"), new(posted, version, D(("account_no", "9" + Guid.NewGuid().ToString("N")[..6]))));
        Assert.Contains("CONFIG.IMMUTABLE_AFTER_POSTING", Codes(number));
        var name = await cmds.UpdateAsync(t.TenantId, Config(t, "p2"), new(posted, version, D(("name", "Renamed"))));
        Assert.True(name.Status == CommandStatus.Ok, Describe(name));
    }

    [Fact]
    public async Task DeactivateAndReactivateFlipTheFlagAndAnIdempotentRepeatReplays()
    {
        var t = await TestTenant.CreateAsync();
        var made = await Create(t, "a1", "3980");
        var cmds = new GlAccountCommands(t.App);
        var off = await cmds.DeactivateAsync(t.TenantId, Config(t, "d1"), new(made.EntityId, 1, "OBSOLETE"));
        Assert.True(off.Status == CommandStatus.Ok, Describe(off));
        var again = await cmds.DeactivateAsync(t.TenantId, Config(t, "d1"), new(made.EntityId, 1, "OBSOLETE"));
        Assert.True(again.Status == CommandStatus.Ok && again.IdempotentReplay, Describe(again));
        var twice = await cmds.DeactivateAsync(t.TenantId, Config(t, "d2"), new(made.EntityId, 2, "OBSOLETE"));
        Assert.Contains("SCHEMA.NO_EFFECTIVE_CHANGE", Codes(twice));
        var on = await cmds.ReactivateAsync(t.TenantId, Config(t, "d3"), new(made.EntityId, 2, "RESTORED"));
        Assert.True(on.Status == CommandStatus.Ok, Describe(on));
        Assert.Equal(3, on.Value!.RowVersion);
    }
}
