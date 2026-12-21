package dev.nitro.livenbt.agent;

import com.google.gson.JsonObject;
import dev.nitro.livenbt.LiveNbtConfig;
import dev.nitro.livenbt.net.ClientPresence;
import dev.nitro.livenbt.net.LiveNbtServer;
import dev.nitro.livenbt.ops.OpQueue;
import dev.nitro.livenbt.protocol.AgentInfo;
import dev.nitro.livenbt.protocol.Replies;
import dev.nitro.livenbt.protocol.SessionIds;
import dev.nitro.livenbt.roots.RootRegistry;
import dev.nitro.livenbt.roots.RootSnapshots;
import dev.nitro.livenbt.watch.WatchManager;
import net.minecraft.server.MinecraftServer;
import org.slf4j.Logger;
import org.slf4j.LoggerFactory;

import java.nio.file.Files;
import java.nio.file.Path;
import java.util.concurrent.atomic.AtomicBoolean;

/**
 * Loader-agnostic LiveNBT lifecycle, driven by the java-agent ({@link LiveNbtAgent}). All
 * server-thread state lives here so the woven advice stays a trivial public call: inlined advice
 * may not access private members of the agent class. Nothing here depends on a mod loader.
 */
public final class LiveNbtHooks {
    private static final Logger LOG = LoggerFactory.getLogger("livenbt");
    /**
     * Watches, the roots listing and info are re-sampled every this many ticks (250 ms at 20 TPS).
     * Together with {@link WatchManager#MIN_PUSH_INTERVAL_MS} this keeps each watch at about 4
     * pushes a second at most, even when a lagging server runs ticks back to back.
     */
    private static final int SAMPLE_INTERVAL_TICKS = 5;

    private static final OpQueue queue = new OpQueue();
    private static final WatchManager watches = new WatchManager();
    /** Read-only listings served off the tick queue (so they work while the server is paused). */
    private static final RootSnapshots snapshots = new RootSnapshots();
    /** Tracks connected editors; while any are attached the agent keeps singleplayer from pausing. */
    private static final ClientPresence presence = new ClientPresence();
    /** One session id per MinecraftServer instance (a new world gets a new one). */
    private static final SessionIds sessions = new SessionIds();
    /** tickServer fires every tick; this gates onServerStarted to exactly once per server (reset on stop). */
    private static final AtomicBoolean started = new AtomicBoolean(false);
    private static LiveNbtServer ws;
    private static RootRegistry registry;
    private static AgentInfo agentInfo;
    private static int tickCounter;

    private LiveNbtHooks() {}

    /** Server has finished starting (world loaded). Starts the embedded WebSocket server. */
    public static synchronized void onServerStarted(MinecraftServer server) {
        try {
            stopWs(0);   // defensive: never leak a prior server
            Path cfgFile = configFile();
            LiveNbtConfig cfg = LiveNbtConfig.loadOrCreate(cfgFile);
            // point server operators at the token/bind file; hint how to allow remote editors
            LOG.info("LiveNBT config: {}{}", cfgFile.toAbsolutePath(),
                    isLoopback(cfg.bind())
                            ? ". Only this computer can connect. To allow editors on other computers, set \"bind\""
                              + " to this machine's LAN IP (\"0.0.0.0\" means every network, so firewall it)."
                              + " The connection is plain ws:// protected only by the token: keep the port off the"
                              + " public internet."
                            : "");
            agentInfo = agentInfo(server);
            registry = new RootRegistry(server);
            // Prime the snapshots on the server thread before the socket accepts anyone, so the very
            // first roots/registry/info request already has real data. Registries are frozen after
            // world load, so they never need re-sampling; roots and info are refreshed below.
            snapshots.setRegistries(registry.listRegistries());
            snapshots.setRoots(registry.listRoots());
            snapshots.setInfo(info(server, agentInfo));
            ws = new LiveNbtServer(cfg, cfgFile, agentInfo, queue, watches, registry, snapshots, presence);
            ws.start();
        } catch (Exception e) {
            LOG.error("LiveNBT could not start, so live editing is off for this world: {}", e.getMessage(), e);
        }
    }

    /** The fixed facts for this server: agent and game version, side, and its session id. */
    static AgentInfo agentInfo(MinecraftServer server) {
        String mc;
        try {
            mc = server.getServerVersion();
        } catch (Throwable t) {
            mc = "unknown";
        }
        return new AgentInfo(AgentInfo.agentVersion(), mc,
                server.isDedicatedServer() ? AgentInfo.SIDE_SERVER : AgentInfo.SIDE_CLIENT,
                sessions.forServer(server));
    }

    /** The info reply value, built on the server thread. */
    private static JsonObject info(MinecraftServer server, AgentInfo a) {
        Boolean paused;
        try {
            paused = server.isPaused();
        } catch (Throwable t) {
            paused = null;
        }
        return Replies.info(a, server.getWorldData().getLevelName(), server.getPlayerCount(),
                server.getPlayerList().getMaxPlayers(), paused);
    }

    /** Start of a server tick: on the first tick start LiveNBT, then drain ops + periodically sample watches.
     * Object-typed: called through {@code LiveNbtBoot} method handles, whose bootstrap-loaded
     * signatures cannot mention Minecraft classes. */
    public static void onServerTick(Object serverObj) {
        MinecraftServer server = (MinecraftServer) serverObj;
        if (started.compareAndSet(false, true)) {
            onServerStarted(server);
        }
        queue.drainAll();
        if (++tickCounter % SAMPLE_INTERVAL_TICKS == 0 && registry != null) {
            try {
                // keep the off-queue roots listing fresh, and tell clients when a player joins or leaves
                JsonObject roots = registry.listRoots();
                if (snapshots.setRoots(roots) && ws != null) ws.broadcast(Replies.rootsPush(roots));
                if (agentInfo != null) snapshots.setInfo(info(server, agentInfo));
                watches.sample(registry::resolve);
            } catch (Exception e) {
                LOG.error("LiveNBT: the live update sampler failed; watches may stop updating until the world is reopened", e);
            }
        }
    }

    /** Server is stopping (worlds still valid). Stops the WebSocket server and re-arms start for the next world.
     * Object-typed for the {@code LiveNbtBoot} method-handle bridge (see {@link #onServerTick}). */
    public static synchronized void onServerStopping(Object server) {
        stopWs(1000);
        // run stragglers (queued edits + the watch removals stopWs just enqueued) while this world's
        // server is still valid: nothing may survive the reload and execute against the next world
        queue.drainAll();
        presence.reset();     // no clients across a world reload; let the next world pause normally until one attaches
        registry = null;
        agentInfo = null;
        started.set(false);   // re-arm: the next world's first tick restarts LiveNBT (same JVM)
    }

    /**
     * True while an editor is attached. The agent weaves {@code Gui.isPausing()} to return false in
     * that case, so singleplayer keeps ticking (edits apply and sync live in-game) instead of
     * pausing when you tab to the app or open the menu: the automatic equivalent of Open to LAN.
     * Public because the woven advice may only call public members of this class.
     */
    public static boolean keepAwake() {
        return presence.anyConnected();
    }

    private static void stopWs(int timeoutMs) {
        if (ws != null) {
            try {
                ws.stop(timeoutMs);
            } catch (InterruptedException e) {
                Thread.currentThread().interrupt();
            }
            ws = null;
        }
    }

    private static boolean isLoopback(String bind) {
        return "127.0.0.1".equals(bind) || "localhost".equalsIgnoreCase(bind) || "::1".equals(bind);
    }

    /** {@code -Dlivenbt.config=<path>} override, else {@code <gamedir>/config/livenbt.json} (user.dir). */
    private static Path configFile() {
        String override = System.getProperty("livenbt.config");
        if (override != null && !override.isBlank()) {
            Path p = Path.of(override);
            return Files.isDirectory(p) ? p.resolve("livenbt.json") : p;
        }
        return Path.of(System.getProperty("user.dir"), "config", "livenbt.json");
    }
}
