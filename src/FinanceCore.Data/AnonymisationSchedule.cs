using FinanceCore.Core.Commands;
using FinanceCore.Core.Retention;
using Npgsql;

namespace FinanceCore.Data;

public sealed record ScheduledAnonymisationResult(string Mode, DateOnly? DryRunUntil, AnonymisationRunResult Run);

/// <summary>
/// The daily anonymisation run of a tenant (12, 4.3, Q2): `anonymisation:run` under the service identity <c>job:anonymisation</c> with the key of the day, so a second run of the same day replays
/// and writes nothing. The first scheduled run of a tenant starts a dry-run period of `tenant_setting.anonymisation_dry_run_weeks` (default 4): until it has passed the runs are DRY_RUN, and their
/// report is the audit event retention.applied, so that a wrong retention rule can be corrected before anything is changed. After it the runs are EXECUTE with no approval of each run.
/// A scheduler outside the database calls it once a day, for instance `financecore-platform anonymisation run`.
/// </summary>
public sealed class AnonymisationSchedule(NpgsqlDataSource source)
{
    public async Task<ScheduledAnonymisationResult> RunAsync(Guid tenantId, DateOnly day, CancellationToken ct = default)
    {
        DateOnly? first = null; int weeks = 4;
        await using (TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Retention, ct: ct))
        {
            await using (var cmd = tx.Command("select min(substring(idempotency_key from 'anonymisation-daily-([0-9]{4}-[0-9]{2}-[0-9]{2})$'))::text from core.anonymisation_run where tenant_id = @t and run_type = 'SCHEDULED'"))
            {
                cmd.Parameters.AddWithValue("t", tenantId);
                if (await cmd.ExecuteScalarAsync(ct) is string d && DateOnly.TryParse(d, out DateOnly parsed)) first = parsed;   // the day of the run's key, not the clock of the database
            }
            await using (var cmd = tx.Command("select anonymisation_dry_run_weeks from core.tenant_setting where tenant_id = @t"))
            {
                cmd.Parameters.AddWithValue("t", tenantId);
                if (await cmd.ExecuteScalarAsync(ct) is int w) weeks = w;
            }
        }

        // the first run of all starts the period, on the day it runs
        DateOnly start = first ?? day;
        if (first is { } f && f > day) start = day;   // a run for an earlier day than the first one (a catch-up) does not move the period
        DateOnly until = start.AddDays(weeks * 7);
        string mode = day < until ? "DRY_RUN" : "EXECUTE";

        string key = $"anonymisation-daily-{day:yyyy-MM-dd}";
        var ctx = new CommandContext(key, key, Anonymisation.ScheduledActor, new HashSet<string> { Anonymisation.Permission }, "JOB");
        var result = await new AnonymisationCommands(source).RunAsync(tenantId, ctx, new AnonymisationRunRequest(mode), "SCHEDULED", day, ct);
        if (result.Status != CommandStatus.Ok)
            throw new InvalidOperationException($"anonymisation:run failed: {string.Join(", ", result.Errors.Select(e => e.Code))}");
        return new ScheduledAnonymisationResult(mode, mode == "DRY_RUN" ? until : null, result.Value!);
    }
}
