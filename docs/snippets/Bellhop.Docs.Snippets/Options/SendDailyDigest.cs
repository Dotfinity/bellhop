using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Docs.Snippets.Options;

/// <summary>Sends the daily digest, as the recurring options snippet's job.</summary>
[JobName("send-daily-digest")]
public sealed record SendDailyDigest : IJob;
