using System;
using System.IO;
using System.Net.Sockets;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Buffers;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Channels.Extensions;
using Void.Minecraft.Network.Messages.Packets;
using Void.Minecraft.Network.Registries.PacketId.Extensions;
using Void.Minecraft.Network.Registries.PacketId.Mappings;
using Void.Minecraft.Players;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Events;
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

    /// <summary>Receives a message that two plugins read, each as its own packet.</summary>
    /// <returns>Whether the message is canceled.</returns>
    private static async Task<bool> ReceiveAsync(CancelingListener listener)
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
            "get_ServerChannel" => serverChannel,
            _ => null
        });

        serverChannel.MinecraftRegistries.Setup(new FirstPlugin(), player.ProtocolVersion);
        var plugins = serverChannel.MinecraftRegistries.PacketIdPlugins;
        plugins.Get(Operation.Read, new FirstPlugin()).RegisterPacket<FirstPacket>(player.ProtocolVersion, new MinecraftPacketIdMapping(PacketId, ProtocolVersion.MINECRAFT_1_21));
        plugins.Get(Operation.Read, new SecondPlugin()).RegisterPacket<SecondPacket>(player.ProtocolVersion, new MinecraftPacketIdMapping(PacketId, ProtocolVersion.MINECRAFT_1_21));

        var services = new Container();
        var events = new EventService(NullLogger<EventService>.Instance, services);
        services.RegisterInstance<IDependencyService>(new DependencyService(NullLogger<DependencyService>.Instance, services));
        events.RegisterListeners(listener, new RegistryService(events));

        var message = new MinecraftBinaryPacket(PacketId, new MemoryStream([1, 2, 3]));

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

    private abstract class Packet<TPacket> : IMinecraftPacket<TPacket> where TPacket : Packet<TPacket>, new()
    {
        public void Encode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
        {
        }

        public static TPacket Decode(ref MinecraftBuffer buffer, ProtocolVersion protocolVersion)
        {
            buffer.ReadToEnd();
            return new TPacket();
        }

        public void Dispose()
        {
            GC.SuppressFinalize(this);
        }
    }

    private class FirstPacket : Packet<FirstPacket>;

    private class SecondPacket : Packet<SecondPacket>;

    private class FirstPlugin : IPlugin
    {
        public string Name => nameof(FirstPlugin);
    }

    private class SecondPlugin : IPlugin
    {
        public string Name => nameof(SecondPlugin);
    }

    private class RegistryService(IEventService events) : AbstractRegistryService(NullLogger<AbstractRegistryService>.Instance, new FirstPlugin(), StandIn.Create<IPlayerService>((_, _) => null), StandIn.Create<ILinkService>((_, _) => null), events)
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
