using FinanceCore.Core.Hashing;

namespace FinanceCore.Core.Closing;

/// <summary>Payload of anchors:create (06, 7.3): one chain type, and for LEDGER optionally one ledger. Without a scope key every ledger of the company is anchored.</summary>
public sealed record CreateAnchorsRequest(Guid CompanyId, string ChainType, string? ScopeKey = null);

/// <summary>One anchor request that anchors:create wrote (state PENDING until the job stamps it).</summary>
public sealed record AnchorRef(Guid AnchorId, string ChainType, string ScopeKey, long ChainSeq, string AnchorState);

/// <summary>The result of anchors:create. A head that has not moved since its newest anchor gets no new anchor and is counted in <c>Unchanged</c> (02, 9.5: daily per chain).</summary>
public sealed record CreateAnchorsResult(Guid CompanyId, IReadOnlyList<AnchorRef> Anchors, int Unchanged);

/// <summary>The answer of a timestamp authority: the RFC 3161 token (DER) over the anchor digest and the id of the authority (02, 9.5, 20, 9).</summary>
public sealed record TimestampResponse(byte[] Token, string AuthorityId);

/// <summary>The timestamp authority (20, 9, ADR-215). The implementation sends the digest as an RFC 3161 request. It must throw when the authority does not answer or the token does not cover the digest.</summary>
public interface ITimestampAuthority
{
    Task<TimestampResponse> StampAsync(byte[] digest, CancellationToken ct);
}

/// <summary>The result of one run of the stamping job.</summary>
public sealed record AnchorStampResult(int Stamped, int Failed, int StillPending);

public static class AnchorRules
{
    public const string CreatePermission = "anchor.create";
    public const string CreateCommand = "anchors:create";
    public const string JobActor = "job:anchor-stamp";
    public const string FailedEvent = "anchor.stamp_failed";

    private static readonly FieldSpec[] CreateSpec = [new("company_id", FieldType.Id), new("chain_type", FieldType.Text), new("scope_key", FieldType.Text, true)];

    public static byte[] Fingerprint(CreateAnchorsRequest r) => Periods.CommandFingerprint.Compute(CreateCommand, CreateSpec,
        new Dictionary<string, object?> { ["company_id"] = r.CompanyId, ["chain_type"] = r.ChainType, ["scope_key"] = r.ScopeKey });
}
