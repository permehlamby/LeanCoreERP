using System.Globalization;
using System.Text.Json;
using FinanceCore.Core.Commands;
using FinanceCore.Core.Hashing;
using FinanceCore.Core.Masters;
using FinanceCore.Core.Posting;
using Npgsql;
using NpgsqlTypes;

namespace FinanceCore.Data;

/// <summary>
/// purchase-credit-notes:post (11, 7.3), first slice: the amount credit, a price correction or goodwill without quantity, against the lines of one invoice that is not reversed. The supplier's
/// credit note is matched against the invoice line (a link row of the invoice): the net amount is capped by the net amount of the line less what is credited (ORDER.CREDIT_EXCEEDS_INVOICED). The
/// finance document is an AP_CREDIT with origin ORDER: a service or non-stock line credits PURCHASE_EXPENSE; a stock line credits GR/IR (the line that carries the tax facts), gives it back on a
/// second GR/IR line, and credits INVENTORY for the part on hand and COGS for the part consumed (moving average: on hand is the lesser of the quantity of the invoice line and of the cost key),
/// the two GR/IR lines being cleared against each other; the part on hand is a COST_ADJUST movement of a STOCK_COST_ADJUSTMENT document that uses the journal document as its derived journal
/// (as 13.2ae). The payable is debited as the balance, an open item of the supplier that the caller clears against the invoice. Built choices are in 07, 13.2ah. Not built: the return credit, the
/// reversal, a credit against several invoices, partial deduction, foreign currency.
/// </summary>
public sealed partial class PurchaseInvoiceCommands
{
    private const string CreditCommandName = "purchase-credit-notes:post";

    private sealed record InvoiceRow(
        int LineNo, Guid OrderId, int OrderLineNo, Guid? ReceiptId, int? ReceiptLineNo, decimal BaseQuantity, decimal UnitPrice, decimal Net, decimal? OrderUnitPrice, string? MatchMode,
        decimal? Tolerance, Guid? TaxCodeId, Guid? StockDocId, int? StockLine, decimal Diff, decimal OnHandPart, decimal ConsumedPart, Guid? DropshipId = null);

    private sealed class CreditWork(int index, PurchaseCreditLineInput input, InvoiceRow row, OrderLine line, bool stock, Guid account)
    {
        public int Index { get; } = index;
        public Guid InvoiceId { get; init; }
        public PurchaseCreditLineInput Input { get; } = input;
        public InvoiceRow Row { get; } = row;
        public OrderLine Line { get; } = line;
        public bool Stock { get; } = stock;
        public Guid Account { get; } = account;
        public decimal OnHand { get; set; }
        public decimal Consumed { get; set; }
        public decimal OnHandLc { get; set; }
        public decimal ConsumedLc { get; set; }
        public Guid? Warehouse { get; set; }
        public Guid? Location { get; set; }
        /// <summary>The cost key of the receipt line when it is not the plain one (FIFO layer, lot or serial, cost warehouse), F-IMPL-143.</summary>
        public AdjKey? Key { get; set; }
        public int Main { get; set; }
        public int? Adjust { get; set; }
        /// <summary>A return credit (11, 7.3): the quantity, the share of the GR/IR debit of the return line that it clears, and the amount that the second GR/IR line gives back (the credit less that share). An amount credit gives back the whole credit.</summary>
        public bool IsReturn => Input.ReturnId is not null;
        public decimal Quantity { get; set; }
        public decimal AdjustAmount { get; set; }
        public Guid ReturnJournal { get; set; }
        public int ReturnItemLine { get; set; }
        public decimal ReturnShare { get; set; }
        public decimal? ReturnShareLc { get; set; }   // only for a return of a receipt in a foreign currency: the share of the debit item in local, group and reporting currency
        public decimal ReturnShareGc { get; set; }
        public decimal? ReturnShareRc { get; set; }
    }

    public async Task<CommandResult<PurchaseCreditNoteResult>> PostCreditNoteAsync(Guid tenantId, CommandContext ctx, PostPurchaseCreditNoteRequest req, CancellationToken ct = default)
    {
        static CommandResult<PurchaseCreditNoteResult> Fail(CommandError e) => CommandResult<PurchaseCreditNoteResult>.Rejected([e]);
        if (!ctx.Permissions.Contains(PurchaseInvoiceRules.Permission)) return Fail(Error("AUTH.PERMISSION_MISSING", "P0", "", ("permission", PurchaseInvoiceRules.Permission)));
        var errors = MasterSupport.ValidateContext(ctx);
        void Invalid(string path, string reason) => errors.Add(Error("SCHEMA.INVALID_VALUE", "P1", path, ("reason", reason)));
        if (req.CompanyId == Guid.Empty) Invalid("/company_id", "required");
        if (req.PurchaseInvoiceId == Guid.Empty) Invalid("/purchase_invoice_id", "required");
        if (!PurchaseCreditRules.Kinds.Contains(req.CreditKind)) Invalid("/credit_kind", "RETURN or AMOUNT");
        if (string.IsNullOrWhiteSpace(req.SupplierCreditNoteNumber) || req.SupplierCreditNoteNumber.Length > 100) Invalid("/supplier_credit_note_number", "required, at most 100 characters");
        if (string.IsNullOrWhiteSpace(req.ReasonCode)) errors.Add(Error("SCHEMA.REQUIRED_FIELD_MISSING", "P1", "/reason_code"));
        if (req.Lines is null or { Count: 0 }) errors.Add(Error("SCHEMA.REQUIRED_FIELD_MISSING", "P1", "/lines"));
        for (int i = 0; i < (req.Lines?.Count ?? 0); i++)
        {
            PurchaseCreditLineInput l = req.Lines![i];
            string p = $"/lines/{i}";
            if (string.IsNullOrWhiteSpace(l.LineRef) || l.LineRef.Length > 90) Invalid(p + "/line_ref", "required, at most 90 characters");
            else if (req.Lines.Take(i).Any(x => x.LineRef == l.LineRef)) errors.Add(Error("SCHEMA.DUPLICATE_LINE_REF", "P1", p + "/line_ref", ("line_ref", l.LineRef)));
            if (l.InvoiceLineNo < 1) errors.Add(Error("ORDER.INVOICE_LINE_REFERENCE_MISSING", "P1", p + "/invoice_line_no", ("line_ref", l.LineRef)));
            if (l.CreditAmountNet <= 0m || Math.Round(l.CreditAmountNet, 4) != l.CreditAmountNet) Invalid(p + "/credit_amount_net", "more than 0, at most 4 fraction digits");
            if (l.TaxAmount is null) errors.Add(Error("SCHEMA.REQUIRED_FIELD_MISSING", "P1", p + "/tax_amount"));
            bool isReturnKind = req.CreditKind == "RETURN";
            if (isReturnKind && (l.ReturnId is null || l.ReturnLineNo is null or < 1 || l.Quantity is null or <= 0m || Math.Round(l.Quantity.Value, 6) != l.Quantity)) Invalid(p + "/return_id", "a return line and a quantity");
            else if (!isReturnKind && (l.ReturnId is not null || l.ReturnLineNo is not null || l.Quantity is not null)) Invalid(p + "/return_id", "only a return credit names a return line");
        }
        if (errors.Count > 0) return CommandResult<PurchaseCreditNoteResult>.Rejected(errors);
        byte[] fingerprint = PurchaseCreditRules.Fingerprint(req);

        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await using TenantTransaction tx = await TenantTransaction.BeginAsync(source, tenantId, CommandRole.Post, ct: ct);
                CommandSupport.EarlierCommand? earlier = await CommandSupport.FindEarlierAsync(tx, tenantId, ctx.IdempotencyKey, ct);
                if (earlier is not null)
                {
                    if (!earlier.Fingerprint.AsSpan().SequenceEqual(fingerprint)) return Fail(Error("IDEMPOTENCY.KEY_REUSED_DIFFERENT_REQUEST", "P1", "idempotency_key"));
                    return earlier.EntityId is null
                        ? CommandResult<PurchaseCreditNoteResult>.Failed(Error("SYSTEM.REPLAY_RESULT_MISSING", "P1", ""))
                        : CommandResult<PurchaseCreditNoteResult>.Ok(await LoadCreditAsync(tx, tenantId, req.CompanyId, earlier.EntityId.Value, ct), earlier.CommandLogId, replay: true);
                }
                return await PostCreditCoreAsync(tx, tenantId, ctx, req, fingerprint, ct);
            }
            catch (MatchRejection ex)
            {
                return Fail(ex.Error);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation && ex.TableName == "command_log" && attempt == 0)
            {
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation && ex.TableName == "purchase_invoice")
            {
                return Fail(Error("ORDER.DUPLICATE_SUPPLIER_INVOICE", "P2", "/supplier_credit_note_number", ("supplier_invoice_number", req.SupplierCreditNoteNumber)));
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
            {
                return CommandResult<PurchaseCreditNoteResult>.Failed(new CommandError("SYSTEM.LOCK_TIMEOUT", "P7", "", null, true));
            }
            catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure)
            {
                return CommandResult<PurchaseCreditNoteResult>.Failed(new CommandError("SYSTEM.CONFLICT", "P7", "", null, true));
            }
        }
    }

    private async Task<CommandResult<PurchaseCreditNoteResult>> PostCreditCoreAsync(
        TenantTransaction tx, Guid tenantId, CommandContext ctx, PostPurchaseCreditNoteRequest req, byte[] fingerprint, CancellationToken ct)
    {
        static CommandResult<PurchaseCreditNoteResult> Fail(CommandError e) => CommandResult<PurchaseCreditNoteResult>.Rejected([e]);
        Guid companyId = req.CompanyId;
        var company = await JournalDocumentPoster.ReadCompanyAsync(tx, tenantId, companyId, ct);
        if (company is null) return Fail(Error("CONFIG.INVALID_REFERENCE", "P2", "/company_id", ("company_id", companyId)));
        if (company.Status != "ACTIVE") return Fail(Error("COMPANY.NOT_ACTIVE", "P2", "/company_id", ("status", company.Status)));
        DateOnly postingDate = req.PostingDate ?? req.CreditDate;
        var errors = new List<CommandError>();

        // the invoices that are credited: invoices of one supplier and one currency, not reversed. The command names one (the header of the credit note), a line may name another (11, 7.3)
        Guid supplier = Guid.Empty; string currency = "";
        var invoiceIds = req.Lines.Select(l => l.PurchaseInvoiceId ?? req.PurchaseInvoiceId).Append(req.PurchaseInvoiceId).Distinct().Order().ToArray();
        foreach (Guid invoiceId in invoiceIds)
        {
            string invoicePath = invoiceId == req.PurchaseInvoiceId ? "/purchase_invoice_id" : "/lines";
            string kind; Guid invoiceSupplier; string invoiceCurrency;
            await using (var cmd = tx.Command("select invoice_kind, supplier_partner_id, currency from core.purchase_invoice where tenant_id = @t and company_id = @c and purchase_invoice_id = @i"))
            {
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("i", invoiceId);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct)) return Fail(Error("CONFIG.INVALID_REFERENCE", "P2", invoicePath, ("invoice_id", invoiceId)));
                kind = r.GetString(0); invoiceSupplier = r.GetGuid(1); invoiceCurrency = r.GetString(2).Trim();
            }
            if (kind != "INVOICE") return Fail(Error("CONFIG.INVALID_REFERENCE", "P2", invoicePath, ("reason", "a credit note credits an invoice"), ("invoice_kind", kind)));
            await using (var cmd = tx.Command("select exists (select 1 from core.purchase_invoice where tenant_id = @t and company_id = @c and reversal_of_purchase_invoice_id = @i)"))
            {
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("i", invoiceId);
                if ((bool)(await cmd.ExecuteScalarAsync(ct))!) return Fail(Error("ORDER.INVOICE_REVERSED", "P2", invoicePath, ("invoice_id", invoiceId)));
            }
            if (supplier != Guid.Empty && (invoiceSupplier != supplier || invoiceCurrency != currency))
                return Fail(Error("SCHEMA.INVALID_VALUE", "P2", "/lines", ("reason", "the invoices of one credit note have one supplier and one currency")));
            supplier = invoiceSupplier; currency = invoiceCurrency;
        }

        // the rows of the invoices, then position 1 of the lock order: the order rows, sorted
        var rows = new Dictionary<(Guid, int), InvoiceRow>();
        foreach (Guid invoiceId in invoiceIds)
        {
            await using var cmd = tx.Command(
                "select line_no, purchase_order_id, purchase_order_line_no, receipt_id, receipt_line_no, base_quantity, unit_price, net_amount, order_unit_price, match_mode_used, tolerance_used, tax_code_id, stock_document_id, stock_document_line_no, price_difference_lc, on_hand_part_lc, consumed_part_lc, dropship_confirmation_id " +
                "from core.purchase_invoice_line where tenant_id = @t and company_id = @c and purchase_invoice_id = @i and line_kind = 'MATCHED'");
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("i", invoiceId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                rows[(invoiceId, r.GetInt32(0))] = new InvoiceRow(r.GetInt32(0), r.IsDBNull(1) ? Guid.Empty : r.GetGuid(1), r.IsDBNull(2) ? 0 : r.GetInt32(2), r.IsDBNull(3) ? null : r.GetGuid(3), r.IsDBNull(4) ? null : r.GetInt32(4), r.GetDecimal(5), r.GetDecimal(6), r.GetDecimal(7),
                    r.IsDBNull(8) ? null : r.GetDecimal(8), r.IsDBNull(9) ? null : r.GetString(9).Trim(), r.IsDBNull(10) ? null : r.GetDecimal(10), r.IsDBNull(11) ? null : r.GetGuid(11),
                    r.IsDBNull(12) ? null : r.GetGuid(12), r.IsDBNull(13) ? null : r.GetInt32(13), r.GetDecimal(14), r.GetDecimal(15), r.GetDecimal(16), r.IsDBNull(17) ? null : r.GetGuid(17));
        }
        await using (var cmd = tx.Command("select purchase_order_id from core.purchase_order where tenant_id = @t and company_id = @c and purchase_order_id = any(@ids) order by purchase_order_id for update"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("ids", rows.Values.Select(x => x.OrderId).Distinct().Order().ToArray());
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) { }
        }
        await using (var cmd = tx.Command("select restriction_status from core.business_partner where tenant_id = @t and partner_id = @p"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("p", supplier);
            if (await cmd.ExecuteScalarAsync(ct) as string == "RESTRICTED") return Fail(Error("MASTER.PARTNER_RESTRICTED", "P2", "/purchase_invoice_id", ("partner_id", supplier)));
        }
        await using (var cmd = tx.Command("select exists (select 1 from core.purchase_invoice where tenant_id = @t and company_id = @c and supplier_partner_id = @p and supplier_invoice_number = @n and invoice_kind in ('INVOICE', 'CREDIT_NOTE'))"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("p", supplier); cmd.Parameters.AddWithValue("n", req.SupplierCreditNoteNumber);
            if ((bool)(await cmd.ExecuteScalarAsync(ct))!) return Fail(Error("ORDER.DUPLICATE_SUPPLIER_INVOICE", "P2", "/supplier_credit_note_number", ("supplier_invoice_number", req.SupplierCreditNoteNumber)));
        }
        decimal taxTolerance = 0m;
        await using (var cmd = tx.Command("select tax_amount_tolerance from core.company_setting_version where tenant_id = @t and company_id = @c and effective_from <= now() order by effective_from desc limit 1"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId);
            if (await cmd.ExecuteScalarAsync(ct) is decimal tol) taxTolerance = tol;
        }
        decimal declared = req.Lines.Sum(l => l.CreditAmountNet + l.TaxAmount!.Value);
        if (Math.Abs(declared - req.GrossAmount) > taxTolerance) return Fail(Error("MATCH.GROSS_MISMATCH", "P4", "/gross_amount", ("gross_amount", req.GrossAmount), ("lines_total", declared), ("tolerance", taxTolerance)));
        var apAccount = await AccountDeterminationResolver.ResolveAsync(tx, tenantId, companyId, "AP_CONTROL", null, null, supplier, null, postingDate, ct);
        if (apAccount is null) return Fail(Error("ORDER.ACCOUNT_DETERMINATION_MISSING", "P5", "/lines", ("role_code", "AP_CONTROL"), ("partner_id", supplier)));
        int lcScale = await ScaleOfAsync(tx, currency, ct);
        int localScale = await ScaleOfAsync(tx, company.LocalCurrency, ct);

        // the lines: each credits a row of the invoice within its net amount less what is credited
        var work = new List<CreditWork>();
        var running = new Dictionary<(Guid, int), decimal>();
        var costRead = new Dictionary<Guid, (decimal Qty, decimal Value)>();
        var keyedCost = new Dictionary<(Guid, Guid?, Guid?), (decimal Qty, decimal Value)>();
        var runningReturn = new Dictionary<(Guid, int), decimal>();
        var runningQuantity = new Dictionary<(Guid, int), decimal>();
        bool isReturn = req.CreditKind == "RETURN";
        for (int i = 0; i < req.Lines.Count; i++)
        {
            PurchaseCreditLineInput l = req.Lines[i];
            string p = $"/lines/{i}";
            Guid lineInvoice = l.PurchaseInvoiceId ?? req.PurchaseInvoiceId;
            if (!rows.TryGetValue((lineInvoice, l.InvoiceLineNo), out InvoiceRow? row)) { errors.Add(Error("CONFIG.INVALID_REFERENCE", "P2", p + "/invoice_line_no", ("line_no", l.InvoiceLineNo))); continue; }
            decimal credited = 0m;
            await using (var cmd = tx.Command(
                "select coalesce(sum(l.net_amount), 0) from core.purchase_invoice_line l join core.purchase_invoice h on h.tenant_id = l.tenant_id and h.company_id = l.company_id and h.purchase_invoice_id = l.purchase_invoice_id " +
                "left join core.purchase_invoice o on o.tenant_id = h.tenant_id and o.company_id = h.company_id and o.purchase_invoice_id = h.reversal_of_purchase_invoice_id " +
                "where l.tenant_id = @t and l.company_id = @c and coalesce(l.credits_purchase_invoice_id, h.credits_invoice_id, o.credits_invoice_id) = @i and l.credits_invoice_line_no = @n"))
            {
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("i", lineInvoice); cmd.Parameters.AddWithValue("n", l.InvoiceLineNo);
                credited = -(decimal)(await cmd.ExecuteScalarAsync(ct))!;
            }
            decimal cap = row.Net - credited - running.GetValueOrDefault((lineInvoice, l.InvoiceLineNo));
            if (l.CreditAmountNet > cap) { errors.Add(Error("ORDER.CREDIT_EXCEEDS_INVOICED", "P4", p + "/credit_amount_net", ("credit_amount_net", l.CreditAmountNet), ("cap", Math.Max(0m, cap)), ("cap_source", "INVOICE_LINE"))); continue; }
            // a line of a receipt without an order has the facts of its item, its supplier and its warehouse (7.2, D3)
            ReceiptLine? direct = row.StockDocId is { } sd && row.StockLine is { } sln ? await ReadDirectReceiptAsync(tx, tenantId, companyId, sd, sln, ct) : null;
            OrderLine? ol = row.StockDocId is not null
                ? (direct is null ? null : await DirectOrderLineAsync(tx, tenantId, companyId, supplier, direct, ct))
                : await ReadOrderLineAsync(tx, tenantId, companyId, row.OrderId, row.OrderLineNo, ct);
            if (ol is null) { errors.Add(Error("CONFIG.INVALID_REFERENCE", "P2", p, ("reason", "the order line of the invoice line is not found"))); continue; }
            if (ol.ItemType == "GOODS" && row.ReceiptId is null && row.StockDocId is null && row.DropshipId is null) { errors.Add(Error("LIMIT.CREDIT_UNRECEIVED_NOT_BUILT", "P2", p + "/invoice_line_no", ("line_no", l.InvoiceLineNo), ("reason", "the line waits for its receipt"))); continue; }
            bool stock = ol.ItemType == "GOODS" && (row.ReceiptId is not null || row.StockDocId is not null || row.DropshipId is not null);
            string role = stock ? (row.DropshipId is not null ? "DROPSHIP_CLEARING" : "GR_IR") : "PURCHASE_EXPENSE";
            var account = await AccountDeterminationResolver.ResolveAsync(tx, tenantId, companyId, role, ol.ItemGroup, ol.Warehouse, stock ? null : supplier, ol.ItemId, postingDate, ct);
            if (account is null) { errors.Add(Error("ORDER.ACCOUNT_DETERMINATION_MISSING", "P5", p, ("role_code", role), ("item_id", ol.ItemId))); continue; }
            running[(lineInvoice, l.InvoiceLineNo)] = running.GetValueOrDefault((lineInvoice, l.InvoiceLineNo)) + l.CreditAmountNet;
            var w = new CreditWork(i, l, row, ol, stock, account.AccountId) { InvoiceId = lineInvoice, AdjustAmount = stock ? l.CreditAmountNet : 0m };
            if (isReturn)
            {
                if (!stock || direct is not null) { errors.Add(Error("CONFIG.INVALID_REFERENCE", "P2", p + "/return_id", ("reason", "a return credit credits a line of an order receipt or of a dropship confirmation"))); continue; }
                CommandError? refused = await PlanReturnCreditAsync(tx, tenantId, companyId, lineInvoice, w, p, runningReturn, runningQuantity, costRead, lcScale, currency != company.LocalCurrency ? localScale : null, ct);
                if (refused is not null) { errors.Add(refused); continue; }
            }
            else if (stock && row.DropshipId is not null)
            {
                // a dropship line has no stock: the whole credit is cost of goods sold (7.2, the dropship part)
                w.OnHand = 0m; w.Consumed = l.CreditAmountNet;
            }
            else if (stock)
            {
                // the movement of the receipt line: a FIFO item, a lot or serial and a cost warehouse have a cost key of their own, whose quantity and layer the credit works on
                ReceiptLine? movementRef = direct ?? (row.ReceiptId is { } rid && row.ReceiptLineNo is { } rln ? await ReceiptMovementAsync(tx, tenantId, companyId, rid, rln, ct) : null);
                var keyed = movementRef is null ? null : await KeyedMovementAsync(tx, tenantId, companyId, ol.ItemId, movementRef, keyedCost, ct);
                decimal onHandQuantity;
                if (keyed is { } k) { onHandQuantity = Math.Min(row.BaseQuantity, k.OnHandQuantity); w.Key = k.Key; }
                else
                {
                    if (!costRead.TryGetValue(ol.ItemId, out var cs)) costRead[ol.ItemId] = cs = await CostBalanceAsync(tx, tenantId, companyId, ol.ItemId, ct);
                    onHandQuantity = Math.Min(row.BaseQuantity, cs.Qty);
                }
                w.OnHand = Math.Round(l.CreditAmountNet * onHandQuantity / row.BaseQuantity, lcScale, MidpointRounding.AwayFromZero);
                w.Consumed = l.CreditAmountNet - w.OnHand;
                if (w.OnHand != 0m)
                {
                    (Guid Warehouse, Guid? Location)? place = keyed is { } kp ? (kp.Warehouse, kp.Location) : direct is not null ? await MovementPlaceAsync(tx, tenantId, companyId, direct, ct) : await PlaceOfReceiptLineAsync(tx, tenantId, companyId, row.ReceiptId!.Value, row.ReceiptLineNo!.Value, ct);
                    if (place is null) { errors.Add(Error("MATCH.NO_RECEIPT", "P2", p, ("reason", "the movement of the receipt line is not found"))); continue; }
                    (w.Warehouse, w.Location) = place.Value;
                }
            }
            w.OnHandLc = w.OnHand; w.ConsumedLc = w.Consumed;
            if (currency != company.LocalCurrency && stock)
            {
                // a stock line in a foreign currency (10, 4.2): stock and cost of goods sold are taken out at the book value of the receipt, the rate it was valued at, whatever the rate of the credit.
                // The rest of the credit, at the rate of its date, is the exchange difference of the document (02, 5.2)
                // a dropship line: the book value is that of the confirmation (its journal in the order currency), 13.2cb
                decimal? bookRate = row.DropshipId is { } confirmation ? await DropshipBookRateAsync(tx, tenantId, companyId, confirmation, currency, ct) : await ReceiptBookRateAsync(tx, tenantId, companyId, direct, row, currency, ct);
                if (bookRate is null) { errors.Add(Error("LIMIT.INVOICE_FOREIGN_CURRENCY_NOT_BUILT", "P2", p, ("currency", currency), ("reason", "the receipt of the line is not valued in the currency of the credit"))); continue; }
                w.OnHandLc = PostingRules.Round(w.OnHand * bookRate.Value, localScale);
                w.ConsumedLc = PostingRules.Round(w.Consumed * bookRate.Value, localScale);
            }
            work.Add(w);
        }
        if (errors.Count > 0) return CommandResult<PurchaseCreditNoteResult>.Rejected(errors);

        // the finance document: credit lines (negative) with the tax facts, the difference lines of a stock line, and the payable that the pipeline balances
        var lines = new List<RequestLine>();
        var localAmounts = new Dictionary<string, decimal>();   // the local amounts of the lines that take stock out at book value (F-IMPL-115)
        var restricted = new HashSet<int>();   // the journal lines (0-based) of stock lines: no partial deduction (11, 7.3)
        foreach (CreditWork w in work)
        {
            PurchaseCreditLineInput l = w.Input;
            lines.Add(new RequestLine(l.LineRef, w.Account, -l.CreditAmountNet, TaxClassId: w.Line.TaxClassId, TaxDate: req.CreditDate, OriginCountry: w.Line.Origin, DestinationCountry: w.Line.Destination,
                TaxCodeId: l.TaxCodeId ?? w.Row.TaxCodeId, TaxAmountTc: -l.TaxAmount, OpenItem: w.Stock ? new OpenItemRequest(null, req.CreditDate) : null));
            w.Main = lines.Count;
            if (w.Stock) restricted.Add(lines.Count - 1);
            if (!w.Stock) continue;
            if (w.AdjustAmount != 0m)
            {
                lines.Add(new RequestLine(l.LineRef + "#GA", w.Account, w.AdjustAmount, OpenItem: new OpenItemRequest(null, req.CreditDate)));
                w.Adjust = lines.Count;
            }
            if (w.OnHand != 0m)
            {
                var inventory = await AccountDeterminationResolver.ResolveAsync(tx, tenantId, companyId, "INVENTORY", w.Line.ItemGroup, w.Line.Warehouse, null, w.Line.ItemId, postingDate, ct);
                if (inventory is null) return Fail(Error("INVENTORY.ACCOUNT_DETERMINATION_MISSING", "P5", $"/lines/{w.Index}", ("role_code", "INVENTORY"), ("item_id", w.Line.ItemId)));
                lines.Add(new RequestLine(l.LineRef + "#IV", inventory.AccountId, -w.OnHand));
                if (currency != company.LocalCurrency) localAmounts[l.LineRef + "#IV"] = -w.OnHandLc;
            }
            if (w.Consumed != 0m)
            {
                var cogs = await AccountDeterminationResolver.ResolveAsync(tx, tenantId, companyId, "COGS", w.Line.ItemGroup, w.Line.Warehouse, null, w.Line.ItemId, postingDate, ct);
                if (cogs is null) return Fail(Error("INVENTORY.ACCOUNT_DETERMINATION_MISSING", "P5", $"/lines/{w.Index}", ("role_code", "COGS"), ("item_id", w.Line.ItemId)));
                lines.Add(new RequestLine(l.LineRef + "#CG", cogs.AccountId, -w.Consumed));
                if (currency != company.LocalCurrency) localAmounts[l.LineRef + "#CG"] = -w.ConsumedLc;
            }
        }
        const string ApRef = "AP";
        lines.Add(new RequestLine(ApRef, apAccount.AccountId, 0m, OpenItem: new OpenItemRequest(supplier, req.CreditDate, null, req.DueDate ?? req.CreditDate)));
        var journal = new PostJournalDocumentRequest(companyId, null, "AP_CREDIT", req.CreditDate, postingDate, currency, null, null, req.SourceDocumentRef, lines, supplier);

        Guid creditId = Guid.NewGuid(), journalId = Guid.NewGuid();
        Guid? stockId = work.Any(w => w.OnHand != 0m) ? Guid.NewGuid() : null;
        var clearingIds = work.Where(w => w.Stock).Select(w => w.Account).Distinct().ToDictionary(a => a, _ => Guid.NewGuid());
        List<Dictionary<string, object?>> linkRows = [];
        var headerDigest = new Dictionary<string, object?>
        {
            ["purchase_invoice_id"] = creditId, ["invoice_kind"] = "CREDIT_NOTE", ["supplier_partner_id"] = supplier, ["supplier_invoice_number"] = req.SupplierCreditNoteNumber, ["invoice_date"] = req.CreditDate,
            ["due_date"] = req.DueDate, ["currency"] = currency, ["gross_amount"] = -req.GrossAmount, ["stock_document_id"] = stockId, ["credits_invoice_id"] = req.PurchaseInvoiceId, ["credit_kind"] = req.CreditKind,
            ["reversal_of_purchase_invoice_id"] = null, ["reason_code"] = req.ReasonCode, ["line_count"] = work.Count
        };
        byte[] DigestOf(JournalDocumentPoster.EmbeddedFacts facts)
        {
            linkRows = [];
            foreach (CreditWork w in work)
            {
                TaxLineSeed? tax = facts.Tax.Lines.FirstOrDefault(t => t.Bases.Any(b => b.Index == w.Index));
                Guid? code = tax?.CodeId ?? (facts.Tax.BaseCodes.TryGetValue(w.Index, out Guid c) ? c : null);
                linkRows.Add(new Dictionary<string, object?>
                {
                    ["line_no"] = linkRows.Count + 1, ["line_kind"] = "MATCHED", ["purchase_order_id"] = w.Row.OrderId == Guid.Empty ? null : w.Row.OrderId, ["purchase_order_line_no"] = w.Row.OrderId == Guid.Empty ? null : w.Row.OrderLineNo, ["receipt_id"] = null, ["receipt_line_no"] = null,
                    ["stock_document_id"] = null, ["stock_document_line_no"] = null, ["base_quantity"] = -w.Quantity, ["unit_price"] = w.Row.UnitPrice, ["net_amount"] = -w.Input.CreditAmountNet,
                    ["tax_amount"] = -w.Input.TaxAmount!.Value, ["order_unit_price"] = w.Row.OrderUnitPrice, ["match_mode_used"] = w.Row.MatchMode, ["tolerance_used"] = w.Row.Tolerance,
                    ["price_difference_lc"] = w.Stock ? -(w.OnHandLc + w.ConsumedLc) : 0m, ["on_hand_part_lc"] = -w.OnHandLc, ["consumed_part_lc"] = w.Row.DropshipId is not null ? 0m : -w.ConsumedLc, ["dropship_part_lc"] = w.Row.DropshipId is not null ? -w.ConsumedLc : 0m, ["unreceived_gr_ir_lc"] = 0m,
                    ["gr_ir_clearing_id"] = w.Stock ? clearingIds[w.Account] : null, ["tax_code_id"] = code, ["tax_code_version_id"] = tax?.VersionId, ["tax_date"] = tax?.TaxDate, ["journal_line_no"] = w.Main,
                    ["credits_invoice_line_no"] = w.Input.InvoiceLineNo, ["credits_purchase_invoice_id"] = w.InvoiceId, ["dropship_confirmation_id"] = w.Row.DropshipId, ["return_id"] = w.Input.ReturnId, ["return_line_no"] = w.Input.ReturnLineNo, ["line_ref"] = w.Input.LineRef
                });
            }
            return PurchaseCreditRules.Digest(headerDigest, linkRows.Select(r => (IReadOnlyDictionary<string, object?>)r.Where(kv => kv.Key is not ("line_ref" or "dropship_confirmation_id")).ToDictionary(kv => kv.Key, kv => kv.Value)).ToList());
        }

        StockDraft? stockDraft = null;
        async Task<byte[]?> DetailAsync(JournalDocumentPoster.EmbeddedFacts facts)
        {
            RejectPartialDeduction(facts, restricted);
            byte[] link = DigestOf(facts);
            if (stockId is null) return link;
            var adjustments = work.Where(w => w.OnHand != 0m).Select(w => new AdjItem(w.Line.ItemId, w.Warehouse!.Value, w.Location, -w.OnHandLc, w.Input.LineRef, -w.OnHand, w.Key)).ToList();
            stockDraft = await PrepareStockAsync(tx, tenantId, companyId, ctx, stockId.Value, journalId, req.CreditDate, postingDate, currency, adjustments, costRead, link, ct, CreditCommandName, keyedCost);
            return CombinedDigest(link, stockDraft.RowHash);
        }

        Guid logId = Guid.Empty;
        decimal taxTotal = 0m, gross = 0m;
        async Task AfterAsync(TenantTransaction t, PostedDocument posted, JournalDocumentPoster.EmbeddedFacts facts)
        {
            taxTotal = -facts.Tax.Lines.Sum(x => x.TaxTc);
            gross = facts.Request.Lines.Single(x => x.LineRef == ApRef).AmountTc;
            await using (var cmd = t.Command(
                "insert into core.purchase_invoice (tenant_id, company_id, purchase_invoice_id, invoice_kind, supplier_partner_id, supplier_invoice_number, invoice_date, due_date, currency, gross_amount, journal_document_id, " +
                "stock_document_id, credits_invoice_id, credit_kind, reason_code, source_system, source_document_ref, created_by, correlation_id, idempotency_key) " +
                "values (@t, @c, @id, 'CREDIT_NOTE', @s, @num, @d, @due, @cur, @g, @j, @sd, @credits, @kind, @reason, @src, @ref, @by, @corr, @key)"))
            {
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("id", creditId); cmd.Parameters.AddWithValue("s", supplier);
                cmd.Parameters.AddWithValue("num", req.SupplierCreditNoteNumber); cmd.Parameters.AddWithValue("d", req.CreditDate); cmd.Parameters.AddWithValue("cur", currency);
                cmd.Parameters.AddWithValue("g", -req.GrossAmount); cmd.Parameters.AddWithValue("j", posted.DocumentId); cmd.Parameters.AddWithValue("credits", req.PurchaseInvoiceId);
                cmd.Parameters.AddWithValue("kind", req.CreditKind); cmd.Parameters.AddWithValue("reason", req.ReasonCode); cmd.Parameters.AddWithValue("src", ctx.SourceSystem);
                cmd.Parameters.AddWithValue("by", ctx.Actor); cmd.Parameters.AddWithValue("corr", ctx.CorrelationId); cmd.Parameters.AddWithValue("key", ctx.IdempotencyKey);
                cmd.Parameters.Add(new NpgsqlParameter("due", NpgsqlDbType.Date) { Value = (object?)req.DueDate ?? DBNull.Value });
                cmd.Parameters.Add(new NpgsqlParameter("sd", NpgsqlDbType.Uuid) { Value = (object?)stockId ?? DBNull.Value });
                cmd.Parameters.Add(new NpgsqlParameter("ref", NpgsqlDbType.Text) { Value = (object?)req.SourceDocumentRef ?? DBNull.Value });
                await cmd.ExecuteNonQueryAsync(ct);
            }
            foreach (var group in work.Where(w => w.Stock).GroupBy(w => w.Account).OrderBy(g => g.Key))
                await ClearCreditPairsAsync(t, tenantId, companyId, ctx, group.ToList(), group.Key, posted, clearingIds[group.Key], creditId, req.CreditDate, clearingIds.Keys.Order().ToList().IndexOf(group.Key) + 1, ct);
            foreach (var row in linkRows) await InsertCreditLineAsync(t, tenantId, companyId, creditId, row, ct);
            if (stockDraft is not null) await InsertStockAsync(t, tenantId, companyId, ctx, stockDraft, req.CreditDate, postingDate, currency, ct);
            logId = await CommandSupport.WriteLogAsync(t, tenantId, companyId, ctx, CreditCommandName, fingerprint, "PURCHASE_INVOICE", creditId, ct);
            await CommandSupport.WriteOutboxAsync(t, tenantId, companyId, ctx, "invoice.posted", "PURCHASE_INVOICE", $"{companyId:D}/{creditId:D}", "POSTED", DateTime.UtcNow, isAudit: true,
                JsonSerializer.Serialize(new Dictionary<string, object?> { ["chain_type"] = "LEDGER", ["row_hash"] = posted.RowHash, ["chain_seq"] = posted.ChainSeq }),
                JsonSerializer.Serialize(new Dictionary<string, object?> { ["document_number"] = posted.DocumentNumber, ["supplier_partner_id"] = supplier, ["lines"] = linkRows.Count, ["journal_document_id"] = posted.DocumentId, ["credit_kind"] = req.CreditKind }), ct);
        }

        var embedding = new JournalDocumentPoster.PostEmbedding(CreditCommandName, "ORDER", ApRef, null, WriteLog: false, Commit: false, AfterAsync, journalId, DetailAsync, LocalAmounts: localAmounts);
        var postedResult = await _poster.PostCoreAsync(tx, tenantId, ctx, journal, fingerprint, embedding, ct);
        if (postedResult.Status != CommandStatus.Ok) return CommandResult<PurchaseCreditNoteResult>.Rejected(MapPartialDeduction(postedResult.Errors, restricted));
        PostedDocument doc = postedResult.Value!;
        var result = new PurchaseCreditNoteResult(creditId, doc.DocumentId, doc.DocumentNumber, req.CreditKind, work.Sum(w => w.Input.CreditAmountNet), taxTotal, gross, doc.RowHash,
            work.Select((w, k) => new PurchaseCreditLineResult(k + 1, w.Input.LineRef, w.Input.InvoiceLineNo, w.Input.CreditAmountNet, w.Input.TaxAmount!.Value, w.Main, w.OnHand, w.Consumed)).ToList(), stockId);
        await tx.CommitAsync(ct);
        return CommandResult<PurchaseCreditNoteResult>.Ok(result, logId, postedResult.Warnings);
    }

    /// <summary>
    /// The GR/IR lines of a stock credit line (the credit that carries the tax facts and, when it is not zero, the line that gives the difference back) are open items without partner on one account.
    /// An amount credit clears them against each other; a return credit clears them against the share of the GR/IR debit that the purchase return left, so no GR/IR item stays open for goods that
    /// were returned and credited (7.3). One clearing of method AUTO_MATCH per account. The group and reporting amounts of the return share make the items net to zero.
    /// </summary>
    private static async Task ClearCreditPairsAsync(
        TenantTransaction tx, Guid tenantId, Guid companyId, CommandContext ctx, List<CreditWork> works, Guid account, PostedDocument credit, Guid clearingId, Guid creditId, DateOnly date, int number, CancellationToken ct)
    {
        var items = new List<(Guid Doc, int Line, string Currency, decimal Tc, decimal Lc, decimal Gc, decimal? Rc)>();
        var returnItems = new List<(Guid Doc, int Line, decimal Tc, decimal Lc, decimal Gc, decimal? Rc)>();
        foreach (CreditWork w in works)
        {
            PostedLine main = credit.Lines.Single(x => x.LineNo == w.Main);
            PostedLine? adjust = w.Adjust is { } an ? credit.Lines.Single(x => x.LineNo == an) : null;
            items.Add((credit.DocumentId, main.LineNo, credit.TransactionCurrency, main.AmountTc, main.AmountLc, main.AmountGc, main.AmountRc));
            if (adjust is not null) items.Add((credit.DocumentId, adjust.LineNo, credit.TransactionCurrency, adjust.AmountTc, adjust.AmountLc, adjust.AmountGc, adjust.AmountRc));
            if (!w.IsReturn) continue;
            // the debit item of the return line, locked and read again: it must still hold the share
            Residual? now = await ReadResidualAsync(tx, tenantId, companyId, w.ReturnJournal, w.ReturnItemLine, null, null, null, true, ct);
            // a return of a receipt in a foreign currency: the debit item is in that currency at its book value, so the credit and the share net to zero in the transaction currency only
            bool fx = w.ReturnShareLc is not null;
            if (now is null || now.Lc < (w.ReturnShareLc ?? w.ReturnShare) || main.AmountTc + (adjust?.AmountTc ?? 0m) + w.ReturnShare != 0m || (!fx && main.AmountLc + (adjust?.AmountLc ?? 0m) + w.ReturnShare != 0m))
                throw new MatchRejection(new CommandError("SYSTEM.CONFLICT", "P7", "", null, true));
            decimal gc = fx ? w.ReturnShareGc : -(main.AmountGc + (adjust?.AmountGc ?? 0m));
            decimal? rc = fx ? w.ReturnShareRc : main.AmountRc is null ? null : -(main.AmountRc + (adjust?.AmountRc ?? 0m));
            returnItems.Add((w.ReturnJournal, w.ReturnItemLine, w.ReturnShare, w.ReturnShareLc ?? w.ReturnShare, gc, rc));
            items.Add((w.ReturnJournal, w.ReturnItemLine, fx ? credit.TransactionCurrency : main.CurrencyLc, w.ReturnShare, w.ReturnShareLc ?? w.ReturnShare, gc, rc));
        }
        // the items net to zero in the transaction currency; in local, group and reporting currency the residual is the realised exchange difference of a foreign-currency return (03, 3.1)
        decimal resLc = items.Sum(i => i.Lc), resGc = items.Sum(i => i.Gc);
        decimal? resRc = items.Any(i => i.Rc is null) ? null : items.Sum(i => i.Rc ?? 0m);
        bool fxDifference = works.Any(w => w.ReturnShareLc is not null) && (resLc != 0m || resGc != 0m || resRc is not null and not 0m);
        if (items.Sum(i => i.Tc) != 0m || (!fxDifference && (resLc != 0m || resGc != 0m || resRc is not null and not 0m)))
            throw new MatchRejection(Error("LIMIT.INVOICE_PRICE_DIFFERENCE_NOT_BUILT", "P4", "/lines", ("reason", "the GR/IR lines of the credit do not net to zero")));
        (long headSeq, byte[] headHash, _) = await CommandSupport.LockOrCreateHeadAsync(tx, tenantId, companyId, ClearingHash2.ChainType, "", LedgerHash2.Genesis(tenantId, companyId, ClearingHash2.ChainType, ""), ct);
        DateTime at = DateTime.UtcNow;
        at = new DateTime(at.Ticks - at.Ticks % 10, DateTimeKind.Utc);
        long seq = headSeq + 1;
        string baseKey = ctx.IdempotencyKey.Length > 90 ? ctx.IdempotencyKey[..90] : ctx.IdempotencyKey;
        CommandContext cctx = ctx with { IdempotencyKey = $"{baseKey}#C{number}" };
        string matchingRef = creditId.ToString("D");
        var synthetic = new PostClearingRequest(companyId, account, null, date, "AUTO_MATCH", matchingRef, null, []);
        ClearingPoster.Built? difference = null;
        if (fxDifference)
        {
            var companyRow = (await JournalDocumentPoster.ReadCompanyAsync(tx, tenantId, companyId, ct))!;
            Guid ledgerId = await ClearingPoster.ReadDefaultLedgerAsync(tx, tenantId, companyId, ct) ?? Guid.Empty;
            var differenceSeries = await JournalDocumentPoster.ReadSeriesAsync(tx, tenantId, companyId, ClearingPoster.DifferenceType, date, ledgerId, ct);
            long? lastNumber = differenceSeries is null ? null : await ClearingPoster.LockCounterAsync(tx, tenantId, companyId, differenceSeries.SeriesId, credit.FiscalYear, ct);
            if (differenceSeries is null || lastNumber is null)
                throw new MatchRejection(Error("SERIES.NO_ASSIGNMENT", "P2", "/lines", ("document_type", ClearingPoster.DifferenceType), ("posting_date", date), ("reason", "the exchange difference of a foreign-currency return credit")));
            (long ledgerSeq, byte[] ledgerHash) = await ClearingPoster.LockLedgerHeadAsync(tx, tenantId, companyId, ledgerId, ct);
            var period = await JournalDocumentPoster.CheckPeriodAsync(tx, tenantId, companyId, date, ctx, true, ct);
            if (period.Errors.Count > 0) throw new MatchRejection(period.Errors[0]);
            difference = await ClearingPoster.BuildDifferenceAsync(tx, tenantId, cctx, synthetic, companyRow, ledgerId, differenceSeries, (int)lastNumber.Value, ledgerSeq, ledgerHash, period,
                [credit.TransactionCurrency], resLc, resGc, resRc, at, ct);
            if (difference.Errors.Count > 0) throw new MatchRejection(difference.Errors[0]);
            items.Add((difference.DocumentId, difference.Offset!.LineNo, difference.Offset.CurrencyTc, 0m, difference.Offset.Lc, difference.Offset.Gc, difference.Offset.Rc));
        }
        var body = new Dictionary<string, object?>
        {
            ["clearing_id"] = clearingId, ["clearing_type"] = "CLEAR", ["clearing_date"] = date, ["fiscal_year"] = credit.FiscalYear, ["fiscal_period"] = credit.FiscalPeriod, ["cleared_at"] = at,
            ["account_id"] = account, ["partner_id"] = null, ["document_id"] = difference?.DocumentId, ["reset_of_clearing_id"] = null, ["clearing_method"] = "AUTO_MATCH", ["matching_ref"] = matchingRef,
            ["source_system"] = ctx.SourceSystem, ["idempotency_key"] = cctx.IdempotencyKey, ["command_name"] = CreditCommandName, ["cleared_by"] = ctx.Actor, ["correlation_id"] = ctx.CorrelationId
        };
        var itemRows = items.Select((i, k) => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
        {
            ["tenant_id"] = tenantId, ["company_id"] = companyId, ["clearing_id"] = clearingId, ["item_no"] = k + 1, ["clearing_date"] = date, ["open_item_document_id"] = i.Doc, ["open_item_line_no"] = i.Line,
            ["currency_tc"] = i.Currency, ["cleared_amount_tc"] = i.Tc, ["cleared_amount_lc"] = i.Lc, ["cleared_amount_gc"] = i.Gc, ["cleared_amount_rc"] = i.Rc
        }).ToList();
        byte[] rowHash = ClearingHash2.RowHash(tenantId, companyId, seq, headHash, body, ClearingHash2.ItemsDigest(itemRows), difference?.RowHash);
        await ClearingPoster.InsertClearingAsync(tx, tenantId, synthetic, cctx, clearingId, difference?.DocumentId, seq, credit.FiscalYear, credit.FiscalPeriod, at, headHash, rowHash, "CLEAR", null, CreditCommandName, ct);
        for (int k = 0; k < items.Count; k++)
            await ClearingPoster.InsertItemAsync(tx, tenantId, synthetic, clearingId, k + 1, items[k].Doc, items[k].Line, items[k].Currency, items[k].Tc, items[k].Lc, items[k].Gc, items[k].Rc, ct);
        // the credit lines and the offset line of the difference document are open items that are created already cleared
        foreach (var i in items.Where(x => x.Doc == credit.DocumentId || x.Doc == difference?.DocumentId))
            await ClearingPoster.UpdateOpenItemAsync(tx, tenantId, companyId, i.Doc, i.Line, clearingId, "CLEARED", i.Tc, i.Lc, i.Gc, i.Rc, ct);
        foreach (var r in returnItems.GroupBy(x => (x.Doc, x.Line)))
        {
            // the cleared amounts of the return's item grow by the shares, and it is cleared when the line is
            decimal addTc = r.Sum(x => x.Tc), addLc = r.Sum(x => x.Lc), addGc = r.Sum(x => x.Gc); decimal? addRc = r.Any(x => x.Rc is not null) ? r.Sum(x => x.Rc ?? 0m) : null;
            await using var cmd = tx.Command(
                "select l.amount_tc, l.amount_lc, oi.cleared_amount_tc, oi.cleared_amount_lc, oi.cleared_amount_gc, oi.cleared_amount_rc from core.journal_line_open_item oi join core.journal_line l on l.tenant_id = oi.tenant_id " +
                "and l.company_id = oi.company_id and l.document_id = oi.document_id and l.line_no = oi.line_no where oi.tenant_id = @t and oi.company_id = @c and oi.document_id = @d and oi.line_no = @n");
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("d", r.Key.Doc); cmd.Parameters.AddWithValue("n", r.Key.Line);
            decimal lineTc, lineLc, cTc, cLc, cGc; decimal? cRc;
            await using (var rd = await cmd.ExecuteReaderAsync(ct))
            {
                await rd.ReadAsync(ct);
                lineTc = rd.GetDecimal(0); lineLc = rd.GetDecimal(1); cTc = rd.GetDecimal(2); cLc = rd.GetDecimal(3); cGc = rd.GetDecimal(4); cRc = rd.IsDBNull(5) ? null : rd.GetDecimal(5);
            }
            decimal tc = cTc + addTc, lc = cLc + addLc;
            await ClearingPoster.UpdateOpenItemAsync(tx, tenantId, companyId, r.Key.Doc, r.Key.Line, clearingId, tc == lineTc && lc == lineLc ? "CLEARED" : "PARTIAL", tc, lc, cGc + addGc, cRc is null && addRc is null ? null : (cRc ?? 0m) + (addRc ?? 0m), ct);
        }
        await ClearingPoster.MoveHeadAsync(tx, tenantId, companyId, ClearingHash2.ChainType, "", seq, rowHash, ClearingHash2.Version, ct);
        await CommandSupport.WriteOutboxAsync(tx, tenantId, companyId, ctx, "clearing.posted", "CLEARING", $"{companyId:D}/{clearingId:D}", "POSTED", at, isAudit: true,
            JsonSerializer.Serialize(new Dictionary<string, object?> { ["chain_type"] = "CLEARING", ["scope"] = "", ["chain_seq"] = seq, ["row_hash"] = Canonical.FormatHex32(rowHash) }),
            JsonSerializer.Serialize(new Dictionary<string, object?> { ["clearing_id"] = clearingId, ["partner_id"] = null, ["account_id"] = account, ["items"] = items.Count }), ct);
    }

    /// <summary>
    /// The facts of a return credit line (7.3): the return line (posted, of the order line of the invoice line), the caps (the returned quantity of the return line and the invoiced quantity of the invoice
    /// line, each less what is credited, ORDER.CREDIT_EXCEEDS_INVOICED with the cap source), the share of the GR/IR debit that the return left (the share that credits the last of the returned quantity takes
    /// the rest), the difference between the credit and that share and its split into the earlier price difference parts of the invoice line (on hand and consumed, in the proportion in which that line posted
    /// them), and where the part on hand goes (the warehouse and location of the return).
    /// </summary>
    private static async Task<CommandError?> PlanReturnCreditAsync(
        TenantTransaction tx, Guid tenantId, Guid companyId, Guid invoiceId, CreditWork w, string path, Dictionary<(Guid, int), decimal> runningReturn, Dictionary<(Guid, int), decimal> runningQuantity,
        Dictionary<Guid, (decimal Qty, decimal Value)> costRead, int lcScale, int? localScaleOfForeign, CancellationToken ct)
    {
        PurchaseCreditLineInput l = w.Input;
        Guid returnId = l.ReturnId!.Value; int returnLine = l.ReturnLineNo!.Value; decimal q = l.Quantity!.Value;
        decimal returnedQuantity; Guid orderId; int orderLine; Guid? warehouse, location, stockDocument; int? stockLine;
        // a dropship line (13.2ce): the return is the sales return of the confirmation the invoice line matched, its debit item (Dr DROPSHIP_CLEARING) is the item that the credit clears; no stock
        Guid? dropJournal = null; int? dropItemLine = null;
        if (w.Row.DropshipId is { } dropConfirmation)
        {
            Guid? confirmationOfReturn;
            await using (var cmd = tx.Command(
                "select x.base_quantity, x.dropship_confirmation_id, h.journal_document_id from core.sales_return_line x join core.sales_return h on h.tenant_id = x.tenant_id and h.company_id = x.company_id and h.return_id = x.return_id " +
                "where x.tenant_id = @t and x.company_id = @c and x.return_id = @r and x.line_no = @n and h.status = 'posted' and h.reversal_of_return_id is null"))
            {
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("r", returnId); cmd.Parameters.AddWithValue("n", returnLine);
                await using var rd = await cmd.ExecuteReaderAsync(ct);
                if (!await rd.ReadAsync(ct)) return Error("CONFIG.INVALID_REFERENCE", "P2", path + "/return_id", ("return_id", returnId), ("line_no", returnLine), ("reason", "a dropship credit names a sales return of the confirmation"));
                returnedQuantity = rd.GetDecimal(0); confirmationOfReturn = rd.IsDBNull(1) ? null : rd.GetGuid(1); dropJournal = rd.IsDBNull(2) ? null : rd.GetGuid(2);
            }
            if (confirmationOfReturn != dropConfirmation || dropJournal is null) return Error("CONFIG.INVALID_REFERENCE", "P2", path + "/return_id", ("reason", "the return line is not of the confirmation of the invoice line"));
            // the debit item of return line n is the n-th debit line of the return journal (the lines are a debit and a credit per return line)
            await using (var cmd = tx.Command("select line_no from core.journal_line where tenant_id = @t and document_id = @d and amount_tc > 0 order by line_no offset @o limit 1"))
            {
                cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("d", dropJournal.Value); cmd.Parameters.AddWithValue("o", returnLine - 1);
                dropItemLine = await cmd.ExecuteScalarAsync(ct) as int?;
            }
            if (dropItemLine is null) return Error("CONFIG.INVALID_REFERENCE", "P2", path + "/return_id", ("reason", "the debit item of the return is not found"));
            orderId = w.Row.OrderId; orderLine = w.Row.OrderLineNo; warehouse = null; location = null; stockDocument = null; stockLine = null;
        }
        else
        await using (var cmd = tx.Command(
            "select x.base_quantity, x.purchase_order_id, x.purchase_order_line_no, x.warehouse_id, x.location_id, h.stock_document_id, x.stock_document_line_no from core.purchase_return_line x join core.purchase_return h " +
            "on h.tenant_id = x.tenant_id and h.company_id = x.company_id and h.return_id = x.return_id where x.tenant_id = @t and x.company_id = @c and x.return_id = @r and x.line_no = @n and h.status = 'posted' and h.reversal_of_return_id is null"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("r", returnId); cmd.Parameters.AddWithValue("n", returnLine);
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            if (!await rd.ReadAsync(ct)) return Error("CONFIG.INVALID_REFERENCE", "P2", path + "/return_id", ("return_id", returnId), ("line_no", returnLine));
            returnedQuantity = rd.GetDecimal(0); orderId = rd.GetGuid(1); orderLine = rd.GetInt32(2); warehouse = rd.IsDBNull(3) ? null : rd.GetGuid(3); location = rd.IsDBNull(4) ? null : rd.GetGuid(4);
            stockDocument = rd.IsDBNull(5) ? null : rd.GetGuid(5); stockLine = rd.IsDBNull(6) ? null : rd.GetInt32(6);
        }
        if (dropJournal is null && (orderId != w.Row.OrderId || orderLine != w.Row.OrderLineNo || stockDocument is null || stockLine is null || warehouse is null))
            return Error("CONFIG.INVALID_REFERENCE", "P2", path + "/return_id", ("reason", "the return line is of the order line of the invoice line"));
        // what is credited of the return line and of the invoice line, in quantity (an amount credit has none, the rows of a reversed credit note give it back)
        decimal creditedOfReturn, creditedOfInvoice;
        await using (var cmd = tx.Command("select coalesce(sum(base_quantity), 0) from core.purchase_invoice_line where tenant_id = @t and company_id = @c and return_id = @r and return_line_no = @n"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("r", returnId); cmd.Parameters.AddWithValue("n", returnLine);
            creditedOfReturn = -(decimal)(await cmd.ExecuteScalarAsync(ct))!;
        }
        await using (var cmd = tx.Command(
            "select coalesce(sum(l.base_quantity), 0) from core.purchase_invoice_line l join core.purchase_invoice h on h.tenant_id = l.tenant_id and h.company_id = l.company_id and h.purchase_invoice_id = l.purchase_invoice_id " +
            "left join core.purchase_invoice o on o.tenant_id = h.tenant_id and o.company_id = h.company_id and o.purchase_invoice_id = h.reversal_of_purchase_invoice_id " +
            "where l.tenant_id = @t and l.company_id = @c and coalesce(l.credits_purchase_invoice_id, h.credits_invoice_id, o.credits_invoice_id) = @i and l.credits_invoice_line_no = @n"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("i", invoiceId); cmd.Parameters.AddWithValue("n", l.InvoiceLineNo);
            creditedOfInvoice = -(decimal)(await cmd.ExecuteScalarAsync(ct))!;
        }
        decimal runningOfReturn = runningReturn.GetValueOrDefault((returnId, returnLine)), runningOfInvoice = runningQuantity.GetValueOrDefault((invoiceId, l.InvoiceLineNo));
        decimal capReturn = returnedQuantity - creditedOfReturn - runningOfReturn, capInvoice = w.Row.BaseQuantity - creditedOfInvoice - runningOfInvoice;
        if (q > capReturn) return Error("ORDER.CREDIT_EXCEEDS_INVOICED", "P4", path + "/quantity", ("quantity", q), ("cap", Math.Max(0m, capReturn)), ("cap_source", "RETURN_LINE"));
        if (q > capInvoice) return Error("ORDER.CREDIT_EXCEEDS_INVOICED", "P4", path + "/quantity", ("quantity", q), ("cap", Math.Max(0m, capInvoice)), ("cap_source", "INVOICE_LINE"));
        // the debit item of the return and the share that this credit clears
        Guid journal = dropJournal ?? await StockJournalAsync(tx, tenantId, companyId, stockDocument!.Value, ct);
        int? itemLine = dropItemLine ?? await FindGrIrItemAsync(tx, tenantId, companyId, new ReceiptLine(Guid.Empty, 0, 0m, null, stockDocument, stockLine, default), journal, ct);
        Residual? residual = itemLine is null ? null : await ReadResidualAsync(tx, tenantId, companyId, journal, itemLine.Value, w.Line.ItemGroup, w.Line.Warehouse, w.Line.ItemId, false, ct);
        if (residual is null || residual.Account != w.Account) return Error("ORDER.GRIR_ITEM_INVALID", "P4", path + "/return_id", ("reason", "the GR/IR debit of the return is not open"));
        var (lineTc, lineLc, lineGc, lineRc) = await ReadLineAmountsAsync(tx, tenantId, companyId, journal, itemLine!.Value, ct);
        bool completes = creditedOfReturn + runningOfReturn + q == returnedQuantity;
        decimal share;
        if (localScaleOfForeign is { } localScale)
        {
            // a return in a foreign currency: the share in the transaction currency, and what it is worth in local, group and reporting currency (the debit item is at the book value)
            decimal fraction = q / returnedQuantity;
            share = completes ? residual.Tc : Math.Min(residual.Tc, Math.Round(lineTc * fraction, lcScale, MidpointRounding.AwayFromZero));
            w.ReturnShareLc = completes ? residual.Lc : Math.Min(residual.Lc, Math.Round(lineLc * fraction, localScale, MidpointRounding.AwayFromZero));
            w.ReturnShareGc = completes ? residual.Gc : Math.Round(lineGc * fraction, 2, MidpointRounding.AwayFromZero);
            w.ReturnShareRc = lineRc is null ? null : completes ? residual.Rc : Math.Round(lineRc.Value * fraction, 2, MidpointRounding.AwayFromZero);
        }
        else share = completes ? residual.Lc : Math.Min(residual.Lc, Math.Round(lineLc * q / returnedQuantity, lcScale, MidpointRounding.AwayFromZero));
        runningReturn[(returnId, returnLine)] = runningOfReturn + q;
        runningQuantity[(invoiceId, l.InvoiceLineNo)] = runningOfInvoice + q;
        w.Quantity = q; w.ReturnJournal = journal; w.ReturnItemLine = itemLine.Value; w.ReturnShare = share;
        // the difference between the credit and the share is the earlier price difference of those goods given back, split as the invoice line posted it
        decimal e = l.CreditAmountNet - share;
        w.AdjustAmount = e;
        decimal onHand = w.Row.Diff != 0m ? Math.Round(e * w.Row.OnHandPart / w.Row.Diff, lcScale, MidpointRounding.AwayFromZero) : 0m;
        w.OnHand = onHand; w.Consumed = e - onHand;
        if (!costRead.ContainsKey(w.Line.ItemId)) costRead[w.Line.ItemId] = await CostBalanceAsync(tx, tenantId, companyId, w.Line.ItemId, ct);
        w.Warehouse = warehouse; w.Location = location;
        return null;
    }

    /// <summary>The rate a receipt line was valued at: the local value of its movement over its value in the transaction currency. Null when the movement has no value in that currency.</summary>
    private static async Task<decimal?> ReceiptBookRateAsync(TenantTransaction tx, Guid tenantId, Guid companyId, ReceiptLine? direct, InvoiceRow row, string currency, CancellationToken ct)
    {
        await using var cmd = direct is not null
            ? tx.Command("select value_lc, value_tc, currency_tc from core.stock_movement where tenant_id = @t and company_id = @c and stock_document_id = @s and line_no = @n")
            : tx.Command(
                "select m.value_lc, m.value_tc, m.currency_tc from core.purchase_receipt_line x join core.purchase_receipt h on h.tenant_id = x.tenant_id and h.company_id = x.company_id and h.receipt_id = x.receipt_id " +
                "join core.stock_movement m on m.tenant_id = h.tenant_id and m.company_id = h.company_id and m.stock_document_id = h.stock_document_id and m.line_no = x.stock_document_line_no " +
                "where x.tenant_id = @t and x.company_id = @c and x.receipt_id = @r and x.line_no = @n");
        cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId);
        if (direct is not null) { cmd.Parameters.AddWithValue("s", direct.StockDocumentId!.Value); cmd.Parameters.AddWithValue("n", direct.StockDocumentLineNo ?? -1); }
        else { cmd.Parameters.AddWithValue("r", row.ReceiptId!.Value); cmd.Parameters.AddWithValue("n", row.ReceiptLineNo!.Value); }
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct) || r.IsDBNull(1) || r.IsDBNull(2) || r.GetString(2).Trim() != currency || r.GetDecimal(1) == 0m) return null;
        return r.GetDecimal(0) / r.GetDecimal(1);
    }

    /// <summary>The rate a dropship confirmation was valued at: its local value over the transaction amount of the COGS line of its journal. Null when the journal is in another currency.</summary>
    internal static async Task<decimal?> DropshipBookRateAsync(TenantTransaction tx, Guid tenantId, Guid companyId, Guid confirmationId, string currency, CancellationToken ct)
    {
        await using var cmd = tx.Command(
            "select c.value_lc, d.transaction_currency, (select sum(l.amount_tc) from core.journal_line l where l.tenant_id = c.tenant_id and l.document_id = c.journal_document_id and l.amount_tc > 0) " +
            "from core.dropship_confirmation c join core.journal_document d on d.tenant_id = c.tenant_id and d.document_id = c.journal_document_id " +
            "where c.tenant_id = @t and c.company_id = @c and c.dropship_confirmation_id = @i");
        cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("i", confirmationId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct) || r.GetString(1).Trim() != currency || r.IsDBNull(2) || r.GetDecimal(2) == 0m) return null;
        return r.GetDecimal(0) / r.GetDecimal(2);
    }

    /// <summary>Where the stock of a receipt line is: the warehouse and location of its movement.</summary>
    /// <summary>The stock document and line of the movement of an order receipt line, as a receipt line for the cost key (F-IMPL-143).</summary>
    private static async Task<ReceiptLine?> ReceiptMovementAsync(TenantTransaction tx, Guid tenantId, Guid companyId, Guid receiptId, int lineNo, CancellationToken ct)
    {
        await using var cmd = tx.Command("select h.stock_document_id, x.stock_document_line_no from core.purchase_receipt_line x join core.purchase_receipt h on h.tenant_id = x.tenant_id and h.company_id = x.company_id and h.receipt_id = x.receipt_id where x.tenant_id = @t and x.company_id = @c and x.receipt_id = @r and x.line_no = @n");
        cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("r", receiptId); cmd.Parameters.AddWithValue("n", lineNo);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) && !r.IsDBNull(0) && !r.IsDBNull(1) ? new ReceiptLine(receiptId, lineNo, 0m, null, r.GetGuid(0), r.GetInt32(1), default) : null;
    }

    private static async Task<(Guid Warehouse, Guid? Location)?> PlaceOfReceiptLineAsync(TenantTransaction tx, Guid tenantId, Guid companyId, Guid receiptId, int lineNo, CancellationToken ct)
    {
        await using var cmd = tx.Command(
            "select m.warehouse_id, m.location_id from core.purchase_receipt_line x join core.purchase_receipt h on h.tenant_id = x.tenant_id and h.company_id = x.company_id and h.receipt_id = x.receipt_id " +
            "join core.stock_movement m on m.tenant_id = h.tenant_id and m.company_id = h.company_id and m.stock_document_id = h.stock_document_id and m.line_no = x.stock_document_line_no " +
            "where x.tenant_id = @t and x.company_id = @c and x.receipt_id = @r and x.line_no = @n");
        cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("r", receiptId); cmd.Parameters.AddWithValue("n", lineNo);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? (r.GetGuid(0), r.IsDBNull(1) ? null : r.GetGuid(1)) : null;
    }

    private static async Task InsertCreditLineAsync(TenantTransaction t, Guid tenantId, Guid companyId, Guid creditId, Dictionary<string, object?> row, CancellationToken ct)
    {
        await using var cmd = t.Command(
            "insert into core.purchase_invoice_line (tenant_id, company_id, purchase_invoice_id, line_no, line_kind, purchase_order_id, purchase_order_line_no, base_quantity, unit_price, net_amount, tax_amount, " +
            "order_unit_price, match_mode_used, tolerance_used, price_difference_lc, on_hand_part_lc, consumed_part_lc, gr_ir_clearing_id, tax_code_id, tax_code_version_id, tax_date, journal_line_no, credits_invoice_line_no, return_id, return_line_no, credits_purchase_invoice_id, dropship_confirmation_id, dropship_part_lc) " +
            "values (@t, @c, @id, @n, 'MATCHED', @o, @ol, @bq, @up, @net, @tax, @oup, @mm, @tol, @pd, @oh, @co, @gc, @tc, @tv, @td, @jl, @cl, @rid, @rln, @cpi, @dc, @dp)");
        cmd.Parameters.Add(new NpgsqlParameter("dc", NpgsqlDbType.Uuid) { Value = row["dropship_confirmation_id"] ?? DBNull.Value });
        cmd.Parameters.AddWithValue("dp", row["dropship_part_lc"]!);
        cmd.Parameters.Add(new NpgsqlParameter("cpi", NpgsqlDbType.Uuid) { Value = row["credits_purchase_invoice_id"] ?? DBNull.Value });
        cmd.Parameters.AddWithValue("bq", row["base_quantity"]!);
        cmd.Parameters.Add(new NpgsqlParameter("rid", NpgsqlDbType.Uuid) { Value = row["return_id"] ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("rln", NpgsqlDbType.Integer) { Value = row["return_line_no"] ?? DBNull.Value });
        cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("id", creditId); cmd.Parameters.AddWithValue("n", row["line_no"]!);
        cmd.Parameters.Add(new NpgsqlParameter("o", NpgsqlDbType.Uuid) { Value = row["purchase_order_id"] ?? DBNull.Value }); cmd.Parameters.Add(new NpgsqlParameter("ol", NpgsqlDbType.Integer) { Value = row["purchase_order_line_no"] ?? DBNull.Value }); cmd.Parameters.AddWithValue("up", row["unit_price"]!);
        cmd.Parameters.AddWithValue("net", row["net_amount"]!); cmd.Parameters.AddWithValue("tax", row["tax_amount"]!); cmd.Parameters.AddWithValue("pd", row["price_difference_lc"]!);
        cmd.Parameters.AddWithValue("oh", row["on_hand_part_lc"]!); cmd.Parameters.AddWithValue("co", row["consumed_part_lc"]!); cmd.Parameters.AddWithValue("jl", row["journal_line_no"]!);
        cmd.Parameters.AddWithValue("cl", row["credits_invoice_line_no"]!);
        cmd.Parameters.Add(new NpgsqlParameter("oup", NpgsqlDbType.Numeric) { Value = row["order_unit_price"] ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("mm", NpgsqlDbType.Text) { Value = row["match_mode_used"] ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("tol", NpgsqlDbType.Numeric) { Value = row["tolerance_used"] ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("gc", NpgsqlDbType.Uuid) { Value = row["gr_ir_clearing_id"] ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("tc", NpgsqlDbType.Uuid) { Value = row["tax_code_id"] ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("tv", NpgsqlDbType.Uuid) { Value = row["tax_code_version_id"] ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("td", NpgsqlDbType.Date) { Value = row["tax_date"] ?? DBNull.Value });
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<PurchaseCreditNoteResult> LoadCreditAsync(TenantTransaction tx, Guid tenantId, Guid companyId, Guid id, CancellationToken ct)
    {
        Guid journal; decimal gross; Guid? stock; string kind;
        await using (var cmd = tx.Command("select journal_document_id, gross_amount, stock_document_id, credit_kind from core.purchase_invoice where tenant_id = @t and company_id = @c and purchase_invoice_id = @i"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("i", id);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            journal = r.GetGuid(0); gross = -r.GetDecimal(1); stock = r.IsDBNull(2) ? null : r.GetGuid(2); kind = r.GetString(3).Trim();
        }
        string number; byte[] hash;
        await using (var cmd = tx.Command("select document_number, row_hash from core.journal_document where tenant_id = @t and company_id = @c and document_id = @d"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("d", journal);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            number = r.GetString(0); hash = (byte[])r[1];
        }
        var lines = new List<PurchaseCreditLineResult>();
        await using (var cmd = tx.Command("select line_no, credits_invoice_line_no, net_amount, tax_amount, journal_line_no, on_hand_part_lc, consumed_part_lc from core.purchase_invoice_line where tenant_id = @t and company_id = @c and purchase_invoice_id = @i order by line_no"))
        {
            cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("c", companyId); cmd.Parameters.AddWithValue("i", id);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) lines.Add(new PurchaseCreditLineResult(r.GetInt32(0), "", r.GetInt32(1), -r.GetDecimal(2), -r.GetDecimal(3), r.GetInt32(4), -r.GetDecimal(5), -r.GetDecimal(6)));
        }
        return new PurchaseCreditNoteResult(id, journal, number, kind, lines.Sum(l => l.NetAmount), lines.Sum(l => l.TaxAmount), gross, Canonical.FormatHex32(hash), lines, stock);
    }
}
