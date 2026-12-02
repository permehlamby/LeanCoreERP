using FinanceCore.Core.Commands;
using FinanceCore.Core.Retention;

namespace FinanceCore.Data.Tests;

/// <summary>data-subject-requests:* and the processing restriction (12, 5.1 to 5.3, F-IMPL-133).</summary>
[Collection("db")]
public class DataSubjectTests
{
    private static CommandContext Dsr(TestTenant t, string key) => t.Context(key, DataSubjectRequests.Permission);
    private static string Describe<T>(CommandResult<T> r) => RevaluationTests.Describe(r);
    private static string[] Codes<T>(CommandResult<T> r) => r.Errors.Select(e => e.Code).ToArray();

    private static async Task<Guid> PartnerAsync(TestTenant t, string kind = "PERSON", string status = "ACTIVE", string? retention = null)
    {
        Guid p = Guid.NewGuid();
        await t.ExecuteAsync(
            "insert into core.business_partner (tenant_id, partner_id, partner_code, partner_kind, is_customer, status, retention_until, anonymised_at, created_by, updated_by) " +
            "values (@t, @p, @code, @k, true, @s, @r::date, case when @s = 'ANONYMISED' then now() end, 'x', 'x')",
            ("p", p), ("code", "D" + p.ToString("N")[..8]), ("k", kind), ("s", status), ("r", (object?)retention ?? DBNull.Value));
        await t.ExecuteAsync("insert into core.business_partner_pii (tenant_id, partner_id, legal_name, country_code, created_by, updated_by) values (@t, @p, 'Ada', 'DK', 'x', 'x')", ("p", p));
        return p;
    }

    private static Task<string> RestrictionAsync(TestTenant t, Guid partner) =>
        t.ScalarAsync<string>("select restriction_status from core.business_partner where tenant_id = @t and partner_id = @p", ("p", partner));

    [Fact]
    public async Task ARequestIsCreatedWithItsDueDateReplayedAndCheckedAgainstThePartner()
    {
        var t = await TestTenant.CreateReadyAsync();
        var commands = new DataSubjectCommands(t.App);
        Guid person = await PartnerAsync(t);

        var received = new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc);
        var created = await commands.CreateAsync(t.TenantId, Dsr(t, "r1"), new(person, "ACCESS", received));
        Assert.True(created.Status == CommandStatus.Ok, Describe(created));
        Assert.Equal(("RECEIVED", new DateOnly(2026, 12, 1), "NONE"), (created.Value!.Status, created.Value.DueDate, created.Value.RestrictionStatus));   // 30 days is the default
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.outbox_event where tenant_id = @t and event_type = 'dsr.received' and is_audit"));
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.master_change_log where tenant_id = @t and entity_type = 'DATA_SUBJECT_REQUEST' and action = 'CREATE'"));

        Assert.True((await commands.CreateAsync(t.TenantId, Dsr(t, "r1"), new(person, "ACCESS", received))).IdempotentReplay);
        Assert.Contains("IDEMPOTENCY.KEY_REUSED_DIFFERENT_REQUEST", Codes(await commands.CreateAsync(t.TenantId, Dsr(t, "r1"), new(person, "ERASURE", received))));

        Guid org = await PartnerAsync(t, "ORGANISATION"), gone = await PartnerAsync(t, status: "ANONYMISED");
        Assert.Contains("DSR.NOT_A_PERSON", Codes(await commands.CreateAsync(t.TenantId, Dsr(t, "r2"), new(org, "ACCESS"))));
        Assert.Contains("MASTER.PARTNER_ANONYMISED", Codes(await commands.CreateAsync(t.TenantId, Dsr(t, "r3"), new(gone, "ACCESS"))));
        Assert.Contains("MASTER.PARTNER_NOT_FOUND", Codes(await commands.CreateAsync(t.TenantId, Dsr(t, "r4"), new(Guid.NewGuid(), "ACCESS"))));
        Assert.Contains("SCHEMA.INVALID_VALUE", Codes(await commands.CreateAsync(t.TenantId, Dsr(t, "r5"), new(person, "DELETE"))));
        Assert.Contains("AUTH.PERMISSION_MISSING", Codes(await commands.CreateAsync(t.TenantId, t.Context("r6"), new(person, "ACCESS"))));
    }

    [Fact]
    public async Task ARequestGoesThroughStatusDecisionAndCompletionAndThenIsFinal()
    {
        var t = await TestTenant.CreateReadyAsync();
        var commands = new DataSubjectCommands(t.App);
        Guid person = await PartnerAsync(t);
        var created = await commands.CreateAsync(t.TenantId, Dsr(t, "f1"), new(person, "ACCESS"));
        Guid id = created.Value!.RequestId;

        Assert.Contains("DSR.NOT_DECIDED", Codes(await commands.CompleteAsync(t.TenantId, Dsr(t, "f2"), new(id))));
        Assert.Contains("SCHEMA.INVALID_VALUE", Codes(await commands.UpdateStatusAsync(t.TenantId, Dsr(t, "f3"), new(id, "COMPLETED"))));
        var progress = await commands.UpdateStatusAsync(t.TenantId, Dsr(t, "f4"), new(id, "IN_PROGRESS"));
        Assert.Equal("IN_PROGRESS", progress.Value!.Status);
        Assert.Contains("DSR.NOT_OPEN", Codes(await commands.UpdateStatusAsync(t.TenantId, Dsr(t, "f5"), new(id, "IN_PROGRESS"))));

        var decided = await commands.DecideAsync(t.TenantId, Dsr(t, "f6"), new(id, "FULFILLED"));
        Assert.True(decided.Status == CommandStatus.Ok, Describe(decided));
        Assert.Equal(("IN_PROGRESS", "FULFILLED"), (decided.Value!.Status, decided.Value.DecisionCode));
        var done = await commands.CompleteAsync(t.TenantId, Dsr(t, "f7"), new(id, "export-1"));
        Assert.Equal("COMPLETED", done.Value!.Status);
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.data_subject_request where tenant_id = @t and request_id = @r and decided_by is not null and decided_at is not null and outcome_ref = 'export-1'", ("r", id)));

        Assert.Contains("DSR.NOT_OPEN", Codes(await commands.WithdrawAsync(t.TenantId, Dsr(t, "f8"), new(id))));
        Assert.Contains("DSR.NOT_OPEN", Codes(await commands.DecideAsync(t.TenantId, Dsr(t, "f9"), new(id, "PARTIAL"))));
        Assert.Contains("DSR.NOT_FOUND", Codes(await commands.WithdrawAsync(t.TenantId, Dsr(t, "f10"), new(Guid.NewGuid()))));
        Assert.True((await commands.CompleteAsync(t.TenantId, Dsr(t, "f7"), new(id, "export-1"))).IdempotentReplay);
        Assert.Equal(2L, await t.ScalarAsync<long>("select count(*) from core.outbox_event where tenant_id = @t and event_type = 'dsr.decided'"));   // the decision and the completion
    }

    [Fact]
    public async Task ARestrictionAndARefusedErasureRestrictThePartnerAndAWithdrawalLiftsIt()
    {
        var t = await TestTenant.CreateReadyAsync();
        var commands = new DataSubjectCommands(t.App);
        Guid person = await PartnerAsync(t, retention: "2031-06-30");

        var restriction = await commands.CreateAsync(t.TenantId, Dsr(t, "g1"), new(person, "RESTRICTION"));
        Assert.Equal("RESTRICTED", restriction.Value!.RestrictionStatus);
        Assert.Equal("RESTRICTED", await RestrictionAsync(t, person));
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.outbox_event where tenant_id = @t and event_type = 'partner.restricted' and is_audit"));

        var erasure = await commands.CreateAsync(t.TenantId, Dsr(t, "g2"), new(person, "ERASURE"));
        var refused = await commands.DecideAsync(t.TenantId, Dsr(t, "g3"), new(erasure.Value!.RequestId, "REFUSED_RETENTION"));
        Assert.Equal(("REFUSED", "REFUSED_RETENTION", new DateOnly(2031, 6, 30)), (refused.Value!.Status, refused.Value.DecisionCode, refused.Value.BlockingUntil));

        var withdrawn = await commands.WithdrawAsync(t.TenantId, Dsr(t, "g4"), new(restriction.Value.RequestId));
        Assert.Equal("WITHDRAWN", withdrawn.Value!.Status);
        Assert.Equal("RESTRICTED", withdrawn.Value.RestrictionStatus);   // the refused erasure still restricts until the partner is anonymised
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.outbox_event where tenant_id = @t and event_type = 'partner.restricted'"));   // no change, no event

        Guid other = await PartnerAsync(t);
        var plain = await commands.CreateAsync(t.TenantId, Dsr(t, "g5"), new(other, "OBJECTION"));
        Assert.Equal("RESTRICTED", plain.Value!.RestrictionStatus);
        var lifted = await commands.WithdrawAsync(t.TenantId, Dsr(t, "g6"), new(plain.Value.RequestId));
        Assert.Equal("NONE", lifted.Value!.RestrictionStatus);
        Assert.Equal("NONE", await RestrictionAsync(t, other));
        Assert.Equal(3L, await t.ScalarAsync<long>("select count(*) from core.outbox_event where tenant_id = @t and event_type = 'partner.restricted'"));
    }

    [Fact]
    public async Task AnErasureIsCompletedOnlyOnceThePartnerIsAnonymisedAndAnOpenRequestBlocksTheRun()
    {
        var t = await TestTenant.CreateReadyAsync();
        var commands = new DataSubjectCommands(t.App);
        var run = new AnonymisationCommands(t.App);
        Guid blockedPerson = await PartnerAsync(t, status: "BLOCKED"), erased = await PartnerAsync(t, status: "BLOCKED");

        var access = await commands.CreateAsync(t.TenantId, Dsr(t, "h1"), new(blockedPerson, "ACCESS"));
        var erasure = await commands.CreateAsync(t.TenantId, Dsr(t, "h2"), new(erased, "ERASURE"));
        await commands.DecideAsync(t.TenantId, Dsr(t, "h3"), new(erasure.Value!.RequestId, "FULFILLED"));
        Assert.Contains("DSR.ERASURE_NOT_DONE", Codes(await commands.CompleteAsync(t.TenantId, Dsr(t, "h4"), new(erasure.Value.RequestId))));

        var first = await run.RunAsync(t.TenantId, t.Context("h5", Anonymisation.Permission), new("EXECUTE", null, ["PARTNER"]));
        Assert.True(first.Status == CommandStatus.Ok, Describe(first));
        Assert.Equal((1, 1), (first.Value!.PartnersAnonymised, first.Value.SkippedRequest));   // the ACCESS request blocks, the erasure that is being carried out does not
        Assert.Equal("ANONYMISED", await t.ScalarAsync<string>("select status from core.business_partner where tenant_id = @t and partner_id = @p", ("p", erased)));
        Assert.Equal("COMPLETED", (await commands.CompleteAsync(t.TenantId, Dsr(t, "h6"), new(erasure.Value.RequestId, "run " + first.Value.RunId.ToString("D")[..8]))).Value!.Status);

        await commands.WithdrawAsync(t.TenantId, Dsr(t, "h7"), new(access.Value!.RequestId));
        var second = await run.RunAsync(t.TenantId, t.Context("h8", Anonymisation.Permission), new("EXECUTE", null, ["PARTNER"]));
        Assert.Equal((1, 0), (second.Value!.PartnersAnonymised, second.Value.SkippedRequest));
    }
}
