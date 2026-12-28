using System;
using System.Threading.Tasks;
using Void.Minecraft.Commands.Brigadier;
using Void.Proxy.Api.Commands;
using Void.Proxy.Api.Console;
using Void.Proxy.Api.Events.Plugins;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Api.Servers;
using Void.Proxy.Plugins.Essentials;
using Void.Proxy.Plugins.Essentials.Redirection;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Commands;

public class RedirectionServiceTests
{
    [Fact]
    public async Task ServerCommandOfAPlayerThatIsStillJoiningDoesNothing()
    {
        // The first move has just given the player its link
        var link = StandIn.Create<ILink>((_, _) => new RuntimeServer("survival", "127.0.0.1", 25566));

        var links = StandIn.Create<ILinkService>((method, arguments) =>
        {
            if (method.Name is nameof(ILinkService.ConnectAsync))
                return ValueTask.FromResult(ConnectionResult.StillJoining);

            arguments[1] = link;
            return true;
        });

        var services = StandIn.Create<IServiceProvider>((_, _) => links);
        var context = StandIn.Create<IPlayerContext>((_, _) => services);
        var player = StandIn.Create<IPlayer>((_, _) => context);

        var dispatcher = new CommandDispatcher();
        var plugin = new Plugin(StandIn.Create<IDependencyService>((_, _) => null), StandIn.Create<IConsoleService>((_, _) => null));
        var servers = StandIn.Create<IServerService>((_, _) => new[] { new RuntimeServer("lobby", "127.0.0.1", 25565) });
        var redirection = new RedirectionService(plugin, servers, StandIn.Create<ICommandService>((_, _) => dispatcher), links);
        redirection.OnPluginLoading(new PluginLoadingEvent(plugin));

        Assert.Equal(1, await dispatcher.ExecuteAsync("server", player, TestContext.Current.CancellationToken));
    }
}
