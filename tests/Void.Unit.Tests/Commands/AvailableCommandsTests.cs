using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Buffers;
using Void.Minecraft.Commands.Brigadier.Builder;
using Void.Minecraft.Commands.Brigadier.Tree.Nodes;
using Void.Minecraft.Network;
using Void.Minecraft.Players;
using Void.Proxy.Api.Commands;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Events;
using Void.Proxy.Plugins.Common.Network.Packets.Clientbound;
using Void.Proxy.Plugins.Common.Services.Commands;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Commands;

/// <summary>Command trees that servers send, and the ones players get from the proxy.</summary>
public class AvailableCommandsTests
{
    // The help command of a server, which is not executable, and the voidtest command of the proxy, which is.
    private static readonly byte[] Help = [0x01, 0x00, 4, .. "help"u8];
    private static readonly byte[] VoidTest = [0x05, 0x00, 8, .. "voidtest"u8];

    [Fact]
    public async Task AddsTheProxysCommands()
    {
        byte[] tree = [2, 0x00, 1, 1, .. Help, 0];

        Assert.Equal([3, 0x00, 2, 1, 2, .. Help, .. VoidTest, 0], await ReceiveAsync(tree));
    }

    [Fact]
    public async Task AddsTheProxysCommandsToATreeItCannotRead()
    {
        // The second command has the root as its child.
        byte[] unreadable = [0x01, 1, 0, 1, .. "a"u8];
        byte[] tree = [3, 0x00, 2, 1, 2, .. Help, .. unreadable, 0];

        Assert.Equal([4, 0x00, 3, 1, 2, 3, .. Help, .. unreadable, .. VoidTest, 0], await ReceiveAsync(tree));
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

        Assert.Equal([4, 0x00, 2, 1, 2, 0x09, 0, 3, 1, .. "a"u8, .. VoidTest, 0x09, 0, 0, 1, .. "b"u8, 0], await ReceiveAsync(tree, ProtocolVersion.MINECRAFT_26_4));
    }

    [Fact]
    public async Task KeepsAnArgumentThatTwoCommandsShare()
    {
        // The argument x of the commands a and b is a brigadier:bool
        byte[] argument = [0x06, 0, 1, .. "x"u8, 0];
        byte[] tree = [4, 0x00, 2, 1, 2, 0x01, 1, 3, 1, .. "a"u8, 0x01, 1, 3, 1, .. "b"u8, .. argument, 0];

        Assert.Equal([5, 0x00, 3, 1, 2, 3, 0x01, 1, 4, 1, .. "a"u8, 0x01, 1, 4, 1, .. "b"u8, .. VoidTest, .. argument, 0], await ReceiveAsync(tree));
    }

    /// <summary>Receives a tree from a server through a proxy with one command.</summary>
    /// <returns>The tree the player gets.</returns>
    private static async Task<byte[]> ReceiveAsync(byte[] tree, ProtocolVersion? protocolVersion = null)
    {
        protocolVersion ??= ProtocolVersion.MINECRAFT_1_21;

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
            Assert.IsType<RootCommandNode>(arguments[0]).AddChild(LiteralArgumentBuilder.Create("voidtest").Executes(_ => 0).Build());
            return ValueTask.CompletedTask;
        });

        events.RegisterListeners(new MinecraftCommandService(events, commands));

        var player = new MinecraftPlayer(client, StandIn.Create<IPlayerContext>((_, _) => null), remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, protocolVersion);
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

    private class MinecraftCommandService(IEventService events, ICommandService commands) : AbstractCommandService(NullLogger.Instance, events, commands)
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
