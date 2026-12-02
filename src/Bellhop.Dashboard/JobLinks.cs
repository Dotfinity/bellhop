using System.Net;
using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Serialization;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard;

/// <summary>
/// Computes a job's link from the one AddJobLink registered for its type on this dashboard, reading the job from its
/// stored payload. A link the page must not show is dropped, and logged where the application should know.
/// </summary>
/// <remarks>
/// Whether a URL holds a [Sensitive] value is decided by construction, not by searching the URL for it in every encoding
/// or transformation a function could apply: the function is called again with the job read from its payload without
/// its [Sensitive] members, which then have their defaults, and a URL that changes, or cannot be computed at all,
/// depends on them. A function whose URL changes from call to call is refused the same way. The URL is also searched
/// for the values as they are and in the URL encodings, a second line of defence.
/// </remarks>
internal sealed class JobLinks(MappedDashboard dashboard, JobRegistry jobs, JobPayloads payloads, PayloadMasks masks, ILogger logger)
{
    private const string NotHttp = "is not an absolute http or https URL";
    private const string HoldsSensitive = "holds the value of a [Sensitive] member of the job's payload";
    private const string CannotMask = "cannot be checked for [Sensitive] values: the job's payload cannot be read for them";

    private readonly string _display = DashboardPath.Display(dashboard.Path);

    /// <summary>The job's link, or null when it has none or none can be shown; <paramref name="texts"/> is the job's masking.</summary>
    public ShownJobLink? For(JobInfo job, JobMasking texts)
    {
        if (job.Name == HttpRequestJob.JobName
            || !jobs.TryResolve(job.Name, out var registration)
            || !dashboard.TryGetJobLink(registration.JobType, out var link))
        {
            return null;
        }

        var mask = masks.For(registration.JobType);
        string? withoutSensitive = null;
        if (texts.Withheld || !mask.TryRemoveSensitive(job.Payload, out withoutSensitive))
        {
            return Refused(job, CannotMask);
        }

        object stored;
        try
        {
            stored = payloads.Read(registration, job.Payload);
        }
        catch (JobPayloadException exception)
        {
            return Failed(job, exception);
        }

        Uri? url;
        try
        {
            url = link.Url(stored);
        }
        catch (Exception exception)
        {
            // The application's exception may quote the job's [Sensitive] values; for such a type only its type is logged.
            return Failed(job, exception, attach: mask.IsEmpty);
        }

        if (url is null)
        {
            return null;
        }

        if (!url.IsAbsoluteUri || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps))
        {
            return Refused(job, NotHttp);
        }

        if (!mask.IsEmpty)
        {
            object withoutValues;
            try
            {
                withoutValues = payloads.Read(registration, withoutSensitive);
            }
            catch (JobPayloadException exception)
            {
                return Failed(job, exception);
            }

            Uri? withoutValuesUrl;
            try
            {
                withoutValuesUrl = link.Url(withoutValues);
            }
            catch (Exception)
            {
                // It computes the URL from the job's [Sensitive] values, and cannot without them; its exception may quote
                // what it was computing, so it is not logged.
                return Refused(job, HoldsSensitive);
            }

            if (withoutValuesUrl is null || !string.Equals(withoutValuesUrl.OriginalString, url.OriginalString, StringComparison.Ordinal))
            {
                return Refused(job, HoldsSensitive);
            }
        }

        var shown = url.AbsoluteUri;
        string[] forms = [url.OriginalString, shown, Uri.UnescapeDataString(shown), WebUtility.UrlDecode(shown)];
        return forms.Any(form => texts.Show(form) != form) ? Refused(job, HoldsSensitive) : new ShownJobLink(link.Text, shown);
    }

    // A JobPayloadException never quotes stored values, so it is attached whole.
    private ShownJobLink? Failed(JobInfo job, Exception exception, bool attach = true)
    {
        DashboardLog.JobLinkFailed(logger, _display, job.Name, exception.GetType().FullName ?? exception.GetType().Name, attach ? exception : null);
        return null;
    }

    private ShownJobLink? Refused(JobInfo job, string reason)
    {
        DashboardLog.JobLinkRefused(logger, _display, job.Name, reason);
        return null;
    }
}
