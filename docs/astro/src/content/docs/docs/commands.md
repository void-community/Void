---
title: Commands
description: Commands the proxy itself provides, from its console or a player's chat.
---

The proxy provides these commands itself, so they work with no plugin loaded. Plugins add more, such as those of [**Essentials**](/docs/essentials/).

## Managing plugins at runtime

The `/plugins` command manages plugins while the proxy runs, from the console or from a player's chat, and answers whoever ran it.

- `/plugins` lists the loaded plugin containers.
- `/plugins load <name>` loads a plugin from the `plugins` directory or one of those built into the proxy. A file in `plugins` is loaded in place of the built-in plugin of the same name. A plugin that fails to load isn't kept, and can be loaded again once it's fixed.
- `/plugins unload <name>` unloads a loaded plugin container.
- `/plugins reload <name>` unloads a loaded plugin container and loads it again. It refuses a plugin that `/plugins load` can't load, such as one given with `--plugin` or `VOID_PLUGINS`, rather than only unload it.

A name matches the container named exactly so, ignoring case, or else the only container whose name contains it, so `/plugins reload essentials` reloads `Void.Proxy.Plugins.Essentials.dll`. Pressing Tab suggests the names each subcommand takes.

Players who can't keep playing without a plugin are kicked as it unloads, with the reason:

- Unloading the plugin that supports a player's Minecraft version kicks the player with "Void unloaded support for your Minecraft version (…)".
- Unloading `Void.Proxy.Plugins.ModsSupport.Forge.dll` kicks players who joined with Forge or NeoForge with "Void unloaded support for your mods". Players without mods keep playing.

Other players keep playing through a reload.
