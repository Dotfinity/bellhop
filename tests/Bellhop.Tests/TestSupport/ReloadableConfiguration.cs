using Microsoft.Extensions.Configuration;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// A configuration source whose settings a test replaces while the host runs, as a reloading file would: keys it leaves
/// out are gone after <see cref="Reload"/>, which the in-memory source cannot do (a key set to null is still listed).
/// </summary>
internal sealed class ReloadableConfiguration : ConfigurationProvider, IConfigurationSource
{
    public ReloadableConfiguration(IDictionary<string, string?> settings) => Data = Copy(settings);

    public IConfigurationProvider Build(IConfigurationBuilder builder) => this;

    /// <summary>Replaces every setting with <paramref name="settings"/> and signals the reload.</summary>
    public void Reload(IDictionary<string, string?> settings)
    {
        Data = Copy(settings);
        OnReload();
    }

    /// <summary>Signals a reload with the settings unchanged, as a file saved again with the same text does.</summary>
    public void ReloadUnchanged() => OnReload();

    private static Dictionary<string, string?> Copy(IDictionary<string, string?> settings) =>
        new(settings, StringComparer.OrdinalIgnoreCase);
}
