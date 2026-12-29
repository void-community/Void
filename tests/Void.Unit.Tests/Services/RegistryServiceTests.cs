using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Buffers;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Channels.Extensions;
using Void.Minecraft.Network.Messages.Packets;
using Void.Minecraft.Network.Registries.PacketId.Extensions;
using Void.Minecraft.Network.Registries.PacketId.Mappings;
using Void.Minecraft.Network.Registries.Transformations.Extensions;
using Void.Minecraft.Network.Registries.Transformations.Mappings;
using Void.Minecraft.Network.Registries.Transformations.Properties;
using Void.Minecraft.Players;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Links;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Network.Messages;
using Void.Proxy.Api.Network.Streams.Recyclable;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Events;
using Void.Proxy.Plugins.Common.Network.Channels;
using Void.Proxy.Plugins.Common.Network.Messages.Binary;
using Void.Proxy.Plugins.Common.Network.Streams.Packet;
using Void.Proxy.Plugins.Common.Services.Registries;
using Void.Proxy.Plugins.Dependencies;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Services;

public class RegistryServiceTests
{
    private const int PacketId = 0x42;
    private static readonly byte[] Message = [1, 2, 3];

    [Fact]
    public async Task KeepsTheTransformationsOfAPluginWhenTheLinkStops()
    {
        using var client = new TcpClient();
        var player = new MinecraftPlayer(client, StandIn.Create<IPlayerContext>((_, _) => null), remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, ProtocolVersion.MINECRAFT_1_20);
        using var playerChannel = new SimpleMinecraftChannel(new MinecraftPacketMessageStream());
        using var serverChannel = new SimpleMinecraftChannel(new MinecraftPacketMessageStream());
        var link = StandIn.Create<ILink>((method, _) => method.Name is "get_ServerChannel" ? serverChannel : playerChannel);

        playerChannel.MinecraftRegistries.Setup(new FirstPlugin(), player.ProtocolVersion);
        var transformations = playerChannel.MinecraftRegistries.PacketTransformationsPlugins;
        transformations.Get(new SecondPlugin()).RegisterTransformations<SecondPacket>(player.ProtocolVersion, new MinecraftPacketTransformationMapping(ProtocolVersion.MINECRAFT_1_21, ProtocolVersion.MINECRAFT_1_21_2, _ => { }));

        var services = new Container();
        var events = new EventService(NullLogger<EventService>.Instance, services);
        services.RegisterInstance<IDependencyService>(new DependencyService(NullLogger<DependencyService>.Instance, services));
        events.RegisterListeners(new RegistryService(NullLogger<AbstractRegistryService>.Instance, events));

        await events.ThrowAsync(new LinkStoppedEvent(link, player, LinkStopReason.Requested), TestContext.Current.CancellationToken);

        Assert.False(transformations.IsEmpty);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(typeof(MinecraftBinaryPacket), true)] // Canceled before plugins read it
    [InlineData(typeof(FirstPacket), true)]
    [InlineData(typeof(SecondPacket), true)]
    public async Task CancelsAMessageThatOneOfThePluginsReadingItCancels(Type? canceledMessage, bool canceled)
    {
        Assert.Equal(canceled, await ReceiveAsync(new CancelingListener(canceledMessage)));
    }

    [Fact]
    public async Task CancelsAMessageWhosePluginFailsAfterCancelingIt()
    {
        Assert.True(await ReceiveAsync(new CancelingListener(typeof(SecondPacket)) { Fails = true }));
    }

    [Fact]
    public async Task KeepsAMessageCanceledThatTheNextPluginWantsForwarded()
    {
        Assert.True(await ReceiveAsync(new CancelingListener(typeof(FirstPacket)) { ForwardsSecondPacket = true }));
    }

    [Fact]
    public async Task ShowsTheNextPluginThatAMessageIsCanceled()
    {
        var listener = new CancelingListener(typeof(FirstPacket));
        await ReceiveAsync(listener);

        Assert.True(listener.WasCanceledForSecondPlugin);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task GivesAMessageToTheNextPluginWhenOneFails(bool isProtocolPacket, bool isSent, bool cannotDecode)
    {
        var listener = new ReadingListener { Fails = true };
        var errors = 0;

        if (cannotDecode)
            await ReceiveAsync<UndecodablePacket>(listener, isSent, isProtocolPacket, () => errors++);
        else
            await ReceiveAsync<FirstPacket>(listener, isSent, isProtocolPacket, () => errors++);

        Assert.Equal(Message, listener.ReadBySecondPlugin);
        Assert.Equal(1, errors);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task GivesAPluginTheMessageAsItsTransformationChangesIt(bool isProtocolPacket, bool isShortened)
    {
        var listener = new ReadingListener();
        await ReceiveAsync<FirstPacket>(listener, isProtocolPacket: isProtocolPacket, transformation: isShortened ? KeepFirstByte : AddByte);

        Assert.Equal(isShortened ? [1] : [9, 1, 2, 3], listener.ReadBySecondPlugin);

        static void KeepFirstByte(IMinecraftBinaryPacketWrapper wrapper)
        {
            wrapper.Passthrough<ByteProperty>();
            wrapper.Read<ByteProperty>();
            wrapper.Read<ByteProperty>();
        }

        static void AddByte(IMinecraftBinaryPacketWrapper wrapper)
        {
            wrapper.Write(ByteProperty.FromPrimitive(9));
            wrapper.Passthrough<ByteProperty>();
            wrapper.Passthrough<ByteProperty>();
            wrapper.Passthrough<ByteProperty>();
        }
    }

    [Fact]
    public async Task PassesOnAnEncryptedConnectionThatTheProxyCannotRead()
    {
        using var client = new TcpClient();
        var player = new MinecraftPlayer(client, StandIn.Create<IPlayerContext>((_, _) => null), remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, ProtocolVersion.MINECRAFT_1_21);
        var channelWithoutPackets = StandIn.Create<INetworkChannel>((method, _) => method.Name is nameof(INetworkChannel.TryGet) ? false : null);
        var link = StandIn.Create<ILink>((method, _) => method.Name is "get_ServerChannel" ? channelWithoutPackets : null);
        var message = new BufferedBinaryMessage(RecyclableStream.RecyclableMemoryStreamManager.GetStream());
        var service = new RegistryService(NullLogger<AbstractRegistryService>.Instance, StandIn.Create<IEventService>((_, _) => null));

        var received = new MessageReceivedEvent(Side.Server, Side.Server, Side.Proxy, Direction.Clientbound, message, link, player);
        await service.OnMessageReceivedWithCustomRegistry(received, TestContext.Current.CancellationToken);
        await service.OnMessageSentWithCustomRegistry(new MessageSentEvent(Side.Client, Side.Proxy, Side.Server, Direction.Serverbound, message, link, player), TestContext.Current.CancellationToken);

        Assert.False(received.Result);
    }

    private static async Task<bool> ReceiveAsync(CancelingListener listener)
    {
        return await ReceiveAsync<FirstPacket>(listener);
    }

    /// <summary>Receives or sends a message that two plugins read, each as its own packet. The protocol may know the message as well.</summary>
    /// <returns>Whether a received message is canceled.</returns>
    private static async Task<bool> ReceiveAsync<TFirstPacket>(IEventListener listener, bool isSent = false, bool isProtocolPacket = false, Action? onError = null, MinecraftPacketTransformation? transformation = null) where TFirstPacket : Packet<TFirstPacket>, new()
    {
        using var client = new TcpClient();
        var player = new MinecraftPlayer(client, StandIn.Create<IPlayerContext>((_, _) => null), remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, ProtocolVersion.MINECRAFT_1_21);

        var stream = new MinecraftPacketMessageStream();
        var serverChannel = StandIn.Create<INetworkChannel>((method, arguments) =>
        {
            if (method.Name is not nameof(INetworkChannel.TryGet))
                return null;

            arguments[0] = stream;
            return true;
        });

        var link = StandIn.Create<ILink>((method, _) => method.Name switch
        {
            "get_Player" => player,
            "get_ServerChannel" or "get_PlayerChannel" => serverChannel,
            _ => null
        });

        serverChannel.MinecraftRegistries.Setup(new FirstPlugin(), player.ProtocolVersion);
        var plugins = serverChannel.MinecraftRegistries.PacketIdPlugins;
        var secondPlugin = new SecondPlugin();
        var operation = isSent ? Operation.Write : Operation.Read;
        plugins.Get(operation, new FirstPlugin()).RegisterPacket<TFirstPacket>(player.ProtocolVersion, new MinecraftPacketIdMapping(PacketId, ProtocolVersion.MINECRAFT_1_21));
        plugins.Get(operation, secondPlugin).RegisterPacket<SecondPacket>(player.ProtocolVersion, new MinecraftPacketIdMapping(PacketId, ProtocolVersion.MINECRAFT_1_21));

        if (transformation is not null)
            serverChannel.MinecraftRegistries.PacketTransformationsPlugins.Get(secondPlugin).Add(new Dictionary<IEnumerable<MinecraftPacketTransformationMapping>, Type> { { [new(ProtocolVersion.MINECRAFT_1_21, ProtocolVersion.MINECRAFT_1_21_2, transformation)], typeof(SecondPacket) } }, player.ProtocolVersion);

        if (isProtocolPacket)
            serverChannel.MinecraftRegistries.PacketIdSystem.ReplacePackets(Operation.Read, new Dictionary<MinecraftPacketIdMapping[], Type> { { [new(PacketId, ProtocolVersion.MINECRAFT_1_21)], typeof(ProtocolPacket) } });

        var logger = StandIn.Create<ILogger<AbstractRegistryService>>((method, _) =>
        {
            if (method.Name is nameof(ILogger.Log))
                onError?.Invoke();

            return null;
        });

        var services = new Container();
        var events = new EventService(NullLogger<EventService>.Instance, services);
        services.RegisterInstance<IDependencyService>(new DependencyService(NullLogger<DependencyService>.Instance, services));
        events.RegisterListeners(listener, new RegistryService(logger, events));

        INetworkMessage message = isProtocolPacket ? new ProtocolPacket { Data = Message } : new MinecraftBinaryPacket(PacketId, new MemoryStream(Message));

        if (isSent)
        {
            await events.ThrowAsync(new MessageSentEvent(Side.Server, Side.Proxy, Side.Client, Direction.Clientbound, message, link, player), TestContext.Current.CancellationToken);
            return false;
        }

        return await events.ThrowWithResultAsync(new MessageReceivedEvent(Side.Server, Side.Server, Side.Proxy, Direction.Clientbound, message, link, player), TestContext.Current.CancellationToken);
    }

    /// <summary>Cancels the message, or the copy of it that one of the plugins reads.</summary>
    private class CancelingListener(Type? canceledMessage) : IEventListener
    {
        public bool Fails { get; init; }

        public bool ForwardsSecondPacket { get; init; }

        public bool WasCanceledForSecondPlugin { get; private set; }

        [Subscribe]
        public async ValueTask OnMessageReceived(MessageReceivedEvent @event)
        {
            if (@event.Message is SecondPacket)
            {
                WasCanceledForSecondPlugin = @event.Result;

                if (ForwardsSecondPacket)
                    @event.Result = false;
            }

            if (@event.Message.GetType() != canceledMessage)
                return;

            @event.Cancel();
            await Task.Yield();

            if (Fails)
                throw new IOException("The plugin couldn't answer the message.");
        }
    }

    /// <summary>Remembers what the second plugin reads, and can fail for the first plugin's copy of the message.</summary>
    private class ReadingListener : IEventListener
    {
        public bool Fails { get; init; }

        public byte[]? ReadBySecondPlugin { get; private set; }

        [Subscribe]
        public async ValueTask OnMessageReceived(MessageReceivedEvent @event, CancellationToken cancellationToken)
        {
            await ReadAsync(@event.Message, cancellationToken);
        }

        [Subscribe]
        public async ValueTask OnMessageSent(MessageSentEvent @event, CancellationToken cancellationToken)
        {
            await ReadAsync(@event.Message, cancellationToken);
        }

        private async Task ReadAsync(INetworkMessage message, CancellationToken cancellationToken)
        {
            await Task.Delay(1, cancellationToken);

            if (Fails && message is FirstPacket)
                throw new IOException("The plugin couldn't handle the message.");

            if (message is SecondPacket secondPacket)
                ReadBySecondPlugin = secondPacket.Data;
        }
    }

    private abstract class Packet<TPacket> : IMinecraftPacket<TPacket> where TPacket : Packet<TPacket>, new()
    {
        public byte[] Data { get; init; } = [];

        public void Encode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
        {
            buffer.Write(Data);
        }

        public static TPacket Decode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
        {
            var firstByte = buffer.ReadUnsignedByte();

            if (typeof(TPacket) == typeof(UndecodablePacket))
                throw new InvalidDataException("The plugin couldn't read the message.");

            return new TPacket { Data = [firstByte, .. buffer.ReadToEnd()] };
        }

        public void Dispose()
        {
            GC.SuppressFinalize(this);
        }
    }

    private class FirstPacket : Packet<FirstPacket>;

    private class SecondPacket : Packet<SecondPacket>;

    private class UndecodablePacket : Packet<UndecodablePacket>;

    private class ProtocolPacket : Packet<ProtocolPacket>;

    private class FirstPlugin : IPlugin
    {
        public string Name => nameof(FirstPlugin);
    }

    private class SecondPlugin : IPlugin
    {
        public string Name => nameof(SecondPlugin);
    }

    private class RegistryService(ILogger<AbstractRegistryService> logger, IEventService events) : AbstractRegistryService(logger, new FirstPlugin(), StandIn.Create<IPlayerService>((_, _) => null), StandIn.Create<ILinkService>((_, _) => null), events)
    {
        protected override bool IsSupportedVersion(ProtocolVersion version)
        {
            return true;
        }

        protected override void SetupRegistries(INetworkChannel channel, Side side, ProtocolVersion protocolVersion)
        {
        }
    }
}
