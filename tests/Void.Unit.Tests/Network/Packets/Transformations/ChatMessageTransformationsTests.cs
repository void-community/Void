using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Void.Minecraft.Buffers;
using Void.Minecraft.Components.Text;
using Void.Minecraft.Components.Text.Colors;
using Void.Minecraft.Components.Text.Events;
using Void.Minecraft.Components.Text.Events.Actions;
using Void.Minecraft.Components.Text.Events.Actions.Click;
using Void.Minecraft.Components.Text.Events.Actions.Hover;
using Void.Minecraft.Components.Text.Properties;
using Void.Minecraft.Components.Text.Serializers;
using Void.Minecraft.Nbt.Tags;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Registries.Transformations.Extensions;
using Void.Minecraft.Network.Registries.Transformations.Mappings;
using Void.Minecraft.Profiles;
using Void.Proxy.Plugins.Common.Network.Messages.Binary;
using Void.Proxy.Plugins.Common.Network.Packets.Clientbound;
using Void.Proxy.Plugins.Common.Network.Packets.Transformations;
using Void.Proxy.Plugins.Common.Network.Registries.Transformations.Mappings;
using Void.Proxy.Plugins.Common.Network.Streams.Packet;
using Xunit;

namespace Void.Unit.Tests.Network.Packets.Transformations;

public class ChatMessageTransformationsTests
{
    private static readonly Uuid EntityId = Uuid.Parse("5f8eb73b-25be-4c5a-a50f-d27d65e30ca0");

    // The messages are what official servers send for a "tellraw" command.
    [Theory]
    [InlineData(47, """{"clickEvent":{"action":"open_url","value":"https://example.com"},"text":"T"}""")]
    [InlineData(47, """{"hoverEvent":{"action":"show_achievement","value":"achievement.openInventory"},"text":"T"}""")]
    [InlineData(47, """{"hoverEvent":{"action":"show_item","value":"{id:\"minecraft:wool\",Count:3b,Damage:14s}"},"text":"T"}""")]
    [InlineData(340, """{"hoverEvent":{"action":"show_item","value":{"text":"{id:\"minecraft:wool\",Count:3b,Damage:14s}"}},"text":"T"}""")]
    [InlineData(340, """{"hoverEvent":{"action":"show_text","value":{"color":"red","text":"a"}},"text":"T"}""")]
    [InlineData(578, """{"clickEvent":{"action":"run_command","value":"/help"},"text":"T"}""")]
    [InlineData(578, """{"clickEvent":{"action":"change_page","value":"2"},"text":"T"}""")]
    [InlineData(578, """{"hoverEvent":{"action":"show_entity","value":{"text":"{type:\"minecraft:pig\",id:\"5f8eb73b-25be-4c5a-a50f-d27d65e30ca0\"}"}},"text":"T"}""")]
    [InlineData(754, """{"clickEvent":{"action":"copy_to_clipboard","value":"x"},"text":"T"}""")]
    [InlineData(754, """{"hoverEvent":{"action":"show_text","contents":{"color":"red","text":"a"}},"text":"T"}""")]
    [InlineData(754, """{"hoverEvent":{"action":"show_item","contents":{"count":3,"id":"minecraft:stone","tag":"{Damage:1}"}},"text":"T"}""")]
    [InlineData(754, """{"hoverEvent":{"action":"show_item","value":"{id:\"minecraft:stone\",Count:3b}"},"text":"T"}""")]
    [InlineData(758, """{"hoverEvent":{"action":"show_entity","contents":{"id":"5f8eb73b-25be-4c5a-a50f-d27d65e30ca0","name":{"text":"Pig"},"type":"minecraft:pig"}},"text":"T"}""")]
    [InlineData(47, """{"hoverEvent":{"action":"show_text","value":{"color":"red","extra":[{"color":"white","text":"b"}],"text":"a"}},"text":"T"}""")]
    [InlineData(754, """{"hoverEvent":{"action":"show_item","contents":{"count":300,"id":"minecraft:stone"}},"text":"T"}""")]
    [InlineData(754, """{"hoverEvent":{"action":"show_item","contents":{"count":70000,"id":"minecraft:stone"}},"text":"T"}""")]
    [InlineData(47, """{"hoverEvent":{"action":"show_achievement","value":[{"text":"achievement.openInventory"}]},"text":"T"}""")] // As the chat library of Spigot writes it
    [InlineData(47, """{"hoverEvent":{"action":"show_achievement","value":{"extra":["achievement.openInventory"],"text":""}},"text":"T"}""")]
    [InlineData(47, """{"hoverEvent":{"action":"show_item","value":{"color":"red","text":"{id:\"minecraft:wool\"}"}},"text":"T"}""")]
    [InlineData(110, """{"hoverEvent":{"action":"show_achievement","value":[{"text":"achievement.openInventory"}]},"text":"T"}""")]
    [InlineData(110, """{"hoverEvent":{"action":"show_achievement","value":{"translate":"x"}},"text":"T"}""")]
    [InlineData(110, """{"hoverEvent":{"action":"show_achievement","value":{"text":"achievement.openInventory"}},"text":"T"}""")]
    [InlineData(110, """{"hoverEvent":{"action":"show_achievement","value":{"color":"red","extra":[{"text":"achievement.openInventory"}],"text":""}},"text":"T"}""")]
    // Events the game ignores
    [InlineData(758, """{"hoverEvent":{"action":"show_text","contents":{"extra":[{"translate":1}],"text":"a"}},"text":"T"}""")]
    [InlineData(758, """{"hoverEvent":{"action":"show_text","contents":{"translate":"a","with":[{"translate":1}]}},"text":"T"}""")]
    [InlineData(758, """{"clickEvent":{"action":"run_command"},"hoverEvent":{"action":"show_text"},"text":"T"}""")]
    [InlineData(758, """{"clickEvent":{"action":"change_page","value":"x"},"text":"T"}""")]
    [InlineData(47, """{"clickEvent":{"action":"twitch_user_info","value":"x"},"text":"T"}""")]
    [InlineData(47, """{"hoverEvent":{"action":5,"value":"a"},"text":"T"}""")]
    [InlineData(47, """{"hoverEvent":{"action":5,"value":{"text":"a"}},"text":"T"}""")]
    [InlineData(758, """{"clickEvent":{"action":"open_url"},"hoverEvent":{"action":"show_entity","contents":"x"},"text":"T"}""")]
    public void KeepsClickAndHoverEvents(int protocol, string json)
    {
        var message = Decode(protocol, json);

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse(Encode(protocol, message))), Encode(protocol, message));
    }

    // As the chat library Adventure writes them for servers that support games before and after 1.16
    [Theory]
    [InlineData(47, "show_item", """{"id":"minecraft:stone","count":3}""", """{"text":"{id:\"minecraft:stone\",Count:3b}"}""")]
    [InlineData(340, "show_entity", """{"type":"minecraft:pig","id":"5f8eb73b-25be-4c5a-a50f-d27d65e30ca0"}""", """{"text":"{type:\"minecraft:pig\",id:\"5f8eb73b-25be-4c5a-a50f-d27d65e30ca0\"}"}""")]
    [InlineData(578, "show_item", """{"id":"minecraft:stone","count":3}""", """{"text":"{id:\"minecraft:stone\",Count:3b}"}""")]
    [InlineData(578, "show_text", """{"text":"a"}""", """{"text":"a"}""")]
    public void KeepsTheOldFormOfHoverEventsWithBothForms(int protocol, string action, string contents, string value)
    {
        var written = Encode(protocol, Decode(protocol, $$$"""{"text":"T","hoverEvent":{"action":"{{{action}}}","contents":{{{contents}}},"value":{{{value}}}}}"""));

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse($$$"""{"text":"T","hoverEvent":{"action":"{{{action}}}","value":{{{value}}}}}"""), JsonNode.Parse(written)), written);
    }

    [Fact]
    public void LeavesOutHoverEventsWithoutAnEquivalent()
    {
        var hover = Assert.IsType<ShowText>(Decode(578, """{"text":"T","hoverEvent":{"action":"show_text","value":{"text":"a","hoverEvent":{"action":5,"value":"b"}}}}""").Interactivity.HoverEvent?.Content);

        Assert.Equal("a", hover.Value.AsText);
        Assert.Equal("""{"text":"T"}""", Encode(578, Decode(578, """{"text":"T","hoverEvent":{"action":5,"contents":"a"}}""")));
    }

    [Fact]
    public void KeepsTheDefaultColorInsideAHoverText()
    {
        var hover = Assert.IsType<ShowText>(Decode(47, """{"text":"T","hoverEvent":{"action":"show_text","value":{"text":"a","color":"reset"}}}""").Interactivity.HoverEvent?.Content);

        Assert.Equal(TextColor.FromString("white"), hover.Value.Formatting.Color);
    }

    [Fact]
    public void ReadsEventsAsTheirTypes()
    {
        Assert.Equal(new RunCommand("/help"), Decode(47, """{"text":"T","clickEvent":{"action":"run_command","value":"/help"}}""").Interactivity.ClickEvent?.Content);
        Assert.Equal(new ChangePage(2), Decode(758, """{"text":"T","clickEvent":{"action":"change_page","value":"2"}}""").Interactivity.ClickEvent?.Content);
        Assert.All([3, 300, 70000], count => Assert.Equal(new ShowItem("minecraft:stone", count), Decode(758, $$$$"""{"text":"T","hoverEvent":{"action":"show_item","contents":{"id":"minecraft:stone","count":{{{{count}}}}}}}""").Interactivity.HoverEvent?.Content));
        Assert.Equal("a", Assert.IsType<ShowText>(Decode(340, """{"text":"T","hoverEvent":{"action":"show_text","value":"a"}}""").Interactivity.HoverEvent?.Content).Value.AsText);
        Assert.IsType<ShowItem>(ComponentJsonSerializer.Deserialize("""{"text":"T","hover_event":{"action":"show_item","id":"minecraft:stone","components":{"minecraft:damage":1}}}""").Interactivity.HoverEvent?.Content);
        Assert.Equal(new ShowEntity(EntityId, "minecraft:pig"), ComponentNbtSerializer.Deserialize(new NbtCompound { ["text"] = new NbtString("T"), ["hover_event"] = new NbtCompound { ["action"] = new NbtString("show_entity"), ["id"] = new NbtString("minecraft:pig"), ["uuid"] = new NbtIntArray([0x5F8EB73B, 0x25BE4C5A, unchecked((int)0xA50FD27D), 0x65E30CA0]) } }).Interactivity.HoverEvent?.Content);
        Assert.Equal("open_book", Assert.IsType<UnknownEvent>(Decode(758, """{"text":"T","clickEvent":{"action":"open_book"}}""").Interactivity.ClickEvent?.Content).ActionName);
    }

    [Theory]
    [InlineData(47, """{"text":"T"}""", """{"text":"T"}""")]
    [InlineData(578, """{"text":"T"}""", """{"text":"T"}""")]
    [InlineData(754, """{"text":"T","hoverEvent":{"action":"show_item","contents":{"id":"minecraft:stone","count":3}}}""", """{"text":"T","hoverEvent":{"action":"show_entity","contents":{"id":"5f8eb73b-25be-4c5a-a50f-d27d65e30ca0","type":"minecraft:pig"}}}""")]
    public void WritesItemsAndEntitiesOfPluginsSince1_16(int protocol, string item, string entity)
    {
        AssertWritten(protocol, item, new ShowItem("minecraft:stone", 3));
        AssertWritten(protocol, entity, new ShowEntity(EntityId, "minecraft:pig"));
    }

    [Fact]
    public void WritesColoredHoverTextOfPlugins()
    {
        AssertWritten(578, """{"text":"T","hoverEvent":{"action":"show_text","value":{"text":"a","color":"red"}}}""", new ShowText(ComponentJsonSerializer.Deserialize("""{"text":"a","color":"#FF5554"}""")));
    }

    [Fact]
    public void WritingAnUnknownEventLeavesItsDataAlone()
    {
        var component = ComponentNbtSerializer.Deserialize(new NbtCompound { ["text"] = new NbtString("T"), ["click_event"] = new NbtCompound { ["action"] = new NbtString("custom") }, ["hover_event"] = new NbtCompound { ["action"] = new NbtString("custom") } });
        var tag = ComponentNbtSerializer.Serialize(component);

        // The conversions between versions rename the fields of a tag
        Assert.IsType<NbtCompound>(tag["click_event"]).RenameKey("action", "renamed");
        Assert.IsType<NbtCompound>(tag["hover_event"]).RenameKey("action", "renamed");

        Assert.Equal(new NbtString("custom") { Name = "action" }, Assert.IsType<UnknownEvent>(component.Interactivity.ClickEvent?.Content).Data["action"]);
        Assert.Equal(new NbtString("custom") { Name = "action" }, Assert.IsType<UnknownEvent>(component.Interactivity.HoverEvent?.Content).Data["action"]);
    }

    [Theory]
    [InlineData("""{"text":"T","click_event":{"action":"custom","id":"example:a","payload":"x"}}""")]
    [InlineData("""{"text":"T","click_event":{"action":"show_dialog","dialog":"minecraft:server_links"}}""")]
    [InlineData("""{"text":"T","hover_event":{"action":"show_item","id":"minecraft:stone","count":3,"components":{"minecraft:damage":1}}}""")]
    public void KeepsEventsOfNewerGames(string json)
    {
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), ComponentJsonSerializer.Serialize(ComponentJsonSerializer.Deserialize(json))));
    }

    private static void AssertWritten(int protocol, string expected, IHoverEventAction action)
    {
        var message = ComponentJsonSerializer.Deserialize("\"T\"");
        var written = Encode(protocol, message with { Interactivity = new Interactivity(HoverEvent: new HoverEvent(action)) });

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(written)), written);
    }

    private static Component Decode(int protocol, string json)
    {
        using var stream = new MemoryStream();
        var buffer = new MinecraftBuffer(stream);
        buffer.WriteString(json);
        buffer.WriteUnsignedByte(1);

        if (protocol >= ProtocolVersion.MINECRAFT_1_16.Value)
            buffer.WriteUuid(EntityId);

        using var output = Transform(protocol, TransformationType.Upgrade, stream);
        var result = new MinecraftBuffer(output);
        var packet = ChatMessagePacket.Decode(ref result, ProtocolVersion.Latest);

        Assert.Equal(1, packet.Position);
        Assert.Equal(protocol >= ProtocolVersion.MINECRAFT_1_16.Value ? EntityId : Uuid.Empty, packet.Sender);

        return packet.Message;
    }

    private static string Encode(int protocol, Component message)
    {
        using var stream = new MemoryStream();
        var buffer = new MinecraftBuffer(stream);
        new ChatMessagePacket { Message = message, Position = 1, Sender = EntityId }.Encode(ref buffer, ProtocolVersion.Latest);

        using var output = Transform(protocol, TransformationType.Downgrade, stream);
        var result = new MinecraftBuffer(output);
        var json = result.ReadString();

        Assert.Equal(1, result.ReadUnsignedByte());

        if (protocol >= ProtocolVersion.MINECRAFT_1_16.Value)
            Assert.Equal(EntityId, result.ReadUuid());

        return json;
    }

    private static MemoryStream Transform(int protocol, TransformationType type, MemoryStream stream)
    {
        var registry = new MinecraftPacketMessageStream().Registries.PacketTransformationsSystem.All;
        registry.RegisterTransformations<ChatMessagePacket>(ProtocolVersion.Get(protocol), NetworkTransformations.ChatMessage.SelectMany(transformation => transformation.Mappings));

        var wrapper = new MinecraftBinaryPacketWrapper(new MinecraftBinaryPacket(0, stream));

        if (registry.TryGetFor(typeof(ChatMessagePacket), type, out var transformations))
        {
            foreach (var transformation in transformations)
            {
                stream.Position = 0;
                transformation(wrapper);
                wrapper.Reset();
            }
        }

        stream.Position = 0;

        var output = new MemoryStream();
        var buffer = new MinecraftBuffer(output);
        wrapper.WriteProcessedValues(ref buffer);
        output.Position = 0;

        return output;
    }
}
