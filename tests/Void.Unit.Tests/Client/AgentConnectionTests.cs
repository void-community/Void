using System;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using Void.Client;
using Xunit;

namespace Void.Unit.Tests.Client;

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

        // Another process can listen on the same port over IPv4. A bound port that never listens refuses, but macOS doesn't answer there.
        using Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, port: 0));

        using TcpListener listener = new(IPAddress.IPv6Loopback, Assert.IsType<IPEndPoint>(socket.LocalEndPoint).Port);
        listener.Start();

        if (OperatingSystem.IsMacOS())
            socket.Dispose();

        using var client = await GameRuntime.ConnectToAgentAsync(((IPEndPoint)listener.LocalEndpoint).Port, TestContext.Current.CancellationToken);

        Assert.True(client.Connected);
        Assert.Equal(AddressFamily.InterNetworkV6, client.Client.AddressFamily);
    }

    [Fact]
    public async Task ReportsRefusalWhenNoLoopbackListens()
    {
        // Another process can take a port that is free again, but nothing uses port 1.
        await Assert.ThrowsAsync<SocketException>(() => GameRuntime.ConnectToAgentAsync(port: 1, TestContext.Current.CancellationToken));
    }
}
