package dev.nitro.livenbt.protocol;

import java.lang.ref.WeakReference;
import java.security.SecureRandom;
import java.util.HexFormat;

/**
 * Hands out the {@code session} id sent in hello and info. One id per MinecraftServer instance:
 * opening another world (singleplayer creates a new IntegratedServer each time) gives a new id,
 * while LiveNBT restarting inside the same running server keeps it, so a client that reconnects to
 * the same world sees the same session and can keep its undo history and watches.
 *
 * <p>The server is held weakly so a closed world can be collected. Not secret: it only tells
 * worlds apart.
 */
public final class SessionIds {
    private static final SecureRandom RANDOM = new SecureRandom();

    private WeakReference<Object> server = new WeakReference<>(null);
    private String id;

    /** The session id for this server object; a fresh one when the object differs from the last one. */
    public synchronized String forServer(Object serverInstance) {
        if (serverInstance == null) throw new IllegalArgumentException("server is null");
        if (id == null || server.get() != serverInstance) {
            server = new WeakReference<>(serverInstance);
            id = newId();
        }
        return id;
    }

    /** 16 random lower-case hex characters (64 bits). */
    public static String newId() {
        byte[] raw = new byte[8];
        RANDOM.nextBytes(raw);
        return HexFormat.of().formatHex(raw);
    }
}
