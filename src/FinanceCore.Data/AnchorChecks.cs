using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using FinanceCore.Core.Chains;
using FinanceCore.Core.Closing;
using Npgsql;

namespace FinanceCore.Data;

/// <summary>
/// The anchor part of chains:verify (02, 9.5, 06, 7.3): compares the stored anchors of a chain with the recomputed chain. Per anchor it recomputes the digest from the stored
/// columns, finds the row hash of the chain at the anchored sequence and compares it with the stored one, checks that the sequence is not beyond the head, and for a STAMPED
/// anchor that the stored token decodes and covers the digest (message imprint). A PENDING anchor is checked against the chain like any other and states that no external timestamp
/// exists yet; one older than anchor_pending_deadline hours is a warning and never fails the chain. The signature and the certificate chain of the authority are not checked here: a
/// verifier needs only the token, the digest and the certificate chain of the authority (20, 9).
/// </summary>
internal static class AnchorChecks
{
    public sealed record Result(long Checked, List<VerificationProblem> Problems, List<ChainWarning> Warnings);

    private static string? RowHashSql(string chainType) => chainType switch
    {
        "LEDGER" => "select row_hash from core.journal_document where tenant_id = @t and company_id = @c and ledger_id::text = @s and chain_seq = @q",
        "CLEARING" => "select row_hash from core.clearing where tenant_id = @t and company_id = @c and chain_seq = @q",
        "PERIOD_EVENT" => "select row_hash from core.period_event where tenant_id = @t and company_id = @c and event_seq = @q",
        "VAT_RETURN" => "select row_hash from core.vat_return where tenant_id = @t and company_id = @c and chain_seq = @q",
        "STOCK" => "select row_hash from core.stock_document where tenant_id = @t and company_id = @c and chain_seq = @q",
        "FULFILMENT" => "select row_hash from core.fulfilment_nodes(@t, @c) where chain_seq = @q",
        _ => null
    };

    public static async Task<Result> CheckAsync(NpgsqlDataSource source, Guid tenantId, Guid companyId, string chainType, string scopeKey, CancellationToken ct)
    {
        var problems = new List<VerificationProblem>();
        var warnings = new List<ChainWarning>();
        var anchors = new List<(Guid Id, long Seq, byte[] Hash, DateTime At, byte[] Digest, string State, byte[]? Token)>();
        long headSeq = 0; int deadlineHours;
        DateTime now;
        await using (TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Read, ct: ct))
        {
            await using (var cmd = tx.Command(
                "select anchor_id, chain_seq, row_hash, anchored_at, anchor_digest, anchor_state, timestamp_token from core.chain_anchor " +
                "where tenant_id = @t and company_id = @c and chain_type = @type and scope_key = @s order by chain_seq, anchored_at"))
            {
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId);
                cmd.Parameters.AddWithValue("type", chainType); cmd.Parameters.AddWithValue("s", scopeKey);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                    anchors.Add((r.GetGuid(0), r.GetInt64(1), (byte[])r[2], DateTime.SpecifyKind(r.GetDateTime(3), DateTimeKind.Utc), (byte[])r[4], r.GetString(5), r.IsDBNull(6) ? null : (byte[])r[6]));
            }
            if (anchors.Count == 0) return new Result(0, problems, warnings);
            await using (var cmd = tx.Command("select last_seq from core.chain_head where tenant_id = @t and company_id = @c and chain_type = @type and scope_key = @s"))
            {
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId);
                cmd.Parameters.AddWithValue("type", chainType); cmd.Parameters.AddWithValue("s", scopeKey);
                headSeq = await cmd.ExecuteScalarAsync(ct) is long l ? l : 0;
            }
            await using (var cmd = tx.Command("select anchor_pending_deadline, now() from core.tenant_setting where tenant_id = @t"))
            {
                cmd.Parameters.AddWithValue("t", tenantId);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                deadlineHours = await r.ReadAsync(ct) ? r.GetInt16(0) : 24;
                now = DateTime.UtcNow;
            }
            string? sql = RowHashSql(chainType);
            foreach (var a in anchors)
            {
                byte[] digest = AnchorHash.Digest(tenantId, companyId, chainType, scopeKey, a.Seq, a.Hash, a.At);
                if (!digest.AsSpan().SequenceEqual(a.Digest))
                    problems.Add(new("ANCHOR.DIGEST_MISMATCH", a.Seq, $"anchor {a.Id:D}: the digest is not the hash of the stored columns"));
                if (a.Seq > headSeq)
                    problems.Add(new("ANCHOR.AHEAD_OF_CHAIN", a.Seq, $"anchor {a.Id:D}: sequence {a.Seq} is beyond the head {headSeq}"));
                else if (a.Seq >= 1 && sql is not null)
                {
                    await using var cmd = tx.Command(sql);
                    cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("q", a.Seq);
                    if (chainType == "LEDGER") cmd.Parameters.AddWithValue("s", scopeKey);
                    if (await cmd.ExecuteScalarAsync(ct) is not byte[] actual)
                        problems.Add(new("ANCHOR.HASH_MISMATCH", a.Seq, $"anchor {a.Id:D}: the chain has no row at sequence {a.Seq}"));
                    else if (!actual.AsSpan().SequenceEqual(a.Hash))
                        problems.Add(new("ANCHOR.HASH_MISMATCH", a.Seq, $"anchor {a.Id:D}: the row hash at sequence {a.Seq} differs from the anchored one"));
                }
                if (a.State == "STAMPED")
                {
                    if (a.Token is null || !Rfc3161TimestampToken.TryDecode(a.Token, out Rfc3161TimestampToken? token, out _))
                        problems.Add(new("ANCHOR.TOKEN_INVALID", a.Seq, $"anchor {a.Id:D}: the stored token is not an RFC 3161 token"));
                    else
                    {
                        if (token.TokenInfo.HashAlgorithmId.Value != "2.16.840.1.101.3.4.2.1" || !token.TokenInfo.GetMessageHash().Span.SequenceEqual(a.Digest))
                            problems.Add(new("ANCHOR.TOKEN_DIGEST_MISMATCH", a.Seq, $"anchor {a.Id:D}: the token does not cover the anchor digest"));
                    }
                }
                else if (now - a.At > TimeSpan.FromHours(deadlineHours))
                    warnings.Add(new("ANCHOR.PENDING_OVERDUE", a.Seq, $"anchor {a.Id:D} has been PENDING for more than {deadlineHours} hours: no external timestamp exists"));
            }
        }
        return new Result(anchors.Count, problems, warnings);
    }
}
