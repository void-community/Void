using System;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Buffers;
using Void.Minecraft.Buffers.Extensions;
using Void.Minecraft.Network;
using Void.Minecraft.Players;
using Void.Minecraft.Profiles;
using Void.Proxy.Api.Configurations;
using Void.Proxy.Api.Console;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Plugins.ForwardingSupport.Velocity;
using Void.Proxy.Plugins.ForwardingSupport.Velocity.Packets;
using Void.Proxy.Plugins.ForwardingSupport.Velocity.Services;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Services.Forwarding;

public class VelocityForwardingServiceTests
{
    private const string Secret = "secret";

    [Theory]
    [InlineData(408)] // A skin
    [InlineData(496)] // A skin for slim arms
    [InlineData(592)] // A skin and a cape
    [InlineData(20_000)] // As a plugin could set it
    public async Task ProfileOfAnySizeIsForwarded(int textureLength)
    {
        // The skin, the player's key and Mojang's signatures of both have the sizes they have for players of 1.19.1
        var property = new Property("textures", new string('a', textureLength), isSigned: true, new string('b', 684));
        var profile = new GameProfile("Steve", Uuid.NewUuid(), [property]);
        var key = new IdentifiedKey(IdentifiedKeyRevision.LinkedV2Revision, 1, RandomNumberGenerator.GetBytes(294), RandomNumberGenerator.GetBytes(512)) { ProfileUuid = profile.Id };

        var data = await ForwardAsync(profile, key);

        Assert.Equal(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), data.AsSpan(32)), data[..32]);

        var buffer = new BufferSpan(data.AsSpan(32));
        Assert.Equal((int)ForwardingVersion.WithKeyV2, buffer.ReadVarInt());
        Assert.Equal("127.0.0.1", buffer.ReadString());
        Assert.Equal(profile.Id, buffer.ReadUuid());
        Assert.Equal(profile.Username, buffer.ReadString());
        Assert.Equal([property], buffer.ReadPropertyArray().ToArray());
        Assert.Equal(key.ExpiresAt, buffer.ReadLong());
        Assert.Equal(key.PublicKey, buffer.Read(buffer.ReadVarInt()).ToArray());
        Assert.Equal(key.Signature, buffer.Read(buffer.ReadVarInt()).ToArray());
        Assert.True(buffer.ReadBoolean());
        Assert.Equal(key.ProfileUuid, buffer.ReadUuid());
        Assert.Equal(0, buffer.Remaining);
    }

    /// <summary>Lets a player join a server that asks for all that the proxy can forward.</summary>
    /// <returns>What the proxy answers.</returns>
    private static async Task<byte[]> ForwardAsync(GameProfile profile, IdentifiedKey key)
    {
        var sent = Array.Empty<byte>();
        var events = StandIn.Create<IEventService>((_, _) => null);
        var services = StandIn.Create<IServiceProvider>((_, _) => events);
        MinecraftPlayer? player = null;
        var context = StandIn.Create<IPlayerContext>((method, _) => method.Name switch
        {
            "get_Player" => player,
            "get_Services" => services,
            _ => null
        });
        player = new MinecraftPlayer(new TcpClient(), context, remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, ProtocolVersion.MINECRAFT_1_19_1) { Profile = profile, IdentifiedKey = key };

        var channel = StandIn.Create<INetworkChannel>((_, arguments) =>
        {
            if (arguments is [VelocityLoginPluginResponsePacket response, CancellationToken])
                sent = response.Data;

            return null;
        });
        var link = StandIn.Create<ILink>((method, _) => method.Name switch
        {
            "get_ServerChannel" => channel,
            "get_Player" => player,
            _ => null
        });

        var plugin = new Plugin(StandIn.Create<IDependencyService>((_, _) => null), StandIn.Create<IConfigurationService>((_, _) => null));
        var service = new ForwardingService(context, NullLogger.Instance, StandIn.Create<IConsoleService>((_, _) => null), plugin, new Settings { Secret = Secret });
        var request = new VelocityLoginPluginRequestPacket { MessageId = 1, Channel = "velocity:player_info", Data = [(byte)ForwardingVersion.LazySession] };

        await service.OnMessageReceived(new MessageReceivedEvent(Side.Server, Side.Server, Side.Proxy, Direction.Clientbound, request, link, player), TestContext.Current.CancellationToken);
        return sent;
    }
}
