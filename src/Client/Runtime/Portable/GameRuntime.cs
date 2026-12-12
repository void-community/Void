using System.Diagnostics;

using Void.Client.Models;

using File = System.IO.File;

namespace Void.Client;

internal sealed partial class GameRuntime
{
    private async Task<RunningGame> LaunchPortableAsync(string portableMinecraftVersion,
        string? minecraftVersion,
        IReadOnlyList<string> arguments,
        int? memoryMb,
        CancellationToken cancellationToken)
    {
        string minecraftDirectory = GetGameDirectory();

        var armLaunchOptions = await PrepareMinecraftAsync(() => PrepareArmLaunchOptionsAsync(minecraftDirectory,
                minecraftVersion ?? GetMinecraftVersionFromPortableVersion(portableMinecraftVersion),
                cancellationToken),
            cancellationToken).ConfigureAwait(continueOnCapturedContext: false);

        string installedVersion = await PreparePortableMinecraftClientAsync(minecraftDirectory,
            portableMinecraftVersion,
            armLaunchOptions,
            cancellationToken).ConfigureAwait(continueOnCapturedContext: false);

        // The installed build starts as is, so a mod loader build released after the dry run can't replace it.
        return await LaunchGameAsync(minecraftDirectory,
            minecraftDirectory,
            portableMinecraftVersion: $"mojang:{installedVersion}",
            armLaunchOptions,
            arguments,
            memoryMb,
            cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
    }

    private Process LaunchPortableMinecraftClient(string directory,
        string gameDirectory,
        string version,
        ArmLaunchOptions? armLaunchOptions,
        string?[]? portableMinecraftArguments = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        portableMinecraftArguments ??= [];

        string[] requestedPortableMinecraftArguments = [.. portableMinecraftArguments.OfType<string>()];

        var process = StartGameProcess(processStartInformation =>
        {
            processStartInformation.ArgumentList.Add(item: "--main-dir");
            processStartInformation.ArgumentList.Add(directory);
            processStartInformation.ArgumentList.Add(item: "start");
            processStartInformation.ArgumentList.Add(version);

            // The game runs there, and shares the versions, libraries and assets of the main directory.
            if (gameDirectory != directory)
            {
                processStartInformation.ArgumentList.Add(item: "--mc-dir");
                processStartInformation.ArgumentList.Add(gameDirectory);
            }

            if (!HasPortableMinecraftArgument(requestedPortableMinecraftArguments, argumentName: "--resolution"))
            {
                processStartInformation.ArgumentList.Add(item: "--resolution");
                processStartInformation.ArgumentList.Add(DisplayScreenResolution);
            }

            foreach (string argument in CreateArmPortableMinecraftArguments(armLaunchOptions,
                requestedPortableMinecraftArguments,
                isLaunch: true))
                processStartInformation.ArgumentList.Add(argument);

            foreach (string? argument in requestedPortableMinecraftArguments)
                processStartInformation.ArgumentList.Add(argument);
        },
            gameDirectory);

        return process;
    }

    /// <returns>The id of the installed version.</returns>
    private async Task<string> PreparePortableMinecraftClientAsync(string minecraftDirectory,
        string portableMinecraftVersion,
        ArmLaunchOptions? armLaunchOptions,
        CancellationToken cancellationToken)
    {
        string optionsPath = Path.Combine(minecraftDirectory, path2: "options.txt");

        GC.KeepAlive(Directory.CreateDirectory(Path.Combine(minecraftDirectory, path2: "mods")));

        if (!File.Exists(optionsPath) || new FileInfo(optionsPath).Length == 0)
            File.Copy(PortableMinecraftOptionsPath, optionsPath, overwrite: true);

        var installation = await RunPortableMinecraftDryRunAsync(minecraftDirectory,
            portableMinecraftVersion,
            armLaunchOptions,
            cancellationToken).ConfigureAwait(continueOnCapturedContext: false);

        await RunPreparationScriptsAsync(PortableMinecraftPreparationDirectory,
            minecraftDirectory,
            portableMinecraftVersion,
            installation.MinecraftVersion,
            cancellationToken).ConfigureAwait(continueOnCapturedContext: false);

        await ApplyPatchDefinitionsAsync(minecraftDirectory, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);

        return installation.Version;
    }

    /// <summary>
    /// Downloads and installs Minecraft and its mod loader without starting them, retrying through the dry-run script, so the launch itself
    /// downloads nothing that could fail.
    /// </summary>
    /// <returns>What PortableMC installed, which starts as the same build without resolving the version again.</returns>
    private async Task<PortableMinecraftInstallation> RunPortableMinecraftDryRunAsync(string minecraftDirectory,
        string portableMinecraftVersion,
        ArmLaunchOptions? armLaunchOptions,
        CancellationToken cancellationToken)
    {
        List<string> portableMinecraftArguments = [portableMinecraftVersion, "--demo", "--main-dir", minecraftDirectory, "--output", "machine"];

        portableMinecraftArguments.AddRange(CreateArmPortableMinecraftArguments(armLaunchOptions,
            requestedArguments: [],
            isLaunch: false));

        ProcessTextResult preparationResult;

        try
        {
            preparationResult = await RunProcessTextAsync(CreateProcessStartInformation(PortableMinecraftDryRunPath, portableMinecraftArguments),
                TimeSpan.FromMinutes(minutes: 5),
                cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
        }
        catch (TimeoutException exception)
        {
            throw MinecraftPreparationFailure(message: $"Minecraft {portableMinecraftVersion} could not be prepared within 5 minutes", exception);
        }

        if (!string.IsNullOrWhiteSpace(preparationResult.StandardError))
            await Console.Error.WriteAsync(preparationResult.StandardError).ConfigureAwait(continueOnCapturedContext: false);

        List<string[]> outputFields = [.. preparationResult.StandardOutput
            .Split(separator: '\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(static line => line.TrimEnd(trimChar: '\r').Split(separator: '\t'))];

        if (preparationResult.ExitCode != 0)
        {
            // PortableMC reports what went wrong on its machine-readable output, while the script only counts the attempts on its errors.
            string[] errors = [
                .. outputFields.Where(static fields => fields[0].Contains(value: "error", StringComparison.Ordinal))
                    .Select(static fields => string.Join(separator: ' ', fields))
                    .Distinct()
                    .TakeLast(count: 3)
            ];

            string reason = errors.Length is 0 ? preparationResult.StandardError.Trim() : string.Join(separator: "; ", errors);

            throw MinecraftPreparationFailure(message: $"Minecraft {portableMinecraftVersion} could not be prepared (exit code {preparationResult.ExitCode}): {reason}");
        }

        return ParseLoadedHierarchy(outputFields)
            ?? throw MinecraftPreparationFailure(message: $"Minecraft {portableMinecraftVersion} was prepared without reporting its version");
    }
}
