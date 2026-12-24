using Microsoft.Extensions.DependencyInjection;
using Void.Minecraft.Network;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Plugins;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Plugins.Common.Plugins;
using Void.Proxy.Plugins.ModsSupport.Forge.Services;

namespace Void.Proxy.Plugins.ModsSupport.Forge;

public class Plugin(IDependencyService dependencies, IPlayerService players) : IProtocolPlugin
{
    public static IEnumerable<ProtocolVersion> SupportedVersions => ProtocolVersion.Range();

    public string Name => nameof(Forge);

    [Subscribe]
    public void OnPluginLoading(PluginLoadingEvent @event)
    {
        if (@event.Plugin != this)
            return;

        dependencies.Register(services =>
        {
            services.AddScoped<HandshakeService>();
            services.AddScoped<ArgumentTypeIdsService>();
        });
    }

    [Subscribe]
    public async ValueTask OnPluginUnloading(PluginUnloadingEvent @event, CancellationToken cancellationToken)
    {
        if (@event.Plugin != this)
            return;

        // By reference, because a player whose handshake is read becomes another object, and only then can have mods
        var kicked = new HashSet<IPlayer>(ReferenceEqualityComparer.Instance);

        // A kick waits for the player to leave, so all players are kicked at the same time. Those who join meanwhile are kicked next.
        while (players.All.Where(kicked.Add).ToArray() is { Length: > 0 } joined)
            await Task.WhenAll(joined.Select(player => KickModdedPlayerAsync(player, cancellationToken)));
    }

    private static async Task KickModdedPlayerAsync(IPlayer player, CancellationToken cancellationToken)
    {
        HandshakeService handshake;

        try
        {
            handshake = player.Context.Services.GetRequiredService<HandshakeService>();
        }
        catch (Exception) when (player.Context.IsDisposed)
        {
            // The player left before the kick
            return;
        }

        await handshake.KickModdedPlayerAsync(cancellationToken);
    }
}
