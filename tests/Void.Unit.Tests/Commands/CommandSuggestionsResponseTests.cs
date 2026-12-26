using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading.Tasks;
using Void.Minecraft.Network;
using Void.Minecraft.Players;
using Void.Proxy.Api.Commands;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Plugins.Common.Network.Packets.Clientbound;
using Void.Proxy.Plugins.Common.Network.Packets.Serverbound;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Commands;

public class CommandSuggestionsResponseTests
{
    // Up to 1.12.2 the game puts an offer in place of the word before the cursor
    [Theory]
    [InlineData(340, "/ser", 0, "server", "/server")]
    [InlineData(340, "/server lob", 7, "lobby", "lobby")]
    [InlineData(340, "//se", 0, "/set", "//set")]
    [InlineData(393, "/ser", 0, "server", "server")]
    [InlineData(393, "/server lob", 7, "lobby", "lobby")]
    public async Task OffersReplaceWhatThePlayerTyped(int protocolVersion, string typed, int start, string suggestion, string offer)
    {
        var searches = new List<string>();
        var response = await RequestAsync(protocolVersion, new CommandSuggestionsRequestPacket { TransactionId = 1, Command = typed }, start, suggestion, searches);

        Assert.NotNull(response);
        Assert.Equal([typed[1..]], searches);
        Assert.Equal([offer], response.Offers.Keys);
        Assert.Equal(start + 1, response.Start);
        Assert.Equal(typed.Length - start - 1, response.Length);
    }

    [Theory]
    [InlineData(340, "ser", false)]
    [InlineData(340, "", false)]
    [InlineData(340, "ser", true)]
    [InlineData(340, "/ser", true)]
    [InlineData(393, "ser", null)]
    public async Task ServerAnswersWhatIsNoCommandOfThePlayer(int protocolVersion, string typed, bool? assumeCommand)
    {
        var searches = new List<string>();
        var response = await RequestAsync(protocolVersion, new CommandSuggestionsRequestPacket { TransactionId = 1, Command = typed, AssumeCommand = assumeCommand }, 0, "server", searches);

        Assert.Null(response);
        Assert.Empty(searches);
    }

    private static async Task<CommandSuggestionsResponsePacket?> RequestAsync(int protocolVersion, CommandSuggestionsRequestPacket request, int start, string suggestion, List<string> searches)
    {
        CommandSuggestionsResponsePacket? response = null;

        var commands = StandIn.Create<ICommandService>((method, arguments) =>
        {
            if (method.Name is not nameof(ICommandService.SuggestAsync) || arguments is not [string input, ..])
                return null;

            searches.Add(input);
            return ValueTask.FromResult<IEnumerable<ICommandSuggestion>>([new Suggestion(start, suggestion, null)]);
        });

        var channel = StandIn.Create<INetworkChannel>((_, arguments) =>
        {
            response = arguments is [CommandSuggestionsResponsePacket packet, ..] ? packet : response;
            return null;
        });

        using var client = new TcpClient();
        var context = StandIn.Create<IPlayerContext>((method, _) => method.Name is "get_Channel" ? channel : null);
        var player = new MinecraftPlayer(client, context, remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, ProtocolVersion.Get(protocolVersion));
        var @event = new MessageReceivedEvent(Side.Client, Side.Client, Side.Proxy, Direction.Serverbound, request, StandIn.Create<ILink>((_, _) => null), player);

        await new CommandSuggestionsCancellationTests.CommandService(commands).OnCommandsMessageReceived(@event, TestContext.Current.CancellationToken);

        // A canceled request doesn't reach the server
        Assert.Equal(response is not null, @event.Result);
        return response;
    }

    private record Suggestion(int Start, string Text, string? Tooltip) : ICommandSuggestion;
}
