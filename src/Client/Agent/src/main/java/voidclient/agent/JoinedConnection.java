package voidclient.agent;

import java.lang.ref.WeakReference;
import java.lang.reflect.Field;
import java.lang.reflect.Method;
import java.lang.reflect.Modifier;

/**
 * Follows the network connection of the server the game last joined. One connection carries login, configuration, play and a
 * proxy's server switches, so it stays open until the game really leaves that server. A server that transfers the game makes it open
 * another connection, which is followed in place of the one it closes.
 */
final class JoinedConnection {
    private static final String ChannelName = "io.netty.channel.Channel";
    private static final String MessageName = "com.mojang.brigadier.Message";
    /** How the game describes the reason it disconnects with when a server transfers it, whatever its language. */
    private static final String TransferReason = "key='disconnect.transfer'";
    private static volatile WeakReference<Object> connection = new WeakReference<Object>(null);
    private static volatile boolean joined;
    private static volatile String disconnectReason;
    private static volatile long closedAt;
    private static volatile long transferredAt;

    /**
     * How long the game has to tell why its connection closed once its network thread closed the channel. The game handles the packets
     * it read before the end of the connection, a disconnect's reason among them, on its own thread afterwards.
     */
    static final long DefaultReasonGraceNanos = java.util.concurrent.TimeUnit.SECONDS.toNanos(5);
    static volatile long reasonGraceNanos = DefaultReasonGraceNanos;

    /**
     * How long a transferred game has to open the connection to the server it was transferred to, which is as long as it waits for
     * that server to accept the connection.
     */
    static final long DefaultTransferGraceNanos = java.util.concurrent.TimeUnit.SECONDS.toNanos(30);
    static volatile long transferGraceNanos = DefaultTransferGraceNanos;

    private JoinedConnection() {
    }

    static void joined(Object value) {
        disconnectReason = null;
        closedAt = 0;
        connection = new WeakReference<Object>(value);
        joined = value != null;
        // Last, so that a transferred game reads as connected until its next connection is the one followed.
        transferredAt = 0;
    }

    static void disconnected(Object value, Object reason) {
        if (value != null && value == connection.get())
            disconnectReason = reasonText(reason);
    }

    /**
     * Keeps the reason the joined connection disconnects with while its channel is still open, as the game keeps it. The game's own thread
     * tells its listener only once it handles the closed connection, which a busy game does well after the channel closed.
     */
    static void disconnecting(Object value, Object reason) {
        if (value == null || value != connection.get())
            return;

        if (Boolean.TRUE.equals(isOpen(value)))
            disconnectReason = reasonText(reason);

        // The game follows a transfer also when the server closed the connection first, though it then keeps no reason
        if (String.valueOf(reason).contains(TransferReason))
            transferredAt = System.nanoTime();
    }

    /**
     * Follows the connection the game opens by itself once a server transferred it away from the joined one, because the game plays
     * on over that connection.
     */
    static void transferred(Object value) {
        if (transferredAt != 0 && value != null && value != connection.get())
            joined(value);
    }

    /**
     * Reads the plain text of a disconnect reason. Text components implement Brigadier's {@code Message}, whose method keeps its name
     * in obfuscated builds, and newer versions wrap the component in a record with the report details.
     *
     * @return the text, or the reason's own description when it has none
     */
    static String reasonText(Object reason) {
        String text = text(reason);

        // Versions before Brigadier, and reasons that aren't text components, keep their own description.
        return text == null ? String.valueOf(reason) : text;
    }

    /**
     * Reads the plain text of a string, a text component, or a record holding a text component.
     *
     * @return the text, or {@code null} when the value isn't text
     */
    static String text(Object value) {
        if (value instanceof String)
            return (String) value;

        if (value == null)
            return null;

        try {
            Class<?> message = Class.forName(MessageName, false, value.getClass().getClassLoader());
            Object text = message.isInstance(value) ? value : null;

            if (text == null && value.getClass().getSuperclass() != null && "java.lang.Record".equals(value.getClass().getSuperclass().getName()))
                for (Object component : (Object[]) Class.class.getMethod("getRecordComponents").invoke(value.getClass())) {
                    Method accessor = (Method) component.getClass().getMethod("getAccessor").invoke(component);
                    accessor.setAccessible(true);
                    Object componentValue = accessor.invoke(value);

                    if (message.isInstance(componentValue)) {
                        text = componentValue;
                        break;
                    }
                }

            if (text != null)
                return (String) message.getMethod("getString").invoke(text);
        } catch (Exception exception) {
            // Versions before Brigadier have no text components to read.
        }

        return null;
    }

    static boolean hasJoined() {
        return joined;
    }

    /**
     * Tells why the game left the joined server.
     *
     * @return the disconnect reason, or {@code null} while the connection is open or when no server was joined
     */
    static String closedReason() {
        if (!joined)
            return null;

        // A transferred game is between two connections until it opens the one to the server it was transferred to.
        if (transferredAt != 0 && System.nanoTime() - transferredAt < transferGraceNanos)
            return null;

        Object value = connection.get();
        Boolean open = value == null ? Boolean.FALSE : isOpen(value);
        String reason = disconnectReason;

        // The channel decides when it can be read, because a disconnect callback can only add the reason.
        if (Boolean.TRUE.equals(open) || open == null && reason == null)
            return null;

        if (reason != null)
            return reason;

        // A closed channel the game hasn't told about yet still has its reason coming, which only a game that never tells goes without.
        long now = System.nanoTime();

        if (closedAt == 0)
            closedAt = now;

        return now - closedAt < reasonGraceNanos ? null : "The connection to the server closed";
    }

    /**
     * Reads whether the netty channel of a Minecraft connection is open.
     *
     * @return the channel state, or {@code null} when the connection has no channel yet or it cannot be read
     */
    static Boolean isOpen(Object value) {
        try {
            Object open = callChannel(value, "isOpen");
            return open instanceof Boolean ? (Boolean) open : null;
        } catch (Exception exception) {
            return null;
        }
    }

    /**
     * Closes the connection of the joined server, which is all the game's own Disconnect button does on the network. The game then
     * leaves the server as it does when the server closes the connection.
     *
     * @return whether an open connection was closed
     */
    static boolean close() {
        Object value = connection.get();

        if (!Boolean.TRUE.equals(isOpen(value)))
            return false;

        try {
            callChannel(value, "close");
            return true;
        } catch (Exception exception) {
            return false;
        }
    }

    /**
     * Calls a method of the netty channel of a Minecraft connection, through the channel's interface, because its implementation can be
     * any of netty's transports. Netty 4.0, which Minecraft 1.7 bundles, declares {@code close} on an interface that isn't public, so
     * the method is made accessible first.
     *
     * @return the method's result, or {@code null} when the connection has no channel yet
     */
    private static Object callChannel(Object value, String methodName) throws Exception {
        if (value == null)
            return null;

        for (Class<?> type = value.getClass(); type != null; type = type.getSuperclass())
            for (Field field : type.getDeclaredFields()) {
                if (Modifier.isStatic(field.getModifiers()) || !ChannelName.equals(field.getType().getName()))
                    continue;

                field.setAccessible(true);
                Object channel = field.get(value);

                if (channel == null)
                    return null;

                Method method = field.getType().getMethod(methodName);
                method.setAccessible(true);
                return method.invoke(channel);
            }

        return null;
    }
}
