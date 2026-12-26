using System;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Registries.Transformations.Extensions;
using Void.Minecraft.Network.Registries.Transformations.Mappings;
using Void.Proxy.Plugins.Common.Network.Packets.Clientbound;
using Void.Proxy.Plugins.Common.Network.Registries.Transformations;
using Xunit;

namespace Void.Unit.Tests.Network.Registries;

public class MinecraftPacketTransformationsRegistryTests
{
    [Fact]
    public void TransformationsCanBeRegisteredAgainWhenTheyAreTheSame()
    {
        MinecraftPacketTransformationMapping[] transformations =
        [
            new(ProtocolVersion.MINECRAFT_1_21, ProtocolVersion.MINECRAFT_1_21_2, _ => { }),
            new(ProtocolVersion.MINECRAFT_1_21_2, ProtocolVersion.MINECRAFT_1_21, _ => { })
        ];

        var registry = new MinecraftPacketTransformationsRegistry();
        registry.RegisterTransformations<ChatMessagePacket>(ProtocolVersion.MINECRAFT_1_21, transformations);
        registry.RegisterTransformations<ChatMessagePacket>(ProtocolVersion.MINECRAFT_1_21, transformations);

        Assert.True(registry.TryGetFor(typeof(ChatMessagePacket), TransformationType.Upgrade, out var upgrades));
        Assert.Equal([transformations[0].Transformation], upgrades);
        Assert.Throws<ArgumentException>(() => registry.RegisterTransformations<ChatMessagePacket>(ProtocolVersion.MINECRAFT_1_21, transformations[0], transformations[1] with { Transformation = _ => { } }));
        Assert.Throws<ArgumentException>(() => registry.RegisterTransformations<ChatMessagePacket>(ProtocolVersion.MINECRAFT_1_21, transformations[0] with { Transformation = _ => { } }, transformations[1]));
    }
}
