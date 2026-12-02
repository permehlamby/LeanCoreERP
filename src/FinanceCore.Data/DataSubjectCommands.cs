using System.Text.Json;
using FinanceCore.Core.Commands;
using FinanceCore.Core.Retention;
using Npgsql;
using NpgsqlTypes;
using static FinanceCore.Data.MasterSupport;

namespace FinanceCore.Data;

/// <summary>
/// data-subject-requests:create, :update-status, :decide, :complete and :withdraw (12, 5.1 to 5.3), permission dsr.manage, role cmd_config. Every command is idempotent by key, writes the
/// command log, the master change log (entity DATA_SUBJECT_REQUEST, no personal data) and an audit event (dsr.received, dsr.decided), and brings the processing restriction of the partner in line
/// with its requests (DataSubjectRequests.Restricts): a change of it is the audit event partner.restricted.
/// </summary>
public sealed class DataSubjectCommands(NpgsqlDataSource source)
{
    private static CommandResult<DataSubjectRequestResult> Reject(CommandError e) => CommandResult<DataSubjectRequestResult>.Rejected([e]);
    private static DateTime Micro(DateTime n) => new(n.Ticks - n.Ticks % 10, DateTimeKind.Utc);

    private static List<CommandError> Shape(CommandContext ctx, string? notes)
    {
        var errors = ValidateContext(ctx);
        if (notes is { Length: > 500 }) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/notes", ("reason", "at most 500 characters")));
        return errors;
    }

    private static CommandResult<DataSubjectRequestResult>? Denied(CommandContext ctx) =>
        ctx.Permissions.Contains(DataSubjectRequests.Permission) ? null : Reject(Error("AUTH.PERMISSION_MISSING", "P0", "", ("permission", DataSubjectRequests.Permission)));

    // ---------------------------------------------------------------------------------------------------------
    public Task<CommandResult<DataSubjectRequestResult>> CreateAsync(Guid tenantId, CommandContext ctx, CreateDataSubjectRequest req, CancellationToken ct = default)
    {
        if (Denied(ctx) is { } denied) return Task.FromResult(denied);
        var errors = Shape(ctx, req.Notes);
        if (req.PartnerId == Guid.Empty) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/partner_id", ("reason", "required")));
        if (!DataSubjectRequests.RequestTypes.Contains(req.RequestType)) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/request_type", ("allowed_values", DataSubjectRequests.RequestTypes)));
        if (errors.Count > 0) return Task.FromResult(CommandResult<DataSubjectRequestResult>.Rejected(errors));

        byte[] fingerprint = DataSubjectRequests.Fingerprint(req);
        return MasterSupport.RunAsync(async () =>
        {
            await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Config, ct: ct);
            if (await Earlier(tx, tenantId, ctx, fingerprint, ct) is { } replay) return replay;

            string? kind = null, status = null;
            await using (var cmd = tx.Command("select partner_kind, status from core.business_partner where tenant_id = @t and partner_id = @p"))
            {
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("p", req.PartnerId);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                if (await r.ReadAsync(ct)) { kind = r.GetString(0); status = r.GetString(1); }
            }
            if (kind is null) return Reject(Error("MASTER.PARTNER_NOT_FOUND", "P2", "/partner_id"));
            if (status == "ANONYMISED") return Reject(Error("MASTER.PARTNER_ANONYMISED", "P2", "/partner_id"));
            if (kind != "PERSON") return Reject(Error("DSR.NOT_A_PERSON", "P2", "/partner_id", ("partner_kind", kind)));

            DateTime now = Micro(DateTime.UtcNow);
            DateTime received = req.ReceivedAt is { } given ? Micro(given.ToUniversalTime()) : now;
            int days = 30;
            await using (var cmd = tx.Command("select dsr_response_days from core.tenant_setting where tenant_id = @t"))
            {
                cmd.Parameters.AddWithValue("t", tenantId);
                if (await cmd.ExecuteScalarAsync(ct) is int d) days = d;
            }
            DateOnly due = req.DueDate ?? DateOnly.FromDateTime(received).AddDays(days);

            Guid requestId = Guid.NewGuid();
            await using (var cmd = tx.Command(
                "insert into core.data_subject_request (tenant_id, request_id, partner_id, request_type, received_at, due_date, notes, created_by, updated_by) values (@t, @r, @p, @ty, @rc, @due, @n, @by, @by)"))
            {
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("r", requestId); cmd.Parameters.AddWithValue("p", req.PartnerId); cmd.Parameters.AddWithValue("ty", req.RequestType);
                cmd.Parameters.Add(new NpgsqlParameter("rc", NpgsqlDbType.TimestampTz) { Value = received });
                cmd.Parameters.Add(new NpgsqlParameter("due", NpgsqlDbType.Date) { Value = due });
                cmd.Parameters.Add(new NpgsqlParameter("n", NpgsqlDbType.Text) { Value = (object?)req.Notes ?? DBNull.Value });
                cmd.Parameters.AddWithValue("by", ctx.Actor);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            Guid logId = Guid.NewGuid();
            await CommandSupport.WriteLogAsync(tx, tenantId, null, ctx, DataSubjectRequests.CreateCommand, fingerprint, "DATA_SUBJECT_REQUEST", requestId, logId, ct);
            await LogAsync(tx, tenantId, ctx, logId, Guid.NewGuid(), "DATA_SUBJECT_REQUEST", requestId.ToString("D"), "CREATE", null, false, null, null, null);
            await Event(tx, tenantId, ctx, DataSubjectRequests.ReceivedEvent, requestId, "RECEIVED", req.RequestType, now, ct);
            string restriction = await SyncRestrictionAsync(tx, tenantId, ctx, req.PartnerId, now, ct);
            await tx.CommitAsync(ct);
            return CommandResult<DataSubjectRequestResult>.Ok(new DataSubjectRequestResult(requestId, req.PartnerId, req.RequestType, "RECEIVED", null, due, null, restriction), logId);
        });
    }

    // ---------------------------------------------------------------------------------------------------------
    public Task<CommandResult<DataSubjectRequestResult>> UpdateStatusAsync(Guid tenantId, CommandContext ctx, UpdateDataSubjectStatusRequest req, CancellationToken ct = default)
    {
        if (Denied(ctx) is { } denied) return Task.FromResult(denied);
        var errors = Shape(ctx, req.Notes);
        if (req.RequestId == Guid.Empty) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/request_id", ("reason", "required")));
        if (req.Status != "IN_PROGRESS") errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/status", ("allowed_values", new[] { "IN_PROGRESS" })));
        if (errors.Count > 0) return Task.FromResult(CommandResult<DataSubjectRequestResult>.Rejected(errors));
        return ChangeAsync(tenantId, ctx, DataSubjectRequests.Fingerprint(req), DataSubjectRequests.UpdateStatusCommand, req.RequestId, loaded =>
            loaded.Status != "RECEIVED" ? (Reject(Error("DSR.NOT_OPEN", "P3", "/request_id", ("status", loaded.Status))), null)
                : (null, new Change("IN_PROGRESS", loaded.Decision, loaded.Blocking, false, loaded.OutcomeRef, req.Notes, null, "IN_PROGRESS")), ct);
    }

    public Task<CommandResult<DataSubjectRequestResult>> DecideAsync(Guid tenantId, CommandContext ctx, DecideDataSubjectRequest req, CancellationToken ct = default)
    {
        if (Denied(ctx) is { } denied) return Task.FromResult(denied);
        var errors = Shape(ctx, req.Notes);
        if (req.RequestId == Guid.Empty) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/request_id", ("reason", "required")));
        if (!DataSubjectRequests.DecisionCodes.Contains(req.DecisionCode)) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/decision_code", ("allowed_values", DataSubjectRequests.DecisionCodes)));
        if (errors.Count > 0) return Task.FromResult(CommandResult<DataSubjectRequestResult>.Rejected(errors));
        return ChangeAsync(tenantId, ctx, DataSubjectRequests.Fingerprint(req), DataSubjectRequests.DecideCommand, req.RequestId, loaded =>
        {
            if (!DataSubjectRequests.OpenStatuses.Contains(loaded.Status)) return (Reject(Error("DSR.NOT_OPEN", "P3", "/request_id", ("status", loaded.Status))), null);
            // an erasure that is refused for its retention is blocked until the partner maximum has passed (12, 5.1)
            DateOnly? blocking = req.DecisionCode == "REFUSED_RETENTION" && loaded.Type == "ERASURE" ? loaded.PartnerRetention : null;
            return (null, new Change(DataSubjectRequests.StatusOf(req.DecisionCode), req.DecisionCode, blocking, true, loaded.OutcomeRef, req.Notes ?? loaded.Notes, DataSubjectRequests.DecidedEvent, "DECIDED"));
        }, ct);
    }

    public Task<CommandResult<DataSubjectRequestResult>> CompleteAsync(Guid tenantId, CommandContext ctx, CompleteDataSubjectRequest req, CancellationToken ct = default)
    {
        if (Denied(ctx) is { } denied) return Task.FromResult(denied);
        var errors = Shape(ctx, req.Notes);
        if (req.RequestId == Guid.Empty) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/request_id", ("reason", "required")));
        if (req.OutcomeRef is { Length: > 100 }) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/outcome_ref", ("reason", "at most 100 characters")));
        if (errors.Count > 0) return Task.FromResult(CommandResult<DataSubjectRequestResult>.Rejected(errors));
        return ChangeAsync(tenantId, ctx, DataSubjectRequests.Fingerprint(req), DataSubjectRequests.CompleteCommand, req.RequestId, loaded =>
        {
            if (!DataSubjectRequests.OpenStatuses.Contains(loaded.Status)) return (Reject(Error("DSR.NOT_OPEN", "P3", "/request_id", ("status", loaded.Status))), null);
            if (loaded.Decision != "FULFILLED") return (Reject(Error("DSR.NOT_DECIDED", "P3", "/request_id", ("reason", "only a request decided FULFILLED is completed"))), null);
            // an erasure is fulfilled by the anonymisation of the partner, which the run does (12, 5.2)
            if (loaded.Type == "ERASURE" && loaded.PartnerStatus != "ANONYMISED") return (Reject(Error("DSR.ERASURE_NOT_DONE", "P3", "/request_id", ("partner_status", loaded.PartnerStatus))), null);
            return (null, new Change("COMPLETED", loaded.Decision, loaded.Blocking, false, req.OutcomeRef ?? loaded.OutcomeRef, req.Notes ?? loaded.Notes, DataSubjectRequests.DecidedEvent, "COMPLETED"));
        }, ct);
    }

    public Task<CommandResult<DataSubjectRequestResult>> WithdrawAsync(Guid tenantId, CommandContext ctx, WithdrawDataSubjectRequest req, CancellationToken ct = default)
    {
        if (Denied(ctx) is { } denied) return Task.FromResult(denied);
        var errors = Shape(ctx, req.Notes);
        if (req.RequestId == Guid.Empty) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/request_id", ("reason", "required")));
        if (errors.Count > 0) return Task.FromResult(CommandResult<DataSubjectRequestResult>.Rejected(errors));
        return ChangeAsync(tenantId, ctx, DataSubjectRequests.Fingerprint(req), DataSubjectRequests.WithdrawCommand, req.RequestId, loaded =>
            !DataSubjectRequests.OpenStatuses.Contains(loaded.Status) ? (Reject(Error("DSR.NOT_OPEN", "P3", "/request_id", ("status", loaded.Status))), null)
                : (null, new Change("WITHDRAWN", loaded.Decision, loaded.Blocking, false, loaded.OutcomeRef, req.Notes ?? loaded.Notes, DataSubjectRequests.DecidedEvent, "WITHDRAWN")), ct);
    }

    // ---------------------------------------------------------------------------------------------------------
    private sealed record Loaded(Guid RequestId, Guid PartnerId, string Type, string Status, string? Decision, DateOnly Due, DateOnly? Blocking, string? OutcomeRef, string? Notes,
        string PartnerStatus, DateOnly? PartnerRetention);

    /// <summary>The new state of a request. `Decided` stamps who decided and when. `EventType` null writes no dsr event, `Kind` is the summary of the event.</summary>
    private sealed record Change(string Status, string? Decision, DateOnly? Blocking, bool Decided, string? OutcomeRef, string? Notes, string? EventType, string Kind);

    private Task<CommandResult<DataSubjectRequestResult>> ChangeAsync(Guid tenantId, CommandContext ctx, byte[] fingerprint, string commandName, Guid requestId,
        Func<Loaded, (CommandResult<DataSubjectRequestResult>? Error, Change? Change)> plan, CancellationToken ct) =>
        MasterSupport.RunAsync(async () =>
        {
            await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Config, ct: ct);
            if (await Earlier(tx, tenantId, ctx, fingerprint, ct) is { } replay) return replay;

            Loaded? loaded = await LoadAsync(tx, tenantId, requestId, forUpdate: true, ct);
            if (loaded is null) return Reject(Error("DSR.NOT_FOUND", "P2", "/request_id"));
            var (error, planned) = plan(loaded);
            if (error is not null) return error;
            Change change = planned!;

            DateTime now = Micro(DateTime.UtcNow);
            await using (var cmd = tx.Command(
                "update core.data_subject_request set status = @s, decision_code = @d, blocking_until = @b, decided_by = coalesce(@db, decided_by), decided_at = coalesce(@da, decided_at), outcome_ref = @o, notes = @n, " +
                "row_version = row_version + 1, updated_at = @at, updated_by = @by where tenant_id = @t and request_id = @r"))
            {
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("r", requestId); cmd.Parameters.AddWithValue("s", change.Status); cmd.Parameters.AddWithValue("by", ctx.Actor);
                cmd.Parameters.Add(new NpgsqlParameter("d", NpgsqlDbType.Text) { Value = (object?)change.Decision ?? DBNull.Value });
                cmd.Parameters.Add(new NpgsqlParameter("b", NpgsqlDbType.Date) { Value = change.Blocking is { } blocking ? blocking : DBNull.Value });
                cmd.Parameters.Add(new NpgsqlParameter("o", NpgsqlDbType.Text) { Value = (object?)change.OutcomeRef ?? DBNull.Value });
                cmd.Parameters.Add(new NpgsqlParameter("n", NpgsqlDbType.Text) { Value = (object?)change.Notes ?? DBNull.Value });
                // who decided and when is set with the decision and kept after it
                cmd.Parameters.Add(new NpgsqlParameter("db", NpgsqlDbType.Text) { Value = change.Decided ? ctx.Actor : DBNull.Value });
                cmd.Parameters.Add(new NpgsqlParameter("da", NpgsqlDbType.TimestampTz) { Value = change.Decided ? now : DBNull.Value });
                cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = now });
                await cmd.ExecuteNonQueryAsync(ct);
            }
            Guid logId = Guid.NewGuid();
            await CommandSupport.WriteLogAsync(tx, tenantId, null, ctx, commandName, fingerprint, "DATA_SUBJECT_REQUEST", requestId, logId, ct);
            Guid changeSet = Guid.NewGuid();
            if (loaded.Status != change.Status) await LogAsync(tx, tenantId, ctx, logId, changeSet, "DATA_SUBJECT_REQUEST", requestId.ToString("D"), "UPDATE", "status", false, loaded.Status, change.Status, null);
            if (loaded.Decision != change.Decision) await LogAsync(tx, tenantId, ctx, logId, changeSet, "DATA_SUBJECT_REQUEST", requestId.ToString("D"), "UPDATE", "decision_code", false, loaded.Decision, change.Decision, null);
            if (change.EventType is { } type) await Event(tx, tenantId, ctx, type, requestId, change.Kind, loaded.Type, now, ct);
            string restriction = await SyncRestrictionAsync(tx, tenantId, ctx, loaded.PartnerId, now, ct);
            await tx.CommitAsync(ct);
            return CommandResult<DataSubjectRequestResult>.Ok(
                new DataSubjectRequestResult(requestId, loaded.PartnerId, loaded.Type, change.Status, change.Decision, loaded.Due, change.Blocking, restriction), logId);
        });

    private static async Task<CommandResult<DataSubjectRequestResult>?> Earlier(TenantTransaction tx, Guid tenantId, CommandContext ctx, byte[] fingerprint, CancellationToken ct)
    {
        CommandSupport.EarlierCommand? earlier = await CommandSupport.FindEarlierAsync(tx, tenantId, ctx.IdempotencyKey, ct);
        if (earlier is null) return null;
        if (!earlier.Fingerprint.AsSpan().SequenceEqual(fingerprint))
            return Reject(Error("IDEMPOTENCY.KEY_REUSED_DIFFERENT_REQUEST", "P1", "idempotency_key"));
        Loaded? loaded = earlier.EntityId is null ? null : await LoadAsync(tx, tenantId, earlier.EntityId.Value, forUpdate: false, ct);
        if (loaded is null) return CommandResult<DataSubjectRequestResult>.Failed(Error("SYSTEM.REPLAY_RESULT_MISSING", "P1", ""));
        string restriction = await RestrictionOf(tx, tenantId, loaded.PartnerId, ct);
        return CommandResult<DataSubjectRequestResult>.Ok(
            new DataSubjectRequestResult(loaded.RequestId, loaded.PartnerId, loaded.Type, loaded.Status, loaded.Decision, loaded.Due, loaded.Blocking, restriction), earlier.CommandLogId, replay: true);
    }

    private static async Task<Loaded?> LoadAsync(TenantTransaction tx, Guid tenantId, Guid requestId, bool forUpdate, CancellationToken ct)
    {
        await using var cmd = tx.Command(
            "select r.partner_id, r.request_type, r.status, r.decision_code, r.due_date, r.blocking_until, r.outcome_ref, r.notes, p.status, p.retention_until " +
            "from core.data_subject_request r join core.business_partner p on p.tenant_id = r.tenant_id and p.partner_id = r.partner_id where r.tenant_id = @t and r.request_id = @r" +
            (forUpdate ? " for update of r" : ""));
        cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("r", requestId);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (!await rd.ReadAsync(ct)) return null;
        return new Loaded(requestId, rd.GetGuid(0), rd.GetString(1), rd.GetString(2), rd.IsDBNull(3) ? null : rd.GetString(3), rd.GetFieldValue<DateOnly>(4),
            rd.IsDBNull(5) ? null : rd.GetFieldValue<DateOnly>(5), rd.IsDBNull(6) ? null : rd.GetString(6), rd.IsDBNull(7) ? null : rd.GetString(7), rd.GetString(8),
            rd.IsDBNull(9) ? null : rd.GetFieldValue<DateOnly>(9));
    }

    private static async Task<string> RestrictionOf(TenantTransaction tx, Guid tenantId, Guid partnerId, CancellationToken ct)
    {
        await using var cmd = tx.Command("select restriction_status from core.business_partner where tenant_id = @t and partner_id = @p");
        cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("p", partnerId);
        return (string)(await cmd.ExecuteScalarAsync(ct))!;
    }

    /// <summary>Sets the restriction of the partner from all its requests (DataSubjectRequests.Restricts) and writes the audit event when it changes. An anonymised partner is left as it is.</summary>
    private static async Task<string> SyncRestrictionAsync(TenantTransaction tx, Guid tenantId, CommandContext ctx, Guid partnerId, DateTime now, CancellationToken ct)
    {
        bool restricts = false;
        await using (var cmd = tx.Command("select request_type, status from core.data_subject_request where tenant_id = @t and partner_id = @p"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("p", partnerId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) restricts |= DataSubjectRequests.Restricts(r.GetString(0), r.GetString(1));
        }
        string current = await RestrictionOf(tx, tenantId, partnerId, ct);
        string wanted = restricts ? "RESTRICTED" : "NONE";
        if (current == wanted) return current;
        await using (var cmd = tx.Command(
            "update core.business_partner set restriction_status = @s, row_version = row_version + 1, updated_at = @at, updated_by = @by where tenant_id = @t and partner_id = @p and status <> 'ANONYMISED'"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("p", partnerId); cmd.Parameters.AddWithValue("s", wanted); cmd.Parameters.AddWithValue("by", ctx.Actor);
            cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = now });
            if (await cmd.ExecuteNonQueryAsync(ct) == 0) return current;
        }
        await CommandSupport.WriteOutboxAsync(tx, tenantId, null, ctx, DataSubjectRequests.RestrictedEvent, "PARTNER", partnerId.ToString("D"), wanted == "RESTRICTED" ? "RESTRICTED" : "RELEASED", now,
            isAudit: true, null, JsonSerializer.Serialize(new Dictionary<string, object?> { ["restriction_status"] = wanted }), ct);
        return wanted;
    }

    private static Task Event(TenantTransaction tx, Guid tenantId, CommandContext ctx, string eventType, Guid requestId, string kind, string requestType, DateTime at, CancellationToken ct) =>
        CommandSupport.WriteOutboxAsync(tx, tenantId, null, ctx, eventType, "DATA_SUBJECT_REQUEST", requestId.ToString("D"), kind, at, isAudit: true, null,
            JsonSerializer.Serialize(new Dictionary<string, object?> { ["kind"] = kind, ["request_type"] = requestType }), ct);
}
