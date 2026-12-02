using FinanceCore.Core.Commands;
using FinanceCore.Core.Posting;
using FinanceCore.Core.Retention;

namespace FinanceCore.Data.Tests;

/// <summary>anonymisation:run, target A: the document legal snapshot and the order address snapshot (12, 4.3 A, 4.5, F-IMPL-131).</summary>
[Collection("db")]
public class AnonymisationTests
{
    private static CommandContext Run(TestTenant t, string key) => t.Context(key, Anonymisation.Permission);
    private static string Describe<T>(CommandResult<T> r) => RevaluationTests.Describe(r);

    /// <summary>A posted document whose snapshot carries personal data and a retention date in the past (the snapshot is insert-only for the commands, so the test opens it as the migration role).</summary>
    private static async Task<Guid> DueDocumentAsync(TestTenant t, string retention = "2020-12-31")
    {
        var posted = await new JournalDocumentPoster(t.App).PostAsync(t.TenantId, t.Context("p" + Guid.NewGuid().ToString("N")[..6]), t.Journal(postingDate: "2026-03-15", amount: 100m));
        Assert.True(posted.Status == CommandStatus.Ok, Describe(posted));
        Guid doc = posted.Value!.DocumentId;
        await t.ExecuteAsync("alter table core.document_legal_snapshot disable trigger document_legal_snapshot_append_only");
        try
        {
            await t.ExecuteAsync(
                "update core.document_legal_snapshot set legal_name = 'Ada Lovelace', address_line_1 = 'Street 1', city = 'Copenhagen', partner_vat_id = 'DK123', retention_until = @r::date " +
                "where tenant_id = @t and document_id = @d", ("d", doc), ("r", retention));
        }
        finally { await t.ExecuteAsync("alter table core.document_legal_snapshot enable trigger document_legal_snapshot_append_only"); }
        return doc;
    }

    private static async Task<Guid> DueAddressAsync(TestTenant t, string retention = "2020-12-31")
    {
        Guid order = Guid.NewGuid();
        await t.ExecuteAsync(
            "insert into core.order_address_snapshot (tenant_id, company_id, order_kind, order_id, address_role, name, address_line_1, city, country_code, contact_reference, copied_from_partner, retention_until) " +
            "values (@t, @c, 'SALES', @o, 'SHIP_TO', 'Ada', 'Street 2', 'Aarhus', 'DK', 'ada@example.org', true, @r::date)", ("c", t.CompanyId), ("o", order), ("r", retention));
        return order;
    }

    private static Task<string?> NameOf(TestTenant t, Guid doc) =>
        t.ScalarAsync<string?>("select coalesce(legal_name, '~null') from core.document_legal_snapshot where tenant_id = @t and document_id = @d", ("d", doc));

    [Fact]
    public async Task ADryRunReportsAndChangesNothingAndAnExecuteOverwritesLogsAndIsReplayed()
    {
        var t = await TestTenant.CreateReadyAsync();
        var commands = new AnonymisationCommands(t.App);
        Guid doc = await DueDocumentAsync(t), order = await DueAddressAsync(t);
        Guid future = await DueDocumentAsync(t, retention: "2999-12-31");

        var dry = await commands.RunAsync(t.TenantId, Run(t, "a1"), new());
        Assert.True(dry.Status == CommandStatus.Ok, Describe(dry));
        Assert.Equal(("DRY_RUN", 2, 2), (dry.Value!.Mode, dry.Value.SnapshotsAnonymised, dry.Value.ItemCount));
        Assert.Equal("Ada Lovelace", await NameOf(t, doc));
        Assert.Equal(0L, await t.ScalarAsync<long>("select count(*) from core.change_log where tenant_id = @t and reason_code = 'SYSTEM'"));
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.outbox_event where tenant_id = @t and event_type = 'retention.applied' and is_audit"));
        Assert.Equal(0L, await t.ScalarAsync<long>("select count(*) from core.outbox_event where tenant_id = @t and event_type = 'partner.anonymised'"));

        var run = await commands.RunAsync(t.TenantId, Run(t, "a2"), new("EXECUTE"));
        Assert.True(run.Status == CommandStatus.Ok, Describe(run));
        Assert.Equal(("EXECUTE", 2, 0, "COMPLETE"), (run.Value!.Mode, run.Value.SnapshotsAnonymised, run.Value.SkippedHold, run.Value.Status));
        Assert.Equal("~null", await NameOf(t, doc));
        Assert.Equal("Ada Lovelace", await NameOf(t, future));
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.document_legal_snapshot where tenant_id = @t and document_id = @d and anonymised_at is not null and partner_vat_id is null and city is null", ("d", doc)));
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.order_address_snapshot where tenant_id = @t and order_id = @o and anonymised_at is not null and name is null and city is null and country_code = 'DK'", ("o", order)));
        Assert.Equal(4L, await t.ScalarAsync<long>("select count(*) from core.change_log where tenant_id = @t and entity_type = 'LEGAL_SNAPSHOT' and reason_code = 'SYSTEM' and lock_class = 'L1*' and old_value is null and new_value = 'ANONYMISED'"));
        Assert.Equal(4L, await t.ScalarAsync<long>("select count(*) from core.order_change_log where tenant_id = @t and entity_type = 'ORDER_ADDRESS_SNAPSHOT' and reason_code = 'SYSTEM' and old_value is null"));
        Assert.Equal(2L, await t.ScalarAsync<long>("select count(*) from core.outbox_event where tenant_id = @t and event_type = 'partner.anonymised' and is_audit"));
        Assert.Equal(2L, await t.ScalarAsync<long>("select count(*) from core.anonymisation_run where tenant_id = @t"));

        var replay = await commands.RunAsync(t.TenantId, Run(t, "a2"), new("EXECUTE"));
        Assert.True(replay.IdempotentReplay);
        Assert.Equal(run.Value.RunId, replay.Value!.RunId);
        Assert.Contains("IDEMPOTENCY.KEY_REUSED_DIFFERENT_REQUEST", (await commands.RunAsync(t.TenantId, Run(t, "a2"), new("DRY_RUN"))).Errors.Select(e => e.Code));

        var again = await commands.RunAsync(t.TenantId, Run(t, "a3"), new("EXECUTE"));
        Assert.Equal(0, again.Value!.ItemCount);   // nothing is due any more: a run record and no items
        Assert.Equal(3L, await t.ScalarAsync<long>("select count(*) from core.anonymisation_run where tenant_id = @t"));
    }

    [Fact]
    public async Task AnActiveHoldSkipsWhatItCoversAndAReleasedHoldDoesNot()
    {
        var t = await TestTenant.CreateReadyAsync();
        var commands = new AnonymisationCommands(t.App);
        var holds = new LegalHoldCommands(t.App);
        Guid held = await DueDocumentAsync(t), free = await DueDocumentAsync(t);

        var set = await holds.PlaceAsync(t.TenantId, t.Context("h1", LegalHolds.Permission), new("DOCUMENT_SET", t.CompanyId, null, "Case", "Skat", "C-1", [held]));
        Assert.True(set.Status == CommandStatus.Ok, Describe(set));
        var first = await commands.RunAsync(t.TenantId, Run(t, "b1"), new("EXECUTE"));
        Assert.Equal((1, 1), (first.Value!.SnapshotsAnonymised, first.Value.SkippedHold));
        Assert.Equal("Ada Lovelace", await NameOf(t, held));
        Assert.Equal("~null", await NameOf(t, free));
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.anonymisation_run_item where tenant_id = @t and run_id = @r and outcome = 'SKIPPED_HOLD' and reason_code = 'LEGAL_HOLD'", ("r", first.Value.RunId)));

        var tenantHold = await holds.PlaceAsync(t.TenantId, t.Context("h2", LegalHolds.Permission), new("TENANT", null, null, "Case", "Skat", "C-2"));
        Assert.True(tenantHold.Status == CommandStatus.Ok, Describe(tenantHold));
        Guid another = await DueDocumentAsync(t);
        Guid address = await DueAddressAsync(t);
        var second = await commands.RunAsync(t.TenantId, Run(t, "b2"), new("EXECUTE"));
        Assert.Equal((0, 3), (second.Value!.SnapshotsAnonymised, second.Value.SkippedHold));

        await holds.ReleaseAsync(t.TenantId, t.Context("h3", LegalHolds.Permission), new(set.Value!.HoldId, "Closed"));
        await holds.ReleaseAsync(t.TenantId, t.Context("h4", LegalHolds.Permission), new(tenantHold.Value!.HoldId, "Closed"));
        var third = await commands.RunAsync(t.TenantId, Run(t, "b3"), new("EXECUTE", t.CompanyId, ["LEGAL_SNAPSHOT"]));
        Assert.Equal((2, 0), (third.Value!.SnapshotsAnonymised, third.Value.SkippedHold));
        Assert.Equal("~null", await NameOf(t, held));
        Assert.Equal("~null", await NameOf(t, another));
        Assert.Equal("Ada", await t.ScalarAsync<string?>("select name from core.order_address_snapshot where tenant_id = @t and order_id = @o", ("o", address)));   // the class was not in the scope
    }

    [Fact]
    public async Task TheRequestIsChecked()
    {
        var t = await TestTenant.CreateReadyAsync();
        var commands = new AnonymisationCommands(t.App);
        Assert.Contains("AUTH.PERMISSION_MISSING", (await commands.RunAsync(t.TenantId, t.Context("c1"), new())).Errors.Select(e => e.Code));
        Assert.Contains("SCHEMA.INVALID_VALUE", (await commands.RunAsync(t.TenantId, Run(t, "c2"), new("NOW"))).Errors.Select(e => e.Code));
        Assert.Contains("SCHEMA.INVALID_VALUE", (await commands.RunAsync(t.TenantId, Run(t, "c3"), new(null, null, ["WHOLE"]))).Errors.Select(e => e.Code));
        Assert.Contains("COMPANY.NOT_FOUND", (await commands.RunAsync(t.TenantId, Run(t, "c4"), new(null, Guid.NewGuid()))).Errors.Select(e => e.Code));
    }

    // ---------------------------------------------------------------------------------------------------------
    // target B: partners
    // ---------------------------------------------------------------------------------------------------------
    private static async Task<Guid> PartnerAsync(TestTenant t, string status, string kind = "PERSON", string? retention = null)
    {
        Guid p = Guid.NewGuid();
        await t.ExecuteAsync(
            "insert into core.business_partner (tenant_id, partner_id, partner_code, partner_kind, is_customer, status, retention_until, anonymised_at, created_by, updated_by) " +
            "values (@t, @p, @code, @k, true, @s, @r::date, null, 'x', 'x')", ("p", p), ("code", "P" + p.ToString("N")[..8]), ("k", kind), ("s", status), ("r", (object?)retention ?? DBNull.Value));
        await t.ExecuteAsync(
            "insert into core.business_partner_pii (tenant_id, partner_id, legal_name, address_line_1, city, country_code, email, phone, created_by, updated_by) " +
            "values (@t, @p, 'Ada Lovelace', 'Street 1', 'Copenhagen', 'DK', 'ada@example.org', '+45 1', 'x', 'x')", ("p", p));
        await t.ExecuteAsync(
            "insert into core.partner_company_relation (tenant_id, partner_id, company_id, is_customer, credit_limit, credit_limit_currency, created_by, updated_by) values (@t, @p, @c, true, 500, 'DKK', 'x', 'x')",
            ("p", p), ("c", t.CompanyId));
        return p;
    }

    private static async Task SnapshotOfPartnerAsync(TestTenant t, Guid partner, string retention)
    {
        Guid doc = await DueDocumentAsync(t, retention);
        await t.ExecuteAsync("alter table core.document_legal_snapshot disable trigger document_legal_snapshot_append_only");
        try { await t.ExecuteAsync("update core.document_legal_snapshot set partner_id = @p where tenant_id = @t and document_id = @d", ("p", partner), ("d", doc)); }
        finally { await t.ExecuteAsync("alter table core.document_legal_snapshot enable trigger document_legal_snapshot_append_only"); }
    }

    [Fact]
    public async Task ABlockedPartnerWithNothingToKeepIsAnonymisedAndLogged()
    {
        var t = await TestTenant.CreateReadyAsync();
        var commands = new AnonymisationCommands(t.App);
        Guid person = await PartnerAsync(t, "BLOCKED"), org = await PartnerAsync(t, "BLOCKED", "ORGANISATION");

        var dry = await commands.RunAsync(t.TenantId, Run(t, "d1"), new(null, null, ["PARTNER"]));
        Assert.True(dry.Status == CommandStatus.Ok, Describe(dry));
        Assert.Equal(2, dry.Value!.PartnersAnonymised);
        Assert.Equal("BLOCKED", await t.ScalarAsync<string>("select status from core.business_partner where tenant_id = @t and partner_id = @p", ("p", person)));

        var run = await commands.RunAsync(t.TenantId, Run(t, "d2"), new("EXECUTE", null, ["PARTNER"]));
        Assert.True(run.Status == CommandStatus.Ok, Describe(run));
        Assert.Equal((2, 0), (run.Value!.PartnersAnonymised, run.Value.SkippedHold));
        Assert.Equal(2L, await t.ScalarAsync<long>("select count(*) from core.business_partner p join core.business_partner_pii i using (tenant_id, partner_id) where p.tenant_id = @t and p.status = 'ANONYMISED' and p.anonymised_at is not null and i.legal_name = 'ANONYMISED' and i.city is null and i.email is null and i.phone is null and i.country_code = 'DK'"));
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.partner_company_relation where tenant_id = @t and partner_id = @p and credit_limit is null", ("p", person)));
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.partner_company_relation where tenant_id = @t and partner_id = @p and credit_limit = 500", ("p", org)));   // only the limits of persons
        Assert.Equal(2L, await t.ScalarAsync<long>("select count(*) from core.master_change_log where tenant_id = @t and entity_type = 'PARTNER' and action = 'ANONYMISE' and reason_code = 'SYSTEM' and old_value is null and new_value is null"));
        Assert.Equal(2L, await t.ScalarAsync<long>("select count(*) from core.outbox_event where tenant_id = @t and event_type = 'partner.anonymised' and entity_type = 'PARTNER'"));
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.command_log where tenant_id = @t and command_name = 'anonymisation:run'"));

        var again = await commands.RunAsync(t.TenantId, Run(t, "d3"), new("EXECUTE", null, ["PARTNER"]));
        Assert.Equal(0, again.Value!.ItemCount);   // an anonymised partner is not a candidate
    }

    [Fact]
    public async Task APartnerIsSkippedForItsRetentionItsHoldItsStatusAndTheMaximumIsRecomputed()
    {
        var t = await TestTenant.CreateReadyAsync();
        var commands = new AnonymisationCommands(t.App);
        Guid kept = await PartnerAsync(t, "BLOCKED", retention: "2020-01-01"), held = await PartnerAsync(t, "BLOCKED"), active = await PartnerAsync(t, "ACTIVE", retention: "2020-01-01");
        await SnapshotOfPartnerAsync(t, kept, "2999-12-31");   // a record of the partner that is kept long: the stored maximum is too short
        var hold = await new LegalHoldCommands(t.App).PlaceAsync(t.TenantId, t.Context("h1", LegalHolds.Permission), new("PARTNER", null, held, "Case", "Skat", "C-1"));
        Assert.True(hold.Status == CommandStatus.Ok, Describe(hold));

        var run = await commands.RunAsync(t.TenantId, Run(t, "e1"), new("EXECUTE", null, ["PARTNER"]));
        Assert.True(run.Status == CommandStatus.Ok, Describe(run));
        Assert.Equal((0, 1, 1, 1), (run.Value!.PartnersAnonymised, run.Value.SkippedRetention, run.Value.SkippedHold, run.Value.SkippedActive));
        Assert.Equal("2999-12-31", await t.ScalarAsync<string>("select retention_until::text from core.business_partner where tenant_id = @t and partner_id = @p", ("p", kept)));
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.outbox_event where tenant_id = @t and event_type = 'retention.recomputed' and is_audit"));
        Assert.Equal(0L, await t.ScalarAsync<long>("select count(*) from core.business_partner where tenant_id = @t and status = 'ANONYMISED'"));

        // the hold is released: the partner goes
        await new LegalHoldCommands(t.App).ReleaseAsync(t.TenantId, t.Context("h2", LegalHolds.Permission), new(hold.Value!.HoldId, "Closed"));
        var next = await commands.RunAsync(t.TenantId, Run(t, "e2"), new("EXECUTE", null, ["PARTNER"]));
        Assert.Equal((1, 1, 1), (next.Value!.PartnersAnonymised, next.Value.SkippedRetention, next.Value.SkippedActive));
        Assert.Equal("ANONYMISED", await t.ScalarAsync<string>("select status from core.business_partner where tenant_id = @t and partner_id = @p", ("p", held)));
    }
}
