namespace FinanceCore.Api.Http;

/// <summary>
/// The command modules of the API, in one place. The host registers these and the contract tests build the OpenAPI document from the same list, so
/// `api/openapi.json` covers every command that the running API serves and cannot drift from it.
/// </summary>
public static class CommandModules
{
    public static IReadOnlyList<ICommandModule> CreateAll() =>
    [
        new Commands.PostingModule(),
        new Commands.VatModule(),
        new Commands.ClosingModule(),
        new Commands.ReadModule(),
        new Commands.FeedModule(),
        new Commands.ExtensionModule(),
        new Commands.MigrationModule(),
        new Commands.InventoryModule(),
        new Commands.OrderModule(),
        new Commands.StockModule(),
        new Commands.FulfilmentModule(),
        new Commands.DropshipModule(),
        new Commands.ReturnModule(),
        new Commands.InvoiceModule(),
        new Commands.GrIrReadModule(),
        new Commands.OrderQueryModule(),
        new Commands.DocumentReadModule(),
        new Commands.ConfigModule()
    ];

    public static CommandCatalog CreateCatalog()
    {
        var catalog = new CommandCatalog();
        foreach (ICommandModule module in CreateAll()) module.Register(catalog);
        return catalog;
    }
}
