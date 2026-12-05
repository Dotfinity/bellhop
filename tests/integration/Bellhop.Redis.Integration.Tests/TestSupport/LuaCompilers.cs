namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// The Lua 5.1 and 5.4 compilers, in a container of <see cref="ImageVariable"/> (<see cref="DefaultImage"/> when unset)
/// with Alpine's lua5.1 and lua5.4 packages, started for the test class and removed after it. Redis and Valkey run
/// Lua 5.1; Dragonfly runs Lua 5.4.
/// </summary>
public sealed class LuaCompilers : IAsyncLifetime
{
    public const string ImageVariable = "BELLHOP_LUA_IMAGE";
    public const string DefaultImage = "alpine:3.22";

    private string? _container;

    public async ValueTask InitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var image = Environment.GetEnvironmentVariable(ImageVariable) is { Length: > 0 } configured ? configured : DefaultImage;
        try
        {
            _container = (await Docker.RunAsync(["run", "--detach", "--rm", "--label", Docker.Label, image, "sleep", "3600"], null, ct)).Trim();
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new InvalidOperationException($"The Lua compile check needs Docker to run {image}. {exception.Message}", exception);
        }

        // An image with both compilers is used as it is; the default one gets them from Alpine's packages, over the network.
        if ((await Docker.TryRunAsync(["exec", _container, "which", "luac5.1", "luac5.4"], null, ct)).ExitCode == 0)
        {
            return;
        }

        var (exitCode, _, error) = await Docker.TryRunAsync(["exec", _container, "apk", "add", "--no-cache", "lua5.1", "lua5.4"], null, ct);
        if (exitCode != 0)
        {
            await Docker.RemoveAsync(_container);
            _container = null;
            throw new InvalidOperationException(
                $"The Lua compile check could not install lua5.1 and lua5.4 in {image}, which needs the network: {error.Trim()} " +
                $"Set {ImageVariable} to an image that has luac5.1 and luac5.4 installed.");
        }
    }

    /// <summary>Compiles the source with luac of the version ("5.1" or "5.4") without running it; null when it compiles, else the compiler's error.</summary>
    public async Task<string?> CompileAsync(string version, string source)
    {
        var (exitCode, _, error) = await Docker.TryRunAsync(
            ["exec", "--interactive", _container!, $"luac{version}", "-p", "-"], source, TestContext.Current.CancellationToken);
        return exitCode == 0 ? null : error.Trim();
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await Docker.RemoveAsync(_container);
        }
    }
}
