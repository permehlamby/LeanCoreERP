using FinanceCore.Core.Masters;

namespace FinanceCore.Core.Retention;

/// <summary>Payload of anonymisation:run (12, 4.3, 13). Mode DRY_RUN (default for a command) or EXECUTE. The scope is optional: a company, and the record classes
/// LEGAL_SNAPSHOT, ADDRESS_SNAPSHOT and PARTNER (default all three).</summary>
public sealed record AnonymisationRunRequest(string? Mode = null, Guid? CompanyId = null, IReadOnlyList<string>? RecordClasses = null);

public sealed record AnonymisationRunResult(
    Guid RunId, string RunType, string Mode, string Status, int SnapshotsAnonymised, int SkippedHold, int Failed, int ItemCount, bool HasMore,
    int PartnersAnonymised = 0, int SkippedRetention = 0, int SkippedOpenItems = 0, int SkippedActive = 0, int SkippedRequest = 0);

public static class Anonymisation
{
    public const string Permission = RetentionRules.Permission;
    public const string RunCommand = "anonymisation:run";
    public const string AppliedEvent = "retention.applied";
    public const string AnonymisedEvent = "partner.anonymised";
    public const string ScheduledActor = "job:anonymisation";
    /// <summary>The most snapshots one run takes. More are left for the next run, the result says so (`has_more`).</summary>
    public const int MaxCandidatesPerClass = 5000;

    public static readonly string[] Modes = ["DRY_RUN", "EXECUTE"];
    public static readonly string[] SnapshotClasses = ["LEGAL_SNAPSHOT", "ADDRESS_SNAPSHOT", "PARTNER"];
    public const string RecomputedEvent = "retention.recomputed";

    public static string ModeOf(AnonymisationRunRequest r) => r.Mode ?? "DRY_RUN";
    public static string[] ClassesOf(AnonymisationRunRequest r) =>
        (r.RecordClasses is { Count: > 0 } c ? c.Distinct() : SnapshotClasses).OrderBy(x => x, StringComparer.Ordinal).ToArray();

    /// <summary>The scope as it is stored with the run: the same text for the same request, so a replay with another request is recognised.</summary>
    public static string ScopeJson(AnonymisationRunRequest r) =>
        System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["company_id"] = r.CompanyId?.ToString("D"), ["record_classes"] = ClassesOf(r)
        });

    public static byte[] Fingerprint(AnonymisationRunRequest r) =>
        MasterRules.Fingerprint(RunCommand, string.Join('|', ModeOf(r), r.CompanyId?.ToString("D") ?? "~null", string.Join(',', ClassesOf(r))));
}
