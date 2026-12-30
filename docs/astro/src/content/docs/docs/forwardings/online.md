---
title: Online (Private Key)
description: Learn how to configure the Online (Private Key) forwarding.
sidebar:
  order: 3
---

Online (Private Key) forwarding is a type of forwarding player data developed by [**Void**](https://github.com/caunt/Void).

:::tip
This forwarding is the hardest to set up, but does not break official Mojang authentication and enables Minecraft Encryption with the server.
:::

:::note[Mods]
Online (Private Key) forwarding is not supported by mod loaders, and currently has no community implementations.  
However, there are [**examples**](https://github.com/caunt/Void/blob/main/src/Servers/Bukkit/src/main/java/net/caunt/thevoid/EntryPoint.java) on how to enable it with **any** Minecraft server, including modded.
:::

:::caution[Limitations]
- You have to install a plugin, mod, or server with built-in implementation.
- A player that has already joined a server can be redirected to an online server only since Minecraft 1.20.5, see [**Redirections**](#redirections).
- Without the server's private key, the proxy can't read the player's packets. The proxy's commands, such as `/server`, and plugins that use packets then don't work for the player.
:::

## Configuration
As there is no community implementation yet, you need a plugin on both the server and the proxy.

First, obtain the server's private key that Minecraft uses for authentication and encryption.

```java
// Plugin.java
package net.caunt.thevoid;

import org.bukkit.Bukkit;
import org.bukkit.plugin.java.JavaPlugin;

import java.lang.reflect.InvocationTargetException;
import java.security.KeyPair;

public final class EntryPoint extends JavaPlugin {

    @Override
    public void onEnable() {
        var logger = getLogger();

        try {
            var server = Bukkit.getServer();
            var craftServerClass = server.getClass();
            var getDedicatedServerMethod = craftServerClass.getMethod("getServer");
            var dedicatedServer = getDedicatedServerMethod.invoke(server);
            var dedicatedServerClass = dedicatedServer.getClass();
            var getKeyPairMethod = dedicatedServerClass.getMethod("getKeyPair");

            var keyPair = (KeyPair)getKeyPairMethod.invoke(dedicatedServer);
            var publicKey = keyPair.getPublic();
            var privateKey = keyPair.getPrivate();

            logger.info("Public Key (Hex): " + bytesToHex(publicKey.getEncoded()));
            logger.info("Private Key (Hex): " + bytesToHex(privateKey.getEncoded()));
        } catch (NoSuchMethodException | IllegalAccessException | InvocationTargetException e) {
            throw new RuntimeException(e);
        }
    }

    public static String bytesToHex(byte[] bytes) {
        StringBuilder hexString = new StringBuilder();
        for (byte b : bytes) {
            String hex = Integer.toHexString(0xff & b);
            if (hex.length() == 1) {
                hexString.append('0');
            }
            hexString.append(hex);
        }
        return hexString.toString();
    }
}
```

:::note[Minecraft 26.4 and newer]
The server has no `getKeyPair` anymore. It keeps an X25519 key pair in the private `keyPair` field of `MinecraftServer.connectionPeerFactory()`, and makes a new pair when a player logs in more than `key-rotation-period-seconds` of `server.properties` (60 by default) after it made the last one, or at every login when that is `0`. So read the key again each time Void asks for it. With another key than the one of the player's login, Void can't read the player's packets and logs a warning.
:::

Next, send the private key to your proxy plugin over a secure channel.

:::caution[Security]
Never expose the key publicly or you risk compromising the server.
:::

Finally, provide the key to [**Void**](https://github.com/caunt/Void) when the player connects so the proxy can decrypt traffic and offer its protocol API.

Void will automatically search for the private key if [**AuthenticationSide**](/reference/Void.Proxy.Api.Events.Authentication.AuthenticationSide) is set to `Server`.

```csharp
[Subscribe(PostOrder.Last)]
public void OnAuthenticationStarting(AuthenticationStartingEvent @event)
{
    if (@event.Link.Server.Name is not "lobby")
        return;

    // Ensure Void targets authentication to the server side,
    // allowing the player to authenticate with the server.
    @event.Result = AuthenticationSide.Server;
}

[Subscribe]
public async ValueTask OnSearchServerPrivateKey(SearchServerPrivateKeyEvent @event)
{
    if (@event.Server.Name is not "lobby")
        return;

    // Retrieve the private key from your server plugin or mod.
    byte[] privateKey = await ValueTask.FromResult(...);
    @event.Result = privateKey;
}
```

## Player profile

The server verifies the player, and Void doesn't. So the player has no `Profile` until the server has logged it in, whatever name its game starts the login with.

- With the server's private key, Void reads the profile that the server logs the player in with, and the player's `Profile` becomes that one: the verified name, the UUID and the properties.
- Without the key, Void can't read what the server answers. The player then never has a `Profile`: Void's log names it by its address, and nothing finds it by its name.
- Void takes the server's word for that profile. A player that has it joins every other server as logged in already, also one that Void logs players in to itself.

## Redirections

A server logs in only a player that connects anew. So to redirect a player that has already joined a server to a server with `AuthenticationSide` set to `Server`, Void transfers the player's game to the address the game connected to Void with. The game connects again, and Void sends it to that server, which logs it in.

- Games know the [**Transfer packet**](https://minecraft.wiki/w/Java_Edition_protocol/Packets#Transfer_(configuration)) since Minecraft 1.20.5. An older game can't be redirected to such a server.
- The address the game connected with has to lead to the same Void again. Another Void behind that address doesn't know the transfer, and sends the player to the server a new player joins.
- The game closes its connection for the move, and Void closes it after `KickTimeout` milliseconds when the game doesn't. So plugins see the player disconnect, and a new player connect and join the server. `ILinkService.ConnectAsync` ends as for every player that has left, with a `StreamClosedException`.
- A player that a server kicked is told why once it has joined the next server, as without a transfer. Essentials does that.
- The game has 30 seconds to connect again. A game that comes later joins the server a new player joins.
