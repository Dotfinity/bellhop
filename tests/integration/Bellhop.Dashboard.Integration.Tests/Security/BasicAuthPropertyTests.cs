using System.Net;
using System.Text;
using System.Text.Json;
using Bellhop.Dashboard.Security;
using Bellhop.Storage;

namespace Bellhop.Dashboard.Tests.Security;

/// <summary>
/// Random sign-in sequences against a model of the lockout written from the specs: configured and unknown names, right
/// and wrong passwords and unreadable credentials, from a few addresses, as the clock moves on, with API-key requests
/// in between. After every step a request is authenticated exactly when its name is a configured user's, the password is
/// that user's and neither the name nor the address is locked out under the model; it then has the user's permission,
/// view or operate (INV-301); and every API-key request is judged by its key alone (REQ-305).
/// </summary>
public sealed class BasicAuthPropertyTests
{
    // A failed check costs one PBKDF2 at 600,000 iterations, so runs are few and short; a verified password is
    // remembered for 5 minutes of the fake clock, so a run mostly pays for its failures.
    private const int _runs = 4;
    private const int _steps = 30;

    private static readonly TimeSpan _window = TimeSpan.FromMinutes(5);

    private static readonly string[] _addresses = ["192.0.2.1", "192.0.2.2", "198.51.100.3"];

    private static readonly TimeSpan[] _clockSteps =
        [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(6)];

    public static TheoryData<int> Seeds => [.. Enumerable.Range(0, _runs)];

    [Theory]
    [MemberData(nameof(Seeds))]
    [Trait("Req", "REQ-303")]
    [Trait("Req", "REQ-304")]
    [Trait("Req", "REQ-335")]
    [Trait("Req", "REQ-336")]
    [Trait("Req", "INV-301")]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "INV-308")]
    public async Task RandomSignIns_AreAuthenticatedExactlyWhenTheModelSays_WithTheUsersPermission_AndKeysAlwaysWork(int seed)
    {
        var random = new Random(seed);
        var maxFailures = 2 + (seed % 2);
        await using var app = await BasicAuthApp.StartAsync(
            [BasicAuthUser.Alice, BasicAuthUser.Bob],
            o =>
            {
                o.MaxFailedLogins = maxFailures;
                o.LoginLockoutWindow = _window;
            },
            apiKeys: true);
        var operateKey = await app.Keys.SeedKeyAsync("ci", ApiKeyScope.Operate);
        var viewKey = await app.Keys.SeedKeyAsync("reports", ApiKeyScope.View);
        var model = new Model(maxFailures, _window);
        var written = 0L;
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var step = 0; step < _steps; step++)
        {
            app.Clock.Advance(_clockSteps[random.Next(_clockSteps.Length)]);
            var now = app.Clock.GetUtcNow();
            var address = _addresses[random.Next(_addresses.Length)];
            var operate = random.Next(3) == 0;
            var because = $"seed {seed}, step {step}, {now:O}, from {address}";

            if (random.Next(6) == 0)
            {
                // A script's request with a key, or a guess at one: never counted, never locked out.
                var (key, holder) = random.Next(3) switch
                {
                    0 => (operateKey, "ci"),
                    1 => (viewKey, "reports"),
                    _ => (ApiKeyText.Generate(), null),
                };
                because += $": a request with {(holder is null ? "an unknown key" : $"the key {holder}")} {(operate ? "operates" : "reads")}";
                var (status, body, _) = await app.SendAsync(
                    operate ? HttpMethod.Post : HttpMethod.Get, operate ? Probes.OperateRoute : "/api/access", null, address, headers: ("Bellhop-Api-Key", key));
                var expected = holder is null ? HttpStatusCode.Unauthorized
                    : !operate ? HttpStatusCode.OK
                    : holder == "ci" ? HttpStatusCode.NoContent
                    : HttpStatusCode.Forbidden;
                status.Should().Be(expected, "{0}: {1}", because, body);
                if (status == HttpStatusCode.OK)
                {
                    Access(body).Should().Be(($"apikey:{holder}", holder == "ci" ? "operate" : "view"), because);
                }

                written += status == HttpStatusCode.NoContent ? 1 : 0;
                seen.Add("key");
                continue;
            }

            var (name, password, authorization, kind) = Attempt(random);
            because += $": {kind} {(operate ? "operates" : "reads")}";
            var expectedUser = model.SignIn(name, password, authorization is not null, address, now);
            var answer = await app.SendAsync(operate ? HttpMethod.Post : HttpMethod.Get, operate ? Probes.OperateRoute : "/api/access", authorization, address);

            if (expectedUser is null)
            {
                (answer.Status, answer.Challenge).Should().Be((HttpStatusCode.Unauthorized, DashboardBasicAuth.Challenge), "{0}: {1}", because, answer.Body);
                seen.Add(model.LastRefusal);
            }
            else if (operate)
            {
                answer.Status.Should().Be(
                    expectedUser.Permission == DashboardPermission.Operate ? HttpStatusCode.NoContent : HttpStatusCode.Forbidden, "{0}: {1}", because, answer.Body);
                written += answer.Status == HttpStatusCode.NoContent ? 1 : 0;
                seen.Add("signed in");
            }
            else
            {
                answer.Status.Should().Be(HttpStatusCode.OK, "{0}: {1}", because, answer.Body);
                Access(answer.Body).Should().Be((expectedUser.Name, expectedUser.Permission == DashboardPermission.Operate ? "operate" : "view"), because);
                seen.Add("signed in");
            }
        }

        (await app.App.WrittenAsync()).Should().Be(written, "only operate users and the operate key performed the probe");
        seen.Should().Contain(["signed in", "wrong", "locked", "key"], "seed {0} exercises sign-ins, failures, lockouts and keys", seed);
    }

    // A sign-in: a configured or unknown name with the right, another user's or a wrong password, or unreadable credentials.
    private static (string? Name, string? Password, string? Authorization, string Kind) Attempt(Random random)
    {
        if (random.Next(10) == 0)
        {
            return random.Next(2) == 0
                ? (null, null, null, "a request without credentials")
                : (null, null, "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("no-colon")), "unreadable credentials");
        }

        var name = random.Next(8) switch
        {
            < 3 => BasicAuthUser.Alice.Name,
            < 6 => BasicAuthUser.Bob.Name,
            6 => "mallory",
            _ => "Alice",
        };
        var password = random.Next(5) switch
        {
            < 2 => BasicAuthUser.Alice.Password,
            < 4 => BasicAuthUser.Bob.Password,
            _ => BasicAuthUser.WrongPassword,
        };
        return (name, password, BasicAuthApp.Basic(name, password), $"{name} with {(password == BasicAuthUser.WrongPassword ? "a wrong password" : $"the password of {password[3..^9]}")}");
    }

    private static (string? Principal, string? Permission) Access(string body)
    {
        using var document = JsonDocument.Parse(body);
        return (document.RootElement.GetProperty("principal").GetString(), document.RootElement.GetProperty("permission").GetString());
    }

    /// <summary>
    /// The lockout as REQ-304 and the delivery's answers state it: a failure at t counts those in (t - W, t] for the name
    /// and for the address; reaching the limit locks it until t + W; a locked attempt is refused, uncounted.
    /// </summary>
    private sealed class Model(int maxFailures, TimeSpan window)
    {
        private readonly Dictionary<string, List<DateTimeOffset>> _failures = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DateTimeOffset> _lockedUntil = new(StringComparer.Ordinal);

        public string LastRefusal { get; private set; } = string.Empty;

        /// <summary>The user the attempt signs in as; null where it is refused.</summary>
        public BasicAuthUser? SignIn(string? name, string? password, bool sent, string address, DateTimeOffset now)
        {
            var addressKey = "address " + address;
            if (name is null)
            {
                // Without credentials nothing is counted; unreadable ones count for the address, unless it is locked.
                LastRefusal = sent ? "unreadable" : "anonymous";
                if (sent && !IsLocked(addressKey, now))
                {
                    Fail(addressKey, now);
                }

                return null;
            }

            var nameKey = "name " + name;
            if (IsLocked(addressKey, now) || IsLocked(nameKey, now))
            {
                LastRefusal = "locked";
                return null;
            }

            var user = new[] { BasicAuthUser.Alice, BasicAuthUser.Bob }.SingleOrDefault(u => u.Name == name);
            if (user is not null && user.Password == password)
            {
                return user;
            }

            LastRefusal = "wrong";
            Fail(nameKey, now);
            Fail(addressKey, now);
            return null;
        }

        private bool IsLocked(string key, DateTimeOffset now) => _lockedUntil.TryGetValue(key, out var until) && now < until;

        private void Fail(string key, DateTimeOffset now)
        {
            var failures = _failures.TryGetValue(key, out var list) ? list : _failures[key] = [];
            failures.RemoveAll(f => f <= now - window);
            failures.Add(now);
            if (failures.Count >= maxFailures)
            {
                failures.Clear();
                _lockedUntil[key] = now + window;
            }
        }
    }
}
