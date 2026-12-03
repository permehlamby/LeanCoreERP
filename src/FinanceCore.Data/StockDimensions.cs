using FinanceCore.Core.Commands;

namespace FinanceCore.Data;

/// <summary>
/// The dimension defaults of the derived journal of a stock document (10, 7, Q14, F-IMPL-139). Cost center, profit center and business unit are resolved independently for a line: the default of the
/// warehouse if it has one, else that of the item group. A value is copied to the line unless the rule of the line's account for that dimension type is FORBIDDEN. A MANDATORY rule without a value
/// is ACCOUNT_RULE.DIMENSION_REQUIRED. The defaults are checked like values a caller supplies (the type, active, valid at the posting date, not restricted to another company). Project and free
/// dimensions are not defaulted.
/// </summary>
internal sealed class StockDimensions
{
    private sealed record Defaults(Guid? CostCenter, Guid? ProfitCenter, Guid? BusinessUnit);

    private readonly Dictionary<Guid, Defaults> warehouse = [], group = [];
    private readonly Dictionary<Guid, DimensionChecks.TypeRow> types = [];
    private readonly Dictionary<string, Guid> standard = [];
    private readonly Dictionary<Guid, DimensionChecks.ValueRow> values = [];
    private readonly Dictionary<Guid, Dictionary<Guid, string>> rules = [];
    private readonly Guid tenantId, companyId;
    private readonly DateOnly date;

    private StockDimensions(Guid tenantId, Guid companyId, DateOnly date) { this.tenantId = tenantId; this.companyId = companyId; this.date = date; }

    internal static async Task<StockDimensions> LoadAsync(
        TenantTransaction tx, Guid tenantId, Guid companyId, DateOnly date, IEnumerable<Guid> warehouses, IEnumerable<Guid> groups, CancellationToken ct)
    {
        var d = new StockDimensions(tenantId, companyId, date);
        foreach (var (id, row) in await DimensionChecks.ReadTypesAsync(tx, tenantId, ct)) d.types[id] = row;
        foreach (var t in d.types.Values.Where(t => t.StandardRole is not null)) d.standard[t.StandardRole!] = t.TypeId;
        await ReadAsync(tx, tenantId, "warehouse", "warehouse_id", warehouses.Distinct().ToArray(), d.warehouse, companyId, ct);
        await ReadAsync(tx, tenantId, "item_group", "item_group_id", groups.Distinct().ToArray(), d.group, null, ct);
        Guid[] ids = d.warehouse.Values.Concat(d.group.Values).SelectMany(x => new[] { x.CostCenter, x.ProfitCenter, x.BusinessUnit }).Where(x => x is not null).Select(x => x!.Value).Distinct().ToArray();
        foreach (var (id, row) in await DimensionChecks.ReadValuesAsync(tx, tenantId, ids, ct)) d.values[id] = row;
        return d;
    }

    private static async Task ReadAsync(TenantTransaction tx, Guid tenantId, string table, string idColumn, Guid[] ids, Dictionary<Guid, Defaults> into, Guid? companyId, CancellationToken ct)
    {
        if (ids.Length == 0) return;
        await using var cmd = tx.Command(
            $"select {idColumn}, default_cost_center_id, default_profit_center_id, default_business_unit_id from core.{table} where tenant_id = @t and {idColumn} = any(@ids)" + (companyId is null ? "" : " and company_id = @c"));
        cmd.Parameters.AddWithValue("t", tenantId); cmd.Parameters.AddWithValue("ids", ids);
        if (companyId is not null) cmd.Parameters.AddWithValue("c", companyId.Value);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            into[r.GetGuid(0)] = new Defaults(r.IsDBNull(1) ? null : r.GetGuid(1), r.IsDBNull(2) ? null : r.GetGuid(2), r.IsDBNull(3) ? null : r.GetGuid(3));
    }

    /// <summary>The dimensions of one journal line of the account: the resolved defaults, left out where the account forbids the type. The error is the first problem of the line.</summary>
    internal async Task<((Guid? CostCenter, Guid? ProfitCenter, Guid? BusinessUnit) Dimensions, CommandError? Error)> ResolveAsync(
        TenantTransaction tx, Guid warehouseId, Guid itemGroupId, Guid accountId, string path, CancellationToken ct)
    {
        if (!rules.ContainsKey(accountId))
        {
            var read = await DimensionChecks.ReadRulesAsync(tx, tenantId, companyId, [accountId], ct);
            rules[accountId] = read.GetValueOrDefault(accountId) ?? [];
        }
        warehouse.TryGetValue(warehouseId, out Defaults? w); group.TryGetValue(itemGroupId, out Defaults? g);
        var result = new Guid?[3];
        string[] roles = ["COST_CENTER", "PROFIT_CENTER", "BUSINESS_UNIT"];
        for (int i = 0; i < 3; i++)
        {
            Guid? value = Pick(w, i) ?? Pick(g, i);
            standard.TryGetValue(roles[i], out Guid typeId);
            string rule = typeId != Guid.Empty && rules[accountId].TryGetValue(typeId, out string? found) ? found : "OPTIONAL";
            if (rule == "FORBIDDEN") continue;
            if (value is null)
            {
                if (rule == "MANDATORY" && types.TryGetValue(typeId, out var type) && type.Active)
                    return (default, JournalDocumentPoster.Error("ACCOUNT_RULE.DIMENSION_REQUIRED", "P4", path + ".dimensions", ("account_id", accountId), ("dimension_type_id", typeId), ("type_code", type.Code)));
                continue;
            }
            var given = new DimensionChecks.Given($"{path}.dimensions.{roles[i].ToLowerInvariant()}", typeId == Guid.Empty ? null : typeId, value.Value, false);
            if (DimensionChecks.CheckValue(given, values.GetValueOrDefault(value.Value), types, date, companyId) is { } error) return (default, error);
            result[i] = value;
        }
        return ((result[0], result[1], result[2]), null);
    }

    private static Guid? Pick(Defaults? d, int i) => d is null ? null : i switch { 0 => d.CostCenter, 1 => d.ProfitCenter, _ => d.BusinessUnit };
}
