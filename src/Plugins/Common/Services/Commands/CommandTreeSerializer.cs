using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using Void.Minecraft.Buffers;
using Void.Minecraft.Buffers.Exceptions;
using Void.Minecraft.Buffers.Extensions;
using Void.Minecraft.Commands.Brigadier;
using Void.Minecraft.Commands.Brigadier.ArgumentTypes;
using Void.Minecraft.Commands.Brigadier.Builder;
using Void.Minecraft.Commands.Brigadier.Context;
using Void.Minecraft.Commands.Brigadier.Registry;
using Void.Minecraft.Commands.Brigadier.Suggestion;
using Void.Minecraft.Commands.Brigadier.Tree;
using Void.Minecraft.Commands.Brigadier.Tree.Nodes;
using Void.Minecraft.Network;

namespace Void.Proxy.Plugins.Common.Services.Commands;

/// <summary>Reads and writes the command trees that servers send to players.</summary>
/// <param name="protocolVersion">The protocol version the trees are written for.</param>
/// <param name="argumentTypeIds">The IDs the server gave argument types, or <see langword="null"/> when it numbers them as the protocol does.</param>
public class CommandTreeSerializer(ProtocolVersion protocolVersion, ArgumentTypeIds? argumentTypeIds = null)
{
    #region Protocol Constants (https://minecraft.wiki/w/Java_Edition_protocol/Command_data#Node_Format)

    [Flags]
    public enum ProtocolCommandNodeType : byte
    {
        Root = 0x00,
        Literal = 0x01,
        Argument = 0x02
    }

    [Flags]
    private enum ProtocolCommandNodeFlags : byte
    {
        Default = ProtocolCommandNodeType.Root,
        NodeType = 0x03,
        IsExecutable = 0x04,
        HasRedirect = 0x08,
        HasSuggestionsType = 0x10,
        IsRestricted = 0x20
    }

    #endregion

    private static readonly CommandExecutor ExecuteNothing = (context, cancellationToken) => ValueTask.FromResult(0);
    private static readonly CommandRequirement RequireNothing = (context, cancellationToken) => ValueTask.FromResult(true);

    // Trees of large modpacks pass hundreds of kilobytes, while no packet may exceed the protocol's 8 MiB.
    private const int InitialNodesBufferSize = 128 * 1024;
    private const int MaximumNodesBufferSize = 8 * 1024 * 1024;

    /// <summary>
    /// Writes a command tree. Arguments of types that can't be written, such as ones of a plugin's own, are left out with what follows them.
    /// </summary>
    /// <param name="rootNode">The root of the tree, which stays as it is.</param>
    /// <param name="onArgumentLeftOut">Called with each argument that is left out, and the reason.</param>
    /// <returns>The tree, from its node count to its root index.</returns>
    public byte[] Serialize(RootCommandNode rootNode, Action<ArgumentCommandNode, Exception>? onArgumentLeftOut = null)
    {
        var indices = new Dictionary<CommandNode, int>(ReferenceEqualityComparer.Instance);
        NumberBreadthFirst([rootNode], indices, onArgumentLeftOut);

        var nodes = SerializeNodes(indices.Keys, indices);
        var output = new byte[nodes.Length + 10];
        var writer = new BufferSpan(output);

        writer.WriteVarInt(indices.Count);
        writer.Write(nodes);
        writer.WriteVarInt(indices[rootNode]);

        return output[..writer.Position];
    }

    /// <summary>Reads a command tree. Arguments of types the proxy doesn't know, such as ones mods register, keep their properties as the server wrote them.</summary>
    /// <param name="tree">The tree, from its node count to its root index.</param>
    /// <returns>The root of the tree.</returns>
    /// <exception cref="AggregateException">The tree can't be read, neither with only the types the proxy knows nor with others.</exception>
    public RootCommandNode Deserialize(byte[] tree)
    {
        try
        {
            var span = new BufferSpan(tree);
            var commands = span.ReadVarInt();

            // Each node takes at least one byte.
            if (commands > span.Remaining)
                throw new EndOfBufferException(span.Length, span.Position, commands);

            var nodes = new ProtocolCommandNode[commands];

            for (int i = 0; i < commands; i++)
                nodes[i] = DeserializeNode(ref span, i);

            var rootIndex = span.ReadVarInt();
            return Build(nodes, rootIndex);
        }
        catch (Exception exception)
        {
            try
            {
                return DeserializeWithUnknownArguments(tree);
            }
            catch (Exception unknownArgumentsException)
            {
                throw new AggregateException(exception, unknownArgumentsException);
            }
        }
    }

    /// <summary>
    /// Adds commands to a command tree the proxy couldn't read by rewriting only its root. Servers number the root first and write it with no
    /// name or argument type, so every other node stays byte for byte as the server wrote it, and the added commands are numbered after them.
    /// </summary>
    /// <param name="tree">The command tree as the server wrote it, from its node count to its root index.</param>
    /// <param name="commands">The root whose commands are added; a redirect to it leads to the tree's root.</param>
    /// <param name="onArgumentLeftOut">Called with each added argument that can't be written and is left out, and the reason.</param>
    /// <returns>The tree with the commands added, or <see langword="null"/> when the tree doesn't start with its root.</returns>
    public byte[]? Splice(byte[] tree, RootCommandNode commands, Action<ArgumentCommandNode, Exception>? onArgumentLeftOut = null)
    {
        int count, serverNodesStart;
        byte rootFlags;
        ReadOnlyMemory<int> rootChildren;

        try
        {
            var reader = new BufferSpan(tree);
            count = reader.ReadVarInt();
            rootFlags = reader.ReadUnsignedByte();
            rootChildren = reader.ReadVarIntArray();
            serverNodesStart = reader.Position;

            // The tree's last byte is its root index, which is 0 only when the root is the first node, and follows the root's own bytes.
            if ((rootFlags & (byte)ProtocolCommandNodeFlags.NodeType) != (byte)ProtocolCommandNodeType.Root || (rootFlags & (byte)ProtocolCommandNodeFlags.HasRedirect) != 0 || tree[^1] != 0 || serverNodesStart >= tree.Length)
                return null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }

        var indices = new Dictionary<CommandNode, int>(ReferenceEqualityComparer.Instance) { [commands] = 0 };
        NumberBreadthFirst(commands.Children, indices, onArgumentLeftOut, firstIndex: count);

        var addedCommands = commands.Children.Where(indices.ContainsKey).ToArray();

        var addedNodes = SerializeNodes(indices.Keys.Where(node => node != commands), indices);
        var output = new byte[tree.Length + addedNodes.Length + 32 + 5 * addedCommands.Length];
        var writer = new BufferSpan(output);

        writer.WriteVarInt(count + indices.Count - 1);
        writer.WriteUnsignedByte(rootFlags);
        writer.WriteVarInt(rootChildren.Length + addedCommands.Length);

        foreach (var child in rootChildren.Span)
            writer.WriteVarInt(child);

        foreach (var command in addedCommands)
            writer.WriteVarInt(indices[command]);

        writer.Write(tree.AsSpan(serverNodesStart, tree.Length - serverNodesStart - 1));
        writer.Write(addedNodes);
        writer.WriteVarInt(0);

        return output[..writer.Position];
    }

    private RootCommandNode DeserializeWithUnknownArguments(byte[] tree)
    {
        if (CommandTreeLayout.Find(tree, protocolVersion, argumentTypeIds) is not { } layout)
            throw new InvalidDataException("No layout of the command tree's nodes fits its argument types the proxy doesn't know.");

        var span = new BufferSpan(tree);
        var nodes = new ProtocolCommandNode[layout.Length];

        for (var i = 0; i < layout.Length; i++)
        {
            span.Position = layout[i].Start;
            nodes[i] = DeserializeNode(ref span, i, layout[i].HasUnknownArgument ? layout[i].PropertiesLength : null);
        }

        return Build(nodes, rootIndex: 0);
    }

    private static RootCommandNode Build(ProtocolCommandNode[] nodes, int rootIndex)
    {
        // Nodes name each other in any order, and can even be below themselves, so all of them are built before any are linked.
        var commandNodes = Array.ConvertAll(nodes, node => node.Build());

        for (var index = 0; index < nodes.Length; index++)
            nodes[index].Link(commandNodes[index], commandNodes);

        return commandNodes[rootIndex] as RootCommandNode ?? throw new InvalidDataException("Root node is not a instance of root command node!");
    }

    /// <summary>
    /// Numbers nodes in the order a breadth-first walk first meets them, children first and then the redirect, as servers do. Arguments that
    /// can't be written get no number.
    /// </summary>
    private void NumberBreadthFirst(IEnumerable<CommandNode> firstNodes, Dictionary<CommandNode, int> indices, Action<ArgumentCommandNode, Exception>? onArgumentLeftOut, int firstIndex = 0)
    {
        var queue = new Queue<CommandNode>(firstNodes);
        var leftOut = new HashSet<CommandNode>(ReferenceEqualityComparer.Instance);
        var scratch = new byte[InitialNodesBufferSize];
        var nextIndex = firstIndex;

        while (queue.TryDequeue(out var commandNode))
        {
            if (indices.ContainsKey(commandNode) || leftOut.Contains(commandNode))
                continue;

            // The proxy's commands are shared by all players, so the argument stays in the tree.
            if (commandNode is ArgumentCommandNode argumentCommandNode && !CanSerialize(argumentCommandNode, scratch, out var reason))
            {
                leftOut.Add(argumentCommandNode);
                onArgumentLeftOut?.Invoke(argumentCommandNode, reason);
                continue;
            }

            indices.Add(commandNode, nextIndex++);

            foreach (var childCommandNode in commandNode.Children)
                queue.Enqueue(childCommandNode);

            if (commandNode.RedirectTarget is not null)
                queue.Enqueue(commandNode.RedirectTarget);
        }
    }

    private byte[] SerializeNodes(IEnumerable<CommandNode> nodes, Dictionary<CommandNode, int> indices)
    {
        for (var size = InitialNodesBufferSize; size <= MaximumNodesBufferSize; size *= 2)
        {
            var output = ArrayPool<byte>.Shared.Rent(size);
            var span = new BufferSpan(output);

            try
            {
                foreach (var node in nodes)
                    SerializeNode(node, ref span, indices);

                return output[..span.Position];
            }
            catch (EndOfBufferException)
            {
                // The nodes need a bigger buffer.
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(output);
            }
        }

        throw new InvalidOperationException($"Command tree nodes don't fit in {MaximumNodesBufferSize} bytes.");
    }

    private bool CanSerialize(ArgumentCommandNode argumentCommandNode, byte[] scratch, [NotNullWhen(false)] out Exception? reason)
    {
        try
        {
            var buffer = new BufferSpan(scratch);
            ArgumentSerializerRegistry.Serialize(ref buffer, argumentCommandNode.Type, protocolVersion, argumentTypeIds);
            reason = null;
            return true;
        }
        catch (Exception exception)
        {
            reason = exception;
            return false;
        }
    }

    private void SerializeNode(CommandNode commandNode, ref BufferSpan buffer, Dictionary<CommandNode, int> indices)
    {
        var flags = commandNode switch
        {
            RootCommandNode => (ProtocolCommandNodeFlags)ProtocolCommandNodeType.Root,
            LiteralCommandNode => (ProtocolCommandNodeFlags)ProtocolCommandNodeType.Literal,
            ArgumentCommandNode => (ProtocolCommandNodeFlags)ProtocolCommandNodeType.Argument,
            _ => throw new ArgumentException($"Unexpected node type {commandNode.GetType()}")
        };

        if (commandNode.Executor is not null)
            flags |= ProtocolCommandNodeFlags.IsExecutable;

        var redirectIndex = 0;
        var hasRedirect = commandNode.RedirectTarget is not null && indices.TryGetValue(commandNode.RedirectTarget, out redirectIndex);

        if (hasRedirect)
            flags |= ProtocolCommandNodeFlags.HasRedirect;

        // A plugin that unloads meanwhile takes its suggestions away, and the flag must fit what follows
        var suggestions = (commandNode as ArgumentCommandNode)?.CustomSuggestions;

        if (suggestions is not null)
            flags |= ProtocolCommandNodeFlags.HasSuggestionsType;

        if (commandNode.Requirement == RequireNothing)
            flags |= ProtocolCommandNodeFlags.IsRestricted;

        buffer.WriteUnsignedByte((byte)flags);

        // Plugins can add and remove commands meanwhile, and the count must fit the children
        var children = commandNode.Children;

        buffer.WriteVarInt(children.Count(indices.ContainsKey));
        foreach (var childCommandNode in children)
        {
            if (indices.TryGetValue(childCommandNode, out var childIndex))
                buffer.WriteVarInt(childIndex);
        }

        if (hasRedirect)
            buffer.WriteVarInt(redirectIndex);

        switch (commandNode)
        {
            case LiteralCommandNode literalCommandNode:
                SerializeLiteralNode(ref buffer, literalCommandNode);
                break;
            case ArgumentCommandNode argumentCommandNode:
                SerializeArgumentNode(ref buffer, argumentCommandNode);
                break;
        }
        
        return;

        void SerializeLiteralNode(ref BufferSpan buffer, LiteralCommandNode literalCommandNode)
        {
            buffer.WriteString(literalCommandNode.Name);
        }

        void SerializeArgumentNode(ref BufferSpan buffer, ArgumentCommandNode argumentCommandNode)
        {
            buffer.WriteString(argumentCommandNode.Name);
            ArgumentSerializerRegistry.Serialize(ref buffer, argumentCommandNode.Type, protocolVersion, argumentTypeIds);

            if (suggestions is null)
                return;

            // Suggestions the server named are named again, and any other suggestions are asked of the server, which the proxy answers.
            if (suggestions.Target is NamedSuggestions namedSuggestions)
                buffer.Write(namedSuggestions.Type.Span);
            else
                CommandSuggestionType.WriteAskServer(ref buffer, protocolVersion);
        }
    }

    /// <param name="unknownPropertiesLength">For an argument of a type the proxy doesn't know, how long its properties are.</param>
    private ProtocolCommandNode DeserializeNode(ref BufferSpan buffer, int index, int? unknownPropertiesLength = null)
    {
        var flags = (ProtocolCommandNodeFlags)buffer.ReadUnsignedByte();
        var childrenIndices = buffer.ReadVarIntArray();
        var redirectToIndex = flags.HasFlag(ProtocolCommandNodeFlags.HasRedirect) ? buffer.ReadVarInt() : -1;

        var nodeType = (ProtocolCommandNodeType)(flags & ProtocolCommandNodeFlags.NodeType);

        return nodeType switch
        {
            ProtocolCommandNodeType.Root => DeserializeRootNode(),
            ProtocolCommandNodeType.Literal => DeserializeLiteralNode(ref buffer),
            ProtocolCommandNodeType.Argument => DeserializeArgumentNode(ref buffer),
            _ => throw new InvalidDataException($"Unexpected node type {nodeType}"),
        };

        ProtocolCommandNode DeserializeRootNode()
        {
            return new ProtocolCommandNode(index, nodeType, flags, childrenIndices, redirectToIndex);
        }

        ProtocolCommandNode DeserializeLiteralNode(ref BufferSpan buffer)
        {
            var name = LiteralArgumentBuilder.Create(buffer.ReadString());
            return new ProtocolCommandNode(index, nodeType, flags, childrenIndices, redirectToIndex, name);
        }

        ProtocolCommandNode DeserializeArgumentNode(ref BufferSpan buffer)
        {
            var name = buffer.ReadString();
            var argumentType = unknownPropertiesLength is { } length ? DeserializeUnknownArgument(ref buffer, length) : ArgumentSerializerRegistry.Deserialize(ref buffer, protocolVersion, argumentTypeIds);
            var argumentBuilder = RequiredArgumentBuilder.Create(name, argumentType);

            if (!flags.HasFlag(ProtocolCommandNodeFlags.HasSuggestionsType))
                return new ProtocolCommandNode(index, nodeType, flags, childrenIndices, redirectToIndex, argumentBuilder);

            if (argumentBuilder is null)
                throw new InvalidDataException($"Argument node has suggestions type but deserialized builder is not a {nameof(RequiredArgumentBuilder)}.");

            argumentBuilder.Suggests(new NamedSuggestions(CommandSuggestionType.Read(ref buffer, protocolVersion)).SuggestAsync);

            return new ProtocolCommandNode(index, nodeType, flags, childrenIndices, redirectToIndex, argumentBuilder);
        }

        UnknownArgumentType DeserializeUnknownArgument(ref BufferSpan buffer, int length)
        {
            ArgumentSerializerRegistry.TryDecodeParserMapping(ref buffer, protocolVersion, out var mapping, argumentTypeIds);
            return new UnknownArgumentType(mapping, buffer.Read(length).ToArray());
        }
    }

    /// <summary>
    /// Suggestions a server named for an argument, such as minecraft:available_sounds, which clients list themselves. Each node gets its own
    /// provider, so its name goes back to the client unchanged.
    /// </summary>
    private sealed record NamedSuggestions(ReadOnlyMemory<byte> Type)
    {
        public ValueTask<Suggestions> SuggestAsync(CommandContext context, SuggestionsBuilder builder, CancellationToken cancellationToken)
        {
            return builder.BuildAsync(cancellationToken);
        }
    }

    private record ProtocolCommandNode(int Index, ProtocolCommandNodeType Type, ProtocolCommandNodeFlags Flags, ReadOnlyMemory<int> Children, int RedirectTo, ArgumentBuilder? ArgumentBuilder = null)
    {
        public CommandNode Build()
        {
            if (Type is ProtocolCommandNodeType.Root)
                return new RootCommandNode();

            if (ArgumentBuilder is null)
                throw new InvalidOperationException($"{Type} node has no argument builder.");

            if (Flags.HasFlag(ProtocolCommandNodeFlags.IsExecutable))
                ArgumentBuilder.Executes(ExecuteNothing);

            if (Flags.HasFlag(ProtocolCommandNodeFlags.IsRestricted))
                ArgumentBuilder.Requires(RequireNothing);

            return ArgumentBuilder.Build();
        }

        public void Link(CommandNode commandNode, CommandNode[] commandNodes)
        {
            Validate(commandNodes);

            if (RedirectTo is not -1)
                commandNode.RedirectTarget = commandNodes[RedirectTo];

            // Some servers, such as Minestom, send several children of the same name, which AddChild would merge.
            commandNode.Children = Array.ConvertAll(Children.ToArray(), childIndex => commandNodes[childIndex]);
        }

        private void Validate(CommandNode[] commandNodes)
        {
            foreach (var child in Children.Span)
                if (child < 0 || child >= commandNodes.Length)
                    throw new InvalidOperationException($"Node points to non-existent index {child}.");

            if (RedirectTo is not -1)
                if (RedirectTo < 0 || RedirectTo >= commandNodes.Length)
                    throw new InvalidOperationException($"Redirect node points to non-existent index {RedirectTo}.");
        }
    }
}
