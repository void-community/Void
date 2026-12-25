using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Proxy.Api.Events.Channels;
using Void.Proxy.Api.Events.Services;
using Void.Proxy.Api.Network.Exceptions;
using Void.Proxy.Api.Players;
using Void.Proxy.Api.Players.Contexts;
using Void.Proxy.Plugins.Common.Network.Channels.Services;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Network.Channels;

public class SimpleMinecraftChannelBuilderServiceTests
{
    [Fact]
    public async Task ClientThatSendsNothingIsNotWaitedForForever()
    {
        using var connection = await Connection.CreateAsync();

        await Assert.ThrowsAsync<StreamTimeoutException>(() => connection.SearchAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task HandshakeThatComesAfterAMomentIsRead()
    {
        using var connection = await Connection.CreateAsync();

        var search = connection.SearchAsync(TestContext.Current.CancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        await connection.Game.GetStream().WriteAsync(new byte[] { 1, 2, 3 }, TestContext.Current.CancellationToken);
        await search;

        Assert.Equal([1, 2, 3], connection.Handshake);
    }

    [Fact]
    public async Task CanceledSearchStopsWaiting()
    {
        using var connection = await Connection.CreateAsync();
        using var cancellationTokenSource = new CancellationTokenSource();

        var search = connection.SearchAsync(cancellationTokenSource.Token);
        await cancellationTokenSource.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false, false)] // By the game, such as a health check
    [InlineData(true, false)] // By the proxy, such as a kick
    [InlineData(true, true)]
    public async Task ClosedConnectionIsReportedAsClosed(bool closedByProxy, bool closedBefore)
    {
        using var connection = await Connection.CreateAsync();

        var closing = closedByProxy ? connection.Client : connection.Game;

        if (closedBefore)
            closing.Close();

        var search = connection.SearchAsync(TestContext.Current.CancellationToken);
        closing.Close();

        await Assert.ThrowsAsync<StreamClosedException>(() => search.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    private sealed class Connection(TcpClient game, TcpClient client) : IDisposable
    {
        public TcpClient Game => game;

        public TcpClient Client => client;

        public byte[]? Handshake { get; private set; }

        public static async Task<Connection> CreateAsync()
        {
            using var listener = new TcpListener(IPAddress.Loopback, port: 0);
            listener.Start();

            var game = new TcpClient();
            await game.ConnectAsync((IPEndPoint)listener.LocalEndpoint, TestContext.Current.CancellationToken);
            return new Connection(game, await listener.AcceptTcpClientAsync(TestContext.Current.CancellationToken));
        }

        public Task SearchAsync(CancellationToken cancellationToken)
        {
            var player = StandIn.Create<IPlayer>((method, _) => method.Name switch
            {
                "get_Client" => client,
                "get_Context" => StandIn.Create<IPlayerContext>((_, _) => null),
                _ => null
            });

            var events = StandIn.Create<IEventService>((_, arguments) =>
            {
                if (arguments[0] is DetectChannelBuilderEvent detection)
                    Handshake = detection.Buffer.ToArray();

                return null;
            });

            return new SimpleMinecraftChannelBuilderService(NullLogger<SimpleMinecraftChannelBuilderService>.Instance, events).SearchChannelBuilderAsync(player, cancellationToken).AsTask();
        }

        public void Dispose()
        {
            game.Dispose();
            client.Dispose();
        }
    }
}
