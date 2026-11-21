using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Docs.Snippets.Recipes;

/// <summary>The snippet that registers MediatR and the bridge, wrapped in a method that gives it its builder.</summary>
public static class MediatRRegistration
{
    /// <summary>Registers MediatR's handlers and a worker that runs MediatR requests as jobs.</summary>
    /// <param name="builder">The application's builder.</param>
    public static void Register(WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        #region mediatr-registration
        builder.Services.AddMediatR(mediatr => mediatr.RegisterServicesFromAssemblyContaining<SendInvoice>());
        builder.Services.AddBellhop(bellhop => bellhop
            .AddJob<SendInvoice, SentThroughMediatR<SendInvoice>>()
            .UseMiddleware<MediatRBridge>(jobType => typeof(IBaseRequest).IsAssignableFrom(jobType))
            .AddWorker());
        #endregion
    }
}
