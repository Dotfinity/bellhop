namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// Three Garnet containers of one test class's own, of <see cref="ImageVariable"/> (<see cref="DefaultImage"/> when
/// unset): one without scripting, one with scripting (--lua), and one with scripting and an append-only file (--aof).
/// </summary>
public sealed class GarnetServers : IAsyncLifetime
{
    public const string ImageVariable = "BELLHOP_GARNET_IMAGE";
    public const string DefaultImage = "ghcr.io/microsoft/garnet:2.2.14";

    private GarnetInstance? _withoutScripting;
    private GarnetInstance? _withScripting;
    private GarnetInstance? _withAof;

    /// <summary>Garnet started without --lua: EVAL answers that Lua scripting is disabled.</summary>
    internal GarnetInstance WithoutScripting => _withoutScripting!;

    /// <summary>Garnet started with --lua and no append-only file.</summary>
    internal GarnetInstance WithScripting => _withScripting!;

    /// <summary>Garnet started with --lua, --aof and --aof-commit-wait.</summary>
    internal GarnetInstance WithAof => _withAof!;

    public async ValueTask InitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var image = Environment.GetEnvironmentVariable(ImageVariable) is { Length: > 0 } configured ? configured : DefaultImage;
        var starts = new[]
        {
            GarnetInstance.StartAsync(image, [], ct),
            GarnetInstance.StartAsync(image, ["--lua"], ct),
            GarnetInstance.StartAsync(image, ["--lua", "--aof", "--aof-commit-wait"], ct),
        };
        try
        {
            await Task.WhenAll(starts);
        }
        catch
        {
            // A fixture that fails to start may never be disposed: nothing it started is left running.
            foreach (var start in starts.Where(s => s.IsCompletedSuccessfully))
            {
                await start.Result.DisposeAsync();
            }

            throw;
        }

        (_withoutScripting, _withScripting, _withAof) = (starts[0].Result, starts[1].Result, starts[2].Result);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var instance in new[] { _withoutScripting, _withScripting, _withAof })
        {
            if (instance is not null)
            {
                await instance.DisposeAsync();
            }
        }
    }
}
