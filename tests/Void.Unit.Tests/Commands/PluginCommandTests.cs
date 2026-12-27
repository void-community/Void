using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Buffers;
using Void.Minecraft.Events;
using Void.Minecraft.Events.Chat;
using Void.Minecraft.Links.Extensions;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Channels.Extensions;
using Void.Minecraft.Network.Definitions;
using Void.Minecraft.Network.Messages.Packets;
using Void.Minecraft.Network.Registries.PacketId.Extensions;
using Void.Minecraft.Network.Registries.PacketId.Mappings;
using Void.Minecraft.Players;
using Void.Proxy.Api.Commands;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Commands;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Player;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Network.Exceptions;
using Void.Proxy.Api.Network.Messages;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Events;
using Void.Proxy.Plugins.Common.Extensions;
using Void.Proxy.Plugins.Common.Network.Messages.Binary;
using Void.Proxy.Plugins.Common.Network.Packets.Serverbound;
using Void.Proxy.Plugins.Common.Network.Streams.Packet;
using Void.Proxy.Plugins.Dependencies;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;
using V1_20_1 = Void.Proxy.Plugins.ProtocolSupport.Java.v1_13_to_1_20_1;
using Latest = Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest;

namespace Void.Unit.Tests.Commands;

/// <summary>Commands that a plugin runs for a player on the server.</summary>
public class PluginCommandTests
{
    private static readonly DateTimeOffset Time = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_123);

    public static TheoryData<int> SeenMessagesVersions =>
    [
        ProtocolVersion.MINECRAFT_1_19_3.Value,
        ProtocolVersion.MINECRAFT_1_20.Value,
        ProtocolVersion.MINECRAFT_1_20_2.Value,
        ProtocolVersion.MINECRAFT_1_20_3.Value
    ];

    [Fact]
    public void ChatMessageHasTheIdOfTheGame()
    {
        var mapping = Assert.Single(PacketIdDefinitions.ServerboundSignedChatMessage);

        Assert.Equal((0x05, ProtocolVersion.MINECRAFT_1_19_3, ProtocolVersion.MINECRAFT_1_20_3), (mapping.Id, mapping.ProtocolVersion, mapping.LastValidProtocolVersion));
        Assert.Equal(typeof(SignedChatMessagePacket), V1_20_1.Registries.Registry.ServerboundPlayMappings[PacketIdDefinitions.ServerboundSignedChatMessage]);
        Assert.Equal(typeof(SignedChatMessagePacket), Latest.Registries.Registry.ServerboundPlayMappings[PacketIdDefinitions.ServerboundSignedChatMessage]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChatMessageIsWrittenAsItWasRead(bool isSigned)
    {
        byte[] signature = isSigned ? [1, .. Enumerable.Range(0, 256).Select(value => (byte)value)] : [0];
        byte[] expected = [2, (byte)'h', (byte)'i', 0, 0, 1, 0x8B, 0xCF, 0xE5, 0x68, 0x7B, 0, 0, 0, 0, 0, 0, 0, 7, .. signature, 0xAC, 0x02, 0x01, 0x80, 0x08];

        var input = new MinecraftBuffer(new MemoryStream(expected));
        var packet = SignedChatMessagePacket.Decode(ref input, ProtocolVersion.MINECRAFT_1_20);

        Assert.Equal(("hi", Time, 7L, 300), (packet.Message, packet.Timestamp, packet.Salt, packet.MessageCount));
        Assert.Equal([0, 15, 19], SeenPositions(packet));

        var stream = new MemoryStream();
        var output = new MinecraftBuffer(stream);
        packet.Encode(ref output, ProtocolVersion.MINECRAFT_1_20);

        Assert.Equal(expected, stream.ToArray());
    }

    [Theory]
    [MemberData(nameof(SeenMessagesVersions))]
    public async Task RepeatsWhatThePlayerHasSeen(int version)
    {
        using var game = await Game.StartAsync(version);

        await game.RunCommandAsync();
        var first = Assert.IsType<SignedChatCommandPacket>(Assert.Single(game.TakeSent()));
        Assert.Equal(("spawn", DateTimeOffset.UnixEpoch, 0), (first.Command, first.Timestamp, first.MessageCount));
        Assert.Empty(first.ArgumentSignatures);
        Assert.Empty(SeenPositions(first));

        // The proxy sends it itself, so the link must not
        Assert.True(await game.ReceiveAsync(ChatMessage(messageCount: 3, 17, 19)));
        await game.RunCommandAsync();

        var sent = game.TakeSent();
        Assert.Equal(3, Assert.IsType<SignedChatMessagePacket>(sent[0]).MessageCount);

        var second = Assert.IsType<SignedChatCommandPacket>(sent[1]);
        Assert.Equal((Time, 0), (second.Timestamp, second.MessageCount));
        Assert.Equal([17, 19], SeenPositions(second));

        await game.ReceiveAsync(Command(messageCount: 1, 16, 18, 19));
        await game.RunCommandAsync();

        var commands = game.TakeSent().Cast<SignedChatCommandPacket>().ToArray();
        Assert.Equal([1, 0], commands.Select(command => command.MessageCount));
        Assert.Equal([16, 18, 19], SeenPositions(commands[1]));
    }

    [Theory]
    [MemberData(nameof(SeenMessagesVersions))]
    public async Task HoldsBackMessagesThatThePlayerCanStillTellOf(int version)
    {
        using var game = await Game.StartAsync(version);
        await game.ReceiveAsync(ChatMessage(messageCount: 20, 0, 19));
        game.TakeSent();

        // The server gets no number below 20, so that it forgets every message that it was told of before
        Assert.True(await game.ReceiveAsync(new ChatAcknowledgementPacket { MessageCount = 39 }));
        Assert.Empty(game.TakeSent());

        await game.RunCommandAsync();
        Assert.Equal([0, 19], SeenPositions(Assert.IsType<SignedChatCommandPacket>(Assert.Single(game.TakeSent()))));

        await game.ReceiveAsync(new ChatAcknowledgementPacket { MessageCount = 1 });
        Assert.Equal(20, Assert.IsType<ChatAcknowledgementPacket>(Assert.Single(game.TakeSent())).MessageCount);

        await game.RunCommandAsync();
        Assert.Empty(SeenPositions(Assert.IsType<SignedChatCommandPacket>(Assert.Single(game.TakeSent()))));

        await game.ReceiveAsync(ChatMessage(messageCount: 2, 19));
        await game.ReceiveAsync(ChatMessage(messageCount: 2, 19));
        Assert.Equal([22, 2], game.TakeSent().Cast<SignedChatMessagePacket>().Select(packet => packet.MessageCount));
    }

    [Theory]
    [InlineData(761, true)]
    [InlineData(761, false)]
    [InlineData(765, true)]
    [InlineData(765, false)]
    public async Task TellsWithTheNextMessageWhatACanceledCommandWouldHave(int version, bool isPlaying)
    {
        using var game = await Game.StartAsync(version);
        game.IsProxyCommand = true;
        game.IsPlaying = isPlaying;

        await game.ReceiveAsync(Command(messageCount: 3, 18));
        Assert.Empty(game.TakeSent());

        // While the player still joins the server, the command is left over from the previous one
        game.IsPlaying = true;
        await game.ReceiveAsync(ChatMessage(messageCount: 1, 19));
        Assert.Equal(isPlaying ? 4 : 1, Assert.IsType<SignedChatMessagePacket>(Assert.Single(game.TakeSent())).MessageCount);
    }

    [Theory]
    [MemberData(nameof(SeenMessagesVersions))]
    public async Task LeftoverMessagesOfThePreviousServerAreNotSent(int version)
    {
        using var game = await Game.StartAsync(version);
        game.IsPlaying = false;

        // Whoever reads them while the player joins decides on them
        Assert.False(await game.ReceiveAsync(ChatMessage(messageCount: 3, 19)));
        Assert.False(await game.ReceiveAsync(Command(messageCount: 3, 19)));
        Assert.False(await game.ReceiveAsync(new ChatAcknowledgementPacket { MessageCount = 60 }));
        Assert.Empty(game.TakeSent());

        game.IsPlaying = true;
        await game.ReceiveAsync(ChatMessage(messageCount: 1, 19));
        Assert.Equal(1, Assert.IsType<SignedChatMessagePacket>(Assert.Single(game.TakeSent())).MessageCount);
    }

    [Theory]
    [InlineData(761, false)]
    [InlineData(761, true)]
    [InlineData(765, false)]
    [InlineData(765, true)]
    public async Task CommandDoesNotOvertakeWhatItRepeats(int version, bool isAcknowledgement)
    {
        using var game = await Game.StartAsync(version);
        var command = Task.CompletedTask;
        INetworkMessage repeated = isAcknowledgement ? new ChatAcknowledgementPacket { MessageCount = 40 } : ChatMessage(messageCount: 1, 19);

        game.Sending = message =>
        {
            if (message is SignedChatCommandPacket)
                return;

            command = Task.Run(() => game.RunCommandAsync(), TestContext.Current.CancellationToken);
            SpinWait.SpinUntil(() => command.IsCompleted, TimeSpan.FromMilliseconds(200));
        };

        await game.ReceiveAsync(repeated);
        await command;

        Assert.Equal([repeated.GetType(), typeof(SignedChatCommandPacket)], game.TakeSent().Select(message => message.GetType()));
    }

    [Theory]
    [MemberData(nameof(SeenMessagesVersions))]
    public async Task MessageDoesNotOvertakeACommand(int version)
    {
        using var game = await Game.StartAsync(version);
        var message = Task.CompletedTask;

        // The command repeats an older state than the message tells of
        game.Sending = sent =>
        {
            if (sent is not SignedChatCommandPacket)
                return;

            message = Task.Run(() => game.ReceiveAsync(ChatMessage(messageCount: 1, 19)), TestContext.Current.CancellationToken);
            SpinWait.SpinUntil(() => message.IsCompleted, TimeSpan.FromMilliseconds(200));
        };

        await game.RunCommandAsync();
        await message;

        Assert.Equal([typeof(SignedChatCommandPacket), typeof(SignedChatMessagePacket)], game.TakeSent().Select(sent => sent.GetType()));
    }

    [Theory]
    [MemberData(nameof(SeenMessagesVersions))]
    public async Task NewServerKnowsNothingOfThePreviousOne(int version)
    {
        using var game = await Game.StartAsync(version);
        await game.ReceiveAsync(ChatMessage(messageCount: 3, 17, 19));
        await game.ReceiveAsync(new ChatAcknowledgementPacket { MessageCount = 5 });
        game.TakeSent();

        await game.JoinServerAsync();
        await game.RunCommandAsync();
        Assert.Empty(SeenPositions(Assert.IsType<SignedChatCommandPacket>(Assert.Single(game.TakeSent()))));

        await game.ReceiveAsync(ChatMessage(messageCount: 1, 19));
        Assert.Equal(1, Assert.IsType<SignedChatMessagePacket>(Assert.Single(game.TakeSent())).MessageCount);
    }

    [Theory]
    [MemberData(nameof(SeenMessagesVersions))]
    public async Task NextMessageTellsWhatACanceledOneWouldHave(int version)
    {
        var plugin = new CancelingListener { IsActive = true };
        using var game = await Game.StartAsync(version, plugin);

        await game.ReceiveAsync(ChatMessage(messageCount: 3, 18));
        await game.ReceiveAsync(new ChatAcknowledgementPacket { MessageCount = 2 });
        Assert.Empty(game.TakeSent());

        plugin.IsActive = false;
        await game.ReceiveAsync(ChatMessage(messageCount: 1, 19));
        Assert.Equal(6, Assert.IsType<SignedChatMessagePacket>(Assert.Single(game.TakeSent())).MessageCount);

        // A player can go on chatting while a plugin mutes it. Its game then sends no acknowledgement.
        plugin.IsActive = true;
        await game.ReceiveAsync(ChatMessage(messageCount: 45, 19));
        Assert.Equal(25, Assert.IsType<ChatAcknowledgementPacket>(Assert.Single(game.TakeSent())).MessageCount);
    }

    [Theory]
    [MemberData(nameof(SeenMessagesVersions))]
    public async Task MessageThatAPluginReplacesTellsTheServerTheSame(int version)
    {
        using var game = await Game.StartAsync(version, new ReplacingListener());

        await game.ReceiveAsync(new ChatAcknowledgementPacket { MessageCount = 20 });
        await game.ReceiveAsync(ChatMessage(messageCount: 3, 17, 19));
        await game.RunCommandAsync();

        var sent = game.TakeSent();
        Assert.Equal([23, 0], sent.Cast<ISeenMessagesPacket>().Select(packet => packet.MessageCount));
        Assert.Equal("replaced", Assert.IsType<SignedChatMessagePacket>(sent[0]).Message);

        var command = Assert.IsType<SignedChatCommandPacket>(sent[1]);
        Assert.Equal(Time, command.Timestamp);
        Assert.Equal([17, 19], SeenPositions(command));

        await game.ReceiveAsync(Command(messageCount: 1, 19));
        Assert.Equal(1, Assert.IsType<SignedChatCommandPacket>(Assert.Single(game.TakeSent())).MessageCount);
    }

    [Theory]
    [MemberData(nameof(SeenMessagesVersions))]
    public async Task CommandWaitsWhilePluginsHandleAMessage(int version)
    {
        using var game = await Game.StartAsync(version, new ReplacingListener());

        // The server already has the copy when the commands run, but the proxy hasn't heard of it
        game.Sending = message =>
        {
            if (message is not SignedChatMessagePacket)
                return;

            foreach (var command in new[] { "first", "second" })
                Assert.True(Task.Run(() => game.RunCommandAsync(command), TestContext.Current.CancellationToken).Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        };

        await game.ReceiveAsync(ChatMessage(messageCount: 3, 17, 19));

        var sent = game.TakeSent();
        Assert.Equal("replaced", Assert.IsType<SignedChatMessagePacket>(sent[0]).Message);

        var commands = sent[1..].Cast<SignedChatCommandPacket>().ToArray();
        Assert.Equal(["first", "second"], commands.Select(command => command.Command));
        Assert.All(commands, command => Assert.Equal([17, 19], SeenPositions(command)));

        await game.RunCommandAsync();
        Assert.Single(game.TakeSent());
    }

    [Theory]
    [MemberData(nameof(SeenMessagesVersions))]
    public async Task CommandsGoOnAfterAPluginFails(int version)
    {
        var plugin = new FailingListener();
        using var game = await Game.StartAsync(version, plugin);

        // For example because the plugin wrote to another player that has just left
        await Assert.ThrowsAsync<StreamClosedException>(() => game.ReceiveAsync(ChatMessage(messageCount: 3, 19)));
        await game.RunCommandAsync();
        Assert.Empty(game.TakeSent());

        // The server's packets come at any time, so they don't tell that the player's message is over
        await game.ReceiveAsync(new MinecraftBinaryPacket(id: 0, new MemoryStream()), Direction.Clientbound);
        Assert.Empty(game.TakeSent());

        Assert.False(await game.ReceiveAsync(new MinecraftBinaryPacket(id: 0, new MemoryStream())));
        Assert.IsType<SignedChatCommandPacket>(Assert.Single(game.TakeSent()));

        await game.RunCommandAsync();
        Assert.IsType<SignedChatCommandPacket>(Assert.Single(game.TakeSent()));

        plugin.IsActive = false;
        await game.ReceiveAsync(ChatMessage(messageCount: 1, 19));
        Assert.Equal(4, Assert.IsType<SignedChatMessagePacket>(Assert.Single(game.TakeSent())).MessageCount);
    }

    [Theory]
    [MemberData(nameof(SeenMessagesVersions))]
    public async Task MessageThatAPluginSendsTwiceTellsTheServerOnce(int version)
    {
        using var game = await Game.StartAsync(version, new ReplacingListener { KeepsOriginal = true });

        await game.ReceiveAsync(ChatMessage(messageCount: 3, 19));
        Assert.Equal([3, 0], game.TakeSent().Cast<SignedChatMessagePacket>().Select(packet => packet.MessageCount));
    }

    [Theory]
    [MemberData(nameof(SeenMessagesVersions))]
    public async Task CopyOfAPluginsOwnTypeTellsTheServerTheSame(int version)
    {
        var plugin = new OwnTypesListener { SendsCopy = true };
        using var game = await Game.StartAsync(version, plugin);
        game.Register<PluginMessage>(PacketIdDefinitions.ServerboundSignedChatMessage);

        plugin.Sent = () => game.RunCommandAsync();
        await game.ReceiveAsync(ChatMessage(messageCount: 3, 17, 19));
        plugin.Sent = null;

        var sent = game.TakeSent();
        Assert.Equal(3, Assert.IsType<PluginMessage>(sent[0]).MessageCount);

        var command = Assert.IsType<SignedChatCommandPacket>(sent[1]);
        Assert.Equal(Time, command.Timestamp);
        Assert.Equal([17, 19], SeenPositions(command));

        plugin.SendsCopy = false;
        await game.ReceiveAsync(Command(messageCount: 1, 19));
        Assert.Equal(1, Assert.IsType<SignedChatCommandPacket>(Assert.Single(game.TakeSent())).MessageCount);
    }

    [Theory]
    [MemberData(nameof(SeenMessagesVersions))]
    public async Task AcknowledgementOfAPluginCounts(int version)
    {
        var plugin = new OwnTypesListener { SendsAcknowledgement = true };
        using var game = await Game.StartAsync(version, plugin);
        game.Register<PluginMessage>(PacketIdDefinitions.ServerboundSignedChatMessage);
        game.Register<PluginAcknowledgement>(PacketIdDefinitions.ServerboundChatAcknowledgement);

        await game.ReceiveAsync(Command(messageCount: 5, 2, 17, 19));
        await game.ReceiveAsync(ChatMessage(messageCount: 3, 19));
        await game.RunCommandAsync();

        // The player goes on as if the server knew what the canceled message told
        var sent = game.TakeSent();
        Assert.Equal(3, Assert.IsType<PluginAcknowledgement>(sent[1]).MessageCount);
        Assert.Equal([19], SeenPositions(Assert.IsType<SignedChatCommandPacket>(sent[2])));

        plugin.SendsAcknowledgement = false;
        await game.ReceiveAsync(Command(messageCount: 1, 19));
        Assert.Equal(1, Assert.IsType<SignedChatCommandPacket>(Assert.Single(game.TakeSent())).MessageCount);
    }

    [Theory]
    [MemberData(nameof(SeenMessagesVersions))]
    public async Task AcknowledgementOfOnlySomeMessagesCounts(int version)
    {
        var plugin = new OwnTypesListener { SendsAcknowledgement = true, HeldBackCount = 1 };
        using var game = await Game.StartAsync(version, plugin);
        game.Register<PluginMessage>(PacketIdDefinitions.ServerboundSignedChatMessage);
        game.Register<PluginAcknowledgement>(PacketIdDefinitions.ServerboundChatAcknowledgement);

        await game.ReceiveAsync(Command(messageCount: 5, 2, 17, 19));
        await game.ReceiveAsync(ChatMessage(messageCount: 4, 19));
        await game.RunCommandAsync();

        // The server forgets the oldest three of the messages that the player's command told of
        Assert.Equal([14, 16], SeenPositions(Assert.IsType<SignedChatCommandPacket>(game.TakeSent()[^1])));

        await game.ReceiveAsync(Command(messageCount: 1, 19));
        Assert.Equal(2, Assert.IsType<SignedChatCommandPacket>(Assert.Single(game.TakeSent())).MessageCount);
    }

    [Theory]
    [MemberData(nameof(SeenMessagesVersions))]
    public async Task WhatTheProxySendsCountsOnceWhenAPluginSeesItAsItsOwnType(int version)
    {
        var plugin = new OwnTypesListener();
        using var game = await Game.StartAsync(version, plugin);
        game.Register<PluginMessage>(PacketIdDefinitions.ServerboundSignedChatMessage);
        game.Register<PluginAcknowledgement>(PacketIdDefinitions.ServerboundChatAcknowledgement);

        await game.ReceiveAsync(ChatMessage(messageCount: 3, 19));
        await game.ReceiveAsync(new ChatAcknowledgementPacket { MessageCount = 40 });
        await game.ReceiveAsync(ChatMessage(messageCount: 1, 19));

        Assert.Equal([3, 20, 21], plugin.SentCounts);
        Assert.Equal([typeof(SignedChatMessagePacket), typeof(ChatAcknowledgementPacket), typeof(SignedChatMessagePacket)], game.TakeSent().Select(message => message.GetType()));

        await game.ReceiveAsync(ChatMessage(messageCount: 2, 19));
        Assert.Equal(2, Assert.IsType<SignedChatMessagePacket>(Assert.Single(game.TakeSent())).MessageCount);
    }

    [Theory]
    [MemberData(nameof(SeenMessagesVersions))]
    public async Task OtherPacketOfAPluginIsNotReadAgain(int version)
    {
        using var game = await Game.StartAsync(version);

        // The proxy's type for this ID couldn't read it
        game.Register<PluginAcknowledgement>(PacketIdDefinitions.ServerboundCommandSuggestionsRequest);
        await game.Link.SendPacketAsync(new PluginAcknowledgement { MessageCount = 1 }, TestContext.Current.CancellationToken);

        Assert.IsType<PluginAcknowledgement>(Assert.Single(game.TakeSent()));
        Assert.Empty(game.ListenerExceptions);
    }

    [Theory]
    [MemberData(nameof(SeenMessagesVersions))]
    public async Task CommandOfAPlayerIsLookedUpOnce(int version)
    {
        using var game = await Game.StartAsync(version);

        await game.ReceiveAsync(Command(messageCount: 0));
        Assert.Equal(1, game.LookedUpCommands);
    }

    [Theory]
    [MemberData(nameof(SeenMessagesVersions))]
    public async Task PlayerThatLeftIsForgotten(int version)
    {
        using var game = await Game.StartAsync(version);
        await game.LeaveAsync();

        Assert.False(await game.ReceiveAsync(ChatMessage(messageCount: 0)));
    }

    [Fact]
    public async Task OtherVersionsGetThePacketOfTheirOwn()
    {
        using var old = await Game.StartAsync(ProtocolVersion.MINECRAFT_1_18_2.Value);
        await old.RunCommandAsync();
        Assert.Equal("/spawn", Assert.IsType<V1_20_1.Packets.Serverbound.ChatMessagePacket>(Assert.Single(old.TakeSent())).Text);

        using var latest = await Game.StartAsync(ProtocolVersion.MINECRAFT_1_20_5.Value);
        await latest.RunCommandAsync();
        Assert.Equal("spawn", Assert.IsType<Latest.Packets.Serverbound.ChatCommandPacket>(Assert.Single(latest.TakeSent())).Command);

        // The link sends it on
        Assert.False(await latest.ReceiveAsync(Command(messageCount: 3, 19)));
    }

    private static SignedChatMessagePacket ChatMessage(int messageCount, params int[] seen)
    {
        return new SignedChatMessagePacket { Message = "hi", Timestamp = Time, Salt = 0, Signature = null, MessageCount = messageCount, Acknowledged = Seen(seen) };
    }

    private static SignedChatCommandPacket Command(int messageCount, params int[] seen)
    {
        return new SignedChatCommandPacket { Command = "msg Steve hello", Timestamp = Time, Salt = 0, ArgumentSignatures = [], MessageCount = messageCount, Acknowledged = Seen(seen) };
    }

    private static BitArray Seen(int[] positions)
    {
        var acknowledged = new BitArray(length: 20);

        foreach (var position in positions)
            acknowledged[position] = true;

        return acknowledged;
    }

    private static IEnumerable<int> SeenPositions(ISeenMessagesPacket packet)
    {
        return Enumerable.Range(0, packet.Acknowledged.Length).Where(position => packet.Acknowledged[position]);
    }

    private class CancelingListener : IEventListener
    {
        public bool IsActive { get; set; }

        [Subscribe(PostOrder.Last)]
        public void OnMessageReceived(MessageReceivedEvent @event)
        {
            if (IsActive)
                @event.Cancel();
        }
    }

    private class FailingListener : IEventListener
    {
        public bool IsActive { get; set; } = true;

        [Subscribe]
        public async ValueTask OnMessageReceived(MessageReceivedEvent @event, CancellationToken cancellationToken)
        {
            await Task.Yield();

            if (IsActive && @event.Message is SignedChatMessagePacket)
                throw new StreamClosedException();
        }
    }

    private class ReplacingListener : IEventListener
    {
        public bool KeepsOriginal { get; init; }

        [Subscribe(PostOrder.First)]
        public async ValueTask OnMessageReceived(MessageReceivedEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Message is not SignedChatMessagePacket message)
                return;

            if (!KeepsOriginal)
                @event.Cancel();

            await @event.Link.SendPacketAsync(new SignedChatMessagePacket { Message = "replaced", Timestamp = message.Timestamp, Salt = 0, Signature = null, MessageCount = message.MessageCount, Acknowledged = message.Acknowledged }, cancellationToken);
        }
    }

    // A plugin that uses packet types of its own, like the one in the documentation
    private class OwnTypesListener : IEventListener
    {
        public bool SendsCopy { get; set; }
        public bool SendsAcknowledgement { get; set; }
        public int HeldBackCount { get; init; }
        public Func<Task>? Sent { get; set; }
        public List<int> SentCounts { get; } = [];

        [Subscribe]
        public async ValueTask OnMessageReceived(MessageReceivedEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Message is not PluginMessage message)
                return;

            if (SendsCopy || SendsAcknowledgement)
                @event.Cancel();

            if (SendsCopy)
                await @event.Link.SendPacketAsync(message, cancellationToken);

            if (SendsAcknowledgement)
                await @event.Link.SendPacketAsync(new PluginAcknowledgement { MessageCount = message.MessageCount - HeldBackCount }, cancellationToken);
        }

        [Subscribe(PostOrder.First)]
        public async ValueTask OnMessageSent(MessageSentEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Message is PluginMessage message)
                SentCounts.Add(message.MessageCount);

            if (@event.Message is PluginAcknowledgement acknowledgement)
                SentCounts.Add(acknowledgement.MessageCount);

            if (@event.Message is PluginMessage && Sent is not null)
                await Sent();
        }
    }

    private class PluginMessage : IMinecraftServerboundPacket<PluginMessage>
    {
        public required string Text { get; init; }
        public required byte[] TimeSaltAndNoSignature { get; init; }
        public required int MessageCount { get; init; }
        public required byte[] Acknowledged { get; init; }

        public void Encode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
        {
            buffer.WriteString(Text);
            buffer.Write(TimeSaltAndNoSignature);
            buffer.WriteVarInt(MessageCount);
            buffer.Write(Acknowledged);
        }

        public static PluginMessage Decode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
        {
            return new PluginMessage { Text = buffer.ReadString(), TimeSaltAndNoSignature = buffer.Read(17).ToArray(), MessageCount = buffer.ReadVarInt(), Acknowledged = buffer.Read(3).ToArray() };
        }

        public void Dispose()
        {
            GC.SuppressFinalize(this);
        }
    }

    private class PluginAcknowledgement : IMinecraftServerboundPacket<PluginAcknowledgement>
    {
        public required int MessageCount { get; init; }

        public void Encode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
        {
            buffer.WriteVarInt(MessageCount);
        }

        public static PluginAcknowledgement Decode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
        {
            return new PluginAcknowledgement { MessageCount = buffer.ReadVarInt() };
        }

        public void Dispose()
        {
            GC.SuppressFinalize(this);
        }
    }

    private class Game : IDisposable
    {
        private readonly List<INetworkMessage> _sent = [];
        private readonly TcpClient _client = new();
        private readonly EventService _events;
        private readonly MinecraftPlayer _player;
        private readonly IPlugin _protocol;

        public ILink Link { get; }
        public List<object?> ListenerExceptions { get; } = [];
        public int LookedUpCommands { get; private set; }
        public bool IsProxyCommand { get; set; }
        public bool IsPlaying { get; set; } = true;
        public Action<INetworkMessage>? Sending { get; set; }

        private Game(ProtocolVersion version, IEventListener? plugin)
        {
            var stream = new MinecraftPacketMessageStream();
            var channel = StandIn.Create<INetworkChannel>((method, arguments) =>
            {
                if (method.Name is nameof(INetworkChannel.TryGet))
                {
                    arguments[0] = stream;
                    return true;
                }

                if (method.Name is nameof(INetworkChannel.WriteMessageAsync) && arguments[0] is INetworkMessage message)
                {
                    Sending?.Invoke(message);
                    _sent.Add(message);
                }

                return null;
            });

            var links = StandIn.Create<ILinkService>((_, arguments) =>
            {
                arguments[1] = Link;
                return true;
            });

            var services = new Container();
            _events = new EventService(StandIn.Create<ILogger<EventService>>((method, arguments) =>
            {
                if (method.Name is nameof(ILogger.Log))
                    ListenerExceptions.Add(arguments[3]);

                return null;
            }), services);
            services.RegisterInstance<IEventService>(_events);
            services.RegisterInstance(links);
            services.RegisterInstance<IDependencyService>(new DependencyService(NullLogger<DependencyService>.Instance, services));

            var context = StandIn.Create<IPlayerContext>((method, _) => method.Name switch
            {
                "get_Services" => services,
                "get_Channel" => channel,
                _ => null
            });

            _player = new MinecraftPlayer(_client, context, remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, version);
            Link = StandIn.Create<ILink>((method, _) => method.Name switch
            {
                "get_Player" => _player,
                "get_ServerChannel" => channel,
                "get_IsAlive" => IsPlaying,
                _ => null
            });

            var commands = StandIn.Create<ICommandService>((_, _) =>
            {
                LookedUpCommands++;
                return ValueTask.FromResult(IsProxyCommand ? CommandExecutionResult.Executed : CommandExecutionResult.Forwarded);
            });

            var plugins = StandIn.Create<IDependencyService>((_, _) => null);
            var players = StandIn.Create<IPlayerService>((_, _) => null);
            var v1_20_1 = new V1_20_1.Plugin(plugins);
            var latest = new Latest.Plugin(plugins);

            _protocol = version > ProtocolVersion.MINECRAFT_1_20 ? latest : v1_20_1;
            channel.MinecraftRegistries.Setup(_protocol, version);

            _events.RegisterListeners(new V1_20_1.Registries.RegistryService(NullLogger<V1_20_1.Registries.RegistryService>.Instance, v1_20_1, players, links, _events));
            _events.RegisterListeners(new Latest.Registries.RegistryService(NullLogger<Latest.Registries.RegistryService>.Instance, latest, players, links, _events));
            _events.RegisterListeners(new V1_20_1.Commands.CommandService(NullLogger<V1_20_1.Commands.CommandService>.Instance, _events, commands));
            _events.RegisterListeners(new Latest.Commands.CommandService(NullLogger<Latest.Commands.CommandService>.Instance, _events, commands));

            if (plugin is not null)
                _events.RegisterListeners(plugin);
        }

        public static async Task<Game> StartAsync(int version, IEventListener? plugin = null)
        {
            var game = new Game(ProtocolVersion.Get(version), plugin);
            await game.JoinServerAsync();

            return game;
        }

        public async Task JoinServerAsync()
        {
            var channel = Link.ServerChannel;
            await _events.ThrowAsync(new PhaseChangedEvent(Link, _player, Side.Server, channel, Phase.Play), TestContext.Current.CancellationToken);

            // From 1.20.2 on, a packet of the server changes them
            if (_protocol is Latest.Plugin)
            {
                channel.ReplaceSystemPackets(Operation.Read, _protocol, Latest.Registries.Registry.ClientboundPlayMappings);
                channel.ReplaceSystemPackets(Operation.Write, _protocol, Latest.Registries.Registry.ServerboundPlayMappings);
            }
        }

        public void Register<T>(MinecraftPacketIdMapping[] mappings) where T : IMinecraftPacket
        {
            foreach (var operation in new[] { Operation.Read, Operation.Write })
                Link.ServerChannel.MinecraftRegistries.PacketIdPlugins.Get(operation, _protocol).RegisterPacket<T>(_player.ProtocolVersion, mappings);
        }

        public async Task LeaveAsync()
        {
            await _events.ThrowAsync(new PlayerDisconnectedEvent(_player), TestContext.Current.CancellationToken);
        }

        public async Task RunCommandAsync(string command = "spawn")
        {
            await _events.ThrowAsync(new ChatCommandSendEvent(_player, command, Side.Proxy), TestContext.Current.CancellationToken);
        }

        public async Task<bool> ReceiveAsync(INetworkMessage message, Direction direction = Direction.Serverbound)
        {
            var from = direction is Direction.Serverbound ? Side.Client : Side.Server;
            return await _events.ThrowWithResultAsync(new MessageReceivedEvent(from, from, Side.Proxy, direction, message, Link, _player), TestContext.Current.CancellationToken);
        }

        public INetworkMessage[] TakeSent()
        {
            INetworkMessage[] sent = [.. _sent];
            _sent.Clear();

            return sent;
        }

        public void Dispose()
        {
            _client.Dispose();
        }
    }
}
