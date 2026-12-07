using System.Globalization;
using FinanceCore.Core.Commands;
using FinanceCore.Core.Masters;
using Npgsql;
using NpgsqlTypes;
using static FinanceCore.Data.MasterSupport;

namespace FinanceCore.Data;

/// <summary>
/// gl-accounts:create, :update, :deactivate and :reactivate (07, 6.1, 11.1). Permission write.config. The company is the create request's and never
/// changes. tax_account is set by the system and is not a field. What is fixed once the account has postings (account number, type, open item mode and
/// currency, IAP, 07 2.3) is rejected here with CONFIG.IMMUTABLE_AFTER_POSTING, and the database guards it too (0006). Type and open item mode also stay
/// while a role row refers to the account (CONFIG.REFERENCED, F8). Every change is a row of master_change_log and an audit event; the table has no
/// audit columns, so the log is the record of who.
/// </summary>
public sealed class GlAccountCommands(NpgsqlDataSource source)
{
    public const string Permission = MasterRules.ConfigPermission;
    private const string Table = "gl_account";
    private const string Entity = "GL_ACCOUNT";
    private static readonly string[] Columns = [.. GlAccountFields.Fields.Select(f => f.Name), "active", "row_version", "company_id"];
    private static readonly string[] BalanceSheet = ["ASSET", "LIABILITY", "EQUITY"];

    public Task<CommandResult<MasterResult>> CreateAsync(Guid tenantId, CommandContext ctx, CreateGlAccountRequest req, CancellationToken ct = default)
    {
        if (!ctx.Permissions.Contains(Permission)) return Task.FromResult(Reject(Error("AUTH.PERMISSION_MISSING", "P0", "", ("permission", Permission))));
        var errors = ValidateContext(ctx);
        if (req.CompanyId == Guid.Empty) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/company_id", ("reason", "required")));
        Require(req.Fields, "/fields", errors, "account_no", "name", "account_type");
        var patches = Validate(req.Fields, GlAccountFields.Fields, "/fields", errors);
        if (errors.Count > 0) return Task.FromResult(CommandResult<MasterResult>.Rejected(errors));
        byte[] fingerprint = MasterRules.Fingerprint(req);
        return RunAsync(async () =>
        {
            await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Config, ct: ct);
            var replayed = await ReplayOrNullAsync(tx, tenantId, ctx, fingerprint, ct);
            if (replayed is not null) return replayed;

            if (!await ExistsAsync(tx, "select 1 from core.company where tenant_id = @t and company_id = @c", tenantId, ("c", req.CompanyId)))
                return Reject(Error("CONFIG.INVALID_REFERENCE", "P2", "/company_id", ("company_id", req.CompanyId)));
            var effective = GlAccountFields.Fields.ToDictionary(f => f.Name, f => (string?)null);
            effective["open_item_mode"] = "NONE"; effective["revalue_flag"] = "false"; effective["tax_code_rule"] = "OPTIONAL";
            effective["posting_blocked"] = "false"; effective["valid_from"] = "1900-01-01";
            foreach (Patch p in patches) effective[p.Field.Name] = p.Text;
            var problems = await CheckAsync(tx, tenantId, req.CompanyId, effective, null, null, null, ct);
            if (problems.Count > 0) return CommandResult<MasterResult>.Rejected(problems);

            Guid id = Guid.NewGuid(), changeSet = Guid.NewGuid(), logId = Guid.NewGuid();
            var cols = new List<string> { "tenant_id", "company_id", "account_id" };
            var vals = new List<string> { "@t", "@c", "@id" };
            await using (var cmd = tx.Command(""))
            {
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", req.CompanyId); cmd.Parameters.AddWithValue("id", id);
                for (int i = 0; i < patches.Count; i++)
                {
                    cols.Add(patches[i].Field.Name); vals.Add($"@p{i}");
                    AddParam(cmd, $"p{i}", patches[i]);
                }
                cmd.CommandText = $"insert into core.{Table} ({string.Join(", ", cols)}) values ({string.Join(", ", vals)})";
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await LogAsync(tx, tenantId, ctx, logId, changeSet, Entity, id.ToString("D"), "CREATE", null, false, null, null, null);
            await CommandSupport.WriteLogAsync(tx, tenantId, req.CompanyId, ctx, "gl-accounts:create", fingerprint, Entity, id, logId, ct);
            var names = patches.Select(p => p.Field.Name).ToList();
            await EventAsync(tx, tenantId, ctx, "master.created", Entity, id.ToString("D"), "CREATED", names, ct);
            await tx.CommitAsync(ct);
            return CommandResult<MasterResult>.Ok(new MasterResult(id, 1, changeSet, names), logId);
        });
    }

    public Task<CommandResult<MasterResult>> UpdateAsync(Guid tenantId, CommandContext ctx, UpdateGlAccountRequest req, CancellationToken ct = default)
    {
        if (!ctx.Permissions.Contains(Permission)) return Task.FromResult(Reject(Error("AUTH.PERMISSION_MISSING", "P0", "", ("permission", Permission))));
        var errors = ValidateContext(ctx);
        if (req.AccountId == Guid.Empty) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/account_id", ("reason", "required")));
        if (req.ExpectedVersion < 1) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/expected_version", ("reason", "required")));
        var patches = Validate(req.Fields, GlAccountFields.Fields, "/fields", errors);
        if (errors.Count > 0) return Task.FromResult(CommandResult<MasterResult>.Rejected(errors));
        byte[] fingerprint = MasterRules.Fingerprint(req);
        return RunAsync(async () =>
        {
            await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Config, ct: ct);
            var replayed = await ReplayOrNullAsync(tx, tenantId, ctx, fingerprint, ct);
            if (replayed is not null) return replayed;

            var current = await ReadRowAsync(tx, Table, "account_id = @id", Columns, true, tenantId, ("id", req.AccountId));
            if (current is null) return Reject(Error("CONFIG.INVALID_REFERENCE", "P2", "/account_id", ("account_id", req.AccountId)));
            long version = long.Parse(current["row_version"]!, CultureInfo.InvariantCulture);
            if (version != req.ExpectedVersion)
                return Reject(Error("CONFIG.ROW_VERSION_MISMATCH", "P2", "/expected_version", ("current_version", version), ("expected_version", req.ExpectedVersion)));

            var changes = patches.Where(p => p.Text != current[p.Field.Name]).ToList();
            var effective = GlAccountFields.Fields.ToDictionary(f => f.Name, f => current[f.Name]);
            foreach (Patch p in changes) effective[p.Field.Name] = p.Text;
            Guid companyId = Guid.Parse(current["company_id"]!);
            var problems = await CheckAsync(tx, tenantId, companyId, effective, current, req.AccountId, changes, ct);
            if (problems.Count > 0) return CommandResult<MasterResult>.Rejected(problems);
            if (changes.Count == 0) return Reject(Error("SCHEMA.NO_EFFECTIVE_CHANGE", "P6", "/fields"));

            Guid changeSet = Guid.NewGuid(), logId = Guid.NewGuid();
            await using (var cmd = tx.Command(""))
            {
                var sets = new List<string>();
                for (int i = 0; i < changes.Count; i++)
                {
                    sets.Add($"{changes[i].Field.Name} = @p{i}");
                    AddParam(cmd, $"p{i}", changes[i]);
                }
                cmd.CommandText = $"update core.{Table} set {string.Join(", ", sets)}, row_version = row_version + 1 where tenant_id = @t and account_id = @id";
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("id", req.AccountId);
                if (await cmd.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("core.gl_account: the update changed no row");
            }
            foreach (Patch p in changes)
                await LogAsync(tx, tenantId, ctx, logId, changeSet, Entity, req.AccountId.ToString("D"), "UPDATE", p.Field.Name, false, current[p.Field.Name], p.Text, null);
            await CommandSupport.WriteLogAsync(tx, tenantId, companyId, ctx, "gl-accounts:update", fingerprint, Entity, req.AccountId, logId, ct);
            var names = changes.Select(p => p.Field.Name).ToList();
            await EventAsync(tx, tenantId, ctx, "master.changed", Entity, req.AccountId.ToString("D"), "CHANGED", names, ct);
            await tx.CommitAsync(ct);
            return CommandResult<MasterResult>.Ok(new MasterResult(req.AccountId, version + 1, changeSet, names), logId);
        });
    }

    public Task<CommandResult<MasterResult>> DeactivateAsync(Guid tenantId, CommandContext ctx, MasterStatusRequest req, CancellationToken ct = default) =>
        StatusAsync(tenantId, ctx, req, "gl-accounts:deactivate", true, ct);

    public Task<CommandResult<MasterResult>> ReactivateAsync(Guid tenantId, CommandContext ctx, MasterStatusRequest req, CancellationToken ct = default) =>
        StatusAsync(tenantId, ctx, req, "gl-accounts:reactivate", false, ct);

    private Task<CommandResult<MasterResult>> StatusAsync(Guid tenantId, CommandContext ctx, MasterStatusRequest req, string command, bool deactivate, CancellationToken ct)
    {
        if (!ctx.Permissions.Contains(Permission)) return Task.FromResult(Reject(Error("AUTH.PERMISSION_MISSING", "P0", "", ("permission", Permission))));
        var errors = ValidateContext(ctx);
        if (req.Id == Guid.Empty) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/account_id", ("reason", "required")));
        if (req.ExpectedVersion < 1) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/expected_version", ("reason", "required")));
        if (string.IsNullOrWhiteSpace(req.ReasonCode)) errors.Add(Error("SCHEMA.REQUIRED_FIELD_MISSING", "P1", "/reason_code"));
        else if (req.ReasonCode.Length > 50) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/reason_code", ("reason", "at most 50 characters")));
        if (errors.Count > 0) return Task.FromResult(CommandResult<MasterResult>.Rejected(errors));
        byte[] fingerprint = MasterRules.Fingerprint(command, req);
        return RunAsync(async () =>
        {
            await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Config, ct: ct);
            var replayed = await ReplayOrNullAsync(tx, tenantId, ctx, fingerprint, ct);
            if (replayed is not null) return replayed;
            var row = await ReadRowAsync(tx, Table, "account_id = @id", ["active", "row_version", "company_id"], true, tenantId, ("id", req.Id));
            if (row is null) return Reject(Error("CONFIG.INVALID_REFERENCE", "P2", "/account_id", ("account_id", req.Id)));
            long version = long.Parse(row["row_version"]!, CultureInfo.InvariantCulture);
            if (version != req.ExpectedVersion)
                return Reject(Error("CONFIG.ROW_VERSION_MISMATCH", "P2", "/expected_version", ("current_version", version), ("expected_version", req.ExpectedVersion)));
            if ((row["active"] == "true") != deactivate) return Reject(Error("SCHEMA.NO_EFFECTIVE_CHANGE", "P6", "/account_id", ("active", row["active"])));

            await using (var cmd = tx.Command($"update core.{Table} set active = @a, row_version = row_version + 1 where tenant_id = @t and account_id = @id"))
            {
                cmd.Parameters.AddWithValue("a", !deactivate);
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("id", req.Id);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            Guid changeSet = Guid.NewGuid(), logId = Guid.NewGuid();
            await LogAsync(tx, tenantId, ctx, logId, changeSet, Entity, req.Id.ToString("D"), deactivate ? "DEACTIVATE" : "REACTIVATE", null, false, null, null, req.ReasonCode);
            await CommandSupport.WriteLogAsync(tx, tenantId, Guid.Parse(row["company_id"]!), ctx, command, fingerprint, Entity, req.Id, logId, ct);
            await EventAsync(tx, tenantId, ctx, deactivate ? "master.deactivated" : "master.reactivated", Entity, req.Id.ToString("D"),
                deactivate ? "DEACTIVATED" : "REACTIVATED", ["active"], ct);
            await tx.CommitAsync(ct);
            return CommandResult<MasterResult>.Ok(new MasterResult(req.Id, version + 1, changeSet, ["active"]), logId);
        });
    }

    /// <summary>The checks of a create or an update, on the values as they will be (the current ones with the changes).</summary>
    private static async Task<List<CommandError>> CheckAsync(
        TenantTransaction tx, Guid tenantId, Guid companyId, Dictionary<string, string?> effective, Dictionary<string, string?>? current, Guid? id, List<Patch>? changes, CancellationToken ct)
    {
        var errors = new List<CommandError>();
        bool Changed(string name) => current is null || changes!.Any(p => p.Field.Name == name);
        string? Get(string name) => effective.GetValueOrDefault(name);
        object IdParam() => (object?)id ?? DBNull.Value;

        if (Changed("account_no") && await ExistsAsync(tx,
                "select 1 from core.gl_account where tenant_id = @t and company_id = @c and account_no = @n and account_id is distinct from @id::uuid", tenantId,
                ("c", companyId), ("n", Get("account_no")!), ("id", IdParam())))
            errors.Add(Error("CONFIG.DUPLICATE_CODE", "P2", "/fields/account_no", ("code", Get("account_no"))));

        if (Get("default_tax_class_id") is { } cls && Changed("default_tax_class_id")
            && !await ExistsAsync(tx, "select 1 from core.tax_class where tenant_id = @t and tax_class_id = @x", tenantId, ("x", Guid.Parse(cls))))
            errors.Add(Error("CONFIG.INVALID_REFERENCE", "P2", "/fields/default_tax_class_id", ("tax_class_id", cls)));

        if (Get("valid_to") is { } to && DateOnly.Parse(to, CultureInfo.InvariantCulture) < DateOnly.Parse(Get("valid_from")!, CultureInfo.InvariantCulture))
            errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/fields/valid_to", ("reason", "not before valid_from")));

        if (Get("revalue_flag") == "true" && !BalanceSheet.Contains(Get("account_type")))
            errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/fields/revalue_flag", ("reason", "balance sheet accounts only")));

        if (current is not null && id is { } accountId)
        {
            bool fixedOnPosting = Changed("account_no") || Changed("account_type") || Changed("open_item_mode") || Changed("currency_code");
            if (fixedOnPosting && await ExistsAsync(tx, "select 1 from core.journal_line where tenant_id = @t and company_id = @c and account_id = @a limit 1", tenantId, ("c", companyId), ("a", accountId)))
                errors.Add(Error("CONFIG.IMMUTABLE_AFTER_POSTING", "P2", "/fields", ("reason", "the account has postings")));
            if ((Changed("account_type") || Changed("open_item_mode"))
                && await ExistsAsync(tx, "select 1 from core.account_role_assignment where tenant_id = @t and company_id = @c and account_id = @a limit 1", tenantId, ("c", companyId), ("a", accountId)))
                errors.Add(Error("CONFIG.REFERENCED", "P2", "/fields", ("reason", "a role refers to the account")));
            if (Changed("revalue_flag") && Get("revalue_flag") == "true"
                && await ExistsAsync(tx, "select 1 from core.account_role_assignment where tenant_id = @t and company_id = @c and account_id = @a and role_code = 'RETAINED_EARNINGS'", tenantId, ("c", companyId), ("a", accountId)))
                errors.Add(Error("CONFIG.REVALUE_FLAG_ON_RETAINED_EARNINGS", "P2", "/fields/revalue_flag"));
        }
        return errors;
    }

    private static async Task<CommandResult<MasterResult>?> ReplayOrNullAsync(TenantTransaction tx, Guid tenantId, CommandContext ctx, byte[] fingerprint, CancellationToken ct)
    {
        CommandSupport.EarlierCommand? earlier = await CommandSupport.FindEarlierAsync(tx, tenantId, ctx.IdempotencyKey, ct);
        if (earlier is null) return null;
        if (!earlier.Fingerprint.AsSpan().SequenceEqual(fingerprint))
            return Reject(Error("IDEMPOTENCY.KEY_REUSED_DIFFERENT_REQUEST", "P1", "idempotency_key"));
        MasterResult? replay = earlier.EntityId is null ? null : await ReplayAsync(tx, tenantId, earlier.CommandLogId, Table, "account_id", earlier.EntityId.Value);
        return replay is null ? CommandResult<MasterResult>.Failed(Error("SYSTEM.REPLAY_RESULT_MISSING", "P1", "")) : CommandResult<MasterResult>.Ok(replay, earlier.CommandLogId, replay: true);
    }

    private static CommandResult<MasterResult> Reject(CommandError error) => CommandResult<MasterResult>.Rejected([error]);
}
