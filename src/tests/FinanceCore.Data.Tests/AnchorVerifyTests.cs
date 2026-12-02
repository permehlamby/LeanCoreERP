using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using FinanceCore.Core.Chains;
using FinanceCore.Core.Closing;
using FinanceCore.Core.Commands;
using FinanceCore.Core.Posting;
using Npgsql;

namespace FinanceCore.Data.Tests;

/// <summary>chains:verify and the stored anchors (02, 9.5, 06, 7.3, F-IMPL-128).</summary>
[Collection("db")]
public class AnchorVerifyTests
{
    /// <summary>A timestamp authority of the test: a real RFC 3161 token over the digest, signed by a self-signed key. `Override` answers for another digest.</summary>
    private sealed class TokenAuthority : ITimestampAuthority
    {
        public byte[]? Override;
        public bool Garbage;
        public bool Tamper;   // a byte of the signature value of a valid token is flipped: the content and its digest are intact, the signature does not verify
        public Task<TimestampResponse> StampAsync(byte[] digest, CancellationToken ct) =>
            Task.FromResult(new TimestampResponse(Garbage ? [1, 2, 3] : Tamper ? Tampered(digest) : Token(Override ?? digest), "test-tsa"));

        private static byte[] Tampered(byte[] digest)
        {
            byte[] token = Token(digest);
            token[^100] ^= 0xff;   // inside the signature value
            return token;
        }

        public static byte[] Token(byte[] digest)
        {
            var w = new AsnWriter(AsnEncodingRules.DER);
            using (w.PushSequence())
            {
                w.WriteInteger(1);
                w.WriteObjectIdentifier("1.2.3.4.1");
                using (w.PushSequence())
                {
                    using (w.PushSequence()) { w.WriteObjectIdentifier("2.16.840.1.101.3.4.2.1"); w.WriteNull(); }
                    w.WriteOctetString(digest);
                }
                w.WriteInteger(42);
                w.WriteGeneralizedTime(DateTimeOffset.UtcNow, omitFractionalSeconds: true);
            }
            using RSA rsa = RSA.Create(2048);
            var req = new CertificateRequest("CN=test tsa", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.8")], true));
            using X509Certificate2 cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
            var cms = new SignedCms(new ContentInfo(new Oid("1.2.840.113549.1.9.16.1.4"), w.Encode()), false);
            var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, cert) { DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1"), IncludeOption = X509IncludeOption.EndCertOnly };
            var ess = new AsnWriter(AsnEncodingRules.DER);
            using (ess.PushSequence()) using (ess.PushSequence()) using (ess.PushSequence()) ess.WriteOctetString(SHA256.HashData(cert.RawData));
            signer.SignedAttributes.Add(new AsnEncodedData(new Oid("1.2.840.113549.1.9.16.2.47"), ess.Encode()));
            cms.ComputeSignature(signer);
            return cms.Encode();
        }
    }

    private static string Describe<T>(CommandResult<T> r) => RevaluationTests.Describe(r);

    private static async Task<TestTenant> AnchoredAsync(ITimestampAuthority? authority)
    {
        var t = await TestTenant.CreateReadyAsync();
        var posted = await new JournalDocumentPoster(t.App).PostAsync(t.TenantId, t.Context("p1"), t.Journal(postingDate: "2026-03-15", amount: 100m));
        Assert.True(posted.Status == CommandStatus.Ok, Describe(posted));
        var created = await new AnchorCommands(t.App).CreateAsync(t.TenantId, t.Context("a1", "anchor.create"), new(t.CompanyId, "LEDGER"));
        Assert.True(created.Status == CommandStatus.Ok, Describe(created));
        if (authority is not null) await new AnchorJobs(t.App).StampPendingAsync(t.TenantId, authority);
        return t;
    }

    private static async Task<ChainVerificationResult> VerifyAsync(TestTenant t, string chainType = "LEDGER")
    {
        var v = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + Guid.NewGuid().ToString("N")[..8], "chain.verify"), new(t.CompanyId, chainType));
        Assert.True(v.Status == CommandStatus.Ok, Describe(v));
        return v.Value!;
    }

    private static string[] Codes(ChainVerificationResult v) => v.Breaks.Select(b => b.Code).ToArray();

    private static async Task InsertAnchorAsync(TestTenant t, long seq, byte[] rowHash, DateTime at, byte[]? digest = null)
    {
        byte[] d = digest ?? AnchorHash.Digest(t.TenantId, t.CompanyId, "LEDGER", t.LedgerId.ToString("D"), seq, rowHash, at);
        await using var admin = await t.OpenAdminAsync();
        await using var cmd = new NpgsqlCommand(
            "insert into core.chain_anchor (tenant_id, company_id, chain_type, scope_key, chain_seq, row_hash, anchored_at, anchor_digest) values (@t, @c, 'LEDGER', @s, @q, @h, @at, @d)", admin);
        cmd.Parameters.AddWithValue("t", t.TenantId); cmd.Parameters.AddWithValue("c", t.CompanyId); cmd.Parameters.AddWithValue("s", t.LedgerId.ToString("D"));
        cmd.Parameters.AddWithValue("q", seq); cmd.Parameters.AddWithValue("h", rowHash);
        cmd.Parameters.Add(new NpgsqlParameter("at", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = at });
        cmd.Parameters.AddWithValue("d", d);
        await cmd.ExecuteNonQueryAsync();
    }

    private static DateTime Micro(DateTime n) => new(n.Ticks - n.Ticks % 10, DateTimeKind.Utc);

    [Fact]
    public async Task APendingAndAStampedAnchorOfAnIntactChainVerifyWithoutBreaksOrWarnings()
    {
        var t = await AnchoredAsync(null);
        var pending = await VerifyAsync(t);
        Assert.True(pending.Ok, string.Join("; ", pending.Breaks.Select(b => b.Code)));
        Assert.Empty(pending.Warnings!);

        await new AnchorJobs(t.App).StampPendingAsync(t.TenantId, new TokenAuthority());
        var stamped = await VerifyAsync(t);
        Assert.True(stamped.Ok, string.Join("; ", stamped.Breaks.Select(b => b.Code + " " + b.Detail)));
        Assert.Empty(stamped.Warnings!);
    }

    [Fact]
    public async Task APendingAnchorPastTheDeadlineIsAWarningAndDoesNotFailTheChain()
    {
        var t = await AnchoredAsync(null);
        byte[] head = await t.ScalarAsync<byte[]>("select last_hash from core.chain_head where tenant_id = @t and company_id = @c and chain_type = 'LEDGER'", ("c", t.CompanyId));
        await InsertAnchorAsync(t, 1, head, Micro(DateTime.UtcNow.AddDays(-3)));
        var v = await VerifyAsync(t);
        Assert.True(v.Ok, string.Join("; ", v.Breaks.Select(b => b.Code + " " + b.Detail)));
        var w = Assert.Single(v.Warnings!);
        Assert.Equal(("ANCHOR.PENDING_OVERDUE", 1L), (w.Code, w.ChainSeq));
    }

    [Fact]
    public async Task AnAnchorThatDoesNotMatchTheChainBreaksIt()
    {
        var t = await AnchoredAsync(null);
        byte[] wrong = new byte[32]; wrong[0] = 9;
        DateTime at = Micro(DateTime.UtcNow);
        await InsertAnchorAsync(t, 1, wrong, at);                                              // another row hash than the chain has
        await InsertAnchorAsync(t, 1, await t.ScalarAsync<byte[]>("select last_hash from core.chain_head where tenant_id = @t and company_id = @c and chain_type = 'LEDGER'", ("c", t.CompanyId)),
            at.AddSeconds(1), digest: wrong);                                                  // a digest that is not the hash of the columns
        await InsertAnchorAsync(t, 7, wrong, at.AddSeconds(2));                                // beyond the head
        var v = await VerifyAsync(t);
        Assert.False(v.Ok);
        Assert.Contains("ANCHOR.HASH_MISMATCH", Codes(v));
        Assert.Contains("ANCHOR.DIGEST_MISMATCH", Codes(v));
        Assert.Contains("ANCHOR.AHEAD_OF_CHAIN", Codes(v));
        Assert.Equal(1L, v.FirstBreakSeq);
        // a range keeps the breaks inside it
        var range = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("vr", "chain.verify"), new(t.CompanyId, "LEDGER", FromSeq: 5, ToSeq: 9));
        Assert.Equal(["ANCHOR.AHEAD_OF_CHAIN"], Codes(range.Value!));
    }

    [Fact]
    public async Task AStampedAnchorWhoseTokenIsNotOverItsDigestOrNoTokenBreaksTheChain()
    {
        var other = await AnchoredAsync(new TokenAuthority { Override = new byte[32] });
        Assert.Equal(["ANCHOR.TOKEN_DIGEST_MISMATCH"], Codes(await VerifyAsync(other)));

        var garbage = await AnchoredAsync(new TokenAuthority { Garbage = true });
        Assert.Equal(["ANCHOR.TOKEN_INVALID"], Codes(await VerifyAsync(garbage)));
    }

    [Fact]
    public async Task ATokenWithAFlippedSignatureByteIsNoValidTokenAndBreaksTheChain()
    {
        var t = await AnchoredAsync(new TokenAuthority { Tamper = true });
        var codes = Codes(await VerifyAsync(t));
        Assert.Equal(["ANCHOR.TOKEN_INVALID"], codes);   // decoding verifies the signature against the certificate that the token carries
    }

    [Fact]
    public async Task AChainWithoutAnchorsHasNoWarnings()
    {
        var t = await TestTenant.CreateReadyAsync();
        await new JournalDocumentPoster(t.App).PostAsync(t.TenantId, t.Context("p1"), t.Journal(postingDate: "2026-03-15", amount: 100m));
        var v = await VerifyAsync(t);
        Assert.True(v.Ok);
        Assert.Empty(v.Warnings!);
    }

    [Fact]
    public async Task TheAnchorsOfAHardCloseVerifyForEveryChainTypeThatHasOne()
    {
        var t = await YearEndTests.ClosedYearAsync();
        var types = await ChainTypesWithAnchorsAsync(t);
        Assert.Contains("PERIOD_EVENT", types);
        Assert.Contains("LEDGER", types);
        foreach (string type in types)
        {
            var v = await VerifyAsync(t, type);
            Assert.True(v.Ok, type + ": " + string.Join("; ", v.Breaks.Select(b => b.Code + " " + b.Detail)));
        }
    }

    private static async Task<List<string>> ChainTypesWithAnchorsAsync(TestTenant t)
    {
        var list = new List<string>();
        await using var admin = await t.OpenAdminAsync();
        await using var cmd = new NpgsqlCommand("select distinct chain_type from core.chain_anchor where tenant_id = @t order by 1", admin);
        cmd.Parameters.AddWithValue("t", t.TenantId);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add(r.GetString(0));
        return list;
    }
}
