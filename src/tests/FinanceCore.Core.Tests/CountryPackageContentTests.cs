using System.Text.Json;
using System.Text.Json.Nodes;

namespace FinanceCore.Core.Tests;

/// <summary>
/// The structure of the content of the country packages (18, 4 and 6), checked without a database: files exist, references resolve, every item has a
/// verification record, the box mapping of the tax codes names boxes of the package. DK is the baseline, SE has the same scope (F-SE-1).
/// </summary>
public class CountryPackageContentTests
{
    private static string PackagesDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "country-packages", "DK"))) return Path.Combine(dir.FullName, "country-packages");
        throw new DirectoryNotFoundException("country-packages was not found above " + AppContext.BaseDirectory);
    }

    private static JsonObject Read(string package, string relative) => (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(PackagesDirectory(), package, relative)))!;
    private static List<JsonObject> Objects(JsonObject file, string key = "objects") => ((JsonArray)file[key]!).Select(x => (JsonObject)x!).ToList();
    private static string S(JsonNode? n) => (string)n!;

    public static TheoryData<string> Packages => new() { "DK", "SE", "DE" };

    [Theory, MemberData(nameof(Packages))]
    public void EveryFileOfTheManifestExistsAndTheCountryMatches(string package)
    {
        JsonObject manifest = Read(package, "package.json");
        Assert.Equal(package, S(manifest["package_code"]));
        Assert.Equal(package, S(manifest["country_code"]));
        Assert.Equal("DRAFT", S(manifest["state"]));
        var content = (JsonObject)manifest["content"]!;
        foreach (string file in ((JsonArray)content["core"]!).Select(S)) Assert.True(File.Exists(Path.Combine(PackagesDirectory(), package, file)), file);
        foreach (string key in new[] { "policy", "app", "verification" }) Assert.True(File.Exists(Path.Combine(PackagesDirectory(), package, S(content[key]))), key);
        // the files that the manifest lists are all the core files of the folder
        var listed = ((JsonArray)content["core"]!).Select(S).Select(f => f.Replace('/', Path.DirectorySeparatorChar)).Order().ToList();
        var onDisk = Directory.GetFiles(Path.Combine(PackagesDirectory(), package, "core")).Select(f => Path.Combine("core", Path.GetFileName(f))).Order().ToList();
        Assert.Equal(onDisk, listed);
        foreach (var artefact in Objects(Read(package, "app/app-content.json"), "artefacts").Where(a => a["file"] is not null))
            Assert.True(File.Exists(Path.Combine(PackagesDirectory(), package, "app", S(artefact["file"]))), S(artefact["file"]));
    }

    [Theory, MemberData(nameof(Packages))]
    public void TheChartHasUniqueAccountsAndEveryReferenceResolves(string package)
    {
        var chart = Objects(Read(package, "core/gl_account.json"));
        Assert.Equal(chart.Count, chart.Select(a => S(a["account_no"])).Distinct().Count());
        Assert.Equal(chart.Count, chart.Select(a => S(a["ref"])).Distinct().Count());
        Assert.Equal(chart.Count, chart.Select(a => S(a["item_id"])).Distinct().Count());
        foreach (var a in chart)
        {
            Assert.Contains(S(a["account_type"]), new[] { "ASSET", "LIABILITY", "EQUITY", "REVENUE", "EXPENSE" });
            Assert.Contains(S(a["open_item_mode"]), new[] { "NONE", "CONTROL", "GL_OPEN_ITEM" });
            Assert.Contains(S(a["tax_code_rule"]), new[] { "MANDATORY", "OPTIONAL", "FORBIDDEN" });
            Assert.StartsWith("acc_", S(a["ref"]));
            Assert.False(string.IsNullOrWhiteSpace(S(a["standard_account_code"])));
            Assert.True(S(a["name"]).Length <= 200, S(a["account_no"]));
            // a suffixed account is a dimension of the standard account that precedes the suffix
            string no = S(a["account_no"]);
            if (no.Contains('-')) Assert.Equal(no[..no.IndexOf('-')], S(a["standard_account_code"]));
            else Assert.Equal(no, S(a["standard_account_code"]));
        }
        var refs = chart.Select(a => S(a["ref"])).ToHashSet();
        var needed = new List<(string Where, string Ref)>();
        foreach (var o in Objects(Read(package, "core/account_role_assignment.json"))) needed.Add((S(o["item_id"]), S(o["account"])));
        foreach (var o in Objects(Read(package, "core/account_determination.json"))) needed.Add((S(o["item_id"]), S(o["account"])));
        foreach (var o in Objects(Read(package, "core/tax_code.json")))
        {
            needed.Add((S(o["item_id"]), S(o["version"]!["vat_account"])));
            if (o["version"]!["reverse_charge_account"] is { } rc) needed.Add((S(o["item_id"]), S(rc)));
        }
        foreach (var (where, r) in needed) Assert.True(refs.Contains(r), $"{where} names the account {r}, which the chart does not have");
    }

    [Theory, MemberData(nameof(Packages))]
    public void AnAccountHasOneRoleAndEveryRoleOfTheCoreIsAssignedOnce(string package)
    {
        var roles = Objects(Read(package, "core/account_role_assignment.json"));
        Assert.Equal(roles.Count, roles.Select(r => S(r["role_code"])).Distinct().Count());
        Assert.Equal(roles.Count, roles.Select(r => S(r["account"])).Distinct().Count());
        foreach (string role in new[] { "ROUNDING", "TAX_ROUNDING", "FX_REALISED", "FX_UNREALISED_GAIN", "FX_UNREALISED_LOSS", "RETAINED_EARNINGS", "VAT_SETTLEMENT", "MIGRATION_CLEARING", "HISTORY_RESULT" })
            Assert.Contains(role, roles.Select(r => S(r["role_code"])));
        var settlement = roles.Single(r => S(r["role_code"]) == "VAT_SETTLEMENT");
        Assert.Equal("$registration", S(settlement["vat_registration"]));

        var det = Objects(Read(package, "core/account_determination.json"));
        Assert.Equal(12, det.Count);
        Assert.Equal(det.Count, det.Select(d => S(d["role_code"])).Distinct().Count());
        Assert.Equal(det.Count, det.Select(d => S(d["account"])).Distinct().Count());
        Assert.Empty(det.Select(d => S(d["account"])).Intersect(roles.Select(r => S(r["account"]))));
    }

    [Theory, MemberData(nameof(Packages))]
    public void TheTaxCodesMapToBoxesOfThePackageAndKeepTheReverseChargeInvariants(string package)
    {
        var boxes = Objects(Read(package, "core/tax_return_box.json"));
        string country = S(Read(package, "package.json")["country_code"]);
        Assert.All(boxes, b => Assert.Equal(country, S(b["country_code"])));
        Assert.Equal(boxes.Count, boxes.Select(b => S(b["box_code"])).Distinct().Count());
        Assert.All(boxes, b => Assert.True(S(b["name"]).Length <= 100, S(b["box_code"])));
        var boxCodes = boxes.Select(b => S(b["box_code"])).ToHashSet();
        var keys = Objects(Read(package, "core/vat_deduction_key.json")).Select(k => S(k["key_code"])).ToHashSet();

        var codes = Objects(Read(package, "core/tax_code.json"));
        Assert.Equal(codes.Count, codes.Select(c => S(c["code"])).Distinct().Count());
        Assert.Equal(codes.Count, codes.Select(c => S(c["ref"])).Distinct().Count());
        foreach (var c in codes)
        {
            string code = S(c["code"]);
            Assert.Contains(S(c["tax_type"]), new[] { "OUTPUT", "INPUT", "EXEMPT", "ZERO_RATED" });
            Assert.True(S(c["description"]).Length <= 100, code);
            Assert.NotEmpty(((JsonArray)c["profiles"]!));
            var v = (JsonObject)c["version"]!;
            bool reverse = (bool)v["reverse_charge"]!;
            Assert.Equal(reverse, v["reverse_charge_account"] is not null);
            decimal rate = decimal.Parse(S(v["rate"]), System.Globalization.CultureInfo.InvariantCulture);
            Assert.InRange(rate, 0m, 100m);
            if (reverse)
            {
                Assert.Equal("AE", S(v["en16931_vat_category"]));
                Assert.True(rate > 0, code);
                // output VAT on the primary line, the same amount as input VAT on the counter line
                // (DK also has reverse-charge codes without deduction, which have no counter box; every SE reverse-charge code deducts in full)
                var bx = ((JsonArray)v["boxes"]!).Select(b => (JsonObject)b!).ToList();
                if (package != "DK") Assert.Contains(bx, b => S(b["line_side"]) == "COUNTER" && S(b["amount_kind"]) == "TAX" && (int)b["sign"]! == 1);
                Assert.Contains(bx, b => S(b["line_side"]) == "PRIMARY" && S(b["amount_kind"]) == "TAX" && (int)b["sign"]! == -1);
            }
            foreach (var b in ((JsonArray)v["boxes"]!).Select(b => (JsonObject)b!))
            {
                Assert.True(boxCodes.Contains(S(b["box"])), $"{code} maps to the box {S(b["box"])}, which the package does not have");
                Assert.Equal("STANDARD", S(b["return_type"]));
                Assert.Contains((int)b["sign"]!, new[] { 1, -1 });
                // output VAT and sales bases are negative, input VAT and purchase bases positive (the sign convention of the package)
                if (S(c["tax_type"]) == "OUTPUT") Assert.Equal(-1, (int)b["sign"]!);
            }
            if (v["deduction_key"] is { } key) Assert.True(keys.Contains(S(key)), $"{code} names the deduction key {S(key)}");
            if (v["deduction_cap"] is { } cap) Assert.Equal("SUPPLIED_AMOUNT", S(cap));
            if (v["ec_list_category"] is not null) Assert.Contains(S(c["tax_type"]), new[] { "ZERO_RATED" });
            if (v["deductible_pct"] is { } pct) Assert.InRange(decimal.Parse(S(pct), System.Globalization.CultureInfo.InvariantCulture), 0m, 100m);
        }
        // every box is used by at least one code (a dead box would be a mapping error), except where the package says so
        var used = codes.SelectMany(c => ((JsonArray)c["version"]!["boxes"]!).Select(b => S(b!["box"]))).ToHashSet();
        if (package != "DK") Assert.Empty(boxCodes.Except(used));
    }

    [Theory, MemberData(nameof(Packages))]
    public void TheDeterminationRulesNameCodesOfThePackageAndEveryCodeIsReachable(string package)
    {
        var codes = Objects(Read(package, "core/tax_code.json")).Select(c => S(c["ref"])).ToHashSet();
        var rules = Objects(Read(package, "core/tax_determination_rule.json"));
        Assert.Equal(rules.Count, rules.Select(r => S(r["item_id"])).Distinct().Count());
        var reachable = new HashSet<string>();
        foreach (var r in rules)
        {
            Assert.True(codes.Contains(S(r["tax_code"])), S(r["item_id"]));
            reachable.Add(S(r["tax_code"]));
            foreach (string alt in ((JsonArray)r["alternatives"]!).Select(S)) { Assert.True(codes.Contains(alt), $"{S(r["item_id"])} names the alternative {alt}"); reachable.Add(alt); }
            Assert.DoesNotContain(S(r["tax_code"]), ((JsonArray)r["alternatives"]!).Select(S));
            if (r["tax_class"] is { } cls) Assert.Matches("^EU_VAT:tcl_(goods|services)$", S(cls));
        }
        // a code that no rule can propose could never be used on a document
        if (package != "DK") Assert.Empty(codes.Except(reachable));
        // the domestic scenario of the journal rule is ranked below the AR and AP rules
        var journal = rules.Single(r => r["transaction_type"] is null);
        Assert.Equal(90, (int)journal["priority"]!);
        Assert.All(rules.Where(r => r["transaction_type"] is not null && r["destination_eu"] is null && r["origin_eu"] is null), r => Assert.Equal(20, (int)r["priority"]!));
        Assert.All(rules.Where(r => r["destination_eu"] is not null || r["origin_eu"] is not null), r => Assert.Equal(50, (int)r["priority"]!));
    }

    [Theory, MemberData(nameof(Packages))]
    public void EveryDocumentTypeThatTheCoreNumbersHasASeries(string package)
    {
        var numbering = Read(package, "core/number_series.json");
        var series = ((JsonArray)numbering["series"]!).Select(x => (JsonObject)x!).ToList();
        var assignments = ((JsonArray)numbering["assignments"]!).Select(x => (JsonObject)x!).ToList();
        Assert.Equal(series.Count, series.Select(s => S(s["series_code"])).Distinct().Count());
        Assert.Equal(assignments.Count, assignments.Select(a => S(a["document_type"])).Distinct().Count());
        var refs = series.Select(s => S(s["ref"])).ToHashSet();
        Assert.All(assignments, a => Assert.True(refs.Contains(S(a["series"])), S(a["item_id"])));
        Assert.All(series, s => Assert.True(S(s["prefix"]).Length + S(s["separator"]).Length + (int)s["number_length"]! <= 16 + 8, S(s["series_code"])));
        // the document types of DK are the baseline: a country package assigns at least those
        var dk = ((JsonArray)Read("DK", "core/number_series.json")["assignments"]!).Select(a => S(a!["document_type"])).ToHashSet();
        Assert.Empty(dk.Except(assignments.Select(a => S(a["document_type"]))));
        // only the migration and order series are outside the legal numbering
        foreach (var s in series.Where(s => !(bool)s["is_legal"]!)) Assert.Contains(S(s["series_code"]), new[] { "MIG", "SO-ORD", "PO-ORD", "FUL" });
    }

    [Theory, MemberData(nameof(Packages))]
    public void RetentionRulesUseTheStartEventsOfTheCore(string package)
    {
        var file = Read(package, "core/retention_rule.json");
        var defaults = (JsonObject)file["defaults"]!;
        string[] events = ["FISCAL_YEAR_END", "RECORD_DATE", "CALENDAR_YEAR_END_OF_RECORD", "CALENDAR_YEAR_END_OF_FISCAL_YEAR"];
        Assert.Contains(S(defaults["start_event"]), events);
        var rules = Objects(file);
        Assert.Equal(rules.Count, rules.Select(r => S(r["record_class"])).Distinct().Count());
        foreach (var r in rules) if (r["start_event"] is { } e) Assert.Contains(S(e), events);
        // the ledger rule is never shorter than a snapshot rule (12, 4.1)
        int ledger = (int?)rules.Single(r => S(r["record_class"]) == "LEDGER")["retention_years"] ?? (int)defaults["retention_years"]!;
        foreach (var r in rules.Where(r => S(r["record_class"]).EndsWith("SNAPSHOT"))) Assert.True(((int?)r["retention_years"] ?? (int)defaults["retention_years"]!) >= ledger);
        if (package == "SE") { Assert.Equal("CALENDAR_YEAR_END_OF_FISCAL_YEAR", S(defaults["start_event"])); Assert.Equal(7, (int)defaults["retention_years"]!); }
        if (package == "DK") Assert.Equal(5, (int)defaults["retention_years"]!);
        if (package == "DE") { Assert.Equal("CALENDAR_YEAR_END_OF_RECORD", S(defaults["start_event"])); Assert.Equal(10, (int)defaults["retention_years"]!); Assert.Equal(8, (int)rules.Single(r => S(r["record_class"]) == "INVOICE_ISSUE")["retention_years"]!); }
    }

    [Theory, MemberData(nameof(Packages))]
    public void EveryItemHasAVerificationRecordAndNoItemIsVerifiedWhileTheStateIsDraft(string package)
    {
        var items = new List<string>();
        foreach (string file in new[] { "gl_account", "tax_return_box", "tax_code", "tax_determination_rule", "vat_deduction_key", "vat_deduction_rate", "account_role_assignment", "account_determination", "payment_terms", "company_vat_registration", "company_setting_version" })
            items.AddRange(Objects(Read(package, $"core/{file}.json")).Select(o => S(o["item_id"])));
        var numbering = Read(package, "core/number_series.json");
        items.AddRange(((JsonArray)numbering["series"]!).Select(o => S(o!["item_id"])));
        items.AddRange(((JsonArray)numbering["assignments"]!).Select(o => S(o!["item_id"])));
        items.AddRange(Objects(Read(package, "core/retention_rule.json")).Select(o => S(o["item_id"])));
        items.AddRange(((JsonArray)Read(package, "policy.json")["policy"]!).Select(o => S(o!["item_id"])));
        Assert.Equal(items.Count, items.Distinct().Count());
        Assert.All(items, i => Assert.StartsWith(package + "-", i));

        var records = ((JsonArray)Read(package, "verification.json")["records"]!).Select(r => (JsonObject)r!).ToList();
        var ids = records.Where(r => r["item_ids"] is not null).SelectMany(r => ((JsonArray)r["item_ids"]!).Select(S)).ToList();
        var prefixes = records.Where(r => r["item_prefixes"] is not null).SelectMany(r => ((JsonArray)r["item_prefixes"]!).Select(S)).ToList();
        foreach (string item in items) Assert.True(ids.Contains(item) || prefixes.Any(item.StartsWith), $"{item} has no verification record");
        foreach (string id in ids) Assert.Contains(id, items);
        Assert.DoesNotContain(records, r => S(r["status"]) == "VERIFIED");
        var artefacts = Objects(Read(package, "app/app-content.json"), "artefacts").Where(a => a["file"] is not null).Select(a => S(a["name"])).ToList();
        var covered = records.Where(r => r["artefacts"] is not null).SelectMany(r => ((JsonArray)r["artefacts"]!).Select(S)).ToHashSet();
        // the payment artefacts are covered in both packages, the chart structure and the return layout in SE (the DK records name the source of the chart by prefix only)
        Assert.All(artefacts.Where(a => a.Contains("payment") || a.Contains("algorithms") || (package != "DK" && (a.Contains("chart") || a.Contains("layout")))), a => Assert.Contains(a, covered));
    }

    [Fact]
    public void TheSwedishPackageAllowsTheFrequenciesOfSwedenAndKeepsTheCashMethodOut()
    {
        JsonObject manifest = Read("SE", "package.json");
        var filing = ((JsonArray)manifest["inputs"]!).Select(i => (JsonObject)i!).Single(i => S(i["name"]) == "filing_frequency");
        Assert.Equal(["MONTHLY", "QUARTERLY", "YEARLY"], ((JsonArray)filing["allowed"]!).Select(S).ToArray());
        Assert.Equal("SEK", S(((JsonArray)manifest["inputs"]!).Select(i => (JsonObject)i!).Single(i => S(i["name"]) == "local_currency")["default"]));
        var dkFiling = ((JsonArray)Read("DK", "package.json")["inputs"]!).Select(i => (JsonObject)i!).Single(i => S(i["name"]) == "filing_frequency");
        Assert.DoesNotContain("YEARLY", ((JsonArray)dkFiling["allowed"]!).Select(S));
        // the cash method needs PAYMENT_DATE, which the core does not have (ADR-199)
        var policy = ((JsonArray)Read("SE", "policy.json")["policy"]!).Select(p => (JsonObject)p!).Single(p => S(p["policy_key"]) == "TAX_POINT_RULE");
        Assert.NotEqual("PAYMENT_DATE", S(policy["value"]));
        // the business types 1 to 4 each select codes, and type 1 (domestic only) has no foreign-trade code
        var codes = Objects(Read("SE", "core/tax_code.json"));
        foreach (int profile in new[] { 1, 2, 3, 4 }) Assert.Contains(codes, c => ((JsonArray)c["profiles"]!).Any(p => (int)p! == profile));
        Assert.DoesNotContain(codes.Where(c => ((JsonArray)c["profiles"]!).Any(p => (int)p! == 1)), c => S(c["code"]).StartsWith("UEU") || S(c["code"]).StartsWith("IEU") || S(c["code"]).StartsWith("IMP"));
        // the partial deduction code is only for the mixed business types
        Assert.All(codes.Where(c => c["version"]!["deduction_key"] is not null), c => Assert.DoesNotContain(1, ((JsonArray)c["profiles"]!).Select(p => (int)p!)));
    }

    [Fact]
    public void TheSwedishVatCodesCoverTheRatesAndScenariosOfTheReturn()
    {
        var codes = Objects(Read("SE", "core/tax_code.json")).ToDictionary(c => S(c["code"]));
        // the three rates, on both sides
        foreach (var (code, rate) in new[] { ("U25", "25.0000"), ("U12", "12.0000"), ("U06", "6.0000"), ("I25", "25.0000"), ("I12", "12.0000"), ("I06", "6.0000") })
            Assert.Equal(rate, S(codes[code]["version"]!["rate"]));
        // output VAT of the three rates lands in the rutor 10, 11 and 12, the base in 05
        Assert.Equal(["SE_R05", "SE_R10"], codes["U25"]["version"]!["boxes"]!.AsArray().Select(b => S(b!["box"])).ToArray());
        Assert.Equal(["SE_R05", "SE_R11"], codes["U12"]["version"]!["boxes"]!.AsArray().Select(b => S(b!["box"])).ToArray());
        Assert.Equal(["SE_R05", "SE_R12"], codes["U06"]["version"]!["boxes"]!.AsArray().Select(b => S(b!["box"])).ToArray());
        // EU goods from abroad: the base in ruta 20, the output VAT in 30 to 32 by rate, the deduction in 48
        Assert.Equal(["SE_R20", "SE_R30", "SE_R48"], codes["IEU-V25"]["version"]!["boxes"]!.AsArray().Select(b => S(b!["box"])).ToArray());
        Assert.Equal("SE_R31", S(codes["IEU-V12"]["version"]!["boxes"]![1]!["box"]));
        Assert.Equal("SE_R32", S(codes["IEU-V06"]["version"]!["boxes"]![1]!["box"]));
        // a sale to an EU business and to a country outside the EU
        Assert.Equal("GOODS", S(codes["UEU-V"]["version"]!["ec_list_category"]));
        Assert.Equal("SERVICES", S(codes["UEU-T"]["version"]!["ec_list_category"]));
        Assert.Equal("TRIANGULATION", S(codes["UEU-3"]["version"]!["ec_list_category"]));
        Assert.Equal("PROOF_OF_EXPORT", S(codes["UEX-V"]["version"]!["evidence_required_type"]));
        // the partial codes: a fixed share, a key, a supplied amount, none
        Assert.Equal("50.0000", S(codes["IL50"]["version"]!["deductible_pct"]));
        Assert.Equal("0.0000", S(codes["IN25"]["version"]!["deductible_pct"]));
        Assert.Equal("PRO_RATA", S(codes["IP25"]["version"]!["deduction_key"]));
        Assert.Equal("SUPPLIED_AMOUNT", S(codes["IR12"]["version"]!["deduction_cap"]));
        // domestic reverse charge uses its own accounts, not those of the EU purchases
        Assert.NotEqual(S(codes["IOS-V25"]["version"]!["vat_account"]), S(codes["IEU-V25"]["version"]!["vat_account"]));
    }

    [Fact]
    public void TheCheckDigitVectorsOfTheSwedishPaymentIdentifiersAreReproduced()
    {
        // the vectors were computed by the generator of the package from the rule as written: this test recomputes them in C#, so a slip in either shows
        static int Luhn(string data) { int sum = 0, weight = 2; for (int i = data.Length - 1; i >= 0; i--) { int p = (data[i] - '0') * weight; sum += p > 9 ? p - 9 : p; weight = weight == 2 ? 1 : 2; } return (10 - sum % 10) % 10; }
        var algorithms = Objects(Read("SE", "app/payment/se-reference-algorithms.json"), "algorithms");
        int checkedVectors = 0;
        foreach (var a in algorithms.Where(a => S(a["code"]) is "SE_LUHN_MOD10" or "SE_BANKGIRO_NUMBER" or "SE_PLUSGIRO_NUMBER"))
            foreach (var v in ((JsonArray)a["test_vectors"]!).Select(x => (JsonObject)x!))
            {
                Assert.Equal(S(v["check"]), Luhn(S(v["data"])).ToString());
                Assert.Equal(S(v["data"]) + S(v["check"]), S(v["full"]));
                checkedVectors++;
            }
        Assert.True(checkedVectors >= 7);
        foreach (var v in ((JsonArray)algorithms.Single(a => S(a["code"]) == "SE_OCR_LENGTH_DIGIT")["test_vectors"]!).Select(x => (JsonObject)x!))
        {
            string full = S(v["full"]), data = S(v["data"]);
            Assert.Equal(data.Length + 2, full.Length);                                     // the data, the length digit and the check digit
            Assert.Equal(((data.Length + 2) % 10).ToString(), full[^2].ToString());           // the length digit counts the digits including itself and the check digit
            Assert.Equal(Luhn(full[..^1]).ToString(), full[^1].ToString());
        }
        // the IBAN example: modulus 97 of the rearranged number is 1
        string iban = S(((JsonArray)((JsonObject)Read("SE", "app/payment/se-reference-algorithms.json")["account_structure"]!.AsArray()[0]!)["test_vectors"]!)[0]!["iban"]);
        var digits = string.Concat((iban[4..] + iban[..4]).Select(ch => char.IsLetter(ch) ? (ch - 55).ToString() : ch.ToString()));
        Assert.Equal(1, (int)(System.Numerics.BigInteger.Parse(digits) % 97));
        Assert.Equal(24, iban.Length);
    }

    [Fact]
    public void TheGermanPackageKeepsTheCashMethodOutAndMapsTheKennzahlen()
    {
        JsonObject manifest = Read("DE", "package.json");
        var filing = ((JsonArray)manifest["inputs"]!).Select(i => (JsonObject)i!).Single(i => S(i["name"]) == "filing_frequency");
        Assert.Equal(["MONTHLY", "QUARTERLY"], ((JsonArray)filing["allowed"]!).Select(S).ToArray());
        Assert.Equal("EUR", S(((JsonArray)manifest["inputs"]!).Select(i => (JsonObject)i!).Single(i => S(i["name"]) == "local_currency")["default"]));
        var policy = ((JsonArray)Read("DE", "policy.json")["policy"]!).Select(p => (JsonObject)p!).Single(p => S(p["policy_key"]) == "TAX_POINT_RULE");
        Assert.NotEqual("PAYMENT_DATE", S(policy["value"]));
        var codes = Objects(Read("DE", "core/tax_code.json")).ToDictionary(c => S(c["code"]));
        foreach (int profile in new[] { 1, 2, 3, 4 }) Assert.Contains(codes.Values, c => ((JsonArray)c["profiles"]!).Any(p => (int)p! == profile));
        Assert.Equal("19.0000", S(codes["U19"]["version"]!["rate"]));
        Assert.Equal("7.0000", S(codes["V07"]["version"]!["rate"]));
        Assert.Equal(["DE_KZ81", "DE_T_OUT19"], codes["U19"]["version"]!["boxes"]!.AsArray().Select(b => S(b!["box"])).ToArray());
        Assert.Equal(["DE_KZ89", "DE_T_IGE19", "DE_KZ61"], codes["IGE19"]["version"]!["boxes"]!.AsArray().Select(b => S(b!["box"])).ToArray());
        Assert.Equal("GOODS", S(codes["UIG-V"]["version"]!["ec_list_category"]));
        Assert.Equal("PRO_RATA", S(codes["VP19"]["version"]!["deduction_key"]));
        Assert.Equal("70.0000", S(codes["VB19"]["version"]!["deductible_pct"]));
        Assert.All(codes.Values.Where(c => c["version"]!["deduction_key"] is not null), c => Assert.DoesNotContain(1, ((JsonArray)c["profiles"]!).Select(p => (int)p!)));
    }

    [Fact]
    public void TheCheckDigitVectorsOfTheGermanPaymentIdentifiersAreReproduced()
    {
        static System.Numerics.BigInteger Mod97(string s) => System.Numerics.BigInteger.Parse(string.Concat(s.Select(ch => char.IsLetter(ch) ? (ch - 55).ToString() : ch.ToString()))) % 97;
        var file = Read("DE", "app/payment/de-reference-algorithms.json");
        var algorithms = Objects(file, "algorithms");
        var ibanVectors = ((JsonArray)algorithms.Single(a => S(a["code"]) == "ISO13616_MOD97")["test_vectors"]!).Select(x => (JsonObject)x!).ToList();
        Assert.Equal(1, (int)Mod97(S(ibanVectors[0]["iban"])[4..] + S(ibanVectors[0]["iban"])[..4]));
        foreach (var v in ibanVectors.Skip(1))
        {
            string check = (98 - (int)Mod97(S(v["bban"]) + S(v["country"]) + "00")).ToString("00");
            Assert.Equal(check, S(v["check"]));
            if (v["iban"] is { } full) { Assert.Equal(22, S(full).Length); Assert.Equal(1, (int)Mod97(S(full)[4..] + S(full)[..4])); }
        }
        foreach (var v in ((JsonArray)algorithms.Single(a => S(a["code"]) == "ISO11649_RF")["test_vectors"]!).Select(x => (JsonObject)x!))
        {
            Assert.Equal((98 - (int)Mod97(S(v["reference"]) + "RF00")).ToString("00"), S(v["check"]));
            Assert.Equal(1, (int)Mod97(S(v["reference"]) + S(v["full"])[..4]));
        }
    }
}
