namespace Bellhop.Dashboard.JobLinks;

/// <summary>A job's link as its detail shows it: the registered text and the URL computed from the job, already checked.</summary>
internal sealed record ShownJobLink(string Text, string Url);
