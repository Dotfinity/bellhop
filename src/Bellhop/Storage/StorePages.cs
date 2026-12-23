namespace Bellhop.Storage;

/// <summary>
/// The bounds and argument checks every store applies to the paged reads of <see cref="IJobStore"/>, which page by a
/// name or an id after a cursor, and to the bulk reads of one page's records.
/// </summary>
internal static class StorePages
{
    /// <summary>
    /// The most records one paged read returns, and the most names one bulk read of a page's records takes: a page of
    /// the largest size and one more record, which tells whether another page follows, fit with room to spare.
    /// </summary>
    public const int MaxCount = 1000;

    /// <exception cref="ArgumentException"><paramref name="after"/> is not a node id every store can keep.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is outside 1 to <see cref="MaxCount"/>.</exception>
    public static void ValidateNodePage(string? after, int maxCount) =>
        ValidatePage(after, maxCount, JobTransition.FindNodeProblem, "node id");

    /// <exception cref="ArgumentException"><paramref name="after"/> is not a recurring job name every store can keep.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is outside 1 to <see cref="MaxCount"/>.</exception>
    public static void ValidateRecurringJobPage(string? after, int? maxCount) =>
        ValidatePage(after, maxCount ?? MaxCount, FindRecurringNameProblem, "recurring job name");

    /// <exception cref="ArgumentNullException"><paramref name="dashboard"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="dashboard"/> is not a key's dashboard (<see cref="NewApiKey.Dashboard"/>), or <paramref name="after"/>
    /// is not a key name (<see cref="NewApiKey.Name"/>).
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is outside 1 to <see cref="MaxCount"/>.</exception>
    public static void ValidateApiKeyPage(string dashboard, string? after, int maxCount)
    {
        ArgumentNullException.ThrowIfNull(dashboard);
        if (NewApiKey.FindDashboardProblem(dashboard) is { } problem)
        {
            throw new ArgumentException($"The dashboard is not one a key can be created on. {problem}", nameof(dashboard));
        }

        ValidatePage(after, maxCount, NewApiKey.FindNameProblem, "key name");
    }

    /// <exception cref="ArgumentException"><paramref name="after"/> is not a queue name every store can keep.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is outside 1 to <see cref="MaxCount"/>.</exception>
    public static void ValidateQueuePage(string? after, int maxCount) =>
        ValidatePage(after, maxCount, static queue => NewJob.FindIdentifierProblem(queue, NewJob.MaxQueueLength), "queue name");

    /// <summary>Checks the nodes of a bulk read of samples; returns each once, in the order first given.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="nodes"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="nodes"/> holds more than <see cref="MaxCount"/> entries, a null, or a text that is not a node id
    /// every store can keep.
    /// </exception>
    public static IReadOnlyList<string> ValidateNodes(IReadOnlyCollection<string> nodes, string parameterName) =>
        ValidateNames(nodes, JobTransition.FindNodeProblem, "node id", parameterName);

    /// <summary>Checks the names of a bulk read of recurring jobs; returns each once, in the order first given.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="names"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="names"/> holds more than <see cref="MaxCount"/> entries, a null, or a text that is not a recurring
    /// job name every store can keep.
    /// </exception>
    public static IReadOnlyList<string> ValidateRecurringJobNames(IReadOnlyCollection<string> names, string parameterName) =>
        ValidateNames(names, FindRecurringNameProblem, "recurring job name", parameterName);

    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is not a recurring job name every store can keep.</exception>
    public static void ValidateRecurringJobName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (FindRecurringNameProblem(name) is { } problem)
        {
            throw new ArgumentException($"The name is not a valid recurring job name. {problem}", nameof(name));
        }
    }

    // A recurring job is named as a job is (RecurringJobRecord's own check).
    private static string? FindRecurringNameProblem(string name) => NewJob.FindIdentifierProblem(name, NewJob.MaxNameLength);

    private static void ValidatePage(string? after, int maxCount, Func<string, string?> findProblem, string what)
    {
        if (after is not null && findProblem(after) is { } problem)
        {
            throw new ArgumentException($"The cursor is not a valid {what}. {problem}", nameof(after));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxCount, MaxCount);
    }

    private static string[] ValidateNames(IReadOnlyCollection<string> names, Func<string, string?> findProblem, string what, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(names, parameterName);
        if (names.Count > MaxCount)
        {
            throw new ArgumentException($"A read takes at most {MaxCount} of them; this one has {names.Count}.", parameterName);
        }

        var distinct = new List<string>(names.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var position = 0;
        foreach (var name in names)
        {
            if (name is null)
            {
                throw new ArgumentException($"The entry at position {position} is null.", parameterName);
            }

            if (findProblem(name) is { } problem)
            {
                throw new ArgumentException($"The entry at position {position} is not a valid {what}. {problem}", parameterName);
            }

            if (seen.Add(name))
            {
                distinct.Add(name);
            }

            position++;
        }

        return [.. distinct];
    }
}
