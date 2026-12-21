package dev.nitro.livenbt.protocol;

import com.google.gson.JsonElement;
import com.google.gson.JsonNull;
import com.google.gson.JsonObject;
import java.util.Objects;

public final class Replies {
    private Replies() {}

    public static final int PROTOCOL = 1;

    public static String ok(long id) {
        JsonObject o = new JsonObject();
        o.addProperty("id", id);
        o.addProperty("ok", true);
        return o.toString();
    }

    public static String ok(long id, JsonElement value) {
        Objects.requireNonNull(value, "value");
        JsonObject o = new JsonObject();
        o.addProperty("id", id);
        o.addProperty("ok", true);
        o.add("value", value);
        return o.toString();
    }

    /** An error reply without a code (kept for callers that predate codes): code {@code internal}. */
    public static String error(long id, String message) {
        return error(id, ErrorCode.INTERNAL, message);
    }

    /** {@code {"id", "ok": false, "error": <plain text>, "code": <machine code>}}. */
    public static String error(long id, ErrorCode code, String message) {
        if (message == null) message = "internal error";
        JsonObject o = new JsonObject();
        o.addProperty("id", id);
        o.addProperty("ok", false);
        o.addProperty("error", message);
        o.addProperty("code", (code == null ? ErrorCode.INTERNAL : code).wire());
        return o.toString();
    }

    /** The bare hello of an agent that knows nothing about its server (tests, old shape). */
    public static String hello() {
        JsonObject o = new JsonObject();
        o.addProperty("op", "hello");
        o.addProperty("protocol", PROTOCOL);
        o.addProperty("authRequired", true);
        return o.toString();
    }

    /** Hello with the agent, game, side and session fields. Pre-auth, so nothing secret. */
    public static String hello(AgentInfo info) {
        JsonObject o = new JsonObject();
        o.addProperty("op", "hello");
        o.addProperty("protocol", PROTOCOL);
        o.addProperty("authRequired", true);
        if (info != null) info.addTo(o);
        return o.toString();
    }

    /**
     * The info reply value: {@code {world, session, agent, minecraft, side, players, maxPlayers,
     * paused?}}. {@code paused} is left out when unknown.
     */
    public static JsonObject info(AgentInfo info, String world, int players, int maxPlayers, Boolean paused) {
        JsonObject o = new JsonObject();
        o.addProperty("world", world);
        info.addTo(o);
        o.addProperty("players", players);
        o.addProperty("maxPlayers", maxPlayers);
        if (paused != null) o.addProperty("paused", paused);
        return o;
    }

    /** Server push sent when the roots listing changes (a player joined or left). No id. */
    public static String rootsPush(JsonObject roots) {
        JsonObject o = new JsonObject();
        o.addProperty("op", "roots");
        o.add("value", roots);
        return o.toString();
    }

    public static String update(String root, String path, JsonElement valueOrNull) {
        JsonObject o = new JsonObject();
        o.addProperty("op", "update");
        o.addProperty("root", root);
        o.addProperty("path", path);
        o.add("value", valueOrNull == null ? JsonNull.INSTANCE : valueOrNull);
        return o.toString();
    }

    /**
     * The last push of a watch the agent dropped: {@code value} null (old clients read it as
     * "gone") plus {@code code} and {@code error} saying why.
     */
    public static String updateDropped(String root, String path, ErrorCode code, String message) {
        JsonObject o = new JsonObject();
        o.addProperty("op", "update");
        o.addProperty("root", root);
        o.addProperty("path", path);
        o.add("value", JsonNull.INSTANCE);
        o.addProperty("code", code.wire());
        o.addProperty("error", message);
        return o.toString();
    }
}
