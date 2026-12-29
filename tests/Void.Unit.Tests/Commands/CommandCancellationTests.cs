using System;
using System.Collections;
using System.Net.Sockets;
using System.Threading.Tasks;
using DryIoc;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Network;
using Void.Minecraft.Players;
using Void.Proxy.Api.Commands;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Commands;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Messages;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Api.Plugins.Dependencies;
using Void.Proxy.Events;
using Void.Proxy.Plugins.Common.Network.Packets.Serverbound;
using Void.Proxy.Plugins.Dependencies;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;
using V1_12_2 = Void.Proxy.Plugins.ProtocolSupport.Java.v1_7_2_to_1_12_2;
using V1_20_1 = Void.Proxy.Plugins.ProtocolSupport.Java.v1_13_to_1_20_1;
using Latest = Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest;

namespace Void.Unit.Tests.Commands;

/// <summary>What becomes of a command when another plugin canceled it before the proxy looks for it among its own commands.</summary>
public class CommandCancellationTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task LeavesACanceledCommandAlone(bool canceledBefore, bool isProxyCommand, bool canceled)
    {
        var handled = 0;
        var events = StandIn.Create<IEventService>((_, arguments) =>
        {
            if (arguments[0] is not ChatCommandEvent)
                return null;

            handled++;
            return ValueTask.FromResult(isProxyCommand);
        });

        var commands = StandIn.Create<ICommandService>((_, _) => null);

        var v1_12_2 = new V1_12_2.Commands.CommandService(NullLogger<V1_12_2.Commands.CommandService>.Instance, events, commands);
        var v1_20_1 = new V1_20_1.Commands.CommandService(NullLogger<V1_20_1.Commands.CommandService>.Instance, events, commands);
        var latest = new Latest.Commands.CommandService(NullLogger<Latest.Commands.CommandService>.Instance, events, commands);

        await AssertCanceledAsync(ProtocolVersion.MINECRAFT_1_12_2, new V1_12_2.Packets.Serverbound.ChatMessagePacket { Text = "/spawn" }, @event => v1_12_2.OnMessageReceived(@event, TestContext.Current.CancellationToken));
        await AssertCanceledAsync(ProtocolVersion.MINECRAFT_1_18_2, new V1_20_1.Packets.Serverbound.ChatMessagePacket { Text = "/spawn" }, @event => v1_20_1.OnMessageReceived(@event, TestContext.Current.CancellationToken));
        await AssertCanceledAsync(ProtocolVersion.MINECRAFT_1_19, new V1_20_1.Packets.Serverbound.KeyedChatCommandPacket { Command = "spawn", IsSigned = false, Timestamp = 0, Salt = 0, SignedPreview = false, PreviousMessages = [], LastMessage = default, Arguments = [] }, @event => v1_20_1.OnMessageReceived(@event, TestContext.Current.CancellationToken));
        await AssertCanceledAsync(ProtocolVersion.MINECRAFT_1_20, new SignedChatCommandPacket { Command = "spawn", Timestamp = DateTimeOffset.UtcNow, Salt = 0, ArgumentSignatures = [], MessageCount = 0, Acknowledged = new BitArray(length: 20) }, @event => v1_20_1.OnMessageReceived(@event, TestContext.Current.CancellationToken));
        await AssertCanceledAsync(ProtocolVersion.MINECRAFT_1_21, new Latest.Packets.Serverbound.ChatCommandPacket { Command = "spawn" }, @event => latest.OnMessageReceived(@event, TestContext.Current.CancellationToken));
        await AssertCanceledAsync(ProtocolVersion.MINECRAFT_1_21, new SignedChatCommandPacket { Command = "spawn", Timestamp = DateTimeOffset.UtcNow, Salt = 0, ArgumentSignatures = [], MessageCount = 0, Acknowledged = new BitArray(length: 20) }, @event => latest.OnMessageReceived(@event, TestContext.Current.CancellationToken));

        Assert.Equal(canceledBefore ? 0 : 6, handled);

        async Task AssertCanceledAsync(ProtocolVersion version, INetworkMessage message, Func<MessageReceivedEvent, ValueTask> receiveAsync)
        {
            using var client = new TcpClient();
            var player = new MinecraftPlayer(client, StandIn.Create<IPlayerContext>((_, _) => null), remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, version);
            var @event = new MessageReceivedEvent(Side.Client, Side.Client, Side.Proxy, Direction.Serverbound, message, StandIn.Create<ILink>((_, _) => null), player) { Result = canceledBefore };
            await receiveAsync(@event);

            Assert.Equal(canceled, @event.Result);
        }
    }

    [Theory]
    [InlineData(false, CommandExecutionResult.Forwarded, false)]
    [InlineData(false, CommandExecutionResult.Exception, false)]
    [InlineData(false, CommandExecutionResult.Executed, true)]
    [InlineData(true, CommandExecutionResult.Forwarded, true)]
    [InlineData(true, CommandExecutionResult.Executed, true)]
    public async Task LeavesASuppressedCommandAlone(bool suppressedBefore, CommandExecutionResult executionResult, bool suppressed)
    {
        var executed = 0;
        using var client = new TcpClient();
        var player = new MinecraftPlayer(client, StandIn.Create<IPlayerContext>((_, _) => null), remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, ProtocolVersion.MINECRAFT_1_21);
        var commands = StandIn.Create<ICommandService>((method, _) =>
        {
            if (method.Name is not nameof(ICommandService.ExecuteAsync))
                return null;

            executed++;
            return ValueTask.FromResult(executionResult);
        });

        var service = new Latest.Commands.CommandService(NullLogger<Latest.Commands.CommandService>.Instance, StandIn.Create<IEventService>((_, _) => null), commands);

        var @event = new ChatCommandEvent(StandIn.Create<ILink>((_, _) => null), player, Command: "spawn", IsSigned: false) { Result = suppressedBefore };
        await service.OnChatCommand(@event, TestContext.Current.CancellationToken);

        Assert.Equal(suppressed, @event.Result);
        Assert.Equal(suppressedBefore ? 0 : 1, executed);
    }

    [Fact]
    public async Task PluginStopsAProxyCommandWithoutASpecialOrder()
    {
        var executed = false;
        var container = new Container();
        container.RegisterInstance<IDependencyService>(new DependencyService(NullLogger<DependencyService>.Instance, container));

        var events = new EventService(NullLogger<EventService>.Instance, container);
        var commands = StandIn.Create<ICommandService>((method, _) =>
        {
            executed |= method.Name is nameof(ICommandService.ExecuteAsync);
            return null;
        });

        // Plugins from the plugins folder register after the proxy's own
        events.RegisterListeners(new Latest.Commands.CommandService(NullLogger<Latest.Commands.CommandService>.Instance, events, commands));
        events.RegisterListeners(new SuppressingListener());

        using var client = new TcpClient();
        var player = new MinecraftPlayer(client, StandIn.Create<IPlayerContext>((_, _) => null), remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, ProtocolVersion.MINECRAFT_1_21);

        Assert.True(await events.ThrowWithResultAsync(new ChatCommandEvent(StandIn.Create<ILink>((_, _) => null), player, Command: "server", IsSigned: false), TestContext.Current.CancellationToken));
        Assert.False(executed);
    }

    private class SuppressingListener : IEventListener
    {
        [Subscribe]
        public void OnChatCommand(ChatCommandEvent @event)
        {
            @event.Result = true;
        }
    }
}
