using System.CommandLine;
using System.Diagnostics.CodeAnalysis;
using Void.Proxy.Api.Console;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Proxy;
using Void.Proxy.Api.Servers;
using Void.Proxy.Api.Settings;

namespace Void.Proxy.Servers;

public class ServerService(ILogger<ServerService> logger, ISettings settings, IConsoleService console) : IServerService, IEventListener
{
    /// <summary>
    ///     The default Minecraft server port.
    /// </summary>
    private const int DefaultPort = 25565;

    internal static readonly Option<bool> IgnoreFileServersOption = new("--ignore-file-servers") { Description = "Ignore servers specified in configuration files" };

    internal static readonly Option<string[]> ServersOption = new("--server") { Description = "Registers an additional server in format <host>:<port> or <host> (port defaults to 25565)" };

    // Some callers compare servers by reference, so the command line always has to give the same ones
    private RuntimeServer[]? _argumentsServers;

    public IEnumerable<IServer> All => LazyInitializer.EnsureInitialized(ref _argumentsServers, () => [.. GetArgumentsServers()]).Concat(console.GetOptionValue(IgnoreFileServersOption) ? [] : settings.Servers);

    public bool TryGetByName(string name, [MaybeNullWhen(false)] out IServer server)
    {
        server = GetByName(name);
        return server is not null;
    }

    public IServer? GetByName(string name)
    {
        return All.FirstOrDefault(server => server.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    [Subscribe]
    public void OnProxyStarted(ProxyStartingEvent @event)
    {
        var servers = All.ToList();

        if (servers.Count == 0)
        {
            logger.LogWarning("No servers are registered");
            return;
        }

        logger.LogInformation("Registered servers:");

        foreach (var server in servers)
            logger.LogInformation(" - {Server} ({Address}:{Port})", server.Name, server.Host, server.Port);
    }

    private IEnumerable<RuntimeServer> GetArgumentsServers()
    {
        var servers = console.GetOptionValue(ServersOption);

        if (servers == null)
            yield break;

        var index = 1;

        foreach (var argument in servers)
        {
            if (string.IsNullOrWhiteSpace(argument))
            {
                logger.LogWarning("Invalid server {Server}", argument);
                continue;
            }

            // Try to parse with Uri first (this handles the host:port format)
            if (!Uri.TryCreate($"tcp://{argument}", UriKind.Absolute, out var uri))
            {
                logger.LogWarning("Invalid server {Server}", argument);
                continue;
            }

            var port = uri.Port;
            var host = uri.Host;

            // Uri.Port returns -1 when no port is specified in the URI
            if (port == -1)
                port = DefaultPort;

            if (port is < 1 or > 65535 || string.IsNullOrWhiteSpace(host))
            {
                logger.LogWarning("Invalid server {Server}", argument);
                continue;
            }

            yield return new RuntimeServer($"args-server-{index++}", host, port);
        }
    }
}
