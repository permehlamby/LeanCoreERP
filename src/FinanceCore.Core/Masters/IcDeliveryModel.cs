namespace FinanceCore.Core.Masters;

// ---- ic-deliveries:post and :reverse (11, 6.7, ADR-016, permission ic.deliver): the sales delivery of the seller and the purchase receipt of the buyer, one atomic pair
/// <summary>
/// A line of the pair by its line number (the two orders have the same lines in the same order), the quantity and unit, the places of the stock on each side and the lot or serial, which both sides
/// carry (the buyer receives what the seller delivers).
/// </summary>
public sealed record IcDeliveryLineInput(
    string LineRef, int OrderLineNo, decimal Quantity, string UnitCode, Guid? SellerWarehouseId = null, Guid? SellerLocationId = null, Guid? BuyerWarehouseId = null, Guid? BuyerLocationId = null,
    StockTracking? Tracking = null);

public sealed record PostIcDeliveryRequest(
    Guid IcTransactionId, DateOnly DeliveryDate, IReadOnlyList<IcDeliveryLineInput> Lines, Guid? SellerWarehouseId = null, Guid? BuyerWarehouseId = null, string? SourceDocumentRef = null);

public sealed record IcDeliveryResult(Guid IcDeliveryId, Guid IcTransactionId, FulfilmentResult Delivery, FulfilmentResult Receipt);

public sealed record ReverseIcDeliveryRequest(Guid IcDeliveryId, string ReasonCode, DateOnly? PostingDate = null);

public sealed record ReversedIcDelivery(Guid IcDeliveryId, Guid ReversalOfIcDeliveryId, Guid IcTransactionId, FulfilmentResult Delivery, FulfilmentResult Receipt);

public static class IcDeliveryRules
{
    public const string Permission = "ic.deliver";

    public static string SideKey(string baseKey, int position) => $"{baseKey}#{position}";

    public static byte[] Fingerprint(PostIcDeliveryRequest r) =>
        MasterRules.Fingerprint("ic-deliveries:post", string.Join("|", r.IcTransactionId.ToString("D"), r.DeliveryDate.ToString("yyyy-MM-dd"), r.SellerWarehouseId, r.BuyerWarehouseId, r.SourceDocumentRef,
            string.Join("#", r.Lines.Select(l => string.Join("/", l.LineRef, l.OrderLineNo, l.Quantity.ToString(System.Globalization.CultureInfo.InvariantCulture), l.UnitCode, l.SellerWarehouseId, l.SellerLocationId,
                l.BuyerWarehouseId, l.BuyerLocationId, l.Tracking?.TrackingNo, l.Tracking?.ExpiryDate, l.Tracking?.ProductionDate, l.Tracking?.SupplierRef)))));

    public static byte[] Fingerprint(ReverseIcDeliveryRequest r) =>
        MasterRules.Fingerprint("ic-deliveries:reverse", string.Join("|", r.IcDeliveryId.ToString("D"), r.ReasonCode, r.PostingDate?.ToString("yyyy-MM-dd")));
}
