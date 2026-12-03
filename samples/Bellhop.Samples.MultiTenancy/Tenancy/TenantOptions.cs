namespace Bellhop.Samples.MultiTenancy.Tenancy;

/// <summary>The application's tenants, read from the <c>Tenants</c> configuration section.</summary>
public sealed class TenantOptions
{
    /// <summary>The configuration section the options are read from.</summary>
    public const string SectionName = "Tenants";

    /// <summary>The ids of the tenants a job can be enqueued for, such as <c>acme</c>.</summary>
    public IReadOnlyList<string> Known { get; set; } = [];
}
