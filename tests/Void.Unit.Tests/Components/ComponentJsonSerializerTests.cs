using System;
using System.Linq;
using System.Text.Json.Nodes;
using Void.Minecraft.Buffers;
using Void.Minecraft.Components.Text;
using Void.Minecraft.Components.Text.Properties.Content;
using Void.Minecraft.Components.Text.Serializers;
using Void.Minecraft.Nbt.Tags;
using Void.Minecraft.Network;
using Void.Minecraft.Network.Registries.Transformations.Mappings;
using Void.Minecraft.Network.Registries.Transformations.Properties;
using Void.Minecraft.Profiles;
using Void.Proxy.Plugins.Common.Network.Packets.Clientbound;
using Void.Proxy.Plugins.Common.Network.Packets.Transformations.v1_20_2_to_v1_20_3;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Components;

public class ComponentJsonSerializerTests
{
    // Servers from 1.16 to 1.18 send chat as a translation of the player's name, a component, and the message, a string.
    private const string PlayerChat = """{"translate":"chat.type.text","with":[{"text":"Player","insertion":"Player"},"hello"]}""";

    public static TheoryData<BaseTransformation1_20_3> TransformationsToJson => [new SystemChatMessageTransformation1_20_3(), new PlayDisconnectTransformation1_20_3()];

    [Fact]
    public void ReadsTranslationArgumentsThatMixStringsAndComponents()
    {
        var component = ComponentJsonSerializer.Deserialize(PlayerChat);

        var content = Assert.IsType<TranslatableContent>(component.Content);
        var arguments = content.With!.ToArray();

        Assert.Equal("Player", Assert.IsType<TextContent>(arguments[0].Content).Value);
        Assert.Equal("hello", Assert.IsType<NbtString>(Assert.IsType<LiteralContent>(arguments[1].Content).Value).Value);
    }

    [Theory]
    [InlineData(PlayerChat)]
    [InlineData("""{"text":"","extra":[{"text":"a","color":"red"},"b",5]}""")]
    [InlineData("""{"translate":"outer","with":[{"translate":"inner","with":["x",{"text":"y"}]},"z"]}""")]
    public void WritesArraysOfMixedTypesBackAsTheServerSentThem(string json)
    {
        var component = ComponentJsonSerializer.Deserialize(json);

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), ComponentJsonSerializer.Serialize(component)));
    }

    [Theory]
    [InlineData("""{"text":"a","bold":true,"italic":false,"underlined":true,"strikethrough":false,"obfuscated":true}""")]
    [InlineData("""{"text":"","extra":[{"text":"a","bold":false}],"hover_event":{"action":"show_text","value":{"text":"b","bold":true}}}""")]
    [InlineData("""{"translate":"a","with":[{"text":"b","bold":true}]}""")]
    [InlineData("""{"nbt":"a","storage":"b:c","interpret":true}""")]
    public void WritesFlagsAsBooleans(string json)
    {
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), ComponentJsonSerializer.Serialize(ComponentJsonSerializer.Deserialize(json))));
    }

    [Fact]
    public void WritesOtherNumbersAsNumbers()
    {
        Assert.Equal("""{"bold":2,"italic":1.5,"count":1}""", ComponentJsonSerializer.Serialize(new NbtCompound { ["bold"] = new NbtByte(2), ["italic"] = new NbtDouble(1.5), ["count"] = new NbtByte(1) }).ToJsonString());
    }

    [Theory]
    [MemberData(nameof(TransformationsToJson))]
    public void SendsFlagsAsBooleansToGamesThatReadJson(BaseTransformation1_20_3 transformation)
    {
        var text = NbtProperty.FromNbtTag(new NbtCompound { ["text"] = new NbtString("a"), ["bold"] = new NbtByte(true) });
        var written = (object?)null;

        transformation.Downgrade(StandIn.Create<IMinecraftBinaryPacketWrapper>((method, arguments) =>
        {
            if (method.Name is nameof(IMinecraftBinaryPacketWrapper.Write))
                written = arguments[0];

            return method.Name is nameof(IMinecraftBinaryPacketWrapper.Read) ? text : null;
        }));

        Assert.Equal("""{"text":"a","bold":true}""", Assert.IsType<StringProperty>(written).AsPrimitive);
    }

    [Fact]
    public void ReadsEmptyArrays()
    {
        Assert.Equal("hello", ComponentJsonSerializer.Deserialize("""{"text":"hello","extra":[]}""").AsText);
    }

    [Fact]
    public void RelaysChatWhoseArgumentsMixStringsAndComponents()
    {
        var protocolVersion = ProtocolVersion.MINECRAFT_1_18_2;
        var sender = Uuid.CreateOfflinePlayer("Player");
        var input = new byte[1024];
        var writer = new MinecraftBuffer(input.AsSpan());
        writer.WriteString(PlayerChat);
        writer.WriteUnsignedByte(0);
        writer.WriteUuid(sender);

        var reader = new MinecraftBuffer(new ReadOnlySpan<byte>(input, 0, (int)writer.Position));
        var packet = ChatMessagePacket.Decode(ref reader, protocolVersion);

        var output = new byte[1024];
        var encoder = new MinecraftBuffer(output.AsSpan());
        packet.Encode(ref encoder, protocolVersion);

        var relayed = new MinecraftBuffer(new ReadOnlySpan<byte>(output, 0, (int)encoder.Position));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(PlayerChat), JsonNode.Parse(relayed.ReadString())));
        Assert.Equal(0, relayed.ReadUnsignedByte());
        Assert.Equal(sender, relayed.ReadUuid());
    }
}
