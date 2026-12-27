---
title: Commands
description: Learn how to define and listen to commands.
---

Commands help users and administrators interact with the proxy and plugins.

## Defining a command
Inject [**ICommandService**](/reference/Void.Proxy.Api.Commands.ICommandService) service to begin working with commands.  
Commands are registered with the `Register` method in [**Mojang Brigadier**](https://github.com/Mojang/brigadier/)-like style.

```csharp
class MyService(ICommandService commands)
{
    public void RegisterCommands()
    {
        commands.Register(builder => builder
            .Literal("hello")
            .Executes(HelloAsync));
    }

    private async ValueTask<int> HelloAsync(CommandContext context, CancellationToken cancellationToken)
    {
        // Commands are triggered by console, plugins, players, or anything.
        // The source shows the answer where it reads it: a player in chat, the console in its log.
        await context.Source.SendMessageAsync("Hello, World!", cancellationToken);
        return 0;
    }
}
```

## Manually triggering a command
You can trigger a command execution manually with `ExecuteAsync` method.
A command source receives the answers of the commands it runs in `SendMessageAsync`.
```csharp
class MyService(ICommandService commands, ILogger<MyService> logger) : ICommandSource
{
    public async ValueTask TriggerCommandAsync(CancellationToken cancellationToken)
    {
        ICommandSource commandSource = this;
        string command = "hello";

        await commands.ExecuteAsync(commandSource, command, cancellationToken);
    }

    public ValueTask SendMessageAsync(string message, CancellationToken cancellationToken)
    {
        logger.LogInformation("Command answered: {Message}", message);
        return ValueTask.CompletedTask;
    }
}
```

A player is a command source as well. When the proxy doesn't have the command, the player's server gets it, as if the player had typed it.
```csharp
await commands.ExecuteAsync(player, "spawn", cancellationToken);
```

:::caution
On Minecraft 1.19.3 to 1.20.4, don't run commands that send a chat message for a player, such as `/me`, `/msg` or `/say`. The server wants the
player's signature on the message, which only the game can make. Without it, the server disconnects a player that signs its chat, or stops
accepting its chat messages.

Players on Minecraft 1.19 to 1.19.2 can't run commands of the server this way.
:::

## Command suggestions
You can request suggestions for a command with the `SuggestAsync` method.
```csharp
class MyService(ICommandService commands) : ICommandSource
{
    public async ValueTask SuggestCommandAsync(CancellationToken cancellationToken)
    {
        ICommandSource commandSource = this;
        string command = "he";
        
        var suggestions = await commands.SuggestAsync(command, commandSource, cancellationToken);
        var variants = suggestions.Select(suggestion => suggestion.Text);
        // variants contain "hello"
    }

    public ValueTask SendMessageAsync(string message, CancellationToken cancellationToken)
    {
        return ValueTask.CompletedTask;
    }
}
```

## Command arguments
You can define optional command arguments with `Argument` method.
```csharp
class MyService(ICommandService commands)
{
    public void RegisterCommands()
    {
        commands.Register(builder => builder
            .Literal("hello")
            .Then(builder => builder
                .Argument("name", Arguments.String())
                .Executes(HelloAsync)));
    }

    private async ValueTask<int> HelloAsync(CommandContext context, CancellationToken cancellationToken)
    {
        // Arguments are optional
        if (!context.TryGetArgument<string>("name", out var name))
            name = "World";
        
        await context.Source.SendMessageAsync($"Hello, {name}!", cancellationToken);
        return 0;
    }
}
```

:::note
Players only know the argument types of the game. The proxy leaves arguments of a type you implement yourself, and everything after them, out of
the commands it sends to players. So the game doesn't suggest them, but the command still runs when a player types them.
:::

## Complex Command Example
```csharp
class MyService(ICommandService commands)
{
    // Register a `slot` command to change player held item slot
    public void RegisterCommands()
    {
        commands.Register(builder => builder
            .Literal("slot")
            .Executes(SlotCommandAsync)
            .Then(builder => builder
                .Argument("index", Arguments.Integer())
                .Executes(SlotCommandAsync)));
    }

    private async ValueTask<int> SlotCommandAsync(CommandContext context, CancellationToken cancellationToken)
    {
        if (context.Source is not IPlayer player)
        {
            await context.Source.SendMessageAsync("This command can be executed only by a player", cancellationToken);
            return 1;
        }

        if (!context.TryGetArgument<int>("index", out var slot))
        {
            // If the slot argument is not provided, we will use a random one
            slot = Random.Shared.Next(0, 9);
        }

        await player.SendChatMessageAsync($"Your held item slot is changed to {slot}", cancellationToken);
        await player.SendPacketAsync(new SetHeldItemClientboundPacket { Slot = slot }, cancellationToken);
        return 0;
    }
}
```