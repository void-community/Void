using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Void.Proxy;
using Void.Proxy.Api.Plugins;
using Xunit;

namespace Void.Unit.Tests.Plugins;

/// <summary>What the option --plugin can load.</summary>
public class PluginPathTests
{
    [Fact]
    public async Task PluginsLoadFromFilesAndFoldersByAnyPath()
    {
        string[] names = ["AbsoluteFile", "AbsoluteFolder", "FileUrl", "RelativeFile", "RelativeFolder"];

        var workingDirectory = Directory.CreateTempSubdirectory();
        var unlisted = workingDirectory.CreateSubdirectory("Unlisted");

        // Windows has no such mode, and root can list every folder
        var canForbidListing = !OperatingSystem.IsWindows() && !Environment.IsPrivilegedProcess;

        if (!OperatingSystem.IsWindows())
            unlisted.UnixFileMode = UnixFileMode.None;

        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await using var log = new StringWriter();

        try
        {
            // Each one lies in a folder of its own, which has its name
            foreach (var name in names)
                WritePlugin(workingDirectory.CreateSubdirectory(name), name);

            string[] paths =
            [
                Path.Combine(workingDirectory.FullName, "AbsoluteFile", "AbsoluteFile.dll"),
                (OperatingSystem.IsWindows() ? "" : "/") + Path.Combine(workingDirectory.FullName, "AbsoluteFolder"), // Outside Windows, two slashes are one
                new Uri(Path.Combine(workingDirectory.FullName, "FileUrl", "FileUrl.dll")).AbsoluteUri,
                Path.Combine("RelativeFile", "RelativeFile.dll"),
                "RelativeFolder",
                "Unlisted",
                "Missing.dll",
                "MissingFolder" + Path.DirectorySeparatorChar,
                "http://127.0.0.1:1/Remote.dll"
            ];

            // Nothing can open it now. The other plugin in its folder still has to load.
            await using var unreadable = new FileStream(Path.Combine(workingDirectory.FullName, "AbsoluteFolder", "Unreadable.dll"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);

            var proxy = await VoidEntryPoint.RunAsync(new VoidEntryPoint.RunOptions
            {
                Arguments = ["--port", "0", "--ignore-file-servers", .. paths.SelectMany(path => new[] { "--plugin", path })],
                LogWriter = TextWriter.Synchronized(log),
                WorkingDirectory = workingDirectory.FullName
            }, stopping.Token);

            var loaded = proxy.Services.GetRequiredService<IPluginService>().All.OfType<TestPlugin>().Select(plugin => plugin.Name).Order().ToArray();

            await stopping.CancelAsync();
            await proxy.CompletionTask;

            Assert.Equal(names, loaded);

            Assert.All(["Missing.dll", "MissingFolder", "Unreadable.dll"], name => Assert.Contains($"Local plugin {name} couldn't be loaded", log.ToString()));
            Assert.Contains("Remote plugin", log.ToString());

            if (canForbidListing)
                Assert.Contains($"Plugins in {unlisted.FullName} couldn't be loaded", log.ToString());
        }
        finally
        {
            if (!OperatingSystem.IsWindows())
                unlisted.UnixFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

            workingDirectory.Delete(recursive: true);
        }
    }

    private static void WritePlugin(DirectoryInfo directory, string name)
    {
        var assembly = new PersistedAssemblyBuilder(new AssemblyName(name), typeof(object).Assembly);
        assembly.DefineDynamicModule(name).DefineType(name, TypeAttributes.Public, typeof(TestPlugin)).CreateType();
        assembly.Save(Path.Combine(directory.FullName, $"{name}.dll"));
    }

    // The plugins in the files derive from this one
    public abstract class TestPlugin : IPlugin
    {
        public string Name => GetType().Name;
    }
}
