using System.Text.Json;
using System.Text.Json.Serialization;

namespace FinanceCore.Core.Masters;

/// <summary>einvoice-datasets:get (12, 10, F-IMPL-142): the EN 16931 data fields of one invoice or credit note of order management. PurposeCode goes to the read log of the personal fields.</summary>
public sealed record GetEinvoiceDatasetRequest(
    [property: JsonPropertyName("sales_invoice_id")] Guid SalesInvoiceId,
    [property: JsonPropertyName("purpose_code")] string? PurposeCode = null);

/// <summary>The data set: the business terms (BT and BG numbers) as keys of one JSON object, and the completeness check (NOT_CHECKED until a rule set is selected).</summary>
public sealed record EinvoiceDataset(
    [property: JsonPropertyName("sales_invoice_id")] Guid SalesInvoiceId,
    [property: JsonPropertyName("terms")] JsonElement Terms,
    [property: JsonPropertyName("completeness")] JsonElement Completeness);
