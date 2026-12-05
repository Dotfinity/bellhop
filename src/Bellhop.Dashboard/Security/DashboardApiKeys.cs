using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Bellhop.Dashboard.Actions;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.Views;
using Bellhop.Storage;
using Microsoft.AspNetCore.Http;

namespace Bellhop.Dashboard.Security;

/// <summary>
/// The JSON API's dashboard API keys: the list, read from the store as <see cref="DashboardStoreReads"/> says, and the
/// create and revoke actions. The create answer is the only one that ever holds a key; the store keeps only its hash,
/// and no answer or log entry holds that either. A key belongs to the dashboard it was created on: the list and the
/// revocation see only this dashboard's keys, as a key authenticates only here.
/// </summary>
internal sealed class DashboardApiKeys(MappedDashboard dashboard, DashboardStoreReads reads, DashboardActions actions, TimeProvider time)
{
    /// <summary>The most keys one page of the list holds.</summary>
    public const int PageSize = 100;

    /// <summary>Every query parameter the list read takes, as the OpenAPI document names them.</summary>
    public static readonly ImmutableArray<string> ListParameters = ["after"];

    /// <summary>The expiry value of a key that never expires.</summary>
    public const string NeverExpires = "never";

    /// <summary>The 403 detail for a request authenticated by an API key.</summary>
    public const string ByApiKey = "An API key cannot create or revoke API keys; an operator does that on the dashboard.";

    /// <summary>The 409 detail when the dashboard does not accept API keys.</summary>
    public const string NotAccepted = "This dashboard does not accept API keys, so none was created; call RequireApiKey() on it.";

    /// <summary>The 409 detail when the name is taken.</summary>
    public const string NameTaken =
        "An API key with this name exists, or existed: names are never reused, so a launch's \"apikey:<name>\" names one " +
        "key. Choose another name.";

    /// <summary>The 404 detail when no key has the name.</summary>
    public const string UnknownKey = "No API key with this name is stored, so nothing was changed.";

    /// <summary>ApiKeyDefaultExpiry: how long a key created without an expiry authenticates.</summary>
    public static readonly TimeSpan DefaultExpiry = TimeSpan.FromDays(90);

    private const string _createAction = "create API key";
    private const string _revokeAction = "revoke API key";

    // The target of a refusal made before the body, and so the key's name, is read.
    private const string _anyKey = "API keys";

    private static readonly ImmutableArray<string> _createProperties = ["name", "scope", "expiresAt"];
    private static readonly ImmutableArray<string> _nameOnly = ["name"];

    /// <summary>
    /// <c>GET {path}/api/keys</c>: a page of the keys created on this dashboard, in every state, ascending by name,
    /// without their hashes. Listed also where the dashboard does not accept keys, so old ones can still be revoked.
    /// </summary>
    public async Task WriteListAsync(HttpContext context)
    {
        if (FindPageProblem(context.Request.QueryString.Value, out var after) is { } problem)
        {
            await DashboardResponses.ProblemAsync(context, StatusCodes.Status400BadRequest, problem).ConfigureAwait(false);
            return;
        }

        await reads.ServeAsync(context, async (store, ct) =>
        {
            // Marked by whichever node serves the list, so a deployment without a worker lists them too. Whether a key
            // authenticates is decided from its expiry on every request, never from this mark.
            var now = time.GetUtcNow();
            await reads.ReadAsync(c => store.ExpireApiKeysAsync(now, c), ct).ConfigureAwait(false);

            // One more than the page holds, which says whether another page follows. The store reads this dashboard's
            // keys alone, and they are filtered again here, as a third party's store may not: one that ignored the
            // dashboard ends the list early, but neither the page nor its next names another dashboard's key.
            var read = await reads.ReadAsync(
                async c => await store.GetApiKeyPageAsync(Display, after, PageSize + 1, c).ConfigureAwait(false) ?? throw new InvalidOperationException(
                    $"The store {store.GetType().FullName} returned nothing from GetApiKeyPageAsync."),
                ct).ConfigureAwait(false);
            var keys = read.Where(IsThisDashboards).ToList();
            var page = keys.Take(PageSize).ToList();
            await reads.RespondAsync(context, writer =>
            {
                writer.WriteStartObject();
                writer.WriteBoolean("apiKeys", dashboard.AcceptsApiKeys);
                writer.WriteStartArray("keys");
                foreach (var key in page)
                {
                    writer.WriteStartObject();
                    WriteRecord(writer, key.Name, key.Scope, key.State, key.CreatedBy, key.CreatedAt, key.ExpiresAt);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                if (keys.Count > PageSize)
                {
                    writer.WriteString("next", page[^1].Name);
                }
                else
                {
                    writer.WriteNull("next");
                }

                writer.WriteEndObject();
            }).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>POST {path}/api/keys/create</c>: generates a key, stores its hash with the name, scope, creator and expiry, and
    /// answers with the key, the one time it is shown.
    /// </summary>
    public Task CreateAsync(HttpContext context)
    {
        var access = DashboardActions.Access(context);

        // Before the body is read: only interactive users mint keys, so a leaked key cannot create more.
        if (access.ByApiKey)
        {
            return actions.RefuseAsync(context, _createAction, _anyKey, "ApiKey", StatusCodes.Status403Forbidden, ByApiKey);
        }

        if (!dashboard.AcceptsApiKeys)
        {
            return actions.RefuseAsync(context, _createAction, _anyKey, "NotEnabled", StatusCodes.Status409Conflict, NotAccepted);
        }

        // Operate always names its principal; the fallback only keeps the store's rule that a creator is never empty.
        var createdBy = access.Principal ?? DashboardActions.Unnamed;
        return actions.RunAsync(context, _createAction, _createProperties, values => PrepareCreate(values, createdBy));
    }

    /// <summary>
    /// <c>POST {path}/api/keys/revoke</c>: marks the named key revoked. A revoked or expired key stays so, and the answer
    /// says nothing changed, so the request is safe to send twice. A key created on another dashboard answers as an
    /// unknown one and is left as it is.
    /// </summary>
    public Task RevokeAsync(HttpContext context)
    {
        // Before the body is read, so for every key, its own included: only interactive users manage keys.
        if (DashboardActions.Access(context).ByApiKey)
        {
            return actions.RefuseAsync(context, _revokeAction, _anyKey, "ApiKey", StatusCodes.Status403Forbidden, ByApiKey);
        }

        return actions.RunAsync(context, _revokeAction, _nameOnly, values =>
            FindNameProblem(values, out var name) is { } problem
                ? DashboardAction.Refused(problem)
                : new DashboardAction(
                    Target(name),
                    async (store, ct) =>
                    {
                        // Read before the revocation: a key's dashboard never changes, so nothing can move it here between.
                        if (await store.FindApiKeyByNameAsync(name, ct).ConfigureAwait(false) is not { } key || !IsThisDashboards(key))
                        {
                            throw new DashboardActionRefusedException(StatusCodes.Status404NotFound, "NotFound", UnknownKey);
                        }

                        // Marked first, so a key already past its expiry is recorded as expired, not as revoked.
                        await store.ExpireApiKeysAsync(time.GetUtcNow(), ct).ConfigureAwait(false);
                        var changed = await store.RevokeApiKeyAsync(name, ct).ConfigureAwait(false) switch
                        {
                            ApiKeyRevocationOutcome.Revoked => true,
                            ApiKeyRevocationOutcome.NotActive => false,
                            ApiKeyRevocationOutcome.NotFound =>
                                throw new DashboardActionRefusedException(StatusCodes.Status404NotFound, "NotFound", UnknownKey),
                            var other => throw new InvalidOperationException(
                                $"The store {store.GetType().FullName} answered the revocation with {other}, which the dashboard has no answer for."),
                        };
                        return DashboardActionResult.Changed(changed, "revoked", "already revoked or expired");
                    },
                    singleWrite: false));
    }

    private DashboardAction PrepareCreate(IReadOnlyDictionary<string, string> values, string createdBy)
    {
        if (FindNameProblem(values, out var name) is { } nameProblem)
        {
            return DashboardAction.Refused(nameProblem);
        }

        if (!values.TryGetValue("scope", out var scopeText))
        {
            return DashboardAction.Refused("The body has no scope; give view or operate.");
        }

        ApiKeyScope scope;
        switch (scopeText)
        {
            case "view":
                scope = ApiKeyScope.View;
                break;
            case "operate":
                scope = ApiKeyScope.Operate;
                break;
            default:
                return DashboardAction.Refused("The body's scope is neither view nor operate.");
        }

        var now = time.GetUtcNow();
        if (FindExpiryProblem(values, now, out var expiresAt) is { } expiryProblem)
        {
            return DashboardAction.Refused(expiryProblem);
        }

        if (StoreText.FindProblem(createdBy, NewApiKey.MaxCreatedByLength, allowBlank: true) is { } creatorProblem)
        {
            return DashboardAction.Refused($"This request's principal name cannot be kept as the key's creator. {creatorProblem}");
        }

        return new DashboardAction(Target(name), async (store, ct) =>
        {
            var key = ApiKeyText.Generate();
            var record = new NewApiKey
            {
                Name = name,
                Scope = scope,
                KeyHash = ApiKeyText.Hash(key),
                CreatedBy = createdBy,
                Dashboard = DashboardPath.Display(dashboard.Path),
                CreatedAt = now,
                ExpiresAt = expiresAt,
            };
            if (!await store.CreateApiKeyAsync(record, ct).ConfigureAwait(false))
            {
                throw new DashboardActionRefusedException(StatusCodes.Status409Conflict, "NameTaken", NameTaken);
            }

            var logged = expiresAt is { } at
                ? string.Create(CultureInfo.InvariantCulture, $"created with {ScopeText(scope)} scope, expiring {at.UtcDateTime:O}")
                : $"created with {ScopeText(scope)} scope, never expiring";
            return new DashboardActionResult(logged, writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("key", key);
                WriteRecord(writer, record.Name, record.Scope, ApiKeyState.Active, record.CreatedBy, record.CreatedAt, record.ExpiresAt);
                writer.WriteEndObject();
            });
        });
    }

    // The dashboard's path as its keys record it.
    private string Display => DashboardPath.Display(dashboard.Path);

    private bool IsThisDashboards(ApiKeyInfo key) => string.Equals(key.Dashboard, Display, StringComparison.Ordinal);

    private static string Target(string name) => $"API key {DashboardActions.Quote(name)}";

    private static string? FindPageProblem(string? queryString, out string? after)
    {
        after = null;
        if (DashboardQuery.FindProblem(queryString, ListParameters, "the API keys list", out var values) is { } problem)
        {
            return problem;
        }

        after = values.GetValueOrDefault("after");
        return after is not null && NewApiKey.FindNameProblem(after) is { } afterProblem
            ? $"The query parameter after is not a key name. {afterProblem}"
            : null;
    }

    private static string? FindNameProblem(IReadOnlyDictionary<string, string> values, out string name)
    {
        if (!values.TryGetValue("name", out var given))
        {
            name = string.Empty;
            return "The body has no name; give the key's name.";
        }

        name = given;
        return NewApiKey.FindNameProblem(name) is { } problem ? $"The body's name is not a key name. {problem}" : null;
    }

    /// <summary>
    /// The expiry the body asks for: ApiKeyDefaultExpiry from now when it gives none, no expiry for "never", else an
    /// instant later than now. An instant, not a duration, so a key expires when the operator saw it would.
    /// </summary>
    private static string? FindExpiryProblem(IReadOnlyDictionary<string, string> values, DateTimeOffset now, out DateTimeOffset? expiresAt)
    {
        expiresAt = null;
        if (!values.TryGetValue("expiresAt", out var text))
        {
            expiresAt = now + DefaultExpiry;
            return null;
        }

        if (text == NeverExpires)
        {
            return null;
        }

        if (!IsoTimeText.TryParse(text, out var at))
        {
            return "The body's expiresAt is neither never nor an ISO 8601 date and time with its offset or Z, such as 2027-03-03T09:00:00Z.";
        }

        if (at <= now)
        {
            return "The body's expiresAt is not later than now; give a time in the future, or never for a key that never expires.";
        }

        expiresAt = at.ToUniversalTime();
        return null;
    }

    private static void WriteRecord(
        Utf8JsonWriter writer, string name, ApiKeyScope scope, ApiKeyState state, string createdBy, DateTimeOffset createdAt, DateTimeOffset? expiresAt)
    {
        writer.WriteString("name", name);
        writer.WriteString("scope", ScopeText(scope));
        writer.WriteString("state", state switch
        {
            ApiKeyState.Active => "active",
            ApiKeyState.Revoked => "revoked",
            ApiKeyState.Expired => "expired",
            var other => throw new InvalidOperationException($"The store returned the API key state {other}, which this dashboard has no name for."),
        });
        writer.WriteString("createdBy", createdBy);
        writer.WriteString("createdAt", createdAt.ToUniversalTime());
        if (expiresAt is { } at)
        {
            writer.WriteString("expiresAt", at.ToUniversalTime());
        }
        else
        {
            writer.WriteNull("expiresAt");
        }
    }

    private static string ScopeText(ApiKeyScope scope) => scope switch
    {
        ApiKeyScope.View => "view",
        ApiKeyScope.Operate => "operate",
        var other => throw new InvalidOperationException($"The store returned the API key scope {other}, which this dashboard has no name for."),
    };
}
