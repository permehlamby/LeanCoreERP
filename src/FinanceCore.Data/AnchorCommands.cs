using System.Text.Json;
using FinanceCore.Core.Closing;
using FinanceCore.Core.Chains;
using FinanceCore.Core.Commands;
using FinanceCore.Core.Posting;
using Npgsql;

namespace FinanceCore.Data;

/// <summary>
/// anchors:create (06, 7.3, 02, 9.5, A1, A2): writes the anchor requests (PENDING) of one chain type of a company, or of one ledger, without any external call. It takes share
/// locks on all chain heads of the company in the sorted order through core.lock_all_heads_share, so the digest matches a committed head, and reads each head under that lock.
/// It writes no head and takes no number counter. A head that has not moved since its newest anchor gets no new anchor (the daily run of ADR-046 would otherwise write the
/// same anchor every day). The token is fetched after commit by AnchorJobs. One anchor.created audit event per anchor in the same transaction.
/// </summary>
public sealed class AnchorCommands(NpgsqlDataSource source)
{
    public const string Permission = AnchorRules.CreatePermission;
    public const string CommandName = AnchorRules.CreateCommand;

    public Task<CommandResult<CreateAnchorsResult>> CreateAsync(Guid tenantId, CommandContext ctx, CreateAnchorsRequest req, CancellationToken ct = default)
    {
        if (!ctx.Permissions.Contains(Permission))
            return Task.FromResult(Rejected(JournalDocumentPoster.Error("AUTH.PERMISSION_MISSING", "P0", "", ("permission", Permission))));        var shape = new List<CommandError>();
        void Invalid(string path, string reason) => shape.Add(JournalDocumentPoster.Error("SCHEMA.INVALID_VALUE", "P1", path, ("reason", reason)));
        if (string.IsNullOrWhiteSpace(ctx.IdempotencyKey) || ctx.IdempotencyKey.Length > 90) Invalid("idempotency_key", "required, at most 90 characters");
        if (string.IsNullOrWhiteSpace(ctx.CorrelationId) || ctx.CorrelationId.Length > 100) Invalid("correlation_id", "required, at most 100 characters");
        if (string.IsNullOrWhiteSpace(ctx.Actor) || ctx.Actor.Length > 100) Invalid("actor", "required, at most 100 characters");
        if (req.CompanyId == Guid.Empty) Invalid("company_id", "required");
        if (!ChainRules.ChainTypes.Contains(req.ChainType))
            shape.Add(JournalDocumentPoster.Error("SCHEMA.INVALID_VALUE", "P1", "chain_type", ("allowed_values", ChainRules.ChainTypes)));
        if (req.ScopeKey is { Length: > 50 }) Invalid("scope_key", "at most 50 characters");
        if (shape.Count > 0) return Task.FromResult(CommandResult<CreateAnchorsResult>.Rejected(shape));
        // a chain type without a scope ignores the scope key (06, 7.3)
        CreateAnchorsRequest effective = req.ChainType == "LEDGER" ? req : req with { ScopeKey = null };
        return WithRetryAsync(() => CreateOnceAsync(tenantId, ctx, effective, AnchorRules.Fingerprint(effective), ct));
    }

    private static async Task<CommandResult<CreateAnchorsResult>> WithRetryAsync(Func<Task<CommandResult<CreateAnchorsResult>>> once)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return await once(); }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation && ex.TableName == "command_log" && attempt == 0) { }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
            {
                return CommandResult<CreateAnchorsResult>.Failed(new CommandError("SYSTEM.LOCK_TIMEOUT", "P7", "", null, true));
            }
            catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure)
            {
                return CommandResult<CreateAnchorsResult>.Failed(new CommandError("SYSTEM.CONFLICT", "P7", "", null, true));
            }
        }
    }

    private async Task<CommandResult<CreateAnchorsResult>> CreateOnceAsync(Guid tenantId, CommandContext ctx, CreateAnchorsRequest req, byte[] fingerprint, CancellationToken ct)
    {
        await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Closing, ct: ct);

        CommandSupport.EarlierCommand? earlier = await CommandSupport.FindEarlierAsync(tx, tenantId, ctx.IdempotencyKey, ct);
        if (earlier is not null)
        {
            if (!earlier.Fingerprint.AsSpan().SequenceEqual(fingerprint))
                return Rejected(JournalDocumentPoster.Error("IDEMPOTENCY.KEY_REUSED_DIFFERENT_REQUEST", "P1", "idempotency_key"));
            // the anchors of one command share one anchored_at
            var replay = new List<AnchorRef>();
            if (earlier.EntityId is { } first)
            {
                await using var cmd = tx.Command(
                    "select a.anchor_id, a.chain_type, a.scope_key, a.chain_seq, a.anchor_state from core.chain_anchor a join core.chain_anchor f on f.tenant_id = a.tenant_id and f.anchor_id = @f " +
                    "where a.tenant_id = @t and a.company_id = f.company_id and a.anchored_at = f.anchored_at order by a.chain_type, a.scope_key");
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("f", first);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) replay.Add(new AnchorRef(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetString(4)));
            }
            return CommandResult<CreateAnchorsResult>.Ok(new CreateAnchorsResult(req.CompanyId, replay, 0), earlier.CommandLogId, replay: true);
        }

        // P2
        JournalDocumentPoster.CompanyRow? company = await JournalDocumentPoster.ReadCompanyAsync(tx, tenantId, req.CompanyId, ct);
        if (company is null) return Rejected(JournalDocumentPoster.Error("COMPANY.NOT_FOUND", "P2", "company_id"));
        string? scope = req.ChainType == "LEDGER" ? req.ScopeKey?.ToLowerInvariant() : "";

        // P7 (A1): the heads of the company in share mode, in the sorted order, then the heads are read under that lock
        await using (var cmd = tx.Command("select core.lock_all_heads_share(@c)")) { cmd.Parameters.AddWithValue("c", req.CompanyId); await cmd.ExecuteScalarAsync(ct); }
        var (written, unchanged) = await AnchorRequests.WriteAsync(tx, tenantId, req.CompanyId, req.ChainType, scope, skipUnchanged: true, ct);
        if (written.Count == 0 && unchanged == 0)
            return Rejected(JournalDocumentPoster.Error("ANCHOR.CHAIN_NOT_FOUND", "P2", "chain_type", ("chain_type", req.ChainType), ("scope_key", req.ScopeKey)));

        Guid logId = written.Count > 0
            ? await CommandSupport.WriteLogAsync(tx, tenantId, req.CompanyId, ctx, CommandName, fingerprint, "CHAIN_ANCHOR", written[0].AnchorId, ct)
            : await CommandSupport.WriteLogAsync(tx, tenantId, req.CompanyId, ctx, CommandName, fingerprint, "COMPANY", req.CompanyId, ct);
        DateTime now = DateTime.UtcNow;
        foreach (AnchorRef a in written)
            await CommandSupport.WriteOutboxAsync(tx, tenantId, req.CompanyId, ctx, "anchor.created", "CHAIN_ANCHOR", a.AnchorId.ToString("D"), "CREATED", now, isAudit: true,
                JsonSerializer.Serialize(new Dictionary<string, object?> { ["chain_type"] = a.ChainType, ["scope"] = a.ScopeKey, ["chain_seq"] = a.ChainSeq }),
                JsonSerializer.Serialize(new Dictionary<string, object?> { ["anchor_state"] = a.AnchorState }), ct);
        await tx.CommitAsync(ct);
        return CommandResult<CreateAnchorsResult>.Ok(new CreateAnchorsResult(req.CompanyId, written, unchanged), logId);
    }

    private static CommandResult<CreateAnchorsResult> Rejected(CommandError e) => CommandResult<CreateAnchorsResult>.Rejected([e]);
}
