using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Bellhop.Dashboard.Actions;
using Bellhop.Dashboard.Views;
using Bellhop.Storage;
using Microsoft.AspNetCore.Http;

namespace Bellhop.Dashboard.Endpoints;

/// <summary>
/// The JSON API's store reset: the reset the store records, read as <see cref="DashboardStoreReads"/> says, and its
/// acknowledgement, which only the store takes, so any node serving the dashboard can make it. Until it is
/// acknowledged, runtime state the reset erased may be missing unnoticed and every node reports Degraded.
/// </summary>
internal sealed class DashboardStoreReset(DashboardStoreReads reads, DashboardActions actions)
{
    /// <summary>The 404 detail when the store records no reset.</summary>
    public const string NoneRecorded = "The store records no reset, so nothing was acknowledged.";

    /// <summary>The 409 detail when the store records a reset other than the one named.</summary>
    public const string AnotherRecorded =
        "The store records another reset, not the one named, so nothing was acknowledged; review that reset and acknowledge it.";

    private static readonly ImmutableArray<string> _resetAtOnly = ["resetAt"];

    /// <summary><c>GET {path}/api/store/reset</c>: the recorded reset; null for none, or for a store that records none.</summary>
    public Task WriteAsync(HttpContext context) =>
        reads.ServeAsync(context, async (store, ct) =>
        {
            var reset = store is IResetRecordingStore recording
                ? await reads.ReadAsync(recording.ReadResetAsync, ct).ConfigureAwait(false)
                : null;
            await reads.RespondAsync(context, writer => Write(writer, reset)).ConfigureAwait(false);
        });

    /// <summary>
    /// <c>POST {path}/api/store/reset/acknowledge</c>: acknowledges the reset the body names, the one the operator saw, so
    /// a reset detected after they looked is not acknowledged unseen. Acknowledging it again changes nothing.
    /// </summary>
    public Task AcknowledgeAsync(HttpContext context) =>
        actions.RunAsync(context, "acknowledge store reset", _resetAtOnly, values =>
            FindResetAtProblem(values, out var resetAt) is { } problem
                ? DashboardAction.Refused(problem)
                : new DashboardAction(Target(resetAt), async (store, ct) =>
                {
                    if (store is not IResetRecordingStore recording)
                    {
                        throw new DashboardActionRefusedException(StatusCodes.Status409Conflict, "NotSupported", DashboardActions.NotSupported);
                    }

                    var acknowledgement = await recording.AcknowledgeResetAsync(resetAt, ct).ConfigureAwait(false);
                    var logged = acknowledgement.Outcome switch
                    {
                        StoreResetAcknowledgementOutcome.Acknowledged => "acknowledged",
                        StoreResetAcknowledgementOutcome.AlreadyAcknowledged => "already acknowledged",
                        StoreResetAcknowledgementOutcome.NoneRecorded =>
                            throw new DashboardActionRefusedException(StatusCodes.Status404NotFound, "NoneRecorded", NoneRecorded),
                        StoreResetAcknowledgementOutcome.AnotherRecorded =>
                            throw new DashboardActionRefusedException(StatusCodes.Status409Conflict, "AnotherRecorded", AnotherRecorded),
                        var other => throw new InvalidOperationException(
                            $"The store {store.GetType().FullName} answered the acknowledgement with {other}, which the dashboard has no answer for."),
                    };
                    return new DashboardActionResult(logged, writer => Write(writer, acknowledgement.Reset));
                }));

    private static void Write(Utf8JsonWriter writer, StoreReset? reset)
    {
        writer.WriteStartObject();
        if (reset is null)
        {
            writer.WriteNull("reset");
        }
        else
        {
            writer.WriteStartObject("reset");
            writer.WriteString("resetAt", reset.ResetAt.ToUniversalTime());
            writer.WriteBoolean("acknowledged", reset.Acknowledged);
            if (reset.AcknowledgedAt is { } acknowledgedAt)
            {
                writer.WriteString("acknowledgedAt", acknowledgedAt.ToUniversalTime());
            }
            else
            {
                writer.WriteNull("acknowledgedAt");
            }

            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    private static string Target(DateTimeOffset resetAt) =>
        string.Create(CultureInfo.InvariantCulture, $"{resetAt.ToUniversalTime():O}");

    private static string? FindResetAtProblem(IReadOnlyDictionary<string, string> values, out DateTimeOffset resetAt)
    {
        resetAt = default;
        if (!values.TryGetValue("resetAt", out var text))
        {
            return "The body has no resetAt; give the resetAt of the reset to acknowledge, as GET store/reset answers it.";
        }

        return IsoTimeText.TryParse(text, out resetAt)
            ? null
            : "The body's resetAt is not an ISO 8601 date and time with its offset or Z, such as 2026-11-21T09:50:00.123456Z.";
    }
}
