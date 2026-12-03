using FinanceCore.Core.Commands;

namespace FinanceCore.Data.Tests;

/// <summary>invoice-issue-records:list (09, 4.2, 12, 11, F-IMPL-141).</summary>
[Collection("db")]
public class InvoiceIssueReadTests
{
    private static string[] Codes<T>(CommandResult<T> r) => RevaluationTests.Codes(r);
    private static string Sha(char c) => new(c, 64);

    private static Task AddAsync(TestTenant t, string kind, Guid invoice, string channel, string issuedAt, char sha, string key) =>
        t.ExecuteAsync(
            "insert into core.invoice_issue_record (tenant_id, company_id, invoice_kind, invoice_id, format, document_reference, document_sha256, issued_at, delivery_channel, recorded_by, source_system, correlation_id, idempotency_key) " +
            "values (@t, @c, @k, @i, 'PDF', 'file://' || @key, decode(@h, 'hex'), @at::timestamptz, @ch, 'x', 'TEST', 'corr', @key)",
            ("k", kind), ("i", invoice), ("ch", channel), ("at", issuedAt), ("h", Sha(sha)), ("key", key));

    [Fact]
    public async Task TheIssueRecordsAreListedOldestFirstWithTheirFilters()
    {
        var t = await TestTenant.CreateReadyAsync();
        var reads = new InvoiceIssueReads(t.App);
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        await AddAsync(t, "SALES", a, "EMAIL", "2026-03-02T10:00:00Z", 'a', "k1");
        await AddAsync(t, "SALES", a, "PEPPOL", "2026-03-05T10:00:00Z", 'b', "k2");   // a re-issue of the same invoice
        await AddAsync(t, "PURCHASE", b, "PORTAL", "2026-03-03T10:00:00Z", 'c', "k3");
        var ctx = t.Context("l1", "read.ledger");

        var all = await reads.ListAsync(t.TenantId, ctx, new());
        Assert.Equal(["k1", "k3", "k2"], all.Value!.Items.Select(i => i.DocumentReference[7..]).ToArray());
        Assert.Equal(Sha('a'), all.Value.Items[0].DocumentSha256);
        Assert.Equal(2, (await reads.ListAsync(t.TenantId, ctx, new(InvoiceId: a))).Value!.Items.Count);
        Assert.Equal("PURCHASE", Assert.Single((await reads.ListAsync(t.TenantId, ctx, new(InvoiceKind: "PURCHASE"))).Value!.Items).InvoiceKind);
        Assert.Equal("PEPPOL", Assert.Single((await reads.ListAsync(t.TenantId, ctx, new(DeliveryChannel: "PEPPOL"))).Value!.Items).DeliveryChannel);
        Assert.Equal(b, Assert.Single((await reads.ListAsync(t.TenantId, ctx, new(DocumentSha256: Sha('C').ToUpperInvariant()))).Value!.Items).InvoiceId);
        Assert.Single((await reads.ListAsync(t.TenantId, ctx, new(IssuedFrom: DateTimeOffset.Parse("2026-03-04T00:00:00Z")))).Value!.Items);
        Assert.Equal(2, (await reads.ListAsync(t.TenantId, ctx, new(IssuedTo: DateTimeOffset.Parse("2026-03-03T23:00:00Z")))).Value!.Items.Count);

        var page = (await reads.ListAsync(t.TenantId, ctx, new(Limit: 2))).Value!;
        Assert.Equal((2, true), (page.Items.Count, page.Page.NextCursor is not null));
        var rest = (await reads.ListAsync(t.TenantId, ctx, new(Limit: 2, Cursor: page.Page.NextCursor))).Value!;
        Assert.Equal(("k2", null), (rest.Items.Single().DocumentReference[7..], rest.Page.NextCursor));

        Assert.Equal(["READ.INVALID_FILTER"], Codes(await reads.ListAsync(t.TenantId, ctx, new(InvoiceKind: "OTHER"))));
        Assert.Equal(["READ.INVALID_FILTER"], Codes(await reads.ListAsync(t.TenantId, ctx, new(DocumentSha256: "xyz"))));
        Assert.Equal(["READ.CURSOR_INVALID"], Codes(await reads.ListAsync(t.TenantId, ctx, new(Cursor: "garbage"))));
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await reads.ListAsync(t.TenantId, t.Context("l2"), new())));
    }
}
