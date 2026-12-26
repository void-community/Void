using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace Void.Unit.Tests.Client;

[Collection(typeof(WrittenScriptTestsCollection))]
public sealed class PortableMcDryRunTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("portablemc-dry-run");

    [Theory]
    [InlineData("3.4.3-mojang", "3.4.3")]
    [InlineData("3.4.1-mojang-2.15.0.3", "3.4.1")]
    [InlineData("3.3.1", "3.3.1")]
    [InlineData("3.2.2", "3.3.3")]
    public async Task FixesLwjglOnArm64WithARelease(string listedVersion, string expectedVersion)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "The dry-run script is a bash script for the Linux client image");

        // An ARM64 machine, a Maven Central that has ARM64 natives of every module but one, and a portablemc that says how it was started.
        // The game lists the core library in two versions, and needs the newer one.
        WriteCommand("uname", "echo aarch64");
        WriteCommand("curl", """case "$*" in *lwjgl-vulkan*) printf 404 ;; *) printf 200 ;; esac""");
        WriteCommand("portablemc", "echo \"portablemc $*\"");
        WriteMinecraftVersion("26.4", $$"""{ "libraries": [{ "name": "org.lwjgl:lwjgl:3.2.1" }, { "name": "org.lwjgl:lwjgl:{{listedVersion}}" }, { "name": "org.lwjgl:lwjgl-vulkan:{{listedVersion}}" }] }""");

        ProcessStartInfo startInformation = new(fileName: "bash") { RedirectStandardOutput = true };
        startInformation.Environment["PATH"] = $"{_directory.FullName}{Path.PathSeparator}{Environment.GetEnvironmentVariable("PATH")}";

        foreach (string argument in new[] { ClientScript.Find("portablemc-dry-run-with-retries"), "mojang:26.4", "--main-dir", _directory.FullName })
            startInformation.ArgumentList.Add(argument);

        using var process = Process.Start(startInformation) ?? throw new InvalidOperationException("bash could not be started");
        string output = await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, process.ExitCode);
        Assert.Contains($"portablemc start --dry mojang:26.4 --main-dir {_directory.FullName} --fix-lwjgl {expectedVersion} --exclude-lib org.lwjgl:lwjgl-vulkan:*:natives-linux-arm64\n", output);
    }

    public void Dispose()
    {
        _directory.Delete(recursive: true);
    }

    private void WriteCommand(string name, string script)
    {
        string path = Path.Combine(_directory.FullName, name);
        File.WriteAllText(path, $"#!/usr/bin/env bash\n{script}\n");

        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private void WriteMinecraftVersion(string version, string metadata)
    {
        string directory = Path.Combine(_directory.FullName, "versions", version);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, $"{version}.json"), metadata);
    }
}
