namespace Bellhop.Dashboard.JobLinks;

/// <summary>A job link an application registered with AddJobLink: for jobs of <paramref name="JobType"/>, the link's text and URL.</summary>
internal sealed record JobLinkRegistration(Type JobType, string Text, Func<object, Uri?> Url);
