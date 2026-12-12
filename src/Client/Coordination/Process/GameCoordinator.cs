using Void.Client.Models;
using Void.Client.Failures;
using Void.Client.States;

namespace Void.Client;

internal sealed partial class GameCoordinator
{
    // Session diagnostics retain this many status warnings.
    private const int MaximumStatusWarnings = 8;

    private static string? FindStartProblem(StartMessage message)
    {
        var neoForgeRequest = message.NeoForgeRequest;
        var curseForgeRequest = message.CurseForgeRequest;

        // Which NeoForge fields were given, and whether they conflict.
        bool neoForgeVersionGiven = !string.IsNullOrWhiteSpace(neoForgeRequest?.Version);
        bool maximumMinecraftVersionGiven = !string.IsNullOrWhiteSpace(neoForgeRequest?.MaximumMinecraftVersion);
        bool neoForgeBuildConflicts = !string.IsNullOrWhiteSpace(neoForgeRequest?.LoaderVersion) && maximumMinecraftVersionGiven;

        // Fields that the kind of start requires but are missing.
        bool modpackMissing = string.IsNullOrWhiteSpace(curseForgeRequest?.Slug) || curseForgeRequest?.FileId <= 0;
        bool versionMissing = string.IsNullOrWhiteSpace(message.Request?.Version ?? message.ModLoaderRequest?.Version);

        // A NeoForge build belongs to one Minecraft version, so there is no newest version to limit.
        string? neoForgeProblem = neoForgeBuildConflicts
            ? "loaderVersion can't be combined with maximumMinecraftVersion"
            : neoForgeVersionGiven && maximumMinecraftVersionGiven
                ? "maximumMinecraftVersion can only be used when version is omitted"
                : null;

        return message.Kind switch
        {
            "start-neoforge" => neoForgeProblem,
            "start-curseforge" => modpackMissing ? "slug and a positive fileId are required" : null,
            _ => versionMissing ? "version is required" : null
        };
    }

    private static bool IsMaximumHeap(string argument)
    {
        return argument.StartsWith(value: "-Xmx", StringComparison.Ordinal)
            || argument.StartsWith(value: "--jvm-arg=-Xmx", StringComparison.Ordinal);
    }

    private async Task AddToStatusAsync(GameWarning warning)
    {
        bool fromCurrentGame = _game?.Process.Id == warning.ProcessId;
        bool alreadyReported = Status.Warnings.Contains(warning.Text);

        if (!fromCurrentGame || alreadyReported || Status.Warnings.Count >= MaximumStatusWarnings)
            return;

        await PublishAsync(Status with
        {
            Warnings = [.. Status.Warnings, warning.Text],
            UpdatedAt = DateTimeOffset.UtcNow
        }).ConfigureAwait(continueOnCapturedContext: false);
    }

    private string? FindMemoryProblem(int? memoryMb, string[] arguments)
    {
        if (memoryMb is not { } heapMb)
            return null;

        if (heapMb <= 0)
            return "memoryMb must be a positive integer";

        if (arguments.Any(IsMaximumHeap))
            return "memoryMb cannot be combined with an -Xmx JVM argument";

        // The container's memory also holds the rest of the game and the client, so a heap that large ends with the game killed.
        return runtime.ReadMemoryLimitMb() is { } limitMb && heapMb >= limitMb
            ? $"memoryMb must be lower than the container's memory limit of {limitMb} MiB"
            : null;
    }

    private async Task HandleCompletedStartAsync(StartCompleted completed)
    {
        completed.Cancellation.Dispose();

        if (completed.OperationId != Status.OperationId || Status.Operation is "stop")
        {
            if (completed.Game is not null)
                Own(CleanupSupersededAsync(completed.Game));

            return;
        }

        _activeCancellation = null;

        if (completed.Error is not null)
        {
            LogOperationFailure(logger, completed.Kind, completed.Error);

            await PublishAsync(Status with
            {
                State = completed.Canceled ? GameState.Idle : GameState.Failed,
                OperationState = completed.Canceled ? OperationState.Canceled : OperationState.Failed,
                Message = completed.Canceled ? "Game launch canceled" : "Game launch failed",
                Error = completed.Canceled ? null : completed.Error.Message,
                Failure = completed.Canceled ? null : FailureFor(completed.Error, completed.Kind),
                UpdatedAt = DateTimeOffset.UtcNow
            }).ConfigureAwait(continueOnCapturedContext: false);

            if (_sessionId is { } sessionId)
                await (diagnostics?.CompleteAsync(sessionId, _stoppingToken) ?? Task.CompletedTask).ConfigureAwait(continueOnCapturedContext: false);

            return;
        }

        _game = completed.Game
            ?? throw new InvalidOperationException(message: "A successful launch did not return a game process");

        await PublishAsync(Status with
        {
            // The window can be a loader's loading window, so the game is ready once it shows a menu.
            State = GameState.Loading,
            OperationState = OperationState.Succeeded,
            ProcessId = _game.Process.Id,
            ExitCode = null,
            Message = "Game window is open",
            Error = null,
            Failure = null,
            UpdatedAt = DateTimeOffset.UtcNow
        }).ConfigureAwait(continueOnCapturedContext: false);

        StartMenuMonitor(_game);
        Own(MonitorProcessAsync(_game));
        Own(MonitorWarningsAsync(_game));
    }

    private async Task HandleExitedProcessAsync(ProcessExited exited)
    {
        if (_game?.Process.Id != exited.ProcessId)
            return;

        // Stop completion owns final state and disposal so an expected exit cannot race it into a false failure.
        if (Status.State is GameState.Stopping)
        {
            await PublishAsync(Status with
            {
                ProcessId = null,
                ExitCode = exited.ExitCode,
                UpdatedAt = DateTimeOffset.UtcNow
            }).ConfigureAwait(continueOnCapturedContext: false);

            return;
        }

        bool processExitedDuringOperation = _activeCancellation is not null || _connectWaiters.Count is not 0;

        // Only stop ends a game on purpose. The exit code is the launcher's, which is 0 whatever the game did, so a quit, a crash and a
        // kill can't be told apart and every exit without a stop request is a failure.
        GameProcessExitException processFailure = new(exited.WasOutOfMemoryKilled,
            exited.MemoryMb,
            exited.CrashCause,
            exited.LastError);

        await StopGameMonitorAsync().ConfigureAwait(continueOnCapturedContext: false);

        _game.Dispose();

        _game = null;
        _connectedResponse = null;

        Volatile.Write(ref _processExitFailure, processFailure);

        if (_activeCancellation is not null)
            await _activeCancellation.CancelAsync().ConfigureAwait(continueOnCapturedContext: false);

        FailConnectWaiters(processFailure);

        _activeCancellation = null;

        await PublishAsync(Status with
        {
            State = GameState.Failed,
            // Without a running operation, the operation fields still describe the last one, which had finished before the exit.
            OperationState = processExitedDuringOperation ? OperationState.Failed : Status.OperationState,
            ProcessId = null,
            ExitCode = exited.ExitCode,
            Server = null,
            Message = exited.CrashCause is null ? "Game exited without a stop request" : "Game crashed",
            Error = processFailure.Message,
            Failure = processFailure.Failure,
            // The failure explains the end of the game, including the end of any connection.
            Disconnect = null,
            UpdatedAt = DateTimeOffset.UtcNow
        }).ConfigureAwait(continueOnCapturedContext: false);

        if (_sessionId is { } sessionId)
            await (diagnostics?.CompleteAsync(sessionId, _stoppingToken) ?? Task.CompletedTask).ConfigureAwait(continueOnCapturedContext: false);
    }

    private async Task HandleStartAsync(StartMessage message)
    {
        if (_activeCancellation is not null || _game is not null || Status.State is not (GameState.Idle or GameState.Failed))
        {
            message.Completion.SetException(Conflict(message: "A game is already running or changing state"));

            return;
        }

        string? version = (message.Request?.Version ?? message.ModLoaderRequest?.Version)?.Trim();
        string? loaderVersion = (message.ModLoaderRequest?.LoaderVersion ?? message.NeoForgeRequest?.LoaderVersion)?.Trim();
        string? neoForgeVersion = message.NeoForgeRequest?.Version?.Trim();
        string? maximumMinecraftVersion = message.NeoForgeRequest?.MaximumMinecraftVersion?.Trim();

        // The modpack, and the arguments and memory every kind of start passes to the game.
        string? slug = message.CurseForgeRequest?.Slug?.Trim();

        string[] arguments = message.Request?.Arguments
            ?? message.NeoForgeRequest?.Arguments
            ?? message.CurseForgeRequest?.Arguments
            ?? message.ModLoaderRequest?.Arguments
            ?? [];

        int? memoryMb = message.Request?.MemoryMb
            ?? message.NeoForgeRequest?.MemoryMb
            ?? message.CurseForgeRequest?.MemoryMb
            ?? message.ModLoaderRequest?.MemoryMb;

        if ((FindStartProblem(message) ?? FindMemoryProblem(memoryMb, arguments)) is { } startProblem)
        {
            message.Completion.SetException(BadRequest(startProblem));

            return;
        }

        if (_sessionId is { } previousSession)
            await (diagnostics?.CompleteAsync(previousSession, _stoppingToken) ?? Task.CompletedTask).ConfigureAwait(continueOnCapturedContext: false);

        _sessionId = diagnostics is null
            ? null
            : await diagnostics
                .BeginAsync(launch: $"{message.Kind}:{version ?? neoForgeVersion ?? slug}:{loaderVersion}{message.CurseForgeRequest?.FileId}",
                    message.Kind is "start-curseforge" ? runtime.GetModpackDirectory() : runtime.GetGameDirectory(),
                    _stoppingToken)
                .ConfigureAwait(continueOnCapturedContext: false);

        using var diagnosticContext = diagnostics?.Enter(_sessionId);

        long operationId = ++_nextOperationId;
        CancellationTokenSource operationCancellation = CancellationTokenSource.CreateLinkedTokenSource(_stoppingToken);

        _activeCancellation = operationCancellation;
        _connectedResponse = null;
        _processExitFailure = null;

        await PublishAsync(new(GameState.Starting,
            operationId,
            message.Kind,
            OperationState.Running,
            ProcessId: null,
            ExitCode: null,
            Server: null,
            Message: "Game launch accepted",
            Error: null,
            Failure: null,
            Warnings: [],
            DateTimeOffset.UtcNow)).ConfigureAwait(continueOnCapturedContext: false);

        IDisposable? operationDiagnosticContext = diagnostics?.Enter(_sessionId);

        try
        {
            Task<RunningGame> operation = message.Kind switch
            {
                "start-vanilla" => runtime.LaunchVanillaAsync(version ?? "", arguments, memoryMb, operationCancellation.Token),
                "start-neoforge" => runtime.LaunchNeoForgeAsync(neoForgeVersion ?? "",
                    string.IsNullOrWhiteSpace(loaderVersion) ? null : loaderVersion,
                    string.IsNullOrWhiteSpace(maximumMinecraftVersion) ? null : maximumMinecraftVersion,
                    arguments,
                    memoryMb,
                    operationCancellation.Token),
                "start-curseforge" => runtime.LaunchCurseForgeAsync(slug ?? "",
                    message.CurseForgeRequest?.FileId ?? 0,
                    arguments,
                    memoryMb,
                    operationCancellation.Token),
                _ when message.ModLoaderRequest is not null => runtime.LaunchModdedAsync(message.Kind["start-".Length..],
                    version ?? "",
                    loaderVersion,
                    arguments,
                    memoryMb,
                    operationCancellation.Token),
                _ => throw new InvalidOperationException(message: $"Unknown launch kind {message.Kind}")
            };

            if (!_startObservations.TryAdd(operationId, (operation, operationCancellation, operationDiagnosticContext)))
                throw new InvalidOperationException(message: $"Start observation {operationId} is already registered");

            operationDiagnosticContext = null;

            Own(ObserveStartAsync(operationId, message.Kind));
        }
        finally
        {
            operationDiagnosticContext?.Dispose();
        }

        message.Completion.SetResult(Status);
    }
}
