using System.Text;
using Microsoft.CodeAnalysis;
using Void.Minecraft.Network;

namespace Void.EndToEnd.Tests.Generators.Sources;

/// <summary>
/// Generates a test class of every connection test family for every server type and protocol version both can play, from their first one to the
/// latest one the proxy supports, such as <c>PaperDirectConnectionTests_1_12_1</c> and <c>ForgeDirectConnectionTests_1_12_1</c>. Each class
/// runs in a test collection of its server type and protocol version, whose fixture holds the servers, proxy and games the collection's
/// classes share.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class ConnectionTestsGenerator : IIncrementalGenerator
{
    private const string CollectionsNamespace = "Void.EndToEnd.Tests.Collections";
    private const string FixturesNamespace = "global::Void.EndToEnd.Tests.Infrastructure.Fixtures";

    /// <summary>
    /// The servers every family runs against: Paper for vanilla clients, or vanilla Minecraft's server for a version Paper never built, and the
    /// mod loaders the proxy supports. Each collection starts its own servers of its own version.
    /// </summary>
    private static readonly ServerType[] ServerTypes =
    [
        new(Name: "Paper", IsModded: false, FirstVersion: ProtocolVersion.Oldest, MissingVersions: []),

        // Forge never released a build for these versions. Each was replaced by the next release within weeks.
        new(Name: "Forge", IsModded: true, FirstVersion: ProtocolVersion.Oldest, MissingVersions:
        [
            ProtocolVersion.MINECRAFT_1_9_1,
            ProtocolVersion.MINECRAFT_1_9_2,
            ProtocolVersion.MINECRAFT_1_13,
            ProtocolVersion.MINECRAFT_1_13_1,
            ProtocolVersion.MINECRAFT_1_14,
            ProtocolVersion.MINECRAFT_1_14_1,
            ProtocolVersion.MINECRAFT_1_16,
            ProtocolVersion.MINECRAFT_1_17
        ]),

        // NeoForge started with Minecraft 1.20.1.
        new(Name: "NeoForge", IsModded: true, FirstVersion: ProtocolVersion.MINECRAFT_1_20, MissingVersions: [])
    ];

    private static readonly Family[] Families =
    [
        new(
            Name: "DirectConnectionTests",
            BaseClassName: "DirectConnectionTestBase",
            MethodNameFormat: "PortableMinecraftClientConnectsTo{0}Server"
        ),
        new(
            Name: "ProxiedConnectionTests",
            BaseClassName: "ProxiedConnectionTestBase",
            MethodNameFormat: "PortableMinecraftClientConnectsTo{0}ServerThroughProxy"
        ),
        new(
            Name: "ProxiedPlayerTests",
            BaseClassName: "global::Void.EndToEnd.Tests.Connections.ProxiedPlayerTestBase",
            MethodNameFormat: "PortableMinecraftClientsExposeReciprocalCoordinates"
        ),
        new(
            Name: "ProxiedServerRedirectionTests",
            BaseClassName: "ProxiedServerRedirectionTestBase",
            MethodNameFormat: "PortableMinecraftClientMovesBetween{0}ServersThroughProxy"
        ),
        // Games before Minecraft 1.16 log in only at Mojang's own session server, where a game of the tests has no account.
        new(
            Name: "ProxiedOnlineForwardingTests",
            BaseClassName: "ProxiedOnlineForwardingTestBase",
            MethodNameFormat: "PortableMinecraftClientPlaysOn{0}ServerInOnlineModeThroughProxy",
            FirstVersion: ProtocolVersion.MINECRAFT_1_16
        ),
        // Games since Minecraft 1.20.5 can be transferred, which is how the proxy moves a player to a server that logs it in itself.
        new(
            Name: "ProxiedOnlineForwardingRedirectionTests",
            BaseClassName: "ProxiedOnlineForwardingRedirectionTestBase",
            MethodNameFormat: "PortableMinecraftClientMovesBetween{0}ServersInOnlineModeThroughProxy",
            FirstVersion: ProtocolVersion.MINECRAFT_1_20_5
        ),
        new(
            Name: "ProxiedKickTests",
            BaseClassName: "ProxiedKickTestBase",
            MethodNameFormat: "PortableMinecraftClientShows{0}ServerKickReasonsThroughProxy"
        ),
        new(
            Name: "EssentialsCommandsTests",
            BaseClassName: "EssentialsCommandsTestBase",
            MethodNameFormat: "PortableMinecraftClientUsesEssentialsCommandsOn{0}ServersThroughProxy"
        ),
        new(
            Name: "EssentialsStopTests",
            BaseClassName: "EssentialsStopTestBase",
            MethodNameFormat: "PortableMinecraftClientStopsProxyOf{0}ServersWithEssentials"
        ),
        new(
            Name: "ReloadedPluginsTests",
            BaseClassName: "ReloadedPluginsTestBase",
            MethodNameFormat: "PortableMinecraftClientPlaysOn{0}ServersAfterEveryPluginReloads"
        ),
        new(
            Name: "UnloadedPluginsTests",
            BaseClassName: "UnloadedPluginsTestBase",
            MethodNameFormat: "PortableMinecraftClientPlaysOn{0}ServerAfterAllPluginsUnloadAndLoad"
        ),
        new(
            Name: "RepeatedlyReloadedPluginsTests",
            BaseClassName: "RepeatedlyReloadedPluginsTestBase",
            MethodNameFormat: "PluginReloadsBehind{0}ServersLeaveNoContextsOrMemory"
        ),
        new(
            Name: "ReorderedPluginsTests",
            BaseClassName: "ReorderedPluginsTestBase",
            MethodNameFormat: "PortableMinecraftClientPlaysOn{0}ServerAfterPluginsReloadInAnyOrder"
        ),
        new(
            Name: "ProxiedPluginReloadTests",
            BaseClassName: "ProxiedPluginReloadTestBase",
            MethodNameFormat: "PortableMinecraftClientKeepsPlayingOn{0}ServersWhilePluginsReload"
        ),
        new(
            Name: "ProxiedProtocolUnloadTests",
            BaseClassName: "ProxiedProtocolUnloadTestBase",
            MethodNameFormat: "PortableMinecraftClientIsKickedFrom{0}ServerWhenItsProtocolUnloads"
        ),
        new(
            Name: "ProxiedLoginPluginReloadTests",
            BaseClassName: "ProxiedLoginPluginReloadTestBase",
            MethodNameFormat: "PortableMinecraftClientJoins{0}ServerWhilePluginsReload"
        ),
        new(
            Name: "ProxiedRedirectionPluginReloadTests",
            BaseClassName: "ProxiedRedirectionPluginReloadTestBase",
            MethodNameFormat: "PortableMinecraftClientMovesBetween{0}ServersWhilePluginsReload"
        ),
        new(
            Name: "ProxiedPluginsCommandTests",
            BaseClassName: "ProxiedPluginsCommandTestBase",
            MethodNameFormat: "PortableMinecraftClientReloadsEssentialsOn{0}ServersWithPluginsCommand"
        ),
        new(
            Name: "PluginLeftoversTests",
            BaseClassName: "PluginLeftoversTestBase",
            MethodNameFormat: "PluginReloadsBehind{0}ServersLeaveNothingBehind"
        ),
        new(
            Name: "PluginContainerConflictsTests",
            BaseClassName: "PluginContainerConflictsTestBase",
            MethodNameFormat: "PluginContainersBehind{0}ServersRefuseConflictingOperations"
        ),
        new(
            Name: "ServerStatusPluginReloadTests",
            BaseClassName: "ServerStatusPluginReloadTestBase",
            MethodNameFormat: "ProxyAnswers{0}ServerStatusWhilePluginsReload"
        ),
        new(
            Name: "ProxyRestartPluginReloadTests",
            BaseClassName: "ProxyRestartPluginReloadTestBase",
            MethodNameFormat: "ProxyRestartedAfterPluginReloadsPlaysOn{0}Servers"
        )
    ];

    /// <summary>
    /// The key of every protocol version that the server type can play, its first release such as <c>1_7_6</c>, as in
    /// <see cref="ProtocolVersion.MINECRAFT_1_7_6"/>. Versions after the last one known here are always included, so a new Minecraft release
    /// gets its collections before the server type has a build for it.
    /// </summary>
    /// <param name="firstVersion">The oldest protocol version to include, or <see langword="null"/> for the server type's first one.</param>
    private static IEnumerable<string> GetProtocolVersionKeys(ServerType serverType, ProtocolVersion? firstVersion = null)
    {
        return ProtocolVersion.Range(serverType.FirstVersion, ProtocolVersion.Latest)
            .Where(version => !serverType.MissingVersions.Contains(version) && (firstVersion is null || version >= firstVersion))
            .Select(version => version.FirstRelease.ToString().Replace('.', '_'));
    }

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var collectionsSourceProvider = context.CompilationProvider.Select(static (_, cancellationToken) => GenerateCollectionsSource(cancellationToken));
        context.RegisterSourceOutput(collectionsSourceProvider, static (sourceProductionContext, generatedSource) => sourceProductionContext.AddSource("ServerCollections.g.cs", generatedSource));

        foreach (var family in Families)
        {
            var familySourceProvider = context.CompilationProvider.Select((_, cancellationToken) => GenerateFamilySource(family, cancellationToken));
            context.RegisterSourceOutput(familySourceProvider, (sourceProductionContext, generatedSource) => sourceProductionContext.AddSource($"{family.Name}.g.cs", generatedSource));
        }
    }

    private static string GenerateCollectionsSource(CancellationToken cancellationToken)
    {
        var sourceBuilder = new StringBuilder();

        sourceBuilder.AppendLine("// <auto-generated />");
        sourceBuilder.AppendLine("#nullable enable");
        sourceBuilder.AppendLine();
        sourceBuilder.AppendLine($"namespace {CollectionsNamespace};");
        sourceBuilder.AppendLine();

        foreach (var serverType in ServerTypes)
        {
            foreach (var key in GetProtocolVersionKeys(serverType))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var protocolVersion = $"global::Void.Minecraft.Network.ProtocolVersion.MINECRAFT_{key}";

                sourceBuilder.AppendLine(serverType.IsModded
                    ? $"public sealed class {FixtureName(serverType, key)}() : {FixturesNamespace}.ModdedConnectionsFixture(global::Void.EndToEnd.Tests.Infrastructure.Harness.ModLoader.{serverType.Name}, {protocolVersion});"
                    : $"public sealed class {FixtureName(serverType, key)}() : {FixturesNamespace}.PaperConnectionsFixture({protocolVersion});");
                sourceBuilder.AppendLine();
                sourceBuilder.AppendLine("[global::Xunit.CollectionDefinition]");
                sourceBuilder.AppendLine($"public sealed class {CollectionName(serverType, key)} : global::Xunit.ICollectionFixture<{FixtureName(serverType, key)}>;");
                sourceBuilder.AppendLine();
            }
        }

        return sourceBuilder.ToString();
    }

    private static string GenerateFamilySource(Family family, CancellationToken cancellationToken)
    {
        var sourceBuilder = new StringBuilder();

        sourceBuilder.AppendLine("// <auto-generated />");
        sourceBuilder.AppendLine("#nullable enable");
        sourceBuilder.AppendLine();
        sourceBuilder.AppendLine($"namespace Void.EndToEnd.Tests.Connections.{family.Name};");
        sourceBuilder.AppendLine();

        foreach (var serverType in ServerTypes)
        {
            var methodName = string.Format(family.MethodNameFormat, serverType.Name);

            foreach (var key in GetProtocolVersionKeys(serverType, family.FirstVersion))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var className = $"{serverType.Name}{family.Name}_{key}";

                sourceBuilder.AppendLine($"[global::Xunit.Collection(typeof(global::{CollectionsNamespace}.{CollectionName(serverType, key)}))]");
                sourceBuilder.AppendLine($"public sealed class {className}(global::{CollectionsNamespace}.{FixtureName(serverType, key)} fixture) : {family.BaseClassName}(fixture)");
                sourceBuilder.AppendLine("{");
                sourceBuilder.AppendLine("    [global::Xunit.Fact]");
                sourceBuilder.AppendLine($"    public async global::System.Threading.Tasks.Task {methodName}()");
                sourceBuilder.AppendLine("    {");
                sourceBuilder.AppendLine("        await base.RunAsync();");
                sourceBuilder.AppendLine("    }");
                sourceBuilder.AppendLine("}");
                sourceBuilder.AppendLine();
            }
        }

        return sourceBuilder.ToString();
    }

    private static string CollectionName(ServerType serverType, string key)
    {
        return $"{serverType.Name}ConnectionsCollection_{key}";
    }

    private static string FixtureName(ServerType serverType, string key)
    {
        return $"{serverType.Name}ConnectionsFixture_{key}";
    }

    /// <param name="Name">The server type's name, which prefixes its collections and test classes, and names its mod loader when it's modded.</param>
    /// <param name="FirstVersion">The oldest protocol version the server type has a build for.</param>
    /// <param name="MissingVersions">Protocol versions after the first one that the server type never released a build for.</param>
    private sealed record ServerType(string Name, bool IsModded, ProtocolVersion FirstVersion, ProtocolVersion[] MissingVersions);

    /// <param name="Name">The family's class name without its server type prefix and protocol version suffix.</param>
    /// <param name="BaseClassName">The test base the family's classes derive from, which takes the collection's fixture.</param>
    /// <param name="MethodNameFormat">The test method name, with <c>{0}</c> standing for the server type.</param>
    /// <param name="FirstVersion">The oldest protocol version the family's test can play, or <see langword="null"/> when it plays every one.</param>
    private sealed record Family(string Name, string BaseClassName, string MethodNameFormat, ProtocolVersion? FirstVersion = null);
}
