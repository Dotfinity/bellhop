using System.Buffers;
using System.Collections.Frozen;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Security;

/// <summary>
/// A dashboard's basic authentication as the node's start checked it: its users, the lockout of user names and client
/// addresses, and the sign-in that every request without an API key passes.
/// </summary>
internal sealed class DashboardBasicAuth
{
    /// <summary>The WWW-Authenticate challenge of every 401 the sign-in answers.</summary>
    public const string Challenge = "Basic realm=\"Bellhop dashboard\", charset=\"UTF-8\"";

    // One text for every refused sign-in, so an answer never tells a wrong password from an unknown or locked-out user;
    // the Debug log says why.
    public const string SignInRefused = "Sign in with the name and password of one of the dashboard's users.";

    public const int MaxNameLength = 64;
    public const int MaxMaxFailedLogins = 100;

    // Long enough that a browser, which sends the password with every request, rarely pays for PBKDF2; short enough that
    // a password stays verified for no longer than a coffee break.
    public static readonly TimeSpan VerificationLifetime = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan MaxLoginLockoutWindow = TimeSpan.FromDays(1);

    private const string _usersSection = DashboardBasicAuthOptions.SectionName + ":Users";
    private const string _unknownAddress = "unknown";

    private const string _howToHash =
        "Make the hash with DashboardPasswordHash.Create(password) from the Bellhop.Dashboard package, for example with a " +
        "one-line program: Console.WriteLine(Bellhop.Dashboard.Security.DashboardPasswordHash.Create(Console.ReadLine()!)); and put " +
        "the result, which starts with $pbkdf2-sha256$, in the user's PasswordHash.";

    private static readonly SearchValues<char> _nameCharacters =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._-@");

    private readonly FrozenDictionary<string, ConfiguredBasicAuthUser> _users;
    private readonly StoredPasswordHash _unknownUserHash;
    private readonly byte[] _digestKey = RandomNumberGenerator.GetBytes(HMACSHA256.HashSizeInBytes);
    private readonly PasswordCheckSlots _slots;
    private readonly Lock _checksLock = new();
    private int _checksRun;
    private readonly Dictionary<CheckKey, Task<CheckResult>> _checks = [];
    private readonly BasicAuthLockout _names;
    private readonly BasicAuthLockout _addresses;
    private readonly int _maxFailedLogins;
    private readonly TimeSpan _window;
    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;

    private DashboardBasicAuth(
        IReadOnlyList<ConfiguredBasicAuthUser> users,
        DashboardBasicAuthOptions options,
        string path,
        TimeProvider time,
        ILogger logger,
        PasswordCheckSlots slots)
    {
        _slots = slots;
        _users = users.ToFrozenDictionary(u => u.Name, StringComparer.Ordinal);
        UserCount = users.Count;
        OperatorCount = users.Count(u => u.Permission == DashboardPermission.Operate);

        // A name that is no user's is verified against this, at the most iterations any user's hash has, so it costs the
        // same as a wrong password.
        _unknownUserHash = new StoredPasswordHash(
            users.Max(u => u.Hash.Iterations),
            RandomNumberGenerator.GetBytes(DashboardPasswordHash.SaltBytes),
            new byte[DashboardPasswordHash.HashBytes]);
        _maxFailedLogins = options.MaxFailedLogins;
        _window = options.LoginLockoutWindow;
        _names = new BasicAuthLockout(_maxFailedLogins, _window, BasicAuthLockout.DefaultCapacity);
        _addresses = new BasicAuthLockout(_maxFailedLogins, _window, BasicAuthLockout.DefaultCapacity);
        _path = path;
        _time = time;
        _logger = logger;
    }

    public int UserCount { get; }

    public int OperatorCount { get; }

    /// <summary>How many PBKDF2 checks of a password have started, so tests can see identical sign-ins share one.</summary>
    internal int ChecksRun => Volatile.Read(ref _checksRun);

    /// <summary>
    /// Checks the options and makes the dashboard's basic authentication from them.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// A setting is out of bounds, or a user's name, permission or password hash is not valid. The message names the
    /// dashboard and the user, and never quotes a password hash or any part of one.
    /// </exception>
    public static DashboardBasicAuth Create(
        DashboardBasicAuthOptions options, string path, TimeProvider time, ILogger logger, PasswordCheckSlots? slots = null)
    {
        var refused = $"The Bellhop dashboard at {path} requires basic authentication (RequireBasicAuth()), but ";
        if (options.MaxFailedLogins is < 1 or > MaxMaxFailedLogins)
        {
            throw new InvalidOperationException(
                $"{refused}MaxFailedLogins ({DashboardBasicAuthOptions.SectionName}:MaxFailedLogins) is {options.MaxFailedLogins}; " +
                $"give 1 to {MaxMaxFailedLogins}.");
        }

        if (options.LoginLockoutWindow <= TimeSpan.Zero || options.LoginLockoutWindow > MaxLoginLockoutWindow)
        {
            throw new InvalidOperationException(
                $"{refused}LoginLockoutWindow ({DashboardBasicAuthOptions.SectionName}:LoginLockoutWindow) is " +
                $"{options.LoginLockoutWindow:c}; give more than zero and at most one day (1.00:00:00).");
        }

        if (options.Users is not { Count: > 0 } configured)
        {
            throw new InvalidOperationException(
                $"{refused}it has no user. Add users under {_usersSection} in the application's configuration, each with a Name, " +
                "a PasswordHash made by DashboardPasswordHash.Create and a Permission, View or Operate; or add them in " +
                "RequireBasicAuth(options => options.Users.Add(...)).");
        }

        var users = new List<ConfiguredBasicAuthUser>(configured.Count);
        var seen = new Dictionary<string, (string Name, int Index)>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < configured.Count; i++)
        {
            var at = $"{_usersSection}:{i}";
            if (configured[i] is not { } user)
            {
                throw new InvalidOperationException($"{refused}the user at {at} is null.");
            }

            var problem = FindNameProblem(user.Name);
            if (problem is not null || user.Name is not { } name)
            {
                throw new InvalidOperationException($"{refused}the user at {at} {problem ?? "has no name"}.");
            }

            var who = $"the user \"{name}\" ({at})";
            if (seen.TryGetValue(name, out var other))
            {
                throw new InvalidOperationException(
                    $"{refused}{who} has the name of the user \"{other.Name}\" ({_usersSection}:{other.Index}), ignoring " +
                    "case. Give each user a name of its own, so that the principal names their actions carry tell them apart.");
            }

            seen.Add(name, (name, i));
            if (user.Permission is not (DashboardPermission.View or DashboardPermission.Operate))
            {
                throw new InvalidOperationException($"{refused}{who} has the permission {user.Permission}; give View or Operate.");
            }

            if (string.IsNullOrWhiteSpace(user.PasswordHash))
            {
                throw new InvalidOperationException($"{refused}{who} has no password hash. {_howToHash}");
            }

            if (!DashboardPasswordHash.TryParse(user.PasswordHash, out var hash, out var hashProblem))
            {
                throw new InvalidOperationException(
                    $"{refused}the password of {who} is not a supported salted hash: {hashProblem}. Only PBKDF2-HMAC-SHA256 " +
                    $"hashes with at least {DashboardPasswordHash.Iterations:N0} iterations are accepted. {_howToHash}");
            }

            users.Add(new ConfiguredBasicAuthUser(name, user.Permission, hash));
        }

        slots ??= new PasswordCheckSlots(Environment.ProcessorCount, PasswordCheckSlots.DefaultWait);
        return new DashboardBasicAuth(users, options, path, time, logger, slots);
    }

    /// <summary>How the startup summary describes the users; it names none of them.</summary>
    public string Describe() =>
        $"basic authentication: {UserCount} {(UserCount == 1 ? "user" : "users")}, " +
        $"{(OperatorCount == 0 ? "none" : OperatorCount)} can operate";

    /// <summary>
    /// Signs the request in with its Basic credentials. A request whose name and password are those of a check already
    /// in flight waits for that check's answer rather than starting another.
    /// </summary>
    public async ValueTask<BasicAuthSignIn> SignInAsync(HttpContext context)
    {
        using var credentials = BasicAuthCredentials.Read(context.Request.Headers.Authorization, out var malformed);
        var signIn = Start(context, credentials, malformed, out var joined, out var lead);
        if (joined is not null)
        {
            // Counted once, by the check that ran: the same name and password from many requests are one guess.
            var shared = await joined.ConfigureAwait(false);
            return shared.Matched
                ? signIn
                : new BasicAuthSignIn(null, Presented: true, $"{shared.Refusal}, in the identical sign-in checked at the same time");
        }

        return lead is null ? signIn : await LeadAsync(lead, credentials!).ConfigureAwait(false);
    }

    /// <summary>
    /// Judges the request as far as it can without waiting: its answer; or the check in flight for the same name and
    /// password, in <paramref name="joined"/>; or, in <paramref name="lead"/>, the check this request is to run. With
    /// either, the answer is the user the request would sign in as.
    /// </summary>
    private BasicAuthSignIn Start(
        HttpContext context, BasicAuthCredentials? credentials, bool malformed, out Task<CheckResult>? joined, out Lead? lead)
    {
        joined = null;
        lead = null;
        var now = _time.GetUtcNow();
        var address = AddressKey(context.Connection.RemoteIpAddress);
        if (credentials is null)
        {
            if (malformed)
            {
                Fail(_addresses, address, AddressSubject(address), now);
            }

            return new BasicAuthSignIn(
                null, malformed, malformed ? "the request's Basic credentials cannot be read" : "the request sends no Basic credentials");
        }

        // A locked name or address costs no derivation, and the attempt is not counted, so a lockout is never extended.
        if (_addresses.IsLocked(address, now))
        {
            return Refused($"basic authentication is locked for {AddressSubject(address)}");
        }

        _users.TryGetValue(credentials.Name, out var user);
        if (_names.IsLocked(credentials.Name, now))
        {
            return Refused(user is null
                ? "basic authentication is locked for the request's user name, which is no user's"
                : $"basic authentication is locked for the user \"{user.Name}\"");
        }

        Span<byte> digest = stackalloc byte[HMACSHA256.HashSizeInBytes];
        try
        {
            HMACSHA256.HashData(_digestKey, credentials.Password, digest);
            if (IsVerified(user, digest, now))
            {
                return new BasicAuthSignIn(user, Presented: true, string.Empty);
            }

            // The keyed digest, never the password, names the check, and only while it runs.
            var key = new CheckKey(credentials.Name, Convert.ToHexString(digest));
            lock (_checksLock)
            {
                if (_checks.TryGetValue(key, out var running))
                {
                    joined = running;
                    return new BasicAuthSignIn(user, Presented: true, string.Empty);
                }

                // A check that just ended verified the password before it left the table.
                if (IsVerified(user, digest, now))
                {
                    return new BasicAuthSignIn(user, Presented: true, string.Empty);
                }

                var completion = new TaskCompletionSource<CheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                _checks.Add(key, completion.Task);
                lead = new Lead(key, completion, user, address);
                return new BasicAuthSignIn(user, Presented: true, string.Empty);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(digest);
        }
    }

    /// <summary>
    /// Runs the check this request leads, once a slot of the host's password checks is free, and gives its answer to
    /// every identical sign-in waiting on it. One refused for want of a slot is not counted: a flood of others' guesses
    /// must not lock a user out.
    /// </summary>
    private async ValueTask<BasicAuthSignIn> LeadAsync(Lead lead, BasicAuthCredentials credentials)
    {
        CheckResult result;
        try
        {
            if (!await _slots.TryEnterAsync(_time).ConfigureAwait(false))
            {
                result = new CheckResult(false, "the node was already checking as many passwords as it checks at once, and none ended in time");
            }
            else
            {
                try
                {
                    result = Check(lead.User, credentials, lead.Address, _time.GetUtcNow());
                }
                finally
                {
                    _slots.Exit();
                }
            }
        }
        catch (Exception exception)
        {
            Leave(lead.Key);
            lead.Completion.SetException(exception);

            // Observed here, so a check with no request waiting on it raises no unobserved task exception.
            _ = lead.Completion.Task.Exception;
            throw;
        }

        Leave(lead.Key);
        lead.Completion.SetResult(result);
        return result.Matched
            ? new BasicAuthSignIn(lead.User, Presented: true, string.Empty)
            : new BasicAuthSignIn(null, Presented: true, result.Refusal);
    }

    private static BasicAuthSignIn Refused(string refusal) => new(null, Presented: true, refusal);

    private void Leave(CheckKey key)
    {
        lock (_checksLock)
        {
            _checks.Remove(key);
        }
    }

    /// <summary>The one PBKDF2 check of a name and password, reserved against the lockout of both its keys.</summary>
    private CheckResult Check(ConfiguredBasicAuthUser? user, BasicAuthCredentials credentials, string address, DateTimeOffset now)
    {
        // Reserved before the slow check, so parallel requests cannot all pass an unlocked name or address before one of
        // them fails. A request turned away here is not counted, as a locked one is not.
        if (!Begin(_addresses, address, now, out var addressTracked))
        {
            return new CheckResult(false, $"the sign-ins already being checked for {AddressSubject(address)} reach the failures it may have");
        }

        // Whether the check ran and failed: only then is the address counted.
        var failed = false;
        bool matches;
        try
        {
            if (!Begin(_names, credentials.Name, now, out var nameTracked))
            {
                return new CheckResult(false, user is null
                    ? "the sign-ins already being checked for the request's user name, which is no user's, reach the failures it may have"
                    : $"the sign-ins already being checked for the user \"{user.Name}\" reach the failures it may have");
            }

            // Pessimistic until the check returns, so a check that throws still counts as a failure.
            failed = true;
            Interlocked.Increment(ref _checksRun);
            try
            {
                matches = Verify(user, credentials.Password, now);
                failed = !matches;
            }
            finally
            {
                End(_names, credentials.Name, nameTracked, failed,
                    user is null ? "a user name that is not configured" : $"the user \"{user.Name}\"");
            }
        }
        finally
        {
            End(_addresses, address, addressTracked, failed, AddressSubject(address));
        }

        return matches ? new CheckResult(true, string.Empty)
            : new CheckResult(false, user is null ? "the request's user name is no user's" : $"the password of the user \"{user.Name}\" is wrong");
    }

    /// <summary>
    /// The key a client address is counted by: IPv4 as it is, an IPv4-mapped IPv6 address as its IPv4 address, any other
    /// IPv6 address by its /64 prefix, since one host usually holds a whole /64; one shared key where it is unknown.
    /// </summary>
    internal static string AddressKey(IPAddress? address)
    {
        if (address is null)
        {
            return _unknownAddress;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address.ToString();
        }

        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out _);
        bytes[8..].Clear();
        return new IPAddress(bytes) + "/64";
    }

    private static string AddressSubject(string key) =>
        key == _unknownAddress ? "clients whose address is unknown"
        : key.EndsWith("/64", StringComparison.Ordinal) ? $"the client addresses {key}"
        : $"the client address {key}";

    private static string? FindNameProblem(string? name) =>
        string.IsNullOrEmpty(name) ? "has no name"
        : name.Length > MaxNameLength || !char.IsAsciiLetterOrDigit(name[0]) || name.AsSpan().ContainsAnyExcept(_nameCharacters)
            ? $"has a name that is not 1 to {MaxNameLength} ASCII letters, digits, '.', '_', '-' or '@', starting with a letter or digit"
        : name.Equals("anonymous", StringComparison.OrdinalIgnoreCase) || name.Equals("unnamed", StringComparison.OrdinalIgnoreCase)
            ? $"is named \"{name}\", a principal name the dashboard gives requests without a user; give it another name"
        : null;

    /// <summary>
    /// Whether the password whose keyed digest is <paramref name="digest"/> is the one <paramref name="user"/> last signed
    /// in with, verified within <see cref="VerificationLifetime"/>: a match is a success, so it needs no check.
    /// </summary>
    private static bool IsVerified(ConfiguredBasicAuthUser? user, ReadOnlySpan<byte> digest, DateTimeOffset now)
    {
        if (user?.Verified is not { } verified)
        {
            return false;
        }

        if (now - verified.VerifiedAt >= VerificationLifetime)
        {
            // Lapsed: dropped, so a fast digest of the password stays in memory no longer than it is used.
            user.Forget(verified);
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(verified.Digest, digest);
    }

    /// <summary>
    /// Whether <paramref name="password"/> is <paramref name="user"/>'s, by PBKDF2. Every miss costs one derivation at the
    /// most iterations any user's hash has, whether the name is a user's or not.
    /// </summary>
    private bool Verify(ConfiguredBasicAuthUser? user, ReadOnlySpan<byte> password, DateTimeOffset now)
    {
        if (user is null)
        {
            _ = DashboardPasswordHash.Verify(password, _unknownUserHash);
            return false;
        }

        var matches = DashboardPasswordHash.Verify(password, user.Hash);
        DashboardPasswordHash.Spend(password, _unknownUserHash.Salt, _unknownUserHash.Iterations - user.Hash.Iterations);
        if (matches)
        {
            Span<byte> digest = stackalloc byte[HMACSHA256.HashSizeInBytes];
            HMACSHA256.HashData(_digestKey, password, digest);
            user.Verified = new BasicAuthVerification(digest.ToArray(), now);
            CryptographicOperations.ZeroMemory(digest);
        }

        return matches;
    }

    private bool Begin(BasicAuthLockout table, string key, DateTimeOffset now, out bool tracked)
    {
        var begun = table.TryBegin(key, now, out tracked, out var reportFull);
        ReportFull(table, reportFull);
        return begun;
    }

    private void End(BasicAuthLockout table, string key, bool tracked, bool failed, string subject)
    {
        var lockedUntil = table.End(key, _time.GetUtcNow(), tracked, failed, out var reportFull);
        Report(table, subject, lockedUntil, reportFull);
    }

    private void Fail(BasicAuthLockout table, string key, string subject, DateTimeOffset at)
    {
        var lockedUntil = table.RecordFailure(key, at, out var reportFull);
        Report(table, subject, lockedUntil, reportFull);
    }

    private void Report(BasicAuthLockout table, string subject, DateTimeOffset? lockedUntil, bool reportFull)
    {
        if (lockedUntil is { } until)
        {
            DashboardLog.BasicAuthLockedOut(_logger, _path, subject, until, _maxFailedLogins, _window);
        }

        ReportFull(table, reportFull);
    }

    private void ReportFull(BasicAuthLockout table, bool reportFull)
    {
        if (reportFull)
        {
            var (tracked, other) = ReferenceEquals(table, _names) ? ("user names", "client addresses") : ("client addresses", "user names");
            DashboardLog.BasicAuthTrackingFull(_logger, _path, BasicAuthLockout.DefaultCapacity, tracked, _window, other);
        }
    }

    /// <summary>A name and the keyed digest of a password, which name one check in flight.</summary>
    private readonly record struct CheckKey(string Name, string Digest);

    /// <summary>What a check found: the password matched, or why it did not, for the Debug log.</summary>
    private sealed record CheckResult(bool Matched, string Refusal);

    /// <summary>The check one request runs for every identical sign-in, and what it needs to run it.</summary>
    private sealed record Lead(CheckKey Key, TaskCompletionSource<CheckResult> Completion, ConfiguredBasicAuthUser? User, string Address);
}
