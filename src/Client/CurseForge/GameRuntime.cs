using System.Collections.Concurrent;
using File = System.IO.File;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Void.Client;

internal sealed partial class GameRuntime
{
    /// <summary>
    /// Moves a modpack that an earlier client installed in the game directory itself into its own directory, so starting it again needs
    /// no download, and the other starts no longer load its files.
    /// </summary>
    internal static void MoveModpackIntoItsDirectory(string minecraftDirectory, string modpackDirectory)
    {
        bool installedInGameDirectory = File.Exists(Path.Combine(minecraftDirectory, CurseForgeMarkerFileName));

        if (!installedInGameDirectory || File.Exists(Path.Combine(modpackDirectory, CurseForgeMarkerFileName)))
            return;

        GC.KeepAlive(Directory.CreateDirectory(modpackDirectory));

        string overridesListPath = Path.Combine(minecraftDirectory, CurseForgeOverridesFileName);
        string directory = $"{Path.GetFullPath(minecraftDirectory)}{Path.DirectorySeparatorChar}";

        foreach (string folder in new[] { "mods", "resourcepacks", "shaderpacks" })
        {
            string source = Path.Combine(minecraftDirectory, folder);
            string target = Path.Combine(modpackDirectory, folder);

            if (Directory.Exists(source) && !Directory.Exists(target))
                Directory.Move(source, target);
        }

        // Override files at the top of the game directory stay, because options.txt there belongs to the consumer.
        foreach (string relativePath in File.Exists(overridesListPath) ? File.ReadAllLines(overridesListPath) : [])
        {
            string source = Path.GetFullPath(Path.Combine(directory, relativePath));
            string target = Path.Combine(modpackDirectory, relativePath);

            bool inSubdirectory = relativePath.Contains(value: '/', StringComparison.Ordinal)
                && source.StartsWith(directory, StringComparison.Ordinal);

            if (!inSubdirectory || !File.Exists(source) || File.Exists(target))
                continue;

            GC.KeepAlive(Directory.CreateDirectory(Path.GetDirectoryName(target) ?? modpackDirectory));
            File.Move(source, target);
        }

        // The marker moves last, so a move that stops part-way continues on the next start.
        foreach (string name in new[] { CurseForgeOverridesFileName, CurseForgeVersionFileName, CurseForgeMarkerFileName })
        {
            if (File.Exists(Path.Combine(minecraftDirectory, name)))
                File.Move(Path.Combine(minecraftDirectory, name), Path.Combine(modpackDirectory, name), overwrite: true);
        }
    }

    private static async Task<string> InstallModpack(HttpClient httpClient,
        string slug,
        int fileId,
        string apiKey,
        Uri apiBaseUri,
        int parallelDownloads,
        string minecraftDirectory,
        TimeSpan retryDelay,
        CancellationToken cancellationToken)
    {
        CurseForgeApiClient curseForgeClient = new(httpClient, apiBaseUri, apiKey, retryDelay);

        await Console.Error
            .WriteLineAsync(value: "Resolving CurseForge project")
            .ConfigureAwait(continueOnCapturedContext: false);

        var searchResult = await curseForgeClient.SearchModsAsync(MinecraftGameId, slug, cancellationToken)
            .ConfigureAwait(continueOnCapturedContext: false);

        cancellationToken.ThrowIfCancellationRequested();

        var project = searchResult.FirstOrDefault(modpack => modpack.Slug == slug)
            ?? throw new InvalidOperationException(message: $"modpack not found: {slug}");

        await Console.Error
            .WriteLineAsync(value: "Downloading modpack archive")
            .ConfigureAwait(continueOnCapturedContext: false);

        var archiveFile = await curseForgeClient.GetModFileAsync(project.Id, fileId, cancellationToken)
            .ConfigureAwait(continueOnCapturedContext: false);

        var archiveDownloadUris = CreateCurseForgeDownloadUris(project.Id,
            archiveFile.Id,
            archiveFile.FileName,
            archiveFile.DownloadUrl);

        string archivePath = Path.Combine(Path.GetTempPath(),
            path2: $"void-curseforge-{project.Id}-{archiveFile.Id}-{Guid.NewGuid():N}.zip");

        var archiveDownload = await DownloadCurseForgeFileAsync(httpClient,
            archiveDownloadUris,
            GetCurseForgeSha1(archiveFile.Hashes),
            apiKey,
            archivePath,
            retryDelay,
            cancellationToken).ConfigureAwait(continueOnCapturedContext: false);

        if (!archiveDownload.Downloaded)
        {
            string failures = string.Join(separator: "; ", archiveDownload.Failures);

            throw CurseForgeInstallFailure(archiveDownload.Transient,
                message: $"Modpack archive {slug} file {fileId} could not be downloaded: {failures}");
        }

        await Console.Error.WriteLineAsync(value: "Reading modpack manifest").ConfigureAwait(continueOnCapturedContext: false);

        // The archive is removed from the temporary directory as soon as it is closed.
        using ZipArchive archive = new(new FileStream(archivePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete,
                bufferSize: 81920,
                FileOptions.DeleteOnClose),
            ZipArchiveMode.Read);

        var manifestEntry = archive.GetEntry(entryName: "manifest.json")
            ?? throw new InvalidOperationException(message: "manifest.json not found");

        using var manifestStream = await manifestEntry.OpenAsync(cancellationToken)
            .ConfigureAwait(continueOnCapturedContext: false);

        var manifest = await JsonSerializer.DeserializeAsync<CurseForgeManifest>(manifestStream, CurseForgeManifestJsonOptions, cancellationToken)
            .ConfigureAwait(continueOnCapturedContext: false)
            ?? throw new InvalidOperationException(message: "failed to deserialize manifest.json");

        cancellationToken.ThrowIfCancellationRequested();

        string overridesFolder = manifest.Overrides ?? "overrides";
        List<ModpackOverride> overrides = [];

        foreach (var entry in archive.Entries)
        {
            bool entryIsOverride = entry.FullName.StartsWith(overridesFolder + "/", StringComparison.Ordinal)
                && entry.FullName.Length > overridesFolder.Length + 1;

            if (!entryIsOverride)
                continue;

            string relativePath = entry.FullName[(overridesFolder.Length + 1)..];
            string targetPath = Path.GetFullPath(Path.Combine(minecraftDirectory, relativePath));

            bool targetWithinMinecraftDirectory = targetPath.StartsWith(Path.GetFullPath(minecraftDirectory) + Path.DirectorySeparatorChar
                .ToString(),
                StringComparison.Ordinal);

            if (!targetWithinMinecraftDirectory)
                throw new InvalidDataException(message: $"Modpack override escapes the Minecraft directory: {entry.FullName}");

            // What the game wrote for the modpack's author would look like what it writes here.
            if (relativePath.Split(separator: '/')[0] is "logs" or "debug" or "crash-reports")
                continue;

            overrides.Add(new ModpackOverride(entry, relativePath, targetPath));
        }

        List<CurseForgeFile> allFileMetadata = [];

        if (manifest.Files is { Count: > 0 })
        {
            List<int> requiredFileIds = [];

            foreach (var file in manifest.Files)
            {
                if (file.Required is false)
                    continue;

                int? resolvedFileId = file.FileId;

                if (resolvedFileId is > 0)
                    requiredFileIds.Add(resolvedFileId.Value);
            }

            if (requiredFileIds.Count > 0)
            {
                await Console.Error
                    .WriteLineAsync(value: $"Resolving {requiredFileIds.Count} CurseForge files")
                    .ConfigureAwait(continueOnCapturedContext: false);
            }

            for (int batchStart = 0; batchStart < requiredFileIds.Count; batchStart += CurseForgeFilesBatchSize)
            {
                cancellationToken.ThrowIfCancellationRequested();

                List<int> batch = [.. requiredFileIds.Skip(batchStart).Take(CurseForgeFilesBatchSize)];

                var files = await curseForgeClient.GetFilesAsync(batch, cancellationToken)
                    .ConfigureAwait(continueOnCapturedContext: false);

                allFileMetadata.AddRange(files);
            }
        }

        foreach (var fileMeta in allFileMetadata)
            Validate(fileMeta.FileName, fileMeta.ModId, fileMeta.Id);

        // Nothing in the game directory changed so far, so a failure above leaves the installed modpack startable. From here on, a failed
        // or stopped install must not pass as any modpack, until the caller writes the marker of this one.
        File.Delete(Path.Combine(minecraftDirectory, CurseForgeMarkerFileName));
        File.Delete(Path.Combine(minecraftDirectory, CurseForgeVersionFileName));

        // The list is written before the overrides are extracted, so the next install also removes what a failed one extracted.
        string overridesListPath = Path.Combine(minecraftDirectory, CurseForgeOverridesFileName);

        List<string> overrideFiles = [.. overrides.Where(static item => !item.Entry.FullName.EndsWith(value: '/'))
            .Select(static item => item.RelativePath)];

        string[] previousOverrideFiles = File.Exists(overridesListPath)
            ? await File.ReadAllLinesAsync(overridesListPath, cancellationToken)
                .ConfigureAwait(continueOnCapturedContext: false)
            : [];

        RemoveStaleOverrides(minecraftDirectory, previousOverrideFiles, overrideFiles);

        await File.WriteAllLinesAsync(overridesListPath, overrideFiles, cancellationToken)
            .ConfigureAwait(continueOnCapturedContext: false);

        PruneModpackFiles(minecraftDirectory,
            allFileMetadata.Select(fileMeta => Path.Combine(DetermineTargetDirectory(fileMeta.FileName, minecraftDirectory), fileMeta.FileName))
                .ToHashSet(StringComparer.Ordinal));

        await Console.Error
            .WriteLineAsync(value: $"Prepared Minecraft directory: {minecraftDirectory}")
            .ConfigureAwait(continueOnCapturedContext: false);

        if (allFileMetadata.Count > 0)
        {
            int totalFileCount = allFileMetadata.Count;
            int downloadIndex = 0;
            ConcurrentDictionary<int, (string Description, bool Transient)> missingFiles = [];

            ParallelOptions parallelOptions = new()
            {
                MaxDegreeOfParallelism = parallelDownloads,
                CancellationToken = cancellationToken
            };

            await Console.Error
                .WriteLineAsync(value: $"Downloading {totalFileCount} CurseForge files, {parallelDownloads} at a time")
                .ConfigureAwait(continueOnCapturedContext: false);

            // Most of a file's download time is request latency, so a few downloads in flight finish a large pack much sooner.
            await Parallel
                .ForEachAsync(allFileMetadata.Index(),
                    parallelOptions,
                    async (entry, downloadCancellationToken) =>
                    {
                        var (position, fileMeta) = entry;

                        int fileNumber = Interlocked.Increment(ref downloadIndex);
                        string destinationPath = Path.Combine(DetermineTargetDirectory(fileMeta.FileName, minecraftDirectory), fileMeta.FileName);
                        string? expectedSha1 = GetCurseForgeSha1(fileMeta.Hashes);

                        // An earlier install, of this modpack or another one, may have left the same file.
                        bool installed = await IsInstalledFileAsync(destinationPath, expectedSha1, downloadCancellationToken).ConfigureAwait(continueOnCapturedContext: false);

                        if (installed)
                        {
                            await Console.Error
                                .WriteLineAsync(value: $"[{fileNumber}/{totalFileCount}] Already exists: {fileMeta.FileName}")
                                .ConfigureAwait(continueOnCapturedContext: false);

                            return;
                        }

                        await Console.Error
                            .WriteLineAsync(value: $"[{fileNumber}/{totalFileCount}] Downloading: {fileMeta.FileName}")
                            .ConfigureAwait(continueOnCapturedContext: false);

                        var fileDownloadUris = CreateCurseForgeDownloadUris(fileMeta.ModId,
                            fileMeta.Id,
                            fileMeta.FileName,
                            fileMeta.DownloadUrl);

                        var fileDownload = await DownloadCurseForgeFileAsync(httpClient,
                            fileDownloadUris,
                            expectedSha1,
                            apiKey,
                            destinationPath,
                            retryDelay,
                            downloadCancellationToken).ConfigureAwait(continueOnCapturedContext: false);

                        if (fileDownload.Downloaded)
                            return;

                        string missingFile = $"{fileMeta.FileName} (mod {fileMeta.ModId}, file {fileMeta.Id})";

                        missingFiles[position] = (missingFile, fileDownload.Transient);

                        await Console.Error
                            .WriteLineAsync(value: $"[{fileNumber}/{totalFileCount}] Could not download {missingFile}: {string.Join(separator: "; ", fileDownload.Failures)}")
                            .ConfigureAwait(continueOnCapturedContext: false);
                    })
                .ConfigureAwait(continueOnCapturedContext: false);

            if (!missingFiles.IsEmpty)
            {
                var missingFilesInManifestOrder = missingFiles.OrderBy(static missingFile => missingFile.Key)
                    .Select(static missingFile => missingFile.Value.Description);

                // One file that can't be downloaded at all makes the modpack uninstallable, however often it's started again.
                throw CurseForgeInstallFailure(missingFiles.Values.All(static missingFile => missingFile.Transient),
                    message: $"{missingFiles.Count} CurseForge files could not be downloaded: {string.Join(separator: ", ", missingFilesInManifestOrder)}");
            }
        }
        else
        {
            await Console.Error
                .WriteLineAsync(value: "No CurseForge files to download")
                .ConfigureAwait(continueOnCapturedContext: false);
        }

        // Overrides come last, so one that has the name of a downloaded file replaces it.
        if (overrides.Count > 0)
        {
            await Console.Error
                .WriteLineAsync(value: "Installing modpack overrides")
                .ConfigureAwait(continueOnCapturedContext: false);

            foreach (var modpackOverride in overrides)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (modpackOverride.Entry.FullName.EndsWith(value: '/'))
                {
                    var targetDirectoryInformation = Directory.CreateDirectory(modpackOverride.TargetPath);

                    continue;
                }

                var parentDirectoryInformation = Directory.CreateDirectory(Path.GetDirectoryName(modpackOverride.TargetPath) ?? minecraftDirectory);

                using var sourceStream = await modpackOverride.Entry
                    .OpenAsync(cancellationToken)
                    .ConfigureAwait(continueOnCapturedContext: false);

                using var targetStream = File.Create(modpackOverride.TargetPath);

                await sourceStream.CopyToAsync(targetStream, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
            }
        }

        await Console.Error
            .WriteLineAsync(value: "Resolving PortableMC version")
            .ConfigureAwait(continueOnCapturedContext: false);

        string minecraftVersion = manifest.Minecraft?.Version
            ?? throw new InvalidOperationException(message: "minecraft.version missing");

        string portablemcVersion = $"mojang:{minecraftVersion}";

        if (manifest.Minecraft.ModLoaders is not null)
        {
            foreach (var loader in manifest.Minecraft.ModLoaders)
            {
                if (loader.Primary != true)
                    continue;

                // CurseForge names a loader build as its loader and build, such as forge-47.4.0.
                string loaderId = loader.Id ?? "";
                string[] loaderParts = loaderId.Split(separator: '-', count: 2);
                string loaderVersion = loaderParts.Length > 1 ? loaderParts[1] : "";

                portablemcVersion = loaderParts[0] switch
                {
                    "neoforge" => $"neoforge::{loaderVersion}",
                    "forge" or "fabric" or "quilt" => CreatePortableMinecraftVersion(loaderParts[0],
                        minecraftVersion,
                        loaderVersion),
                    _ => throw new InvalidOperationException(message: $"Unsupported mod loader for CurseForge modpack '{slug}' (file id: {fileId}): {loaderId}")
                };

                break;
            }
        }

        return portablemcVersion;
    }

    private readonly record struct ModpackOverride(ZipArchiveEntry Entry, string RelativePath, string TargetPath);

    internal sealed record CurseForgeFileHash([property: JsonPropertyName("value")] string? Value, [property: JsonPropertyName("algo")] int Algo);

    private sealed class CurseForgeApiClient(HttpClient httpClient, Uri baseUri, string apiKey, TimeSpan retryDelay)
    {
        private readonly string _apiKey = apiKey;
        private readonly Uri _baseUri = baseUri;
        private readonly HttpClient _httpClient = httpClient;

        // How responses are read, and how long a retry waits.
        private readonly JsonSerializerOptions _javaScriptObjectNotationOptions = new(JsonSerializerDefaults.Web);
        private readonly TimeSpan _retryDelay = retryDelay;

        public async Task<List<CurseForgeFile>> GetFilesAsync(List<int> fileIds, CancellationToken cancellationToken)
        {
            var response = await PostAsync<CurseForgeApiListResponse<CurseForgeFile>>(relativeUrl: "v1/mods/files",
                new CurseForgeFilesRequest(fileIds),
                cancellationToken).ConfigureAwait(continueOnCapturedContext: false);

            return response.Data ?? [];
        }

        public async Task<CurseForgeFile> GetModFileAsync(int modId, int fileId, CancellationToken cancellationToken)
        {
            var response = await GetAsync<CurseForgeApiResponse<CurseForgeFile>>(relativeUrl: $"v1/mods/{modId}/files/{fileId}", cancellationToken).ConfigureAwait(continueOnCapturedContext: false);

            return response.Data
                ?? throw new InvalidOperationException(message: $"CurseForge file not found: mod {modId}, file {fileId}");
        }

        public async Task<List<CurseForgeProject>> SearchModsAsync(int gameId, string slug, CancellationToken cancellationToken)
        {
            string slugQuery = Uri.EscapeDataString(slug);

            var response = await GetAsync<CurseForgeApiListResponse<CurseForgeProject>>(relativeUrl: $"v1/mods/search?gameId={gameId}&slug={slugQuery}", cancellationToken).ConfigureAwait(continueOnCapturedContext: false);

            return response.Data ?? [];
        }

        private async Task<TResponse> GetAsync<TResponse>(string relativeUrl, CancellationToken cancellationToken)
        {
            return await SendAsync<TResponse>(() => new HttpRequestMessage(HttpMethod.Get, new Uri(_baseUri, relativeUrl)), cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
        }

        private async Task<TResponse> PostAsync<TResponse>(string relativeUrl, CurseForgeFilesRequest body, CancellationToken cancellationToken)
        {
            return await SendAsync<TResponse>(() => new HttpRequestMessage(HttpMethod.Post, new Uri(_baseUri, relativeUrl))
            {
                Content = JsonContent.Create(body, options: _javaScriptObjectNotationOptions)
            },
                cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
        }

        /// <summary>
        /// Sends a request until CurseForge answers it, retrying network errors, timeouts, rate limits and server errors. A sent request
        /// can't be sent again, so each attempt creates its own. Responses are read in full, so a connection lost mid-answer is retried too.
        /// </summary>
        private async Task<TResponse> SendAsync<TResponse>(Func<HttpRequestMessage> createRequest, CancellationToken cancellationToken)
        {
            for (int attempt = 1; attempt <= UpstreamRequestAttempts; attempt++)
            {
                using var request = createRequest();

                request.Headers.Add(name: "x-api-key", _apiKey);

                string failure;
                bool transient;

                try
                {
                    using var response = await _httpClient.SendAsync(request, cancellationToken)
                        .ConfigureAwait(continueOnCapturedContext: false);

                    if (response.IsSuccessStatusCode)
                    {
                        return await response.Content
                            .ReadFromJsonAsync<TResponse>(_javaScriptObjectNotationOptions, cancellationToken)
                            .ConfigureAwait(continueOnCapturedContext: false)
                            ?? throw new InvalidOperationException(message: "CurseForge API returned an empty response");
                    }

                    failure = $"{(int)response.StatusCode} {response.ReasonPhrase}";
                    transient = IsTransientStatus(response.StatusCode);
                }
                catch (HttpRequestException exception)
                {
                    failure = exception.Message;
                    transient = true;
                }
                catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
                {
                    failure = $"timed out: {exception.Message}";
                    transient = true;
                }

                string requestDescription = $"CurseForge {request.Method} {request.RequestUri?.PathAndQuery}";

                if (!transient || attempt == UpstreamRequestAttempts)
                {
                    throw CurseForgeInstallFailure(transient,
                        message: $"{requestDescription} failed after {attempt} attempt(s): {failure}");
                }

                await Console.Error
                    .WriteLineAsync(value: $"{requestDescription} failed on attempt {attempt}/{UpstreamRequestAttempts}: {failure}")
                    .ConfigureAwait(continueOnCapturedContext: false);

                await Task.Delay(_retryDelay * attempt, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
            }

            throw new InvalidOperationException(message: "CurseForge request attempts were exhausted");
        }
    }

    private record CurseForgeApiListResponse<TResponse>(List<TResponse>? Data);

    private record CurseForgeApiResponse<TResponse>(TResponse? Data);

    private record CurseForgeFile([property: JsonPropertyName("id")] int Id,
        [property: JsonPropertyName("modId")] int ModId,
        string FileName,
        [property: JsonPropertyName("downloadUrl")] string? DownloadUrl,
        [property: JsonPropertyName("hashes")] List<CurseForgeFileHash>? Hashes);

    private record CurseForgeFilesRequest([property: JsonPropertyName("fileIds")] List<int> FileIds);

    private record CurseForgeManifest(CurseForgeMinecraft? Minecraft, string? Overrides, List<CurseForgeManifestFile>? Files);

    private record CurseForgeManifestFile([property: JsonPropertyName("fileID")] int? FileId, bool? Required);

    private record CurseForgeMinecraft(string? Version, List<CurseForgeModLoader>? ModLoaders);

    private record CurseForgeModLoader([property: JsonPropertyName("id")] string? Id, bool? Primary);

    private record CurseForgeProject([property: JsonPropertyName("id")] int Id, string? Slug);
}
