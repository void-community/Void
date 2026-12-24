using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Void.Minecraft.Commands.Brigadier.Builder;
using Void.Minecraft.Commands.Brigadier.Context;
using Void.Minecraft.Commands.Brigadier.Suggestion;
using Void.Minecraft.Commands.Brigadier.Tree.Nodes;
using Void.Proxy.Api.Commands;

namespace Void.Minecraft.Commands.Brigadier.Tree;

/// <summary>Provides shared storage, traversal, access checks, and ambiguity analysis for command-tree nodes.</summary>
/// <param name="executor">The executor selected when parsing ends at this node.</param>
/// <param name="requirement">The source access requirement.</param>
/// <param name="redirectTarget">The redirect target.</param>
/// <param name="redirectModifier">The redirected-source modifier.</param>
/// <param name="isForks">Whether redirection forks execution.</param>
public abstract class CommandNode(CommandExecutor? executor = null, CommandRequirement? requirement = null, CommandNode? redirectTarget = null, RedirectModifier? redirectModifier = null, bool isForks = false) : ICommandNode
{
    // Plugins add and remove commands when they load and unload. At the same time, players' commands are parsed and copied.
    // So the children are kept in an array that is never changed. Every change replaces the array with a new one.
    // A reader gets the children as they were at one moment, in the order they were added.
    private CommandNode[] _children = [];

    /// <summary>Gets or sets whether redirection forks execution.</summary>
    public bool IsForks { get; set; } = isForks;
    /// <summary>Gets or sets the source access requirement.</summary>
    public CommandRequirement? Requirement { get; set; } = requirement;
    /// <summary>Gets or sets the command executor.</summary>
    public CommandExecutor? Executor { get; set; } = executor;
    /// <summary>Gets or sets the redirect target.</summary>
    public CommandNode? RedirectTarget { get; set; } = redirectTarget;
    /// <summary>Gets or sets the redirected-source modifier.</summary>
    public RedirectModifier? RedirectModifier { get; set; } = redirectModifier;
    /// <summary>Gets or sets the child nodes, in order. Setting them replaces all children and keeps nodes of the same name apart. Use <see cref="AddChild"/> and <see cref="RemoveChild"/> for a node that others change too.</summary>
    /// <exception cref="InvalidOperationException">One of the nodes is a root node.</exception>
    public IEnumerable<CommandNode> Children
    {
        get => Volatile.Read(ref _children);
        set
        {
            CommandNode[] children = [.. value];

            if (Array.Exists(children, child => child is RootCommandNode))
                throw new InvalidOperationException("A root command node cannot be a child of another node.");

            Volatile.Write(ref _children, children);
        }
    }

    /// <summary>Gets the name used to index this node under its parent.</summary>
    public abstract string Name { get; }
    /// <summary>Gets the fragment displayed in command usage.</summary>
    public abstract string UsageText { get; }
    /// <summary>Gets representative inputs used for ambiguity analysis.</summary>
    public abstract IEnumerable<string> Examples { get; }
    /// <summary>Gets the key used when ordering nodes.</summary>
    protected abstract string SortedKey { get; }

    /// <summary>Adds or merges a child by name.</summary>
    /// <param name="node">The child to add.</param>
    /// <remarks>When a same-name child exists, a non-null executor and all grandchildren are merged into that existing node; other metadata is retained.</remarks>
    /// <exception cref="InvalidOperationException"><paramref name="node"/> is a root node.</exception>
    public void AddChild(CommandNode node)
    {
        if (node is RootCommandNode)
            throw new InvalidOperationException("Cannot add root node as child.");

        CommandNode[] children;
        CommandNode? child;

        // Try again if another thread changed the children in the meantime.
        do
        {
            children = Volatile.Read(ref _children);
            child = Array.Find(children, existing => existing.Name == node.Name);
        }
        while (child is null && Interlocked.CompareExchange(ref _children, [.. children, node], children) != children);

        if (child is null)
            return;

        if (node.Executor is not null)
            child.Executor = node.Executor;

        foreach (var grandChild in node.Children)
            child.AddChild(grandChild);
    }

    /// <summary>Evaluates this node's access requirement.</summary>
    /// <param name="source">The command source.</param>
    /// <param name="cancellationToken">A token that may cancel the requirement.</param>
    /// <returns><see langword="true"/> when no requirement exists or it permits the source.</returns>
    public async ValueTask<bool> CanUseAsync(ICommandSource source, CancellationToken cancellationToken)
    {
        if (Requirement is null)
            return true;

        return await Requirement(source, cancellationToken);
    }

    /// <summary>Recursively reports sibling pairs whose examples are accepted by one another.</summary>
    /// <param name="consumer">The callback receiving the parent, child pair, and overlapping examples.</param>
    public void FindAmbiguities(AmbiguousConsumer consumer)
    {
        var matches = new HashSet<string>();

        foreach (var child in Children)
        {
            foreach (var sibling in Children)
            {
                if (child == sibling)
                    continue;

                foreach (var input in child.Examples)
                {
                    if (sibling.IsValidInput(input))
                        matches.Add(input);
                }

                if (matches.Count > 0)
                {
                    consumer(this, child, sibling, matches);
                    matches.Clear();
                }
            }

            child.FindAmbiguities(consumer);
        }
    }

    /// <summary>Gets the first child of an exact name.</summary>
    /// <param name="name">The child name.</param>
    /// <returns>The child node.</returns>
    /// <exception cref="KeyNotFoundException">No child has that name.</exception>
    public CommandNode GetChild(string name)
    {
        return Array.Find(Volatile.Read(ref _children), child => child.Name == name) ?? throw new KeyNotFoundException($"No child is named {name}.");
    }

    /// <summary>Removes every child of a name. Parsing no longer matches them after that.</summary>
    /// <param name="name">The child name.</param>
    /// <returns>Whether the node had a child of that name.</returns>
    public bool RemoveChild(string name)
    {
        CommandNode[] children;
        CommandNode[] remaining;

        // Try again if another thread changed the children in the meantime.
        do
        {
            children = Volatile.Read(ref _children);
            remaining = Array.FindAll(children, child => child.Name != name);
        }
        while (remaining.Length != children.Length && Interlocked.CompareExchange(ref _children, remaining, children) != children);

        return remaining.Length != children.Length;
    }

    /// <summary>Selects a same-text literal when present, otherwise returns argument children.</summary>
    /// <param name="reader">The reader used to inspect the next space-delimited token; its cursor is restored.</param>
    /// <returns>The literal singleton or all argument nodes.</returns>
    public IEnumerable<CommandNode> GetRelevantNodes(StringReader reader)
    {
        var children = Volatile.Read(ref _children);

        if (Array.Exists(children, child => child is LiteralCommandNode))
        {
            var cursor = reader.Cursor;

            while (reader.CanRead && reader.Peek != ' ')
                reader.Skip();

            var text = reader.Source[cursor..reader.Cursor];
            reader.Cursor = cursor;

            if (Array.Find(children, child => child is LiteralCommandNode && child.Name == text) is { } literal)
                return [literal];
        }

        return [.. children.OfType<ArgumentCommandNode>()];
    }

    /// <summary>Creates a builder initialized from this node.</summary>
    /// <returns>The configured builder.</returns>
    public abstract IArgumentBuilder<CommandNode> CreateBuilder();
    /// <summary>Determines whether this node can consume a complete sample input.</summary>
    /// <param name="input">The sample input.</param>
    /// <returns>Whether the input is valid.</returns>
    public abstract bool IsValidInput(string input);
    /// <summary>Lists completions for this node.</summary>
    /// <param name="context">The parsed context.</param>
    /// <param name="builder">The suggestion builder.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The suggestions.</returns>
    public abstract ValueTask<Suggestions> ListSuggestionsAsync(CommandContext context, SuggestionsBuilder builder, CancellationToken cancellationToken);
    /// <summary>Parses this node and records its result in a context builder.</summary>
    /// <param name="reader">The input reader.</param>
    /// <param name="context">The parse context builder.</param>
    public abstract void Parse(StringReader reader, CommandContextBuilder context);
}
