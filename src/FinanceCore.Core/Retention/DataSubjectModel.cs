using FinanceCore.Core.Masters;

namespace FinanceCore.Core.Retention;

/// <summary>Payload of data-subject-requests:create (12, 5.1). The partner is of kind PERSON. ReceivedAt defaults to now, DueDate to the received date plus the response period of the tenant.</summary>
public sealed record CreateDataSubjectRequest(Guid PartnerId, string RequestType, DateTime? ReceivedAt = null, DateOnly? DueDate = null, string? Notes = null);

/// <summary>Payload of data-subject-requests:update-status: RECEIVED to IN_PROGRESS.</summary>
public sealed record UpdateDataSubjectStatusRequest(Guid RequestId, string Status, string? Notes = null);

/// <summary>Payload of data-subject-requests:decide. FULFILLED keeps the request IN_PROGRESS until it is completed, a REFUSED_ code closes it as REFUSED, PARTIAL as PARTIALLY_COMPLETED.</summary>
public sealed record DecideDataSubjectRequest(Guid RequestId, string DecisionCode, string? Notes = null);

/// <summary>Payload of data-subject-requests:complete: a FULFILLED request is closed as COMPLETED, with a reference to what fulfilled it.</summary>
public sealed record CompleteDataSubjectRequest(Guid RequestId, string? OutcomeRef = null, string? Notes = null);

/// <summary>Payload of data-subject-requests:withdraw.</summary>
public sealed record WithdrawDataSubjectRequest(Guid RequestId, string? Notes = null);

public sealed record DataSubjectRequestResult(
    Guid RequestId, Guid PartnerId, string RequestType, string Status, string? DecisionCode, DateOnly DueDate, DateOnly? BlockingUntil, string RestrictionStatus);

public static class DataSubjectRequests
{
    public const string Permission = "dsr.manage";
    public const string CreateCommand = "data-subject-requests:create";
    public const string UpdateStatusCommand = "data-subject-requests:update-status";
    public const string DecideCommand = "data-subject-requests:decide";
    public const string CompleteCommand = "data-subject-requests:complete";
    public const string WithdrawCommand = "data-subject-requests:withdraw";
    public const string ReceivedEvent = "dsr.received";
    public const string DecidedEvent = "dsr.decided";
    public const string RestrictedEvent = "partner.restricted";

    public static readonly string[] RequestTypes = ["ACCESS", "RECTIFICATION", "ERASURE", "RESTRICTION", "OBJECTION", "PORTABILITY"];
    public static readonly string[] DecisionCodes = ["FULFILLED", "REFUSED_RETENTION", "REFUSED_HOLD", "REFUSED_NOT_APPLICABLE", "PARTIAL"];
    public static readonly string[] OpenStatuses = ["RECEIVED", "IN_PROGRESS"];

    /// <summary>The status a decision gives (12, 5.1, 5.2).</summary>
    public static string StatusOf(string decisionCode) => decisionCode switch
    {
        "FULFILLED" => "IN_PROGRESS",
        "PARTIAL" => "PARTIALLY_COMPLETED",
        _ => "REFUSED"
    };

    /// <summary>
    /// Whether a request restricts the processing of its partner (12, 5.2, 5.3). A RESTRICTION or OBJECTION restricts while it is open and once it is completed. An ERASURE that was refused
    /// or only partly done restricts until the partner is anonymised. Everything else, and every withdrawn request, restricts nothing.
    /// </summary>
    public static bool Restricts(string requestType, string status) =>
        requestType is "RESTRICTION" or "OBJECTION" ? status is "RECEIVED" or "IN_PROGRESS" or "COMPLETED"
        : requestType == "ERASURE" && status is "REFUSED" or "PARTIALLY_COMPLETED";

    private static string Text(string? s) => s ?? "~null";

    public static byte[] Fingerprint(CreateDataSubjectRequest r) =>
        MasterRules.Fingerprint(CreateCommand, string.Join('|', r.PartnerId.ToString("D"), r.RequestType, r.ReceivedAt?.ToUniversalTime().ToString("O") ?? "~now", r.DueDate?.ToString("O") ?? "~default", Text(r.Notes)));
    public static byte[] Fingerprint(UpdateDataSubjectStatusRequest r) => MasterRules.Fingerprint(UpdateStatusCommand, string.Join('|', r.RequestId.ToString("D"), r.Status, Text(r.Notes)));
    public static byte[] Fingerprint(DecideDataSubjectRequest r) => MasterRules.Fingerprint(DecideCommand, string.Join('|', r.RequestId.ToString("D"), r.DecisionCode, Text(r.Notes)));
    public static byte[] Fingerprint(CompleteDataSubjectRequest r) => MasterRules.Fingerprint(CompleteCommand, string.Join('|', r.RequestId.ToString("D"), Text(r.OutcomeRef), Text(r.Notes)));
    public static byte[] Fingerprint(WithdrawDataSubjectRequest r) => MasterRules.Fingerprint(WithdrawCommand, string.Join('|', r.RequestId.ToString("D"), Text(r.Notes)));
}
