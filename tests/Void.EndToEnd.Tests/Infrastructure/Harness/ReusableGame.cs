using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Void.EndToEnd.Tests.Infrastructure.Harness.Sides;
using Void.Minecraft.Network;

namespace Void.EndToEnd.Tests.Infrastructure.Harness;

/// <summary>
/// A client container and the game it runs, which the tests of a collection play one after another. The game launches with the first test
/// that plays it, and again after a test that didn't end left it stopped.
/// </summary>
/// <param name="setup">The modded game to play, or <see langword="null"/> to play vanilla Minecraft of the protocol version.</param>
/// <param name="sessionServer">Where the game logs in to play on a server in online mode, or <see langword="null"/> for Mojang, where a game of the tests has no account.</param>
public sealed class ReusableGame(ProtocolVersion protocolVersion, GameSetup? setup, SessionServer? sessionServer = null) : IIntegrationSide
{
    private PortableMinecraftClient? _client;
    private PortableMinecraftClient.Game? _game;
    private GameSession? _session;

    public string LogFileName => "client.log";
    public IEnumerable<string> Logs => _client?.Logs ?? [];

    private string GameName => setup?.ToString() ?? $"Minecraft {protocolVersion.FirstRelease}";

    public async Task<IEnumerable<string>> ReadLogsAsync(DateTime since, CancellationToken cancellationToken = default)
    {
        return _client is { } client ? await client.ReadLogsAsync(since, cancellationToken) : [];
    }

    public async ValueTask DisposeAsync()
    {
        await ReleaseAsync();
        GC.SuppressFinalize(this);
    }

    /// <summary>Begins a test on the game, launching it when it isn't running.</summary>
    /// <param name="logSides">The sides whose logs the test writes into its steps, besides the client's.</param>
    public async Task<GameSession> BeginSessionAsync(string testName, IEnumerable<IIntegrationSide> logSides, CancellationToken cancellationToken = default)
    {
        if (_session is not null)
            throw new InvalidOperationException($"{testName} can't play a game another test is still playing");

        _client ??= await PortableMinecraftClient.CreateAsync(cancellationToken);

        try
        {
            // A game that crashed, or that its client stopped, since the last test launches again.
            if (_game is { } game && !await IsPlayableAsync(game, cancellationToken))
                await StopGameAsync();

            _game ??= await _client.LaunchGameAsync(protocolVersion, setup, sessionServer, cancellationToken);
        }
        catch
        {
            // The next test starts another client rather than one that failed to launch its game or stopped answering.
            await ReleaseAsync();
            throw;
        }

        return _session = new GameSession(this, _game, testName, [this, .. logSides]);
    }

    /// <summary>Stops the game and its client, which a collection no longer needs.</summary>
    public async Task ReleaseAsync()
    {
        await StopGameAsync();
        await DisposeClientAsync();
    }

    internal async Task EndSessionAsync(GameSession session, bool discardGame)
    {
        if (_session != session)
            return;

        _session = null;

        if (!discardGame)
            return;

        // A test that didn't end can leave the game hung, such as with its client thread stuck, which its threads show.
        if (_game is { } game)
            await game.TryDumpThreadsAsync();

        await StopGameAsync();
    }

    private static async Task<bool> IsPlayableAsync(PortableMinecraftClient.Game game, CancellationToken cancellationToken)
    {
        try
        {
            return await game.IsPlayableAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await PortableMinecraftClient.Game.LogAsync($"Reading whether {game.GameName} can play failed: {exception.Message}", CancellationToken.None);
            return false;
        }
    }

    private async Task StopGameAsync()
    {
        if (_game is not { } game)
            return;

        _game = null;

        try
        {
            await game.StopAsync(Timeouts.StepTimeoutToken);
        }
        catch (Exception exception)
        {
            await PortableMinecraftClient.Game.LogAsync($"Stopping {game.GameName} failed: {exception.Message}", CancellationToken.None);

            // A client that couldn't stop its game refuses to launch another game. So the next test starts a new client.
            await DisposeClientAsync();
        }
    }

    private async Task DisposeClientAsync()
    {
        if (_client is not { } client)
            return;

        _client = null;
        await client.DisposeAsync();
    }
}
