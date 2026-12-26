using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Network;
using Void.Minecraft.Players;
using Void.Proxy.Api.Commands;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Plugins.Common.Network.Packets.Serverbound;
using Void.Proxy.Plugins.Common.Services.Commands;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Commands;

public class CommandSuggestionsCancellationTests
{
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task SuggestsNothingForARequestThatIsCanceled(bool canceledBefore, int searches)
    {
        var searched = 0;
        var commands = StandIn.Create<ICommandService>((method, _) =>
        {
            if (method.Name is not nameof(ICommandService.SuggestAsync))
                return null;

            searched++;
            return ValueTask.FromResult<IEnumerable<ICommandSuggestion>>([]);
        });

        using var client = new TcpClient();
        var player = new MinecraftPlayer(client, StandIn.Create<IPlayerContext>((_, _) => null), remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, ProtocolVersion.MINECRAFT_1_21);
        var request = new CommandSuggestionsRequestPacket { TransactionId = 1, Command = "/ser" };
        var @event = new MessageReceivedEvent(Side.Client, Side.Client, Side.Proxy, Direction.Serverbound, request, StandIn.Create<ILink>((_, _) => null), player) { Result = canceledBefore };

        await new CommandService(commands).OnCommandsMessageReceived(@event, TestContext.Current.CancellationToken);

        Assert.Equal(searches, searched);
        Assert.Equal(canceledBefore, @event.Result);
    }

    internal class CommandService(ICommandService commands) : AbstractCommandService(NullLogger.Instance, StandIn.Create<IEventService>((_, _) => null), commands)
    {
        protected override ValueTask<bool> SendChatCommandAsync(IPlayer player, string command, CancellationToken cancellationToken) => ValueTask.FromResult(false);

        protected override bool IsSupportedVersion(ProtocolVersion version) => true;
    }
}
