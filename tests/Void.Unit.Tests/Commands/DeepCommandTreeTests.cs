using Void.Minecraft.Commands.Brigadier.ArgumentTypes;
using Void.Minecraft.Commands.Brigadier.Builder;
using Void.Minecraft.Commands.Brigadier.Registry;
using Void.Minecraft.Commands.Brigadier.Tree;
using Void.Minecraft.Commands.Brigadier.Tree.Nodes;
using Void.Minecraft.Events.Chat;
using Void.Minecraft.Network;
using Void.Proxy.Api.Links;
using Void.Proxy.Api.Players;
using Void.Proxy.Plugins.ModsSupport.CrossStitch;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Commands;

/// <summary>A server can send a command tree with more levels than the stack has room for, which must not end the proxy.</summary>
public class DeepCommandTreeTests
{
    private const int Levels = 200_000;

    [Fact]
    public void FindsUnknownArgumentsBelowManyLevels()
    {
        var unknown = RequiredArgumentBuilder.Create("mod", new UnknownArgumentType(new ArgumentSerializerMapping("examplemod:building"), Properties: default)).Build();
        var known = LiteralArgumentBuilder.Create("vanilla").Build();

        Assert.Single(CreateEvent(CreateTree(unknown)).CommandsWithUnknownArguments);
        Assert.Empty(CreateEvent(CreateTree(known)).CommandsWithUnknownArguments);

        static AvailableCommandsEvent CreateEvent(RootCommandNode root) => new(StandIn.Create<ILink>((_, _) => null), StandIn.Create<IPlayer>((_, _) => null), root);
    }

    [Fact]
    public void UnwrapsArgumentsBelowManyLevels()
    {
        // Parsers 52 and 53 without properties, as CrossStitch wraps them.
        var first = RequiredArgumentBuilder.Create("first", new UnknownArgumentType(CrossStitchService.ModArgumentMapping, new byte[] { 52, 0 })).Build();
        var second = RequiredArgumentBuilder.Create("second", new UnknownArgumentType(CrossStitchService.ModArgumentMapping, new byte[] { 53, 0 })).Build();
        var root = CreateTree(first);

        // The first argument is already below itself, so the second one comes after a node that was visited before.
        first.AddChild(second);
        CrossStitchService.Unwrap(root, ProtocolVersion.MINECRAFT_1_21);

        Assert.Equal("unknown:52", Assert.IsType<UnknownArgumentType>(first.Type).Mapping.Identifier);
        Assert.Equal("unknown:53", Assert.IsType<UnknownArgumentType>(second.Type).Mapping.Identifier);
    }

    private static RootCommandNode CreateTree(CommandNode deepest)
    {
        var root = new RootCommandNode();
        CommandNode parent = root;

        for (var level = 0; level < Levels; level++)
        {
            var node = LiteralArgumentBuilder.Create("a").Build();
            parent.AddChild(node);
            parent = node;
        }

        // It is below itself as well, so going through the tree has to end there.
        parent.AddChild(deepest);
        deepest.AddChild(deepest);

        return root;
    }
}
