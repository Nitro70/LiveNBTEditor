package dev.nitro.livenbt.watch;

import dev.nitro.livenbt.roots.RootAdapter;
import dev.nitro.livenbt.roots.RootException;
import net.minecraft.nbt.CompoundTag;
import net.minecraft.nbt.Tag;
import org.junit.jupiter.api.Test;

import java.util.ArrayList;
import java.util.List;

import static org.junit.jupiter.api.Assertions.*;

class WatchManagerTest {

    /** Adapter over a mutable CompoundTag; set/add/delete unused here. */
    private static final class FakeRoot implements RootAdapter {
        CompoundTag data = new CompoundTag();
        boolean gone = false;
        @Override public CompoundTag snapshot() throws RootException {
            if (gone) throw new RootException("gone");
            return data.copy();
        }
        @Override public void set(String p, Tag v) {}
        @Override public void add(String p, Tag v) {}
        @Override public void delete(String p) {}
    }

    private static final class FakeSender implements WatchManager.Sender {
        final List<String> sent = new ArrayList<>();
        boolean open = true;
        @Override public void send(String json) { sent.add(json); }
        @Override public boolean isOpen() { return open; }
    }

    @Test
    void sendsInitialValueThenOnlyChanges() {
        FakeRoot root = new FakeRoot();
        root.data.putInt("hp", 20);
        FakeSender sender = new FakeSender();
        WatchManager wm = stepping();
        wm.add(sender, "player:Bob", "hp");

        wm.sample(id -> root);
        assertEquals(1, sender.sent.size());            // initial push
        assertTrue(sender.sent.get(0).contains("\"v\":20"));

        wm.sample(id -> root);
        assertEquals(1, sender.sent.size());            // unchanged -> no push

        root.data.putInt("hp", 15);
        wm.sample(id -> root);
        assertEquals(2, sender.sent.size());            // changed -> push
        assertTrue(sender.sent.get(1).contains("\"v\":15"));
    }

    @Test
    void missingPathOrRootPushesNullOnce() {
        FakeRoot root = new FakeRoot();
        root.data.putInt("hp", 20);
        FakeSender sender = new FakeSender();
        WatchManager wm = stepping();
        wm.add(sender, "player:Bob", "hp");
        wm.sample(id -> root);

        root.gone = true;
        wm.sample(id -> root);
        assertEquals(2, sender.sent.size());
        assertTrue(sender.sent.get(1).contains("\"value\":null"));
        wm.sample(id -> root);
        assertEquals(2, sender.sent.size());            // still gone -> no repeat
    }

    @Test
    void unwatchAndClosedSendersAreRemoved() {
        FakeRoot root = new FakeRoot();
        root.data.putInt("hp", 20);
        FakeSender sender = new FakeSender();
        WatchManager wm = stepping();
        wm.add(sender, "player:Bob", "hp");
        wm.remove(sender, "player:Bob", "hp");
        wm.sample(id -> root);
        assertEquals(0, sender.sent.size());

        wm.add(sender, "player:Bob", "hp");
        sender.open = false;
        wm.sample(id -> root);                          // pruned before evaluation
        root.data.putInt("hp", 1);
        wm.sample(id -> root);
        assertEquals(0, sender.sent.size());
    }

    @Test
    void duplicateAddIsIgnored() {
        FakeRoot root = new FakeRoot();
        root.data.putInt("hp", 20);
        FakeSender sender = new FakeSender();
        WatchManager wm = stepping();
        wm.add(sender, "player:Bob", "hp");
        wm.add(sender, "player:Bob", "hp");
        wm.sample(id -> root);
        assertEquals(1, sender.sent.size());            // one watch, one push
    }

    @Test
    void removeAllDropsEverythingForSender() {
        FakeRoot root = new FakeRoot();
        root.data.putInt("hp", 20);
        FakeSender sender = new FakeSender();
        WatchManager wm = stepping();
        wm.add(sender, "player:Bob", "hp");
        wm.add(sender, "player:Bob", "");
        wm.removeAll(sender);
        wm.sample(id -> root);
        assertEquals(0, sender.sent.size());
    }

    @Test
    void twoWatchesShareOneSnapshotAndFailingRootResolvesOnce() {
        final int[] resolves = {0};
        FakeRoot root = new FakeRoot();
        root.gone = true;
        FakeSender sender = new FakeSender();
        WatchManager wm = stepping();
        wm.add(sender, "player:Bob", "hp");
        wm.add(sender, "player:Bob", "xp");
        wm.sample(id -> { resolves[0]++; return root; });
        assertEquals(1, resolves[0]);                  // one resolve per root per sample
        assertEquals(2, sender.sent.size());           // both watches got a null push
    }

    @Test
    void missingPathOnLiveRootPushesNullOnce() {
        FakeRoot root = new FakeRoot();
        root.data.putInt("hp", 20);
        FakeSender sender = new FakeSender();
        WatchManager wm = stepping();
        wm.add(sender, "player:Bob", "nope");
        wm.sample(id -> root);
        assertEquals(1, sender.sent.size());
        assertTrue(sender.sent.get(0).contains("\"value\":null"));
        wm.sample(id -> root);
        assertEquals(1, sender.sent.size());
    }

    @Test
    void addAndRemoveReportWhetherTheyChangedAnything() {
        FakeRoot root = new FakeRoot();
        FakeSender sender = new FakeSender();
        WatchManager wm = stepping();
        assertTrue(wm.add(sender, "player:Bob", "hp"));
        assertFalse(wm.add(sender, "player:Bob", "hp"));   // duplicate
        assertTrue(wm.remove(sender, "player:Bob", "hp"));
        assertFalse(wm.remove(sender, "player:Bob", "hp")); // already gone
    }

    @Test
    void throwingSenderDoesNotKillTheSample() {
        FakeRoot root = new FakeRoot();
        root.data.putInt("hp", 20);
        WatchManager.Sender thrower = new WatchManager.Sender() {
            @Override public void send(String json) { throw new RuntimeException("socket died"); }
            @Override public boolean isOpen() { return true; }
        };
        FakeSender good = new FakeSender();
        WatchManager wm = stepping();
        wm.add(thrower, "player:Bob", "hp");
        wm.add(good, "player:Bob", "hp");
        wm.sample(id -> root);                          // must not throw
        assertEquals(1, good.sent.size());              // good sender still served
    }

    // ---- throttling and size budget (A19) ----

    /** A WatchManager whose clock moves 250 ms forward on every sample (one sample per push window). */
    private static WatchManager stepping() {
        long[] t = {0};
        return new WatchManager(() -> t[0] += 250_000_000L);
    }

    @Test
    void changesInsideThePushWindowAreHeldBackThenSentWithTheNewestValue() {
        long[] now = {0};
        WatchManager wm = new WatchManager(() -> now[0]);
        FakeRoot root = new FakeRoot();
        root.data.putInt("hp", 20);
        FakeSender sender = new FakeSender();
        wm.add(sender, "player:Bob", "hp");

        wm.sample(id -> root);                          // t=0: first push is never delayed
        assertEquals(1, sender.sent.size());

        root.data.putInt("hp", 19);
        now[0] = 50_000_000L;                           // 50 ms later: inside the window
        wm.sample(id -> root);
        root.data.putInt("hp", 18);
        now[0] = 200_000_000L;                          // 200 ms: still inside
        wm.sample(id -> root);
        assertEquals(1, sender.sent.size());

        now[0] = WatchManager.MIN_PUSH_INTERVAL_MS * 1_000_000L;   // window over
        wm.sample(id -> root);
        assertEquals(2, sender.sent.size());
        assertTrue(sender.sent.get(1).contains("\"v\":18"), sender.sent.get(1));   // newest, 19 skipped
    }

    @Test
    void aValueChangingEverySampleIsPushedAtMostAboutFourTimesASecond() {
        long[] now = {0};
        WatchManager wm = new WatchManager(() -> now[0]);
        FakeRoot root = new FakeRoot();
        FakeSender sender = new FakeSender();
        wm.add(sender, "player:Bob", "t");
        // a lagging server catching up: a sample every 10 ms for one second, value changes each time
        for (int i = 0; i <= 100; i++) {
            now[0] = i * 10_000_000L;
            root.data.putInt("t", i);
            wm.sample(id -> root);
        }
        assertTrue(sender.sent.size() <= 5, "pushes in one second: " + sender.sent.size());
        assertTrue(sender.sent.size() >= 4, "pushes in one second: " + sender.sent.size());
    }

    @Test
    void unchangedValueIsNeverPushedTwice() {
        WatchManager wm = stepping();
        FakeRoot root = new FakeRoot();
        root.data.putInt("hp", 20);
        FakeSender sender = new FakeSender();
        wm.add(sender, "player:Bob", "hp");
        for (int i = 0; i < 20; i++) wm.sample(id -> root);
        assertEquals(1, sender.sent.size());
    }

    private static CompoundTag bigCompound(int entries) {
        CompoundTag big = new CompoundTag();
        for (int i = 0; i < entries; i++) big.putInt("k" + i, i);
        return big;
    }

    @Test
    void sizeProblemRefusesValuesOverTheBudget() {
        assertNull(WatchManager.sizeProblem("hp", net.minecraft.nbt.IntTag.valueOf(3)));
        assertNull(WatchManager.sizeProblem("small", bigCompound(WatchManager.MAX_NODES - 1)));   // + itself = MAX
        String msg = WatchManager.sizeProblem("Inventory", bigCompound(WatchManager.MAX_NODES));
        assertNotNull(msg);
        assertTrue(msg.contains("Inventory") && msg.contains("smaller part"), msg);
        assertNotNull(WatchManager.sizeProblem("", bigCompound(5000)));
        // few nodes but a lot of text: the JSON budget catches it
        CompoundTag text = new CompoundTag();
        text.putString("s", "x".repeat(WatchManager.MAX_CHARS + 10));
        assertNotNull(WatchManager.sizeProblem("s", text));
        assertNull(WatchManager.sizeProblem("gone", null));
    }

    @Test
    void countNodesCountsArrayEntriesAndStopsEarly() {
        CompoundTag t = new CompoundTag();
        t.putIntArray("UUID", new int[]{1, 2, 3, 4});     // 1 + 4
        net.minecraft.nbt.ListTag list = new net.minecraft.nbt.ListTag();
        list.add(net.minecraft.nbt.StringTag.valueOf("a"));
        t.put("Tags", list);                              // 1 + 1
        assertEquals(1 + 5 + 2, WatchManager.countNodes(t, Integer.MAX_VALUE));
        assertEquals(3, WatchManager.countNodes(bigCompound(10_000), 3));
    }

    @Test
    void aWatchThatGrowsTooLargeIsStoppedWithACode() {
        WatchManager wm = stepping();
        FakeRoot root = new FakeRoot();
        root.data.put("box", bigCompound(3));
        FakeSender sender = new FakeSender();
        wm.add(sender, "player:Bob", "box");
        wm.sample(id -> root);
        assertEquals(1, sender.sent.size());
        root.data.put("box", bigCompound(WatchManager.MAX_NODES + 50));
        wm.sample(id -> root);
        assertEquals(2, sender.sent.size());
        String last = sender.sent.get(1);
        assertTrue(last.contains("\"code\":\"too_large\"") && last.contains("\"value\":null"), last);
        assertEquals(0, wm.count(sender));               // the watch is gone
        wm.sample(id -> root);
        assertEquals(2, sender.sent.size());
    }

    @Test
    void countAndHasTrackOneSender() {
        WatchManager wm = stepping();
        FakeSender a = new FakeSender(), b = new FakeSender();
        wm.add(a, "player:Bob", "hp");
        wm.add(a, "player:Bob", "xp");
        wm.add(b, "player:Bob", "hp");
        assertEquals(2, wm.count(a));
        assertEquals(1, wm.count(b));
        assertTrue(wm.has(a, "player:Bob", "xp"));
        assertFalse(wm.has(b, "player:Bob", "xp"));
    }
}
