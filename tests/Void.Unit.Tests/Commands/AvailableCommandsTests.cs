using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Buffers;
using Void.Minecraft.Commands.Brigadier.ArgumentTypes;
using Void.Minecraft.Commands.Brigadier.Builder;
using Void.Minecraft.Commands.Brigadier.Registry;
using Void.Minecraft.Commands.Brigadier.Tree;
using Void.Minecraft.Commands.Brigadier.Tree.Nodes;
using Void.Minecraft.Events;
using Void.Minecraft.Network;
using Void.Minecraft.Players;
using Void.Proxy.Api.Commands;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Player;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Events;
using Void.Proxy.Plugins.Common.Events;
using Void.Proxy.Plugins.Common.Network.Packets.Clientbound;
using Void.Proxy.Plugins.Common.Services.Commands;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Commands;

/// <summary>Command trees that servers send, and the ones players get from the proxy.</summary>
public class AvailableCommandsTests
{
    // A command of the server without anything to run.
    private static readonly byte[] Help = [0x01, 0x00, 4, .. "help"u8];

    // A server where a mod registered its argument type before brigadier:bool, which the protocol numbers 0.
    private static readonly ArgumentTypeIds ServerIds = new(new Dictionary<int, string> { [0] = "livingthings:sampler_types", [1] = "brigadier:bool" });

    [Fact]
    public async Task AddsTheProxysCommands()
    {
        byte[] tree = [2, 0x00, 1, 1, .. Help, 0];

        Assert.Equal([4, 0x00, 2, 1, 2, .. Help, .. VoidTest(argument: 3), 0], await ReceiveAsync(tree));
    }

    [Fact]
    public async Task AddsTheProxysCommandsToATreeItCannotRead()
    {
        // The second command has the root as its child.
        byte[] unreadable = [0x01, 1, 0, 1, .. "a"u8];
        byte[] tree = [3, 0x00, 2, 1, 2, .. Help, .. unreadable, 0];

        Assert.Equal([5, 0x00, 3, 1, 2, 3, .. Help, .. unreadable, .. VoidTest(argument: 4), 0], await ReceiveAsync(tree));
    }

    [Fact]
    public async Task LeavesATreeItCannotAddToAsTheServerSentIt()
    {
        // Nothing follows the count of nodes.
        byte[] tree = [2];

        Assert.Equal(tree, await ReceiveAsync(tree));
    }

    [Fact]
    public async Task LeavesOutAnArgumentItCannotWrite()
    {
        // A minecraft:pattern argument whose message is a byte array of 200,000 bytes, more than the proxy writes for one argument. It belongs to
        // the command a, and to the command b, which only the redirect of a leads to. The redirect of b leads back to the root.
        byte[] argument = [0x02, 0, 1, .. "x"u8, 41, 0, 1, 7, 0x00, 0x03, 0x0D, 0x40, .. new byte[200_000]];
        byte[] tree = [4, 0x00, 1, 1, 0x09, 1, 3, 2, 1, .. "a"u8, 0x09, 1, 3, 0, 1, .. "b"u8, .. argument, 0];

        var voidTest = VoidTest(argument: 4, boolId: 4);

        // The command b comes between the proxy's command and its argument
        Assert.Equal([5, 0x00, 2, 1, 2, 0x09, 0, 3, 1, .. "a"u8, .. voidTest[..12], 0x09, 0, 0, 1, .. "b"u8, .. voidTest[12..], 0], await ReceiveAsync(tree, ProtocolVersion.MINECRAFT_26_4));
    }

    [Fact]
    public async Task KeepsAnArgumentThatTwoCommandsShare()
    {
        // The argument x of the commands a and b is a brigadier:bool
        byte[] argument = [0x06, 0, 1, .. "x"u8, 0];
        byte[] tree = [4, 0x00, 2, 1, 2, 0x01, 1, 3, 1, .. "a"u8, 0x01, 1, 3, 1, .. "b"u8, .. argument, 0];

        var voidTest = VoidTest(argument: 5);

        // The argument x comes between the proxy's command and its argument
        Assert.Equal([6, 0x00, 3, 1, 2, 3, 0x01, 1, 4, 1, .. "a"u8, 0x01, 1, 4, 1, .. "b"u8, .. voidTest[..12], .. argument, .. voidTest[12..], 0], await ReceiveAsync(tree));
    }

    [Fact]
    public async Task AddsTheProxysCommandsWithTheIdsTheServerSynced()
    {
        byte[] tree = [2, 0x00, 1, 1, .. Help, 0];

        Assert.Equal([4, 0x00, 2, 1, 2, .. Help, .. VoidTest(argument: 3, boolId: 1), 0], await ReceiveAsync(tree, player => new ArgumentTypeIdsSyncedEvent(player, ServerIds)));
    }

    [Fact]
    public async Task AddsTheProxysCommandsWithTheIdsTheServerSyncedToATreeItCannotRead()
    {
        // The command has the root as its child.
        byte[] unreadable = [0x01, 1, 0, 1, .. "a"u8];
        byte[] tree = [2, 0x00, 1, 1, .. unreadable, 0];

        Assert.Equal([4, 0x00, 2, 1, 2, .. unreadable, .. VoidTest(argument: 3, boolId: 1), 0], await ReceiveAsync(tree, player => new ArgumentTypeIdsSyncedEvent(player, ServerIds)));
    }

    [Theory]
    [InlineData(Side.Client, Phase.Handshake, 1)]
    [InlineData(Side.Server, Phase.Configuration, 1)]
    [InlineData(Side.Server, Phase.Handshake, 0)] // The player connects to another server
    public async Task UsesTheIdsUntilThePlayerConnectsToAnotherServer(Side side, Phase phase, byte boolId)
    {
        var channel = StandIn.Create<INetworkChannel>((_, _) => null);
        byte[] tree = [1, 0x00, 0, 0];

        Assert.Equal([3, 0x00, 1, 1, .. VoidTest(argument: 2, boolId), 0], await ReceiveAsync(tree, player => new ArgumentTypeIdsSyncedEvent(player, ServerIds), player => new PhaseChangedEvent(Link: null, player, side, channel, phase)));
    }

    [Fact]
    public async Task ForgetsTheIdsWhenThePlayerLeaves()
    {
        byte[] tree = [1, 0x00, 0, 0];

        Assert.Equal([3, 0x00, 1, 1, .. VoidTest(argument: 2), 0], await ReceiveAsync(tree, player => new ArgumentTypeIdsSyncedEvent(player, ServerIds), player => new PlayerDisconnectedEvent(player)));
    }

    [Fact]
    public async Task LeavesOutArgumentsTheServerHasNoIdFor()
    {
        // A server before 26.4 that names brigadier:integer as 26.4 does
        var serverIds = new ArgumentTypeIds(new Dictionary<int, string> { [0] = "minecraft:integer", [1] = "brigadier:bool" });
        byte[] tree = [3, 0x00, 1, 1, 0x01, 1, 2, 4, .. "help"u8, 0x02, 0, 1, .. "a"u8, 0, 0, 0];

        Assert.Equal([4, 0x00, 2, 1, 2, .. Help, .. VoidTest(argument: 3, boolId: 1), 0], await ReceiveAsync(tree, player => new ArgumentTypeIdsSyncedEvent(player, serverIds)));
    }

    [Theory]
    [InlineData(new byte[] { 0x01, 0, 1, (byte)'a' })]
    [InlineData(new byte[] { 0x01, 1, 0, 1, (byte)'a' })] // Has the root as its child, so the proxy can't read the tree
    public async Task LeavesOutArgumentsOfTypesPlayersDoNotKnow(byte[] serverCommand)
    {
        var paint = LiteralArgumentBuilder.Create("paint").Then(RequiredArgumentBuilder.Create("color", StandIn.Create<IArgumentType>((_, _) => null)).Executes(_ => 0)).Build();
        byte[] tree = [2, 0x00, 1, 1, .. serverCommand, 0];

        var messages = new List<string?>();
        var logger = StandIn.Create<ILogger>((method, arguments) =>
        {
            if (method.Name is nameof(ILogger.Log) && arguments[0] is LogLevel.Debug)
                messages.Add(arguments[2]?.ToString());

            return null;
        });

        Assert.Equal([3, 0x00, 2, 1, 2, .. serverCommand, 0x01, 0, 5, .. "paint"u8, 0], await ReceiveAsync(tree, ProtocolVersion.MINECRAFT_1_21, paint, logger));
        Assert.Single(messages, message => message?.Contains("will not see command argument color") is true && message.Contains("Don't know how to serialize"));

        // All players share the command, and it still runs with its argument
        Assert.Single(paint.Children);
    }

    /// <summary>The voidtest command of the proxy with a brigadier:bool argument named on, whose index and ID are given.</summary>
    private static byte[] VoidTest(byte argument, byte boolId = 0)
    {
        return [0x01, 1, argument, 8, .. "voidtest"u8, 0x06, 0, 2, .. "on"u8, boolId];
    }

    private static async Task<byte[]> ReceiveAsync(byte[] tree, params Func<IPlayer, IEvent>[] earlierEvents)
    {
        return await ReceiveAsync(tree, ProtocolVersion.MINECRAFT_1_21, earlierEvents);
    }

    private static async Task<byte[]> ReceiveAsync(byte[] tree, ProtocolVersion protocolVersion, params Func<IPlayer, IEvent>[] earlierEvents)
    {
        return await ReceiveAsync(tree, protocolVersion, LiteralArgumentBuilder.Create("voidtest").Then(RequiredArgumentBuilder.Create("on", BoolArgumentType.Bool()).Executes(_ => 0)).Build(), NullLogger.Instance, earlierEvents);
    }

    /// <summary>Receives a tree from a server through a proxy with one command.</summary>
    /// <returns>The tree the player gets.</returns>
    private static async Task<byte[]> ReceiveAsync(byte[] tree, ProtocolVersion protocolVersion, CommandNode command, ILogger logger, params Func<IPlayer, IEvent>[] earlierEvents)
    {
        using var client = new TcpClient();
        var container = new Container();
        container.RegisterInstance(StandIn.Create<IDependencyService>((_, arguments) =>
        {
            arguments[1] = ServiceLifetime.Singleton;
            return true;
        }));

        var events = new EventService(NullLogger<EventService>.Instance, container);
        var commands = StandIn.Create<ICommandService>((_, arguments) =>
        {
            Assert.IsType<RootCommandNode>(arguments[0]).AddChild(command);
            return ValueTask.CompletedTask;
        });

        events.RegisterListeners(new MinecraftCommandService(logger, events, commands));

        var player = new MinecraftPlayer(client, StandIn.Create<IPlayerContext>((_, _) => null), remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, protocolVersion);

        foreach (var createEvent in earlierEvents)
            await events.ThrowAsync(createEvent(player), TestContext.Current.CancellationToken);

        var packet = Decode(tree, protocolVersion);
        await events.ThrowAsync(new MessageReceivedEvent(Side.Server, Side.Server, Side.Proxy, Direction.Clientbound, packet, StandIn.Create<ILink>((_, _) => null), player), TestContext.Current.CancellationToken);

        using var stream = new MemoryStream();
        var buffer = new MinecraftBuffer(stream);
        packet.Encode(ref buffer, protocolVersion);

        return stream.ToArray();
    }

    private static CommandsPacket Decode(byte[] tree, ProtocolVersion protocolVersion)
    {
        var buffer = new MinecraftBuffer(new ReadOnlySpan<byte>(tree));
        return CommandsPacket.Decode(ref buffer, protocolVersion);
    }

    private class MinecraftCommandService(ILogger logger, IEventService events, ICommandService commands) : AbstractCommandService(logger, events, commands)
    {
        protected override ValueTask<bool> SendChatCommandAsync(IPlayer player, string command, CancellationToken cancellationToken)
        {
            throw new NotSupportedException();
        }

        protected override bool IsSupportedVersion(ProtocolVersion version)
        {
            return true;
        }
    }
}
