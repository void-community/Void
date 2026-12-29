using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DotNet.Testcontainers.Containers;
using Void.EndToEnd.Tests.Infrastructure.Exceptions;
using Void.EndToEnd.Tests.Infrastructure.Harness;
using Void.EndToEnd.Tests.Infrastructure.Harness.Sides;
using Void.Minecraft;
using Void.Minecraft.Network;
using Xunit;

namespace Void.EndToEnd.Tests.Infrastructure.Fixtures;

/// <summary>
/// Plays a protocol version on servers of its own: Paper's for the newest release of the version that Paper built, or vanilla Minecraft's for
/// the newest release when Paper built none, so that every version is played on the server it was made for.
/// </summary>
public abstract class PaperConnectionsFixture(ProtocolVersion protocolVersion) : ConnectionsFixture(protocolVersion)
{
    private const int ServerCount = 2;

    private MinecraftServer[]? _servers;
    private MinecraftServer? _onlineServer;
    private Exception? _onlineServerFailure;

    public override bool IsAvailable => _servers is not null;

    public override IReadOnlyList<MinecraftServer> Servers => _servers ?? throw new InvalidOperationException($"{nameof(Servers)} are not started.");

    public override GameSetup? Setup => null;

    public override MinecraftServer OnlineServer => _onlineServer ?? throw new InvalidOperationException($"{nameof(OnlineServer)} is not started.", _onlineServerFailure);

    protected override async Task StartServersAsync()
    {
        var releases = ProtocolVersion.Releases.OrderDescending().ToArray();

        try
        {
            foreach (var release in releases)
            {
                try
                {
                    await StartServersAsync(release, vanilla: false);
                    return;
                }
                catch (IntegrationTestException exception) when (exception.Message.Contains(PaperServer.MissingBuildMessage, StringComparison.Ordinal) || exception.Message.Contains(PaperServer.UnusableBuildMessage, StringComparison.Ordinal))
                {
                    Console.WriteLine($"[Void.EndToEnd.Tests] Paper has no build for Minecraft {release} that starts");
                }
            }

            await StartServersAsync(releases[0], vanilla: true);
        }
        catch (IntegrationTestException exception) when (exception.InnerException is ContainerNotRunningException)
        {
            SkipTestsAfterServerStopped(exception);
        }
    }

    private async Task StartServersAsync(ReleaseVersion release, bool vanilla)
    {
        Task<PaperServer>[] serverTasks = [PaperServer.CreateAsync(release, vanilla, "server-1.log", TestContext.Current.CancellationToken), PaperServer.CreateAsync(release, vanilla, "server-2.log", TestContext.Current.CancellationToken)];

        if (HasOnlineServer)
            serverTasks = [.. serverTasks, PaperServer.CreateAsync(release, vanilla, "server-online.log", TestContext.Current.CancellationToken, sessionServer: SessionServer)];

        try
        {
            await Task.WhenAll(serverTasks);
        }
        catch (Exception exception) when (serverTasks[..ServerCount].All(task => task.IsCompletedSuccessfully))
        {
            // Only the server in online mode didn't start, and it differs from the others only by what the tests add to it. So the test that
            // plays on it fails with the cause, and the other tests play.
            _onlineServerFailure = exception;
        }
        catch
        {
            await Task.WhenAll(serverTasks.Where(task => task.IsCompletedSuccessfully).Select(task => task.Result.DisposeAsync().AsTask()));
            throw;
        }

        var servers = serverTasks.Where(task => task.IsCompletedSuccessfully).Select(task => task.Result).ToArray();

        _servers = servers[..ServerCount];
        _onlineServer = servers.ElementAtOrDefault(ServerCount);
    }

    protected override async Task DisposeServersAsync()
    {
        await Task.WhenAll((_servers ?? []).Append(_onlineServer).OfType<MinecraftServer>().Select(server => server.DisposeAsync().AsTask()));
    }
}
