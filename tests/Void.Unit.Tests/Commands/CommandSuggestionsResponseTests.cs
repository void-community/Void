using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Definitions;
using Void.Minecraft.Network.Registries.PacketId.Extensions;
using Void.Minecraft.Players;
using Void.Proxy.Api.Commands;
using Void.Proxy.Api.Events.Network;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Network;
using Void.Proxy.Api.Network.Channels;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Plugins.Common.Network.Packets.Clientbound;
using Void.Proxy.Plugins.Common.Network.Packets.Serverbound;
using Void.Proxy.Plugins.Common.Network.Streams.Packet;
using Void.Proxy.Plugins.Common.Services.Commands;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;
using CommandService = Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Commands.CommandService;
using OldCommandService = Void.Proxy.Plugins.ProtocolSupport.Java.v1_7_2_to_1_12_2.Commands.CommandService;

namespace Void.Unit.Tests.Commands;

public class CommandSuggestionsResponseTests
{
    // Up to 1.12.2 the game puts an offer in place of the word before the cursor
    [Theory]
    [InlineData(340, "/ser", 0, "server", "/server")]
    [InlineData(340, "/server lob", 7, "lobby", "lobby")]
    [InlineData(340, "//se", 0, "/set", "//set")]
    [InlineData(764, "/ser", 0, "server", "server")]
    [InlineData(764, "/server lob", 7, "lobby", "lobby")]
    public async Task OffersReplaceWhatThePlayerTyped(int protocolVersion, string typed, int start, string suggestion, string offer)
    {
        var searches = new List<string>();
        var response = await RequestAsync(protocolVersion, new CommandSuggestionsRequestPacket { TransactionId = 1, Command = typed, AssumeCommand = protocolVersion is 340 ? false : null }, start, suggestion, searches);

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
    [InlineData(764, "ser", null)]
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

        var version = ProtocolVersion.Get(protocolVersion);
        var stream = new MinecraftPacketMessageStream();
        stream.Registries.PacketIdSystem.Write.RegisterPacket<CommandSuggestionsResponsePacket>(version, PacketIdDefinitions.ClientboundCommandSuggestionsResponse);

        var channel = StandIn.Create<INetworkChannel>((method, arguments) =>
        {
            if (method.Name is nameof(INetworkChannel.TryGet))
            {
                arguments[0] = stream;
                return true;
            }

            response = arguments is [CommandSuggestionsResponsePacket packet, ..] ? packet : response;
            return null;
        });

        using var client = new TcpClient();
        var context = StandIn.Create<IPlayerContext>((method, _) => method.Name is "get_Channel" ? channel : null);
        var player = new MinecraftPlayer(client, context, remoteEndPoint: "127.0.0.1:50000", DateTimeOffset.UtcNow, version);
        var link = StandIn.Create<ILink>((method, _) => method.Name is "get_PlayerChannel" ? channel : null);
        var @event = new MessageReceivedEvent(Side.Client, Side.Client, Side.Proxy, Direction.Serverbound, request, link, player);

        var events = StandIn.Create<IEventService>((_, _) => null);
        AbstractCommandService service = protocolVersion is 340
            ? new OldCommandService(NullLogger<OldCommandService>.Instance, events, commands)
            : new CommandService(NullLogger<CommandService>.Instance, events, commands);

        await service.OnCommandsMessageReceived(@event, TestContext.Current.CancellationToken);

        // A canceled request doesn't reach the server
        Assert.Equal(response is not null, @event.Result);
        return response;
    }

    private record Suggestion(int Start, string Text, string? Tooltip) : ICommandSuggestion;
}
