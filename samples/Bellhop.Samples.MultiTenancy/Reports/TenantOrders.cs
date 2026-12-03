namespace Bellhop.Samples.MultiTenancy.Reports;

/// <summary>Stands for the application's tenant data, such as a database whose rows carry their tenant.</summary>
public sealed class TenantOrders
{
    private readonly Dictionary<string, decimal[]> _orderTotals = new(StringComparer.Ordinal)
    {
        ["acme"] = [120.00m, 75.50m, 310.25m],
        ["globex"] = [42.00m],
    };

    /// <summary>The totals of one tenant's orders; none for a tenant without orders.</summary>
    /// <param name="tenantId">The tenant.</param>
    /// <returns>The totals.</returns>
    public IReadOnlyList<decimal> For(string tenantId) => _orderTotals.TryGetValue(tenantId, out var totals) ? totals : [];
}
