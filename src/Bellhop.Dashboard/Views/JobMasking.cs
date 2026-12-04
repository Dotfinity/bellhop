using System.Diagnostics.CodeAnalysis;
using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Serialization;

namespace Bellhop.Dashboard.Views;

/// <summary>
/// How the dashboard shows one job's payload and every other free text of it, worked out once from its payload, which
/// never changes. The payload's [Sensitive] members are masked structurally, and their values wherever else a text
/// quotes them: the parameters' values, the attempts' failures, the progress message and the log lines. When the payload
/// may hold such values but they cannot be told apart, each of those texts is replaced by
/// <see cref="PayloadMask.UnmaskableText"/>, so nothing is shown that could quote one.
/// </summary>
internal sealed class JobMasking
{
    private readonly SensitiveValueMasker? _masker;
    private readonly bool _withheld;

    private JobMasking(string payload, SensitiveValueMasker? masker, bool withheld)
    {
        Payload = payload;
        _masker = masker;
        _withheld = withheld;
    }

    /// <summary>The payload as the dashboard shows it.</summary>
    public string Payload { get; }

    /// <summary>Whether the payload may hold [Sensitive] values that cannot be told apart, so every free text is withheld.</summary>
    public bool Withheld => _withheld;

    /// <summary>The masking of <paramref name="job"/> by <paramref name="mask"/>, its type's.</summary>
    public static JobMasking For(JobInfo job, PayloadMask mask)
    {
        var withheld = !mask.TryGetMasker(job.Payload, out var masker);

        // An HTTP job's payload is masked by its job name, not its registration, which a dashboard-only node may not have.
        var payload = job.Name == HttpRequestJob.JobName ? HttpJobMasking.MaskPayload(job.Payload) : mask.MaskJson(job.Payload);
        return new JobMasking(payload, masker, withheld);
    }

    /// <summary>A free text of the job as it is shown. A null or empty text is kept, as it quotes nothing.</summary>
    [return: NotNullIfNotNull(nameof(text))]
    public string? Show(string? text) =>
        string.IsNullOrEmpty(text) ? text
        : _withheld ? PayloadMask.UnmaskableText
        : _masker is null ? text
        : _masker.Mask(text);
}
