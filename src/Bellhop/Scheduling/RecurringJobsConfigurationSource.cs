using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Bellhop.Scheduling;

/// <summary>
/// Reads <see cref="RecurringJobsConfiguration"/> from the application's configuration, and tells IOptionsMonitor when
/// the configuration reloads.
/// </summary>
/// <remarks>
/// It reads the values as text and never binds them, so reading cannot throw however wrong an entry is: a reload runs
/// it inside the configuration's change callback, where a throw would escape to the reloading provider. Each entry is
/// checked later, where its problem can be reported with its name.
/// </remarks>
internal sealed class RecurringJobsConfigurationSource(IConfiguration? configuration)
    : IConfigureOptions<RecurringJobsConfiguration>, IOptionsChangeTokenSource<RecurringJobsConfiguration>
{
    public string? Name => Options.DefaultName;

    public IChangeToken GetChangeToken() => configuration?.GetReloadToken() ?? new CancellationChangeToken(CancellationToken.None);

    public void Configure(RecurringJobsConfiguration options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (configuration is null)
        {
            return;
        }

        foreach (var entry in configuration.GetSection(RecurringJobsConfiguration.SectionPath).GetChildren())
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

            options.Entries.Add(new RecurringJobEntry(entry.Key, settings));
        }
    }
}
