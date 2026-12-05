using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Security.Claims;
using Bellhop.Dashboard.Actions;
using Bellhop.Dashboard.JobLinks;
using Bellhop.Dashboard.Security;
using Bellhop.Hosting;
using Bellhop.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Bellhop.Dashboard.Endpoints;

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

    public const string ReadOnlyRefusal = "The dashboard is read-only: every operate action is refused.";

    public const string ApiKeysNotAccepted =
        "This dashboard does not accept API keys, so the request's Bellhop-Api-Key header was refused; RequireApiKey() " +
        "on the dashboard's mapping lets scripts authenticate with keys created on the dashboard.";

    public const string ApiKeyNotInForm =
        "The request's Bellhop-Api-Key header does not hold one API key in the form the dashboard creates: bellhop_ " +
        "followed by 64 lowercase hexadecimal digits.";

    // One text for every refused key, so an answer never tells which keys exist, or on which dashboard; the Debug log
    // says why.
    public const string ApiKeyNotValid = "The API key is not valid: it is unknown, revoked or expired.";

    private const string _apiKeyPrincipalPrefix = "apikey:";
    private const string _anonymousName = "anonymous";
    private const string _unnamedName = "unnamed";
    private const string _secFetchSite = "Sec-Fetch-Site";
    private const string _jsonMediaType = "application/json";

    private readonly IServiceProvider _services;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private readonly List<DashboardGrant> _grants = [];
    private readonly Dictionary<Type, JobLinkRegistration> _jobLinks = [];
    private readonly Dictionary<Type, string> _launchEditors = [];
    private bool _readOnly;
    private bool _apiKeys;
    private PermissionPolicies? _policies;
    private Action<DashboardBasicAuthOptions>? _basicAuth;
    private DashboardSettings? _settings;
    private List<DashboardAccessRules> _rules = [];
    private volatile DashboardSettings? _open;

    public MappedDashboard(string path, IServiceProvider services, PasswordCheckSlots checkSlots)
    {
        Path = path;
        CheckSlots = checkSlots;
        _services = services;
        _logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(LogCategory);
        _time = services.GetRequiredService<TimeProvider>();
        Reads = new DashboardStoreReads(
            path,
            services.GetRequiredService<NodeStore>(),
            _time,
            _logger,
            services.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None);
        Endpoints = new DashboardEndpointDataSource(path, Guard);
    }

    /// <summary>The route prefix: "/jobs", or "" at the root.</summary>
    public string Path { get; }

    public DashboardEndpointDataSource Endpoints { get; }

    /// <summary>
    /// How this dashboard reads the store, for its JSON API and for the API key lookups of its access check, which so
    /// share one failure streak.
    /// </summary>
    public DashboardStoreReads Reads { get; }

    /// <summary>The password checks basic authentication may run at once, shared by every dashboard of the host.</summary>
    public PasswordCheckSlots CheckSlots { get; }

    /// <summary>The application's services.</summary>
    public IServiceProvider Services => _services;

    /// <summary>Whether RequireApiKey() was called; read once the dashboard is open.</summary>
    public bool AcceptsApiKeys => _open?.ApiKeys == true;

    public void SetReadOnly() => Configure(() => _readOnly = true);

    // Calling it again changes nothing. A key's record keeps the path of the dashboard it is created on, so a path no store
    // can keep is refused here rather than at every create.
    public void AcceptApiKeys() => Configure(() =>
    {
        var display = DashboardPath.Display(Path);
        if (NewApiKey.FindDashboardProblem(display) is { } problem)
        {
            throw new InvalidOperationException(
                $"The Bellhop dashboard at {display} cannot accept API keys: a key keeps the path of the dashboard it is created " +
                $"on, at most {NewApiKey.MaxDashboardLength} characters with no NUL character or unpaired surrogate. {problem}");
        }

        Endpoints.SkipHostAuthorization();
        _apiKeys = true;
    });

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

    // Every request then skips the host's authorization middleware, whose challenge would come before the dashboard's own.
    public void RequireBasicAuth(Action<DashboardBasicAuthOptions> configure) => Configure(() =>
    {
        if (_basicAuth is not null)
        {
            throw new InvalidOperationException(
                $"RequireBasicAuth was called twice on the Bellhop dashboard at {DashboardPath.Display(Path)}; call it once.");
        }

        Endpoints.SkipHostAuthorization();
        _basicAuth = configure;
    });

    public void AddJobLink(JobLinkRegistration link) => Configure(() =>
    {
        if (!_jobLinks.TryAdd(link.JobType, link))
        {
            throw new InvalidOperationException(
                $"AddJobLink was called twice for the job type {link.JobType.FullName} on the Bellhop dashboard at " +
                $"{DashboardPath.Display(Path)}; a job type has one link per dashboard.");
        }
    });

    public void AddLaunchEditor(Type jobType, string modulePath) => Configure(() =>
    {
        if (!_launchEditors.TryAdd(jobType, modulePath))
        {
            throw new InvalidOperationException(
                $"AddLaunchEditor was called twice for the job type {jobType.FullName} on the Bellhop dashboard at " +
                $"{DashboardPath.Display(Path)}; a job type has one launch editor per dashboard.");
        }
    });

    /// <summary>The path of the launch editor's module registered for <paramref name="jobType"/>; null when there is none.</summary>
    public string? LaunchEditor(Type jobType)
    {
        lock (_lock)
        {
            return _launchEditors.GetValueOrDefault(jobType);
        }
    }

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
        Action<DashboardBasicAuthOptions>? configureBasicAuth;
        lock (_lock)
        {
            settings = _settings = new DashboardSettings(
                isDevelopment, HasFallbackPolicy: false, _readOnly, _policies, [.. _grants], _apiKeys, BasicAuth: null);
            configureBasicAuth = _basicAuth;
        }

        var protections = Endpoints.Endpoints.Select(e => e.Metadata.GetRequiredMetadata<EndpointProtection>()).Distinct().ToList();

        // Checked with the checks that need no store, so a plain-text password stops the start before the store is contacted.
        if (configureBasicAuth is not null)
        {
            settings = settings with { BasicAuth = CreateBasicAuth(configureBasicAuth, protections, settings, display) };
        }

        var mayUseFallback = settings.BasicAuth is null && protections.Any(p => !p.HasRequirement && !p.AllowAnonymous);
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
                ".RequireAuthorization(\"YourPolicy\") or .RequireBasicAuth(), or call .AllowAnonymous() on it to let " +
                "anonymous requests view it, read-only." +
                (settings.ApiKeys
                    ? " API keys (RequireApiKey()) authenticate scripts but do not protect the pages, so the dashboard still needs one of these."
                    : string.Empty));
        }

        // Basic authentication is the dashboard's own check, which needs none of the host's authorization services.
        if ((rules.Any(r => r.HasRequirement) && settings.BasicAuth is null) || settings.Policies is not null)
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

        if (settings.BasicAuth is { OperatorCount: 0 } && !settings.ReadOnly)
        {
            DashboardLog.NoBasicAuthOperator(_logger, display);
        }

        if (rules.Any(r => r.UsesFallbackPolicy))
        {
            DashboardLog.ProtectedOnlyByFallbackPolicy(_logger, display);
        }

        if (rules.Any(r => r.AnonymousGrant == DashboardPermission.View))
        {
            var operators = !rules.Any(r => r.HasRequirement)
                ? "No request can operate; add an authorization requirement to let signed-in users operate."
                : Operators(settings) ?? (settings.BasicAuth is not null
                    ? "No request can operate: no basic-authentication user has operate permission."
                    : "No request can operate: none of the roles or claims given to the dashboard grants operate.");
            DashboardLog.OpenToAnonymousViewers(_logger, display, operators);
        }

        _open = settings;
    }

    /// <summary>Who can operate, for warning 3001; null where grants decide the levels and none gives operate.</summary>
    private static string? Operators(DashboardSettings settings)
    {
        if (settings.BasicAuth is { } basicAuth)
        {
            return basicAuth.OperatorCount > 0 ? "Basic-authentication users with operate permission can operate." : null;
        }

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

    /// <summary>
    /// Reads the basic-authentication options, from configuration then the code's action, and checks them with the
    /// dashboard's protection.
    /// </summary>
    private DashboardBasicAuth CreateBasicAuth(
        Action<DashboardBasicAuthOptions> configure, List<EndpointProtection> protections, DashboardSettings settings, string display)
    {
        if (protections.Any(p => p.HasRequirement) || settings.Policies is not null || settings.Grants.Count > 0)
        {
            throw new InvalidOperationException(
                $"The Bellhop dashboard at {display} requires basic authentication (RequireBasicAuth()) and also has an " +
                "authorization requirement of the host's (RequireAuthorization, RequirePermissionPolicies, RequireRole or " +
                "RequireClaim). Basic authentication is the dashboard's only authorization requirement where it is used: " +
                "remove one of them.");
        }

        var options = new DashboardBasicAuthOptions();
        _services.GetService<IConfiguration>()?.GetSection(DashboardBasicAuthOptions.SectionName).Bind(options);
        configure(options);
        return DashboardBasicAuth.Create(options, display, _time, _logger, CheckSlots);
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

        // A request that means to use a key is judged by it alone, also where keys are not accepted, so a script
        // with a key fails loudly rather than running as anonymous.
        if (context.Request.Headers.ContainsKey(ApiKeyText.HeaderName))
        {
            await GuardByApiKeyAsync(context, settings, next, needs).ConfigureAwait(false);
            return;
        }

        if (settings.BasicAuth is { } basicAuth)
        {
            await GuardByBasicAuthAsync(context, protection, settings, basicAuth, next, needs).ConfigureAwait(false);
            return;
        }

        var rules = DashboardAccessRules.For(protection, settings);

        // With API keys accepted, the endpoints' marker keeps the host's authorization middleware from challenging or
        // forbidding first, so where it would have, the requirement is judged before the read-only refusal.
        var readOnlyAfterRequirement = settings.ApiKeys && rules.HasRequirement && !protection.AllowAnonymous;
        if (needs == DashboardPermission.Operate && settings.ReadOnly && !readOnlyAfterRequirement)
        {
            await RefuseAsync(context, ReadOnlyRefusal).ConfigureAwait(false);
            return;
        }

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

        // Whether the requirement itself refused the request, as the host's authorization middleware would have.
        var requirementRefused = false;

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
                requirementRefused = true;
            }
        }

        // Reached only where the read-only refusal was deferred: it still answers every request the middleware would
        // have passed, an anonymous one that the requirement passes included, as without API keys.
        if (needs == DashboardPermission.Operate && settings.ReadOnly && !requirementRefused)
        {
            await RefuseAsync(context, ReadOnlyRefusal).ConfigureAwait(false);
            return;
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

        if (needs == DashboardPermission.Operate && await RefusedCrossSiteAsync(context).ConfigureAwait(false))
        {
            return;
        }

        var identity = context.User.Identities.FirstOrDefault(i => i.IsAuthenticated);
        var principal = identity is not null ? PrincipalName(identity)
            : rules.AnonymousGrant == DashboardPermission.Operate ? _anonymousName
            : null;

        context.Features.Set(new DashboardAccess(permission, principal, identity is not null, settings.ReadOnly, ByApiKey: false, ExpiresAt: null));
        await next(context).ConfigureAwait(false);
    }

    /// <summary>
    /// Judges a request that presents an API key by the key alone: its scope is the permission, whatever the endpoint's
    /// requirement, the anonymous grant or the host name would give, since a key adds a way in and closes nothing.
    /// Refused keys are not counted and never lock anything out: a key's 256 random bits are the defence.
    /// </summary>
    private async Task GuardByApiKeyAsync(HttpContext context, DashboardSettings settings, RequestDelegate next, DashboardPermission needs)
    {
        if (!settings.ApiKeys)
        {
            await RefuseUnauthenticatedAsync(context, ApiKeysNotAccepted, "the request presents an API key, and the dashboard does not accept API keys")
                .ConfigureAwait(false);
            return;
        }

        var presented = context.Request.Headers[ApiKeyText.HeaderName];
        if (presented.Count != 1 || presented[0] is not { } key || !ApiKeyText.IsKeyForm(key))
        {
            await RefuseUnauthenticatedAsync(context, ApiKeyNotInForm, "the request's API key header does not hold one key in the dashboard's form")
                .ConfigureAwait(false);
            return;
        }

        var hash = ApiKeyText.Hash(key);
        ApiKeyInfo? record = null;
        var looked = false;

        // Read for every request, never cached, so a revocation or an expiry holds for every request that starts after
        // it, on every node.
        await Reads.ServeAsync(context, async (store, ct) =>
        {
            record = await Reads.ReadAsync(c => store.FindApiKeyAsync(hash, c), ct).ConfigureAwait(false);
            looked = true;
        }).ConfigureAwait(false);
        if (!looked)
        {
            // The store could not be read, so ServeAsync answered 503; or the client went.
            return;
        }

        if (record is null)
        {
            await RefuseUnauthenticatedAsync(context, ApiKeyNotValid, "the API key is unknown").ConfigureAwait(false);
            return;
        }

        if (FindKeyRefusal(record, hash, DashboardPath.Display(Path), _time.GetUtcNow(), out var permission) is { } refusal)
        {
            await RefuseUnauthenticatedAsync(context, ApiKeyNotValid, refusal).ConfigureAwait(false);
            return;
        }

        if (needs == DashboardPermission.Operate && settings.ReadOnly)
        {
            await RefuseAsync(context, ReadOnlyRefusal).ConfigureAwait(false);
            return;
        }

        if (permission < needs)
        {
            await RefuseAsync(context, $"This API key has {permission.ToText()} scope; this needs {needs.ToText()}.").ConfigureAwait(false);
            return;
        }

        if (needs == DashboardPermission.Operate && await RefusedCrossSiteAsync(context).ConfigureAwait(false))
        {
            return;
        }

        context.Features.Set(new DashboardAccess(
            permission, _apiKeyPrincipalPrefix + record.Name, Authenticated: true, settings.ReadOnly, ByApiKey: true, record.ExpiresAt));
        await next(context).ConfigureAwait(false);
    }

    /// <summary>
    /// Judges a request without an API key by its Basic credentials: a configured user has the permission configured for
    /// it, as the principal of its name. A request that sends none has the anonymous grant, view where AllowAnonymous() was
    /// called. Every sign-in that is refused, for whatever cause, gets the same 401 and challenge.
    /// </summary>
    private async Task GuardByBasicAuthAsync(
        HttpContext context,
        EndpointProtection protection,
        DashboardSettings settings,
        DashboardBasicAuth basicAuth,
        RequestDelegate next,
        DashboardPermission needs)
    {
        var (user, presented, refusal) = await basicAuth.SignInAsync(context).ConfigureAwait(false);
        if (user is null)
        {
            var anonymous = DashboardAccessRules.For(protection, settings).AnonymousGrant;
            if (!presented && anonymous >= needs)
            {
                context.Features.Set(new DashboardAccess(
                    anonymous, Principal: null, Authenticated: false, settings.ReadOnly, ByApiKey: false, ExpiresAt: null));
                await next(context).ConfigureAwait(false);
                return;
            }

            context.Response.Headers.WWWAuthenticate = DashboardBasicAuth.Challenge;
            await RefuseUnauthenticatedAsync(context, DashboardBasicAuth.SignInRefused, refusal).ConfigureAwait(false);
            return;
        }

        if (needs == DashboardPermission.Operate && settings.ReadOnly)
        {
            await RefuseAsync(context, ReadOnlyRefusal).ConfigureAwait(false);
            return;
        }

        if (user.Permission < needs)
        {
            await RefuseAsync(context, $"This user has {user.Permission.ToText()} permission; this needs {needs.ToText()}.").ConfigureAwait(false);
            return;
        }

        // A browser sends Basic credentials with every request to the site, as it sends cookies.
        if (needs == DashboardPermission.Operate && await RefusedCrossSiteAsync(context).ConfigureAwait(false))
        {
            return;
        }

        context.Features.Set(new DashboardAccess(
            user.Permission, user.Name, Authenticated: true, settings.ReadOnly, ByApiKey: false, ExpiresAt: null));
        await next(context).ConfigureAwait(false);
    }

    /// <summary>
    /// Why the key whose record the store returned does not authenticate on the dashboard at <paramref name="dashboard"/>,
    /// for the Debug log only; null when it does, with its scope as <paramref name="permission"/>. A refused key is named:
    /// names are not secret.
    /// </summary>
    private static string? FindKeyRefusal(ApiKeyInfo record, string hash, string dashboard, DateTimeOffset now, out DashboardPermission permission)
    {
        permission = DashboardPermission.None;
        var name = DashboardActions.Quote(record.Name);
        if (!ApiKeyText.HashesMatch(record.KeyHash, hash))
        {
            return $"the store returned the API key {name}, whose hash is not the presented key's";
        }

        // A key belongs to the dashboard it was created on: the operators of another dashboard over the same store never
        // chose to trust it.
        if (!string.Equals(record.Dashboard, dashboard, StringComparison.Ordinal))
        {
            return $"the API key {name} was created on another dashboard";
        }

        if (record.State != ApiKeyState.Active)
        {
            return $"the API key {name} is {(record.State == ApiKeyState.Revoked ? "revoked" : "expired")}";
        }

        // Decided here from the expiry, so a key stops at that instant whether or not it was marked expired yet.
        if (record.ExpiresAt is { } expiresAt && now >= expiresAt)
        {
            return $"the API key {name} is past its expiry";
        }

        permission = record.Scope switch
        {
            ApiKeyScope.Operate => DashboardPermission.Operate,
            ApiKeyScope.View => DashboardPermission.View,
            _ => DashboardPermission.None,
        };
        return permission == DashboardPermission.None ? $"the API key {name} has a scope this dashboard does not know" : null;
    }

    private async Task<bool> RefusedCrossSiteAsync(HttpContext context)
    {
        if (FindCrossSiteProblem(context.Request) is not { } crossSite)
        {
            return false;
        }

        LogRefused(context, crossSite.StatusCode, crossSite.Reason);
        await DashboardResponses.ProblemAsync(context, crossSite.StatusCode, crossSite.Reason).ConfigureAwait(false);
        return true;
    }

    private Task RefuseUnauthenticatedAsync(HttpContext context, string detail, string reason)
    {
        LogRefused(context, StatusCodes.Status401Unauthorized, reason);
        return DashboardResponses.ProblemAsync(context, StatusCodes.Status401Unauthorized, detail);
    }

    /// <summary>
    /// Why an operate request may have been sent by another site, which the cookies of a signed-in operator would
    /// otherwise authorize. The browser sets Sec-Fetch-Site itself, so it holds behind any proxy or path base. A JSON
    /// body is the rest of the defence: an HTML form cannot send one, and another origin's script can only after a CORS
    /// preflight the host would have to allow. A script with an API key sends neither header and is not refused.
    /// </summary>
    private static (int StatusCode, string Reason)? FindCrossSiteProblem(HttpRequest request)
    {
        var site = request.Headers[_secFetchSite];
        if (site.Count > 0 && !(site.Count == 1 && site[0] is "same-origin" or "none"))
        {
            return (StatusCodes.Status403Forbidden, "The dashboard refuses operate actions sent from another site.");
        }

        return MediaTypeHeaderValue.TryParse(request.ContentType, out var contentType)
            && contentType.MediaType.Equals(_jsonMediaType, StringComparison.OrdinalIgnoreCase)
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
        ?? _unnamedName;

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
