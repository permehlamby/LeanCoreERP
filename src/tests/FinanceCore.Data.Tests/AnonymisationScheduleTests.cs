namespace FinanceCore.Data.Tests;

/// <summary>The daily anonymisation run and its dry-run period (12, 4.3, Q2, F-IMPL-134).</summary>
[Collection("db")]
public class AnonymisationScheduleTests
{
    private static async Task<Guid> DueAddressAsync(TestTenant t)
    {
        Guid order = Guid.NewGuid();
        await t.ExecuteAsync(
            "insert into core.order_address_snapshot (tenant_id, company_id, order_kind, order_id, address_role, name, address_line_1, city, country_code, copied_from_partner, retention_until) " +
            "values (@t, @c, 'SALES', @o, 'SHIP_TO', 'Ada', 'Street 2', 'Aarhus', 'DK', true, '2020-12-31')", ("c", t.CompanyId), ("o", order));
        return order;
    }

    private static Task<long> ClearedAsync(TestTenant t, Guid order) =>
        t.ScalarAsync<long>("select count(*) from core.order_address_snapshot where tenant_id = @t and order_id = @o and anonymised_at is not null and name is null", ("o", order));

    [Fact]
    public async Task TheFirstRunStartsTheDryRunPeriodAndTheRunsAfterItExecute()
    {
        var t = await TestTenant.CreateReadyAsync();
        var schedule = new AnonymisationSchedule(t.App);
        Guid order = await DueAddressAsync(t);
        var day1 = new DateOnly(2026, 12, 2);

        var first = await schedule.RunAsync(t.TenantId, day1);
        Assert.Equal(("DRY_RUN", new DateOnly(2026, 12, 30)), (first.Mode, first.DryRunUntil!.Value));   // four weeks from the first run
        Assert.Equal(1, first.Run.SnapshotsAnonymised);   // reported, not done
        Assert.Equal("SCHEDULED", first.Run.RunType);
        Assert.Equal(0L, await ClearedAsync(t, order));
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.outbox_event where tenant_id = @t and event_type = 'retention.applied' and is_audit and actor_ref = 'job:anonymisation'"));

        var replay = await schedule.RunAsync(t.TenantId, day1);
        Assert.Equal(first.Run.RunId, replay.Run.RunId);   // the key of the day: nothing new
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.anonymisation_run where tenant_id = @t"));

        Assert.Equal("DRY_RUN", (await schedule.RunAsync(t.TenantId, day1.AddDays(27))).Mode);
        Assert.Equal(0L, await ClearedAsync(t, order));
        var executed = await schedule.RunAsync(t.TenantId, day1.AddDays(28));
        Assert.Equal(("EXECUTE", null), (executed.Mode, executed.DryRunUntil));
        Assert.Equal(1L, await ClearedAsync(t, order));
        Assert.Equal(0, (await schedule.RunAsync(t.TenantId, day1.AddDays(29))).Run.SnapshotsAnonymised);
    }

    [Fact]
    public async Task ASettingOfZeroWeeksExecutesFromTheFirstRun()
    {
        var t = await TestTenant.CreateReadyAsync();
        await t.ExecuteAsync("update core.tenant_setting set anonymisation_dry_run_weeks = 0 where tenant_id = @t");
        Guid order = await DueAddressAsync(t);
        var run = await new AnonymisationSchedule(t.App).RunAsync(t.TenantId, new DateOnly(2026, 12, 2));
        Assert.Equal("EXECUTE", run.Mode);
        Assert.Equal(1L, await ClearedAsync(t, order));
    }

    [Fact]
    public async Task TheCliRunsTheDailyAnonymisationOfATenant()
    {
        string tenant = "T" + Guid.NewGuid().ToString("N")[..8];
        var provisioner = new PlatformProvisioner(TestTenant.AdminSource);
        async Task<(int, string)> Cli(params string[] args)
        {
            var output = new StringWriter();
            int code = await new FinanceCore.Platform.Cli.PlatformCli(provisioner, output, anonymisation: new AnonymisationSchedule(TestTenant.AdminSource)).RunAsync(args);
            return (code, output.ToString());
        }
        Assert.Equal(0, (await Cli("tenant", "create", "--code", tenant, "--name", "Anon cli", "--purpose", "TEST", "--currencies", "DKK")).Item1);
        var ok = await Cli("anonymisation", "run", "--tenant", tenant, "--day", "2026-12-02");
        Assert.Equal(0, ok.Item1);
        Assert.Contains("DRY_RUN until 2026-12-30: 0 snapshots, 0 partners", ok.Item2);
        Assert.Equal(2, (await Cli("anonymisation", "run")).Item1);   // --tenant is required
    }
}
