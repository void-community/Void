using System.Net;
using System.Net.Sockets;
using Void.Client;
using Xunit;

namespace Void.Client.Unit.Tests;

public sealed class AgentConnectionTests
{
    [Fact]
    public async Task ConnectsToAgentOnIpv4Loopback()
    {
        using TcpListener listener = new(IPAddress.Loopback, port: 0);
        listener.Start();

        using var client = await GameRuntime.ConnectToAgentAsync(((IPEndPoint)listener.LocalEndpoint).Port, TestContext.Current.CancellationToken);

        Assert.True(client.Connected);
        Assert.Equal(AddressFamily.InterNetwork, client.Client.AddressFamily);
    }

    [Fact]
    public async Task FallsBackToIpv6LoopbackWhenAgentOnlyListensThere()
    {
        if (!Socket.OSSupportsIPv6)
            return;

        // Another process can listen on the same port over IPv4. A bound port that never listens refuses.
        using Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, port: 0));

        using TcpListener listener = new(IPAddress.IPv6Loopback, Assert.IsType<IPEndPoint>(socket.LocalEndPoint).Port);
        listener.Start();

        using var client = await GameRuntime.ConnectToAgentAsync(((IPEndPoint)listener.LocalEndpoint).Port, TestContext.Current.CancellationToken);

        Assert.True(client.Connected);
        Assert.Equal(AddressFamily.InterNetworkV6, client.Client.AddressFamily);
    }

    [Fact]
    public async Task ReportsRefusalWhenNoLoopbackListens()
    {
        // Another process can take a port that is free again. A bound port that never listens refuses.
        using Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, port: 0));
        int port = Assert.IsType<IPEndPoint>(socket.LocalEndPoint).Port;

        await Assert.ThrowsAsync<SocketException>(() => GameRuntime.ConnectToAgentAsync(port, TestContext.Current.CancellationToken));
    }
}
