using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Security.Claims;
using Bellhop.Hosting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Bellhop.Dashboard;

/// <summary>
/// One MapBellhopDashboard call: its endpoints, the decision the node's start takes about who may use them, and the
/// check every request passes.
/// </summary>
internal sealed class MappedDashboard : IMappedDashboard
{
    public const string LogCategory = "Bellhop.Dashboard";

    public const string AnonymousOperateAtLoopbackOnly =
        "An open Development dashboard gives anonymous requests operate permission only at a loopback host name " +
        "(localhost, 127.0.0.1 or [::1]); at another name this request has view permission. Sign in through an " +
        "authorization requirement to act from it.";

    private const string AnonymousName = "anonymous";
    private const string UnnamedName = "unnamed";
    private const string SecFetchSite = "Sec-Fetch-Site";
    private const string JsonMediaType = "application/json";

    private readonly IServiceProvider _services;
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private readonly List<DashboardGrant> _grants = [];
    private readonly Dictionary<Type, JobLinkRegistration> _jobLinks = [];
    private bool _readOnly;
    private PermissionPolicies? _policies;
    private DashboardSettings? _settings;
    private List<DashboardAccessRules> _rules = [];
    private volatile DashboardSettings? _open;

    public MappedDashboard(string path, IServiceProvider services)
    {
        Path = path;
        _services = services;
        _logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(LogCategory);
        Endpoints = new DashboardEndpointDataSource(path, Guard);
    }

    /// <summary>The route prefix: "/jobs", or "" at the root.</summary>
    public string Path { get; }

    public DashboardEndpointDataSource Endpoints { get; }

    /// <summary>The application's services.</summary>
    public IServiceProvider Services => _services;

    public void SetReadOnly() => Configure(() => _readOnly = true);

    public void SetPolicies(PermissionPolicies policies) => Configure(() =>
    {
        if (_policies is not null)
        {
            throw new InvalidOperationException(
                $"RequirePermissionPolicies was called twice on the Bellhop dashboard at {DashboardPath.Display(Path)}; call it once.");
        }

        _policies = policies;
    });

    public void AddGrant(DashboardGrant grant) => Configure(() => _grants.Add(grant));

    public void AddJobLink(JobLinkRegistration link) => Configure(() =>
    {
        if (!_jobLinks.TryAdd(link.JobType, link))
        {
            throw new InvalidOperationException(
                $"AddJobLink was called twice for the job type {link.JobType.FullName} on the Bellhop dashboard at " +
                $"{DashboardPath.Display(Path)}; a job type has one link per dashboard.");
        }
    });

    /// <summary>The link registered for jobs of <paramref name="jobType"/>; false when there is none.</summary>
    public bool TryGetJobLink(Type jobType, [NotNullWhen(true)] out JobLinkRegistration? link)
    {
        lock (_lock)
        {
            return _jobLinks.TryGetValue(jobType, out link);
        }
    }

    public async Task<string> CheckAsync(CancellationToken ct)
    {
        var environment = _services.GetService<IHostEnvironment>();
        var isDevelopment = environment?.IsDevelopment() == true;
        var display = DashboardPath.Display(Path);

        DashboardSettings settings;
        lock (_lock)
        {
            settings = _settings = new DashboardSettings(isDevelopment, HasFallbackPolicy: false, _readOnly, _policies, [.. _grants]);
        }

        var protections = Endpoints.Endpoints.Select(e => e.Metadata.GetRequiredMetadata<EndpointProtection>()).Distinct().ToList();
        var mayUseFallback = protections.Any(p => !p.HasRequirement && !p.AllowAnonymous);
        if ((mayUseFallback || _policies is not null) && IsRegistered<IAuthorizationPolicyProvider>())
        {
            await using var scope = _services.CreateAsyncScope();
            var provider = scope.ServiceProvider.GetRequiredService<IAuthorizationPolicyProvider>();
            settings = settings with { HasFallbackPolicy = await provider.GetFallbackPolicyAsync().ConfigureAwait(false) is not null };
            if (_policies is { } policies)
            {
                await ThrowIfMissingAsync(provider, policies.View, "view").ConfigureAwait(false);
                await ThrowIfMissingAsync(provider, policies.Operate, "operate").ConfigureAwait(false);
            }
        }

        var rules = protections.Select(p => DashboardAccessRules.For(p, settings)).Distinct().ToList();
        if (rules.Any(r => r.Refused))
        {
            throw new InvalidOperationException(
                $"The Bellhop dashboard at {display} has no authorization requirement, and the environment is " +
                $"{environment?.EnvironmentName ?? "unknown"}, not Development, so the host does not start with it open to " +
                $"anyone. Protect it with an authorization requirement, such as app.MapBellhopDashboard(\"{display}\")" +
                ".RequireAuthorization(\"YourPolicy\"), or call .AllowAnonymous() on it to let anonymous requests view it, " +
                "read-only.");
        }

        if (rules.Any(r => r.HasRequirement) || _policies is not null)
        {
            var missing = new[] { typeof(IAuthorizationService), typeof(IPolicyEvaluator), typeof(IAuthorizationMiddlewareResultHandler) }
                .Where(t => !IsRegistered(t))
                .Select(t => t.Name)
                .ToList();
            if (missing.Count > 0)
            {
                throw new InvalidOperationException(
                    $"The Bellhop dashboard at {display} has an authorization requirement, but the authorization services " +
                    $"({string.Join(", ", missing)}) are not registered. Call builder.Services.AddAuthorization().");
            }
        }

        lock (_lock)
        {
            _settings = settings;
            _rules = rules;
        }

        return $"{display} ({string.Join(" | ", rules.Select(r => r.Describe(settings)).Distinct(StringComparer.Ordinal))})";
    }

    public void Open()
    {
        DashboardSettings settings;
        List<DashboardAccessRules> rules;
        lock (_lock)
        {
            settings = _settings ?? throw new InvalidOperationException("The dashboard is opened before it was checked.");
            rules = _rules;
        }

        var display = DashboardPath.Display(Path);
        if (rules.Any(r => r.AnonymousGrant == DashboardPermission.Operate))
        {
            DashboardLog.OpenInDevelopment(_logger, display);
        }

        if (settings.Grants.Count > 0 && !settings.ReadOnly && Operators(settings) is null)
        {
            DashboardLog.NoOperateGrant(_logger, display);
        }

        if (rules.Any(r => r.UsesFallbackPolicy))
        {
            DashboardLog.ProtectedOnlyByFallbackPolicy(_logger, display);
        }

        if (rules.Any(r => r.AnonymousGrant == DashboardPermission.View))
        {
            var operators = !rules.Any(r => r.HasRequirement)
                ? "No request can operate; add an authorization requirement to let signed-in users operate."
                : Operators(settings) ?? "No request can operate: none of the roles or claims given to the dashboard grants operate.";
            DashboardLog.OpenToAnonymousViewers(_logger, display, operators);
        }

        _open = settings;
    }

    /// <summary>Who can operate, for warning 3001; null where grants decide the levels and none gives operate.</summary>
    private static string? Operators(DashboardSettings settings)
    {
        if (!settings.DecidesLevels)
        {
            return "Signed-in requests that pass its authorization requirement can operate.";
        }

        var clauses = new List<string>();
        if (settings.Policies is { } policies)
        {
            clauses.Add($"pass its operate policy {policies.Operate}");
        }

        clauses.AddRange(settings.Grants.Where(g => g.Level == DashboardPermission.Operate).Select(g => $"have the {g.Holder}"));
        return clauses.Count == 0 ? null : $"Signed-in requests that {string.Join(", or that ", clauses)} can operate.";
    }

    private void Configure(Action change)
    {
        lock (_lock)
        {
            if (_settings is not null)
            {
                throw new InvalidOperationException(
                    $"The Bellhop dashboard at {DashboardPath.Display(Path)} is already checked by the node's start; configure it before the host starts.");
            }

            change();
        }
    }

    private bool IsRegistered<T>() => IsRegistered(typeof(T));

    private bool IsRegistered(Type type) =>
        _services.GetService<IServiceProviderIsService>() is { } isService ? isService.IsService(type) : _services.GetService(type) is not null;

    private async Task ThrowIfMissingAsync(IAuthorizationPolicyProvider provider, string policy, string level)
    {
        if (await provider.GetPolicyAsync(policy).ConfigureAwait(false) is null)
        {
            throw new InvalidOperationException(
                $"The {level} policy \"{policy}\" given to RequirePermissionPolicies on the Bellhop dashboard at " +
                $"{DashboardPath.Display(Path)} is not registered. Add it with builder.Services.AddAuthorization(options => " +
                $"options.AddPolicy(\"{policy}\", ...)).");
        }
    }

    private RequestDelegate Guard(EndpointProtection protection, RequestDelegate next, DashboardPermission needs) =>
        context => GuardAsync(context, protection, next, needs);

    private async Task GuardAsync(HttpContext context, EndpointProtection protection, RequestDelegate next, DashboardPermission needs)
    {
        if (_open is not { } settings)
        {
            DashboardLog.NotOpen(_logger, DashboardPath.Display(Path), context.Request.Method, context.Request.Path.Value ?? string.Empty);
            await DashboardResponses.ProblemAsync(context, StatusCodes.Status503ServiceUnavailable,
                "The Bellhop node has not finished starting; try again shortly.").ConfigureAwait(false);
            return;
        }

        if (needs == DashboardPermission.Operate && settings.ReadOnly)
        {
            await RefuseAsync(context, "The dashboard is read-only: every operate action is refused.").ConfigureAwait(false);
            return;
        }

        var rules = DashboardAccessRules.For(protection, settings);
        var permission = rules.AnonymousGrant;

        // Another host name may be an attacker's, rebound in DNS to this host: the browser then counts the attacker's
        // page as same-origin, so the cross-site check below passes it. Anonymous operate holds at loopback names only.
        var rebindable = permission == DashboardPermission.Operate && !IsLoopbackHost(context.Request.Host);
        if (rebindable)
        {
            permission = DashboardPermission.View;
        }
        AuthorizationPolicy? requirement = null;
        PolicyAuthorizationResult? failed = null;

        // Evaluated here as well as by the authorization middleware, which AllowAnonymous() skips and which may not be
        // in the pipeline for a fallback policy: a permission is only granted for a requirement this check saw pass.
        if (rules.HasRequirement)
        {
            var services = context.RequestServices;
            requirement = await RequirementAsync(context.GetEndpoint()!, rules, services).ConfigureAwait(false);
            var evaluator = services.GetRequiredService<IPolicyEvaluator>();
            var authenticated = await evaluator.AuthenticateAsync(requirement, context).ConfigureAwait(false);
            var result = await evaluator.AuthorizeAsync(requirement, authenticated, context, context).ConfigureAwait(false);
            if (result.Succeeded && !IsAuthenticated(context.User))
            {
                // A policy that passes anonymous requests (on the client's address, say) still grants only the
                // anonymous grant: operate needs a principal to attribute the action to. Signing in may grant more.
                failed = PolicyAuthorizationResult.Challenge();
            }
            else if (result.Succeeded)
            {
                // The host's fallback policy protects every endpoint, often only by requiring a signed-in user, so it
                // is no choice of who may operate the dashboard.
                var granted = rules.UsesFallbackPolicy
                    ? DashboardPermission.View
                    : await GrantedAsync(context, settings).ConfigureAwait(false);
                permission = granted > permission ? granted : permission;
            }
            else
            {
                failed = result;
            }
        }

        if (permission < needs)
        {
            if (failed is not null && requirement is not null)
            {
                // Signing in may grant the permission, so the scheme challenges or forbids as on any endpoint.
                LogRefused(context, failed.Challenged ? StatusCodes.Status401Unauthorized : StatusCodes.Status403Forbidden,
                    "the request is not authenticated, or does not pass the dashboard's authorization requirement");
                var handler = context.RequestServices.GetRequiredService<IAuthorizationMiddlewareResultHandler>();

                // Not the endpoint: a custom handler that calls next on a failure must still not reach it.
                await handler.HandleAsync(
                    c => RefuseAsync(c, "The request does not pass the dashboard's authorization requirement."),
                    context,
                    requirement,
                    failed).ConfigureAwait(false);
                return;
            }

            await RefuseAsync(context, permission == DashboardPermission.None ? "This request has no permission to use the dashboard."
                : rebindable ? AnonymousOperateAtLoopbackOnly
                : $"This request has {permission.ToText()} permission; this needs {needs.ToText()}.").ConfigureAwait(false);
            return;
        }

        if (needs == DashboardPermission.Operate && FindCrossSiteProblem(context.Request) is { } crossSite)
        {
            LogRefused(context, crossSite.StatusCode, crossSite.Reason);
            await DashboardResponses.ProblemAsync(context, crossSite.StatusCode, crossSite.Reason).ConfigureAwait(false);
            return;
        }

        var identity = context.User.Identities.FirstOrDefault(i => i.IsAuthenticated);
        var principal = identity is not null ? PrincipalName(identity)
            : rules.AnonymousGrant == DashboardPermission.Operate ? AnonymousName
            : null;

        context.Features.Set(new DashboardAccess(permission, principal, identity is not null, settings.ReadOnly));
        await next(context).ConfigureAwait(false);
    }

    /// <summary>
    /// Why an operate request may have been sent by another site, which the cookies of a signed-in operator would
    /// otherwise authorize. The browser sets Sec-Fetch-Site itself, so it holds behind any proxy or path base. A JSON
    /// body is the rest of the defence: an HTML form cannot send one, and another origin's script can only after a CORS
    /// preflight the host would have to allow. A script with an API key sends neither header and is not refused.
    /// </summary>
    private static (int StatusCode, string Reason)? FindCrossSiteProblem(HttpRequest request)
    {
        var site = request.Headers[SecFetchSite];
        if (site.Count > 0 && !(site.Count == 1 && site[0] is "same-origin" or "none"))
        {
            return (StatusCodes.Status403Forbidden, "The dashboard refuses operate actions sent from another site.");
        }

        return MediaTypeHeaderValue.TryParse(request.ContentType, out var contentType)
            && contentType.MediaType.Equals(JsonMediaType, StringComparison.OrdinalIgnoreCase)
                ? null
                : (StatusCodes.Status415UnsupportedMediaType, "The dashboard's actions take a JSON body: send it with Content-Type: application/json.");
    }

    // The name the browser asked for, after the forwarded-headers middleware: localhost and its subdomains, which
    // browsers resolve to loopback themselves, or a loopback address.
    private static bool IsLoopbackHost(HostString host) =>
        host.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || host.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(host.Host, out var address) && IPAddress.IsLoopback(address));

    // As DenyAnonymousAuthorizationRequirement decides it: any authenticated identity counts.
    private static bool IsAuthenticated(ClaimsPrincipal user) => user.Identities.Any(i => i.IsAuthenticated);

    // A JWT or OIDC identity often carries no name claim, only a subject; actions still need an author, and one that
    // is not "anonymous".
    private static string PrincipalName(ClaimsIdentity identity) =>
        identity.Name
        ?? identity.FindFirst(ClaimTypes.NameIdentifier)?.Value
        ?? identity.FindFirst("sub")?.Value
        ?? UnnamedName;

    private static async Task<AuthorizationPolicy> RequirementAsync(Endpoint endpoint, DashboardAccessRules rules, IServiceProvider services)
    {
        var provider = services.GetRequiredService<IAuthorizationPolicyProvider>();
        if (rules.UsesFallbackPolicy)
        {
            return await provider.GetFallbackPolicyAsync().ConfigureAwait(false)
                ?? throw new InvalidOperationException("The host's fallback authorization policy was removed after the dashboard was checked.");
        }

        var metadata = endpoint.Metadata;
        var policies = metadata.GetOrderedMetadata<AuthorizationPolicy>().ToList();
        var requirements = metadata.GetOrderedMetadata<IAuthorizationRequirementData>().SelectMany(d => d.GetRequirements()).ToList();
        if (requirements.Count > 0)
        {
            policies.Add(new AuthorizationPolicyBuilder().AddRequirements([.. requirements]).Build());
        }

        return await AuthorizationPolicy.CombineAsync(provider, metadata.GetOrderedMetadata<IAuthorizeData>(), policies).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"The authorization requirement of {endpoint.DisplayName} combines to no policy.");
    }

    /// <summary>
    /// The level a principal that passed the requirement has: operate where no policy, role or claim decides it, else
    /// the highest level that any of them gives (none, so 403, where none accepts it).
    /// </summary>
    private static async Task<DashboardPermission> GrantedAsync(HttpContext context, DashboardSettings settings)
    {
        if (!settings.DecidesLevels)
        {
            return DashboardPermission.Operate;
        }

        return await GivesAsync(context, settings, DashboardPermission.Operate).ConfigureAwait(false) ? DashboardPermission.Operate
            : await GivesAsync(context, settings, DashboardPermission.View).ConfigureAwait(false) ? DashboardPermission.View
            : DashboardPermission.None;
    }

    private static async Task<bool> GivesAsync(HttpContext context, DashboardSettings settings, DashboardPermission level)
    {
        if (settings.Policies is { } policies)
        {
            var name = level == DashboardPermission.Operate ? policies.Operate : policies.View;
            if (await PassesPolicyAsync(context, await NamedPolicyAsync(context, name).ConfigureAwait(false)).ConfigureAwait(false))
            {
                return true;
            }
        }

        foreach (var grant in settings.Grants)
        {
            if (grant.Level == level && await PassesPolicyAsync(context, grant.Policy).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<AuthorizationPolicy> NamedPolicyAsync(HttpContext context, string name) =>
        await context.RequestServices.GetRequiredService<IAuthorizationPolicyProvider>().GetPolicyAsync(name).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"The authorization policy \"{name}\" was removed after the dashboard was checked.");

    /// <summary>
    /// Judges a policy as the authorization middleware would on its own endpoint: against the principal of the policy's
    /// authentication schemes where it names any, not the one the default scheme or the requirement produced.
    /// </summary>
    private static async Task<bool> PassesPolicyAsync(HttpContext context, AuthorizationPolicy policy)
    {
        var evaluator = context.RequestServices.GetRequiredService<IPolicyEvaluator>();

        // The evaluator replaces context.User with the policy's own principal; the endpoint keeps the requirement's.
        var user = context.User;
        try
        {
            var authenticated = await evaluator.AuthenticateAsync(policy, context).ConfigureAwait(false);
            return (await evaluator.AuthorizeAsync(policy, authenticated, context, context).ConfigureAwait(false)).Succeeded;
        }
        finally
        {
            context.User = user;
        }
    }

    private Task RefuseAsync(HttpContext context, string reason)
    {
        LogRefused(context, StatusCodes.Status403Forbidden, reason);
        return DashboardResponses.ProblemAsync(context, StatusCodes.Status403Forbidden, reason);
    }

    private void LogRefused(HttpContext context, int statusCode, string reason)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            DashboardLog.RequestRefused(_logger, context.Request.Method, context.Request.Path.Value ?? string.Empty, statusCode, reason);
        }
    }
}
