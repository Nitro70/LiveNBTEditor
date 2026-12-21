package com.example.alwaysday.hooks;

import net.minecraft.server.MinecraftServer;
import net.minecraft.server.level.ServerLevel;
import org.slf4j.Logger;
import org.slf4j.LoggerFactory;

/**
 * YOUR MOD LOGIC LIVES HERE. This class is loaded next to the game, so it can use any Minecraft
 * class directly. Everything in it runs on the server thread, the same thread the game uses for
 * the world, so it is safe to change the world from here.
 *
 * <p>The example: once a second, check the overworld's time of day. If night has started, set the
 * time back to morning. You can switch it off or change the times in
 * {@code config/always_day.properties} while the game runs.
 *
 * <p>To find other methods to hook or call, list a class with javap, for example:
 * <pre>javap -cp &lt;minecraft jar&gt; net.minecraft.server.players.PlayerList</pre>
 * Minecraft 26.x is not obfuscated, so the names javap prints are the real names.
 */
public final class ModHooks {

    private static final Logger LOG = LoggerFactory.getLogger("Always Day");
    /** The server log does not print logger names, so every message starts with this tag. */
    private static final String TAG = "[Always Day] ";

    /** One Minecraft day is 24000 ticks: 0 is sunrise, 6000 noon, 12000 sunset, 18000 midnight. */
    private static final long DAY_LENGTH = 24000;

    private static final ModConfig config = new ModConfig("always_day");
    private static long ticks;
    private static boolean greeted;

    private ModHooks() {}

    /** Called by ModBoot from MinecraftServer.tickServer, 20 times a second. */
    public static void onServerTick(Object serverObject) {
        MinecraftServer server = (MinecraftServer) serverObject;
        if (!greeted) {
            greeted = true;
            config.reloadIfChanged();
            LOG.info(TAG + "running on {} (config: {}, enabled={})",
                    server.getClass().getSimpleName(), config.file().toAbsolutePath(), config.enabled());
        }
        // Do the real work once a second (every 20 ticks), not every tick.
        if (++ticks % 20 != 0) return;
        config.reloadIfChanged();
        if (!config.enabled()) return;

        ServerLevel overworld = server.overworld();
        if (overworld == null) return;   // still loading
        long timeOfDay = overworld.getOverworldClockTime() % DAY_LENGTH;
        if (timeOfDay >= config.nightStartsAt()) {
            // The simplest reliable way to change game state is to run a normal command as the
            // server console. withSuppressedOutput() keeps it out of the chat and the log.
            server.getCommands().performPrefixedCommand(
                    server.createCommandSourceStack().withSuppressedOutput(),
                    "time set " + config.resetTo());
            LOG.info(TAG + "night was starting (time {}), set the time back to {}", timeOfDay, config.resetTo());
        }
    }
}
