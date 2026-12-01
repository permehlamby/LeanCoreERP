namespace FinanceCore.Core.Chains;

/// <summary>Payload of chains:verify (06, 7.4). <c>from_seq</c> and <c>to_seq</c> limit the answer to a range of sequence numbers.</summary>
public sealed record VerifyChainRequest(Guid CompanyId, string ChainType, string? ScopeKey = null, long? FromSeq = null, long? ToSeq = null);

/// <summary>One break found by the verification. The kind is one of 06, 7.4 (hash, link, gap, balance, number_continuity, s_column_mismatch, digest_mismatch)
/// or, for what that row does not name, head, structure or snapshot. The code is the stable name of the check.</summary>
public sealed record ChainBreak(string Kind, string Code, long? ChainSeq, string Detail);

/// <summary>The answer of chains:verify: OK, or the breaks with the first broken sequence number (06, 7.4). A chain with breaks is a successful command.</summary>
public sealed record ChainVerificationResult(
    string ChainType, string ScopeKey, bool Ok, long Checked, long? FirstBreakSeq, IReadOnlyList<ChainBreak> Breaks, IReadOnlyList<ChainWarning>? Warnings = null);

/// <summary>A finding that does not fail the chain (06, 7.3): an anchor that is still PENDING beyond its deadline (02, 9.5, A2).</summary>
public sealed record ChainWarning(string Code, long? ChainSeq, string Detail);

public static class ChainRules
{
    public static readonly IReadOnlyList<string> ChainTypes = ["LEDGER", "CLEARING", "PERIOD_EVENT", "VAT_RETURN", "STOCK", "FULFILMENT"];
    public static readonly IReadOnlyList<string> BuiltChainTypes = ["LEDGER", "CLEARING", "PERIOD_EVENT", "VAT_RETURN", "STOCK", "FULFILMENT"];

    /// <summary>The kind of break (06, 7.4) that a check belongs to.</summary>
    public static string KindOf(string code) => code switch
    {
        "ANCHOR.HASH_MISMATCH" or "CHAIN.ROW_HASH_MISMATCH" or "CHAIN.HASH_VERSION_UNSUPPORTED" => "hash",
        "CHAIN.PREV_HASH_MISMATCH" => "link",
        "CHAIN.SEQUENCE_GAP" => "gap",
        "DOCUMENT.NOT_BALANCED" or "CLEARING.NOT_BALANCED" or "OPEN_ITEM.OVER_CLEARED" => "balance",
        "NUMBER.GAP" => "number_continuity",
        "PERIOD.STATUS_MISMATCH" or "OPEN_ITEM.CACHE_MISMATCH" => "s_column_mismatch",
        "ANCHOR.DIGEST_MISMATCH" or "ANCHOR.TOKEN_DIGEST_MISMATCH" or "CLEARING.DOCUMENT_MISMATCH" or "STOCK.DETAIL_DIGEST_MISMATCH" or "STOCK.MOVEMENT_DIGEST_MISMATCH" or "FULFILMENT.LINE_DIGEST_MISMATCH" or "FULFILMENT.DETAIL_DIGEST_MISMATCH" => "digest_mismatch",
        "ANCHOR.AHEAD_OF_CHAIN" or "CHAIN.HEAD_MISSING" or "CHAIN.HEAD_MISMATCH" or "CHAIN.HEAD_HASH_MISMATCH" => "head",
        var c when c.StartsWith("SNAPSHOT.", StringComparison.Ordinal) => "snapshot",
        _ => "structure"
    };
}
