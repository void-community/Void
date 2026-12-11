namespace Void.Proxy.Plugins.ProtocolSupport.Java.v1_20_2_to_latest.Packets;

/// <summary>
/// The connection options a 26.4 or later server tells the player to apply during login.
/// </summary>
[Flags]
public enum ConnectionOptions : byte
{
    None = 0x00,
    Encryption = 0x01,
    Compression = 0x02
}
