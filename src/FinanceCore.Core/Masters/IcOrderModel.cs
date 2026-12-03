using System.Globalization;

namespace FinanceCore.Core.Masters;

// ---- ic-orders:create (11, 6.7, ADR-016, permission ic.order): a sales order in the seller and a purchase order in the buyer, one set of lines
/// <summary>
/// The seller is SalesCompanyId, the buyer PurchaseCompanyId. CustomerPartnerId is the buyer as a customer of the seller (its ic_company_id is the buyer), SupplierPartnerId the seller as a supplier of the buyer
/// (its ic_company_id is the seller). A line is a line of a sales order (11, 6.1) with the optional field buyer_warehouse_id, the warehouse of the buyer's purchase line (warehouse_id is the seller's).
/// </summary>
public sealed record CreateIcOrderRequest(
    Guid SalesCompanyId, Guid PurchaseCompanyId, DateOnly OrderDate, string OrderCurrency, Guid CustomerPartnerId, Guid SupplierPartnerId,
    IReadOnlyList<IReadOnlyDictionary<string, object?>> Lines, DateOnly? DeliveryDate = null, string? HeaderText = null, string? SourceDocumentRef = null, string? ShipFromCountry = null);

public sealed record IcOrderResult(Guid IcTransactionId, OrderResult SalesOrder, OrderResult PurchaseOrder);

public static class IcOrderRules
{
    public const string Permission = "ic.order";
    public const string BuyerWarehouseField = "buyer_warehouse_id";

    /// <summary>The fields of a sales line that a purchase line does not have (6.1).</summary>
    private static readonly string[] SalesOnly = ["fulfilment_type", "invoice_policy", "warehouse_id", BuyerWarehouseField];

    /// <summary>The sales line without the buyer's warehouse.</summary>
    public static IReadOnlyDictionary<string, object?> SalesLine(IReadOnlyDictionary<string, object?> line) =>
        line.Where(f => f.Key != BuyerWarehouseField).ToDictionary(f => f.Key, f => f.Value);

    /// <summary>The purchase line: the common fields of the line and the buyer's warehouse as its warehouse.</summary>
    public static IReadOnlyDictionary<string, object?> PurchaseLine(IReadOnlyDictionary<string, object?> line)
    {
        var purchase = line.Where(f => !SalesOnly.Contains(f.Key)).ToDictionary(f => f.Key, f => f.Value);
        if (line.TryGetValue(BuyerWarehouseField, out object? warehouse) && warehouse is not null) purchase["warehouse_id"] = warehouse;
        return purchase;
    }

    /// <summary>The header field of the pair that is a date of both orders: requested_delivery_date of the sales order and expected_receipt_date of the purchase order.</summary>
    public const string DeliveryDateField = "delivery_date";

    /// <summary>The header fields of one side of a change: header_text is common, delivery_date is the requested delivery date (sales) or the expected receipt date (purchase). Null when none is left.</summary>
    public static IReadOnlyDictionary<string, object?>? SideHeader(IReadOnlyDictionary<string, object?>? fields, bool sales)
    {
        if (fields is null) return null;
        var side = new Dictionary<string, object?>();
        foreach (var (name, value) in fields)
            side[name == DeliveryDateField ? (sales ? "requested_delivery_date" : "expected_receipt_date") : name] = value;
        return side;
    }

    public static string SideKey(string baseKey, int position) => $"{baseKey}#{position}";

    public static byte[] Fingerprint(CreateIcOrderRequest r) =>
        MasterRules.Fingerprint("ic-orders:create", string.Join("|", r.SalesCompanyId.ToString("D"), r.PurchaseCompanyId.ToString("D"), r.OrderDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), r.OrderCurrency,
            r.CustomerPartnerId.ToString("D"), r.SupplierPartnerId.ToString("D"), r.DeliveryDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), r.HeaderText, r.SourceDocumentRef, r.ShipFromCountry,
            string.Join("#", r.Lines.Select(MasterRules.Text))));
}

// ---- ic-orders:change (11, 6.7, ADR-016, permission ic.order): one change of both orders of the pair
/// <summary>
/// The change of an order pair: the version of each order, an optional header_text (both orders) and line changes by line number. A line change names the fields of 6.1 that both lines have (quantity,
/// unit_price, discount_pct, description, line_text, origin_country, destination_country, tolerances), applied to both; warehouse_id is the seller's warehouse and buyer_warehouse_id the buyer's.
/// </summary>
public sealed record ChangeIcOrderRequest(
    Guid IcTransactionId, long SalesExpectedVersion, long PurchaseExpectedVersion, IReadOnlyDictionary<string, object?>? Fields = null, IReadOnlyList<LineChange>? Lines = null);

public static class IcOrderChangeRules
{
    public static byte[] Fingerprint(ChangeIcOrderRequest r) =>
        MasterRules.Fingerprint("ic-orders:change", string.Join("|", r.IcTransactionId.ToString("D"), r.SalesExpectedVersion, r.PurchaseExpectedVersion, r.Fields is null ? "" : MasterRules.Text(r.Fields),
            string.Join("#", (r.Lines ?? []).Select(l => l.LineNo + "/" + MasterRules.Text(l.Fields)))));
}

// ---- ic-orders:add-line and ic-orders:change-line-dates (11, 6.7, ADR-016, permission ic.order): a line added to, or the dates of lines changed in, both orders of the pair
/// <summary>A new line of the pair in the shape of a line of ic-orders:create (buyer_warehouse_id is the buyer's warehouse); it gets the same line number on both sides.</summary>
public sealed record AddIcOrderLineRequest(Guid IcTransactionId, long SalesExpectedVersion, long PurchaseExpectedVersion, IReadOnlyDictionary<string, object?> Line);

/// <summary>The dates (requested_date, confirmed_date; the latter needs the promise permission) of lines by line number, applied to both orders.</summary>
public sealed record ChangeIcOrderLineDatesRequest(Guid IcTransactionId, long SalesExpectedVersion, long PurchaseExpectedVersion, IReadOnlyList<LineChange> Lines);

public static class IcOrderLineRules
{
    public static byte[] Fingerprint(AddIcOrderLineRequest r) =>
        MasterRules.Fingerprint("ic-orders:add-line", string.Join("|", r.IcTransactionId.ToString("D"), r.SalesExpectedVersion, r.PurchaseExpectedVersion, MasterRules.Text(r.Line)));

    public static byte[] Fingerprint(ChangeIcOrderLineDatesRequest r) =>
        MasterRules.Fingerprint("ic-orders:change-line-dates", string.Join("|", r.IcTransactionId.ToString("D"), r.SalesExpectedVersion, r.PurchaseExpectedVersion,
            string.Join("#", r.Lines.Select(l => l.LineNo + "/" + MasterRules.Text(l.Fields)))));
}

// ---- ic-orders:cancel and ic-orders:close-line (11, 6.7, 4.4, permission ic.order): one line or the whole pair ended on both sides
/// <summary>Cancels one line (LineNo set) or both orders (LineNo null): only the undelivered and uninvoiced part, on both sides.</summary>
public sealed record CancelIcOrderRequest(Guid IcTransactionId, long SalesExpectedVersion, long PurchaseExpectedVersion, string ReasonCode, int? LineNo = null);

/// <summary>Short-closes one line on both sides: what is delivered and invoiced stays, nothing more is expected.</summary>
public sealed record CloseIcOrderLineRequest(Guid IcTransactionId, long SalesExpectedVersion, long PurchaseExpectedVersion, int LineNo, string ReasonCode);

public static class IcOrderEndRules
{
    public static byte[] Fingerprint(CancelIcOrderRequest r) =>
        MasterRules.Fingerprint("ic-orders:cancel", string.Join("|", r.IcTransactionId.ToString("D"), r.SalesExpectedVersion, r.PurchaseExpectedVersion, r.ReasonCode, r.LineNo));

    public static byte[] Fingerprint(CloseIcOrderLineRequest r) =>
        MasterRules.Fingerprint("ic-orders:close-line", string.Join("|", r.IcTransactionId.ToString("D"), r.SalesExpectedVersion, r.PurchaseExpectedVersion, r.LineNo, r.ReasonCode));
}
