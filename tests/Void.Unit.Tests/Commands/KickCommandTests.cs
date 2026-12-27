using System;
using System.Globalization;
using System.Net.Sockets;
using System.Threading.Tasks;
using Void.Minecraft.Commands.Brigadier;
using Void.Minecraft.Network;
using Void.Minecraft.Players;
using Void.Minecraft.Profiles;
using Void.Proxy.Api.Commands;
using Void.Proxy.Api.Console;
using Void.Proxy.Api.Events.Plugins;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Plugins.Essentials;
using Void.Proxy.Plugins.Essentials.Moderation;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Commands;

public class KickCommandTests
{
    [Theory]
    [InlineData("en-US", "istvan", true)]
    [InlineData("tr-TR", "istvan", true)] // In Turkish, the lower case of I is ı
    [InlineData("tr-TR", "Istvan", true)]
    [InlineData("tr-TR", "Steve", false)]
    [InlineData("en-US", "\u200d", false)] // An invisible name is no player's name, also not that of a player that is still connecting
    public async Task KicksThePlayerInEveryLanguageOfTheSystem(string culture, string name, bool isKicked)
    {
        CultureInfo.CurrentCulture = new CultureInfo(culture);

        Assert.Equal(isKicked ? "Istvan" : null, await KickAsync(name));
    }

    /// <summary>Runs <c>/kick</c> while one player is still connecting and Istvan plays.</summary>
    /// <returns>The name of the player that is kicked, or <see langword="null"/> when nobody is.</returns>
    private static async Task<string?> KickAsync(string name)
    {
        IPlayer? kicked = null;
        IPlayer[] all = [];
        var players = StandIn.Create<IPlayerService>((method, arguments) =>
        {
            if (method.Name is nameof(IPlayerService.KickPlayerAsync))
                kicked = arguments[0] as IPlayer;

            return method.Name is "get_All" ? all : null;
        });

        var services = StandIn.Create<IServiceProvider>((_, _) => players);
        var context = StandIn.Create<IPlayerContext>((_, _) => services);
        using var client = new TcpClient();
        var connecting = new MinecraftPlayer(client, context, remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, ProtocolVersion.Latest);
        var istvan = new MinecraftPlayer(client, context, remoteEndPoint: "127.0.0.1:50001", DateTimeOffset.UtcNow, ProtocolVersion.Latest) { Profile = new GameProfile("Istvan") };
        all = [connecting, istvan];

        var dispatcher = new CommandDispatcher();
        var plugin = new Plugin(StandIn.Create<IDependencyService>((_, _) => null), StandIn.Create<IConsoleService>((_, _) => null));
        new ModerationService(players, StandIn.Create<ICommandService>((_, _) => dispatcher), plugin).OnPluginLoading(new PluginLoadingEvent(plugin));

        await dispatcher.ExecuteAsync($"kick \"{name}\"", StandIn.Create<ICommandSource>((_, _) => null), TestContext.Current.CancellationToken);
        return kicked?.Name;
    }
}
