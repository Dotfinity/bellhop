using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Bellhop.Dashboard.Security;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;

namespace Bellhop.Dashboard.Tests.Security;

/// <summary>
/// The key lifecycle against a model written from the specs: random sequences of creates, revokes, clock moves past
/// expiries, list reads and requests presenting each key, by operators, viewers and keys. After every step the store
/// holds exactly the model's keys, a request is authenticated by a key exactly when RequireApiKey() is on and the key is
/// active and before its expiry, with its scope, and only requests not authenticated by a key change the keys.
/// </summary>
public sealed class ApiKeyPropertyTests
{
    private const int _runs = 8;
    private const int _steps = 40;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<int> Seeds => [.. Enumerable.Range(0, _runs)];

    [Theory]
    [MemberData(nameof(Seeds))]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "INV-307")]
    [Trait("Req", "INV-308")]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "REQ-338")]
    [Trait("Req", "REQ-339")]
    [Trait("Req", "REQ-340")]
    [Trait("Req", "INV-301")]
    public async Task RandomKeyLifecycles_AuthenticateExactlyTheActiveUnexpiredKeys_AndOnlyRequestsWithoutAKeyChangeThem(int seed)
    {
        // RequireApiKey() off in a quarter of the runs: then no key authenticates and none can be created.
        var apiKeys = seed % 4 != 3;
        var random = new Random(seed);
        await using var app = await ApiKeyApp.StartAsync(apiKeys ? null : d => d.RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy));
        var model = new List<ModelKey>();
        var written = 0L;
        var fresh = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, scope) in new[] { ("seeded-view", ApiKeyScope.View), ("seeded-operate", ApiKeyScope.Operate) })
        {
            var expiresAt = app.Clock.GetUtcNow().AddHours(random.Next(1, 48));
            model.Add(new ModelKey(name, await app.SeedKeyAsync(name, scope, expiresAt), scope, "seed", app.Clock.GetUtcNow(), expiresAt));
        }

        for (var step = 0; step < _steps; step++)
        {
            var now = app.Clock.GetUtcNow();
            var action = random.Next(10);
            var because = $"seed {seed}, step {step}, RequireApiKey() {(apiKeys ? "on" : "off")}, {now:O}";
            switch (action)
            {
                case 0 or 1:
                {
                    var name = model.Count > 0 && random.Next(5) == 0 ? model[random.Next(model.Count)].Name : $"key-{fresh++}";
                    var scope = random.Next(2) == 0 ? ApiKeyScope.View : ApiKeyScope.Operate;
                    var (expiryText, expiresAt, validExpiry) = random.Next(5) switch
                    {
                        0 => ((string?)null, (DateTimeOffset?)now.AddDays(90), true),
                        1 => (DashboardApiKeys.NeverExpires, null, true),
                        2 => Given(now.AddMinutes(random.Next(1, 3 * 24 * 60))),
                        3 => Given(now.AddSeconds(random.Next(1, 120))),
                        _ => (ApiKeyApp.Text(now.AddSeconds(-random.Next(0, 60))), null, false),
                    };
                    because += $": the operator creates {name} ({scope}, expiring {expiryText ?? "by default"})";
                    var (status, body) = await app.PostAsync("/api/keys/create", ApiKeyApp.CreateBody(name, Text(scope), expiryText), ApiKeyApp.Operator);
                    var expected = !apiKeys ? HttpStatusCode.Conflict
                        : !validExpiry ? HttpStatusCode.BadRequest
                        : model.Any(k => k.Name == name) ? HttpStatusCode.Conflict
                        : HttpStatusCode.OK;
                    status.Should().Be(expected, "{0}: {1}", because, body);
                    if (status == HttpStatusCode.OK)
                    {
                        using var created = JsonDocument.Parse(body);
                        var key = created.RootElement.GetProperty("key").GetString()!;
                        model.Add(new ModelKey(name, key, scope, ApiKeyApp.Operator.Name!, now, expiresAt));
                        seen.Add("created");
                    }
                    else
                    {
                        body.Should().NotContain("bellhop_", because);
                    }

                    break;
                }

                case 2:
                {
                    var (key, holder) = AnyKey(random, model);
                    because += $": a request with the key of {holder?.Name ?? "nobody"} creates a key";
                    var (status, _) = await app.PostAsync("/api/keys/create", ApiKeyApp.CreateBody($"key-{fresh++}", "operate"), key: key);
                    status.Should().Be(Authenticates(holder, apiKeys, now) ? HttpStatusCode.Forbidden : HttpStatusCode.Unauthorized, because);
                    break;
                }

                case 3:
                {
                    var name = model.Count > 0 && random.Next(6) > 0 ? model[random.Next(model.Count)].Name : "never-created";
                    because += $": the operator revokes {name}";
                    var (status, body) = await app.PostAsync("/api/keys/revoke", OperateApiChecks.Body(("name", name)), ApiKeyApp.Operator);

                    // A revoke marks the keys past their expiry first, so a key past it is recorded as expired, not revoked.
                    Mark(model, now);
                    var target = model.SingleOrDefault(k => k.Name == name);
                    if (target is null)
                    {
                        status.Should().Be(HttpStatusCode.NotFound, because);
                        break;
                    }

                    status.Should().Be(HttpStatusCode.OK, "{0}: {1}", because, body);
                    using var answer = JsonDocument.Parse(body);
                    answer.RootElement.GetProperty("changed").GetBoolean().Should().Be(target.State == ApiKeyState.Active, because);
                    if (target.State == ApiKeyState.Active)
                    {
                        target.State = ApiKeyState.Revoked;
                    }

                    break;
                }

                case 4:
                {
                    var (key, holder) = AnyKey(random, model);
                    var name = model.Count > 0 ? model[random.Next(model.Count)].Name : "never-created";
                    because += $": a request with the key of {holder?.Name ?? "nobody"} revokes {name}";
                    var (status, _) = await app.PostAsync("/api/keys/revoke", OperateApiChecks.Body(("name", name)), key: key);
                    status.Should().Be(Authenticates(holder, apiKeys, now) ? HttpStatusCode.Forbidden : HttpStatusCode.Unauthorized, because);
                    break;
                }

                case 5:
                {
                    var revoke = random.Next(2) == 0;
                    because += $": the viewer tries to {(revoke ? "revoke" : "create")} a key";
                    var (status, _) = revoke
                        ? await app.PostAsync("/api/keys/revoke", OperateApiChecks.Body(("name", model.Count > 0 ? model[0].Name : "never-created")), ApiKeyApp.Viewer)
                        : await app.PostAsync("/api/keys/create", ApiKeyApp.CreateBody($"key-{fresh++}", "view"), ApiKeyApp.Viewer);
                    status.Should().Be(HttpStatusCode.Forbidden, because);
                    break;
                }

                case 6:
                {
                    var pending = model.Where(k => k.State == ApiKeyState.Active && k.ExpiresAt > now).Select(k => k.ExpiresAt!.Value).ToList();
                    var by = pending.Count > 0 && random.Next(2) == 0
                        ? random.Next(3) switch
                        {
                            0 => pending.Min() - now - TimeSpan.FromTicks(1),
                            1 => pending.Min() - now,
                            _ => pending.Min() - now + TimeSpan.FromSeconds(1),
                        }
                        : new[] { TimeSpan.FromSeconds(1), TimeSpan.FromHours(1), TimeSpan.FromDays(1), TimeSpan.FromDays(30) }[random.Next(4)];
                    app.Clock.Advance(by);

                    // Every key at once, so a key past its expiry is presented before anything marks it.
                    because += $": the clock moves on by {by}, and every key reads and acts";
                    await EveryKeyActsAsync(because, app.Clock.GetUtcNow());
                    break;
                }

                case 7:
                {
                    var by = random.Next(2) == 0 ? ApiKeyApp.Operator : ApiKeyApp.Viewer;
                    because += $": {by} reads the list";
                    var listed = await app.ListAsync(by);
                    Mark(model, now);
                    listed.Select(k => (k.GetProperty("name").GetString(), k.GetProperty("scope").GetString(), k.GetProperty("state").GetString(), k.GetProperty("createdBy").GetString(),
                            k.GetProperty("createdAt").GetDateTimeOffset(), k.GetProperty("expiresAt").ValueKind == JsonValueKind.Null ? (DateTimeOffset?)null : k.GetProperty("expiresAt").GetDateTimeOffset()))
                        .Should().Equal(
                            model.OrderBy(k => k.Name, StringComparer.Ordinal).Select(k => ((string?)k.Name, (string?)Text(k.Scope), (string?)Text(k.State), (string?)k.CreatedBy, k.CreatedAt, k.ExpiresAt)),
                            because);
                    break;
                }

                default:
                    because += ": every key reads and acts";
                    await EveryKeyActsAsync(because, now);
                    break;
            }

            // The store holds exactly the model's keys: requests with a key changed none of them, and every operator
            // request changed exactly what the model says.
            (await app.StoredAsync()).Select(k => (k.Name, k.Scope, k.State, k.CreatedBy, k.CreatedAt, k.ExpiresAt, k.KeyHash)).Should().Equal(
                model.OrderBy(k => k.Name, StringComparer.Ordinal).Select(k => (k.Name, k.Scope, k.State, k.CreatedBy, k.CreatedAt, k.ExpiresAt, ApiKeySecrets.Hash(k.Key))),
                because);
            (await app.App.WrittenAsync()).Should().Be(written, "{0}: an action is performed only for an operate key that authenticates", because);
        }

        // The run reached what it is for, so a change to the action mix cannot leave it vacuous.
        seen.Should().Contain(apiKeys ? ["created", "authenticated", "refused: unknown"] : ["refused: RequireApiKey() off"], "seed {0}", seed);
        seen.Should().Contain(o => o.StartsWith("refused: past", StringComparison.Ordinal) || o == "refused: revoked" || o == "refused: marked expired" || !apiKeys, "seed {0}", seed);

        static (string?, DateTimeOffset?, bool) Given(DateTimeOffset at) => (ApiKeyApp.Text(at), at, true);

        // Each key of the model and one never created reads its access and performs the probe.
        async Task EveryKeyActsAsync(string because, DateTimeOffset now)
        {
            foreach (var (key, holder) in model.Select(k => (k.Key, (ModelKey?)k)).Append((ApiKeyText.Generate(), null)))
            {
                var who = $"{because}, with the key of {holder?.Name ?? "nobody"}";
                var (read, readBody) = await app.GetAsync("/api/access", key: key);
                var (act, _) = await app.PostAsync(Probes.OperateRoute, "{}", key: key);
                seen.Add(Outcome(holder, apiKeys, now));
                if (!Authenticates(holder, apiKeys, now))
                {
                    (read, act).Should().Be((HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized), who);
                    continue;
                }

                read.Should().Be(HttpStatusCode.OK, who);
                using var access = JsonDocument.Parse(readBody);
                (access.RootElement.GetProperty("principal").GetString(), access.RootElement.GetProperty("permission").GetString(), access.RootElement.GetProperty("authenticated").GetBoolean())
                    .Should().Be(($"apikey:{holder!.Name}", Text(holder.Scope), true), who);
                act.Should().Be(holder.Scope == ApiKeyScope.Operate ? HttpStatusCode.NoContent : HttpStatusCode.Forbidden, who);
                written += holder.Scope == ApiKeyScope.Operate ? 1 : 0;
            }
        }
    }

    [Fact]
    [Trait("Req", "INV-308")]
    [Trait("Req", "REQ-338")]
    public async Task ARevokeRacingRequestsWithTheKey_EveryRequestStartedAfterItReturned_Is401()
    {
        const int rounds = 10;
        const int clients = 4;
        const int afterRevoke = 3;
        await using var app = await ApiKeyApp.StartAsync();

        for (var round = 0; round < rounds; round++)
        {
            var key = await app.CreateKeyAsync($"race-{round}", "operate");
            long ticket = 0;
            long revokeStarted = long.MaxValue;
            long revokeReturned = long.MaxValue;
            var answers = new ConcurrentBag<(long Started, long Ended, HttpStatusCode Status)>();
            var sent = new int[clients];

            var requests = Enumerable.Range(0, clients).Select(client => Task.Run(async () =>
            {
                var afterIt = 0;
                for (var i = 0; i < 500 && afterIt < afterRevoke; i++)
                {
                    var started = Interlocked.Increment(ref ticket);
                    var (status, _) = await app.GetAsync("/api/access", key: key);
                    answers.Add((started, Interlocked.Increment(ref ticket), status));
                    Interlocked.Increment(ref sent[client]);
                    if (started > Interlocked.Read(ref revokeReturned))
                    {
                        afterIt++;
                    }
                }
            }, Ct)).ToList();

            // Revoked once every client has sent a request, so the revoke runs while they keep sending.
            await Eventually.Async(() => Enumerable.Range(0, clients).All(c => Volatile.Read(ref sent[c]) > 0), "every client has sent a request");
            Interlocked.Exchange(ref revokeStarted, Interlocked.Increment(ref ticket));
            (await app.RevokeAsync($"race-{round}")).Should().BeTrue();
            Interlocked.Exchange(ref revokeReturned, Interlocked.Increment(ref ticket));
            await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(30), Ct);

            answers.Should().OnlyContain(a => a.Status == HttpStatusCode.OK || a.Status == HttpStatusCode.Unauthorized, "round {0}", round);
            answers.Where(a => a.Started > revokeReturned).Should().HaveCountGreaterThanOrEqualTo(clients * afterRevoke)
                .And.OnlyContain(a => a.Status == HttpStatusCode.Unauthorized, "round {0}: a request started after the revoke returned is refused", round);
            answers.Where(a => a.Ended < revokeStarted).Should().NotBeEmpty()
                .And.OnlyContain(a => a.Status == HttpStatusCode.OK, "round {0}: a request answered before the revoke began is served", round);
        }
    }

    private static bool Authenticates(ModelKey? holder, bool apiKeys, DateTimeOffset now) =>
        apiKeys && holder is { State: ApiKeyState.Active } && (holder.ExpiresAt is not { } expiresAt || now < expiresAt);

    private static string Outcome(ModelKey? holder, bool apiKeys, DateTimeOffset now) =>
        holder is null ? "refused: unknown"
        : !apiKeys ? "refused: RequireApiKey() off"
        : holder.State == ApiKeyState.Revoked ? "refused: revoked"
        : holder.State == ApiKeyState.Expired ? "refused: marked expired"
        : Authenticates(holder, apiKeys, now) ? "authenticated"
        : "refused: past its expiry, not marked";

    private static (string Key, ModelKey? Holder) AnyKey(Random random, List<ModelKey> model)
    {
        if (model.Count == 0 || random.Next(5) == 0)
        {
            return (ApiKeyText.Generate(), null);
        }

        var holder = model[random.Next(model.Count)];
        return (holder.Key, holder);
    }

    // The expiry mark, as the list and a revoke make it: every active key whose expiry is at or before now.
    private static void Mark(List<ModelKey> model, DateTimeOffset now)
    {
        foreach (var key in model.Where(k => k.State == ApiKeyState.Active && k.ExpiresAt <= now))
        {
            key.State = ApiKeyState.Expired;
        }
    }

    private static string Text(ApiKeyScope scope) => scope == ApiKeyScope.View ? "view" : "operate";

    private static string Text(ApiKeyState state) => state switch
    {
        ApiKeyState.Active => "active",
        ApiKeyState.Revoked => "revoked",
        _ => "expired",
    };

    /// <summary>A key as the model holds it.</summary>
    private sealed class ModelKey(string name, string key, ApiKeyScope scope, string createdBy, DateTimeOffset createdAt, DateTimeOffset? expiresAt)
    {
        public string Name { get; } = name;

        public string Key { get; } = key;

        public ApiKeyScope Scope { get; } = scope;

        public string CreatedBy { get; } = createdBy;

        public DateTimeOffset CreatedAt { get; } = createdAt;

        public DateTimeOffset? ExpiresAt { get; } = expiresAt;

        public ApiKeyState State { get; set; } = ApiKeyState.Active;
    }
}
