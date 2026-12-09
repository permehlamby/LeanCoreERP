using System.Globalization;
using FinanceCore.Core.Commands;
using FinanceCore.Core.Masters;
using Npgsql;
using static FinanceCore.Data.MasterSupport;

namespace FinanceCore.Data;

/// <summary>
/// company-groups:create, :update, :deactivate, :reactivate and companies:update (07, 5.3, 5.4, 11.1). Permission write.config. A company is created by the
/// platform CLI (F-IMPL-30) and its country, currencies and calendar never change by a command, so companies:update only takes the descriptive data.
/// The group currency is fixed once the group has members, and the inventory cost scope once a member company has stock documents (IAP, 07 2.3).
/// The tables have no audit columns, so master_change_log is the record of who.
/// </summary>
public sealed class OrganisationCommands(NpgsqlDataSource source)
{
    public const string Permission = MasterRules.ConfigPermission;
    private const string Group = "company_group";
    private const string GroupEntity = "COMPANY_GROUP";
    private const string CompanyEntity = "COMPANY";
    private static readonly string[] GroupColumns = [.. OrganisationFields.Group.Select(f => f.Name), "active", "row_version"];
    private static readonly string[] CompanyColumns = [.. OrganisationFields.CompanyData.Select(f => f.Name), "row_version"];

    public Task<CommandResult<MasterResult>> CreateGroupAsync(Guid tenantId, CommandContext ctx, CreateCompanyGroupRequest req, CancellationToken ct = default)
    {
        if (!ctx.Permissions.Contains(Permission)) return Task.FromResult(Reject(Error("AUTH.PERMISSION_MISSING", "P0", "", ("permission", Permission))));
        var errors = ValidateContext(ctx);
        Require(req.Fields, "/fields", errors, "group_code", "name", "group_currency");
        var patches = Validate(req.Fields, OrganisationFields.Group, "/fields", errors);
        if (errors.Count > 0) return Task.FromResult(CommandResult<MasterResult>.Rejected(errors));
        byte[] fingerprint = MasterRulesOrganisation.Fingerprint(req);
        return RunAsync(async () =>
        {
            await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Config, ct: ct);
            var replayed = await ReplayOrNullAsync(tx, tenantId, ctx, fingerprint, Group, "group_id", ct);
            if (replayed is not null) return replayed;
            string code = patches.First(p => p.Field.Name == "group_code").Text!;
            if (await ExistsAsync(tx, "select 1 from core.company_group where tenant_id = @t and group_code = @c", tenantId, ("c", code)))
                return Reject(Error("CONFIG.DUPLICATE_CODE", "P2", "/fields/group_code", ("code", code)));

            Guid id = Guid.NewGuid(), changeSet = Guid.NewGuid(), logId = Guid.NewGuid();
            await using (var cmd = tx.Command(""))
            {
                var cols = new List<string> { "tenant_id", "group_id" };
                var vals = new List<string> { "@t", "@id" };
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("id", id);
                for (int i = 0; i < patches.Count; i++)
                {
                    cols.Add(patches[i].Field.Name); vals.Add($"@p{i}");
                    AddParam(cmd, $"p{i}", patches[i]);
                }
                cmd.CommandText = $"insert into core.{Group} ({string.Join(", ", cols)}) values ({string.Join(", ", vals)})";
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await LogAsync(tx, tenantId, ctx, logId, changeSet, GroupEntity, id.ToString("D"), "CREATE", null, false, null, null, null);
            await CommandSupport.WriteLogAsync(tx, tenantId, null, ctx, "company-groups:create", fingerprint, GroupEntity, id, logId, ct);
            var names = patches.Select(p => p.Field.Name).ToList();
            await EventAsync(tx, tenantId, ctx, "master.created", GroupEntity, id.ToString("D"), "CREATED", names, ct);
            await tx.CommitAsync(ct);
            return CommandResult<MasterResult>.Ok(new MasterResult(id, 1, changeSet, names), logId);
        });
    }

    public Task<CommandResult<MasterResult>> UpdateGroupAsync(Guid tenantId, CommandContext ctx, UpdateCompanyGroupRequest req, CancellationToken ct = default) =>
        UpdateAsync(tenantId, ctx, req.GroupId, req.ExpectedVersion, req.Fields, MasterRulesOrganisation.Fingerprint(req), "company-groups:update",
            Group, "group_id", "/group_id", GroupEntity, OrganisationFields.Group, GroupColumns, GroupChecksAsync, ct);

    public Task<CommandResult<MasterResult>> UpdateCompanyAsync(Guid tenantId, CommandContext ctx, UpdateCompanyRequest req, CancellationToken ct = default) =>
        UpdateAsync(tenantId, ctx, req.CompanyId, req.ExpectedVersion, req.Fields, MasterRulesOrganisation.Fingerprint(req), "companies:update",
            "company", "company_id", "/company_id", CompanyEntity, OrganisationFields.CompanyData, CompanyColumns, NoChecksAsync, ct);

    private delegate Task<List<CommandError>> Checks(TenantTransaction tx, Guid tenantId, Guid id, List<Patch> changes, CancellationToken ct);

    private static Task<List<CommandError>> NoChecksAsync(TenantTransaction tx, Guid tenantId, Guid id, List<Patch> changes, CancellationToken ct) =>
        Task.FromResult(new List<CommandError>());

    /// <summary>IAP: the currency of a group with members and the cost scope of a group with stock documents do not change.</summary>
    private static async Task<List<CommandError>> GroupChecksAsync(TenantTransaction tx, Guid tenantId, Guid id, List<Patch> changes, CancellationToken ct)
    {
        var errors = new List<CommandError>();
        if (changes.Any(p => p.Field.Name == "group_code")
            && await ExistsAsync(tx, "select 1 from core.company_group where tenant_id = @t and group_code = @c and group_id <> @id", tenantId,
                ("c", changes.First(p => p.Field.Name == "group_code").Text!), ("id", id)))
            errors.Add(Error("CONFIG.DUPLICATE_CODE", "P2", "/fields/group_code"));
        if (changes.Any(p => p.Field.Name == "group_currency")
            && await ExistsAsync(tx, "select 1 from core.group_membership where tenant_id = @t and group_id = @id limit 1", tenantId, ("id", id)))
            errors.Add(Error("CONFIG.IMMUTABLE_AFTER_POSTING", "P2", "/fields/group_currency", ("reason", "the group has members")));
        if (changes.Any(p => p.Field.Name == "inventory_cost_scope")
            && await ExistsAsync(tx,
                "select 1 from core.group_membership m join core.stock_document d on d.tenant_id = m.tenant_id and d.company_id = m.company_id " +
                "where m.tenant_id = @t and m.group_id = @id limit 1", tenantId, ("id", id)))
            errors.Add(Error("CONFIG.IMMUTABLE_AFTER_POSTING", "P2", "/fields/inventory_cost_scope", ("reason", "a member company has stock documents")));
        return errors;
    }

    private Task<CommandResult<MasterResult>> UpdateAsync(
        Guid tenantId, CommandContext ctx, Guid id, long expectedVersion, IReadOnlyDictionary<string, object?> fields, byte[] fingerprint, string command,
        string table, string idColumn, string pointer, string entity, IReadOnlyList<MasterField> spec, string[] columns, Checks checks, CancellationToken ct)
    {
        if (!ctx.Permissions.Contains(Permission)) return Task.FromResult(Reject(Error("AUTH.PERMISSION_MISSING", "P0", "", ("permission", Permission))));
        var errors = ValidateContext(ctx);
        if (id == Guid.Empty) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", pointer, ("reason", "required")));
        if (expectedVersion < 1) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/expected_version", ("reason", "required")));
        var patches = Validate(fields, spec, "/fields", errors);
        if (errors.Count > 0) return Task.FromResult(CommandResult<MasterResult>.Rejected(errors));
        return RunAsync(async () =>
        {
            await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Config, ct: ct);
            var replayed = await ReplayOrNullAsync(tx, tenantId, ctx, fingerprint, table, idColumn, ct);
            if (replayed is not null) return replayed;

            var current = await ReadRowAsync(tx, table, $"{idColumn} = @id", columns, true, tenantId, ("id", id));
            if (current is null) return Reject(Error("CONFIG.INVALID_REFERENCE", "P2", pointer, (idColumn, id)));
            long version = long.Parse(current["row_version"]!, CultureInfo.InvariantCulture);
            if (version != expectedVersion)
                return Reject(Error("CONFIG.ROW_VERSION_MISMATCH", "P2", "/expected_version", ("current_version", version), ("expected_version", expectedVersion)));
            var changes = patches.Where(p => p.Text != current[p.Field.Name]).ToList();
            var problems = await checks(tx, tenantId, id, changes, ct);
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
                cmd.CommandText = $"update core.{table} set {string.Join(", ", sets)}, row_version = row_version + 1 where tenant_id = @t and {idColumn} = @id";
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("id", id);
                if (await cmd.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException($"core.{table}: the update changed no row");
            }
            foreach (Patch p in changes)
                await LogAsync(tx, tenantId, ctx, logId, changeSet, entity, id.ToString("D"), "UPDATE", p.Field.Name, false, current[p.Field.Name], p.Text, null);
            await CommandSupport.WriteLogAsync(tx, tenantId, table == "company" ? id : null, ctx, command, fingerprint, entity, id, logId, ct);
            var names = changes.Select(p => p.Field.Name).ToList();
            await EventAsync(tx, tenantId, ctx, "master.changed", entity, id.ToString("D"), "CHANGED", names, ct);
            await tx.CommitAsync(ct);
            return CommandResult<MasterResult>.Ok(new MasterResult(id, version + 1, changeSet, names), logId);
        });
    }


    private static readonly System.Text.RegularExpressions.Regex CodePattern = new("^[A-Za-z0-9_-]{1,50}$");

    /// <summary>
    /// companies:create: the company in DRAFT with its ledger L1, the calendar of the first month (CAL-M{n}, made when missing), the first group membership
    /// when a group is given, and the first company setting row, like the platform CLI does (F-IMPL-30). Activation is not part of it: the company is
    /// activated when its package is applied and its rates exist.
    /// </summary>
    public Task<CommandResult<MasterResult>> CreateCompanyAsync(Guid tenantId, CommandContext ctx, CreateCompanyRequest req, CancellationToken ct = default)
    {
        if (!ctx.Permissions.Contains(Permission)) return Task.FromResult(Reject(Error("AUTH.PERMISSION_MISSING", "P0", "", ("permission", Permission))));
        var errors = ValidateContext(ctx);
        Require(req.Fields, "/fields", errors, "company_code", "legal_name", "country_code", "local_currency");
        var patches = Validate(req.Fields, [.. OrganisationFields.CompanyCreateOnly, .. OrganisationFields.CompanyData], "/fields", errors);
        int firstMonth = req.FirstMonth ?? 1;
        if (firstMonth is < 1 or > 12) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/first_month", ("reason", "1 to 12")));
        if (req.Fields.TryGetValue("company_code", out var cc) && cc is string code0 && !CodePattern.IsMatch(code0))
            errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/fields/company_code", ("reason", "letters, digits, _ and - only")));
        if (errors.Count > 0) return Task.FromResult(CommandResult<MasterResult>.Rejected(errors));
        byte[] fingerprint = MasterRulesOrganisation.Fingerprint(req);
        return RunAsync(async () =>
        {
            await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Config, ct: ct);
            var replayed = await ReplayOrNullAsync(tx, tenantId, ctx, fingerprint, "company", "company_id", ct);
            if (replayed is not null) return replayed;
            string Get(string name) => patches.FirstOrDefault(p => p.Field.Name == name)?.Text ?? "";
            if (await ExistsAsync(tx, "select 1 from core.company where tenant_id = @t and company_code = @c", tenantId, ("c", Get("company_code"))))
                return Reject(Error("CONFIG.DUPLICATE_CODE", "P2", "/fields/company_code", ("code", Get("company_code"))));
            if (!await ExistsAsync(tx, "select 1 from platform.ref_country where country_code = @c", tenantId, ("c", Get("country_code"))))
                return Reject(Error("CONFIG.INVALID_REFERENCE", "P2", "/fields/country_code", ("country_code", Get("country_code"))));
            foreach (string field in new[] { "local_currency", "reporting_currency" })
                if (Get(field) is { Length: > 0 } cur && !await ExistsAsync(tx, "select 1 from core.tenant_currency where tenant_id = @t and currency_code = @c and active", tenantId, ("c", cur)))
                    return Reject(Error("CONFIG.INVALID_REFERENCE", "P2", "/fields/" + field, ("currency", cur), ("reason", "not enabled for the tenant")));
            if (req.GroupId is { } g && !await ExistsAsync(tx, "select 1 from core.company_group where tenant_id = @t and group_id = @g and active", tenantId, ("g", g)))
                return Reject(Error("CONFIG.INVALID_REFERENCE", "P2", "/group_id", ("group_id", g), ("reason", "no active group")));

            DateOnly from = req.ValidFrom ?? DateOnly.FromDateTime(DateTime.UtcNow);
            string calendarCode = "CAL-M" + firstMonth;
            Guid calendarId;
            await using (var find = tx.Command("select calendar_id from core.fiscal_calendar where tenant_id = @t and calendar_code = @c"))
            {
                find.Parameters.AddWithValue("t", tenantId); find.Parameters.AddWithValue("c", calendarCode);
                object? found = await find.ExecuteScalarAsync(ct);
                calendarId = found is Guid existing ? existing : Guid.NewGuid();
                if (found is null)
                {
                    await using var ins = tx.Command("insert into core.fiscal_calendar (tenant_id, calendar_id, calendar_code, first_month, special_period_count, year_label_rule) values (@t, @id, @c, @fm, 0, 'START')");
                    ins.Parameters.AddWithValue("t", tenantId); ins.Parameters.AddWithValue("id", calendarId); ins.Parameters.AddWithValue("c", calendarCode); ins.Parameters.AddWithValue("fm", (short)firstMonth);
                    await ins.ExecuteNonQueryAsync(ct);
                }
            }

            Guid id = Guid.NewGuid(), changeSet = Guid.NewGuid(), logId = Guid.NewGuid();
            await using (var cmd = tx.Command(""))
            {
                var cols = new List<string> { "tenant_id", "company_id", "fiscal_calendar_id", "status" };
                var vals = new List<string> { "@t", "@id", "@cal", "'DRAFT'" };
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("id", id); cmd.Parameters.AddWithValue("cal", calendarId);
                for (int i = 0; i < patches.Count; i++)
                {
                    cols.Add(patches[i].Field.Name); vals.Add($"@p{i}");
                    AddParam(cmd, $"p{i}", patches[i]);
                }
                cmd.CommandText = $"insert into core.company ({string.Join(", ", cols)}) values ({string.Join(", ", vals)})";
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await using (var ledger = tx.Command("insert into core.ledger (tenant_id, company_id, ledger_id, ledger_code) values (@t, @c, @l, 'L1')"))
            {
                ledger.Parameters.AddWithValue("t", tenantId); ledger.Parameters.AddWithValue("c", id); ledger.Parameters.AddWithValue("l", Guid.NewGuid());
                await ledger.ExecuteNonQueryAsync(ct);
            }
            if (req.GroupId is { } groupId)
            {
                await using var m = tx.Command("insert into core.group_membership (tenant_id, company_id, valid_from, group_id) values (@t, @c, @f, @g)");
                m.Parameters.AddWithValue("t", tenantId); m.Parameters.AddWithValue("c", id); m.Parameters.AddWithValue("f", from); m.Parameters.AddWithValue("g", groupId);
                await m.ExecuteNonQueryAsync(ct);
            }
            await using (var setting = tx.Command("insert into core.company_setting_version (tenant_id, company_id, effective_from) values (@t, @c, @f)"))
            {
                setting.Parameters.AddWithValue("t", tenantId); setting.Parameters.AddWithValue("c", id);
                setting.Parameters.AddWithValue("f", new DateTime(from.Year, from.Month, from.Day, 0, 0, 0, DateTimeKind.Utc));
                await setting.ExecuteNonQueryAsync(ct);
            }
            await LogAsync(tx, tenantId, ctx, logId, changeSet, CompanyEntity, id.ToString("D"), "CREATE", null, false, null, null, null);
            await CommandSupport.WriteLogAsync(tx, tenantId, id, ctx, "companies:create", fingerprint, CompanyEntity, id, logId, ct);
            var names = patches.Select(p => p.Field.Name).ToList();
            await EventAsync(tx, tenantId, ctx, "master.created", CompanyEntity, id.ToString("D"), "CREATED", names, ct);
            await tx.CommitAsync(ct);
            return CommandResult<MasterResult>.Ok(new MasterResult(id, 1, changeSet, names), logId);
        });
    }

    /// <summary>
    /// group-memberships:assign: the company belongs to the group from the date. The membership in force on that date ends there (valid_to) and a new one
    /// starts; a company belongs to one group at a time (ADR-014). Moving back in time before the current membership started is refused.
    /// </summary>
    public Task<CommandResult<MasterResult>> AssignGroupAsync(Guid tenantId, CommandContext ctx, AssignCompanyGroupRequest req, CancellationToken ct = default)
    {
        if (!ctx.Permissions.Contains(Permission)) return Task.FromResult(Reject(Error("AUTH.PERMISSION_MISSING", "P0", "", ("permission", Permission))));
        var errors = ValidateContext(ctx);
        if (req.CompanyId == Guid.Empty) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/company_id", ("reason", "required")));
        if (req.GroupId == Guid.Empty) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/group_id", ("reason", "required")));
        if (errors.Count > 0) return Task.FromResult(CommandResult<MasterResult>.Rejected(errors));
        byte[] fingerprint = MasterRulesOrganisation.Fingerprint(req);
        return RunAsync(async () =>
        {
            await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Config, ct: ct);
            var replayed = await ReplayOrNullAsync(tx, tenantId, ctx, fingerprint, "company", "company_id", ct);
            if (replayed is not null) return replayed;
            var company = await ReadRowAsync(tx, "company", "company_id = @id", ["row_version"], true, tenantId, ("id", req.CompanyId));
            if (company is null) return Reject(Error("CONFIG.INVALID_REFERENCE", "P2", "/company_id", ("company_id", req.CompanyId)));
            if (!await ExistsAsync(tx, "select 1 from core.company_group where tenant_id = @t and group_id = @g and active", tenantId, ("g", req.GroupId)))
                return Reject(Error("CONFIG.INVALID_REFERENCE", "P2", "/group_id", ("group_id", req.GroupId), ("reason", "no active group")));

            Guid? currentGroup = null; DateOnly? currentFrom = null; bool later = false;
            await using (var q = tx.Command("select group_id, valid_from, valid_to from core.group_membership where tenant_id = @t and company_id = @c order by valid_from"))
            {
                q.Parameters.AddWithValue("t", tenantId); q.Parameters.AddWithValue("c", req.CompanyId);
                await using var r = await q.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    DateOnly from = DateOnly.FromDateTime(r.GetDateTime(1));
                    DateOnly? to = r.IsDBNull(2) ? null : DateOnly.FromDateTime(r.GetDateTime(2));
                    if (from > req.ValidFrom) later = true;
                    else if (to is null || to > req.ValidFrom) { currentGroup = r.GetGuid(0); currentFrom = from; }
                }
            }
            if (later) return Reject(Error("SCHEMA.INVALID_VALUE", "P1", "/valid_from", ("reason", "a membership starts after this date")));
            if (currentGroup == req.GroupId) return Reject(Error("SCHEMA.NO_EFFECTIVE_CHANGE", "P6", "/group_id"));
            if (currentFrom is { } started && started >= req.ValidFrom)
                return Reject(Error("SCHEMA.INVALID_VALUE", "P1", "/valid_from", ("reason", "after the start of the current membership")));

            if (currentFrom is not null)
            {
                await using var end = tx.Command("update core.group_membership set valid_to = @d where tenant_id = @t and company_id = @c and valid_from = @f");
                end.Parameters.AddWithValue("d", req.ValidFrom); end.Parameters.AddWithValue("t", tenantId); end.Parameters.AddWithValue("c", req.CompanyId);
                end.Parameters.AddWithValue("f", currentFrom.Value);
                await end.ExecuteNonQueryAsync(ct);
            }
            await using (var ins = tx.Command("insert into core.group_membership (tenant_id, company_id, valid_from, group_id) values (@t, @c, @f, @g)"))
            {
                ins.Parameters.AddWithValue("t", tenantId); ins.Parameters.AddWithValue("c", req.CompanyId); ins.Parameters.AddWithValue("f", req.ValidFrom); ins.Parameters.AddWithValue("g", req.GroupId);
                await ins.ExecuteNonQueryAsync(ct);
            }
            Guid changeSet = Guid.NewGuid(), logId = Guid.NewGuid();
            await LogAsync(tx, tenantId, ctx, logId, changeSet, CompanyEntity, req.CompanyId.ToString("D"), "UPDATE", "group_id", false,
                currentGroup?.ToString("D"), req.GroupId.ToString("D"), null);
            await CommandSupport.WriteLogAsync(tx, tenantId, req.CompanyId, ctx, "group-memberships:assign", fingerprint, CompanyEntity, req.CompanyId, logId, ct);
            await EventAsync(tx, tenantId, ctx, "master.changed", CompanyEntity, req.CompanyId.ToString("D"), "CHANGED", ["group_id"], ct);
            await tx.CommitAsync(ct);
            return CommandResult<MasterResult>.Ok(new MasterResult(req.CompanyId, long.Parse(company["row_version"]!, CultureInfo.InvariantCulture), changeSet, ["group_id"]), logId);
        });
    }

    public Task<CommandResult<MasterResult>> DeactivateGroupAsync(Guid tenantId, CommandContext ctx, MasterStatusRequest req, CancellationToken ct = default) =>
        StatusAsync(tenantId, ctx, req, "company-groups:deactivate", true, ct);

    public Task<CommandResult<MasterResult>> ReactivateGroupAsync(Guid tenantId, CommandContext ctx, MasterStatusRequest req, CancellationToken ct = default) =>
        StatusAsync(tenantId, ctx, req, "company-groups:reactivate", false, ct);

    private Task<CommandResult<MasterResult>> StatusAsync(Guid tenantId, CommandContext ctx, MasterStatusRequest req, string command, bool deactivate, CancellationToken ct)
    {
        if (!ctx.Permissions.Contains(Permission)) return Task.FromResult(Reject(Error("AUTH.PERMISSION_MISSING", "P0", "", ("permission", Permission))));
        var errors = ValidateContext(ctx);
        if (req.Id == Guid.Empty) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/group_id", ("reason", "required")));
        if (req.ExpectedVersion < 1) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/expected_version", ("reason", "required")));
        if (string.IsNullOrWhiteSpace(req.ReasonCode)) errors.Add(Error("SCHEMA.REQUIRED_FIELD_MISSING", "P1", "/reason_code"));
        else if (req.ReasonCode.Length > 50) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/reason_code", ("reason", "at most 50 characters")));
        if (errors.Count > 0) return Task.FromResult(CommandResult<MasterResult>.Rejected(errors));
        byte[] fingerprint = MasterRules.Fingerprint(command, req);
        return RunAsync(async () =>
        {
            await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Config, ct: ct);
            var replayed = await ReplayOrNullAsync(tx, tenantId, ctx, fingerprint, Group, "group_id", ct);
            if (replayed is not null) return replayed;
            var row = await ReadRowAsync(tx, Group, "group_id = @id", ["active", "row_version"], true, tenantId, ("id", req.Id));
            if (row is null) return Reject(Error("CONFIG.INVALID_REFERENCE", "P2", "/group_id", ("group_id", req.Id)));
            long version = long.Parse(row["row_version"]!, CultureInfo.InvariantCulture);
            if (version != req.ExpectedVersion)
                return Reject(Error("CONFIG.ROW_VERSION_MISMATCH", "P2", "/expected_version", ("current_version", version), ("expected_version", req.ExpectedVersion)));
            if ((row["active"] == "true") != deactivate) return Reject(Error("SCHEMA.NO_EFFECTIVE_CHANGE", "P6", "/group_id", ("active", row["active"])));
            if (deactivate && await ExistsAsync(tx,
                    "select 1 from core.group_membership where tenant_id = @t and group_id = @id and (valid_to is null or valid_to > current_date) limit 1", tenantId, ("id", req.Id)))
                return Reject(Error("CONFIG.REFERENCED", "P2", "/group_id", ("reason", "the group has current members")));

            await using (var cmd = tx.Command($"update core.{Group} set active = @a, row_version = row_version + 1 where tenant_id = @t and group_id = @id"))
            {
                cmd.Parameters.AddWithValue("a", !deactivate);
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("id", req.Id);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            Guid changeSet = Guid.NewGuid(), logId = Guid.NewGuid();
            await LogAsync(tx, tenantId, ctx, logId, changeSet, GroupEntity, req.Id.ToString("D"), deactivate ? "DEACTIVATE" : "REACTIVATE", null, false, null, null, req.ReasonCode);
            await CommandSupport.WriteLogAsync(tx, tenantId, null, ctx, command, fingerprint, GroupEntity, req.Id, logId, ct);
            await EventAsync(tx, tenantId, ctx, deactivate ? "master.deactivated" : "master.reactivated", GroupEntity, req.Id.ToString("D"),
                deactivate ? "DEACTIVATED" : "REACTIVATED", ["active"], ct);
            await tx.CommitAsync(ct);
            return CommandResult<MasterResult>.Ok(new MasterResult(req.Id, version + 1, changeSet, ["active"]), logId);
        });
    }

    private static async Task<CommandResult<MasterResult>?> ReplayOrNullAsync(
        TenantTransaction tx, Guid tenantId, CommandContext ctx, byte[] fingerprint, string table, string idColumn, CancellationToken ct)
    {
        CommandSupport.EarlierCommand? earlier = await CommandSupport.FindEarlierAsync(tx, tenantId, ctx.IdempotencyKey, ct);
        if (earlier is null) return null;
        if (!earlier.Fingerprint.AsSpan().SequenceEqual(fingerprint))
            return Reject(Error("IDEMPOTENCY.KEY_REUSED_DIFFERENT_REQUEST", "P1", "idempotency_key"));
        MasterResult? replay = earlier.EntityId is null ? null : await ReplayAsync(tx, tenantId, earlier.CommandLogId, table, idColumn, earlier.EntityId.Value);
        return replay is null ? CommandResult<MasterResult>.Failed(Error("SYSTEM.REPLAY_RESULT_MISSING", "P1", "")) : CommandResult<MasterResult>.Ok(replay, earlier.CommandLogId, replay: true);
    }

    private static CommandResult<MasterResult> Reject(CommandError error) => CommandResult<MasterResult>.Rejected([error]);
}
