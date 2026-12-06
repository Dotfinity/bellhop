using Mediator;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Docs.Snippets.Recipes;

/// <summary>The snippet that registers Mediator and the bridge, wrapped in a method that gives it its builder.</summary>
public static class MediatorRegistration
{
    /// <summary>Registers Mediator's handlers and a worker that runs Mediator requests as jobs.</summary>
    /// <param name="builder">The application's builder.</param>
    public static void Register(WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        #region mediator-registration
        builder.Services.AddMediator();
        builder.Services.AddBellhop(bellhop => bellhop
            .AddJob<SendInvoice, SentThroughMediator<SendInvoice>>()
            .UseMiddleware<MediatorBridge>(jobType => typeof(IBaseRequest).IsAssignableFrom(jobType))
            .AddWorker());
        #endregion
    }
}
