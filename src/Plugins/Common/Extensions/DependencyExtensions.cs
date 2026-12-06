using Microsoft.Extensions.DependencyInjection;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Plugins.Common.Crypto;
using Void.Proxy.Plugins.Common.Network.Channels.Services;

namespace Void.Proxy.Plugins.Common.Extensions;

public static class DependencyExtensions
{
    /// <summary>
    /// Registers the services that a player of any protocol has from its handshake on: its channel builder and its token holder. Every
    /// protocol plugin calls this, and a player has one of each, whichever of the plugins are loaded.
    /// </summary>
    public static void RegisterPlayerServices(this IDependencyService dependencies)
    {
        dependencies.Register(services =>
        {
            services.AddScoped<IChannelBuilderService, SimpleMinecraftChannelBuilderService>();
            services.AddScoped<ITokenHolder, SimpleTokenHolder>();
        });
    }
}
