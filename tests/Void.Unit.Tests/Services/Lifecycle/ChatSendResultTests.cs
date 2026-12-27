using System;
using System.Net.Sockets;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Events.Chat;
using Void.Minecraft.Network;
using Void.Minecraft.Players;
using Void.Proxy.Api.Commands;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Events;
using Void.Proxy.Plugins.Common.Extensions;
using Void.Proxy.Plugins.Common.Network.Streams.Packet;
using Void.Proxy.Plugins.Dependencies;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_13_to_1_20_1;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_13_to_1_20_1.Commands;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_13_to_1_20_1.Lifecycle;
using Void.Proxy.Plugins.ProtocolSupport.Java.v1_13_to_1_20_1.Registries;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Services.Lifecycle;

public class ChatSendResultTests
{
    [Theory]
    [InlineData(ChatSendResult.Success, true, 1)]
    [InlineData(ChatSendResult.NotPlaying, false, 0)]
    public async Task SenderIsToldWhetherThePlayerWasPlaying(ChatSendResult expected, bool isPlaying, int expectedMessages)
    {
        var (events, player, messages) = CreatePlayer(ProtocolVersion.MINECRAFT_1_18_2, isPlaying);

        Assert.Equal(expected, await events.ThrowWithResultAsync(new ChatMessageSendEvent(player, "Hello", Side.Proxy), TestContext.Current.CancellationToken));
        Assert.Equal(expectedMessages, messages());

        Assert.Equal(expected, await events.ThrowWithResultAsync(new ChatCommandSendEvent(player, "list", Side.Proxy), TestContext.Current.CancellationToken));
        Assert.Equal(expectedMessages * 2, messages());
    }

    [Fact]
    public async Task CommandThatThePlayerTypedIsNotSentAgain()
    {
        var (events, player, messages) = CreatePlayer(ProtocolVersion.MINECRAFT_1_18_2, isPlaying: true);

        Assert.Equal(ChatSendResult.NotSupported, await events.ThrowWithResultAsync(new ChatCommandSendEvent(player, "list", Side.Client), TestContext.Current.CancellationToken));
        Assert.Equal(0, messages());
    }

    [Fact]
    public async Task SenderIsToldThatNoPluginSupportsThePlayer()
    {
        var (events, player, messages) = CreatePlayer(ProtocolVersion.MINECRAFT_1_8, isPlaying: true);

        Assert.Equal(ChatSendResult.NotSupported, await events.ThrowWithResultAsync(new ChatMessageSendEvent(player, "Hello", Side.Proxy), TestContext.Current.CancellationToken));
        Assert.Equal(ChatSendResult.NotSupported, await events.ThrowWithResultAsync(new ChatCommandSendEvent(player, "list", Side.Proxy), TestContext.Current.CancellationToken));
        Assert.Equal(0, messages());
    }

    private static (EventService Events, MinecraftPlayer Player, Func<int> Messages) CreatePlayer(ProtocolVersion protocolVersion, bool isPlaying)
    {
        var container = new Container();
        var events = new EventService(NullLogger<EventService>.Instance, container);
        container.RegisterInstance<IDependencyService>(new DependencyService(NullLogger<DependencyService>.Instance, container));

        events.RegisterListeners(
            new LifecycleService(NullLogger<LifecycleService>.Instance, events, StandIn.Create<IPlayerService>((_, _) => null)),
            new CommandService(NullLogger<CommandService>.Instance, events, StandIn.Create<ICommandService>((_, _) => null)));

        var messages = 0;
        var stream = new MinecraftPacketMessageStream();
        var channel = StandIn.Create<INetworkChannel>((method, arguments) =>
        {
            switch (method.Name)
            {
                case nameof(INetworkChannel.TryGet):
                    arguments[0] = stream;
                    return true;
                case nameof(INetworkChannel.WriteMessageAsync):
                    messages++;
                    return null;
                default:
                    return null;
            }
        });

        var plugin = new Plugin(StandIn.Create<IDependencyService>((_, _) => null));
        stream.Registries.Setup(plugin, protocolVersion);

        if (isPlaying)
            channel.ReplaceSystemPackets(Operation.Read, plugin, Registry.ServerboundPlayMappings);

        ILink? link = null;
        var links = StandIn.Create<ILinkService>((method, arguments) =>
        {
            if (method.Name is not nameof(ILinkService.TryGetLink))
                return null;

            arguments[1] = link;
            return true;
        });

        var services = StandIn.Create<IServiceProvider>((_, arguments) => arguments[0] switch
        {
            Type type when type == typeof(ILinkService) => links,
            Type type when type == typeof(ILoggerFactory) => NullLoggerFactory.Instance,
            _ => events
        });

        var context = StandIn.Create<IPlayerContext>((method, _) => method.Name switch
        {
            "get_Services" => services,
            "get_Channel" => channel,
            _ => null
        });

        var player = new MinecraftPlayer(new TcpClient(), context, remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, protocolVersion);
        link = StandIn.Create<ILink>((method, _) => method.Name switch
        {
            "get_Player" => player,
            "get_PlayerChannel" or "get_ServerChannel" => channel,
            _ => null
        });

        return (events, player, () => messages);
    }
}
