using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Bellhop.Hosting;

/// <summary>
/// Reads a <see cref="KeyedConfiguration"/> from the application's configuration, and tells IOptionsMonitor when the
/// configuration reloads.
/// </summary>
/// <remarks>
/// It reads the values as text and never binds them, so reading cannot throw however wrong an entry is: a reload runs
/// it inside the configuration's change callback, where a throw would escape to the reloading provider. Each entry is
/// checked later, where its problem can be reported with its name.
/// </remarks>
/// <param name="configuration">The application's configuration, or null when it has none.</param>
/// <param name="sectionPath">The section whose child sections are the entries.</param>
internal sealed class KeyedConfigurationSource<TOptions>(IConfiguration? configuration, string sectionPath)
    : IConfigureOptions<TOptions>, IOptionsChangeTokenSource<TOptions>
    where TOptions : KeyedConfiguration
{
    public string? Name => Options.DefaultName;

    /// <summary>
    /// Registers <typeparamref name="TOptions"/> read from <paramref name="sectionPath"/>, with the change token source
    /// IOptionsMonitor needs to see a reload.
    /// </summary>
    public static void Register(IServiceCollection services, string sectionPath)
    {
        services.AddOptions<TOptions>();
        services.AddSingleton(provider => new KeyedConfigurationSource<TOptions>(provider.GetService<IConfiguration>(), sectionPath));
        services.AddSingleton<IConfigureOptions<TOptions>>(provider => provider.GetRequiredService<KeyedConfigurationSource<TOptions>>());
        services.AddSingleton<IOptionsChangeTokenSource<TOptions>>(provider => provider.GetRequiredService<KeyedConfigurationSource<TOptions>>());
    }

    public IChangeToken GetChangeToken() => configuration?.GetReloadToken() ?? new CancellationChangeToken(CancellationToken.None);

    public void Configure(TOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (configuration is null)
        {
            return;
        }

        foreach (var entry in configuration.GetSection(sectionPath).GetChildren())
        {
            var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in entry.AsEnumerable(makePathsRelative: true))
            {
                // A section holding other settings has no value, and an empty value is a setting left out.
                if (!string.IsNullOrEmpty(value))
                {
                    settings[key] = value;
                }
            }

            options.Entries.Add(new ConfigurationEntry(entry.Key, settings));
        }
    }
}
