using System.CommandLine;
using System.Linq;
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
}
