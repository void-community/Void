using Void.Minecraft.Commands.Brigadier.Registry;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Players;

namespace Void.Proxy.Plugins.Common.Events;

/// <summary>The server a player joins synced the IDs it gave command argument types, which its command trees are read and written with.</summary>
public record ArgumentTypeIdsSyncedEvent(IPlayer Player, ArgumentTypeIds ArgumentTypeIds) : IScopedEvent;
