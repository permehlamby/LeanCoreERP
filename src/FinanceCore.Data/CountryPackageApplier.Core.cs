using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using FinanceCore.Core.Commands;
using FinanceCore.Core.Masters;
using FinanceCore.Core.Retention;
using FinanceCore.Core.Roles;

namespace FinanceCore.Data;

/// <summary>The input of the apply of the other core content of a package: the date the numbering and the determination take effect from.</summary>
public sealed record CorePackageInputs(DateOnly FirstFiscalYearStart);

/// <summary>
/// The other core content of a country package (18, 2 rows 1, 2, 6, 7, 10; F-IMPL-39): the chart of accounts with the standard account codes and the account
/// groups, the payment terms, the retention rules, the account roles and the account determinations that name accounts of the chart, and the number series
/// with their assignments. It goes through the command handlers of 07 like the VAT content and is create-only: an object that exists is never changed and is
/// recorded as SKIPPED_EXISTS (18, 7). The VAT_SETTLEMENT role belongs to the VAT apply (it needs the registration), as do the tax codes.
/// Not built: the company settings of the package (no command creates a setting version beyond the one of the company set-up) and the external code
/// mappings (STD_SAFT_OECD, 12, 9.1; no command writes them). Both are reported as NOT_BUILT by the CLI.
/// </summary>
public sealed partial class CountryPackageApplier
{
    public async Task<PackageApplyResult> ApplyCoreAsync(
        Guid tenantId, CompanyInfo company, string packagesDirectory, string packageCode, CorePackageInputs inputs, CancellationToken ct = default)
    {
        string dir = Path.Combine(packagesDirectory, packageCode);
        if (!File.Exists(Path.Combine(dir, "package.json")))
            throw new ProvisioningException("PACKAGE.NOT_FOUND", $"No package {packageCode} in {packagesDirectory}");
        JsonObject manifest = Read(Path.Combine(dir, "package.json"));
        string version = (string)manifest["package_version"]!, state = (string)manifest["state"]!;
        if ((string)manifest["country_code"]! != company.Country)
            throw new ProvisioningException("PACKAGE.COUNTRY_MISMATCH", $"The package {packageCode} is for {manifest["country_code"]}, the company is in {company.Country}");
        string purpose = (string?)await ScalarAsync(tenantId, "select purpose from platform.tenant where tenant_id = @t", ct)
                         ?? throw new ProvisioningException("TENANT.NOT_FOUND", "No such tenant");
        if (purpose == "PRODUCTION")
            throw new ProvisioningException("PACKAGE.SIGNATURE_INVALID", $"The package {packageCode} {version} comes from a directory: a PRODUCTION tenant accepts signed archives only (20, 11), and the apply of the core content from archives is not built");

        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("core|" + inputs.FirstFiscalYearStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)))).ToLowerInvariant()[..8];
        string prefix = $"pkgcore-{company.CompanyId:N}-{packageCode}{version}-{digest}-";
        var items = new List<AppliedItem>();
        string Track<T>(string itemId, string type, CommandResult<T> r)
        {
            string action = Classify(itemId, r);
            items.Add(new AppliedItem(itemId, type, action, action == "CREATED" ? EntityOf(r.Value) : null));
            return action;
        }
        const string Config = "write.config";
        string fromText = inputs.FirstFiscalYearStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        // the chart: every numbered account of the standard, create-only by account number
        JsonObject chart = Read(Path.Combine(dir, "core", "gl_account.json"));
        string defaultFrom = (string?)chart["defaults"]?["valid_from"] ?? "2000-01-01";
        var accounts = new GlAccountCommands(source);
        var accountIds = new Dictionary<string, Guid>();
        foreach (JsonObject a in Objects(chart))
        {
            var fields = Fields(("account_no", (string)a["account_no"]!), ("name", (string)a["name"]!), ("account_type", (string)a["account_type"]!),
                ("open_item_mode", (string)a["open_item_mode"]!), ("tax_code_rule", (string)a["tax_code_rule"]!), ("revalue_flag", (bool?)a["revalue_flag"] ?? false),
                ("valid_from", defaultFrom));
            if (a["account_group"] is { } g) fields["account_group"] = (string)g!;
            if (a["standard_account_code"] is { } s) fields["standard_account_code"] = (string)s!;
            Track((string)a["item_id"]!, "GL_ACCOUNT", await accounts.CreateAsync(tenantId, Context(prefix + (string)a["item_id"]!, Config), new(company.CompanyId, fields), ct));
            if (await ScalarAsync(tenantId, "select account_id from core.gl_account where tenant_id = @t and company_id = '" + company.CompanyId + "'::uuid and account_no = '" + ((string)a["account_no"]!).Replace("'", "''") + "'", ct) is Guid id)
                accountIds[(string)a["ref"]!] = id;
        }

        // payment terms
        var terms = new PaymentTermsCommands(source);
        foreach (JsonObject o in Objects(Read(Path.Combine(dir, "core", "payment_terms.json"))))
        {
            var fields = Fields(("code", (string)o["code"]!), ("description", (string)o["description"]!), ("baseline_rule", (string)o["baseline_rule"]!), ("net_days", (int)o["net_days"]!));
            if (o["discount_days"] is { } dd) fields["discount_days"] = (int)dd!;
            if (o["discount_pct"] is { } dp) fields["discount_pct"] = Dec(dp);
            Track((string)o["item_id"]!, "PAYMENT_TERMS", await terms.CreateAsync(tenantId, Context(prefix + (string)o["item_id"]!, Config), new(fields), ct));
        }

        // the standard unit conversions of the tenant (10, 3.4): the same in every country, so built in (CountryPackageApplier.StandardUnits.cs)
        await ApplyStandardUnitConversionsAsync(tenantId, prefix, items, ct);

        // retention rules: a rule that the company has for the class and country is left as it is (a second one would be a new version)
        JsonObject retention = Read(Path.Combine(dir, "core", "retention_rule.json"));
        JsonObject rd = (JsonObject)retention["defaults"]!;
        var retentionCommands = new RetentionRuleCommands(source);
        foreach (JsonObject o in Objects(retention))
        {
            string recordClass = (string)o["record_class"]!, country = (string?)o["country_code"] ?? (string)rd["country_code"]!;
            if (await ScalarAsync(tenantId, "select 1 from core.retention_rule where tenant_id = @t and company_id = '" + company.CompanyId + "'::uuid and record_class = '" + recordClass + "' and country_code = '" + country + "' limit 1", ct) is not null)
            {
                items.Add(new AppliedItem((string)o["item_id"]!, "RETENTION_RULE", "SKIPPED_EXISTS"));
                continue;
            }
            var r = await retentionCommands.CreateVersionAsync(tenantId, Context(prefix + (string)o["item_id"]!, RetentionRules.Permission),
                new CreateRetentionRuleVersionRequest(company.CompanyId, recordClass, country, (int?)o["retention_years"] ?? (int)rd["retention_years"]!,
                    (string?)o["start_event"] ?? (string)rd["start_event"]!, (string?)o["legal_basis"] ?? (string?)rd["legal_basis"], null), ct);
            Track((string)o["item_id"]!, "RETENTION_RULE", r);
        }

        // roles: one assignment per role code; the settlement role needs the VAT registration and is the VAT apply's
        var assigner = new AccountRoleAssigner(source);
        foreach (JsonObject o in Objects(Read(Path.Combine(dir, "core", "account_role_assignment.json"))))
        {
            string role = (string)o["role_code"]!;
            if (role == "VAT_SETTLEMENT") continue;
            if (!accountIds.TryGetValue((string)o["account"]!, out Guid accountId))
                throw new ProvisioningException("PACKAGE.REFERENCE_UNRESOLVED", $"{(string)o["item_id"]!}: the chart has no account {(string)o["account"]!}");
            if (await ScalarAsync(tenantId, "select 1 from core.account_role_assignment where tenant_id = @t and company_id = '" + company.CompanyId + "'::uuid and role_code = '" + role + "' limit 1", ct) is not null)
            {
                items.Add(new AppliedItem((string)o["item_id"]!, "ACCOUNT_ROLE_ASSIGNMENT", "SKIPPED_EXISTS"));
                continue;
            }
            Track((string)o["item_id"]!, "ACCOUNT_ROLE_ASSIGNMENT",
                await assigner.AssignAsync(tenantId, Context(prefix + (string)o["item_id"]!, Config), new AssignAccountRoleRequest(company.CompanyId, role, accountId, (string?)o["currency_code"]), ct));
        }

        // account determination: one catch-all rule per role; a company that has a rule of the role and priority keeps it
        var determinations = new AccountDeterminationCommands(source);
        foreach (JsonObject o in Objects(Read(Path.Combine(dir, "core", "account_determination.json"))))
        {
            string role = (string)o["role_code"]!;
            int priority = (int)o["priority"]!;
            if (!accountIds.TryGetValue((string)o["account"]!, out Guid accountId))
                throw new ProvisioningException("PACKAGE.REFERENCE_UNRESOLVED", $"{(string)o["item_id"]!}: the chart has no account {(string)o["account"]!}");
            if (await ScalarAsync(tenantId, "select 1 from core.account_determination where tenant_id = @t and company_id = '" + company.CompanyId + "'::uuid and role_code = '" + role + "' and priority = " + priority.ToString(CultureInfo.InvariantCulture) + " limit 1", ct) is not null)
            {
                items.Add(new AppliedItem((string)o["item_id"]!, "ACCOUNT_DETERMINATION", "SKIPPED_EXISTS"));
                continue;
            }
            var fields = Fields(("role_code", role), ("valid_from", fromText), ("priority", priority), ("account_id", accountId));
            Track((string)o["item_id"]!, "ACCOUNT_DETERMINATION", await determinations.CreateAsync(tenantId, Context(prefix + (string)o["item_id"]!, Config), new(company.CompanyId, fields), ct));
        }

        // number series and assignments (04): a series or an assignment that the company has stays as it is
        JsonObject numbering = Read(Path.Combine(dir, "core", "number_series.json"));
        var seriesIds = new Dictionary<string, Guid>();
        foreach (JsonObject s in ((JsonArray)numbering["series"]!).Select(x => (JsonObject)x!))
        {
            string code = (string)s["series_code"]!;
            if (await ScalarAsync(tenantId, "select series_id from core.number_series where tenant_id = @t and company_id = '" + company.CompanyId + "'::uuid and series_code = '" + code.Replace("'", "''") + "'", ct) is Guid existing)
            {
                seriesIds[(string)s["ref"]!] = existing;
                items.Add(new AppliedItem((string)s["item_id"]!, "NUMBER_SERIES", "SKIPPED_EXISTS"));
                continue;
            }
            Guid id = Guid.NewGuid();
            await ExecuteAsync(tenantId,
                "insert into core.number_series (tenant_id, company_id, series_id, series_code, description, prefix, include_fiscal_year, separator, number_length, start_number, is_legal) " +
                "values (@t, @c, @id, @code, @d, @p, @fy, @sep, @len, @start, @legal)", ct,
                ("c", company.CompanyId), ("id", id), ("code", code), ("d", (string)s["description"]!), ("p", (string)s["prefix"]!), ("fy", (bool)s["include_fiscal_year"]!),
                ("sep", (string)s["separator"]!), ("len", (int)s["number_length"]!), ("start", (int)s["start_number"]!), ("legal", (bool)s["is_legal"]!));
            seriesIds[(string)s["ref"]!] = id;
            items.Add(new AppliedItem((string)s["item_id"]!, "NUMBER_SERIES", "CREATED", id.ToString("D")));
        }
        foreach (JsonObject a in ((JsonArray)numbering["assignments"]!).Select(x => (JsonObject)x!))
        {
            string type = (string)a["document_type"]!;
            if (!seriesIds.TryGetValue((string)a["series"]!, out Guid seriesId))
                throw new ProvisioningException("PACKAGE.REFERENCE_UNRESOLVED", $"{(string)a["item_id"]!}: the package has no series {(string)a["series"]!}");
            if (await ScalarAsync(tenantId, "select 1 from core.number_series_assignment where tenant_id = @t and company_id = '" + company.CompanyId + "'::uuid and document_type = '" + type.Replace("'", "''") + "' limit 1", ct) is not null)
            {
                items.Add(new AppliedItem((string)a["item_id"]!, "NUMBER_SERIES_ASSIGNMENT", "SKIPPED_EXISTS"));
                continue;
            }
            await ExecuteAsync(tenantId,
                "insert into core.number_series_assignment (tenant_id, company_id, document_type, series_id, effective_from, created_by) values (@t, @c, @ty, @s, @from, @by)", ct,
                ("c", company.CompanyId), ("ty", type), ("s", seriesId), ("from", inputs.FirstFiscalYearStart), ("by", Actor));
            items.Add(new AppliedItem((string)a["item_id"]!, "NUMBER_SERIES_ASSIGNMENT", "CREATED", seriesId.ToString("D")));
        }

        // the company setting (07, 5.5): the e-invoice rule set of the package. A company that has one keeps it. Otherwise the current version gets it when it starts at or after the first fiscal year (it was
        // never in force for an earlier document), else a new version from the first fiscal year copies the current one and adds it. The other columns of the package are platform defaults and are not applied.
        foreach (JsonObject o in Objects(Read(Path.Combine(dir, "core", "company_setting_version.json"))))
        {
            string? ruleSet = (string?)o["einvoice_rule_set"];
            string itemId = (string)o["item_id"]!;
            string where = "tenant_id = @t and company_id = '" + company.CompanyId + "'::uuid";
            if (ruleSet is null || await ScalarAsync(tenantId, "select einvoice_rule_set from core.company_setting_version where " + where + " order by effective_from desc limit 1", ct) is string)
            {
                items.Add(new AppliedItem(itemId, "COMPANY_SETTING_VERSION", "SKIPPED_EXISTS"));
                continue;
            }
            var from = new DateTime(inputs.FirstFiscalYearStart.Year, inputs.FirstFiscalYearStart.Month, inputs.FirstFiscalYearStart.Day, 0, 0, 0, DateTimeKind.Utc);
            if (await ScalarAsync(tenantId, "select effective_from from core.company_setting_version where " + where + " order by effective_from desc limit 1", ct) is not DateTime current)
                throw new ProvisioningException("PACKAGE.REFERENCE_UNRESOLVED", $"{itemId}: the company has no setting version");
            if (current >= from)
                await ExecuteAsync(tenantId, "update core.company_setting_version set einvoice_rule_set = @rs where " + where + " and effective_from = @cur and einvoice_rule_set is null", ct, ("rs", ruleSet), ("cur", current));
            else
                await ExecuteAsync(tenantId,
                    "insert into core.company_setting_version (tenant_id, company_id, effective_from, tax_rounding_mode, tax_amount_tolerance, rate_override_tolerance_pct, soft_close_requires_reason, einvoice_rule_set) " +
                    "select tenant_id, company_id, @from, tax_rounding_mode, tax_amount_tolerance, rate_override_tolerance_pct, soft_close_requires_reason, @rs from core.company_setting_version where " + where + " and effective_from = @cur", ct,
                    ("from", from), ("rs", ruleSet), ("cur", current));
            items.Add(new AppliedItem(itemId, "COMPANY_SETTING_VERSION", "CREATED"));
        }

        // the record of the apply (18, 7.1), scope CORE
        string manifestDigest = ManifestDigest(dir);
        Guid appliedId = Guid.NewGuid();
        await ExecuteAsync(tenantId,
            "insert into core.applied_config_package (tenant_id, applied_id, company_id, package_code, package_version, country_code, kind, state, manifest_digest, inputs_digest, requires_snapshot, " +
            "scope, item_count, created_count, applied_by) values (@t, @id, @c, @code, @v, @cty, @kind, @state, @md, @idg, '', 'CORE', @n, @created, @by)", ct,
            ("id", appliedId), ("c", company.CompanyId), ("code", packageCode), ("v", version), ("cty", company.Country), ("kind", (string)manifest["kind"]!), ("state", state),
            ("md", manifestDigest), ("idg", digest), ("n", items.Count), ("created", items.Count(i => i.Action == "CREATED")), ("by", Actor));
        for (int n = 0; n < items.Count; n++)
            await ExecuteAsync(tenantId,
                "insert into core.applied_config_package_item (tenant_id, applied_id, item_no, item_id, entity_type, entity_id, action) values (@t, @id, @n, @item, @type, @eid, @action)", ct,
                ("id", appliedId), ("n", n + 1), ("item", items[n].ItemId), ("type", items[n].EntityType), ("eid", (object?)items[n].EntityId ?? DBNull.Value), ("action", items[n].Action));
        return new PackageApplyResult(packageCode, version, state, items, appliedId);
    }
}
