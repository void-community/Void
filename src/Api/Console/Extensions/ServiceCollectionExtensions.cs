using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;

namespace Void.Proxy.Api.Console.Extensions;

/// <summary>
/// Registers command-line options of the proxy.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers a command-line option. The proxy accepts the option and lists it in its help for as long as the registration exists: for an
    /// option that a plugin registers, until the plugin unloads. Read its value with <see cref="IConsoleService.GetOptionValue{TValue}" />.
    /// </summary>
    /// <typeparam name="TValue">The type of the option's value.</typeparam>
    /// <param name="services">The services to register the option in.</param>
    /// <param name="option">The option to register.</param>
    /// <returns>The same services, to chain further registrations.</returns>
    public static IServiceCollection AddCommandLineOption<TValue>(this IServiceCollection services, Option<TValue> option)
    {
        return services.AddSingleton(option);
    }
}
