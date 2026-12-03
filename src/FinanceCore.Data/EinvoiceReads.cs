using System.Text.Json;
using FinanceCore.Core.Commands;
using FinanceCore.Core.Masters;
using Npgsql;

namespace FinanceCore.Data;

/// <summary>
/// einvoice-datasets:get (12, 10, permission read.orders, F-IMPL-142): the data fields of the EN 16931 semantic model for one invoice or credit note built by order management, as JSON with the
/// business term identifiers as keys. Document level, seller, buyer (the snapshot as on the invoice), delivery (the ship-to snapshot), remittance information (BT-83), VAT breakdown, totals and lines.
/// A reversal has no data set. The completeness is NOT_CHECKED without a rule set, else COMPLETE or INCOMPLETE with the gaps (migration 0076, F-IMPL-142). BG-17 lists the accounts of `company_bank_account` (migration 0077) that are active, shown on invoices and of the invoice currency or of none.
/// BT-130 is the unit code of the core, which is the UN/ECE Recommendation 20 code (platform.ref_unit). BG-5 is the address of the company (migration 0080), BT-85 the account holder of a bank account and BT-114 the difference between the receivable and net plus tax. Amounts are in the document currency, unsigned. The reads of the buyer and the ship-to are logged as read access.
/// </summary>
public sealed class EinvoiceReads(NpgsqlDataSource source)
{
    private static CommandError Error(string code, string phase, string path, params (string Key, object? Value)[] p) => JournalDocumentPoster.Error(code, phase, path, p);
    private static CommandResult<EinvoiceDataset> Reject(CommandError e) => CommandResult<EinvoiceDataset>.Rejected([e]);
    private static string? Text(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    public async Task<CommandResult<EinvoiceDataset>> GetAsync(Guid tenantId, CommandContext ctx, GetEinvoiceDatasetRequest req, CancellationToken ct = default)
    {
        if (!ctx.Permissions.Contains(OrderKind.ReadPermission)) return Reject(Error("AUTH.PERMISSION_MISSING", "P0", "", ("permission", OrderKind.ReadPermission)));
        if (req.SalesInvoiceId == Guid.Empty) return Reject(Error("SCHEMA.INVALID_VALUE", "P1", "sales_invoice_id", ("reason", "required")));
        if (!ReadAccessLog.ValidPurpose(req.PurposeCode)) return Reject(Error("SCHEMA.INVALID_VALUE", "P1", "purpose_code", ("reason", "1 to 50 characters")));
        await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Read, ct: ct, snapshot: true);

        Guid companyId, journalId, customerId; string kind, currency, number, sellerName; DateOnly invoiceDate; DateOnly? dueDate;
        string? sellerReg, sellerRegScheme, sellerEp, sellerEpScheme, sellerCountry, creditsNumber, sellerStreet, sellerStreet2, sellerPostCode, sellerCity;
        await using (var cmd = tx.Command(
            "select i.company_id, i.invoice_kind, i.customer_partner_id, i.journal_document_id, i.invoice_date, i.due_date, d.transaction_currency, d.document_number, " +
            "c.legal_name, c.legal_registration_id, c.legal_registration_scheme, c.electronic_address, c.electronic_address_scheme, c.country_code, " +
            "(select cd.document_number from core.sales_invoice ci join core.journal_document cd on cd.tenant_id = ci.tenant_id and cd.company_id = ci.company_id and cd.document_id = ci.journal_document_id " +
            "  where ci.tenant_id = i.tenant_id and ci.company_id = i.company_id and ci.sales_invoice_id = i.credits_invoice_id), c.address_line_1, c.address_line_2, c.postal_code, c.city " +
            "from core.sales_invoice i join core.journal_document d on d.tenant_id = i.tenant_id and d.company_id = i.company_id and d.document_id = i.journal_document_id " +
            "join core.company c on c.tenant_id = i.tenant_id and c.company_id = i.company_id where i.tenant_id = @t and i.sales_invoice_id = @i"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("i", req.SalesInvoiceId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return Reject(Error("READ.NOT_FOUND", "P2", "sales_invoice_id"));
            companyId = r.GetGuid(0); kind = r.GetString(1); customerId = r.GetGuid(2); journalId = r.GetGuid(3); invoiceDate = r.GetFieldValue<DateOnly>(4);
            dueDate = r.IsDBNull(5) ? null : r.GetFieldValue<DateOnly>(5); currency = r.GetString(6).Trim(); number = r.GetString(7);
            sellerName = r.GetString(8); sellerReg = Text(r, 9); sellerRegScheme = Text(r, 10); sellerEp = Text(r, 11); sellerEpScheme = Text(r, 12);
            sellerCountry = Text(r, 13)?.Trim(); creditsNumber = Text(r, 14);
            sellerStreet = Text(r, 15); sellerStreet2 = Text(r, 16); sellerPostCode = Text(r, 17); sellerCity = Text(r, 18);
        }
        if (kind == "REVERSAL") return Reject(Error("SCHEMA.INVALID_VALUE", "P1", "sales_invoice_id", ("reason", "a reversal has no e-invoice data set")));

        async Task<List<Dictionary<string, object?>>> Rows(string sql, Action<NpgsqlParameterCollection> bind, Func<NpgsqlDataReader, Dictionary<string, object?>> map)
        {
            await using var cmd = tx.Command(sql);
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); bind(cmd.Parameters);
            var list = new List<Dictionary<string, object?>>();
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) list.Add(map(r));
            return list;
        }

        var lines = await Rows(
            "select l.line_no, l.sales_order_id, l.quantity, l.unit_code, l.unit_price, l.discount_pct, l.net_amount, coalesce(ol.description, it.name), it.name, it.standard_identifier, it.standard_identifier_scheme, " +
            "v.en16931_vat_category, v.rate " +
            "from core.sales_invoice_line l join core.sales_order_line ol on ol.tenant_id = l.tenant_id and ol.company_id = l.company_id and ol.sales_order_id = l.sales_order_id and ol.line_no = l.sales_order_line_no " +
            "join core.item it on it.tenant_id = ol.tenant_id and it.item_id = ol.item_id " +
            "left join core.tax_code_version v on v.tenant_id = l.tenant_id and v.tax_code_version_id = l.tax_code_version_id " +
            "where l.tenant_id = @t and l.company_id = @c and l.sales_invoice_id = @i order by l.line_no", p => p.AddWithValue("i", req.SalesInvoiceId),
            r => new Dictionary<string, object?>
            {
                ["BT-126"] = r.GetInt32(0), ["_order"] = r.GetGuid(1), ["BT-129"] = r.GetDecimal(2), ["BT-130"] = r.GetString(3).Trim(), ["BT-146"] = r.GetDecimal(4), ["BT-138"] = r.GetDecimal(5),
                ["BT-131"] = r.GetDecimal(6), ["BT-153"] = Text(r, 7), ["BT-154"] = Text(r, 8),
                ["BT-157"] = Text(r, 9) is { } id ? new Dictionary<string, object?> { ["id"] = id, ["scheme"] = Text(r, 10) } : null,
                ["BT-151"] = Text(r, 11), ["BT-152"] = r.IsDBNull(12) ? null : r.GetDecimal(12),
            });
        Guid? orderId = lines.Count > 0 ? (Guid)lines[0]["_order"]! : null;
        foreach (var l in lines) l.Remove("_order");

        string? buyerRef = null, orderRef = null, contractRef = null;
        if (orderId is not null)
        {
            await using var cmd = tx.Command("select customer_reference, buyer_reference, contract_reference from core.sales_order where tenant_id = @t and company_id = @c and sales_order_id = @o");
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("o", orderId.Value);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct)) { orderRef = Text(r, 0); buyerRef = Text(r, 1); contractRef = Text(r, 2); }
        }

        Dictionary<string, object?>? buyer = null; Guid? snapshotPartner = null;
        await using (var cmd = tx.Command(
            "select partner_id, legal_name, address_line_1, address_line_2, postal_code, city, country_code, partner_vat_id, electronic_address, electronic_address_scheme, legal_registration_id, anonymised_at " +
            "from core.document_legal_snapshot where tenant_id = @t and company_id = @c and document_id = @d"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("d", journalId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
            {
                snapshotPartner = r.IsDBNull(0) ? null : r.GetGuid(0);
                buyer = new()
                {
                    ["BT-44"] = Text(r, 1), ["BT-50"] = Text(r, 2), ["BT-51"] = Text(r, 3), ["BT-53"] = Text(r, 4), ["BT-52"] = Text(r, 5), ["BT-55"] = Text(r, 6)?.Trim(), ["BT-48"] = Text(r, 7),
                    ["BT-49"] = Text(r, 8) is { } ep ? new Dictionary<string, object?> { ["id"] = ep, ["scheme"] = Text(r, 9) } : null, ["BT-47"] = Text(r, 10), ["anonymised"] = !r.IsDBNull(11),
                };
            }
        }

        Dictionary<string, object?>? delivery = null;
        if (orderId is not null)
        {
            await using var cmd = tx.Command("select name, address_line_1, address_line_2, postal_code, city, country_code from core.order_address_snapshot where tenant_id = @t and company_id = @c and order_kind = 'SALES' and order_id = @o and address_role = 'SHIP_TO'");
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("o", orderId.Value);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
                delivery = new() { ["BT-70"] = Text(r, 0), ["BT-75"] = Text(r, 1), ["BT-76"] = Text(r, 2), ["BT-78"] = Text(r, 3), ["BT-77"] = Text(r, 4), ["BT-80"] = Text(r, 5)?.Trim() };
        }

        // the VAT breakdown by category, rate and exemption reason; the tax amount is the journal line of the tax line
        var vat = await Rows(
            "select v.en16931_vat_category, t.tax_rate, v.exemption_reason_code, v.exemption_reason_text, sum(abs(t.base_amount_tc)), sum(abs(j.amount_tc)), min(t.origin_country), min(t.tax_date) " +
            "from core.journal_line_tax t join core.journal_line j on j.tenant_id = t.tenant_id and j.company_id = t.company_id and j.document_id = t.document_id and j.line_no = t.line_no " +
            "join core.tax_code_version v on v.tenant_id = t.tenant_id and v.tax_code_version_id = t.tax_code_version_id " +
            "where t.tenant_id = @t and t.company_id = @c and t.document_id = @d group by v.en16931_vat_category, t.tax_rate, v.exemption_reason_code, v.exemption_reason_text order by 1 nulls last, 2",
            p => p.AddWithValue("d", journalId), r => new Dictionary<string, object?>
            {
                ["BT-118"] = Text(r, 0), ["BT-119"] = r.GetDecimal(1), ["BT-120"] = Text(r, 3), ["BT-121"] = Text(r, 2), ["BT-116"] = r.GetDecimal(4), ["BT-117"] = r.GetDecimal(5),
                ["_country"] = Text(r, 6)?.Trim(), ["_date"] = r.GetFieldValue<DateOnly>(7),
            });
        string? vatCountry = vat.Count > 0 ? (string?)vat[0]["_country"] : sellerCountry;
        DateOnly vatDate = vat.Count > 0 ? (DateOnly)vat[0]["_date"]! : invoiceDate;
        foreach (var v in vat) { v.Remove("_country"); v.Remove("_date"); }
        decimal lineNet = lines.Sum(l => (decimal)l["BT-131"]!);
        decimal net = vat.Count == 0 ? lineNet : vat.Sum(v => (decimal)v["BT-116"]!), tax = vat.Sum(v => (decimal)v["BT-117"]!);

        string? sellerVat;
        await using (var cmd = tx.Command("select vat_id from core.company_vat_registration where tenant_id = @t and company_id = @c and country_code = @k and active and valid_from <= @dt and (valid_to is null or valid_to >= @dt) order by valid_from desc limit 1"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("k", vatCountry ?? "");
            cmd.Parameters.AddWithValue("dt", vatDate);
            sellerVat = await cmd.ExecuteScalarAsync(ct) as string;
        }

        // BG-17: the active accounts that the company shows on its invoices, of the invoice currency or of no currency (ADR-223)
        var accounts = await Rows(
            "select account_scheme, iban, account_identifier, bic, payment_means_code, account_holder from core.company_bank_account where tenant_id = @t and company_id = @c and active and use_on_invoices and (currency_code is null or currency_code = @cur) order by account_scheme, coalesce(iban, account_identifier)",
            p => p.AddWithValue("cur", currency), r => new Dictionary<string, object?>
            {
                ["BT-84"] = Text(r, 1) ?? Text(r, 2), ["scheme"] = Text(r, 0), ["BT-85"] = Text(r, 5), ["BT-86"] = Text(r, 3), ["BT-81"] = Text(r, 4),
            });

        // the amount due is the receivable of the journal document (the open item of the customer), so a rounding of the document is the difference to net plus tax (BT-114, 12, 10)
        decimal rounding = 0m;
        await using (var cmd = tx.Command(
            "select sum(abs(j.amount_tc)) from core.journal_line_open_item oi join core.journal_line j on j.tenant_id = oi.tenant_id and j.company_id = oi.company_id and j.document_id = oi.document_id and j.line_no = oi.line_no " +
            "where oi.tenant_id = @t and oi.company_id = @c and oi.document_id = @d and oi.partner_id = @p"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("d", journalId); cmd.Parameters.AddWithValue("p", customerId);
            if (await cmd.ExecuteScalarAsync(ct) is decimal due) rounding = due - (net + tax);
        }

        string? paymentReference;
        await using (var cmd = tx.Command("select payment_reference from core.journal_line_open_item where tenant_id = @t and company_id = @c and document_id = @d and payment_reference is not null order by line_no limit 1"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("d", journalId);
            paymentReference = await cmd.ExecuteScalarAsync(ct) as string;
        }

        if (snapshotPartner is not null)
            await ReadAccessLog.WriteAsync(tx, tenantId, ctx, "einvoice-datasets:get", ReadAccessLog.LegalSnapshot, companyId, snapshotPartner, journalId, req.PurposeCode, null, ct);
        if (delivery is not null)
            await ReadAccessLog.WriteAsync(tx, tenantId, ctx, "einvoice-datasets:get", ReadAccessLog.OrderAddress, companyId, customerId, null, req.PurposeCode, null, ct);

        var terms = new Dictionary<string, object?>
        {
            ["BT-1"] = number, ["BT-2"] = invoiceDate, ["BT-3"] = kind == "CREDIT_NOTE" ? "381" : "380", ["BT-9"] = dueDate, ["BT-5"] = currency, ["BT-7"] = vatDate, ["BT-10"] = buyerRef, ["BT-13"] = orderRef, ["BT-12"] = contractRef,
            ["BG-3"] = creditsNumber is null ? null : new Dictionary<string, object?> { ["BT-25"] = creditsNumber },
            ["BG-4"] = new Dictionary<string, object?>
            {
                ["BT-27"] = sellerName, ["BT-30"] = sellerReg is null ? null : new Dictionary<string, object?> { ["id"] = sellerReg, ["scheme"] = sellerRegScheme },
                ["BT-34"] = sellerEp is null ? null : new Dictionary<string, object?> { ["id"] = sellerEp, ["scheme"] = sellerEpScheme }, ["BT-31"] = sellerVat,
                // BG-5 the seller postal address; BT-40 is the country of the company
                ["BG-5"] = new Dictionary<string, object?> { ["BT-35"] = sellerStreet, ["BT-36"] = sellerStreet2, ["BT-37"] = sellerCity, ["BT-38"] = sellerPostCode, ["BT-40"] = sellerCountry },
                ["BT-40"] = sellerCountry,
            },
            ["BG-7"] = buyer, ["BG-13"] = delivery,
            ["BG-16"] = new Dictionary<string, object?> { ["BT-83"] = paymentReference, ["BG-17"] = accounts },
            ["BG-23"] = vat,
            ["BG-22"] = new Dictionary<string, object?> { ["BT-106"] = lineNet, ["BT-109"] = net, ["BT-110"] = tax, ["BT-112"] = net + tax, ["BT-114"] = rounding, ["BT-115"] = net + tax + rounding },
            ["BG-25"] = lines,
        };
        // the completeness check: the rule set in force at the document date (07, 5.5), a fixed list of mandatory terms per edition (12, 10, ADR-221)
        string? ruleSet;
        await using (var cmd = tx.Command("select einvoice_rule_set from core.company_setting_version where tenant_id = @t and company_id = @c and effective_from <= (@dt::date + 1)::timestamptz order by effective_from desc limit 1"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("dt", invoiceDate);
            ruleSet = await cmd.ExecuteScalarAsync(ct) as string;
        }
        var gaps = new List<Dictionary<string, object?>>();
        if (ruleSet == "EN16931_2017_A1")
        {
            void Need(bool present, string term, string group, int? line = null) { if (!present) gaps.Add(new() { ["term"] = term, ["group"] = group, ["line_no"] = line }); }
            static bool Has(string? s) => !string.IsNullOrWhiteSpace(s);
            Need(Has(number), "BT-1", "document"); Need(true, "BT-2", "document"); Need(Has(currency), "BT-5", "document");
            Need(Has(sellerName), "BT-27", "seller"); Need(Has(sellerEp), "BT-34", "seller"); Need(Has(sellerCountry), "BT-40", "seller");
            Need(Has(sellerVat) || Has(sellerReg), "BT-31", "seller");   // at least one of the seller's VAT identifier and legal registration identifier (BR-CO-26)
            Need(buyer is not null && Has(buyer["BT-44"] as string), "BT-44", "buyer"); Need(buyer is not null && buyer["BT-49"] is not null, "BT-49", "buyer");
            Need(buyer is not null && Has(buyer["BT-55"] as string), "BT-55", "buyer");
            foreach (var v in vat) Need(Has(v["BT-118"] as string), "BT-118", "vat_breakdown");
            foreach (var l in lines)
            {
                int no = (int)l["BT-126"]!;
                Need(Has(l["BT-153"] as string), "BT-153", "line", no); Need(Has(l["BT-151"] as string), "BT-151", "line", no);
            }
            foreach (var a in accounts) Need(Has(a["BT-81"] as string), "BT-81", "payment");
            if (kind == "CREDIT_NOTE") Need(Has(creditsNumber), "BT-25", "document");
        }
        var completeness = new Dictionary<string, object?>
        {
            ["status"] = ruleSet is null ? "NOT_CHECKED" : gaps.Count == 0 ? "COMPLETE" : "INCOMPLETE", ["rule_set"] = ruleSet, ["gaps"] = gaps,
        };
        var result = new EinvoiceDataset(req.SalesInvoiceId, JsonSerializer.SerializeToElement(terms), JsonSerializer.SerializeToElement(completeness));
        await tx.CommitAsync(ct);
        return CommandResult<EinvoiceDataset>.Ok(result, Guid.Empty);
    }
}
