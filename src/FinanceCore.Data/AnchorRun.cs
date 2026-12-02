using FinanceCore.Core.Chains;
using FinanceCore.Core.Closing;
using FinanceCore.Core.Commands;
using Npgsql;

namespace FinanceCore.Data;

/// <summary>
/// The daily anchor run of a tenant (02, 9.5 Q7: daily per chain, 06, 7.3, ADR-046): for every ACTIVE company and every chain type it runs anchors:create under the service identity
/// <c>job:anchor-daily</c> with the key of the day, so a second run of the same day replays and writes nothing, then it stamps the PENDING anchors (AnchorJobs, with the backoff of a
/// failed attempt). A scheduler outside the database calls it once a day, for instance through `financecore-platform anchors run` (cron, an Azure Container Apps job). A rehearsal
/// tenant is not anchored externally (ADR-134, 20, 9) and is skipped.
/// </summary>
public sealed class AnchorRun(NpgsqlDataSource source)
{
    public async Task<AnchorRunResult> RunAsync(Guid tenantId, ITimestampAuthority authority, DateOnly day, DateTime? now = null, CancellationToken ct = default)
    {
        var companies = new List<Guid>();
        await using (TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Read, ct: ct))
        {
            await using (var cmd = tx.Command("select purpose from platform.tenant where tenant_id = @t"))
            {
                cmd.Parameters.AddWithValue("t", tenantId);
                if (await cmd.ExecuteScalarAsync(ct) is "REHEARSAL") return new AnchorRunResult(0, 0, 0, 0, new AnchorStampResult(0, 0, 0), Skipped: true);
            }
            await using var list = tx.Command("select company_id from core.company where tenant_id = @t and status = 'ACTIVE' order by company_id");
            list.Parameters.AddWithValue("t", tenantId);
            await using var r = await list.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) companies.Add(r.GetGuid(0));
        }

        var commands = new AnchorCommands(source);
        int created = 0, unchanged = 0, noChain = 0;
        foreach (Guid company in companies)
            foreach (string type in ChainRules.ChainTypes)
            {
                string key = $"anchor-daily-{day:yyyy-MM-dd}-{company:N}-{type}";
                var ctx = new CommandContext(key, key, AnchorRules.DailyActor, new HashSet<string> { AnchorRules.CreatePermission }, "JOB");
                var result = await commands.CreateAsync(tenantId, ctx, new CreateAnchorsRequest(company, type), ct);
                if (result.Status == CommandStatus.Ok) { if (!result.IdempotentReplay) { created += result.Value!.Anchors.Count; unchanged += result.Value.Unchanged; } }
                else if (result.Errors.Any(e => e.Code == "ANCHOR.CHAIN_NOT_FOUND")) noChain++;
                else throw new InvalidOperationException($"anchors:create of {type} for company {company:D} failed: {string.Join(", ", result.Errors.Select(e => e.Code))}");
            }

        AnchorStampResult stamp = await new AnchorJobs(source).StampPendingAsync(tenantId, authority, now: now, ct: ct);
        return new AnchorRunResult(companies.Count, created, unchanged, noChain, stamp, Skipped: false);
    }
}
