using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Buffers;
using Void.Minecraft.Links.Extensions;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Definitions;
using Void.Minecraft.Players;
using Void.Proxy.Api.Commands;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Commands;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Network.Messages;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Events;
using Void.Proxy.Plugins.Common.Network.Packets.Serverbound;
using Void.Proxy.Plugins.Dependencies;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;
using V1_20_1 = Void.Proxy.Plugins.ProtocolSupport.Java.v1_13_to_1_20_1;
using Latest = Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest;

namespace Void.Unit.Tests.Commands;

/// <summary>What a server learns of a signed command that doesn't reach it.</summary>
public class ChatAcknowledgementTests
{
    // From the packet reports of the official servers, and before 1.21 from the protocol's documentation
    public static TheoryData<int, int> Ids => new()
    {
        { ProtocolVersion.MINECRAFT_1_19_3.Value, 0x03 },
        { ProtocolVersion.MINECRAFT_1_20_2.Value, 0x03 },
        { ProtocolVersion.MINECRAFT_1_21.Value, 0x03 },
        { ProtocolVersion.MINECRAFT_1_21_2.Value, 0x04 },
        { ProtocolVersion.MINECRAFT_1_21_5.Value, 0x04 },
        { ProtocolVersion.MINECRAFT_1_21_6.Value, 0x05 },
        { ProtocolVersion.MINECRAFT_1_21_11.Value, 0x05 },
        { ProtocolVersion.MINECRAFT_26_1.Value, 0x06 },
        { ProtocolVersion.MINECRAFT_26_4.Value, 0x06 }
    };

    [Theory]
    [MemberData(nameof(Ids))]
    public void HasTheIdOfTheGame(int protocol, int id)
    {
        Assert.Equal(id, PacketIdDefinitions.ServerboundChatAcknowledgement.Last(mapping => mapping.ProtocolVersion <= ProtocolVersion.Get(protocol)).Id);
    }

    [Fact]
    public void HasNoIdBefore1_19_3()
    {
        Assert.All(PacketIdDefinitions.ServerboundChatAcknowledgement, mapping => Assert.True(mapping.ProtocolVersion >= ProtocolVersion.MINECRAFT_1_19_3));
    }

    [Fact]
    public void CanBeSentWhilePlaying()
    {
        Assert.Equal(typeof(ChatAcknowledgementPacket), V1_20_1.Registries.Registry.ServerboundPlayMappings[PacketIdDefinitions.ServerboundChatAcknowledgement]);
        Assert.Equal(typeof(ChatAcknowledgementPacket), Latest.Registries.Registry.ServerboundPlayMappings[PacketIdDefinitions.ServerboundChatAcknowledgement]);
    }

    [Fact]
    public void ConsistsOfTheNumberOfMessages()
    {
        var stream = new MemoryStream();
        var buffer = new MinecraftBuffer(stream);
        new ChatAcknowledgementPacket { MessageCount = 300 }.Encode(ref buffer, ProtocolVersion.MINECRAFT_1_21);

        Assert.Equal([0xAC, 0x02], stream.ToArray());

        stream.Position = 0;
        Assert.Equal(300, ChatAcknowledgementPacket.Decode(ref buffer, ProtocolVersion.MINECRAFT_1_21).MessageCount);
    }

    [Theory]
    [InlineData(false, false, 3, true, false)] // The server gets the command
    [InlineData(true, false, 3, true, true)]
    [InlineData(false, true, 1, true, true)]
    [InlineData(true, false, 0, true, false)] // The command acknowledges nothing
    [InlineData(true, false, 3, false, false)] // The player still joins the server, which can't be told yet
    [InlineData(false, true, 3, false, false)]
    public async Task AcknowledgesWhatACanceledCommandWouldHave(bool canceledByPlugin, bool isProxyCommand, int messageCount, bool isPlaying, bool acknowledges)
    {
        foreach (var isLatest in new[] { false, true })
        {
            var sentToServer = await ReceiveSignedCommandAsync(isLatest, isProxyCommand, messageCount, isPlaying, canceledByPlugin ? new SuppressingListener() : null);
            Assert.Equal(acknowledges ? [messageCount] : [], sentToServer.Cast<ChatAcknowledgementPacket>().Select(packet => packet.MessageCount));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LeavesACommandToThePluginThatReplacesIt(bool isLatest)
    {
        // The plugin's own copy also tells the server how many messages the player has seen
        Assert.Equal([ReplacingListener.Replacement], await ReceiveSignedCommandAsync(isLatest, isProxyCommand: false, messageCount: 3, isPlaying: true, new ReplacingListener()));
    }

    private static async Task<List<INetworkMessage>> ReceiveSignedCommandAsync(bool isLatest, bool isProxyCommand, int messageCount, bool isPlaying, IEventListener? plugin)
    {
        var services = new Container();
        var events = new EventService(NullLogger<EventService>.Instance, services);
        services.RegisterInstance<IEventService>(events);
        services.RegisterInstance<IDependencyService>(new DependencyService(NullLogger<DependencyService>.Instance, services));

        var commands = StandIn.Create<ICommandService>((method, _) => method.Name is nameof(ICommandService.ExecuteAsync) ? ValueTask.FromResult(isProxyCommand ? CommandExecutionResult.Executed : CommandExecutionResult.Forwarded) : null);

        if (isLatest)
            events.RegisterListeners(new Latest.Commands.CommandService(NullLogger<Latest.Commands.CommandService>.Instance, events, commands));
        else
            events.RegisterListeners(new V1_20_1.Commands.CommandService(NullLogger<V1_20_1.Commands.CommandService>.Instance, events, commands));

        // Plugins from the plugins folder register after the proxy's own
        if (plugin is not null)
            events.RegisterListeners(plugin);

        using var client = new TcpClient();
        var context = StandIn.Create<IPlayerContext>((method, _) => method.Name is "get_Services" ? services : null);
        var player = new MinecraftPlayer(client, context, remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, isLatest ? ProtocolVersion.MINECRAFT_1_21 : ProtocolVersion.MINECRAFT_1_20);

        var sentToServer = new List<INetworkMessage>();
        var serverChannel = StandIn.Create<INetworkChannel>((method, arguments) =>
        {
            if (method.Name is nameof(INetworkChannel.WriteMessageAsync) && arguments[0] is INetworkMessage message)
                sentToServer.Add(message);

            return null;
        });

        var link = StandIn.Create<ILink>((method, _) => method.Name switch
        {
            "get_Player" => player,
            "get_ServerChannel" => serverChannel,
            "get_IsAlive" => isPlaying,
            _ => null
        });

        INetworkMessage command = isLatest
            ? new Latest.Packets.Serverbound.SignedChatCommandPacket { Command = "msg Steve hello", Timestamp = DateTimeOffset.UtcNow, Salt = 0, ArgumentSignatures = [], MessageCount = messageCount, Acknowledged = new BitArray(length: 20) }
            : new V1_20_1.Packets.Serverbound.SignedChatCommandPacket { Command = "msg Steve hello", Timestamp = DateTimeOffset.UtcNow, Salt = 0, ArgumentSignatures = [], MessageCount = messageCount, Acknowledged = new BitArray(length: 20) };

        var canceled = await events.ThrowWithResultAsync(new MessageReceivedEvent(Side.Client, Side.Client, Side.Proxy, Direction.Serverbound, command, link, player), TestContext.Current.CancellationToken);
        Assert.Equal(plugin is not null || isProxyCommand, canceled);

        return sentToServer;
    }

    private class SuppressingListener : IEventListener
    {
        [Subscribe]
        public void OnChatCommand(ChatCommandEvent @event)
        {
            @event.Result = true;
        }
    }

    private class ReplacingListener : IEventListener
    {
        public static readonly ChatAcknowledgementPacket Replacement = new() { MessageCount = 0 };

        [Subscribe]
        public async ValueTask OnMessageReceived(MessageReceivedEvent @event, CancellationToken cancellationToken)
        {
            @event.Cancel();
            await @event.Link.SendPacketAsync(Replacement, cancellationToken);
        }
    }
}
