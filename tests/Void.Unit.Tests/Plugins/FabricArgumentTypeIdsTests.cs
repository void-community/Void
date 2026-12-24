using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Buffers;
using Void.Minecraft.Buffers.Extensions;
using Void.Minecraft.Commands.Brigadier.Registry;
using Void.Minecraft.Events;
using Void.Minecraft.Nbt.Tags;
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
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Events;
using Void.Proxy.Plugins.Common.Events;
using Void.Proxy.Plugins.Dependencies;
using Void.Proxy.Plugins.Common.Network.Streams.Packet;
using Void.Proxy.Plugins.ModsSupport.Fabric;
using Void.Proxy.Plugins.ModsSupport.Fabric.Packets;
using Void.Proxy.Plugins.ModsSupport.Fabric.Services;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Plugins;

/// <summary>The registries that Fabric and Quilt servers sync, after a mod registered its command argument type before the game's.</summary>
public class FabricArgumentTypeIdsTests
{
    private const string RegistryName = "minecraft:command_argument_type";

    [Theory]
    [InlineData("1.19", Phase.Play, false)]
    [InlineData("1.20.1", Phase.Play, false)]
    [InlineData("1.20.2", Phase.Configuration, false)]
    [InlineData("1.21.3", Phase.Configuration, false)]
    [InlineData("1.21.4", Phase.Configuration, true)]
    [InlineData("1.21.10", Phase.Configuration, true)]
    public async Task ReadsTheRegistriesFabricSyncsInParts(string release, Phase phase, bool hasAttributes)
    {
        const string channel = "fabric:registry/sync/direct";
        using var server = new Server(release, phase);
        var registries = Registries(hasAttributes);

        Assert.Null(await server.SendAsync(channel, registries[..20]));
        server.ChangePlayerPhase(phase);

        // Fabric API can send bytes after the registries.
        Assert.Null(await server.SendAsync(channel, [.. registries[20..], 0, 0, 0]));
        AssertIds(await server.SendAsync(channel, []));
        Assert.Null(await server.SendAsync(channel, []));
    }

    [Fact]
    public async Task ReadsTheRegistriesFabricSyncsInOneMessage()
    {
        using var earlierServer = new Server("1.21.10", Phase.Configuration);
        using var server = new Server("1.21.11", Phase.Configuration);

        Assert.Null(await earlierServer.SendAsync("fabric:registry/sync", Registries(hasAttributes: true)));
        Assert.Null(await server.SendAsync("fabric:registry/sync", Registries(hasAttributes: true), Direction.Serverbound));
        AssertIds(await server.SendAsync("fabric:registry/sync", Registries(hasAttributes: true)));
    }

    [Fact]
    public async Task KeepsTheIdsOfTheGameWhenTheServerSyncsOnlyOtherRegistries()
    {
        using var server = new Server("26.4", Phase.Configuration);

        Assert.Null(await server.SendAsync("fabric:registry/sync", [1, .. String(""), 1, .. String("block"), 1, 1, .. String("examplemod"), 1, 0, 1, .. String("ore")]));
    }

    [Fact]
    public async Task ReadsTheRegistriesFabricSplits()
    {
        using var server = new Server("26.4", Phase.Configuration);

        // Fabric API splits other packets on the same channel.
        foreach (var part in Split("fabric:registry/sync/direct"))
            Assert.Null(await server.SendAsync("fabric:split", part));

        Assert.Null(await server.SendAsync("fabric:registry/sync/direct", []));

        var parts = Split("fabric:registry/sync");
        Assert.Null(await server.SendAsync("fabric:split", parts[0]));
        Assert.Null(await server.SendAsync("fabric:split", parts[1]));
        AssertIds(await server.SendAsync("fabric:split", parts[2]));

        static byte[][] Split(string channel)
        {
            byte[] packet = [0x01, .. String(channel), .. Registries(hasAttributes: true)];
            return [[.. VarInt(packet.Length), .. packet[..30]], packet[30..^1], packet[^1..]];
        }
    }

    [Fact]
    public async Task ReadsTheRegistriesFabricSyncsAsNbt()
    {
        using var oldestServer = new Server("1.19", Phase.Play);
        using var latestServer = new Server("1.19.4", Phase.Play);
        using var nextServer = new Server("1.20.1", Phase.Play);

        AssertIds(await oldestServer.SendAsync("fabric:registry/sync", NbtRegistries(RegistryName)));
        AssertIds(await latestServer.SendAsync("fabric:registry/sync", NbtRegistries(RegistryName)));
        Assert.Null(await latestServer.SendAsync("fabric:registry/sync", NbtRegistries("minecraft:block")));
        Assert.Null(await nextServer.SendAsync("fabric:registry/sync", NbtRegistries(RegistryName)));
    }

    [Theory]
    [InlineData("1.19.2", Phase.Play, "qsl:registry_sync/registry_restore")]
    [InlineData("1.19.2", Phase.Play, "qsl:registry_sync/registry_apply")]
    [InlineData("1.21.5", Phase.Configuration, "qsl:registry_sync/registry_apply")]
    public async Task ReadsTheRegistryQuiltSyncsInParts(string release, Phase phase, string endChannel)
    {
        using var server = new Server(release, phase);

        await server.SendAsync("qsl:registry_sync/registry_start", QuiltStart("minecraft:block"));
        await server.SendAsync("qsl:registry_sync/registry_data", QuiltData("minecraft", (0, "air")));
        Assert.Null(await server.SendAsync(endChannel, []));

        await server.SendAsync("qsl:registry_sync/registry_start", QuiltStart(RegistryName));
        await server.SendAsync("qsl:registry_sync/registry_data", QuiltData("livingthings", (0, "sampler_types")));
        await server.SendAsync("qsl:registry_sync/registry_data", QuiltData("brigadier", (1, "bool"), (2, "float")));
        await server.SendAsync("qsl:registry_sync/registry_data", QuiltData("minecraft", (3, "entity")));
        AssertIds(await server.SendAsync(endChannel, []));
        Assert.Null(await server.SendAsync(endChannel, []));
    }

    [Fact]
    public async Task IgnoresARegistryOfQuiltWithAPartItCannotRead()
    {
        using var server = new Server("1.21.5", Phase.Configuration);

        await server.SendAsync("qsl:registry_sync/registry_start", QuiltStart(RegistryName));
        await server.SendAsync("qsl:registry_sync/registry_data", QuiltData("brigadier", (1, "bool"), (2, "float"))[..^1], isUnreadable: true);

        Assert.Null(await server.SendAsync("qsl:registry_sync/registry_apply", []));
    }

    [Fact]
    public async Task StartsOverOnTheNextServer()
    {
        using var server = new Server("1.21.4", Phase.Configuration);

        await server.SendAsync("fabric:registry/sync/direct", Registries(hasAttributes: true)[..20]);
        server.Connect(Phase.Configuration);
        await server.SendAsync("fabric:registry/sync/direct", Registries(hasAttributes: true));

        AssertIds(await server.SendAsync("fabric:registry/sync/direct", []));
    }

    [Theory]
    [InlineData("1.18.2", Phase.Play, 0x18, false)] // Argument types have no IDs yet
    [InlineData("1.19.4", Phase.Play, 0x17, true)]
    [InlineData("1.20.1", Phase.Play, 0x17, true)]
    [InlineData("1.20.2", Phase.Configuration, 0x00, true)]
    [InlineData("1.20.2", Phase.Play, 0x18, false)]
    [InlineData("1.21.4", Phase.Configuration, 0x01, true)]
    public void ReadsThePluginMessagesThatSyncRegistries(string release, Phase phase, int id, bool expected)
    {
        using var server = new Server(release, phase);

        Assert.Equal(expected, server.Reads(id));
    }

    [Fact]
    public void RegistersTheServiceForEachPlayer()
    {
        var services = new ServiceCollection();
        var plugin = new Plugin(StandIn.Create<IDependencyService>((_, arguments) =>
        {
            ((Action<ServiceCollection>)arguments[0]!)(services);
            return null;
        }));

        plugin.OnPluginLoading(new PluginLoadingEvent(StandIn.Create<IPlugin>((_, _) => null)));
        Assert.Empty(services);

        plugin.OnPluginLoading(new PluginLoadingEvent(plugin));
        Assert.Contains(services, service => service.ServiceType == typeof(ArgumentTypeIdsService) && service.Lifetime is ServiceLifetime.Scoped);
    }

    private static void AssertIds(ArgumentTypeIds? argumentTypeIds)
    {
        Assert.NotNull(argumentTypeIds);
        Assert.True(argumentTypeIds.TryGetIdentifier(0, out var identifier));
        Assert.Equal("livingthings:sampler_types", identifier);
        Assert.True(argumentTypeIds.TryGetId("brigadier:bool", out var boolId));
        Assert.Equal(1, boolId);
        Assert.True(argumentTypeIds.TryGetId("minecraft:entity", out var entityId));
        Assert.Equal(3, entityId);
    }

    /// <summary>
    /// Two registries as Fabric API writes them, by namespace, which is empty for minecraft. Their IDs are in runs, each with the distance from
    /// the end of the previous one, its length, and its names. The first registry has the IDs 0, 1 and 5.
    /// </summary>
    private static byte[] Registries(bool hasAttributes)
    {
        byte[] attributes = hasAttributes ? [1] : [];

        return
        [
            2, .. String("fabric"), 1, .. String("test_registry"), .. attributes, 2,
            .. String(""), 1, 0, 2, .. String("stone"), .. String("dirt"),
            .. String("examplemod"), 1, 4, 1, .. String("ore"),
            .. String(""), 1, .. String("command_argument_type"), .. attributes, 3,
            .. String("livingthings"), 1, 0, 1, .. String("sampler_types"),
            .. String("brigadier"), 1, 1, 2, .. String("bool"), .. String("float"),
            .. String(""), 1, 1, 1, .. String("entity")
        ];
    }

    private static byte[] NbtRegistries(string registryName)
    {
        var argumentTypes = new NbtCompound { ["livingthings:sampler_types"] = new NbtInt(0), ["brigadier:bool"] = new NbtInt(1), ["brigadier:float"] = new NbtInt(2), ["minecraft:entity"] = new NbtInt(3) };
        return Write((ref MinecraftBuffer buffer) => buffer.WriteTag(new NbtCompound { ["version"] = new NbtInt(1), ["registries"] = new NbtCompound { [registryName] = argumentTypes } }));
    }

    /// <summary>The name of a registry, and the count of its IDs and its flags, which aren't read.</summary>
    private static byte[] QuiltStart(string registryName)
    {
        return [.. String(registryName), 4, 0];
    }

    /// <summary>One namespace of a registry, with the name, the ID and the flags of each entry.</summary>
    private static byte[] QuiltData(string entriesNamespace, params (byte Id, string Path)[] entries)
    {
        return [1, .. String(entriesNamespace), (byte)entries.Length, .. entries.SelectMany(entry => (byte[])[.. String(entry.Path), entry.Id, 0])];
    }

    private static byte[] String(string value)
    {
        return Write((ref MinecraftBuffer buffer) => buffer.WriteString(value));
    }

    private static byte[] VarInt(int value)
    {
        return Write((ref MinecraftBuffer buffer) => buffer.WriteVarInt(value));
    }

    private delegate void Writer(ref MinecraftBuffer buffer);

    private static byte[] Write(Writer write)
    {
        using var stream = new MemoryStream();
        var buffer = new MinecraftBuffer(stream);
        write(ref buffer);

        return stream.ToArray();
    }

    /// <summary>A server with a player whose messages the plugin reads.</summary>
    private sealed class Server : IEventListener, IDisposable
    {
        private readonly TcpClient _client = new();
        private readonly MinecraftPlayer _player;
        private readonly Plugin _plugin = new(StandIn.Create<IDependencyService>((_, _) => null));
        private readonly EventService _events;
        private INetworkChannel _channel;
        private ArgumentTypeIds? _argumentTypeIds;
        private int _warnings;

        public Server(string release, Phase phase)
        {
            var protocolVersion = ProtocolVersion.Range().First(version => version.Releases.Any(name => name.ToString() == release));
            var plugins = StandIn.Create<IPluginService>((method, _) => method.Name is "get_All" ? new IPlugin[] { _plugin } : null);
            var logger = StandIn.Create<ILogger>((_, arguments) => arguments[0] is LogLevel.Warning ? _warnings++ : null);
            var loggers = StandIn.Create<ILoggerFactory>((_, _) => logger);
            var services = StandIn.Create<IServiceProvider>((_, arguments) => arguments[0] is Type type && type == typeof(ILoggerFactory) ? loggers : plugins);

            var container = new Container();
            _events = new EventService(NullLogger<EventService>.Instance, container);
            container.RegisterInstance<IDependencyService>(new DependencyService(NullLogger<DependencyService>.Instance, container));

            // The protocol's listener registers last, as after the protocol reloads.
            _events.RegisterListeners(new ArgumentTypeIdsService(_events), this);

            _player = new MinecraftPlayer(_client, StandIn.Create<IPlayerContext>((method, _) => method.Name is "get_Services" ? services : null), remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, protocolVersion);
            Connect(phase);
        }

        /// <summary>Connects the player to this or the next server.</summary>
        [MemberNotNull(nameof(_channel))]
        public void Connect(Phase phase)
        {
            _channel = CreateChannel(_player.ProtocolVersion);
            _events.ThrowAsync(new PhaseChangedEvent(Link: null, _player, Side.Server, _channel, phase)).AsTask().GetAwaiter().GetResult();
        }

        public void ChangePlayerPhase(Phase phase)
        {
            var channel = CreateChannel(_player.ProtocolVersion);
            _events.ThrowAsync(new PhaseChangedEvent(Link: null, _player, Side.Client, channel, phase)).AsTask().GetAwaiter().GetResult();
            Assert.True(channel.MinecraftRegistries.PacketIdPlugins.IsEmpty);
        }

        [Subscribe(PostOrder.First)]
        public void OnPhaseChanged(PhaseChangedEvent @event)
        {
            @event.Channel.MinecraftRegistries.ClearPlugins();
        }

        [Subscribe]
        public void OnArgumentTypeIdsSynced(ArgumentTypeIdsSyncedEvent @event)
        {
            _argumentTypeIds = @event.ArgumentTypeIds;
        }

        public bool Reads(int id)
        {
            return _channel.MinecraftRegistries.PacketIdPlugins.Get(Operation.Read, _plugin).TryGetType(id, out _);
        }

        /// <summary>Sends the player a plugin message, and checks that the plugin logs a warning only when it can't read it.</summary>
        /// <returns>The IDs the plugin read once the message completed them, otherwise <see langword="null"/>.</returns>
        public async Task<ArgumentTypeIds?> SendAsync(string channel, byte[] data, Direction direction = Direction.Clientbound, bool isUnreadable = false)
        {
            _argumentTypeIds = null;
            _warnings = 0;
            await _events.ThrowAsync(new MessageReceivedEvent(Side.Server, Side.Server, Side.Proxy, direction, Decode([.. String(channel), .. data]), StandIn.Create<ILink>((_, _) => null), _player), TestContext.Current.CancellationToken);

            Assert.Equal(isUnreadable ? 1 : 0, _warnings);
            return _argumentTypeIds;
        }

        private static PluginMessagePacket Decode(byte[] message)
        {
            var buffer = new MinecraftBuffer(new ReadOnlySpan<byte>(message));
            var packet = PluginMessagePacket.Decode(ref buffer, ProtocolVersion.MINECRAFT_1_21);

            // The player gets the message as the server sent it.
            Assert.Equal(message, Write((ref MinecraftBuffer buffer) => packet.Encode(ref buffer, ProtocolVersion.MINECRAFT_1_21)));
            return packet;
        }

        public void Dispose()
        {
            _client.Dispose();
        }

        private INetworkChannel CreateChannel(ProtocolVersion protocolVersion)
        {
            var stream = new MinecraftPacketMessageStream();
            var channel = StandIn.Create<INetworkChannel>((method, arguments) =>
            {
                if (method.Name is not nameof(INetworkChannel.TryGet))
                    return null;

                arguments[0] = stream;
                return true;
            });

            channel.MinecraftRegistries.Setup(_plugin, protocolVersion);
            return channel;
        }
    }
}
