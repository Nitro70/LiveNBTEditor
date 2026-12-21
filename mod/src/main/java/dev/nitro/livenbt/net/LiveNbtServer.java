package dev.nitro.livenbt.net;

import dev.nitro.livenbt.LiveNbtConfig;
import dev.nitro.livenbt.ops.OpQueue;
import dev.nitro.livenbt.path.NbtPath;
import dev.nitro.livenbt.protocol.AgentInfo;
import dev.nitro.livenbt.protocol.ErrorCode;
import dev.nitro.livenbt.protocol.Errors;
import dev.nitro.livenbt.protocol.NbtJson;
import dev.nitro.livenbt.protocol.Replies;
import dev.nitro.livenbt.protocol.Request;
import dev.nitro.livenbt.roots.RootAdapter;
import dev.nitro.livenbt.roots.RootException;
import dev.nitro.livenbt.roots.RootRegistry;
import dev.nitro.livenbt.roots.RootSnapshots;
import dev.nitro.livenbt.watch.WatchManager;
import net.minecraft.nbt.CompoundTag;
import net.minecraft.nbt.Tag;
import org.java_websocket.WebSocket;
import org.java_websocket.drafts.Draft;
import org.java_websocket.drafts.Draft_6455;
import org.java_websocket.extensions.IExtension;
import org.java_websocket.handshake.ClientHandshake;
import org.java_websocket.protocols.IProtocol;
import org.java_websocket.protocols.Protocol;
import org.java_websocket.server.WebSocketServer;
import org.slf4j.Logger;
import org.slf4j.LoggerFactory;

import java.net.BindException;
import java.net.InetSocketAddress;
import java.nio.charset.StandardCharsets;
import java.nio.file.Path;
import java.security.MessageDigest;
import java.util.Collections;
import java.util.List;

/**
 * The embedded WebSocket endpoint. onMessage runs on a WS thread: it parses,
 * authenticates, and queues; all game access happens inside queued ops that the
 * server tick drains.
 */
public final class LiveNbtServer extends WebSocketServer {
    private static final Logger LOG = LoggerFactory.getLogger("livenbt");
    /** Hard ceiling on a single inbound frame, enforced by the websocket draft (pre-parse OOM guard). */
    private static final int MAX_FRAME_BYTES = 4 * 1024 * 1024;
    /** Per-connection watch budget. */
    static final int MAX_WATCHES_PER_SESSION = 64;

    /** Per-connection state, stored as the WebSocket attachment. */
    static final class Session implements WatchManager.Sender {
        final WebSocket conn;
        volatile boolean authed;
        /** Auth (worker thread) and close (selector thread) race; guarded by synchronized(this) so
         * the ClientPresence counter is bumped exactly once per session and always un-bumped. */
        boolean closed;
        Session(WebSocket conn) { this.conn = conn; }
        @Override public void send(String json) { if (conn.isOpen()) conn.send(json); }
        @Override public boolean isOpen() { return conn.isOpen(); }
    }

    private final LiveNbtConfig config;
    private final Path configFile;
    private final AgentInfo info;
    private final OpQueue queue;
    private final WatchManager watches;
    private final RootRegistry registry;
    private final RootSnapshots snapshots;
    private final ClientPresence presence;

    public LiveNbtServer(LiveNbtConfig config, Path configFile, AgentInfo info, OpQueue queue, WatchManager watches,
                         RootRegistry registry, RootSnapshots snapshots, ClientPresence presence) {
        // Protocol("") accepts clients that send no Sec-WebSocket-Protocol header (the
        // normal case: python websockets, C# ClientWebSocket). An empty protocol list
        // makes Draft_6455 reject every standard handshake with HTTP 404.
        super(new InetSocketAddress(config.bind(), config.port()),
                List.<Draft>of(new Draft_6455(Collections.<IExtension>emptyList(),
                        Collections.<IProtocol>singletonList(new Protocol("")), MAX_FRAME_BYTES)));
        this.config = config;
        this.configFile = configFile;
        this.info = info;
        this.queue = queue;
        this.watches = watches;
        this.registry = registry;
        this.snapshots = snapshots;
        this.presence = presence;
        setReuseAddr(true);
    }

    @Override
    public void onStart() {
        LOG.info("LiveNBT {} ready for Minecraft {} on ws://{}:{}/ (session {}). Connect the LiveNBT app;"
                        + " the token is in {}",
                info.agent(), info.minecraft(), config.bind(), config.port(), info.session(), configFile.toAbsolutePath());
    }

    @Override
    public void onOpen(WebSocket conn, ClientHandshake handshake) {
        conn.setAttachment(new Session(conn));
        conn.send(Replies.hello(info));
    }

    @Override
    public void onClose(WebSocket conn, int code, String reason, boolean remote) {
        Session s = conn.getAttachment();
        if (s != null) {
            boolean wasAuthed;
            synchronized (s) {
                s.closed = true;
                wasAuthed = s.authed;
            }
            if (wasAuthed) presence.onDisconnect();   // stop keeping the game awake once the last client leaves
            queue.submit(() -> watches.removeAll(s));
        }
    }

    @Override
    public void onError(WebSocket conn, Exception ex) {
        if (conn == null) {
            LOG.error(startFailure(ex, config.bind(), config.port(), configFile.toAbsolutePath().toString()), ex);
        } else {
            LOG.warn("LiveNBT: connection problem with {}: {}. The app will reconnect on its own.",
                    conn.getRemoteSocketAddress(), ex.toString());
        }
    }

    /**
     * The plain log line for a server socket that could not start, with the fix. Public for tests.
     */
    public static String startFailure(Throwable ex, String bind, int port, String configFile) {
        BindException bind0 = null;
        for (Throwable t = ex; t != null; t = t.getCause()) {
            if (t instanceof BindException b) { bind0 = b; break; }
        }
        String head = "LiveNBT could not start, so live editing is off for this world: ";
        if (bind0 != null) {
            String m = String.valueOf(bind0.getMessage()).toLowerCase(java.util.Locale.ROOT);
            if (m.contains("assign") || m.contains("not available")) {
                return head + "the address " + bind + " does not belong to this computer. Set \"bind\" in "
                        + configFile + " to 127.0.0.1 (this computer only) or to this machine's LAN IP, then reopen the world.";
            }
            if (m.contains("permission") || m.contains("access")) {
                return head + "Windows or the OS refused port " + port + " (it may be reserved). Set \"port\" in "
                        + configFile + " to another port, for example " + (port == 65535 ? port - 1 : port + 1)
                        + ", then reopen the world.";
            }
            return head + "port " + port + " on " + bind + " is already in use by another program (often a second"
                    + " Minecraft with LiveNBT). Close that program, or set \"port\" in " + configFile
                    + " to a free port such as " + (port == 65535 ? port - 1 : port + 1) + ", then reopen the world.";
        }
        return head + "the network server failed (" + ex + "). Check that " + bind + ":" + port
                + " is free and that \"bind\" in " + configFile + " is an address of this computer.";
    }

    /** Sends a push to every authenticated client. Any thread (conn.send is thread-safe). */
    public void broadcast(String json) {
        for (WebSocket conn : getConnections()) {
            Session s = conn.getAttachment();
            if (s != null && s.authed) s.send(json);
        }
    }

    @Override
    public void onMessage(WebSocket conn, String message) {
        Session session = conn.getAttachment();
        Request req;
        try {
            req = Request.parse(message);
        } catch (IllegalArgumentException e) {
            boolean tooLarge = message != null && message.length() > Request.MAX_REQUEST_CHARS;
            session.send(tooLarge
                    ? Replies.error(-1, ErrorCode.TOO_LARGE, Errors.REQUEST_TOO_LARGE)
                    : Replies.error(-1, ErrorCode.BAD_VALUE, Errors.badRequest(e.getMessage())));
            return;
        }
        if (req.op().equals("auth")) {
            if (req.token() != null && constantTimeEquals(req.token(), config.token())) {
                boolean counted = false;
                synchronized (session) {   // vs onClose: never bump the counter for an already-closed session
                    if (!session.closed && !session.authed) {
                        session.authed = true;
                        counted = true;
                    }
                }
                if (counted) presence.onConnect();   // start keeping the game awake while this client is attached
                session.send(Replies.ok(req.id()));
            } else {
                session.send(Replies.error(req.id(), ErrorCode.BAD_TOKEN, Errors.BAD_TOKEN));
            }
            return;
        }
        if (!session.authed) {
            session.send(Replies.error(req.id(), ErrorCode.NOT_AUTHENTICATED, Errors.NOT_AUTHENTICATED));
            return;
        }
        // roots, registry and info are pure reads served from a server-thread snapshot, so answer
        // them straight off the WS thread. Routing them through the tick queue would make them time
        // out whenever the integrated server is paused, which is exactly when the app is being used.
        switch (req.op()) {
            case "roots" -> session.send(Replies.ok(req.id(), snapshots.roots()));
            case "registry" -> session.send(Replies.ok(req.id(), snapshots.registries()));
            case "info" -> session.send(Replies.ok(req.id(), snapshots.info()));
            default -> {
                if (!queue.offer(() -> handleOnServerThread(session, req))) {
                    session.send(Replies.error(req.id(), ErrorCode.BUSY, Errors.busy(queue.pending())));
                }
            }
        }
    }

    /** Server thread. Replies are built here and sent via the (thread-safe) conn.send. */
    private void handleOnServerThread(Session session, Request req) {
        try {
            switch (req.op()) {
                // "roots", "registry" and "info" are handled off-queue in onMessage (server-thread snapshot).
                case "get" -> {
                    RootAdapter adapter = registry.resolve(req.root());
                    CompoundTag snap = adapter.snapshot();
                    Tag t = NbtPath.get(snap, req.path());
                    if (t == null) session.send(Replies.error(req.id(), ErrorCode.NO_SUCH_PATH, Errors.noSuchPath(req.path())));
                    else session.send(Replies.ok(req.id(), NbtJson.toJson(t)));
                }
                case "set", "add" -> {
                    if (req.value() == null || !req.value().isJsonObject()) {
                        session.send(Replies.error(req.id(), ErrorCode.BAD_VALUE, Errors.MISSING_VALUE));
                        return;
                    }
                    Tag value = NbtJson.fromJson(req.value().getAsJsonObject());
                    RootAdapter adapter = registry.resolve(req.root());
                    if (req.op().equals("set")) adapter.set(req.path(), value);
                    else adapter.add(req.path(), value);
                    session.send(Replies.ok(req.id()));
                }
                case "delete" -> {
                    registry.resolve(req.root()).delete(req.path());
                    session.send(Replies.ok(req.id()));
                }
                case "watch" -> {
                    if (watches.has(session, req.root(), req.path())) {   // duplicate: already watching, fine
                        session.send(Replies.ok(req.id()));
                        return;
                    }
                    if (watches.count(session) >= MAX_WATCHES_PER_SESSION) {
                        session.send(Replies.error(req.id(), ErrorCode.BUSY, Errors.tooManyWatches(MAX_WATCHES_PER_SESSION)));
                        return;
                    }
                    RootAdapter adapter = registry.resolve(req.root()); // syntax-validates the root id
                    String tooBig = WatchManager.sizeProblem(req.path(), currentValue(adapter, req.path()));
                    if (tooBig != null) {
                        session.send(Replies.error(req.id(), ErrorCode.TOO_LARGE, tooBig));
                        return;
                    }
                    watches.add(session, req.root(), req.path());
                    session.send(Replies.ok(req.id()));
                }
                case "unwatch" -> {
                    watches.remove(session, req.root(), req.path());
                    session.send(Replies.ok(req.id()));
                }
                default -> session.send(Replies.error(req.id(), ErrorCode.UNSUPPORTED, Errors.unknownOp(req.op(), info.agent())));
            }
        } catch (Exception e) {
            Errors.Failure f = Errors.describe(e);
            if (f.code() == ErrorCode.INTERNAL) {
                LOG.error("LiveNBT: {} {} {} failed inside the agent", req.op(), req.root(), req.path(), e);
            }
            session.send(Replies.error(req.id(), f.code(), f.message()));
        }
    }

    /**
     * The watched value right now, or null when the root or path is not there yet. A watch on
     * something absent is still accepted (an offline player may join); its existence is checked
     * at every sample, as before.
     */
    private static Tag currentValue(RootAdapter adapter, String path) {
        try {
            return NbtPath.get(adapter.snapshot(), path);
        } catch (RootException | NbtPath.PathException e) {
            return null;
        }
    }

    private static boolean constantTimeEquals(String a, String b) {
        return MessageDigest.isEqual(a.getBytes(StandardCharsets.UTF_8), b.getBytes(StandardCharsets.UTF_8));
    }
}
