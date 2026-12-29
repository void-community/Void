using System;
using System.Threading;
using System.Threading.Tasks;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Images;
using Void.Minecraft;

namespace Void.EndToEnd.Tests.Infrastructure.Harness.Sides;

/// <summary>A server that vanilla clients play on: Paper's for a release Paper built, or vanilla Minecraft's for one Paper didn't.</summary>
public record PaperServer(IContainer Container, string LogFileName) : MinecraftServer(Container, LogFileName)
{
    /// <summary>What the image reports, before the server starts, for a release that Paper has no build for.</summary>
    public const string MissingBuildMessage = "Invalid parameter provided for 'install-paper' command";

    /// <summary>What Paper's early builds for Minecraft 1.12 report when they start, since they download Mojang's server from an address Mojang no longer serves.</summary>
    public const string UnusableBuildMessage = "Error downloading original jar";

    // Paper's own settings: a longer keep-alive, and Paper for Minecraft 1.17 refuses any Java but 16, which the image has no variant for,
    // while it runs on Java 17 too.
    private const string JvmOptions = "-Dpaper.playerconnection.keepalive=120 -DPaper.IgnoreJavaVersion=true";

    /// <param name="vanilla">Whether to start vanilla Minecraft's server rather than Paper's.</param>
    /// <param name="sessionServer">Where the server logs its players in while a test has it in online mode, or <see langword="null"/> for a server that stays in offline mode.</param>
    public static async Task<PaperServer> CreateAsync(ReleaseVersion release, bool vanilla, string logFileName, CancellationToken cancellationToken = default, int? maximumPlayers = null, SessionServer? sessionServer = null)
    {
        // The image has no Java 16 variant, and Java 17 runs those releases too.
        var javaMajorVersion = await MojangVersionCatalog.FindJavaMajorVersionAsync(release, cancellationToken);
        javaMajorVersion = javaMajorVersion is 16 ? 17 : javaMajorVersion;

        var builder = new ContainerBuilder($"itzg/minecraft-server:java{javaMajorVersion}")
            .WithImagePullPolicy(PullPolicy.Always)
            .WithPortBinding(port: 25565, assignRandomHostPort: true)
            .WithEnvironment("EULA", "TRUE")
            .WithEnvironment("TYPE", vanilla ? "VANILLA" : "PAPER")
            .WithEnvironment("VERSION", release.ToString())
            .WithEnvironment("GENERATE_STRUCTURES", "FALSE")
            .WithEnvironment("SPAWN_ANIMALS", "FALSE")
            .WithEnvironment("SPAWN_MONSTERS", "FALSE")
            .WithEnvironment("SPAWN_NPCS", "FALSE")
            // New players spawn up to 10 blocks from the spawn point each way, and servers before 1.14 show players only within one chunk less
            // than their view distance, so two players see each other wherever they spawn only from a view distance of 3.
            .WithEnvironment("VIEW_DISTANCE", "3")
            .WithEnvironment("SIMULATION_DISTANCE", "2")
            .WithEnvironment("ONLINE_MODE", "FALSE")
            // Tests run commands on the console through a pipe, which also keeps Paper before Minecraft 1.14 from spinning on an empty input.
            .WithEnvironment("CREATE_CONSOLE_IN_PIPE", "TRUE")
            // Paper before Minecraft 1.17 patches Mojang's server on its first start, which takes minutes when servers start side by side.
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilMessageIsLogged("For help, type \"help\"", options => options.WithTimeout(TimeSpan.FromMinutes(10))));

        builder = WithCreativePeaceful(builder, release);

        // Paper's own settings, and no throttle on players that reconnect at once, which vanilla servers don't have.
        if (!vanilla)
        {
            builder = builder
                .WithEnvironment("JVM_OPTS", JvmOptions)
                .WithEnvironment("PATCH_DEFINITIONS", "patches")
                // The throttle is patched into an empty bukkit.yml, which the server fills in. The image's default configs are left out, as
                // Paper since Minecraft 26.4 keeps the throttle in its own config and takes it from bukkit.yml only while it has none yet.
                .WithEnvironment("SKIP_DOWNLOAD_DEFAULTS", "TRUE")
                .WithEnvironment("DOWNLOAD_EXTRA_CONFIGS", "patches<https://raw.githubusercontent.com/caunt/ItzgTemplates/refs/heads/main/bukkit-yml.patch.json,"
                    + "https://raw.githubusercontent.com/caunt/ItzgTemplates/refs/heads/main/bukkit.yml")
                .WithEnvironment("CFG_BUKKIT_CONNECTION_THROTTLE", "-1");
        }

        builder = await ModLoaderFixes.AddToAsync(builder, cancellationToken);

        if (sessionServer is not null)
            builder = WithSessionServer(builder, sessionServer, vanilla ? string.Empty : JvmOptions);

        if (maximumPlayers is { } value)
            builder = builder.WithEnvironment("MAX_PLAYERS", value.ToString());

        return new PaperServer(await StartContainerAsync(builder, $"{(vanilla ? "Vanilla" : "Paper")} server for Minecraft {release}", release, cancellationToken), logFileName);
    }
}
