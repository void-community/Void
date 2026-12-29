using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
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
/// Runs servers of a mod loader for one protocol version, since modded clients only join servers of their own version and mods. The image
/// picks the loader build and the content mod's build for the newest release of the version it can, and clients copy what it installed. A
/// version the loader or mods haven't released for starts nothing, and its tests skip.
/// </summary>
public abstract class ModdedConnectionsFixture(ModLoader loader, ProtocolVersion protocolVersion) : ConnectionsFixture(protocolVersion)
{
    // Tests play on the first server, and move to the second one through the proxy.
    private const int ServerCount = 2;

    /// <summary>
    /// Mods that add blocks and items and must be installed on both sides, tried in order. Together they have a build for every Forge and
    /// NeoForge release so far.
    /// </summary>
    private static readonly string[] ContentModProjects = ["storagedrawers", "refined-storage", "blood-magic", "comforts", "waddles", "trash-cans", "tool-kit", "moar-concrete", "storage-delight"];

    // The image picks a mod's newest release, so the newest beta or alpha of each is tried only after every mod's release, as for Minecraft 1.9.
    private static readonly string[] ContentMods = [.. ContentModProjects, .. ContentModProjects.Select(project => $"{project}:alpha")];

    // Loaders and mods catch up with a Minecraft release within months, so one older than this that they have no build for was passed over.
    private static readonly TimeSpan CatchUpPeriod = TimeSpan.FromDays(183);

    private const int FailureLogLines = 20;

    // The image rejects a release its loader has no build for, or a mod has no build for, before the server starts.
    private const string ModMissingMessage = "Invalid parameter provided for 'modrinth' command";
    private readonly string _loaderMissingMessage = $"Invalid parameter provided for 'install-{loader.ToString().ToLowerInvariant()}' command";

    // The image picks a loader's newest stable build, so a NeoForge release with only betas is played on its newest beta, as for Minecraft 1.21.6.
    private readonly string?[] _loaderVersions = loader is ModLoader.NeoForge ? [null, "beta"] : [null];

    private MinecraftServer[]? _servers;
    private MinecraftServer? _onlineServer;
    private Exception? _onlineServerFailure;
    private GameSetup? _setup;

    public override bool IsAvailable => _servers is not null;
    public override IReadOnlyList<MinecraftServer> Servers => _servers ?? throw new InvalidOperationException($"{nameof(Servers)} are not started.");
    public override MinecraftServer OnlineServer => _onlineServer ?? throw new InvalidOperationException($"{nameof(OnlineServer)} is not started.", _onlineServerFailure);
    public override GameSetup? Setup => _setup ?? throw new InvalidOperationException($"{nameof(Servers)} are not started.");

    protected override async Task StartServersAsync()
    {
        var releases = ProtocolVersion.Releases.OrderDescending().ToArray();
        var failures = new List<IntegrationTestException>();
        var loaderReleased = false;

        foreach (var release in releases)
        {
            var outcome = await TryStartAsync(release, failures);

            if (outcome is StartOutcome.Started)
                return;

            loaderReleased |= outcome is StartOutcome.ContentModsMissing;
        }

        // A server that stopped with every mod is the loader's or the mods' to fix, unlike one that has no build for the version.
        if (failures.Count > 0)
        {
            SkipTestsAfterServerStopped(failures[0]);
            return;
        }

        var releaseAge = DateTimeOffset.UtcNow - await MojangVersionCatalog.FindReleaseTimeAsync(releases[0], Timeouts.SetupTimeoutToken);
        var notReleasedYet = releaseAge < CatchUpPeriod;
        var projects = string.Join(", ", ContentModProjects);

        var (reason, warn) = (loaderReleased, notReleasedYet) switch
        {
            (false, true) => ($"{loader} has not released a build for Minecraft {ProtocolVersion} yet; these tests run once it does", true),
            (false, false) => ($"{loader} never released a build for Minecraft {ProtocolVersion}", false),
            (true, true) => ($"No content mod ({projects}) has released a {loader} build for Minecraft {ProtocolVersion} yet; these tests run once one does", true),
            (true, false) => ($"No content mod ({projects}) has a {loader} build for Minecraft {ProtocolVersion}", false)
        };

        SkipTests(reason, warn);
    }

    protected override async Task DisposeServersAsync()
    {
        await Task.WhenAll((_servers ?? []).Append(_onlineServer).OfType<MinecraftServer>().Select(server => server.DisposeAsync().AsTask()));
    }

    private async Task<StartOutcome> TryStartAsync(ReleaseVersion release, List<IntegrationTestException> failures)
    {
        foreach (var loaderVersion in _loaderVersions)
        {
            var outcome = await TryStartAsync(release, loaderVersion, failures);

            if (outcome is not StartOutcome.LoaderMissing)
                return outcome;
        }

        return StartOutcome.LoaderMissing;
    }

    private async Task<StartOutcome> TryStartAsync(ReleaseVersion release, string? loaderVersion, List<IntegrationTestException> failures)
    {
        foreach (var contentMod in ContentMods)
        {
            try
            {
                (_servers, _onlineServer, _setup) = await StartServersAsync(release, loaderVersion, contentMod, TestContext.Current.CancellationToken);
                return StartOutcome.Started;
            }
            catch (IntegrationTestException exception) when (exception.Message.Contains(_loaderMissingMessage, StringComparison.Ordinal))
            {
                return StartOutcome.LoaderMissing;
            }
            catch (IntegrationTestException exception) when (exception.Message.Contains(ModMissingMessage, StringComparison.Ordinal))
            {
                Console.WriteLine($"[Void.EndToEnd.Tests] {contentMod} has no {loader} build for Minecraft {release}");
            }
            catch (IntegrationTestException exception) when (exception.InnerException is ContainerNotRunningException)
            {
                // A mod can declare nothing wrong and still crash its server, such as one built against another loader build. Anything else
                // that stops a server, such as a timeout, fails with its cause rather than trying the next mod.
                failures.Add(exception);

                // The end of the server's log shows whether a mod crashed the server or a download failed. A failed download would hit the next mod too.
                var lastLines = string.Join('\n', exception.Message.Split('\n').TakeLast(FailureLogLines));
                Console.WriteLine($"[Void.EndToEnd.Tests] {loader} servers for Minecraft {release} with {contentMod} didn't start:\n{lastLines}");
            }
        }

        return StartOutcome.ContentModsMissing;
    }

    private async Task<(MinecraftServer[] Servers, MinecraftServer? OnlineServer, GameSetup Setup)> StartServersAsync(ReleaseVersion release, string? loaderVersion, string contentMod, CancellationToken cancellationToken)
    {
        var serverTasks = Enumerable.Range(start: 1, ServerCount).Select(index => ModdedServer.CreateAsync(loader, release, loaderVersion, contentMod, $"server-{index}.log", cancellationToken)).ToArray();

        if (HasOnlineServer)
            serverTasks = [.. serverTasks, ModdedServer.CreateAsync(loader, release, loaderVersion, contentMod, "server-online.log", cancellationToken, SessionServer)];

        try
        {
            try
            {
                await Task.WhenAll(serverTasks);
            }
            catch (Exception exception) when (serverTasks[..ServerCount].All(task => task.IsCompletedSuccessfully))
            {
                // Only the server in online mode didn't start, and it differs from the others only by what the tests add to it. So the test
                // that plays on it fails with the cause, and the other tests play.
                _onlineServerFailure = exception;
            }

            var servers = serverTasks.Where(task => task.IsCompletedSuccessfully).Select(task => task.Result).ToArray();
            var setups = await Task.WhenAll(servers.Select(server => server.ReadSetupAsync(cancellationToken)));

            // Each server picks its game when it starts, while clients play one game on all of them.
            if (setups.Any(setup => setup.LoaderVersion != setups[0].LoaderVersion || !setup.Mods.Select(mod => mod.FileName).SequenceEqual(setups[0].Mods.Select(mod => mod.FileName))))
                throw new IntegrationTestException($"{loader} servers for Minecraft {release} with {contentMod} installed different games: {string.Join("; ", setups.Select(setup => $"{setup} with {string.Join(", ", setup.Mods.Select(mod => mod.FileName))}"))}");

            return ([.. servers[..ServerCount]], servers.ElementAtOrDefault(ServerCount), setups[0]);
        }
        catch
        {
            await Task.WhenAll(serverTasks.Where(task => task.IsCompletedSuccessfully).Select(task => task.Result.DisposeAsync().AsTask()));
            throw;
        }
    }

    private enum StartOutcome
    {
        Started,
        LoaderMissing,
        ContentModsMissing
    }
}
