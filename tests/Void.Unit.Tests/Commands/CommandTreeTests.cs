using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Void.Minecraft.Buffers;
using Void.Minecraft.Buffers.Extensions;
using Void.Minecraft.Commands.Brigadier;
using Void.Minecraft.Commands.Brigadier.ArgumentTypes;
using Void.Minecraft.Commands.Brigadier.Builder;
using Void.Minecraft.Commands.Brigadier.Registry;
using Void.Minecraft.Commands.Brigadier.Suggestion;
using Void.Minecraft.Commands.Brigadier.Tree;
using Void.Minecraft.Commands.Brigadier.Tree.Nodes;
using Void.Minecraft.Events.Chat;
using Void.Minecraft.Network;
using Void.Proxy.Plugins.Common.Services.Commands;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Commands;

/// <summary>Command trees operators got from real modded servers, whose argument types include ones the proxy doesn't know.</summary>
public class CommandTreeTests
{
    private static readonly CommandExecutor ExecuteNothing = (context, cancellationToken) => ValueTask.FromResult(0);

    private static readonly (string Fixture, ProtocolVersion ProtocolVersion, string CommandWithUnknownArguments)[] Fixtures =
    [
        // Forge 1.16.5 names its argument types, such as forge:modid and forge:enum.
        ("forge-1.16.5", ProtocolVersion.MINECRAFT_1_16_4, "config"),
        ("forge-1.20.1", ProtocolVersion.MINECRAFT_1_20, "config"),
        ("neoforge-1.21.1", ProtocolVersion.MINECRAFT_1_21, "config"),
        // All the Mods 10 8.3 has 148 arguments of types mods register, some named with spaces.
        ("atm10-8.3", ProtocolVersion.MINECRAFT_1_21, "minecolonies")
    ];

    public static TheoryData<string, int, string> ModdedTrees => [.. Fixtures.Select(fixture => (fixture.Fixture, fixture.ProtocolVersion.Value, fixture.CommandWithUnknownArguments))];

    public static TheoryData<string, int> ModdedTreeFiles => [.. Fixtures.Select(fixture => (fixture.Fixture, fixture.ProtocolVersion.Value))];

    public static TheoryData<int, byte[]> TreesWithHugeSizes => new()
    {
        // Read as brigadier:bool, which the protocol numbers 0, or while the end of an unknown argument's properties isn't found yet, these
        // properties are a literal with 268,435,455 children.
        { ProtocolVersion.MINECRAFT_1_21.Value, TreeWithArgument(ProtocolVersion.MINECRAFT_1_21, argumentTypeId: 0, properties: [1, 0xFF, 0xFF, 0xFF, 0x7F]) },
        { ProtocolVersion.MINECRAFT_1_21.Value, TreeWithArgument(ProtocolVersion.MINECRAFT_1_21, argumentTypeId: 500, properties: [1, 0xFF, 0xFF, 0xFF, 0x7F]) },
        // Read as minecraft:pattern, which the protocol numbers 41, these hold a tag: an array of 1,073,741,823 bytes, and a list of
        // 4,000,000 compounds.
        { ProtocolVersion.MINECRAFT_26_4.Value, TreeWithArgument(ProtocolVersion.MINECRAFT_26_4, argumentTypeId: 41, properties: [0, 1, 7, 0x3F, 0xFF, 0xFF, 0xFF]) },
        { ProtocolVersion.MINECRAFT_26_4.Value, TreeWithArgument(ProtocolVersion.MINECRAFT_26_4, argumentTypeId: 41, properties: [0, 1, 9, 10, 0, 0x3D, 0x09, 0], isExecutable: false) },
        // 67,108,864 nodes
        { ProtocolVersion.MINECRAFT_1_21.Value, [0x80, 0x80, 0x80, 0x20, 0, 0, 0] }
    };

    [Theory]
    [MemberData(nameof(ModdedTrees))]
    public void ReadsCommandsWithArgumentTypesTheProxyDoesNotKnow(string fixture, int protocol, string commandWithUnknownArguments)
    {
        var protocolVersion = ProtocolVersion.Range().First(version => version.Value == protocol);
        var root = Deserialize(ReadFixture(fixture), protocolVersion);

        Assert.Contains("help", root.Children.Select(command => command.Name));

        var availableCommands = new AvailableCommandsEvent(null!, null!, root);
        Assert.Contains(commandWithUnknownArguments, availableCommands.CommandsWithUnknownArguments.Select(command => command.Name));
        Assert.DoesNotContain("help", availableCommands.CommandsWithUnknownArguments.Select(command => command.Name));
    }

    [Theory]
    [MemberData(nameof(ModdedTreeFiles))]
    public void WritesTheTreeBackAsTheServerSentIt(string fixture, int protocol)
    {
        var protocolVersion = ProtocolVersion.Range().First(version => version.Value == protocol);
        var tree = ReadFixture(fixture);

        Assert.Equal(tree, Serialize(Deserialize(tree, protocolVersion), protocolVersion));
    }

    [Theory]
    [MemberData(nameof(ModdedTrees))]
    public void AddsCommandsInsideCommandsWithUnknownArguments(string fixture, int protocol, string commandWithUnknownArguments)
    {
        var protocolVersion = ProtocolVersion.Range().First(version => version.Value == protocol);
        var root = Deserialize(ReadFixture(fixture), protocolVersion);
        var serverCommands = root.Children.Select(command => command.Name).ToArray();

        root.AddChild(VoidCommand("voidtest"));
        root.GetChild(commandWithUnknownArguments).AddChild(VoidCommand("voidchild"));

        var reread = Deserialize(Serialize(root, protocolVersion), protocolVersion);

        Assert.Equal([.. serverCommands, "voidtest"], reread.Children.Select(command => command.Name));
        Assert.Contains("voidchild", reread.GetChild(commandWithUnknownArguments).Children.Select(child => child.Name));
        Assert.Contains(commandWithUnknownArguments, new AvailableCommandsEvent(null!, null!, reread).CommandsWithUnknownArguments.Select(command => command.Name));
    }

    [Theory]
    [MemberData(nameof(ModdedTreeFiles))]
    public void SplicesCommandsKeepingEveryServerNode(string fixture, int protocol)
    {
        var protocolVersion = ProtocolVersion.Range().First(version => version.Value == protocol);
        var tree = ReadFixture(fixture);

        var commands = new RootCommandNode();
        commands.AddChild(VoidCommand("voidtest"));

        var spliced = new CommandTreeSerializer(protocolVersion).Splice(tree, commands);

        Assert.NotNull(spliced);

        var (count, children, serverNodesStart) = ReadRoot(tree);
        var (splicedCount, splicedChildren, splicedServerNodesStart) = ReadRoot(spliced);
        var serverNodes = tree.AsSpan(serverNodesStart, tree.Length - serverNodesStart - 1);

        // The command and its argument are numbered after the server's nodes, which stay as the server wrote them.
        Assert.Equal(count + 2, splicedCount);
        Assert.Equal([.. children, count], splicedChildren);
        Assert.True(serverNodes.SequenceEqual(spliced.AsSpan(splicedServerNodesStart, serverNodes.Length)));
        Assert.Equal(0, spliced[^1]);
    }

    [Fact]
    public void SplicesCommandsIntoATreeVoidReads()
    {
        var server = new RootCommandNode();
        server.AddChild(VoidCommand("list"));
        server.AddChild(LiteralArgumentBuilder.Create("help").Executes(ExecuteNothing).Build());
        var tree = Serialize(server, ProtocolVersion.MINECRAFT_1_21);

        var commands = new RootCommandNode();
        commands.AddChild(VoidCommand("voidtest"));

        var spliced = new CommandTreeSerializer(ProtocolVersion.MINECRAFT_1_21).Splice(tree, commands);
        var root = Deserialize(spliced!, ProtocolVersion.MINECRAFT_1_21);

        Assert.Equal(["list", "help", "voidtest"], root.Children.Select(command => command.Name));
        Assert.Equal("target", Assert.Single(root.GetChild("voidtest").Children).Name);
    }

    [Fact]
    public void DoesNotSpliceATreeWhoseRootIsNotFirst()
    {
        // Two nodes: a literal first, then the root pointing at it.
        byte[] tree = [0x02, 0x01, 0x00, 0x04, (byte)'h', (byte)'e', (byte)'l', (byte)'p', 0x00, 0x01, 0x00, 0x01];

        Assert.Null(new CommandTreeSerializer(ProtocolVersion.MINECRAFT_1_21).Splice(tree, new RootCommandNode()));
    }

    [Fact]
    public void LeavesOutAnArgumentEverywhere()
    {
        // The argument is a command of its own, follows another, and is redirected to. Nothing else leads to what it redirects to.
        var color = RequiredArgumentBuilder.Create("color", StandIn.Create<IArgumentType>((_, _) => null)).Then(LiteralArgumentBuilder.Create("fast")).Build();
        color.RedirectTarget = LiteralArgumentBuilder.Create("slow").Build();
        var paint = LiteralArgumentBuilder.Create("paint").Build();
        paint.AddChild(color);

        var commands = new RootCommandNode();
        commands.AddChild(color);
        commands.AddChild(paint);
        commands.AddChild(LiteralArgumentBuilder.Create("dye").Redirect(color).Build());

        var leftOut = new List<CommandNode>();
        var serializer = new CommandTreeSerializer(ProtocolVersion.MINECRAFT_1_21, onArgumentLeftOut: (argument, reason) => leftOut.Add(argument));
        byte[] withoutColor = [0x01, 0, 5, .. "paint"u8, 0x01, 0, 3, .. "dye"u8, 0];

        Assert.Equal([3, 0x00, 2, 1, 2, .. withoutColor], serializer.Serialize(commands));
        Assert.Same(color, Assert.Single(leftOut));

        Assert.Equal([4, 0x00, 3, 1, 2, 3, 0x01, 0, 4, .. "help"u8, .. withoutColor], serializer.Splice([2, 0x00, 1, 1, 0x01, 0, 4, .. "help"u8, 0], commands));
        Assert.Equal([color, color], leftOut);
    }

    [Fact]
    public void SplicesManyCommands()
    {
        var commands = new RootCommandNode();

        for (var i = 0; i < 100; i++)
            commands.AddChild(LiteralArgumentBuilder.Create($"command{i}").Build());

        var tree = Assert.IsType<byte[]>(new CommandTreeSerializer(ProtocolVersion.MINECRAFT_1_21).Splice([1, 0x00, 0, 0], commands));

        Assert.Equal(100, Deserialize(tree, ProtocolVersion.MINECRAFT_1_21).Children.Count());
    }

    // A plugin that loads or unloads adds or removes its commands
    [Fact]
    public async Task WritesCommandsWhilePluginsChangeThem()
    {
        var command = LiteralArgumentBuilder.Create("paint").Build();
        var commands = new RootCommandNode();

        var plugins = Task.Run(() =>
        {
            for (var i = 0; i < 1_000_000; i++)
            {
                commands.AddChild(command);
                commands.RemoveChild(command.Name);
            }
        }, TestContext.Current.CancellationToken);

        while (!plugins.IsCompleted)
            Deserialize(Serialize(commands, ProtocolVersion.MINECRAFT_1_21), ProtocolVersion.MINECRAFT_1_21);

        await plugins;
    }

    // A plugin that unloads takes the suggestions of its arguments away
    [Fact]
    public async Task WritesArgumentsWhileTheirSuggestionsAreTakenAway()
    {
        SuggestionProvider suggestNothing = (context, builder, cancellationToken) => Suggestions.EmptyAsync();
        var argument = Assert.IsType<ArgumentCommandNode>(RequiredArgumentBuilder.Create("enabled", BoolArgumentType.Bool()).Build());
        var commands = new RootCommandNode();
        commands.AddChild(argument);

        using var written = new CancellationTokenSource();
        var plugins = Task.Run(() =>
        {
            while (!written.IsCancellationRequested)
            {
                argument.CustomSuggestions = suggestNothing;
                argument.CustomSuggestions = null;
            }
        }, TestContext.Current.CancellationToken);

        try
        {
            // Changing them is so fast that a fixed number of changes would end before the first list is written
            for (var i = 0; i < 10_000; i++)
                Deserialize(Serialize(commands, ProtocolVersion.MINECRAFT_1_21), ProtocolVersion.MINECRAFT_1_21);
        }
        finally
        {
            await written.CancelAsync();
            await plugins;
        }
    }

    // A plugin that unloads takes the redirects to its commands away
    [Fact]
    public async Task WritesCommandsWhileTheirRedirectIsTakenAway()
    {
        var paint = LiteralArgumentBuilder.Create("paint").Build();
        var dye = LiteralArgumentBuilder.Create("dye").Build();
        var commands = new RootCommandNode();
        commands.AddChild(dye);

        using var written = new CancellationTokenSource();
        var plugins = Task.Run(() =>
        {
            while (!written.IsCancellationRequested)
            {
                dye.RedirectTarget = paint;
                dye.RedirectTarget = null;
            }
        }, TestContext.Current.CancellationToken);

        try
        {
            for (var i = 0; i < 10_000; i++)
                Serialize(commands, ProtocolVersion.MINECRAFT_1_21);
        }
        finally
        {
            await written.CancelAsync();
            await plugins;
        }
    }

    [Fact]
    public void KeepsChildrenOfTheSameNameApart()
    {
        // As Minestom sends a command that takes either an integer or a word called target, with its root last.
        byte[] tree = [0x04, 0x02, 0x00, 6, .. "target"u8, 0x03, 0x00, 0x02, 0x00, 6, .. "target"u8, 0x05, 0x00, 0x01, 0x02, 0x00, 0x01, 4, .. "give"u8, 0x00, 0x01, 0x02, 0x03];
        var root = Deserialize(tree, ProtocolVersion.MINECRAFT_1_21);
        var give = root.GetChild("give");
        var arguments = give.Children.Cast<ArgumentCommandNode>().ToArray();

        Assert.Equal(["target", "target"], arguments.Select(argument => argument.Name));
        Assert.IsType<IntegerArgumentType>(arguments[0].Type);
        Assert.IsType<StringArgumentType>(arguments[1].Type);

        Assert.Same(arguments[0], give.GetChild("target"));
        Assert.True(give.RemoveChild("target"));
        Assert.Empty(give.Children);
    }

    [Fact]
    public void SettingChildrenReplacesThemWithACopy()
    {
        CommandNode a = LiteralArgumentBuilder.Create("a").Build();
        CommandNode b = LiteralArgumentBuilder.Create("b").Build();
        CommandNode[] children = [a, b];

        var give = LiteralArgumentBuilder.Create("give").Then(LiteralArgumentBuilder.Create("old")).Build();
        give.Children = children;
        children[0] = b;

        Assert.Equal([a, b], give.Children);
    }

    [Fact]
    public void KeepsARestrictedChildThatIsNamedTwice()
    {
        byte[] tree = [0x02, 0x00, 0x02, 0x01, 0x01, 0x21, 0x00, 2, .. "op"u8, 0x00];

        Assert.Equal(tree, Serialize(Deserialize(tree, ProtocolVersion.MINECRAFT_1_21), ProtocolVersion.MINECRAFT_1_21));
    }

    [Fact]
    public void DoesNotReadATreeWithItsRootAsAChild()
    {
        byte[] tree = [0x02, 0x00, 0x01, 0x01, 0x01, 0x01, 0x00, 1, .. "a"u8, 0x00];

        // One failure with the types the proxy knows, and one with others
        Assert.Equal(2, Assert.Throws<AggregateException>(() => Deserialize(tree, ProtocolVersion.MINECRAFT_1_21)).InnerExceptions.Count);
    }

    [Fact]
    public async Task ReadsTreesWithNodesBelowThemselves()
    {
        await AssertReadAsync(WriteTree(rootChildren: [0], ("a", [0])));
        await AssertReadAsync(WriteTree(rootChildren: [0], ("a", [0, 0])));
        await AssertReadAsync(WriteTree(rootChildren: [0], ("a", [0, 1]), ("b", [])));
        await AssertReadAsync(WriteTree(rootChildren: [0, 1], ("a", [0]), ("a", [1])));
    }

    [Fact]
    public async Task ReadsTreesWithManyWaysDown()
    {
        // Two copies of 40 levels with two nodes each, which both hold the two of the next level: 160 nodes, but 2^40 ways down.
        var nodes = new List<(string Name, int[] Children)>();

        foreach (var level in Enumerable.Range(0, 40).Concat(Enumerable.Range(0, 40)))
        {
            int[] nextLevel = level is 0 ? [] : [nodes.Count - 2, nodes.Count - 1];
            nodes.AddRange([("a", nextLevel), ("b", nextLevel)]);
        }

        await AssertReadAsync(WriteTree(rootChildren: [78, 79, 158, 159], [.. nodes]));
    }

    [Fact]
    public async Task ReadsTreesWithManyRedirectsInARow()
    {
        const int count = 240_000;
        using var stream = new MemoryStream();
        var buffer = new MinecraftBuffer(stream);

        // The root, and literals that each redirect to the next one.
        buffer.WriteVarInt(count + 1);
        buffer.Write([0x00, 0x01, 0x01]);

        for (var index = 1; index <= count; index++)
        {
            buffer.Write([(byte)(index < count ? 0x09 : 0x01), 0x00]);

            if (index < count)
                buffer.WriteVarInt(index + 1);

            buffer.WriteString("a");
        }

        buffer.WriteVarInt(0);
        await AssertReadAsync(stream.ToArray());
    }

    [Fact]
    public void DoesNotReadATreeThatIsCutShort()
    {
        // No layout of its nodes ends with the root index.
        var damaged = ReadFixture("atm10-8.3")[..^100];

        Assert.Throws<AggregateException>(() => Deserialize(damaged, ProtocolVersion.MINECRAFT_1_21));
    }

    [Fact]
    public void GivesUpQuicklyOnATreeNoLayoutFits()
    {
        // Every one of these arguments has lengths to try, and none of them makes the wrong root index fit.
        var tree = Serialize(TreeWithUnknownArguments(2000), ProtocolVersion.MINECRAFT_1_21);
        tree[^1] = 1;

        // The search allocates more the longer it goes on. Unlike the time it takes, that doesn't depend on how busy the machine is.
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<AggregateException>(() => Deserialize(tree, ProtocolVersion.MINECRAFT_1_21));
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;

        Assert.InRange(allocated, 0, 64 * 1024 * 1024);
    }

    [Fact]
    public void DoesNotReadATreeWithTooManyUnknownArguments()
    {
        // Each unknown argument is read one call deeper, so the search allows only so many of them.
        var tree = Serialize(TreeWithUnknownArguments(3000), ProtocolVersion.MINECRAFT_1_21);

        Assert.Throws<AggregateException>(() => Deserialize(tree, ProtocolVersion.MINECRAFT_1_21));
    }

    [Theory]
    [MemberData(nameof(TreesWithHugeSizes))]
    public void AllocatesNoMoreThanATreeCanHold(int protocol, byte[] tree)
    {
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        Record.Exception(() => Deserialize(tree, ProtocolVersion.Get(protocol)));
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;

        Assert.InRange(allocated, 0, 16 * 1024 * 1024);
    }

    [Fact]
    public void ReservesNoRoomForTheChildrenOfAMisreadNode()
    {
        // The properties of each argument are read as a literal with 20,001 children, which is how many nodes the tree has.
        var tree = TreeWithUnknownArguments(count: 500, properties: [1, 0xA1, 0x9C, 0x01, 0]);

        for (var i = 0; i < 190; i++)
        {
            var group = LiteralArgumentBuilder.Create($"group{i}");

            for (var j = 0; j < 99; j++)
                group.Then(LiteralArgumentBuilder.Create($"literal{j}"));

            tree.AddChild(group.Build());
        }

        var encoded = Serialize(tree, ProtocolVersion.MINECRAFT_1_21);

        var allocated = GC.GetAllocatedBytesForCurrentThread();
        Deserialize(encoded, ProtocolVersion.MINECRAFT_1_21);
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;

        Assert.InRange(allocated, 0, 48 * 1024 * 1024);
    }

    [Fact]
    public void ReadsATreeWhoseArgumentLooksLikeAHugeSize()
    {
        // Read as a node, these properties are a literal with 2,147,483,647 children, more than an array can have.
        var root = Deserialize(TreeWithArgument(ProtocolVersion.MINECRAFT_1_21, argumentTypeId: 500, properties: [1, 0xFF, 0xFF, 0xFF, 0xFF, 7]), ProtocolVersion.MINECRAFT_1_21);

        Assert.Equal("sampler", Assert.Single(root.Children).Name);
    }

    [Fact]
    public void ReadsATreeWhoseArgumentLooksLikeANodeWithANegativeNumberOfChildren()
    {
        byte[] tree =
        [
            6,
            0, 2, 1, 2,
            1, 1, 3, 1, (byte)'a',
            1, 1, 4, 1, (byte)'b',
            // Read as a node, the properties after 500, the argument type, are a literal with -1 children that redirects to the last node
            6, 0, 1, (byte)'x', 0xF4, 3, 9, 0xFF, 0xFF, 0xFF, 0xFF, 0x0F, 5, 1, (byte)'p',
            2, 1, 5, 1, (byte)'y', 0xF4, 3,
            5, 0, 1, (byte)'c',
            0
        ];

        Assert.Equal(["a", "b"], Deserialize(tree, ProtocolVersion.MINECRAFT_1_21).Children.Select(child => child.Name));
    }

    [Fact]
    public void ReadsARootThatHoldsEveryOtherNode()
    {
        var argumentType = new UnknownArgumentType(new ArgumentSerializerMapping("test:argument", ProtocolVersion.MINECRAFT_1_21, 500), new byte[] { 4, 5 });
        var root = new RootCommandNode();
        root.AddChild(RequiredArgumentBuilder.Create("value", argumentType).Executes(ExecuteNothing).Build());

        var reread = Deserialize(Serialize(root, ProtocolVersion.MINECRAFT_1_21), ProtocolVersion.MINECRAFT_1_21);

        Assert.Equal("value", Assert.Single(reread.Children).Name);
    }

    [Fact]
    public void WritesTreesLargerThan128KiB()
    {
        var root = new RootCommandNode();

        for (var i = 0; i < 5000; i++)
            root.AddChild(LiteralArgumentBuilder.Create($"command-with-a-long-name-for-a-large-modpack-number-{i}").Executes(ExecuteNothing).Build());

        var tree = Serialize(root, ProtocolVersion.MINECRAFT_1_21);

        Assert.True(tree.Length > 128 * 1024);
        Assert.Equal(5000, Deserialize(tree, ProtocolVersion.MINECRAFT_1_21).Children.Count());
    }

    /// <summary>The tree the official 26.4 server encodes for its dedicated server commands, which has an argument of nearly every type.</summary>
    [Fact]
    public void ReadsEveryArgumentOfTheVanilla26_4Tree()
    {
        var root = Deserialize(ReadFixture("vanilla-26.4"), ProtocolVersion.MINECRAFT_26_4);

        Assert.Contains("gamemode", root.Children.Select(command => command.Name));
        Assert.Empty(new AvailableCommandsEvent(null!, null!, root).CommandsWithUnknownArguments);
    }

    [Fact]
    public void WritesTheVanilla26_4TreeBackAsTheServerSentIt()
    {
        var tree = ReadFixture("vanilla-26.4");

        Assert.Equal(tree, Serialize(Deserialize(tree, ProtocolVersion.MINECRAFT_26_4), ProtocolVersion.MINECRAFT_26_4));
    }

    [Fact]
    public void WritesEachKindOfStringAsAnArgumentTypeOfItsOwnSince26_4()
    {
        // word, quoted_string and greedy_string, which have no properties
        Assert.Equal([62], WriteArgument(StringArgumentType.Word(), ProtocolVersion.MINECRAFT_26_4));
        Assert.Equal([42], WriteArgument(StringArgumentType.String(), ProtocolVersion.MINECRAFT_26_4));
        Assert.Equal([20], WriteArgument(StringArgumentType.GreedyString(), ProtocolVersion.MINECRAFT_26_4));

        // brigadier:string followed by the kind of string
        Assert.Equal([5, 2], WriteArgument(StringArgumentType.GreedyString(), ProtocolVersion.MINECRAFT_26_3));

        static byte[] WriteArgument(IArgumentType argumentType, ProtocolVersion protocolVersion)
        {
            var output = new byte[16];
            var buffer = new BufferSpan(output);
            ArgumentSerializerRegistry.Serialize(ref buffer, argumentType, protocolVersion);
            return output[..buffer.Position];
        }
    }

    /// <summary>The IDs in the registry reports of the official servers.</summary>
    public static TheoryData<int, byte, string> HeightmapAndUuidIds => new()
    {
        { ProtocolVersion.MINECRAFT_1_20_2.Value, 47, "minecraft:heightmap" },
        { ProtocolVersion.MINECRAFT_1_20_2.Value, 48, "minecraft:uuid" },
        { ProtocolVersion.MINECRAFT_1_20_3.Value, 48, "minecraft:heightmap" },
        { ProtocolVersion.MINECRAFT_1_20_3.Value, 49, "minecraft:uuid" },
        { ProtocolVersion.MINECRAFT_1_20_5.Value, 49, "minecraft:heightmap" },
        { ProtocolVersion.MINECRAFT_1_20_5.Value, 53, "minecraft:uuid" }
    };

    [Theory]
    [MemberData(nameof(HeightmapAndUuidIds))]
    public void NamesArgumentTypesAsTheServersNumberThem(int protocol, byte id, string identifier)
    {
        var buffer = new BufferSpan([id]);

        Assert.True(ArgumentSerializerRegistry.TryDecodeParserMapping(ref buffer, ProtocolVersion.Get(protocol), out var mapping));
        Assert.Equal(identifier, mapping.Identifier);
    }

    [Fact]
    public void AddsCommandsToTheVanilla26_4Tree()
    {
        var root = Deserialize(ReadFixture("vanilla-26.4"), ProtocolVersion.MINECRAFT_26_4);
        root.AddChild(VoidCommand("voidtest"));

        var reread = Deserialize(Serialize(root, ProtocolVersion.MINECRAFT_26_4), ProtocolVersion.MINECRAFT_26_4);

        Assert.IsType<StringArgumentType>(Assert.IsType<ArgumentCommandNode>(reread.GetChild("voidtest").GetChild("target")).Type);
    }

    [Theory]
    [InlineData(new byte[] { 0x09 })] // an ID the vanilla registry doesn't have, as a mod registers
    [InlineData(new byte[] { 0x04, 0x02, 0x01, (byte)'x', 0x01, (byte)'y' })] // minecraft:literal suggesting x and y
    public void WritesSuggestionsBackAsTheServerSentThemSince26_4(byte[] suggestions)
    {
        var tree = TreeWithSuggestions(suggestions);

        Assert.Equal(tree, Serialize(Deserialize(tree, ProtocolVersion.MINECRAFT_26_4), ProtocolVersion.MINECRAFT_26_4));
    }

    [Theory]
    [InlineData(new byte[] { 0x04, 0xFF, 0xFF, 0xFF, 0x7F })] // 268,435,455 values
    [InlineData(new byte[] { 0x04, 0xFF, 0xFF, 0xFF, 0xFF, 0x07 })] // int.MaxValue values
    public void DoesNotReadATreeWhoseLiteralSuggestionsRunPastItsEnd(byte[] suggestions)
    {
        var tree = TreeWithSuggestions(suggestions);
        var allocated = GC.GetAllocatedBytesForCurrentThread();

        Assert.Throws<AggregateException>(() => Deserialize(tree, ProtocolVersion.MINECRAFT_26_4));
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - allocated < 1024 * 1024, "The count of values sized an allocation");
    }

    /// <summary>A 26.4 tree of the root and one executable <c>minecraft:word</c> argument named a, which has the suggestions given.</summary>
    private static byte[] TreeWithSuggestions(byte[] suggestions)
    {
        return [0x02, 0x00, 0x01, 0x01, 0x16, 0x00, 0x01, (byte)'a', 62, .. suggestions, 0x00];
    }

    private static CommandNode VoidCommand(string name)
    {
        return LiteralArgumentBuilder.Create(name)
            .Then(RequiredArgumentBuilder.Create("target", StringArgumentType.Word()).Executes(ExecuteNothing))
            .Executes(ExecuteNothing)
            .Build();
    }

    private static RootCommandNode TreeWithUnknownArguments(int count, byte[]? properties = null)
    {
        var root = new RootCommandNode();
        var argumentType = new UnknownArgumentType(new ArgumentSerializerMapping("unknown:300", ProtocolVersion.MINECRAFT_1_21, 300), properties ?? [4, 5]);

        for (var i = 0; i < count; i++)
            root.AddChild(LiteralArgumentBuilder.Create($"command{i}").Then(RequiredArgumentBuilder.Create("value", argumentType).Executes(ExecuteNothing)).Build());

        return root;
    }

    private static (int Count, int[] Children, int ServerNodesStart) ReadRoot(byte[] tree)
    {
        var reader = new BufferSpan(tree);
        var count = reader.ReadVarInt();

        // The root's flags.
        reader.ReadUnsignedByte();

        var children = reader.ReadVarIntArray().ToArray();

        return (count, children, reader.Position);
    }

    private static byte[] ReadFixture(string name)
    {
        return File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Commands", "Fixtures", $"{name}.bin"));
    }

    private static byte[] TreeWithArgument(ProtocolVersion protocolVersion, int argumentTypeId, byte[] properties, bool isExecutable = true)
    {
        var argumentType = new UnknownArgumentType(new ArgumentSerializerMapping("test:argument", protocolVersion, argumentTypeId), properties);
        var start = LiteralArgumentBuilder.Create("start");
        var root = new RootCommandNode();
        root.AddChild(LiteralArgumentBuilder.Create("sampler").Then(RequiredArgumentBuilder.Create("type", argumentType).Then(isExecutable ? start.Executes(ExecuteNothing) : start)).Build());

        return Serialize(root, protocolVersion);
    }

    private static RootCommandNode Deserialize(byte[] tree, ProtocolVersion protocolVersion)
    {
        return new CommandTreeSerializer(protocolVersion).Deserialize(tree);
    }

    private static byte[] Serialize(RootCommandNode root, ProtocolVersion protocolVersion)
    {
        return new CommandTreeSerializer(protocolVersion).Serialize(root);
    }

    /// <summary>Reads a tree that no usual server sends, which must neither end the proxy nor keep it busy.</summary>
    private static async Task AssertReadAsync(byte[] tree)
    {
        var root = await Task.Run(() => Deserialize(tree, ProtocolVersion.MINECRAFT_1_21)).WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);

        // The nodes are numbered anew when they are written, but none is lost.
        Assert.Equal(ReadNodeCount(tree), ReadNodeCount(Serialize(root, ProtocolVersion.MINECRAFT_1_21)));

        static int ReadNodeCount(byte[] tree)
        {
            var buffer = new MinecraftBuffer(new ReadOnlySpan<byte>(tree));
            return buffer.ReadVarInt();
        }
    }

    /// <summary>Writes literal nodes numbered from 0, and the root after them.</summary>
    private static byte[] WriteTree(int[] rootChildren, params (string Name, int[] Children)[] nodes)
    {
        using var stream = new MemoryStream();
        var buffer = new MinecraftBuffer(stream);
        buffer.WriteVarInt(nodes.Length + 1);

        foreach (var (name, children) in nodes)
        {
            WriteNode(ref buffer, CommandTreeSerializer.ProtocolCommandNodeType.Literal, children);
            buffer.WriteString(name);
        }

        WriteNode(ref buffer, CommandTreeSerializer.ProtocolCommandNodeType.Root, rootChildren);
        buffer.WriteVarInt(nodes.Length);

        return stream.ToArray();

        static void WriteNode(ref MinecraftBuffer buffer, CommandTreeSerializer.ProtocolCommandNodeType type, int[] children)
        {
            buffer.WriteUnsignedByte((byte)type);
            buffer.WriteVarInt(children.Length);

            foreach (var child in children)
                buffer.WriteVarInt(child);
        }
    }
}
