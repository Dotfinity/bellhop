using System.Net;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.Views;
using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Serialization;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.JobLinks;

/// <summary>
/// Computes a job's link from the one AddJobLink registered for its type on this dashboard, reading the job from its
/// stored payload. A link the page must not show is dropped, and logged where the application should know.
/// </summary>
/// <remarks>
/// Whether a URL holds a [Sensitive] value is decided by construction, not by searching the URL for it in every encoding
/// or transformation a function could apply: the function is called again with the job read from its payload without
/// its [Sensitive] members, which then have their defaults, and a URL that changes, or cannot be computed at all,
/// depends on them. A function whose URL changes from call to call is refused the same way. The URL is also searched
/// for the values as they are and in the URL encodings, a second line of defence that fails closed: a URL that holds
/// the text of a short value by chance is refused too, with a reason of its own.
/// </remarks>
internal sealed class JobLinks(MappedDashboard dashboard, JobRegistry jobs, JobPayloads payloads, PayloadMasks masks, TimeProvider time, ILogger logger)
{
    private const int _failedEvent = 3017;
    private const int _refusedEvent = 3018;
    private const string _payloadUnreadable = "payload";
    private const string _functionThrew = "function";
    private const string _notHttp = "is not an absolute http or https URL";
    private const string _dependsOnSensitive = "depends on a [Sensitive] member of the job's payload";
    private const string _containsSensitiveText = "contains text equal to the value of a [Sensitive] member of the job's payload";
    private const string _cannotMask = "cannot be checked for [Sensitive] values: the job's payload cannot be read for them";
    private const string _cannotReadWithout = "cannot be checked: the job cannot be read without its [Sensitive] members";

    private readonly string _display = DashboardPath.Display(dashboard.Path);
    private readonly JobLinkWarnings _warnings = new(time);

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
            return Refused(job, registration.JobType, _cannotMask);
        }

        object stored;
        try
        {
            stored = payloads.Read(registration, job.Payload);
        }
        catch (JobPayloadException exception)
        {
            return Failed(job, registration.JobType, _payloadUnreadable, exception);
        }

        Uri? url;
        try
        {
            url = link.Url(stored);
        }
        catch (Exception exception)
        {
            // The application's exception may quote the job's [Sensitive] values; for such a type only its type is logged.
            return Failed(job, registration.JobType, _functionThrew, exception, attach: mask.IsEmpty);
        }

        if (url is null)
        {
            return null;
        }

        if (!url.IsAbsoluteUri || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps))
        {
            return Refused(job, registration.JobType, _notHttp);
        }

        if (!mask.IsEmpty)
        {
            object withoutValues;
            try
            {
                withoutValues = payloads.Read(registration, withoutSensitive);
            }
            catch (JobPayloadException)
            {
                // The stored payload was read, so the type's own rules, such as a required [Sensitive] member, refuse it.
                return Refused(job, registration.JobType, _cannotReadWithout);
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
                return Refused(job, registration.JobType, _dependsOnSensitive);
            }

            if (withoutValuesUrl is null || !string.Equals(withoutValuesUrl.OriginalString, url.OriginalString, StringComparison.Ordinal))
            {
                return Refused(job, registration.JobType, _dependsOnSensitive);
            }
        }

        var shown = url.AbsoluteUri;
        string[] forms = [url.OriginalString, shown, Uri.UnescapeDataString(shown), WebUtility.UrlDecode(shown)];
        return forms.Any(form => texts.Show(form) != form)
            ? Refused(job, registration.JobType, _containsSensitiveText)
            : new ShownJobLink(link.Text, shown);
    }

    // A JobPayloadException never quotes stored values, so it is attached whole.
    private ShownJobLink? Failed(JobInfo job, Type jobType, string cause, Exception exception, bool attach = true)
    {
        var level = _warnings.LevelFor(jobType, _failedEvent, cause);
        var exceptionType = exception.GetType().FullName ?? exception.GetType().Name;
        var attached = attach ? exception : null;
        DashboardLog.JobLinkFailed(logger, level, _display, job.Name, exceptionType, attached);
        return null;
    }

    private ShownJobLink? Refused(JobInfo job, Type jobType, string reason)
    {
        var level = _warnings.LevelFor(jobType, _refusedEvent, reason);
        DashboardLog.JobLinkRefused(logger, level, _display, job.Name, reason);
        return null;
    }
}
