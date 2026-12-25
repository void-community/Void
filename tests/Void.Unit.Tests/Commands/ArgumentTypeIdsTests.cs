using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Void.Minecraft.Buffers;
using Void.Minecraft.Buffers.Extensions;
using Void.Minecraft.Commands.Brigadier.ArgumentTypes;
using Void.Minecraft.Commands.Brigadier.Builder;
using Void.Minecraft.Commands.Brigadier.Registry;
using Void.Minecraft.Commands.Brigadier.Tree;
using Void.Minecraft.Commands.Brigadier.Tree.Nodes;
using Void.Minecraft.Network;
using Void.Proxy.Plugins.Common.Services.Commands;
using Xunit;

namespace Void.Unit.Tests.Commands;

/// <summary>Command trees of a server where a mod registered its argument type before the game's, which moves the ID of each of them up by one.</summary>
public class ArgumentTypeIdsTests
{
    private const string ModArgumentType = "livingthings:sampler_types";

    public static TheoryData<string> Releases => ["1.21", "26.4"];

    [Theory]
    [MemberData(nameof(Releases))]
    public void ReadsAndWritesTheServersTree(string release)
    {
        var protocolVersion = VersionOf(release);
        var serializer = new CommandTreeSerializer(protocolVersion, ServerIds(release));
        var modArgumentType = new UnknownArgumentType(new ArgumentSerializerMapping(ModArgumentType, protocolVersion, parserId: 0), new byte[] { 3, 1, 2, 3 });
        var root = new RootCommandNode();
        root.AddChild(LiteralArgumentBuilder.Create("settings").Then(RequiredArgumentBuilder.Create("level", IntegerArgumentType.IntegerArgument(0, 10))).Build());
        root.AddChild(LiteralArgumentBuilder.Create("sampler").Then(RequiredArgumentBuilder.Create("type", modArgumentType)).Build());

        var tree = serializer.Serialize(root);
        var reread = serializer.Deserialize(tree);

        Assert.IsType<IntegerArgumentType>(ArgumentType(reread, "settings", "level"));
        Assert.Equal(ModArgumentType, Assert.IsType<UnknownArgumentType>(ArgumentType(reread, "sampler", "type")).Mapping.Identifier);
        Assert.Equal(tree, serializer.Serialize(reread));
    }

    [Fact]
    public void ReadsAndWritesEveryArgumentOfTheVanilla26_4Tree()
    {
        var vanilla = new CommandTreeSerializer(ProtocolVersion.MINECRAFT_26_4);
        var server = new CommandTreeSerializer(ProtocolVersion.MINECRAFT_26_4, ServerIds("26.4"));
        var tree = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Commands", "Fixtures", "vanilla-26.4.bin"));

        Assert.Equal(tree, vanilla.Serialize(server.Deserialize(server.Serialize(vanilla.Deserialize(tree)))));
    }

    [Theory]
    [MemberData(nameof(Releases))]
    public void KnowsEveryArgumentTypeOfTheGameByName(string release)
    {
        var protocolVersion = VersionOf(release);
        var serverIds = ServerIds(release);

        foreach (var (id, identifier) in GameIdentifiers(release).Index())
        {
            var protocolBuffer = new BufferSpan([(byte)id]);
            var serverBuffer = new BufferSpan([(byte)(id + 1)]);

            Assert.True(ArgumentSerializerRegistry.TryDecodeParserMapping(ref protocolBuffer, protocolVersion, out var expected), identifier);
            Assert.True(ArgumentSerializerRegistry.TryDecodeParserMapping(ref serverBuffer, protocolVersion, out var mapping, serverIds), identifier);
            Assert.Same(expected, mapping);
        }
    }

    [Theory]
    [MemberData(nameof(Releases))]
    public void WritesTheArgumentTypesOfPluginsWithTheServersIds(string release)
    {
        IArgumentType[] argumentTypes =
        [
            BoolArgumentType.Bool(), FloatArgumentType.FloatArgument(), DoubleArgumentType.DoubleArgument(), IntegerArgumentType.IntegerArgument(), LongArgumentType.LongArgument(),
            StringArgumentType.Word(), StringArgumentType.String(), StringArgumentType.GreedyString()
        ];

        foreach (var argumentType in argumentTypes)
        {
            var expected = Write(argumentType, VersionOf(release), argumentTypeIds: null);
            expected[0]++;

            Assert.Equal(expected, Write(argumentType, VersionOf(release), ServerIds(release)));
        }
    }

    [Theory]
    [InlineData("1.18.2", new byte[] { 14, (byte)'b', (byte)'r', (byte)'i', (byte)'g', (byte)'a', (byte)'d', (byte)'i', (byte)'e', (byte)'r', (byte)':', (byte)'b', (byte)'o', (byte)'o', (byte)'l' })]
    [InlineData("26.3", new byte[] { 0 })]
    [InlineData("26.4", new byte[] { 4 })]
    public void WritesAnArgumentTypeThatWasRenamed(string release, byte[] expected)
    {
        Assert.Equal(expected, Write(BoolArgumentType.Bool(), VersionOf(release), argumentTypeIds: null));
    }

    [Fact]
    public void LeavesOutArgumentsOfTypesTheServerGaveNoId()
    {
        var reasons = new List<string>();
        var serializer = new CommandTreeSerializer(ProtocolVersion.MINECRAFT_1_21, new ArgumentTypeIds(new Dictionary<int, string> { [0] = ModArgumentType }), (argument, reason) => reasons.Add(reason.Message));
        var root = new RootCommandNode();
        root.AddChild(LiteralArgumentBuilder.Create("settings").Then(RequiredArgumentBuilder.Create("enabled", BoolArgumentType.Bool())).Build());

        Assert.Equal([2, 0x00, 1, 1, 0x01, 0, 8, .. "settings"u8, 0], serializer.Serialize(root));
        Assert.StartsWith("Argument type brigadier:bool has no parser ID", Assert.Single(reasons));
    }

    [Theory]
    [InlineData(0, ModArgumentType)]
    [InlineData(127, "unknown:127")]
    public void NamesAnArgumentTypeItDoesNotKnowAsTheServerDoes(byte id, string identifier)
    {
        var buffer = new BufferSpan([id]);

        Assert.False(ArgumentSerializerRegistry.TryDecodeParserMapping(ref buffer, ProtocolVersion.MINECRAFT_1_21, out var mapping, ServerIds("1.21")));
        Assert.Equal(identifier, mapping.Identifier);
        Assert.Equal(id, mapping.VersionParserIdMapping[ProtocolVersion.MINECRAFT_1_21]);
    }

    private static ProtocolVersion VersionOf(string release)
    {
        return ProtocolVersion.Range().First(version => version.Releases.Any(name => name.ToString() == release));
    }

    private static ArgumentTypeIds ServerIds(string release)
    {
        return new ArgumentTypeIds(GameIdentifiers(release).Prepend(ModArgumentType).Index().ToDictionary(type => type.Index, type => type.Item));
    }

    /// <summary>The argument types in the order of their IDs, from the registry report of the official server.</summary>
    private static string[] GameIdentifiers(string release)
    {
        return File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Commands", "Fixtures", $"vanilla-{release}-argument-types.txt"));
    }

    private static IArgumentType ArgumentType(CommandNode root, string command, string argument)
    {
        return Assert.IsType<ArgumentCommandNode>(root.GetChild(command).GetChild(argument)).Type;
    }

    private static byte[] Write(IArgumentType argumentType, ProtocolVersion protocolVersion, ArgumentTypeIds? argumentTypeIds)
    {
        var output = new byte[64];
        var buffer = new BufferSpan(output);
        ArgumentSerializerRegistry.Serialize(ref buffer, argumentType, protocolVersion, argumentTypeIds);

        return output[..buffer.Position];
    }
}
