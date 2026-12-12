namespace Void.Proxy.Plugins.Common.Crypto;

public enum TokenType
{
    Unknown,
    VerifyToken,
    SharedSecret,

    /// <summary>
    /// The server ID a player of 26.4 or later joined the session server with, as UTF-8 text.
    /// </summary>
    SessionServerId
}
