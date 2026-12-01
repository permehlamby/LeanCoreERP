using FinanceCore.Core.Closing;
using FinanceCore.Core.Commands;
using FinanceCore.Core.Posting;

namespace FinanceCore.Data.Tests;

/// <summary>anchors:create and the stamping job (02, 9.5, A2, 06, 7.3, 20, 9).</summary>
[Collection("db")]
public class AnchorTests
{
    private sealed class FakeAuthority(Func<byte[], int, byte[]>? token = null) : ITimestampAuthority
    {
        public int Calls;
        public bool Fail;
        public Task<TimestampResponse> StampAsync(byte[] digest, CancellationToken ct)
        {
            Calls++;
            if (Fail) throw new HttpRequestException("authority unavailable");
            return Task.FromResult(new TimestampResponse((token ?? ((d, _) => [.. d, 0x01]))(digest, Calls), "test-tsa"));
        }
    }

    private static string Describe<T>(CommandResult<T> r) => RevaluationTests.Describe(r);
    private static CommandContext Create(TestTenant t, string key) => t.Context(key, "anchor.create");

    private static async Task<TestTenant> WithPostingAsync()
    {
        var t = await TestTenant.CreateReadyAsync();
        await PostAsync(t, "p1");
        return t;
    }

    private static async Task PostAsync(TestTenant t, string key)
    {
        var r = await new JournalDocumentPoster(t.App).PostAsync(t.TenantId, t.Context(key), t.Journal(postingDate: "2026-03-15", amount: 100m));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
    }

    [Fact]
    public async Task CreateWritesAPendingAnchorWithTheDigestOfTheHead()
    {
        var t = await WithPostingAsync();
        var r = await new AnchorCommands(t.App).CreateAsync(t.TenantId, Create(t, "a1"), new(t.CompanyId, "LEDGER"));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        AnchorRef a = Assert.Single(r.Value!.Anchors);
        Assert.Equal(("LEDGER", t.LedgerId.ToString("D"), "PENDING"), (a.ChainType, a.ScopeKey, a.AnchorState));
        Assert.Equal(await t.ScalarAsync<long>("select last_seq from core.chain_head where tenant_id = @t and company_id = @c and chain_type = 'LEDGER'", ("c", t.CompanyId)), a.ChainSeq);

        byte[] hash = await t.ScalarAsync<byte[]>("select row_hash from core.chain_anchor where tenant_id = @t and anchor_id = @a", ("a", a.AnchorId));
        Assert.Equal(await t.ScalarAsync<byte[]>("select last_hash from core.chain_head where tenant_id = @t and company_id = @c and chain_type = 'LEDGER'", ("c", t.CompanyId)), hash);
        DateTime at = await t.ScalarAsync<DateTime>("select anchored_at from core.chain_anchor where tenant_id = @t and anchor_id = @a", ("a", a.AnchorId));
        Assert.Equal(AnchorHash.Digest(t.TenantId, t.CompanyId, "LEDGER", a.ScopeKey, a.ChainSeq, hash, DateTime.SpecifyKind(at, DateTimeKind.Utc)),
            await t.ScalarAsync<byte[]>("select anchor_digest from core.chain_anchor where tenant_id = @t and anchor_id = @a", ("a", a.AnchorId)));
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.outbox_event where tenant_id = @t and event_type = 'anchor.created' and is_audit"));
    }

    [Fact]
    public async Task AHeadThatHasNotMovedGetsNoSecondAnchorAndAReplayAnswersTheSame()
    {
        var t = await WithPostingAsync();
        var cmds = new AnchorCommands(t.App);
        var first = await cmds.CreateAsync(t.TenantId, Create(t, "a1"), new(t.CompanyId, "LEDGER"));
        var again = await cmds.CreateAsync(t.TenantId, Create(t, "a2"), new(t.CompanyId, "LEDGER"));
        Assert.True(again.Status == CommandStatus.Ok, Describe(again));
        Assert.Empty(again.Value!.Anchors);
        Assert.Equal(1, again.Value.Unchanged);
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.chain_anchor where tenant_id = @t"));

        var replay = await cmds.CreateAsync(t.TenantId, Create(t, "a1"), new(t.CompanyId, "LEDGER"));
        Assert.True(replay.IdempotentReplay);
        Assert.Equal(first.Value!.Anchors.Single().AnchorId, replay.Value!.Anchors.Single().AnchorId);
        var reused = await cmds.CreateAsync(t.TenantId, Create(t, "a1"), new(t.CompanyId, "CLEARING"));
        Assert.Contains("IDEMPOTENCY.KEY_REUSED_DIFFERENT_REQUEST", reused.Errors.Select(e => e.Code));

        await PostAsync(t, "p2");
        var moved = await cmds.CreateAsync(t.TenantId, Create(t, "a3"), new(t.CompanyId, "LEDGER"));
        Assert.Equal(2L, moved.Value!.Anchors.Single().ChainSeq);
        Assert.Equal(2L, await t.ScalarAsync<long>("select count(*) from core.chain_anchor where tenant_id = @t"));
    }

    [Fact]
    public async Task CreateRejectsWhatIsNotAnchorable()
    {
        var t = await WithPostingAsync();
        var cmds = new AnchorCommands(t.App);
        Assert.Contains("AUTH.PERMISSION_MISSING", (await cmds.CreateAsync(t.TenantId, t.Context("n1"), new(t.CompanyId, "LEDGER"))).Errors.Select(e => e.Code));
        Assert.Contains("SCHEMA.INVALID_VALUE", (await cmds.CreateAsync(t.TenantId, Create(t, "n2"), new(t.CompanyId, "BOGUS"))).Errors.Select(e => e.Code));
        Assert.Contains("COMPANY.NOT_FOUND", (await cmds.CreateAsync(t.TenantId, Create(t, "n3"), new(Guid.NewGuid(), "LEDGER"))).Errors.Select(e => e.Code));
        Assert.Contains("ANCHOR.CHAIN_NOT_FOUND", (await cmds.CreateAsync(t.TenantId, Create(t, "n4"), new(t.CompanyId, "VAT_RETURN"))).Errors.Select(e => e.Code));
        Assert.Contains("ANCHOR.CHAIN_NOT_FOUND", (await cmds.CreateAsync(t.TenantId, Create(t, "n5"), new(t.CompanyId, "LEDGER", Guid.NewGuid().ToString("D")))).Errors.Select(e => e.Code));
        Assert.Equal(0L, await t.ScalarAsync<long>("select count(*) from core.chain_anchor where tenant_id = @t"));
    }

    [Fact]
    public async Task TheJobStampsPendingAnchorsOnceAndAFailureKeepsThemPendingWithAnAuditEvent()
    {
        var t = await WithPostingAsync();
        var created = await new AnchorCommands(t.App).CreateAsync(t.TenantId, Create(t, "a1"), new(t.CompanyId, "LEDGER"));
        Guid id = created.Value!.Anchors.Single().AnchorId;
        var jobs = new AnchorJobs(t.App);

        var authority = new FakeAuthority { Fail = true };
        AnchorStampResult down = await jobs.StampPendingAsync(t.TenantId, authority);
        Assert.Equal((0, 1, 1), (down.Stamped, down.Failed, down.StillPending));
        Assert.Equal("PENDING", await t.ScalarAsync<string>("select anchor_state from core.chain_anchor where tenant_id = @t and anchor_id = @a", ("a", id)));
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.outbox_event where tenant_id = @t and event_type = 'anchor.stamp_failed' and is_audit and entity_key = @k", ("k", id.ToString("D"))));

        authority.Fail = false;
        AnchorStampResult up = await jobs.StampPendingAsync(t.TenantId, authority);
        Assert.Equal((1, 0, 0), (up.Stamped, up.Failed, up.StillPending));
        Assert.Equal(("STAMPED", "test-tsa"), (
            await t.ScalarAsync<string>("select anchor_state from core.chain_anchor where tenant_id = @t and anchor_id = @a", ("a", id)),
            await t.ScalarAsync<string>("select tsa_id from core.chain_anchor where tenant_id = @t and anchor_id = @a", ("a", id))));
        byte[] digest = await t.ScalarAsync<byte[]>("select anchor_digest from core.chain_anchor where tenant_id = @t and anchor_id = @a", ("a", id));
        Assert.Equal([.. digest, 0x01], await t.ScalarAsync<byte[]>("select timestamp_token from core.chain_anchor where tenant_id = @t and anchor_id = @a", ("a", id)));

        int calls = authority.Calls;
        AnchorStampResult none = await jobs.StampPendingAsync(t.TenantId, authority);
        Assert.Equal((0, 0, 0), (none.Stamped, none.Failed, none.StillPending));
        Assert.Equal(calls, authority.Calls);
    }

    [Fact]
    public async Task AStampedAnchorCannotChangeAgain()
    {
        var t = await WithPostingAsync();
        var created = await new AnchorCommands(t.App).CreateAsync(t.TenantId, Create(t, "a1"), new(t.CompanyId, "LEDGER"));
        Guid id = created.Value!.Anchors.Single().AnchorId;
        await new AnchorJobs(t.App).StampPendingAsync(t.TenantId, new FakeAuthority());
        await using var admin = await t.OpenAdminAsync();
        await using var cmd = new Npgsql.NpgsqlCommand("update core.chain_anchor set timestamp_token = '\\x00' where anchor_id = @a", admin);
        cmd.Parameters.AddWithValue("a", id);
        var ex = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => cmd.ExecuteNonQueryAsync());
        Assert.Contains("PENDING to STAMPED", ex.MessageText);
    }

    [Fact]
    public async Task TheRfc3161ClientThrowsOnAnAnswerThatIsNoToken()
    {
        var handler = new StubHandler(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
        var authority = new Rfc3161TimestampAuthority(new HttpClient(handler), new Uri("https://tsa.invalid/"), "x");
        await Assert.ThrowsAnyAsync<Exception>(() => authority.StampAsync(new byte[32], CancellationToken.None));
        Assert.Equal("application/timestamp-query", handler.ContentType);
        var down = new Rfc3161TimestampAuthority(new HttpClient(new StubHandler(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable))), new Uri("https://tsa.invalid/"), "x");
        await Assert.ThrowsAsync<HttpRequestException>(() => down.StampAsync(new byte[32], CancellationToken.None));
    }

    private sealed class StubHandler(HttpResponseMessage response) : HttpMessageHandler
    {
        public string? ContentType;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            ContentType = request.Content?.Headers.ContentType?.MediaType;
            return Task.FromResult(response);
        }
    }
}
