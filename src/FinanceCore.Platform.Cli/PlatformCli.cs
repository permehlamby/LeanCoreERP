using FinanceCore.Core.Closing;
using System.Globalization;
using System.Security.Cryptography;
using FinanceCore.Core.Packages;
using FinanceCore.Data;

namespace FinanceCore.Platform.Cli;

/// <summary>
/// The platform CLI (C1, C2): the operator's way to create a tenant and a company, apply a country package, add exchange rates and activate. It
/// works on the database with the migration role (FINANCECORE_ADMIN_DB) and is not part of the API (ADR-213, 12, 13). Exit code 0 is done, 1 is a
/// refusal with a stable code, 2 is a usage error.
/// </summary>
public sealed class PlatformCli(PlatformProvisioner provisioner, TextWriter output, MigrationRunner? migrations = null, CountryPackageApplier? applier = null,
    AnchorRun? anchors = null, Func<string, string, ITimestampAuthority>? authorityFactory = null, AnonymisationSchedule? anonymisation = null)
{
    public const string Usage = """
        financecore-platform <command> [options]

          tenant create   --code <code> --name <name> [--purpose PRODUCTION|REHEARSAL|TEST] [--currencies DKK,EUR]
          tenant list
          company create  --tenant <code> --code <code> --name <legal name> --country <DK> --currency <DKK>
                          [--reporting <EUR>] [--group-currency <EUR>] [--first-month <1-12>] [--valid-from <yyyy-MM-dd>]
          company list    --tenant <code>
          company setup   --tenant <code> --company <code> --package <dk-minimal> [--year <yyyy>] [--activate]
          company activate --tenant <code> --company <code>
          rate add        --tenant <code> --from <DKK> --to <EUR> --date <yyyy-MM-dd> --rate <0.134> [--type SPOT|CLOSING]
          package list
          package list-applied --tenant <code> --company <code>
          package keygen  --out <prefix> --key-id <id>
          package pack    --dir <country-packages/DK> --key <private.pem> --key-id <id> --out <directory>
          package verify  --archive <DK-0.4.1.tar> --trust <trust-set.json> [--purpose PRODUCTION|REHEARSAL|TEST]
          package apply-core --tenant <code> --company <code> --dir <country-packages> --package <DK> --first-fiscal-year-start <yyyy-mm-dd>
          package apply-vat --tenant <code> --company <code> (--dir <country-packages> | --archive-dir <directory> --trust <trust-set.json>) --package <DK> --vat-id <DK12345678>
                          --filing-frequency <MONTHLY|QUARTERLY|HALF_YEARLY|YEARLY> --vat-profile <1-4> --first-fiscal-year-start <yyyy-MM-dd>
                          [--currency <DKK|SEK>] [--ec-list-frequency <MONTHLY|QUARTERLY>] [--correction-method <ADJUST_NEXT|SUPPLEMENTARY|REPLACEMENT>]
                          [--include-special-codes] [--pro-rata-rate <pct>] [--estimate-rate <pct>] [--sector-rate <pct>] [--area-rate <pct>]
          anchors run     --tenant <code> --tsa-url <https://...> [--tsa-id <id>] [--day <yyyy-MM-dd>]
          anonymisation run --tenant <code> [--day <yyyy-MM-dd>]
          db status       [--dir <db/migrations>]
          db migrate      [--dir <db/migrations>] [--dry-run]

        A PRODUCTION tenant takes signed archives only (--archive-dir). pack and keygen make development keys and archives: a release key lives in a KMS or an HSM (20, 11).
        The database comes from FINANCECORE_ADMIN_DB (a postgresql:// URI or an Npgsql connection string).
        anchors run is the daily run of the anchors (02, 9.5): the anchor requests of every active company, then the stamping with the RFC 3161 authority at --tsa-url. Run it once a day
        from a scheduler. A rehearsal tenant is skipped. A second run of the same day writes no new anchors.
        anonymisation run is the daily anonymisation run (12, 4.3): the personal data of snapshots and partners whose retention has passed. The first run of a tenant starts a dry-run period
        (tenant_setting.anonymisation_dry_run_weeks, default 4) in which nothing is changed and the report is the audit event retention.applied. Run it once a day from a scheduler.
        db migrate applies the numbered files of db/migrations that the database has not recorded, once each and in order. The file
        db/dist/finance-core-schema.sql is for an empty database only.
        """;

    public async Task<int> RunAsync(string[] args, CancellationToken ct = default)
    {
        try
        {
            var (words, options, flags) = Parse(args);
            string command = string.Join(' ', words.Take(2));
            switch (command)
            {
                case "tenant create": return await TenantCreate(options, ct);
                case "tenant list": return await TenantList(ct);
                case "company create": return await CompanyCreate(options, ct);
                case "company list": return await CompanyList(options, ct);
                case "company setup": return await CompanySetup(options, flags, ct);
                case "company activate": return await CompanyActivate(options, ct);
                case "rate add": return await RateAdd(options, ct);
                case "package list": return PackageList();
                case "package keygen": return PackageKeygen(options);
                case "package pack": return PackagePack(options);
                case "package verify": return PackageVerify(options);
                case "package apply-core": return await PackageApplyCore(options, ct);
                case "package apply-vat": return await PackageApplyVat(options, flags, ct);
                case "package list-applied": return await PackageListApplied(options, ct);
                case "anchors run": return await AnchorsRunCommand(options, ct);
                case "anonymisation run": return await AnonymisationRunCommand(options, ct);
                case "db status": return await DbStatus(options, ct);
                case "db migrate": return await DbMigrate(options, flags, ct);
                default:
                    output.WriteLine(Usage);
                    return 2;
            }
        }
        catch (UsageException e)
        {
            output.WriteLine("usage: " + e.Message);
            output.WriteLine();
            output.WriteLine(Usage);
            return 2;
        }
        catch (PackageException e)
        {
            output.WriteLine($"refused: {e.Code}: {e.Message}");
            return 1;
        }
        catch (ProvisioningException e)
        {
            output.WriteLine($"refused: {e.Code}: {e.Message}");
            return 1;
        }
    }

    // ---------------------------------------------------------------------------------------------------------
    private async Task<int> TenantCreate(Dictionary<string, string> o, CancellationToken ct)
    {
        var currencies = Opt(o, "currencies", "DKK,EUR").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var tenant = await provisioner.CreateTenantAsync(new(Req(o, "code"), Req(o, "name"), Opt(o, "purpose", "PRODUCTION").ToUpperInvariant(), currencies), ct);
        output.WriteLine($"tenant {tenant.Code} created ({tenant.TenantId}), purpose {tenant.Purpose}, currencies {string.Join(", ", currencies)}");
        return 0;
    }

    private async Task<int> TenantList(CancellationToken ct)
    {
        var tenants = await provisioner.ListTenantsAsync(ct);
        if (tenants.Count == 0) output.WriteLine("no tenants");
        foreach (var t in tenants) output.WriteLine($"{t.Code,-20} {t.Status,-10} {t.Purpose,-10} companies {t.Companies,-3} {t.Name} ({t.TenantId})");
        return 0;
    }

    private async Task<int> CompanyCreate(Dictionary<string, string> o, CancellationToken ct)
    {
        string local = Req(o, "currency").ToUpperInvariant();
        string? reporting = o.TryGetValue("reporting", out var r) ? r.ToUpperInvariant() : null;
        string group = Opt(o, "group-currency", reporting ?? local).ToUpperInvariant();
        int month = int.Parse(Opt(o, "first-month", "1"), CultureInfo.InvariantCulture);
        DateOnly from = o.TryGetValue("valid-from", out var vf) ? ParseDate(vf, "valid-from") : new DateOnly(DateTime.UtcNow.Year, 1, 1);
        var company = await provisioner.CreateCompanyAsync(
            new(Req(o, "tenant"), Req(o, "code"), Req(o, "name"), Req(o, "country").ToUpperInvariant(), local, reporting, group, month, from), ct);
        output.WriteLine($"company {company.Code} created ({company.CompanyId}) in DRAFT: {company.LegalName}, {company.Country}");
        return 0;
    }

    private async Task<int> CompanyList(Dictionary<string, string> o, CancellationToken ct)
    {
        Guid tenantId = await provisioner.RequireTenantAsync(Req(o, "tenant"), ct);
        var companies = await provisioner.ListCompaniesAsync(tenantId, ct);
        if (companies.Count == 0) output.WriteLine("no companies");
        foreach (var c in companies)
            output.WriteLine($"{c.Code,-12} {c.Status,-9} {c.Country} {c.PackageCode ?? "-",-12} {c.LegalName} ({c.CompanyId})");
        return 0;
    }

    private async Task<int> CompanySetup(Dictionary<string, string> o, HashSet<string> flags, CancellationToken ct)
    {
        string packageCode = Req(o, "package");
        CountryPackage package = CountryPackages.Find(packageCode)
            ?? throw new ProvisioningException("PACKAGE.NOT_FOUND", $"No package {packageCode} (try: package list)");
        int year = int.Parse(Opt(o, "year", DateTime.UtcNow.Year.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);
        Guid tenantId = await provisioner.RequireTenantAsync(Req(o, "tenant"), ct);
        CompanyInfo company = await provisioner.RequireCompanyAsync(tenantId, Req(o, "company"), ct);
        await provisioner.ApplyPackageAsync(tenantId, company, package, year, ct);
        output.WriteLine($"package {package.Code} {package.Version} applied to {company.Code}: {package.Accounts.Count} accounts, {package.Series.Count} number series, " +
                         $"{package.Roles.Count} roles, {package.Retention.Count} retention rules, fiscal year {year} open");
        if (flags.Contains("activate")) return await Activate(tenantId, company with { PackageCode = package.Code }, ct);
        output.WriteLine("the company is still in DRAFT; exchange rates are not part of a package (rate add), then: company activate");
        return 0;
    }

    private async Task<int> CompanyActivate(Dictionary<string, string> o, CancellationToken ct)
    {
        Guid tenantId = await provisioner.RequireTenantAsync(Req(o, "tenant"), ct);
        return await Activate(tenantId, await provisioner.RequireCompanyAsync(tenantId, Req(o, "company"), ct), ct);
    }

    private async Task<int> Activate(Guid tenantId, CompanyInfo company, CancellationToken ct)
    {
        var (activated, failed) = await provisioner.ActivateAsync(tenantId, company, ct);
        if (activated) { output.WriteLine($"company {company.Code} is ACTIVE"); return 0; }
        output.WriteLine($"company {company.Code} is not ready:");
        foreach (string f in failed) output.WriteLine("  " + f);
        return 1;
    }

    private async Task<int> RateAdd(Dictionary<string, string> o, CancellationToken ct)
    {
        decimal rate = decimal.TryParse(Req(o, "rate"), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : throw new UsageException("--rate is a number");
        DateOnly date = ParseDate(Req(o, "date"), "date");
        Guid tenantId = await provisioner.RequireTenantAsync(Req(o, "tenant"), ct);
        await provisioner.AddExchangeRateAsync(tenantId, Opt(o, "type", "SPOT").ToUpperInvariant(), Req(o, "from").ToUpperInvariant(), Req(o, "to").ToUpperInvariant(),
            date, rate, ct);
        output.WriteLine($"rate {Req(o, "from").ToUpperInvariant()}/{Req(o, "to").ToUpperInvariant()} {rate.ToString(CultureInfo.InvariantCulture)} added for {Req(o, "date")}");
        return 0;
    }

    private async Task<int> PackageApplyCore(Dictionary<string, string> o, CancellationToken ct)
    {
        CountryPackageApplier packages = applier ?? throw new UsageException("this command needs a database");
        Guid tenantId = await provisioner.RequireTenantAsync(Req(o, "tenant"), ct);
        CompanyInfo company = await provisioner.RequireCompanyAsync(tenantId, Req(o, "company"), ct);
        PackageApplyResult result = await packages.ApplyCoreAsync(tenantId, company, Req(o, "dir"), Req(o, "package"),
            new CorePackageInputs(ParseDate(Req(o, "first-fiscal-year-start"), "first-fiscal-year-start")), ct);
        foreach (var group in result.Items.GroupBy(i => i.EntityType))
            output.WriteLine($"{group.Key,-24} " + string.Join(", ", group.GroupBy(i => i.Action).Select(a => $"{a.Count()} {a.Key}")));
        output.WriteLine($"package {result.PackageCode} {result.Version} ({result.State}) core content applied to {company.Code}: {result.Items.Count(i => i.Action == "CREATED")} created, {result.Items.Count(i => i.Action != "CREATED")} not changed");
        output.WriteLine("NOT_BUILT: the external code mappings (SAF-T) have no command yet, and of the company setting only the e-invoice rule set is applied");
        if (result.State != "RELEASED") output.WriteLine("the package is not RELEASED: no PRODUCTION tenant accepts it (18, 6)");
        return 0;
    }

    private async Task<int> PackageApplyVat(Dictionary<string, string> o, HashSet<string> flags, CancellationToken ct)
    {
        CountryPackageApplier packages = applier ?? throw new UsageException("this command needs a database");
        decimal? Pct(string name) => o.TryGetValue(name, out var v) ? decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : throw new UsageException($"--{name} is a number") : null;
        // the return currency: --currency, else the default of the package (package.json, inputs local_currency), which only a directory can give
        string currency = o.TryGetValue("currency", out var cur) ? cur : PackageInputDefault(o, "local_currency") ?? throw new UsageException("--currency is required (the package is read from an archive, which has no default here)");
        var inputs = new PackageInputs(Req(o, "vat-id"), Req(o, "filing-frequency").ToUpperInvariant(), o.TryGetValue("ec-list-frequency", out var ec) ? ec.ToUpperInvariant() : null,
            Opt(o, "correction-method", "ADJUST_NEXT").ToUpperInvariant(), int.TryParse(Req(o, "vat-profile"), NumberStyles.None, CultureInfo.InvariantCulture, out int profile) ? profile : throw new UsageException("--vat-profile is 1 to 4"),
            flags.Contains("include-special-codes"), ParseDate(Req(o, "first-fiscal-year-start"), "first-fiscal-year-start"), currency.ToUpperInvariant(),
            Pct("pro-rata-rate"), Pct("estimate-rate"), Pct("sector-rate"), Pct("area-rate"));
        Guid tenantId = await provisioner.RequireTenantAsync(Req(o, "tenant"), ct);
        CompanyInfo company = await provisioner.RequireCompanyAsync(tenantId, Req(o, "company"), ct);
        PackageApplyResult result = o.TryGetValue("archive-dir", out string? archives)
            ? await packages.ApplyVatFromArchivesAsync(tenantId, company, archives, Req(o, "package"), TrustSet.Parse(File.ReadAllText(Req(o, "trust"))), inputs, ct)
            : await packages.ApplyVatAsync(tenantId, company, Req(o, "dir"), Req(o, "package"), inputs, ct);
        foreach (var group in result.Items.GroupBy(i => i.EntityType))
            output.WriteLine($"{group.Key,-24} " + string.Join(", ", group.GroupBy(i => i.Action).Select(a => $"{a.Count()} {a.Key}")));
        output.WriteLine($"package {result.PackageCode} {result.Version} ({result.State}) applied to {company.Code}: {result.Items.Count(i => i.Action == "CREATED")} created, {result.Items.Count(i => i.Action != "CREATED")} not created");
        if (result.State != "RELEASED") output.WriteLine("the package is not RELEASED: no PRODUCTION tenant accepts it (18, 6)");
        return 0;
    }


    /// <summary>The default of an input of the package in --dir (package.json), or null when there is no directory or the input has no default.</summary>
    private static string? PackageInputDefault(Dictionary<string, string> o, string input)
    {
        if (!o.TryGetValue("dir", out string? dir) || !o.TryGetValue("package", out string? package)) return null;
        string file = Path.Combine(dir, package, "package.json");
        if (!File.Exists(file)) return null;
        using var manifest = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
        if (!manifest.RootElement.TryGetProperty("inputs", out var inputs)) return null;
        foreach (var i in inputs.EnumerateArray())
            if (i.TryGetProperty("name", out var name) && name.GetString() == input && i.TryGetProperty("default", out var value)) return value.GetString();
        return null;
    }

    private int PackageKeygen(Dictionary<string, string> o)
    {
        string prefix = Req(o, "out"), keyId = Req(o, "key-id");
        foreach (string f in new[] { prefix + ".private.pem", prefix + ".public.pem" })
            if (File.Exists(f)) throw new ProvisioningException("PACKAGE.INPUT_INVALID", $"{f} exists: a key is never overwritten");
        var (privatePem, publicPem) = PackageSigning.GenerateKey();
        File.WriteAllText(prefix + ".private.pem", privatePem);
        File.WriteAllText(prefix + ".public.pem", publicPem);
        output.WriteLine($"key {keyId} written to {prefix}.private.pem (keep it out of the repository) and {prefix}.public.pem");
        output.WriteLine($"trust set entry: {{ \"key_id\": \"{keyId}\", \"role\": \"development\", \"public_key_pem\": <the content of the public file> }}");
        return 0;
    }

    private int PackagePack(Dictionary<string, string> o)
    {
        string dir = Req(o, "dir"), keyId = Req(o, "key-id"), outDir = Req(o, "out");
        if (!File.Exists(Path.Combine(dir, "package.json"))) throw new ProvisioningException("PACKAGE.NOT_FOUND", $"No package.json in {dir}");
        using var key = ECDsa.Create();
        key.ImportFromPem(File.ReadAllText(Req(o, "key")));
        var files = PackageSigning.ReadDirectory(dir);
        byte[] manifest = PackageSigning.BuildManifest(files);
        byte[] archive = PackageSigning.CreateArchive(files, manifest);
        using var package = System.Text.Json.JsonDocument.Parse(files["package.json"]);
        string name = package.RootElement.GetProperty("package_code").GetString() + "-" + package.RootElement.GetProperty("package_version").GetString();
        Directory.CreateDirectory(outDir);
        File.WriteAllBytes(Path.Combine(outDir, name + ".tar"), archive);
        File.WriteAllText(Path.Combine(outDir, name + ".sig.json"), PackageSigning.SignatureJson(manifest, key, keyId));
        output.WriteLine($"{name}.tar ({archive.Length} bytes, {files.Count} files) signed with {keyId}, state {package.RootElement.GetProperty("state").GetString()}");
        return 0;
    }

    private int PackageVerify(Dictionary<string, string> o)
    {
        string archive = Req(o, "archive"), purpose = Opt(o, "purpose", "TEST").ToUpperInvariant();
        string sig = Path.ChangeExtension(archive, ".sig.json");
        if (!File.Exists(sig)) throw new ProvisioningException("PACKAGE.SIGNATURE_INVALID", $"No signature file {sig}");
        VerifiedPackage v = PackageSigning.Verify(File.ReadAllBytes(archive), File.ReadAllText(sig), TrustSet.Parse(File.ReadAllText(Req(o, "trust"))), purpose, DateOnly.FromDateTime(DateTime.UtcNow));
        output.WriteLine($"{v.PackageCode} {v.PackageVersion} ({v.State}) verified for a {purpose} tenant: signed by {v.SignerKeyId}, {v.Files.Count} files, archive {v.ArchiveSha256[..16]}");
        return 0;
    }

    private async Task<int> PackageListApplied(Dictionary<string, string> o, CancellationToken ct)
    {
        CountryPackageApplier packages = applier ?? throw new UsageException("this command needs a database");
        Guid tenantId = await provisioner.RequireTenantAsync(Req(o, "tenant"), ct);
        CompanyInfo company = await provisioner.RequireCompanyAsync(tenantId, Req(o, "company"), ct);
        var applies = await packages.ListAppliedAsync(tenantId, company.CompanyId, ct);
        if (applies.Count == 0) output.WriteLine("no package applied");
        foreach (var a in applies)
            output.WriteLine($"{a.AppliedAt:yyyy-MM-dd HH:mm}  {a.PackageCode} {a.PackageVersion} ({a.State})  {a.CreatedCount} created of {a.ItemCount} items  {a.AppliedBy}  ({a.AppliedId})");
        return 0;
    }

    private async Task<int> DbStatus(Dictionary<string, string> o, CancellationToken ct)
    {
        var status = await Runner().StatusAsync(Opt(o, "dir", "db/migrations"), ct);
        foreach (var m in status) output.WriteLine($"{m.Version,-6} {m.State,-12} {m.File}");
        int pending = status.Count(m => m.State == MigrationState.Pending);
        output.WriteLine(pending == 0 ? "nothing pending" : $"{pending} pending");
        return status.Any(m => m.State is MigrationState.Changed or MigrationState.FileMissing) ? 1 : 0;
    }

    private async Task<int> DbMigrate(Dictionary<string, string> o, HashSet<string> flags, CancellationToken ct)
    {
        bool dry = flags.Contains("dry-run");
        var versions = await Runner().MigrateAsync(Opt(o, "dir", "db/migrations"), dry, ct);
        if (versions.Count == 0) output.WriteLine("nothing to apply");
        else output.WriteLine($"{(dry ? "would apply" : "applied")}: {string.Join(", ", versions)}");
        return 0;
    }

    private async Task<int> AnchorsRunCommand(Dictionary<string, string> o, CancellationToken ct)
    {
        AnchorRun run = anchors ?? throw new UsageException("this command needs a database");
        Guid tenantId = await provisioner.RequireTenantAsync(Req(o, "tenant"), ct);
        string url = Req(o, "tsa-url");
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("https" or "http")) throw new UsageException("--tsa-url must be an http(s) URL");
        string id = Opt(o, "tsa-id", uri.Host);
        DateOnly day = o.TryGetValue("day", out string? d) ? DateOnly.ParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture) : DateOnly.FromDateTime(DateTime.UtcNow);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        ITimestampAuthority authority = authorityFactory?.Invoke(url, id) ?? new Rfc3161TimestampAuthority(http, uri, id);
        AnchorRunResult r = await run.RunAsync(tenantId, authority, day, ct: ct);
        if (r.Skipped) { output.WriteLine("skipped: a REHEARSAL tenant is not anchored externally"); return 0; }
        output.WriteLine($"{r.Companies} companies: {r.Created} anchors written, {r.Unchanged} unchanged, {r.NoChain} chain types without a chain; " +
            $"{r.Stamp.Stamped} stamped, {r.Stamp.Failed} failed, {r.Stamp.Deferred} in backoff, {r.Stamp.StillPending} still pending");
        return r.Stamp.Failed > 0 ? 1 : 0;
    }

    private async Task<int> AnonymisationRunCommand(Dictionary<string, string> o, CancellationToken ct)
    {
        AnonymisationSchedule run = anonymisation ?? throw new UsageException("this command needs a database");
        Guid tenantId = await provisioner.RequireTenantAsync(Req(o, "tenant"), ct);
        DateOnly day = o.TryGetValue("day", out string? d) ? DateOnly.ParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture) : DateOnly.FromDateTime(DateTime.UtcNow);
        ScheduledAnonymisationResult r = await run.RunAsync(tenantId, day, ct);
        string mode = r.Mode == "DRY_RUN" ? $"DRY_RUN until {r.DryRunUntil:yyyy-MM-dd}" : "EXECUTE";
        output.WriteLine($"{mode}: {r.Run.SnapshotsAnonymised} snapshots, {r.Run.PartnersAnonymised} partners; skipped {r.Run.SkippedHold} hold, {r.Run.SkippedRetention} retention, " +
            $"{r.Run.SkippedOpenItems} open items, {r.Run.SkippedRequest} request, {r.Run.SkippedActive} active");
        return 0;
    }

    private MigrationRunner Runner() => migrations ?? throw new UsageException("this command needs a database");

    private int PackageList()
    {
        foreach (var p in CountryPackages.All) output.WriteLine($"{p.Code,-12} {p.Version,-5} {p.Country}  {p.Description}");
        return 0;
    }

    // ---------------------------------------------------------------------------------------------------------
    private sealed class UsageException(string message) : Exception(message);

    private static string Req(Dictionary<string, string> o, string name) =>
        o.TryGetValue(name, out var v) && v.Length > 0 ? v : throw new UsageException($"--{name} is required");

    private static string Opt(Dictionary<string, string> o, string name, string fallback) => o.TryGetValue(name, out var v) ? v : fallback;

    private static DateOnly ParseDate(string text, string name) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : throw new UsageException($"--{name} is a date as yyyy-MM-dd");

    /// <summary>Words first, then --name value pairs. A name followed by another name or nothing is a flag.</summary>
    private static (List<string> Words, Dictionary<string, string> Options, HashSet<string> Flags) Parse(string[] args)
    {
        var words = new List<string>();
        var options = new Dictionary<string, string>();
        var flags = new HashSet<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal)) { words.Add(args[i]); continue; }
            string name = args[i][2..];
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) options[name] = args[++i];
            else flags.Add(name);
        }
        return (words, options, flags);
    }
}
