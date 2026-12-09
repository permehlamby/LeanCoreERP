using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FinanceCore.Core.Commands;
using FinanceCore.Core.Masters;
using FinanceCore.Core.Retention;
using FinanceCore.Core.Roles;
using Npgsql;

namespace FinanceCore.Data;

/// <summary>
/// companies:copy-setup (07, 11.5, F-IMPL-163). Copies the basic set-up of a source company to a target company that is in DRAFT, in the same tenant and the
/// same country: the chart of accounts, number series and their assignments, the company setting, retention rules, order settings, account determination,
/// account roles, and the VAT content (registration, deduction keys, tax codes with their current version and boxes, determination rules). Every object goes
/// through the command handler of its resource, so the target gets the same checks as a hand-made one. The copy is create-only (an object that the target has is
/// never changed) and resumable: each step has an idempotency key made from the request key, so the same request again replays what is done and continues.
/// The company setting is the one exception to create-only: the DRAFT company's current row is set (no document was ever posted under it).
/// Not copied, and reported as NOT_COPIED: deduction key rates (a fact of the target), dimension values and account dimension rules, intercompany roles,
/// bank accounts, partner tax registrations, consolidation settings and posting windows.
/// </summary>
public sealed class CompanySetupCopier(NpgsqlDataSource source)
{
    public const string CommandName = "companies:copy-setup";
    public const string Permission = "company.copy_setup";

    private sealed class StepFailed(IReadOnlyList<CommandError> errors) : Exception
    {
        public IReadOnlyList<CommandError> Errors { get; } = errors;
    }

    public async Task<CommandResult<CopySetupResult>> CopyAsync(Guid tenantId, CommandContext ctx, CopyCompanySetupRequest req, CancellationToken ct = default)
    {
        if (!ctx.Permissions.Contains(Permission))
            return CommandResult<CopySetupResult>.Rejected([new CommandError("AUTH.PERMISSION_MISSING", "P0", "", new Dictionary<string, object?> { ["permission"] = Permission })]);
        if (string.IsNullOrWhiteSpace(ctx.IdempotencyKey) || ctx.IdempotencyKey.Length > 100 || string.IsNullOrWhiteSpace(ctx.CorrelationId) || ctx.CorrelationId.Length > 100 ||
            string.IsNullOrWhiteSpace(ctx.Actor) || ctx.Actor.Length > 100)
            return Invalid("", "idempotency_key, correlation_id and actor are required, at most 100 characters");
        if (req.SourceCompanyId == Guid.Empty || req.TargetCompanyId == Guid.Empty) return Invalid("/source_company_id", "source_company_id and target_company_id are required");
        if (req.SourceCompanyId == req.TargetCompanyId) return Invalid("/target_company_id", "a company cannot be copied to itself");
        try
        {
            return await RunAsync(tenantId, ctx, req, ct);
        }
        catch (StepFailed e)
        {
            return CommandResult<CopySetupResult>.Rejected(e.Errors);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            return CommandResult<CopySetupResult>.Failed(new CommandError("SYSTEM.LOCK_TIMEOUT", "P7", "", null, true));
        }
    }

    private static CommandResult<CopySetupResult> Invalid(string path, string reason) =>
        CommandResult<CopySetupResult>.Rejected([new CommandError("SCHEMA.INVALID_VALUE", "P1", path, new Dictionary<string, object?> { ["reason"] = reason })]);

    // ---------------------------------------------------------------------------------------------------------
    private async Task<CommandResult<CopySetupResult>> RunAsync(Guid tenantId, CommandContext ctx, CopyCompanySetupRequest req, CancellationToken ct)
    {
        var companies = await RowsAsync(tenantId, "select company_id, country_code, status, local_currency from core.company where tenant_id = @t and company_id = any(@ids)",
            ct, ("ids", new[] { req.SourceCompanyId, req.TargetCompanyId }));
        var src = companies.FirstOrDefault(c => G(c, "company_id") == req.SourceCompanyId);
        var tgt = companies.FirstOrDefault(c => G(c, "company_id") == req.TargetCompanyId);
        if (src is null) return CommandResult<CopySetupResult>.Rejected([new CommandError("COMPANY.NOT_FOUND", "P2", "/source_company_id")]);
        if (tgt is null) return CommandResult<CopySetupResult>.Rejected([new CommandError("COMPANY.NOT_FOUND", "P2", "/target_company_id")]);
        if (S(src, "country_code") != S(tgt, "country_code")) return Invalid("/target_company_id", "the companies are in different countries: the set-up of a country is not copied to another");
        if (S(tgt, "status") != "DRAFT") return Invalid("/target_company_id", "the target company must be in DRAFT: a set-up is copied before the company is activated");

        Guid S0 = req.SourceCompanyId, T0 = req.TargetCompanyId;
        string from = Iso(req.FirstFiscalYearStart);
        DateTime fromUtc = new(req.FirstFiscalYearStart.Year, req.FirstFiscalYearStart.Month, req.FirstFiscalYearStart.Day, 0, 0, 0, DateTimeKind.Utc);
        bool dry = req.DryRun;
        var items = new List<CopyItem>();

        string Key(string type, string natural) =>
            "cps-" + T0.ToString("N") + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ctx.IdempotencyKey + "|" + type + "|" + natural)))[..16].ToLowerInvariant();
        CommandContext Sub(string type, string natural) =>
            new(Key(type, natural), ctx.CorrelationId, ctx.Actor, new HashSet<string> { "write.config", RetentionRules.Permission }, ctx.SourceSystem, ctx.AppCode);

        // one create-only step: exists -> SKIPPED_EXISTS; dry run -> WOULD_CREATE; otherwise the handler runs
        async Task<bool> Step<T>(string type, string key, bool exists, Func<Task<CommandResult<T>>> run)
        {
            if (exists) { items.Add(new CopyItem(type, key, "SKIPPED_EXISTS")); return false; }
            if (dry) { items.Add(new CopyItem(type, key, "WOULD_CREATE")); return true; }
            var r = await run();
            if (r.Status == CommandStatus.Ok) { items.Add(new CopyItem(type, key, r.IdempotentReplay ? "SKIPPED_EXISTS" : "CREATED")); return !r.IdempotentReplay; }
            if (r.Errors.All(e => e.Code is "CONFIG.DUPLICATE_CODE" or "CONFIG.OVERLAPPING_RULE" or "CONFIG.VALID_FROM_NOT_LATER")) { items.Add(new CopyItem(type, key, "SKIPPED_EXISTS")); return false; }
            throw new StepFailed(r.Errors.Select(e => e with { Params = new Dictionary<string, object?>(e.Params ?? new Dictionary<string, object?>()) { ["copy_item"] = type + " " + key } }).ToList());
        }

        // ---- the chart of accounts
        var accounts = new GlAccountCommands(source);
        var srcAccounts = await RowsAsync(tenantId,
            "select account_id, account_no, name, account_type, account_group, standard_account_code, open_item_mode, currency_code, revalue_flag, tax_code_rule, default_tax_class_id, posting_blocked, valid_from " +
            "from core.gl_account where tenant_id = @t and company_id = @c and active and valid_to is null order by account_no", ct, ("c", S0));
        var tgtAccountNos = (await RowsAsync(tenantId, "select account_no from core.gl_account where tenant_id = @t and company_id = @c", ct, ("c", T0))).Select(r => S(r, "account_no")!).ToHashSet();
        foreach (var a in srcAccounts)
        {
            string no = S(a, "account_no")!;
            var fields = Pick(a, "account_no", "name", "account_type", "account_group", "standard_account_code", "open_item_mode", "currency_code", "revalue_flag", "tax_code_rule",
                "default_tax_class_id", "posting_blocked", "valid_from");
            await Step("GL_ACCOUNT", no, tgtAccountNos.Contains(no), () => accounts.CreateAsync(tenantId, Sub("acc", no), new CreateGlAccountRequest(T0, fields), ct));
        }
        var tgtAccountIds = (await RowsAsync(tenantId, "select account_id, account_no from core.gl_account where tenant_id = @t and company_id = @c", ct, ("c", T0))).ToDictionary(r => S(r, "account_no")!, r => G(r, "account_id")!.Value);
        var accountMap = new Dictionary<Guid, Guid>();   // source account id -> target account id
        foreach (var a in srcAccounts)
            if (tgtAccountIds.TryGetValue(S(a, "account_no")!, out Guid id)) accountMap[G(a, "account_id")!.Value] = id;
        Guid MapAccount(Guid? srcId) => srcId is { } s && accountMap.TryGetValue(s, out Guid t) ? t : Guid.Empty;

        // ---- number series and their assignments
        var srcSeries = await RowsAsync(tenantId,
            "select series_id, series_code, description, prefix, include_fiscal_year, separator, number_length, start_number, is_legal from core.number_series where tenant_id = @t and company_id = @c order by series_code", ct, ("c", S0));
        var tgtSeries = (await RowsAsync(tenantId, "select series_id, series_code from core.number_series where tenant_id = @t and company_id = @c", ct, ("c", T0))).ToDictionary(r => S(r, "series_code")!, r => G(r, "series_id")!.Value);
        var seriesMap = new Dictionary<Guid, Guid>();
        foreach (var s in srcSeries)
        {
            string code = S(s, "series_code")!;
            if (tgtSeries.TryGetValue(code, out Guid existing)) { seriesMap[G(s, "series_id")!.Value] = existing; items.Add(new CopyItem("NUMBER_SERIES", code, "SKIPPED_EXISTS")); continue; }
            Guid id = Guid.NewGuid();
            if (!dry)
                await ExecuteAsync(tenantId,
                    "insert into core.number_series (tenant_id, company_id, series_id, series_code, description, prefix, include_fiscal_year, separator, number_length, start_number, is_legal) " +
                    "values (@t, @c, @id, @code, @d, @p, @fy, @sep, @len, @start, @legal)", ct,
                    ("c", T0), ("id", id), ("code", code), ("d", s["description"]), ("p", s["prefix"]), ("fy", s["include_fiscal_year"]!), ("sep", s["separator"]), ("len", s["number_length"]!),
                    ("start", s["start_number"]!), ("legal", s["is_legal"]!));
            seriesMap[G(s, "series_id")!.Value] = id;
            items.Add(new CopyItem("NUMBER_SERIES", code, dry ? "WOULD_CREATE" : "CREATED"));
        }
        var srcAssignments = await RowsAsync(tenantId,
            "select distinct on (document_type) document_type, series_id from core.number_series_assignment where tenant_id = @t and company_id = @c and ledger_id is null " +
            "order by document_type, effective_from desc", ct, ("c", S0));
        var tgtAssigned = (await RowsAsync(tenantId, "select distinct document_type from core.number_series_assignment where tenant_id = @t and company_id = @c", ct, ("c", T0))).Select(r => S(r, "document_type")!).ToHashSet();
        foreach (var a in srcAssignments)
        {
            string type = S(a, "document_type")!;
            if (tgtAssigned.Contains(type)) { items.Add(new CopyItem("NUMBER_SERIES_ASSIGNMENT", type, "SKIPPED_EXISTS")); continue; }
            if (!seriesMap.TryGetValue(G(a, "series_id")!.Value, out Guid seriesId)) { items.Add(new CopyItem("NUMBER_SERIES_ASSIGNMENT", type, "NOT_COPIED", "the series is not in the source company")); continue; }
            if (!dry)
                await ExecuteAsync(tenantId,
                    "insert into core.number_series_assignment (tenant_id, company_id, document_type, series_id, effective_from, created_by) values (@t, @c, @ty, @s, @from, @by)", ct,
                    ("c", T0), ("ty", type), ("s", seriesId), ("from", req.FirstFiscalYearStart), ("by", ctx.Actor));
            items.Add(new CopyItem("NUMBER_SERIES_ASSIGNMENT", type, dry ? "WOULD_CREATE" : "CREATED"));
        }

        // ---- the company setting: the DRAFT company's current row is set when it starts at or after the first fiscal year, otherwise a version from that day is added
        var srcSetting = (await RowsAsync(tenantId,
            "select tax_rounding_mode, tax_amount_tolerance, rate_override_tolerance_pct, soft_close_requires_reason, einvoice_rule_set from core.company_setting_version " +
            "where tenant_id = @t and company_id = @c order by effective_from desc limit 1", ct, ("c", S0))).FirstOrDefault();
        var tgtSetting = (await RowsAsync(tenantId,
            "select effective_from, tax_rounding_mode, tax_amount_tolerance, rate_override_tolerance_pct, soft_close_requires_reason, einvoice_rule_set from core.company_setting_version " +
            "where tenant_id = @t and company_id = @c order by effective_from desc limit 1", ct, ("c", T0))).FirstOrDefault();
        if (srcSetting is null) items.Add(new CopyItem("COMPANY_SETTING_VERSION", "setting", "NOT_COPIED", "the source company has no setting version"));
        else if (tgtSetting is not null && SameSetting(srcSetting, tgtSetting)) items.Add(new CopyItem("COMPANY_SETTING_VERSION", "setting", "SKIPPED_EXISTS"));
        else
        {
            if (!dry)
            {
                var values = new (string, object?)[]
                {
                    ("mode", srcSetting["tax_rounding_mode"]!), ("tol", srcSetting["tax_amount_tolerance"]!), ("rtol", srcSetting["rate_override_tolerance_pct"]!),
                    ("soft", srcSetting["soft_close_requires_reason"]!), ("rs", srcSetting["einvoice_rule_set"] ?? DBNull.Value)
                };
                bool inPlace = tgtSetting is not null && DateTime.Parse(S(tgtSetting, "effective_from")!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal) >= fromUtc;
                if (inPlace)
                    await ExecuteAsync(tenantId,
                        "update core.company_setting_version set tax_rounding_mode = @mode, tax_amount_tolerance = @tol, rate_override_tolerance_pct = @rtol, soft_close_requires_reason = @soft, einvoice_rule_set = @rs " +
                        "where tenant_id = @t and company_id = @c and effective_from = (select max(effective_from) from core.company_setting_version where tenant_id = @t and company_id = @c)", ct,
                        values.Append(("c", (object?)T0)).ToArray());
                else
                    await ExecuteAsync(tenantId,
                        "insert into core.company_setting_version (tenant_id, company_id, effective_from, tax_rounding_mode, tax_amount_tolerance, rate_override_tolerance_pct, soft_close_requires_reason, einvoice_rule_set) " +
                        "values (@t, @c, @from, @mode, @tol, @rtol, @soft, @rs)", ct, values.Concat([("c", (object?)T0), ("from", (object?)fromUtc)]).ToArray());
            }
            items.Add(new CopyItem("COMPANY_SETTING_VERSION", "setting", dry ? "WOULD_CREATE" : "CREATED"));
        }

        // ---- retention rules: the current version of each class and country
        var retention = new RetentionRuleCommands(source);
        var srcRetention = await RowsAsync(tenantId,
            "select distinct on (record_class, country_code) record_class, country_code, retention_years, start_event, legal_basis from core.retention_rule where tenant_id = @t and company_id = @c " +
            "order by record_class, country_code, effective_from desc", ct, ("c", S0));
        var tgtRetention = (await RowsAsync(tenantId, "select record_class, country_code from core.retention_rule where tenant_id = @t and company_id = @c", ct, ("c", T0))).Select(r => S(r, "record_class") + "|" + S(r, "country_code")).ToHashSet();
        foreach (var r in srcRetention)
        {
            string cls = S(r, "record_class")!, country = S(r, "country_code")!;
            await Step("RETENTION_RULE", cls + " " + country, tgtRetention.Contains(cls + "|" + country),
                () => retention.CreateVersionAsync(tenantId, Sub("ret", cls + country),
                    new CreateRetentionRuleVersionRequest(T0, cls, country, Convert.ToInt32(r["retention_years"], CultureInfo.InvariantCulture), S(r, "start_event")!, S(r, "legal_basis"), null), ct));
        }

        // ---- order settings: the current version, when the target has none
        var srcOrder = (await RowsAsync(tenantId,
            "select match_mode_default, default_over_tolerance_pct, default_under_tolerance_pct, auto_reserve, sales_invoice_mode, allow_invoice_before_receipt from core.company_order_setting_version " +
            "where tenant_id = @t and company_id = @c order by effective_from desc limit 1", ct, ("c", S0))).FirstOrDefault();
        if (srcOrder is not null)
        {
            bool has = (await RowsAsync(tenantId, "select 1 as x from core.company_order_setting_version where tenant_id = @t and company_id = @c limit 1", ct, ("c", T0))).Count > 0;
            var fields = Pick(srcOrder, "match_mode_default", "default_over_tolerance_pct", "default_under_tolerance_pct", "auto_reserve", "sales_invoice_mode", "allow_invoice_before_receipt");
            fields["effective_from"] = from;
            await Step("ORDER_SETTING_VERSION", "order setting", has, () => new OrderSettingCommands(source).CreateVersionAsync(tenantId, Sub("ord", "x"), new CreateOrderSettingVersionRequest(T0, fields), ct));
        }

        // ---- account determination: the rules in force
        var determinations = new AccountDeterminationCommands(source);
        var srcDet = await RowsAsync(tenantId,
            "select role_code, item_group_id, warehouse_id, partner_id, item_id, priority, account_id from core.account_determination where tenant_id = @t and company_id = @c and (valid_to is null or valid_to > current_date)", ct, ("c", S0));
        var tgtDet = (await RowsAsync(tenantId, "select role_code, item_group_id, warehouse_id, partner_id, item_id, priority from core.account_determination where tenant_id = @t and company_id = @c", ct, ("c", T0))).Select(DetKey).ToHashSet();
        foreach (var d in srcDet)
        {
            string key = DetKey(d);
            var fields = Pick(d, "role_code", "item_group_id", "warehouse_id", "partner_id", "item_id", "priority");
            fields["valid_from"] = from; fields["account_id"] = MapAccount(G(d, "account_id"));
            await Step("ACCOUNT_DETERMINATION", S(d, "role_code") + " p" + d["priority"], tgtDet.Contains(key), () => determinations.CreateAsync(tenantId, Sub("det", key), new CreateAccountDeterminationRequest(T0, fields), ct));
        }

        // ---- account roles that are not tied to a VAT registration or another company
        var assigner = new AccountRoleAssigner(source);
        var srcRoles = await RowsAsync(tenantId,
            "select distinct on (role_code, coalesce(currency_code, ''), coalesce(counterpart_company_id::text, ''), coalesce(vat_registration_id::text, '')) role_code, currency_code, counterpart_company_id, vat_registration_id, account_id " +
            "from core.account_role_assignment where tenant_id = @t and company_id = @c " +
            "order by role_code, coalesce(currency_code, ''), coalesce(counterpart_company_id::text, ''), coalesce(vat_registration_id::text, ''), effective_from desc", ct, ("c", S0));
        var tgtRoles = (await RowsAsync(tenantId, "select role_code, currency_code, vat_registration_id from core.account_role_assignment where tenant_id = @t and company_id = @c", ct, ("c", T0)))
            .Select(r => S(r, "role_code") + "|" + S(r, "currency_code") + "|" + S(r, "vat_registration_id")).ToHashSet();
        async Task CopyRoleAsync(Dictionary<string, object?> r, Guid? registration, bool registrationReady)
        {
            string role = S(r, "role_code")!, ccy = S(r, "currency_code") ?? "";
            string label = role + (ccy.Length > 0 ? " " + ccy : "");
            bool exists = registrationReady && tgtRoles.Contains(role + "|" + ccy + "|" + (registration is { } g ? g.ToString("D") : ""));
            await Step("ACCOUNT_ROLE_ASSIGNMENT", label, exists, () => assigner.AssignAsync(tenantId, Sub("role", label + registration),
                new AssignAccountRoleRequest(T0, role, MapAccount(G(r, "account_id")), ccy.Length > 0 ? ccy : null, null, registration, fromUtc), ct));
        }
        foreach (var r in srcRoles.Where(r => G(r, "vat_registration_id") is null && G(r, "counterpart_company_id") is null)) await CopyRoleAsync(r, null, true);
        foreach (var r in srcRoles.Where(r => G(r, "counterpart_company_id") is not null))
            items.Add(new CopyItem("ACCOUNT_ROLE_ASSIGNMENT", S(r, "role_code")!, "NOT_COPIED", "an intercompany role names the other company"));

        // ---- VAT: registration, deduction keys, tax codes with the current version and boxes, determination rules, roles of the registration
        var srcReg = (await RowsAsync(tenantId,
            "select registration_id, country_code, vat_id, scheme, filing_frequency, ec_list_frequency, correction_method, vat_rate_type from core.company_vat_registration " +
            "where tenant_id = @t and company_id = @c and active and valid_to is null order by valid_from desc", ct, ("c", S0))).ToList();
        if (srcReg.Count > 1) items.Add(new CopyItem("VAT_REGISTRATION", "more than one", "NOT_COPIED", $"{srcReg.Count - 1} further registration(s) of the source are not copied: the VAT id is the target's own"));
        if (srcReg.Count > 0)
        {
            var reg = srcReg[0];
            Guid srcRegId = G(reg, "registration_id")!.Value;
            var tax = new TaxCommands(source);
            var deduction = new DeductionCommands(source);
            var rules = new TaxDeterminationCommands(source);

            var existingReg = (await RowsAsync(tenantId,
                "select registration_id from core.company_vat_registration where tenant_id = @t and company_id = @c and country_code = @cc and scheme = @sc and active", ct,
                ("c", T0), ("cc", S(reg, "country_code")!), ("sc", S(reg, "scheme")!))).FirstOrDefault();
            if (existingReg is null && string.IsNullOrWhiteSpace(req.VatId)) return Invalid("/vat_id", "the source company has a VAT registration: the VAT id of the target is required");
            Guid tgtReg = existingReg is not null ? G(existingReg, "registration_id")!.Value : Guid.Empty;
            string regLabel = S(reg, "country_code") + " " + S(reg, "scheme");
            if (existingReg is null)
            {
                var regFields = new Dictionary<string, object?>
                {
                    ["company_id"] = T0, ["country_code"] = S(reg, "country_code"), ["vat_id"] = req.VatId!.Trim(), ["scheme"] = S(reg, "scheme"),
                    ["filing_frequency"] = req.FilingFrequency ?? S(reg, "filing_frequency"), ["correction_method"] = req.CorrectionMethod ?? S(reg, "correction_method"),
                    ["return_currency"] = S(tgt, "local_currency"), ["vat_rate_type"] = S(reg, "vat_rate_type"), ["valid_from"] = from
                };
                if ((req.EcListFrequency ?? S(reg, "ec_list_frequency")) is { } ec) regFields["ec_list_frequency"] = ec;
                await Step("VAT_REGISTRATION", regLabel, false, () => tax.CreateRegistrationAsync(tenantId, Sub("reg", regLabel), new CreateVatRegistrationRequest(regFields), ct));
                if (!dry)
                    tgtReg = (G((await RowsAsync(tenantId,
                        "select registration_id from core.company_vat_registration where tenant_id = @t and company_id = @c and country_code = @cc and scheme = @sc and active", ct,
                        ("c", T0), ("cc", S(reg, "country_code")!), ("sc", S(reg, "scheme")!))).First(), "registration_id"))!.Value;
            }
            else items.Add(new CopyItem("VAT_REGISTRATION", regLabel, "SKIPPED_EXISTS"));
            bool known = tgtReg != Guid.Empty;   // false only in a dry run that would create the registration

            // deduction keys (the rates are facts of the target and are not copied)
            var srcKeys = await RowsAsync(tenantId, "select key_code, kind, description from core.vat_deduction_key where tenant_id = @t and company_id = @c and registration_id = @r and active", ct, ("c", S0), ("r", srcRegId));
            var tgtKeys = known ? (await RowsAsync(tenantId, "select key_code from core.vat_deduction_key where tenant_id = @t and company_id = @c and registration_id = @r", ct, ("c", T0), ("r", tgtReg))).Select(r => S(r, "key_code")!).ToHashSet() : [];
            foreach (var k in srcKeys)
            {
                string kc = S(k, "key_code")!;
                var fields = Pick(k, "key_code", "kind", "description");
                fields["company_id"] = T0; fields["registration_id"] = tgtReg;
                await Step("VAT_DEDUCTION_KEY", kc, tgtKeys.Contains(kc), () => deduction.CreateKeyAsync(tenantId, Sub("key", kc), new CreateDeductionKeyRequest(fields), ct));
            }
            if (srcKeys.Count > 0) items.Add(new CopyItem("VAT_DEDUCTION_RATE", "rates", "NOT_COPIED", "a deduction rate is a fact of the target company: enter it there"));

            // tax codes
            var srcCodes = await RowsAsync(tenantId, "select tax_code_id, code, description, tax_type from core.tax_code where tenant_id = @t and company_id = @c and active and vat_registration_id = @r order by code", ct, ("c", S0), ("r", srcRegId));
            var tgtCodes = (await RowsAsync(tenantId, "select tax_code_id, code from core.tax_code where tenant_id = @t and company_id = @c", ct, ("c", T0))).ToDictionary(r => S(r, "code")!, r => G(r, "tax_code_id")!.Value);
            var codeMap = new Dictionary<Guid, Guid>();
            foreach (var c in srcCodes)
            {
                string code = S(c, "code")!;
                Guid srcCodeId = G(c, "tax_code_id")!.Value;
                var cf = Pick(c, "code", "description", "tax_type");
                cf["company_id"] = T0; cf["vat_registration_id"] = tgtReg;
                bool codeExists = tgtCodes.ContainsKey(code);
                await Step("TAX_CODE", code, codeExists, () => tax.CreateCodeAsync(tenantId, Sub("code", code), new CreateTaxCodeRequest(cf), ct));
                Guid tgtCodeId = codeExists ? tgtCodes[code] : dry ? Guid.Empty :
                    G((await RowsAsync(tenantId, "select tax_code_id from core.tax_code where tenant_id = @t and company_id = @c and code = @code", ct, ("c", T0), ("code", code))).First(), "tax_code_id")!.Value;
                codeMap[srcCodeId] = tgtCodeId;

                var v = (await RowsAsync(tenantId,
                    "select valid_from, rate, vat_account_id, reverse_charge, reverse_charge_account_id, en16931_vat_category, exemption_reason_code, exemption_reason_text, ec_list_category, supply_kind, " +
                    "evidence_required_type, deductible_pct, deduction_key, deduction_cap from core.tax_code_version where tenant_id = @t and company_id = @c and tax_code_id = @k and valid_to is null " +
                    "order by valid_from desc limit 1", ct, ("c", S0), ("k", srcCodeId))).FirstOrDefault();
                if (v is null) { items.Add(new CopyItem("TAX_CODE_VERSION", code, "NOT_COPIED", "the source code has no current version")); continue; }
                var vf = Pick(v, "valid_from", "rate", "reverse_charge", "en16931_vat_category", "exemption_reason_code", "exemption_reason_text", "ec_list_category", "supply_kind", "evidence_required_type", "deductible_pct", "deduction_key", "deduction_cap");
                vf["vat_account_id"] = MapAccount(G(v, "vat_account_id"));
                if (G(v, "reverse_charge_account_id") is { } rca) vf["reverse_charge_account_id"] = MapAccount(rca);
                var boxes = (await RowsAsync(tenantId,
                    "select line_side, return_type, box_code, amount_kind, sign from core.tax_code_version_box where tenant_id = @t and company_id = @c and tax_code_id = @k and valid_from = @vf::date", ct,
                    ("c", S0), ("k", srcCodeId), ("vf", S(v, "valid_from")!))).Select(b => new TaxBoxMapping(S(b, "line_side")!, S(b, "return_type")!, S(b, "box_code")!, S(b, "amount_kind")!, Convert.ToInt32(b["sign"], CultureInfo.InvariantCulture))).ToList();
                await Step("TAX_CODE_VERSION", code, codeExists, () => tax.CreateVersionAsync(tenantId, Sub("ver", code), new CreateTaxCodeVersionRequest(tgtCodeId, vf, boxes), ct));
            }

            // determination rules in force, with their alternatives
            var srcRules = await RowsAsync(tenantId,
                "select rule_id, valid_from, transaction_type, origin_country, destination_country, origin_eu, destination_eu, partner_vat_status, account_id, tax_class_id, priority, tax_code_id " +
                "from core.tax_determination_rule where tenant_id = @t and company_id = @c and (valid_to is null or valid_to > current_date)", ct, ("c", S0));
            var tgtRuleKeys = (await RowsAsync(tenantId, "select transaction_type, origin_country, destination_country, priority from core.tax_determination_rule where tenant_id = @t and company_id = @c", ct, ("c", T0)))
                .Select(r => S(r, "transaction_type") + "|" + S(r, "origin_country") + "|" + S(r, "destination_country") + "|" + r["priority"]).ToHashSet();
            foreach (var rule in srcRules)
            {
                string rk = S(rule, "transaction_type") + "|" + S(rule, "origin_country") + "|" + S(rule, "destination_country") + "|" + rule["priority"];
                if (G(rule, "tax_code_id") is not { } defaultCode || !codeMap.TryGetValue(defaultCode, out Guid mappedDefault)) { items.Add(new CopyItem("TAX_DETERMINATION_RULE", rk, "NOT_COPIED", "its tax code is not one of the registration's codes")); continue; }
                var rf = Pick(rule, "transaction_type", "origin_country", "destination_country", "origin_eu", "destination_eu", "partner_vat_status", "tax_class_id", "priority");
                rf["valid_from"] = from; rf["tax_code_id"] = mappedDefault;
                if (G(rule, "account_id") is { } ra) rf["account_id"] = MapAccount(ra);
                var alternatives = (await RowsAsync(tenantId, "select alt_tax_code_id from core.tax_determination_alternative where tenant_id = @t and company_id = @c and rule_id = @r and valid_from = @vf::date", ct,
                    ("c", S0), ("r", G(rule, "rule_id")!.Value), ("vf", S(rule, "valid_from")!))).Select(a => G(a, "alt_tax_code_id")!.Value).Where(codeMap.ContainsKey).Select(a => codeMap[a]).ToList();
                await Step("TAX_DETERMINATION_RULE", rk, tgtRuleKeys.Contains(rk), () => rules.CreateRuleAsync(tenantId, Sub("rule", rk), new CreateTaxRuleRequest(T0, rf, alternatives), ct));
            }

            // the roles of the registration (VAT settlement)
            foreach (var r in srcRoles.Where(r => G(r, "vat_registration_id") == srcRegId)) await CopyRoleAsync(r, tgtReg == Guid.Empty ? null : tgtReg, known);
        }

        foreach ((string type, string why) in new[]
        {
            ("DIMENSION_VALUE", "values of the cost centre and profit centre dimensions of the source are maintained per company (Organisation)"),
            ("ACCOUNT_DIMENSION_RULE", "the dimension requirements of the accounts are not copied yet"),
            ("COMPANY_BANK_ACCOUNT", "bank accounts are the target's own"),
            ("PARTNER_TAX_REGISTRATION", "partner registrations belong to the partners"),
            ("CONSOLIDATION_SETTING", "the consolidation structure is not copied"),
            ("POSTING_WINDOW", "posting windows are set by the period administrator")
        })
            items.Add(new CopyItem(type, "all", "NOT_COPIED", why));

        int created = items.Count(i => i.Action is "CREATED" or "WOULD_CREATE"), skipped = items.Count(i => i.Action.StartsWith("SKIPPED", StringComparison.Ordinal));
        Guid? copyId = null;
        if (!dry)
        {
            Guid id = Guid.NewGuid();
            // the record is insert-only and unique per request key: a second run of the same request records nothing twice
            await ExecuteAsync(tenantId,
                "insert into core.company_setup_copy (tenant_id, copy_id, source_company_id, target_company_id, idempotency_key, first_fiscal_year_start, item_count, created_count, copied_by) " +
                "values (@t, @id, @s, @c, @k, @from, @n, @cr, @by) on conflict (tenant_id, idempotency_key) do nothing", ct,
                ("id", id), ("s", S0), ("c", T0), ("k", ctx.IdempotencyKey), ("from", req.FirstFiscalYearStart), ("n", items.Count), ("cr", created), ("by", ctx.Actor));
            copyId = id;
        }
        return CommandResult<CopySetupResult>.Ok(new CopySetupResult(dry, S0, T0, items, created, skipped, copyId), Guid.Empty);
    }

    // ---------------------------------------------------------------------------------------------------------
    private static string DetKey(Dictionary<string, object?> r) =>
        string.Join("|", S(r, "role_code"), S(r, "item_group_id"), S(r, "warehouse_id"), S(r, "partner_id"), S(r, "item_id"), r["priority"]);

    private static bool SameSetting(Dictionary<string, object?> a, Dictionary<string, object?> b) =>
        Equals(a["tax_rounding_mode"], b["tax_rounding_mode"]) && Equals(a["tax_amount_tolerance"], b["tax_amount_tolerance"]) && Equals(a["rate_override_tolerance_pct"], b["rate_override_tolerance_pct"]) &&
        Equals(a["soft_close_requires_reason"], b["soft_close_requires_reason"]) && Equals(a["einvoice_rule_set"], b["einvoice_rule_set"]);

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string? S(Dictionary<string, object?> r, string name) => r[name] is null ? null : Convert.ToString(r[name], CultureInfo.InvariantCulture);
    private static Guid? G(Dictionary<string, object?> r, string name) => r[name] is Guid g ? g : null;

    /// <summary>The named columns of a row that are not null, as the fields of a command (a date as yyyy-MM-dd text).</summary>
    private static Dictionary<string, object?> Pick(Dictionary<string, object?> row, params string[] names)
    {
        var fields = new Dictionary<string, object?>();
        foreach (string n in names)
            if (row.TryGetValue(n, out object? v) && v is not null) fields[n] = v;
        return fields;
    }

    /// <summary>Reads rows as dictionaries: a date column becomes yyyy-MM-dd text and a timestamp becomes ISO text, so a value can go straight into a command's fields.</summary>
    private async Task<List<Dictionary<string, object?>>> RowsAsync(Guid tenantId, string sql, CancellationToken ct, params (string, object?)[] parameters)
    {
        await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Read, ct: ct);
        await using NpgsqlCommand cmd = tx.Command(sql);
        cmd.Parameters.AddWithValue("t", tenantId);
        foreach (var (n, v) in parameters) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<Dictionary<string, object?>>();
        while (await r.ReadAsync(ct))
        {
            var row = new Dictionary<string, object?>();
            for (int i = 0; i < r.FieldCount; i++)
            {
                if (r.IsDBNull(i)) { row[r.GetName(i)] = null; continue; }
                string type = r.GetDataTypeName(i);
                row[r.GetName(i)] = type == "date" ? Iso(r.GetFieldValue<DateOnly>(i))
                    : type.StartsWith("timestamp", StringComparison.Ordinal) ? r.GetFieldValue<DateTime>(i).ToString("o", CultureInfo.InvariantCulture)
                    : r.GetValue(i);
            }
            rows.Add(row);
        }
        return rows;
    }

    private async Task ExecuteAsync(Guid tenantId, string sql, CancellationToken ct, params (string, object?)[] parameters)
    {
        await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Config, ct: ct);
        await using (NpgsqlCommand cmd = tx.Command(sql))
        {
            cmd.Parameters.AddWithValue("t", tenantId);
            foreach (var (n, v) in parameters) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }
}
