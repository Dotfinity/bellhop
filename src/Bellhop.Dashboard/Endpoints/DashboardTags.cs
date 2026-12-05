using System.Collections.Immutable;
using System.Globalization;
using Bellhop.Dashboard.Actions;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.AspNetCore.Http;

namespace Bellhop.Dashboard.Endpoints;

/// <summary>
/// The JSON API's tags: each tag in use with its job counts, read from the store as <see cref="DashboardStoreReads"/>
/// says, and the bulk requeue, cancel and delete of the jobs with a tag, through Bellhop's own client.
/// </summary>
/// <remarks>
/// The bulk actions are internal to Bellhop's own <see cref="JobClient"/>, bounded to one snapshot of the tag's jobs per
/// request, so a replaced <see cref="IJobClient"/> is not called, as for launches.
/// </remarks>
internal sealed class DashboardTags(DashboardStoreReads reads, DashboardActions actions)
{
    /// <summary>The most tags one page of the list holds.</summary>
    public const int PageSize = 100;

    /// <summary>Every query parameter the list read takes, as the OpenAPI document names them.</summary>
    public static readonly ImmutableArray<string> ListParameters = ["after"];

    /// <summary>The 400 detail of a cursor the store does not give.</summary>
    public const string UnknownCursor = "The query parameter after is not the next of an earlier page of the tags list.";

    private static readonly ImmutableArray<string> _properties = ["tag", "after"];

    /// <summary><c>GET {path}/api/tags</c>: a page of the tags in use, in the store's order.</summary>
    public async Task WriteListAsync(HttpContext context)
    {
        if (FindPageProblem(context.Request.QueryString.Value, out var page) is { } problem)
        {
            await DashboardResponses.ProblemAsync(context, StatusCodes.Status400BadRequest, problem).ConfigureAwait(false);
            return;
        }

        await reads.ServeAsync(context, async (store, ct) =>
        {
            var (list, refused) = await reads.ReadAsync<(TagSummaryList? List, bool Refused)>(async c =>
            {
                try
                {
                    return (await store.GetTagSummariesAsync(page, c).ConfigureAwait(false) ?? throw new InvalidOperationException(
                        $"The store {store.GetType().FullName} returned nothing from GetTagSummariesAsync."), false);
                }
                catch (ArgumentException) when (page.After is not null)
                {
                    // The cursor is well formed but not one this store gives, such as another store's: the request's fault.
                    // The first page sends no cursor, so there the exception is the store's failure.
                    return (null, true);
                }
            }, ct).ConfigureAwait(false);
            if (refused || list is null)
            {
                await DashboardResponses.ProblemAsync(context, StatusCodes.Status400BadRequest, UnknownCursor).ConfigureAwait(false);
                return;
            }

            await reads.RespondAsync(context, writer =>
            {
                writer.WriteStartObject();
                writer.WriteStartArray("tags");
                foreach (var tag in list.Tags ?? [])
                {
                    writer.WriteStartObject();
                    writer.WriteString("tag", tag.Tag);
                    writer.WriteNumber("jobs", tag.Jobs);
                    writer.WriteNumber("succeeded", tag.Succeeded);
                    writer.WriteNumber("failed", tag.DeadLettered);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                if (list.Next is { } next)
                {
                    writer.WriteString("next", next);
                }
                else
                {
                    writer.WriteNull("next");
                }

                writer.WriteEndObject();
            }).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary><c>POST {path}/api/tags/requeue</c>.</summary>
    public Task RequeueAsync(HttpContext context) =>
        RunAsync(context, "requeue jobs by tag", "requeued", (client, tag, after, ct) => client.RequeueTaggedAsync(tag, after, ct));

    /// <summary><c>POST {path}/api/tags/cancel</c>.</summary>
    public Task CancelAsync(HttpContext context) =>
        RunAsync(context, "cancel jobs by tag", "cancelled", (client, tag, after, ct) => client.CancelTaggedAsync(tag, after, ct));

    /// <summary><c>POST {path}/api/tags/delete</c>.</summary>
    public Task DeleteAsync(HttpContext context) =>
        RunAsync(context, "delete jobs by tag", "deleted", (client, tag, after, ct) => client.DeleteTaggedAsync(tag, after, ct));

    private Task RunAsync(
        HttpContext context, string action, string done, Func<JobClient, string, JobId?, CancellationToken, Task<TaggedJobsBatch>> act) =>
        actions.RunAsync(context, action, _properties, values =>
            FindBodyProblem(values, out var tag, out var after) is { } problem
                ? DashboardAction.Refused(problem)
                : new DashboardAction(Target(tag, after), async (_, ct) =>
                {
                    // The body's tag was checked by the core's own rule, so an exception here, an ArgumentException
                    // included, comes after jobs may have changed: it is a failure, not a refusal.
                    var batch = await act(actions.BellhopClient, tag, after, ct).ConfigureAwait(false);
                    var next = batch.Next;
                    var logged = string.Create(
                        CultureInfo.InvariantCulture,
                        $"{done} {batch.Changed}, skipped {batch.Skipped} ({batch.SkippedKeyHeld} whose unique key is held){(next is null ? string.Empty : $", more remain after job {next}")}");
                    return new DashboardActionResult(logged, writer =>
                    {
                        writer.WriteStartObject();
                        writer.WriteNumber("changed", batch.Changed);
                        writer.WriteNumber("skipped", batch.Skipped);
                        writer.WriteNumber("skippedKeyHeld", batch.SkippedKeyHeld);
                        writer.WriteBoolean("more", batch.More);
                        if (next is null)
                        {
                            writer.WriteNull("next");
                        }
                        else
                        {
                            writer.WriteString("next", next.Value);
                        }

                        writer.WriteEndObject();
                    });
                }, singleWrite: false));

    private static string? FindPageProblem(string? queryString, out TagSummaryPage page)
    {
        page = new TagSummaryPage(PageSize);
        if (DashboardQuery.FindProblem(queryString, ListParameters, "the tags list", out var values) is { } problem)
        {
            return problem;
        }

        var after = values.GetValueOrDefault("after");

        if (after is null)
        {
            return null;
        }

        if (StoreText.FindProblem(after, TagSummaryPage.MaxAfterLength, allowBlank: true) is { } afterProblem)
        {
            return $"The query parameter after is not a cursor of the tags list. {afterProblem}";
        }

        page = new TagSummaryPage(PageSize, after);
        return null;
    }

    private static string? FindBodyProblem(IReadOnlyDictionary<string, string> values, out string tag, out JobId? after)
    {
        after = null;
        if (!values.TryGetValue("tag", out var given))
        {
            tag = string.Empty;
            return "The body has no tag; give the tag whose jobs to act on.";
        }

        tag = given;
        if (StoreText.FindProblem(tag, IJobIndex.MaxValueLength, allowBlank: true) is { } tagProblem)
        {
            return $"The body's tag is not a value the index keeps. {tagProblem}";
        }

        return values.TryGetValue("after", out var afterText) && !JobId.TryCreate(afterText, out after)
            ? $"The body's after is not a job id: ids are 1 to {JobId.MaxLength} characters of a-z, 0-9, '-' and '_'."
            : null;
    }

    // The tag is escaped, as it may hold control characters; an id is a-z, 0-9, '-' and '_' only, so it needs no quoting.
    private static string Target(string tag, JobId? after) =>
        $"the jobs tagged {DashboardActions.Quote(tag)}{(after is null ? string.Empty : $", after job {after}")}";
}
