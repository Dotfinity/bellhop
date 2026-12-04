using System.Runtime.CompilerServices;
using Bellhop.Dashboard.JobLinks;
using Bellhop.Dashboard.Security;
using Bellhop.Http;
using Bellhop.Jobs;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Dashboard.Endpoints;

/// <summary>
/// Configures every endpoint of a mapped Bellhop dashboard: its pages, its JSON API and its assets. RequireAuthorization,
/// AllowAnonymous, RequireHost and the other endpoint conventions work on it as on any endpoint.
/// </summary>
/// <remarks>
/// Outside Development the host does not start unless the dashboard has an authorization requirement, such as
/// RequireAuthorization or <see cref="RequireBasicAuth()"/>, or AllowAnonymous() was called. A signed-in request that passes the requirement has operate permission, unless
/// <see cref="RequirePermissionPolicies"/>, <see cref="RequireRole"/> or <see cref="RequireClaim(DashboardPermission, string, string[])"/> grant the levels:
/// then the request has the highest level any of them gives it, and none (403) where none does. The requirement, with
/// any RequireAuthorization policies, must still pass, as on any endpoint. A request that is not signed in gets no more
/// than anonymous requests do, even where the requirement lets it through. The host's fallback
/// authorization policy protects a dashboard with no requirement of its own, but grants view only. AllowAnonymous() lets
/// anonymous requests view the dashboard, never operate; in Development a dashboard with no requirement is open to
/// anonymous requests with operate permission. Configure the dashboard before the host starts.
/// </remarks>
public sealed class BellhopDashboardConventionBuilder : IEndpointConventionBuilder
{
    /// <summary>The longest text a job link may have, in characters (<see cref="AddJobLink{TJob}"/>).</summary>
    public const int MaxLinkTextLength = 100;

    /// <summary>The longest path a launch editor's module may have, in characters (<see cref="AddLaunchEditor{TJob}"/>).</summary>
    public const int MaxLaunchEditorPathLength = 2048;

    internal BellhopDashboardConventionBuilder(MappedDashboard dashboard)
    {
        Dashboard = dashboard;
    }

    internal MappedDashboard Dashboard { get; }

    /// <inheritdoc/>
    public void Add(Action<EndpointBuilder> convention)
    {
        ArgumentNullException.ThrowIfNull(convention);
        Dashboard.Endpoints.AddConvention(convention);
    }

    /// <inheritdoc/>
    public void Finally(Action<EndpointBuilder> finallyConvention)
    {
        ArgumentNullException.ThrowIfNull(finallyConvention);
        Dashboard.Endpoints.AddFinallyConvention(finallyConvention);
    }

    /// <summary>Refuses every operate action, whatever the caller's permissions; pages and reads are served as before.</summary>
    /// <returns>This builder.</returns>
    public BellhopDashboardConventionBuilder ReadOnly()
    {
        Dashboard.SetReadOnly();
        return this;
    }

    /// <summary>
    /// Grants view and operate by separate authorization policies: a principal that satisfies the operate policy has
    /// operate, which includes view; one that satisfies only the view policy has view; one that satisfies neither is
    /// refused with 403. It also requires an authenticated user, as RequireAuthorization() does, so an anonymous
    /// request gets the authentication scheme's challenge.
    /// </summary>
    /// <param name="viewPolicy">The name of the policy that grants view.</param>
    /// <param name="operatePolicy">The name of the policy that grants operate.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">The policies were already set. A policy that is not registered fails the host's start.</exception>
    public BellhopDashboardConventionBuilder RequirePermissionPolicies(string viewPolicy, string operatePolicy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(viewPolicy);
        ArgumentException.ThrowIfNullOrWhiteSpace(operatePolicy);
        Dashboard.SetPolicies(new PermissionPolicies(viewPolicy, operatePolicy));
        return this.RequireAuthorization();
    }

    /// <summary>
    /// Lets scripts and the CLI authenticate with API keys that an operator creates on this dashboard, sent in the
    /// <c>Bellhop-Api-Key</c> request header. A request with an active key whose expiry has not passed has the key's
    /// scope, view or operate, as the principal "apikey:" followed by the key's name; any other key is refused with 401,
    /// and refused keys are never counted or locked out. A key never creates or revokes a key. Calling it again changes
    /// nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It adds a way in and closes nothing: it is not an authorization requirement, so it does not protect the pages.
    /// Requests without a key keep what the dashboard grants them, and outside Development the host still does not start
    /// without an authorization requirement or AllowAnonymous(). Without this call, a request that presents a key is
    /// refused with 401.
    /// </para>
    /// <para>
    /// A key authenticates only on the dashboard it was created on, identified by its path: another dashboard over the
    /// same store refuses it with 401, and neither lists nor revokes it, so each dashboard's operators decide which keys
    /// they trust. A key's name is still unique across every dashboard of the store's namespace. A read-only dashboard
    /// refuses every operate action, whatever a key's scope.
    /// </para>
    /// <para>
    /// So that a script with only its key gets past the host's authorization middleware, the dashboard's endpoints then
    /// carry <see cref="Microsoft.AspNetCore.Authorization.IAllowAnonymous"/>: the middleware skips them, and the
    /// dashboard's own check enforces each endpoint's authorization requirement instead, for every request without a
    /// key. A middleware of the host's own that skips endpoints carrying IAllowAnonymous skips the dashboard too.
    /// </para>
    /// </remarks>
    /// <example><c>app.MapBellhopDashboard("/jobs").RequireAuthorization("Operators").RequireApiKey()</c></example>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">
    /// The host has started, or the dashboard's path cannot be kept with a key: longer than
    /// <see cref="Bellhop.Storage.NewApiKey.MaxDashboardLength"/> characters, or holding a NUL character or an unpaired
    /// surrogate.
    /// </exception>
    public BellhopDashboardConventionBuilder RequireApiKey()
    {
        Dashboard.AcceptApiKeys();
        return this;
    }

    /// <summary>
    /// Protects the dashboard with basic authentication against users kept in configuration, under
    /// <see cref="DashboardBasicAuthOptions.SectionName"/>: a request that signs in with a configured user's name and
    /// password has that user's permission, view unless the user is given operate, as the principal of the user's name.
    /// It suits a team without an identity provider.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each user's password is kept as a salted PBKDF2-HMAC-SHA256 hash with at least 600,000 iterations, made by
    /// <see cref="DashboardPasswordHash.Create"/>; a plain-text password, or a hash of any other kind, fails the host's
    /// start with a message that names the user and says how to make the hash. So do a missing user, a user without a
    /// valid name or permission, and settings out of bounds.
    /// </para>
    /// <para>
    /// After <see cref="DashboardBasicAuthOptions.MaxFailedLogins"/> failed sign-ins within
    /// <see cref="DashboardBasicAuthOptions.LoginLockoutWindow"/> (5 within 15 minutes by default), for one user name or
    /// from one client address, that name or address is locked out of basic authentication for the window, even with the
    /// right password. Failures are counted in memory on each node. A request that does not sign in is refused with 401 and
    /// a Basic challenge, the same for a missing, wrong or locked-out sign-in, so a browser asks for the name and password
    /// again. Basic authentication sends the password with every request: serve the dashboard over HTTPS only.
    /// </para>
    /// <para>
    /// It is the dashboard's authorization requirement: outside Development the host starts with it, and in Development it
    /// does not open the dashboard to anonymous requests. It cannot be combined with RequireAuthorization,
    /// <see cref="RequirePermissionPolicies"/>, <see cref="RequireRole"/> or RequireClaim, whose requirement the host would
    /// judge instead: the host's start fails. AllowAnonymous() still lets requests without a sign-in view the dashboard,
    /// never operate. With <see cref="RequireApiKey"/>, a request with an API key is judged by the key alone, and keys are
    /// never locked out. Every dashboard endpoint then carries
    /// <see cref="Microsoft.AspNetCore.Authorization.IAllowAnonymous"/>, so the host's authorization middleware and its
    /// fallback policy leave every request to the dashboard's own check.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// // appsettings.json: "Bellhop": { "Dashboard": { "BasicAuth": { "Users": [
    /// //   { "Name": "alice", "PasswordHash": "$pbkdf2-sha256$i=600000$...", "Permission": "Operate" } ] } } }
    /// app.MapBellhopDashboard("/jobs").RequireBasicAuth();
    /// </code>
    /// </example>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">It was already called on this dashboard, or the host has started.</exception>
    public BellhopDashboardConventionBuilder RequireBasicAuth() => RequireBasicAuth(static _ => { });

    /// <summary>
    /// Protects the dashboard with basic authentication, as <see cref="RequireBasicAuth()"/> does, with options that
    /// <paramref name="configure"/> may change after they are read from configuration.
    /// </summary>
    /// <param name="configure">Changes the options read from configuration; it runs while the node starts.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is null.</exception>
    /// <exception cref="InvalidOperationException">It was already called on this dashboard, or the host has started.</exception>
    public BellhopDashboardConventionBuilder RequireBasicAuth(Action<DashboardBasicAuthOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        Dashboard.RequireBasicAuth(configure);
        return this;
    }

    /// <summary>
    /// Grants <paramref name="permission"/> to signed-in principals in any of <paramref name="roles"/>, matched as
    /// ASP.NET Core's RequireRole matches them: each role whole and case-sensitive. Call it once per level, or more.
    /// Unlike the calls on an authorization policy, the calls add up: a principal needs any one of the roles and claims
    /// they name, not all of them, and has the highest level among those it holds (operate includes view). A rule that
    /// needs a role and a claim together is a policy, given to <see cref="RequirePermissionPolicies"/>. A signed-in
    /// principal with none of them is refused with 403, or has what anonymous requests have where AllowAnonymous() was
    /// called. It also requires an authenticated user, as RequireAuthorization() does, so an anonymous request gets the
    /// authentication scheme's challenge. Next to RequireAuthorization(policy), every request must still pass that
    /// policy, which then grants no level of its own: a dashboard whose grants give only view lets nobody operate.
    /// </summary>
    /// <example><c>.RequireRole(DashboardPermission.View, "Support").RequireRole(DashboardPermission.Operate, "Admins")</c></example>
    /// <param name="permission">View or operate.</param>
    /// <param name="roles">The roles that have it; at least one.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="permission"/> is not view or operate.</exception>
    /// <exception cref="ArgumentException"><paramref name="roles"/> is empty, or one of them is null or blank.</exception>
    public BellhopDashboardConventionBuilder RequireRole(DashboardPermission permission, params string[] roles)
    {
        ThrowIfNotALevel(permission);
        string[] copy = [.. ThrowIfEmpty(roles, "Give at least one role.")];
        ThrowIfAnyBlank(copy, nameof(roles));
        Dashboard.AddGrant(DashboardGrant.ForRoles(permission, copy));
        return this.RequireAuthorization();
    }

    /// <summary>
    /// Grants <paramref name="permission"/> to signed-in principals with a claim of <paramref name="claimType"/>, of any
    /// value. The type matches in any case, as ASP.NET Core's RequireClaim matches it. The grants of every RequireClaim
    /// and RequireRole call add up, as <see cref="RequireRole"/> describes.
    /// </summary>
    /// <param name="permission">View or operate.</param>
    /// <param name="claimType">The claim's type.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="permission"/> is not view or operate.</exception>
    /// <exception cref="ArgumentException"><paramref name="claimType"/> is null or blank.</exception>
    public BellhopDashboardConventionBuilder RequireClaim(DashboardPermission permission, string claimType)
    {
        ThrowIfNotALevel(permission);
        ArgumentException.ThrowIfNullOrWhiteSpace(claimType);
        Dashboard.AddGrant(DashboardGrant.ForClaim(permission, claimType, []));
        return this.RequireAuthorization();
    }

    /// <summary>
    /// Grants <paramref name="permission"/> to signed-in principals with a claim of <paramref name="claimType"/> whose
    /// value is one of <paramref name="allowedValues"/>, matched as ASP.NET Core's RequireClaim matches them: the type in
    /// any case, the value case-sensitive. The grants of every RequireClaim and RequireRole call add up, as
    /// <see cref="RequireRole"/> describes.
    /// </summary>
    /// <example><c>.RequireClaim(DashboardPermission.Operate, "scope", "jobs.operate")</c></example>
    /// <param name="permission">View or operate.</param>
    /// <param name="claimType">The claim's type.</param>
    /// <param name="allowedValues">
    /// The values that grant it; at least one. An empty list, such as a configuration section that is missing, throws
    /// rather than granting the level to any value; the overload without values does that.
    /// </param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="permission"/> is not view or operate.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="claimType"/> is null or blank, or <paramref name="allowedValues"/> is empty or has a null or blank value.
    /// </exception>
    public BellhopDashboardConventionBuilder RequireClaim(DashboardPermission permission, string claimType, params string[] allowedValues)
    {
        ThrowIfNotALevel(permission);
        ArgumentException.ThrowIfNullOrWhiteSpace(claimType);
        string[] copy = [.. ThrowIfEmpty(allowedValues, "Give at least one value, or call RequireClaim(permission, claimType) to accept any value.")];
        ThrowIfAnyBlank(copy, nameof(allowedValues));
        Dashboard.AddGrant(DashboardGrant.ForClaim(permission, claimType, copy));
        return this.RequireAuthorization();
    }

    /// <summary>
    /// Shows a link on the page of each job of type <typeparamref name="TJob"/>, to a page of the application's own: for
    /// an order job, the order. The link has <paramref name="text"/> as its text, and goes to the URL
    /// <paramref name="url"/> computes from the job, read from its stored payload each time its page is opened, so two
    /// jobs can link to different places. A job stored under the type's name or one of its aliases gets the link.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The page shows no link where <paramref name="url"/> returns null. It shows none either, and logs why, where the
    /// payload cannot be read or <paramref name="url"/> throws (DashboardJobLinkFailed, 3017), or where the URL is not an
    /// absolute http or https URL, depends on a [Sensitive] member of the job's payload, or contains text equal to the
    /// value of one (DashboardJobLinkRefused, 3018, which never quotes the URL). The page still shows the rest of the
    /// job. Each is logged as a warning the first time for the job type and cause, and again at most once a minute, at
    /// Debug in between, as a link is computed on every view of a job's page.
    /// </para>
    /// <para>
    /// For a job type with [Sensitive] members, <paramref name="url"/> is called twice: with the job as stored, and with
    /// the job read from its payload without those members, which then have their defaults, null even where the type
    /// does not allow it. The link is shown only when both give the same URL, so a URL computed from a [Sensitive] value,
    /// in any encoding, is never shown. This fails closed: a function that reads a [Sensitive] member for anything, even
    /// its length in a guard, and so throws or returns another URL without it, shows no link, and neither does one whose
    /// URL varies from call to call, such as with a nonce or a timestamp. Side effects of the function run twice. Where
    /// it throws, DashboardJobLinkFailed logs only the exception's type, as its message could quote a [Sensitive] value;
    /// for other types it logs the exception. Compute the URL from members that are not [Sensitive], the same way on
    /// every call, and without side effects.
    /// </para>
    /// <para>
    /// The URL is also searched for the text of each [Sensitive] value, and refused where it holds one: a short value,
    /// such as a two-digit number, can appear in a URL computed only from other members, whose link is then not shown.
    /// Where the function branches on a [Sensitive] member, whether a link shows can tell a viewer whether that member
    /// holds its default.
    /// </para>
    /// <para>
    /// Lists show no links: they read no payloads. The built-in HTTP job gets none. The node that serves the dashboard reads the
    /// payload, so it must register <typeparamref name="TJob"/> with AddBellhop, also where it runs no worker.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// app.MapBellhopDashboard("/jobs")
    ///     .RequireAuthorization("Operators")
    ///     .AddJobLink&lt;OrderJob&gt;("Open the order", job => new Uri($"https://shop.example/orders/{job.OrderId}"));
    /// </code>
    /// </example>
    /// <typeparam name="TJob">A job type registered on this node with AddBellhop.</typeparam>
    /// <param name="text">The link's text, shown as it is given: not blank, at most <see cref="MaxLinkTextLength"/> characters.</param>
    /// <param name="url">Computes the URL of a job's link; null for no link.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="text"/> or <paramref name="url"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="text"/> is blank or longer than <see cref="MaxLinkTextLength"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// <typeparamref name="TJob"/> is not a job type registered on this node, or is the built-in HTTP job, it already has a
    /// link on this dashboard, or the host has started.
    /// </exception>
    public BellhopDashboardConventionBuilder AddJobLink<TJob>(string text, Func<TJob, Uri?> url)
        where TJob : notnull
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        ArgumentNullException.ThrowIfNull(url);
        if (text.Length > MaxLinkTextLength)
        {
            throw new ArgumentException($"A job link's text has at most {MaxLinkTextLength} characters; this one has {text.Length}.", nameof(text));
        }

        if (Dashboard.Services.GetService<JobRegistry>() is not { } registry || !registry.TryGet(typeof(TJob), out var registration))
        {
            throw new InvalidOperationException(
                $"The job type {typeof(TJob).FullName} is not registered on this node, so the Bellhop dashboard at " +
                $"{DashboardPath.Display(Dashboard.Path)} cannot read its jobs to link them. Register it with " +
                $"AddBellhop(bellhop => bellhop.AddJob<{typeof(TJob).Name}, ...>()), also on a node that runs no worker.");
        }

        if (registration.Name == HttpRequestJob.JobName)
        {
            throw new InvalidOperationException(
                $"{typeof(TJob).FullName} is the built-in HTTP job, which gets no job link: its payload is a request, " +
                "masked on its own terms, not a job of the application's.");
        }

        Dashboard.AddJobLink(new JobLinkRegistration(typeof(TJob), text, job => url((TJob)job)));
        return this;
    }

    /// <summary>
    /// Shows the launch page's form for <typeparamref name="TJob"/> with an editor of the application's own instead of
    /// the form generated from its payload: a JavaScript module the host serves on the dashboard's origin at
    /// <paramref name="modulePath"/>. Every other job type keeps the generated form.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The page imports the module and calls its default export, <c>mount(element, context)</c>, with the element to render
    /// into and a context of <c>jobName</c>, <c>schema</c> (the payload's JSON schema, or null), <c>value</c> (the payload
    /// so far), <c>setValue(value)</c>, which the editor calls with the payload whenever it changes, and <c>disabled</c>,
    /// true when the request may not launch. <c>mount</c> may return a function the page calls to clean up when the form
    /// goes. Where the module cannot be loaded, the page says so and shows the generated form.
    /// </para>
    /// <para>
    /// The payload the editor gives is launched through the same JSON API as the generated form's, so the server reads it
    /// as <typeparamref name="TJob"/> and applies its DataAnnotations and every other rule just the same. The module runs
    /// with the page's rights, as the operator, under the dashboard's content security policy, which allows scripts from
    /// the dashboard's own origin only: serve it from the application, on the same host, never from a path a user can
    /// write to.
    /// </para>
    /// </remarks>
    /// <example><c>app.MapBellhopDashboard("/jobs").RequireAuthorization("Operators").AddLaunchEditor&lt;SendReport&gt;("/js/send-report-editor.js")</c></example>
    /// <typeparam name="TJob">A job type registered on this node with AddBellhop.</typeparam>
    /// <param name="modulePath">
    /// The module's path on the dashboard's origin: starting with "/", but not "//" or "/\", with no white space or control
    /// character, at most <see cref="MaxLaunchEditorPathLength"/> characters. A query string is kept.
    /// </param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="modulePath"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="modulePath"/> is not such a path.</exception>
    /// <exception cref="InvalidOperationException">
    /// <typeparamref name="TJob"/> is not a job type registered on this node, it already has a launch editor on this
    /// dashboard, or the host has started.
    /// </exception>
    public BellhopDashboardConventionBuilder AddLaunchEditor<TJob>(string modulePath)
        where TJob : notnull
    {
        ArgumentNullException.ThrowIfNull(modulePath);
        if (FindModulePathProblem(modulePath) is { } problem)
        {
            throw new ArgumentException($"A launch editor's module path is a path on the dashboard's origin. {problem}", nameof(modulePath));
        }

        if (Dashboard.Services.GetService<JobRegistry>() is not { } registry || !registry.TryGet(typeof(TJob), out _))
        {
            throw new InvalidOperationException(
                $"The job type {typeof(TJob).FullName} is not registered on this node, so the Bellhop dashboard at " +
                $"{DashboardPath.Display(Dashboard.Path)} does not offer it for launch. Register it with " +
                $"AddBellhop(bellhop => bellhop.AddJob<{typeof(TJob).Name}, ...>()), also on a node that runs no worker.");
        }

        Dashboard.AddLaunchEditor(typeof(TJob), modulePath);
        return this;
    }

    // Same-origin only: "//host" and "/\host" are read by browsers as another host, and the page imports the path as given.
    private static string? FindModulePathProblem(string path) =>
        path.Length is 0 or > MaxLaunchEditorPathLength ? $"It has 1 to {MaxLaunchEditorPathLength} characters."
        : path[0] != '/' || path.StartsWith("//", StringComparison.Ordinal) || path.StartsWith("/\\", StringComparison.Ordinal)
            ? "It starts with \"/\", but not with \"//\" or \"/\\\", such as /js/editor.js."
        : path.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ? "It has no white space or control character."
        : null;

    private static void ThrowIfNotALevel(DashboardPermission permission)
    {
        if (permission is not (DashboardPermission.View or DashboardPermission.Operate))
        {
            throw new ArgumentOutOfRangeException(nameof(permission), permission, "Grant view or operate.");
        }
    }

    private static string[] ThrowIfEmpty(string[] values, string message, [CallerArgumentExpression(nameof(values))] string? paramName = null)
    {
        ArgumentNullException.ThrowIfNull(values, paramName);
        return values.Length == 0 ? throw new ArgumentException(message, paramName) : values;
    }

    private static void ThrowIfAnyBlank(string[] values, string paramName)
    {
        if (values.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("A null or blank value matches no principal; remove it.", paramName);
        }
    }
}
