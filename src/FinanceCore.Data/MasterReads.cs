using System.Text.Json;
using FinanceCore.Core.Commands;
using FinanceCore.Core.Masters;
using FinanceCore.Core.Reads;
using Npgsql;

namespace FinanceCore.Data;

/// <summary>What a master resource lets a caller read (09, 3): its table, its key, the columns a `filter` may name (equal to) and whether the table is the tenant's.</summary>
public sealed record MasterReadSpec(string Resource, string Table, string IdColumn, string[] Filterable, string OrderBy, bool TenantTable = true, bool Versioned = false, string? ExtensionType = null, bool NoActiveFlag = false, bool NoGet = false);

/// <summary>
/// The generic get and list of the master data (09, 3, permission read.config): the row as JSON with its typed values, `active` = true by default and `include_inactive` for all
/// (Q12), a filter of equal-to on the columns the resource names, `limit` and a cursor. One repeatable-read transaction of the read role. Not built: the other operators of 09, 2.4,
/// sort, fields, includes, `as_of` and the extensions.
/// </summary>
public sealed class MasterReads(NpgsqlDataSource source)
{
    public const string Permission = PartnerReadRules.ConfigPermission;

    public static readonly IReadOnlyList<MasterReadSpec> InventorySpecs =
    [
        new("item-groups", "item_group", "item_group_id", ["code", "name"], "code"),
        new("items", "item", "item_id", ["item_no", "item_type", "item_group_id", "tracking_mode", "status", "base_unit"], "item_no", ExtensionType: "ITEM"),
        new("item-unit-conversions", "item_unit_conversion", "item_unit_conversion_id", ["item_id", "unit_code"], "item_id, unit_code"),
        new("unit-conversions", "unit_conversion", "unit_conversion_id", ["from_unit", "to_unit"], "from_unit, to_unit"),
        new("warehouses", "warehouse", "warehouse_id", ["company_id", "code", "country_code"], "company_id, code", ExtensionType: "WAREHOUSE"),
        new("warehouse-locations", "warehouse_location", "location_id", ["company_id", "warehouse_id", "location_code", "location_type"], "warehouse_id, location_code"),
        new("item-companies", "item_company", "item_company_id", ["company_id", "item_id", "valuation_method"], "company_id, item_id", ExtensionType: "ITEM_COMPANY"),
        new("item-warehouses", "item_warehouse", "item_warehouse_id", ["company_id", "warehouse_id", "item_id"], "warehouse_id, item_id", ExtensionType: "ITEM_WAREHOUSE"),
        new("company-bank-accounts", "company_bank_account", "bank_account_id", ["company_id", "account_scheme", "iban", "account_identifier"], "company_id, account_scheme, bank_account_id"),
        // a lot or serial (3.8) has a status and no active flag: the list shows all of them
        new("item-trackings", "item_tracking", "tracking_id", ["item_id", "tracking_no", "kind", "status"], "item_id, tracking_no", NoActiveFlag: true),
        // pattern V: every version is a row and there is no active flag, so the list shows all versions and there is no get by key
        new("account-determinations", "account_determination", "determination_id", ["company_id", "role_code", "item_group_id", "warehouse_id", "partner_id", "item_id", "determination_id"], "company_id, role_code, determination_id, valid_from", Versioned: true)
    ];

    /// <summary>
    /// The set-up of a tenant as a caller can read it (09, 3: the config resources of 07 and the calendar and numbering of 04): companies, ledgers, the chart of accounts, fiscal
    /// years and periods, number series, account roles, exchange rates and the tax and payment set-up. A caller needs these ids to post at all. A table with a composite key
    /// has a list and no get (`NoGet`); a table without an active flag lists all rows.
    /// </summary>
    public static readonly IReadOnlyList<MasterReadSpec> SetupSpecs =
    [
        new("companies", "company", "company_id", ["company_code", "country_code", "status", "local_currency"], "company_code", NoActiveFlag: true),
        new("company-groups", "company_group", "group_id", ["group_code", "group_currency"], "group_code"),
        new("group-memberships", "group_membership", "company_id", ["company_id", "group_id"], "company_id, valid_from", NoActiveFlag: true, NoGet: true),
        new("ledgers", "ledger", "ledger_id", ["company_id", "ledger_code", "is_default"], "company_id, ledger_code"),
        new("gl-accounts", "gl_account", "account_id", ["company_id", "account_no", "account_type", "account_group", "standard_account_code", "open_item_mode", "currency_code", "posting_blocked"], "company_id, account_no"),
        new("fiscal-calendars", "fiscal_calendar", "calendar_id", ["calendar_code"], "calendar_code", NoActiveFlag: true),
        new("fiscal-years", "fiscal_year", "fiscal_year", ["company_id", "fiscal_year", "status", "is_history"], "company_id, fiscal_year", NoActiveFlag: true, NoGet: true),
        new("fiscal-periods", "fiscal_period", "period_no", ["company_id", "fiscal_year", "period_no", "period_type", "status"], "company_id, fiscal_year, period_no", NoActiveFlag: true, NoGet: true),
        new("posting-windows", "posting_window", "window_id", ["company_id"], "company_id, effective_from", NoActiveFlag: true),
        new("number-series", "number_series", "series_id", ["company_id", "series_code"], "company_id, series_code", NoActiveFlag: true),
        new("number-series-assignments", "number_series_assignment", "assignment_id", ["company_id", "document_type", "series_id", "ledger_id"], "company_id, document_type, effective_from", NoActiveFlag: true),
        new("account-role-assignments", "account_role_assignment", "assignment_id", ["company_id", "role_code", "account_id", "currency_code", "vat_registration_id"], "company_id, role_code, effective_from", NoActiveFlag: true),
        new("exchange-rates", "exchange_rate", "rate_id", ["rate_type", "from_currency", "to_currency", "valid_from"], "from_currency, to_currency, rate_type, valid_from", NoActiveFlag: true),
        new("payment-terms", "payment_terms", "payment_terms_id", ["code", "baseline_rule"], "code"),
        new("tax-classes", "tax_class", "tax_class_id", ["code"], "code"),
        new("tax-codes", "tax_code", "tax_code_id", ["company_id", "code", "tax_type", "vat_registration_id"], "company_id, code"),
        new("tax-code-versions", "tax_code_version", "tax_code_version_id", ["company_id", "tax_code_id"], "company_id, tax_code_id, valid_from", NoActiveFlag: true),
        new("tax-return-boxes", "tax_return_box", "box_code", ["country_code", "return_type", "box_code", "box_group"], "country_code, return_type, box_code", NoGet: true),
        new("company-vat-registrations", "company_vat_registration", "registration_id", ["company_id", "country_code", "scheme"], "company_id, country_code, valid_from"),
        new("vat-deduction-keys", "vat_deduction_key", "deduction_key_id", ["company_id", "registration_id", "key_code", "kind"], "company_id, registration_id, key_code"),
        new("dimension-types", "dimension_type", "dimension_type_id", ["type_code", "kind", "standard_role"], "type_code"),
        new("dimension-values", "dimension_value", "dimension_value_id", ["dimension_type_id", "company_id", "value_code"], "dimension_type_id, value_code")
    ];

    private static CommandError Error(string code, string phase, string path, params (string Key, object? Value)[] parameters) =>
        JournalDocumentPoster.Error(code, phase, path, parameters);

    private static CommandResult<T> Reject<T>(CommandError e) => CommandResult<T>.Rejected([e]);

    private static CommandError? Denied(CommandContext ctx) =>
        ctx.Permissions.Contains(Permission) ? null : Error("AUTH.PERMISSION_MISSING", "P0", "", ("permission", Permission));

    public async Task<CommandResult<MasterRowResult>> GetAsync(Guid tenantId, CommandContext ctx, MasterReadSpec spec, GetMasterRequest req, CancellationToken ct = default)
    {
        if (Denied(ctx) is { } denied) return Reject<MasterRowResult>(denied);
        if (req.Id == Guid.Empty) return Reject<MasterRowResult>(Error("SCHEMA.INVALID_VALUE", "P1", "id", ("reason", "required")));
        foreach (string i in req.Include ?? [])
            if (i != "extensions" || spec.ExtensionType is null) return Reject<MasterRowResult>(Error("READ.INVALID_FILTER", "P1", "include", ("field", i), ("allowed", spec.ExtensionType is null ? Array.Empty<string>() : new[] { "extensions" })));
        await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Read, ct: ct, snapshot: true);
        string json;
        await using (var cmd = tx.Command($"select (to_jsonb(x) - 'tenant_id')::text from core.{spec.Table} x where x.tenant_id = @t and x.{spec.IdColumn} = @id"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("id", req.Id);
            // a row is returned whatever its active flag: a get by key always finds it (Q12)
            if (await cmd.ExecuteScalarAsync(ct) is not string found) return Reject<MasterRowResult>(Error("READ.NOT_FOUND", "P2", "id"));
            json = found;
        }
        JsonElement row = JsonDocument.Parse(json).RootElement.Clone();
        if (req.Include?.Contains("extensions") == true)
        {
            string key = req.Id.ToString("D");
            row = ExtensionRead.Attach(row, (await ExtensionRead.LoadAsync(tx, tenantId, ctx, spec.ExtensionType!, [key], spec.Resource + ":get", ct))[key]);
            await tx.CommitAsync(ct);
        }
        return CommandResult<MasterRowResult>.Ok(new MasterRowResult(row), Guid.Empty);
    }

    public async Task<CommandResult<MasterRowList>> ListAsync(Guid tenantId, CommandContext ctx, MasterReadSpec spec, ListMasterRequest req, CancellationToken ct = default)
    {
        if (Denied(ctx) is { } denied) return Reject<MasterRowList>(denied);
        int limit = req.Limit ?? ReadRules.DefaultLimit;
        if (limit is < 1 or > ReadRules.MaxLimit) return Reject<MasterRowList>(Error("READ.LIMIT_EXCEEDED", "P1", "limit", ("max", ReadRules.MaxLimit)));
        if (!ReadRules.TryDecodeCursor(req.Cursor, "mst:" + spec.Resource, out long offset)) return Reject<MasterRowList>(Error("READ.CURSOR_INVALID", "P1", "cursor"));
        var filter = req.Filter ?? new Dictionary<string, string>();
        foreach (string f in filter.Keys)
            if (!spec.Filterable.Contains(f)) return Reject<MasterRowList>(Error("READ.INVALID_FILTER", "P1", "filter", ("field", f), ("allowed", spec.Filterable)));

        // contains (2.4.1) on name and description, for the columns that the table has
        if (SearchFilters.Validate(req.Contains, SearchRules.MasterFields, "contains") is { } badSearch) return Reject<MasterRowList>(badSearch);
        if (req.Contains is { Count: > 0 })
        {
            await using TenantTransaction probe = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Read, ct: ct, snapshot: true);
            await using var pc = probe.Command("select attname::text from pg_attribute where attrelid = ('core.' || @tbl)::regclass and attname = any(@cols) and not attisdropped");
            pc.Parameters.AddWithValue("tbl", spec.Table); pc.Parameters.AddWithValue("cols", req.Contains.Keys.ToArray());
            var present = new List<string>();
            await using (var pr = await pc.ExecuteReaderAsync(ct)) while (await pr.ReadAsync(ct)) present.Add(pr.GetString(0));
            foreach (string f in req.Contains.Keys)
                if (!present.Contains(f)) return Reject<MasterRowList>(Error("READ.INVALID_FILTER", "P1", "contains", ("field", f), ("allowed", SearchRules.MasterFields.Where(present.Contains).ToArray())));
        }
        foreach (string i in req.Include ?? [])
            if (i != "extensions" || spec.ExtensionType is null) return Reject<MasterRowList>(Error("READ.INVALID_FILTER", "P1", "include", ("field", i), ("allowed", spec.ExtensionType is null ? Array.Empty<string>() : new[] { "extensions" })));
        if (req.Ext is { Count: > 0 } && spec.ExtensionType is null) return Reject<MasterRowList>(Error("READ.INVALID_FILTER", "P1", "ext", ("reason", "the resource is not extendable")));
        // the column names come from the resource's list above, never from the request: only the values are parameters
        string where = string.Concat(filter.Keys.Select((f, n) => $" and (to_jsonb(x) ->> '{f}') = @f{n}"));
        await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Read, ct: ct, snapshot: true);
        var ext = spec.ExtensionType is null ? ("", (NpgsqlCommand _) => { }, (CommandError?)null) : await ExtensionRead.FiltersAsync(tx, tenantId, ctx, spec.ExtensionType, req.Ext, $"x.{spec.IdColumn}::text", true, spec.Resource + ":list", ct);
        if (ext.Item3 is not null) return Reject<MasterRowList>(ext.Item3);
        await using var cmd = tx.Command(
            $"select (to_jsonb(x) - 'tenant_id')::text from core.{spec.Table} x where x.tenant_id = @t{(spec.Versioned || spec.NoActiveFlag ? "" : " and (@all or x.active)")}{where}{ext.Item1}{SearchFilters.Where(req.Contains, "x", "s")} order by {spec.OrderBy} offset @o limit @n");
        cmd.Parameters.AddWithValue("t", tenantId); if (!spec.Versioned && !spec.NoActiveFlag) cmd.Parameters.AddWithValue("all", req.IncludeInactive); cmd.Parameters.AddWithValue("o", offset); cmd.Parameters.AddWithValue("n", limit + 1);
        SearchFilters.Bind(cmd, req.Contains, "s"); ext.Item2(cmd);
        int k = 0;
        foreach (string value in filter.Values) cmd.Parameters.AddWithValue($"f{k++}", value);
        var items = new List<JsonElement>();
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) items.Add(JsonDocument.Parse(r.GetString(0)).RootElement.Clone());
        string? next = null;
        if (items.Count > limit) { items.RemoveAt(limit); next = ReadRules.EncodeCursor("mst:" + spec.Resource, offset + limit); }
        if (req.Include?.Contains("extensions") == true)
        {
            var values = await ExtensionRead.LoadAsync(tx, tenantId, ctx, spec.ExtensionType!, items.Select(i => i.GetProperty(spec.IdColumn).GetGuid().ToString("D")).ToList(), spec.Resource + ":list", ct);
            items = items.Select(i => ExtensionRead.Attach(i, values[i.GetProperty(spec.IdColumn).GetGuid().ToString("D")])).ToList();
            await tx.CommitAsync(ct);
        }
        return CommandResult<MasterRowList>.Ok(new MasterRowList(items, new ReadPage(next, limit)), Guid.Empty);
    }

    /// <summary>units:list (10, 3.1): the global unit codes. No tenant, read.config.</summary>
    public async Task<CommandResult<MasterRowList>> ListUnitsAsync(Guid tenantId, CommandContext ctx, ListMasterRequest req, CancellationToken ct = default)
    {
        if (Denied(ctx) is { } denied) return Reject<MasterRowList>(denied);
        await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Read, ct: ct, snapshot: true);
        await using var cmd = tx.Command("select to_jsonb(u)::text from platform.ref_unit u where (@dim::text is null or u.dimension = @dim) order by unit_code");
        cmd.Parameters.Add(new NpgsqlParameter("dim", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)req.Filter?.GetValueOrDefault("dimension") ?? DBNull.Value });
        var items = new List<JsonElement>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) items.Add(JsonDocument.Parse(r.GetString(0)).RootElement.Clone());
        return CommandResult<MasterRowList>.Ok(new MasterRowList(items, new ReadPage(null, items.Count)), Guid.Empty);
    }
}
