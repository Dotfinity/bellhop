using Microsoft.AspNetCore.Authorization;

namespace Bellhop.Dashboard.Security;

/// <summary>How one dashboard endpoint is protected, read from its metadata once its conventions have run.</summary>
/// <param name="HasRequirement">RequireAuthorization, or another authorization requirement, is on the endpoint.</param>
/// <param name="AllowAnonymous">AllowAnonymous() is on the endpoint.</param>
internal sealed record EndpointProtection(bool HasRequirement, bool AllowAnonymous)
{
    public static EndpointProtection From(IEnumerable<object> metadata) => new(
        metadata.Any(m => m is IAuthorizeData or AuthorizationPolicy or IAuthorizationRequirementData),
        metadata.Any(m => m is IAllowAnonymous));
}
