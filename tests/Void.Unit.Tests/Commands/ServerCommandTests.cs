using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Commands.Brigadier;
using Void.Proxy.Api.Commands;
using Void.Proxy.Api.Console;
using Void.Proxy.Api.Events.Plugins;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Api.Servers;
using Void.Proxy.Api.Settings;
using Void.Proxy.Plugins.Essentials;
using Void.Proxy.Plugins.Essentials.Redirection;
using Void.Proxy.Servers;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Commands;

public class ServerCommandTests
{
    private static readonly RuntimeServer Lobby = new("lobby", "127.0.0.1", 25565);
    private static readonly RuntimeServer Survival = new("survival", "127.0.0.1", 25566);
    private static readonly RuntimeServer Creative = new("creative", "127.0.0.1", 25567);

    [Fact]
    public async Task WithoutANameMovesThePlayerToAnyOtherServer()
    {
        Assert.Equal([Creative, Survival], await ExecuteRepeatedlyAsync(Lobby, Lobby, Survival, Creative));
    }

    [Fact]
    public async Task WithoutANameMovesThePlayerOfAnUnregisteredServerToAnyServer()
    {
        Assert.Equal([Lobby, Survival], await ExecuteRepeatedlyAsync(Creative, Lobby, Survival));
    }

    [Fact]
    public async Task WithoutAnotherServerThePlayerStays()
    {
        var messages = new List<string>();

        Assert.Null(await ExecuteAsync("server", messages, Lobby, Lobby));
        Assert.Empty(messages);
    }

    [Fact]
    public async Task MovesThePlayerToTheNamedServer()
    {
        // In Turkish, the small letter of I isn't i
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");

        Assert.Equal(Survival, await ExecuteAsync("server SURVIVAL", messages: [], Lobby, Lobby, Survival, Creative));
    }

    [Fact]
    public async Task WithAnUnknownNameThePlayerStays()
    {
        var messages = new List<string>();

        Assert.Null(await ExecuteAsync("server surviva", messages, Lobby, Lobby, Survival, Creative));
        Assert.Equal(["No server is named surviva"], messages);
    }

    [Fact]
    public async Task PlayerThatLeavesRightAfterTheMoveCausesNoError()
    {
        Assert.Equal(Survival, await ExecuteAsync("server survival", messages: [], isLeaving: true, Lobby, Lobby, Survival));
    }

    /// <summary>Runs <c>/server</c> often enough to see every server the player can be moved to.</summary>
    private static async Task<IEnumerable<IServer?>> ExecuteRepeatedlyAsync(IServer current, params IServer[] all)
    {
        var targets = new HashSet<IServer?>();

        for (var i = 0; i < 100; i++)
            targets.Add(await ExecuteAsync("server", messages: [], current, all));

        return targets.OrderBy(server => server?.Name);
    }

    private static Task<IServer?> ExecuteAsync(string command, List<string> messages, IServer current, params IServer[] all)
    {
        return ExecuteAsync(command, messages, isLeaving: false, current, all);
    }

    /// <summary>Runs a command as a player of a server.</summary>
    /// <returns>The server the player is moved to, or <see langword="null"/> when the player stays.</returns>
    private static async Task<IServer?> ExecuteAsync(string command, List<string> messages, bool isLeaving, IServer current, params IServer[] all)
    {
        IServer? target = null;
        var link = StandIn.Create<ILink>((_, _) => target ?? current);
        var links = StandIn.Create<ILinkService>((method, arguments) =>
        {
            if (method.Name is nameof(ILinkService.ConnectAsync))
            {
                target = Assert.IsType<RuntimeServer>(arguments[1]);
                return ValueTask.FromResult(ConnectionResult.Connected);
            }

            arguments[1] = link;
            return target is null || !isLeaving;
        });

        var services = StandIn.Create<IServiceProvider>((_, _) => links);
        var context = StandIn.Create<IPlayerContext>((method, _) => method.Name is "get_Logger" ? NullLogger.Instance : services);
        var player = StandIn.Create<IPlayer>((method, arguments) =>
        {
            if (method.Name is not nameof(IPlayer.SendMessageAsync))
                return context;

            messages.Add($"{arguments[0]}");
            return ValueTask.CompletedTask;
        });

        var dispatcher = new CommandDispatcher();
        var plugin = new Plugin(StandIn.Create<IDependencyService>((_, _) => null), StandIn.Create<IConsoleService>((_, _) => null));
        var servers = new ServerService(NullLogger<ServerService>.Instance, StandIn.Create<ISettings>((_, _) => all), StandIn.Create<IConsoleService>((_, _) => null));
        var redirection = new RedirectionService(plugin, servers, StandIn.Create<ICommandService>((_, _) => dispatcher), links);
        redirection.OnPluginLoading(new PluginLoadingEvent(plugin));

        await dispatcher.ExecuteAsync(command, player, TestContext.Current.CancellationToken);
        return target;
    }
}
