using Microsoft.AspNetCore.Authorization;

namespace Bellhop.Dashboard;

/// <summary>
/// Lets a request with an API key past the host's authorization middleware to the dashboard's own check, which judges
/// the key, and judges a request without one by the endpoint's requirement exactly as before. It is added after the
/// endpoint's protection was read, so the access rules never count it as AllowAnonymous().
/// </summary>
internal sealed class ApiKeyAllowAnonymous : IAllowAnonymous;
