namespace FinanceCore.Core.Masters;

// ---- ic-invoices:create (11, 6.7, ADR-016, permission ic.invoice): the AR invoice of the seller and the AP invoice of the buyer, one atomic pair
/// <summary>A line of the pair by its line number (the two orders have the same lines in the same order) and the quantity to invoice. The seller's tax is determined by the tax planner; the buyer's tax code and amount
/// of the line (the input tax of the AP invoice) are stated by the caller (F-IMPL-151). The tax of the two invoices must be equal in total.</summary>
public sealed record IcInvoiceLineInput(string LineRef, int OrderLineNo, decimal Quantity, Guid? BuyerTaxCodeId = null, decimal? BuyerTaxAmount = null);

public sealed record CreateIcInvoiceRequest(
    Guid IcTransactionId, DateOnly InvoiceDate, IReadOnlyList<IcInvoiceLineInput> Lines, DateOnly? PostingDate = null, DateOnly? DueDate = null, string? SupplierInvoiceNumber = null,
    string? SourceDocumentRef = null);

public sealed record IcInvoiceResult(Guid IcTransactionId, SalesInvoiceResult SalesInvoice, PurchaseInvoiceResult PurchaseInvoice);

public static class IcInvoiceRules
{
    public const string Permission = "ic.invoice";

    public static string SideKey(string baseKey, int position) => $"{baseKey}#{position}";

    public static byte[] Fingerprint(CreateIcInvoiceRequest r) =>
        MasterRules.Fingerprint("ic-invoices:create", string.Join("|", r.IcTransactionId.ToString("D"), r.InvoiceDate.ToString("yyyy-MM-dd"), r.PostingDate?.ToString("yyyy-MM-dd"), r.DueDate?.ToString("yyyy-MM-dd"),
            r.SupplierInvoiceNumber, r.SourceDocumentRef, string.Join("#", r.Lines.Select(l => $"{l.LineRef}/{l.OrderLineNo}/{l.Quantity.ToString(System.Globalization.CultureInfo.InvariantCulture)}{(l.BuyerTaxCodeId is null && l.BuyerTaxAmount is null ? "" : $"/{l.BuyerTaxCodeId:D}/{l.BuyerTaxAmount?.ToString(System.Globalization.CultureInfo.InvariantCulture)}")}"))));
}

// ---- ic-invoices:reverse (11, 6.7, ADR-016, permission ic.invoice): both invoices of one pair are reversed in one transaction
/// <summary>The pair is named by the id of the order pair and the sales invoice of the seller (an order pair has any number of invoice pairs); the buyer invoice is the one posted with it.</summary>
public sealed record ReverseIcInvoiceRequest(Guid IcTransactionId, Guid SalesInvoiceId, string ReasonCode, DateOnly? PostingDate = null);

public sealed record ReversedIcInvoice(Guid IcTransactionId, ReversedSalesInvoice SalesInvoice, ReversedPurchaseInvoice PurchaseInvoice);

public static class IcInvoiceReverseRules
{
    public static byte[] Fingerprint(ReverseIcInvoiceRequest r) =>
        MasterRules.Fingerprint("ic-invoices:reverse", string.Join("|", r.IcTransactionId.ToString("D"), r.SalesInvoiceId.ToString("D"), r.ReasonCode, r.PostingDate?.ToString("yyyy-MM-dd")));
}
