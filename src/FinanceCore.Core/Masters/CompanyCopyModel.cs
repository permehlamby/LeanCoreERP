namespace FinanceCore.Core.Masters;

/// <summary>
/// companies:copy-setup (07, 11.5, F-IMPL-163): the basic set-up of one company is copied to another company in DRAFT in the same tenant and country.
/// With dry_run the command reads and reports what it would create and writes nothing. The inputs are the facts of the target: the date the set-up takes
/// effect from (the first day of its first fiscal year) and, when the source has a VAT registration, the VAT id of the target.
/// </summary>
public sealed record CopyCompanySetupRequest(
    Guid SourceCompanyId, Guid TargetCompanyId, DateOnly FirstFiscalYearStart, string? VatId = null, string? FilingFrequency = null,
    string? EcListFrequency = null, string? CorrectionMethod = null, bool DryRun = false);

/// <summary>One object of the copy. Action: CREATED, WOULD_CREATE (dry run), SKIPPED_EXISTS (the target has it, create-only) or NOT_COPIED (with the reason in Detail).</summary>
public sealed record CopyItem(string EntityType, string Key, string Action, string? Detail = null);

public sealed record CopySetupResult(
    bool DryRun, Guid SourceCompanyId, Guid TargetCompanyId, IReadOnlyList<CopyItem> Items, int Created, int Skipped, Guid? CopyId);
