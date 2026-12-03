using System.ComponentModel.DataAnnotations;
using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Docs.Snippets.Operations;

#region launch-job
public enum ReportFormat
{
    Pdf,
    Csv,
}

[JobName("send-report")]
public sealed record SendReport(
    [Display(Name = "Report title")][Required][StringLength(80)] string Title,
    [Display(Name = "Send to")][Required][EmailAddress] string Recipient,
    [Range(1, 10)] int Copies,
    ReportFormat Format,
    DateTimeOffset? NotBefore,
    [Sensitive] string? ShareToken) : IJob;
#endregion

public sealed class SendReportHandler : IJobHandler<SendReport>
{
    public Task HandleAsync(SendReport job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
}
