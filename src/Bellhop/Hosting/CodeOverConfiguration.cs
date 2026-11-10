using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Bellhop.Hosting;

/// <summary>
/// Registers an options type so that a value set in code wins over configuration: the section is bound before every
/// code configuration, whoever registered it and whether before or after Bellhop.
/// </summary>
internal static class CodeOverConfiguration
{
    public static void Add<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions>(
        IServiceCollection services,
        Action<IConfiguration, TOptions> bind,
        IReadOnlyList<Action<TOptions>> inCode)
        where TOptions : class
    {
        services.AddOptions<TOptions>().ValidateOnStart();

        // The options factory runs IConfigureOptions in registration order, so the binding goes first in the collection,
        // ahead of any services.Configure the application called before AddBellhop.
        services.Insert(0, ServiceDescriptor.Singleton<IConfigureOptions<TOptions>>(provider =>
            new ConfigurationBinding<TOptions>(provider.GetService<IConfiguration>(), bind)));
        services.Configure<TOptions>(options =>
        {
            foreach (var configure in inCode)
            {
                configure(options);
            }
        });
    }

    private sealed class ConfigurationBinding<TOptions>(IConfiguration? configuration, Action<IConfiguration, TOptions> bind)
        : IConfigureOptions<TOptions>
        where TOptions : class
    {
        public void Configure(TOptions options)
        {
            if (configuration is not null)
            {
                bind(configuration, options);
            }
        }
    }
}
