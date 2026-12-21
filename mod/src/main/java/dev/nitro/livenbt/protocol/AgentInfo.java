package dev.nitro.livenbt.protocol;

import com.google.gson.JsonObject;

import java.io.InputStream;
import java.util.Properties;

/**
 * The facts about this agent and the server it runs in that never change while one
 * MinecraftServer is running. Sent in {@code hello} (pre-auth, so nothing here may be secret) and
 * in the {@code info} reply.
 *
 * @param agent     LiveNBT agent version, e.g. {@code 0.6.0}
 * @param minecraft game version the server reports, e.g. {@code 26.4.1}
 * @param side      {@code client} (integrated server inside the game) or {@code server} (dedicated)
 * @param session   random hex, new for every MinecraftServer instance (see {@link SessionIds})
 */
public record AgentInfo(String agent, String minecraft, String side, String session) {

    public static final String SIDE_CLIENT = "client";
    public static final String SIDE_SERVER = "server";

    private static final String VERSION_RESOURCE = "/dev/nitro/livenbt/agent-version.properties";
    private static volatile String cachedVersion;

    /** Adds the four fields to a JSON object (hello and info share them). */
    public void addTo(JsonObject o) {
        o.addProperty("agent", agent);
        o.addProperty("minecraft", minecraft);
        o.addProperty("side", side);
        o.addProperty("session", session);
    }

    /**
     * The agent version baked into the jar at build time (gradle processResources), or
     * {@code "unknown"} when the resource is missing (running from an IDE without a build).
     */
    public static String agentVersion() {
        String v = cachedVersion;
        if (v != null) return v;
        v = "unknown";
        try (InputStream in = AgentInfo.class.getResourceAsStream(VERSION_RESOURCE)) {
            if (in != null) {
                Properties p = new Properties();
                p.load(in);
                String s = p.getProperty("version", "").trim();
                if (!s.isEmpty() && !s.contains("${")) v = s;
            }
        } catch (Exception ignored) {
            // fall back to "unknown"
        }
        cachedVersion = v;
        return v;
    }
}
