using System.Text.Json;
using FinanceCore.Core.Closing;
using FinanceCore.Core.Commands;
using Npgsql;
using NpgsqlTypes;

namespace FinanceCore.Data;

/// <summary>
/// The stamping job of the anchors (02, 9.5, A2, 20, 9): after commit it sends the digest of every PENDING anchor to the timestamp authority and sets the S columns once, PENDING
/// to STAMPED, with the token, the authority id and the time of storing. No external call runs inside a transaction: the PENDING rows are read in one transaction, each call
/// runs outside any, and each result is stored in a short transaction of its own. A call that fails leaves the row PENDING (it is retried by the next run) and writes the
/// audit event anchor.stamp_failed. The job writes no chain head and takes no number counter. `anchor_ref` stays null until object storage is built (20, 10).
/// </summary>
public sealed class AnchorJobs(NpgsqlDataSource source)
{
    private sealed record Pending(Guid AnchorId, Guid CompanyId, byte[] Digest);

    private static CommandContext Context(string correlation) => new(correlation, correlation, AnchorRules.JobActor, new HashSet<string>(), "JOB");

    /// <summary>
    /// Stamps up to <paramref name="max"/> PENDING anchors of the tenant, oldest first. A failed attempt puts the anchor in a backoff (AnchorRules.Backoff, counted from the
    /// anchor.stamp_failed events of the anchor): until it has passed the anchor is not tried and is counted as deferred. Anchors that are still PENDING afterwards are counted
    /// in the result. <paramref name="now"/> is the clock of the backoff (the time of the failure is the one stored in the event).
    /// </summary>
    public async Task<AnchorStampResult> StampPendingAsync(Guid tenantId, ITimestampAuthority authority, int max = 100, DateTime? now = null, CancellationToken ct = default)
    {
        DateTime clock = now ?? DateTime.UtcNow;
        var pending = new List<Pending>();
        long total; int deferred = 0;
        await using (TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Anchor, ct: ct))
        {
            await using (var cmd = tx.Command(
                "select a.anchor_id, a.company_id, a.anchor_digest, f.n, f.last_at from core.chain_anchor a " +
                "left join lateral (select count(*) as n, max(e.occurred_at) as last_at from core.outbox_event e where e.tenant_id = a.tenant_id and e.event_type = 'anchor.stamp_failed' " +
                "and e.entity_key = a.anchor_id::text) f on true where a.tenant_id = @t and a.anchor_state = 'PENDING' order by a.anchored_at, a.anchor_id"))
            {
                cmd.Parameters.AddWithValue("t", tenantId);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    int failures = (int)r.GetInt64(3);
                    if (failures > 0 && !r.IsDBNull(4) && DateTime.SpecifyKind(r.GetDateTime(4), DateTimeKind.Utc) + AnchorRules.Backoff(failures) > clock) { deferred++; continue; }
                    if (pending.Count < max) pending.Add(new Pending(r.GetGuid(0), r.GetGuid(1), (byte[])r[2]));
                }
            }
            await using var count = tx.Command("select count(*) from core.chain_anchor where tenant_id = @t and anchor_state = 'PENDING'");
            count.Parameters.AddWithValue("t", tenantId);
            total = Convert.ToInt64(await count.ExecuteScalarAsync(ct));
        }

        int stamped = 0, failed = 0;
        foreach (Pending p in pending)
        {
            TimestampResponse? response = null;
            string? failure = null;
            try { response = await authority.StampAsync(p.Digest, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { failure = ex.GetType().Name + ": " + ex.Message; }

            await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Anchor, ct: ct);
            if (response is not null)
            {
                await using var cmd = tx.Command(
                    "update core.chain_anchor set anchor_state = 'STAMPED', timestamp_token = @token, tsa_id = @tsa, stamped_at = @at " +
                    "where tenant_id = @t and anchor_id = @id and anchor_state = 'PENDING'");
                cmd.Parameters.AddWithValue("token", response.Token); cmd.Parameters.AddWithValue("tsa", response.AuthorityId);
                cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = DateTime.UtcNow });
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("id", p.AnchorId);
                // another run may have stamped it: the row is then not PENDING any more and counts as done
                await cmd.ExecuteNonQueryAsync(ct);
                await tx.CommitAsync(ct);
                stamped++;
            }
            else
            {
                CommandContext ctx = Context("anchor-stamp-" + p.AnchorId.ToString("N"));
                DateTime failedAt = DateTime.UtcNow;
                await CommandSupport.WriteOutboxAsync(tx, tenantId, p.CompanyId, ctx, AnchorRules.FailedEvent, "CHAIN_ANCHOR", p.AnchorId.ToString("D"), "STAMP_FAILED", failedAt, isAudit: true, null,
                    JsonSerializer.Serialize(new Dictionary<string, object?> { ["anchor_state"] = "PENDING", ["error"] = failure!.Length > 300 ? failure[..300] : failure }), ct);
                await tx.CommitAsync(ct);
                failed++;
            }
        }
        return new AnchorStampResult(stamped, failed, (int)Math.Max(0, total - stamped), deferred);
    }
}
