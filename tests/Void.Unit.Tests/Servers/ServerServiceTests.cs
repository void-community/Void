using System;
using System.CommandLine;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Void.Proxy.Api.Console;
using Void.Proxy.Api.Settings;
using Void.Proxy.Servers;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Servers;

public class ServerServiceTests
{
    [Fact]
    public void All_ServersFromTheCommandLine_StayTheSame()
    {
        var console = StandIn.Create<IConsoleService>((_, arguments) => arguments switch
        {
            [Option<string[]>] => new[] { "127.0.0.1:25566", "127.0.0.1:25567" },
            [Option<bool>] => true,
            _ => null
        });

        var servers = new ServerService(NullLogger<ServerService>.Instance, StandIn.Create<ISettings>((_, _) => null), console);

        Assert.Collection(servers.All,
            server => Assert.Same(servers.All.First(), server),
            server => Assert.Same(servers.GetByName("args-server-2"), server));
    }

    [Fact]
    public async Task All_ReadByTwoThreadsAtFirst_GivesBothTheSameServers()
    {
        using var bothRead = new Barrier(participantCount: 2);
        var console = StandIn.Create<IConsoleService>((_, arguments) => arguments switch
        {
            [Option<string[]>] => ReadServers(),
            [Option<bool>] => true,
            _ => null
        });

        var servers = new ServerService(NullLogger<ServerService>.Instance, StandIn.Create<ISettings>((_, _) => null), console);
        var read = await Task.WhenAll(Task.Run(() => servers.All.Single()), Task.Run(() => servers.All.Single()));

        Assert.Same(read[0], read[1]);

        string[] ReadServers()
        {
            // Gives the other thread the time to get here too, before this one has servers
            bothRead.SignalAndWait(TimeSpan.FromSeconds(1));
            return ["127.0.0.1:25566"];
        }
    }
}
