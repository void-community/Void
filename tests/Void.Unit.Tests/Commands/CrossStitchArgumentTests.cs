using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Void.Minecraft.Buffers;
using Void.Minecraft.Buffers.Extensions;
using Void.Minecraft.Commands.Brigadier;
using Void.Minecraft.Commands.Brigadier.ArgumentTypes;
using Void.Minecraft.Commands.Brigadier.Builder;
using Void.Minecraft.Commands.Brigadier.Registry;
using Void.Minecraft.Commands.Brigadier.Tree.Nodes;
using Void.Minecraft.Network;
using Void.Proxy.Plugins.Common.Services.Commands;
using Void.Proxy.Plugins.ModsSupport.CrossStitch;
using Xunit;

namespace Void.Unit.Tests.Commands;

public class CrossStitchArgumentTests
{
    private static readonly CommandExecutor ExecuteNothing = (context, cancellationToken) => ValueTask.FromResult(0);

    [Theory]
    [InlineData(-1, new byte[0])] // A type registered by class only, such as MineColonies' DeleteBuildingsArgumentType wrapped by PCF
    [InlineData(52, new byte[] { 1, 2, 3 })]
    public void UnwrapsToTheServersOwnParserId(int parserId, byte[] properties)
    {
        var protocolVersion = ProtocolVersion.MINECRAFT_1_21;
        var root = Deserialize(Serialize(Tree(new UnknownArgumentType(CrossStitchService.ModArgumentMapping, WrappedProperties(parserId, properties))), protocolVersion), protocolVersion);

        CrossStitchService.Unwrap(root, protocolVersion);

        // The player gets exactly what the server would send on a direct connection: its parser ID and properties.
        var direct = Tree(new UnknownArgumentType(new ArgumentSerializerMapping($"unknown:{parserId}", protocolVersion, parserId), properties));
        Assert.Equal(Serialize(direct, protocolVersion), Serialize(root, protocolVersion));
    }

    [Fact]
    public void UnwrapsToTheServersOwnIdentifierBefore119()
    {
        var protocolVersion = ProtocolVersion.MINECRAFT_1_16_4;
        var wrapped = new UnknownArgumentType(CrossStitchService.ModArgumentMapping, WrappedProperties("examplemod:building", [1, 2, 3]));
        var root = Deserialize(Serialize(Tree(wrapped), protocolVersion), protocolVersion);

        CrossStitchService.Unwrap(root, protocolVersion);

        var direct = Tree(new UnknownArgumentType(new ArgumentSerializerMapping("examplemod:building"), new byte[] { 1, 2, 3 }));
        Assert.Equal(Serialize(direct, protocolVersion), Serialize(root, protocolVersion));
    }

    [Fact]
    public void UnwrapsAnArgumentThatOtherNodesFollow()
    {
        // The tree's end doesn't fix the length of these wrapped properties, which the proxy then finds by trying lengths.
        var protocolVersion = ProtocolVersion.MINECRAFT_1_21;
        var wrapped = new UnknownArgumentType(CrossStitchService.ModArgumentMapping, WrappedProperties(52, [1, 2, 3]));
        var root = Deserialize(Serialize(TreeWithConfirmation(wrapped), protocolVersion), protocolVersion);

        CrossStitchService.Unwrap(root, protocolVersion);

        var direct = TreeWithConfirmation(new UnknownArgumentType(new ArgumentSerializerMapping("unknown:52", protocolVersion, 52), new byte[] { 1, 2, 3 }));
        Assert.Equal(Serialize(direct, protocolVersion), Serialize(root, protocolVersion));
    }

    [Fact]
    public void LeavesArgumentsItDidNotWrapAsTheServerSentThem()
    {
        var protocolVersion = ProtocolVersion.MINECRAFT_1_21;
        var modded = new UnknownArgumentType(new ArgumentSerializerMapping("unknown:300", protocolVersion, 300), new byte[] { 4, 5 });
        var damaged = new UnknownArgumentType(CrossStitchService.ModArgumentMapping, (byte[])[.. WrappedProperties(52, [1, 2, 3]), 0]);

        foreach (var argumentType in new[] { modded, damaged })
        {
            var tree = Serialize(Tree(argumentType), protocolVersion);
            var root = Deserialize(tree, protocolVersion);

            CrossStitchService.Unwrap(root, protocolVersion);
            Assert.Equal(tree, Serialize(root, protocolVersion));
        }
    }

    [Fact]
    public void LeavesOutOnlyArgumentsThatCannotBeEncoded()
    {
        var protocolVersion = ProtocolVersion.MINECRAFT_1_21;
        var root = Deserialize(Serialize(Tree(new UnknownArgumentType(CrossStitchService.ModArgumentMapping, WrappedProperties(-1, []))), protocolVersion), protocolVersion);
        CrossStitchService.Unwrap(root, protocolVersion);
        root.AddChild(LiteralArgumentBuilder.Create("broken").Then(RequiredArgumentBuilder.Create("value", new UnencodableArgumentType())).Build());

        var leftOut = new List<string>();
        var reread = Deserialize(new CommandTreeSerializer(protocolVersion, onArgumentLeftOut: (argument, reason) => leftOut.Add(argument.Name)).Serialize(root), protocolVersion);

        Assert.Equal("value", Assert.Single(leftOut));
        Assert.Empty(reread.GetChild("broken").Children);
        Assert.Equal("buildings", Assert.Single(reread.GetChild("colony").Children).Name);
    }

    private static RootCommandNode Tree(IArgumentType argumentType)
    {
        var root = new RootCommandNode();
        root.AddChild(LiteralArgumentBuilder.Create("colony").Then(RequiredArgumentBuilder.Create("buildings", argumentType).Executes(ExecuteNothing)).Build());

        return root;
    }

    private static RootCommandNode TreeWithConfirmation(IArgumentType argumentType)
    {
        var root = new RootCommandNode();
        var confirmation = LiteralArgumentBuilder.Create("confirm").Executes(ExecuteNothing);
        root.AddChild(LiteralArgumentBuilder.Create("colony").Then(RequiredArgumentBuilder.Create("buildings", argumentType).Then(confirmation)).Build());

        return root;
    }

    private static byte[] WrappedProperties(int parserId, byte[] properties)
    {
        var bytes = new byte[64];
        var writer = new BufferSpan(bytes);
        writer.WriteVarInt(parserId);
        writer.WriteByteArray(properties);

        return bytes[..writer.Position];
    }

    private static byte[] WrappedProperties(string identifier, byte[] properties)
    {
        var bytes = new byte[64];
        var writer = new BufferSpan(bytes);
        writer.WriteString(identifier);
        writer.WriteByteArray(properties);

        return bytes[..writer.Position];
    }

    private static RootCommandNode Deserialize(byte[] tree, ProtocolVersion protocolVersion)
    {
        return new CommandTreeSerializer(protocolVersion).Deserialize(tree);
    }

    private static byte[] Serialize(RootCommandNode root, ProtocolVersion protocolVersion)
    {
        return new CommandTreeSerializer(protocolVersion).Serialize(root);
    }

    private sealed class UnencodableArgumentType : IArgumentType
    {
        public IEnumerable<string> Examples => Enumerable.Empty<string>();

        public IArgumentValue Parse(StringReader reader) => throw new NotSupportedException();
    }
}
