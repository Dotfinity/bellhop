using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Bellhop.Dashboard.Actions;
using Bellhop.Storage;
using Bellhop.Throttling;
using Microsoft.AspNetCore.Http;

namespace Bellhop.Dashboard.Endpoints;

/// <summary>
/// The JSON API's throttles: each throttle key with its settings, holders and waiting jobs, read from the store as
/// <see cref="DashboardStoreReads"/> says, and the changes of a concurrency key's Max and a rate limit, through the
/// registered <see cref="IThrottleManager"/>, else Bellhop's own.
/// </summary>
internal sealed class DashboardThrottles(DashboardStoreReads reads, DashboardActions actions)
{
    /// <summary>The most keys one page of the list holds.</summary>
    public const int PageSize = 100;

    /// <summary>Every query parameter the list read takes, as the OpenAPI document names them.</summary>
    public static readonly ImmutableArray<string> ListParameters = ["after"];

    /// <summary>The 400 detail when the node refuses the change.</summary>
    public const string NotValid = "The node refused this limit, so nothing was changed.";

    private const string _fixed = "fixed";
    private const string _sliding = "sliding";

    private static readonly ImmutableArray<string> _maxProperties = ["key", "max"];
    private static readonly ImmutableArray<string> _maxNumbers = ["max"];
    private static readonly ImmutableArray<string> _rateProperties = ["key", "limit", "window", "kind"];
    private static readonly ImmutableArray<string> _rateNumbers = ["limit"];

    // [d.]hh:mm:ss[.fffffff], as configuration and the notifications' durations write a TimeSpan.
    private static readonly ImmutableArray<string> _windowFormats =
    [
        @"hh\:mm\:ss",
        @"hh\:mm\:ss\.FFFFFFF",
        @"d\.hh\:mm\:ss",
        @"d\.hh\:mm\:ss\.FFFFFFF",
    ];

    /// <summary>
    /// <c>GET {path}/api/throttles</c>: a page of the throttle keys, ascending by key (ordinal): every key with a setting,
    /// and every concurrency key a processing job holds.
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
            // One more than the page holds, which says whether another page follows.
            var keys = await reads.ReadAsync(
                async c => await store.GetThrottleKeysAsync(after, PageSize + 1, c).ConfigureAwait(false) ?? throw new InvalidOperationException(
                    $"The store {store.GetType().FullName} returned nothing from GetThrottleKeysAsync."),
                ct).ConfigureAwait(false);
            var shown = keys.Take(PageSize).ToList();
            await reads.RespondAsync(context, writer =>
            {
                writer.WriteStartObject();
                writer.WriteStartArray("keys");
                foreach (var key in shown)
                {
                    WriteKey(writer, key);
                }

                writer.WriteEndArray();
                if (keys.Count > PageSize)
                {
                    writer.WriteString("next", shown[^1].Key);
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
    /// <c>POST {path}/api/throttles/max</c>: sets a concurrency key's Max, or removes it with a null max. The body must
    /// give max, so a client that leaves the property out does not turn the key into a mutex.
    /// </summary>
    public Task SetMaxAsync(HttpContext context) =>
        actions.RunAsync(context, "set concurrency key Max", DashboardRequestBody.MaxBytes, DashboardRequestBody.TooLarge, body =>
        {
            if (DashboardRequestBody.FindProblem(body, _maxProperties, _maxNumbers, out var values, out var given) is { } bodyProblem)
            {
                return DashboardAction.Refused(bodyProblem);
            }

            if (FindKeyProblem(values, out var key) is { } keyProblem)
            {
                return DashboardAction.Refused(keyProblem);
            }

            if (FindMaxProblem(values, given, out var max) is { } maxProblem)
            {
                return DashboardAction.Refused(maxProblem);
            }

            var described = max?.ToString(CultureInfo.InvariantCulture) ?? "none";
            return new DashboardAction($"concurrency key {DashboardActions.Quote(key)}", async (_, ct) => DashboardActionResult.Changed(
                await ChangeAsync(() => actions.Throttles.SetConcurrencyKeyMaxAsync(key, max, ct)).ConfigureAwait(false),
                $"set the Max to {described}",
                $"the Max already was {described}"));
        });

    /// <summary>
    /// <c>POST {path}/api/throttles/rate</c>: sets or replaces a rate-limit key's rate limit, or removes it when the body
    /// gives none of limit, window and kind.
    /// </summary>
    public Task SetRateAsync(HttpContext context) =>
        actions.RunAsync(context, "set rate limit", _rateProperties, _rateNumbers, values =>
        {
            if (FindKeyProblem(values, out var key) is { } keyProblem)
            {
                return DashboardAction.Refused(keyProblem);
            }

            if (FindRateProblem(values, out var limit) is { } rateProblem)
            {
                return DashboardAction.Refused(rateProblem);
            }

            var described = limit is null
                ? "none"
                : string.Create(CultureInfo.InvariantCulture, $"{limit.Limit} per {WindowText(limit.Window)} ({KindText(limit.Kind)} windows)");
            return new DashboardAction($"rate-limit key {DashboardActions.Quote(key)}", async (_, ct) => DashboardActionResult.Changed(
                await ChangeAsync(() => actions.Throttles.SetRateLimitAsync(key, limit, ct)).ConfigureAwait(false),
                $"set the rate limit to {described}",
                $"the rate limit already was {described}"));
        });

    private static void WriteKey(Utf8JsonWriter writer, ThrottleKeyState key)
    {
        writer.WriteStartObject();
        writer.WriteString("key", key.Key);
        if (key.ConcurrencyKeyMax is { } max)
        {
            writer.WriteNumber("max", max);
        }
        else
        {
            writer.WriteNull("max");
        }

        if (key.RateLimit is { } limit)
        {
            writer.WriteStartObject("rateLimit");
            writer.WriteNumber("limit", limit.Limit);
            writer.WriteString("window", WindowText(limit.Window));
            writer.WriteString("kind", KindText(limit.Kind));
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteNull("rateLimit");
        }

        writer.WriteNumber("running", key.Running);
        writer.WriteStartArray("holders");
        foreach (var holder in key.Holders ?? [])
        {
            writer.WriteStringValue(holder.Value);
        }

        writer.WriteEndArray();
        writer.WriteNumber("waiting", key.Waiting);
        if (key.WaitingSince is { } since)
        {
            writer.WriteString("waitingSince", since.ToUniversalTime());
        }
        else
        {
            writer.WriteNull("waitingSince");
        }

        writer.WriteEndObject();
    }

    private static string WindowText(TimeSpan window) => DashboardNotifications.DurationText(window);

    // A kind from a newer version has no name here, so the list answers 500 rather than guess one.
    private static string KindText(RateLimitWindow kind) => kind switch
    {
        RateLimitWindow.Fixed => _fixed,
        RateLimitWindow.Sliding => _sliding,
        _ => throw new InvalidOperationException($"The rate-limit window kind {kind} has no name in this dashboard."),
    };

    private static async Task<bool> ChangeAsync(Func<Task<bool>> change)
    {
        try
        {
            return await change().ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
            // The body was checked by the same rules, so only a manager with rules of its own gets here, before any change.
            throw new DashboardActionRefusedException(StatusCodes.Status400BadRequest, "NotValid", NotValid);
        }
    }

    private static string? FindPageProblem(string? queryString, out string? after)
    {
        after = null;
        if (DashboardQuery.FindProblem(queryString, ListParameters, "the throttles list", out var values) is { } problem)
        {
            return problem;
        }

        after = values.GetValueOrDefault("after");

        return after is not null && NewJob.FindIdentifierProblem(after, NewJob.MaxThrottleKeyLength) is { } afterProblem
            ? $"The query parameter after is not a throttle key. {afterProblem}"
            : null;
    }

    private static string? FindKeyProblem(IReadOnlyDictionary<string, string> values, out string key)
    {
        if (!values.TryGetValue("key", out var given))
        {
            key = string.Empty;
            return "The body has no key; give the throttle key.";
        }

        key = given;
        return NewJob.FindIdentifierProblem(key, NewJob.MaxThrottleKeyLength) is { } problem
            ? $"The body's key is not a throttle key a store keeps. {problem}"
            : null;
    }

    private static string? FindMaxProblem(Dictionary<string, string> values, HashSet<string> given, out int? max)
    {
        max = null;
        if (!given.Contains("max"))
        {
            return "The body has no max; give the Max, or null to remove it so the key is a mutex again.";
        }

        if (!values.TryGetValue("max", out var text))
        {
            return null;
        }

        if (!TryReadPositive(text, out var value))
        {
            return $"The body's max is not a whole number from 1 to {int.MaxValue}; send null to remove the Max, so the key is a mutex again.";
        }

        max = value;
        return null;
    }

    private static string? FindRateProblem(IReadOnlyDictionary<string, string> values, out RateLimit? limit)
    {
        limit = null;
        var given = _rateProperties.Count(p => p != "key" && values.ContainsKey(p));
        if (given == 0)
        {
            return null;
        }

        if (given < 3)
        {
            return "The body gives some of limit, window and kind; give all three to set a rate limit, or none of them to remove it.";
        }

        if (!TryReadPositive(values["limit"], out var starts))
        {
            return $"The body's limit is not a whole number from 1 to {int.MaxValue}.";
        }

        if (!TryReadWindow(values["window"], out var window))
        {
            return "The body's window is not a duration written as [d.]hh:mm:ss[.fffffff], such as 00:01:00, of 1 millisecond to " +
                "30 days in whole milliseconds.";
        }

        RateLimitWindow kind;
        switch (values["kind"])
        {
            case _fixed:
                kind = RateLimitWindow.Fixed;
                break;
            case _sliding:
                kind = RateLimitWindow.Sliding;
                break;
            default:
                return "The body's kind is not fixed or sliding.";
        }

        limit = new RateLimit(starts, window, kind);
        return null;
    }

    // A JSON number's text: an integer within int's range, with no fraction or exponent.
    private static bool TryReadPositive(string text, out int value) =>
        int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value) && value >= 1;

    // RateLimit's own rules: 1 millisecond to RateLimit.MaxWindow, in whole milliseconds.
    private static bool TryReadWindow(string text, out TimeSpan window)
    {
        window = default;

        // The fraction's F specifiers also take no digit at all, which would let a bare trailing '.' through.
        if (text.EndsWith('.'))
        {
            return false;
        }

        foreach (var format in _windowFormats)
        {
            if (TimeSpan.TryParseExact(text, format, CultureInfo.InvariantCulture, out window))
            {
                return window >= TimeSpan.FromMilliseconds(1)
                    && window <= RateLimit.MaxWindow
                    && window.Ticks % TimeSpan.TicksPerMillisecond == 0;
            }
        }

        return false;
    }
}
