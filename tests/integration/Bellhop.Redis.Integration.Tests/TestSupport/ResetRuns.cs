using System.Text.RegularExpressions;
using Bellhop.Jobs;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>What the tests of a run whose record a reset erased read of the server and of its recording.</summary>
internal static partial class ResetRuns
{
    private static readonly JobState[] _active =
        [JobState.Scheduled, JobState.Enqueued, JobState.Processing, JobState.Failed, JobState.Awaiting, JobState.Unroutable];

    /// <summary>
    /// The writes the scripts of <paramref name="lines"/> made, but for those of the generation part, to the generation
    /// hash and the reset record, which any script that reads the marker may make.
    /// </summary>
    public static List<AttributedLine> DataWrites(RedisTestScope scope, IReadOnlyList<AttributedLine> lines)
    {
        string[] marker = [scope.GenerationKey().ToString(), scope.ResetKey().ToString()];
        return [.. lines.Where(l => l.Line.IsLua && CallRecording.WriteCommands.Contains(l.Line.Command) && !(l.Line.Arguments.Count > 1 && marker.Contains(l.Line.Arguments[1])))];
    }

    /// <summary>The ids of the jobs under the scope's prefix in an active state whose hash names the unique key.</summary>
    public static async Task<IReadOnlyList<string>> ActiveHoldersAsync(RedisTestScope scope, string uniqueKey)
    {
        var holders = new List<string>();
        foreach (var key in await scope.KeysAsync())
        {
            if (JobKey().Match(key) is not { Success: true } match)
            {
                continue;
            }

            var fields = await scope.Server.AdminDatabase.HashGetAsync(key, ["state", "unique"]);
            if (!fields[0].IsNull && fields[1] == uniqueKey && _active.Contains((JobState)int.Parse((string)fields[0]!, System.Globalization.CultureInfo.InvariantCulture)))
            {
                holders.Add(match.Groups[1].Value);
            }
        }

        return holders;
    }

    /// <summary>The job's hash as the server holds it, by field.</summary>
    public static async Task<Dictionary<string, string>> HashAsync(IDatabase database, RedisKey key) =>
        (await database.HashGetAllAsync(key)).ToDictionary(e => (string)e.Name!, e => (string)e.Value!, StringComparer.Ordinal);

    [GeneratedRegex(@":job:([^:]+)$")]
    private static partial Regex JobKey();
}
