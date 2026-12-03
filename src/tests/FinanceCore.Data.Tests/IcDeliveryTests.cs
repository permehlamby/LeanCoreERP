using FinanceCore.Core.Commands;
using FinanceCore.Core.Masters;

namespace FinanceCore.Data.Tests;

/// <summary>ic-deliveries:post and :reverse (11, 6.7, ADR-016): the delivery of the seller and the receipt of the buyer as one atomic pair over an ic-orders:create, stock lines.</summary>
[Collection("db")]
public class IcDeliveryTests
{
    private static string Describe<T>(CommandResult<T> r) => IcInvoiceTests.Describe(r) + " " + string.Join(";", r.Errors.Select(e => e.Code));
    private static Dictionary<string, object?> D(params (string, object?)[] f) => IcInvoiceTests.D(f);

    private sealed record G(IcInvoiceTests.Setup S, Guid Item, Guid SellerWarehouse, Guid BuyerWarehouse, Guid SellerInventory, Guid BuyerInventory, Guid SellerCogs, Guid BuyerGrIr, Guid IcPair);

    private static async Task<Guid> AccountAsync(TestTenant t, Guid company, string no, string type, string mode)
    {
        Guid id = Guid.NewGuid();
        await t.ExecuteAsync("insert into core.gl_account (tenant_id, company_id, account_id, account_no, name, account_type, tax_code_rule, open_item_mode) values (@t, @co, @a, @no, @no, @ty, 'FORBIDDEN', @m)",
            ("co", company), ("a", id), ("no", no), ("ty", type), ("m", mode));
        return id;
    }

    /// <summary>The IC set-up of the invoice tests plus the stock set-up of both companies (accounts, determinations, series, warehouses), a goods item in both, 10 pieces in the stock of the seller at 40 and a goods IC order pair of 8 pieces at 100.</summary>
    private static async Task<G> SetupAsync()
    {
        var s = await IcInvoiceTests.SetupAsync();
        var t = s.T;
        Guid sInv = await AccountAsync(t, s.Seller, "STK-INV", "ASSET", "NONE"), sCogs = await AccountAsync(t, s.Seller, "STK-COGS", "EXPENSE", "NONE"), sGrIr = await AccountAsync(t, s.Seller, "STK-GRIR", "LIABILITY", "GL_OPEN_ITEM");
        Guid bInv = await AccountAsync(t, s.Buyer, "STK-INV", "ASSET", "NONE"), bCogs = await AccountAsync(t, s.Buyer, "STK-COGS", "EXPENSE", "NONE"), bGrIr = await AccountAsync(t, s.Buyer, "STK-GRIR", "LIABILITY", "GL_OPEN_ITEM");
        foreach (Guid company in new[] { s.Seller, s.Buyer })
            await t.ExecuteAsync("""
                insert into core.number_series (tenant_id, company_id, series_id, series_code, prefix, include_fiscal_year, separator, number_length, is_legal) values
                  (@t, @co, gen_random_uuid(), 'STK', 'SD', true, '-', 5, false), (@t, @co, gen_random_uuid(), 'STJ', 'SJ', true, '-', 5, false), (@t, @co, gen_random_uuid(), 'FUL', 'FU', true, '-', 5, false);
                insert into core.number_series_assignment (tenant_id, company_id, document_type, series_id, effective_from, created_by)
                  select @t, @co, m.ty, (select series_id from core.number_series where tenant_id = @t and company_id = @co and series_code = m.sc), date '2026-01-01', 'test' from (values
                    ('STOCK_DOC_RECEIPT', 'STK'), ('STOCK_DOC_ISSUE', 'STK'), ('STOCK_DOC_ADJUSTMENT', 'STK'), ('STOCK_DOC_REVERSAL', 'STK'), ('STOCK_REVERSAL', 'STJ'), ('STOCK_DOC_RETURN', 'STK'), ('STOCK_RETURN', 'STJ'),
                    ('SALES_RETURN', 'FUL'), ('PURCHASE_RETURN', 'FUL'), ('STOCK_RECEIPT', 'STJ'), ('STOCK_ISSUE', 'STJ'), ('STOCK_ADJUSTMENT', 'STJ'), ('SALES_DELIVERY', 'FUL'), ('PURCHASE_RECEIPT', 'FUL')) m(ty, sc);
                insert into core.number_range_counter (tenant_id, company_id, series_id, fiscal_year, last_number)
                  select @t, @co, series_id, 2026, 0 from core.number_series where tenant_id = @t and company_id = @co and series_code in ('STK', 'STJ', 'FUL');
                """, ("co", company));
        // the buyer has no reversal series of its own: its journal series serves
        await t.ExecuteAsync("insert into core.number_series_assignment (tenant_id, company_id, document_type, series_id, effective_from, created_by) select @t, @b, 'REVERSAL', series_id, date '2026-01-01', 'test' from core.number_series where tenant_id = @t and company_id = @b and series_code = 'GL-JRN'", ("b", s.Buyer));
        var det = new AccountDeterminationCommands(t.App);
        foreach (var (company, role, account) in new[] { (s.Seller, "INVENTORY", sInv), (s.Seller, "COGS", sCogs), (s.Seller, "GR_IR", sGrIr), (s.Buyer, "INVENTORY", bInv), (s.Buyer, "COGS", bCogs), (s.Buyer, "GR_IR", bGrIr) })
            Assert.Equal(CommandStatus.Ok, (await det.CreateAsync(t.TenantId, t.Context("sdet-" + company + role, "write.config"), new(company, D(("role_code", role), ("valid_from", "2026-01-01"), ("priority", 1), ("account_id", account))))).Status);

        Guid group = await IcInvoiceTests.MasterAsync(t, "item-groups", "ggrp", D(("code", "FG"), ("name", "Goods")));
        Guid item = await IcInvoiceTests.MasterAsync(t, "items", "gitem", D(("item_no", "A-100"), ("name", "Widget"), ("item_type", "GOODS"), ("base_unit", "C62"), ("quantity_scale", 0), ("item_group_id", group)));
        foreach (Guid c in new[] { s.Seller, s.Buyer }) await IcInvoiceTests.MasterAsync(t, "item-companies", "gic-" + c, D(("company_id", c), ("item_id", item), ("valuation_method", "MOVING_AVERAGE")));
        Guid sWh = await IcInvoiceTests.MasterAsync(t, "warehouses", "gwh1", D(("company_id", s.Seller), ("code", "MAIN"), ("name", "Main"), ("country_code", "DK")));
        Guid bWh = await IcInvoiceTests.MasterAsync(t, "warehouses", "gwh2", D(("company_id", s.Buyer), ("code", "MAIN"), ("name", "Main"), ("country_code", "DK")));

        var opening = await new StockCommands(t.App).PostAsync(t.TenantId, t.Context("open", "stock.post"), new(s.Seller, "RECEIPT", new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 1), [new("L1", item, sWh, 10m, "C62", UnitPrice: 40m)], null));
        Assert.True(opening.Status == CommandStatus.Ok, Describe(opening));

        var order = await new IcOrderCommands(t.App).CreateAsync(t.TenantId, t.Context("icg", IcOrderRules.Permission), new CreateIcOrderRequest(
            s.Seller, s.Buyer, new DateOnly(2026, 3, 10), "DKK", s.Customer, s.Supplier,
            [D(("line_ref", "L1"), ("item_id", item), ("quantity", 8m), ("unit_code", "C62"), ("unit_price", 100m), ("fulfilment_type", "STOCK"), ("invoice_policy", "DELIVERED"), ("warehouse_id", sWh), ("buyer_warehouse_id", bWh),
                ("destination_country", "DK"), ("origin_country", "DK"))], ShipFromCountry: "DK"));
        Assert.True(order.Status == CommandStatus.Ok, Describe(order));
        return new G(s, item, sWh, bWh, sInv, bInv, sCogs, bGrIr, order.Value!.IcTransactionId);
    }

    private static CommandContext Ctx(G g, string key, params string[] more) => g.S.T.Context(key, more.Length == 0 ? [IcDeliveryRules.Permission] : more);

    private static PostIcDeliveryRequest Request(G g, decimal qty = 5m) =>
        new(g.IcPair, new DateOnly(2026, 3, 20), [new IcDeliveryLineInput("D1", 1, qty, "C62")], SourceDocumentRef: "IC-DN-1");

    private static Task<decimal> SumAsync(G g, Guid company, Guid document, Guid account) =>
        g.S.T.ScalarAsync<decimal>("select coalesce(sum(amount_lc), 0) from core.journal_line where tenant_id = @t and company_id = @co and document_id = @d and account_id = @a", ("co", company), ("d", document), ("a", account));

    private static async Task VerifyAsync(G g, Guid company, params string[] chains)
    {
        foreach (string chain in chains)
        {
            var v = await new ChainVerification(g.S.T.App).VerifyAsync(g.S.T.TenantId, g.S.T.Context("v" + chain + company.ToString("N")[..6], ChainVerification.Permission), new(company, chain));
            Assert.True(v.Status == CommandStatus.Ok && v.Value!.Ok, chain + " " + Describe(v));
        }
    }

    [Fact]
    public async Task APairIsPostedTheSellerIssuesAtItsCostAndTheBuyerReceivesAtTheOrderPrice()
    {
        var g = await SetupAsync();
        var t = g.S.T;
        var r = await new IcDeliveryCommands(t.App).PostAsync(t.TenantId, Ctx(g, "icd1"), Request(g));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        var dlv = r.Value!.Delivery; var rec = r.Value.Receipt;

        // the seller's stock leaves at its cost of 40, the buyer's receipt is valued at the order price 100 against GR/IR
        Assert.Equal(200m, await SumAsync(g, g.S.Seller, dlv.JournalDocumentId!.Value, g.SellerCogs));
        Assert.Equal(-200m, await SumAsync(g, g.S.Seller, dlv.JournalDocumentId.Value, g.SellerInventory));
        Assert.Equal(500m, await SumAsync(g, g.S.Buyer, rec.JournalDocumentId!.Value, g.BuyerInventory));
        Assert.Equal(-500m, await SumAsync(g, g.S.Buyer, rec.JournalDocumentId.Value, g.BuyerGrIr));
        // no intercompany marker on the journals of the deliveries (11, 6.7)
        Assert.Equal(0L, await t.ScalarAsync<long>("select count(*) from core.journal_line where tenant_id = @t and ic_counterpart_company_id is not null"));

        // the link row joins the two documents, the stock is down 5 at the seller and up 5 at the buyer
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.ic_delivery_link where tenant_id = @t and ic_transaction_id = @i and delivery_id = @d and receipt_id = @r and reversal_of_ic_delivery_id is null",
            ("i", g.IcPair), ("d", dlv.DocumentId), ("r", rec.DocumentId)));
        Assert.Equal(5m, await t.ScalarAsync<decimal>("select coalesce(sum(quantity), 0) from core.stock_movement where tenant_id = @t and company_id = @c", ("c", g.S.Seller)));
        Assert.Equal(5m, await t.ScalarAsync<decimal>("select coalesce(sum(quantity), 0) from core.stock_movement where tenant_id = @t and company_id = @c", ("c", g.S.Buyer)));

        await VerifyAsync(g, g.S.Seller, "LEDGER", "STOCK", "FULFILMENT");
        await VerifyAsync(g, g.S.Buyer, "LEDGER", "STOCK", "FULFILMENT");
    }

    [Fact]
    public async Task AReplayReturnsTheSamePairAndAnotherRequestUnderTheKeyIsRefused()
    {
        var g = await SetupAsync();
        var t = g.S.T;
        var cmds = new IcDeliveryCommands(t.App);
        var first = await cmds.PostAsync(t.TenantId, Ctx(g, "icd2"), Request(g));
        Assert.True(first.Status == CommandStatus.Ok, Describe(first));
        var replay = await cmds.PostAsync(t.TenantId, Ctx(g, "icd2"), Request(g));
        Assert.True(replay.IdempotentReplay);
        Assert.Equal(first.Value!.IcDeliveryId, replay.Value!.IcDeliveryId);
        Assert.Equal(first.Value.Receipt.DocumentId, replay.Value.Receipt.DocumentId);
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.ic_delivery_link where tenant_id = @t"));
        var other = await cmds.PostAsync(t.TenantId, Ctx(g, "icd2"), Request(g, 4m));
        Assert.Contains("IDEMPOTENCY.KEY_REUSED_DIFFERENT_REQUEST", other.Errors.Select(e => e.Code));
    }

    [Fact]
    public async Task ARejectedSideRollsBackTheWholePairAndNeedsThePermissionAndAKnownPair()
    {
        var g = await SetupAsync();
        var t = g.S.T;
        var cmds = new IcDeliveryCommands(t.App);
        Assert.Contains("AUTH.PERMISSION_MISSING", (await cmds.PostAsync(t.TenantId, Ctx(g, "icd3a", "read.ledger"), Request(g))).Errors.Select(e => e.Code));
        Assert.Contains("ORDER.IC_ORDER_PAIR_NOT_FOUND", (await cmds.PostAsync(t.TenantId, Ctx(g, "icd3b"), Request(g) with { IcTransactionId = Guid.NewGuid() })).Errors.Select(e => e.Code));

        // 11 pieces: the seller has 10 in stock, and the order is for 8: the pair is refused and neither side is posted
        var over = await cmds.PostAsync(t.TenantId, Ctx(g, "icd3c"), Request(g, 11m));
        Assert.NotEqual(CommandStatus.Ok, over.Status);
        Assert.Equal(0L, await t.ScalarAsync<long>("select count(*) from core.ic_delivery_link where tenant_id = @t"));
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.stock_document where tenant_id = @t"));
        Assert.Equal(0L, await t.ScalarAsync<long>("select count(*) from core.stock_movement where tenant_id = @t and company_id = @b", ("b", g.S.Buyer)));
    }

    [Fact]
    public async Task AReversalReversesBothSidesAtTheirOriginalValueAndIsOnceOnly()
    {
        var g = await SetupAsync();
        var t = g.S.T;
        var cmds = new IcDeliveryCommands(t.App);
        var post = await cmds.PostAsync(t.TenantId, Ctx(g, "icd4"), Request(g));
        Assert.True(post.Status == CommandStatus.Ok, Describe(post));
        var rev = await cmds.ReverseAsync(t.TenantId, Ctx(g, "icd4r"), new(post.Value!.IcDeliveryId, "CORRECTION"));
        Assert.True(rev.Status == CommandStatus.Ok, Describe(rev));
        Assert.Equal(post.Value.IcDeliveryId, rev.Value!.ReversalOfIcDeliveryId);

        // the stock is back and the ledgers net to zero on both sides
        Assert.Equal(0m, await t.ScalarAsync<decimal>("select coalesce(sum(quantity), 0) from core.stock_movement where tenant_id = @t and company_id = @b", ("b", g.S.Buyer)));
        Assert.Equal(0m, await SumAsync(g, g.S.Buyer, rev.Value.Receipt.JournalDocumentId!.Value, g.BuyerInventory) + 500m);
        Assert.Equal(2L, await t.ScalarAsync<long>("select count(*) from core.ic_delivery_link where tenant_id = @t", ("t", t.TenantId)));
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.ic_delivery_link where tenant_id = @t and reversal_of_ic_delivery_id = @i", ("i", post.Value.IcDeliveryId)));

        var again = await cmds.ReverseAsync(t.TenantId, Ctx(g, "icd4s"), new(post.Value.IcDeliveryId, "CORRECTION"));
        Assert.Contains("REVERSAL.ALREADY_REVERSED", again.Errors.Select(e => e.Code));
        var ofReversal = await cmds.ReverseAsync(t.TenantId, Ctx(g, "icd4t"), new(rev.Value.IcDeliveryId, "CORRECTION"));
        Assert.Contains("REVERSAL.TYPE_NOT_REVERSIBLE", ofReversal.Errors.Select(e => e.Code));
        Assert.Contains("REVERSAL.REASON_REQUIRED", (await cmds.ReverseAsync(t.TenantId, Ctx(g, "icd4u"), new(post.Value.IcDeliveryId, ""))).Errors.Select(e => e.Code));

        // the order is open again: the full 8 can be delivered
        var full = await cmds.PostAsync(t.TenantId, Ctx(g, "icd4v"), Request(g, 8m));
        Assert.True(full.Status == CommandStatus.Ok, Describe(full));
        await VerifyAsync(g, g.S.Seller, "LEDGER", "STOCK", "FULFILMENT");
        await VerifyAsync(g, g.S.Buyer, "LEDGER", "STOCK", "FULFILMENT");
    }

    [Fact]
    public async Task StockLinesAreInvoicedAgainstTheDeliveredQuantityAndTheGrIrOfTheBuyerIsClearedAtTheSameValue()
    {
        var g = await SetupAsync();
        var t = g.S.T;
        var post = await new IcDeliveryCommands(t.App).PostAsync(t.TenantId, Ctx(g, "ici-d"), Request(g));
        Assert.True(post.Status == CommandStatus.Ok, Describe(post));
        var inv = new IcInvoiceCommands(t.App);
        var r = await inv.CreateAsync(t.TenantId, Ctx(g, "ici-1", IcInvoiceRules.Permission), new(g.IcPair, new DateOnly(2026, 3, 25), [new IcInvoiceLineInput("I1", 1, 5m)]));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        Assert.Equal(500m, r.Value!.SalesInvoice.GrossAmount);
        Assert.Equal(500m, r.Value.PurchaseInvoice.GrossAmount);
        // the buyer: the GR/IR of the receipt (credit 500) is cleared by the invoice (debit 500)
        Assert.Equal(0m, await t.ScalarAsync<decimal>("select coalesce(sum(amount_lc), 0) from core.journal_line where tenant_id = @t and company_id = @b and account_id = @a", ("b", g.S.Buyer), ("a", g.BuyerGrIr)));
        Assert.Equal(0L, await t.ScalarAsync<long>("select count(*) from core.journal_line_open_item oi join core.journal_line l on l.tenant_id = oi.tenant_id and l.company_id = oi.company_id and l.document_id = oi.document_id and l.line_no = oi.line_no where oi.tenant_id = @t and oi.company_id = @b and l.account_id = @a and oi.clearing_status <> 'CLEARED'", ("b", g.S.Buyer), ("a", g.BuyerGrIr)));
        // 3 pieces are left to deliver and none is left to invoice beyond the delivered
        var over = await inv.CreateAsync(t.TenantId, Ctx(g, "ici-2", IcInvoiceRules.Permission), new(g.IcPair, new DateOnly(2026, 3, 26), [new IcInvoiceLineInput("I1", 1, 1m)], SupplierInvoiceNumber: "SUP-2"));
        Assert.Equal(CommandStatus.Rejected, over.Status);
        var rev = await inv.ReverseAsync(t.TenantId, Ctx(g, "ici-3", IcInvoiceRules.Permission), new(g.IcPair, r.Value.SalesInvoice.SalesInvoiceId, "CORRECTION"));
        Assert.True(rev.Status == CommandStatus.Ok, Describe(rev));
        Assert.Equal(-500m, await t.ScalarAsync<decimal>("select coalesce(sum(amount_lc), 0) from core.journal_line where tenant_id = @t and company_id = @b and account_id = @a", ("b", g.S.Buyer), ("a", g.BuyerGrIr)));
    }

    [Fact]
    public async Task AnOrderPairIsChangedTogetherAndAStaleVersionOrProgressOnOneSideRejectsBoth()
    {
        var g = await SetupAsync();
        var t = g.S.T;
        var orders = new IcOrderCommands(t.App);
        // versions as the pair was created
        var create = await t.ScalarAsync<long>("select row_version from core.sales_order where tenant_id = @t and ic_transaction_id = @i", ("i", g.IcPair));
        var pv = await t.ScalarAsync<long>("select row_version from core.purchase_order where tenant_id = @t and ic_transaction_id = @i", ("i", g.IcPair));
        var change = new ChangeIcOrderRequest(g.IcPair, create, pv, D(("header_text", "Changed")), [new LineChange(1, D(("quantity", 12m), ("unit_price", 110m)))]);

        // one side is stale: nothing is changed on either side
        var stale = await orders.ChangeAsync(t.TenantId, Ctx(g, "ico-1", IcOrderRules.Permission), change with { PurchaseExpectedVersion = pv + 5 });
        Assert.Contains("CONFIG.ROW_VERSION_MISMATCH", stale.Errors.Select(e => e.Code));
        Assert.StartsWith("purchase_order", stale.Errors[0].Path);
        Assert.Equal(8m, await t.ScalarAsync<decimal>("select quantity from core.sales_order_line where tenant_id = @t and item_id = @i", ("i", g.Item)));

        var ok = await orders.ChangeAsync(t.TenantId, Ctx(g, "ico-2", IcOrderRules.Permission), change);
        Assert.True(ok.Status == CommandStatus.Ok, Describe(ok));
        Assert.Equal(1320m, ok.Value!.SalesOrder.TotalNetAmount);
        Assert.Equal(1320m, ok.Value.PurchaseOrder.TotalNetAmount);
        Assert.Equal(create + 1, ok.Value.SalesOrder.RowVersion);
        Assert.Equal(pv + 1, ok.Value.PurchaseOrder.RowVersion);
        Assert.Equal(2L, await t.ScalarAsync<long>("select count(*) from core.sales_order_line l join core.purchase_order_line p on p.tenant_id = l.tenant_id and p.line_no = l.line_no where l.tenant_id = @t and l.quantity = 12 and p.quantity = 12 and l.unit_price = 110 and p.unit_price = 110") * 2);

        // replay, and the same key with another request
        var replay = await orders.ChangeAsync(t.TenantId, Ctx(g, "ico-2", IcOrderRules.Permission), change);
        Assert.True(replay.IdempotentReplay);
        Assert.Equal(ok.Value.SalesOrder.RowVersion, replay.Value!.SalesOrder.RowVersion);

        // 5 pieces are delivered: a quantity below that is refused on the sales side and the buyer's order stays as it is
        var delivery = await new IcDeliveryCommands(t.App).PostAsync(t.TenantId, Ctx(g, "ico-d"), Request(g));
        Assert.True(delivery.Status == CommandStatus.Ok, Describe(delivery));
        var below = await orders.ChangeAsync(t.TenantId, Ctx(g, "ico-3", IcOrderRules.Permission), new(g.IcPair, create + 1, pv + 1, null, [new LineChange(1, D(("quantity", 4m)))]));
        Assert.Contains("ORDER.QUANTITY_BELOW_PROGRESS", below.Errors.Select(e => e.Code));
        Assert.Equal(pv + 1, await t.ScalarAsync<long>("select row_version from core.purchase_order where tenant_id = @t and ic_transaction_id = @i", ("i", g.IcPair)));
        var fine = await orders.ChangeAsync(t.TenantId, Ctx(g, "ico-4", IcOrderRules.Permission), new(g.IcPair, create + 1, pv + 1, null, [new LineChange(1, D(("quantity", 6m)))]));
        Assert.True(fine.Status == CommandStatus.Ok, Describe(fine));

        // the single-company commands refuse an order of the pair, and the permission is needed
        Guid salesOrder = await t.ScalarAsync<Guid>("select sales_order_id from core.sales_order where tenant_id = @t and ic_transaction_id = @i", ("i", g.IcPair));
        var alone = await new OrderCommands(t.App).ChangeAsync(OrderKind.Sales, t.TenantId, t.Context("ico-5", "sales.order"), new(salesOrder, create + 2, D(("header_text", "x"))));
        Assert.Contains("ORDER.IC_PAIR_CHANGE_REQUIRED", alone.Errors.Select(e => e.Code));
        Assert.Contains("AUTH.PERMISSION_MISSING", (await orders.ChangeAsync(t.TenantId, t.Context("ico-6", "sales.order"), change)).Errors.Select(e => e.Code));
        Assert.Contains("ORDER.IC_ORDER_PAIR_NOT_FOUND", (await orders.ChangeAsync(t.TenantId, Ctx(g, "ico-7", IcOrderRules.Permission), change with { IcTransactionId = Guid.NewGuid() })).Errors.Select(e => e.Code));
    }

    private static async Task<(long Sales, long Purchase)> VersionsAsync(G g) =>
        (await g.S.T.ScalarAsync<long>("select row_version from core.sales_order where tenant_id = @t and ic_transaction_id = @i", ("i", g.IcPair)),
         await g.S.T.ScalarAsync<long>("select row_version from core.purchase_order where tenant_id = @t and ic_transaction_id = @i", ("i", g.IcPair)));

    [Fact]
    public async Task DeliveriesReceiptsAndInvoicesOfAPairAreListedByThePairAndTheirCounterpartIsRead()
    {
        var g = await SetupAsync();
        var t = g.S.T;
        var post = await new IcDeliveryCommands(t.App).PostAsync(t.TenantId, Ctx(g, "rd-d"), Request(g));
        Assert.True(post.Status == CommandStatus.Ok, Describe(post));
        var inv = await new IcInvoiceCommands(t.App).CreateAsync(t.TenantId, Ctx(g, "rd-i", IcInvoiceRules.Permission), new(g.IcPair, new DateOnly(2026, 3, 25), [new IcInvoiceLineInput("I1", 1, 5m)]));
        Assert.True(inv.Status == CommandStatus.Ok, Describe(inv));
        var reads = new DocumentReads(t.App);
        DocumentKind K(string r) => DocumentKind.All.Single(k => k.Resource == r);
        CommandContext Read(string key) => t.Context(key, OrderKind.ReadPermission);

        async Task<int> Count(string resource, Guid company, Guid? ic)
        {
            var l = await reads.ListAsync(K(resource), t.TenantId, Read("rl-" + resource + company.ToString("N")[..4] + ic), new(company, IcTransactionId: ic));
            Assert.True(l.Status == CommandStatus.Ok, Describe(l));
            return l.Value!.Items.Count;
        }
        // the filter keeps the documents of the pair; another pair id keeps none; without the filter nothing changes
        Assert.Equal((1, 1, 1, 1), (await Count("sales-deliveries", g.S.Seller, g.IcPair), await Count("purchase-receipts", g.S.Buyer, g.IcPair), await Count("sales-invoices", g.S.Seller, g.IcPair), await Count("purchase-invoices", g.S.Buyer, g.IcPair)));
        Assert.Equal((0, 0, 0, 0), (await Count("sales-deliveries", g.S.Seller, Guid.NewGuid()), await Count("purchase-receipts", g.S.Buyer, Guid.NewGuid()), await Count("sales-invoices", g.S.Seller, Guid.NewGuid()), await Count("purchase-invoices", g.S.Buyer, Guid.NewGuid())));
        Assert.Equal(1, await Count("sales-deliveries", g.S.Seller, null));
        var returns = await reads.ListAsync(K("sales-returns"), t.TenantId, Read("rl-ret"), new(g.S.Seller, IcTransactionId: g.IcPair));
        Assert.Contains("READ.INVALID_FILTER", returns.Errors.Select(e => e.Code));

        // the counterpart of each document, from both sides
        async Task<System.Text.Json.JsonElement> Pair(string resource, Guid id, string key)
        {
            var d = await reads.GetAsync(K(resource), t.TenantId, Read(key), new(id, ["ic_pair"]));
            Assert.True(d.Status == CommandStatus.Ok, Describe(d));
            return d.Value!.IcPair!.Value;
        }
        var sd = await Pair("sales-deliveries", post.Value!.Delivery.DocumentId, "rg1");
        Assert.Equal(post.Value.Receipt.DocumentId, sd.GetProperty("counterpart_document_id").GetGuid());
        Assert.Equal(g.S.Buyer, sd.GetProperty("counterpart_company_id").GetGuid());
        Assert.Equal(post.Value.Delivery.DocumentId, (await Pair("purchase-receipts", post.Value.Receipt.DocumentId, "rg2")).GetProperty("counterpart_document_id").GetGuid());
        Assert.Equal(inv.Value!.PurchaseInvoice.PurchaseInvoiceId, (await Pair("sales-invoices", inv.Value.SalesInvoice.SalesInvoiceId, "rg3")).GetProperty("counterpart_document_id").GetGuid());
        Assert.Equal(inv.Value.SalesInvoice.SalesInvoiceId, (await Pair("purchase-invoices", inv.Value.PurchaseInvoice.PurchaseInvoiceId, "rg4")).GetProperty("counterpart_document_id").GetGuid());
        // a document that is not part of a pair has no pair; the include is not offered for returns
        var plain = await reads.GetAsync(K("sales-returns"), t.TenantId, Read("rg5"), new(Guid.NewGuid(), ["ic_pair"]));
        Assert.Contains("READ.INVALID_FILTER", plain.Errors.Select(e => e.Code));
    }

    [Fact]
    public async Task ALineIsAddedAndDatesAreChangedOnBothSidesOfAPairOrOnNeither()
    {
        var g = await SetupAsync();
        var t = g.S.T;
        var orders = new IcOrderCommands(t.App);
        var (sv, pv) = await VersionsAsync(g);
        var line = D(("line_ref", "L2"), ("item_id", g.Item), ("quantity", 2m), ("unit_code", "C62"), ("unit_price", 50m), ("fulfilment_type", "STOCK"), ("invoice_policy", "DELIVERED"),
            ("warehouse_id", g.SellerWarehouse), ("buyer_warehouse_id", g.BuyerWarehouse), ("destination_country", "DK"), ("origin_country", "DK"));

        Assert.Contains("AUTH.PERMISSION_MISSING", (await orders.AddLineAsync(t.TenantId, t.Context("al0", "sales.order"), new(g.IcPair, sv, pv, line))).Errors.Select(e => e.Code));
        // a stale buyer version: nothing is added on either side
        var stale = await orders.AddLineAsync(t.TenantId, Ctx(g, "al1", IcOrderRules.Permission), new(g.IcPair, sv, pv + 3, line));
        Assert.Contains("CONFIG.ROW_VERSION_MISMATCH", stale.Errors.Select(e => e.Code));
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.sales_order_line where tenant_id = @t and item_id = @i", ("i", g.Item)));

        var added = await orders.AddLineAsync(t.TenantId, Ctx(g, "al2", IcOrderRules.Permission), new(g.IcPair, sv, pv, line));
        Assert.True(added.Status == CommandStatus.Ok, Describe(added));
        Assert.Equal(2L, await t.ScalarAsync<long>("select count(*) from core.sales_order_line where tenant_id = @t and item_id = @i", ("i", g.Item)));
        Assert.Equal(2L, await t.ScalarAsync<long>("select count(*) from core.purchase_order_line where tenant_id = @t and item_id = @i and (line_no = 2) = (quantity = 2)", ("i", g.Item)));
        Assert.Equal((900m, 900m), (added.Value!.SalesOrder.TotalNetAmount, added.Value.PurchaseOrder.TotalNetAmount));
        Assert.True((await orders.AddLineAsync(t.TenantId, Ctx(g, "al2", IcOrderRules.Permission), new(g.IcPair, sv, pv, line))).IdempotentReplay);
        // the single-company command refuses an order of the pair
        Guid salesOrder = await t.ScalarAsync<Guid>("select sales_order_id from core.sales_order where tenant_id = @t and ic_transaction_id = @i", ("i", g.IcPair));
        Assert.Contains("ORDER.IC_PAIR_CHANGE_REQUIRED", (await new OrderCommands(t.App).AddLineAsync(OrderKind.Sales, t.TenantId, t.Context("al3", "sales.order"), new(salesOrder, sv + 1, IcOrderRules.SalesLine(line)))).Errors.Select(e => e.Code));

        // dates: the delivery date of the header (requested delivery date / expected receipt date) and the dates of lines
        (sv, pv) = await VersionsAsync(g);
        var header = await orders.ChangeAsync(t.TenantId, Ctx(g, "dt1", IcOrderRules.Permission), new(g.IcPair, sv, pv, D((IcOrderRules.DeliveryDateField, "2026-04-15"))));
        Assert.True(header.Status == CommandStatus.Ok, Describe(header));
        Assert.Equal("2026-04-15", await t.ScalarAsync<string>("select requested_delivery_date::text from core.sales_order where tenant_id = @t and ic_transaction_id = @i", ("i", g.IcPair)));
        Assert.Equal("2026-04-15", await t.ScalarAsync<string>("select expected_receipt_date::text from core.purchase_order where tenant_id = @t and ic_transaction_id = @i", ("i", g.IcPair)));

        (sv, pv) = await VersionsAsync(g);
        var dates = await orders.ChangeLineDatesAsync(t.TenantId, Ctx(g, "dt2", IcOrderRules.Permission), new(g.IcPair, sv, pv, [new LineChange(1, D(("requested_date", "2026-04-10")))]));
        Assert.True(dates.Status == CommandStatus.Ok, Describe(dates));
        Assert.Equal(2L, await t.ScalarAsync<long>("select (select count(*) from core.sales_order_line where tenant_id = @t and line_no = 1 and requested_date = date '2026-04-10') + (select count(*) from core.purchase_order_line where tenant_id = @t and line_no = 1 and requested_date = date '2026-04-10')"));
        // a confirmed date needs the promise permission; an unknown line rejects the pair
        (sv, pv) = await VersionsAsync(g);
        Assert.Contains("AUTH.PERMISSION_MISSING", (await orders.ChangeLineDatesAsync(t.TenantId, Ctx(g, "dt3", IcOrderRules.Permission), new(g.IcPair, sv, pv, [new LineChange(1, D(("confirmed_date", "2026-04-11")))]))).Errors.Select(e => e.Code));
        Assert.Contains("CONFIG.INVALID_REFERENCE", (await orders.ChangeLineDatesAsync(t.TenantId, Ctx(g, "dt4", IcOrderRules.Permission), new(g.IcPair, sv, pv, [new LineChange(9, D(("requested_date", "2026-04-12")))]))).Errors.Select(e => e.Code));
        Assert.Equal((sv, pv), await VersionsAsync(g));
    }

    [Fact]
    public async Task APairIsCancelledOnBothSidesOrNotAtAll()
    {
        var g = await SetupAsync();
        var t = g.S.T;
        var orders = new IcOrderCommands(t.App);
        var (sv, pv) = await VersionsAsync(g);
        Assert.Contains("AUTH.PERMISSION_MISSING", (await orders.CancelAsync(t.TenantId, t.Context("ic-c0", "sales.order"), new(g.IcPair, sv, pv, "CORRECTION"))).Errors.Select(e => e.Code));
        Assert.Contains("CONFIG.ROW_VERSION_MISMATCH", (await orders.CancelAsync(t.TenantId, Ctx(g, "ic-c1", IcOrderRules.Permission), new(g.IcPair, sv, pv + 3, "CORRECTION"))).Errors.Select(e => e.Code));

        var cancel = await orders.CancelAsync(t.TenantId, Ctx(g, "ic-c2", IcOrderRules.Permission), new(g.IcPair, sv, pv, "CORRECTION"));
        Assert.True(cancel.Status == CommandStatus.Ok, Describe(cancel));
        Assert.Equal("CANCELLED", cancel.Value!.SalesOrder.LifecycleStatus);
        Assert.Equal("CANCELLED", cancel.Value.PurchaseOrder.LifecycleStatus);
        var replay = await orders.CancelAsync(t.TenantId, Ctx(g, "ic-c2", IcOrderRules.Permission), new(g.IcPair, sv, pv, "CORRECTION"));
        Assert.True(replay.IdempotentReplay);
        Assert.Contains("ORDER.ORDER_NOT_OPEN", (await orders.CancelAsync(t.TenantId, Ctx(g, "ic-c3", IcOrderRules.Permission), new(g.IcPair, sv + 1, pv + 1, "CORRECTION"))).Errors.Select(e => e.Code));
    }

    [Fact]
    public async Task ADeliveredLineIsShortClosedNotCancelledOnBothSides()
    {
        var g = await SetupAsync();
        var t = g.S.T;
        var orders = new IcOrderCommands(t.App);
        var delivery = await new IcDeliveryCommands(t.App).PostAsync(t.TenantId, Ctx(g, "ic-d0"), Request(g));
        Assert.True(delivery.Status == CommandStatus.Ok, Describe(delivery));
        var (sv, pv) = await VersionsAsync(g);

        // cancel refuses on the sales side; nothing is changed on the buyer's either
        var cancel = await orders.CancelAsync(t.TenantId, Ctx(g, "ic-x1", IcOrderRules.Permission), new(g.IcPair, sv, pv, "CORRECTION", 1));
        Assert.Contains("ORDER.LINE_HAS_PROGRESS", cancel.Errors.Select(e => e.Code));
        Assert.Equal((sv, pv), await VersionsAsync(g));

        var close = await orders.CloseLineAsync(t.TenantId, Ctx(g, "ic-x2", IcOrderRules.Permission), new(g.IcPair, sv, pv, 1, "CORRECTION"));
        Assert.True(close.Status == CommandStatus.Ok, Describe(close));
        Assert.Equal("CLOSED", close.Value!.SalesOrder.LifecycleStatus);
        Assert.Equal("CLOSED", close.Value.PurchaseOrder.LifecycleStatus);
        // the invoice limit follows the delivered quantity, and a closed order takes no more deliveries
        var more = await new IcDeliveryCommands(t.App).PostAsync(t.TenantId, Ctx(g, "ic-d1"), Request(g, 1m));
        Assert.NotEqual(CommandStatus.Ok, more.Status);
    }

    [Fact]
    public async Task TheOrderReadsFilterOnThePairAndShowTheCounterpartAndItsDeliveries()
    {
        var g = await SetupAsync();
        var t = g.S.T;
        var reads = new OrderReads(t.App);
        var delivery = await new IcDeliveryCommands(t.App).PostAsync(t.TenantId, Ctx(g, "icr-d"), Request(g));
        Assert.True(delivery.Status == CommandStatus.Ok, Describe(delivery));
        var read = t.Context("icr-r", "read.orders");

        var sales = await reads.ListAsync(OrderKind.Sales, t.TenantId, read, new(IcTransactionId: g.IcPair));
        var purchase = await reads.ListAsync(OrderKind.Purchase, t.TenantId, read, new(IcTransactionId: g.IcPair));
        Assert.Single(sales.Value!.Items);
        Assert.Single(purchase.Value!.Items);
        Assert.Equal(2, (await reads.ListAsync(OrderKind.Sales, t.TenantId, read, new())).Value!.Items.Count);   // the service pair of the set-up is the other one
        Assert.Empty((await reads.ListAsync(OrderKind.Sales, t.TenantId, read, new(IcTransactionId: Guid.NewGuid()))).Value!.Items);

        Guid salesOrder = sales.Value.Items[0].GetProperty("sales_order_id").GetGuid();
        var get = await reads.GetAsync(OrderKind.Sales, t.TenantId, read, new(salesOrder, ["ic_pair"]));
        Assert.True(get.Status == CommandStatus.Ok, Describe(get));
        var pair = get.Value!.IcPair!.Value;
        Assert.Equal(purchase.Value.Items[0].GetProperty("purchase_order_id").GetGuid(), pair.GetProperty("purchase_order_id").GetGuid());
        var deliveries = pair.GetProperty("deliveries");
        Assert.Equal(1, deliveries.GetArrayLength());
        Assert.Equal(delivery.Value!.Delivery.DocumentId, deliveries[0].GetProperty("delivery_id").GetGuid());
        Assert.Equal(delivery.Value.Receipt.DocumentId, deliveries[0].GetProperty("receipt_id").GetGuid());
    }

    [Fact]
    public async Task AGoodsPairInAForeignCurrencyIsDeliveredAtTheOrderPriceAndInvoicedAtTheRateOfTheInvoice()
    {
        var g = await SetupAsync();
        var t = g.S.T;
        await t.ExecuteAsync("insert into core.exchange_rate (tenant_id, rate_type, from_currency, to_currency, valid_from, rate) select @t, 'SPOT', v.f, v.tt, d::date, v.r from (values ('USD', 'DKK', 7.0000000000), ('USD', 'EUR', 0.9380000000), ('DKK', 'EUR', 0.1340000000)) v(f, tt, r), generate_series(timestamp '2026-03-01', timestamp '2026-03-31', interval '1 day') d on conflict do nothing");
        var order = await new IcOrderCommands(t.App).CreateAsync(t.TenantId, t.Context("icusd", IcOrderRules.Permission), new CreateIcOrderRequest(
            g.S.Seller, g.S.Buyer, new DateOnly(2026, 3, 10), "USD", g.S.Customer, g.S.Supplier,
            [D(("line_ref", "L1"), ("item_id", g.Item), ("quantity", 4m), ("unit_code", "C62"), ("unit_price", 20m), ("fulfilment_type", "STOCK"), ("invoice_policy", "DELIVERED"), ("warehouse_id", g.SellerWarehouse), ("buyer_warehouse_id", g.BuyerWarehouse),
                ("destination_country", "DK"), ("origin_country", "DK"))], ShipFromCountry: "DK"));
        Assert.True(order.Status == CommandStatus.Ok, Describe(order));
        Guid ic = order.Value!.IcTransactionId;
        var delivery = await new IcDeliveryCommands(t.App).PostAsync(t.TenantId, Ctx(g, "usd-d"), new(ic, new DateOnly(2026, 3, 20), [new IcDeliveryLineInput("D1", 1, 4m, "C62")]));
        Assert.True(delivery.Status == CommandStatus.Ok, Describe(delivery));
        // 4 pieces at 20 USD, rate 7.0: the buyer's stock is 560 against GR/IR
        Assert.Equal(560m, await SumAsync(g, g.S.Buyer, delivery.Value!.Receipt.JournalDocumentId!.Value, g.BuyerInventory));
        var inv = new IcInvoiceCommands(t.App);
        var r = await inv.CreateAsync(t.TenantId, Ctx(g, "usd-i", IcInvoiceRules.Permission), new(ic, new DateOnly(2026, 3, 25), [new IcInvoiceLineInput("I1", 1, 4m)]));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        Assert.Equal(80m, r.Value!.SalesInvoice.GrossAmount);
        Assert.Equal(0m, await t.ScalarAsync<decimal>("select coalesce(sum(amount_lc), 0) from core.journal_line where tenant_id = @t and company_id = @b and account_id = @a", ("b", g.S.Buyer), ("a", g.BuyerGrIr)));
        var rev = await inv.ReverseAsync(t.TenantId, Ctx(g, "usd-r", IcInvoiceRules.Permission), new(ic, r.Value.SalesInvoice.SalesInvoiceId, "CORRECTION"));
        Assert.True(rev.Status == CommandStatus.Ok, Describe(rev));
        var back = await new IcDeliveryCommands(t.App).ReverseAsync(t.TenantId, Ctx(g, "usd-dr"), new(delivery.Value.IcDeliveryId, "CORRECTION"));
        Assert.True(back.Status == CommandStatus.Ok, Describe(back));
    }

    [Fact]
    public async Task AMatchThatTheBuyerRefusesRejectsThePairInsteadOfThrowing()
    {
        var g = await SetupAsync();
        var t = g.S.T;
        // the rate of USD to EUR is not USD to DKK times DKK to EUR: the clearing has an exchange difference, and the buyer has no series for its document
        await t.ExecuteAsync("insert into core.exchange_rate (tenant_id, rate_type, from_currency, to_currency, valid_from, rate) select @t, 'SPOT', v.f, v.tt, d::date, v.r from (values ('USD', 'DKK', 7.0000000000), ('USD', 'EUR', 0.9000000000), ('DKK', 'EUR', 0.1340000000)) v(f, tt, r), generate_series(timestamp '2026-03-01', timestamp '2026-03-31', interval '1 day') d on conflict do nothing");
        var order = await new IcOrderCommands(t.App).CreateAsync(t.TenantId, t.Context("icm", IcOrderRules.Permission), new CreateIcOrderRequest(
            g.S.Seller, g.S.Buyer, new DateOnly(2026, 3, 10), "USD", g.S.Customer, g.S.Supplier,
            [D(("line_ref", "L1"), ("item_id", g.Item), ("quantity", 4m), ("unit_code", "C62"), ("unit_price", 20m), ("fulfilment_type", "STOCK"), ("invoice_policy", "DELIVERED"), ("warehouse_id", g.SellerWarehouse), ("buyer_warehouse_id", g.BuyerWarehouse),
                ("destination_country", "DK"), ("origin_country", "DK"))], ShipFromCountry: "DK"));
        Guid ic = order.Value!.IcTransactionId;
        Assert.Equal(CommandStatus.Ok, (await new IcDeliveryCommands(t.App).PostAsync(t.TenantId, Ctx(g, "icm-d"), new(ic, new DateOnly(2026, 3, 20), [new IcDeliveryLineInput("D1", 1, 4m, "C62")]))).Status);
        long docs = await t.ScalarAsync<long>("select count(*) from core.journal_document where tenant_id = @t");
        var r = await new IcInvoiceCommands(t.App).CreateAsync(t.TenantId, Ctx(g, "icm-i", IcInvoiceRules.Permission), new(ic, new DateOnly(2026, 3, 25), [new IcInvoiceLineInput("I1", 1, 4m)]));
        Assert.Equal(CommandStatus.Rejected, r.Status);
        Assert.Contains("SERIES.NO_ASSIGNMENT", r.Errors.Select(e => e.Code));
        Assert.StartsWith("purchase_invoice", r.Errors[0].Path);
        Assert.Equal(docs, await t.ScalarAsync<long>("select count(*) from core.journal_document where tenant_id = @t"));
    }
}
