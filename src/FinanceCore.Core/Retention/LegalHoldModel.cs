using FinanceCore.Core.Masters;

namespace FinanceCore.Core.Retention;

/// <summary>Payload of legal-holds:place (12, 4.4, 13). TENANT takes no company and no partner, COMPANY a company, PARTNER a partner, DOCUMENT_SET a company and the journal documents of that
/// company. Reason, authority and case reference are mandatory.</summary>
public sealed record PlaceLegalHoldRequest(
    string Scope, Guid? CompanyId, Guid? PartnerId, string Reason, string Authority, string CaseReference, IReadOnlyList<Guid>? DocumentIds = null);

/// <summary>Payload of legal-holds:add-documents: more documents of an active DOCUMENT_SET hold. Adding a document that is already in the hold changes nothing.</summary>
public sealed record AddLegalHoldDocumentsRequest(Guid HoldId, IReadOnlyList<Guid> DocumentIds);

/// <summary>Payload of legal-holds:release: the reason is mandatory (12, 13). A hold is released once.</summary>
public sealed record ReleaseLegalHoldRequest(Guid HoldId, string Reason);

public sealed record LegalHoldResult(Guid HoldId, string Scope, string Status, int DocumentCount);

public static class LegalHolds
{
    public const string Permission = "hold.manage";
    public const string PlaceCommand = "legal-holds:place";
    public const string AddDocumentsCommand = "legal-holds:add-documents";
    public const string ReleaseCommand = "legal-holds:release";
    public const string ChangedEvent = "legal_hold.changed";
    public const int MaxDocumentsPerCall = 1000;

    public static readonly string[] Scopes = ["TENANT", "COMPANY", "PARTNER", "DOCUMENT_SET"];

    private static string Ids(IReadOnlyList<Guid>? ids) =>
        string.Join(',', (ids ?? []).Select(i => i.ToString("D")).Distinct().OrderBy(i => i, StringComparer.Ordinal));

    public static byte[] Fingerprint(PlaceLegalHoldRequest r) =>
        MasterRules.Fingerprint(PlaceCommand, string.Join('|', r.Scope, r.CompanyId?.ToString("D") ?? "~null", r.PartnerId?.ToString("D") ?? "~null", r.Reason, r.Authority, r.CaseReference, Ids(r.DocumentIds)));

    public static byte[] Fingerprint(AddLegalHoldDocumentsRequest r) =>
        MasterRules.Fingerprint(AddDocumentsCommand, string.Join('|', r.HoldId.ToString("D"), Ids(r.DocumentIds)));

    public static byte[] Fingerprint(ReleaseLegalHoldRequest r) =>
        MasterRules.Fingerprint(ReleaseCommand, string.Join('|', r.HoldId.ToString("D"), r.Reason));
}
