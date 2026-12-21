package dev.nitro.livenbt.roots;

import com.google.gson.JsonArray;
import com.google.gson.JsonObject;

/**
 * Server-thread-maintained snapshots of the read-only listings the app needs before it can do
 * anything: the available roots (players + worlds), the item/enchantment registries and the
 * {@code info} block (world name, player counts, pause state).
 *
 * <p>These are served to the WebSocket thread <em>directly</em>, bypassing the op queue. The queue
 * only drains on a server tick, so anything routed through it silently times out whenever the
 * integrated server is paused (singleplayer with the app focused, a menu open, not open to LAN),
 * which is exactly when the user is clicking around in the desktop app. These are pure reads, so
 * we snapshot them on the server thread and let the WS thread hand back the latest snapshot
 * instantly, paused or not.
 *
 * <p>Each setter publishes a brand-new {@link JsonObject}; readers only ever serialize it. The
 * {@code volatile} reference is the entire synchronization: a published object is never mutated.
 */
public final class RootSnapshots {

    private static JsonObject emptyRoots() {
        JsonObject o = new JsonObject();
        o.add("players", new JsonArray());
        o.add("worlds", new JsonArray());
        return o;
    }

    private static JsonObject emptyRegistries() {
        JsonObject o = new JsonObject();
        o.add("items", new JsonArray());
        o.add("enchantments", new JsonArray());
        return o;
    }

    /** Valid-but-empty shapes so a request that races startup gets a well-formed reply, never null. */
    private volatile JsonObject roots = emptyRoots();
    private volatile JsonObject registries = emptyRegistries();
    private volatile JsonObject info = new JsonObject();

    /** WS thread. */
    public JsonObject roots() { return roots; }

    /** WS thread. */
    public JsonObject registries() { return registries; }

    /** WS thread. Empty until the first sample after start. */
    public JsonObject info() { return info; }

    /**
     * Server thread. Publishes the roots listing and reports whether it differs from the previous
     * one (same players and worlds in the same order count as unchanged). The caller pushes
     * {@code {"op":"roots"}} to clients only on a change, so a join or leave is pushed once.
     *
     * @return true when the listing changed
     */
    public boolean setRoots(JsonObject roots) {
        boolean changed = !roots.equals(this.roots);
        this.roots = roots;
        return changed;
    }

    /** Server thread. */
    public void setRegistries(JsonObject registries) { this.registries = registries; }

    /** Server thread. */
    public void setInfo(JsonObject info) { this.info = info; }
}
