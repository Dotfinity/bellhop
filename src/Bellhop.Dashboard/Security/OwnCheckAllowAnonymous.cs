using Microsoft.AspNetCore.Authorization;

namespace Bellhop.Dashboard.Security;

/// <summary>
/// Lets every request past the host's authorization middleware to the dashboard's own check, which then judges every
/// request: one with an API key by the key, and one without by the endpoint's requirement exactly as the middleware
/// would. It is added after the endpoint's protection was read, so the access rules never count it as AllowAnonymous().
/// </summary>
internal sealed class OwnCheckAllowAnonymous : IAllowAnonymous;
