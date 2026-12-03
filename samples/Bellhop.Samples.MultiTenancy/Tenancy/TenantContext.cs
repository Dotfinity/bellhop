namespace Bellhop.Samples.MultiTenancy.Tenancy;

/// <summary>
/// The tenant the current scope works for. A job's scope gets it from <see cref="TenantMiddleware"/>, before the
/// handler runs; a request's scope would get it from the signed-in user.
/// </summary>
public sealed class TenantContext
{
    private string? _tenantId;

    /// <summary>The tenant's id, such as <c>acme</c>.</summary>
    /// <exception cref="InvalidOperationException">No tenant is set in this scope.</exception>
    public string TenantId => _tenantId ?? throw new InvalidOperationException(
        "No tenant is set in this scope. A job's tenant is set by TenantMiddleware from the job's tenant tag.");

    /// <summary>Sets the scope's tenant, once.</summary>
    /// <param name="tenantId">The tenant's id.</param>
    /// <exception cref="InvalidOperationException">The scope's tenant is already set.</exception>
    public void Set(string tenantId)
    {
        ArgumentException.ThrowIfNullOrEmpty(tenantId);
        if (_tenantId is not null)
        {
            throw new InvalidOperationException("The scope's tenant is already set; a scope works for one tenant only.");
        }

        _tenantId = tenantId;
    }
}
