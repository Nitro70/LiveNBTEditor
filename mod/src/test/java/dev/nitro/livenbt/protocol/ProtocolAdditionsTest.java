package dev.nitro.livenbt.protocol;

import com.google.gson.JsonArray;
import com.google.gson.JsonObject;
import com.google.gson.JsonParser;
import dev.nitro.livenbt.net.LiveNbtServer;
import dev.nitro.livenbt.ops.OpQueue;
import dev.nitro.livenbt.path.NbtPath;
import dev.nitro.livenbt.roots.RootException;
import dev.nitro.livenbt.roots.RootRef;
import dev.nitro.livenbt.roots.RootSnapshots;
import org.junit.jupiter.api.Test;

import java.net.BindException;
import java.util.HashSet;
import java.util.Set;

import static org.junit.jupiter.api.Assertions.*;

/** The round 2 protocol additions: hello fields, info, error codes, roots push, session ids. */
class ProtocolAdditionsTest {

    private static final AgentInfo INFO = new AgentInfo("0.6.0", "26.4.1", AgentInfo.SIDE_SERVER, "00ff00ff00ff00ff");

    private static JsonObject parse(String s) { return JsonParser.parseString(s).getAsJsonObject(); }

    @Test void helloCarriesAgentGameSideAndSessionAndNothingSecret() {
        JsonObject h = parse(Replies.hello(INFO));
        assertEquals("hello", h.get("op").getAsString());
        assertEquals(1, h.get("protocol").getAsInt());           // unchanged: the additions are additive
        assertTrue(h.get("authRequired").getAsBoolean());
        assertEquals("0.6.0", h.get("agent").getAsString());
        assertEquals("26.4.1", h.get("minecraft").getAsString());
        assertEquals("server", h.get("side").getAsString());
        assertEquals("00ff00ff00ff00ff", h.get("session").getAsString());
        assertEquals(Set.of("op", "protocol", "authRequired", "agent", "minecraft", "side", "session"), h.keySet());
        // the old shape still exists for code that has no server info
        assertEquals(Set.of("op", "protocol", "authRequired"), parse(Replies.hello()).keySet());
    }

    @Test void infoHasEveryPinnedField() {
        JsonObject i = Replies.info(INFO, "New World", 2, 20, false);
        assertEquals("New World", i.get("world").getAsString());
        assertEquals("00ff00ff00ff00ff", i.get("session").getAsString());
        assertEquals("0.6.0", i.get("agent").getAsString());
        assertEquals("26.4.1", i.get("minecraft").getAsString());
        assertEquals("server", i.get("side").getAsString());
        assertEquals(2, i.get("players").getAsInt());
        assertEquals(20, i.get("maxPlayers").getAsInt());
        assertFalse(i.get("paused").getAsBoolean());
        assertFalse(Replies.info(INFO, "w", 0, 8, null).has("paused"));   // unknown pause state is left out
    }

    @Test void agentVersionComesFromTheBuild() {
        // processResources fills mod_version in; "unknown" would mean the resource is missing
        assertTrue(AgentInfo.agentVersion().matches("\\d+\\.\\d+\\.\\d+.*"), AgentInfo.agentVersion());
    }

    @Test void errorRepliesCarryACodeAndKeepTheText() {
        JsonObject e = parse(Replies.error(7, ErrorCode.NO_SUCH_PATH, "No such path: x."));
        assertEquals(7, e.get("id").getAsLong());
        assertFalse(e.get("ok").getAsBoolean());
        assertEquals("No such path: x.", e.get("error").getAsString());
        assertEquals("no_such_path", e.get("code").getAsString());
        assertEquals("internal", parse(Replies.error(1, "boom")).get("code").getAsString());
    }

    @Test void everyPinnedCodeHasItsWireName() {
        Set<String> wire = new HashSet<>();
        for (ErrorCode c : ErrorCode.values()) wire.add(c.wire());
        assertEquals(Set.of("not_authenticated", "bad_token", "no_such_root", "no_such_path", "player_offline",
                "bad_value", "read_only", "unsupported", "too_large", "busy", "internal"), wire);
    }

    @Test void errorsMapExceptionsToCodes() throws Exception {
        assertEquals(ErrorCode.PLAYER_OFFLINE, Errors.describe(new RootException(ErrorCode.PLAYER_OFFLINE, "x")).code());
        assertEquals(ErrorCode.BAD_VALUE, Errors.describe(new RootException("x")).code());   // default
        assertEquals(ErrorCode.NO_SUCH_PATH, Errors.describe(new NbtPath.PathException("x")).code());
        assertEquals(ErrorCode.BAD_VALUE, Errors.describe(new IllegalArgumentException("bad node")).code());
        Errors.Failure internal = Errors.describe(new NullPointerException());
        assertEquals(ErrorCode.INTERNAL, internal.code());
        assertTrue(internal.message().contains("game log"), internal.message());
        var root = assertThrows(RootException.class, () -> RootRef.parse("bogus:thing"));
        assertEquals(ErrorCode.NO_SUCH_ROOT, root.code());
    }

    @Test void plainMessagesStillContainTheWordsOldAppsLookFor() {
        // apps from before error codes match these substrings (case-insensitive)
        assertTrue(Errors.NOT_AUTHENTICATED.toLowerCase().contains("not authenticated"));
        assertTrue(Errors.noSuchPath("a.b").toLowerCase().startsWith("no such path"));
        assertTrue(RootRef.offlineMessage("Steve").contains("not online"));
        assertTrue(Errors.unknownOp("frobnicate", "0.6.0").contains("frobnicate"));
        for (String m : new String[]{Errors.NOT_AUTHENTICATED, Errors.BAD_TOKEN, Errors.REQUEST_TOO_LARGE,
                Errors.MISSING_VALUE, Errors.tooManyWatches(64), Errors.busy(10), Errors.noSuchPath("x"),
                RootRef.offlineMessage("Steve")}) {
            assertFalse(m.contains("\u2014") || m.contains("\u2013"), m);   // no long dashes
        }
        assertTrue(Errors.BAD_TOKEN.contains("config/livenbt.json"));     // says where the fix is
    }

    @Test void rootsPushHasTheRootsReplyShape() {
        JsonObject roots = new JsonObject();
        JsonArray players = new JsonArray();
        players.add("Steve");
        roots.add("players", players);
        roots.add("worlds", new JsonArray());
        JsonObject push = parse(Replies.rootsPush(roots));
        assertEquals("roots", push.get("op").getAsString());
        assertFalse(push.has("id"));
        assertEquals(roots, push.get("value"));
    }

    private static JsonObject roots(String... names) {
        JsonObject o = new JsonObject();
        JsonArray players = new JsonArray();
        for (String n : names) players.add(n);
        JsonArray worlds = new JsonArray();
        worlds.add("minecraft:overworld");
        o.add("players", players);
        o.add("worlds", worlds);
        return o;
    }

    @Test void rootsChangeDetectionFiresOncePerJoinOrLeave() {
        RootSnapshots s = new RootSnapshots();
        assertTrue(s.setRoots(roots()));                 // first real listing differs from the empty default
        assertFalse(s.setRoots(roots()));                // same content again: no push
        assertTrue(s.setRoots(roots("Steve")));          // join
        assertFalse(s.setRoots(roots("Steve")));
        assertTrue(s.setRoots(roots("Steve", "Alex")));  // second join
        assertTrue(s.setRoots(roots("Alex")));           // leave
        assertFalse(s.setRoots(roots("Alex")));
        assertEquals("Alex", s.roots().getAsJsonArray("players").get(0).getAsString());
    }

    @Test void infoSnapshotIsServedAsPublished() {
        RootSnapshots s = new RootSnapshots();
        assertNotNull(s.info());
        JsonObject i = Replies.info(INFO, "w", 1, 2, true);
        s.setInfo(i);
        assertSame(i, s.info());
    }

    @Test void sessionIsStablePerServerAndNewForAnotherServer() {
        SessionIds ids = new SessionIds();
        Object worldA = new Object(), worldB = new Object();
        String a = ids.forServer(worldA);
        assertTrue(a.matches("[0-9a-f]{16}"), a);
        assertEquals(a, ids.forServer(worldA));          // reconnect / LiveNBT restart in the same server
        String b = ids.forServer(worldB);                // another world opened in the same game
        assertNotEquals(a, b);
        assertNotEquals(a, ids.forServer(worldA));       // reopening A later is a new MinecraftServer too
        assertThrows(IllegalArgumentException.class, () -> ids.forServer(null));
    }

    @Test void opQueueRefusesClientRequestsWhenFull() {
        OpQueue q = new OpQueue();
        for (int i = 0; i < OpQueue.MAX_PENDING; i++) assertTrue(q.offer(() -> {}));
        assertFalse(q.offer(() -> {}));
        q.submit(() -> {});                               // internal clean-up still queues
        assertEquals(OpQueue.MAX_PENDING + 1, q.pending());
        q.drainAll();                                     // 1024 per tick
        assertEquals(OpQueue.MAX_PENDING + 1 - 1024, q.pending());
        assertTrue(q.offer(() -> {}));
    }

    @Test void portInUseLogLineSaysWhatToDo() {
        String m = LiveNbtServer.startFailure(new BindException("Address already in use: bind"),
                "127.0.0.1", 25599, "C:/mc/config/livenbt.json");
        assertTrue(m.contains("port 25599") && m.contains("in use"), m);
        assertTrue(m.contains("\"port\"") && m.contains("C:/mc/config/livenbt.json") && m.contains("25600"), m);
        String wrongIp = LiveNbtServer.startFailure(new RuntimeException(new BindException("Cannot assign requested address")),
                "10.9.9.9", 25599, "cfg.json");
        assertTrue(wrongIp.contains("10.9.9.9") && wrongIp.contains("\"bind\""), wrongIp);
        String other = LiveNbtServer.startFailure(new RuntimeException("boom"), "127.0.0.1", 25599, "cfg.json");
        assertTrue(other.contains("boom"), other);
        for (String s : new String[]{m, wrongIp, other}) assertFalse(s.contains("\u2014") || s.contains("\u2013"), s);
    }
}
