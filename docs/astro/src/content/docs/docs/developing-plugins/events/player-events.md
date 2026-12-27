---
title: Player Events
description: Learn types of Player Events.
---

[**PlayerConnectingEvent**](/reference/Void.Proxy.Api.Events.Player.PlayerConnectingEvent) is the very first event that is triggered when a player connects to the server.
It is used to create a new player instance and set up the player context with [**scoped services**](/docs/developing-plugins/services/scoped).
Do not change the `Result` property of this event until you are very sure what you are doing.
You can use this event to modify the player instance implementation.
```csharp
class PlayerConnectingEvent(TcpClient Client, Func<IPlayer, IServiceProvider> GetServices) : IEventWithResult<IPlayer>;
```

[**PlayerConnectedEvent**](/reference/Void.Proxy.Api.Events.Player.PlayerConnectedEvent) tells when a player is connected to the proxy.
```csharp
class PlayerConnectedEvent(IPlayer Player) : IScopedEvent;
```

[**PlayerDisconnectedEvent**](/reference/Void.Proxy.Api.Events.Player.PlayerDisconnectedEvent) tells when a player is disconnected from the proxy.
When the proxy stops, it waits for your handlers of this event, for example while they save the player's data, and then for your scoped services of the player to be disposed. For players who had already left, it waits up to `KickTimeout` for both, and then cancels the token of your handlers. For players it kicks, it can wait longer, until your handlers are done.
```csharp
class PlayerDisconnectedEvent(IPlayer Player) : IScopedEvent;
```

[**PlayerKickEvent**](/reference/Void.Proxy.Api.Events.Player.PlayerKickEvent) triggers protocol plugins to send the `Disconnect` packet to the client.
Players that haven't sent anything yet, such as port scanners, are disconnected without this event.
Property `Result` tells whether the packet was sent successfully.
Do not change the `Result` property of this event until you are very sure what you are doing.
```csharp
class PlayerKickEvent(IPlayer Player, string? Text = null) : IScopedEventWithResult<bool>;
```

[**PlayerSearchServerEvent**](/reference/Void.Proxy.Api.Events.Player.PlayerSearchServerEvent) helps determine the server that the player should connect to.
You can rely on this event to redirect the player to a different server.  
Just close the `ILink.ServerChannel` network channel, and the player instance will start searching for a new server.
```csharp
class PlayerSearchServerEvent(IPlayer Player) : IScopedEventWithResult<IServer>;
```
