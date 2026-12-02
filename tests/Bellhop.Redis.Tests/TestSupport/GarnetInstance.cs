using System.Globalization;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// One Garnet container, started with the flags a test needs and the suite's canary password. Garnet has no MONITOR, so
/// a test sees what the store wrote through <see cref="KeysAsync"/> rather than a recording.
/// </summary>
internal sealed class GarnetInstance : IAsyncDisposable
{
    private readonly string _container;

    private GarnetInstance(string container, string connectionString, ConnectionMultiplexer admin)
    {
        _container = container;
        ConnectionString = connectionString;
        Admin = admin;
    }

    /// <summary>The connection string of the server, without a client name.</summary>
    public string ConnectionString { get; }

    /// <summary>An admin connection (allowAdmin), for SCAN and CONFIG; never a store's.</summary>
    public ConnectionMultiplexer Admin { get; }

    /// <summary>Starts a container of <paramref name="image"/> with <paramref name="flags"/> and waits until it answers.</summary>
    public static async Task<GarnetInstance> StartAsync(string image, IReadOnlyList<string> flags, CancellationToken ct)
    {
        var port = RedisServer.FreePort();
        List<string> arguments =
        [
            "run", "--detach", "--rm", "--label", Docker.Label, "--publish", $"127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}:6379",
            image, "--auth", "Password", "--password", SecretScan.CanaryPassword, .. flags,
        ];
        string container;
        try
        {
            container = (await Docker.RunAsync(arguments, null, ct)).Trim();
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new InvalidOperationException(
                $"The Garnet tests need Docker to run {image} (set {GarnetServers.ImageVariable} for another image). {exception.Message}",
                exception);
        }

        try
        {
            var connectionString = $"127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)},password={SecretScan.CanaryPassword}";
            var options = ConfigurationOptions.Parse(connectionString);
            options.AllowAdmin = true;
            options.AbortOnConnectFail = false;
            options.ClientName = RedisServer.AdminName;
            var admin = await ConnectionMultiplexer.ConnectAsync(options);
            await RedisServer.WaitUntilReadyAsync(admin, ct);
            return new GarnetInstance(container, connectionString, admin);
        }
        catch
        {
            await Docker.RemoveAsync(container);
            throw;
        }
    }

    /// <summary>Every key on the server, read with SCAN.</summary>
    public async Task<IReadOnlyList<string>> KeysAsync()
    {
        var keys = new List<string>();
        await foreach (var key in Admin.GetServer(Admin.GetEndPoints()[0]).KeysAsync(0, "*", pageSize: 500))
        {
            keys.Add(key.ToString());
        }

        return keys;
    }

    public async ValueTask DisposeAsync()
    {
        await Admin.DisposeAsync();
        await Docker.RemoveAsync(_container);
    }
}
