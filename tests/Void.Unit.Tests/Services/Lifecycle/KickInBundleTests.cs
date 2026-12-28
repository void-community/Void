using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Events;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Registries;
using Void.Minecraft.Network.Registries.PacketId;
using Void.Minecraft.Network.Streams.Packet;
using Void.Minecraft.Players;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Network.Messages;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Plugins.Common.Network.Packets.Clientbound;
using Void.Proxy.Plugins.Common.Services.Lifecycle;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;
using Latest = Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest;
using Older = Void.Proxy.Plugins.ProtocolSupport.Java.v1_13_to_1_20_1;

namespace Void.Unit.Tests.Services.Lifecycle;

public class KickInBundleTests
{
    /// <summary>The versions, and how many packets of the kick the player gets before the server ends the bundle. -1 when the server doesn't.</summary>
    public static MatrixTheoryData<int, int> Bundles => new(
        [ProtocolVersion.MINECRAFT_1_19_4.Value, ProtocolVersion.MINECRAFT_1_20.Value, ProtocolVersion.MINECRAFT_1_20_2.Value, ProtocolVersion.Latest.Value],
        [-1, 0, 1]
    );

    [Theory]
    [MemberData(nameof(Bundles))]
    public async Task PlayerInABundleIsToldWhyItIsKicked(int protocol, int packetsBeforeEnd)
    {
        using var game = new Game(ProtocolVersion.Get(protocol), packetsBeforeEnd) { IsInBundle = true };

        await game.KickAsync();

        Assert.True(game.IsToldWhy);
    }

    [Theory]
    [InlineData(758)]
    [InlineData(761)]
    public async Task PlayerOfAVersionWithoutBundlesOnlyGetsTheReason(int protocol)
    {
        using var game = new Game(ProtocolVersion.Get(protocol));

        await game.KickAsync();

        Assert.IsType<JsonDisconnectPacket>(Assert.Single(game.Received));
    }

    /// <summary>A game that handles the packets of a bundle only when the bundle ends.</summary>
    private sealed class Game : IDisposable
    {
        private readonly TcpClient _client = new();
        private readonly MinecraftPlayer _player;
        private readonly AbstractLifecycleService _lifecycle;
        private readonly int _packetsBeforeEnd;
        private bool _hasReason;

        public bool IsInBundle { get; set; }
        public bool IsToldWhy { get; private set; }
        public List<INetworkMessage> Received { get; } = [];

        public Game(ProtocolVersion version, int packetsBeforeEnd = -1)
        {
            _packetsBeforeEnd = packetsBeforeEnd;

            var packetIds = StandIn.Create<IMinecraftPacketIdSystemRegistry>((method, _) => method.Name is "Contains" ? true : null);
            var registries = StandIn.Create<IRegistryHolder>((method, _) => method.Name is "get_PacketIdSystem" ? packetIds : null);
            var packets = StandIn.Create<IMinecraftPacketMessageStream>((method, _) => method.Name is "get_Registries" ? registries : null);

            var channel = StandIn.Create<INetworkChannel>((method, arguments) =>
            {
                if (method.Name is nameof(INetworkChannel.WriteMessageAsync) && arguments is [INetworkMessage message, ..])
                    Receive(message);

                if (method.Name is not nameof(INetworkChannel.TryGet))
                    return null;

                arguments[0] = packets;
                return true;
            });

            var context = StandIn.Create<IPlayerContext>((method, _) => method.Name is "get_Channel" ? channel : null);
            _player = new MinecraftPlayer(_client, context, remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, version);

            var events = StandIn.Create<IEventService>((_, _) => null);
            var players = StandIn.Create<IPlayerService>((_, _) => null);

            _lifecycle = version >= ProtocolVersion.MINECRAFT_1_20_2
                ? new Latest.Lifecycle.LifecycleService(NullLogger<Latest.Lifecycle.LifecycleService>.Instance, events, players)
                : new Older.Lifecycle.LifecycleService(NullLogger<Older.Lifecycle.LifecycleService>.Instance, events, players);
        }

        public async Task KickAsync()
        {
            var kick = new MinecraftPlayerKickEvent(_player);
            await _lifecycle.OnPlayerKickEvent(kick, TestContext.Current.CancellationToken);
            Assert.True(kick.Result);
        }

        public void Dispose()
        {
            _client.Dispose();
        }

        private void Receive(INetworkMessage message)
        {
            // The server's packets can arrive between any two packets of the proxy
            if (Received.Count == _packetsBeforeEnd)
                Handle(isBundleDelimiter: true);

            Received.Add(message);
            Handle(message is Latest.Packets.Clientbound.BundleDelimiterPacket or Older.Packets.Clientbound.BundleDelimiterPacket);
        }

        private void Handle(bool isBundleDelimiter)
        {
            if (isBundleDelimiter)
                IsInBundle = !IsInBundle;
            else
                _hasReason = true;

            IsToldWhy |= _hasReason && !IsInBundle;
        }
    }
}
