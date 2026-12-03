extern alias WebApp;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Bellhop.Samples.Tests;

/// <summary>
/// The web app's own Program.cs, built as `dotnet run` builds it in Development, where the container checks on start
/// that every registered service, the job handlers included, can be created.
/// </summary>
public sealed class WebAppStartupTests
{
    [Fact]
    [Trait("Req", "NFR-27")]
    public async Task TheWebApp_StartsInDevelopment_WithEveryServiceItRegistersBuildable()
    {
        // The store is not reached: the node keeps retrying in the background.
        await using var factory = new WebApplicationFactory<WebApp::Program>().WithWebHostBuilder(web => web
            .UseEnvironment("Development")
            .UseSetting("ConnectionStrings:Default", "Host=127.0.0.1;Port=1;Database=orders;Username=orders;Password=unused"));

        var start = () => factory.Services;

        start.Should().NotThrow();
    }
}
