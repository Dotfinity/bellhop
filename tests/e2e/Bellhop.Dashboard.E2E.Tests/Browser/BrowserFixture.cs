using Bellhop.Dashboard.Tests.Browser;
using Microsoft.Playwright;

[assembly: AssemblyFixture(typeof(BrowserFixture))]

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// One headless browser for the test assembly, launched when a browser test first asks for it, so the rest of the suite
/// runs without one. It is an installed browser reached through a Playwright channel, never one Playwright downloads:
/// <see cref="ChannelVariable"/> when set, else Edge on Windows and Chrome elsewhere. Each test gets a context of its own.
/// </summary>
public sealed class BrowserFixture : IAsyncDisposable
{
    public const string ChannelVariable = "BELLHOP_BROWSER_CHANNEL";

    private readonly SemaphoreSlim _launch = new(1, 1);
    private IPlaywright? _playwright;
    private IBrowser? _browser;

    public static string Channel =>
        Environment.GetEnvironmentVariable(ChannelVariable) is { Length: > 0 } channel ? channel
        : OperatingSystem.IsWindows() ? "msedge"
        : "chrome";

    /// <summary>A new context, the test's own: its own cookies, storage, routes and emulation.</summary>
    public async Task<IBrowserContext> NewContextAsync(BrowserNewContextOptions? options = null)
    {
        var browser = await BrowserAsync();
        return await browser.NewContextAsync(options);
    }

    public async ValueTask DisposeAsync()
    {
        if (_browser is not null)
        {
            await _browser.DisposeAsync();
        }

        _playwright?.Dispose();
        _launch.Dispose();
    }

    private async Task<IBrowser> BrowserAsync()
    {
        await _launch.WaitAsync(TestContext.Current.CancellationToken);
        try
        {
            if (_browser is not null)
            {
                return _browser;
            }

            _playwright ??= await Playwright.CreateAsync();
            try
            {
                _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Channel = Channel, Headless = true });
            }
            catch (PlaywrightException exception)
            {
                // Not a skip: CI must run these tests, so a missing browser fails them and says how to fix it.
                throw new InvalidOperationException(
                    $"The dashboard's browser tests could not launch the installed browser of channel \"{Channel}\". Install " +
                    $"Microsoft Edge or Google Chrome, or set {ChannelVariable} to the channel of an installed Chromium browser " +
                    "(msedge, chrome, chrome-beta, ...). Playwright's own browsers are not used.",
                    exception);
            }

            return _browser;
        }
        finally
        {
            _launch.Release();
        }
    }
}
