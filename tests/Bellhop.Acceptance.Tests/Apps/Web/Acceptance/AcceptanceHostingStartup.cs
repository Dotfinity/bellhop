using Bellhop.Docs.GettingStarted.Acceptance;
using Microsoft.AspNetCore.Authentication;

[assembly: HostingStartup(typeof(AcceptanceHostingStartup))]

namespace Bellhop.Docs.GettingStarted.Acceptance;

/// <summary>
/// What a Production run of the getting-started application needs beyond the page: the page's sign-up and sign-in are
/// Development stand-ins, so the run signs its Admins in with a bearer token and registers users at its own endpoint,
/// which calls the page's RegisterUser. None of it is Bellhop code or configuration. It is a hosting startup of the
/// entry assembly, which ASP.NET Core runs while the builder is created, so Program.cs stays the page's, unchanged.
/// </summary>
public sealed class AcceptanceHostingStartup : IHostingStartup
{
    public void Configure(IWebHostBuilder builder) => builder.ConfigureServices(services =>
    {
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, AdminTokenHandler>(AdminTokenHandler.SchemeName, configureOptions: null);
        // Program.cs makes the page's cookie the default after this runs; the token must win for the run's requests.
        services.PostConfigure<AuthenticationOptions>(options => options.DefaultScheme = AdminTokenHandler.SchemeName);
        services.AddTransient<IStartupFilter, SignUpEndpoint>();
    });
}
