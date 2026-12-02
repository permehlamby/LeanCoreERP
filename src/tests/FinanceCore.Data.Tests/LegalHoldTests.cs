using FinanceCore.Core.Commands;
using FinanceCore.Core.Posting;
using FinanceCore.Core.Retention;
using Npgsql;

namespace FinanceCore.Data.Tests;

/// <summary>legal-holds:place, :add-documents and :release (12, 4.4, 13, F-IMPL-130).</summary>
[Collection("db")]
public class LegalHoldTests
{
    private static CommandContext Manage(TestTenant t, string key) => t.Context(key, LegalHolds.Permission);
    private static string Describe<T>(CommandResult<T> r) => RevaluationTests.Describe(r);
    private static PlaceLegalHoldRequest Place(string scope, Guid? company = null, Guid? partner = null, params Guid[] docs) =>
        new(scope, company, partner, "Investigation", "Skat", "CASE-1", docs.Length == 0 ? null : docs);

    private static async Task<Guid> PostedDocumentAsync(TestTenant t)
    {
        var posted = await new JournalDocumentPoster(t.App).PostAsync(t.TenantId, t.Context("p" + Guid.NewGuid().ToString("N")[..6]), t.Journal(postingDate: "2026-03-15", amount: 100m));
        Assert.True(posted.Status == CommandStatus.Ok, Describe(posted));
        return posted.Value!.DocumentId;
    }

    [Fact]
    public async Task AHoldIsPlacedWithDocumentsExtendedReleasedLoggedAndReplayed()
    {
        var t = await TestTenant.CreateReadyAsync();
        var commands = new LegalHoldCommands(t.App);
        Guid d1 = await PostedDocumentAsync(t), d2 = await PostedDocumentAsync(t);

        var placed = await commands.PlaceAsync(t.TenantId, Manage(t, "h1"), Place("DOCUMENT_SET", t.CompanyId, null, d1));
        Assert.True(placed.Status == CommandStatus.Ok, Describe(placed));
        Assert.Equal(("ACTIVE", 1), (placed.Value!.Status, placed.Value.DocumentCount));

        var added = await commands.AddDocumentsAsync(t.TenantId, Manage(t, "h2"), new(placed.Value.HoldId, [d1, d2]));
        Assert.True(added.Status == CommandStatus.Ok, Describe(added));
        Assert.Equal(2, added.Value!.DocumentCount);

        var replay = await commands.AddDocumentsAsync(t.TenantId, Manage(t, "h2"), new(placed.Value.HoldId, [d1, d2]));
        Assert.True(replay.IdempotentReplay);
        var reuse = await commands.AddDocumentsAsync(t.TenantId, Manage(t, "h2"), new(placed.Value.HoldId, [d1]));
        Assert.Contains("IDEMPOTENCY.KEY_REUSED_DIFFERENT_REQUEST", reuse.Errors.Select(e => e.Code));

        var released = await commands.ReleaseAsync(t.TenantId, Manage(t, "h3"), new(placed.Value.HoldId, "Closed"));
        Assert.True(released.Status == CommandStatus.Ok, Describe(released));
        Assert.Equal("RELEASED", released.Value!.Status);
        Assert.True((await commands.ReleaseAsync(t.TenantId, Manage(t, "h3"), new(placed.Value.HoldId, "Closed"))).IdempotentReplay);

        Assert.Contains("HOLD.NOT_ACTIVE", (await commands.ReleaseAsync(t.TenantId, Manage(t, "h4"), new(placed.Value.HoldId, "Again"))).Errors.Select(e => e.Code));
        Assert.Contains("HOLD.NOT_ACTIVE", (await commands.AddDocumentsAsync(t.TenantId, Manage(t, "h5"), new(placed.Value.HoldId, [d2]))).Errors.Select(e => e.Code));

        Assert.Equal(3L, await t.ScalarAsync<long>("select count(*) from core.outbox_event where tenant_id = @t and event_type = 'legal_hold.changed' and is_audit"));
    }

    [Fact]
    public async Task TheScopesTakeTheirReferencesAndTheyAreChecked()
    {
        var t = await TestTenant.CreateReadyAsync();
        var commands = new LegalHoldCommands(t.App);
        var tenantHold = await commands.PlaceAsync(t.TenantId, Manage(t, "s1"), Place("TENANT"));
        Assert.True(tenantHold.Status == CommandStatus.Ok, Describe(tenantHold));
        var company = await commands.PlaceAsync(t.TenantId, Manage(t, "s2"), Place("COMPANY", t.CompanyId));
        Assert.True(company.Status == CommandStatus.Ok, Describe(company));

        Guid partner = Guid.NewGuid();
        await t.ExecuteAsync("insert into core.business_partner (tenant_id, partner_id, partner_code, partner_kind, is_customer, created_by, updated_by) values (@t, @p, 'HOLD1', 'ORGANISATION', true, 'x', 'x')", ("p", partner));
        var byPartner = await commands.PlaceAsync(t.TenantId, Manage(t, "s3"), Place("PARTNER", null, partner));
        Assert.True(byPartner.Status == CommandStatus.Ok, Describe(byPartner));

        Assert.Contains("SCHEMA.INVALID_VALUE", (await commands.PlaceAsync(t.TenantId, Manage(t, "s4"), Place("TENANT", t.CompanyId))).Errors.Select(e => e.Code));
        Assert.Contains("SCHEMA.INVALID_VALUE", (await commands.PlaceAsync(t.TenantId, Manage(t, "s5"), Place("WHOLE"))).Errors.Select(e => e.Code));
        Assert.Contains("SCHEMA.INVALID_VALUE", (await commands.PlaceAsync(t.TenantId, Manage(t, "s6"), Place("DOCUMENT_SET", t.CompanyId))).Errors.Select(e => e.Code));
        Assert.Contains("SCHEMA.INVALID_VALUE", (await commands.PlaceAsync(t.TenantId, Manage(t, "s7"), Place("COMPANY", t.CompanyId) with { Reason = " " })).Errors.Select(e => e.Code));
        Assert.Contains("COMPANY.NOT_FOUND", (await commands.PlaceAsync(t.TenantId, Manage(t, "s8"), Place("COMPANY", Guid.NewGuid()))).Errors.Select(e => e.Code));
        Assert.Contains("MASTER.PARTNER_NOT_FOUND", (await commands.PlaceAsync(t.TenantId, Manage(t, "s9"), Place("PARTNER", null, Guid.NewGuid()))).Errors.Select(e => e.Code));
        Assert.Contains("DOCUMENT.NOT_FOUND", (await commands.PlaceAsync(t.TenantId, Manage(t, "s10"), Place("DOCUMENT_SET", t.CompanyId, null, Guid.NewGuid()))).Errors.Select(e => e.Code));

        var add = await commands.AddDocumentsAsync(t.TenantId, Manage(t, "s11"), new(company.Value!.HoldId, [Guid.NewGuid()]));
        Assert.Contains("HOLD.NOT_A_DOCUMENT_SET", add.Errors.Select(e => e.Code));
        Assert.Contains("HOLD.NOT_FOUND", (await commands.ReleaseAsync(t.TenantId, Manage(t, "s12"), new(Guid.NewGuid(), "x"))).Errors.Select(e => e.Code));
    }

    [Fact]
    public async Task ThePermissionIsRequired()
    {
        var t = await TestTenant.CreateReadyAsync();
        var r = await new LegalHoldCommands(t.App).PlaceAsync(t.TenantId, t.Context("n1"), Place("TENANT"));
        Assert.Contains("AUTH.PERMISSION_MISSING", r.Errors.Select(e => e.Code));
    }
}
