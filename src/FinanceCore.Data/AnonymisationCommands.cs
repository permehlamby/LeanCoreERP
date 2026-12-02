using System.Globalization;
using System.Text.Json;
using FinanceCore.Core.Commands;
using FinanceCore.Core.Retention;
using Npgsql;
using NpgsqlTypes;
using static FinanceCore.Data.MasterSupport;

namespace FinanceCore.Data;

/// <summary>
/// anonymisation:run, target A (12, 4.3 A, 4.5): the personal fields of the document legal snapshots and of the order address snapshots whose retention date has passed are
/// overwritten, unless an active legal hold covers the snapshot (4.4). Permission retention.manage, role cmd_retention. A DRY_RUN writes the run record, its items and the audit
/// event and changes no data. Every change is logged with the reason SYSTEM (field names, no values, 4.3) and is an audit event. The run is idempotent by its key, which is
/// unique per tenant on the run record: the retention role has no command log. Partners (target B) are not part of the run yet.
/// </summary>
public sealed class AnonymisationCommands(NpgsqlDataSource source)
{
    private const string Marker = "ANONYMISED";

    private static CommandResult<AnonymisationRunResult> Reject(CommandError e) => CommandResult<AnonymisationRunResult>.Rejected([e]);

    public Task<CommandResult<AnonymisationRunResult>> RunAsync(Guid tenantId, CommandContext ctx, AnonymisationRunRequest req, CancellationToken ct = default) =>
        RunAsync(tenantId, ctx, req, "REQUESTED", DateOnly.FromDateTime(DateTime.UtcNow), ct);

    /// <summary>`today` is a parameter so that a test can age the records, and so that a scheduled run of one day uses one date.</summary>
    public Task<CommandResult<AnonymisationRunResult>> RunAsync(Guid tenantId, CommandContext ctx, AnonymisationRunRequest req, string runType, DateOnly today, CancellationToken ct = default)
    {
        if (!ctx.Permissions.Contains(Anonymisation.Permission))
            return Task.FromResult(Reject(Error("AUTH.PERMISSION_MISSING", "P0", "", ("permission", Anonymisation.Permission))));
        var errors = ValidateContext(ctx);
        string mode = Anonymisation.ModeOf(req);
        if (!Anonymisation.Modes.Contains(mode)) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/mode", ("allowed_values", Anonymisation.Modes)));
        if (req.CompanyId == Guid.Empty) errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/company_id", ("reason", "an id cannot be empty")));
        if (req.RecordClasses is { } rc && (rc.Count == 0 || rc.Any(c => !Anonymisation.SnapshotClasses.Contains(c))))
            errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", "/record_classes", ("allowed_values", Anonymisation.SnapshotClasses)));
        if (errors.Count > 0) return Task.FromResult(CommandResult<AnonymisationRunResult>.Rejected(errors));

        string scope = Anonymisation.ScopeJson(req);
        string[] classes = Anonymisation.ClassesOf(req);
        return MasterSupport.RunAsync(async () =>
        {
            await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Retention, ct: ct);

            // an earlier run with this key: the same request replays, another one is a reuse of the key
            await using (var cmd = tx.Command(
                "select run_id, run_type, mode, status, scope::text, snapshots_anonymised, skipped_hold, failed, partners_anonymised, skipped_retention, skipped_open_items, (select count(*) from core.anonymisation_run_item a where a.tenant_id = r.tenant_id and a.run_id = r.run_id and a.outcome = 'SKIPPED_ACTIVE'), (select count(*) from core.anonymisation_run_item q where q.tenant_id = r.tenant_id and q.run_id = r.run_id and q.outcome = 'SKIPPED_REQUEST'), (select count(*) from core.anonymisation_run_item i where i.tenant_id = r.tenant_id and i.run_id = r.run_id) " +
                "from core.anonymisation_run r where tenant_id = @t and idempotency_key = @k"))
            {
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("k", ctx.IdempotencyKey);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                if (await r.ReadAsync(ct))
                {
                    using var a = JsonDocument.Parse(r.GetString(4)); using var b = JsonDocument.Parse(scope);
                    if (r.GetString(2) != mode || !SameScope(a.RootElement, b.RootElement))
                        return Reject(Error("IDEMPOTENCY.KEY_REUSED_DIFFERENT_REQUEST", "P1", "idempotency_key"));
                    return CommandResult<AnonymisationRunResult>.Ok(
                        new AnonymisationRunResult(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(5), r.GetInt32(6), r.GetInt32(7), (int)r.GetInt64(13), false,
                            r.GetInt32(8), r.GetInt32(9), r.GetInt32(10), (int)r.GetInt64(11), (int)r.GetInt64(12)),
                        Guid.Empty, replay: true);
                }
            }
            if (req.CompanyId is { } c && !await ExistsAsync(tx, "select 1 from core.company where tenant_id = @t and company_id = @c", tenantId, ("c", c)))
                return Reject(Error("COMPANY.NOT_FOUND", "P2", "/company_id"));

            Guid runId = Guid.NewGuid();
            DateTime started = Micro(DateTime.UtcNow);
            await using (var cmd = tx.Command(
                "insert into core.anonymisation_run (tenant_id, run_id, run_type, mode, scope, idempotency_key, requested_by, correlation_id, started_at) values (@t, @r, @rt, @m, @s::jsonb, @k, @by, @corr, @at)"))
            {
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("r", runId); cmd.Parameters.AddWithValue("rt", runType); cmd.Parameters.AddWithValue("m", mode);
                cmd.Parameters.AddWithValue("s", scope); cmd.Parameters.AddWithValue("k", ctx.IdempotencyKey); cmd.Parameters.AddWithValue("by", ctx.Actor);
                cmd.Parameters.AddWithValue("corr", ctx.CorrelationId);
                cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = started });
                await cmd.ExecuteNonQueryAsync(ct);
            }

            var state = new RunState(tx, tenantId, ctx, runId, mode == "EXECUTE", Micro(DateTime.UtcNow)) { Fingerprint = Anonymisation.Fingerprint(req) };
            bool more = false;
            if (classes.Contains("LEGAL_SNAPSHOT")) more |= await LegalSnapshotsAsync(state, req.CompanyId, today, ct);
            if (classes.Contains("ADDRESS_SNAPSHOT")) more |= await AddressSnapshotsAsync(state, req.CompanyId, today, ct);
            if (classes.Contains("PARTNER")) more |= await PartnersAsync(state, req.CompanyId, today, ct);

            DateTime done = Micro(DateTime.UtcNow);
            await using (var cmd = tx.Command(
                "update core.anonymisation_run set status = 'COMPLETE', completed_at = @at, snapshots_anonymised = @a, skipped_hold = @h, partners_anonymised = @p, skipped_retention = @sr, skipped_open_items = @so where tenant_id = @t and run_id = @r"))
            {
                cmd.Parameters.AddWithValue("p", state.Partners); cmd.Parameters.AddWithValue("sr", state.SkippedRetention); cmd.Parameters.AddWithValue("so", state.SkippedOpen);
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("r", runId); cmd.Parameters.AddWithValue("a", state.Anonymised); cmd.Parameters.AddWithValue("h", state.Held);
                cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = done });
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await CommandSupport.WriteOutboxAsync(tx, tenantId, req.CompanyId, ctx, Anonymisation.AppliedEvent, "ANONYMISATION_RUN", runId.ToString("D"), mode == "EXECUTE" ? "EXECUTED" : "DRY_RUN", done,
                isAudit: true, null, JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["run_type"] = runType, ["mode"] = mode, ["snapshots_anonymised"] = state.Anonymised, ["skipped_hold"] = state.Held, ["items"] = state.Items - 1
                }), ct);
            await tx.CommitAsync(ct);
            return CommandResult<AnonymisationRunResult>.Ok(
                new AnonymisationRunResult(runId, runType, mode, "COMPLETE", state.Anonymised, state.Held, 0, state.Items - 1, more, state.Partners, state.SkippedRetention, state.SkippedOpen, state.SkippedActive, state.SkippedRequest), Guid.Empty);
        });
    }

    private static bool SameScope(JsonElement a, JsonElement b) =>
        a.GetProperty("company_id").ToString() == b.GetProperty("company_id").ToString()
        && string.Join(',', a.GetProperty("record_classes").EnumerateArray().Select(x => x.GetString())) == string.Join(',', b.GetProperty("record_classes").EnumerateArray().Select(x => x.GetString()));

    private static DateTime Micro(DateTime n) => new(n.Ticks - n.Ticks % 10, DateTimeKind.Utc);

    private sealed class RunState(TenantTransaction tx, Guid tenantId, CommandContext ctx, Guid runId, bool execute, DateTime at)
    {
        public TenantTransaction Tx { get; } = tx;
        public Guid TenantId { get; } = tenantId;
        public CommandContext Ctx { get; } = ctx;
        public Guid RunId { get; } = runId;
        public bool Execute { get; } = execute;
        public DateTime At { get; } = at;
        public int Items { get; set; } = 1;
        public int Anonymised { get; set; }
        public int Held { get; set; }
        public int Partners { get; set; }
        public int SkippedRetention { get; set; }
        public int SkippedOpen { get; set; }
        public int SkippedActive { get; set; }
        public int SkippedRequest { get; set; }
        public byte[] Fingerprint { get; init; } = [];
        /// <summary>The command log row of the run, written when the first partner is anonymised: the master change log refers to it.</summary>
        public Guid? LogId { get; set; }
    }

    private const string HoldFilter =
        "exists (select 1 from core.legal_hold h where h.tenant_id = @t and h.status = 'ACTIVE' and (h.scope = 'TENANT' or (h.scope = 'COMPANY' and h.company_id = s.company_id) or {0}))";

    // ---------------------------------------------------------------------------------------------------------
    private static async Task<bool> LegalSnapshotsAsync(RunState st, Guid? company, DateOnly today, CancellationToken ct)
    {
        string held = string.Format(CultureInfo.InvariantCulture, HoldFilter,
            "(h.scope = 'PARTNER' and h.partner_id = s.partner_id) or (h.scope = 'DOCUMENT_SET' and exists (select 1 from core.legal_hold_document d where d.tenant_id = h.tenant_id and d.hold_id = h.hold_id and d.company_id = s.company_id and d.document_id = s.document_id))");
        var rows = new List<(Guid Company, Guid Doc, bool Held, string[] Fields)>();
        await using (var cmd = st.Tx.Command(
            $"select s.company_id, s.document_id, {held} as held, " +
            "array_remove(array[case when s.legal_name is not null then 'legal_name' end, case when s.address_line_1 is not null then 'address_line_1' end, case when s.address_line_2 is not null then 'address_line_2' end, " +
            "case when s.postal_code is not null then 'postal_code' end, case when s.city is not null then 'city' end, case when s.partner_vat_id is not null then 'partner_vat_id' end, " +
            "case when s.electronic_address is not null then 'electronic_address' end, case when s.electronic_address_scheme is not null then 'electronic_address_scheme' end, " +
            "case when s.legal_registration_id is not null then 'legal_registration_id' end], null) as fields " +
            "from core.document_legal_snapshot s where s.tenant_id = @t and s.anonymised_at is null and s.retention_until < @today and (@c::uuid is null or s.company_id = @c) " +
            "and (s.legal_name is not null or s.address_line_1 is not null or s.address_line_2 is not null or s.postal_code is not null or s.city is not null or s.partner_vat_id is not null " +
            "or s.electronic_address is not null or s.electronic_address_scheme is not null or s.legal_registration_id is not null) " +
            $"order by s.company_id, s.document_id limit {Anonymisation.MaxCandidatesPerClass + 1}"))
        {
            cmd.Parameters.AddWithValue("t", st.TenantId); cmd.Parameters.AddWithValue("today", today);
            cmd.Parameters.Add(new NpgsqlParameter("c", NpgsqlDbType.Uuid) { Value = (object?)company ?? DBNull.Value });
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) rows.Add((r.GetGuid(0), r.GetGuid(1), r.GetBoolean(2), (string[])r.GetValue(3)));
        }
        bool more = rows.Count > Anonymisation.MaxCandidatesPerClass;
        foreach (var row in rows.Take(Anonymisation.MaxCandidatesPerClass))
        {
            string key = $"{row.Company:D}/{row.Doc:D}";
            if (row.Held) { await ItemAsync(st, "LEGAL_SNAPSHOT", key, row.Company, Groups(row.Fields), "SKIPPED_HOLD", "LEGAL_HOLD", ct); st.Held++; continue; }
            if (st.Execute)
            {
                await using (var cmd = st.Tx.Command(
                    "update core.document_legal_snapshot set legal_name = null, address_line_1 = null, address_line_2 = null, postal_code = null, city = null, partner_vat_id = null, " +
                    "electronic_address = null, electronic_address_scheme = null, legal_registration_id = null, anonymised_at = @at where tenant_id = @t and company_id = @c and document_id = @d"))
                {
                    cmd.Parameters.AddWithValue("t", st.TenantId); cmd.Parameters.AddWithValue("c", row.Company); cmd.Parameters.AddWithValue("d", row.Doc);
                    cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = st.At });
                    await cmd.ExecuteNonQueryAsync(ct);
                }
                Guid changeSet = Guid.NewGuid();
                foreach (string field in row.Fields)
                {
                    await using var log = st.Tx.Command(
                        "insert into core.change_log (tenant_id, change_set_id, company_id, entity_type, document_id, field_name, value_type, old_value, new_value, lock_class, period_status, reason_code, reason_text, changed_by, changed_at, correlation_id, idempotency_key) " +
                        "values (@t, @cs, @c, 'LEGAL_SNAPSHOT', @d, @f, 'TEXT', null, @m, 'L1*', 'NONE', 'SYSTEM', @rt, @by, @at, @corr, @k)");
                    log.Parameters.AddWithValue("t", st.TenantId); log.Parameters.AddWithValue("cs", changeSet); log.Parameters.AddWithValue("c", row.Company); log.Parameters.AddWithValue("d", row.Doc);
                    log.Parameters.AddWithValue("f", field); log.Parameters.AddWithValue("m", Marker); log.Parameters.AddWithValue("rt", "anonymisation run " + st.RunId.ToString("D"));
                    log.Parameters.AddWithValue("by", st.Ctx.Actor); log.Parameters.AddWithValue("corr", st.Ctx.CorrelationId); log.Parameters.AddWithValue("k", st.Ctx.IdempotencyKey);
                    log.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = st.At });
                    await log.ExecuteNonQueryAsync(ct);
                }
                await EventAsync(st, "LEGAL_SNAPSHOT", key, row.Company, ct);
            }
            await ItemAsync(st, "LEGAL_SNAPSHOT", key, row.Company, Groups(row.Fields), "ANONYMISED", null, ct);
            st.Anonymised++;
        }
        return more;
    }

    // ---------------------------------------------------------------------------------------------------------
    private static async Task<bool> AddressSnapshotsAsync(RunState st, Guid? company, DateOnly today, CancellationToken ct)
    {
        string held = string.Format(CultureInfo.InvariantCulture, HoldFilter,
            "(h.scope = 'PARTNER' and h.partner_id = coalesce((select o.customer_partner_id from core.sales_order o where o.tenant_id = s.tenant_id and o.company_id = s.company_id and o.sales_order_id = s.order_id and s.order_kind = 'SALES'), " +
            "(select o.supplier_partner_id from core.purchase_order o where o.tenant_id = s.tenant_id and o.company_id = s.company_id and o.purchase_order_id = s.order_id and s.order_kind = 'PURCHASE')))");
        var rows = new List<(Guid Company, string Kind, Guid Order, string Role, bool Held, string[] Fields)>();
        await using (var cmd = st.Tx.Command(
            $"select s.company_id, s.order_kind, s.order_id, s.address_role, {held} as held, " +
            "array_remove(array[case when s.name is not null then 'name' end, case when s.address_line_1 is not null then 'address_line_1' end, case when s.address_line_2 is not null then 'address_line_2' end, " +
            "case when s.postal_code is not null then 'postal_code' end, case when s.city is not null then 'city' end, case when s.contact_reference is not null then 'contact_reference' end], null) as fields " +
            "from core.order_address_snapshot s where s.tenant_id = @t and s.anonymised_at is null and s.retention_until is not null and s.retention_until < @today and (@c::uuid is null or s.company_id = @c) " +
            "and (s.name is not null or s.address_line_1 is not null or s.address_line_2 is not null or s.postal_code is not null or s.city is not null or s.contact_reference is not null) " +
            $"order by s.company_id, s.order_kind, s.order_id, s.address_role limit {Anonymisation.MaxCandidatesPerClass + 1}"))
        {
            cmd.Parameters.AddWithValue("t", st.TenantId); cmd.Parameters.AddWithValue("today", today);
            cmd.Parameters.Add(new NpgsqlParameter("c", NpgsqlDbType.Uuid) { Value = (object?)company ?? DBNull.Value });
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) rows.Add((r.GetGuid(0), r.GetString(1), r.GetGuid(2), r.GetString(3), r.GetBoolean(4), (string[])r.GetValue(5)));
        }
        bool more = rows.Count > Anonymisation.MaxCandidatesPerClass;
        foreach (var row in rows.Take(Anonymisation.MaxCandidatesPerClass))
        {
            string key = $"{row.Kind}/{row.Order:D}/{row.Role}";
            if (row.Held) { await ItemAsync(st, "ADDRESS_SNAPSHOT", key, row.Company, Groups(row.Fields), "SKIPPED_HOLD", "LEGAL_HOLD", ct); st.Held++; continue; }
            if (st.Execute)
            {
                await using (var cmd = st.Tx.Command(
                    "update core.order_address_snapshot set name = null, address_line_1 = null, address_line_2 = null, postal_code = null, city = null, contact_reference = null, anonymised_at = @at " +
                    "where tenant_id = @t and company_id = @c and order_kind = @k and order_id = @o and address_role = @ro"))
                {
                    cmd.Parameters.AddWithValue("t", st.TenantId); cmd.Parameters.AddWithValue("c", row.Company); cmd.Parameters.AddWithValue("k", row.Kind);
                    cmd.Parameters.AddWithValue("o", row.Order); cmd.Parameters.AddWithValue("ro", row.Role);
                    cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = st.At });
                    await cmd.ExecuteNonQueryAsync(ct);
                }
                Guid changeSet = Guid.NewGuid();
                foreach (string field in row.Fields)
                {
                    await using var log = st.Tx.Command(
                        "insert into core.order_change_log (tenant_id, change_set_id, company_id, entity_type, order_kind, order_id, address_role, field_name, value_type, old_value, new_value, reason_code, changed_by, changed_at, correlation_id, idempotency_key) " +
                        "values (@t, @cs, @c, 'ORDER_ADDRESS_SNAPSHOT', @k, @o, @ro, @f, 'TEXT', null, @m, 'SYSTEM', @by, @at, @corr, @ik)");
                    log.Parameters.AddWithValue("t", st.TenantId); log.Parameters.AddWithValue("cs", changeSet); log.Parameters.AddWithValue("c", row.Company);
                    log.Parameters.AddWithValue("k", row.Kind); log.Parameters.AddWithValue("o", row.Order); log.Parameters.AddWithValue("ro", row.Role);
                    log.Parameters.AddWithValue("f", field); log.Parameters.AddWithValue("m", Marker);
                    log.Parameters.AddWithValue("by", st.Ctx.Actor); log.Parameters.AddWithValue("corr", st.Ctx.CorrelationId); log.Parameters.AddWithValue("ik", st.Ctx.IdempotencyKey);
                    log.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = st.At });
                    await log.ExecuteNonQueryAsync(ct);
                }
                await EventAsync(st, "ADDRESS_SNAPSHOT", key, row.Company, ct);
            }
            await ItemAsync(st, "ADDRESS_SNAPSHOT", key, row.Company, Groups(row.Fields), "ANONYMISED", null, ct);
            st.Anonymised++;
        }
        return more;
    }

    // ---------------------------------------------------------------------------------------------------------
    // Target B (12, 4.3 B). A candidate is a BLOCKED partner, or an ACTIVE one whose stored maximum has passed (reported as SKIPPED_ACTIVE: listing every active partner would bury the report).
    // Order: active, recomputed retention, hold, open items and orders. Not checked yet: data subject requests (not built) and uninvoiced deliveries and receipts (an open order line stands for them).
    private const string PartnerCompanies =
        "select r.company_id from core.partner_company_relation r where r.tenant_id = p.tenant_id and r.partner_id = p.partner_id " +
        "union select s.company_id from core.document_legal_snapshot s where s.tenant_id = p.tenant_id and s.partner_id = p.partner_id " +
        "union select o.company_id from core.sales_order o where o.tenant_id = p.tenant_id and o.customer_partner_id = p.partner_id " +
        "union select o.company_id from core.purchase_order o where o.tenant_id = p.tenant_id and o.supplier_partner_id = p.partner_id";

    private static async Task<bool> PartnersAsync(RunState st, Guid? company, DateOnly today, CancellationToken ct)
    {
        var rows = new List<(Guid Partner, string Status, string Kind, DateOnly? Stored, DateOnly? Recomputed, bool Held, bool Open, bool Request)>();
        await using (var cmd = st.Tx.Command(
            "select p.partner_id, p.status, p.partner_kind, p.retention_until, " +
            "greatest(p.retention_floor, " +
            " (select max(s.retention_until) from core.document_legal_snapshot s where s.tenant_id = p.tenant_id and s.partner_id = p.partner_id), " +
            " (select max(a.retention_until) from core.order_address_snapshot a where a.tenant_id = p.tenant_id and (" +
            "   (a.order_kind = 'SALES' and exists (select 1 from core.sales_order o where o.tenant_id = a.tenant_id and o.company_id = a.company_id and o.sales_order_id = a.order_id and o.customer_partner_id = p.partner_id)) or " +
            "   (a.order_kind = 'PURCHASE' and exists (select 1 from core.purchase_order o where o.tenant_id = a.tenant_id and o.company_id = a.company_id and o.purchase_order_id = a.order_id and o.supplier_partner_id = p.partner_id))))) as recomputed, " +
            "exists (select 1 from core.legal_hold h where h.tenant_id = p.tenant_id and h.status = 'ACTIVE' and (h.scope = 'TENANT' or (h.scope = 'PARTNER' and h.partner_id = p.partner_id) or " +
            $"  (h.scope = 'COMPANY' and h.company_id in ({PartnerCompanies})))) as held, " +
            "(exists (select 1 from core.journal_line_open_item i where i.tenant_id = p.tenant_id and i.partner_id = p.partner_id and i.clearing_status <> 'CLEARED') " +
            " or exists (select 1 from core.sales_order o join core.sales_order_line l on l.tenant_id = o.tenant_id and l.company_id = o.company_id and l.sales_order_id = o.sales_order_id " +
            "            where o.tenant_id = p.tenant_id and o.customer_partner_id = p.partner_id and l.line_status = 'OPEN') " +
            " or exists (select 1 from core.purchase_order o join core.purchase_order_line l on l.tenant_id = o.tenant_id and l.company_id = o.company_id and l.purchase_order_id = o.purchase_order_id " +
            "            where o.tenant_id = p.tenant_id and o.supplier_partner_id = p.partner_id and l.line_status = 'OPEN')) as open_items, " +
            "exists (select 1 from core.data_subject_request d where d.tenant_id = p.tenant_id and d.partner_id = p.partner_id and d.status in ('RECEIVED', 'IN_PROGRESS') and d.request_type <> 'ERASURE') as blocked_request " +
            "from core.business_partner p where p.tenant_id = @t and p.status <> 'ANONYMISED' " +
            "and (p.status = 'BLOCKED' or (p.retention_until is not null and p.retention_until < @today)) " +
            "and (@c::uuid is null or exists (select 1 from core.partner_company_relation r where r.tenant_id = p.tenant_id and r.partner_id = p.partner_id and r.company_id = @c)) " +
            $"order by p.partner_id limit {Anonymisation.MaxCandidatesPerClass + 1}"))
        {
            cmd.Parameters.AddWithValue("t", st.TenantId); cmd.Parameters.AddWithValue("today", today);
            cmd.Parameters.Add(new NpgsqlParameter("c", NpgsqlDbType.Uuid) { Value = (object?)company ?? DBNull.Value });
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                rows.Add((r.GetGuid(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetFieldValue<DateOnly>(3), r.IsDBNull(4) ? null : r.GetFieldValue<DateOnly>(4), r.GetBoolean(5), r.GetBoolean(6), r.GetBoolean(7)));
        }
        bool more = rows.Count > Anonymisation.MaxCandidatesPerClass;
        foreach (var row in rows.Take(Anonymisation.MaxCandidatesPerClass))
        {
            string key = row.Partner.ToString("D");
            string[] groups = row.Kind == "PERSON" ? ["PII_ADDRESS", "PII_CONTACT", "PII_CREDIT", "PII_IDENTITY"] : ["PII_ADDRESS", "PII_CONTACT", "PII_IDENTITY"];
            if (row.Status == "ACTIVE") { await ItemAsync(st, "PARTNER", key, null, groups, "SKIPPED_ACTIVE", "PARTNER_ACTIVE", ct); st.SkippedActive++; continue; }

            // the stored maximum is corrected to the recomputed one before it is used (Q17). A dry run reports and corrects nothing.
            if (row.Recomputed != row.Stored && st.Execute)
            {
                await using (var cmd = st.Tx.Command("update core.business_partner set retention_until = @d, row_version = row_version + 1, updated_at = @at, updated_by = @by where tenant_id = @t and partner_id = @p"))
                {
                    cmd.Parameters.AddWithValue("t", st.TenantId); cmd.Parameters.AddWithValue("p", row.Partner); cmd.Parameters.AddWithValue("by", st.Ctx.Actor);
                    cmd.Parameters.Add(new NpgsqlParameter("d", NpgsqlDbType.Date) { Value = row.Recomputed is { } d ? d : DBNull.Value });
                    cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = st.At });
                    await cmd.ExecuteNonQueryAsync(ct);
                }
                await CommandSupport.WriteOutboxAsync(st.Tx, st.TenantId, null, st.Ctx, Anonymisation.RecomputedEvent, "PARTNER", key, "RECOMPUTED", st.At, isAudit: true, null,
                    JsonSerializer.Serialize(new Dictionary<string, object?> { ["entity_type"] = "PARTNER", ["run_id"] = st.RunId.ToString("D") }), ct);
            }
            if (row.Recomputed is { } until && until >= today) { await ItemAsync(st, "PARTNER", key, null, groups, "SKIPPED_RETENTION", "RETENTION_NOT_PASSED", ct); st.SkippedRetention++; continue; }
            if (row.Held) { await ItemAsync(st, "PARTNER", key, null, groups, "SKIPPED_HOLD", "LEGAL_HOLD", ct); st.Held++; continue; }
            if (row.Open) { await ItemAsync(st, "PARTNER", key, null, groups, "SKIPPED_OPEN_ITEMS", "OPEN_ITEMS_OR_ORDERS", ct); st.SkippedOpen++; continue; }
            if (row.Request) { await ItemAsync(st, "PARTNER", key, null, groups, "SKIPPED_REQUEST", "DATA_SUBJECT_REQUEST_OPEN", ct); st.SkippedRequest++; continue; }

            if (st.Execute) await AnonymisePartnerAsync(st, row.Partner, row.Kind == "PERSON", ct);
            await ItemAsync(st, "PARTNER", key, null, groups, "ANONYMISED", null, ct);
            st.Partners++;
        }
        return more;
    }

    private static async Task AnonymisePartnerAsync(RunState st, Guid partner, bool person, CancellationToken ct)
    {
        if (st.LogId is null)
        {
            st.LogId = Guid.NewGuid();
            await CommandSupport.WriteLogAsync(st.Tx, st.TenantId, null, st.Ctx, Anonymisation.RunCommand, st.Fingerprint, "ANONYMISATION_RUN", st.RunId, st.LogId.Value, ct);
        }
        await using (var cmd = st.Tx.Command(
            "update core.business_partner_pii set legal_name = @m, trade_name = null, address_line_1 = null, address_line_2 = null, postal_code = null, city = null, email = null, phone = null, " +
            "contact_person = null, electronic_address = null, electronic_address_scheme = null, legal_registration_id = null, row_version = row_version + 1, updated_at = @at, updated_by = @by " +
            "where tenant_id = @t and partner_id = @p"))
        {
            cmd.Parameters.AddWithValue("t", st.TenantId); cmd.Parameters.AddWithValue("p", partner); cmd.Parameters.AddWithValue("m", Marker); cmd.Parameters.AddWithValue("by", st.Ctx.Actor);
            cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = st.At });
            await cmd.ExecuteNonQueryAsync(ct);
        }
        if (person)
        {
            await using var cmd = st.Tx.Command(
                "update core.partner_company_relation set credit_limit = null, credit_limit_currency = null, row_version = row_version + 1, updated_at = @at, updated_by = @by where tenant_id = @t and partner_id = @p and credit_limit is not null");
            cmd.Parameters.AddWithValue("t", st.TenantId); cmd.Parameters.AddWithValue("p", partner); cmd.Parameters.AddWithValue("by", st.Ctx.Actor);
            cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = st.At });
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await using (var cmd = st.Tx.Command(
            "update core.business_partner set status = 'ANONYMISED', anonymised_at = @at, " + (person ? "tenant_credit_limit = null, tenant_credit_limit_currency = null, " : "") +
            "row_version = row_version + 1, updated_at = @at, updated_by = @by where tenant_id = @t and partner_id = @p"))
        {
            cmd.Parameters.AddWithValue("t", st.TenantId); cmd.Parameters.AddWithValue("p", partner); cmd.Parameters.AddWithValue("by", st.Ctx.Actor);
            cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = st.At });
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await MasterSupport.LogAsync(st.Tx, st.TenantId, st.Ctx, st.LogId!.Value, Guid.NewGuid(), "PARTNER", partner.ToString("D"), "ANONYMISE", null, false, null, null, "SYSTEM");
        await EventAsync(st, "PARTNER", partner.ToString("D"), null, ct);
    }

    private static string[] Groups(string[] fields)
    {
        var g = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string f in fields)
            g.Add(f switch
            {
                "legal_name" or "legal_registration_id" or "name" or "contact_reference" => "PII_IDENTITY",
                "partner_vat_id" => "PII_TAX_ID",
                "electronic_address" or "electronic_address_scheme" => "PII_CONTACT",
                _ => "PII_ADDRESS"
            });
        return g.ToArray();
    }

    private static async Task ItemAsync(RunState st, string entityType, string entityId, Guid? companyId, string[] groups, string outcome, string? reason, CancellationToken ct)
    {
        await using var cmd = st.Tx.Command(
            "insert into core.anonymisation_run_item (tenant_id, run_id, item_no, entity_type, entity_id, company_id, field_groups, outcome, reason_code) values (@t, @r, @n, @et, @id, @c, @g, @o, @rc)");
        cmd.Parameters.AddWithValue("t", st.TenantId); cmd.Parameters.AddWithValue("r", st.RunId); cmd.Parameters.AddWithValue("n", st.Items++);
        cmd.Parameters.AddWithValue("et", entityType); cmd.Parameters.AddWithValue("id", entityId); cmd.Parameters.Add(new NpgsqlParameter("c", NpgsqlDbType.Uuid) { Value = (object?)companyId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("g", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = groups });
        cmd.Parameters.AddWithValue("o", outcome);
        cmd.Parameters.Add(new NpgsqlParameter("rc", NpgsqlDbType.Text) { Value = (object?)reason ?? DBNull.Value });
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static Task EventAsync(RunState st, string entityType, string entityKey, Guid? companyId, CancellationToken ct) =>
        CommandSupport.WriteOutboxAsync(st.Tx, st.TenantId, companyId, st.Ctx, Anonymisation.AnonymisedEvent, entityType, entityKey, "ANONYMISED", st.At, isAudit: true, null,
            JsonSerializer.Serialize(new Dictionary<string, object?> { ["entity_type"] = entityType, ["run_id"] = st.RunId.ToString("D") }), ct);
}
