using System.Globalization;
using FinanceCore.Core.Commands;
using FinanceCore.Core.Masters;

namespace FinanceCore.Data;

public sealed partial class CountryPackageApplier
{
    /// <summary>
    /// The standard unit conversions (10, 3.4): physical conversions that are the same in every country, so they are built in and not part of a country package.
    /// One row per pair of units of the same dimension, in one direction (the lookup also uses the inverse row, and does not chain, so every pair that should convert needs its own row).
    /// Every factor is exact in the scale of a rate (10 decimals). Not included: the pound (the factor to the tonne has no exact decimal form), and units of count or time
    /// (dozen, pallet, day are not physical constants of a company; packaging units are item conversions).
    /// </summary>
    public static readonly IReadOnlyList<(string From, string To, string Factor)> StandardUnitConversions =
    [
        ("GRM", "KGM", "0.001"), ("GRM", "TNE", "0.000001"), ("KGM", "TNE", "0.001"),
        ("MLT", "LTR", "0.001"), ("MLT", "MTQ", "0.000001"), ("LTR", "MTQ", "0.001"),
        ("MMT", "CMT", "0.1"), ("MMT", "MTR", "0.001"), ("MMT", "KMT", "0.000001"),
        ("CMT", "MTR", "0.01"), ("CMT", "KMT", "0.00001"), ("MTR", "KMT", "0.001"),
    ];

    /// <summary>
    /// Creates the standard unit conversions of the tenant. Create-only like the rest of the apply: a pair that the tenant has in either direction, active or not, is left as it is.
    /// </summary>
    private async Task ApplyStandardUnitConversionsAsync(Guid tenantId, string prefix, List<AppliedItem> items, CancellationToken ct)
    {
        var commands = new InventoryMasterCommands(source);
        foreach (var (from, to, factor) in StandardUnitConversions)
        {
            string itemId = $"STD-UNIT-{from}-{to}";
            if (await ScalarAsync(tenantId,
                    "select 1 from core.unit_conversion where tenant_id = @t and ((from_unit = '" + from + "' and to_unit = '" + to + "') or (from_unit = '" + to + "' and to_unit = '" + from + "')) limit 1", ct) is not null)
            {
                items.Add(new AppliedItem(itemId, "UNIT_CONVERSION", "SKIPPED_EXISTS"));
                continue;
            }
            var r = await commands.CreateAsync("unit-conversions", tenantId, Context(prefix + itemId, "write.config"),
                new CreateInventoryMasterRequest(Fields(("from_unit", from), ("to_unit", to), ("factor", decimal.Parse(factor, NumberStyles.Number, CultureInfo.InvariantCulture)))), ct);
            // the tenant's own rows already connect the two units with another factor (10, 3.4): they win, like every object that exists, and the standard row is not created
            if (r.Status != CommandStatus.Ok && r.Errors.All(e => e.Code == "CONFIG.UNIT_CONVERSION_INCONSISTENT"))
            {
                items.Add(new AppliedItem(itemId, "UNIT_CONVERSION", "SKIPPED_EXISTS"));
                continue;
            }
            string action = Classify(itemId, r);
            items.Add(new AppliedItem(itemId, "UNIT_CONVERSION", action, action == "CREATED" ? EntityOf(r.Value) : null));
        }
    }
}
