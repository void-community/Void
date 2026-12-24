using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Buffers;
using Void.Minecraft.Buffers.Extensions;
using Void.Minecraft.Commands.Brigadier.Registry;
using Void.Minecraft.Events;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Channels.Extensions;
using Void.Minecraft.Players;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Plugins;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Events;
using Void.Proxy.Plugins.Common.Events;
using Void.Proxy.Plugins.Common.Network.Streams.Packet;
using Void.Proxy.Plugins.ModsSupport.Forge;
using Void.Proxy.Plugins.ModsSupport.Forge.Packets;
using Void.Proxy.Plugins.ModsSupport.Forge.Services;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Plugins;

/// <summary>The registry of command argument types as Forge and NeoForge servers sync it, after a mod registered its argument type first.</summary>
public class ForgeArgumentTypeIdsTests
{
    private const string RegistryName = "minecraft:command_argument_type";
    private const string ModArgumentType = "livingthings:sampler_types";

    [Theory]
    [InlineData("1.20.1", null, false)] // Forge
    [InlineData("1.20.2", 7, true)] // NeoForge, which repeats the index of the request
    [InlineData("1.20.4", 7, true)]
    public async Task ReadsTheIdsServersSyncDuringLogin(string release, int? index, bool idFirst)
    {
        AssertIds(await ReceiveLoginMessageAsync(release, WrapLogin(index, [3, .. String(RegistryName), 1, .. Ids(idFirst)])));
    }

    [Fact]
    public async Task IgnoresOtherLoginMessages()
    {
        // Another message, another registry, a registry without a snapshot, another mod's channel, and a message that isn't wrapped
        Assert.Null(await ReceiveLoginMessageAsync("1.20.1", WrapLogin(index: null, [4, .. String(RegistryName), 1, .. Ids(idFirst: false)])));
        Assert.Null(await ReceiveLoginMessageAsync("1.20.1", WrapLogin(index: null, [3, .. String("minecraft:block"), 1, .. Ids(idFirst: false)])));
        Assert.Null(await ReceiveLoginMessageAsync("1.20.1", WrapLogin(index: null, [3, .. String(RegistryName), 0, .. Ids(idFirst: false)])));
        Assert.Null(await ReceiveLoginMessageAsync("1.20.1", WrapLogin(index: null, [3, .. String(RegistryName), 1, .. Ids(idFirst: false)], channel: "examplemod:handshake")));
        Assert.Null(await ReceiveLoginMessageAsync("1.20.1", WrapLogin(index: null, [3, .. String(RegistryName), 1, .. Ids(idFirst: false)]), channel: "velocity:player_info"));
    }

    [Theory]
    [InlineData("neoforge:frozen_registry", new byte[0], true)]
    [InlineData("forge:handshake", new byte[] { 4, 12 }, false)] // The registry data message, and the token players acknowledge it with
    public async Task ReadsTheIdsServersSyncDuringConfiguration(string channel, byte[] header, bool idFirst)
    {
        AssertIds(await ReceivePluginMessageAsync(channel, [.. header, .. String(RegistryName), .. Ids(idFirst)]));
        Assert.Null(await ReceivePluginMessageAsync(channel, [.. header, .. String("minecraft:block"), .. Ids(idFirst)]));
        Assert.Null(await ReceivePluginMessageAsync(channel, [.. header, .. String(RegistryName), .. Ids(idFirst)], Direction.Serverbound));
    }

    [Fact]
    public async Task IgnoresOtherConfigurationMessages()
    {
        Assert.Null(await ReceivePluginMessageAsync("forge:handshake", [3, 12, .. String(RegistryName), .. Ids(idFirst: false)]));
        Assert.Null(await ReceivePluginMessageAsync("minecraft:brand", [.. String(RegistryName), .. Ids(idFirst: true)]));
    }

    [Fact]
    public async Task LetsThePlayerJoinAServerWhoseIdsItCannotRead()
    {
        // As the first NeoForge betas for 1.20.2 write them
        Assert.Null(await ReceiveLoginMessageAsync("1.20.2", WrapLogin(index: 7, [3, .. String(RegistryName), 1, .. Ids(idFirst: false)])));
        Assert.Null(await ReceivePluginMessageAsync("neoforge:frozen_registry", [.. String(RegistryName), 3]));
    }

    [Theory]
    [InlineData("1.20.2", 0x00)]
    [InlineData("1.20.4", 0x00)]
    [InlineData("1.20.6", 0x01)]
    [InlineData("26.4", 0x01)]
    public void ReadsThePluginMessagesOfServersDuringConfiguration(string release, int id)
    {
        var plugin = new Plugin(StandIn.Create<IDependencyService>((_, _) => null), StandIn.Create<IPlayerService>((_, _) => null));
        var plugins = StandIn.Create<IPluginService>((method, _) => method.Name is "get_All" ? new IPlugin[] { plugin } : null);
        var services = StandIn.Create<IServiceProvider>((_, _) => plugins);
        var context = StandIn.Create<IPlayerContext>((method, _) => method.Name is "get_Services" ? services : null);
        using var client = new TcpClient();
        var player = CreatePlayer(client, context, release);

        var stream = new MinecraftPacketMessageStream();
        var channel = StandIn.Create<INetworkChannel>((method, arguments) =>
        {
            if (method.Name is not nameof(INetworkChannel.TryGet))
                return null;

            arguments[0] = stream;
            return true;
        });

        channel.MinecraftRegistries.Setup(plugin, player.ProtocolVersion);
        var registry = channel.MinecraftRegistries.PacketIdPlugins.Get(Operation.Read, plugin);
        var service = new HandshakeService(context);

        service.OnPhaseChanged(new PhaseChangedEvent(Link: null, player, Side.Client, channel, Phase.Configuration));
        Assert.True(registry.IsEmpty);

        service.OnPhaseChanged(new PhaseChangedEvent(Link: null, player, Side.Server, channel, Phase.Configuration));
        Assert.True(registry.TryGetType(id, out var packetType));
        Assert.Equal(typeof(PluginMessagePacket), packetType);
    }

    [Fact]
    public void RegistersTheServiceForEachPlayer()
    {
        var services = new ServiceCollection();
        var plugin = new Plugin(StandIn.Create<IDependencyService>((_, arguments) =>
        {
            ((Action<ServiceCollection>)arguments[0]!)(services);
            return null;
        }), StandIn.Create<IPlayerService>((_, _) => null));

        plugin.OnPluginLoading(new PluginLoadingEvent(plugin));

        Assert.Contains(services, service => service.ServiceType == typeof(ArgumentTypeIdsService) && service.Lifetime is ServiceLifetime.Scoped);
    }

    private static void AssertIds(ArgumentTypeIds? argumentTypeIds)
    {
        Assert.NotNull(argumentTypeIds);
        Assert.True(argumentTypeIds.TryGetIdentifier(0, out var identifier));
        Assert.Equal(ModArgumentType, identifier);
        Assert.True(argumentTypeIds.TryGetId("brigadier:bool", out var id));
        Assert.Equal(1, id);
    }

    private static async Task<ArgumentTypeIds?> ReceiveLoginMessageAsync(string release, byte[] payload, string channel = LoginWrapperMessage.WrapperChannel)
    {
        return await ReceiveAsync(release, (link, player) => new LoginPluginMessageEvent(player, link, channel, payload));
    }

    private static async Task<ArgumentTypeIds?> ReceivePluginMessageAsync(string channel, byte[] data, Direction direction = Direction.Clientbound)
    {
        var packet = new PluginMessagePacket { Channel = channel, Data = data };
        return await ReceiveAsync("1.21", (link, player) => new MessageReceivedEvent(Side.Server, Side.Server, Side.Proxy, direction, packet, link, player));
    }

    /// <summary>Hands the service a message.</summary>
    /// <returns>The IDs it read from the message, or <see langword="null"/> when it read none.</returns>
    private static async Task<ArgumentTypeIds?> ReceiveAsync(string release, Func<ILink, MinecraftPlayer, IEvent> createEvent)
    {
        var container = new Container();
        container.RegisterInstance(StandIn.Create<IDependencyService>((_, arguments) =>
        {
            arguments[1] = ServiceLifetime.Singleton;
            return true;
        }));

        var events = new EventService(NullLogger<EventService>.Instance, container);
        var synced = new CollectingListener();
        events.RegisterListeners(new ArgumentTypeIdsService(events), synced);

        using var client = new TcpClient();
        var services = StandIn.Create<IServiceProvider>((_, _) => NullLoggerFactory.Instance);
        var player = CreatePlayer(client, StandIn.Create<IPlayerContext>((method, _) => method.Name is "get_Services" ? services : null), release);
        await events.ThrowAsync(createEvent(StandIn.Create<ILink>((method, _) => method.Name is "get_Player" ? player : null), player), TestContext.Current.CancellationToken);

        // Plugins get no event when there are no IDs
        Assert.DoesNotContain(null, synced.ArgumentTypeIds);
        return synced.ArgumentTypeIds.SingleOrDefault();
    }

    private static MinecraftPlayer CreatePlayer(TcpClient client, IPlayerContext context, string release)
    {
        return new MinecraftPlayer(client, context, remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, ProtocolVersion.Range().First(version => version.Releases.Any(name => name.ToString() == release)));
    }

    /// <summary>The count of argument types, and each with its ID, followed by the count of aliases.</summary>
    private static byte[] Ids(bool idFirst)
    {
        return idFirst ? [2, 0, .. String(ModArgumentType), 1, .. String("brigadier:bool"), 0] : [2, .. String(ModArgumentType), 0, .. String("brigadier:bool"), 1, 0];
    }

    private static byte[] WrapLogin(int? index, byte[] message, string channel = "fml:handshake")
    {
        byte[] header = index is { } requestIndex ? [(byte)requestIndex, .. String(LoginWrapperMessage.WrapperChannel)] : [];
        return [.. header, .. String(channel), (byte)message.Length, .. message];
    }

    private static byte[] String(string value)
    {
        using var stream = new MemoryStream();
        new MinecraftBuffer(stream).WriteString(value);

        return stream.ToArray();
    }

    private class CollectingListener : IEventListener
    {
        public List<ArgumentTypeIds?> ArgumentTypeIds { get; } = [];

        [Subscribe]
        public void OnArgumentTypeIdsSynced(ArgumentTypeIdsSyncedEvent @event)
        {
            ArgumentTypeIds.Add(@event.ArgumentTypeIds);
        }
    }
}
