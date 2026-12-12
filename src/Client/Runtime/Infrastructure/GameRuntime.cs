using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

using Void.Client.Failures;
using Void.Client.Models;

using File = System.IO.File;

namespace Void.Client;

internal sealed partial class GameRuntime
{
    /// <summary>
    /// Connects to the agent's control port on the IPv4 loopback, falling back to the IPv6 loopback where the agent may be the only listener.
    /// </summary>
    internal static async Task<TcpClient> ConnectToAgentAsync(int port, CancellationToken cancellationToken)
    {
        TcpClient ipv4Client = new(AddressFamily.InterNetwork);

        try
        {
            await ipv4Client.ConnectAsync(IPAddress.Loopback, port, cancellationToken)
                .ConfigureAwait(continueOnCapturedContext: false);

            return ipv4Client;
        }
        catch (SocketException)
        {
            ipv4Client.Dispose();
        }
        catch
        {
            ipv4Client.Dispose();

            throw;
        }

        TcpClient ipv6Client = new(AddressFamily.InterNetworkV6);

        try
        {
            await ipv6Client.ConnectAsync(IPAddress.IPv6Loopback, port, cancellationToken)
                .ConfigureAwait(continueOnCapturedContext: false);

            return ipv6Client;
        }
        catch
        {
            ipv6Client.Dispose();

            throw;
        }
    }

    /// <summary>
    /// Copies <paramref name="source" /> to <paramref name="destination" /> and returns the SHA-1 of the copied bytes as hexadecimal.
    /// </summary>
    internal static async Task<string> CopyWithSha1Async(Stream source, Stream destination, CancellationToken cancellationToken)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);

        byte[] buffer = new byte[81920];

        int read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);

        while (read > 0)
        {
            hash.AppendData(buffer, offset: 0, read);

            await destination.WriteAsync(buffer.AsMemory(start: 0, read), cancellationToken)
                .ConfigureAwait(continueOnCapturedContext: false);

            read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>
    /// Lists where a CurseForge file can be downloaded: the API's download URL when the author allows third-party downloads,
    /// then CurseForge's CDN and website, which also serve files whose authors disallow API distribution.
    /// </summary>
    internal static IReadOnlyList<Uri> CreateCurseForgeDownloadUris(int modId, int fileId, string fileName, string? downloadUrl)
    {
        List<Uri> candidates = [];

        if (!string.IsNullOrWhiteSpace(downloadUrl))
        {
            string escapedDownloadUrl = downloadUrl.Replace(oldValue: "[", newValue: "%5B", StringComparison.Ordinal)
                .Replace(oldValue: "]", newValue: "%5D", StringComparison.Ordinal);

            if (Uri.TryCreate(escapedDownloadUrl, UriKind.Absolute, out var metadataUri))
                candidates.Add(metadataUri);
        }

        string fileIdText = fileId.ToString(CultureInfo.InvariantCulture);

        // The CDN stores files with ids of seven or more digits under the first four digits and the remaining digits.
        if (fileIdText.Length >= 7)
            candidates.Add(new Uri(uriString: $"{CurseForgeCdnUrl}/files/{fileIdText[..4]}/{fileIdText[4..]}/{Uri.EscapeDataString(fileName)}", UriKind.Absolute));

        candidates.Add(new Uri(string.Create(CultureInfo.InvariantCulture,
                handler: $"{CurseForgeWebsiteUrl}/api/v1/mods/{modId}/files/{fileId}/download"),
            UriKind.Absolute));

        return candidates;
    }

    /// <summary>
    /// Downloads the first candidate that answers successfully with content matching the published SHA-1 to <paramref name="destinationPath" />,
    /// recording why the others were skipped. Content streams through a temporary file next to the destination and only replaces it once its
    /// hash matches, so several large files can download at once without being held in memory, and nothing partial is left behind. Candidates
    /// that failed transiently are tried again a few times, while ones that refused the file or served other content are not.
    /// </summary>
    internal static async Task<CurseForgeDownloadResult> DownloadCurseForgeFileAsync(HttpClient httpClient,
        IReadOnlyList<Uri> candidates,
        string? expectedSha1,
        string apiKey,
        string destinationPath,
        TimeSpan retryDelay,
        CancellationToken cancellationToken)
    {
        CandidateFailure?[] failures = new CandidateFailure?[candidates.Count];
        List<int> pending = [.. Enumerable.Range(start: 0, candidates.Count)];
        string temporaryPath = $"{destinationPath}.{Guid.NewGuid():N}.download";

        try
        {
            for (int round = 1; round <= UpstreamRequestAttempts && pending.Count is not 0; round++)
            {
                if (round > 1)
                {
                    await Console.Error
                        .WriteLineAsync(value: $"Download of {Path.GetFileName(destinationPath)} failed transiently; attempt {round}/{UpstreamRequestAttempts}")
                        .ConfigureAwait(continueOnCapturedContext: false);

                    await Task.Delay(retryDelay * (round - 1), cancellationToken)
                        .ConfigureAwait(continueOnCapturedContext: false);
                }

                foreach (int index in pending)
                {
                    failures[index] = await TryDownloadCurseForgeCandidateAsync(httpClient,
                        candidates[index],
                        expectedSha1,
                        apiKey,
                        temporaryPath,
                        cancellationToken).ConfigureAwait(continueOnCapturedContext: false);

                    if (failures[index] is null)
                    {
                        File.Move(temporaryPath, destinationPath, overwrite: true);

                        return new CurseForgeDownloadResult(Downloaded: true, Describe(failures), Transient: false);
                    }
                }

                pending = [.. pending.Where(index => failures[index] is { Transient: true })];
            }

            bool transient = pending.Count is not 0;

            return new CurseForgeDownloadResult(Downloaded: false, Describe(failures), transient);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    /// <summary>
    /// Reads how many CurseForge files download at the same time, which defaults to 4 like itzg's CF_PARALLEL_DOWNLOADS.
    /// </summary>
    internal static int GetCurseForgeParallelDownloads(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
            return DefaultCurseForgeParallelDownloads;

        bool valid = int.TryParse(configured.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int parallelDownloads)
            && parallelDownloads > 0;

        return valid
            ? parallelDownloads
            : throw new InvalidOperationException(message: "CURSEFORGE_PARALLEL_DOWNLOADS must be a positive integer");
    }

    internal static string? GetCurseForgeSha1(IReadOnlyList<CurseForgeFileHash>? hashes)
    {
        return hashes?.FirstOrDefault(static hash => hash.Algo == CurseForgeSha1HashAlgorithm && !string.IsNullOrWhiteSpace(hash.Value))?.Value;
    }

    /// <summary>
    /// Checks a downloaded file's SHA-1 against CurseForge's published one. This is an integrity check, not a security boundary.
    /// </summary>
    internal static bool IsExpectedSha1(string actualSha1, string? expectedSha1)
    {
        return string.IsNullOrWhiteSpace(expectedSha1)
            || actualSha1.Equals(expectedSha1.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Tells whether a modpack file is already in place, which only its published SHA-1 can confirm.</summary>
    internal static async Task<bool> IsInstalledFileAsync(string path, string? expectedSha1, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(expectedSha1) || !File.Exists(path))
            return false;

        using var file = File.OpenRead(path);

        return IsExpectedSha1(await CopyWithSha1Async(file, Stream.Null, cancellationToken).ConfigureAwait(continueOnCapturedContext: false), expectedSha1);
    }

    /// <summary>Tells whether an upstream may answer differently later: it timed out, limited the rate, or failed itself.</summary>
    internal static bool IsTransientStatus(HttpStatusCode statusCode)
    {
        return statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)statusCode >= 500;
    }

    /// <summary>
    /// Tells whether a request failed because the upstream was unavailable, so trying again later may succeed: it didn't answer, timed out,
    /// lost the connection mid-answer, or answered with a <see cref="IsTransientStatus">transient status</see>.
    /// </summary>
    internal static bool IsUpstreamUnavailable(Exception exception, CancellationToken cancellationToken)
    {
        return exception switch
        {
            HttpRequestException { StatusCode: { } statusCode } => IsTransientStatus(statusCode),
            HttpRequestException => true,
            IOException readFailure => readFailure is HttpIOException || readFailure.InnerException is SocketException,
            TaskCanceledException => !cancellationToken.IsCancellationRequested,
            _ => false
        };
    }

    internal static async Task<string> PrepareCurseForgeAsync(HttpClient httpClient,
        string slug,
        int fileId,
        string curseForgeApiKey,
        Uri curseForgeApiBaseUri,
        int parallelDownloads,
        string minecraftDirectory,
        TimeSpan retryDelay,
        CancellationToken cancellationToken)
    {
        try
        {
            GC.KeepAlive(Directory.CreateDirectory(minecraftDirectory));

            string markerFile = Path.Combine(minecraftDirectory, CurseForgeMarkerFileName);
            string versionFile = Path.Combine(minecraftDirectory, CurseForgeVersionFileName);
            string marker = $"{slug} {fileId}";

            string savedMarker = File.Exists(markerFile)
                ? await File.ReadAllTextAsync(markerFile, cancellationToken).ConfigureAwait(continueOnCapturedContext: false)
                : "";

            string portablemcVersion;

            await Console.Error
                .WriteLineAsync(value: $"Starting CurseForge modpack '{slug}' file '{fileId}'")
                .ConfigureAwait(continueOnCapturedContext: false);

            if (savedMarker.Trim() == marker)
            {
                if (!File.Exists(versionFile))
                    throw new InvalidOperationException(message: $"PortableMC version cache file is missing: {versionFile}");

                string cachedVersion = await File.ReadAllTextAsync(versionFile, cancellationToken)
                    .ConfigureAwait(continueOnCapturedContext: false);

                portablemcVersion = cachedVersion.Trim();

                await Console.Error
                    .WriteLineAsync(value: $"Using existing installation in {minecraftDirectory}")
                    .ConfigureAwait(continueOnCapturedContext: false);
            }
            else
            {
                portablemcVersion = await InstallModpack(httpClient,
                    slug,
                    fileId,
                    curseForgeApiKey,
                    curseForgeApiBaseUri,
                    parallelDownloads,
                    minecraftDirectory,
                    retryDelay,
                    cancellationToken).ConfigureAwait(continueOnCapturedContext: false);

                await File.WriteAllTextAsync(versionFile, portablemcVersion, cancellationToken)
                    .ConfigureAwait(continueOnCapturedContext: false);

                await File.WriteAllTextAsync(markerFile, marker, cancellationToken)
                    .ConfigureAwait(continueOnCapturedContext: false);

                await Console.Error
                    .WriteLineAsync(value: "Installation marker updated")
                    .ConfigureAwait(continueOnCapturedContext: false);
            }

            return portablemcVersion;
        }
        catch (Exception exception) when (exception is not GameClientException && !cancellationToken.IsCancellationRequested)
        {
            // Such as an unknown modpack, a manifest the client can't use, or a disk error, none of which starting again would change.
            throw CurseForgeInstallFailure(unavailable: false, exception.Message, exception);
        }
    }

    /// <summary>
    /// Leaves only the given modpack files in the folders modpack files download to. Downloads only land at the top of those folders, and
    /// the overrides extracted afterwards bring back any subfolder the modpack has, so every subfolder goes as well.
    /// </summary>
    internal static void PruneModpackFiles(string minecraftDirectory, IReadOnlySet<string> keep)
    {
        foreach (string folder in new[] { "mods", "resourcepacks", "shaderpacks" })
        {
            var directory = Directory.CreateDirectory(Path.Combine(minecraftDirectory, folder));

            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                if (entry is DirectoryInfo)
                    Directory.Delete(entry.FullName, recursive: true);
                else if (!keep.Contains(entry.FullName))
                    entry.Delete();
            }
        }
    }

    /// <summary>
    /// Removes the override files of the previous modpack that the next one doesn't have, such as configs and scripts for mods it lacks.
    /// Files in the game directory itself stay, because <c>options.txt</c> there belongs to the consumer.
    /// </summary>
    internal static void RemoveStaleOverrides(string minecraftDirectory, IEnumerable<string> previous, IReadOnlyCollection<string> current)
    {
        string directory = $"{Path.GetFullPath(minecraftDirectory)}{Path.DirectorySeparatorChar}";
        HashSet<string> kept = new(current, StringComparer.Ordinal);

        foreach (string relativePath in previous)
        {
            string path = Path.GetFullPath(Path.Combine(directory, relativePath));

            bool inSubdirectory = relativePath.Contains(value: '/', StringComparison.Ordinal)
                && path.StartsWith(directory, StringComparison.Ordinal);

            if (inSubdirectory && !kept.Contains(relativePath))
                File.Delete(path);
        }
    }

    /// <summary>
    /// Runs every file in the image's preparation directory in name order once Minecraft and its mod loader are installed, so an image
    /// built on the client can add files for the exact Minecraft version. A script that fails fails the start, and the rest don't run.
    /// </summary>
    internal async Task RunPreparationScriptsAsync(string scriptsDirectory,
        string minecraftDirectory,
        string portableMinecraftVersion,
        string minecraftVersion,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(scriptsDirectory))
            return;

        // Scripts know the loaders by the names of their starts.
        string kind = portableMinecraftVersion.Split(separator: ':')[0];
        string loader = kind is "mojang" ? "vanilla" : kind;

        foreach (string scriptPath in Directory.EnumerateFiles(scriptsDirectory).Order(StringComparer.Ordinal))
        {
            string scriptName = Path.GetFileName(scriptPath);
            var startInformation = CreateProcessStartInformation(scriptPath, arguments: []);

            startInformation.Environment[key: "MINECRAFT_DIRECTORY"] = minecraftDirectory;
            startInformation.Environment[key: "MINECRAFT_LOADER"] = loader;
            startInformation.Environment[key: "MINECRAFT_VERSION"] = minecraftVersion;

            await Console.Error
                .WriteLineAsync(value: $"Running preparation script {scriptName} for {loader} Minecraft {minecraftVersion}")
                .ConfigureAwait(continueOnCapturedContext: false);

            ProcessTextResult script;

            try
            {
                script = await RunProcessTextAsync(startInformation, PreparationScriptTimeLimit, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
            }
            catch (TimeoutException exception)
            {
                throw MinecraftPreparationFailure(message: $"Preparation script {scriptName} didn't finish within {PreparationScriptTimeLimit.TotalMinutes:0} minutes", exception);
            }
            catch (Win32Exception exception)
            {
                throw MinecraftPreparationFailure(message: $"Preparation script {scriptName} couldn't run: {exception.Message}", exception);
            }

            await Console.Error
                .WriteAsync(script.StandardOutput + script.StandardError)
                .ConfigureAwait(continueOnCapturedContext: false);

            if (script.ExitCode is 0)
                continue;

            string output = string.IsNullOrWhiteSpace(script.StandardError) ? script.StandardOutput : script.StandardError;

            string[] lastLines = [.. output.Split(separator: '\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .TakeLast(count: 3)];

            string reason = lastLines.Length is 0 ? "it printed nothing" : string.Join(separator: "; ", lastLines);

            throw MinecraftPreparationFailure(message: $"Preparation script {scriptName} failed with exit code {script.ExitCode}: {reason}");
        }
    }

    /// <summary>Creates the failure of a CurseForge install, which is unavailable when starting later may succeed.</summary>
    private static GameClientException CurseForgeInstallFailure(bool unavailable, string message, Exception? innerException = null)
    {
        string code = unavailable ? "client.install.unavailable" : "client.install.failed";

        return new GameClientException(code, operation: "install", stage: "curseforge", message, innerException);
    }

    private static List<string> Describe(IEnumerable<CandidateFailure?> failures)
    {
        return [.. failures.OfType<CandidateFailure>().Select(static failure => failure.Message)];
    }

    /// <summary>
    /// Tells where a process that timed out waits in the kernel, and where every other process waits meanwhile, such as an X client that holds the
    /// X server the process waits for.
    /// </summary>
    private static async Task DescribeTimedOutAsync(Process process, string processName)
    {
        if (!OperatingSystem.IsLinux())
            return;

        List<string> processes = [];

        foreach (string directory in Directory.EnumerateDirectories(path: "/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out int processId))
                continue;

            try
            {
                string status = await File.ReadAllTextAsync(Path.Combine(directory, path2: "stat"))
                    .ConfigureAwait(continueOnCapturedContext: false);

                string waitChannel = await File.ReadAllTextAsync(Path.Combine(directory, path2: "wchan"))
                    .ConfigureAwait(continueOnCapturedContext: false);

                string rawCommandLine = await File.ReadAllTextAsync(Path.Combine(directory, path2: "cmdline"))
                    .ConfigureAwait(continueOnCapturedContext: false);

                string commandLine = rawCommandLine.Replace(oldChar: '\0', newChar: ' ').Trim();

                // The state follows the parenthesized command name, which may itself contain spaces and parentheses
                string state = status[(status.LastIndexOf(value: ')') + 2)..].Split(separator: ' ')[0];

                processes.Add(item: $"  {processId} {state} {(waitChannel is "" or "0" ? "-" : waitChannel)} {commandLine}");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
            {
                processes.Add(item: $"  {processId} unreadable: {exception.Message}");
            }
        }

        await Console.Error
            .WriteLineAsync(value: $"{processName} (process {process.Id}) timed out; processes and where they wait:\n{string.Join(separator: '\n', processes)}")
            .ConfigureAwait(continueOnCapturedContext: false);
    }

    private static bool IsProcessGroupRunning(int processGroupId)
    {
        foreach (string processDirectory in Directory.EnumerateDirectories(path: "/proc"))
        {
            try
            {
                string status = File.ReadAllText(Path.Combine(processDirectory, path2: "stat"));
                int commandEnd = status.LastIndexOf(value: ')');

                if (commandEnd < 0)
                    continue;

                string[] fields = status[(commandEnd + 1)..].Split(separator: ' ', StringSplitOptions.RemoveEmptyEntries);
                int candidateProcessGroupId = 0;

                bool candidateParsed = fields.Length > 2
                    && fields[0] is not "Z"
                    && int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out candidateProcessGroupId);

                if (candidateParsed && candidateProcessGroupId == processGroupId)
                    return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine(value: $"Process state changed during process-group inspection: {exception.Message}");
            }
        }

        return false;
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or Win32Exception)
        {
            Console.Error.WriteLine(value: $"Failed to kill process {process.ProcessName}: {exception}");
        }
    }

    private static GamePlayersException PlayersUnavailable(string message, string stage = "snapshot", Exception? innerException = null)
    {
        return new(StatusCodes.Status503ServiceUnavailable, code: "client.players.unavailable", stage, message, innerException);
    }

    private static async Task<ProcessBytesResult> RunProcessBytesAsync(ProcessStartInfo processStartInformation, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var process = Process.Start(processStartInformation)
            ?? throw new InvalidOperationException(message: $"failed to start {processStartInformation.FileName}");

        MemoryStream standardOutput = new();
        var standardOutputTask = process.StandardOutput.BaseStream.CopyToAsync(standardOutput, cancellationToken);
        var standardErrorTask = process.StandardError.ReadToEndAsync(cancellationToken);

        try
        {
            await WaitForProcessExitAsync(process, processStartInformation.FileName, timeout, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
            await standardOutputTask.ConfigureAwait(continueOnCapturedContext: false);

            return new ProcessBytesResult(process.ExitCode,
                standardOutput.ToArray(),
                await standardErrorTask.ConfigureAwait(continueOnCapturedContext: false));
        }
        finally
        {
            await standardOutputTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await ((Task)standardErrorTask).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await standardOutput.DisposeAsync().ConfigureAwait(continueOnCapturedContext: false);

            process.Dispose();
        }
    }

    private static async Task TryCancelAgentCommandAsync(GameTrackerConnection tracker, int port, string requestId)
    {
        try
        {
            using TcpClient client = await ConnectToAgentAsync(port, CancellationToken.None).ConfigureAwait(continueOnCapturedContext: false);

            using var stream = client.GetStream();

            using StreamWriter writer = new(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true)
            {
                AutoFlush = true
            };

            await writer.WriteLineAsync($"{tracker.Token}\tcancel\t{requestId}".AsMemory(), CancellationToken.None)
                .ConfigureAwait(continueOnCapturedContext: false);
        }
        catch (Exception exception) when (exception is IOException or SocketException or InvalidOperationException or ObjectDisposedException)
        {
            await Console.Error
                .WriteLineAsync(value: $"Minecraft agent command cancellation was unavailable: {exception.Message}")
                .ConfigureAwait(continueOnCapturedContext: false);
        }
    }

    /// <summary>
    /// Streams one candidate to <paramref name="temporaryPath" /> and checks it against the published SHA-1.
    /// </summary>
    /// <returns><see langword="null" /> when the file matches; otherwise, why the candidate was skipped and whether trying again may help.</returns>
    private static async Task<CandidateFailure?> TryDownloadCurseForgeCandidateAsync(HttpClient httpClient,
        Uri candidate,
        string? expectedSha1,
        string apiKey,
        string temporaryPath,
        CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, candidate);

        if (candidate.Host.EndsWith(value: "curseforge.com", StringComparison.OrdinalIgnoreCase))
            request.Headers.Add(name: "x-api-key", apiKey);

        try
        {
            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(continueOnCapturedContext: false);

            if (!response.IsSuccessStatusCode)
            {
                return new CandidateFailure(Message: $"{candidate.Host} returned {(int)response.StatusCode}",
                    IsTransientStatus(response.StatusCode));
            }

            string actualSha1;

            var source = await response.Content
                .ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(continueOnCapturedContext: false);

            await using (source.ConfigureAwait(continueOnCapturedContext: false))
            {
                FileStream target = new(temporaryPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 81920,
                    useAsync: true);

                await using (target.ConfigureAwait(continueOnCapturedContext: false))
                    actualSha1 = await CopyWithSha1Async(source, target, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
            }

            // The same edge cache usually answers again, so other content isn't worth another download.
            return IsExpectedSha1(actualSha1, expectedSha1)
                ? null
                : new CandidateFailure(Message: $"{candidate.Host} served content that does not match SHA-1 {expectedSha1}", Transient: false);
        }
        catch (HttpRequestException exception)
        {
            return new CandidateFailure(Message: $"{candidate.Host} failed: {exception.Message}", Transient: true);
        }
        catch (IOException exception) when (!cancellationToken.IsCancellationRequested)
        {
            // A connection lost mid-file may work next time, while writing the file, such as to a full disk, would fail again.
            return new CandidateFailure(Message: $"{candidate.Host} failed: {exception.Message}",
                IsUpstreamUnavailable(exception, cancellationToken));
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            return new CandidateFailure(Message: $"{candidate.Host} timed out: {exception.Message}", Transient: true);
        }
    }

    private static bool TryReadParentProcessId(string processDirectory, out int parentProcessId)
    {
        parentProcessId = 0;

        try
        {
            foreach (string line in File.ReadLines(Path.Combine(processDirectory, path2: "status")))
            {
                if (!line.StartsWith(value: "PPid:", StringComparison.Ordinal))
                    continue;

                return int.TryParse(line.AsSpan("PPid:".Length).Trim(),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out parentProcessId);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(value: $"Process ended before its parent id could be read: {exception.Message}");
        }

        return false;
    }

    private static void Validate(string fileName, int modId, int modFileId)
    {
        string safeName = Path.GetFileName(fileName);

        bool fileNameIsSafe = safeName == fileName
            && !string.IsNullOrEmpty(safeName)
            && safeName is not "." and not ".."
            && !safeName.Contains(value: '/', StringComparison.Ordinal)
            && !safeName.Contains(value: '\\', StringComparison.Ordinal)
            && !safeName.Any(char.IsControl);

        if (!fileNameIsSafe)
            throw new InvalidOperationException(message: $"Unexpected CurseForge file name '{fileName}' for mod id '{modId}' and file id '{modFileId}'");
    }

    private static void Validate(GamePlayer player)
    {
        bool positionIsFinite = double.IsFinite(player.Position.XCoordinate)
            && double.IsFinite(player.Position.YCoordinate)
            && double.IsFinite(player.Position.ZCoordinate);

        if (!positionIsFinite)
            throw PlayersUnavailable(message: "The Minecraft player tracker returned a non-finite player coordinate");

        ValidateRotation(player.Body, player.Head);
    }

    private static void Validate(RemoteGamePlayer player)
    {
        bool positionIsFinite = double.IsFinite(player.Position.XCoordinate)
            && double.IsFinite(player.Position.YCoordinate)
            && double.IsFinite(player.Position.ZCoordinate);

        if (!positionIsFinite)
            throw PlayersUnavailable(message: "The Minecraft player tracker returned a non-finite player coordinate");

        ValidateRotation(player.Body, player.Head);
    }

    private static void ValidateRotation(BodyRotation? body, HeadRotation? head)
    {
        if (body is null || head is null)
            throw PlayersUnavailable(message: "The Minecraft player tracker returned an incomplete player rotation");

        if (!double.IsFinite(body.Yaw) || !double.IsFinite(head.Yaw) || !double.IsFinite(head.Pitch))
            throw PlayersUnavailable(message: "The Minecraft player tracker returned a non-finite player rotation");
    }

    private static async Task WaitForKilledAsync(Process process)
    {
        var waitTask = process.WaitForExitAsync(CancellationToken.None);

        await waitTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private static async Task WaitForProcessExitAsync(Process process, string processName, TimeSpan timeout, CancellationToken cancellationToken, bool killOnTimeout = true)
    {
        using CancellationTokenSource timeoutSource = new(timeout);

        using CancellationTokenSource linkedCancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);

        try
        {
            await process.WaitForExitAsync(linkedCancellationTokenSource.Token).ConfigureAwait(continueOnCapturedContext: false);
        }
        catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            await DescribeTimedOutAsync(process, processName).ConfigureAwait(continueOnCapturedContext: false);

            if (killOnTimeout)
            {
                Kill(process);

                await WaitForKilledAsync(process).ConfigureAwait(continueOnCapturedContext: false);
            }

            throw new TimeoutException(message: $"{processName} timed out after {timeout.TotalSeconds:F1} seconds");
        }
        catch (OperationCanceledException)
        {
            Kill(process);

            await WaitForKilledAsync(process).ConfigureAwait(continueOnCapturedContext: false);

            throw;
        }
    }

    private static async Task WaitForProcessGroupExitAsync(int processGroupId, TimeSpan timeout, CancellationToken cancellationToken)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();

        while (IsProcessGroupRunning(processGroupId))
        {
            if (stopwatch.Elapsed >= timeout)
                throw new TimeoutException(message: $"Minecraft process group did not exit within {timeout.TotalSeconds:F1} seconds");

            await Task.Delay(millisecondsDelay: 50, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
        }
    }

    private readonly record struct CandidateFailure(string Message, bool Transient);

    /// <summary>
    /// Tells whether a file was downloaded, why candidates were skipped, and whether one still failed transiently at the end, so that
    /// downloading it again later may succeed.
    /// </summary>
    internal sealed record CurseForgeDownloadResult(bool Downloaded, IReadOnlyList<string> Failures, bool Transient);
}
