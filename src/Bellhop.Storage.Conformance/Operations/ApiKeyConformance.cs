using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage.Conformance.Jobs;
using static Bellhop.Storage.Conformance.Checks.ApiKeyStoreChecks;

namespace Bellhop.Storage.Conformance.Operations;

/// <summary>
/// Dashboard API key records: each name and each hash held by one key of its namespace whatever its state, a record read
/// back exactly as created, revoke and expire moving only an active key in one atomic step, and a revoked or expired key
/// staying so, races across nodes included.
/// </summary>
public abstract class ApiKeyConformance : StoreConformance
{
    /// <summary>
    /// A created key is stored exactly, its times at the store's resolution and a missing expiry kept, and is found by its
    /// exact hash alone: an unknown hash, or one that differs in a single digit, reads null.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "REQ-340")]
    [Trait("Req", "TECH-31")]
    public Task ACreatedKey_IsStoredExactly_AndFoundByItsExactHashAlone() =>
        StoreCheckAsync(s => ACreatedKey_IsStoredExactly_AndFoundByItsExactHashAloneAsync(s.Store, s.TimeResolution));

    /// <summary>Every key, active, revoked or expired, is listed, ordered by name ordinally.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "TECH-31")]
    public Task EveryKey_InEveryState_IsListed_OrderedByNameOrdinally() =>
        StoreCheckAsync(s => EveryKey_InEveryState_IsListed_OrderedByNameOrdinallyAsync(s.Store, s.TimeResolution));

    /// <summary>
    /// A create with a name or a hash an active, revoked or expired key holds answers false and changes nothing: the holder
    /// keeps both.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "INV-308")]
    [Trait("Req", "TECH-31")]
    public Task ASecondCreateWithAHeldNameOrHash_AnswersFalse_AndChangesNothing_WhateverTheHoldersState() =>
        StoreCheckAsync(s => ASecondCreateWithAHeldNameOrHash_AnswersFalse_AndChangesNothing_WhateverTheHoldersStateAsync(s.Store, s.TimeResolution));

    /// <summary>
    /// Invalid keys, names and hashes, and cancelled calls, are refused with the documented exception, the message never
    /// quoting the value, and nothing is stored.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "TECH-31")]
    public Task InvalidArguments_AreRefusedWithTheDocumentedException_WithoutQuotingThem_AndNothingIsStored() =>
        StoreCheckAsync(s => InvalidArguments_AreRefusedWithTheDocumentedException_WithoutQuotingThem_AndNothingIsStoredAsync(s.Store, s.TimeResolution));

    /// <summary>
    /// Revoke makes an active key revoked whatever its expiry, and no other key changes; a revoked or expired key answers
    /// not active and stays as it was, and an unknown name answers not found.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-338")]
    [Trait("Req", "INV-308")]
    [Trait("Req", "TECH-31")]
    public Task Revoke_MakesOnlyAnActiveKeyRevoked_WhateverItsExpiry_AndARevokedExpiredOrUnknownKeyStaysAsItWas() =>
        StoreCheckAsync(s => Revoke_MakesOnlyAnActiveKeyRevoked_WhateverItsExpiry_AndARevokedExpiredOrUnknownKeyStaysAsItWasAsync(s.Store, s.TimeResolution));

    /// <summary>
    /// Expire marks exactly the active keys whose expiry is at or before the time given, one expiring at that very instant
    /// included and one a resolution step later not, never a key that never expires or a revoked one, and counts them; a
    /// second run with the same time marks none.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-339")]
    [Trait("Req", "REQ-340")]
    [Trait("Req", "INV-308")]
    [Trait("Req", "TECH-31")]
    public Task Expire_MarksExactlyTheActiveKeysExpiredByThen_NeverOneThatNeverExpiresOrIsRevoked_AndCountsThem() =>
        StoreCheckAsync(s => Expire_MarksExactlyTheActiveKeysExpiredByThen_NeverOneThatNeverExpiresOrIsRevoked_AndCountsThemAsync(s.Store, s.TimeResolution));

    /// <summary>
    /// Creates with one name, or with one hash, from several nodes at once store exactly one key, the one whose create
    /// answered true.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "TECH-31")]
    public Task CreatesAtOnceWithOneNameOrOneHash_StoreExactlyOneKey() =>
        StoreCheckAsync(async s => await CreatesAtOnceWithOneNameOrOneHash_StoreExactlyOneKeyAsync(await NodesAsync(s, 4), callers: 8, RaceRoundCount));

    /// <summary>Revocations of one key from several nodes at once revoke it exactly once; every other answers not active.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-338")]
    [Trait("Req", "TECH-31")]
    public Task RevokesAtOnceOfOneKey_RevokeItExactlyOnce() =>
        StoreCheckAsync(async s => await RevokesAtOnceOfOneKey_RevokeItExactlyOnceAsync(await NodesAsync(s, 4), callers: 8, RaceRoundCount));

    /// <summary>
    /// Revocations racing marks of a key past its expiry, from several nodes at once, leave it revoked or expired, never
    /// both: exactly one call moves it, and the key ends as that call answered.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-338")]
    [Trait("Req", "REQ-339")]
    [Trait("Req", "INV-308")]
    [Trait("Req", "TECH-31")]
    public Task RevokesRacingAnExpire_LeaveTheKeyRevokedOrExpired_AsExactlyOneCallAnswered() =>
        StoreCheckAsync(async s => await RevokesRacingAnExpire_LeaveTheKeyRevokedOrExpired_AsExactlyOneCallAnsweredAsync(await NodesAsync(s, 4), callers: 8, RaceRoundCount));

    /// <summary>
    /// A key of namespace A is not found, listed, revoked or marked from B, and B may hold a key with its name and one with
    /// its hash, each of which A in turn does not see.
    /// </summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "REQ-338")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(NamespaceConformance.Pairs), MemberType = typeof(NamespaceConformance))]
    public Task AKeyOfA_IsNotFoundListedRevocableOrExpiredFromB_AndBMayHoldItsNameAndHash(string a, string b) =>
        StoreCheckAsync(
            async s => await AKeyOfA_IsNotFoundListedRevocableOrExpiredFromB_AndBMayHoldItsNameAndHashAsync(
                await s.ForNamespaceAsync(a, Ct), await s.ForNamespaceAsync(b, Ct), s.TimeResolution),
            StoreCapabilities.Namespaces);

    /// <summary>
    /// After every step of a seeded random run of creates with fresh and held names and hashes, revocations, marks with the
    /// time moving forward and finds, the keys are exactly those the rules make; a failure names its seed.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "REQ-338")]
    [Trait("Req", "REQ-339")]
    [Trait("Req", "REQ-340")]
    [Trait("Req", "INV-308")]
    [Trait("Req", "TECH-31")]
    public async Task AfterEveryStepOfARandomRun_TheKeysAreExactlyThoseTheRulesMake()
    {
        const int steps = 80;
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);

        await RandomCases.ForAllAsync(RandomRunCount, random => StoreCheckAsync(s => RandomRunAsync(s.Store, s.TimeResolution, random, steps, seen)));

        // The runs are seeded and judged against the model, so a store that passes them makes the same moves as any other.
        var least = RandomRunCount / 2;
        foreach (var move in Moves)
        {
            seen.GetValueOrDefault(move).Should().BeGreaterThan(
                least, "the runs make \"{0}\" often enough to test it; they made {1}", move, string.Join(", ", seen.OrderBy(p => p.Key, StringComparer.Ordinal)));
        }
    }
}
