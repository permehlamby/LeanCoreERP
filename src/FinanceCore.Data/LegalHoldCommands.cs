using System.Text.Json;
using FinanceCore.Core.Commands;
using FinanceCore.Core.Retention;
using Npgsql;
using static FinanceCore.Data.MasterSupport;

namespace FinanceCore.Data;

/// <summary>
/// legal-holds:place, :add-documents and :release (12, 4.4, 13), permission hold.manage, role cmd_config. A hold has a scope (TENANT, COMPANY, PARTNER, DOCUMENT_SET) and is
/// ACTIVE until it is released, once. Reason, authority and case reference are mandatory, a release needs a reason. Every command is idempotent by key and writes the audit event
/// legal_hold.changed (kind PLACED, DOCUMENTS_ADDED or RELEASED, references only) in its transaction. What a hold covers is evaluated by the anonymisation job and the tenant deletion.
/// </summary>
public sealed class LegalHoldCommands(NpgsqlDataSource source)
{
    private static CommandResult<LegalHoldResult> Reject(CommandError e) => CommandResult<LegalHoldResult>.Rejected([e]);

    private static List<CommandError> Shape(CommandContext ctx, List<CommandError>? more = null)
    {
        var errors = ValidateContext(ctx);
        if (more is not null) errors.AddRange(more);
        return errors;
    }

    private static void Text(List<CommandError> errors, string path, string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > max)
            errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", path, ("reason", $"required, at most {max} characters")));
    }

    private static void Documents(List<CommandError> errors, IReadOnlyList<Guid>? ids, bool required)
    {
        if (ids is null || ids.Count == 0)
        {
            if (required) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/document_ids", ("reason", "at least one document")));
        }
        else if (ids.Count > LegalHolds.MaxDocumentsPerCall || ids.Any(i => i == Guid.Empty))
            errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/document_ids", ("reason", $"at most {LegalHolds.MaxDocumentsPerCall} document ids, none empty")));
    }

    // ---------------------------------------------------------------------------------------------------------
    public Task<CommandResult<LegalHoldResult>> PlaceAsync(Guid tenantId, CommandContext ctx, PlaceLegalHoldRequest req, CancellationToken ct = default)
    {
        if (!ctx.Permissions.Contains(LegalHolds.Permission))
            return Task.FromResult(Reject(Error("AUTH.PERMISSION_MISSING", "P0", "", ("permission", LegalHolds.Permission))));
        var errors = Shape(ctx);
        if (!LegalHolds.Scopes.Contains(req.Scope)) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/scope", ("allowed_values", LegalHolds.Scopes)));
        else
        {
            bool company = req.CompanyId is not null, partner = req.PartnerId is not null;
            bool shapeOk = req.Scope switch
            {
                "TENANT" => !company && !partner,
                "COMPANY" => company && !partner,
                "PARTNER" => partner && !company,
                _ => company && !partner
            };
            if (!shapeOk) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/scope", ("reason", "TENANT takes no company and no partner, COMPANY a company, PARTNER a partner, DOCUMENT_SET a company")));
            if (req.CompanyId == Guid.Empty || req.PartnerId == Guid.Empty) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/scope", ("reason", "an id cannot be empty")));
            if (req.Scope != "DOCUMENT_SET" && req.DocumentIds is { Count: > 0 }) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/document_ids", ("reason", "only a DOCUMENT_SET hold has documents")));
            if (req.Scope == "DOCUMENT_SET") Documents(errors, req.DocumentIds, required: true);
        }
        Text(errors, "/reason", req.Reason, 500); Text(errors, "/authority", req.Authority, 200); Text(errors, "/case_reference", req.CaseReference, 100);
        if (errors.Count > 0) return Task.FromResult(CommandResult<LegalHoldResult>.Rejected(errors));

        byte[] fingerprint = LegalHolds.Fingerprint(req);
        return RunAsync(async () =>
        {
            await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Config, ct: ct);
            if (await Earlier(tx, tenantId, ctx, fingerprint, ct) is { } replay) return replay;

            if (req.CompanyId is { } c && !await ExistsAsync(tx, "select 1 from core.company where tenant_id = @t and company_id = @c", tenantId, ("c", c)))
                return Reject(Error("COMPANY.NOT_FOUND", "P2", "/company_id"));
            if (req.PartnerId is { } p && !await ExistsAsync(tx, "select 1 from core.business_partner where tenant_id = @t and partner_id = @p", tenantId, ("p", p)))
                return Reject(Error("MASTER.PARTNER_NOT_FOUND", "P2", "/partner_id"));
            Guid[] docs = (req.DocumentIds ?? []).Distinct().ToArray();
            if (docs.Length > 0 && await MissingDocumentAsync(tx, tenantId, req.CompanyId!.Value, docs, ct) is { } missing)
                return Reject(Error("DOCUMENT.NOT_FOUND", "P2", "/document_ids", ("document_id", missing)));

            Guid holdId = Guid.NewGuid();
            DateTime now = Micro(DateTime.UtcNow);
            await using (var cmd = tx.Command(
                "insert into core.legal_hold (tenant_id, hold_id, scope, company_id, partner_id, reason, authority, case_reference, placed_by, placed_at) " +
                "values (@t, @h, @s, @c, @p, @r, @a, @cr, @by, @at)"))
            {
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("h", holdId); cmd.Parameters.AddWithValue("s", req.Scope);
                cmd.Parameters.Add(new NpgsqlParameter("c", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)req.CompanyId ?? DBNull.Value });
                cmd.Parameters.Add(new NpgsqlParameter("p", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)req.PartnerId ?? DBNull.Value });
                cmd.Parameters.AddWithValue("r", req.Reason); cmd.Parameters.AddWithValue("a", req.Authority); cmd.Parameters.AddWithValue("cr", req.CaseReference);
                cmd.Parameters.AddWithValue("by", ctx.Actor);
                cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = now });
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await InsertDocumentsAsync(tx, tenantId, holdId, req.CompanyId, docs, ctx.Actor, now, ct);
            Guid logId = await CommandSupport.WriteLogAsync(tx, tenantId, req.CompanyId, ctx, LegalHolds.PlaceCommand, fingerprint, "LEGAL_HOLD", holdId, ct);
            await Event(tx, tenantId, req.CompanyId, ctx, holdId, "PLACED", req.Scope, docs.Length, now, ct);
            await tx.CommitAsync(ct);
            return CommandResult<LegalHoldResult>.Ok(new LegalHoldResult(holdId, req.Scope, "ACTIVE", docs.Length), logId);
        });
    }

    // ---------------------------------------------------------------------------------------------------------
    public Task<CommandResult<LegalHoldResult>> AddDocumentsAsync(Guid tenantId, CommandContext ctx, AddLegalHoldDocumentsRequest req, CancellationToken ct = default)
    {
        if (!ctx.Permissions.Contains(LegalHolds.Permission))
            return Task.FromResult(Reject(Error("AUTH.PERMISSION_MISSING", "P0", "", ("permission", LegalHolds.Permission))));
        var errors = Shape(ctx);
        if (req.HoldId == Guid.Empty) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/hold_id", ("reason", "required")));
        Documents(errors, req.DocumentIds, required: true);
        if (errors.Count > 0) return Task.FromResult(CommandResult<LegalHoldResult>.Rejected(errors));

        byte[] fingerprint = LegalHolds.Fingerprint(req);
        return RunAsync(async () =>
        {
            await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Config, ct: ct);
            if (await Earlier(tx, tenantId, ctx, fingerprint, ct) is { } replay) return replay;

            // the hold row is locked so that a release cannot run between the check and the insert
            var hold = await ReadHoldAsync(tx, tenantId, req.HoldId, forUpdate: true, ct);
            if (hold is null) return Reject(Error("HOLD.NOT_FOUND", "P2", "/hold_id"));
            if (hold.Status != "ACTIVE") return Reject(Error("HOLD.NOT_ACTIVE", "P3", "/hold_id", ("status", hold.Status)));
            if (hold.Scope != "DOCUMENT_SET") return Reject(Error("HOLD.NOT_A_DOCUMENT_SET", "P3", "/hold_id", ("scope", hold.Scope)));
            Guid[] docs = req.DocumentIds.Distinct().ToArray();
            if (await MissingDocumentAsync(tx, tenantId, hold.CompanyId!.Value, docs, ct) is { } missing)
                return Reject(Error("DOCUMENT.NOT_FOUND", "P2", "/document_ids", ("document_id", missing)));

            DateTime now = Micro(DateTime.UtcNow);
            await InsertDocumentsAsync(tx, tenantId, req.HoldId, hold.CompanyId, docs, ctx.Actor, now, ct);
            Guid logId = await CommandSupport.WriteLogAsync(tx, tenantId, hold.CompanyId, ctx, LegalHolds.AddDocumentsCommand, fingerprint, "LEGAL_HOLD", req.HoldId, ct);
            long count = await CountDocumentsAsync(tx, tenantId, req.HoldId, ct);
            await Event(tx, tenantId, hold.CompanyId, ctx, req.HoldId, "DOCUMENTS_ADDED", hold.Scope, docs.Length, now, ct);
            await tx.CommitAsync(ct);
            return CommandResult<LegalHoldResult>.Ok(new LegalHoldResult(req.HoldId, hold.Scope, "ACTIVE", (int)count), logId);
        });
    }

    // ---------------------------------------------------------------------------------------------------------
    public Task<CommandResult<LegalHoldResult>> ReleaseAsync(Guid tenantId, CommandContext ctx, ReleaseLegalHoldRequest req, CancellationToken ct = default)
    {
        if (!ctx.Permissions.Contains(LegalHolds.Permission))
            return Task.FromResult(Reject(Error("AUTH.PERMISSION_MISSING", "P0", "", ("permission", LegalHolds.Permission))));
        var errors = Shape(ctx);
        if (req.HoldId == Guid.Empty) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/hold_id", ("reason", "required")));
        Text(errors, "/reason", req.Reason, 500);
        if (errors.Count > 0) return Task.FromResult(CommandResult<LegalHoldResult>.Rejected(errors));

        byte[] fingerprint = LegalHolds.Fingerprint(req);
        return RunAsync(async () =>
        {
            await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Config, ct: ct);
            if (await Earlier(tx, tenantId, ctx, fingerprint, ct) is { } replay) return replay;

            var hold = await ReadHoldAsync(tx, tenantId, req.HoldId, forUpdate: true, ct);
            if (hold is null) return Reject(Error("HOLD.NOT_FOUND", "P2", "/hold_id"));
            if (hold.Status != "ACTIVE") return Reject(Error("HOLD.NOT_ACTIVE", "P3", "/hold_id", ("status", hold.Status)));

            DateTime now = Micro(DateTime.UtcNow);
            await using (var cmd = tx.Command(
                "update core.legal_hold set status = 'RELEASED', released_by = @by, released_at = @at, release_reason = @r where tenant_id = @t and hold_id = @h"))
            {
                cmd.Parameters.AddWithValue("by", ctx.Actor); cmd.Parameters.AddWithValue("r", req.Reason); cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("h", req.HoldId);
                cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = now });
                await cmd.ExecuteNonQueryAsync(ct);
            }
            Guid logId = await CommandSupport.WriteLogAsync(tx, tenantId, hold.CompanyId, ctx, LegalHolds.ReleaseCommand, fingerprint, "LEGAL_HOLD", req.HoldId, ct);
            long count = await CountDocumentsAsync(tx, tenantId, req.HoldId, ct);
            await Event(tx, tenantId, hold.CompanyId, ctx, req.HoldId, "RELEASED", hold.Scope, 0, now, ct);
            await tx.CommitAsync(ct);
            return CommandResult<LegalHoldResult>.Ok(new LegalHoldResult(req.HoldId, hold.Scope, "RELEASED", (int)count), logId);
        });
    }

    // ---------------------------------------------------------------------------------------------------------
    private sealed record Hold(string Scope, string Status, Guid? CompanyId);

    private static DateTime Micro(DateTime n) => new(n.Ticks - n.Ticks % 10, DateTimeKind.Utc);

    private static async Task<CommandResult<LegalHoldResult>?> Earlier(TenantTransaction tx, Guid tenantId, CommandContext ctx, byte[] fingerprint, CancellationToken ct)
    {
        CommandSupport.EarlierCommand? earlier = await CommandSupport.FindEarlierAsync(tx, tenantId, ctx.IdempotencyKey, ct);
        if (earlier is null) return null;
        if (!earlier.Fingerprint.AsSpan().SequenceEqual(fingerprint))
            return Reject(Error("IDEMPOTENCY.KEY_REUSED_DIFFERENT_REQUEST", "P1", "idempotency_key"));
        Hold? hold = earlier.EntityId is null ? null : await ReadHoldAsync(tx, tenantId, earlier.EntityId.Value, forUpdate: false, ct);
        if (hold is null) return CommandResult<LegalHoldResult>.Failed(Error("SYSTEM.REPLAY_RESULT_MISSING", "P1", ""));
        long count = await CountDocumentsAsync(tx, tenantId, earlier.EntityId!.Value, ct);
        return CommandResult<LegalHoldResult>.Ok(new LegalHoldResult(earlier.EntityId.Value, hold.Scope, hold.Status, (int)count), earlier.CommandLogId, replay: true);
    }

    private static async Task<Hold?> ReadHoldAsync(TenantTransaction tx, Guid tenantId, Guid holdId, bool forUpdate, CancellationToken ct)
    {
        await using var cmd = tx.Command("select scope, status, company_id from core.legal_hold where tenant_id = @t and hold_id = @h" + (forUpdate ? " for update" : ""));
        cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("h", holdId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new Hold(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetGuid(2)) : null;
    }

    private static async Task<long> CountDocumentsAsync(TenantTransaction tx, Guid tenantId, Guid holdId, CancellationToken ct)
    {
        await using var cmd = tx.Command("select count(*) from core.legal_hold_document where tenant_id = @t and hold_id = @h");
        cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("h", holdId);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
    }

    /// <summary>The first of the documents that is not a journal document of the company, or null.</summary>
    private static async Task<Guid?> MissingDocumentAsync(TenantTransaction tx, Guid tenantId, Guid companyId, Guid[] docs, CancellationToken ct)
    {
        await using var cmd = tx.Command(
            "select d from unnest(@d) as d where not exists (select 1 from core.journal_document j where j.tenant_id = @t and j.company_id = @c and j.document_id = d) limit 1");
        cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("d", docs);
        return await cmd.ExecuteScalarAsync(ct) as Guid?;
    }

    private static async Task InsertDocumentsAsync(TenantTransaction tx, Guid tenantId, Guid holdId, Guid? companyId, Guid[] docs, string actor, DateTime at, CancellationToken ct)
    {
        if (docs.Length == 0) return;
        await using var cmd = tx.Command(
            "insert into core.legal_hold_document (tenant_id, hold_id, company_id, document_id, added_by, added_at) " +
            "select @t, @h, @c, d, @by, @at from unnest(@d) as d on conflict do nothing");
        cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("h", holdId); cmd.Parameters.AddWithValue("c", companyId!.Value);
        cmd.Parameters.AddWithValue("by", actor); cmd.Parameters.AddWithValue("d", docs);
        cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = at });
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static Task Event(TenantTransaction tx, Guid tenantId, Guid? companyId, CommandContext ctx, Guid holdId, string kind, string scope, int documents, DateTime at, CancellationToken ct) =>
        CommandSupport.WriteOutboxAsync(tx, tenantId, companyId, ctx, LegalHolds.ChangedEvent, "LEGAL_HOLD", holdId.ToString("D"), kind, at, isAudit: true, null,
            JsonSerializer.Serialize(new Dictionary<string, object?> { ["kind"] = kind, ["scope"] = scope, ["document_count"] = documents }), ct);
}
