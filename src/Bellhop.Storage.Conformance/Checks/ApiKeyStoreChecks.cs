using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// Dashboard API key records checked the same way on every store: each store's tests call these with a store of its own,
/// empty and with its schema in place. A name and a hash are each held by one key of the namespace, whatever its state;
/// revoke and expire move only an active key, each in one atomic step; a revoked or expired key stays so; a record reads
/// back exactly as created, its times at the store's resolution; and the dashboard a key was created on is kept exactly
/// and is no part of either uniqueness.
/// </summary>
/// <remarks>
/// The times a check gives are whole seconds, or whole steps of the store's time resolution, after
/// <see cref="ConformanceTime.Start"/>, unless it checks how a time is kept. The store's own clock plays no part: the
/// expiries are judged by the time each expire call is given.
/// </remarks>
internal static class ApiKeyStoreChecks
{
    /// <summary>Text every refused name and creator holds, in some case, so a message can be searched for it.</summary>
    public const string Marker = "zq7x";

    /// <summary>The creator of a check's keys unless it names another.</summary>
    public const string Creator = "operator:grace";

    /// <summary>The dashboard of a check's keys unless it names another.</summary>
    public const string Dashboard = "/jobs";

    /// <summary>The moves of the random run, each of which it must make often enough to test it.</summary>
    public static readonly IReadOnlyList<string> Moves =
    [
        "create stored", "create refused", "revoke revoked", "revoke not active", "revoke not found", "expire marked",
        "expire marked none", "find found", "find nothing",
    ];

    /// <summary>The dashboards the random run creates keys on.</summary>
    private static readonly ImmutableArray<string> _dashboards = ["/", "/jobs", "/ops:eu"];

    /// <summary>When a check's keys are created unless it says otherwise.</summary>
    private static readonly DateTimeOffset _at = ConformanceTime.Start;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A key hash as stores are given it: the SHA-256 of <paramref name="of"/> in lowercase hexadecimal digits.</summary>
    public static string Hash(string of) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(of)));

    public static NewApiKey Key(
        string name,
        string? hash = null,
        ApiKeyScope scope = ApiKeyScope.View,
        DateTimeOffset? createdAt = null,
        DateTimeOffset? expiresAt = null,
        string createdBy = Creator,
        string dashboard = Dashboard) => new()
        {
            Name = name,
            Scope = scope,
            KeyHash = hash ?? Hash(name),
            CreatedBy = createdBy,
            Dashboard = dashboard,
            CreatedAt = createdAt ?? _at,
            ExpiresAt = expiresAt,
        };

    public static async Task ACreatedKey_IsStoredExactly_AndFoundByItsExactHashAloneAsync(IJobStore store, TimeSpan resolution)
    {
        // Times off every resolution a store may have, in offsets other than UTC: each reads back as the same instant.
        // Dashboards with colons, percent signs, case, edge white space and a character outside the BMP read back exactly.
        var createdAt = _at.AddTicks(1_234_567).ToOffset(TimeSpan.FromHours(2));
        NewApiKey[] keys =
        [
            Key("billing-export", scope: ApiKeyScope.Operate, createdAt: createdAt, expiresAt: createdAt.AddDays(90).AddTicks(7).ToOffset(TimeSpan.FromHours(-5)),
                dashboard: "/ops:eu/50%25 ü"),
            Key("0", createdBy: "  Grace Hopper 😀  ", createdAt: createdAt, dashboard: " /Jobs  "),
            Key(new string('k', NewApiKey.MaxNameLength - 5) + "-._09", scope: ApiKeyScope.Operate, createdBy: new string('c', NewApiKey.MaxCreatedByLength),
                expiresAt: _at.AddSeconds(1), dashboard: "/" + new string('d', NewApiKey.MaxDashboardLength - 3) + "😀"),
            Key("root", dashboard: "/"),
        ];

        string[] dashboards = [.. keys.Select(k => k.Dashboard)];

        (await store.AllApiKeysAsync(Ct, dashboards)).Should().BeEmpty("a new store holds no key");
        foreach (var key in keys)
        {
            (await store.CreateApiKeyAsync(key, Ct)).Should().BeTrue("the namespace holds neither the name {0} nor its hash", key.Name);
        }

        foreach (var key in keys)
        {
            ShouldMatch(await store.FindApiKeyAsync(key.KeyHash, Ct), Stored(key), resolution, $"the key {key.Name}, found by its hash");
        }

        (await store.FindApiKeyAsync(Hash("never created"), Ct)).Should().BeNull("no key has that hash");
        var held = keys[0].KeyHash;
        (await store.FindApiKeyAsync(OneDigitOff(held, 0), Ct)).Should().BeNull("a hash that differs in its first digit is another hash");
        (await store.FindApiKeyAsync(OneDigitOff(held, NewApiKey.KeyHashLength - 1), Ct)).Should().BeNull("a hash that differs in its last digit is another hash");
        ShouldMatchAll(await store.AllApiKeysAsync(Ct, dashboards), [.. keys.Select(k => Stored(k))], resolution, "the keys, listed");
    }

    public static async Task EveryKey_InEveryState_IsListed_OrderedByNameOrdinallyAsync(IJobStore store, TimeSpan resolution)
    {
        // Ordinal order puts '-' < '.' < digits < '_' < letters, which culture-aware orders do not.
        var created = new[]
        {
            Key("z"),
            Key("ab", expiresAt: _at.AddHours(1)),
            Key("a_b", scope: ApiKeyScope.Operate, expiresAt: _at.AddHours(1)),
            Key("b"),
            Key("a0", expiresAt: _at.AddHours(1)),
            Key("a.b", scope: ApiKeyScope.Operate, expiresAt: _at.AddHours(2)),
            Key("a-b", expiresAt: _at.AddHours(1)),
        };
        var expected = new Dictionary<string, ApiKeyInfo>(StringComparer.Ordinal);
        foreach (var key in created)
        {
            (await store.CreateApiKeyAsync(key, Ct)).Should().BeTrue(key.Name);
            expected[key.Name] = Stored(key);
        }

        foreach (var name in new[] { "a_b", "b" })
        {
            (await store.RevokeApiKeyAsync(name, Ct)).Should().Be(ApiKeyRevocationOutcome.Revoked, name);
            expected[name] = Stored(created.Single(k => k.Name == name), ApiKeyState.Revoked);
        }

        (await store.ExpireApiKeysAsync(_at.AddHours(1), Ct)).Should().Be(3, "ab, a0 and a-b are active and expire then");
        foreach (var name in new[] { "ab", "a0", "a-b" })
        {
            expected[name] = Stored(created.Single(k => k.Name == name), ApiKeyState.Expired);
        }

        var listed = await store.AllApiKeysAsync(Ct);
        listed.Select(k => k.Name).Should().Equal(["a-b", "a.b", "a0", "a_b", "ab", "b", "z"], "every key is listed, active, revoked or expired, ordered by name ordinally");
        ShouldMatchAll(listed, [.. expected.Values], resolution, "the keys in every state");
    }

    public static async Task ASecondCreateWithAHeldNameOrHash_AnswersFalse_AndChangesNothing_WhateverTheHoldersStateAsync(IJobStore store, TimeSpan resolution)
    {
        var active = Key("active", expiresAt: _at.AddDays(1));
        var revoked = Key("revoked", scope: ApiKeyScope.Operate, expiresAt: _at.AddDays(1));
        var expired = Key("expired", expiresAt: _at.AddHours(1));
        foreach (var key in new[] { active, revoked, expired })
        {
            (await store.CreateApiKeyAsync(key, Ct)).Should().BeTrue(key.Name);
        }

        (await store.RevokeApiKeyAsync(revoked.Name, Ct)).Should().Be(ApiKeyRevocationOutcome.Revoked);
        (await store.ExpireApiKeysAsync(_at.AddHours(1), Ct)).Should().Be(1, "only the key named expired is active and expires then");
        ApiKeyInfo[] expected = [Stored(active), Stored(expired, ApiKeyState.Expired), Stored(revoked, ApiKeyState.Revoked)];

        var later = _at.AddDays(2);
        foreach (var holder in new[] { active, revoked, expired })
        {
            var attempts = new (string What, NewApiKey Key)[]
            {
                ("its name with a new hash", Key(holder.Name, Hash($"new {holder.Name}"), ApiKeyScope.Operate, later, createdBy: "intruder")),
                ("its hash under a new name", Key($"new-{holder.Name}", holder.KeyHash, ApiKeyScope.Operate, later, createdBy: "intruder")),
                ("its name and its hash", Key(holder.Name, holder.KeyHash, ApiKeyScope.Operate, later, later.AddDays(1), "intruder")),
                ("its name with a new hash, on another dashboard", Key(holder.Name, Hash($"new {holder.Name}"), createdAt: later, dashboard: "/support")),
                ("its hash under a new name, on another dashboard", Key($"new-{holder.Name}", holder.KeyHash, createdAt: later, dashboard: "/support")),
            };
            foreach (var (what, key) in attempts)
            {
                (await store.CreateApiKeyAsync(key, Ct)).Should().BeFalse("the {0} key {1} holds {2}", holder.Name, holder.Name, what);
            }

            (await store.FindApiKeyAsync(Hash($"new {holder.Name}"), Ct)).Should().BeNull("a refused create stores no hash");
            ShouldMatch(await store.FindApiKeyAsync(holder.KeyHash, Ct), expected.Single(k => k.Name == holder.Name), resolution, $"{holder.Name}, still the holder of its hash");
        }

        (await store.CreateApiKeyAsync(Key(active.Name, revoked.KeyHash, createdAt: later), Ct)).Should().BeFalse("both the name and the hash are held, by two keys");
        ShouldMatchAll(await store.AllApiKeysAsync(Ct, Dashboard, "/support"), expected, resolution, "the keys after every refused create");
    }

    public static async Task InvalidArguments_AreRefusedWithTheDocumentedException_WithoutQuotingThem_AndNothingIsStoredAsync(IJobStore store, TimeSpan resolution)
    {
        var valid = Key("valid", expiresAt: _at.AddDays(1));
        (await store.CreateApiKeyAsync(valid, Ct)).Should().BeTrue();

        foreach (var (kind, key, thrown, quoted) in InvalidKeys())
        {
            var exception = (await FluentActions.Awaiting(() => store.CreateApiKeyAsync(key!, Ct)).Should().ThrowAsync<ArgumentException>("{0} is refused", kind)).Which;
            exception.Should().BeOfType(thrown, "{0} is refused with the documented exception", kind);
            exception.ParamName.Should().Be("key", kind);
            NotQuoted(exception, quoted, kind);
        }

        foreach (var (kind, hash, thrown) in InvalidHashes())
        {
            var exception = (await FluentActions.Awaiting(() => store.FindApiKeyAsync(hash!, Ct)).Should().ThrowAsync<ArgumentException>("a find with {0} is refused", kind)).Which;
            exception.Should().BeOfType(thrown, "a find with {0} is refused with the documented exception", kind);
            exception.ParamName.Should().Be("keyHash", kind);
            NotQuoted(exception, hash is { Length: > 16 } ? hash[..16] : null, kind);
        }

        foreach (var (kind, name, thrown) in InvalidNames())
        {
            var exception = (await FluentActions.Awaiting(() => store.RevokeApiKeyAsync(name!, Ct)).Should().ThrowAsync<ArgumentException>("a revoke of {0} is refused", kind)).Which;
            exception.Should().BeOfType(thrown, "a revoke of {0} is refused with the documented exception", kind);
            exception.ParamName.Should().Be("name", kind);
            NotQuoted(exception, Marker, kind);
        }

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var fresh = Key("cancelled");
        await FluentActions.Awaiting(() => store.CreateApiKeyAsync(fresh, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.FindApiKeyAsync(valid.KeyHash, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.AllApiKeysAsync(cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.RevokeApiKeyAsync(valid.Name, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.ExpireApiKeysAsync(_at.AddDays(2), cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();

        ShouldMatchAll(await store.AllApiKeysAsync(Ct), [Stored(valid)], resolution, "the one valid key, after every refused or cancelled call");
        (await store.FindApiKeyAsync(fresh.KeyHash, Ct)).Should().BeNull("a cancelled create stores nothing");
    }

    public static async Task Revoke_MakesOnlyAnActiveKeyRevoked_WhateverItsExpiry_AndARevokedExpiredOrUnknownKeyStaysAsItWasAsync(IJobStore store, TimeSpan resolution)
    {
        // Lapsed expired before any store's clock, and is not marked yet: an active key, which revoke takes whatever its expiry.
        NewApiKey[] keys =
        [
            Key("never", scope: ApiKeyScope.Operate),
            Key("later", expiresAt: _at.AddDays(30)),
            Key("due", scope: ApiKeyScope.Operate, expiresAt: _at.AddHours(1)),
            Key("lapsed", createdAt: _at.AddDays(-2), expiresAt: _at.AddDays(-1)),
        ];
        var expected = new Dictionary<string, ApiKeyInfo>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            (await store.CreateApiKeyAsync(key, Ct)).Should().BeTrue(key.Name);
            expected[key.Name] = Stored(key);
        }

        async Task RevokeAsync(string name, ApiKeyRevocationOutcome outcome, string because)
        {
            (await store.RevokeApiKeyAsync(name, Ct)).Should().Be(outcome, because);
            if (outcome == ApiKeyRevocationOutcome.Revoked)
            {
                expected[name] = Stored(keys.Single(k => k.Name == name), ApiKeyState.Revoked);
            }

            ShouldMatchAll(await store.AllApiKeysAsync(Ct), [.. expected.Values], resolution, $"the keys after: {because}");
        }

        await RevokeAsync("later", ApiKeyRevocationOutcome.Revoked, "an active key is revoked, and no other key changes");
        await RevokeAsync("later", ApiKeyRevocationOutcome.NotActive, "a revoked key is not active, and stays revoked");
        await RevokeAsync("missing", ApiKeyRevocationOutcome.NotFound, "no key has the name");
        await RevokeAsync("lapsed", ApiKeyRevocationOutcome.Revoked, "an active key is revoked whatever its expiry");

        (await store.ExpireApiKeysAsync(_at.AddHours(1), Ct)).Should().Be(1, "of the active keys only due has expired then; lapsed and later are revoked");
        expected["due"] = Stored(keys.Single(k => k.Name == "due"), ApiKeyState.Expired);
        await RevokeAsync("due", ApiKeyRevocationOutcome.NotActive, "an expired key is not active, and stays expired");

        (await store.ExpireApiKeysAsync(_at.AddYears(100), Ct)).Should().Be(0, "a revoked key is never marked expired, and never has no expiry to pass");
        ShouldMatchAll(await store.AllApiKeysAsync(Ct), [.. expected.Values], resolution, "the keys once every expiry has passed");
        await RevokeAsync("never", ApiKeyRevocationOutcome.Revoked, "an active key that never expires is revoked");
    }

    public static async Task Expire_MarksExactlyTheActiveKeysExpiredByThen_NeverOneThatNeverExpiresOrIsRevoked_AndCountsThemAsync(IJobStore store, TimeSpan resolution)
    {
        var expiry = _at.AddHours(2);
        NewApiKey[] keys =
        [
            Key("past", expiresAt: _at.AddHours(1)),
            Key("exact", scope: ApiKeyScope.Operate, expiresAt: expiry),
            Key("after", expiresAt: expiry + resolution),
            Key("later", expiresAt: _at.AddDays(1)),
            Key("never", scope: ApiKeyScope.Operate),
            Key("revoked", expiresAt: _at.AddHours(1)),
        ];
        var expected = new Dictionary<string, ApiKeyInfo>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            (await store.CreateApiKeyAsync(key, Ct)).Should().BeTrue(key.Name);
            expected[key.Name] = Stored(key);
        }

        async Task ExpireAsync(DateTimeOffset now, int count, string because, params string[] marked)
        {
            (await store.ExpireApiKeysAsync(now, Ct)).Should().Be(count, because);
            foreach (var name in marked)
            {
                expected[name] = Stored(keys.Single(k => k.Name == name), ApiKeyState.Expired);
            }

            ShouldMatchAll(await store.AllApiKeysAsync(Ct), [.. expected.Values], resolution, $"the keys after: {because}");
        }

        await ExpireAsync(_at, 0, "no key has expired at its creation");
        (await store.RevokeApiKeyAsync("revoked", Ct)).Should().Be(ApiKeyRevocationOutcome.Revoked);
        expected["revoked"] = Stored(keys.Single(k => k.Name == "revoked"), ApiKeyState.Revoked);

        // The same instant in another offset: expiries are compared as instants.
        await ExpireAsync(expiry.ToOffset(TimeSpan.FromHours(3)), 2, "past has expired, and exact expires at that very instant; the revoked key is not marked", "past", "exact");
        await ExpireAsync(expiry, 0, "a second run with the same time finds no active key expired since");
        await ExpireAsync(expiry + resolution, 1, "one resolution step later, after has expired too", "after");
        await ExpireAsync(_at.AddYears(100), 1, "later expires too, while never never does and revoked stays revoked", "later");
        await ExpireAsync(_at.AddYears(100), 0, "every key that can expire is marked already");
    }

    public static async Task CreatesAtOnceWithOneNameOrOneHash_StoreExactlyOneKeyAsync(IReadOnlyList<IJobStore> nodes, int callers, int rounds)
    {
        var store = nodes[0];
        for (var round = 0; round < rounds; round++)
        {
            var name = $"race-{round}";
            var byName = await RaceGate.RunAsync(
                callers, c => nodes[c % nodes.Count].CreateApiKeyAsync(Key(name, Hash($"{name} by {c}"), createdBy: $"caller-{c}"), Ct));

            var winner = Enumerable.Range(0, callers).Where(c => byName[c]).Should()
                .ContainSingle("round {0}: of the creates with one name, exactly one stores its key", round).Subject;
            var named = (await store.AllApiKeysAsync(Ct)).Where(k => k.Name == name).Should().ContainSingle("round {0}: one key holds the name", round).Subject;
            (named.KeyHash, named.CreatedBy).Should().Be((Hash($"{name} by {winner}"), $"caller-{winner}"), "round {0}: the stored key is the one whose create answered true", round);
            foreach (var loser in Enumerable.Range(0, callers).Where(c => c != winner))
            {
                (await store.FindApiKeyAsync(Hash($"{name} by {loser}"), Ct)).Should().BeNull("round {0}: caller {1}'s create answered false and stored nothing", round, loser);
            }

            var hash = Hash($"shared {round}");
            var byHash = await RaceGate.RunAsync(
                callers, c => nodes[c % nodes.Count].CreateApiKeyAsync(Key($"shared-{round}-{c}", hash, createdBy: $"caller-{c}"), Ct));

            winner = Enumerable.Range(0, callers).Where(c => byHash[c]).Should()
                .ContainSingle("round {0}: of the creates with one hash, exactly one stores its key", round).Subject;
            (await store.FindApiKeyAsync(hash, Ct))!.Name.Should().Be($"shared-{round}-{winner}", "round {0}: the hash names the key whose create answered true", round);
            (await store.AllApiKeysAsync(Ct)).Where(k => k.Name.StartsWith($"shared-{round}-", StringComparison.Ordinal)).Should()
                .ContainSingle("round {0}: one key holds the hash", round);
        }
    }

    public static async Task RevokesAtOnceOfOneKey_RevokeItExactlyOnceAsync(IReadOnlyList<IJobStore> nodes, int callers, int rounds)
    {
        var store = nodes[0];
        for (var round = 0; round < rounds; round++)
        {
            var key = Key($"revoked-{round}", expiresAt: _at.AddDays(1));
            (await store.CreateApiKeyAsync(key, Ct)).Should().BeTrue();

            var answers = await RaceGate.RunAsync(callers, c => nodes[c % nodes.Count].RevokeApiKeyAsync(key.Name, Ct));

            answers.Where(a => a == ApiKeyRevocationOutcome.Revoked).Should().ContainSingle("round {0}: exactly one revocation finds the key active", round);
            answers.Where(a => a != ApiKeyRevocationOutcome.Revoked).Should()
                .OnlyContain(a => a == ApiKeyRevocationOutcome.NotActive, "round {0}: every other finds it revoked", round);
            (await store.FindApiKeyAsync(key.KeyHash, Ct))!.State.Should().Be(ApiKeyState.Revoked, "round {0}", round);
        }
    }

    public static async Task RevokesRacingAnExpire_LeaveTheKeyRevokedOrExpired_AsExactlyOneCallAnsweredAsync(IReadOnlyList<IJobStore> nodes, int callers, int rounds)
    {
        var store = nodes[0];
        var now = _at.AddHours(2);
        var ends = new Dictionary<ApiKeyState, int>();
        for (var round = 0; round < rounds; round++)
        {
            // Every earlier round's key is revoked or expired already, so a mark counts only this round's.
            var key = Key($"lapsing-{round}", expiresAt: _at.AddHours(1));
            (await store.CreateApiKeyAsync(key, Ct)).Should().BeTrue();

            var answers = await RaceGate.RunAsync(
                callers,
                async c =>
                {
                    var on = nodes[c % nodes.Count];
                    return c % 2 == 0
                        ? (Revoke: (ApiKeyRevocationOutcome?)await on.RevokeApiKeyAsync(key.Name, Ct), Marked: 0)
                        : (Revoke: null, Marked: await on.ExpireApiKeysAsync(now, Ct));
                });

            var revoked = answers.Count(a => a.Revoke == ApiKeyRevocationOutcome.Revoked);
            var marked = answers.Sum(a => a.Marked);
            (revoked + marked).Should().Be(1, "round {0}: exactly one call moves the active key, a revocation or a mark ({1} revoked, {2} marked)", round, revoked, marked);
            answers.Where(a => a.Revoke is { } outcome && outcome != ApiKeyRevocationOutcome.Revoked).Should()
                .OnlyContain(a => a.Revoke == ApiKeyRevocationOutcome.NotActive, "round {0}: every other revocation finds the key revoked or expired", round);
            var state = (await store.FindApiKeyAsync(key.KeyHash, Ct))!.State;
            state.Should().Be(revoked == 1 ? ApiKeyState.Revoked : ApiKeyState.Expired, "round {0}: the key ends as the call that moved it answered", round);
            ends[state] = ends.GetValueOrDefault(state) + 1;
        }

        TestContext.Current.SendDiagnosticMessage($"Revokes racing an expire ended {string.Join(", ", ends.Select(e => $"{e.Key} {e.Value} times"))}.");
    }

    public static async Task AKeyOfA_IsNotFoundListedRevocableOrExpiredFromB_AndBMayHoldItsNameAndHashAsync(IJobStore a, IJobStore b, TimeSpan resolution)
    {
        var ofA = Key("deploy", scope: ApiKeyScope.Operate, expiresAt: _at.AddHours(1));
        (await a.CreateApiKeyAsync(ofA, Ct)).Should().BeTrue();

        (await b.FindApiKeyAsync(ofA.KeyHash, Ct)).Should().BeNull("B holds no key of A");
        (await b.AllApiKeysAsync(Ct)).Should().BeEmpty("B lists no key of A");
        (await b.RevokeApiKeyAsync(ofA.Name, Ct)).Should().Be(ApiKeyRevocationOutcome.NotFound, "B has no key with A's key's name");
        (await b.ExpireApiKeysAsync(_at.AddHours(2), Ct)).Should().Be(0, "B's marking finds no key of A");
        ShouldMatchAll(await a.AllApiKeysAsync(Ct), [Stored(ofA)], resolution, "A's key, untouched by B");

        var sameName = Key(ofA.Name, Hash("deploy of b"), expiresAt: _at.AddHours(1), createdBy: "operator:b");
        var sameHash = Key("other", ofA.KeyHash, expiresAt: _at.AddDays(1), createdBy: "operator:b");
        (await b.CreateApiKeyAsync(sameName, Ct)).Should().BeTrue("names are held per namespace");
        (await b.CreateApiKeyAsync(sameHash, Ct)).Should().BeTrue("hashes are held per namespace");
        (await a.FindApiKeyAsync(sameName.KeyHash, Ct)).Should().BeNull("A holds no key of B");
        (await a.RevokeApiKeyAsync(sameHash.Name, Ct)).Should().Be(ApiKeyRevocationOutcome.NotFound, "A has no key with B's key's name");
        ShouldMatch(await a.FindApiKeyAsync(ofA.KeyHash, Ct), Stored(ofA), resolution, "A's key, found in A by the hash B's key also has");
        ShouldMatch(await b.FindApiKeyAsync(ofA.KeyHash, Ct), Stored(sameHash), resolution, "B's key, found in B by the hash A's key also has");

        (await a.ExpireApiKeysAsync(_at.AddHours(2), Ct)).Should().Be(1, "A's marking marks A's key alone");
        ShouldMatchAll(await b.AllApiKeysAsync(Ct), [Stored(sameName), Stored(sameHash)], resolution, "B's keys, after A's marking");
        (await b.RevokeApiKeyAsync(ofA.Name, Ct)).Should().Be(ApiKeyRevocationOutcome.Revoked, "B's own key of that name is active");
        ShouldMatchAll(await a.AllApiKeysAsync(Ct), [Stored(ofA, ApiKeyState.Expired)], resolution, "A's key, after B revoked its own of that name");
        ShouldMatchAll(await b.AllApiKeysAsync(Ct), [Stored(sameName, ApiKeyState.Revoked), Stored(sameHash)], resolution, "B's keys");
    }

    /// <summary>
    /// A seeded run of creates with fresh and held names and hashes, revocations of held and unknown names, marks with the
    /// time moving forward or standing still, and finds, each checked against a model of the records and followed by a
    /// read of every key; <paramref name="seen"/> counts each of <see cref="Moves"/>.
    /// </summary>
    public static async Task RandomRunAsync(IJobStore store, TimeSpan resolution, Random random, int steps, IDictionary<string, int> seen)
    {
        string[] names = ["alpha", "beta", "beta-2", "ci.deploy", "ci_deploy"];
        string[] revocable = [.. names, "never-created"];
        var hashes = Enumerable.Range(0, 8).Select(i => Hash($"random key {i}")).ToArray();
        var model = new Dictionary<string, ApiKeyInfo>(StringComparer.Ordinal);
        var now = _at;

        void Saw(string move) => seen[move] = seen.TryGetValue(move, out var count) ? count + 1 : 1;

        for (var step = 0; step < steps; step++)
        {
            switch (random.Next(10))
            {
                case < 4:
                {
                    var key = Key(
                        random.Pick(names),
                        random.Pick(hashes),
                        random.Chance() ? ApiKeyScope.View : ApiKeyScope.Operate,
                        now,
                        random.Chance() ? null : now.AddMinutes(random.Next(1, 360)),
                        $"operator-{random.Next(3)}",
                        random.Pick(_dashboards));
                    var free = !model.ContainsKey(key.Name) && !model.Values.Any(k => k.KeyHash == key.KeyHash);
                    (await store.CreateApiKeyAsync(key, Ct)).Should().Be(free, "step {0}: a create of {1} is stored exactly when neither its name nor its hash is held", step, key.Name);
                    if (free)
                    {
                        model[key.Name] = Stored(key);
                    }

                    Saw(free ? "create stored" : "create refused");
                    break;
                }

                case < 6:
                {
                    var name = random.Pick(revocable);
                    var outcome = !model.TryGetValue(name, out var held) ? ApiKeyRevocationOutcome.NotFound
                        : held.State == ApiKeyState.Active ? ApiKeyRevocationOutcome.Revoked
                        : ApiKeyRevocationOutcome.NotActive;
                    (await store.RevokeApiKeyAsync(name, Ct)).Should().Be(outcome, "step {0}: a revoke of {1}", step, name);
                    if (outcome == ApiKeyRevocationOutcome.Revoked)
                    {
                        model[name] = WithState(held!, ApiKeyState.Revoked);
                    }

                    Saw(outcome switch
                    {
                        ApiKeyRevocationOutcome.Revoked => "revoke revoked",
                        ApiKeyRevocationOutcome.NotActive => "revoke not active",
                        _ => "revoke not found",
                    });
                    break;
                }

                case < 8:
                {
                    now = now.AddMinutes(random.Next(4) == 0 ? 0 : random.Next(1, 240));
                    var due = model.Values.Where(k => k.State == ApiKeyState.Active && k.ExpiresAt <= now).ToList();
                    (await store.ExpireApiKeysAsync(now, Ct)).Should().Be(due.Count, "step {0}: the active keys expired by {1:O} are {2}", step, now, string.Join(", ", due.Select(k => k.Name)));
                    foreach (var key in due)
                    {
                        model[key.Name] = WithState(key, ApiKeyState.Expired);
                    }

                    Saw(due.Count > 0 ? "expire marked" : "expire marked none");
                    break;
                }

                default:
                {
                    var hash = random.Pick(hashes);
                    var holder = model.Values.SingleOrDefault(k => k.KeyHash == hash);
                    var found = await store.FindApiKeyAsync(hash, Ct);
                    if (holder is null)
                    {
                        found.Should().BeNull("step {0}: no key holds the hash", step);
                    }
                    else
                    {
                        ShouldMatch(found, holder, resolution, $"step {step}: the key {holder.Name}, found by its hash");
                    }

                    Saw(holder is null ? "find nothing" : "find found");
                    break;
                }
            }

            ShouldMatchAll(await store.AllApiKeysAsync(Ct, [.. _dashboards]), [.. model.Values], resolution, $"the keys after step {step}");
        }
    }

    private static ApiKeyInfo Stored(NewApiKey key, ApiKeyState state = ApiKeyState.Active) => new()
    {
        Name = key.Name,
        Scope = key.Scope,
        KeyHash = key.KeyHash,
        CreatedBy = key.CreatedBy,
        Dashboard = key.Dashboard,
        CreatedAt = key.CreatedAt,
        ExpiresAt = key.ExpiresAt,
        State = state,
    };

    private static ApiKeyInfo WithState(ApiKeyInfo key, ApiKeyState state) => new()
    {
        Name = key.Name,
        Scope = key.Scope,
        KeyHash = key.KeyHash,
        CreatedBy = key.CreatedBy,
        Dashboard = key.Dashboard,
        CreatedAt = key.CreatedAt,
        ExpiresAt = key.ExpiresAt,
        State = state,
    };

    /// <summary>Every field as expected, the times within the store's resolution of the instants given.</summary>
    private static void ShouldMatch(ApiKeyInfo? read, ApiKeyInfo expected, TimeSpan resolution, string what)
    {
        read.Should().NotBeNull("{0} is stored", what);
        (read!.Name, read.Scope, read.KeyHash, read.CreatedBy, read.Dashboard, read.State).Should()
            .Be((expected.Name, expected.Scope, expected.KeyHash, expected.CreatedBy, expected.Dashboard, expected.State), "{0} reads back as stored", what);
        read.CreatedAt.Should().BeCloseTo(expected.CreatedAt, resolution, "{0} keeps its creation time", what);
        if (expected.ExpiresAt is { } expiresAt)
        {
            read.ExpiresAt.Should().BeCloseTo(expiresAt, resolution, "{0} keeps its expiry", what);
        }
        else
        {
            read.ExpiresAt.Should().BeNull("{0} never expires", what);
        }
    }

    /// <summary>The keys listed are exactly the ones expected, ordered by name ordinally, each matching.</summary>
    private static void ShouldMatchAll(IReadOnlyList<ApiKeyInfo> read, IReadOnlyList<ApiKeyInfo> expected, TimeSpan resolution, string what)
    {
        var ordered = expected.OrderBy(k => k.Name, StringComparer.Ordinal).ToList();
        read.Select(k => k.Name).Should().Equal(ordered.Select(k => k.Name), "{0} are listed, ordered by name ordinally", what);
        for (var i = 0; i < ordered.Count; i++)
        {
            ShouldMatch(read[i], ordered[i], resolution, $"{what}: {ordered[i].Name}");
        }
    }

    private static void NotQuoted(ArgumentException exception, string? quoted, string kind)
    {
        if (quoted is not null)
        {
            exception.Message.Should().NotContainEquivalentOf(quoted, "the message never quotes the refused value ({0})", kind);
        }
    }

    /// <summary><paramref name="hash"/> with the digit at <paramref name="at"/> replaced by another.</summary>
    private static string OneDigitOff(string hash, int at) =>
        string.Concat(hash.AsSpan(0, at), hash[at] == '0' ? "1" : "0", hash.AsSpan(at + 1));

    /// <summary>Keys no store can keep, each named by what is wrong with it and what it is refused with; the text a message must not hold.</summary>
    private static IReadOnlyList<(string Kind, NewApiKey? Key, Type Thrown, string? Quoted)> InvalidKeys()
    {
        NewApiKey With(
            string kind, string? name = null, string? hash = null, ApiKeyScope scope = ApiKeyScope.View, DateTimeOffset? expiresAt = null, string? createdBy = null,
            string? dashboard = null) => new()
        {
            Name = name ?? "refused",
            Scope = scope,
            KeyHash = hash ?? Hash(kind),
            CreatedBy = createdBy ?? Creator,
            Dashboard = dashboard ?? Dashboard,
            CreatedAt = _at,
            ExpiresAt = expiresAt,
        };

        var hashes = InvalidHashes().Where(h => h.Hash is not null).Select(h => (Kind: $"a key hash of {h.Kind}", Hash: h.Hash!));
        return
        [
            ("no key", null, typeof(ArgumentNullException), null),
            ("a null name", new NewApiKey { Name = null!, Scope = ApiKeyScope.View, KeyHash = Hash("a null name"), CreatedBy = Creator, Dashboard = Dashboard, CreatedAt = _at }, typeof(ArgumentNullException), null),
            ("a null key hash", new NewApiKey { Name = "refused", Scope = ApiKeyScope.View, KeyHash = null!, CreatedBy = Creator, Dashboard = Dashboard, CreatedAt = _at }, typeof(ArgumentNullException), null),
            ("a null creator", new NewApiKey { Name = "refused", Scope = ApiKeyScope.View, KeyHash = Hash("a null creator"), CreatedBy = null!, Dashboard = Dashboard, CreatedAt = _at }, typeof(ArgumentNullException), null),
            ("a null dashboard", new NewApiKey { Name = "refused", Scope = ApiKeyScope.View, KeyHash = Hash("a null dashboard"), CreatedBy = Creator, Dashboard = null!, CreatedAt = _at }, typeof(ArgumentNullException), null),
            .. InvalidNames().Where(n => n.Name is not null).Select(n => ($"a name of {n.Kind}", (NewApiKey?)With(n.Kind, name: n.Name), typeof(ArgumentException), (string?)Marker)),
            .. hashes.Select(h => (h.Kind, (NewApiKey?)With(h.Kind, hash: h.Hash), typeof(ArgumentException), (string?)(h.Hash.Length > 16 ? h.Hash[..16] : null))),
            ("scope 2", With("scope 2", scope: (ApiKeyScope)2), typeof(ArgumentOutOfRangeException), null),
            ("scope -1", With("scope -1", scope: (ApiKeyScope)(-1)), typeof(ArgumentOutOfRangeException), null),
            ("an expiry at the creation", With("an expiry at the creation", expiresAt: _at), typeof(ArgumentException), null),
            ("an expiry before the creation", With("an expiry before the creation", expiresAt: _at.AddTicks(-1)), typeof(ArgumentException), null),
            ("an empty creator", With("an empty creator", createdBy: string.Empty), typeof(ArgumentException), null),
            ("a creator too long", With("a creator too long", createdBy: Marker + new string('c', NewApiKey.MaxCreatedByLength + 1 - Marker.Length)), typeof(ArgumentException), Marker),
            ("a creator with a NUL character", With("a creator with a NUL character", createdBy: Marker + (char)0 + "x"), typeof(ArgumentException), Marker),
            ("a creator with an unpaired surrogate", With("a creator with an unpaired surrogate", createdBy: Marker + (char)0xD800), typeof(ArgumentException), Marker),
            ("an empty dashboard", With("an empty dashboard", dashboard: string.Empty), typeof(ArgumentException), null),
            ("a white-space dashboard", With("a white-space dashboard", dashboard: " \t "), typeof(ArgumentException), null),
            ("a dashboard too long", With("a dashboard too long", dashboard: "/" + Marker + new string('d', NewApiKey.MaxDashboardLength - Marker.Length)), typeof(ArgumentException), Marker),
            ("a dashboard with a NUL character", With("a dashboard with a NUL character", dashboard: "/" + Marker + (char)0 + "x"), typeof(ArgumentException), Marker),
            ("a dashboard with an unpaired surrogate", With("a dashboard with an unpaired surrogate", dashboard: "/" + Marker + (char)0xDC00), typeof(ArgumentException), Marker),
        ];
    }

    /// <summary>Names no key may have; every one that is text holds <see cref="Marker"/> in some case.</summary>
    private static IReadOnlyList<(string Kind, string? Name, Type Thrown)> InvalidNames() =>
    [
        ("null", null, typeof(ArgumentNullException)),
        ("no characters", string.Empty, typeof(ArgumentException)),
        ("65 characters", Marker + new string('a', NewApiKey.MaxNameLength + 1 - Marker.Length), typeof(ArgumentException)),
        ("uppercase letters", Marker.ToUpperInvariant() + "-key", typeof(ArgumentException)),
        ("a leading '-'", "-" + Marker, typeof(ArgumentException)),
        ("a leading '.'", "." + Marker, typeof(ArgumentException)),
        ("a leading '_'", "_" + Marker, typeof(ArgumentException)),
        ("a space", Marker + " key", typeof(ArgumentException)),
        ("a colon", Marker + ":key", typeof(ArgumentException)),
        ("a non-ASCII letter", Marker + (char)0xFC, typeof(ArgumentException)),
    ];

    /// <summary>Key hashes no store is given.</summary>
    private static IReadOnlyList<(string Kind, string? Hash, Type Thrown)> InvalidHashes()
    {
        var hash = Hash("refused");
        return
        [
            ("null", null, typeof(ArgumentNullException)),
            ("no digits", string.Empty, typeof(ArgumentException)),
            ("63 digits", hash[..^1], typeof(ArgumentException)),
            ("65 digits", hash + "0", typeof(ArgumentException)),
            ("uppercase digits", hash.ToUpperInvariant(), typeof(ArgumentException)),
            ("a character that is no hexadecimal digit", hash[..^1] + "g", typeof(ArgumentException)),
        ];
    }
}
