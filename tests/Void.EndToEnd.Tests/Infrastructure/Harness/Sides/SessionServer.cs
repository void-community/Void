using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Void.EndToEnd.Tests.Infrastructure.Extensions;
using Void.EndToEnd.Tests.Infrastructure.IO;

namespace Void.EndToEnd.Tests.Infrastructure.Harness.Sides;

/// <summary>
/// Stands in for Mojang's session server. A game tells it which server it joins, and a server in online mode asks it whether the player that
/// logs in did. Games and servers that start with <see cref="JvmArguments"/> ask this one, so a game without a Mojang account plays on a
/// server in online mode.
/// </summary>
public sealed class SessionServer : IIntegrationSide
{
    private const string JoinPath = "/session/minecraft/join";
    private const string HasJoinedPath = "/session/minecraft/hasJoined";
    private const string DiscoveryPath = "/discovery";
    private const string SignalingConfigurationPath = "/signaling/configuration";

    private readonly WebApplication _application;
    private readonly CollectingTextWriter _log = new();
    // The profile each game joined as, by the hash that the game and its server both make of the secret and the key they agreed on
    private readonly ConcurrentDictionary<string, string> _joins = new();
    // The players that a server asked about after their games joined it, and when
    private readonly ConcurrentBag<(string Username, DateTime At)> _verifiedPlayers = [];

    private SessionServer(WebApplication application)
    {
        _application = application;

        application.Use(async (context, next) =>
        {
            await next(context);
            await _log.WriteLineAsync($"{context.Request.Method} {context.Request.Path}{context.Request.QueryString} answered {context.Response.StatusCode}");
        });

        application.MapPost(JoinPath, async (JoinRequest request) =>
        {
            _joins[request.ServerId] = request.SelectedProfile;
            await _log.WriteLineAsync($"{request.SelectedProfile} joins {request.ServerId}");

            return Results.NoContent();
        });

        // Mojang answers with the player's profile, or with nothing when the player joined no such server.
        application.MapGet(HasJoinedPath, (string username, string serverId) =>
        {
            if (!_joins.TryGetValue(serverId, out var profile))
                return Results.NoContent();

            _verifiedPlayers.Add((username, DateTime.UtcNow));
            return Results.Json(new { id = profile, name = username, properties = Array.Empty<object>() });
        });

        // A game since Minecraft 26.4 asks for its signaling service again and again, until the service answers that it doesn't know the player.
        application.MapGet(SignalingConfigurationPath, () => Results.Unauthorized());

        // A game of Minecraft 26.3 crashes when the list lacks one of the services it knows, and takes one without addresses as unavailable.
        var unavailable = new { endpoints = new { } };

        application.MapGet(DiscoveryPath, () => Results.Json(new
        {
            environment = nameof(SessionServer),
            product = "minecraft",
            discovery = new
            {
                authentication = unavailable,
                session = new { endpoints = new { join = new { uri = Address + JoinPath }, verify = new { uri = Address + HasJoinedPath } } },
                player = unavailable,
                profiles = unavailable,
                telemetry = unavailable,
                signaling = new { endpoints = new { getConfiguration = new { uri = Address + SignalingConfigurationPath } } }
            }
        }));
    }

    public string LogFileName => "session-server.log";
    public IEnumerable<string> Logs => _log.Lines;

    /// <summary>Whether a server has asked about a player since a time, after the player's game joined it, which is how a server in online mode logs a player in.</summary>
    public bool HasVerified(string username, DateTime since)
    {
        return _verifiedPlayers.Any(player => player.Username == username && player.At >= since);
    }

    /// <summary>
    /// What a game or a server in a container starts its Java with to log players in here. Since Minecraft 1.16 they read where each of Mojang's
    /// services is from these properties, and only when every one their version knows is set. Since 26.3 they read one address instead, that of
    /// a list of the services. Older ones only ask Mojang.
    /// </summary>
    public IReadOnlyList<string> JvmArguments =>
    [
        .. new[] { "auth", "account", "session", "services", "profiles" }.Select(service => $"-Dminecraft.api.{service}.host={Address}"),
        $"-Dminecraft.api.discovery.host={Address}{DiscoveryPath}"
    ];

    private string Address => $"http://{EndPointExtensions.DockerHost}:{new Uri(_application.Urls.First()).Port}";

    public static async Task<SessionServer> StartAsync(CancellationToken cancellationToken = default)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();

        // Containers reach this process at the host's addresses, on a port the system picks.
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenAnyIP(port: 0));

        var sessionServer = new SessionServer(builder.Build());
        await sessionServer._application.StartAsync(cancellationToken);

        return sessionServer;
    }

    public Task<IEnumerable<string>> ReadLogsAsync(DateTime since, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IEnumerable<string>>(_log.GetLinesSince(since));
    }

    public async ValueTask DisposeAsync()
    {
        await _application.DisposeAsync();
    }

    private sealed record JoinRequest(string SelectedProfile, string ServerId);
}
