namespace Bellhop.Dashboard.Security;

/// <summary>What the node's start decided about the whole dashboard; fixed once the dashboard is open.</summary>
/// <param name="IsDevelopment">The host's environment is Development.</param>
/// <param name="HasFallbackPolicy">The host has a fallback authorization policy, which protects endpoints with no requirement.</param>
/// <param name="ReadOnly">ReadOnly() was called.</param>
/// <param name="Policies">The separate view and operate policies, or null.</param>
/// <param name="Grants">
/// The levels RequireRole and RequireClaim give. With none of these and no <paramref name="Policies"/>, passing the
/// requirement gives operate.
/// </param>
/// <param name="ApiKeys">
/// RequireApiKey() was called: a request with an active API key is judged by the key alone. It is a way in, not an
/// authorization requirement, so it changes nothing for requests without a key.
/// </param>
/// <param name="BasicAuth">
/// The users of RequireBasicAuth(), the dashboard's only authorization requirement where it is used; null where it is not.
/// </param>
internal sealed record DashboardSettings(
    bool IsDevelopment,
    bool HasFallbackPolicy,
    bool ReadOnly,
    PermissionPolicies? Policies,
    IReadOnlyList<DashboardGrant> Grants,
    bool ApiKeys,
    DashboardBasicAuth? BasicAuth)
{
    /// <summary>Some policy, role or claim decides the level, rather than the requirement alone.</summary>
    public bool DecidesLevels => Policies is not null || Grants.Count > 0;
}
