using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Nito.AsyncEx;
using Void.Client;
using Void.Client.Configuration;
using Void.Client.Failures;
using Void.Client.States;
using Xunit;

namespace Void.Unit.Tests.Client;

public class SessionDiagnosticsTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"void-diagnostics-tests-{Guid.NewGuid()}");

    private SessionDiagnostics Create(int maximumSessions = 10, int maximumSessionMb = 32, int maximumTotalMb = 256) => new(new DiagnosticsOptions
    {
        Directory = Path.Combine(_directory, "evidence"),
        MaximumSessions = maximumSessions,
        MaximumSessionMb = maximumSessionMb,
        MaximumTotalMb = maximumTotalMb
    });

    [Fact]
    public void ConfigurationUsesPrefixedUppercaseNames()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["VOID_DIAGNOSTICS_DIRECTORY"] = _directory,
            ["VOID_DIAGNOSTICS_MAXIMUM_SESSIONS"] = "5",
            ["VOID_DIAGNOSTICS_MAXIMUM_TOTAL_MB"] = "128",
            ["VOID_DIAGNOSTICS_MAXIMUM_SESSION_MB"] = "16"
        }).Build();

        var options = DiagnosticsOptions.From(configuration);

        Assert.Equal(_directory, options.Directory);
        Assert.Equal(5, options.MaximumSessions);
        Assert.Equal(128, options.MaximumTotalMb);
        Assert.Equal(16, options.MaximumSessionMb);
    }

    [Fact]
    public void MissingConfigurationPreservesRetentionDefaults()
    {
        var options = DiagnosticsOptions.From(new ConfigurationBuilder().Build());

        Assert.Equal("/var/lib/void-client/diagnostics", options.Directory);
        Assert.Equal(10, options.MaximumSessions);
        Assert.Equal(256, options.MaximumTotalMb);
        Assert.Equal(32, options.MaximumSessionMb);
    }

    [Fact]
    public async Task ReportsAndFailureSurviveStopAndAnotherLaunchWithoutMixingSessions()
    {
        var gameDirectory = Path.Combine(_directory, "minecraft");
        Directory.CreateDirectory(Path.Combine(gameDirectory, "debug"));
        await File.WriteAllTextAsync(Path.Combine(gameDirectory, "debug", "disconnect-old.txt"), "old report", TestContext.Current.CancellationToken);
        var diagnostics = Create();
        var first = await diagnostics.BeginAsync("vanilla:1.21", gameDirectory, TestContext.Current.CancellationToken);
        var failure = new GameClientException("client.connect.rejected", "connect", "connection.rejected", "bad packet").Failure;
        await diagnostics.RecordAsync(new(GameState.Ready, 2, "connect", OperationState.Failed, 1, null, null, "failed", failure.Message, failure, [], DateTimeOffset.UtcNow, first), TestContext.Current.CancellationToken);
        await diagnostics.WriteOutputAsync(first, "stderr", "first output", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(gameDirectory, "debug", "disconnect-new.txt"), "original report", TestContext.Current.CancellationToken);
        await diagnostics.CompleteAsync(first, TestContext.Current.CancellationToken);
        await diagnostics.RecordAsync(new(GameState.Idle, 3, "stop", OperationState.Succeeded, null, 0, null, "stopped", null, null, [], DateTimeOffset.UtcNow, first), TestContext.Current.CancellationToken);
        var second = await diagnostics.BeginAsync("vanilla:1.22", gameDirectory, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(gameDirectory, "debug", "disconnect-new.txt"), "overwritten report", TestContext.Current.CancellationToken);
        await diagnostics.WriteOutputAsync(second, "stdout", "second output", TestContext.Current.CancellationToken);
        await diagnostics.WriteOutputAsync(first, "stderr", " late first output", TestContext.Current.CancellationToken);

        var firstFiles = await ReadArchiveAsync(diagnostics, first);
        Assert.Equal("original report", firstFiles["debug-disconnect-new.txt"]);
        Assert.DoesNotContain("debug-disconnect-old.txt", firstFiles.Keys);
        Assert.Equal("first output late first output", firstFiles["console-stderr.log"]);
        Assert.Contains("client.connect.rejected", firstFiles["session.json"]);
        Assert.Contains("\"operation\":\"connect\"", firstFiles["operations.jsonl"]);
        Assert.Contains("\"operation\":\"stop\"", firstFiles["operations.jsonl"]);
        var secondFiles = await ReadArchiveAsync(diagnostics, second);
        Assert.DoesNotContain("console-stderr.log", secondFiles.Keys);
        Assert.Equal("second output", secondFiles["console-stdout.log"]);
    }

    [Fact]
    public async Task RetentionExpiresOldestCompletedSessionAndReloadsStoredEvidence()
    {
        var diagnostics = Create(maximumSessions: 1);
        var first = await diagnostics.BeginAsync("first", "", TestContext.Current.CancellationToken);
        await diagnostics.WriteOutputAsync(first, "stdout", "old", TestContext.Current.CancellationToken);
        await diagnostics.CompleteAsync(first, TestContext.Current.CancellationToken);
        var second = await diagnostics.BeginAsync("second", "", TestContext.Current.CancellationToken);
        await diagnostics.WriteOutputAsync(second, "stdout", "new", TestContext.Current.CancellationToken);
        await diagnostics.CompleteAsync(second, TestContext.Current.CancellationToken);
        Assert.Null(await diagnostics.DownloadAsync(first, CancellationToken.None));
        Assert.Equal(second, Assert.Single((await diagnostics.ListAsync(TestContext.Current.CancellationToken))).SessionId);
        var reloaded = Create(maximumSessions: 1);
        Assert.Equal("new", (await ReadArchiveAsync(reloaded, second))["console-stdout.log"]);
    }

    [Fact]
    public async Task SessionTheClientNeverEndedEndsAtItsLastEvidenceWithAWarning()
    {
        // Issue #1614: a container killed for running out of memory takes the client with it, so nothing ends the running session.
        var diagnostics = Create();
        var interrupted = await diagnostics.BeginAsync("interrupted", "", TestContext.Current.CancellationToken);
        await diagnostics.RecordAsync(
            new(GameState.Ready, 1, "start-vanilla", OperationState.Succeeded, 1, null, null, "Game menu is ready", null, null, [], DateTimeOffset.UtcNow, interrupted),
            TestContext.Current.CancellationToken
        );
        await diagnostics.WriteOutputAsync(interrupted, "stdout", "output", TestContext.Current.CancellationToken);
        var completed = await diagnostics.BeginAsync("completed", "", TestContext.Current.CancellationToken);
        await diagnostics.CompleteAsync(completed, TestContext.Current.CancellationToken);
        DateTime lastEvidence = DateTime.UnixEpoch.AddSeconds(Math.Ceiling((DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds) + 300);

        foreach (string file in Directory.EnumerateFiles(Path.Combine(_directory, "evidence", interrupted.ToString())))
            File.SetLastWriteTimeUtc(file, lastEvidence);

        var sessions = await Create().ListAsync(TestContext.Current.CancellationToken);
        var reloaded = Assert.Single(sessions, session => session.SessionId == interrupted);

        Assert.Equal(new DateTimeOffset(lastEvidence), reloaded.EndedAt);
        Assert.Equal(GameState.Ready, reloaded.Status?.State);
        Assert.Contains("The client was stopped before this session ended, for example because its container ran out of memory", reloaded.Warnings);
        Assert.Empty(Assert.Single(sessions, session => session.SessionId == completed).Warnings);
    }

    [Fact]
    public async Task StorageFailureStillReturnsManifestWithCollectionWarning()
    {
        Directory.CreateDirectory(_directory);
        var blockedDirectory = Path.Combine(_directory, "file");
        await File.WriteAllTextAsync(blockedDirectory, "not a directory", TestContext.Current.CancellationToken);
        var diagnostics = new SessionDiagnostics(new DiagnosticsOptions { Directory = blockedDirectory });
        var sessionId = await diagnostics.BeginAsync("failed preparation", "", TestContext.Current.CancellationToken);
        await diagnostics.WriteOutputAsync(sessionId, "stderr", "failure", TestContext.Current.CancellationToken);
        var files = await ReadArchiveAsync(diagnostics, sessionId);
        Assert.Contains("Could not store", files["session.json"]);
    }

    [Fact]
    public async Task OversizedOutputIsBoundedAndDescribedInManifest()
    {
        var diagnostics = Create(maximumSessionMb: 1, maximumTotalMb: 1);
        var sessionId = await diagnostics.BeginAsync("noisy client", "", TestContext.Current.CancellationToken);
        for (var index = 0; index < 32; index++)
            await diagnostics.WriteOutputAsync(sessionId, "stderr", new string('x', 65536), TestContext.Current.CancellationToken);
        var files = await ReadArchiveAsync(diagnostics, sessionId);
        Assert.Contains("size limit reached", files["session.json"]);
        Assert.True(Directory.EnumerateFiles(Path.Combine(_directory, "evidence"), "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length) <= 1024 * 1024);
    }

    [Fact]
    public async Task TokensAndSymlinkedReportsAreExcluded()
    {
        var gameDirectory = Path.Combine(_directory, "minecraft");
        Directory.CreateDirectory(Path.Combine(gameDirectory, "debug"));
        var diagnostics = Create();
        var id = await diagnostics.BeginAsync("test", gameDirectory, TestContext.Current.CancellationToken);
        using (diagnostics.Enter(id))
            await diagnostics.HideAsync("private-agent-token", TestContext.Current.CancellationToken);
        await diagnostics.WriteOutputAsync(id, "stdout", "token=private-agent-token", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(gameDirectory, "debug", "disconnect-real.txt"), "private-agent-token", TestContext.Current.CancellationToken);
        // The Java runtime's error log lists the JVM arguments, which include the agent's token.
        await File.WriteAllTextAsync(Path.Combine(gameDirectory, "hs_err_pid42.log"), "Command Line: -javaagent:agent.jar=token=private-agent-token", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(gameDirectory, "options.txt"), "fullscreen:false", TestContext.Current.CancellationToken);
        var secretFile = Path.Combine(_directory, "credentials.txt");
        await File.WriteAllTextAsync(secretFile, "private credentials", TestContext.Current.CancellationToken);
        if (!OperatingSystem.IsWindows())
            File.CreateSymbolicLink(Path.Combine(gameDirectory, "debug", "disconnect-link.txt"), secretFile);
        var files = await ReadArchiveAsync(diagnostics, id);
        Assert.DoesNotContain("debug-disconnect-link.txt", files.Keys);
        Assert.All(files.Values, value => Assert.DoesNotContain("private-agent-token", value));
        Assert.Equal("[redacted]", files["debug-disconnect-real.txt"]);
        Assert.Equal("Command Line: -javaagent:agent.jar=token=[redacted]", files["hs_err_pid42.log"]);
        Assert.DoesNotContain("options.txt", files.Keys);
    }

    [Fact]
    public async Task ParallelDownloadsAndOutputRemainReadable()
    {
        var diagnostics = Create();
        var id = await diagnostics.BeginAsync("test", "", TestContext.Current.CancellationToken);
        await Task.WhenAll(Enumerable.Range(0, 12).Select(async index =>
        {
            await diagnostics.WriteOutputAsync(id, "stdout", $"line {index}\n", TestContext.Current.CancellationToken);
            var files = await ReadArchiveAsync(diagnostics, id);
            using var manifest = JsonDocument.Parse(files["session.json"]);
            Assert.Equal(id, manifest.RootElement.GetProperty("sessionId").GetGuid());
        }));
    }

    [Fact]
    public async Task OutputPumpRedactsTokensAcrossReadsAndPreservesConsoleOutput()
    {
        var diagnostics = Create();
        var id = await diagnostics.BeginAsync("test", "", TestContext.Current.CancellationToken);
        var token = new string('a', 64);
        var encodedToken = Convert.ToBase64String(Encoding.UTF8.GetBytes(token));
        using (diagnostics.Enter(id))
        {
            await diagnostics.HideAsync(token, TestContext.Current.CancellationToken);
            await diagnostics.HideAsync(encodedToken, TestContext.Current.CancellationToken);
        }
        var text = new string('x', 4000) + token + " " + encodedToken + " end";
        using var reader = new ChunkedReader(text);
        using var console = new StringWriter();
        var runtime = new GameRuntime(diagnostics);
        await runtime.PumpOutputAsync(reader, console, id, "stderr", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(text, console.ToString());
        var retained = (await ReadArchiveAsync(diagnostics, id))["console-stderr.log"];
        Assert.DoesNotContain(token, retained);
        Assert.DoesNotContain(encodedToken, retained);
        Assert.EndsWith("[redacted] [redacted] end", retained);
    }

    [Fact]
    public async Task LateCollectionCannotOverwriteCompletedSessionReports()
    {
        var gameDirectory = Path.Combine(_directory, "minecraft");
        Directory.CreateDirectory(Path.Combine(gameDirectory, "debug"));
        var report = Path.Combine(gameDirectory, "debug", "disconnect-test.txt");
        var diagnostics = Create();
        var first = await diagnostics.BeginAsync("first", gameDirectory, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(report, "first report", TestContext.Current.CancellationToken);
        await diagnostics.CompleteAsync(first, TestContext.Current.CancellationToken);
        var endedAt = (await diagnostics.ListAsync(TestContext.Current.CancellationToken))[0].EndedAt;
        await diagnostics.BeginAsync("second", gameDirectory, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(report, "second report", TestContext.Current.CancellationToken);
        await diagnostics.CollectAsync(first, TestContext.Current.CancellationToken);
        await diagnostics.CompleteAsync(first, TestContext.Current.CancellationToken);
        Assert.Equal("first report", (await ReadArchiveAsync(diagnostics, first))["debug-disconnect-test.txt"]);
        Assert.Equal(endedAt, (await diagnostics.ListAsync(TestContext.Current.CancellationToken)).Single(session => session.SessionId == first).EndedAt);
    }

    [Fact]
    public async Task BusySessionDoesNotBlockOtherSessionsAndWaitersCanCancel()
    {
        var diagnostics = Create();
        var first = await diagnostics.BeginAsync("first", "", TestContext.Current.CancellationToken);
        var second = await diagnostics.BeginAsync("second", "", TestContext.Current.CancellationToken);
        using var cancellation = new CancellationTokenSource();
        using (await GetSessionLock(diagnostics, first).LockAsync(TestContext.Current.CancellationToken))
        {
            var download = diagnostics.DownloadAsync(first, cancellation.Token);
            var write = diagnostics.WriteOutputAsync(first, "stdout", "canceled output", cancellation.Token);
            Assert.False(download.IsCompleted);
            Assert.False(write.IsCompleted);
            Assert.Equal(2, (await diagnostics.ListAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken)).Count);
            await diagnostics.WriteOutputAsync(second, "stdout", "other session", TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write);
        }
        Assert.DoesNotContain("console-stdout.log", (await ReadArchiveAsync(diagnostics, first)).Keys);
        Assert.Equal("other session", (await ReadArchiveAsync(diagnostics, second))["console-stdout.log"]);
    }

    [Fact]
    public async Task ConcurrentSessionsRespectTheSharedStorageBudget()
    {
        var diagnostics = Create(maximumSessionMb: 1, maximumTotalMb: 1);
        var first = await diagnostics.BeginAsync("first", "", TestContext.Current.CancellationToken);
        var second = await diagnostics.BeginAsync("second", "", TestContext.Current.CancellationToken);
        await Task.WhenAll(new[] { first, second }.Select(async id =>
        {
            for (var index = 0; index < 32; index++)
                await diagnostics.WriteOutputAsync(id, "stdout", new string('x', 65536), TestContext.Current.CancellationToken);
        })).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(Directory.EnumerateFiles(Path.Combine(_directory, "evidence"), "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length) <= 1024 * 1024);
        Assert.Contains(await diagnostics.ListAsync(TestContext.Current.CancellationToken), session => session.Warnings.Any(warning => warning.Contains("size limit", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("earlier game\n")]
    [InlineData("")] // Minecraft doesn't move an empty log when it starts
    [InlineData(null)] // The first game of a client
    public async Task LogKeepsWhatTheGameLoggedBeforeMidnight(string? earlierLog)
    {
        string logs = Directory.CreateDirectory(Path.Combine(_directory, "minecraft", "logs")).FullName;
        string latestLog = Path.Combine(logs, "latest.log");

        bool hasEarlierLog = earlierLog is { Length: > 0 };

        if (hasEarlierLog)
            await WriteMovedLogAsync("two games ago\n", minutesFromNow: -1);

        if (earlierLog is not null)
            await File.WriteAllTextAsync(latestLog, earlierLog, TestContext.Current.CancellationToken);

        var diagnostics = Create();
        var id = await diagnostics.BeginAsync("vanilla:1.21", Path.Combine(_directory, "minecraft"), TestContext.Current.CancellationToken);
        using (diagnostics.Enter(id))
            await diagnostics.HideAsync("private-agent-token", TestContext.Current.CancellationToken);

        // Minecraft keeps seven of these files a day, and gives the newest the last number.
        if (hasEarlierLog)
        {
            File.Move(Path.Combine(logs, "2026-12-24-7.log.gz"), Path.Combine(logs, "2026-12-24-6.log.gz"));
            await WriteMovedLogAsync("earlier game\n", minutesFromNow: 1);

            // Mod loaders also have a debug.log, whose older parts aren't those of latest.log.
            await File.WriteAllTextAsync(Path.Combine(logs, "debug.log"), "debug\n", TestContext.Current.CancellationToken);
            File.Copy(Path.Combine(logs, "2026-12-24-7.log.gz"), Path.Combine(logs, "debug-1.log.gz"));
            File.SetLastWriteTimeUtc(Path.Combine(logs, "debug-1.log.gz"), DateTime.UtcNow.AddMinutes(3));

            if (!OperatingSystem.IsWindows())
                File.CreateSymbolicLink(Path.Combine(logs, "2026-12-24-1.log.gz"), Path.Combine(logs, "debug-1.log.gz"));
        }

        await File.WriteAllTextAsync(latestLog, "before midnight\n", TestContext.Current.CancellationToken);
        Assert.Equal("before midnight\n", (await ReadArchiveAsync(diagnostics, id))["logs-latest.log"]);

        if (hasEarlierLog)
            File.Move(Path.Combine(logs, "2026-12-24-7.log.gz"), Path.Combine(logs, "2026-12-24-8.log.gz"));

        await WriteMovedLogAsync("before midnight private-agent-token\n", minutesFromNow: 2);
        await File.WriteAllTextAsync(latestLog, "after midnight\n", TestContext.Current.CancellationToken);
        var files = await ReadArchiveAsync(diagnostics, id);
        Assert.Equal("before midnight [redacted]\nafter midnight\n", files["logs-latest.log"]);
        Assert.Equal(hasEarlierLog ? "debug\n" : null, files.GetValueOrDefault("logs-debug.log"));

        // A file of the archive can't be longer than 2 MiB, so it keeps the end.
        string longLog = string.Join('\n', Enumerable.Range(0, 800_000));
        await WriteMovedLogAsync(longLog, minutesFromNow: 2);
        File.Move(Path.Combine(logs, "2026-12-24-7.log.gz"), Path.Combine(logs, "2026-12-25-1.log.gz"));
        await WriteMovedLogAsync("before the second midnight\n", minutesFromNow: 3);
        files = await ReadArchiveAsync(diagnostics, id);
        Assert.Equal($"{longLog}before the second midnight\nafter midnight\n"[^(2 * 1024 * 1024)..], files["logs-latest.log"]);
        Assert.Contains("latest.log to its last 2097152 bytes", files["session.json"]);

        // A file that isn't compressed doesn't keep the archive from being made
        string damagedLog = Path.Combine(logs, "2026-12-25-2.log.gz");
        await File.WriteAllTextAsync(damagedLog, "not compressed", TestContext.Current.CancellationToken);
        File.SetLastWriteTimeUtc(damagedLog, DateTime.UtcNow.AddMinutes(4));
        Assert.Contains("Report collection failed", (await ReadArchiveAsync(diagnostics, id))["session.json"]);

        async Task WriteMovedLogAsync(string text, int minutesFromNow)
        {
            string file = Path.Combine(logs, "2026-12-24-7.log.gz");

            await using (var stream = new GZipStream(File.Create(file), CompressionMode.Compress))
                await stream.WriteAsync(Encoding.UTF8.GetBytes(text), TestContext.Current.CancellationToken);

            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(minutesFromNow));
        }
    }

    [Theory]
    [InlineData(new byte[] { 0xC2, 0xA7 }, '§')] // The log is a byte too long, so its first character is cut in half
    [InlineData(new byte[] { 0xFF }, '\uFFFD')] // Not UTF-8, so the log is only too long as text
    [InlineData(new byte[] { 0x62, 0x62 }, 'b')] // Only the log is too long, and what is kept of it isn't
    public async Task LongLogKeepsItsEnd(byte[] logged, char character)
    {
        string logs = Directory.CreateDirectory(Path.Combine(_directory, "minecraft", "logs")).FullName;
        var diagnostics = Create();
        var id = await diagnostics.BeginAsync("vanilla:1.21", Path.Combine(_directory, "minecraft"), TestContext.Current.CancellationToken);

        await File.WriteAllBytesAsync(Path.Combine(logs, "latest.log"), [.. Enumerable.Repeat(logged, 1024 * 1024).SelectMany(bytes => bytes), (byte)'a'], TestContext.Current.CancellationToken);

        var files = await ReadArchiveAsync(diagnostics, id);
        Assert.EndsWith(new string(character, ((2 * 1024 * 1024) - 1) / Encoding.UTF8.GetByteCount(character.ToString())) + "a", files["logs-latest.log"]);
        Assert.Matches(@"Truncated logs[/\\]+latest\.log", files["session.json"]);
    }

    [Fact]
    public async Task RetentionWaitDoesNotHoldTheSessionLockAndCanBeCanceled()
    {
        var diagnostics = Create(maximumSessions: 1);
        var first = await diagnostics.BeginAsync("first", "", TestContext.Current.CancellationToken);
        var field = typeof(SessionDiagnostics).GetField("_retentionLock", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(field);
        var retentionLock = Assert.IsType<AsyncLock>(field.GetValue(diagnostics));
        using var cancellation = new CancellationTokenSource();
        using (await retentionLock.LockAsync(TestContext.Current.CancellationToken))
        {
            var completion = diagnostics.CompleteAsync(first, cancellation.Token);
            await diagnostics.WriteOutputAsync(first, "stdout", "late output", TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            Assert.False(completion.IsCompleted);
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion);
        }
        var second = await diagnostics.BeginAsync("second", "", TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        await diagnostics.CompleteAsync(second, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
    }

    private static AsyncLock GetSessionLock(SessionDiagnostics diagnostics, Guid id)
    {
        var field = typeof(SessionDiagnostics).GetField("_sessions", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(field);
        var sessions = Assert.IsAssignableFrom<IDictionary>(field.GetValue(diagnostics));
        var session = sessions[id];
        Assert.NotNull(session);
        var property = session.GetType().GetProperty("Lock");
        Assert.NotNull(property);
        return Assert.IsType<AsyncLock>(property.GetValue(session));
    }

    private sealed class ChunkedReader(string text) : StringReader(text)
    {
        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default) => base.ReadAsync(buffer[..Math.Min(buffer.Length, 47)], cancellationToken);
    }

    private static async Task<Dictionary<string, string>> ReadArchiveAsync(SessionDiagnostics diagnostics, Guid id)
    {
        var bytes = await diagnostics.DownloadAsync(id, CancellationToken.None);
        Assert.NotNull(bytes);
        using var archive = new ZipArchive(new MemoryStream(bytes));
        var files = new Dictionary<string, string>();
        foreach (var entry in archive.Entries)
        {
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            files[entry.FullName] = await reader.ReadToEndAsync();
        }
        return files;
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
        GC.SuppressFinalize(this);
    }
}
