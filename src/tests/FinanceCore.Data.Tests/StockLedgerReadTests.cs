using FinanceCore.Core.Commands;
using FinanceCore.Core.Masters;
using static FinanceCore.Data.Tests.StockTests;

namespace FinanceCore.Data.Tests;

/// <summary>stock-ledgers:query, stock-valuations:query and lot-traces:query (10, 8, F-IMPL-135).</summary>
[Collection("db")]
public class StockLedgerReadTests
{
    private static string Describe<T>(CommandResult<T> r) => RevaluationTests.Describe(r);
    private static string[] Codes<T>(CommandResult<T> r) => RevaluationTests.Codes(r);
    private static CommandContext Read(TestTenant t, string key) => t.Context(key, "read.inventory");

    [Fact]
    public async Task TheLedgerShowsCumulativeSumsInPostingOrderAndOpeningBalances()
    {
        var s = await SetupAsync();
        var t = s.T;
        await PostAsync(s, "r1", Doc(s, "RECEIPT", "2026-03-10", null, Line(s, 10, 12.5m)));
        await PostAsync(s, "r2", Doc(s, "RECEIPT", "2026-04-10", null, Line(s, 10, 14m)));
        await PostAsync(s, "r3", Doc(s, "RECEIPT", "2026-03-20", null, Line(s, 4, 20m)));   // backdated: processed last
        var issue = await PostAsync(s, "i1", Doc(s, "ISSUE", "2026-04-12", null, Line(s, 5)));

        var all = await s.Reads.LedgerAsync(t.TenantId, Read(t, "q1"), new(t.CompanyId, s.Item));
        Assert.True(all.Status == CommandStatus.Ok, Describe(all));
        var rows = all.Value!.Rows;
        Assert.Equal(["2026-03-10", "2026-03-20", "2026-04-10", "2026-04-12"], rows.Select(r => r.PostingDate.ToString("yyyy-MM-dd")).ToArray());
        Assert.Equal([10m, 14m, 24m, 19m], rows.Select(r => r.CumulativeQuantity).ToArray());
        Assert.Equal([125m, 205m], rows.Take(2).Select(r => r.CumulativeValueLc).ToArray());
        Assert.Equal(issue.Movements[0].CostValueAfterLc, rows[3].CumulativeValueLc);   // the sums and the running columns agree at the end
        Assert.Equal(24m, rows[1].StockQtyAfter);   // the stored running column follows processing order, the cumulative sum the posting date (6.3)
        Assert.Equal((0m, 0m), (all.Value.OpeningQuantity, all.Value.OpeningValueLc));

        var april = (await s.Reads.LedgerAsync(t.TenantId, Read(t, "q2"), new(t.CompanyId, s.Item, DateFrom: new DateOnly(2026, 4, 1)))).Value!;
        Assert.Equal((14m, 205m, 2), (april.OpeningQuantity, april.OpeningValueLc, april.Rows.Count));
        Assert.Equal(19m, april.Rows[^1].CumulativeQuantity);
        var window = (await s.Reads.LedgerAsync(t.TenantId, Read(t, "q3"), new(t.CompanyId, s.Item, new DateOnly(2026, 3, 15), new DateOnly(2026, 4, 11)))).Value!;
        Assert.Equal((10m, 2), (window.OpeningQuantity, window.Rows.Count));

        var page = (await s.Reads.LedgerAsync(t.TenantId, Read(t, "q4"), new(t.CompanyId, s.Item, Limit: 3))).Value!;
        Assert.Equal((3, true), (page.Rows.Count, page.Page.NextCursor is not null));
        var rest = (await s.Reads.LedgerAsync(t.TenantId, Read(t, "q5"), new(t.CompanyId, s.Item, Limit: 3, Cursor: page.Page.NextCursor))).Value!;
        Assert.Equal((1, null), (rest.Rows.Count, rest.Page.NextCursor));
        Assert.Equal(19m, rest.Rows[0].CumulativeQuantity);

        Assert.Empty((await s.Reads.LedgerAsync(t.TenantId, Read(t, "q6"), new(t.CompanyId, s.Item, WarehouseId: Guid.NewGuid()))).Value!.Rows);
        Assert.Equal(["READ.NOT_FOUND"], Codes(await s.Reads.LedgerAsync(t.TenantId, Read(t, "q7"), new(t.CompanyId, Guid.NewGuid()))));
        Assert.Equal(["READ.INVALID_FILTER"], Codes(await s.Reads.LedgerAsync(t.TenantId, Read(t, "q8"), new(t.CompanyId, s.Item, new DateOnly(2026, 5, 1), new DateOnly(2026, 4, 1)))));
        Assert.Equal(["READ.CURSOR_INVALID"], Codes(await s.Reads.LedgerAsync(t.TenantId, Read(t, "q9"), new(t.CompanyId, s.Item, Cursor: "garbage"))));
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await s.Reads.LedgerAsync(t.TenantId, Stock(t, "q10"), new(t.CompanyId, s.Item))));
    }

    [Fact]
    public async Task TheValuationGroupsTheStockAndReconcilesItToTheInventoryAccounts()
    {
        var s = await SetupAsync();
        var t = s.T;
        await PostAsync(s, "r1", Doc(s, "RECEIPT", "2026-03-10", null, Line(s, 10, 12.5m)));
        await PostAsync(s, "i1", Doc(s, "ISSUE", "2026-04-12", null, Line(s, 4)));

        var march = (await s.Reads.ValuationAsync(t.TenantId, Read(t, "v1"), new(t.CompanyId, new DateOnly(2026, 3, 31)))).Value!;
        var row = Assert.Single(march.Rows);
        Assert.Equal(("ITEM", s.Item, 10m, 125m), (row.GroupBy, row.GroupId, row.BaseQuantity, row.ValueLc));
        Assert.Equal((125m, 125m, 0m), (march.Reconciliation.StockValueLc, march.Reconciliation.GlBalanceLc, march.Reconciliation.Difference));
        Assert.Equal("STK-INV", Assert.Single(march.Reconciliation.Accounts).AccountNo);

        var april = (await s.Reads.ValuationAsync(t.TenantId, Read(t, "v2"), new(t.CompanyId, new DateOnly(2026, 4, 30), "ITEM_GROUP"))).Value!;
        Assert.Equal((s.Group, 6m, 75m, 75m), (april.Rows.Single().GroupId, april.Rows.Single().BaseQuantity, april.Rows.Single().ValueLc, april.TotalValueLc));
        Assert.Equal(0m, april.Reconciliation.Difference);
        Assert.Equal(s.Warehouse, (await s.Reads.ValuationAsync(t.TenantId, Read(t, "v3"), new(t.CompanyId, new DateOnly(2026, 4, 30), "WAREHOUSE"))).Value!.Rows.Single().GroupId);
        Assert.Empty((await s.Reads.ValuationAsync(t.TenantId, Read(t, "v4"), new(t.CompanyId, new DateOnly(2026, 4, 30), ItemId: Guid.NewGuid()))).Value!.Rows);

        // the filters never narrow the reconciliation
        var filtered = (await s.Reads.ValuationAsync(t.TenantId, Read(t, "v5"), new(t.CompanyId, new DateOnly(2026, 4, 30), ItemId: Guid.NewGuid()))).Value!;
        Assert.Equal(75m, filtered.Reconciliation.StockValueLc);

        Assert.Equal(["READ.INVALID_FILTER"], Codes(await s.Reads.ValuationAsync(t.TenantId, Read(t, "v6"), new(t.CompanyId, GroupBy: "COLOUR"))));
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await s.Reads.ValuationAsync(t.TenantId, Stock(t, "v7"), new(t.CompanyId))));
    }

    [Fact]
    public async Task ALotIsTracedFromItsReceiptToTheIssuesItFed()
    {
        var s = await SetupAsync();
        var t = s.T;
        Guid lotItem = await MasterAsync(t, "items", "lot", D(("item_no", "LOT-9"), ("name", "Lot item"), ("item_type", "GOODS"), ("base_unit", "C62"), ("quantity_scale", 0), ("item_group_id", s.Group), ("tracking_mode", "LOT")));
        await MasterAsync(t, "item-companies", "iclot", D(("company_id", t.CompanyId), ("item_id", lotItem), ("valuation_method", "MOVING_AVERAGE")));
        StockLineInput L(decimal qty, decimal? price = null, string lot = "A1") => new("L1", lotItem, s.Warehouse, qty, "C62", UnitPrice: price, Tracking: new StockTracking(lot, SupplierRef: "SUP-A"));

        await PostAsync(s, "r1", Doc(s, "RECEIPT", "2026-03-01", null, L(10, 5m)) with { SourceDocumentRef = "PO-1" });
        await PostAsync(s, "r2", Doc(s, "RECEIPT", "2026-03-02", null, L(5, 6m, "B1")));
        await PostAsync(s, "i1", Doc(s, "ISSUE", "2026-03-10", null, L(4)) with { SourceDocumentRef = "DEL-1" });

        var trace = await s.Reads.LotTraceAsync(t.TenantId, Read(t, "t1"), new(t.CompanyId, lotItem, TrackingNo: "A1"));
        Assert.True(trace.Status == CommandStatus.Ok, Describe(trace));
        Assert.Equal(("A1", "LOT", "ACTIVE", "SUP-A", 6m), (trace.Value!.TrackingNo, trace.Value.Kind, trace.Value.Status, trace.Value.SupplierRef, trace.Value.OnHandQuantity));
        Assert.Equal(["IN", "OUT"], trace.Value.Movements.Select(m => m.Direction).ToArray());
        Assert.Equal(new string?[] { "PO-1", "DEL-1" }, trace.Value.Movements.Select(m => m.SourceDocumentRef).ToArray());
        Assert.Equal((10m, -4m), (trace.Value.Movements[0].BaseQuantity, trace.Value.Movements[1].BaseQuantity));

        var forward = await s.Reads.LotTraceAsync(t.TenantId, Read(t, "t2"), new(t.CompanyId, lotItem, trace.Value.TrackingId, Direction: "OUT"));
        Assert.Equal("DEL-1", Assert.Single(forward.Value!.Movements).SourceDocumentRef);

        Assert.Equal(["READ.NOT_FOUND"], Codes(await s.Reads.LotTraceAsync(t.TenantId, Read(t, "t3"), new(t.CompanyId, lotItem, TrackingNo: "ZZ"))));
        Assert.Equal(["SCHEMA.INVALID_VALUE"], Codes(await s.Reads.LotTraceAsync(t.TenantId, Read(t, "t4"), new(t.CompanyId, lotItem))));
        Assert.Equal(["READ.INVALID_FILTER"], Codes(await s.Reads.LotTraceAsync(t.TenantId, Read(t, "t5"), new(t.CompanyId, lotItem, TrackingNo: "A1", Direction: "SIDEWAYS"))));
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await s.Reads.LotTraceAsync(t.TenantId, Stock(t, "t6"), new(t.CompanyId, lotItem, TrackingNo: "A1"))));
    }
}
