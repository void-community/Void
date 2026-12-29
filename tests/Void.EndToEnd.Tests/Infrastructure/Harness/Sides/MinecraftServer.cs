using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Docker.DotNet;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Void.EndToEnd.Tests.Infrastructure.Exceptions;
using Void.EndToEnd.Tests.Infrastructure.Extensions;
using Void.Minecraft;
using Void.Minecraft.Network;

namespace Void.EndToEnd.Tests.Infrastructure.Harness.Sides;

public abstract record MinecraftServer(IContainer Container, string LogFileName) : IIntegrationSide
{
    // When a download origin times out, such as PaperMC's, it stays that way for a minute or more. Each retry waits twice as long as the
    // one before, so together the retries cover a few minutes.
    private const int MaximumStartupAttempts = 7;
    private const int StartupFailureLogLines = 200;
    // Where the image feeds the console from when it creates the console pipe
    private const string ConsolePipePath = "/tmp/minecraft-console-in";
    // "The server generates a 1024-bit RSA keypair on startup."
    // https://minecraft.wiki/w/Java_Edition_protocol/Encryption?oldid=3932431
    private const int PrivateKeySize = 1024;
    // The numbers Java keeps an RSA private key as: its modulus, its two exponents, its two primes, and what it computes faster with
    private static readonly string[] PrivateKeyNumbers = ["n", "e", "d", "p", "q", "pe", "qe", "coeff"];
    // Since Minecraft 26.4 a server agrees on keys with a player with an X25519 key pair, in place of the RSA one. Java keeps such a private
    // key as its 32 bytes in this field, and PKCS #8 writes them after this header.
    private const string CurvePrivateKeyField = "k";
    private const int CurvePrivateKeyLength = 32;
    private static readonly byte[] CurvePrivateKeyInfoHeader = [0x30, 0x2E, 0x02, 0x01, 0x00, 0x30, 0x05, 0x06, 0x03, 0x2B, 0x65, 0x6E, 0x04, 0x22, 0x04, 0x20];
    // The thread a server of any version and loader plays its game on
    private const string ServerThreadName = "Server thread";
    // Minecraft's class of a server, as Java writes its name down after its package, which Paper before Minecraft 1.17 has its own for
    private const string ServerClassSignatureEnd = "/MinecraftServer;";
    private const string ProxySignature = "Ljava/net/Proxy;";
    private const string BooleanSignature = "Z";
    private static readonly TimeSpan StatusPollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan LogPollInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan StallCheckInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StalledDownloadTimeout = TimeSpan.FromMinutes(3);
    // The image downloads the server and its mods while it starts, and lookups and downloads can fail for a moment.
    private static readonly string[] TransientStartupFailureMarkers =
    [
        "DnsNameResolverTimeoutException",
        "SearchDomainUnknownHostException",
        "UnknownHostException",
        "Temporary failure in name resolution",
        "SslHandshakeTimeoutException",
        "ConnectTimeoutException",
        "ReadTimeoutException",
        "PrematureCloseException",
        "Connection reset",
        // Messages of Java's own sockets when they can't reach a server. Forge's installer and Paper's launcher download Mojang's server
        // through them.
        "connect timed out",
        "Connection timed out",
        // GitHub's release downloads, such as the agent the servers load, sometimes time out at GitHub's gateway for minutes. Loader
        // repositories fail at their gateways too, such as NeoForge's Maven, from which the image reads every NeoForge version.
        "failed with 502 Bad Gateway",
        "failed with 503 Service Unavailable",
        "failed with 504 Gateway Timeout",
        // Cloudflare answers this when it can't reach the origin behind it. PaperMC's download API did that.
        "failed with 530",
        // Paper's launcher checks the server jar it downloads from Mojang. Launchers before Minecraft 1.18 report a bad jar as "not valid",
        // and older ones as "invalid".
        "Hash check failed for downloaded file",
        "Downloaded vanilla jar is not valid",
        "Invalid original jar"
    ];
    private readonly DateTime _readLogsSince = DateTime.UtcNow;
    // Completes when the server's container stops. That happens when the server crashes.
    private readonly Task<long> _exit = Container.GetExitCodeAsync();
    public int Port => Container.GetMappedPublicPort(containerPort: 25565);

    public IEnumerable<string> Logs => ReadLogsAsync(_readLogsSince).GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        await Container.DisposeAsync();

        GC.SuppressFinalize(this);
    }

    public async Task<IEnumerable<string>> ReadLogsAsync(DateTime since, CancellationToken cancellationToken = default)
    {
        return await Container.ReadLogsAsync(since, cancellationToken);
    }

    /// <summary>
    /// Waits until a player has logged in since a time. Every server logs the address the player came from right after its name then, while old
    /// Bukkit-based servers never log that it joined the game.
    /// </summary>
    public async Task ExpectLoginAsync(string username, DateTime since, CancellationToken cancellationToken = default)
    {
        await ExpectLogAsync($"{username}[/", since, cancellationToken);
    }

    /// <summary>
    /// Runs a command on the server's console, through the pipe the image feeds the console from, and waits until the server has run it. The
    /// console runs commands in order and answers none of them, so a say of a marker right after the command shows when the command has run.
    /// </summary>
    public async Task RunCommandAsync(string command, CancellationToken cancellationToken = default)
    {
        var sentAt = DateTime.UtcNow;
        var marker = $"ran-{Guid.NewGuid():N}";

        // The pipe belongs to the server's user in /tmp, where kernels that protect FIFOs refuse anyone else who opens it to create it, as a
        // shell redirect does, so it's opened without creating it.
        await Container.RunCommandAsync(["sh", "-c", $"printf '%s\\n' \"$0\" \"$1\" | dd of={ConsolePipePath} conv=nocreat,notrunc status=none", command, $"say {marker}"], cancellationToken);
        await ExpectLogAsync(marker, sentAt, cancellationToken);
    }

    /// <summary>
    /// Switches a running server to online mode, where it logs its players in at a session server, or back to offline mode. A server reads
    /// its mode from its settings only when it starts, so this changes the mode in the server's memory, as a debugger does. Players that log
    /// in from then on are logged in the new way.
    /// </summary>
    public async Task SetOnlineModeAsync(bool onlineMode, CancellationToken cancellationToken = default)
    {
        using var debugger = await JavaDebugger.AttachAsync(Container.Hostname, Container.GetMappedPublicPort(JavaDebugger.Port), cancellationToken);

        if (await debugger.FindThreadAsync(ServerThreadName, cancellationToken) is not { } serverThread)
            throw new IntegrationTestException($"The server has no thread named {ServerThreadName}");

        // A server keeps the thread it plays on, as its worlds do.
        foreach (var referrer in await debugger.FindReferrersAsync(serverThread, cancellationToken))
        {
            var fields = (await debugger.ReadFieldsAsync(referrer, cancellationToken)).Where(field => field.ClassSignature.EndsWith(ServerClassSignatureEnd, StringComparison.Ordinal));

            // Each version and loader names the field of the mode in its own way, such as onlineMode, W or f_129705_, and all of them declare
            // it right after the proxy that the server reaches Mojang through.
            if (fields.SkipWhile(field => field.Signature is not ProxySignature).ElementAtOrDefault(1) is not { Signature: BooleanSignature } mode)
                continue;

            await debugger.WriteFieldAsync(referrer, mode, onlineMode, cancellationToken);
            return;
        }

        throw new IntegrationTestException($"Nothing that keeps the thread named {ServerThreadName} is a server that declares its mode after its proxy");
    }

    /// <summary>
    /// Reads the private key a server logs players in with, out of the server's memory, as a debugger does. The server gives the key to
    /// nobody, while a proxy that leaves logging players in to the server needs it to read what the two then say to each other. A server makes
    /// the key when it starts, and since Minecraft 26.4 anew when a player logs in more than a minute after it last made one, unless its
    /// <c>key-rotation-period-seconds</c> says otherwise.
    /// </summary>
    public async Task<byte[]> ReadPrivateKeyAsync(CancellationToken cancellationToken = default)
    {
        using var debugger = await JavaDebugger.AttachAsync(Container.Hostname, Container.GetMappedPublicPort(JavaDebugger.Port), cancellationToken);
        var privateKeys = new List<byte[]>();

        foreach (var keyPair in await debugger.FindObjectsAsync("java.security.KeyPair", cancellationToken))
        {
            if (await debugger.ReadFieldAsync(keyPair, "privateKey", cancellationToken) is not { } privateKey)
                continue;

            if (await debugger.ReadFieldAsync(privateKey, CurvePrivateKeyField, cancellationToken) is { } curvePrivateKey && await debugger.ReadArrayAsync(curvePrivateKey, cancellationToken) is { Length: CurvePrivateKeyLength } curvePrivateKeyBytes)
            {
                privateKeys.Add([.. CurvePrivateKeyInfoHeader, .. curvePrivateKeyBytes]);
                continue;
            }

            var numbers = new List<byte[]>();

            // Java keeps each number as an object whose magnitude is an array of the number's 32-bit words, the most significant first.
            foreach (var name in PrivateKeyNumbers)
            {
                if (await debugger.ReadFieldAsync(privateKey, name, cancellationToken) is { } number && await debugger.ReadFieldAsync(number, "mag", cancellationToken) is { } magnitude)
                    numbers.Add(await debugger.ReadArrayAsync(magnitude, cancellationToken));
            }

            // A key of another kind than RSA has other numbers.
            if (numbers.Count != PrivateKeyNumbers.Length)
                continue;

            var size = Fit(numbers[0]).Length;
            var half = (size + 1) / 2;

            using var rsa = RSA.Create(new RSAParameters
            {
                Modulus = Fit(numbers[0]),
                Exponent = Fit(numbers[1]),
                D = Fit(numbers[2], size),
                P = Fit(numbers[3], half),
                Q = Fit(numbers[4], half),
                DP = Fit(numbers[5], half),
                DQ = Fit(numbers[6], half),
                InverseQ = Fit(numbers[7], half)
            });

            // Servers such as Paper keep keys of their own too, of other sizes.
            if (rsa.KeySize is PrivateKeySize)
                privateKeys.Add(rsa.ExportPkcs8PrivateKey());
        }

        return privateKeys.Count is 1 ? privateKeys[0] : throw new IntegrationTestException($"The server keeps {privateKeys.Count} private keys that it could log players in with, where it should keep one");
    }

    public async Task ExpectTextAsync(string text, bool lookupHistory = false, CancellationToken cancellationToken = default)
    {
        await ExpectLogAsync(text, lookupHistory ? _readLogsSince : DateTime.UtcNow, cancellationToken);
    }

    // A server that has stopped, for example after a crash, logs nothing more. So a wait for its log fails at once, not at the timeout.
    private async Task ExpectLogAsync(string text, DateTime since, CancellationToken cancellationToken)
    {
        var stopped = false;

        while (!(await Container.ReadLogsAsync(since, cancellationToken)).Any(line => line.Contains(text, StringComparison.Ordinal)))
        {
            // The server was already stopped before its log was read. So the log that was read is complete.
            if (stopped)
                throw new IntegrationTestException($"The server stopped before it logged \"{text}\". Its last logs:\n{await TryReadLastLogsAsync(Container)}");

            await Task.Delay(LogPollInterval, cancellationToken);
            stopped = _exit.IsCompletedSuccessfully;
        }
    }

    /// <summary>
    /// Starts a server container, retrying startups that failed because of a transient network error. Each attempt has the whole setup time,
    /// since a download that hangs until it times out, as Forge's Maven sometimes does, can take most of it.
    /// </summary>
    protected static async Task<IContainer> StartContainerAsync(ContainerBuilder builder, string serverDescription, ReleaseVersion release, CancellationToken cancellationToken)
    {
        for (var startupAttempt = 1; startupAttempt <= MaximumStartupAttempts; startupAttempt++)
        {
            var container = builder.Build();
            using var attemptTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attemptTimeout.CancelAfter(Timeouts.SetupTimeout);

            try
            {
                await StartWatchingDownloadsAsync(container, attemptTimeout.Token);
                await WaitForStatusAsync(container, release, attemptTimeout.Token);
                return container;
            }
            catch (Exception exception) when (startupAttempt < MaximumStartupAttempts && IsTransientStartupFailure(exception))
            {
                await DisposeFailedContainerAsync(container, serverDescription);
                var retryDelay = TimeSpan.FromSeconds(2 << (startupAttempt - 1));
                Console.WriteLine($"[Void.EndToEnd.Tests] {serverDescription} startup attempt {startupAttempt} of {MaximumStartupAttempts} failed because of a transient network error; retrying in {retryDelay.TotalSeconds:0} seconds: {exception.Message}");
                await Task.Delay(retryDelay, cancellationToken);
            }
            catch (Exception exception)
            {
                // The server's own output says why it didn't start, such as a mod loader installer that failed. If the server hangs, its threads
                // show where. A start can run out of time in two places: the wait for the ready line, or the attempt's own timeout. Dump the
                // threads in both cases.
                var logs = await TryReadLastLogsAsync(container);
                if (exception is TimeoutException || attemptTimeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                    await TryDumpThreadsAsync(container, serverDescription);

                await DisposeFailedContainerAsync(container, serverDescription);
                throw new IntegrationTestException($"{serverDescription} failed to start: {exception.Message}\nLast server logs:\n{logs}", exception);
            }
        }

        throw new InvalidOperationException($"{serverDescription} startup attempts were exhausted without returning or throwing.");
    }

    /// <summary>
    /// Lets a server be switched to online mode, where it logs its players in at a session server, and lets a debugger attach to it, which
    /// switches the mode and reads the server's private key. A debugger runs code in the server it attaches to, and its port is published as
    /// the server's other ports are, on every address of the machine that runs Docker.
    /// </summary>
    /// <param name="jvmOptions">What else the server starts its Java with, which the image takes in the same variable.</param>
    protected static ContainerBuilder WithSessionServer(ContainerBuilder builder, SessionServer sessionServer, string jvmOptions)
    {
        return builder
            .WithDockerHost()
            .WithPortBinding(JavaDebugger.Port, assignRandomHostPort: true)
            .WithEnvironment("JVM_OPTS", string.Join(' ', [jvmOptions, JavaDebugger.JvmArgument, .. sessionServer.JvmArguments]));
    }

    // From Minecraft 1.13 the image writes the game mode and the difficulty as names. Servers read names only from 1.14. So a 1.13
    // server falls back to survival and easy unless it gets the numbers.
    protected static ContainerBuilder WithCreativePeaceful(ContainerBuilder builder, ReleaseVersion release)
    {
        return release is { Major: 1, Minor: 13 }
            ? builder.WithEnvironment("CUSTOM_SERVER_PROPERTIES", "gamemode=1\ndifficulty=0")
            : builder.WithEnvironment("DIFFICULTY", "peaceful").WithEnvironment("MODE", "creative");
    }

    // A server logs that it is done before it can answer status requests. Until then it closes each status request, including those of
    // the proxy in front of it. Paper for Minecraft 1.13 instead fails to build the answer and disconnects with a NullPointerException.
    private static async Task WaitForStatusAsync(IContainer container, ReleaseVersion release, CancellationToken cancellationToken)
    {
        var port = container.GetMappedPublicPort(containerPort: 25565);
        var protocolVersion = ProtocolVersion.Range().First(protocolVersion => protocolVersion.Releases.Contains(release));

        while (!await IsStatusAnsweredAsync(port, protocolVersion, cancellationToken))
            await Task.Delay(StatusPollInterval, cancellationToken);
    }

    // Starting a server waits until it logs that it is ready. The image lets it do that only after every download. So this method
    // watches for a stalled download while it waits.
    private static async Task StartWatchingDownloadsAsync(IContainer container, CancellationToken cancellationToken)
    {
        using var startCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var start = container.StartAsync(startCancellation.Token);

        try
        {
            while (await Task.WhenAny(start, Task.Delay(StallCheckInterval, cancellationToken)) != start)
            {
                if (container.State is TestcontainersStates.Running)
                    await ThrowIfDownloadStalledAsync(container, cancellationToken);
            }
        }
        catch
        {
            await startCancellation.CancelAsync();
            await start.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw;
        }

        await start;
    }

    // A download that the image makes while the server starts can stop without failing. One from Forge's Maven did that for a whole
    // start. Starting again downloads it from the beginning.
    private static async Task ThrowIfDownloadStalledAsync(IContainer container, CancellationToken cancellationToken)
    {
        if ((await container.ReadLogsAsync(DateTime.UtcNow - StalledDownloadTimeout, cancellationToken)).Any())
            return;

        if ((await container.ReadLogsAsync(container.StartedTime, cancellationToken)).LastOrDefault() is { } line && line.Contains("Downloading", StringComparison.Ordinal))
            throw new StalledDownloadException($"The server made no progress for {StalledDownloadTimeout.TotalMinutes:0} minutes after: {line}");
    }

    private static async Task<bool> IsStatusAnsweredAsync(int port, ProtocolVersion protocolVersion, CancellationToken cancellationToken)
    {
        try
        {
            await ServerStatus.RequestAsync(port, protocolVersion, cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is IOException or SocketException or IntegrationTestException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    // Java keeps a number in whole 32-bit words, while a key takes its numbers without leading zeros, or at the length its size sets.
    private static byte[] Fit(byte[] number, int? length = null)
    {
        var digits = number.AsSpan().TrimStart((byte)0);
        var fitted = new byte[length ?? digits.Length];

        digits.CopyTo(fitted.AsSpan(fitted.Length - digits.Length));
        return fitted;
    }

    private static bool IsTransientStartupFailure(Exception exception)
    {
        return exception switch
        {
            ContainerNotRunningException => Array.Exists(TransientStartupFailureMarkers, marker => exception.ToString().Contains(marker, StringComparison.OrdinalIgnoreCase)),

            // An image pull that a registry failed, such as with a 502, leaves no image to create the container from.
            DockerImageNotFoundException => true,
            StalledDownloadException => true,
            _ => false
        };
    }

    private static async Task<string> TryReadLastLogsAsync(IContainer container)
    {
        try
        {
            var logs = await container.ReadLogsAsync(since: default, CancellationToken.None);
            return string.Join('\n', logs.TakeLast(StartupFailureLogLines));
        }
        catch (Exception exception)
        {
            return $"(the logs couldn't be read: {exception.Message})";
        }
    }

    // A server that hangs while it starts logs nothing more. When Java gets SIGQUIT, it prints where each of its threads is. The dump
    // is written to the test output only once, because every test of a collection whose servers failed to start repeats the same failure.
    private static async Task TryDumpThreadsAsync(IContainer container, string serverDescription)
    {
        try
        {
            var dumpedSince = DateTime.UtcNow;
            await container.ExecAsync(["pkill", "-QUIT", "-x", "java"], CancellationToken.None);
            await Task.Delay(TimeSpan.FromSeconds(2));
            var dump = await container.ReadLogsAsync(dumpedSince, CancellationToken.None);
            Console.WriteLine($"[Void.EndToEnd.Tests] Threads of the {serverDescription} that didn't start in time:\n{string.Join('\n', dump)}");
        }
        catch (Exception exception)
        {
            Console.WriteLine($"[Void.EndToEnd.Tests] The threads of the {serverDescription} that didn't start in time couldn't be dumped: {exception.Message}");
        }
    }

    private static async Task DisposeFailedContainerAsync(IContainer container, string serverDescription)
    {
        try
        {
            await container.DisposeAsync();
        }
        catch (Exception exception)
        {
            Console.WriteLine($"[Void.EndToEnd.Tests] Disposing a failed {serverDescription} container also failed: {exception.Message}");
        }
    }

    private sealed class StalledDownloadException(string message) : Exception(message);
}
