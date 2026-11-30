using Bellhop.Hosting;
using Bellhop.Storage;
using Microsoft.Extensions.Options;

namespace Bellhop.Jobs;

/// <summary>
/// The startup check that a configured correlation-id header can be read: without an <see cref="IRequestHeaders"/>,
/// every job would silently fall back to the next source, so the start fails instead.
/// </summary>
internal sealed class CorrelationHeaderCheck(IOptions<BellhopOptions> options, IServiceProvider services) : INodeStartupStep
{
    public NodeStartupStage Stage => NodeStartupStage.NeedsNoStore;

    public Task RunAsync(IJobStore? store, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (options.Value.CorrelationIdHeader is not null && !CorrelationCapture.HasHeaderReader(services))
        {
            throw new InvalidOperationException(
                $"{BellhopOptions.SectionName}:{nameof(BellhopOptions.CorrelationIdHeader)} is set, but no {nameof(IRequestHeaders)} " +
                "is registered to read the header. Register one, such as services.AddSingleton<IRequestHeaders, " +
                "HttpRequestHeaders>() over IHttpContextAccessor, or remove the option.");
        }

        return Task.CompletedTask;
    }
}
