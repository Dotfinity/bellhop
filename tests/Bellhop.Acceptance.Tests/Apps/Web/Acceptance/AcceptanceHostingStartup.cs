using Bellhop.Docs.GettingStarted.Acceptance;
using Microsoft.AspNetCore.Authentication;

[assembly: HostingStartup(typeof(AcceptanceHostingStartup))]

namespace Bellhop.Docs.GettingStarted.Acceptance;

/// <summary>
/// What the getting-started page leaves to the application around Program.cs: the email service its handler uses, the
/// authentication that signs the dashboard's Admins in, and a sign-up endpoint that calls the page's RegisterUser. None
/// of it is Bellhop code or configuration. It is a hosting startup of the entry assembly, which ASP.NET Core runs while
/// the builder is created, so Program.cs stays the page's, unchanged.
/// </summary>
public sealed class AcceptanceHostingStartup : IHostingStartup
{
    public void Configure(IWebHostBuilder builder) => builder.ConfigureServices(services =>
    {
        services.AddSingleton<IEmailSender, LoggingEmailSender>();
        services.AddTransient<RegisterUser>();
        services.AddAuthentication(AdminTokenHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, AdminTokenHandler>(AdminTokenHandler.SchemeName, configureOptions: null);
        services.AddTransient<IStartupFilter, SignUpEndpoint>();
    });
}
