using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Components.Text;
using Void.Minecraft.Events;
using Void.Minecraft.Network;
using Void.Minecraft.Players;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Messages;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Servers;
using Void.Proxy.Plugins.Common.Network.Messages.Binary;
using Void.Proxy.Plugins.Common.Network.Packets.Clientbound;
using Void.Proxy.Plugins.Common.Services.Lifecycle;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Services.Lifecycle;

public sealed class ServerKickTests : IDisposable
{
    private readonly List<PlayerKickedFromServerEvent> _kicks = [];
    private readonly RuntimeServer _server = new("survival", "127.0.0.1", 25566);
    private readonly TcpClient _client = new();
    private readonly MinecraftPlayer _player;
    private readonly IEventService _events;
    private readonly ILink _link;

    public ServerKickTests()
    {
        _player = new MinecraftPlayer(_client, StandIn.Create<IPlayerContext>((_, _) => null), remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, ProtocolVersion.MINECRAFT_1_21);
        _link = StandIn.Create<ILink>((method, _) => method.Name is "get_Server" ? _server : null);
        _events = StandIn.Create<IEventService>((_, arguments) =>
        {
            if (arguments is [PlayerKickedFromServerEvent kick, ..])
                _kicks.Add(kick);

            return null;
        });
    }

    public void Dispose()
    {
        _client.Dispose();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)] // From 1.20.3, the reason is NBT
    [InlineData(false, true)] // A plugin keeps the kick from the player, to move the player to another server
    public async Task ServerThatKicksAPlayerRaisesItsKick(bool isNbt, bool isCanceled)
    {
        var received = Receive(isNbt ? new NbtDisconnectPacket { Reason = "&cBanned" } : new JsonDisconnectPacket { Reason = "&cBanned" });

        if (isCanceled)
            received.Cancel();

        await new LifecycleService(_events, ProtocolVersion.MINECRAFT_1_21).OnMessageReceived(received, TestContext.Current.CancellationToken);

        var kick = Assert.Single(_kicks);
        Assert.Equal((_player, _server, _link, "&cBanned"), (kick.Player, kick.Server, kick.Link, kick.Reason.SerializeLegacy()));
    }

    [Fact]
    public async Task OnlyThePluginOfThePlayersVersionRaisesTheKick()
    {
        await new LifecycleService(_events, ProtocolVersion.MINECRAFT_1_8).OnMessageReceived(Receive(new JsonDisconnectPacket { Reason = "Banned" }), TestContext.Current.CancellationToken);

        Assert.Empty(_kicks);
    }

    [Fact]
    public async Task OtherMessagesOfAServerRaiseNoKick()
    {
        await new LifecycleService(_events, ProtocolVersion.MINECRAFT_1_21).OnMessageReceived(Receive(new MinecraftBinaryPacket(id: 0x1A, new System.IO.MemoryStream())), TestContext.Current.CancellationToken);

        Assert.Empty(_kicks);
    }

    private MessageReceivedEvent Receive(INetworkMessage message)
    {
        return new MessageReceivedEvent(Side.Server, Side.Server, Side.Proxy, Direction.Clientbound, message, _link, _player);
    }

    public class LifecycleService(IEventService events, ProtocolVersion supportedVersion) : AbstractLifecycleService(NullLogger.Instance, events, StandIn.Create<IPlayerService>((_, _) => null))
    {
        protected override ValueTask EnableCompressionAsync(ILink link, CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        protected override ValueTask<bool> KickPlayerAsync(IPlayer player, Component reason, CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(true);
        }

        protected override ValueTask<bool> SendChatMessageAsync(IPlayer player, Component text, CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(true);
        }

        protected override bool IsSupportedVersion(ProtocolVersion version)
        {
            return version == supportedVersion;
        }
    }
}
