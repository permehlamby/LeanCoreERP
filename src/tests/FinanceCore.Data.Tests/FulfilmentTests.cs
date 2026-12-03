using System.Text.Json;
using FinanceCore.Core.Commands;
using FinanceCore.Core.Masters;

namespace FinanceCore.Data.Tests;

/// <summary>Deliveries and receipts against orders (11, 5.1, 5.2, 6.3, 7.1) on the stock ledger, and the order rules that need progress (11, 4.4).</summary>
[Collection("db")]
public class FulfilmentTests
{
    private static string Describe<T>(CommandResult<T> r) => RevaluationTests.Describe(r);
    private static string[] Codes<T>(CommandResult<T> r) => RevaluationTests.Codes(r);
    private static Dictionary<string, object?> D(params (string, object?)[] f) => f.ToDictionary(x => x.Item1, x => x.Item2);
    private static Dictionary<string, object?> W(Dictionary<string, object?> d, string key, object? value) { var c = new Dictionary<string, object?>(d); c[key] = value; return c; }

    private sealed record S(TestTenant T, FulfilmentCommands Cmds, OrderCommands Orders, OrderReads Reads, Guid Customer, Guid Supplier, Guid Item, Guid Service, Guid Warehouse, Guid Inventory, Guid Cogs, Guid GrIr);

    private static async Task<Guid> AccountAsync(TestTenant t, string no, string type, string mode)
    {
        Guid id = Guid.NewGuid();
        await t.ExecuteAsync("insert into core.gl_account (tenant_id, company_id, account_id, account_no, name, account_type, tax_code_rule, open_item_mode) values (@t, @c, @a, @no, @no, @ty, 'FORBIDDEN', @m)",
            ("a", id), ("no", no), ("ty", type), ("m", mode));
        return id;
    }

    private static async Task<Guid> MasterAsync(TestTenant t, string resource, string key, Dictionary<string, object?> fields)
    {
        var r = await new InventoryMasterCommands(t.App).CreateAsync(resource, t.TenantId, t.Context(key, "write.config"), new CreateInventoryMasterRequest(fields));
        Assert.True(r.Status == CommandStatus.Ok, resource + " " + Describe(r));
        return r.Value!.EntityId;
    }

    private static async Task<Guid> PartnerAsync(TestTenant t, string key, string code, bool customer)
    {
        var r = await new PartnerCommands(t.App).CreateAsync(t.TenantId, t.Context(key, "write.master"), new CreatePartnerRequest(
            D(("partner_code", code), ("partner_kind", "ORGANISATION"), ("is_customer", customer), ("is_supplier", !customer)),
            D(("legal_name", code + " A/S"), ("country_code", "DK")), [new PartnerRelationInput(t.CompanyId, D(("is_customer", customer), ("is_supplier", !customer)))]));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        return r.Value!.EntityId;
    }

    /// <summary>An ACTIVE DKK company with the series of orders, fulfilment, stock documents and their journals, the stock accounts with determinations, a customer, a supplier, a goods item, a service and a warehouse.</summary>
    private static async Task<S> SetupAsync()
    {
        var t = await TestTenant.CreateReadyAsync();
        Guid inventory = await AccountAsync(t, "STK-INV", "ASSET", "NONE"), cogs = await AccountAsync(t, "STK-COGS", "EXPENSE", "NONE"), grir = await AccountAsync(t, "STK-GRIR", "LIABILITY", "GL_OPEN_ITEM");
        await t.ExecuteAsync("""
            insert into core.number_series (tenant_id, company_id, series_id, series_code, prefix, include_fiscal_year, separator, number_length, is_legal) values
              (@t, @c, gen_random_uuid(), 'STK', 'SD', true, '-', 5, false), (@t, @c, gen_random_uuid(), 'STJ', 'SJ', true, '-', 5, false),
              (@t, @c, gen_random_uuid(), 'ORD', 'SO', true, '-', 5, false), (@t, @c, gen_random_uuid(), 'FUL', 'FU', true, '-', 5, false);
            insert into core.number_series_assignment (tenant_id, company_id, document_type, series_id, effective_from, created_by)
              select @t, @c, m.ty, (select series_id from core.number_series where tenant_id = @t and series_code = m.sc), date '2026-01-01', 'test' from (values
                ('STOCK_DOC_RECEIPT', 'STK'), ('STOCK_DOC_ISSUE', 'STK'), ('STOCK_DOC_ADJUSTMENT', 'STK'), ('STOCK_DOC_REVERSAL', 'STK'), ('STOCK_REVERSAL', 'STJ'), ('STOCK_DOC_RETURN', 'STK'), ('STOCK_RETURN', 'STJ'), ('SALES_RETURN', 'FUL'), ('PURCHASE_RETURN', 'FUL'), ('STOCK_RECEIPT', 'STJ'), ('STOCK_ISSUE', 'STJ'), ('STOCK_ADJUSTMENT', 'STJ'),
                ('SALES_ORDER', 'ORD'), ('PURCHASE_ORDER', 'ORD'), ('SALES_DELIVERY', 'FUL'), ('PURCHASE_RECEIPT', 'FUL')) m(ty, sc);
            insert into core.number_range_counter (tenant_id, company_id, series_id, fiscal_year, last_number)
              select @t, @c, series_id, 2026, 0 from core.number_series where tenant_id = @t and series_code in ('STK', 'STJ', 'ORD', 'FUL');
            """);
        var det = new AccountDeterminationCommands(t.App);
        foreach (var (role, account) in new[] { ("INVENTORY", inventory), ("COGS", cogs), ("GR_IR", grir) })
            Assert.Equal(CommandStatus.Ok, (await det.CreateAsync(t.TenantId, t.Context("det-" + role, "write.config"), new(t.CompanyId, D(("role_code", role), ("valid_from", "2026-01-01"), ("priority", 1), ("account_id", account))))).Status);
        Guid customer = await PartnerAsync(t, "cust", "ACME", true), supplier = await PartnerAsync(t, "supp", "BOLT", false);
        Guid group = await MasterAsync(t, "item-groups", "grp", D(("code", "FG"), ("name", "Goods")));
        Guid item = await MasterAsync(t, "items", "item", D(("item_no", "A-100"), ("name", "Widget"), ("item_type", "GOODS"), ("base_unit", "C62"), ("quantity_scale", 0), ("item_group_id", group)));
        Guid service = await MasterAsync(t, "items", "svc", D(("item_no", "S-1"), ("name", "Consulting"), ("item_type", "SERVICE"), ("base_unit", "HUR"), ("quantity_scale", 0), ("item_group_id", group)));
        await MasterAsync(t, "item-unit-conversions", "pallet", D(("item_id", item), ("unit_code", "PF"), ("factor_to_base", 24)));
        foreach (Guid i in new[] { item, service }) await MasterAsync(t, "item-companies", "ic-" + i, D(("company_id", t.CompanyId), ("item_id", i), ("valuation_method", "MOVING_AVERAGE")));
        Guid warehouse = await MasterAsync(t, "warehouses", "wh", D(("company_id", t.CompanyId), ("code", "MAIN"), ("name", "Main"), ("country_code", "DK")));
        return new S(t, new FulfilmentCommands(t.App), new OrderCommands(t.App), new OrderReads(t.App), customer, supplier, item, service, warehouse, inventory, cogs, grir);
    }

    private static CommandContext Ctx(S s, string key, params string[] more) => s.T.Context(key, more);

    private static async Task<OrderResult> PurchaseOrderAsync(S s, string key, decimal qty, decimal price, decimal over = 0)
    {
        var r = await s.Orders.CreateAsync(OrderKind.Purchase, s.T.TenantId, Ctx(s, key, "purchase.order"), new(
            D(("company_id", s.T.CompanyId), ("order_date", "2026-03-01"), ("order_currency", "DKK"), ("supplier_partner_id", s.Supplier), ("ship_from_country", "DE")),
            [D(("item_id", s.Item), ("quantity", qty), ("unit_code", "C62"), ("unit_price", price), ("warehouse_id", s.Warehouse), ("over_tolerance_pct", over))]));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        return r.Value!;
    }

    private static async Task<OrderResult> SalesOrderAsync(S s, string key, params Dictionary<string, object?>[] lines)
    {
        var r = await s.Orders.CreateAsync(OrderKind.Sales, s.T.TenantId, Ctx(s, key, "sales.order"), new(
            D(("company_id", s.T.CompanyId), ("order_date", "2026-03-01"), ("order_currency", "DKK"), ("customer_partner_id", s.Customer)), lines));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        return r.Value!;
    }

    private Dictionary<string, object?> GoodsLine(S s, decimal qty, decimal price, decimal over = 0) =>
        D(("item_id", s.Item), ("quantity", qty), ("unit_code", "C62"), ("unit_price", price), ("warehouse_id", s.Warehouse), ("destination_country", "SE"), ("over_tolerance_pct", over));

    private static Dictionary<string, object?> ServiceLine(S s, decimal qty, decimal price) =>
        D(("item_id", s.Service), ("quantity", qty), ("unit_code", "HUR"), ("unit_price", price), ("destination_country", "DK"));

    private static async Task<FulfilmentResult> ReceiveAsync(S s, string key, OrderResult po, decimal qty, string date = "2026-03-10")
    {
        var r = await s.Cmds.PostReceiptAsync(s.T.TenantId, Ctx(s, key, "purchase.receive"), new(s.T.CompanyId, DateOnly.Parse(date), [new("R1", po.OrderId, 1, qty, "C62")], DeliveryNoteReference: "DN-1"));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        return r.Value!;
    }

    private static async Task<decimal> BalanceAsync(S s, Guid account) =>
        await s.T.ScalarAsync<decimal>($"select coalesce(sum(amount_lc), 0) from core.journal_line where tenant_id = @t and company_id = '{s.T.CompanyId}' and account_id = @a", ("a", account));

    [Fact]
    public async Task APurchaseReceiptValuesTheStockAtTheShareOfTheOrderAndTheLimitIsTheOrderPlusTolerance()
    {
        var s = await SetupAsync();
        var t = s.T;
        var po = await PurchaseOrderAsync(s, "po", 100, 12.5m, over: 10);
        var first = await ReceiveAsync(s, "r1", po, 40);
        Assert.Equal(("FU-2026-00001", 1L), (first.DocumentNumber, first.ChainSeq));
        var line = Assert.Single(first.Lines);
        Assert.Equal((40m, 500m, 1, 40m, 60m, "R1"), (line.BaseQuantity, line.ValueLc, line.StockDocumentLineNo, line.FulfilledBaseQuantity, line.OpenBaseQuantity, line.LineRef));
        Assert.NotNull(first.StockDocumentId);
        Assert.NotNull(first.JournalDocumentId);
        Assert.Equal((500m, -500m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr)));

        // the stock document binds the row hash of the receipt, which names the stock document by id (11, 5.5)
        Assert.True(await t.ScalarAsync<bool>($"select encode(detail_digest, 'hex') = '{first.RowHash}' from core.stock_document where tenant_id = @t and stock_document_id = '{first.StockDocumentId}'"));
        Assert.Equal(first.RowHash, await t.ScalarAsync<string>($"select encode(last_hash, 'hex') from core.chain_head where tenant_id = @t and company_id = '{t.CompanyId}' and chain_type = 'FULFILMENT'"));
        Assert.Equal("purchase-receipts:post", await t.ScalarAsync<string>($"select command_name from core.stock_document where tenant_id = @t and stock_document_id = '{first.StockDocumentId}'"));
        Assert.Equal(("RECEIPT", "COMPUTED"), (await t.ScalarAsync<string>($"select movement_type from core.stock_movement where tenant_id = @t and stock_document_id = '{first.StockDocumentId}'"),
            await t.ScalarAsync<string>($"select cost_source from core.stock_movement where tenant_id = @t and stock_document_id = '{first.StockDocumentId}'")));

        // the rest of the order, up to the order plus the over tolerance of 10 per cent: 110 in all
        var second = await ReceiveAsync(s, "r2", po, 60, "2026-03-11");
        Assert.Equal((750m, 2L, 100m, 0m), (second.Lines[0].ValueLc, second.ChainSeq, second.Lines[0].FulfilledBaseQuantity, second.Lines[0].OpenBaseQuantity));
        Assert.Equal(1250m, await BalanceAsync(s, s.Inventory));
        var more = await s.Cmds.PostReceiptAsync(t.TenantId, Ctx(s, "r3", "purchase.receive"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("R1", po.OrderId, 1, 10, "C62")]));
        Assert.True(more.Status == CommandStatus.Ok, Describe(more));   // 110 is the limit
        Assert.Equal(["ORDER.OVER_DELIVERY"], Codes(await s.Cmds.PostReceiptAsync(t.TenantId, Ctx(s, "r4", "purchase.receive"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("R1", po.OrderId, 1, 1, "C62")]))));

        // progress and the replay
        var progress = (await s.Reads.GetAsync(OrderKind.Purchase, t.TenantId, Ctx(s, "g", "read.orders"), new(po.OrderId, ["progress"]))).Value!.Progress!.Value[0];
        Assert.Equal((110m, 0m, 0m), (progress.GetProperty("fulfilled").GetDecimal(), progress.GetProperty("open").GetDecimal(), progress.GetProperty("limit").GetDecimal()));
        var replay = await s.Cmds.PostReceiptAsync(t.TenantId, Ctx(s, "r1", "purchase.receive"), new(t.CompanyId, new DateOnly(2026, 3, 10), [new("R1", po.OrderId, 1, 40, "C62")], DeliveryNoteReference: "DN-1"));
        Assert.True(replay.IdempotentReplay);
        Assert.Equal(first.DocumentId, replay.Value!.DocumentId);
        var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v", "chain.verify"), new(t.CompanyId, "LEDGER"));
        Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, Describe(verify));
    }

    [Fact]
    public async Task ASalesDeliveryIssuesTheStockAtCostAndAServiceLineMovesNoStock()
    {
        var s = await SetupAsync();
        var t = s.T;
        await ReceiveAsync(s, "r1", await PurchaseOrderAsync(s, "po", 100, 10), 100);   // 100 pieces worth 1000
        var so = await SalesOrderAsync(s, "so", GoodsLine(s, 30, 25), ServiceLine(s, 5, 400));

        var delivery = await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d1", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 12),
            [new("D1", so.OrderId, 1, 10, "C62"), new("D2", so.OrderId, 2, 2, "HUR")], CarrierReference: "DHL", TrackingReference: "TRK-9"));
        Assert.True(delivery.Status == CommandStatus.Ok, Describe(delivery));
        var d = delivery.Value!;
        Assert.Equal(("FU-2026-00002", 2L), (d.DocumentNumber, d.ChainSeq));
        Assert.Equal((10m, 100m, 1, 10m, 20m), (d.Lines[0].BaseQuantity, d.Lines[0].ValueLc, d.Lines[0].StockDocumentLineNo, d.Lines[0].FulfilledBaseQuantity, d.Lines[0].OpenBaseQuantity));
        Assert.Equal((2m, null, null, 2m, 3m), (d.Lines[1].BaseQuantity, d.Lines[1].ValueLc, d.Lines[1].StockDocumentLineNo, d.Lines[1].FulfilledBaseQuantity, d.Lines[1].OpenBaseQuantity));
        Assert.Equal(900m, await BalanceAsync(s, s.Inventory));
        Assert.Equal(100m, await BalanceAsync(s, s.Cogs));
        Assert.Equal(("ISSUE", -10m), (await t.ScalarAsync<string>($"select movement_type from core.stock_movement where tenant_id = @t and stock_document_id = '{d.StockDocumentId}'"),
            await t.ScalarAsync<decimal>($"select base_quantity from core.stock_movement where tenant_id = @t and stock_document_id = '{d.StockDocumentId}'")));
        Assert.True(await t.ScalarAsync<bool>($"select encode(detail_digest, 'hex') = '{d.RowHash}' from core.stock_document where tenant_id = @t and stock_document_id = '{d.StockDocumentId}'"));
        Assert.Equal(("DHL", "TRK-9"), (await t.ScalarAsync<string>($"select carrier_reference from core.sales_delivery where tenant_id = @t and delivery_id = '{d.DocumentId}'"),
            await t.ScalarAsync<string>($"select tracking_reference from core.sales_delivery where tenant_id = @t and delivery_id = '{d.DocumentId}'")));

        // a delivery of services only has no stock document and no journal, and its node is in the chain
        var services = await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d2", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 13), [new("D1", so.OrderId, 2, 3, "HUR")]));
        Assert.True(services.Status == CommandStatus.Ok, Describe(services));
        Assert.Equal((null, null, 3L, 5m, 0m), (services.Value!.StockDocumentId, services.Value.JournalDocumentId, services.Value.ChainSeq, services.Value.Lines[0].FulfilledBaseQuantity, services.Value.Lines[0].OpenBaseQuantity));
        Assert.Equal(services.Value.RowHash, await t.ScalarAsync<string>($"select encode(last_hash, 'hex') from core.chain_head where tenant_id = @t and company_id = '{t.CompanyId}' and chain_type = 'FULFILMENT'"));

        // the limit, the stock and the units
        Assert.Equal(["ORDER.OVER_DELIVERY"], Codes(await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d3", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 14), [new("D1", so.OrderId, 1, 21, "C62")]))));
        Assert.Equal(["INVENTORY.UNIT_CONVERSION_MISSING"], Codes(await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d4", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 14), [new("D1", so.OrderId, 1, 1, "BX")]))));
        var big = await SalesOrderAsync(s, "so2", GoodsLine(s, 500, 25));
        var short1 = await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d5", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 14), [new("D1", big.OrderId, 1, 100, "C62")]));
        Assert.Equal(["INVENTORY.INSUFFICIENT_STOCK"], Codes(short1));
        Assert.Equal("/lines/0/quantity", short1.Errors[0].Path);
        Assert.Equal(3L, await t.ScalarAsync<long>("select count(*) from core.sales_delivery where tenant_id = @t") + 1);   // nothing was written by the refused ones: 2 documents
        Assert.Equal(900m, await BalanceAsync(s, s.Inventory));

        // a pallet is 24 pieces
        var pallet = await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d6", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 14), [new("D1", so.OrderId, 1, 0.25m, "PF")]));
        Assert.Equal(6m, pallet.Value!.Lines[0].BaseQuantity);
    }

    [Fact]
    public async Task OrdersPartiesAndPermissionsAreChecked()
    {
        var s = await SetupAsync();
        var t = s.T;
        await ReceiveAsync(s, "r1", await PurchaseOrderAsync(s, "po", 50, 10), 50);
        var so = await SalesOrderAsync(s, "so", GoodsLine(s, 10, 25), GoodsLine(s, 5, 25));
        Task<CommandResult<FulfilmentResult>> Deliver(string key, params DeliveryLineInput[] lines) =>
            s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, key, "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 12), lines));

        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "p0", "sales.order"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("D1", so.OrderId, 1, 1, "C62")]))));
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await s.Cmds.PostReceiptAsync(t.TenantId, Ctx(s, "p1", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("D1", so.OrderId, 1, 1, "C62")]))));
        Assert.Equal(["CONFIG.INVALID_REFERENCE"], Codes(await Deliver("p2", new DeliveryLineInput("D1", Guid.NewGuid(), 1, 1, "C62"))));
        Assert.Equal(["CONFIG.INVALID_REFERENCE"], Codes(await Deliver("p3", new DeliveryLineInput("D1", so.OrderId, 9, 1, "C62"))));
        Assert.Equal(["SCHEMA.INVALID_VALUE"], Codes(await Deliver("p4", new DeliveryLineInput("D1", so.OrderId, 1, 0, "C62"))));
        Assert.Equal(["SCHEMA.REQUIRED_FIELD_MISSING"], Codes(await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "p5", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 12), []))));
        Assert.Equal(["SYSTEM.FISCAL_YEAR_MISSING"], Codes(await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "p6", "sales.deliver"), new(t.CompanyId, new DateOnly(2025, 6, 1), [new("D1", so.OrderId, 1, 1, "C62")]))));

        // a closed line and a cancelled order do not take a delivery, and a restricted customer does not either
        Assert.Equal(CommandStatus.Ok, (await s.Orders.CloseLineAsync(OrderKind.Sales, t.TenantId, Ctx(s, "k", "sales.order"), new(so.OrderId, 1, 2, "FULFILLED"))).Status);
        Assert.Equal(["ORDER.LINE_NOT_OPEN"], Codes(await Deliver("p7", new DeliveryLineInput("D1", so.OrderId, 2, 1, "C62"))));
        await t.ExecuteAsync("update core.business_partner set restriction_status = 'RESTRICTED' where tenant_id = @t and partner_id = @p", ("p", s.Customer));
        Assert.Equal(["MASTER.PARTNER_RESTRICTED"], Codes(await Deliver("p8", new DeliveryLineInput("D1", so.OrderId, 1, 1, "C62"))));
        await t.ExecuteAsync("update core.business_partner set restriction_status = 'NONE' where tenant_id = @t and partner_id = @p", ("p", s.Customer));
        Assert.Equal(CommandStatus.Ok, (await s.Orders.CancelAsync(OrderKind.Sales, t.TenantId, Ctx(s, "x", "sales.order"), new(so.OrderId, 2, "CUSTOMER"))).Status);
        Assert.Equal(["ORDER.ORDER_NOT_OPEN"], Codes(await Deliver("p9", new DeliveryLineInput("D1", so.OrderId, 1, 1, "C62"))));

        // one document, one customer
        var other = await PartnerAsync(t, "cust2", "ZED", true);
        var so2 = await s.Orders.CreateAsync(OrderKind.Sales, t.TenantId, Ctx(s, "so2", "sales.order"), new(
            D(("company_id", t.CompanyId), ("order_date", "2026-03-01"), ("order_currency", "DKK"), ("customer_partner_id", other)), [GoodsLine(s, 5, 25)]));
        var so3 = await SalesOrderAsync(s, "so3", GoodsLine(s, 5, 25));
        Assert.Equal(["SCHEMA.INVALID_VALUE"], Codes(await Deliver("p10", new DeliveryLineInput("D1", so2.Value!.OrderId, 1, 1, "C62"), new DeliveryLineInput("D2", so3.OrderId, 1, 1, "C62"))));
        var two = await Deliver("p11", new DeliveryLineInput("D1", so3.OrderId, 1, 1, "C62"), new DeliveryLineInput("D2", so3.OrderId, 1, 2, "C62"));
        Assert.True(two.Status == CommandStatus.Ok, Describe(two));   // two lines of one order line add up
        Assert.Equal(["ORDER.OVER_DELIVERY"], Codes(await Deliver("p12", new DeliveryLineInput("D1", so3.OrderId, 1, 3, "C62"), new DeliveryLineInput("D2", so3.OrderId, 1, 2, "C62"))));   // 3 + 2 on 2 open
    }

    [Fact]
    public async Task TheOrderRulesThatNeedProgressAreEnforcedOnceSomethingIsDelivered()
    {
        var s = await SetupAsync();
        var t = s.T;
        await ReceiveAsync(s, "r1", await PurchaseOrderAsync(s, "po", 100, 10), 100);
        var so = await SalesOrderAsync(s, "so", GoodsLine(s, 20, 25), GoodsLine(s, 8, 25));
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d1", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("D1", so.OrderId, 1, 12, "C62")]))).Status);
        CommandContext Sales(string key) => Ctx(s, key, "sales.order");

        // the quantity cannot fall below what is delivered, the warehouse is fixed after the first delivery, and a line with a delivery is short-closed, not cancelled
        Assert.Equal(["ORDER.QUANTITY_BELOW_PROGRESS"], Codes(await s.Orders.ChangeAsync(OrderKind.Sales, t.TenantId, Sales("c1"), new(so.OrderId, 1, null, [new(1, D(("quantity", 11)))]))));
        var wh2 = await MasterAsync(t, "warehouses", "wh2", D(("company_id", t.CompanyId), ("code", "AUX"), ("name", "Aux"), ("country_code", "DK")));
        Assert.Equal(["ORDER.LINE_HAS_PROGRESS"], Codes(await s.Orders.ChangeAsync(OrderKind.Sales, t.TenantId, Sales("c2"), new(so.OrderId, 1, null, [new(1, D(("warehouse_id", wh2)))]))));
        Assert.Equal(CommandStatus.Ok, (await s.Orders.ChangeAsync(OrderKind.Sales, t.TenantId, Sales("c3"), new(so.OrderId, 1, null, [new(1, D(("quantity", 12)))]))).Status);   // down to what is delivered
        Assert.Equal(CommandStatus.Ok, (await s.Orders.ChangeAsync(OrderKind.Sales, t.TenantId, Sales("c4"), new(so.OrderId, 2, null, [new(2, D(("warehouse_id", wh2)))]))).Status);   // line 2 has no delivery
        Assert.Equal(["ORDER.LINE_HAS_PROGRESS"], Codes(await s.Orders.CancelAsync(OrderKind.Sales, t.TenantId, Sales("c5"), new(so.OrderId, 3, "CUSTOMER", 1))));
        Assert.Equal(["ORDER.LINE_HAS_PROGRESS"], Codes(await s.Orders.CancelAsync(OrderKind.Sales, t.TenantId, Sales("c6"), new(so.OrderId, 3, "CUSTOMER"))));   // the whole order has a line with a delivery
        var closed = await s.Orders.CloseLineAsync(OrderKind.Sales, t.TenantId, Sales("c7"), new(so.OrderId, 3, 1, "FULFILLED"));
        Assert.Equal(CommandStatus.Ok, closed.Status);
        // the closed line takes no more, and its open quantity is zero
        Assert.Equal(["ORDER.LINE_NOT_OPEN"], Codes(await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d2", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 13), [new("D1", so.OrderId, 1, 1, "C62")]))));
        var progress = (await s.Reads.GetAsync(OrderKind.Sales, t.TenantId, Ctx(s, "g", "read.orders"), new(so.OrderId, ["progress"]))).Value!.Progress!.Value;
        Assert.Equal((12m, 0m, "CLOSED"), (progress[0].GetProperty("fulfilled").GetDecimal(), progress[0].GetProperty("open").GetDecimal(), progress[0].GetProperty("line_status").GetString()));
        Assert.Equal((0m, 8m), (progress[1].GetProperty("fulfilled").GetDecimal(), progress[1].GetProperty("open").GetDecimal()));

        // the documents are frozen and nothing is deleted
        await Assert.ThrowsAnyAsync<Exception>(() => t.ExecuteAsync("update core.sales_delivery_line set base_quantity = 1 where tenant_id = @t"));
        await Assert.ThrowsAnyAsync<Exception>(() => t.ExecuteAsync("update core.sales_delivery set delivery_date = date '2026-01-01' where tenant_id = @t"));
        await Assert.ThrowsAnyAsync<Exception>(() => t.ExecuteAsync("delete from core.sales_delivery where tenant_id = @t"));
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.sales_delivery where tenant_id = @t"));
    }

    // ---- reversal (F-IMPL-52): stock-documents:reverse, sales-deliveries:reverse, purchase-receipts:reverse

    private static CommandContext Stock(S s, string key, params string[] more) => s.T.Context(key, more.Length == 0 ? ["stock.post", "stock.reverse"] : more);

    private static async Task<StockDocumentResult> StockPostAsync(S s, string key, string type, decimal qty, decimal? price, string date = "2026-03-10")
    {
        var r = await new StockCommands(s.T.App).PostAsync(s.T.TenantId, Stock(s, key, "stock.post"), new(s.T.CompanyId, type, DateOnly.Parse(date), DateOnly.Parse(date),
            [new("L1", s.Item, s.Warehouse, qty, "C62", UnitPrice: price)], type == "RECEIPT" && price is null ? "OPENING" : null));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        return r.Value!;
    }

    private static Task<CommandResult<StockDocumentResult>> StockReverseAsync(S s, string key, Guid id, string reason = "CORRECTION", DateOnly? date = null, params string[] permissions) =>
        new StockCommands(s.T.App).ReverseAsync(s.T.TenantId, Stock(s, key, permissions), new(s.T.CompanyId, id, reason, date));

    [Fact]
    public async Task AStockDocumentIsReversedAtItsOriginalValueAndItsGrIrOpenItemIsCleared()
    {
        var s = await SetupAsync();
        var t = s.T;
        var receipt = await StockPostAsync(s, "r1", "RECEIPT", 100, 10m);
        Assert.Equal((1000m, -1000m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr)));
        var rev = await StockReverseAsync(s, "rev1", receipt.StockDocumentId);
        Assert.True(rev.Status == CommandStatus.Ok, Describe(rev));
        var m = rev.Value!;
        Assert.Equal(("STOCK_REVERSAL", "SD-2026-00002", 2L), (m.DocumentType, m.DocumentNumber, m.ChainSeq));
        var move = Assert.Single(m.Movements);
        Assert.Equal(("RECEIPT", -100m, -1000m, 0m, 0m), (move.MovementType, move.BaseQuantity, move.ValueLc, move.CostQtyAfter, move.CostValueAfterLc));
        Assert.Equal((0m, 0m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr)));

        // the original: status, link, the mirror link of the movement; the journal mirror with its reason and the cleared GR/IR items
        Assert.Equal(("reversed", m.StockDocumentId), (await t.ScalarAsync<string>($"select status from core.stock_document where tenant_id = @t and stock_document_id = '{receipt.StockDocumentId}'"),
            await t.ScalarAsync<Guid>($"select reversed_by_stock_document_id from core.stock_document where tenant_id = @t and stock_document_id = '{receipt.StockDocumentId}'")));
        Assert.Equal((receipt.StockDocumentId, "CORRECTION", 1), (await t.ScalarAsync<Guid>($"select reversal_of_stock_document_id from core.stock_document where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"),
            await t.ScalarAsync<string>($"select reason_code from core.stock_document where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"),
            await t.ScalarAsync<int>($"select reversal_of_line_no from core.stock_movement where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'")));
        Assert.Equal(("reversed", "STOCK_REVERSAL", "STOCK"), (await t.ScalarAsync<string>($"select status from core.journal_document where tenant_id = @t and document_id = '{receipt.JournalDocumentId}'"),
            await t.ScalarAsync<string>($"select document_type from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'"),
            await t.ScalarAsync<string>($"select origin from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'")));
        Assert.Equal(2L, await t.ScalarAsync<long>($"select count(*) from core.journal_line_open_item where tenant_id = @t and clearing_status = 'CLEARED' and document_id in ('{receipt.JournalDocumentId}', '{m.JournalDocumentId}')"));
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.clearing where tenant_id = @t and clearing_method = 'REVERSAL'"));
        Assert.True(await t.ScalarAsync<bool>($"select detail_digest is null from core.stock_document where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"));
        Assert.Equal(m.RowHash, await t.ScalarAsync<string>($"select encode(last_hash, 'hex') from core.chain_head where tenant_id = @t and company_id = '{t.CompanyId}' and chain_type = 'STOCK'"));

        // twice, the mirror itself, the replay, the journal through the other command
        Assert.Equal(["REVERSAL.ALREADY_REVERSED"], Codes(await StockReverseAsync(s, "rev2", receipt.StockDocumentId)));
        Assert.Equal(["REVERSAL.TYPE_NOT_REVERSIBLE"], Codes(await StockReverseAsync(s, "rev3", m.StockDocumentId)));
        var replay = await StockReverseAsync(s, "rev1", receipt.StockDocumentId);
        Assert.True(replay.IdempotentReplay);
        Assert.Equal(m.StockDocumentId, replay.Value!.StockDocumentId);
        Assert.Equal(["REVERSAL.TYPE_NOT_REVERSIBLE"], Codes(await new DocumentReverser(t.App).ReverseAsync(t.TenantId, t.Context("jr", "journal.reverse"), new(m.JournalDocumentId!.Value, null, "CORRECTION", null))));
        foreach (string chain in new[] { "LEDGER", "CLEARING", "STOCK" })
        {
            var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify) + " " + string.Join("; ", verify.Value?.Breaks.Select(p => p.Code + " seq " + p.ChainSeq + " " + p.Detail) ?? []));
        }
    }

    [Fact]
    public async Task AReceiptThatIsConsumedCannotBeReversedAndAnIssueReturnsAtItsOwnValue()
    {
        var s = await SetupAsync();
        await StockPostAsync(s, "r1", "RECEIPT", 100, 10m);   // 100 for 1000
        var second = await StockPostAsync(s, "r2", "RECEIPT", 100, 20m, "2026-03-11");   // 200 pieces for 3000, average 15
        var issue = await StockPostAsync(s, "i1", "ISSUE", 40, null, "2026-03-12");   // 40 at 15 = 600
        Assert.Equal(2400m, await BalanceAsync(s, s.Inventory));
        var consumed = await StockPostAsync(s, "i2", "ISSUE", 150, null, "2026-03-13");   // 10 are left, worth 150
        long documents = await s.T.ScalarAsync<long>("select count(*) from core.stock_document where tenant_id = @t");
        Assert.Equal(["INVENTORY.RECEIPT_CONSUMED"], Codes(await StockReverseAsync(s, "x1", second.StockDocumentId)));
        Assert.Equal(documents, await s.T.ScalarAsync<long>("select count(*) from core.stock_document where tenant_id = @t"));   // nothing was written by the refused reversal

        // the issues are reversed at their original values: the stock and the value are back, and then the receipt is reversible
        Assert.Equal(CommandStatus.Ok, (await StockReverseAsync(s, "x2", consumed.StockDocumentId)).Status);
        Assert.Equal(CommandStatus.Ok, (await StockReverseAsync(s, "x3", issue.StockDocumentId)).Status);
        Assert.Equal(3000m, await BalanceAsync(s, s.Inventory));
        var undo = await StockReverseAsync(s, "x4", second.StockDocumentId);
        Assert.True(undo.Status == CommandStatus.Ok, Describe(undo));
        Assert.Equal((100m, 1000m), (undo.Value!.Movements[0].CostQtyAfter, undo.Value.Movements[0].CostValueAfterLc));
        Assert.Equal(1000m, await BalanceAsync(s, s.Inventory));

        // the reasons and the permission
        Assert.Equal(["REVERSAL.REASON_REQUIRED"], Codes(await StockReverseAsync(s, "y1", second.StockDocumentId, "")));
        Assert.Equal(["REVERSAL.REASON_NOT_ALLOWED"], Codes(await StockReverseAsync(s, "y2", second.StockDocumentId, "RETURN")));
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await StockReverseAsync(s, "y3", second.StockDocumentId, "CORRECTION", null, "stock.post")));
        Assert.Equal(["REVERSAL.NOT_FOUND"], Codes(await StockReverseAsync(s, "y4", Guid.NewGuid())));
    }

    [Fact]
    public async Task ADeliveryIsReversedWithItsStockDocumentAndJournalAndTheOrderIsOpenAgain()
    {
        var s = await SetupAsync();
        var t = s.T;
        await ReceiveAsync(s, "r1", await PurchaseOrderAsync(s, "po", 100, 10), 100);
        var so = await SalesOrderAsync(s, "so", GoodsLine(s, 30, 25), ServiceLine(s, 5, 400));
        var delivery = (await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d1", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 12),
            [new("D1", so.OrderId, 1, 10, "C62"), new("D2", so.OrderId, 2, 2, "HUR")], CarrierReference: "DHL", TrackingReference: "TRK-9"))).Value!;
        Assert.Equal(900m, await BalanceAsync(s, s.Inventory));

        // a delivery is not reversed through the stock command nor through the journal command
        Assert.Equal(["REVERSAL.TYPE_NOT_REVERSIBLE"], Codes(await StockReverseAsync(s, "z1", delivery.StockDocumentId!.Value)));
        Assert.Equal(["REVERSAL.TYPE_NOT_REVERSIBLE"], Codes(await new DocumentReverser(t.App).ReverseAsync(t.TenantId, t.Context("jr", "journal.reverse"), new(delivery.JournalDocumentId!.Value, null, "CORRECTION", null))));

        var r = await s.Cmds.ReverseDeliveryAsync(t.TenantId, Ctx(s, "dr", "sales.deliver"), new(t.CompanyId, delivery.DocumentId, "CORRECTION"));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        var m = r.Value!;
        Assert.Equal(("FU-2026-00003", 3L), (m.DocumentNumber, m.ChainSeq));
        Assert.Equal((-10m, -100m, 1, 0m, 30m), (m.Lines[0].BaseQuantity, m.Lines[0].ValueLc, m.Lines[0].StockDocumentLineNo, m.Lines[0].FulfilledBaseQuantity, m.Lines[0].OpenBaseQuantity));
        Assert.Equal((-2m, null, 0m, 5m), (m.Lines[1].BaseQuantity, m.Lines[1].ValueLc, m.Lines[1].FulfilledBaseQuantity, m.Lines[1].OpenBaseQuantity));
        Assert.Equal((1000m, 0m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.Cogs)));
        Assert.Equal(("reversed", delivery.DocumentId, "CORRECTION", "DHL"), (
            await t.ScalarAsync<string>($"select status from core.sales_delivery where tenant_id = @t and delivery_id = '{delivery.DocumentId}'"),
            await t.ScalarAsync<Guid>($"select reversal_of_delivery_id from core.sales_delivery where tenant_id = @t and delivery_id = '{m.DocumentId}'"),
            await t.ScalarAsync<string>($"select reason_code from core.sales_delivery where tenant_id = @t and delivery_id = '{m.DocumentId}'"),
            await t.ScalarAsync<string>($"select carrier_reference from core.sales_delivery where tenant_id = @t and delivery_id = '{m.DocumentId}'")));
        Assert.True(await t.ScalarAsync<bool>($"select encode(detail_digest, 'hex') = '{m.RowHash}' from core.stock_document where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"));
        Assert.Equal(("STOCK_REVERSAL", "sales-deliveries:reverse", "reversed"), (
            await t.ScalarAsync<string>($"select document_type from core.stock_document where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"),
            await t.ScalarAsync<string>($"select command_name from core.stock_document where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"),
            await t.ScalarAsync<string>($"select status from core.stock_document where tenant_id = @t and stock_document_id = '{delivery.StockDocumentId}'")));
        Assert.Equal(m.RowHash, await t.ScalarAsync<string>($"select encode(last_hash, 'hex') from core.chain_head where tenant_id = @t and company_id = '{t.CompanyId}' and chain_type = 'FULFILMENT'"));

        // the order is open again, the whole quantity can be delivered, and the reversal cannot be repeated or reversed
        Assert.Equal(["REVERSAL.ALREADY_REVERSED"], Codes(await s.Cmds.ReverseDeliveryAsync(t.TenantId, Ctx(s, "dr2", "sales.deliver"), new(t.CompanyId, delivery.DocumentId, "CORRECTION"))));
        Assert.Equal(["REVERSAL.TYPE_NOT_REVERSIBLE"], Codes(await s.Cmds.ReverseDeliveryAsync(t.TenantId, Ctx(s, "dr3", "sales.deliver"), new(t.CompanyId, m.DocumentId, "CORRECTION"))));
        var again = await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d2", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 14), [new("D1", so.OrderId, 1, 30, "C62")]));
        Assert.True(again.Status == CommandStatus.Ok, Describe(again));
        var replay = await s.Cmds.ReverseDeliveryAsync(t.TenantId, Ctx(s, "dr", "sales.deliver"), new(t.CompanyId, delivery.DocumentId, "CORRECTION"));
        Assert.True(replay.IdempotentReplay);
        Assert.Equal(m.DocumentId, replay.Value!.DocumentId);
        Assert.Equal(["REVERSAL.NOT_FOUND"], Codes(await s.Cmds.ReverseDeliveryAsync(t.TenantId, Ctx(s, "dr4", "sales.deliver"), new(t.CompanyId, Guid.NewGuid(), "ERROR"))));
        Assert.Equal(["REVERSAL.REASON_NOT_ALLOWED"], Codes(await s.Cmds.ReverseDeliveryAsync(t.TenantId, Ctx(s, "dr5", "sales.deliver"), new(t.CompanyId, again.Value!.DocumentId, "RETURN"))));
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await s.Cmds.ReverseDeliveryAsync(t.TenantId, Ctx(s, "dr6", "purchase.receive"), new(t.CompanyId, again.Value.DocumentId, "ERROR"))));
        var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v", "chain.verify"), new(t.CompanyId, "LEDGER"));
        Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, Describe(verify));
    }

    [Fact]
    public async Task AReceiptIsReversedWithItsGrIrAndAConsumedReceiptIsRefused()
    {
        var s = await SetupAsync();
        var t = s.T;
        var po = await PurchaseOrderAsync(s, "po", 100, 12.5m);
        var receipt = await ReceiveAsync(s, "r1", po, 40);
        Assert.Equal((500m, -500m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr)));

        var r = await s.Cmds.ReverseReceiptAsync(t.TenantId, Ctx(s, "rr", "purchase.receive"), new(t.CompanyId, receipt.DocumentId, "ERROR", new DateOnly(2026, 3, 11)));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        var m = r.Value!;
        Assert.Equal((-40m, -500m, 0m, 100m), (m.Lines[0].BaseQuantity, m.Lines[0].ValueLc, m.Lines[0].FulfilledBaseQuantity, m.Lines[0].OpenBaseQuantity));
        Assert.Equal((0m, 0m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr)));
        Assert.Equal(("2026-03-11", "reversed", "purchase-receipts:reverse"), (
            await t.ScalarAsync<string>($"select receipt_date::text from core.purchase_receipt where tenant_id = @t and receipt_id = '{m.DocumentId}'"),
            await t.ScalarAsync<string>($"select status from core.purchase_receipt where tenant_id = @t and receipt_id = '{receipt.DocumentId}'"),
            await t.ScalarAsync<string>($"select command_name from core.stock_document where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'")));
        Assert.Equal(2L, await t.ScalarAsync<long>($"select count(*) from core.journal_line_open_item where tenant_id = @t and clearing_status = 'CLEARED' and document_id in ('{receipt.JournalDocumentId}', '{m.JournalDocumentId}')"));
        Assert.Equal(("DN-1", 12.5m), (await t.ScalarAsync<string>($"select delivery_note_reference from core.purchase_receipt where tenant_id = @t and receipt_id = '{m.DocumentId}'"),
            await t.ScalarAsync<decimal>($"select unit_price from core.purchase_receipt_line where tenant_id = @t and receipt_id = '{m.DocumentId}'")));

        // a receipt whose goods are gone is refused with nothing written
        var second = await ReceiveAsync(s, "r2", po, 60, "2026-03-12");
        var sold = await SalesOrderAsync(s, "so", GoodsLine(s, 50, 25));
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d1", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 13), [new("D1", sold.OrderId, 1, 50, "C62")]))).Status);
        long before = await t.ScalarAsync<long>("select count(*) from core.purchase_receipt where tenant_id = @t");
        var refused = await s.Cmds.ReverseReceiptAsync(t.TenantId, Ctx(s, "rr2", "purchase.receive"), new(t.CompanyId, second.DocumentId, "CORRECTION"));
        Assert.Equal(["INVENTORY.RECEIPT_CONSUMED"], Codes(refused));
        Assert.Equal(before, await t.ScalarAsync<long>("select count(*) from core.purchase_receipt where tenant_id = @t"));
        Assert.Equal("posted", await t.ScalarAsync<string>($"select status from core.purchase_receipt where tenant_id = @t and receipt_id = '{second.DocumentId}'"));
    }

    // ---- returns (F-IMPL-53): sales-returns:post and purchase-returns:post

    [Fact]
    public async Task ASalesReturnTakesTheGoodsBackAtTheOriginalCostAndIsLimitedByTheDeliveredQuantity()
    {
        var s = await SetupAsync();
        var t = s.T;
        var returns = new ReturnCommands(t.App);
        await ReceiveAsync(s, "r1", await PurchaseOrderAsync(s, "po", 100, 10), 100);   // 100 for 1000
        var so = await SalesOrderAsync(s, "so", GoodsLine(s, 30, 25));
        var delivery = (await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d1", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("D1", so.OrderId, 1, 30, "C62")]))).Value!;
        await ReceiveAsync(s, "r2", await PurchaseOrderAsync(s, "po2", 50, 20), 50, "2026-03-13");   // the average moves to 1000 - 300 + 1000 = 1700 for 120
        Assert.Equal(1700m, await BalanceAsync(s, s.Inventory) - 0m);

        Task<CommandResult<FulfilmentResult>> Return(string key, decimal qty, string? disposition = null, string permission = "sales.return") =>
            returns.PostSalesReturnAsync(t.TenantId, Ctx(s, key, permission), new(t.CompanyId, new DateOnly(2026, 3, 14), [new("R1", delivery.DocumentId, 1, qty, "C62", "DAMAGED", disposition)], "RMA-1"));

        var first = await Return("ret1", 10);
        Assert.True(first.Status == CommandStatus.Ok, Describe(first));
        var m = first.Value!;
        Assert.Equal(("FU-2026-00004", 4L), (m.DocumentNumber, m.ChainSeq));
        Assert.Equal((10m, 100m, 1, 10m, 20m), (m.Lines[0].BaseQuantity, m.Lines[0].ValueLc, m.Lines[0].StockDocumentLineNo, m.Lines[0].FulfilledBaseQuantity, m.Lines[0].OpenBaseQuantity));
        // the original cost of 10 per piece, not the average of the moment
        Assert.Equal((1800m, 200m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.Cogs)));
        Assert.Equal(("STOCK_RETURN", "RETURN_IN", 10m, "sales-returns:post"), (
            await t.ScalarAsync<string>($"select document_type from core.stock_document where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"),
            await t.ScalarAsync<string>($"select movement_type from core.stock_movement where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"),
            await t.ScalarAsync<decimal>($"select base_quantity from core.stock_movement where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"),
            await t.ScalarAsync<string>($"select command_name from core.stock_document where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'")));
        Assert.Equal(delivery.StockDocumentId, await t.ScalarAsync<Guid>($"select valuation_ref_document_id from core.stock_movement where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"));
        Assert.True(await t.ScalarAsync<bool>($"select encode(detail_digest, 'hex') = '{m.RowHash}' from core.stock_document where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"));
        Assert.Equal(m.RowHash, await t.ScalarAsync<string>($"select encode(last_hash, 'hex') from core.chain_head where tenant_id = @t and company_id = '{t.CompanyId}' and chain_type = 'FULFILMENT'"));

        // the returned quantity shows in the progress, the delivery cannot be reversed while the return stands, the rest comes back at the rest of the cost
        var progress = (await s.Reads.GetAsync(OrderKind.Sales, t.TenantId, Ctx(s, "g", "read.orders"), new(so.OrderId, ["progress"]))).Value!.Progress!.Value[0];
        Assert.Equal((30m, 10m), (progress.GetProperty("fulfilled").GetDecimal(), progress.GetProperty("returned").GetDecimal()));
        Assert.Equal(["ORDER.DELIVERY_RETURNED"], Codes(await s.Cmds.ReverseDeliveryAsync(t.TenantId, Ctx(s, "dr", "sales.deliver"), new(t.CompanyId, delivery.DocumentId, "CORRECTION"))));
        Assert.Equal(["ORDER.RETURN_EXCEEDS_DELIVERED"], Codes(await Return("ret2", 21)));
        var rest = await Return("ret3", 20);
        Assert.True(rest.Status == CommandStatus.Ok, Describe(rest));
        Assert.Equal((200m, 0m, 0m), (rest.Value!.Lines[0].ValueLc, rest.Value.Lines[0].OpenBaseQuantity, await BalanceAsync(s, s.Cogs)));
        Assert.Equal(["ORDER.RETURN_EXCEEDS_DELIVERED"], Codes(await Return("ret4", 1)));

        // the checks of the request
        Assert.Equal(["LIMIT.RETURN_DISPOSITION_NOT_BUILT"], Codes(await Return("ret5", 1, "SCRAP")));
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await Return("ret6", 1, null, "sales.deliver")));
        Assert.Equal(["CONFIG.INVALID_REFERENCE"], Codes(await returns.PostSalesReturnAsync(t.TenantId, Ctx(s, "ret7", "sales.return"), new(t.CompanyId, new DateOnly(2026, 3, 14), [new("R1", delivery.DocumentId, 9, 1, "C62", "X")]))));
        Assert.Equal(["SCHEMA.INVALID_VALUE"], Codes(await returns.PostSalesReturnAsync(t.TenantId, Ctx(s, "ret8", "sales.return"), new(t.CompanyId, new DateOnly(2026, 3, 14), [new("R1", delivery.DocumentId, 1, 0, "C62", "X")]))));
        var replay = await returns.PostSalesReturnAsync(t.TenantId, Ctx(s, "ret1", "sales.return"), new(t.CompanyId, new DateOnly(2026, 3, 14), [new("R1", delivery.DocumentId, 1, 10, "C62", "DAMAGED")], "RMA-1"));
        Assert.True(replay.IdempotentReplay);
        Assert.Equal(m.DocumentId, replay.Value!.DocumentId);
        var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v", "chain.verify"), new(t.CompanyId, "LEDGER"));
        Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, Describe(verify));
    }

    [Fact]
    public async Task ASalesReturnOfQuarantineOrBlockedGoodsPutsThemBackWithThatStatusAndIsReversedWithIt()
    {
        var s = await SetupAsync();
        var t = s.T;
        var returns = new ReturnCommands(t.App);
        await ReceiveAsync(s, "r1", await PurchaseOrderAsync(s, "po", 100, 10), 100);
        var so = await SalesOrderAsync(s, "so", GoodsLine(s, 30, 25));
        var delivery = (await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d1", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("D1", so.OrderId, 1, 30, "C62")]))).Value!;
        Task<CommandResult<FulfilmentResult>> Return(string key, decimal qty, string? disposition) =>
            returns.PostSalesReturnAsync(t.TenantId, Ctx(s, key, "sales.return"), new(t.CompanyId, new DateOnly(2026, 3, 14), [new("R1", delivery.DocumentId, 1, qty, "C62", "DAMAGED", disposition)], "RMA-1"));

        var quarantine = await Return("q1", 10, "QUARANTINE");
        Assert.True(quarantine.Status == CommandStatus.Ok, Describe(quarantine));
        var blocked = await Return("q2", 5, "BLOCKED");
        Assert.True(blocked.Status == CommandStatus.Ok, Describe(blocked));
        // valued at the original cost like any return: the cost of goods sold is reversed, the inventory comes back
        Assert.Equal((100m + 50m, 300m - 150m), (await BalanceAsync(s, s.Inventory) - 700m, await BalanceAsync(s, s.Cogs)));
        // the stock came back with the status of the disposition, on the movement, the return line and the return document line
        Assert.Equal(("QUARANTINE", "QUARANTINE", "QUARANTINE"), (
            await t.ScalarAsync<string>($"select stock_status from core.stock_movement where tenant_id = @t and stock_document_id = '{quarantine.Value!.StockDocumentId}'"),
            await t.ScalarAsync<string>($"select stock_status from core.sales_return_line where tenant_id = @t and return_id = '{quarantine.Value.DocumentId}'"),
            await t.ScalarAsync<string>($"select disposition from core.sales_return_line where tenant_id = @t and return_id = '{quarantine.Value.DocumentId}'")));
        Assert.Equal("BLOCKED", await t.ScalarAsync<string>($"select stock_status from core.stock_movement where tenant_id = @t and stock_document_id = '{blocked.Value!.StockDocumentId}'"));
        // not deliverable: the available stock is what was left plus nothing of the returned
        Assert.Equal(70m, await t.ScalarAsync<decimal>("select coalesce(sum(base_quantity), 0) from core.stock_movement where tenant_id = @t and stock_status = 'AVAILABLE'"));
        Assert.Equal(15m, await t.ScalarAsync<decimal>("select coalesce(sum(base_quantity), 0) from core.stock_movement where tenant_id = @t and stock_status <> 'AVAILABLE'"));

        // an unknown disposition is refused (a purchase return has none: the goods leave)
        Assert.Equal(["LIMIT.RETURN_DISPOSITION_NOT_BUILT"], Codes(await Return("q3", 1, "WHATEVER")));

        // the reversal mirrors the status
        var rev = await returns.ReverseSalesReturnAsync(t.TenantId, Ctx(s, "qr", "sales.return"), new(t.CompanyId, quarantine.Value.DocumentId, "CORRECTION"));
        Assert.True(rev.Status == CommandStatus.Ok, Describe(rev));
        Assert.Equal(0m, await t.ScalarAsync<decimal>("select coalesce(sum(base_quantity), 0) from core.stock_movement where tenant_id = @t and stock_status = 'QUARANTINE'"));
        Assert.Equal("QUARANTINE", await t.ScalarAsync<string>($"select stock_status from core.sales_return_line where tenant_id = @t and return_id = '{rev.Value!.DocumentId}'"));
        var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v", "chain.verify"), new(t.CompanyId, "LEDGER"));
        Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, Describe(verify));
        foreach (string chain in new[] { "STOCK", "FULFILMENT" })
        {
            var v = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(v.Status == CommandStatus.Ok && v.Value!.Ok, chain + " " + Describe(v));
        }
    }

    [Fact]
    public async Task APurchaseReturnTakesTheGoodsOutAtTheReceiptValueAndAConsumedReceiptCannotBeReturned()
    {
        var s = await SetupAsync();
        var t = s.T;
        var returns = new ReturnCommands(t.App);
        var po = await PurchaseOrderAsync(s, "po", 100, 12.5m);
        var receipt = await ReceiveAsync(s, "r1", po, 40);   // 40 for 500
        await ReceiveAsync(s, "r2", await PurchaseOrderAsync(s, "po2", 40, 20), 40, "2026-03-11");   // 40 for 800
        Task<CommandResult<FulfilmentResult>> Return(string key, decimal qty) =>
            returns.PostPurchaseReturnAsync(t.TenantId, Ctx(s, key, "purchase.return"), new(t.CompanyId, new DateOnly(2026, 3, 14), [new("R1", receipt.DocumentId, 1, qty, "C62", "WRONG_ITEM")]));

        var first = await Return("pr1", 10);
        Assert.True(first.Status == CommandStatus.Ok, Describe(first));
        var m = first.Value!;
        Assert.Equal((10m, 125m, 10m, 30m), (m.Lines[0].BaseQuantity, m.Lines[0].ValueLc, m.Lines[0].FulfilledBaseQuantity, m.Lines[0].OpenBaseQuantity));
        Assert.Equal((1175m, -1300m + 125m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr)));   // 500 + 800 - 125; GR/IR credits 1300 less the debit of 125
        Assert.Equal(("RETURN_OUT", -10m, -125m), (
            await t.ScalarAsync<string>($"select movement_type from core.stock_movement where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"),
            await t.ScalarAsync<decimal>($"select base_quantity from core.stock_movement where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"),
            await t.ScalarAsync<decimal>($"select value_lc from core.stock_movement where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'")));
        Assert.True(await t.ScalarAsync<bool>($"select encode(detail_digest, 'hex') = '{m.RowHash}' from core.stock_document where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"));
        Assert.Equal(["ORDER.RECEIPT_RETURNED"], Codes(await s.Cmds.ReverseReceiptAsync(t.TenantId, Ctx(s, "rr", "purchase.receive"), new(t.CompanyId, receipt.DocumentId, "CORRECTION"))));
        Assert.Equal(["ORDER.RETURN_EXCEEDS_DELIVERED"], Codes(await Return("pr2", 31)));

        // the goods are sold: 70 of the 70 in stock go, so what the receipt brought is gone
        var so = await SalesOrderAsync(s, "so", GoodsLine(s, 70, 25));
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d1", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 13), [new("D1", so.OrderId, 1, 70, "C62")]))).Status);
        long before = await t.ScalarAsync<long>("select count(*) from core.purchase_return where tenant_id = @t");
        Assert.Equal(["INVENTORY.RECEIPT_CONSUMED"], Codes(await Return("pr3", 5)));
        Assert.Equal(before, await t.ScalarAsync<long>("select count(*) from core.purchase_return where tenant_id = @t"));
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await returns.PostPurchaseReturnAsync(t.TenantId, Ctx(s, "pr4", "sales.return"), new(t.CompanyId, new DateOnly(2026, 3, 14), [new("R1", receipt.DocumentId, 1, 1, "C62", "X")]))));
    }

    // ---- sales invoices (F-IMPL-55): sales-invoices:create

    private sealed record Inv(Guid Revenue, Guid Receivable, Guid Vat, Guid Code);

    /// <summary>The receivable control account, a revenue account that needs a tax code, a VAT registration with a code of 25 per cent and the rule for DK to DK, the determinations (the series of AR_INVOICE is the one of the test tenant).</summary>
    private static async Task<Inv> InvoiceSetupAsync(S s)
    {
        var t = s.T;
        Guid revenue = Guid.NewGuid(), receivable = Guid.NewGuid(), vat = Guid.NewGuid();
        await t.ExecuteAsync(
            "insert into core.gl_account (tenant_id, company_id, account_id, account_no, name, account_type, tax_code_rule, open_item_mode) values " +
            "(@t, @c, @rev, 'INV-REV', 'Revenue', 'REVENUE', 'MANDATORY', 'NONE'), (@t, @c, @ar, 'INV-AR', 'Receivables', 'ASSET', 'FORBIDDEN', 'CONTROL'), (@t, @c, @vat, 'INV-VAT', 'VAT payable', 'LIABILITY', 'FORBIDDEN', 'NONE')",
            ("rev", revenue), ("ar", receivable), ("vat", vat));
        var det = new AccountDeterminationCommands(t.App);
        foreach (var (role, account) in new[] { ("REVENUE", revenue), ("AR_CONTROL", receivable) })
            Assert.Equal(CommandStatus.Ok, (await det.CreateAsync(t.TenantId, t.Context("det-" + role, "write.config"), new(t.CompanyId, D(("role_code", role), ("valid_from", "2026-01-01"), ("priority", 1), ("account_id", account))))).Status);
        var tax = new TaxCommands(t.App);
        var reg = await tax.CreateRegistrationAsync(t.TenantId, t.Context("w-reg", "write.config"), new(D(("company_id", t.CompanyId), ("country_code", "DK"), ("vat_id", "DK12345678"), ("scheme", "STANDARD"),
            ("filing_frequency", "QUARTERLY"), ("correction_method", "ADJUST_NEXT"), ("return_currency", "DKK"), ("valid_from", "2026-01-01"))));
        Assert.True(reg.Status == CommandStatus.Ok, Describe(reg));
        var code = await tax.CreateCodeAsync(t.TenantId, t.Context("w-c", "write.config"), new(D(("company_id", t.CompanyId), ("code", "U25"), ("description", "U25"), ("tax_type", "OUTPUT"), ("vat_registration_id", reg.Value!.EntityId))));
        Assert.True(code.Status == CommandStatus.Ok, Describe(code));
        var version = await tax.CreateVersionAsync(t.TenantId, t.Context("w-v", "write.config"), new(code.Value!.EntityId, D(("valid_from", "2026-01-01"), ("vat_account_id", vat), ("rate", 25m)), []));
        Assert.True(version.Status == CommandStatus.Ok, Describe(version));
        var rule = await new TaxDeterminationCommands(t.App).CreateRuleAsync(t.TenantId, t.Context("w-r", "write.config"), new(t.CompanyId,
            D(("valid_from", "2026-01-01"), ("priority", 10), ("tax_code_id", code.Value.EntityId), ("origin_country", "DK"), ("destination_country", "SE")), []));
        Assert.True(rule.Status == CommandStatus.Ok, Describe(rule));
        var rule2 = await new TaxDeterminationCommands(t.App).CreateRuleAsync(t.TenantId, t.Context("w-r2", "write.config"), new(t.CompanyId,
            D(("valid_from", "2026-01-01"), ("priority", 10), ("tax_code_id", code.Value.EntityId), ("origin_country", "DK"), ("destination_country", "DK")), []));
        Assert.True(rule2.Status == CommandStatus.Ok, Describe(rule2));
        return new Inv(revenue, receivable, vat, code.Value.EntityId);
    }

    private static Task<CommandResult<SalesInvoiceResult>> Invoice(S s, string key, params SalesInvoiceLineInput[] lines) =>
        new SalesInvoiceCommands(s.T.App).CreateAsync(s.T.TenantId, Ctx(s, key, "sales.invoice"), new(s.T.CompanyId, new DateOnly(2026, 3, 20), lines, SourceDocumentRef: "INV-REF"));


    [Fact]
    public async Task TheEinvoiceDatasetGivesTheBusinessTermsOfAnInvoiceAndItsCreditNoteAndLogsThePersonalFieldsRead()
    {
        var s = await SetupAsync();
        var t = s.T;
        var inv = await InvoiceSetupAsync(s);
        await t.ExecuteAsync("update core.company set electronic_address = '5790000435975', electronic_address_scheme = '0088', legal_registration_id = '12345678', legal_registration_scheme = '0184', address_line_1 = 'Vesterbrogade 1', postal_code = '1620', city = 'Copenhagen' where tenant_id = @t and company_id = @c");
        await ReceiveAsync(s, "r1", await PurchaseOrderAsync(s, "po", 100, 10), 100);
        var so = await SalesOrderAsync(s, "so", GoodsLine(s, 30, 25));
        var delivery = (await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d1", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("D1", so.OrderId, 1, 10, "C62")]))).Value!;
        var invoice = (await Invoice(s, "i1", new SalesInvoiceLineInput("L1", so.OrderId, 1, DeliveryLineRefs: [new(delivery.DocumentId, 1)]))).Value!;
        var reads = new EinvoiceReads(t.App);
        var ctx = Ctx(s, "e1", OrderKind.ReadPermission);

        var got = await reads.GetAsync(t.TenantId, ctx, new(invoice.SalesInvoiceId, "AUDIT"));
        Assert.True(got.Status == CommandStatus.Ok, Describe(got));
        var terms = got.Value!.Terms;
        Assert.Equal("380", terms.GetProperty("BT-3").GetString());
        Assert.Equal("DKK", terms.GetProperty("BT-5").GetString());
        Assert.Equal("2026-03-20", terms.GetProperty("BT-2").GetString());
        Assert.Equal("5790000435975", terms.GetProperty("BG-4").GetProperty("BT-34").GetProperty("id").GetString());
        Assert.Equal("DK12345678", terms.GetProperty("BG-4").GetProperty("BT-31").GetString());
        var totals = terms.GetProperty("BG-22");
        Assert.Equal((250m, 62.5m, 312.5m), (totals.GetProperty("BT-109").GetDecimal(), totals.GetProperty("BT-110").GetDecimal(), totals.GetProperty("BT-112").GetDecimal()));
        Assert.Equal((0m, 312.5m), (totals.GetProperty("BT-114").GetDecimal(), totals.GetProperty("BT-115").GetDecimal()));
        var address = terms.GetProperty("BG-4").GetProperty("BG-5");
        Assert.Equal(("Vesterbrogade 1", "Copenhagen", "1620", "DK"), (address.GetProperty("BT-35").GetString(), address.GetProperty("BT-37").GetString(), address.GetProperty("BT-38").GetString(), address.GetProperty("BT-40").GetString()));
        var vat = Assert.Single(terms.GetProperty("BG-23").EnumerateArray());
        Assert.Equal((250m, 62.5m, 25m), (vat.GetProperty("BT-116").GetDecimal(), vat.GetProperty("BT-117").GetDecimal(), vat.GetProperty("BT-119").GetDecimal()));
        var line = Assert.Single(terms.GetProperty("BG-25").EnumerateArray());
        Assert.Equal((1, 10m, 250m), (line.GetProperty("BT-126").GetInt32(), line.GetProperty("BT-129").GetDecimal(), line.GetProperty("BT-131").GetDecimal()));
        Assert.Equal("NOT_CHECKED", got.Value.Completeness.GetProperty("status").GetString());

        // the accounts of the company that its invoices show (ADR-223): an IBAN account and a creditor number
        var bank = new InventoryMasterCommands(t.App);
        async Task<CommandResult<MasterResult>> Account(string key, params (string, object?)[] f) =>
            await bank.CreateAsync("company-bank-accounts", t.TenantId, t.Context(key, "write.config"), new(D([("company_id", t.CompanyId), .. f])));
        var iban = await Account("b1", ("iban", "DK5000400440116243"), ("currency_code", "DKK"), ("payment_means_code", "30"), ("account_holder", "Acme ApS"), ("use_on_invoices", true));
        Assert.True(iban.Status == CommandStatus.Ok, Describe(iban));
        var fik = await Account("b2", ("account_scheme", "DK_FIK"), ("account_identifier", "12345678"), ("use_on_invoices", true));
        Assert.True(fik.Status == CommandStatus.Ok, Describe(fik));
        Assert.Equal(["CONFIG.BANK_ACCOUNT_IDENTIFIER_INVALID"], Codes(await Account("b3", ("account_scheme", "DK_FIK"), ("iban", "DK5000400440116243"))));
        Assert.Equal(["CONFIG.BANK_ACCOUNT_IDENTIFIER_INVALID"], Codes(await Account("b4", ("account_identifier", "1234"))));
        Assert.Equal(["CONFIG.DUPLICATE_CODE"], Codes(await Account("b5", ("iban", "DK5000400440116243"))));
        var withBank = (await reads.GetAsync(t.TenantId, ctx, new(invoice.SalesInvoiceId))).Value!.Terms.GetProperty("BG-16").GetProperty("BG-17");
        Assert.Equal(["12345678", "DK5000400440116243"], withBank.EnumerateArray().Select(a => a.GetProperty("BT-84").GetString()!).ToArray());
        Assert.Equal("Acme ApS", withBank.EnumerateArray().Single(a => a.GetProperty("BT-84").GetString() == "DK5000400440116243").GetProperty("BT-85").GetString());

        // a rule set from a date turns the check on: the buyer endpoint, the VAT category of the breakdown and of the line are missing in this set-up
        await t.ExecuteAsync("insert into core.company_setting_version (tenant_id, company_id, effective_from, einvoice_rule_set) values (@t, @c, timestamptz '2026-02-01 00:00:00+00', 'EN16931_2017_A1')");
        var checked1 = (await reads.GetAsync(t.TenantId, ctx, new(invoice.SalesInvoiceId))).Value!.Completeness;
        Assert.Equal(("INCOMPLETE", "EN16931_2017_A1"), (checked1.GetProperty("status").GetString(), checked1.GetProperty("rule_set").GetString()));
        string[] gapTerms = checked1.GetProperty("gaps").EnumerateArray().Select(g => g.GetProperty("term").GetString()!).ToArray();
        Assert.Contains("BT-49", gapTerms); Assert.Contains("BT-81", gapTerms); Assert.Contains("BT-118", gapTerms); Assert.Contains("BT-151", gapTerms); Assert.DoesNotContain("BT-34", gapTerms);
        await Assert.ThrowsAnyAsync<Exception>(() => t.ExecuteAsync("insert into core.company_setting_version (tenant_id, company_id, effective_from, einvoice_rule_set) values (@t, @c, timestamptz '2026-03-01 00:00:00+00', 'EN16931_1999')"));
        Assert.Equal(JsonValueKind.Null, terms.GetProperty("BG-3").ValueKind);

        // the credit note refers to the invoice it credits
        var credit = await new SalesCreditNoteCommands(t.App).CreateAsync(t.TenantId, Ctx(s, "cn", "sales.invoice"), new(t.CompanyId, invoice.SalesInvoiceId, "AMOUNT", new DateOnly(2026, 3, 21), [new CreditLineInput("C1", 1, CreditAmountNet: 40m)], "PRICE_CORRECTION", SourceDocumentRef: "CN-REF"));
        Assert.True(credit.Status == CommandStatus.Ok, Describe(credit));
        {
            var cn = (await reads.GetAsync(t.TenantId, ctx, new(credit.Value!.CreditNoteId))).Value!.Terms;
            Assert.Equal("381", cn.GetProperty("BT-3").GetString());
            Assert.Equal(terms.GetProperty("BT-1").GetString(), cn.GetProperty("BG-3").GetProperty("BT-25").GetString());
        }

        Assert.Equal(["READ.NOT_FOUND"], Codes(await reads.GetAsync(t.TenantId, ctx, new(Guid.NewGuid()))));
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await reads.GetAsync(t.TenantId, Ctx(s, "e2", "sales.invoice"), new(invoice.SalesInvoiceId))));
        Assert.Equal(["SCHEMA.INVALID_VALUE"], Codes(await reads.GetAsync(t.TenantId, ctx, new(Guid.Empty))));
    }
    [Fact]
    public async Task ASalesInvoiceIsBuiltFromTheOrderAndTheDeliveredQuantityAndBindsItsLinkRecords()
    {
        var s = await SetupAsync();
        var t = s.T;
        var inv = await InvoiceSetupAsync(s);
        await ReceiveAsync(s, "r1", await PurchaseOrderAsync(s, "po", 100, 10), 100);
        var so = await SalesOrderAsync(s, "so", GoodsLine(s, 30, 25));
        Assert.Equal(["ORDER.INVOICE_EXCEEDS_OPEN"], Codes(await Invoice(s, "i0", new SalesInvoiceLineInput("L1", so.OrderId, 1))));   // nothing is delivered yet
        var delivery = (await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d1", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("D1", so.OrderId, 1, 10, "C62")]))).Value!;

        // the quantity defaults to what is open to invoice: 10 delivered at 25, tax 25 per cent
        var r = await Invoice(s, "i1", new SalesInvoiceLineInput("L1", so.OrderId, 1, DeliveryLineRefs: [new(delivery.DocumentId, 1)]));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        var m = r.Value!;
        Assert.Equal(("CORE_BUILDS", 250m, 62.5m, 312.5m, "GL-2026-000001"), (m.InvoiceMode, m.NetAmount, m.TaxAmount, m.GrossAmount, m.DocumentNumber));
        var line = Assert.Single(m.Lines);
        Assert.Equal((10m, 250m, delivery.DocumentId, 1, 1, inv.Code), (line.BaseQuantity, line.NetAmount, line.DeliveryId, line.DeliveryLineNo, line.JournalLineNo, line.TaxCodeId));
        Assert.Equal((312.5m, -250m, -62.5m), (
            await t.ScalarAsync<decimal>($"select coalesce(sum(amount_lc), 0) from core.journal_line where tenant_id = @t and document_id = '{m.JournalDocumentId}' and account_id = '{inv.Receivable}'"),
            await t.ScalarAsync<decimal>($"select coalesce(sum(amount_lc), 0) from core.journal_line where tenant_id = @t and document_id = '{m.JournalDocumentId}' and account_id = '{inv.Revenue}'"),
            await t.ScalarAsync<decimal>($"select coalesce(sum(amount_lc), 0) from core.journal_line where tenant_id = @t and document_id = '{m.JournalDocumentId}' and account_id = '{inv.Vat}'")));
        Assert.Equal(("AR_INVOICE", "ORDER", "sales-invoices:create", true), (
            await t.ScalarAsync<string>($"select document_type from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'"),
            await t.ScalarAsync<string>($"select origin from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'"),
            await t.ScalarAsync<string>($"select command_name from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'"),
            await t.ScalarAsync<bool>($"select detail_digest is not null from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'")));
        Assert.Equal(("OPEN", s.Customer), (await t.ScalarAsync<string>($"select clearing_status from core.journal_line_open_item where tenant_id = @t and document_id = '{m.JournalDocumentId}'"),
            await t.ScalarAsync<Guid>($"select partner_id from core.journal_line_open_item where tenant_id = @t and document_id = '{m.JournalDocumentId}'")));
        Assert.Equal(("2026-03-12", 1L), (await t.ScalarAsync<string>($"select tax_date::text from core.sales_invoice_line where tenant_id = @t and sales_invoice_id = '{m.SalesInvoiceId}'"),
            await t.ScalarAsync<long>("select count(*) from core.sales_invoice where tenant_id = @t")));   // the tax point is the delivery date

        // the open quantity is used up, a named delivery line gives only its own quantity, and the price of the line is locked
        Assert.Equal(["ORDER.INVOICE_EXCEEDS_OPEN"], Codes(await Invoice(s, "i2", new SalesInvoiceLineInput("L1", so.OrderId, 1, 1))));
        var more = (await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d2", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 13), [new("D1", so.OrderId, 1, 5, "C62")]))).Value!;
        Assert.Equal(["ORDER.INVOICE_EXCEEDS_OPEN"], Codes(await Invoice(s, "i3", new SalesInvoiceLineInput("L1", so.OrderId, 1, 6, DeliveryLineRefs: [new(more.DocumentId, 1)]))));
        var five = await Invoice(s, "i4", new SalesInvoiceLineInput("L1", so.OrderId, 1, 5, DeliveryLineRefs: [new(more.DocumentId, 1)]));
        Assert.True(five.Status == CommandStatus.Ok, Describe(five));
        Assert.Equal(["ORDER.PRICE_LOCKED_INVOICED"], Codes(await s.Orders.ChangeAsync(OrderKind.Sales, t.TenantId, Ctx(s, "chg", "sales.order"), new(so.OrderId, so.RowVersion, null, [new(1, D(("unit_price", 26m)))]))));
        var replay = await Invoice(s, "i1", new SalesInvoiceLineInput("L1", so.OrderId, 1, DeliveryLineRefs: [new(delivery.DocumentId, 1)]));
        Assert.True(replay.IdempotentReplay);
        Assert.Equal(m.SalesInvoiceId, replay.Value!.SalesInvoiceId);
        var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v", "chain.verify"), new(t.CompanyId, "LEDGER"));
        Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, Describe(verify));
    }

    [Fact]
    public async Task ASalesInvoiceIsReversedWithItsLinkRecordsAndTheQuantityCanBeInvoicedAgain()
    {
        var s = await SetupAsync();
        var t = s.T;
        var inv = await InvoiceSetupAsync(s);
        await ReceiveAsync(s, "r1", await PurchaseOrderAsync(s, "po", 100, 10), 100);
        var so = await SalesOrderAsync(s, "so", GoodsLine(s, 30, 25));
        var delivery = (await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d1", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("D1", so.OrderId, 1, 10, "C62")]))).Value!;
        var invoice = (await Invoice(s, "i1", new SalesInvoiceLineInput("L1", so.OrderId, 1, DeliveryLineRefs: [new(delivery.DocumentId, 1)]))).Value!;
        var commands = new SalesInvoiceCommands(t.App);
        Task<CommandResult<ReversedSalesInvoice>> Reverse(string key, Guid id, string reason = "CORRECTION", string permission = "sales.invoice") =>
            commands.ReverseAsync(t.TenantId, Ctx(s, key, permission), new(t.CompanyId, id, reason));

        // the delivery is protected while the invoice names it, and the journal is not reversed through the finance command
        Assert.Equal(["ORDER.DELIVERY_INVOICED"], Codes(await s.Cmds.ReverseDeliveryAsync(t.TenantId, Ctx(s, "dr", "sales.deliver"), new(t.CompanyId, delivery.DocumentId, "CORRECTION"))));
        Assert.Equal(["REVERSAL.TYPE_NOT_REVERSIBLE"], Codes(await new DocumentReverser(t.App).ReverseAsync(t.TenantId, t.Context("jr", "journal.reverse"), new(invoice.JournalDocumentId, null, "CORRECTION", null))));

        var r = await Reverse("rev", invoice.SalesInvoiceId);
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        var m = r.Value!;
        Assert.Equal((0m, 0m, 0m), (
            await t.ScalarAsync<decimal>($"select coalesce(sum(amount_lc), 0) from core.journal_line where tenant_id = @t and company_id = '{t.CompanyId}' and account_id = '{inv.Receivable}'"),
            await t.ScalarAsync<decimal>($"select coalesce(sum(amount_lc), 0) from core.journal_line where tenant_id = @t and company_id = '{t.CompanyId}' and account_id = '{inv.Revenue}'"),
            await t.ScalarAsync<decimal>($"select coalesce(sum(amount_lc), 0) from core.journal_line where tenant_id = @t and company_id = '{t.CompanyId}' and account_id = '{inv.Vat}'")));
        Assert.Equal(("reversed", "AR_INVOICE", "ORDER", "sales-invoices:reverse", true), (
            await t.ScalarAsync<string>($"select status from core.journal_document where tenant_id = @t and document_id = '{invoice.JournalDocumentId}'"),
            await t.ScalarAsync<string>($"select document_type from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'"),
            await t.ScalarAsync<string>($"select origin from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'"),
            await t.ScalarAsync<string>($"select command_name from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'"),
            await t.ScalarAsync<bool>($"select detail_digest is not null from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'")));
        Assert.Equal(2L, await t.ScalarAsync<long>($"select count(*) from core.journal_line_open_item where tenant_id = @t and clearing_status = 'CLEARED' and document_id in ('{invoice.JournalDocumentId}', '{m.JournalDocumentId}')"));
        Assert.Equal(("REVERSAL", invoice.SalesInvoiceId, -10m, -250m, "CORRECTION"), (
            await t.ScalarAsync<string>($"select invoice_kind from core.sales_invoice where tenant_id = @t and sales_invoice_id = '{m.ReversalInvoiceId}'"),
            await t.ScalarAsync<Guid>($"select reversal_of_sales_invoice_id from core.sales_invoice where tenant_id = @t and sales_invoice_id = '{m.ReversalInvoiceId}'"),
            await t.ScalarAsync<decimal>($"select base_quantity from core.sales_invoice_line where tenant_id = @t and sales_invoice_id = '{m.ReversalInvoiceId}' and line_no = 1"),
            await t.ScalarAsync<decimal>($"select net_amount from core.sales_invoice_line where tenant_id = @t and sales_invoice_id = '{m.ReversalInvoiceId}' and line_no = 1"),
            await t.ScalarAsync<string>($"select reason_code from core.sales_invoice where tenant_id = @t and sales_invoice_id = '{m.ReversalInvoiceId}'")));

        // the quantity is open to invoice again, the reversal cannot be repeated or reversed, and the delivery can now be reversed
        var again = await Invoice(s, "i2", new SalesInvoiceLineInput("L1", so.OrderId, 1, DeliveryLineRefs: [new(delivery.DocumentId, 1)]));
        Assert.True(again.Status == CommandStatus.Ok, Describe(again));
        Assert.Equal(["REVERSAL.ALREADY_REVERSED"], Codes(await Reverse("rev2", invoice.SalesInvoiceId)));
        Assert.Equal(["REVERSAL.TYPE_NOT_REVERSIBLE"], Codes(await Reverse("rev3", m.ReversalInvoiceId)));
        Assert.Equal(["REVERSAL.NOT_FOUND"], Codes(await Reverse("rev4", Guid.NewGuid())));
        Assert.Equal(["REVERSAL.REASON_NOT_ALLOWED"], Codes(await Reverse("rev5", again.Value!.SalesInvoiceId, "RETURN")));
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await Reverse("rev6", again.Value.SalesInvoiceId, "CORRECTION", "sales.order")));
        var replay = await Reverse("rev", invoice.SalesInvoiceId);
        Assert.True(replay.IdempotentReplay);
        Assert.Equal(m.ReversalInvoiceId, replay.Value!.ReversalInvoiceId);
        Assert.Equal(CommandStatus.Ok, (await Reverse("rev7", again.Value.SalesInvoiceId, "ERROR")).Status);
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.ReverseDeliveryAsync(t.TenantId, Ctx(s, "dr2", "sales.deliver"), new(t.CompanyId, delivery.DocumentId, "CORRECTION"))).Status);
        foreach (string chain in new[] { "LEDGER", "CLEARING", "STOCK" })
        {
            var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify));
        }
    }

    [Fact]
    public async Task AReturnCreditCreditsTheReturnedQuantityAtTheInvoicePriceWithinTheCapsAndIsReversedBeforeTheReturnAndTheInvoice()
    {
        var s = await SetupAsync();
        var t = s.T;
        var inv = await InvoiceSetupAsync(s);
        var returns = new ReturnCommands(t.App);
        var credits = new SalesCreditNoteCommands(t.App);
        await ReceiveAsync(s, "r1", await PurchaseOrderAsync(s, "po", 100, 10), 100);
        var so = await SalesOrderAsync(s, "so", GoodsLine(s, 30, 25));
        var delivery = (await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d1", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("D1", so.OrderId, 1, 10, "C62")]))).Value!;
        var invoice = (await Invoice(s, "i1", new SalesInvoiceLineInput("L1", so.OrderId, 1, DeliveryLineRefs: [new(delivery.DocumentId, 1)]))).Value!;
        var ret = (await returns.PostSalesReturnAsync(t.TenantId, Ctx(s, "ret", "sales.return"), new(t.CompanyId, new DateOnly(2026, 3, 14), [new("R1", delivery.DocumentId, 1, 4, "C62", "DAMAGED")]))).Value!;
        Task<CommandResult<SalesCreditNoteResult>> Credit(string key, string kind, decimal? qty, string permission = "sales.invoice", int lineNo = 1) =>
            credits.CreateAsync(t.TenantId, Ctx(s, key, permission), new(t.CompanyId, invoice.SalesInvoiceId, kind, new DateOnly(2026, 3, 21),
                [new CreditLineInput("C1", lineNo, ret.DocumentId, 1, qty)], SourceDocumentRef: "CN-REF"));
        async Task<decimal> Receivable() => await t.ScalarAsync<decimal>($"select coalesce(sum(amount_lc), 0) from core.journal_line where tenant_id = @t and company_id = '{t.CompanyId}' and account_id = '{inv.Receivable}'");

        // 4 returned at 25, tax 25 per cent: 100 net, 25 tax, 125 gross credited to the receivable
        var r = await Credit("c1", "RETURN", null);
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        var m = r.Value!;
        Assert.Equal(("RETURN", 100m, 25m, 125m, -4m, -100m), (m.CreditKind, m.NetAmount, m.TaxAmount, m.GrossAmount, m.Lines[0].BaseQuantity, m.Lines[0].NetAmount));
        Assert.Equal(187.5m, await Receivable());
        Assert.Equal(("AR_CREDIT", "ORDER", true), (
            await t.ScalarAsync<string>($"select document_type from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'"),
            await t.ScalarAsync<string>($"select origin from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'"),
            await t.ScalarAsync<bool>($"select detail_digest is not null from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'")));
        Assert.Equal(("CREDIT_NOTE", invoice.SalesInvoiceId, ret.DocumentId), (
            await t.ScalarAsync<string>($"select invoice_kind from core.sales_invoice where tenant_id = @t and sales_invoice_id = '{m.CreditNoteId}'"),
            await t.ScalarAsync<Guid>($"select credits_invoice_id from core.sales_invoice where tenant_id = @t and sales_invoice_id = '{m.CreditNoteId}'"),
            await t.ScalarAsync<Guid>($"select return_id from core.sales_invoice_line where tenant_id = @t and sales_invoice_id = '{m.CreditNoteId}' and line_no = 1")));

        // the caps: the whole return is credited, the invoice cannot be reversed and the return cannot be reversed while the credit note stands
        Assert.Equal(["ORDER.CREDIT_EXCEEDS_INVOICED"], Codes(await Credit("c2", "RETURN", 1)));
        Assert.Equal("RETURN_LINE", (string)(await Credit("c3", "RETURN", 1)).Errors[0].Params!["cap_source"]!);
        Assert.Equal(["ORDER.INVOICE_HAS_CREDIT_NOTES"], Codes(await new SalesInvoiceCommands(t.App).ReverseAsync(t.TenantId, Ctx(s, "ri", "sales.invoice"), new(t.CompanyId, invoice.SalesInvoiceId, "CORRECTION"))));
        Assert.Equal(["ORDER.RETURN_CREDITED"], Codes(await returns.ReverseSalesReturnAsync(t.TenantId, Ctx(s, "rr", "sales.return"), new(t.CompanyId, ret.DocumentId, "CORRECTION"))));

        // reversing the credit note restores the caps: it can be credited again, and the order of the reversals is credit note, return, invoice
        var back = await credits.ReverseAsync(t.TenantId, Ctx(s, "rc", "sales.invoice"), new(t.CompanyId, m.CreditNoteId, "CORRECTION"));
        Assert.True(back.Status == CommandStatus.Ok, Describe(back));
        Assert.Equal(312.5m, await Receivable());
        Assert.Equal(("reversed", "AR_CREDIT", 4m), (
            await t.ScalarAsync<string>($"select status from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'"),
            await t.ScalarAsync<string>($"select document_type from core.journal_document where tenant_id = @t and document_id = '{back.Value!.JournalDocumentId}'"),
            await t.ScalarAsync<decimal>($"select base_quantity from core.sales_invoice_line where tenant_id = @t and sales_invoice_id = '{back.Value.ReversalId}' and line_no = 1")));
        Assert.Equal(["ORDER.CREDIT_NOTE_ALREADY_REVERSED"], Codes(await credits.ReverseAsync(t.TenantId, Ctx(s, "rc2", "sales.invoice"), new(t.CompanyId, m.CreditNoteId, "CORRECTION"))));
        Assert.Equal(["REVERSAL.TYPE_NOT_REVERSIBLE"], Codes(await credits.ReverseAsync(t.TenantId, Ctx(s, "rc3", "sales.invoice"), new(t.CompanyId, back.Value.ReversalId, "CORRECTION"))));
        Assert.Equal(["ORDER.CREDIT_NOTE_NOT_FOUND"], Codes(await credits.ReverseAsync(t.TenantId, Ctx(s, "rc4", "sales.invoice"), new(t.CompanyId, Guid.NewGuid(), "CORRECTION"))));
        var again = await Credit("c4", "RETURN", 3);
        Assert.True(again.Status == CommandStatus.Ok, Describe(again));
        Assert.Equal(CommandStatus.Ok, (await credits.ReverseAsync(t.TenantId, Ctx(s, "rc5", "sales.invoice"), new(t.CompanyId, again.Value!.CreditNoteId, "ERROR"))).Status);
        Assert.Equal(CommandStatus.Ok, (await returns.ReverseSalesReturnAsync(t.TenantId, Ctx(s, "rr2", "sales.return"), new(t.CompanyId, ret.DocumentId, "CORRECTION"))).Status);
        Assert.Equal(CommandStatus.Ok, (await new SalesInvoiceCommands(t.App).ReverseAsync(t.TenantId, Ctx(s, "ri2", "sales.invoice"), new(t.CompanyId, invoice.SalesInvoiceId, "CORRECTION"))).Status);
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await Credit("c5", "RETURN", null, "sales.order")));
        foreach (string chain in new[] { "LEDGER", "CLEARING", "STOCK" })
        {
            var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify));
        }
    }

    [Fact]
    public async Task AnAmountCreditCorrectsThePriceWithTheTaxOfTheInvoiceLineAndIsCappedByTheNetAmount()
    {
        var s = await SetupAsync();
        var t = s.T;
        var inv = await InvoiceSetupAsync(s);
        var credits = new SalesCreditNoteCommands(t.App);
        var so = await SalesOrderAsync(s, "so", W(GoodsLine(s, 10, 25), "invoice_policy", "ORDERED"));
        var invoice = (await Invoice(s, "i1", new SalesInvoiceLineInput("L1", so.OrderId, 1))).Value!;   // 250 net, 62.5 tax
        Task<CommandResult<SalesCreditNoteResult>> Credit(string key, decimal amount, string? reason = "PRICE") =>
            credits.CreateAsync(t.TenantId, Ctx(s, key, "sales.invoice"), new(t.CompanyId, invoice.SalesInvoiceId, "AMOUNT", new DateOnly(2026, 3, 21), [new CreditLineInput("C1", 1, CreditAmountNet: amount)], reason));

        var r = await Credit("c1", 50m);
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        Assert.Equal(("AMOUNT", 50m, 12.5m, 62.5m, 0m, -50m), (r.Value!.CreditKind, r.Value.NetAmount, r.Value.TaxAmount, r.Value.GrossAmount, r.Value.Lines[0].BaseQuantity, r.Value.Lines[0].NetAmount));
        Assert.Equal(250m, await t.ScalarAsync<decimal>($"select coalesce(sum(amount_lc), 0) from core.journal_line where tenant_id = @t and company_id = '{t.CompanyId}' and account_id = '{inv.Receivable}'"));   // 312.5 less 62.5

        // 200 net are left to credit
        var over = await Credit("c2", 200.01m);
        Assert.Equal(["ORDER.CREDIT_EXCEEDS_INVOICED"], Codes(over));
        Assert.Equal((200m, "INVOICE_LINE"), (Convert.ToDecimal(over.Errors[0].Params!["cap"]), (string)over.Errors[0].Params!["cap_source"]!));
        Assert.Equal(CommandStatus.Ok, (await Credit("c3", 200m)).Status);
        Assert.Equal(["ORDER.CREDIT_EXCEEDS_INVOICED"], Codes(await Credit("c4", 0.01m)));
        Assert.Equal(["SCHEMA.REQUIRED_FIELD_MISSING"], Codes(await Credit("c5", 1m, null)));
        Assert.Equal(["SCHEMA.INVALID_VALUE"], Codes(await credits.CreateAsync(t.TenantId, Ctx(s, "c6", "sales.invoice"), new(t.CompanyId, invoice.SalesInvoiceId, "OTHER", new DateOnly(2026, 3, 21), [new CreditLineInput("C1", 1, CreditAmountNet: 1m)], "X"))));
        Assert.Equal(["CONFIG.INVALID_REFERENCE"], Codes(await credits.CreateAsync(t.TenantId, Ctx(s, "c7", "sales.invoice"), new(t.CompanyId, invoice.SalesInvoiceId, "AMOUNT", new DateOnly(2026, 3, 21), [new CreditLineInput("C1", 9, CreditAmountNet: 1m)], "X"))));
        var replay = await Credit("c1", 50m);
        Assert.True(replay.IdempotentReplay);
        Assert.Equal(r.Value.CreditNoteId, replay.Value!.CreditNoteId);

        // an invoice that is reversed cannot be credited: its credit notes go first, then the invoice
        var reversed = await new SalesInvoiceCommands(t.App).ReverseAsync(t.TenantId, Ctx(s, "ri", "sales.invoice"), new(t.CompanyId, invoice.SalesInvoiceId, "CORRECTION"));
        Assert.Equal(["ORDER.INVOICE_HAS_CREDIT_NOTES"], Codes(reversed));
    }

    [Fact]
    public async Task AGoodsLineWithPolicyOrderedIsInvoicedBeforeDeliveryAtTheOrderedQuantityAndTheOverToleranceIsOnlyTheCeiling()
    {
        var s = await SetupAsync();
        var t = s.T;
        await InvoiceSetupAsync(s);
        var so = await SalesOrderAsync(s, "so", W(GoodsLine(s, 30, 25, over: 10), "invoice_policy", "ORDERED"));

        // no delivery and no delivery line: the default is the ordered quantity, not the quantity plus the tolerance
        var first = await Invoice(s, "i1", new SalesInvoiceLineInput("L1", so.OrderId, 1));
        Assert.True(first.Status == CommandStatus.Ok, Describe(first));
        Assert.Equal((750m, 30m, true), (first.Value!.NetAmount, first.Value.Lines[0].BaseQuantity, first.Value.Lines[0].DeliveryId is null));
        Assert.Equal("2026-03-20", await t.ScalarAsync<string>($"select tax_date::text from core.sales_invoice_line where tenant_id = @t and sales_invoice_id = '{first.Value.SalesInvoiceId}'"));   // the invoice date: nothing is delivered

        // the tolerance is the ceiling: 3 more can be invoiced, 4 cannot, and then nothing is left as a default
        Assert.Equal(["ORDER.INVOICE_EXCEEDS_OPEN"], Codes(await Invoice(s, "i2", new SalesInvoiceLineInput("L1", so.OrderId, 1, 4))));
        Assert.Equal(["ORDER.INVOICE_EXCEEDS_OPEN"], Codes(await Invoice(s, "i3", new SalesInvoiceLineInput("L1", so.OrderId, 1))));   // ordered less invoiced is zero
        var three = await Invoice(s, "i4", new SalesInvoiceLineInput("L1", so.OrderId, 1, 3));
        Assert.True(three.Status == CommandStatus.Ok, Describe(three));

        // 4.4: the quantity cannot fall below what is invoiced, and the tax geography is locked by the invoice
        Assert.Equal(["ORDER.QUANTITY_BELOW_PROGRESS"], Codes(await s.Orders.ChangeAsync(OrderKind.Sales, t.TenantId, Ctx(s, "c1", "sales.order"), new(so.OrderId, so.RowVersion, null, [new(1, D(("quantity", 20)))]))));
        Assert.Equal(["ORDER.LINE_HAS_PROGRESS"], Codes(await s.Orders.ChangeAsync(OrderKind.Sales, t.TenantId, Ctx(s, "c2", "sales.order"), new(so.OrderId, so.RowVersion, null, [new(1, D(("destination_country", "DK")))]))));
    }

    [Fact]
    public async Task InAppSuppliesModeTheCallerSendsPriceAndDiscountAndTheOrderPriceIsKeptBesideThem()
    {
        var s = await SetupAsync();
        var t = s.T;
        await InvoiceSetupAsync(s);
        await t.ExecuteAsync("insert into core.company_order_setting_version (tenant_id, company_id, effective_from, sales_invoice_mode, created_by) values (@t, @c, date '2026-01-01', 'APP_SUPPLIES', 'test')");
        await ReceiveAsync(s, "r1", await PurchaseOrderAsync(s, "po", 100, 10), 100);
        var so = await SalesOrderAsync(s, "so", GoodsLine(s, 30, 25), ServiceLine(s, 5, 400));
        var delivery = (await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d1", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("D1", so.OrderId, 1, 10, "C62")]))).Value!;

        Assert.Equal(["ORDER.INVOICE_LINE_REFERENCE_MISSING"], Codes(await Invoice(s, "i0", new SalesInvoiceLineInput("L1", so.OrderId, 1, 10))));
        Assert.Equal(["ORDER.INVOICE_LINE_REFERENCE_MISSING"], Codes(await Invoice(s, "i1", new SalesInvoiceLineInput("L1", so.OrderId, 1, 10, UnitPrice: 30m, DiscountPct: 10m))));   // a goods line with policy DELIVERED needs a delivery line
        Assert.Equal(["ORDER.INVOICE_LINE_REFERENCE_MISSING"], Codes(await Invoice(s, "i2", new SalesInvoiceLineInput("L1", so.OrderId, 1, 10, DiscountPct: 10m, DeliveryLineRefs: [new(delivery.DocumentId, 1)]))));
        // a service line with policy ORDERED is invoiced before delivery and needs no reference; the goods line carries the sent price and the order price beside it
        var r = await Invoice(s, "i3", new SalesInvoiceLineInput("L1", so.OrderId, 1, 10, UnitPrice: 30m, DiscountPct: 10m, DeliveryLineRefs: [new(delivery.DocumentId, 1)]), new SalesInvoiceLineInput("L2", so.OrderId, 2, 5, UnitPrice: 400m, DiscountPct: 0m));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        var m = r.Value!;
        Assert.Equal(("APP_SUPPLIES", 270m + 2000m, 2, 2), (m.InvoiceMode, m.NetAmount, m.Lines.Count, m.Lines[1].JournalLineNo));
        Assert.Equal((270m, 25m, 0m), (m.Lines[0].NetAmount, await s.T.ScalarAsync<decimal>($"select order_unit_price from core.sales_invoice_line where tenant_id = @t and sales_invoice_id = '{m.SalesInvoiceId}' and line_no = 1"),
            await s.T.ScalarAsync<decimal>($"select order_discount_pct from core.sales_invoice_line where tenant_id = @t and sales_invoice_id = '{m.SalesInvoiceId}' and line_no = 1")));
        Assert.Equal((true, 2000m), (await s.T.ScalarAsync<bool>($"select delivery_id is null from core.sales_invoice_line where tenant_id = @t and sales_invoice_id = '{m.SalesInvoiceId}' and line_no = 2"), m.Lines[1].NetAmount));
        Assert.Equal(["SCHEMA.INVALID_VALUE"], Codes(await new SalesInvoiceCommands(t.App).CreateAsync(t.TenantId, Ctx(s, "i4", "sales.invoice"), new(t.CompanyId, new DateOnly(2026, 3, 20), [new("L1", so.OrderId, 1, 1, UnitPrice: -1m, DiscountPct: 0m)]))));
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await new SalesInvoiceCommands(t.App).CreateAsync(t.TenantId, Ctx(s, "i5", "sales.order"), new(t.CompanyId, new DateOnly(2026, 3, 20), [new("L1", so.OrderId, 1, 1)]))));
    }

    // ---- reversal of returns (F-IMPL-54)

    [Fact]
    public async Task ASalesReturnIsReversedAndTheDeliveryCanBeReversedAfterIt()
    {
        var s = await SetupAsync();
        var t = s.T;
        var returns = new ReturnCommands(t.App);
        await ReceiveAsync(s, "r1", await PurchaseOrderAsync(s, "po", 100, 10), 100);
        var so = await SalesOrderAsync(s, "so", GoodsLine(s, 30, 25));
        var delivery = (await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d1", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("D1", so.OrderId, 1, 30, "C62")]))).Value!;
        var ret = (await returns.PostSalesReturnAsync(t.TenantId, Ctx(s, "ret", "sales.return"), new(t.CompanyId, new DateOnly(2026, 3, 14), [new("R1", delivery.DocumentId, 1, 10, "C62", "DAMAGED")]))).Value!;
        Assert.Equal((800m, 200m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.Cogs)));

        var r = await returns.ReverseSalesReturnAsync(t.TenantId, Ctx(s, "rev", "sales.return"), new(t.CompanyId, ret.DocumentId, "CORRECTION"));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        var m = r.Value!;
        Assert.Equal((-10m, -100m, 0m, 30m), (m.Lines[0].BaseQuantity, m.Lines[0].ValueLc, m.Lines[0].FulfilledBaseQuantity, m.Lines[0].OpenBaseQuantity));
        Assert.Equal((700m, 300m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.Cogs)));
        Assert.Equal(("reversed", ret.DocumentId, "CORRECTION"), (
            await t.ScalarAsync<string>($"select status from core.sales_return where tenant_id = @t and return_id = '{ret.DocumentId}'"),
            await t.ScalarAsync<Guid>($"select reversal_of_return_id from core.sales_return where tenant_id = @t and return_id = '{m.DocumentId}'"),
            await t.ScalarAsync<string>($"select reason_code from core.sales_return where tenant_id = @t and return_id = '{m.DocumentId}'")));
        Assert.True(await t.ScalarAsync<bool>($"select encode(detail_digest, 'hex') = '{m.RowHash}' from core.stock_document where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"));
        Assert.Equal(("STOCK_REVERSAL", "sales-returns:reverse"), (
            await t.ScalarAsync<string>($"select document_type from core.stock_document where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"),
            await t.ScalarAsync<string>($"select command_name from core.stock_document where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'")));

        // the mirror names the original movement too, so the full quantity can be returned again and the cost is the original one
        Assert.Equal(["ORDER.RETURN_ALREADY_REVERSED"], Codes(await returns.ReverseSalesReturnAsync(t.TenantId, Ctx(s, "rev2", "sales.return"), new(t.CompanyId, ret.DocumentId, "CORRECTION"))));
        Assert.Equal(["REVERSAL.TYPE_NOT_REVERSIBLE"], Codes(await returns.ReverseSalesReturnAsync(t.TenantId, Ctx(s, "rev3", "sales.return"), new(t.CompanyId, m.DocumentId, "CORRECTION"))));
        Assert.Equal(["ORDER.RETURN_NOT_FOUND"], Codes(await returns.ReverseSalesReturnAsync(t.TenantId, Ctx(s, "rev4", "sales.return"), new(t.CompanyId, Guid.NewGuid(), "CORRECTION"))));
        Assert.Equal(["REVERSAL.REASON_NOT_ALLOWED"], Codes(await returns.ReverseSalesReturnAsync(t.TenantId, Ctx(s, "rev5", "sales.return"), new(t.CompanyId, ret.DocumentId, "RETURN"))));
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await returns.ReverseSalesReturnAsync(t.TenantId, Ctx(s, "rev6", "purchase.return"), new(t.CompanyId, ret.DocumentId, "CORRECTION"))));
        Assert.Equal(["REVERSAL.TYPE_NOT_REVERSIBLE"], Codes(await StockReverseAsync(s, "sr", ret.StockDocumentId!.Value)));
        var all = await returns.PostSalesReturnAsync(t.TenantId, Ctx(s, "ret2", "sales.return"), new(t.CompanyId, new DateOnly(2026, 3, 15), [new("R1", delivery.DocumentId, 1, 30, "C62", "WRONG")]));
        Assert.True(all.Status == CommandStatus.Ok, Describe(all));
        Assert.Equal((1000m, 0m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.Cogs)));

        // the return of the whole delivery stands: the delivery is reversed after reversing that return
        Assert.Equal(["ORDER.DELIVERY_RETURNED"], Codes(await s.Cmds.ReverseDeliveryAsync(t.TenantId, Ctx(s, "dr", "sales.deliver"), new(t.CompanyId, delivery.DocumentId, "CORRECTION"))));
        Assert.Equal(CommandStatus.Ok, (await returns.ReverseSalesReturnAsync(t.TenantId, Ctx(s, "rev7", "sales.return"), new(t.CompanyId, all.Value!.DocumentId, "ERROR"))).Status);
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.ReverseDeliveryAsync(t.TenantId, Ctx(s, "dr2", "sales.deliver"), new(t.CompanyId, delivery.DocumentId, "CORRECTION"))).Status);
        var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v", "chain.verify"), new(t.CompanyId, "LEDGER"));
        Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, Describe(verify));
    }

    [Fact]
    public async Task APurchaseReturnIsReversedWithItsGrIrOpenItemAndReturnedGoodsThatAreConsumedAreRefused()
    {
        var s = await SetupAsync();
        var t = s.T;
        var returns = new ReturnCommands(t.App);
        var receipt = await ReceiveAsync(s, "r1", await PurchaseOrderAsync(s, "po", 40, 12.5m), 40);
        var ret = (await returns.PostPurchaseReturnAsync(t.TenantId, Ctx(s, "pr", "purchase.return"), new(t.CompanyId, new DateOnly(2026, 3, 14), [new("R1", receipt.DocumentId, 1, 10, "C62", "WRONG")]))).Value!;
        Assert.Equal((375m, -375m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr)));

        var r = await returns.ReversePurchaseReturnAsync(t.TenantId, Ctx(s, "rev", "purchase.return"), new(t.CompanyId, ret.DocumentId, "ERROR", new DateOnly(2026, 3, 15)));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        var m = r.Value!;
        Assert.Equal((-10m, -125m, 0m, 40m), (m.Lines[0].BaseQuantity, m.Lines[0].ValueLc, m.Lines[0].FulfilledBaseQuantity, m.Lines[0].OpenBaseQuantity));
        Assert.Equal((500m, -500m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr)));
        Assert.Equal(2L, await t.ScalarAsync<long>($"select count(*) from core.journal_line_open_item where tenant_id = @t and clearing_status = 'CLEARED' and document_id in ('{ret.JournalDocumentId}', '{m.JournalDocumentId}')"));
        Assert.Equal("reversed", await t.ScalarAsync<string>($"select status from core.journal_document where tenant_id = @t and document_id = '{ret.JournalDocumentId}'"));

        // the goods that came back are sold again, so the reversal of the sales return is refused with nothing written
        var so = await SalesOrderAsync(s, "so", GoodsLine(s, 40, 25));
        var delivery = (await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d1", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 16), [new("D1", so.OrderId, 1, 40, "C62")]))).Value!;
        var back = (await returns.PostSalesReturnAsync(t.TenantId, Ctx(s, "sr", "sales.return"), new(t.CompanyId, new DateOnly(2026, 3, 17), [new("R1", delivery.DocumentId, 1, 40, "C62", "WRONG")]))).Value!;
        var so2 = await SalesOrderAsync(s, "so2", GoodsLine(s, 40, 25));
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d2", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 18), [new("D1", so2.OrderId, 1, 40, "C62")]))).Status);
        long before = await t.ScalarAsync<long>("select count(*) from core.sales_return where tenant_id = @t");
        Assert.Equal(["INVENTORY.RECEIPT_CONSUMED"], Codes(await returns.ReverseSalesReturnAsync(t.TenantId, Ctx(s, "rev2", "sales.return"), new(t.CompanyId, back.DocumentId, "CORRECTION"))));
        Assert.Equal(before, await t.ScalarAsync<long>("select count(*) from core.sales_return where tenant_id = @t"));
        Assert.Equal("posted", await t.ScalarAsync<string>($"select status from core.sales_return where tenant_id = @t and return_id = '{back.DocumentId}'"));
    }
    // ---- purchase invoices (F-IMPL-58): purchase-invoices:post

    private sealed record Pur(Guid Payable, Guid InputVat, Guid Expense, Guid Code);

    /// <summary>The payable control account, an input VAT account, an expense account that needs a tax code, a DK registration with an input code of 25 per cent and the rule for DK to DK, the determinations.</summary>
    private static async Task<Pur> PurchaseSetupAsync(S s)
    {
        var t = s.T;
        Guid payable = Guid.NewGuid(), vat = Guid.NewGuid(), expense = Guid.NewGuid();
        await t.ExecuteAsync(
            "insert into core.gl_account (tenant_id, company_id, account_id, account_no, name, account_type, tax_code_rule, open_item_mode) values " +
            "(@t, @c, @ap, 'PUR-AP', 'Payables', 'LIABILITY', 'FORBIDDEN', 'CONTROL'), (@t, @c, @vat, 'PUR-VAT', 'Input VAT', 'ASSET', 'FORBIDDEN', 'NONE'), (@t, @c, @ex, 'PUR-EXP', 'Purchases', 'EXPENSE', 'MANDATORY', 'NONE')",
            ("ap", payable), ("vat", vat), ("ex", expense));
        // the GR/IR account takes the tax code of a matched stock line, so it may not forbid it
        await t.ExecuteAsync($"update core.gl_account set tax_code_rule = 'OPTIONAL' where tenant_id = @t and account_id = '{s.GrIr}'");
        // the number series of the stock document of a cost adjustment (the series of the stock documents of the test tenant)
        await t.ExecuteAsync("insert into core.number_series_assignment (tenant_id, company_id, document_type, series_id, effective_from, created_by) select @t, @c, 'STOCK_DOC_COST_ADJUSTMENT', series_id, date '2026-01-01', 'test' from core.number_series where tenant_id = @t and series_code = 'STK'");
        var det = new AccountDeterminationCommands(t.App);
        foreach (var (role, account) in new[] { ("AP_CONTROL", payable), ("PURCHASE_EXPENSE", expense) })
            Assert.Equal(CommandStatus.Ok, (await det.CreateAsync(t.TenantId, t.Context("det-" + role, "write.config"), new(t.CompanyId, D(("role_code", role), ("valid_from", "2026-01-01"), ("priority", 1), ("account_id", account))))).Status);
        var tax = new TaxCommands(t.App);
        var reg = await tax.CreateRegistrationAsync(t.TenantId, t.Context("w-reg", "write.config"), new(D(("company_id", t.CompanyId), ("country_code", "DK"), ("vat_id", "DK12345678"), ("scheme", "STANDARD"),
            ("filing_frequency", "QUARTERLY"), ("correction_method", "ADJUST_NEXT"), ("return_currency", "DKK"), ("valid_from", "2026-01-01"))));
        Assert.True(reg.Status == CommandStatus.Ok, Describe(reg));
        var code = await tax.CreateCodeAsync(t.TenantId, t.Context("w-c", "write.config"), new(D(("company_id", t.CompanyId), ("code", "I25"), ("description", "I25"), ("tax_type", "INPUT"), ("vat_registration_id", reg.Value!.EntityId))));
        Assert.True(code.Status == CommandStatus.Ok, Describe(code));
        var version = await tax.CreateVersionAsync(t.TenantId, t.Context("w-v", "write.config"), new(code.Value!.EntityId, D(("valid_from", "2026-01-01"), ("vat_account_id", vat), ("rate", 25m)), []));
        Assert.True(version.Status == CommandStatus.Ok, Describe(version));
        var rule = await new TaxDeterminationCommands(t.App).CreateRuleAsync(t.TenantId, t.Context("w-r", "write.config"), new(t.CompanyId,
            D(("valid_from", "2026-01-01"), ("priority", 10), ("tax_code_id", code.Value.EntityId), ("origin_country", "DK"), ("destination_country", "DK")), []));
        Assert.True(rule.Status == CommandStatus.Ok, Describe(rule));
        return new Pur(payable, vat, expense, code.Value.EntityId);
    }

    private static async Task<OrderResult> DomesticPurchaseOrderAsync(S s, string key, decimal qty, decimal price, Guid? item = null, string unit = "C62")
    {
        var r = await s.Orders.CreateAsync(OrderKind.Purchase, s.T.TenantId, Ctx(s, key, "purchase.order"), new(
            D(("company_id", s.T.CompanyId), ("order_date", "2026-03-01"), ("order_currency", "DKK"), ("supplier_partner_id", s.Supplier), ("ship_from_country", "DK")),
            [D(("item_id", item ?? s.Item), ("quantity", qty), ("unit_code", unit), ("unit_price", price), ("warehouse_id", s.Warehouse))]));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        return r.Value!;
    }

    private static Task<CommandResult<PurchaseInvoiceResult>> PostPurchaseInvoice(S s, string key, string number, decimal gross, params PurchaseInvoiceLineInput[] lines) =>
        new PurchaseInvoiceCommands(s.T.App).PostAsync(s.T.TenantId, Ctx(s, key, "purchase.invoice"), new(s.T.CompanyId, s.Supplier, number, new DateOnly(2026, 3, 20), "DKK", gross, lines, SourceDocumentRef: "SUP-REF"));

    private static Task<decimal> SumOfAsync(S s, Guid document, Guid account) =>
        s.T.ScalarAsync<decimal>($"select coalesce(sum(amount_lc), 0) from core.journal_line where tenant_id = @t and document_id = '{document}' and account_id = '{account}'");

    private static Task<decimal> SumTcAsync(S s, Guid document, Guid account) =>
        s.T.ScalarAsync<decimal>($"select coalesce(sum(amount_tc), 0) from core.journal_line where tenant_id = @t and document_id = '{document}' and account_id = '{account}'");

    private static Task<string> ItemStatusAsync(S s, Guid document) =>
        s.T.ScalarAsync<string>($"select oi.clearing_status from core.journal_line_open_item oi join core.journal_line l using (tenant_id, company_id, document_id, line_no) where oi.tenant_id = @t and oi.document_id = '{document}' and l.account_id = '{s.GrIr}'");

    [Fact]
    public async Task APurchaseInvoiceIsMatchedThreeWayAndClearsTheGrIrItemsOfTheReceipts()
    {
        var s = await SetupAsync();
        var t = s.T;
        var pur = await PurchaseSetupAsync(s);
        var po = await DomesticPurchaseOrderAsync(s, "po", 100, 10);
        Assert.Equal(["MATCH.QUANTITY_EXCEEDS_RECEIVED"], Codes(await PostPurchaseInvoice(s, "i0", "SI-0", 125, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 10, 10, 100, pur.Code, 25))));   // nothing is received yet
        var receipt = await ReceiveAsync(s, "r1", po, 100);

        // 60 of the 100 at the order price: Dr GR/IR 600, Dr input VAT 150, Cr payable 750
        var r = await PostPurchaseInvoice(s, "i1", "SI-1", 750, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 60, 10, 600, pur.Code, 150));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        var m = r.Value!;
        Assert.Equal((600m, 150m, 750m, "GL-2026-000001"), (m.NetAmount, m.TaxAmount, m.GrossAmount, m.DocumentNumber));
        var line = Assert.Single(m.Lines);
        Assert.Equal((receipt.DocumentId, 1, 60m, "THREE_WAY", 1), (line.ReceiptId, line.ReceiptLineNo, line.BaseQuantity, line.MatchModeUsed, line.JournalLineNo));
        Assert.NotNull(line.GrIrClearingId);
        Assert.Equal((600m, 150m, -750m), (await SumOfAsync(s, m.JournalDocumentId, s.GrIr), await SumOfAsync(s, m.JournalDocumentId, pur.InputVat), await SumOfAsync(s, m.JournalDocumentId, pur.Payable)));
        Assert.Equal(("AP_INVOICE", "ORDER", "purchase-invoices:post"), (
            await t.ScalarAsync<string>($"select document_type from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'"),
            await t.ScalarAsync<string>($"select origin from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'"),
            await t.ScalarAsync<string>($"select command_name from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'")));
        Assert.True(await t.ScalarAsync<bool>($"select detail_digest is not null from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'"));

        // the GR/IR credit of the receipt is cleared by 600 of its 1000, the invoice debit in full, in one clearing of method AUTO_MATCH
        Assert.Equal(-400m, await BalanceAsync(s, s.GrIr));
        Assert.Equal(("PARTIAL", "CLEARED"), (await ItemStatusAsync(s, receipt.JournalDocumentId!.Value), await ItemStatusAsync(s, m.JournalDocumentId)));
        Assert.Equal(("AUTO_MATCH", 2L), (
            await t.ScalarAsync<string>($"select clearing_method from core.clearing where tenant_id = @t and clearing_id = '{line.GrIrClearingId}'"),
            await t.ScalarAsync<long>($"select count(*) from core.clearing_item where tenant_id = @t and clearing_id = '{line.GrIrClearingId}'")));

        // the supplier invoice number is used once; a wrong control total and too much quantity are rejected without a trace
        long invoices = await t.ScalarAsync<long>("select count(*) from core.purchase_invoice where tenant_id = @t");
        Assert.Equal(["ORDER.DUPLICATE_SUPPLIER_INVOICE"], Codes(await PostPurchaseInvoice(s, "i2", "SI-1", 500, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 40, 10, 400, pur.Code, 100))));
        Assert.Equal(["MATCH.GROSS_MISMATCH"], Codes(await PostPurchaseInvoice(s, "i3", "SI-3", 499, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 40, 10, 400, pur.Code, 100))));
        Assert.Equal(["MATCH.QUANTITY_EXCEEDS_RECEIVED"], Codes(await PostPurchaseInvoice(s, "i5", "SI-5", 512.5m, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 41, 10, 410, pur.Code, 102.5m))));
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await new PurchaseInvoiceCommands(t.App).PostAsync(t.TenantId, Ctx(s, "i6", "sales.invoice"),
            new(t.CompanyId, s.Supplier, "SI-6", new DateOnly(2026, 3, 20), "DKK", 500, [new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 40, 10, 400, pur.Code, 100)]))));
        Assert.Equal(invoices, await t.ScalarAsync<long>("select count(*) from core.purchase_invoice where tenant_id = @t"));
        Assert.Equal(-400m, await BalanceAsync(s, s.GrIr));

        // the rest completes the receipt line: its item is cleared in full and the GR/IR account is empty
        var rest = await PostPurchaseInvoice(s, "i7", "SI-7", 500, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 40, 10, 400, pur.Code, 100));
        Assert.True(rest.Status == CommandStatus.Ok, Describe(rest));
        Assert.Equal(0m, await BalanceAsync(s, s.GrIr));
        Assert.Equal("CLEARED", await ItemStatusAsync(s, receipt.JournalDocumentId!.Value));
        Assert.Equal(["MATCH.QUANTITY_EXCEEDS_RECEIVED"], Codes(await PostPurchaseInvoice(s, "i8", "SI-8", 12.5m, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 1, 10, 10, pur.Code, 2.5m))));

        // the replay and the chains
        var replay = await PostPurchaseInvoice(s, "i1", "SI-1", 750, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 60, 10, 600, pur.Code, 150));
        Assert.True(replay.IdempotentReplay);
        Assert.Equal(m.PurchaseInvoiceId, replay.Value!.PurchaseInvoiceId);
        foreach (string chain in new[] { "LEDGER", "CLEARING", "STOCK" })
        {
            var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify));
        }
    }

    private static async Task<(OrderResult Purchase, OrderResult Sales)> DropshipOrdersAsync(S s, decimal qty, decimal cost, decimal price, string currency = "DKK")
    {
        var t = s.T;
        var purchase = await s.Orders.CreateAsync(OrderKind.Purchase, t.TenantId, Ctx(s, "dpo", "purchase.order"), new(
            D(("company_id", t.CompanyId), ("order_date", "2026-03-01"), ("order_currency", currency), ("supplier_partner_id", s.Supplier), ("ship_from_country", "DK")),
            [D(("item_id", s.Item), ("quantity", qty), ("unit_code", "C62"), ("unit_price", cost), ("destination_country", "DK"))]));
        Assert.True(purchase.Status == CommandStatus.Ok, Describe(purchase));
        var sales = await s.Orders.CreateAsync(OrderKind.Sales, t.TenantId, Ctx(s, "dso", "sales.order"), new(
            D(("company_id", t.CompanyId), ("order_date", "2026-03-01"), ("order_currency", "DKK"), ("customer_partner_id", s.Customer)),
            [D(("item_id", s.Item), ("quantity", qty), ("unit_code", "C62"), ("unit_price", price), ("destination_country", "DK"), ("fulfilment_type", "DROPSHIP"),
                ("dropship_purchase_order_id", purchase.Value!.OrderId), ("dropship_purchase_line_no", (short)1))]));
        Assert.True(sales.Status == CommandStatus.Ok, Describe(sales));
        return (purchase.Value, sales.Value!);
    }

    [Fact]
    public async Task ADropshipConfirmationCountsAsDeliveredAndReceivedAndPostsCogsAgainstTheClearingAccount()
    {
        var s = await SetupAsync();
        var t = s.T;
        await t.ExecuteAsync("""
            insert into core.number_series_assignment (tenant_id, company_id, document_type, series_id, effective_from, created_by)
              select @t, @c, m.ty, (select series_id from core.number_series where tenant_id = @t and series_code = m.sc), date '2026-01-01', 'test'
                from (values ('DROPSHIP_CONFIRMATION', 'FUL'), ('DROPSHIP_COST', 'STJ')) m(ty, sc)
            """);
        var (po, so) = await DropshipOrdersAsync(s, 10, 30, 50);
        var commands = new DropshipCommands(t.App);
        CommandContext Dctx(string key) => Ctx(s, key, "dropship.confirm");
        PostDropshipConfirmationRequest Confirm(decimal qty, string line = "D1") => new(t.CompanyId, new DateOnly(2026, 3, 12), [new(line, so.OrderId, 1, qty, "C62")], "SHIP-1", "CAR-1");
        async Task<decimal> Done(bool sales) => await t.ScalarAsync<decimal>($"select coalesce(sum(base_quantity), 0) from core.{(sales ? "sales" : "purchase")}_fulfilment_line where tenant_id = @t and {(sales ? "sales" : "purchase")}_order_id = '{(sales ? so.OrderId : po.OrderId)}'");

        // the purchase line shows the link; a delivery or a receipt of a dropship line is not the way
        Assert.Equal(so.OrderId, await t.ScalarAsync<Guid>($"select dropship_sales_order_id from core.purchase_order_line where tenant_id = @t and purchase_order_id = '{po.OrderId}' and line_no = 1"));
        Assert.Equal(["SCHEMA.INVALID_VALUE"], Codes(await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d0", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("L1", so.OrderId, 1, 1, "C62", s.Warehouse)]))));
        Assert.Equal(["SCHEMA.INVALID_VALUE"], Codes(await s.Cmds.PostReceiptAsync(t.TenantId, Ctx(s, "r0", "purchase.receive"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("L1", po.OrderId, 1, 1, "C62", s.Warehouse)]))));
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await commands.PostAsync(t.TenantId, Ctx(s, "p0", "sales.deliver"), Confirm(1))));
        Assert.Equal(["ORDER.OVER_DELIVERY"], Codes(await commands.PostAsync(t.TenantId, Dctx("p1"), Confirm(11))));

        // 4 of 10 at the purchase value 4 x 30 = 120: Dr COGS, Cr the clearing account (GR/IR), no stock moves
        var r = await commands.PostAsync(t.TenantId, Dctx("p2"), Confirm(4));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        var first = r.Value!.Confirmations.Single();
        Assert.Equal(120m, first.ValueLc);
        Assert.Equal((120m, -120m, 0m), (await BalanceAsync(s, s.Cogs), await BalanceAsync(s, s.GrIr), await BalanceAsync(s, s.Inventory)));
        Assert.Equal(0L, await t.ScalarAsync<long>("select count(*) from core.stock_document where tenant_id = @t"));
        Assert.Equal((4m, 4m), (await Done(true), await Done(false)));

        // the replay answers with the same confirmation, the limit counts what is confirmed
        var replay = await commands.PostAsync(t.TenantId, Dctx("p2"), Confirm(4));
        Assert.True(replay.IdempotentReplay && replay.Value!.Confirmations.Single().ConfirmationId == first.ConfirmationId, Describe(replay));
        Assert.Equal(["ORDER.OVER_DELIVERY"], Codes(await commands.PostAsync(t.TenantId, Dctx("p3"), Confirm(7))));
        var second = await commands.PostAsync(t.TenantId, Dctx("p4"), Confirm(6));
        Assert.True(second.Status == CommandStatus.Ok, Describe(second));
        Assert.Equal((300m, 10m), (await BalanceAsync(s, s.Cogs), await Done(true)));
        foreach (string chain in new[] { "LEDGER", "FULFILMENT" })
        {
            var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify) + string.Join(";", verify.Value?.Breaks.Select(b => b.Code + b.Detail) ?? []));
        }

        // the reversal: a mirror confirmation with negative quantity, the journal mirrored and its open item cleared against the original
        Assert.Equal(["REVERSAL.REASON_REQUIRED"], Codes(await commands.ReverseAsync(t.TenantId, Dctx("x0"), new(t.CompanyId, first.ConfirmationId, ""))));
        var rev = await commands.ReverseAsync(t.TenantId, Dctx("x1"), new(t.CompanyId, first.ConfirmationId, "CORRECTION"));
        Assert.True(rev.Status == CommandStatus.Ok, Describe(rev));
        Assert.Equal((180m, -180m, 6m), (await BalanceAsync(s, s.Cogs), await BalanceAsync(s, s.GrIr), await Done(true)));
        Assert.Equal("reversed", await t.ScalarAsync<string>($"select status from core.dropship_confirmation where tenant_id = @t and dropship_confirmation_id = '{first.ConfirmationId}'"));
        Assert.Equal(["REVERSAL.ALREADY_REVERSED"], Codes(await commands.ReverseAsync(t.TenantId, Dctx("x2"), new(t.CompanyId, first.ConfirmationId, "CORRECTION"))));
        Assert.Equal(["REVERSAL.TYPE_NOT_REVERSIBLE"], Codes(await commands.ReverseAsync(t.TenantId, Dctx("x3"), new(t.CompanyId, rev.Value!.ReversalId, "CORRECTION"))));
        // the quantity is free again
        Assert.Equal(CommandStatus.Ok, (await commands.PostAsync(t.TenantId, Dctx("p5"), Confirm(4, "D2"))).Status);
        foreach (string chain in new[] { "LEDGER", "FULFILMENT", "CLEARING" })
        {
            var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("w" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify) + string.Join(";", verify.Value?.Breaks.Select(b => b.Code + b.Detail) ?? []));
        }
    }

    [Fact]
    public async Task AutoReservationReservesBestEffortAtPlacementADeliveryConsumesItAndShortCloseAndChangesFollow()
    {
        var s = await SetupAsync();
        var t = s.T;
        await t.ExecuteAsync("insert into core.company_order_setting_version (tenant_id, company_id, effective_from, auto_reserve, created_by) values (@t, @c, date '2026-01-01', true, 'test')");
        var availability = new ReservationCommands(t.App);
        async Task<decimal> Available() => (await availability.AvailabilityAsync(t.TenantId, t.Context("av" + Guid.NewGuid().ToString("N")[..6], "read.inventory"), new(t.CompanyId, s.Item, s.Warehouse))).Value!.Available;
        async Task<decimal> ReservedOf(Guid order, int line) => await t.ScalarAsync<decimal>(
            $"select coalesce(sum(e.base_quantity), 0) from core.stock_reservation r join core.stock_reservation_event e on e.tenant_id = r.tenant_id and e.reservation_id = r.reservation_id where r.tenant_id = @t and r.demand_ref = '{order}/{line}'");

        // 6 pieces in stock, 10 ordered: 6 are reserved, 4 are the shortfall
        await DirectReceiptAsync(s, "stock1", 6, 10);
        var so = await s.Orders.CreateAsync(OrderKind.Sales, t.TenantId, Ctx(s, "so1", "sales.order"), new(
            D(("company_id", t.CompanyId), ("order_date", "2026-03-10"), ("order_currency", "DKK"), ("customer_partner_id", s.Customer)), [GoodsLine(s, 10, 50)]));
        Assert.True(so.Status == CommandStatus.Ok, Describe(so));
        var r1 = so.Value!.Reservations!.Single();
        Assert.Equal((1, 6m, 4m), (r1.LineNo, r1.ReservedBaseQuantity, r1.ShortfallBaseQuantity));
        Assert.Equal((6m, 0m), (await ReservedOf(so.Value.OrderId, 1), await Available()));

        // the delivery of 6 consumes the reservation (it could not issue reserved stock otherwise), and nothing is reserved after it
        var d = await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d1", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("L1", so.Value.OrderId, 1, 6, "C62", s.Warehouse)]));
        Assert.True(d.Status == CommandStatus.Ok, Describe(d));
        Assert.Equal((0m, 1L), (await ReservedOf(so.Value.OrderId, 1), await t.ScalarAsync<long>("select count(*) from core.stock_reservation_event where tenant_id = @t and event_type = 'CONSUME'")));

        // a short-close releases the reservation of a line
        await DirectReceiptAsync(s, "stock2", 5, 10);
        var second = await s.Orders.CreateAsync(OrderKind.Sales, t.TenantId, Ctx(s, "so2", "sales.order"), new(
            D(("company_id", t.CompanyId), ("order_date", "2026-03-10"), ("order_currency", "DKK"), ("customer_partner_id", s.Customer)), [GoodsLine(s, 5, 50)]));
        Assert.Equal((5m, 0m), (second.Value!.Reservations!.Single().ReservedBaseQuantity, await Available()));
        var closed = await s.Orders.CloseLineAsync(OrderKind.Sales, t.TenantId, Ctx(s, "c1", "sales.order"), new(second.Value.OrderId, second.Value.RowVersion, 1, "NOT_NEEDED"));
        Assert.True(closed.Status == CommandStatus.Ok, Describe(closed));
        Assert.Equal((0m, 5m), (await ReservedOf(second.Value.OrderId, 1), await Available()));

        // a smaller quantity reduces the reservation to what is still to be delivered, a change of warehouse releases it
        var third = await s.Orders.CreateAsync(OrderKind.Sales, t.TenantId, Ctx(s, "so3", "sales.order"), new(
            D(("company_id", t.CompanyId), ("order_date", "2026-03-10"), ("order_currency", "DKK"), ("customer_partner_id", s.Customer)), [GoodsLine(s, 5, 50)]));
        Assert.Equal(5m, await ReservedOf(third.Value!.OrderId, 1));
        var smaller = await s.Orders.ChangeAsync(OrderKind.Sales, t.TenantId, Ctx(s, "ch1", "sales.order"), new(third.Value.OrderId, third.Value.RowVersion, null, [new(1, D(("quantity", 3)))]));
        Assert.True(smaller.Status == CommandStatus.Ok, Describe(smaller));
        Assert.Equal((3m, 2m), (await ReservedOf(third.Value.OrderId, 1), await Available()));
        Guid other = await MasterAsync(s.T, "warehouses", "wh2", D(("company_id", t.CompanyId), ("code", "SEC"), ("name", "Second"), ("country_code", "DK")));
        var moved = await s.Orders.ChangeAsync(OrderKind.Sales, t.TenantId, Ctx(s, "ch2", "sales.order"), new(third.Value.OrderId, smaller.Value!.RowVersion, null, [new(1, D(("warehouse_id", other)))]));
        Assert.True(moved.Status == CommandStatus.Ok, Describe(moved));
        Assert.Equal((0m, 5m), (await ReservedOf(third.Value.OrderId, 1), await Available()));

        // F-IMPL-155: a reversed delivery puts the goods back on hand, and the open line is reserved again (the 3 still reserved of the third order are gone: it was moved)
        await DirectReceiptAsync(s, "stock3", 4, 10);
        var fourth = await s.Orders.CreateAsync(OrderKind.Sales, t.TenantId, Ctx(s, "so5", "sales.order"), new(
            D(("company_id", t.CompanyId), ("order_date", "2026-03-10"), ("order_currency", "DKK"), ("customer_partner_id", s.Customer)), [GoodsLine(s, 4, 50)]));
        Assert.Equal(4m, await ReservedOf(fourth.Value!.OrderId, 1));
        var delivered = await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d5", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("L1", fourth.Value.OrderId, 1, 4, "C62", s.Warehouse)]));
        Assert.True(delivered.Status == CommandStatus.Ok, Describe(delivered));
        Assert.Equal(0m, await ReservedOf(fourth.Value.OrderId, 1));
        var undone = await s.Cmds.ReverseDeliveryAsync(t.TenantId, Ctx(s, "dr5", "sales.deliver"), new(t.CompanyId, delivered.Value!.DocumentId, "CORRECTION"));
        Assert.True(undone.Status == CommandStatus.Ok, Describe(undone));
        Assert.Equal((4m, 5m), (await ReservedOf(fourth.Value.OrderId, 1), await Available()));

        // without the setting nothing is reserved
        await t.ExecuteAsync("insert into core.company_order_setting_version (tenant_id, company_id, effective_from, auto_reserve, created_by) values (@t, @c, date '2026-03-11', false, 'test')");
        var plain = await s.Orders.CreateAsync(OrderKind.Sales, t.TenantId, Ctx(s, "so4", "sales.order"), new(
            D(("company_id", t.CompanyId), ("order_date", "2026-03-12"), ("order_currency", "DKK"), ("customer_partner_id", s.Customer)), [GoodsLine(s, 2, 50)]));
        Assert.Null(plain.Value!.Reservations);
        Assert.Equal(0m, await ReservedOf(plain.Value.OrderId, 1));
    }

    [Fact]
    public async Task AutoReservationAlsoReservesATrackedItemALineAddedLaterAndGrowsWithTheQuantityOfItsLine()
    {
        var s = await SetupAsync();
        var t = s.T;
        await t.ExecuteAsync("insert into core.company_order_setting_version (tenant_id, company_id, effective_from, auto_reserve, created_by) values (@t, @c, date '2026-01-01', true, 'test')");
        Guid group = await t.ScalarAsync<Guid>("select item_group_id from core.item where tenant_id = @t and item_id = @i", ("i", s.Item));
        Guid lotItem = await MasterAsync(t, "items", "lot", D(("item_no", "LOT-R"), ("name", "Lot item"), ("item_type", "GOODS"), ("base_unit", "C62"), ("quantity_scale", 0), ("item_group_id", group), ("tracking_mode", "LOT")));
        await MasterAsync(t, "item-companies", "iclotr", D(("company_id", t.CompanyId), ("item_id", lotItem), ("valuation_method", "MOVING_AVERAGE")));
        var po = await s.Orders.CreateAsync(OrderKind.Purchase, t.TenantId, Ctx(s, "po", "purchase.order"), new(
            D(("company_id", t.CompanyId), ("order_date", "2026-03-01"), ("order_currency", "DKK"), ("supplier_partner_id", s.Supplier), ("ship_from_country", "DE")),
            [D(("item_id", lotItem), ("quantity", 20), ("unit_code", "C62"), ("unit_price", 10m), ("warehouse_id", s.Warehouse))]));
        Assert.True((await s.Cmds.PostReceiptAsync(t.TenantId, Ctx(s, "r1", "purchase.receive"), new(t.CompanyId, new DateOnly(2026, 3, 10), [new("R1", po.Value!.OrderId, 1, 20, "C62", Tracking: new StockTracking("L-1"))]))).Status == CommandStatus.Ok);
        async Task<decimal> ReservedOf(Guid order, int line) => await t.ScalarAsync<decimal>(
            $"select coalesce(sum(e.base_quantity), 0) from core.stock_reservation r join core.stock_reservation_event e on e.tenant_id = r.tenant_id and e.reservation_id = r.reservation_id where r.tenant_id = @t and r.demand_ref = '{order}/{line}'");

        // a tracked item is reserved at the warehouse, and a delivery of its lot consumes the reservation
        var so = await s.Orders.CreateAsync(OrderKind.Sales, t.TenantId, Ctx(s, "so1", "sales.order"), new(
            D(("company_id", t.CompanyId), ("order_date", "2026-03-10"), ("order_currency", "DKK"), ("customer_partner_id", s.Customer)), [W(GoodsLine(s, 8, 25m), "item_id", lotItem)]));
        Assert.True(so.Status == CommandStatus.Ok, Describe(so));
        Assert.Equal((8m, 0m), (so.Value!.Reservations!.Single().ReservedBaseQuantity, so.Value.Reservations!.Single().ShortfallBaseQuantity));
        Assert.Equal(8m, await ReservedOf(so.Value.OrderId, 1));

        // a quantity that grows tops the reservation up with what is available (12 on hand are free: 20 - 8)
        var grown = await s.Orders.ChangeAsync(OrderKind.Sales, t.TenantId, Ctx(s, "ch1", "sales.order"), new(so.Value.OrderId, so.Value.RowVersion, null, [new(1, D(("quantity", 15)))]));
        Assert.True(grown.Status == CommandStatus.Ok, Describe(grown));
        Assert.Equal(15m, await ReservedOf(so.Value.OrderId, 1));
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.stock_reservation where tenant_id = @t and demand_ref = @d", ("d", $"{so.Value.OrderId}/1")));
        var tooMuch = await s.Orders.ChangeAsync(OrderKind.Sales, t.TenantId, Ctx(s, "ch2", "sales.order"), new(so.Value.OrderId, grown.Value!.RowVersion, null, [new(1, D(("quantity", 30)))]));
        Assert.Equal(20m, await ReservedOf(so.Value.OrderId, 1));   // best effort: all that is on hand, the rest is the shortfall

        // the delivery of the lot consumes it
        var d = await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d1", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("D1", so.Value.OrderId, 1, 5, "C62", Tracking: new StockTracking("L-1"))]));
        Assert.True(d.Status == CommandStatus.Ok, Describe(d));
        Assert.Equal(15m, await ReservedOf(so.Value.OrderId, 1));

        // a line added later is reserved when there is stock (all 15 on hand are reserved by the first line: nothing is left, the quantity is the shortfall)
        var added = await s.Orders.AddLineAsync(OrderKind.Sales, t.TenantId, Ctx(s, "al1", "sales.order"), new(so.Value.OrderId, tooMuch.Value!.RowVersion, W(GoodsLine(s, 4, 25m), "item_id", lotItem)));
        Assert.True(added.Status == CommandStatus.Ok, Describe(added));
        Assert.Equal((0m, 4m), (added.Value!.Reservations!.Single().ReservedBaseQuantity, added.Value.Reservations!.Single().ShortfallBaseQuantity));
    }

    [Fact]
    public async Task ASupplierInvoiceAndCreditNoteOfAServiceCanBeInAForeignCurrencyAndAStockLineThatWaitsForItsReceiptCannot()
    {
        var s = await SetupAsync();
        var t = s.T;
        await t.ExecuteAsync("insert into core.exchange_rate (tenant_id, rate_type, from_currency, to_currency, valid_from, rate) values (@t, 'SPOT', 'USD', 'DKK', date '2026-03-20', 7.0), (@t, 'SPOT', 'USD', 'EUR', date '2026-03-20', 0.9), (@t, 'SPOT', 'USD', 'DKK', date '2026-03-25', 7.0), (@t, 'SPOT', 'USD', 'EUR', date '2026-03-25', 0.9)");
        var pur = await PurchaseSetupAsync(s);
        var created = await s.Orders.CreateAsync(OrderKind.Purchase, t.TenantId, Ctx(s, "po-usd", "purchase.order"), new(
            D(("company_id", t.CompanyId), ("order_date", "2026-03-01"), ("order_currency", "USD"), ("supplier_partner_id", s.Supplier), ("ship_from_country", "DK")),
            [D(("item_id", s.Service), ("quantity", 10), ("unit_code", "HUR"), ("unit_price", 500), ("destination_country", "DK"))]));
        Assert.True(created.Status == CommandStatus.Ok, Describe(created));
        var po = created.Value!;
        var commands = new PurchaseInvoiceCommands(t.App);
        Task<CommandResult<PurchaseInvoiceResult>> Invoice(string key, string number, string currency, decimal gross, PurchaseInvoiceLineInput[] lines, params PurchaseChargeInput[] charges) =>
            commands.PostAsync(t.TenantId, Ctx(s, key, "purchase.invoice"), new PostPurchaseInvoiceRequest(t.CompanyId, s.Supplier, number, new DateOnly(2026, 3, 20), currency, gross, lines, Charges: charges));

        // the currency of the invoice is the currency of the order
        Assert.Equal(["SCHEMA.INVALID_VALUE"], Codes(await Invoice("i0", "SI-0", "DKK", 8750, [new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 2, 500, 1000, pur.Code, 250)])));

        // 2 hours at 500 USD: 1000 net and 250 tax in USD, in local currency at 7.0 (the rate of the invoice date)
        var r = await Invoice("i1", "SI-1", "USD", 1250, [new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 2, 500, 1000, pur.Code, 250)]);
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        var m = r.Value!;
        Assert.Equal("USD", await t.ScalarAsync<string>($"select transaction_currency from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'"));
        Assert.Equal((1000m, 7000m, -1250m, -8750m), (
            await t.ScalarAsync<decimal>($"select amount_tc from core.journal_line where tenant_id = @t and document_id = '{m.JournalDocumentId}' and account_id = '{pur.Expense}'"),
            await t.ScalarAsync<decimal>($"select amount_lc from core.journal_line where tenant_id = @t and document_id = '{m.JournalDocumentId}' and account_id = '{pur.Expense}'"),
            await t.ScalarAsync<decimal>($"select amount_tc from core.journal_line where tenant_id = @t and document_id = '{m.JournalDocumentId}' and account_id = '{pur.Payable}'"),
            await t.ScalarAsync<decimal>($"select amount_lc from core.journal_line where tenant_id = @t and document_id = '{m.JournalDocumentId}' and account_id = '{pur.Payable}'")));
        Assert.Equal("USD", await t.ScalarAsync<string>($"select currency from core.purchase_invoice where tenant_id = @t and purchase_invoice_id = '{m.PurchaseInvoiceId}'"));

        // a credit note takes the currency of the invoice
        var credit = await PostCredit(s, "c1", "CN-1", m.PurchaseInvoiceId, 250, new PurchaseCreditLineInput("C1", 1, 200, 50));
        Assert.True(credit.Status == CommandStatus.Ok, Describe(credit));
        Assert.Equal((200m, 1400m), (
            await t.ScalarAsync<decimal>($"select -amount_tc from core.journal_line where tenant_id = @t and document_id = '{credit.Value!.JournalDocumentId}' and account_id = '{pur.Expense}'"),
            await t.ScalarAsync<decimal>($"select -amount_lc from core.journal_line where tenant_id = @t and document_id = '{credit.Value.JournalDocumentId}' and account_id = '{pur.Expense}'")));
        Assert.Equal(["ORDER.CREDIT_EXCEEDS_INVOICED"], Codes(await PostCredit(s, "c2", "CN-2", m.PurchaseInvoiceId, 1125, new PurchaseCreditLineInput("C1", 1, 900, 225))));

        // the reversals mirror the documents in their currency
        Assert.Equal(CommandStatus.Ok, (await ReverseCredit(s, "rc", credit.Value.CreditNoteId)).Status);
        var rev = await ReversePurchaseInvoice(s, "rv", m.PurchaseInvoiceId);
        Assert.True(rev.Status == CommandStatus.Ok, Describe(rev));

        foreach (string chain in new[] { "LEDGER", "CLEARING" })
        {
            var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify));
        }
    }

    [Fact]
    public async Task ADropshipLineIsInvoicedByTheQuantityItsConfirmationsCountAsDeliveredAndProtectsThem()
    {
        var s = await SetupAsync();
        var t = s.T;
        await t.ExecuteAsync("""
            insert into core.number_series_assignment (tenant_id, company_id, document_type, series_id, effective_from, created_by)
              select @t, @c, m.ty, (select series_id from core.number_series where tenant_id = @t and series_code = m.sc), date '2026-01-01', 'test'
                from (values ('DROPSHIP_CONFIRMATION', 'FUL'), ('DROPSHIP_COST', 'STJ')) m(ty, sc)
            """);
        var inv = await InvoiceSetupAsync(s);
        var (_, so) = await DropshipOrdersAsync(s, 10, 30, 50);
        var commands = new DropshipCommands(t.App);
        async Task<DropshipConfirmationResult> Confirm(string key, decimal qty)
        {
            var c = await commands.PostAsync(t.TenantId, Ctx(s, key, "dropship.confirm"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("D1", so.OrderId, 1, qty, "C62")]));
            Assert.True(c.Status == CommandStatus.Ok, Describe(c));
            return c.Value!;
        }

        // nothing is confirmed yet, so nothing is open to invoice
        Assert.Equal(["ORDER.INVOICE_EXCEEDS_OPEN"], Codes(await Invoice(s, "i0", new SalesInvoiceLineInput("L1", so.OrderId, 1))));
        var first = await Confirm("c1", 4);

        // 4 are confirmed: 4 at 50 = 200 net, tax 50
        Assert.Equal(["SCHEMA.INVALID_VALUE"], Codes(await Invoice(s, "i1", new SalesInvoiceLineInput("L1", so.OrderId, 1, DeliveryLineRefs: [new(Guid.NewGuid(), 1)]))));
        var r = await Invoice(s, "i2", new SalesInvoiceLineInput("L1", so.OrderId, 1));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        Assert.Equal((200m, 50m, 250m), (r.Value!.NetAmount, r.Value.TaxAmount, r.Value.GrossAmount));
        Assert.Equal(["ORDER.INVOICE_EXCEEDS_OPEN"], Codes(await Invoice(s, "i3", new SalesInvoiceLineInput("L1", so.OrderId, 1))));

        // the confirmed quantity is invoiced: the confirmation cannot be reversed until the invoice is
        Assert.Equal(["ORDER.DELIVERY_INVOICED"], Codes(await commands.ReverseAsync(t.TenantId, Ctx(s, "x1", "dropship.confirm"), new(t.CompanyId, first.Confirmations[0].ConfirmationId, "CORRECTION"))));
        var rev = await new SalesInvoiceCommands(t.App).ReverseAsync(t.TenantId, Ctx(s, "ri", "sales.invoice"), new(t.CompanyId, r.Value.SalesInvoiceId, "CORRECTION"));
        Assert.True(rev.Status == CommandStatus.Ok, Describe(rev));
        var reversed = await commands.ReverseAsync(t.TenantId, Ctx(s, "x2", "dropship.confirm"), new(t.CompanyId, first.Confirmations[0].ConfirmationId, "CORRECTION"));
        Assert.True(reversed.Status == CommandStatus.Ok, Describe(reversed));
        foreach (string chain in new[] { "LEDGER", "FULFILMENT" })
        {
            var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify));
        }
    }

    [Fact]
    public async Task ASupplierInvoiceMatchesTheDropshipConfirmationAndPostsTheWholeDifferenceToCogs()
    {
        var s = await SetupAsync();
        var t = s.T;
        await t.ExecuteAsync("""
            insert into core.number_series_assignment (tenant_id, company_id, document_type, series_id, effective_from, created_by)
              select @t, @c, m.ty, (select series_id from core.number_series where tenant_id = @t and series_code = m.sc), date '2026-01-01', 'test'
                from (values ('DROPSHIP_CONFIRMATION', 'FUL'), ('DROPSHIP_COST', 'STJ')) m(ty, sc)
            """);
        var pur = await PurchaseSetupAsync(s);
        var (po, so) = await DropshipOrdersAsync(s, 10, 30, 50);
        var commands = new DropshipCommands(t.App);
        async Task<DropshipConfirmationResult> Confirm(string key, decimal qty) =>
            (await commands.PostAsync(t.TenantId, Ctx(s, key, "dropship.confirm"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("D1", so.OrderId, 1, qty, "C62")]))).Value!;

        // nothing is confirmed, so nothing can be invoiced
        Assert.Equal(["MATCH.QUANTITY_EXCEEDS_RECEIVED"], Codes(await PostPurchaseInvoice(s, "i0", "SI-0", 160, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 4, 32, 128, pur.Code, 32))));
        var first = await Confirm("c1", 4);
        Assert.Equal((120m, -120m), (await BalanceAsync(s, s.Cogs), await BalanceAsync(s, s.GrIr)));

        // 4 at 32 against the confirmation at 30: the clearing credit of 120 is cleared against the invoice, the difference of 8 is cost of goods sold, no stock moves
        var r = await PostPurchaseInvoice(s, "i1", "SI-1", 160, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 4, 32, 128, pur.Code, 32));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        var m = r.Value!;
        Assert.Equal((128m, 0m, -160m), (await BalanceAsync(s, s.Cogs), await BalanceAsync(s, s.GrIr), await SumOfAsync(s, m.JournalDocumentId, pur.Payable)));
        Assert.Equal("CLEARED", await ItemStatusAsync(s, first.Confirmations[0].JournalDocumentId));
        Assert.Equal((first.Confirmations[0].ConfirmationId, 8m, 0m, 8m, true), (
            await t.ScalarAsync<Guid>($"select dropship_confirmation_id from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{m.PurchaseInvoiceId}'"),
            await t.ScalarAsync<decimal>($"select dropship_part_lc from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{m.PurchaseInvoiceId}'"),
            await t.ScalarAsync<decimal>($"select on_hand_part_lc from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{m.PurchaseInvoiceId}'"),
            await t.ScalarAsync<decimal>($"select price_difference_lc from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{m.PurchaseInvoiceId}'"),
            m.StockDocumentId is null));

        // the quantity is invoiced once; what is confirmed later can be invoiced
        Assert.Equal(["MATCH.QUANTITY_EXCEEDS_RECEIVED"], Codes(await PostPurchaseInvoice(s, "i2", "SI-2", 40, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 1, 32, 32, pur.Code, 8))));
        await Confirm("c2", 6);
        var again = await PostPurchaseInvoice(s, "i3", "SI-3", 225, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 6, 30, 180, pur.Code, 45));
        Assert.True(again.Status == CommandStatus.Ok, Describe(again));
        Assert.Equal((308m, 0m), (await BalanceAsync(s, s.Cogs), await BalanceAsync(s, s.GrIr)));

        // the invoice protects the confirmation until it is reversed
        Assert.Equal(["ORDER.DELIVERY_INVOICED"], Codes(await commands.ReverseAsync(t.TenantId, Ctx(s, "x1", "dropship.confirm"), new(t.CompanyId, first.Confirmations[0].ConfirmationId, "CORRECTION"))));
        var rev = await ReversePurchaseInvoice(s, "rv1", m.PurchaseInvoiceId);
        Assert.True(rev.Status == CommandStatus.Ok, Describe(rev));
        Assert.Equal((300m, -120m, "OPEN"), (await BalanceAsync(s, s.Cogs), await BalanceAsync(s, s.GrIr), await ItemStatusAsync(s, first.Confirmations[0].JournalDocumentId)));
        var reversed = await commands.ReverseAsync(t.TenantId, Ctx(s, "x2", "dropship.confirm"), new(t.CompanyId, first.Confirmations[0].ConfirmationId, "CORRECTION"));
        Assert.True(reversed.Status == CommandStatus.Ok, Describe(reversed));
        foreach (string chain in new[] { "LEDGER", "CLEARING", "FULFILMENT" })
        {
            var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify) + string.Join(";", verify.Value?.Breaks.Select(b => b.Code + b.Detail) ?? []));
        }
    }

    [Fact]
    public async Task ADropshipInvoiceLineCanBeCreditedByAmountToCogsAndItsGrIrResidualCanBeQueriedAndWrittenOff()
    {
        var s = await SetupAsync();
        var t = s.T;
        await t.ExecuteAsync("""
            insert into core.number_series_assignment (tenant_id, company_id, document_type, series_id, effective_from, created_by)
              select @t, @c, m.ty, (select series_id from core.number_series where tenant_id = @t and series_code = m.sc), date '2026-01-01', 'test'
                from (values ('DROPSHIP_CONFIRMATION', 'FUL'), ('DROPSHIP_COST', 'STJ')) m(ty, sc)
            """);
        var pur = await PurchaseSetupAsync(s);
        Guid wo = await WriteOffSetupAsync(s);
        var (po, so) = await DropshipOrdersAsync(s, 10, 30, 50);
        var commands = new DropshipCommands(t.App);
        async Task<DropshipConfirmationResult> Confirm(string key, decimal qty) =>
            (await commands.PostAsync(t.TenantId, Ctx(s, key, "dropship.confirm"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("D1", so.OrderId, 1, qty, "C62")]))).Value!;
        var purchase = new PurchaseInvoiceCommands(t.App);
        Task<CommandResult<GrIrQueryResult>> Query(GrIrQueryRequest req) => purchase.QueryGrIrAsync(t.TenantId, Ctx(s, "q" + Guid.NewGuid().ToString("N")[..8], "read.orders"), req);

        // 4 confirmed and not invoiced: the residual of the clearing credit is listed with the source DROPSHIP and reconciles to the ledger
        var c1 = await Confirm("c1", 4);
        var open = (await Query(new(t.CompanyId, AsOf: new DateOnly(2026, 3, 20)))).Value!;
        var item = Assert.Single(open.Items);
        Assert.Equal(("DROPSHIP", c1.Confirmations[0].ConfirmationId, -120m, s.Supplier, true), (item.SourceKind, item.SourceId, item.ResidualLc, item.SupplierPartnerId, open.Reconciles));
        Assert.Single((await Query(new(t.CompanyId, PurchaseOrderId: po.OrderId))).Value!.Items);

        // a residual that no invoice will match is written off through the order line
        var w = await WriteOff(s, "w1", -120m, po.OrderId);
        Assert.True(w.Status == CommandStatus.Ok, Describe(w));
        Assert.Equal((0m, -120m, 120m), (await BalanceAsync(s, s.GrIr), await BalanceAsync(s, wo), await BalanceAsync(s, s.Cogs)));   // the released liability is a credit on the write-off account
        Assert.Equal("WRITTEN_OFF", (await Query(new(t.CompanyId, State: "ALL"))).Value!.Items.Single(i => i.SourceKind == "DROPSHIP" && i.ResidualLc == 0m || i.SourceKind == "DROPSHIP").State);
        Assert.Equal(CommandStatus.Ok, (await ReverseWriteOff(s, "w2", w.Value!.JournalDocumentId)).Status);

        // the rest is confirmed and invoiced at 32: 320 against 300, the difference of 20 is cost of goods sold
        await Confirm("c2", 6);
        var inv = await PostPurchaseInvoice(s, "i1", "SI-1", 400, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 10, 32, 320, pur.Code, 80));
        Assert.True(inv.Status == CommandStatus.Ok, Describe(inv));
        Assert.Equal((320m, 0m), (await BalanceAsync(s, s.Cogs), await BalanceAsync(s, s.GrIr)));

        // a price credit of 40 net on the invoice line: all of it is cost of goods sold, the GR/IR pair nets, and no stock moves
        var credit = await PostCredit(s, "cr1", "CN-1", inv.Value!.PurchaseInvoiceId, 50, new PurchaseCreditLineInput("C1", 1, 40, 10));
        Assert.True(credit.Status == CommandStatus.Ok, Describe(credit));
        Assert.Equal((280m, 0m), (await BalanceAsync(s, s.Cogs), await BalanceAsync(s, s.GrIr)));
        Assert.Null(credit.Value!.StockDocumentId);
        Assert.Equal((-40m, 0m, true), (
            await t.ScalarAsync<decimal>($"select dropship_part_lc from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{credit.Value.CreditNoteId}'"),
            await t.ScalarAsync<decimal>($"select on_hand_part_lc from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{credit.Value.CreditNoteId}'"),
            await t.ScalarAsync<bool>($"select dropship_confirmation_id is not null from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{credit.Value.CreditNoteId}'")));
        Assert.Equal(["CONFIG.INVALID_REFERENCE"], Codes(await new PurchaseInvoiceCommands(t.App).PostCreditNoteAsync(t.TenantId, Ctx(s, "cr2", "purchase.invoice"),
            new(t.CompanyId, inv.Value.PurchaseInvoiceId, "RETURN", "CN-2", new DateOnly(2026, 3, 25), 12.5m, "RETURN", [new PurchaseCreditLineInput("C1", 1, 10, 2.5m, ReturnId: Guid.NewGuid(), ReturnLineNo: 1, Quantity: 1)]))));
        var back = await ReverseCredit(s, "rcr", credit.Value.CreditNoteId);
        Assert.True(back.Status == CommandStatus.Ok, Describe(back));
        Assert.Equal((320m, 0m), (await BalanceAsync(s, s.Cogs), await BalanceAsync(s, s.GrIr)));
        foreach (string chain in new[] { "LEDGER", "CLEARING", "FULFILMENT" })
        {
            var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify));
        }
    }

    [Fact]
    public async Task ADropshipConfirmationIsReturnedByASalesReturnWithJournalAndAPurchaseReturnWithoutAndBothAreReversible()
    {
        var s = await SetupAsync();
        var t = s.T;
        await t.ExecuteAsync("""
            insert into core.number_series_assignment (tenant_id, company_id, document_type, series_id, effective_from, created_by)
              select @t, @c, m.ty, (select series_id from core.number_series where tenant_id = @t and series_code = m.sc), date '2026-01-01', 'test'
                from (values ('DROPSHIP_CONFIRMATION', 'FUL'), ('DROPSHIP_COST', 'STJ')) m(ty, sc)
            """);
        var (_, so) = await DropshipOrdersAsync(s, 10, 30, 50);
        var dropship = new DropshipCommands(t.App);
        var confirmed = (await dropship.PostAsync(t.TenantId, Ctx(s, "c1", "dropship.confirm"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("D1", so.OrderId, 1, 10, "C62")]))).Value!.Confirmations[0];
        var returns = new ReturnCommands(t.App);
        Task<CommandResult<FulfilmentResult>> SalesReturn(string key, decimal qty) => returns.PostSalesReturnAsync(t.TenantId, Ctx(s, key, "sales.return"),
            new(t.CompanyId, new DateOnly(2026, 3, 14), [new("R1", Guid.Empty, 0, qty, "C62", "DAMAGED", DropshipConfirmationId: confirmed.ConfirmationId)]));
        Task<CommandResult<FulfilmentResult>> PurchaseReturn(string key, decimal qty) => returns.PostPurchaseReturnAsync(t.TenantId, Ctx(s, key, "purchase.return"),
            new(t.CompanyId, new DateOnly(2026, 3, 14), [new("R1", Guid.Empty, 0, qty, "C62", "DAMAGED", DropshipConfirmationId: confirmed.ConfirmationId)]));
        Assert.Equal((300m, -300m), (await BalanceAsync(s, s.Cogs), await BalanceAsync(s, s.GrIr)));

        // a sales return of 4: 4 of 10 is 120 of the value 300: Dr the clearing account, Cr COGS, no stock moves
        var r1 = await SalesReturn("sr1", 4);
        Assert.True(r1.Status == CommandStatus.Ok, Describe(r1));
        Assert.Equal((180m, -180m, 120m, 6m), (await BalanceAsync(s, s.Cogs), await BalanceAsync(s, s.GrIr), r1.Value!.Lines[0].ValueLc ?? 0m, r1.Value.Lines[0].OpenBaseQuantity));
        Assert.Null(r1.Value.StockDocumentId);
        Assert.Equal(["ORDER.RETURN_EXCEEDS_DELIVERED"], Codes(await SalesReturn("sr2", 7)));
        var replay = await SalesReturn("sr1", 4);
        Assert.True(replay.IdempotentReplay && replay.Value!.DocumentId == r1.Value.DocumentId, Describe(replay));

        // the return that completes the confirmation takes the rest of its value
        var r2 = await SalesReturn("sr3", 6);
        Assert.True(r2.Status == CommandStatus.Ok, Describe(r2));
        Assert.Equal(0m, await BalanceAsync(s, s.Cogs));
        Assert.Equal(180m, r2.Value!.Lines[0].ValueLc ?? 0m);

        // the purchase side is capped by the confirmed quantity too and posts no journal
        long journalsBefore = await t.ScalarAsync<long>("select count(*) from core.journal_document where tenant_id = @t");
        var p1 = await PurchaseReturn("pr1", 3);
        Assert.True(p1.Status == CommandStatus.Ok, Describe(p1));
        Assert.Null(p1.Value!.JournalDocumentId);
        Assert.Equal(journalsBefore, await t.ScalarAsync<long>("select count(*) from core.journal_document where tenant_id = @t"));
        Assert.Equal(["ORDER.RETURN_EXCEEDS_DELIVERED"], Codes(await PurchaseReturn("pr2", 8)));

        // a confirmation that is returned cannot be reversed, and the returns are reversed in turn
        Assert.Equal(["ORDER.DELIVERY_RETURNED"], Codes(await dropship.ReverseAsync(t.TenantId, Ctx(s, "x0", "dropship.confirm"), new(t.CompanyId, confirmed.ConfirmationId, "CORRECTION"))));
        var back = await returns.ReverseSalesReturnAsync(t.TenantId, Ctx(s, "rs1", "sales.return"), new(t.CompanyId, r1.Value.DocumentId, "CORRECTION"));
        Assert.True(back.Status == CommandStatus.Ok, Describe(back));
        Assert.Equal(120m, await BalanceAsync(s, s.Cogs));
        Assert.Equal(["ORDER.RETURN_ALREADY_REVERSED"], Codes(await returns.ReverseSalesReturnAsync(t.TenantId, Ctx(s, "rs2", "sales.return"), new(t.CompanyId, r1.Value.DocumentId, "CORRECTION"))));
        Assert.Equal(CommandStatus.Ok, (await returns.ReverseSalesReturnAsync(t.TenantId, Ctx(s, "rs3", "sales.return"), new(t.CompanyId, r2.Value.DocumentId, "CORRECTION"))).Status);
        Assert.Equal(CommandStatus.Ok, (await returns.ReversePurchaseReturnAsync(t.TenantId, Ctx(s, "rp1", "purchase.return"), new(t.CompanyId, p1.Value.DocumentId, "CORRECTION"))).Status);
        Assert.Equal((300m, -300m), (await BalanceAsync(s, s.Cogs), await BalanceAsync(s, s.GrIr)));
        var reversed = await dropship.ReverseAsync(t.TenantId, Ctx(s, "x1", "dropship.confirm"), new(t.CompanyId, confirmed.ConfirmationId, "CORRECTION"));
        Assert.True(reversed.Status == CommandStatus.Ok, Describe(reversed));
        foreach (string chain in new[] { "LEDGER", "FULFILMENT" })
        {
            var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify) + string.Join(";", verify.Value?.Breaks.Select(b => b.Code + b.Detail) ?? []));
        }
    }

    [Fact]
    public async Task AReceiptPricedInAForeignCurrencyIsValuedAtTheRateOfTheDateAndPostsTheGrIrCreditInThatCurrency()
    {
        var s = await SetupAsync();
        var t = s.T;
        await t.ExecuteAsync("insert into core.exchange_rate (tenant_id, rate_type, from_currency, to_currency, valid_from, rate) values (@t, 'SPOT', 'USD', 'DKK', date '2026-03-10', 7.0), (@t, 'SPOT', 'USD', 'EUR', date '2026-03-10', 0.9)");
        var stock = new StockCommands(t.App);
        var r = await stock.PostAsync(t.TenantId, Ctx(s, "fx1", "stock.post"), new PostStockDocumentRequest(t.CompanyId, "RECEIPT", new DateOnly(2026, 3, 10), new DateOnly(2026, 3, 10),
            [new StockLineInput("D1", s.Item, s.Warehouse, 10, "C62", UnitPrice: 10m, Currency: "USD")]));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        var m = r.Value!;
        // 10 at 10 USD = 100 USD, 700 DKK at 7.0: inventory in local currency, the GR/IR credit in USD
        Assert.Equal((700m, -700m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr)));
        Assert.Equal((100m, 700m, "USD"), (
            await t.ScalarAsync<decimal>($"select value_tc from core.stock_movement where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"),
            await t.ScalarAsync<decimal>($"select value_lc from core.stock_movement where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"),
            await t.ScalarAsync<string>($"select currency_tc from core.stock_document where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'")));
        Assert.Equal(("USD", -100m, -700m), (
            await t.ScalarAsync<string>($"select transaction_currency from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'"),
            await t.ScalarAsync<decimal>($"select amount_tc from core.journal_line where tenant_id = @t and document_id = '{m.JournalDocumentId}' and account_id = '{s.GrIr}'"),
            await t.ScalarAsync<decimal>($"select amount_lc from core.journal_line where tenant_id = @t and document_id = '{m.JournalDocumentId}' and account_id = '{s.GrIr}'")));

        // an issue takes the local value, a foreign currency on anything but a receipt is refused, and a mix of currencies too
        Assert.Equal(["LIMIT.STOCK_FOREIGN_CURRENCY_NOT_BUILT"], Codes(await stock.PostAsync(t.TenantId, Ctx(s, "fx2", "stock.post"), new PostStockDocumentRequest(t.CompanyId, "ADJUSTMENT", new DateOnly(2026, 3, 10), new DateOnly(2026, 3, 10),
            [new StockLineInput("D1", s.Item, s.Warehouse, 1, "C62", UnitPrice: 10m, Currency: "USD", Adjustment: new StockAdjustment("DELTA", "IN"))], ReasonCode: "FOUND"))));
        Assert.Equal(["SCHEMA.INVALID_VALUE"], Codes(await stock.PostAsync(t.TenantId, Ctx(s, "fx3", "stock.post"), new PostStockDocumentRequest(t.CompanyId, "RECEIPT", new DateOnly(2026, 3, 10), new DateOnly(2026, 3, 10),
            [new StockLineInput("D1", s.Item, s.Warehouse, 1, "C62", UnitPrice: 10m, Currency: "USD"), new StockLineInput("D2", s.Item, s.Warehouse, 1, "C62", UnitPrice: 10m)]))));
        var issue = await stock.PostAsync(t.TenantId, Ctx(s, "fx4", "stock.post"), new PostStockDocumentRequest(t.CompanyId, "ISSUE", new DateOnly(2026, 3, 11), new DateOnly(2026, 3, 11),
            [new StockLineInput("I1", s.Item, s.Warehouse, 4, "C62")]));
        Assert.True(issue.Status == CommandStatus.Ok, Describe(issue));
        Assert.Equal((420m, 280m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.Cogs)));

        // the reversal of the receipt would take back what is consumed; the unconsumed rest of another receipt reverses in its currency
        var second = await stock.PostAsync(t.TenantId, Ctx(s, "fx5", "stock.post"), new PostStockDocumentRequest(t.CompanyId, "RECEIPT", new DateOnly(2026, 3, 10), new DateOnly(2026, 3, 10),
            [new StockLineInput("D1", s.Item, s.Warehouse, 5, "C62", UnitPrice: 8m, Currency: "USD")]));
        Assert.True(second.Status == CommandStatus.Ok, Describe(second));
        var rev = await stock.ReverseAsync(t.TenantId, Ctx(s, "fx6", "stock.reverse"), new(t.CompanyId, second.Value!.StockDocumentId, "CORRECTION"));
        Assert.True(rev.Status == CommandStatus.Ok, Describe(rev));
        Assert.Equal((420m, -700m + 0m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr)));
        foreach (string chain in new[] { "LEDGER", "STOCK" })
        {
            var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify) + string.Join(";", verify.Value?.Breaks.Select(b => b.Code + b.Detail) ?? []));
        }
    }

    [Fact]
    public async Task AReceiptOfAForeignCurrencyPurchaseOrderIsInvoicedAtTheInvoiceRateAndTheDifferenceIsRealised()
    {
        var s = await SetupAsync();
        var t = s.T;
        var pur = await PurchaseSetupAsync(s);
        await t.ExecuteAsync("insert into core.exchange_rate (tenant_id, rate_type, from_currency, to_currency, valid_from, rate) values (@t, 'SPOT', 'USD', 'DKK', date '2026-03-10', 7.0), (@t, 'SPOT', 'USD', 'EUR', date '2026-03-10', 0.9)");
        var created = await s.Orders.CreateAsync(OrderKind.Purchase, t.TenantId, Ctx(s, "po-usd", "purchase.order"), new(
            D(("company_id", t.CompanyId), ("order_date", "2026-03-01"), ("order_currency", "USD"), ("supplier_partner_id", s.Supplier), ("ship_from_country", "DK")),
            [D(("item_id", s.Item), ("quantity", 30), ("unit_code", "C62"), ("unit_price", 10), ("warehouse_id", s.Warehouse), ("destination_country", "DK"))]));
        Assert.True(created.Status == CommandStatus.Ok, Describe(created));
        var po = created.Value!;

        // 10 of 30 at 10 USD: 100 USD, 700 DKK at 7.0, the GR/IR credit in USD
        var receipt = await s.Cmds.PostReceiptAsync(t.TenantId, Ctx(s, "r1", "purchase.receive"), new(t.CompanyId, new DateOnly(2026, 3, 10), [new("R1", po.OrderId, 1, 10, "C62", s.Warehouse)]));
        Assert.True(receipt.Status == CommandStatus.Ok, Describe(receipt));
        var m = receipt.Value!;
        Assert.Equal((700m, -700m, 700m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr), m.Lines[0].ValueLc ?? 0m));
        Assert.Equal(("USD", -100m, "USD", 10m), (
            await t.ScalarAsync<string>($"select transaction_currency from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'"),
            await t.ScalarAsync<decimal>($"select amount_tc from core.journal_line where tenant_id = @t and document_id = '{m.JournalDocumentId}' and account_id = '{s.GrIr}'"),
            await t.ScalarAsync<string>($"select currency from core.purchase_receipt_line where tenant_id = @t and receipt_id = '{m.DocumentId}'"),
            await t.ScalarAsync<decimal>($"select unit_price from core.purchase_receipt_line where tenant_id = @t and receipt_id = '{m.DocumentId}'")));


        // the invoice at the rate of its date (7.2 against 7.0): the GR/IR item is cleared and the 20 DKK difference is the realised exchange difference, not a price difference
        Guid clrSeries = Guid.NewGuid();
        await t.ExecuteAsync("insert into core.exchange_rate (tenant_id, rate_type, from_currency, to_currency, valid_from, rate) values (@t, 'SPOT', 'USD', 'DKK', date '2026-03-20', 7.2), (@t, 'SPOT', 'USD', 'EUR', date '2026-03-20', 0.9); " +
            "insert into core.number_series (tenant_id, company_id, series_id, series_code, prefix, include_fiscal_year, separator, number_length, is_legal) values (@t, @c, @s, 'GL-CLR', 'CL', true, '-', 6, true); " +
            "insert into core.number_series_assignment (tenant_id, company_id, document_type, series_id, effective_from, created_by) values (@t, @c, 'CLEARING', @s, date '2026-01-01', 'test'); " +
            "insert into core.number_range_counter (tenant_id, company_id, series_id, fiscal_year, last_number) values (@t, @c, @s, 2026, 0); " +
            "insert into core.number_series (tenant_id, company_id, series_id, series_code, prefix, include_fiscal_year, separator, number_length, is_legal) values (@t, @c, @s2, 'GL-CLRR', 'CR', true, '-', 6, true); " +
            "insert into core.number_series_assignment (tenant_id, company_id, document_type, series_id, effective_from, created_by) values (@t, @c, 'CLEARING_RESET', @s2, date '2026-01-01', 'test'); " +
            "insert into core.number_range_counter (tenant_id, company_id, series_id, fiscal_year, last_number) values (@t, @c, @s2, 2026, 0)", ("c", t.CompanyId), ("s", clrSeries), ("s2", Guid.NewGuid()));
        var invoiced = await new PurchaseInvoiceCommands(t.App).PostAsync(t.TenantId, Ctx(s, "i1", "purchase.invoice"),
            new(t.CompanyId, s.Supplier, "SI-1", new DateOnly(2026, 3, 20), "USD", 125, [new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 10, 10, 100, pur.Code, 25)]));
        Assert.True(invoiced.Status == CommandStatus.Ok, Describe(invoiced));
        Assert.Equal((700m, 0m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr)));
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.clearing where tenant_id = @t and document_id is not null and clearing_method = 'AUTO_MATCH'"));
        // the reversal of the invoice resets the clearing and reverses its exchange difference with the mirror of the difference document: GR/IR is the receipt alone again, the difference is gone
        var reversedInvoice = await new PurchaseInvoiceCommands(t.App).ReverseAsync(t.TenantId, Ctx(s, "ri1", "purchase.invoice"), new(t.CompanyId, invoiced.Value!.PurchaseInvoiceId, "CORRECTION"));
        Assert.True(reversedInvoice.Status == CommandStatus.Ok, Describe(reversedInvoice));
        Assert.Equal((700m, -700m, 0m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr),
            await t.ScalarAsync<decimal>("select coalesce(sum(amount_lc), 0) from core.journal_line where tenant_id = @t and line_type = 'FX_REALISED'")));
        invoiced = await new PurchaseInvoiceCommands(t.App).PostAsync(t.TenantId, Ctx(s, "i2", "purchase.invoice"),
            new(t.CompanyId, s.Supplier, "SI-2", new DateOnly(2026, 3, 20), "USD", 125, [new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 10, 10, 100, pur.Code, 25)]));
        Assert.True(invoiced.Status == CommandStatus.Ok, Describe(invoiced));
        Assert.Equal((700m, 0m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr)));

        // a credit note of 40 USD at 7.3: stock goes out at the book value of the receipt (40 x 7.0 = 280), the 12 DKK to 40 x 7.3 = 292 is the exchange difference, not a stock value
        await t.ExecuteAsync("insert into core.exchange_rate (tenant_id, rate_type, from_currency, to_currency, valid_from, rate) values (@t, 'SPOT', 'USD', 'DKK', date '2026-03-25', 7.3), (@t, 'SPOT', 'USD', 'EUR', date '2026-03-25', 0.9)");
        var credit = await PostCredit(s, "cr1", "CN-1", invoiced.Value!.PurchaseInvoiceId, 50, new PurchaseCreditLineInput("C1", 1, 40, 10));
        Assert.True(credit.Status == CommandStatus.Ok, Describe(credit));
        Assert.Equal((420m, 0m, 280m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr), await t.ScalarAsync<decimal>($"select -value_lc from core.stock_movement where tenant_id = @t and stock_document_id = '{credit.Value!.StockDocumentId}'")));
        Assert.Equal((-12m, "FX_REALISED"), (
            await t.ScalarAsync<decimal>($"select amount_lc from core.journal_line where tenant_id = @t and document_id = '{credit.Value!.JournalDocumentId}' and line_type = 'FX_REALISED'"),
            await t.ScalarAsync<string>($"select line_type from core.journal_line where tenant_id = @t and document_id = '{credit.Value!.JournalDocumentId}' and line_type = 'FX_REALISED'")));

        // the credit note is reversed at its own values: stock back to 700, the exchange difference line mirrored, GR/IR still zero
        var undone = await new PurchaseInvoiceCommands(t.App).ReverseCreditNoteAsync(t.TenantId, Ctx(s, "rc1", "purchase.invoice"), new(t.CompanyId, credit.Value!.CreditNoteId, "CORRECTION"));
        Assert.True(undone.Status == CommandStatus.Ok, Describe(undone));
        // a return of 2 of the 10 at the book value of the receipt: 20 USD (the GR/IR debit in USD), 140 DKK out of stock, whatever the rate of the return date
        await t.ExecuteAsync("insert into core.exchange_rate (tenant_id, rate_type, from_currency, to_currency, valid_from, rate) values (@t, 'SPOT', 'USD', 'DKK', date '2026-03-26', 7.5), (@t, 'SPOT', 'USD', 'EUR', date '2026-03-26', 0.9)");
        var returned = await new ReturnCommands(t.App).PostPurchaseReturnAsync(t.TenantId, Ctx(s, "pr1", "purchase.return"),
            new(t.CompanyId, new DateOnly(2026, 3, 26), [new("R1", m.DocumentId, 1, 2, "C62", "DAMAGED")]));
        Assert.True(returned.Status == CommandStatus.Ok, Describe(returned));
        Assert.Equal(("USD", 20m, 140m, 560m, 140m), (
            await t.ScalarAsync<string>($"select transaction_currency from core.journal_document where tenant_id = @t and document_id = '{returned.Value!.JournalDocumentId}'"),
            await t.ScalarAsync<decimal>($"select amount_tc from core.journal_line where tenant_id = @t and document_id = '{returned.Value.JournalDocumentId}' and account_id = '{s.GrIr}'"),
            await t.ScalarAsync<decimal>($"select amount_lc from core.journal_line where tenant_id = @t and document_id = '{returned.Value.JournalDocumentId}' and account_id = '{s.GrIr}'"),
            await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr)));
        Assert.Equal((560m, 140m, 0m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr),
            await t.ScalarAsync<decimal>("select coalesce(sum(amount_lc), 0) from core.journal_line where tenant_id = @t and line_type = 'FX_REALISED' and document_id in (select journal_document_id from core.purchase_invoice where tenant_id = @t and invoice_kind in ('CREDIT_NOTE', 'REVERSAL'))")));

        // the return is reversed at its own values: stock and GR/IR back where they were
        var unreturned = await new ReturnCommands(t.App).ReversePurchaseReturnAsync(t.TenantId, Ctx(s, "rpr", "purchase.return"), new(t.CompanyId, returned.Value!.DocumentId, "CORRECTION"));
        Assert.True(unreturned.Status == CommandStatus.Ok, Describe(unreturned));
        Assert.Equal((700m, 0m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr)));

        // a second return of 2 units and its return credit of 20 USD at 7.6: the credit clears the debit item of the return (20 USD, 140 DKK at the book value) and the 12 DKK to 152 is the exchange difference
        var second = await new ReturnCommands(t.App).PostPurchaseReturnAsync(t.TenantId, Ctx(s, "pr2", "purchase.return"),
            new(t.CompanyId, new DateOnly(2026, 3, 26), [new("R1", m.DocumentId, 1, 2, "C62", "DAMAGED")]));
        Assert.True(second.Status == CommandStatus.Ok, Describe(second));
        await t.ExecuteAsync("insert into core.exchange_rate (tenant_id, rate_type, from_currency, to_currency, valid_from, rate) values (@t, 'SPOT', 'USD', 'DKK', date '2026-03-27', 7.6), (@t, 'SPOT', 'USD', 'EUR', date '2026-03-27', 0.9)");
        var returnCredit = await new PurchaseInvoiceCommands(t.App).PostCreditNoteAsync(t.TenantId, Ctx(s, "rcr", "purchase.invoice"),
            new(t.CompanyId, invoiced.Value!.PurchaseInvoiceId, "RETURN", "CN-RET", new DateOnly(2026, 3, 27), 25, "RETURNED",
                [new PurchaseCreditLineInput("C1", 1, 20, 5, ReturnId: second.Value!.DocumentId, ReturnLineNo: 1, Quantity: 2)]));
        Assert.True(returnCredit.Status == CommandStatus.Ok, Describe(returnCredit));
        Assert.Equal((560m, 0m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr)));
        // its reversal resets the clearing with the return and the exchange difference: the debit item of the return is open again
        var unreturnCredit = await new PurchaseInvoiceCommands(t.App).ReverseCreditNoteAsync(t.TenantId, Ctx(s, "rrc", "purchase.invoice"), new(t.CompanyId, returnCredit.Value!.CreditNoteId, "CORRECTION"));
        Assert.True(unreturnCredit.Status == CommandStatus.Ok, Describe(unreturnCredit));
        Assert.Equal((560m, 140m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr)));
        foreach (string chain in new[] { "LEDGER", "STOCK", "FULFILMENT", "CLEARING" })
        {
            var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify) + string.Join(";", verify.Value?.Breaks.Select(b => b.Code + b.Detail) ?? []));
        }
    }

    [Fact]
    public async Task ACreditNoteCanCreditLinesOfSeveralInvoicesOfOneSupplier()
    {
        var s = await SetupAsync();
        var t = s.T;
        var pur = await PurchaseSetupAsync(s);
        var po = await DomesticPurchaseOrderAsync(s, "po", 10, 500, s.Service, "HUR");
        var a = await PostPurchaseInvoice(s, "i1", "SI-1", 1250, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 2, 500, 1000, pur.Code, 250));
        var b = await PostPurchaseInvoice(s, "i2", "SI-2", 1250, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 2, 500, 1000, pur.Code, 250));
        Assert.True(a.Status == CommandStatus.Ok && b.Status == CommandStatus.Ok, Describe(a) + Describe(b));
        Guid idA = a.Value!.PurchaseInvoiceId, idB = b.Value!.PurchaseInvoiceId;

        // 100 of invoice A and 200 of invoice B on one credit note; the header names A
        var r = await PostCredit(s, "c1", "CN-1", idA, 375, new PurchaseCreditLineInput("C1", 1, 100, 25), new PurchaseCreditLineInput("C2", 1, 200, 50, PurchaseInvoiceId: idB));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        Assert.Equal((300m, -375m), (r.Value!.NetAmount, -await SumOfAsync(s, r.Value.JournalDocumentId, pur.Payable)));
        Assert.Equal(new[] { idA, idB }, (await t.ScalarAsync<Guid[]>($"select array_agg(credits_purchase_invoice_id order by line_no) from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{r.Value.CreditNoteId}'")));

        // the caps are per invoice line: A has 900 left, B has 800
        Assert.Equal(["ORDER.CREDIT_EXCEEDS_INVOICED"], Codes(await PostCredit(s, "c2", "CN-2", idA, 1125.01m, new PurchaseCreditLineInput("C1", 1, 900.01m, 225))));
        Assert.Equal(CommandStatus.Ok, (await PostCredit(s, "c3", "CN-3", idA, 1000, new PurchaseCreditLineInput("C1", 1, 800, 200, PurchaseInvoiceId: idB))).Status);
        Assert.Equal(["ORDER.CREDIT_EXCEEDS_INVOICED"], Codes(await PostCredit(s, "c4", "CN-4", idA, 125, new PurchaseCreditLineInput("C1", 1, 100, 25, PurchaseInvoiceId: idB))));

        // an invoice named only on a line is protected by the credit note, and both invoices are reversed after it is
        Assert.Equal(["ORDER.INVOICE_HAS_CREDIT_NOTES"], Codes(await ReversePurchaseInvoice(s, "rev1", idB)));
        Assert.Equal(["CONFIG.INVALID_REFERENCE"], Codes(await PostCredit(s, "c5", "CN-5", idA, 125, new PurchaseCreditLineInput("C1", 1, 100, 25, PurchaseInvoiceId: Guid.NewGuid()))));
        var rc = await ReverseCredit(s, "revc", r.Value.CreditNoteId);
        Assert.True(rc.Status == CommandStatus.Ok, Describe(rc));
        // the reversal gives the quantity back: 100 more of invoice A and 200 of B are creditable again
        Assert.Equal(CommandStatus.Ok, (await PostCredit(s, "c6", "CN-6", idA, 125, new PurchaseCreditLineInput("C1", 1, 100, 25, PurchaseInvoiceId: idA))).Status);
    }

    [Fact]
    public async Task ATaxCodeWithPartialDeductionIsRejectedOnStockLinesAndLandedCostChargesAndAllowedOnServicesAndExpenseCharges()
    {
        var s = await SetupAsync();
        var t = s.T;
        var pur = await PurchaseSetupAsync(s);
        // a second input code of the same registration that deducts half
        Guid registration = await t.ScalarAsync<Guid>("select vat_registration_id from core.tax_code where tenant_id = @t limit 1");
        var tax = new TaxCommands(t.App);
        var half = await tax.CreateCodeAsync(t.TenantId, t.Context("h-c", "write.config"), new(D(("company_id", t.CompanyId), ("code", "I50"), ("description", "I50"), ("tax_type", "INPUT"), ("vat_registration_id", registration))));
        Assert.True(half.Status == CommandStatus.Ok, Describe(half));
        var hv = await tax.CreateVersionAsync(t.TenantId, t.Context("h-v", "write.config"), new(half.Value!.EntityId, D(("valid_from", "2026-01-01"), ("vat_account_id", pur.InputVat), ("rate", 25m), ("deductible_pct", 50m)), []));
        Assert.True(hv.Status == CommandStatus.Ok, Describe(hv));
        Guid code50 = half.Value.EntityId;
        await t.ExecuteAsync($"insert into core.tax_determination_alternative (tenant_id, company_id, rule_id, valid_from, alt_tax_code_id) select tenant_id, company_id, rule_id, valid_from, '{code50}' from core.tax_determination_rule where tenant_id = @t and company_id = @c");

        // a stock line with the half-deductible code is rejected, the same line with the full code is not
        var po = await DomesticPurchaseOrderAsync(s, "po", 100, 10);
        await ReceiveAsync(s, "r1", po, 100);
        var rejected = await PostPurchaseInvoice(s, "i1", "SI-1", 125, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 10, 10, 100, code50, 25));
        Assert.Equal(["ORDER.PARTIAL_DEDUCTION_NOT_SUPPORTED"], Codes(rejected));
        Assert.Equal("/lines/0", rejected.Errors[0].Path);
        var ok = await PostPurchaseInvoice(s, "i2", "SI-2", 125, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 10, 10, 100, pur.Code, 25));
        Assert.True(ok.Status == CommandStatus.Ok, Describe(ok));

        // a credit note on that stock line with the half-deductible code is rejected too
        Assert.Equal(["ORDER.PARTIAL_DEDUCTION_NOT_SUPPORTED"], Codes(await PostCredit(s, "c1", "CN-1", ok.Value!.PurchaseInvoiceId, 12.5m, new PurchaseCreditLineInput("C1", 1, 10, 2.5m, code50))));

        // charges: LANDED_COST is rejected, EXPENSE posts the non-deductible half as cost
        Guid lcc = await AccountAsync(t, "PUR-LCC", "EXPENSE", "NONE");
        await t.ExecuteAsync($"update core.gl_account set tax_code_rule = 'OPTIONAL' where tenant_id = @t and account_id = '{lcc}'");
        Assert.Equal(CommandStatus.Ok, (await new AccountDeterminationCommands(t.App).CreateAsync(t.TenantId, t.Context("det-lcc", "write.config"),
            new(t.CompanyId, D(("role_code", "LANDED_COST_CLEARING"), ("valid_from", "2026-01-01"), ("priority", 1), ("account_id", lcc))))).Status);
        var commands = new PurchaseInvoiceCommands(t.App);
        Task<CommandResult<PurchaseInvoiceResult>> Charge(string key, string number, string treatment) => commands.PostAsync(t.TenantId, Ctx(s, key, "purchase.invoice"),
            new PostPurchaseInvoiceRequest(t.CompanyId, s.Supplier, number, new DateOnly(2026, 3, 20), "DKK", 125, [], Charges: [new PurchaseChargeInput("F1", "Freight", 100, code50, 25, treatment)]));
        var landed = await Charge("ch1", "SI-3", "LANDED_COST");
        Assert.Equal(["ORDER.PARTIAL_DEDUCTION_NOT_SUPPORTED"], Codes(landed));
        var expense = await Charge("ch2", "SI-4", "EXPENSE");
        Assert.True(expense.Status == CommandStatus.Ok, Describe(expense));
        Assert.Equal(12.5m, await t.ScalarAsync<decimal>($"select amount_lc from core.journal_line where tenant_id = @t and document_id = '{expense.Value!.JournalDocumentId}' and line_type = 'TAX_NONDEDUCTIBLE'"));

        // a service line is allowed
        var svc = await DomesticPurchaseOrderAsync(s, "po2", 10, 500, s.Service, "HUR");
        var service = await PostPurchaseInvoice(s, "i3", "SI-5", 625, new PurchaseInvoiceLineInput("L1", svc.OrderId, 1, 1, 500, 500, code50, 125));
        Assert.True(service.Status == CommandStatus.Ok, Describe(service));
    }

    [Fact]
    public async Task APurchaseInvoiceForAServiceIsBookedToTheExpenseAccountWithinTheOrderQuantity()
    {
        var s = await SetupAsync();
        var pur = await PurchaseSetupAsync(s);
        var po = await DomesticPurchaseOrderAsync(s, "po", 10, 500, s.Service, "HUR");
        var r = await PostPurchaseInvoice(s, "i1", "SI-1", 3125, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 5, 500, 2500, pur.Code, 625));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        var m = r.Value!;
        Assert.Equal((2500m, 625m, 3125m), (m.NetAmount, m.TaxAmount, m.GrossAmount));
        Assert.Equal((2500m, 625m, -3125m, "TWO_WAY"), (await SumOfAsync(s, m.JournalDocumentId, pur.Expense), await SumOfAsync(s, m.JournalDocumentId, pur.InputVat), await SumOfAsync(s, m.JournalDocumentId, pur.Payable), m.Lines[0].MatchModeUsed));
        Assert.Null(m.GrIrClearingId);
        Assert.Equal(["MATCH.QUANTITY_EXCEEDS_ORDERED"], Codes(await PostPurchaseInvoice(s, "i2", "SI-2", 3750, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 6, 500, 3000, pur.Code, 750))));   // 5 are invoiced, 10 are ordered
        Assert.Equal(CommandStatus.Ok, (await PostPurchaseInvoice(s, "i3", "SI-3", 3125, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 5, 500, 2500, pur.Code, 625))).Status);
    }

    [Fact]
    public async Task APurchaseInvoiceWithAPriceDifferenceAdjustsTheCostOfTheStockOnHandAndPostsTheConsumedPartToCogs()
    {
        var s = await SetupAsync();
        var t = s.T;
        var pur = await PurchaseSetupAsync(s);
        var po = await DomesticPurchaseOrderAsync(s, "po", 100, 10);
        var receipt = await ReceiveAsync(s, "r1", po, 100);   // 1000 in stock and in GR/IR

        // 60 at 11 against 10: 660 against 600, the 60 more is all on hand and raises the cost of the stock
        var r = await PostPurchaseInvoice(s, "i1", "SI-1", 825, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 60, 11, 660, pur.Code, 165));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        var m = r.Value!;
        Assert.NotNull(m.StockDocumentId);
        Assert.Equal((600m, 60m, 0m, 165m, -825m), (await SumOfAsync(s, m.JournalDocumentId, s.GrIr), await SumOfAsync(s, m.JournalDocumentId, s.Inventory), await SumOfAsync(s, m.JournalDocumentId, s.Cogs),
            await SumOfAsync(s, m.JournalDocumentId, pur.InputVat), await SumOfAsync(s, m.JournalDocumentId, pur.Payable)));
        Assert.Equal(60m, m.Lines[0].BaseQuantity - 0m);
        Assert.Equal(("STOCK_COST_ADJUSTMENT", m.JournalDocumentId, "purchase-invoices:post"), (
            await t.ScalarAsync<string>($"select document_type from core.stock_document where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"),
            await t.ScalarAsync<Guid>($"select journal_document_id from core.stock_document where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"),
            await t.ScalarAsync<string>($"select command_name from core.stock_document where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'")));
        Assert.Equal(("COST_ADJUST", "INVOICE", 0m, 60m, 1060m, 100m), (
            await t.ScalarAsync<string>($"select movement_type from core.stock_movement where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"),
            await t.ScalarAsync<string>($"select cost_source from core.stock_movement where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"),
            await t.ScalarAsync<decimal>($"select base_quantity from core.stock_movement where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"),
            await t.ScalarAsync<decimal>($"select value_lc from core.stock_movement where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"),
            await t.ScalarAsync<decimal>($"select cost_value_after_lc from core.stock_movement where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"),
            await t.ScalarAsync<decimal>($"select cost_qty_after from core.stock_movement where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'")));
        Assert.Equal((1060m, -400m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr)));
        Assert.Equal(("PARTIAL", "CLEARED"), (await ItemStatusAsync(s, receipt.JournalDocumentId!.Value), await ItemStatusAsync(s, m.JournalDocumentId)));

        // 70 of the 100 are sold, so 30 are left; the last 40 are invoiced at 9: 360 against 400, minus 40, of which 30 is on hand and 10 consumed
        var so = await SalesOrderAsync(s, "so", GoodsLine(s, 70, 25));
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d1", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 13), [new("D1", so.OrderId, 1, 70, "C62")]))).Status);
        var r2 = await PostPurchaseInvoice(s, "i2", "SI-2", 450, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 40, 9, 360, pur.Code, 90));
        Assert.True(r2.Status == CommandStatus.Ok, Describe(r2));
        var m2 = r2.Value!;
        Assert.Equal((400m, -30m, -10m), (await SumOfAsync(s, m2.JournalDocumentId, s.GrIr), await SumOfAsync(s, m2.JournalDocumentId, s.Inventory), await SumOfAsync(s, m2.JournalDocumentId, s.Cogs)));
        Assert.Equal(0m, await BalanceAsync(s, s.GrIr));
        Assert.Equal("CLEARED", await ItemStatusAsync(s, receipt.JournalDocumentId!.Value));
        Assert.Equal((-30m, 288m, 30m), (
            await t.ScalarAsync<decimal>($"select value_lc from core.stock_movement where tenant_id = @t and stock_document_id = '{m2.StockDocumentId}'"),
            await t.ScalarAsync<decimal>($"select cost_value_after_lc from core.stock_movement where tenant_id = @t and stock_document_id = '{m2.StockDocumentId}'"),
            await t.ScalarAsync<decimal>($"select cost_qty_after from core.stock_movement where tenant_id = @t and stock_document_id = '{m2.StockDocumentId}'")));
        foreach (string chain in new[] { "LEDGER", "CLEARING", "STOCK" })
        {
            var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify));
        }
    }

    private static Task<CommandResult<ReversedPurchaseInvoice>> ReversePurchaseInvoice(S s, string key, Guid invoice) =>
        new PurchaseInvoiceCommands(s.T.App).ReverseAsync(s.T.TenantId, Ctx(s, key, "purchase.invoice"), new(s.T.CompanyId, invoice, "CORRECTION"));

    [Fact]
    public async Task APurchaseInvoiceIsReversedWithItsCostAdjustmentAndItsGrIrClearingAndCanBeInvoicedAgain()
    {
        var s = await SetupAsync();
        var t = s.T;
        var pur = await PurchaseSetupAsync(s);
        var po = await DomesticPurchaseOrderAsync(s, "po", 100, 10);
        var receipt = await ReceiveAsync(s, "r1", po, 100);
        var m = (await PostPurchaseInvoice(s, "i1", "SI-1", 825, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 60, 11, 660, pur.Code, 165))).Value!;
        Assert.Equal((1060m, -400m, "PARTIAL"), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr), await ItemStatusAsync(s, receipt.JournalDocumentId!.Value)));

        // the receipt cannot be reversed while the invoice is matched to it (11, 7.1)
        Assert.Equal(["ORDER.RECEIPT_INVOICED"], Codes(await s.Cmds.ReverseReceiptAsync(t.TenantId, Ctx(s, "rr", "purchase.receive"), new(t.CompanyId, receipt.DocumentId, "CORRECTION"))));
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await new PurchaseInvoiceCommands(t.App).ReverseAsync(t.TenantId, Ctx(s, "x0", "sales.invoice"), new(t.CompanyId, m.PurchaseInvoiceId, "CORRECTION"))));

        var r = await ReversePurchaseInvoice(s, "rev1", m.PurchaseInvoiceId);
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        var rv = r.Value!;
        Assert.NotNull(rv.StockReversalId);
        // the ledger, the stock and the GR/IR account are where they were before the invoice; the payable is clear
        Assert.Equal((1000m, -1000m, 0m, 0m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr), await BalanceAsync(s, pur.Payable), await BalanceAsync(s, pur.InputVat)));
        Assert.Equal("OPEN", await ItemStatusAsync(s, receipt.JournalDocumentId!.Value));
        Assert.Equal(("AP_INVOICE", "reversed", "STOCK_REVERSAL", "reversed", -60m, 1000m), (
            await t.ScalarAsync<string>($"select document_type from core.journal_document where tenant_id = @t and document_id = '{rv.JournalDocumentId}'"),
            await t.ScalarAsync<string>($"select status from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'"),
            await t.ScalarAsync<string>($"select document_type from core.stock_document where tenant_id = @t and stock_document_id = '{rv.StockReversalId}'"),
            await t.ScalarAsync<string>($"select status from core.stock_document where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"),
            await t.ScalarAsync<decimal>($"select value_lc from core.stock_movement where tenant_id = @t and stock_document_id = '{rv.StockReversalId}'"),
            await t.ScalarAsync<decimal>($"select cost_value_after_lc from core.stock_movement where tenant_id = @t and stock_document_id = '{rv.StockReversalId}'")));
        Assert.Equal(1L, await t.ScalarAsync<long>($"select count(*) from core.purchase_invoice where tenant_id = @t and reversal_of_purchase_invoice_id = '{m.PurchaseInvoiceId}'"));
        Assert.Equal(["REVERSAL.ALREADY_REVERSED"], Codes(await ReversePurchaseInvoice(s, "rev2", m.PurchaseInvoiceId)));

        // the quantity is free again: the same 60 can be invoiced, and the receipt can now be reversed only when nothing is matched
        var again = await PostPurchaseInvoice(s, "i2", "SI-2", 825, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 60, 11, 660, pur.Code, 165));
        Assert.True(again.Status == CommandStatus.Ok, Describe(again));
        Assert.Equal((1060m, -400m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr)));
        Assert.True((await ReversePurchaseInvoice(s, "rev1", m.PurchaseInvoiceId)).IdempotentReplay);
        foreach (string chain in new[] { "LEDGER", "CLEARING", "STOCK" })
        {
            var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify));
        }
    }

    [Fact]
    public async Task ThePurchaseInvoiceIsNotReversedWhenItsCostAdjustmentIsConsumed()
    {
        var s = await SetupAsync();
        var t = s.T;
        var pur = await PurchaseSetupAsync(s);
        var po = await DomesticPurchaseOrderAsync(s, "po", 100, 10);
        await ReceiveAsync(s, "r1", po, 100);
        var m = (await PostPurchaseInvoice(s, "i1", "SI-1", 825, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 60, 11, 660, pur.Code, 165))).Value!;
        // all 100 are sold, so the 60 that the invoice added to the cost are gone with the goods
        var so = await SalesOrderAsync(s, "so", GoodsLine(s, 100, 25));
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d1", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 13), [new("D1", so.OrderId, 1, 100, "C62")]))).Status);
        long journals = await t.ScalarAsync<long>("select count(*) from core.journal_document where tenant_id = @t");
        Assert.Equal(["INVENTORY.RECEIPT_CONSUMED"], Codes(await ReversePurchaseInvoice(s, "rev1", m.PurchaseInvoiceId)));
        Assert.Equal(journals, await t.ScalarAsync<long>("select count(*) from core.journal_document where tenant_id = @t"));
        Assert.Equal("posted", await t.ScalarAsync<string>($"select status from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'"));
        Assert.Equal("CLEARED", await ItemStatusAsync(s, m.JournalDocumentId));   // the reset is rolled back with the rest
    }

    [Fact]
    public async Task ATamperedStockMovementIsFoundByTheVerificationOfTheStockChain()
    {
        var s = await SetupAsync();
        var t = s.T;
        var pur = await PurchaseSetupAsync(s);
        var po = await DomesticPurchaseOrderAsync(s, "po", 100, 10);
        await ReceiveAsync(s, "r1", po, 100);
        var m = (await PostPurchaseInvoice(s, "i1", "SI-1", 825, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 60, 11, 660, pur.Code, 165))).Value!;
        var verify = new ChainVerification(t.App);
        var ok = await verify.VerifyAsync(t.TenantId, t.Context("v0", "chain.verify"), new(t.CompanyId, "STOCK"));
        Assert.True(ok.Status == CommandStatus.Ok && ok.Value!.Ok && ok.Value.Checked == 2, Describe(ok));
        await t.ExecuteAsync($"""
            alter table core.stock_movement disable trigger stock_movement_guard;
            update core.stock_movement set value_lc = value_lc + 1 where tenant_id = @t and stock_document_id = '{m.StockDocumentId}' and line_no = 1;
            alter table core.stock_movement enable trigger stock_movement_guard;
            """);
        var r = await verify.VerifyAsync(t.TenantId, t.Context("v1", "chain.verify"), new(t.CompanyId, "STOCK"));
        Assert.Equal(CommandStatus.Ok, r.Status);
        Assert.False(r.Value!.Ok);
        Assert.Equal(2L, r.Value.FirstBreakSeq);
        Assert.Contains(r.Value.Breaks, b => b is { Kind: "digest_mismatch", Code: "STOCK.MOVEMENT_DIGEST_MISMATCH", ChainSeq: 2 });
        Assert.Contains(r.Value.Breaks, b => b.Code == "STOCK.COST_KEY_MISMATCH");   // the row hash binds the stored digest, so it is the digest that shows the change
    }

    [Fact]
    public async Task TheFulfilmentChainIsVerifiedAcrossDeliveriesReceiptsReturnsAndReversals()
    {
        var s = await SetupAsync();
        var t = s.T;
        var returns = new ReturnCommands(t.App);
        var verify = new ChainVerification(t.App);
        var Verify = (string key) => verify.VerifyAsync(t.TenantId, t.Context(key, "chain.verify"), new(t.CompanyId, "FULFILMENT"));

        // an empty chain is fine
        var empty = await Verify("v-empty");
        Assert.True(empty.Status == CommandStatus.Ok && empty.Value!.Ok && empty.Value.Checked == 0, Describe(empty));

        var receipt = await ReceiveAsync(s, "r1", await PurchaseOrderAsync(s, "po", 100, 10), 100);
        var so = await SalesOrderAsync(s, "so", GoodsLine(s, 30, 25));
        var delivery = (await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d1", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("D1", so.OrderId, 1, 30, "C62")]))).Value!;
        var salesReturn = (await returns.PostSalesReturnAsync(t.TenantId, Ctx(s, "ret1", "sales.return"), new(t.CompanyId, new DateOnly(2026, 3, 14), [new("R1", delivery.DocumentId, 1, 10, "C62", "DAMAGED")], "RMA-1"))).Value!;
        var purchaseReturn = (await returns.PostPurchaseReturnAsync(t.TenantId, Ctx(s, "pr1", "purchase.return"), new(t.CompanyId, new DateOnly(2026, 3, 15), [new("R1", receipt.DocumentId, 1, 5, "C62", "WRONG_ITEM")]))).Value!;
        Assert.Equal(CommandStatus.Ok, (await returns.ReverseSalesReturnAsync(t.TenantId, Ctx(s, "rr1", "sales.return"), new(t.CompanyId, salesReturn.DocumentId, "CORRECTION"))).Status);
        Assert.Equal(CommandStatus.Ok, (await returns.ReversePurchaseReturnAsync(t.TenantId, Ctx(s, "rr2", "purchase.return"), new(t.CompanyId, purchaseReturn.DocumentId, "CORRECTION"))).Status);
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.ReverseDeliveryAsync(t.TenantId, Ctx(s, "dr1", "sales.deliver"), new(t.CompanyId, delivery.DocumentId, "CORRECTION"))).Status);
        var ok = await Verify("v0");
        Assert.True(ok.Status == CommandStatus.Ok && ok.Value!.Ok && ok.Value.Checked == 7, Describe(ok));

        // a changed line of a delivery is found by the line digest, and its mirror is not affected
        await t.ExecuteAsync($"""
            alter table core.sales_delivery_line disable trigger all;
            update core.sales_delivery_line set value_lc = value_lc + 1 where tenant_id = @t and delivery_id = '{delivery.DocumentId}' and line_no = 1;
            alter table core.sales_delivery_line enable trigger all;
            """);
        var r = await Verify("v1");
        Assert.Equal(CommandStatus.Ok, r.Status);
        Assert.False(r.Value!.Ok);
        Assert.Contains(r.Value.Breaks, b => b is { Kind: "digest_mismatch", Code: "FULFILMENT.LINE_DIGEST_MISMATCH" });
    }

    private static Task<CommandResult<PurchaseCreditNoteResult>> PostCredit(S s, string key, string number, Guid invoice, decimal gross, params PurchaseCreditLineInput[] lines) =>
        new PurchaseInvoiceCommands(s.T.App).PostCreditNoteAsync(s.T.TenantId, Ctx(s, key, "purchase.invoice"), new(s.T.CompanyId, invoice, "AMOUNT", number, new DateOnly(2026, 3, 25), gross, "PRICE", lines));

    private static Task<long> OpenItemsOfAsync(S s, Guid document, Guid account, string status) =>
        s.T.ScalarAsync<long>($"select count(*) from core.journal_line_open_item oi join core.journal_line l using (tenant_id, company_id, document_id, line_no) where oi.tenant_id = @t and oi.document_id = '{document}' and l.account_id = '{account}' and oi.clearing_status = '{status}'");

    [Fact]
    public async Task ASupplierInvoiceAfterTheReturnOfPartOfAReceiptLineMatchesWhatIsLeftOfItAndLeavesTheReturnedPartOnItsItem()
    {
        var s = await SetupAsync();
        var t = s.T;
        var pur = await PurchaseSetupAsync(s);
        var po = await DomesticPurchaseOrderAsync(s, "po", 100, 10);
        var receipt = await ReceiveAsync(s, "r1", po, 100);
        var returns = new ReturnCommands(t.App);
        Assert.Equal(CommandStatus.Ok, (await returns.PostPurchaseReturnAsync(t.TenantId, Ctx(s, "pr1", "purchase.return"), new(t.CompanyId, new DateOnly(2026, 3, 14), [new("R1", receipt.DocumentId, 1, 40, "C62", "WRONG_ITEM")]))).Status);

        // 100 received less 40 returned: 61 is too much, 60 is the whole of what is left
        var tooMuch = await PostPurchaseInvoice(s, "i0", "SI-0", 838.75m, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 61, 11, 671, pur.Code, 167.75m));
        Assert.Contains("MATCH.QUANTITY_EXCEEDS_RECEIVED", Codes(tooMuch));
        var r = await PostPurchaseInvoice(s, "i1", "SI-1", 825, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 60, 11, 660, pur.Code, 165));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));

        // GR/IR: the credit of the receipt (1000) less the debit of the return (400) and the debit of the invoice at the receipt value (600); the price difference of 60 is on hand
        Assert.Equal(0m, await BalanceAsync(s, s.GrIr));
        Assert.Equal(660m, await BalanceAsync(s, s.Inventory));
        // nothing is left to invoice
        var more = await PostPurchaseInvoice(s, "i2", "SI-2", 13.75m, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 1, 11, 11, pur.Code, 2.75m));
        Assert.Contains("MATCH.QUANTITY_EXCEEDS_RECEIVED", Codes(more));
    }

    [Fact]
    public async Task AnAmountCreditNoteCorrectsThePriceOfAStockLineAndTheCostOfTheStockOnHand()
    {
        var s = await SetupAsync();
        var t = s.T;
        var pur = await PurchaseSetupAsync(s);
        var po = await DomesticPurchaseOrderAsync(s, "po", 100, 10);
        await ReceiveAsync(s, "r1", po, 100);
        var inv = (await PostPurchaseInvoice(s, "i1", "SI-1", 825, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 60, 11, 660, pur.Code, 165))).Value!;
        Assert.Equal(1060m, await BalanceAsync(s, s.Inventory));

        // the supplier corrects 66 of the 660: tax 16.5, all on hand because 100 are in stock
        var r = await PostCredit(s, "c1", "CN-1", inv.PurchaseInvoiceId, 82.5m, new PurchaseCreditLineInput("C1", 1, 66, 16.5m));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        var m = r.Value!;
        Assert.Equal((66m, 16.5m, 82.5m, "AMOUNT"), (m.NetAmount, m.TaxAmount, m.GrossAmount, m.CreditKind));
        Assert.Equal((0m, -66m, 0m, -16.5m, 82.5m), (await SumOfAsync(s, m.JournalDocumentId, s.GrIr), await SumOfAsync(s, m.JournalDocumentId, s.Inventory), await SumOfAsync(s, m.JournalDocumentId, s.Cogs),
            await SumOfAsync(s, m.JournalDocumentId, pur.InputVat), await SumOfAsync(s, m.JournalDocumentId, pur.Payable)));
        Assert.Equal(("AP_CREDIT", "ORDER", "purchase-credit-notes:post"), (
            await t.ScalarAsync<string>($"select document_type from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'"),
            await t.ScalarAsync<string>($"select origin from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'"),
            await t.ScalarAsync<string>($"select command_name from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'")));
        Assert.NotNull(m.StockDocumentId);
        Assert.Equal((m.JournalDocumentId, "COST_ADJUST", -66m, 994m, 994m), (
            await t.ScalarAsync<Guid>($"select journal_document_id from core.stock_document where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"),
            await t.ScalarAsync<string>($"select movement_type from core.stock_movement where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"),
            await t.ScalarAsync<decimal>($"select value_lc from core.stock_movement where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"),
            await t.ScalarAsync<decimal>($"select cost_value_after_lc from core.stock_movement where tenant_id = @t and stock_document_id = '{m.StockDocumentId}'"),
            await BalanceAsync(s, s.Inventory)));
        // the two GR/IR lines of the credit are cleared against each other, the payable of the credit is open for the caller to clear
        Assert.Equal((2L, 0m), (await OpenItemsOfAsync(s, m.JournalDocumentId, s.GrIr, "CLEARED"), await BalanceAsync(s, s.GrIr) + 400m));

        // the cap is the net amount of the invoice line less what is credited: 660 - 66 = 594
        Assert.Equal(["ORDER.CREDIT_EXCEEDS_INVOICED"], Codes(await PostCredit(s, "c2", "CN-2", inv.PurchaseInvoiceId, 744m, new PurchaseCreditLineInput("C1", 1, 595, 149m))));
        Assert.Equal(["ORDER.DUPLICATE_SUPPLIER_INVOICE"], Codes(await PostCredit(s, "c3", "CN-1", inv.PurchaseInvoiceId, 12.5m, new PurchaseCreditLineInput("C1", 1, 10, 2.5m))));
        Assert.Equal(["MATCH.GROSS_MISMATCH"], Codes(await PostCredit(s, "c4", "CN-4", inv.PurchaseInvoiceId, 13m, new PurchaseCreditLineInput("C1", 1, 10, 2.5m))));
        Assert.Equal(["CONFIG.INVALID_REFERENCE"], Codes(await PostCredit(s, "c5", "CN-5", inv.PurchaseInvoiceId, 12.5m, new PurchaseCreditLineInput("C1", 9, 10, 2.5m))));
        Assert.Equal(["SCHEMA.INVALID_VALUE"], Codes(await new PurchaseInvoiceCommands(t.App).PostCreditNoteAsync(t.TenantId, Ctx(s, "c6", "purchase.invoice"),
            new(t.CompanyId, inv.PurchaseInvoiceId, "RETURN", "CN-6", new DateOnly(2026, 3, 25), 12.5m, "PRICE", [new PurchaseCreditLineInput("C1", 1, 10, 2.5m)]))));
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await new PurchaseInvoiceCommands(t.App).PostCreditNoteAsync(t.TenantId, Ctx(s, "c7", "sales.invoice"),
            new(t.CompanyId, inv.PurchaseInvoiceId, "AMOUNT", "CN-7", new DateOnly(2026, 3, 25), 12.5m, "PRICE", [new PurchaseCreditLineInput("C1", 1, 10, 2.5m)]))));
        // the rest, 594, can be credited, and the invoice cannot be reversed while a credit note stands
        Assert.Equal(CommandStatus.Ok, (await PostCredit(s, "c8", "CN-8", inv.PurchaseInvoiceId, 742.5m, new PurchaseCreditLineInput("C1", 1, 594, 148.5m))).Status);
        Assert.Equal(["ORDER.INVOICE_HAS_CREDIT_NOTES"], Codes(await ReversePurchaseInvoice(s, "rev", inv.PurchaseInvoiceId)));
        foreach (string chain in new[] { "LEDGER", "CLEARING", "STOCK" })
        {
            var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify));
        }
    }

    [Fact]
    public async Task AnAmountCreditNoteOfAServiceCreditsTheExpenseAndOfSoldStockTheCostOfGoodsSold()
    {
        var s = await SetupAsync();
        var t = s.T;
        var pur = await PurchaseSetupAsync(s);
        var svc = await DomesticPurchaseOrderAsync(s, "pos", 10, 500, s.Service, "HUR");
        var si = (await PostPurchaseInvoice(s, "i1", "SI-1", 3125, new PurchaseInvoiceLineInput("L1", svc.OrderId, 1, 5, 500, 2500, pur.Code, 625))).Value!;
        var r = await PostCredit(s, "c1", "CN-1", si.PurchaseInvoiceId, 125m, new PurchaseCreditLineInput("C1", 1, 100, 25m));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        Assert.Equal((-100m, -25m, 125m), (await SumOfAsync(s, r.Value!.JournalDocumentId, pur.Expense), await SumOfAsync(s, r.Value.JournalDocumentId, pur.InputVat), await SumOfAsync(s, r.Value.JournalDocumentId, pur.Payable)));
        Assert.Null(r.Value.StockDocumentId);

        // stock that is sold: the correction has nothing on hand to go to and is cost of goods sold
        var po = await DomesticPurchaseOrderAsync(s, "po", 100, 10);
        await ReceiveAsync(s, "r1", po, 100);
        var inv = (await PostPurchaseInvoice(s, "i2", "SI-2", 825, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 60, 11, 660, pur.Code, 165))).Value!;
        var so = await SalesOrderAsync(s, "so", GoodsLine(s, 100, 25));
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d1", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 13), [new("D1", so.OrderId, 1, 100, "C62")]))).Status);
        var c = await PostCredit(s, "c2", "CN-2", inv.PurchaseInvoiceId, 75m, new PurchaseCreditLineInput("C1", 1, 60, 15m));
        Assert.True(c.Status == CommandStatus.Ok, Describe(c));
        Assert.Equal((0m, -60m, -15m, 75m), (await SumOfAsync(s, c.Value!.JournalDocumentId, s.Inventory), await SumOfAsync(s, c.Value.JournalDocumentId, s.Cogs),
            await SumOfAsync(s, c.Value.JournalDocumentId, pur.InputVat), await SumOfAsync(s, c.Value.JournalDocumentId, pur.Payable)));
        Assert.Null(c.Value.StockDocumentId);

        // an invoice that is reversed cannot be credited
        var third = (await PostPurchaseInvoice(s, "i3", "SI-3", 3125, new PurchaseInvoiceLineInput("L1", svc.OrderId, 1, 5, 500, 2500, pur.Code, 625))).Value!;
        Assert.Equal(CommandStatus.Ok, (await ReversePurchaseInvoice(s, "rev", third.PurchaseInvoiceId)).Status);
        Assert.Equal(["ORDER.INVOICE_REVERSED"], Codes(await PostCredit(s, "c3", "CN-3", third.PurchaseInvoiceId, 125m, new PurchaseCreditLineInput("C1", 1, 100, 25m))));
    }

    private static Task<CommandResult<ReversedPurchaseCreditNote>> ReverseCredit(S s, string key, Guid credit) =>
        new PurchaseInvoiceCommands(s.T.App).ReverseCreditNoteAsync(s.T.TenantId, Ctx(s, key, "purchase.invoice"), new(s.T.CompanyId, credit, "CORRECTION"));

    [Fact]
    public async Task APurchaseCreditNoteIsReversedWithItsCostAdjustmentRestoresTheCapAndLetsTheInvoiceBeReversed()
    {
        var s = await SetupAsync();
        var t = s.T;
        var pur = await PurchaseSetupAsync(s);
        var po = await DomesticPurchaseOrderAsync(s, "po", 100, 10);
        await ReceiveAsync(s, "r1", po, 100);
        var inv = (await PostPurchaseInvoice(s, "i1", "SI-1", 825, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 60, 11, 660, pur.Code, 165))).Value!;
        var c = (await PostCredit(s, "c1", "CN-1", inv.PurchaseInvoiceId, 82.5m, new PurchaseCreditLineInput("C1", 1, 66, 16.5m))).Value!;
        Assert.Equal((994m, 82.5m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, pur.Payable) + 825m));

        // the types are kept apart: an invoice is not a credit note and the other way round
        Assert.Equal(["REVERSAL.TYPE_NOT_REVERSIBLE"], Codes(await ReverseCredit(s, "x1", inv.PurchaseInvoiceId)));
        Assert.Equal(["REVERSAL.TYPE_NOT_REVERSIBLE"], Codes(await ReversePurchaseInvoice(s, "x2", c.CreditNoteId)));
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await new PurchaseInvoiceCommands(t.App).ReverseCreditNoteAsync(t.TenantId, Ctx(s, "x3", "sales.invoice"), new(t.CompanyId, c.CreditNoteId, "CORRECTION"))));

        var r = await ReverseCredit(s, "rev1", c.CreditNoteId);
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        var rv = r.Value!;
        Assert.NotNull(rv.StockReversalId);
        // the ledger and the stock are as before the credit note, and the GR/IR pair of the credit is cleared again by the reversal
        Assert.Equal((1060m, 0m, 0m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, pur.Payable) + 825m, await BalanceAsync(s, pur.InputVat) - 165m));
        Assert.Equal(("AP_CREDIT", "reversed", "STOCK_REVERSAL", "reversed", 66m, 1060m), (
            await t.ScalarAsync<string>($"select document_type from core.journal_document where tenant_id = @t and document_id = '{rv.JournalDocumentId}'"),
            await t.ScalarAsync<string>($"select status from core.journal_document where tenant_id = @t and document_id = '{c.JournalDocumentId}'"),
            await t.ScalarAsync<string>($"select document_type from core.stock_document where tenant_id = @t and stock_document_id = '{rv.StockReversalId}'"),
            await t.ScalarAsync<string>($"select status from core.stock_document where tenant_id = @t and stock_document_id = '{c.StockDocumentId}'"),
            await t.ScalarAsync<decimal>($"select value_lc from core.stock_movement where tenant_id = @t and stock_document_id = '{rv.StockReversalId}'"),
            await t.ScalarAsync<decimal>($"select cost_value_after_lc from core.stock_movement where tenant_id = @t and stock_document_id = '{rv.StockReversalId}'")));
        Assert.Equal(["REVERSAL.ALREADY_REVERSED"], Codes(await ReverseCredit(s, "rev2", c.CreditNoteId)));
        Assert.True((await ReverseCredit(s, "rev1", c.CreditNoteId)).IdempotentReplay);

        // the cap is whole again: all 660 can be credited, and then the invoice is reversed after the credit notes
        var all = await PostCredit(s, "c2", "CN-2", inv.PurchaseInvoiceId, 825m, new PurchaseCreditLineInput("C1", 1, 660, 165m));
        Assert.True(all.Status == CommandStatus.Ok, Describe(all));
        Assert.Equal(["ORDER.INVOICE_HAS_CREDIT_NOTES"], Codes(await ReversePurchaseInvoice(s, "rev3", inv.PurchaseInvoiceId)));
        Assert.Equal(CommandStatus.Ok, (await ReverseCredit(s, "rev4", all.Value!.CreditNoteId)).Status);
        var back = await ReversePurchaseInvoice(s, "rev5", inv.PurchaseInvoiceId);
        Assert.True(back.Status == CommandStatus.Ok, Describe(back));
        Assert.Equal((1000m, -1000m, 0m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr), await BalanceAsync(s, pur.Payable)));
        foreach (string chain in new[] { "LEDGER", "CLEARING", "STOCK" })
        {
            var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify));
        }
    }

    /// <summary>The counter account of a write-off (an expense account without open items), its determination and the series of the document type (the series of the supplier invoices).</summary>
    private static async Task<Guid> WriteOffSetupAsync(S s)
    {
        var t = s.T;
        Guid account = await AccountAsync(t, "WO-ACC", "EXPENSE", "NONE");
        Assert.Equal(CommandStatus.Ok, (await new AccountDeterminationCommands(t.App).CreateAsync(t.TenantId, t.Context("det-wo", "write.config"),
            new(t.CompanyId, D(("role_code", "GR_IR_WRITE_OFF"), ("valid_from", "2026-01-01"), ("priority", 1), ("account_id", account))))).Status);
        await t.ExecuteAsync("insert into core.number_series_assignment (tenant_id, company_id, document_type, series_id, effective_from, created_by) select @t, @c, 'GR_IR_WRITE_OFF', series_id, date '2026-01-01', 'test' from core.number_series_assignment where tenant_id = @t and document_type = 'AP_INVOICE' limit 1");
        return account;
    }

    private static Task<CommandResult<GrIrWriteOffResult>> WriteOff(S s, string key, decimal expected, Guid order, string reason = "NO_INVOICE") =>
        new PurchaseInvoiceCommands(s.T.App).WriteOffAsync(s.T.TenantId, Ctx(s, key, "purchase.invoice"), new(s.T.CompanyId, new DateOnly(2026, 4, 1), reason, "never invoiced", [new GrIrWriteOffItem(expected, PurchaseOrderId: order, PurchaseOrderLineNo: 1)]));

    private static Task<CommandResult<ReversedGrIrWriteOff>> ReverseWriteOff(S s, string key, Guid document, string reason = "CORRECTION") =>
        new PurchaseInvoiceCommands(s.T.App).ReverseWriteOffAsync(s.T.TenantId, Ctx(s, key, "purchase.invoice"), new(s.T.CompanyId, document, reason));

    [Fact]
    public async Task AGrIrResidualIsWrittenOffAgainstTheWriteOffAccountAndTheWriteOffCanBeReversed()
    {
        var s = await SetupAsync();
        var t = s.T;
        var pur = await PurchaseSetupAsync(s);
        Guid wo = await WriteOffSetupAsync(s);
        var po = await DomesticPurchaseOrderAsync(s, "po", 100, 10);
        var receipt = await ReceiveAsync(s, "r1", po, 100);
        var inv = (await PostPurchaseInvoice(s, "i1", "SI-1", 750, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 60, 10, 600, pur.Code, 150))).Value!;
        Assert.Equal(-400m, await BalanceAsync(s, s.GrIr));   // 400 of the 1000 received are never invoiced

        Assert.Equal(["ORDER.GRIR_RESIDUAL_CHANGED"], Codes(await WriteOff(s, "w1", -300, po.OrderId)));
        Assert.Equal(["ORDER.GRIR_ITEM_INVALID"], Codes(await new PurchaseInvoiceCommands(t.App).WriteOffAsync(t.TenantId, Ctx(s, "w2", "purchase.invoice"),
            new(t.CompanyId, new DateOnly(2026, 4, 1), "X", "x", [new GrIrWriteOffItem(0m, OpenItems: [new GrIrItemRef(inv.JournalDocumentId, 1)])]))));   // the invoice item is cleared
        Assert.Equal(["ORDER.GRIR_ITEM_INVALID"], Codes(await new PurchaseInvoiceCommands(t.App).WriteOffAsync(t.TenantId, Ctx(s, "w3", "purchase.invoice"),
            new(t.CompanyId, new DateOnly(2026, 4, 1), "X", "x", [new GrIrWriteOffItem(-400m, ReceiptRef: new GrIrDirectReceiptRef(Guid.NewGuid(), 1))]))));
        Assert.Equal(["SCHEMA.INVALID_VALUE"], Codes(await new PurchaseInvoiceCommands(t.App).WriteOffAsync(t.TenantId, Ctx(s, "w4", "purchase.invoice"),
            new(t.CompanyId, new DateOnly(2026, 4, 1), "X", "x", [new GrIrWriteOffItem(-400m)]))));
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await new PurchaseInvoiceCommands(t.App).WriteOffAsync(t.TenantId, Ctx(s, "w5", "sales.invoice"),
            new(t.CompanyId, new DateOnly(2026, 4, 1), "X", "x", [new GrIrWriteOffItem(-400m, PurchaseOrderId: po.OrderId, PurchaseOrderLineNo: 1)]))));

        var r = await WriteOff(s, "w6", -400, po.OrderId);
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        var m = r.Value!;
        Assert.Equal((-400m, 1), (m.TotalResidualLc, m.ItemCount));
        Assert.Equal(("GR_IR_WRITE_OFF", "ORDER", "gr-ir:write-off"), (
            await t.ScalarAsync<string>($"select document_type from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'"),
            await t.ScalarAsync<string>($"select origin from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'"),
            await t.ScalarAsync<string>($"select command_name from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'")));
        Assert.Equal((0m, -400m, "CLEARED"), (await BalanceAsync(s, s.GrIr), await BalanceAsync(s, wo), await ItemStatusAsync(s, receipt.JournalDocumentId!.Value)));
        Assert.Equal(["ORDER.GRIR_ITEM_INVALID"], Codes(await WriteOff(s, "w7", 0, po.OrderId)));   // nothing is left to write off

        // the reversal: the reason is CORRECTION or ERROR, the document is a write-off, and it is reversed once
        Assert.Equal(["REVERSAL.REASON_NOT_ALLOWED"], Codes(await ReverseWriteOff(s, "x1", m.JournalDocumentId, "AUTO_REVERSAL")));
        Assert.Equal(["ORDER.GRIR_WRITE_OFF_NOT_FOUND"], Codes(await ReverseWriteOff(s, "x2", inv.JournalDocumentId)));
        var rv = await ReverseWriteOff(s, "x3", m.JournalDocumentId);
        Assert.True(rv.Status == CommandStatus.Ok, Describe(rv));
        Assert.Equal((-400m, 0m, "PARTIAL", "reversed"), (await BalanceAsync(s, s.GrIr), await BalanceAsync(s, wo), await ItemStatusAsync(s, receipt.JournalDocumentId!.Value),
            await t.ScalarAsync<string>($"select status from core.journal_document where tenant_id = @t and document_id = '{m.JournalDocumentId}'")));
        Assert.Equal("GR_IR_WRITE_OFF", await t.ScalarAsync<string>($"select document_type from core.journal_document where tenant_id = @t and document_id = '{rv.Value!.ReversalDocumentId}'"));
        Assert.Equal(["ORDER.GRIR_WRITE_OFF_REVERSED"], Codes(await ReverseWriteOff(s, "x4", m.JournalDocumentId)));
        Assert.True((await ReverseWriteOff(s, "x3", m.JournalDocumentId)).IdempotentReplay);

        // the residual is open again and can be written off again
        var again = await WriteOff(s, "w8", -400, po.OrderId);
        Assert.True(again.Status == CommandStatus.Ok, Describe(again));
        Assert.Equal(0m, await BalanceAsync(s, s.GrIr));
        foreach (string chain in new[] { "LEDGER", "CLEARING", "STOCK" })
        {
            var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify));
        }
    }

    private static async Task<StockDocumentResult> DirectReceiptAsync(S s, string key, decimal qty, decimal price)
    {
        var r = await new StockCommands(s.T.App).PostAsync(s.T.TenantId, Ctx(s, key, "stock.post"),
            new PostStockDocumentRequest(s.T.CompanyId, "RECEIPT", new DateOnly(2026, 3, 10), new DateOnly(2026, 3, 10), [new StockLineInput("D1", s.Item, s.Warehouse, qty, "C62", UnitPrice: price)]));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        return r.Value!;
    }

    private static PurchaseInvoiceLineInput DirectLine(Guid stockDocument, decimal qty, decimal price, decimal net, Guid code, decimal tax) =>
        new("L1", Guid.Empty, 0, qty, price, net, code, tax, ReceiptRef: new GrIrDirectReceiptRef(stockDocument, 1));

    [Fact]
    public async Task AReceiptWithoutAnOrderIsMatchedByItsReceiptReferenceAndItsResidualCanBeWrittenOff()
    {
        var s = await SetupAsync();
        var t = s.T;
        var pur = await PurchaseSetupAsync(s);
        Guid wo = await WriteOffSetupAsync(s);
        var receipt = await DirectReceiptAsync(s, "sr1", 100, 10);   // 1000 in stock and in GR/IR, no order
        Assert.Equal(-1000m, await BalanceAsync(s, s.GrIr));

        // 60 at 11: the match is as for an order line, the difference of 60 is on hand, and no order exists
        var r = await PostPurchaseInvoice(s, "i1", "SI-1", 825, DirectLine(receipt.StockDocumentId, 60, 11, 660, pur.Code, 165));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        var m = r.Value!;
        Assert.Equal((1060m, -400m, "PARTIAL"), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr), await ItemStatusAsync(s, receipt.JournalDocumentId!.Value)));
        Assert.Equal((true, true, receipt.StockDocumentId, 1L), (
            await t.ScalarAsync<bool>($"select purchase_order_id is null and receipt_id is null from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{m.PurchaseInvoiceId}'"),
            await t.ScalarAsync<bool>($"select price_difference_lc = 60 and on_hand_part_lc = 60 from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{m.PurchaseInvoiceId}'"),
            await t.ScalarAsync<Guid>($"select stock_document_id from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{m.PurchaseInvoiceId}'"),
            await t.ScalarAsync<long>($"select stock_document_line_no from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{m.PurchaseInvoiceId}'")));

        // the limits of the receipt line, the two reference forms, the credit and the reversal of the receipt
        Assert.Equal(["MATCH.QUANTITY_EXCEEDS_RECEIVED"], Codes(await PostPurchaseInvoice(s, "i2", "SI-2", 512.5m, DirectLine(receipt.StockDocumentId, 41, 10, 410, pur.Code, 102.5m))));
        Assert.Equal(["MATCH.NO_RECEIPT"], Codes(await PostPurchaseInvoice(s, "i3", "SI-3", 125, DirectLine(Guid.NewGuid(), 10, 10, 100, pur.Code, 25))));
        var po = await DomesticPurchaseOrderAsync(s, "po", 10, 10);
        Assert.Equal(["ORDER.INVOICE_LINE_REFERENCE_MISSING"], Codes(await PostPurchaseInvoice(s, "i4", "SI-4", 125, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 10, 10, 100, pur.Code, 25, ReceiptRef: new GrIrDirectReceiptRef(receipt.StockDocumentId, 1)))));
        Assert.Equal(["ORDER.INVOICE_LINE_REFERENCE_MISSING"], Codes(await PostPurchaseInvoice(s, "i5", "SI-5", 125, new PurchaseInvoiceLineInput("L1", Guid.Empty, 0, 10, 10, 100, pur.Code, 25))));
        // a credit note against the line of a receipt without an order: the price correction goes to the stock on hand as for an order line, and the invoice waits for its credit note to be reversed
        var credit = await PostCredit(s, "c1", "CN-1", m.PurchaseInvoiceId, 82.5m, new PurchaseCreditLineInput("C1", 1, 66, 16.5m));
        Assert.True(credit.Status == CommandStatus.Ok, Describe(credit));
        Assert.Equal((994m, -66m, 66m), (await BalanceAsync(s, s.Inventory), await SumOfAsync(s, credit.Value!.JournalDocumentId, s.Inventory), await t.ScalarAsync<decimal>($"select -value_lc from core.stock_movement where tenant_id = @t and stock_document_id = '{credit.Value.StockDocumentId}'")));
        Assert.Equal(["ORDER.CREDIT_EXCEEDS_INVOICED"], Codes(await PostCredit(s, "c2", "CN-2", m.PurchaseInvoiceId, 744m, new PurchaseCreditLineInput("C1", 1, 595, 149m))));
        Assert.Equal(["ORDER.INVOICE_HAS_CREDIT_NOTES"], Codes(await ReversePurchaseInvoice(s, "rev0", m.PurchaseInvoiceId)));
        Assert.Equal(CommandStatus.Ok, (await ReverseCredit(s, "revc", credit.Value.CreditNoteId)).Status);
        Assert.Equal(["ORDER.RECEIPT_INVOICED"], Codes(await new StockCommands(t.App).ReverseAsync(t.TenantId, Ctx(s, "sr", "stock.reverse"), new(t.CompanyId, receipt.StockDocumentId, "CORRECTION"))));

        // the invoice is reversed with its adjustment and the GR/IR clearing, then matched again
        var rev = await ReversePurchaseInvoice(s, "rev1", m.PurchaseInvoiceId);
        Assert.True(rev.Status == CommandStatus.Ok, Describe(rev));
        Assert.Equal((1000m, -1000m, "OPEN"), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr), await ItemStatusAsync(s, receipt.JournalDocumentId!.Value)));
        var again = await PostPurchaseInvoice(s, "i6", "SI-6", 825, DirectLine(receipt.StockDocumentId, 60, 11, 660, pur.Code, 165));
        Assert.True(again.Status == CommandStatus.Ok, Describe(again));

        // what is never invoiced is written off through the receipt reference
        var wr = await new PurchaseInvoiceCommands(t.App).WriteOffAsync(t.TenantId, Ctx(s, "w1", "purchase.invoice"),
            new(t.CompanyId, new DateOnly(2026, 4, 1), "NO_INVOICE", "never invoiced", [new GrIrWriteOffItem(-400m, ReceiptRef: new GrIrDirectReceiptRef(receipt.StockDocumentId, 1))]));
        Assert.True(wr.Status == CommandStatus.Ok, Describe(wr));
        Assert.Equal((0m, -400m), (await BalanceAsync(s, s.GrIr), await BalanceAsync(s, wo)));
        foreach (string chain in new[] { "LEDGER", "CLEARING", "STOCK" })
        {
            var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify));
        }
    }

    [Fact]
    public async Task AReceiptWithoutAnOrderCanNameItsSupplierAndAnInvoiceOfAnotherSupplierDoesNotMatchIt()
    {
        var s = await SetupAsync();
        var t = s.T;
        var pur = await PurchaseSetupAsync(s);
        var stock = new StockCommands(t.App);
        StockLineInput Line() => new("D1", s.Item, s.Warehouse, 10, "C62", UnitPrice: 10m);
        PostStockDocumentRequest Receipt(Guid? supplier, string type = "RECEIPT") => new(t.CompanyId, type, new DateOnly(2026, 3, 10), new DateOnly(2026, 3, 10), [Line()], SupplierPartnerId: supplier);

        // the supplier is a supplier, a receipt is the only document with one
        Assert.Equal(["CONFIG.INVALID_REFERENCE"], Codes(await stock.PostAsync(t.TenantId, Ctx(s, "sup1", "stock.post"), Receipt(s.Customer))));
        Assert.Equal(["CONFIG.INVALID_REFERENCE"], Codes(await stock.PostAsync(t.TenantId, Ctx(s, "sup2", "stock.post"), Receipt(Guid.NewGuid()))));
        Assert.Contains("/supplier_partner_id", (await stock.PostAsync(t.TenantId, Ctx(s, "sup3", "stock.post"), Receipt(s.Supplier, "ISSUE"))).Errors.Select(e => e.Path));

        var named = await stock.PostAsync(t.TenantId, Ctx(s, "sup4", "stock.post"), Receipt(s.Supplier));
        Assert.True(named.Status == CommandStatus.Ok, Describe(named));
        Assert.Equal(s.Supplier, await t.ScalarAsync<Guid>($"select supplier_partner_id from core.stock_document where tenant_id = @t and stock_document_id = '{named.Value!.StockDocumentId}'"));
        var unnamed = await stock.PostAsync(t.TenantId, Ctx(s, "sup5", "stock.post"), Receipt(null));
        Assert.True(unnamed.Status == CommandStatus.Ok, Describe(unnamed));

        // another supplier cannot invoice the receipt, the named one and the unnamed receipt are matched
        Guid other = await PartnerAsync(t, "other-sup", "OTHER-SUP", false);
        var wrong = await new PurchaseInvoiceCommands(t.App).PostAsync(t.TenantId, Ctx(s, "i1", "purchase.invoice"),
            new(t.CompanyId, other, "OS-1", new DateOnly(2026, 3, 20), "DKK", 125, [DirectLine(named.Value.StockDocumentId, 10, 10, 100, pur.Code, 25)]));
        Assert.Equal(["MATCH.NO_RECEIPT"], Codes(wrong));
        var right = await PostPurchaseInvoice(s, "i2", "SI-1", 125, DirectLine(named.Value.StockDocumentId, 10, 10, 100, pur.Code, 25));
        Assert.True(right.Status == CommandStatus.Ok, Describe(right));
        var free = await PostPurchaseInvoice(s, "i3", "SI-2", 125, DirectLine(unnamed.Value!.StockDocumentId, 10, 10, 100, pur.Code, 25));
        Assert.True(free.Status == CommandStatus.Ok, Describe(free));
    }

    [Fact]
    public async Task AReceiptLineInAUnitThatTheCoveredQuantityDoesNotDivideIsSplitInTheBaseUnit()
    {
        var s = await SetupAsync();
        var t = s.T;
        var pur = await PurchaseSetupAsync(s);
        await t.ExecuteAsync("insert into core.company_order_setting_version (tenant_id, company_id, effective_from, allow_invoice_before_receipt, created_by) values (@t, @c, date '2026-01-01', true, 'test')");
        var created = await s.Orders.CreateAsync(OrderKind.Purchase, t.TenantId, Ctx(s, "po", "purchase.order"), new(
            D(("company_id", t.CompanyId), ("order_date", "2026-03-01"), ("order_currency", "DKK"), ("supplier_partner_id", s.Supplier), ("ship_from_country", "DK")),
            [D(("item_id", s.Item), ("quantity", 100), ("unit_code", "C62"), ("unit_price", 10), ("warehouse_id", s.Warehouse), ("match_mode", "TWO_WAY"))]));
        var po = created.Value!;
        Assert.Equal(CommandStatus.Ok, (await PostPurchaseInvoice(s, "i1", "SI-1", 137.5m, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 10, 11, 110, pur.Code, 27.5m))).Status);

        // two pallets of 24 are 48 pieces: the 10 pieces that the invoice covers are not a whole number of pallets, so the line is split in pieces
        var r = await s.Cmds.PostReceiptAsync(t.TenantId, Ctx(s, "r1", "purchase.receive"), new(t.CompanyId, new DateOnly(2026, 3, 10), [new("R1", po.OrderId, 1, 2, "PF")], DeliveryNoteReference: "DN-1"));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        var m = r.Value!;
        Assert.Equal((2L, 10m, "C62", 110m, "INVOICE", 38m, 380m, "COMPUTED", 490m), (
            await t.ScalarAsync<long>($"select stock_document_line_count from core.purchase_receipt_line where tenant_id = @t and receipt_id = '{m.DocumentId}'"),
            await t.ScalarAsync<decimal>($"select base_quantity from core.stock_movement where tenant_id = @t and stock_document_id = '{m.StockDocumentId}' and line_no = 1"),
            (await t.ScalarAsync<string>($"select unit_code from core.stock_movement where tenant_id = @t and stock_document_id = '{m.StockDocumentId}' and line_no = 1")).Trim(),
            await t.ScalarAsync<decimal>($"select value_lc from core.stock_movement where tenant_id = @t and stock_document_id = '{m.StockDocumentId}' and line_no = 1"),
            await t.ScalarAsync<string>($"select cost_source from core.stock_movement where tenant_id = @t and stock_document_id = '{m.StockDocumentId}' and line_no = 1"),
            await t.ScalarAsync<decimal>($"select base_quantity from core.stock_movement where tenant_id = @t and stock_document_id = '{m.StockDocumentId}' and line_no = 2"),
            await t.ScalarAsync<decimal>($"select value_lc from core.stock_movement where tenant_id = @t and stock_document_id = '{m.StockDocumentId}' and line_no = 2"),
            await t.ScalarAsync<string>($"select cost_source from core.stock_movement where tenant_id = @t and stock_document_id = '{m.StockDocumentId}' and line_no = 2"),
            await BalanceAsync(s, s.Inventory)));
    }

    [Fact]
    public async Task AnInvoiceBeforeReceiptWaitsInGrIrAndTheReceiptsCoverItAtTheInvoiceValue()
    {
        var s = await SetupAsync();
        var t = s.T;
        var pur = await PurchaseSetupAsync(s);
        await t.ExecuteAsync("insert into core.company_order_setting_version (tenant_id, company_id, effective_from, allow_invoice_before_receipt, created_by) values (@t, @c, date '2026-01-01', true, 'test')");
        var created = await s.Orders.CreateAsync(OrderKind.Purchase, t.TenantId, Ctx(s, "po", "purchase.order"), new(
            D(("company_id", t.CompanyId), ("order_date", "2026-03-01"), ("order_currency", "DKK"), ("supplier_partner_id", s.Supplier), ("ship_from_country", "DK")),
            [D(("item_id", s.Item), ("quantity", 100), ("unit_code", "C62"), ("unit_price", 10), ("warehouse_id", s.Warehouse), ("match_mode", "TWO_WAY"))]));
        Assert.True(created.Status == CommandStatus.Ok, Describe(created));
        var po = created.Value!;

        // 60 of the 100 are invoiced at 11 before anything is received: Dr GR/IR 660 waits, no stock moves, no difference is posted
        var r = await PostPurchaseInvoice(s, "i1", "SI-1", 825, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 60, 11, 660, pur.Code, 165));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        var inv = r.Value!;
        Assert.Null(inv.StockDocumentId);
        Assert.Equal((660m, 660m, 0m, 660m), (await SumOfAsync(s, inv.JournalDocumentId, s.GrIr), await BalanceAsync(s, s.GrIr), await BalanceAsync(s, s.Inventory),
            await t.ScalarAsync<decimal>($"select unreceived_gr_ir_lc from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{inv.PurchaseInvoiceId}'")));
        Assert.Equal("OPEN", await ItemStatusAsync(s, inv.JournalDocumentId));
        Assert.Equal(["MATCH.QUANTITY_EXCEEDS_ORDERED"], Codes(await PostPurchaseInvoice(s, "i2", "SI-2", 512.5m, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 41, 10, 410, pur.Code, 102.5m))));

        // 40 are received: they cover 40 of the 60 at the invoice value 440, and the receipt clears that part of the invoice's GR/IR debit
        var first = await ReceiveAsync(s, "r1", po, 40);
        Assert.Equal((440m, 440m, 220m, "PARTIAL"), (first.Lines[0].ValueLc ?? 0m, await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr), await ItemStatusAsync(s, inv.JournalDocumentId)));
        Assert.Equal(("INVOICE", 40m), (
            await t.ScalarAsync<string>($"select cost_source from core.stock_movement where tenant_id = @t and stock_document_id = '{first.StockDocumentId}' and line_no = 1"),
            await t.ScalarAsync<decimal>("select coalesce(sum(covered_quantity), 0) from core.purchase_invoice_coverage where tenant_id = @t")));

        // 60 more: 20 cover the rest of the invoice at its value (220), 40 are at the order price (400); the line is split in two movements
        var second = await ReceiveAsync(s, "r2", po, 60, "2026-03-11");
        Assert.Equal((620m, 1060m, -400m, "CLEARED"), (second.Lines[0].ValueLc ?? 0m, await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr), await ItemStatusAsync(s, inv.JournalDocumentId)));
        Assert.Equal((2L, "INVOICE", 220m, "COMPUTED", 400m), (
            await t.ScalarAsync<long>($"select stock_document_line_count from core.purchase_receipt_line where tenant_id = @t and receipt_id = '{second.DocumentId}'"),
            await t.ScalarAsync<string>($"select cost_source from core.stock_movement where tenant_id = @t and stock_document_id = '{second.StockDocumentId}' and line_no = 1"),
            await t.ScalarAsync<decimal>($"select value_lc from core.stock_movement where tenant_id = @t and stock_document_id = '{second.StockDocumentId}' and line_no = 1"),
            await t.ScalarAsync<string>($"select cost_source from core.stock_movement where tenant_id = @t and stock_document_id = '{second.StockDocumentId}' and line_no = 2"),
            await t.ScalarAsync<decimal>($"select value_lc from core.stock_movement where tenant_id = @t and stock_document_id = '{second.StockDocumentId}' and line_no = 2")));

        // the last 40 are matched to the units that no invoice covered, at the order price: no difference and GR/IR is empty
        var rest = await PostPurchaseInvoice(s, "i3", "SI-3", 500, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 40, 10, 400, pur.Code, 100));
        Assert.True(rest.Status == CommandStatus.Ok, Describe(rest));
        Assert.Equal((0m, 1060m), (await BalanceAsync(s, s.GrIr), await BalanceAsync(s, s.Inventory)));
        Assert.Equal(["MATCH.QUANTITY_EXCEEDS_ORDERED"], Codes(await PostPurchaseInvoice(s, "i4", "SI-4", 12.5m, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 1, 10, 10, pur.Code, 2.5m))));

        // the receipt that covered is reversed (after the invoice that matched it): the coverage is given back and the invoice waits again for those 20
        Assert.Equal(["ORDER.RECEIPT_INVOICED"], Codes(await s.Cmds.ReverseReceiptAsync(t.TenantId, Ctx(s, "rr0", "purchase.receive"), new(t.CompanyId, second.DocumentId, "CORRECTION"))));
        Assert.Equal(CommandStatus.Ok, (await ReversePurchaseInvoice(s, "rev3", rest.Value!.PurchaseInvoiceId)).Status);
        var rv = await s.Cmds.ReverseReceiptAsync(t.TenantId, Ctx(s, "rr1", "purchase.receive"), new(t.CompanyId, second.DocumentId, "CORRECTION"));
        Assert.True(rv.Status == CommandStatus.Ok, Describe(rv));
        Assert.Equal((440m, 220m, "PARTIAL", 40m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr), await ItemStatusAsync(s, inv.JournalDocumentId),
            await t.ScalarAsync<decimal>("select coalesce(sum(covered_quantity), 0) from core.purchase_invoice_coverage where tenant_id = @t")));
        var again = await ReceiveAsync(s, "r3", po, 60, "2026-03-12");
        Assert.Equal((620m, "CLEARED"), (again.Lines[0].ValueLc ?? 0m, await ItemStatusAsync(s, inv.JournalDocumentId)));
        foreach (string chain in new[] { "LEDGER", "CLEARING", "STOCK" })
        {
            var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify));
        }
    }

    [Fact]
    public async Task AnInvoiceBeforeReceiptInAForeignCurrencyIsCoveredByTheReceiptsAtTheInvoiceValueInBothCurrencies()
    {
        var s = await SetupAsync();
        var t = s.T;
        var pur = await PurchaseSetupAsync(s);
        await t.ExecuteAsync("insert into core.company_order_setting_version (tenant_id, company_id, effective_from, allow_invoice_before_receipt, created_by) values (@t, @c, date '2026-01-01', true, 'test')");
        // the rates of USD to EUR are those of USD to DKK times the rate of DKK to EUR (0.134), so the group amounts of the items agree
        await t.ExecuteAsync("insert into core.exchange_rate (tenant_id, rate_type, from_currency, to_currency, valid_from, rate) values (@t, 'SPOT', 'USD', 'DKK', date '2026-03-01', 7.0), (@t, 'SPOT', 'USD', 'EUR', date '2026-03-01', 0.938), (@t, 'SPOT', 'USD', 'DKK', date '2026-03-10', 7.0), (@t, 'SPOT', 'USD', 'EUR', date '2026-03-10', 0.938), (@t, 'SPOT', 'USD', 'DKK', date '2026-03-11', 7.0), (@t, 'SPOT', 'USD', 'EUR', date '2026-03-11', 0.938), (@t, 'SPOT', 'USD', 'DKK', date '2026-03-20', 7.2), (@t, 'SPOT', 'USD', 'EUR', date '2026-03-20', 0.9648)");
        var created = await s.Orders.CreateAsync(OrderKind.Purchase, t.TenantId, Ctx(s, "po", "purchase.order"), new(
            D(("company_id", t.CompanyId), ("order_date", "2026-03-01"), ("order_currency", "USD"), ("supplier_partner_id", s.Supplier), ("ship_from_country", "DK")),
            [D(("item_id", s.Item), ("quantity", 100), ("unit_code", "C62"), ("unit_price", 10), ("warehouse_id", s.Warehouse), ("match_mode", "TWO_WAY"))]));
        Assert.True(created.Status == CommandStatus.Ok, Describe(created));
        var po = created.Value!;

        // 60 of the 100 are invoiced at 11 USD before anything is received, at 7.2: Dr GR/IR 660 USD = 4752 DKK waits
        var r = await new PurchaseInvoiceCommands(t.App).PostAsync(t.TenantId, Ctx(s, "i1", "purchase.invoice"),
            new(t.CompanyId, s.Supplier, "SI-1", new DateOnly(2026, 3, 20), "USD", 825, [new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 60, 11, 660, pur.Code, 165)]));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        var inv = r.Value!;
        Assert.Equal((4752m, 0m, 4752m), (await BalanceAsync(s, s.GrIr), await BalanceAsync(s, s.Inventory),
            await t.ScalarAsync<decimal>($"select unreceived_gr_ir_lc from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{inv.PurchaseInvoiceId}'")));

        // 40 are received at 7.0: they cover 40 of the 60 at the invoice value, 440 USD and 3168 DKK, whatever the rate of the receipt
        var first = await ReceiveAsync(s, "r1", po, 40);
        Assert.Equal((3168m, 3168m, 1584m, "PARTIAL"), (first.Lines[0].ValueLc ?? 0m, await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr), await ItemStatusAsync(s, inv.JournalDocumentId)));
        Assert.Equal((440m, "USD"), (
            await t.ScalarAsync<decimal>($"select value_tc from core.stock_movement where tenant_id = @t and stock_document_id = '{first.StockDocumentId}' and line_no = 1"),
            await t.ScalarAsync<string>($"select currency_tc from core.stock_movement where tenant_id = @t and stock_document_id = '{first.StockDocumentId}' and line_no = 1")));

        // 60 more: 20 cover the rest of the invoice (220 USD, 1584 DKK), 40 are at the order price (400 USD at 7.0 = 2800 DKK)
        var second = await ReceiveAsync(s, "r2", po, 60, "2026-03-11");
        Assert.Equal((4384m, 7552m, -2800m, "CLEARED"), (second.Lines[0].ValueLc ?? 0m, await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr), await ItemStatusAsync(s, inv.JournalDocumentId)));

        // the receipt that covered is reversed: the coverage is given back and the invoice waits again for those 20
        var undone = await s.Cmds.ReverseReceiptAsync(t.TenantId, Ctx(s, "rr1", "purchase.receive"), new(t.CompanyId, second.DocumentId, "CORRECTION"));
        Assert.True(undone.Status == CommandStatus.Ok, Describe(undone));
        Assert.Equal((3168m, 1584m, "PARTIAL"), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr), await ItemStatusAsync(s, inv.JournalDocumentId)));
        foreach (string chain in new[] { "LEDGER", "CLEARING", "STOCK", "FULFILMENT" })
        {
            var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify) + string.Join(";", verify.Value?.Breaks.Select(b => b.Code + b.Detail) ?? []));
        }
    }

    [Fact]
    public async Task AMixedTwoWayLineInAForeignCurrencyMatchesWhatIsReceivedAndLeavesTheRestWaitingInGrIr()
    {
        var s = await SetupAsync();
        var t = s.T;
        var pur = await PurchaseSetupAsync(s);
        await t.ExecuteAsync("insert into core.company_order_setting_version (tenant_id, company_id, effective_from, allow_invoice_before_receipt, created_by) values (@t, @c, date '2026-01-01', true, 'test')");
        await t.ExecuteAsync("insert into core.exchange_rate (tenant_id, rate_type, from_currency, to_currency, valid_from, rate) values (@t, 'SPOT', 'USD', 'DKK', date '2026-03-01', 7.0), (@t, 'SPOT', 'USD', 'EUR', date '2026-03-01', 0.938), (@t, 'SPOT', 'USD', 'DKK', date '2026-03-10', 7.0), (@t, 'SPOT', 'USD', 'EUR', date '2026-03-10', 0.938), (@t, 'SPOT', 'USD', 'DKK', date '2026-03-11', 7.0), (@t, 'SPOT', 'USD', 'EUR', date '2026-03-11', 0.938), (@t, 'SPOT', 'USD', 'DKK', date '2026-03-20', 7.2), (@t, 'SPOT', 'USD', 'EUR', date '2026-03-20', 0.9648)");
        Guid clrSeries = Guid.NewGuid();
        await t.ExecuteAsync("insert into core.number_series (tenant_id, company_id, series_id, series_code, prefix, include_fiscal_year, separator, number_length, is_legal) values (@t, @c, @s, 'GL-CLR', 'CL', true, '-', 6, true); " +
            "insert into core.number_series_assignment (tenant_id, company_id, document_type, series_id, effective_from, created_by) values (@t, @c, 'CLEARING', @s, date '2026-01-01', 'test'); " +
            "insert into core.number_range_counter (tenant_id, company_id, series_id, fiscal_year, last_number) values (@t, @c, @s, 2026, 0)", ("c", t.CompanyId), ("s", clrSeries));
        var created = await s.Orders.CreateAsync(OrderKind.Purchase, t.TenantId, Ctx(s, "po", "purchase.order"), new(
            D(("company_id", t.CompanyId), ("order_date", "2026-03-01"), ("order_currency", "USD"), ("supplier_partner_id", s.Supplier), ("ship_from_country", "DK")),
            [D(("item_id", s.Item), ("quantity", 100), ("unit_code", "C62"), ("unit_price", 10), ("warehouse_id", s.Warehouse), ("match_mode", "TWO_WAY"))]));
        Assert.True(created.Status == CommandStatus.Ok, Describe(created));
        var po = created.Value!;
        var received = await ReceiveAsync(s, "r1", po, 40);   // 400 USD at 7.0 = 2800 DKK
        Assert.Equal((2800m, -2800m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr)));

        // 60 are invoiced at 10 USD (600) on 20 March at 7.2: 40 match the receipt (400 USD = 2880 DKK against 2800: the exchange difference), 20 wait (200 USD = 1440 DKK)
        var r = await new PurchaseInvoiceCommands(t.App).PostAsync(t.TenantId, Ctx(s, "i1", "purchase.invoice"),
            new(t.CompanyId, s.Supplier, "SI-1", new DateOnly(2026, 3, 20), "USD", 750, [new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 60, 10, 600, pur.Code, 150)]));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        var inv = r.Value!;
        Assert.Equal((2800m, 1440m, "PARTIAL", 1440m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr), await ItemStatusAsync(s, inv.JournalDocumentId),
            await t.ScalarAsync<decimal>($"select unreceived_gr_ir_lc from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{inv.PurchaseInvoiceId}' and unreceived_gr_ir_lc > 0")));

        // the 20 that waited are received at 7.0 and cover the rest at the invoice value, 200 USD and 1440 DKK
        var rest = await ReceiveAsync(s, "r2", po, 20, "2026-03-11");
        Assert.Equal((1440m, 4240m, 0m, "CLEARED"), (rest.Lines[0].ValueLc ?? 0m, await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr), await ItemStatusAsync(s, inv.JournalDocumentId)));
        foreach (string chain in new[] { "LEDGER", "CLEARING", "STOCK", "FULFILMENT" })
        {
            var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify) + string.Join(";", verify.Value?.Breaks.Select(b => b.Code + b.Detail) ?? []));
        }
    }

    [Fact]
    public async Task AMixedTwoWayLineMatchesWhatIsReceivedAndLeavesTheRestWaitingInGrIr()
    {
        var s = await SetupAsync();
        var t = s.T;
        var pur = await PurchaseSetupAsync(s);
        await t.ExecuteAsync("insert into core.company_order_setting_version (tenant_id, company_id, effective_from, allow_invoice_before_receipt, created_by) values (@t, @c, date '2026-01-01', true, 'test')");
        var created = await s.Orders.CreateAsync(OrderKind.Purchase, t.TenantId, Ctx(s, "po", "purchase.order"), new(
            D(("company_id", t.CompanyId), ("order_date", "2026-03-01"), ("order_currency", "DKK"), ("supplier_partner_id", s.Supplier), ("ship_from_country", "DK")),
            [D(("item_id", s.Item), ("quantity", 100), ("unit_code", "C62"), ("unit_price", 10), ("warehouse_id", s.Warehouse), ("match_mode", "TWO_WAY"))]));
        Assert.True(created.Status == CommandStatus.Ok, Describe(created));
        var po = created.Value!;
        await ReceiveAsync(s, "r1", po, 40);   // 400 in stock and GR/IR
        Assert.Equal((400m, -400m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr)));

        // 60 at 11 on one line: 40 are received (value 400, invoice value 440, difference 40 on hand), 20 are not (220 waits)
        var r = await PostPurchaseInvoice(s, "i1", "SI-1", 825, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 60, 11, 660, pur.Code, 165));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        var inv = r.Value!;
        Assert.Equal((440m, 220m, 2L), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr),
            await t.ScalarAsync<long>($"select count(*) from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{inv.PurchaseInvoiceId}'")));
        Assert.Equal((40m, 440m, 20m, 220m), (
            await t.ScalarAsync<decimal>($"select base_quantity from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{inv.PurchaseInvoiceId}' and receipt_id is not null"),
            await t.ScalarAsync<decimal>($"select net_amount from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{inv.PurchaseInvoiceId}' and receipt_id is not null"),
            await t.ScalarAsync<decimal>($"select base_quantity from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{inv.PurchaseInvoiceId}' and receipt_id is null"),
            await t.ScalarAsync<decimal>($"select unreceived_gr_ir_lc from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{inv.PurchaseInvoiceId}' and receipt_id is null")));
        Assert.Equal("PARTIAL", await ItemStatusAsync(s, inv.JournalDocumentId));
        Assert.Equal(["MATCH.QUANTITY_EXCEEDS_ORDERED"], Codes(await PostPurchaseInvoice(s, "i2", "SI-2", 512.5m, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 41, 10, 410, pur.Code, 102.5m))));

        // the next receipt of 20 covers the waiting part at the invoice value, and GR/IR is empty
        var second = await ReceiveAsync(s, "r2", po, 20, "2026-03-11");
        Assert.Equal((220m, 660m, 0m, "CLEARED"), (second.Lines[0].ValueLc ?? 0m, await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr), await ItemStatusAsync(s, inv.JournalDocumentId)));

        foreach (string chain in new[] { "LEDGER", "CLEARING", "STOCK" })
        {
            var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify));
        }
    }


    [Fact]
    public async Task AGrIrItemInAForeignCurrencyIsWrittenOffAtItsBookValueInThatCurrencyAndTheWriteOffIsReversed()
    {
        var s = await SetupAsync();
        var t = s.T;
        await PurchaseSetupAsync(s);
        Guid wo = await WriteOffSetupAsync(s);
        await t.ExecuteAsync("insert into core.exchange_rate (tenant_id, rate_type, from_currency, to_currency, valid_from, rate) values (@t, 'SPOT', 'USD', 'DKK', date '2026-03-10', 7.0), (@t, 'SPOT', 'USD', 'EUR', date '2026-03-10', 0.9), (@t, 'SPOT', 'USD', 'DKK', date '2026-04-01', 7.5), (@t, 'SPOT', 'USD', 'EUR', date '2026-04-01', 0.9)");
        var receipt = await new StockCommands(t.App).PostAsync(t.TenantId, Ctx(s, "fx1", "stock.post"), new PostStockDocumentRequest(t.CompanyId, "RECEIPT", new DateOnly(2026, 3, 10), new DateOnly(2026, 3, 10),
            [new StockLineInput("D1", s.Item, s.Warehouse, 10, "C62", UnitPrice: 10m, Currency: "USD")]));
        Assert.True(receipt.Status == CommandStatus.Ok, Describe(receipt));

        // 100 USD (700 DKK at the book value) are written off on 1 April at 7.5: the document is in USD, the lines carry the local value of the items, so no exchange difference arises
        var written = await new PurchaseInvoiceCommands(t.App).WriteOffAsync(t.TenantId, Ctx(s, "w1", "purchase.invoice"),
            new(t.CompanyId, new DateOnly(2026, 4, 1), "NO_INVOICE", "never invoiced", [new GrIrWriteOffItem(-700m, ReceiptRef: new GrIrDirectReceiptRef(receipt.Value!.StockDocumentId, 1))]));
        Assert.True(written.Status == CommandStatus.Ok, Describe(written));
        Assert.Equal(("USD", 0m, -700m, 0m), (
            await t.ScalarAsync<string>($"select transaction_currency from core.journal_document where tenant_id = @t and document_id = '{written.Value!.JournalDocumentId}'"),
            await BalanceAsync(s, s.GrIr), await BalanceAsync(s, wo),
            await t.ScalarAsync<decimal>("select coalesce(sum(amount_lc), 0) from core.journal_line where tenant_id = @t and line_type = 'FX_REALISED'")));
        var undone = await new PurchaseInvoiceCommands(t.App).ReverseWriteOffAsync(t.TenantId, Ctx(s, "w2", "purchase.invoice"), new(t.CompanyId, written.Value.JournalDocumentId, "CORRECTION"));
        Assert.True(undone.Status == CommandStatus.Ok, Describe(undone));
        Assert.Equal((-700m, 0m), (await BalanceAsync(s, s.GrIr), await BalanceAsync(s, wo)));
        foreach (string chain in new[] { "LEDGER", "STOCK", "CLEARING" })
        {
            var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify));
        }
    }

    [Fact]
    public async Task ALandedCostChargeInAForeignCurrencyIsAllocatedInLocalCurrencyToAReceiptInThatCurrency()
    {
        var s = await SetupAsync();
        var t = s.T;
        var pur = await PurchaseSetupAsync(s);
        Guid lcc = await AccountAsync(t, "PUR-LCC", "EXPENSE", "NONE");
        await t.ExecuteAsync($"update core.gl_account set tax_code_rule = 'OPTIONAL' where tenant_id = @t and account_id = '{lcc}'");
        Assert.Equal(CommandStatus.Ok, (await new AccountDeterminationCommands(t.App).CreateAsync(t.TenantId, t.Context("det-lcc", "write.config"),
            new(t.CompanyId, D(("role_code", "LANDED_COST_CLEARING"), ("valid_from", "2026-01-01"), ("priority", 1), ("account_id", lcc))))).Status);
        await t.ExecuteAsync("insert into core.number_series_assignment (tenant_id, company_id, document_type, series_id, effective_from, created_by) select @t, @c, 'STOCK_COST_ADJUSTMENT', series_id, date '2026-01-01', 'test' from core.number_series where tenant_id = @t and series_code = 'STJ' and not exists (select 1 from core.number_series_assignment a where a.tenant_id = @t and a.company_id = @c and a.document_type = 'STOCK_COST_ADJUSTMENT')");
        await t.ExecuteAsync("insert into core.exchange_rate (tenant_id, rate_type, from_currency, to_currency, valid_from, rate) values (@t, 'SPOT', 'USD', 'DKK', date '2026-03-10', 7.0), (@t, 'SPOT', 'USD', 'EUR', date '2026-03-10', 0.9), (@t, 'SPOT', 'USD', 'DKK', date '2026-03-20', 7.2), (@t, 'SPOT', 'USD', 'EUR', date '2026-03-20', 0.9)");
        var stock = new StockCommands(t.App);
        var receipt = await stock.PostAsync(t.TenantId, Ctx(s, "fx1", "stock.post"), new PostStockDocumentRequest(t.CompanyId, "RECEIPT", new DateOnly(2026, 3, 10), new DateOnly(2026, 3, 10),
            [new StockLineInput("D1", s.Item, s.Warehouse, 10, "C62", UnitPrice: 10m, Currency: "USD")]));
        Assert.True(receipt.Status == CommandStatus.Ok, Describe(receipt));

        // 100 USD of freight at 7.2 is 720 DKK on the clearing account, the tax 25 USD
        var charge = await new PurchaseInvoiceCommands(t.App).PostAsync(t.TenantId, Ctx(s, "i1", "purchase.invoice"),
            new PostPurchaseInvoiceRequest(t.CompanyId, s.Supplier, "SI-1", new DateOnly(2026, 3, 20), "USD", 125, [], Charges: [new PurchaseChargeInput("F1", "Freight", 100, pur.Code, 25, "LANDED_COST")]));
        Assert.True(charge.Status == CommandStatus.Ok, Describe(charge));
        Assert.Equal((100m, 720m), (await SumTcAsync(s, charge.Value!.JournalDocumentId, lcc), await SumOfAsync(s, charge.Value.JournalDocumentId, lcc)));

        // the allocation works in local currency: the stock goes up by 720 and the clearing account is empty
        int chargeLine = (int)await t.ScalarAsync<long>($"select line_no from core.journal_line where tenant_id = @t and document_id = '{charge.Value.JournalDocumentId}' and account_id = '{lcc}'");
        var allocated = await stock.AllocateLandedCostAsync(t.TenantId, Ctx(s, "lc1", "landed_cost.allocate"), new(t.CompanyId, new(charge.Value.JournalDocumentId, chargeLine), "QUANTITY", [new(receipt.Value!.StockDocumentId, 1)], new DateOnly(2026, 3, 21)));
        Assert.True(allocated.Status == CommandStatus.Ok, Describe(allocated));
        Assert.Equal((720m, 720m, 1420m, 0m), (allocated.Value!.TotalCostLc, allocated.Value.Lines[0].OnHandPartLc, await BalanceAsync(s, s.Inventory), await BalanceAsync(s, lcc)));
        var undone = await stock.ReverseLandedCostAsync(t.TenantId, Ctx(s, "lc2", "landed_cost.allocate"), new(t.CompanyId, allocated.Value.AllocationId, "CORRECTION", new DateOnly(2026, 3, 22)));
        Assert.True(undone.Status == CommandStatus.Ok, Describe(undone));
        Assert.Equal((700m, 720m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, lcc)));
        foreach (string chain in new[] { "LEDGER", "STOCK", "CLEARING" })
        {
            var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify));
        }
    }
    [Fact]
    public async Task AChargeOfTheInvoiceIsBookedToExpenseOrToLandedCostClearingAndIsReversedWithTheInvoice()
    {
        var s = await SetupAsync();
        var t = s.T;
        var pur = await PurchaseSetupAsync(s);
        Guid lcc = await AccountAsync(t, "PUR-LCC", "EXPENSE", "NONE");
        await t.ExecuteAsync($"update core.gl_account set tax_code_rule = 'OPTIONAL' where tenant_id = @t and account_id = '{lcc}'");
        Assert.Equal(CommandStatus.Ok, (await new AccountDeterminationCommands(t.App).CreateAsync(t.TenantId, t.Context("det-lcc", "write.config"),
            new(t.CompanyId, D(("role_code", "LANDED_COST_CLEARING"), ("valid_from", "2026-01-01"), ("priority", 1), ("account_id", lcc))))).Status);
        var po = await DomesticPurchaseOrderAsync(s, "po", 100, 10);
        await ReceiveAsync(s, "r1", po, 100);
        var commands = new PurchaseInvoiceCommands(t.App);
        Task<CommandResult<PurchaseInvoiceResult>> Post(string key, string number, decimal gross, PurchaseInvoiceLineInput[] lines, params PurchaseChargeInput[] charges) =>
            commands.PostAsync(t.TenantId, Ctx(s, key, "purchase.invoice"), new PostPurchaseInvoiceRequest(t.CompanyId, s.Supplier, number, new DateOnly(2026, 3, 20), "DKK", gross, lines, Charges: charges));

        // an order line and a freight charge on one invoice: 600 and 100 net, tax 150 and 25
        var r = await Post("i1", "SI-1", 875, [new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 60, 10, 600, pur.Code, 150)], new PurchaseChargeInput("F1", "Freight", 100, pur.Code, 25, "EXPENSE"));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        var m = r.Value!;
        Assert.Equal((700m, 175m, 875m, 2), (m.NetAmount, m.TaxAmount, m.GrossAmount, m.Lines.Count));
        Assert.Equal((600m, 100m, 175m, -875m), (await SumOfAsync(s, m.JournalDocumentId, s.GrIr), await SumOfAsync(s, m.JournalDocumentId, pur.Expense), await SumOfAsync(s, m.JournalDocumentId, pur.InputVat), await SumOfAsync(s, m.JournalDocumentId, pur.Payable)));
        Assert.Equal(("CHARGE", "EXPENSE", "Freight", 2), (
            await t.ScalarAsync<string>($"select line_kind from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{m.PurchaseInvoiceId}' and line_no = 2"),
            await t.ScalarAsync<string>($"select charge_treatment from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{m.PurchaseInvoiceId}' and line_no = 2"),
            await t.ScalarAsync<string>($"select description from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{m.PurchaseInvoiceId}' and line_no = 2"),
            (int)await t.ScalarAsync<long>($"select journal_line_no from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{m.PurchaseInvoiceId}' and line_no = 2")));
        Assert.Equal(-400m, await BalanceAsync(s, s.GrIr));   // the charge does not change what is matched

        // a charge on its own for landed cost: debit on the clearing account, to be allocated later
        var lc = await Post("i2", "SI-2", 250, [], new PurchaseChargeInput("F1", "Duty", 200, pur.Code, 50, "LANDED_COST"));
        Assert.True(lc.Status == CommandStatus.Ok, Describe(lc));
        Assert.Equal((200m, -250m), (await SumOfAsync(s, lc.Value!.JournalDocumentId, lcc), await SumOfAsync(s, lc.Value.JournalDocumentId, pur.Payable)));

        // the landed cost is allocated to the receipt, and the invoice cannot be reversed while the allocation stands (10, 6.8, INVENTORY.ALLOCATION_EXISTS)
        await t.ExecuteAsync("insert into core.number_series_assignment (tenant_id, company_id, document_type, series_id, effective_from, created_by) select @t, @c, 'STOCK_COST_ADJUSTMENT', series_id, date '2026-01-01', 'test' from core.number_series where tenant_id = @t and series_code = 'STJ' and not exists (select 1 from core.number_series_assignment a where a.tenant_id = @t and a.company_id = @c and a.document_type = 'STOCK_COST_ADJUSTMENT')");
        Guid receiptStock = await t.ScalarAsync<Guid>($"select stock_document_id from core.purchase_receipt where tenant_id = @t and company_id = '{t.CompanyId}' limit 1");
        int chargeLine = (int)await t.ScalarAsync<long>($"select line_no from core.journal_line where tenant_id = @t and document_id = '{lc.Value.JournalDocumentId}' and account_id = '{lcc}'");
        var stockCommands = new StockCommands(t.App);
        var allocated = await stockCommands.AllocateLandedCostAsync(t.TenantId, Ctx(s, "lc1", "landed_cost.allocate"), new(t.CompanyId, new(lc.Value.JournalDocumentId, chargeLine), "QUANTITY", [new(receiptStock, 1)], new DateOnly(2026, 3, 21)));
        Assert.True(allocated.Status == CommandStatus.Ok, Describe(allocated));
        Assert.Equal((200m, 200m, 0m), (allocated.Value!.TotalCostLc, allocated.Value.Lines[0].OnHandPartLc, allocated.Value.Lines[0].ConsumedPartLc));
        Assert.Equal(["INVENTORY.ALLOCATION_EXISTS"], Codes(await ReversePurchaseInvoice(s, "revlc0", lc.Value.PurchaseInvoiceId)));
        var undone = await stockCommands.ReverseLandedCostAsync(t.TenantId, Ctx(s, "lc2", "landed_cost.allocate"), new(t.CompanyId, allocated.Value.AllocationId, "CORRECTION", new DateOnly(2026, 3, 22)));
        Assert.True(undone.Status == CommandStatus.Ok, Describe(undone));

        // the shape of a charge, the control total with charges and the duplicate number
        Assert.Equal(["SCHEMA.INVALID_VALUE"], Codes(await Post("i3", "SI-3", 125, [], new PurchaseChargeInput("F1", "", 100, pur.Code, 25, "EXPENSE"))));
        Assert.Equal(["SCHEMA.INVALID_VALUE"], Codes(await Post("i4", "SI-4", 125, [], new PurchaseChargeInput("F1", "Freight", 100, pur.Code, 25, "OTHER"))));
        Assert.Equal(["MATCH.GROSS_MISMATCH"], Codes(await Post("i5", "SI-5", 124, [], new PurchaseChargeInput("F1", "Freight", 100, pur.Code, 25, "EXPENSE"))));
        Assert.Equal(["SCHEMA.REQUIRED_FIELD_MISSING"], Codes(await Post("i6", "SI-6", 0, [])));
        Assert.Equal(["ORDER.DUPLICATE_SUPPLIER_INVOICE"], Codes(await Post("i7", "SI-2", 125, [], new PurchaseChargeInput("F1", "Freight", 100, pur.Code, 25, "EXPENSE"))));

        // the reversal mirrors the charge row with the opposite sign
        var rev = await ReversePurchaseInvoice(s, "rev1", m.PurchaseInvoiceId);
        Assert.True(rev.Status == CommandStatus.Ok, Describe(rev));
        Assert.Equal((0m, -1000m, -100m + 100m, "CHARGE", -100m), (await BalanceAsync(s, pur.Expense), await BalanceAsync(s, s.GrIr), await BalanceAsync(s, pur.Payable) + 250m,
            await t.ScalarAsync<string>($"select line_kind from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{rev.Value!.ReversalInvoiceId}' and line_no = 2"),
            await t.ScalarAsync<decimal>($"select net_amount from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{rev.Value.ReversalInvoiceId}' and line_no = 2")));
        foreach (string chain in new[] { "LEDGER", "CLEARING", "STOCK" })
        {
            var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify));
        }
    }

    [Fact]
    public async Task AReturnCreditClearsTheGrIrDebitOfTheReturnAndGivesBackTheEarlierPriceDifferenceOfTheGoods()
    {
        var s = await SetupAsync();
        var t = s.T;
        var pur = await PurchaseSetupAsync(s);
        var po = await DomesticPurchaseOrderAsync(s, "po", 100, 10);
        var receipt = await ReceiveAsync(s, "r1", po, 100);
        var inv = (await PostPurchaseInvoice(s, "i1", "SI-1", 825, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 60, 11, 660, pur.Code, 165))).Value!;
        var returns = new ReturnCommands(t.App);
        var ret = await returns.PostPurchaseReturnAsync(t.TenantId, Ctx(s, "pr1", "purchase.return"), new(t.CompanyId, new DateOnly(2026, 3, 14), [new("R1", receipt.DocumentId, 1, 10, "C62", "WRONG_ITEM")]));
        Assert.True(ret.Status == CommandStatus.Ok, Describe(ret));
        // 10 of the 100 go back at their share of the receipt value, 100: a debit on GR/IR is left open
        Assert.Equal((960m, -300m, "OPEN"), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr), await ItemStatusAsync(s, ret.Value!.JournalDocumentId!.Value)));

        // the supplier credits the 10 at 11, 110 and tax 27.5: the 100 of the return is cleared, the 10 more is the earlier price difference of those goods given back, all of it on hand
        Task<CommandResult<PurchaseCreditNoteResult>> Credit(string key, string number, decimal gross, PurchaseCreditLineInput line) =>
            new PurchaseInvoiceCommands(t.App).PostCreditNoteAsync(t.TenantId, Ctx(s, key, "purchase.invoice"), new(t.CompanyId, inv.PurchaseInvoiceId, "RETURN", number, new DateOnly(2026, 3, 25), gross, "RETURNED", [line]));
        var r = await Credit("c1", "CN-1", 137.5m, new PurchaseCreditLineInput("C1", 1, 110, 27.5m, null, ret.Value.DocumentId, 1, 10));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        var m = r.Value!;
        Assert.Equal((-100m, -10m, 0m, -27.5m, 137.5m), (await SumOfAsync(s, m.JournalDocumentId, s.GrIr), await SumOfAsync(s, m.JournalDocumentId, s.Inventory), await SumOfAsync(s, m.JournalDocumentId, s.Cogs),
            await SumOfAsync(s, m.JournalDocumentId, pur.InputVat), await SumOfAsync(s, m.JournalDocumentId, pur.Payable)));
        Assert.Equal((950m, -400m, "CLEARED", -10m), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr), await ItemStatusAsync(s, ret.Value.JournalDocumentId!.Value),
            await t.ScalarAsync<decimal>($"select base_quantity from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{m.CreditNoteId}'")));
        Assert.Equal((ret.Value.DocumentId, 1L), (
            await t.ScalarAsync<Guid>($"select return_id from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{m.CreditNoteId}'"),
            await t.ScalarAsync<long>($"select return_line_no from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{m.CreditNoteId}'")));

        // the caps: the returned quantity of the return line, and what is credited is not returned again; the shape of a return credit
        Assert.Equal(["ORDER.CREDIT_EXCEEDS_INVOICED"], Codes(await Credit("c2", "CN-2", 13.75m, new PurchaseCreditLineInput("C1", 1, 11, 2.75m, null, ret.Value.DocumentId, 1, 1))));
        Assert.Equal(["SCHEMA.INVALID_VALUE"], Codes(await Credit("c3", "CN-3", 13.75m, new PurchaseCreditLineInput("C1", 1, 11, 2.75m))));
        Assert.Equal(["CONFIG.INVALID_REFERENCE"], Codes(await Credit("c4", "CN-4", 13.75m, new PurchaseCreditLineInput("C1", 1, 11, 2.75m, null, Guid.NewGuid(), 1, 1))));

        // the return is not reversed while the credit note stands; the credit note is reversed first, and then the credit can be given again
        Assert.Equal(["ORDER.RETURN_CREDITED"], Codes(await returns.ReversePurchaseReturnAsync(t.TenantId, Ctx(s, "rr0", "purchase.return"), new(t.CompanyId, ret.Value.DocumentId, "CORRECTION"))));
        var rv = await ReverseCredit(s, "rev1", m.CreditNoteId);
        Assert.True(rv.Status == CommandStatus.Ok, Describe(rv));
        Assert.Equal((960m, -300m, "OPEN"), (await BalanceAsync(s, s.Inventory), await BalanceAsync(s, s.GrIr), await ItemStatusAsync(s, ret.Value.JournalDocumentId!.Value)));
        var again = await Credit("c5", "CN-5", 137.5m, new PurchaseCreditLineInput("C1", 1, 110, 27.5m, null, ret.Value.DocumentId, 1, 10));
        Assert.True(again.Status == CommandStatus.Ok, Describe(again));
        foreach (string chain in new[] { "LEDGER", "CLEARING", "STOCK" })
        {
            var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify));
        }
    }

    [Fact]
    public async Task TheGrIrQueryListsTheItemsWithSourceAgeAndStateAndReconcilesToTheLedger()
    {
        var s = await SetupAsync();
        var t = s.T;
        var pur = await PurchaseSetupAsync(s);
        await WriteOffSetupAsync(s);
        var po = await DomesticPurchaseOrderAsync(s, "po", 100, 10);
        var receipt = await ReceiveAsync(s, "r1", po, 100);
        var direct = await DirectReceiptAsync(s, "sr1", 10, 5);
        var inv = (await PostPurchaseInvoice(s, "i1", "SI-1", 750, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 60, 10, 600, pur.Code, 150))).Value!;
        var commands = new PurchaseInvoiceCommands(t.App);
        Task<CommandResult<GrIrQueryResult>> Query(GrIrQueryRequest req, string permission = "read.orders") => commands.QueryGrIrAsync(t.TenantId, Ctx(s, "q" + Guid.NewGuid().ToString("N")[..8], permission), req);

        // open: the receipt (400 left of 1000) and the receipt without an order (50), with their sources; the invoice item is cleared and is not listed
        var open = await Query(new(t.CompanyId, AsOf: new DateOnly(2026, 3, 20)));
        Assert.True(open.Status == CommandStatus.Ok, Describe(open));
        var o = open.Value!;
        Assert.Equal((-450m, -450m, true, 2), (o.TotalOpenLc, o.GlBalanceLc, o.Reconciles, o.Items.Count));
        var viaReceipt = o.Items.Single(i => i.SourceKind == "RECEIPT");
        Assert.Equal((receipt.DocumentId, -400m, "OPEN", 10, s.Supplier), (viaReceipt.SourceId, viaReceipt.ResidualLc, viaReceipt.State, viaReceipt.AgeDays, viaReceipt.SupplierPartnerId));
        Assert.Equal([po.OrderId], viaReceipt.OrderIds);
        var viaDirect = o.Items.Single(i => i.SourceKind == "DIRECT_RECEIPT");
        Assert.Equal((direct.StockDocumentId, -50m, null), (viaDirect.SourceId, viaDirect.ResidualLc, viaDirect.SupplierPartnerId));
        Assert.Single((await Query(new(t.CompanyId, PurchaseOrderId: po.OrderId))).Value!.Items);
        Assert.Single((await Query(new(t.CompanyId, SupplierPartnerId: s.Supplier))).Value!.Items);
        var everything = (await Query(new(t.CompanyId, State: "ALL"))).Value!;
        Assert.Contains(everything.Items, i => i.SourceKind == "INVOICE" && i.State == "CLEARED" && i.SourceId == inv.PurchaseInvoiceId);

        // written off: the receipt item leaves the open list, is WRITTEN_OFF, and the total open and the ledger still agree
        var wr = await new PurchaseInvoiceCommands(t.App).WriteOffAsync(t.TenantId, Ctx(s, "w1", "purchase.invoice"),
            new(t.CompanyId, new DateOnly(2026, 4, 1), "NO_INVOICE", "never invoiced", [new GrIrWriteOffItem(-400m, PurchaseOrderId: po.OrderId, PurchaseOrderLineNo: 1)]));
        Assert.True(wr.Status == CommandStatus.Ok, Describe(wr));
        var after = (await Query(new(t.CompanyId))).Value!;
        Assert.Equal((-50m, -50m, true, 1), (after.TotalOpenLc, after.GlBalanceLc, after.Reconciles, after.Items.Count));
        var written = (await Query(new(t.CompanyId, State: "WRITTEN_OFF"))).Value!;
        Assert.Equal((receipt.DocumentId, "WRITTEN_OFF"), (Assert.Single(written.Items).SourceId, written.Items[0].State));
        Assert.Equal(wr.Value!.JournalDocumentId, (await Query(new(t.CompanyId, State: "ALL"))).Value!.Items.Single(i => i.SourceKind == "WRITE_OFF").DocumentId);

        // reversed: the item is open again
        Assert.Equal(CommandStatus.Ok, (await ReverseWriteOff(s, "x1", wr.Value.JournalDocumentId)).Status);
        var back = (await Query(new(t.CompanyId))).Value!;
        Assert.Equal((-450m, -450m, true, 2), (back.TotalOpenLc, back.GlBalanceLc, back.Reconciles, back.Items.Count));

        // the filters of the read
        Assert.Equal(["READ.INVALID_FILTER"], Codes(await Query(new(t.CompanyId, State: "SOMETHING"))));
        Assert.Equal(["READ.INVALID_FILTER"], Codes(await Query(new(t.CompanyId, Limit: 0))));
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await Query(new(t.CompanyId), "purchase.invoice")));
        Assert.Equal(["READ.NOT_FOUND"], Codes(await Query(new(Guid.NewGuid()))));
        var gp1 = (await Query(new(t.CompanyId, Limit: 1))).Value!;
        Assert.NotNull(gp1.Page.NextCursor);
        var gp2 = (await Query(new(t.CompanyId, Limit: 1, Cursor: gp1.Page.NextCursor))).Value!;
        Assert.Single(gp2.Items);
        Assert.NotEqual((gp1.Items[0].DocumentId, gp1.Items[0].LineNo), (gp2.Items[0].DocumentId, gp2.Items[0].LineNo));
        Assert.Equal((back.TotalOpenLc, back.GlBalanceLc), (gp2.TotalOpenLc, gp2.GlBalanceLc));
        // a cursor belongs to its query: another state is refused
        Assert.Equal(["READ.CURSOR_INVALID"], Codes(await Query(new(t.CompanyId, State: "ALL", Limit: 1, Cursor: gp1.Page.NextCursor))));
    }

    [Fact]
    public async Task TheOpenLinesAndTheUninvoicedLinesOfSalesAndPurchaseOrdersAreRead()
    {
        var s = await SetupAsync();
        var t = s.T;
        var pur = await PurchaseSetupAsync(s);
        var po = await DomesticPurchaseOrderAsync(s, "po", 100, 10);
        await ReceiveAsync(s, "r1", po, 40);
        var so = await SalesOrderAsync(s, "so", GoodsLine(s, 30, 25));
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d1", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("D1", so.OrderId, 1, 10, "C62")]))).Status);
        var queries = new OrderQueries(t.App);
        Task<CommandResult<OpenOrdersQueryResult>> Open(OpenOrdersQueryRequest req, string permission = "read.orders") => queries.OpenOrdersAsync(t.TenantId, Ctx(s, "o" + Guid.NewGuid().ToString("N")[..8], permission), req);
        Task<CommandResult<UninvoicedQueryResult>> Uninvoiced(UninvoicedQueryRequest req, string permission = "read.orders") => queries.UninvoicedAsync(t.TenantId, Ctx(s, "u" + Guid.NewGuid().ToString("N")[..8], permission), req);

        // open: 60 of the purchase line and 20 of the sales line are left, with the quantities that make them
        var p = Assert.Single((await Open(new(t.CompanyId, "PURCHASE"))).Value!.Items);
        Assert.Equal((po.OrderId, 1, s.Supplier, s.Item, s.Warehouse, 100m, 40m, 60m), (p.OrderId, p.LineNo, p.PartnerId, p.ItemId, p.WarehouseId, p.OrderedBaseQuantity, p.FulfilledBaseQuantity, p.OpenBaseQuantity));
        var d = Assert.Single((await Open(new(t.CompanyId, "SALES"))).Value!.Items);
        Assert.Equal((so.OrderId, s.Customer, 30m, 10m, 20m), (d.OrderId, d.PartnerId, d.OrderedBaseQuantity, d.FulfilledBaseQuantity, d.OpenBaseQuantity));
        Assert.Empty((await Open(new(t.CompanyId, "PURCHASE", PartnerId: Guid.NewGuid()))).Value!.Items);
        Assert.Empty((await Open(new(t.CompanyId, "PURCHASE", ItemId: s.Service))).Value!.Items);
        Assert.Single((await Open(new(t.CompanyId, "PURCHASE", WarehouseId: s.Warehouse))).Value!.Items);

        // uninvoiced: 40 received at 10 are 400, and 30 invoiced of them leave 10 and 100; 10 delivered at 25 are 250
        var u = Assert.Single((await Uninvoiced(new(t.CompanyId, "PURCHASE"))).Value!.Items);
        Assert.Equal((40m, 0m, 40m, 10m, 400m, "DKK"), (u.FulfilledBaseQuantity, u.InvoicedBaseQuantity, u.UninvoicedBaseQuantity, u.UnitPrice, u.Value, u.Currency));
        Assert.Equal(CommandStatus.Ok, (await PostPurchaseInvoice(s, "i1", "SI-1", 375, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 30, 10, 300, pur.Code, 75))).Status);
        var u2 = Assert.Single((await Uninvoiced(new(t.CompanyId, "PURCHASE"))).Value!.Items);
        Assert.Equal((30m, 10m, 100m), (u2.InvoicedBaseQuantity, u2.UninvoicedBaseQuantity, u2.Value));
        var us = Assert.Single((await Uninvoiced(new(t.CompanyId, "SALES"))).Value!.Items);
        Assert.Equal((10m, 25m, 250m), (us.UninvoicedBaseQuantity, us.UnitPrice, us.Value));

        // a cursor: the second sales order gives a second open line, the page of one line points to the next, and a cursor of another query or a made-up one is refused
        await SalesOrderAsync(s, "so2", GoodsLine(s, 5, 25));
        var page1 = (await Open(new(t.CompanyId, "SALES", Limit: 1))).Value!;
        Assert.Single(page1.Items);
        Assert.NotNull(page1.Page.NextCursor);
        var page2 = (await Open(new(t.CompanyId, "SALES", Limit: 1, Cursor: page1.Page.NextCursor))).Value!;
        Assert.Single(page2.Items);
        Assert.Null(page2.Page.NextCursor);
        Assert.NotEqual(page1.Items[0].OrderId, page2.Items[0].OrderId);
        Assert.Equal(["READ.CURSOR_INVALID"], Codes(await Open(new(t.CompanyId, "PURCHASE", Limit: 1, Cursor: page1.Page.NextCursor))));
        Assert.Equal(["READ.CURSOR_INVALID"], Codes(await Open(new(t.CompanyId, "SALES", Cursor: "bm90IGEgY3Vyc29y"))));
        Assert.Equal(["READ.CURSOR_INVALID"], Codes(await Uninvoiced(new(t.CompanyId, "SALES", Cursor: page1.Page.NextCursor))));
        var uPage1 = (await Uninvoiced(new(t.CompanyId, "SALES", Limit: 1))).Value!;
        Assert.Null(uPage1.Page.NextCursor);

        // the filters of the reads
        Assert.Equal(["READ.INVALID_FILTER"], Codes(await Open(new(t.CompanyId, "OTHER"))));
        Assert.Equal(["READ.INVALID_FILTER"], Codes(await Uninvoiced(new(t.CompanyId, "SALES", Limit: 5000))));
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await Open(new(t.CompanyId, "SALES"), "purchase.invoice")));
        Assert.Equal(["READ.NOT_FOUND"], Codes(await Uninvoiced(new(Guid.NewGuid(), "SALES"))));
    }

    [Fact]
    public async Task TheDocumentsOfOrdersAreReadByGetAndList()
    {
        var s = await SetupAsync();
        var t = s.T;
        var pur = await PurchaseSetupAsync(s);
        var po = await DomesticPurchaseOrderAsync(s, "po", 100, 10);
        await ReceiveAsync(s, "r1", po, 40);
        var so = await SalesOrderAsync(s, "so", GoodsLine(s, 30, 25));
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d1", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("D1", so.OrderId, 1, 10, "C62")]))).Status);
        Assert.Equal(CommandStatus.Ok, (await PostPurchaseInvoice(s, "i1", "SI-1", 375, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 30, 10, 300, pur.Code, 75))).Status);
        var reads = new DocumentReads(t.App);
        DocumentKind K(string resource) => DocumentKind.All.Single(k => k.Resource == resource);
        Task<CommandResult<DocumentList>> List(string resource, ListDocumentsRequest req, string permission = "read.orders") => reads.ListAsync(K(resource), t.TenantId, Ctx(s, "l" + Guid.NewGuid().ToString("N")[..8], permission), req);
        Task<CommandResult<DocumentDetail>> Get(string resource, Guid id, string[]? include = null, string permission = "read.orders") => reads.GetAsync(K(resource), t.TenantId, Ctx(s, "g" + Guid.NewGuid().ToString("N")[..8], permission), new(id, include));

        // a list gives the header; a get gives the lines, and for an invoice the journal document and the issue records
        var receipt = Assert.Single((await List("purchase-receipts", new(t.CompanyId))).Value!.Items);
        Guid receiptId = receipt.GetProperty("receipt_id").GetGuid();
        Assert.Equal("posted", receipt.GetProperty("status").GetString());
        Assert.False(receipt.TryGetProperty("tenant_id", out _));
        Assert.Equal(64, receipt.GetProperty("row_hash").GetString()!.Length);
        var got = (await Get("purchase-receipts", receiptId, ["lines"])).Value!;
        Assert.Equal(1, got.Lines!.Value.GetArrayLength());
        Assert.Null(got.JournalDocument);
        var delivery = Assert.Single((await List("sales-deliveries", new(t.CompanyId, PartnerId: s.Customer, Status: "posted"))).Value!.Items);
        Assert.Equal(1, (await Get("sales-deliveries", delivery.GetProperty("delivery_id").GetGuid(), ["lines"])).Value!.Lines!.Value.GetArrayLength());
        var invoice = Assert.Single((await List("purchase-invoices", new(t.CompanyId, Status: "INVOICE"))).Value!.Items);
        Guid invoiceId = invoice.GetProperty("purchase_invoice_id").GetGuid();
        var inv = (await Get("purchase-invoices", invoiceId, ["lines", "journal_document", "issue_records"])).Value!;
        Assert.Equal(1, inv.Lines!.Value.GetArrayLength());
        Assert.Equal("AP_INVOICE", inv.JournalDocument!.Value.GetProperty("document_type").GetString());
        Assert.Equal(0, inv.IssueRecords!.Value.GetArrayLength());
        Assert.Empty((await List("sales-invoices", new(t.CompanyId))).Value!.Items);

        // the filters of the list
        Assert.Empty((await List("purchase-receipts", new(t.CompanyId, PartnerId: Guid.NewGuid()))).Value!.Items);
        Assert.Empty((await List("purchase-receipts", new(t.CompanyId, DateFrom: new DateOnly(2030, 1, 1)))).Value!.Items);
        Assert.Empty((await List("purchase-receipts", new(t.CompanyId, Status: "reversed"))).Value!.Items);

        // a cursor over a list: two receipts, one per page, in the order of the list, and a cursor of another filter is refused
        await ReceiveAsync(s, "r2", po, 5, "2026-03-11");
        var rp1 = (await List("purchase-receipts", new(t.CompanyId, Limit: 1))).Value!;
        Assert.Single(rp1.Items);
        Assert.NotNull(rp1.Page.NextCursor);
        var rp2 = (await List("purchase-receipts", new(t.CompanyId, Limit: 1, Cursor: rp1.Page.NextCursor))).Value!;
        Assert.Single(rp2.Items);
        Assert.Null(rp2.Page.NextCursor);
        Assert.NotEqual(rp1.Items[0].GetProperty("receipt_id").GetGuid(), rp2.Items[0].GetProperty("receipt_id").GetGuid());
        Assert.Equal(["READ.CURSOR_INVALID"], Codes(await List("purchase-receipts", new(t.CompanyId, Status: "posted", Limit: 1, Cursor: rp1.Page.NextCursor))));
        Assert.Equal(["READ.CURSOR_INVALID"], Codes(await List("sales-deliveries", new(t.CompanyId, Limit: 1, Cursor: rp1.Page.NextCursor))));

        // the issue state (22): not issued until a record exists, and the include gives the records of the page
        Assert.Single((await List("purchase-invoices", new(t.CompanyId, IssueState: "NOT_ISSUED"))).Value!.Items);
        Assert.Empty((await List("purchase-invoices", new(t.CompanyId, IssueState: "ISSUED"))).Value!.Items);
        var issued = await new InvoiceIssueCommands(t.App).RecordAsync(t.TenantId, Ctx(s, "iss1", InvoiceIssueRules.Permission),
            new(t.CompanyId, "XML", "archive://2026/si-1.xml", "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08", "PEPPOL", "PURCHASE", invoiceId, null, new DateTimeOffset(2026, 3, 16, 9, 0, 0, TimeSpan.Zero)));
        Assert.True(issued.Status == CommandStatus.Ok, Describe(issued));
        Assert.Empty((await List("purchase-invoices", new(t.CompanyId, IssueState: "NOT_ISSUED"))).Value!.Items);
        var withRecords = Assert.Single((await List("purchase-invoices", new(t.CompanyId, IssueState: "ISSUED", Include: ["issue_records"]))).Value!.Items);
        Assert.Equal(1, withRecords.GetProperty("issue_records").GetArrayLength());
        Assert.False(Assert.Single((await List("purchase-invoices", new(t.CompanyId))).Value!.Items).TryGetProperty("issue_records", out _));

        // the errors
        Assert.Equal(["READ.INVALID_FILTER"], Codes(await List("purchase-receipts", new(t.CompanyId, IssueState: "ISSUED"))));
        Assert.Equal(["READ.INVALID_FILTER"], Codes(await List("purchase-invoices", new(t.CompanyId, IssueState: "SENT"))));
        Assert.Equal(["READ.INVALID_FILTER"], Codes(await List("purchase-invoices", new(t.CompanyId, Include: ["lines"]))));
        Assert.Equal(["READ.INVALID_FILTER"], Codes(await List("purchase-receipts", new(t.CompanyId, Status: "INVOICE"))));
        Assert.Equal(["READ.INVALID_FILTER"], Codes(await List("purchase-invoices", new(t.CompanyId, Limit: 0))));
        Assert.Equal(["READ.INVALID_FILTER"], Codes(await List("purchase-invoices", new(t.CompanyId, DateFrom: new DateOnly(2027, 1, 1), DateTo: new DateOnly(2026, 1, 1)))));
        Assert.Equal(["READ.INVALID_FILTER"], Codes(await Get("purchase-receipts", receiptId, ["journal_document"])));
        Assert.Equal(["READ.INVALID_FILTER"], Codes(await Get("purchase-invoices", invoiceId, ["stock"])));
        Assert.Equal(["READ.NOT_FOUND"], Codes(await Get("purchase-invoices", Guid.NewGuid())));
        Assert.Equal(["READ.NOT_FOUND"], Codes(await List("purchase-invoices", new(Guid.NewGuid()))));
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await List("purchase-invoices", new(t.CompanyId), "purchase.invoice")));
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(await Get("purchase-invoices", invoiceId, null, "purchase.invoice")));
    }

    private static async Task DropshipFxSetupAsync(S s)
    {
        var t = s.T;
        await t.ExecuteAsync("""
            insert into core.number_series_assignment (tenant_id, company_id, document_type, series_id, effective_from, created_by)
              select @t, @c, m.ty, (select series_id from core.number_series where tenant_id = @t and series_code = m.sc), date '2026-01-01', 'test'
                from (values ('DROPSHIP_CONFIRMATION', 'FUL'), ('DROPSHIP_COST', 'STJ')) m(ty, sc)
            """);
        await t.ExecuteAsync(
            "insert into core.number_series (tenant_id, company_id, series_id, series_code, prefix, include_fiscal_year, separator, number_length, is_legal) values (@t, @c, @s, 'GL-CLR', 'CL', true, '-', 6, true); " +
            "insert into core.number_series_assignment (tenant_id, company_id, document_type, series_id, effective_from, created_by) values (@t, @c, 'CLEARING', @s, date '2026-01-01', 'test'); " +
            "insert into core.number_range_counter (tenant_id, company_id, series_id, fiscal_year, last_number) values (@t, @c, @s, 2026, 0); " +
            "insert into core.number_series (tenant_id, company_id, series_id, series_code, prefix, include_fiscal_year, separator, number_length, is_legal) values (@t, @c, @s2, 'GL-CLRR', 'CR', true, '-', 6, true); " +
            "insert into core.number_series_assignment (tenant_id, company_id, document_type, series_id, effective_from, created_by) values (@t, @c, 'CLEARING_RESET', @s2, date '2026-01-01', 'test'); " +
            "insert into core.number_range_counter (tenant_id, company_id, series_id, fiscal_year, last_number) values (@t, @c, @s2, 2026, 0)", ("s", Guid.NewGuid()), ("s2", Guid.NewGuid()));
        // USD to EUR is USD to DKK times 0.134, so that the amounts of a clearing agree in every currency
        foreach (var (date, dkk) in new[] { ("2026-03-12", 7.0m), ("2026-03-20", 7.2m), ("2026-03-25", 7.3m), ("2026-03-26", 7.5m) })
            await t.ExecuteAsync($"insert into core.exchange_rate (tenant_id, rate_type, from_currency, to_currency, valid_from, rate) values (@t, 'SPOT', 'USD', 'DKK', date '{date}', {dkk.ToString(System.Globalization.CultureInfo.InvariantCulture)}), " +
                $"(@t, 'SPOT', 'USD', 'EUR', date '{date}', {(dkk * 0.134m).ToString(System.Globalization.CultureInfo.InvariantCulture)})");
    }

    private static async Task VerifyChainsAsync(S s, params string[] chains)
    {
        foreach (string chain in chains)
        {
            var verify = await new ChainVerification(s.T.App).VerifyAsync(s.T.TenantId, s.T.Context("v" + chain + Guid.NewGuid().ToString("N")[..4], "chain.verify"), new(s.T.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify) + string.Join(";", verify.Value?.Breaks.Select(b => b.Code + b.Detail) ?? []));
        }
    }

    [Fact]
    public async Task ADropshipConfirmationInAForeignCurrencyIsInvoicedAtTheInvoiceRateAndCreditedAtTheBookRate()
    {
        var s = await SetupAsync();
        var t = s.T;
        await DropshipFxSetupAsync(s);
        var pur = await PurchaseSetupAsync(s);
        var (po, so) = await DropshipOrdersAsync(s, 10, 30, 50, "USD");
        var commands = new DropshipCommands(t.App);

        // 4 of 10 at 30 USD = 120 USD, 840 DKK at 7.0: the journal is in USD, the clearing item in USD
        var c1 = await commands.PostAsync(t.TenantId, Ctx(s, "c1", "dropship.confirm"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("D1", so.OrderId, 1, 4, "C62")]));
        Assert.True(c1.Status == CommandStatus.Ok, Describe(c1));
        var conf = c1.Value!.Confirmations[0];
        Assert.Equal((840m, 840m, -840m), (conf.ValueLc, await BalanceAsync(s, s.Cogs), await BalanceAsync(s, s.GrIr)));
        Assert.Equal(("USD", 120m, -120m), (
            await t.ScalarAsync<string>($"select transaction_currency from core.journal_document where tenant_id = @t and document_id = '{conf.JournalDocumentId}'"),
            await t.ScalarAsync<decimal>($"select amount_tc from core.journal_line where tenant_id = @t and document_id = '{conf.JournalDocumentId}' and account_id = '{s.Cogs}'"),
            await t.ScalarAsync<decimal>($"select amount_tc from core.journal_line where tenant_id = @t and document_id = '{conf.JournalDocumentId}' and account_id = '{s.GrIr}'")));
        Assert.Equal(["RATE.RATE_NOT_FOUND"], Codes(await commands.PostAsync(t.TenantId, Ctx(s, "c0", "dropship.confirm"), new(t.CompanyId, new DateOnly(2026, 2, 1), [new("D1", so.OrderId, 1, 1, "C62")]))));
        await VerifyChainsAsync(s, "LEDGER", "FULFILMENT");

        // the supplier invoice of 4 at 32 USD on 20.3. at 7.2: 128 USD = 921.6 DKK against the confirmation at 840. The 8 USD price difference is cost of goods sold at 7.2 (57.6),
        // the 24 DKK that the 120 USD moved between 7.0 and 7.2 is the realised exchange difference
        var inv = await new PurchaseInvoiceCommands(t.App).PostAsync(t.TenantId, Ctx(s, "i1", "purchase.invoice"),
            new(t.CompanyId, s.Supplier, "SI-1", new DateOnly(2026, 3, 20), "USD", 160, [new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 4, 32, 128, pur.Code, 32)]));
        Assert.True(inv.Status == CommandStatus.Ok, Describe(inv));
        var m = inv.Value!;
        Assert.Equal((0m, 897.6m, 24m), (await BalanceAsync(s, s.GrIr), await BalanceAsync(s, s.Cogs),
            await t.ScalarAsync<decimal>("select coalesce(sum(amount_lc), 0) from core.journal_line where tenant_id = @t and line_type = 'FX_REALISED'")));
        Assert.Equal("CLEARED", await ItemStatusAsync(s, conf.JournalDocumentId));
        Assert.Equal((57.6m, 0m), (
            await t.ScalarAsync<decimal>($"select dropship_part_lc from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{m.PurchaseInvoiceId}'"),
            await t.ScalarAsync<decimal>($"select on_hand_part_lc from core.purchase_invoice_line where tenant_id = @t and purchase_invoice_id = '{m.PurchaseInvoiceId}'")));
        await VerifyChainsAsync(s, "LEDGER", "CLEARING", "FULFILMENT");

        // the invoice is reversed: the clearing and the exchange difference are undone, the confirmation is open again
        var undone = await ReversePurchaseInvoice(s, "rv1", m.PurchaseInvoiceId);
        Assert.True(undone.Status == CommandStatus.Ok, Describe(undone));
        Assert.Equal((-840m, 840m, "OPEN"), (await BalanceAsync(s, s.GrIr), await BalanceAsync(s, s.Cogs), await ItemStatusAsync(s, conf.JournalDocumentId)));
        inv = await new PurchaseInvoiceCommands(t.App).PostAsync(t.TenantId, Ctx(s, "i2", "purchase.invoice"),
            new(t.CompanyId, s.Supplier, "SI-2", new DateOnly(2026, 3, 20), "USD", 160, [new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 4, 32, 128, pur.Code, 32)]));
        Assert.True(inv.Status == CommandStatus.Ok, Describe(inv));

        // a credit of 40 USD net at 7.3: cost of goods sold is taken out at the book rate of the confirmation (7.0 = 280), the rest to 40 x 7.3 = 292 is exchange difference
        var credit = await PostCredit(s, "cr1", "CN-1", inv.Value!.PurchaseInvoiceId, 50, new PurchaseCreditLineInput("C1", 1, 40, 10));
        Assert.True(credit.Status == CommandStatus.Ok, Describe(credit));
        Assert.Equal((0m, 617.6m, -12m), (await BalanceAsync(s, s.GrIr), await BalanceAsync(s, s.Cogs),
            await t.ScalarAsync<decimal>($"select amount_lc from core.journal_line where tenant_id = @t and document_id = '{credit.Value!.JournalDocumentId}' and line_type = 'FX_REALISED'")));
        var back = await ReverseCredit(s, "rcr", credit.Value.CreditNoteId);
        Assert.True(back.Status == CommandStatus.Ok, Describe(back));
        Assert.Equal((0m, 897.6m), (await BalanceAsync(s, s.GrIr), await BalanceAsync(s, s.Cogs)));
        await VerifyChainsAsync(s, "LEDGER", "CLEARING", "FULFILMENT");
    }

    [Fact]
    public async Task ADropshipConfirmationInAForeignCurrencyIsReturnedAtItsBookValueAndTheReturnsAndTheConfirmationAreReversed()
    {
        var s = await SetupAsync();
        var t = s.T;
        await DropshipFxSetupAsync(s);
        var (_, so) = await DropshipOrdersAsync(s, 10, 30, 50, "USD");
        var dropship = new DropshipCommands(t.App);
        var confirmed = (await dropship.PostAsync(t.TenantId, Ctx(s, "c1", "dropship.confirm"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("D1", so.OrderId, 1, 10, "C62")]))).Value!.Confirmations[0];
        Assert.Equal((2100m, -2100m), (await BalanceAsync(s, s.Cogs), await BalanceAsync(s, s.GrIr)));
        var returns = new ReturnCommands(t.App);
        Task<CommandResult<FulfilmentResult>> SalesReturn(string key, decimal qty) => returns.PostSalesReturnAsync(t.TenantId, Ctx(s, key, "sales.return"),
            new(t.CompanyId, new DateOnly(2026, 3, 26), [new("R1", Guid.Empty, 0, qty, "C62", "DAMAGED", DropshipConfirmationId: confirmed.ConfirmationId)]));

        // 4 of 10 returned on 26.3. at 7.5: 120 USD of the 300 USD, at the book value of the confirmation (840 DKK, not 900)
        var r1 = await SalesReturn("sr1", 4);
        Assert.True(r1.Status == CommandStatus.Ok, Describe(r1));
        var journal = r1.Value!.JournalDocumentId!.Value;
        Assert.Equal(("USD", 120m, 840m, 1260m, -1260m), (
            await t.ScalarAsync<string>($"select transaction_currency from core.journal_document where tenant_id = @t and document_id = '{journal}'"),
            await t.ScalarAsync<decimal>($"select amount_tc from core.journal_line where tenant_id = @t and document_id = '{journal}' and account_id = '{s.GrIr}'"),
            await t.ScalarAsync<decimal>($"select amount_lc from core.journal_line where tenant_id = @t and document_id = '{journal}' and account_id = '{s.GrIr}'"),
            await BalanceAsync(s, s.Cogs), await BalanceAsync(s, s.GrIr)));
        Assert.Equal(840m, r1.Value.Lines[0].ValueLc ?? 0m);
        Assert.Equal(0m, await t.ScalarAsync<decimal>("select coalesce(sum(amount_lc), 0) from core.journal_line where tenant_id = @t and line_type = 'FX_REALISED'"));
        // the debit item of the return is cleared against the credit item of the confirmation in every currency (13.2cc): 1260 of the 2100 are left
        Assert.Equal(("PARTIAL", "CLEARED", 1L), (await ItemStatusAsync(s, confirmed.JournalDocumentId), await ItemStatusAsync(s, journal),
            await t.ScalarAsync<long>($"select count(*) from core.clearing where tenant_id = @t and matching_ref = '{journal}' and clearing_type = 'CLEAR' and document_id is null")));

        // the return that completes the confirmation takes the rest in both currencies
        var r2 = await SalesReturn("sr2", 6);
        Assert.True(r2.Status == CommandStatus.Ok, Describe(r2));
        Assert.Equal((1260m, 180m, 0m, -2100m + 2100m), (r2.Value!.Lines[0].ValueLc ?? 0m,
            await t.ScalarAsync<decimal>($"select amount_tc from core.journal_line where tenant_id = @t and document_id = '{r2.Value.JournalDocumentId}' and account_id = '{s.GrIr}'"), await BalanceAsync(s, s.Cogs), 0m));
        Assert.Equal("CLEARED", await ItemStatusAsync(s, confirmed.JournalDocumentId));
        await VerifyChainsAsync(s, "LEDGER", "CLEARING", "FULFILMENT");

        // the returns are reversed at their own values, then the confirmation: the reversal of a return resets its clearing first
        Assert.Equal(CommandStatus.Ok, (await returns.ReverseSalesReturnAsync(t.TenantId, Ctx(s, "rs1", "sales.return"), new(t.CompanyId, r1.Value.DocumentId, "CORRECTION"))).Status);
        Assert.Equal("PARTIAL", await ItemStatusAsync(s, confirmed.JournalDocumentId));
        Assert.Equal(CommandStatus.Ok, (await returns.ReverseSalesReturnAsync(t.TenantId, Ctx(s, "rs2", "sales.return"), new(t.CompanyId, r2.Value.DocumentId, "CORRECTION"))).Status);
        Assert.Equal("OPEN", await ItemStatusAsync(s, confirmed.JournalDocumentId));
        Assert.Equal((2100m, -2100m), (await BalanceAsync(s, s.Cogs), await BalanceAsync(s, s.GrIr)));
        var reversed = await dropship.ReverseAsync(t.TenantId, Ctx(s, "x1", "dropship.confirm"), new(t.CompanyId, confirmed.ConfirmationId, "CORRECTION"));
        Assert.True(reversed.Status == CommandStatus.Ok, Describe(reversed));
        Assert.Equal((0m, 0m), (await BalanceAsync(s, s.Cogs), await BalanceAsync(s, s.GrIr)));
        await VerifyChainsAsync(s, "LEDGER", "CLEARING", "FULFILMENT");
    }

    [Fact]
    public async Task TheDebitItemOfADropshipReturnStaysOpenWhenTheSupplierInvoiceHasClearedTheConfirmation()
    {
        var s = await SetupAsync();
        var t = s.T;
        await DropshipFxSetupAsync(s);
        var pur = await PurchaseSetupAsync(s);
        var (po, so) = await DropshipOrdersAsync(s, 10, 30, 50);
        var dropship = new DropshipCommands(t.App);
        var confirmed = (await dropship.PostAsync(t.TenantId, Ctx(s, "c1", "dropship.confirm"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("D1", so.OrderId, 1, 10, "C62")]))).Value!.Confirmations[0];
        var inv = await PostPurchaseInvoice(s, "i1", "SI-1", 375, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 10, 30, 300, pur.Code, 75));
        Assert.True(inv.Status == CommandStatus.Ok, Describe(inv));
        Assert.Equal("CLEARED", await ItemStatusAsync(s, confirmed.JournalDocumentId));

        // the credit item is cleared by the invoice, so the debit item of the return waits for a credit note
        var returns = new ReturnCommands(t.App);
        var r1 = await returns.PostSalesReturnAsync(t.TenantId, Ctx(s, "sr1", "sales.return"),
            new(t.CompanyId, new DateOnly(2026, 3, 26), [new("R1", Guid.Empty, 0, 4, "C62", "DAMAGED", DropshipConfirmationId: confirmed.ConfirmationId)]));
        Assert.True(r1.Status == CommandStatus.Ok, Describe(r1));
        Assert.Equal(("OPEN", 180m, 120m), (await ItemStatusAsync(s, r1.Value!.JournalDocumentId!.Value), await BalanceAsync(s, s.Cogs), await BalanceAsync(s, s.GrIr)));
        var back = await returns.ReverseSalesReturnAsync(t.TenantId, Ctx(s, "rs1", "sales.return"), new(t.CompanyId, r1.Value.DocumentId, "CORRECTION"));
        Assert.True(back.Status == CommandStatus.Ok, Describe(back));
        Assert.Equal((300m, 0m), (await BalanceAsync(s, s.Cogs), await BalanceAsync(s, s.GrIr)));
        await VerifyChainsAsync(s, "LEDGER", "CLEARING", "FULFILMENT");
    }

    [Fact]
    public async Task ASupplierInvoiceInAForeignCurrencyMatchesWhatIsLeftOfADropshipConfirmationAfterItsReturn()
    {
        var s = await SetupAsync();
        var t = s.T;
        await DropshipFxSetupAsync(s);
        var pur = await PurchaseSetupAsync(s);
        var (po, so) = await DropshipOrdersAsync(s, 10, 30, 50, "USD");
        var dropship = new DropshipCommands(t.App);
        var confirmed = (await dropship.PostAsync(t.TenantId, Ctx(s, "c1", "dropship.confirm"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("D1", so.OrderId, 1, 10, "C62")]))).Value!.Confirmations[0];
        var returns = new ReturnCommands(t.App);
        var sales = await returns.PostSalesReturnAsync(t.TenantId, Ctx(s, "sr1", "sales.return"),
            new(t.CompanyId, new DateOnly(2026, 3, 20), [new("R1", Guid.Empty, 0, 4, "C62", "DAMAGED", DropshipConfirmationId: confirmed.ConfirmationId)]));
        Assert.True(sales.Status == CommandStatus.Ok, Describe(sales));
        var purchase = await returns.PostPurchaseReturnAsync(t.TenantId, Ctx(s, "pr1", "purchase.return"),
            new(t.CompanyId, new DateOnly(2026, 3, 20), [new("R1", Guid.Empty, 0, 4, "C62", "DAMAGED", DropshipConfirmationId: confirmed.ConfirmationId)]));
        Assert.True(purchase.Status == CommandStatus.Ok, Describe(purchase));
        Assert.Equal((1260m, -1260m), (await BalanceAsync(s, s.Cogs), await BalanceAsync(s, s.GrIr)));

        // only the 6 that stay can be invoiced: 6 at 32 USD on 25.3. at 7.3 is 1401.6 DKK against 1260; the 12 USD price difference is cost of goods sold at 7.3 (87.6), the 180 USD that moved from 7.0 to 7.3 are 54 DKK exchange difference
        var purchases = new PurchaseInvoiceCommands(t.App);
        Task<CommandResult<PurchaseInvoiceResult>> Invoice(string key, string number, decimal qty, decimal price, decimal gross) => purchases.PostAsync(t.TenantId, Ctx(s, key, "purchase.invoice"),
            new(t.CompanyId, s.Supplier, number, new DateOnly(2026, 3, 25), "USD", gross, [new PurchaseInvoiceLineInput("L1", po.OrderId, 1, qty, price, qty * price, pur.Code, qty * price / 4)]));
        Assert.Equal(["MATCH.QUANTITY_EXCEEDS_RECEIVED"], Codes(await Invoice("i0", "SI-0", 7, 32, 280)));
        var inv = await Invoice("i1", "SI-1", 6, 32, 240);
        Assert.True(inv.Status == CommandStatus.Ok, Describe(inv));
        Assert.Equal((0m, 1347.6m, 54m), (await BalanceAsync(s, s.GrIr), await BalanceAsync(s, s.Cogs),
            await t.ScalarAsync<decimal>("select coalesce(sum(amount_lc), 0) from core.journal_line where tenant_id = @t and line_type = 'FX_REALISED'")));
        Assert.Equal("CLEARED", await ItemStatusAsync(s, confirmed.JournalDocumentId));
        await VerifyChainsAsync(s, "LEDGER", "CLEARING", "FULFILMENT");

        // the invoice is reversed and the 6 are invoiced in two parts at the confirmed price: the first takes half of what is left of the item (90 USD, 630 DKK), the second the rest
        var undone = await ReversePurchaseInvoice(s, "rv1", inv.Value!.PurchaseInvoiceId);
        Assert.True(undone.Status == CommandStatus.Ok, Describe(undone));
        Assert.Equal((1260m, -1260m), (await BalanceAsync(s, s.Cogs), await BalanceAsync(s, s.GrIr)));
        var a = await Invoice("i2", "SI-2", 3, 30, 112.5m);
        Assert.True(a.Status == CommandStatus.Ok, Describe(a));
        Assert.Equal(("PARTIAL", -630m), (await ItemStatusAsync(s, confirmed.JournalDocumentId), await BalanceAsync(s, s.GrIr)));
        var b = await Invoice("i3", "SI-3", 3, 30, 112.5m);
        Assert.True(b.Status == CommandStatus.Ok, Describe(b));
        Assert.Equal(("CLEARED", 0m), (await ItemStatusAsync(s, confirmed.JournalDocumentId), await BalanceAsync(s, s.GrIr)));
        Assert.Equal(["MATCH.QUANTITY_EXCEEDS_RECEIVED"], Codes(await Invoice("i4", "SI-4", 1, 30, 37.5m)));
        await VerifyChainsAsync(s, "LEDGER", "CLEARING", "FULFILMENT");
    }

    [Fact]
    public async Task ADropshipReturnIsCreditedByTheSupplierAndTheCreditClearsTheDebitItemOfTheSalesReturn()
    {
        var s = await SetupAsync();
        var t = s.T;
        await DropshipFxSetupAsync(s);
        var pur = await PurchaseSetupAsync(s);
        var (po, so) = await DropshipOrdersAsync(s, 10, 30, 50, "USD");
        var dropship = new DropshipCommands(t.App);
        var confirmed = (await dropship.PostAsync(t.TenantId, Ctx(s, "c1", "dropship.confirm"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("D1", so.OrderId, 1, 10, "C62")]))).Value!.Confirmations[0];
        var inv = await new PurchaseInvoiceCommands(t.App).PostAsync(t.TenantId, Ctx(s, "i1", "purchase.invoice"),
            new(t.CompanyId, s.Supplier, "SI-1", new DateOnly(2026, 3, 20), "USD", 400, [new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 10, 32, 320, pur.Code, 80)]));
        Assert.True(inv.Status == CommandStatus.Ok, Describe(inv));
        Assert.Equal((2244m, 0m), (await BalanceAsync(s, s.Cogs), await BalanceAsync(s, s.GrIr)));

        // the customer returns 4: the invoice has cleared the credit item of the confirmation, so the debit item of the return (120 USD, 840 DKK) is open
        var returns = new ReturnCommands(t.App);
        var sales = await returns.PostSalesReturnAsync(t.TenantId, Ctx(s, "sr1", "sales.return"),
            new(t.CompanyId, new DateOnly(2026, 3, 26), [new("R1", Guid.Empty, 0, 4, "C62", "DAMAGED", DropshipConfirmationId: confirmed.ConfirmationId)]));
        Assert.True(sales.Status == CommandStatus.Ok, Describe(sales));
        Assert.Equal(("OPEN", 1404m, 840m), (await ItemStatusAsync(s, sales.Value!.JournalDocumentId!.Value), await BalanceAsync(s, s.Cogs), await BalanceAsync(s, s.GrIr)));

        // the supplier credits the 4 returned units at the invoice price: 128 USD net on 26.3. at 7.5 (960 DKK). The debit item clears with its share, the 8 USD price difference goes back to cost of goods sold at the book rate of the confirmation (56), the rest is exchange difference
        var credit = await new PurchaseInvoiceCommands(t.App).PostCreditNoteAsync(t.TenantId, Ctx(s, "cr1", "purchase.invoice"),
            new(t.CompanyId, inv.Value!.PurchaseInvoiceId, "RETURN", "CN-1", new DateOnly(2026, 3, 26), 160, "RETURN", [new PurchaseCreditLineInput("C1", 1, 128, 32, ReturnId: sales.Value.DocumentId, ReturnLineNo: 1, Quantity: 4)]));
        Assert.True(credit.Status == CommandStatus.Ok, Describe(credit));
        Assert.Equal(("CLEARED", 0m, 1348m), (await ItemStatusAsync(s, sales.Value.JournalDocumentId!.Value), await BalanceAsync(s, s.GrIr), await BalanceAsync(s, s.Cogs)));
        Assert.Null(credit.Value!.StockDocumentId);
        await VerifyChainsAsync(s, "LEDGER", "CLEARING", "FULFILMENT");

        // more than the returned quantity cannot be credited, and the credit is reversed: the debit item is open again
        Assert.Equal(["ORDER.CREDIT_EXCEEDS_INVOICED"], Codes(await new PurchaseInvoiceCommands(t.App).PostCreditNoteAsync(t.TenantId, Ctx(s, "cr2", "purchase.invoice"),
            new(t.CompanyId, inv.Value.PurchaseInvoiceId, "RETURN", "CN-2", new DateOnly(2026, 3, 26), 40, "RETURN", [new PurchaseCreditLineInput("C1", 1, 32, 8, ReturnId: sales.Value.DocumentId, ReturnLineNo: 1, Quantity: 1)]))));
        var undone = await ReverseCredit(s, "rcr", credit.Value.CreditNoteId);
        Assert.True(undone.Status == CommandStatus.Ok, Describe(undone));
        Assert.Equal(("OPEN", 840m, 1404m), (await ItemStatusAsync(s, sales.Value.JournalDocumentId!.Value), await BalanceAsync(s, s.GrIr), await BalanceAsync(s, s.Cogs)));
        await VerifyChainsAsync(s, "LEDGER", "CLEARING", "FULFILMENT");
    }

    [Fact]
    public async Task TheSalesReturnAndThePurchaseReturnOfADropshipConfirmationAreReversedTogetherFromEitherSide()
    {
        var s = await SetupAsync();
        var t = s.T;
        await DropshipFxSetupAsync(s);
        var (_, so) = await DropshipOrdersAsync(s, 10, 30, 50);
        var dropship = new DropshipCommands(t.App);
        var confirmed = (await dropship.PostAsync(t.TenantId, Ctx(s, "c1", "dropship.confirm"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("D1", so.OrderId, 1, 10, "C62")]))).Value!.Confirmations[0];
        var returns = new ReturnCommands(t.App);
        Task<CommandResult<FulfilmentResult>> SalesReturn(string key, decimal qty, Guid? pair = null) => returns.PostSalesReturnAsync(t.TenantId, Ctx(s, key, "sales.return"),
            new(t.CompanyId, new DateOnly(2026, 3, 26), [new("R1", Guid.Empty, 0, qty, "C62", "DAMAGED", DropshipConfirmationId: confirmed.ConfirmationId)], PairedReturnId: pair));
        Task<CommandResult<FulfilmentResult>> PurchaseReturn(string key, decimal qty, Guid? pair = null) => returns.PostPurchaseReturnAsync(t.TenantId, Ctx(s, key, "purchase.return"),
            new(t.CompanyId, new DateOnly(2026, 3, 26), [new("R1", Guid.Empty, 0, qty, "C62", "DAMAGED", DropshipConfirmationId: confirmed.ConfirmationId)], PairedReturnId: pair));
        async Task<string> StatusOf(Guid id, bool sales) => await t.ScalarAsync<string>($"select status from core.{(sales ? "sales" : "purchase")}_return where tenant_id = @t and return_id = '{id}'");

        // the second return of the pair names the first; the pair returns the same quantity, and a return is in one pair only
        var sales1 = await SalesReturn("sr1", 4);
        Assert.True(sales1.Status == CommandStatus.Ok, Describe(sales1));
        Assert.Equal(["SCHEMA.INVALID_VALUE"], Codes(await PurchaseReturn("pr0", 3, sales1.Value!.DocumentId)));
        Assert.Equal(["CONFIG.INVALID_REFERENCE"], Codes(await PurchaseReturn("pr00", 4, Guid.NewGuid())));
        Assert.Equal(["SCHEMA.INVALID_VALUE"], Codes(await returns.PostPurchaseReturnAsync(t.TenantId, Ctx(s, "pr000", "purchase.return"),
            new(t.CompanyId, new DateOnly(2026, 3, 26), [new("R1", Guid.NewGuid(), 1, 1, "C62", "DAMAGED")], PairedReturnId: sales1.Value.DocumentId))));
        var purchase1 = await PurchaseReturn("pr1", 4, sales1.Value.DocumentId);
        Assert.True(purchase1.Status == CommandStatus.Ok, Describe(purchase1));
        Assert.Equal(["SCHEMA.INVALID_VALUE"], Codes(await PurchaseReturn("pr2", 4, sales1.Value.DocumentId)));
        Assert.Equal((180m, -180m), (await BalanceAsync(s, s.Cogs), await BalanceAsync(s, s.GrIr)));
        Assert.Equal(1L, await t.ScalarAsync<long>("select count(*) from core.dropship_return_pair where tenant_id = @t"));

        // the reversal from the purchase side needs both permissions and reverses both returns, the journal of the sales return included
        var purchaseOnly = await returns.ReversePurchaseReturnAsync(t.TenantId, Ctx(s, "x0", "purchase.return"), new(t.CompanyId, purchase1.Value!.DocumentId, "CORRECTION"));
        Assert.Equal(["AUTH.PERMISSION_MISSING"], Codes(purchaseOnly));
        var both = await returns.ReversePurchaseReturnAsync(t.TenantId, Ctx(s, "x1", "purchase.return", "sales.return"), new(t.CompanyId, purchase1.Value.DocumentId, "CORRECTION"));
        Assert.True(both.Status == CommandStatus.Ok, Describe(both));
        Assert.Equal(("reversed", "reversed", 300m, -300m), (await StatusOf(sales1.Value.DocumentId, true), await StatusOf(purchase1.Value.DocumentId, false), await BalanceAsync(s, s.Cogs), await BalanceAsync(s, s.GrIr)));
        var replay = await returns.ReversePurchaseReturnAsync(t.TenantId, Ctx(s, "x1", "purchase.return", "sales.return"), new(t.CompanyId, purchase1.Value.DocumentId, "CORRECTION"));
        Assert.True(replay.IdempotentReplay && replay.Value!.DocumentId == both.Value!.DocumentId, Describe(replay));
        Assert.Equal(["ORDER.RETURN_ALREADY_REVERSED"], Codes(await returns.ReverseSalesReturnAsync(t.TenantId, Ctx(s, "x2", "sales.return", "purchase.return"), new(t.CompanyId, sales1.Value.DocumentId, "CORRECTION"))));
        await VerifyChainsAsync(s, "LEDGER", "CLEARING", "FULFILMENT");

        // a new pair is reversed from the sales side, a return without a pair is reversed alone
        var sales2 = await SalesReturn("sr3", 2);
        var purchase2 = await PurchaseReturn("pr3", 2, sales2.Value!.DocumentId);
        Assert.Equal(CommandStatus.Ok, purchase2.Status);
        var alone = await SalesReturn("sr4", 1);
        Assert.Equal(CommandStatus.Ok, alone.Status);
        var fromSales = await returns.ReverseSalesReturnAsync(t.TenantId, Ctx(s, "x3", "sales.return", "purchase.return"), new(t.CompanyId, sales2.Value.DocumentId, "CORRECTION"));
        Assert.True(fromSales.Status == CommandStatus.Ok, Describe(fromSales));
        Assert.Equal(("reversed", "reversed", "posted", 270m), (await StatusOf(sales2.Value.DocumentId, true), await StatusOf(purchase2.Value!.DocumentId, false), await StatusOf(alone.Value!.DocumentId, true), await BalanceAsync(s, s.Cogs)));
        Assert.Equal(CommandStatus.Ok, (await returns.ReverseSalesReturnAsync(t.TenantId, Ctx(s, "x4", "sales.return"), new(t.CompanyId, alone.Value.DocumentId, "CORRECTION"))).Status);
        Assert.Equal((300m, -300m), (await BalanceAsync(s, s.Cogs), await BalanceAsync(s, s.GrIr)));
        await VerifyChainsAsync(s, "LEDGER", "CLEARING", "FULFILMENT");
    }

    // -------------------------------------------------------------------------------------------------------------
    [Fact]
    public async Task ATrackedItemIsReceivedIntoALotDeliveredFromItAndBothAreReversedWithTheLot()
    {
        var s = await SetupAsync();
        var t = s.T;
        Guid group = await t.ScalarAsync<Guid>("select item_group_id from core.item where tenant_id = @t and item_id = @i", ("i", s.Item));
        Guid lotItem = await MasterAsync(t, "items", "lot", D(("item_no", "LOT-1"), ("name", "Lot item"), ("item_type", "GOODS"), ("base_unit", "C62"), ("quantity_scale", 0), ("item_group_id", group), ("tracking_mode", "LOT")));
        await MasterAsync(t, "item-companies", "iclot", D(("company_id", t.CompanyId), ("item_id", lotItem), ("valuation_method", "MOVING_AVERAGE")));
        var po = await s.Orders.CreateAsync(OrderKind.Purchase, t.TenantId, Ctx(s, "po", "purchase.order"), new(
            D(("company_id", t.CompanyId), ("order_date", "2026-03-01"), ("order_currency", "DKK"), ("supplier_partner_id", s.Supplier), ("ship_from_country", "DE")),
            [D(("item_id", lotItem), ("quantity", 20), ("unit_code", "C62"), ("unit_price", 10m), ("warehouse_id", s.Warehouse))]));
        Assert.True(po.Status == CommandStatus.Ok, Describe(po));

        // a receipt of a tracked item needs the lot, and a lot of an untracked item is refused
        var missing = await s.Cmds.PostReceiptAsync(t.TenantId, Ctx(s, "r0", "purchase.receive"), new(t.CompanyId, new DateOnly(2026, 3, 10), [new("R1", po.Value!.OrderId, 1, 10, "C62")]));
        Assert.Equal(["INVENTORY.TRACKING_REQUIRED"], Codes(missing));
        var lot = new StockTracking("L-1", SupplierRef: "BOLT");
        var received = await s.Cmds.PostReceiptAsync(t.TenantId, Ctx(s, "r1", "purchase.receive"), new(t.CompanyId, new DateOnly(2026, 3, 10), [new("R1", po.Value.OrderId, 1, 20, "C62", Tracking: lot)]));
        Assert.True(received.Status == CommandStatus.Ok, Describe(received));
        Guid trackingId = await t.ScalarAsync<Guid>("select tracking_id from core.item_tracking where tenant_id = @t and item_id = @i and tracking_no = 'L-1'", ("i", lotItem));
        Assert.Equal(trackingId, await t.ScalarAsync<Guid>("select tracking_id from core.purchase_receipt_line where tenant_id = @t and receipt_id = @d", ("d", received.Value!.DocumentId)));
        Assert.True((await s.Cmds.PostReceiptAsync(t.TenantId, Ctx(s, "r1", "purchase.receive"), new(t.CompanyId, new DateOnly(2026, 3, 10), [new("R1", po.Value.OrderId, 1, 20, "C62", Tracking: lot)]))).IdempotentReplay);
        Assert.Contains("IDEMPOTENCY.KEY_REUSED_DIFFERENT_REQUEST", Codes(await s.Cmds.PostReceiptAsync(t.TenantId, Ctx(s, "r1", "purchase.receive"), new(t.CompanyId, new DateOnly(2026, 3, 10), [new("R1", po.Value.OrderId, 1, 20, "C62", Tracking: new StockTracking("L-2"))]))));

        // the delivery takes the lot by number and names it on its line
        var so = await SalesOrderAsync(s, "so", W(GoodsLine(s, 8, 25m), "item_id", lotItem));
        Assert.Equal(["INVENTORY.TRACKING_REQUIRED"], Codes(await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d0", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("D1", so.OrderId, 1, 8, "C62")]))));
        var delivered = await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d1", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 12), [new("D1", so.OrderId, 1, 8, "C62", Tracking: new StockTracking("L-1"))]));
        Assert.True(delivered.Status == CommandStatus.Ok, Describe(delivered));
        Assert.Equal(trackingId, await t.ScalarAsync<Guid>("select tracking_id from core.sales_delivery_line where tenant_id = @t and delivery_id = @d", ("d", delivered.Value!.DocumentId)));
        var trace = await new StockReads(t.App).LotTraceAsync(t.TenantId, t.Context("tr", "read.inventory"), new(t.CompanyId, lotItem, TrackingNo: "L-1"));
        Assert.Equal((12m, 2), (trace.Value!.OnHandQuantity, trace.Value.Movements.Count));

        // a return of the delivery takes the lot of its line back, and its reversal takes it out again
        var returns = new ReturnCommands(t.App);
        var back1 = await returns.PostSalesReturnAsync(t.TenantId, Ctx(s, "ret", "sales.return"), new(t.CompanyId, new DateOnly(2026, 3, 14), [new("R1", delivered.Value.DocumentId, 1, 3, "C62", "DAMAGED")], "RMA-1"));
        Assert.True(back1.Status == CommandStatus.Ok, Describe(back1));
        Assert.Equal(trackingId, await t.ScalarAsync<Guid>("select tracking_id from core.sales_return_line where tenant_id = @t and return_id = @d", ("d", back1.Value!.DocumentId)));
        Assert.Equal(15m, (await new StockReads(t.App).LotTraceAsync(t.TenantId, t.Context("tr1", "read.inventory"), new(t.CompanyId, lotItem, TrackingNo: "L-1"))).Value!.OnHandQuantity);
        var undone = await returns.ReverseSalesReturnAsync(t.TenantId, Ctx(s, "ret-x", "sales.return"), new(t.CompanyId, back1.Value.DocumentId, "ERROR"));
        Assert.True(undone.Status == CommandStatus.Ok, Describe(undone));
        Assert.Equal(trackingId, await t.ScalarAsync<Guid>("select tracking_id from core.sales_return_line where tenant_id = @t and return_id = @d", ("d", undone.Value!.DocumentId)));
        Assert.Equal(12m, (await new StockReads(t.App).LotTraceAsync(t.TenantId, t.Context("tr1b", "read.inventory"), new(t.CompanyId, lotItem, TrackingNo: "L-1"))).Value!.OnHandQuantity);

        // the reversals carry the lot
        var back = await s.Cmds.ReverseDeliveryAsync(t.TenantId, Ctx(s, "x1", "sales.deliver"), new(t.CompanyId, delivered.Value.DocumentId, "ERROR", new DateOnly(2026, 3, 13)));
        Assert.True(back.Status == CommandStatus.Ok, Describe(back));
        Assert.Equal(trackingId, await t.ScalarAsync<Guid>("select tracking_id from core.sales_delivery_line where tenant_id = @t and delivery_id = @d", ("d", back.Value!.DocumentId)));
        Assert.Equal(20m, (await new StockReads(t.App).LotTraceAsync(t.TenantId, t.Context("tr2", "read.inventory"), new(t.CompanyId, lotItem, TrackingNo: "L-1"))).Value!.OnHandQuantity);
        var unreceived = await s.Cmds.ReverseReceiptAsync(t.TenantId, Ctx(s, "x2", "purchase.receive"), new(t.CompanyId, received.Value.DocumentId, "ERROR", new DateOnly(2026, 3, 14)));
        Assert.True(unreceived.Status == CommandStatus.Ok, Describe(unreceived));
        Assert.Equal(0m, (await new StockReads(t.App).LotTraceAsync(t.TenantId, t.Context("tr3", "read.inventory"), new(t.CompanyId, lotItem, TrackingNo: "L-1"))).Value!.OnHandQuantity);
        await VerifyChainsAsync(s, "LEDGER", "FULFILMENT", "STOCK");
    }

    // -------------------------------------------------------------------------------------------------------------
    [Fact]
    public async Task APriceDifferenceOfAFifoItemGoesIntoTheLayerThatIsStillOnHand()
    {
        var s = await SetupAsync();
        var t = s.T;
        var pur = await PurchaseSetupAsync(s);
        await t.ExecuteAsync("update core.item_company set valuation_method = 'FIFO' where tenant_id = @t and item_id = @i", ("i", s.Item));
        var po = await DomesticPurchaseOrderAsync(s, "po", 100, 10);
        var first = await ReceiveAsync(s, "r1", po, 50);
        var second = await ReceiveAsync(s, "r2", po, 50, "2026-03-11");

        // 60 are sold: the first layer is gone and 10 of the second are consumed
        var so = await SalesOrderAsync(s, "so", GoodsLine(s, 60, 25));
        Assert.Equal(CommandStatus.Ok, (await s.Cmds.PostDeliveryAsync(t.TenantId, Ctx(s, "d1", "sales.deliver"), new(t.CompanyId, new DateOnly(2026, 3, 13), [new("D1", so.OrderId, 1, 60, "C62")]))).Status);

        // the first 50 at 11 match the first receipt, which is all consumed: 50 more goes to COGS and nothing into a layer
        var a = await PostPurchaseInvoice(s, "i1", "SI-1", 687.5m, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 50, 11, 550, pur.Code, 137.5m));
        Assert.True(a.Status == CommandStatus.Ok, Describe(a));
        Assert.Equal((0m, 50m), (await SumOfAsync(s, a.Value!.JournalDocumentId, s.Inventory), await SumOfAsync(s, a.Value.JournalDocumentId, s.Cogs)));
        Assert.Equal(0L, await t.ScalarAsync<long>("select count(*) from core.stock_layer_adjustment where tenant_id = @t"));

        // the next 50 at 11 match the second receipt, of which 40 are on hand: 40 into the layer, 10 to COGS
        var b = await PostPurchaseInvoice(s, "i2", "SI-2", 687.5m, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 50, 11, 550, pur.Code, 137.5m));
        Assert.True(b.Status == CommandStatus.Ok, Describe(b));
        Assert.Equal((40m, 10m), (await SumOfAsync(s, b.Value!.JournalDocumentId, s.Inventory), await SumOfAsync(s, b.Value.JournalDocumentId, s.Cogs)));
        Assert.Equal((40m, second.StockDocumentId), (
            await t.ScalarAsync<decimal>("select value_lc from core.stock_layer_adjustment where tenant_id = @t"),
            await t.ScalarAsync<Guid>("select layer_doc_id from core.stock_layer_adjustment where tenant_id = @t")));

        // a credit of the second invoice takes its on-hand part out of the layer again (80 of 100: 40 of the 50 are on hand), the reversals give it back (F-IMPL-143)
        async Task<(long, decimal)> LayerAsync() => (await t.ScalarAsync<long>("select count(*) from core.stock_layer_adjustment where tenant_id = @t"), await t.ScalarAsync<decimal>("select coalesce(sum(value_lc), 0) from core.stock_layer_adjustment where tenant_id = @t"));
        var credit = await PostCredit(s, "c1", "CN-1", b.Value.PurchaseInvoiceId, 125, new PurchaseCreditLineInput("C1", 1, 100, 25));
        Assert.True(credit.Status == CommandStatus.Ok, Describe(credit));
        Assert.Equal((2L, -40m), await LayerAsync());
        Assert.Equal(CommandStatus.Ok, (await ReverseCredit(s, "rc1", credit.Value!.CreditNoteId)).Status);
        Assert.Equal((3L, 40m), await LayerAsync());
        var backInvoice = await ReversePurchaseInvoice(s, "ri1", b.Value.PurchaseInvoiceId);
        Assert.True(backInvoice.Status == CommandStatus.Ok, Describe(backInvoice));
        Assert.Equal((4L, 0m), await LayerAsync());
        foreach (string chain in new[] { "LEDGER", "CLEARING", "STOCK" })
        {
            var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify));
        }
    }

    [Fact]
    public async Task APriceDifferenceOfALotAdjustsTheCostKeyOfThatLot()
    {
        var s = await SetupAsync();
        var t = s.T;
        var pur = await PurchaseSetupAsync(s);
        await t.ExecuteAsync("update core.item set tracking_mode = 'LOT' where tenant_id = @t and item_id = @i", ("i", s.Item));
        var po = await DomesticPurchaseOrderAsync(s, "po", 100, 10);
        var received = await s.Cmds.PostReceiptAsync(t.TenantId, Ctx(s, "r1", "purchase.receive"), new(t.CompanyId, new DateOnly(2026, 3, 10), [new("R1", po.OrderId, 1, 100, "C62", Tracking: new StockTracking("L-1"))]));
        Assert.True(received.Status == CommandStatus.Ok, Describe(received));
        Guid lot = await t.ScalarAsync<Guid>("select tracking_id from core.item_tracking where tenant_id = @t and tracking_no = 'L-1'");

        var r = await PostPurchaseInvoice(s, "i1", "SI-1", 825, new PurchaseInvoiceLineInput("L1", po.OrderId, 1, 60, 11, 660, pur.Code, 165));
        Assert.True(r.Status == CommandStatus.Ok, Describe(r));
        Assert.Equal(60m, await SumOfAsync(s, r.Value!.JournalDocumentId, s.Inventory));
        Assert.Equal((lot, 60m, 1060m, 100m), (
            await t.ScalarAsync<Guid>($"select tracking_id from core.stock_movement where tenant_id = @t and stock_document_id = '{r.Value.StockDocumentId}'"),
            await t.ScalarAsync<decimal>($"select value_lc from core.stock_movement where tenant_id = @t and stock_document_id = '{r.Value.StockDocumentId}'"),
            await t.ScalarAsync<decimal>($"select cost_value_after_lc from core.stock_movement where tenant_id = @t and stock_document_id = '{r.Value.StockDocumentId}'"),
            await t.ScalarAsync<decimal>($"select cost_qty_after from core.stock_movement where tenant_id = @t and stock_document_id = '{r.Value.StockDocumentId}'")));
        Assert.Equal(1060m, (await new StockReads(t.App).LedgerAsync(t.TenantId, t.Context("lq", "read.inventory"), new(t.CompanyId, s.Item, TrackingId: lot))).Value!.Rows[^1].CumulativeValueLc);

        // a credit of the invoice takes its on-hand part out of the cost key of the lot, a reversal of the credit and then of the invoice give it back (F-IMPL-143)
        async Task<(Guid?, decimal)> LotCostAsync() => (await t.ScalarAsync<string>("select coalesce((select tracking_id::text from core.stock_movement where tenant_id = @t and item_id = @i order by chain_seq desc, line_no desc limit 1), '')", ("i", s.Item)) is { Length: > 0 } tr ? Guid.Parse(tr) : null,
            await t.ScalarAsync<decimal>("select cost_value_after_lc from core.stock_movement where tenant_id = @t and item_id = @i and tracking_id is not distinct from @lot::uuid order by chain_seq desc, line_no desc limit 1", ("i", s.Item), ("lot", lot)));
        var credit = await PostCredit(s, "c1", "CN-1", r.Value.PurchaseInvoiceId, 125, new PurchaseCreditLineInput("C1", 1, 100, 25));
        Assert.True(credit.Status == CommandStatus.Ok, Describe(credit));
        Assert.Equal((lot, 960m), await LotCostAsync());
        Assert.Equal(-100m, await SumOfAsync(s, credit.Value!.JournalDocumentId, s.Inventory));
        var backCredit = await ReverseCredit(s, "rc1", credit.Value.CreditNoteId);
        Assert.True(backCredit.Status == CommandStatus.Ok, Describe(backCredit));
        Assert.Equal((lot, 1060m), await LotCostAsync());
        var backInvoice = await ReversePurchaseInvoice(s, "ri1", r.Value.PurchaseInvoiceId);
        Assert.True(backInvoice.Status == CommandStatus.Ok, Describe(backInvoice));
        Assert.Equal((lot, 1000m), await LotCostAsync());
        foreach (string chain in new[] { "LEDGER", "CLEARING", "STOCK" })
        {
            var verify = await new ChainVerification(t.App).VerifyAsync(t.TenantId, t.Context("v" + chain, "chain.verify"), new(t.CompanyId, chain));
            Assert.True(verify.Status == CommandStatus.Ok && verify.Value!.Ok, chain + " " + Describe(verify));
        }
    }
}
