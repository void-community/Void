using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Void.EndToEnd.Tests.Infrastructure.Exceptions;
using Void.EndToEnd.Tests.Infrastructure.Harness;
using Void.EndToEnd.Tests.Infrastructure.Harness.Sides;
using Void.Minecraft.Network;
using Xunit;

namespace Void.EndToEnd.Tests.Infrastructure.Fixtures;

/// <summary>
/// What the tests of one server type and protocol version play on, one test after another: two servers, the proxy in front of them, two
/// games, and from Minecraft 1.16 a server in online mode with the session server it logs players in at. Starting each once lets a test cost
/// only what it plays. The games launch with the first test that plays them, so a collection whose servers don't start, and whose tests skip,
/// launches none.
/// </summary>
public abstract class ConnectionsFixture(ProtocolVersion protocolVersion) : IAsyncLifetime
{
    private static readonly ConcurrentDictionary<string, bool> AnnotatedSkipReasons = new();

    private (string Reason, bool Warn)? _skip;
    private VoidProxy? _voidProxy;
    private DateTime _voidLogWindowStartedAt;
    private SessionServer? _sessionServer;
    private ReusableGame? _game1;
    private ReusableGame? _game2;
    private readonly MemorySampler _memory = new();

    public ProtocolVersion ProtocolVersion => protocolVersion;

    /// <summary>Whether the servers started, which they don't for a protocol version without a game to play.</summary>
    public abstract bool IsAvailable { get; }

    public abstract IReadOnlyList<MinecraftServer> Servers { get; }

    public MinecraftServer Server1 => Servers[0];

    public MinecraftServer Server2 => Servers[1];

    /// <summary>The modded game the servers run, which clients start to play on them, or <see langword="null"/> when clients play vanilla Minecraft of their own protocol version.</summary>
    public abstract GameSetup? Setup { get; }

    public VoidProxy VoidProxy => _voidProxy ?? throw new InvalidOperationException($"{nameof(VoidProxy)} is not started.");

    /// <summary>The server in online mode, which the collection's proxy isn't in front of. Collections of games before Minecraft 1.16 have none.</summary>
    public abstract MinecraftServer OnlineServer { get; }

    /// <summary>Where the games log in to play on <see cref="OnlineServer"/>, which they have no Mojang account for. Collections without that server have none.</summary>
    public SessionServer SessionServer => _sessionServer ?? throw new InvalidOperationException($"{nameof(SessionServer)} is not started.");

    /// <summary>The game every test plays.</summary>
    public ReusableGame Game1 => _game1 ?? throw new InvalidOperationException($"{nameof(Game1)} is not available.");

    /// <summary>The game a test with a second player plays.</summary>
    public ReusableGame Game2 => _game2 ?? throw new InvalidOperationException($"{nameof(Game2)} is not available.");

    /// <summary>
    /// Whether the collection has a server in online mode. Games and servers before Minecraft 1.16 log players in only at Mojang's own session
    /// server, where a game of the tests has no account.
    /// </summary>
    protected bool HasOnlineServer => protocolVersion >= ProtocolVersion.MINECRAFT_1_16;

    /// <summary>Skips the test when there is no game for the protocol version to play, or its servers stopped while they started.</summary>
    public void SkipIfUnavailable()
    {
        if (_skip is { } skip)
            Skip(skip.Reason, skip.Warn);
    }

    public async ValueTask InitializeAsync()
    {
        if (HasOnlineServer)
            _sessionServer = await SessionServer.StartAsync(Timeouts.SetupTimeoutToken);

        await StartServersAsync();

        // Servers that didn't start leave their tests to skip, with nothing to play or proxy.
        if (!IsAvailable)
            return;

        _game1 = new ReusableGame(protocolVersion, Setup, _sessionServer);
        _game2 = new ReusableGame(protocolVersion, Setup, _sessionServer);
        _voidProxy = await StartVoidProxyAsync();
        _voidLogWindowStartedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Replaces the proxy with a newly started one. A test calls this when it left the proxy in a state no test can play on, for example with a
    /// plugin that couldn't be loaded back. The tests after it then play on a freshly started proxy.
    /// </summary>
    public async Task ReplaceVoidProxyAsync()
    {
        var voidProxy = VoidProxy;
        _voidProxy = null;

        // The test that left the proxy in this state has already failed. So what the proxy logs while it stops doesn't matter.
        try
        {
            await voidProxy.LogWriter.WriteLineAsync($"Stopping {nameof(VoidProxy)} because a test left it unusable");
            await voidProxy.DisposeAsync().AsTask().WaitAsync(Timeouts.StepTimeout);
        }
        catch (Exception exception)
        {
            Console.WriteLine($"[Void.EndToEnd.Tests] {nameof(VoidProxy)} that a test left unusable didn't stop cleanly: {exception.Message}");
        }

        _voidProxy = await StartVoidProxyAsync();
        _voidLogWindowStartedAt = DateTime.UtcNow;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            Console.WriteLine($"[Void.EndToEnd.Tests] {GetType().Name} played with {_memory.Describe()}");
            await _memory.DisposeAsync();

            await Task.WhenAll(new[] { _game1, _game2 }.OfType<ReusableGame>().Select(game => game.DisposeAsync().AsTask()));

            if (_sessionServer is { } sessionServer)
                await sessionServer.DisposeAsync();
        }
        finally
        {
            try
            {
                if (_voidProxy is { } voidProxy)
                {
                    await voidProxy.LogWriter.WriteLineAsync($"Stopping {nameof(VoidProxy)} because of {nameof(ConnectionsFixture)} disposal");
                    await voidProxy.DisposeAsync();

                    // Each test checks what the proxy logged while it played, so this covers what it logged between and after them.
                    voidProxy.AssertNoUncheckedWarningOrHigherLogsSince(_voidLogWindowStartedAt);
                }
            }
            finally
            {
                await DisposeServersAsync();
            }
        }

        GC.SuppressFinalize(this);
    }

    protected abstract Task StartServersAsync();

    /// <summary>Leaves the tests to skip, with a warning on the run when the reason is one that needs a look or passes with time.</summary>
    protected void SkipTests(string reason, bool warn)
    {
        _skip = (reason, warn);
    }

    /// <summary>
    /// Leaves the tests to skip with a warning, because a server stopped by itself while it started. Nothing of the proxy has run by then, so
    /// the cause is the server's own, such as a loader build that crashes, and the tests run again once it is fixed.
    /// </summary>
    protected void SkipTestsAfterServerStopped(IntegrationTestException failure)
    {
        // The whole failure holds the server's last output, and its first line says which server stopped.
        Console.WriteLine($"[Void.EndToEnd.Tests] {failure.Message}");
        SkipTests($"{failure.Message.Split('\n')[0]}; these tests run once it starts", warn: true);
    }

    private async Task<VoidProxy> StartVoidProxyAsync()
    {
        return await VoidProxy.CreateAsync(Path.Combine(Path.GetTempPath(), nameof(ConnectionsFixture), Path.GetRandomFileName()), targetServers: [.. Servers.Select(server => $"localhost:{server.Port}")], cancellationToken: Timeouts.SetupTimeoutToken);
    }

    protected abstract Task DisposeServersAsync();

    /// <summary>Skips a test whose game isn't released yet with a warning, and one whose game will never exist without one.</summary>
    [DoesNotReturn]
    private static void Skip(string reason, bool warn)
    {
        if (warn)
        {
            TestContext.Current.AddWarning(reason);

            // GitHub Actions shows each distinct reason once on the run, rather than only in the test output: among the run's annotations,
            // which it keeps only so many of, and in the job's summary on the run's page.
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") is "true" && AnnotatedSkipReasons.TryAdd(reason, true))
            {
                Console.WriteLine($"::warning title=Integration tests skipped::{reason.Replace("%", "%25").Replace("\r", "%0D").Replace("\n", "%0A")}");

                if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } summaryPath)
                    File.AppendAllText(summaryPath, $"> [!WARNING]\n> **Integration tests skipped:** {reason}\n\n");
            }
        }

        Assert.Skip(reason);
    }
}
