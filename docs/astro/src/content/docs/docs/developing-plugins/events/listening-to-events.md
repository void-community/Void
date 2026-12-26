---
title: Listening to Events
description: Learn how to listen to events in your plugin.
sidebar:
  order: 1
---

Events are a great way to communicate between different plugins and the proxy.
They allow you to respond to specific actions or changes in the game, such as [**a player joining or leaving**](/docs/developing-plugins/events/player-events).

## Subscribing to events
You can subscribe to events by applying the [**Subscribe**](/reference/Void.Proxy.Api.Events.SubscribeAttribute) attribute to a method in your class that implements the [**IEventListener**](/reference/Void.Proxy.Api.Events.IEventListener) interface.
```csharp
public class MyPlugin : IPlugin
{
    [Subscribe]
    public void OnPlayerConnected(PlayerConnectedEvent @event)
    {
        // Handle the event here
    }
}
```

:::tip
The [**IPlugin**](/reference/Void.Proxy.Api.Plugins.IPlugin) interface inherits [**IEventListener**](/reference/Void.Proxy.Api.Events.IEventListener) itself, so you can subscribe to events directly in your plugin class.
However, in most cases, you must implement the [**IEventListener**](/reference/Void.Proxy.Api.Events.IEventListener) interface on your classes.
:::

## Async Events
Most player interactions happen asynchronously. Mark your event handlers `async` and accept a `CancellationToken` from the proxy. Pass this token to any async methods you call. It is also canceled when your plugin unloads, so a handler that is still waiting then doesn't keep your plugin loaded. Don't pass it to work that has to finish, such as saving a player's data.
```csharp
[Subscribe]
public async ValueTask OnPlayerConnected(PlayerConnectedEvent @event, CancellationToken cancellationToken)
{
    // It is highly recommended to pass the cancellation token to all async methods you call.
    // This helps the proxy correctly manage the player network lifetime.
    await @event.Player.KickAsync("You are not allowed to join this server.", cancellationToken);
}
```

## Listening to events
For your managed services, include the [**IEventListener**](/reference/Void.Proxy.Api.Events.IEventListener) interface on your service class.
```csharp
public class MySingletonService : IEventListener
{
    [Subscribe]
    public void OnPlayerConnected(PlayerConnectedEvent @event)
    {
    }
}
```

## Listening to events in Scoped services
Just like with other services, you should implement the [**IEventListener**](/reference/Void.Proxy.Api.Events.IEventListener) interface on your scoped service class.
However, listening to events in [**scoped services**](/docs/developing-plugins/services/scoped) is a bit different.
Scoped events are filtered by the player context, so you will only receive events that are relevant to the player that owns the service.
All other types of events will not be filtered, since they are not scoped.
Scoped event filtering can be disabled by applying `bypassScopedFilter: true` to the [**Subscribe**](/reference/Void.Proxy.Api.Events.SubscribeAttribute) attribute.
```csharp
public class MyScopedService(IPlayerContext context, ILogger<MyScopedService> logger) : IEventListener
{
    [Subscribe]
    public void OnPlayerConnected(PlayerConnectedEvent @event)
    {
        // Code here will be executed only when @event.Player and context.Player are the same player.
        logger.LogInformation("Player {Player} is in its own context? {Result}", @event.Player.Name, @event.Player == context.Player);
    }

    [Subscribe(bypassScopedFilter: true)]
    public void OnPlayerConnected(PlayerConnectedEvent @event)
    {
        // Code here will be executed for all players in all scopes.
    }
}
```
