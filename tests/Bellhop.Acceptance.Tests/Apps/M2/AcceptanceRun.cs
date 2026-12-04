using Microsoft.AspNetCore.Authentication;

namespace AcceptanceM2;

/// <summary>What the acceptance run adds to the sample's host; none of it configures Bellhop.</summary>
public static class AcceptanceRun
{
    /// <summary>
    /// The stdin command protocol (<see cref="M2Commands"/>), the run's settings file when M2:Settings names one, read
    /// with reload on change so the run can change it while the node runs, and the sign-in of the run's dashboard users
    /// by bearer token.
    /// </summary>
    public static WebApplicationBuilder AddAcceptanceRun(this WebApplicationBuilder builder)
    {
        if (builder.Configuration["M2:Settings"] is { Length: > 0 } settings)
        {
            builder.Configuration.AddJsonFile(settings, optional: false, reloadOnChange: true);
        }

        builder.Services.AddAuthentication(AdminTokenHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, AdminTokenHandler>(AdminTokenHandler.SchemeName, configureOptions: null);
        builder.Services.AddSingleton<StoreServer>();
        builder.Services.AddSingleton<HoldGate>();
        builder.Services.AddSingleton<M2Commands>();
        builder.Services.AddHostedService<StdinCommands>();
        return builder;
    }
}
