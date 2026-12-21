package dev.nitro.livenbt.watch;

import com.google.gson.JsonElement;
import com.google.gson.JsonNull;
import dev.nitro.livenbt.path.NbtPath;
import dev.nitro.livenbt.protocol.ErrorCode;
import dev.nitro.livenbt.protocol.NbtJson;
import dev.nitro.livenbt.protocol.Replies;
import dev.nitro.livenbt.roots.RootAdapter;
import net.minecraft.nbt.CollectionTag;
import net.minecraft.nbt.CompoundTag;
import net.minecraft.nbt.Tag;
import org.slf4j.Logger;
import org.slf4j.LoggerFactory;

import java.util.ArrayList;
import java.util.HashMap;
import java.util.Iterator;
import java.util.List;
import java.util.Map;
import java.util.Objects;
import java.util.Optional;
import java.util.concurrent.TimeUnit;
import java.util.function.LongSupplier;

/**
 * Watch subscriptions. All methods run on the server thread (via the op queue / tick handler).
 *
 * <p>Rate and size limits (A19): {@link #sample} runs every few ticks; a watch is pushed only when
 * its value changed since its last push, and at most once per {@link #MIN_PUSH_INTERVAL_MS}
 * (a change inside that window is sent by the first sample after it, with the newest value). A
 * watched value over {@link #MAX_NODES} NBT nodes or {@link #MAX_CHARS} characters of JSON is
 * refused when the watch is added, and a watch whose value grows past either limit is stopped
 * with a final {@code update} carrying {@code code: "too_large"}.
 */
public final class WatchManager {
    private static final Logger LOG = LoggerFactory.getLogger("livenbt");

    /** Largest watched value, counted in NBT nodes (every tag is one, every array entry is one).
     * {@code -Dlivenbt.watch.maxNodes=<n>} overrides it (10 to 100000), for servers with big data
     * or for tests. */
    public static final int MAX_NODES = budget("livenbt.watch.maxNodes", 2000, 10, 100_000);
    /** Largest watched value, counted in characters of its JSON push. */
    public static final int MAX_CHARS = 256 * 1024;
    /** Minimum time between two pushes of one watch: at most about 4 pushes a second. */
    public static final long MIN_PUSH_INTERVAL_MS = 240;
    private static final long MIN_PUSH_INTERVAL_NANOS = TimeUnit.MILLISECONDS.toNanos(MIN_PUSH_INTERVAL_MS);

    public interface Sender {
        void send(String json);
        boolean isOpen();
    }

    @FunctionalInterface
    public interface Resolver {
        RootAdapter resolve(String rootId) throws Exception;
    }

    private static final class Watch {
        final Sender sender; final String root; final String path;
        JsonElement last; // null = never sent
        long lastPushNanos;
        Watch(Sender sender, String root, String path) {
            this.sender = sender; this.root = root; this.path = path;
        }
    }

    private final List<Watch> watches = new ArrayList<>();
    private final LongSupplier clock;

    public WatchManager() { this(System::nanoTime); }

    private static int budget(String property, int fallback, int min, int max) {
        try {
            String s = System.getProperty(property);
            if (s == null || s.isBlank()) return fallback;
            return Math.max(min, Math.min(max, Integer.parseInt(s.trim())));
        } catch (RuntimeException e) {
            return fallback;
        }
    }

    /** @param clock monotonic nanoseconds (tests pass a fake one) */
    public WatchManager(LongSupplier clock) { this.clock = clock; }

    /** @return true if a new watch was registered (false = duplicate). */
    public boolean add(Sender sender, String root, String path) {
        if (find(sender, root, path) != null) return false;
        watches.add(new Watch(sender, root, path));
        return true;
    }

    /** @return true if a watch was removed. */
    public boolean remove(Sender sender, String root, String path) {
        return watches.remove(find(sender, root, path));
    }

    public void removeAll(Sender sender) {
        watches.removeIf(w -> w.sender == sender);
    }

    /** True when this sender already watches root/path. */
    public boolean has(Sender sender, String root, String path) {
        return find(sender, root, path) != null;
    }

    /** Number of watches this sender holds. */
    public int count(Sender sender) {
        int n = 0;
        for (Watch w : watches) if (w.sender == sender) n++;
        return n;
    }

    private Watch find(Sender sender, String root, String path) {
        for (Watch w : watches) {
            if (w.sender == sender && w.root.equals(root) && w.path.equals(path)) return w;
        }
        return null;
    }

    /**
     * Why {@code value} is too big to watch, in plain words, or null when it fits. Used before a
     * watch is added (the reply then carries {@code too_large}).
     */
    public static String sizeProblem(String path, Tag value) {
        if (value == null) return null;
        int nodes = countNodes(value, MAX_NODES + 1);
        if (nodes > MAX_NODES) return tooManyNodes(path, "has more than " + MAX_NODES + " entries");
        int chars = NbtJson.toJson(value).toString().length();
        if (chars > MAX_CHARS) return tooManyNodes(path, "is " + (chars / 1024) + " KB of data (limit " + (MAX_CHARS / 1024) + " KB)");
        return null;
    }

    private static String tooManyNodes(String path, String what) {
        return "That value is too big to watch live: " + (path.isEmpty() ? "the whole root" : path) + " " + what
                + ". Watch a smaller part instead, such as one item or one field, or refresh it by hand.";
    }

    /** NBT nodes in {@code tag}: one per tag, plus one per array entry. Stops counting at {@code stopAt}. */
    public static int countNodes(Tag tag, int stopAt) {
        int[] n = {0};
        count(tag, n, stopAt);
        return n[0];
    }

    private static void count(Tag tag, int[] n, int stopAt) {
        if (n[0] >= stopAt) return;
        n[0]++;
        if (tag instanceof CompoundTag c) {
            for (String key : c.keySet()) {
                count(c.get(key), n, stopAt);
                if (n[0] >= stopAt) return;
            }
        } else if (tag instanceof net.minecraft.nbt.ListTag list) {
            for (Tag t : list) {
                count(t, n, stopAt);
                if (n[0] >= stopAt) return;
            }
        } else if (tag instanceof CollectionTag array) {   // byte, int and long arrays
            n[0] += array.size();
        }
    }

    /** Evaluate all watches; push values that changed since their last push, rate limited. */
    public void sample(Resolver resolver) {
        watches.removeIf(w -> !w.sender.isOpen());
        long nowNanos = clock.getAsLong();
        Map<String, Optional<CompoundTag>> snapshots = new HashMap<>();
        for (Iterator<Watch> it = watches.iterator(); it.hasNext(); ) {
            Watch w = it.next();
            try {
                // Throttle first: a watch pushed less than the interval ago is not even evaluated,
                // so a busy subtree costs nothing between pushes. The first push is never delayed.
                if (w.last != null && nowNanos - w.lastPushNanos < MIN_PUSH_INTERVAL_NANOS) continue;
                CompoundTag snap = snapshots.computeIfAbsent(w.root, id -> {
                    try {
                        return Optional.of(resolver.resolve(id).snapshot());
                    } catch (Exception e) {
                        LOG.debug("watch sample: root {} unavailable: {}", id, e.toString());
                        return Optional.empty();
                    }
                }).orElse(null);
                JsonElement now = JsonNull.INSTANCE;
                if (snap != null) {
                    try {
                        Tag t = NbtPath.get(snap, w.path);
                        if (t != null) {
                            if (countNodes(t, MAX_NODES + 1) > MAX_NODES) {
                                drop(it, w, "has grown past " + MAX_NODES + " entries");
                                continue;
                            }
                            now = NbtJson.toJson(t);
                        }
                    } catch (NbtPath.PathException ignored) {
                        // bad path counts as "gone"
                    }
                }
                if (!Objects.equals(now, w.last)) {
                    String push = Replies.update(w.root, w.path, now.isJsonNull() ? null : now);
                    if (push.length() > MAX_CHARS) {
                        drop(it, w, "has grown past " + (MAX_CHARS / 1024) + " KB of data");
                        continue;
                    }
                    w.last = now;
                    w.lastPushNanos = nowNanos;
                    // a throwing sender is dying and will be pruned next sample
                    w.sender.send(push);
                }
            } catch (Exception e) {
                LOG.warn("LiveNBT: could not send a live update for {} {}: {}", w.root, w.path, e.toString());
            }
        }
    }

    private static void drop(Iterator<Watch> it, Watch w, String why) {
        it.remove();
        String shown = w.path.isEmpty() ? "the whole root" : w.path;
        w.sender.send(Replies.updateDropped(w.root, w.path, ErrorCode.TOO_LARGE,
                "Stopped watching " + shown + " because it " + why + ", too big to watch live."
                        + " Watch a smaller part instead, such as one item or one field."));
    }
}
