package com.example.alwaysday.boot;

import java.lang.invoke.MethodHandle;
import java.lang.invoke.MethodHandles;
import java.lang.invoke.MethodType;
import java.net.URL;
import java.net.URLClassLoader;
import java.nio.file.Path;

/**
 * The bridge between the woven game code and your mod. You normally do not need to change this.
 *
 * <p><b>Why it exists:</b> a 26.x dedicated server starts through a "bundler" that loads the game
 * in its own isolated class loader. That loader cannot see the jar you passed with -javaagent, so
 * woven code that called your classes directly would fail with NoClassDefFoundError. The agent
 * puts this one class into the bootstrap class loader, which every loader can see. On the first
 * tick it loads {@code ModHooks} in a new loader whose parent is the game's own loader, so your
 * hooks can use Minecraft classes AND your own classes.
 *
 * <p><b>Rule:</b> this class may only use {@code java.*} classes. The bootstrap loader cannot see
 * anything else, not even your other classes.
 */
public final class ModBoot {

    /** Path of the mod jar; set by ModAgent before anything is woven. */
    public static volatile String agentJar;
    /** The options text given at load time (-javaagent:mod.jar=OPTIONS, or the app's options box). */
    public static volatile String agentArgs;

    private static volatile MethodHandle tick;   // ModHooks.onServerTick(Object)
    private static volatile boolean failed;

    private ModBoot() {}

    /** Called from the woven MinecraftServer.tickServer, 20 times a second. */
    public static void onTick(Object server) {
        MethodHandle h = tick;
        if (h == null) {
            if (failed) return;
            init(server);
            h = tick;
            if (h == null) return;
        }
        try {
            h.invoke(server);
        } catch (Throwable t) {
            // Turn the mod off instead of throwing into the game every tick.
            failed = true;
            tick = null;
            System.err.println("[Always Day] the mod failed and has turned itself off:");
            t.printStackTrace();
        }
    }

    private static synchronized void init(Object server) {
        if (tick != null || failed) return;
        try {
            ClassLoader gameLoader = server.getClass().getClassLoader();
            ClassLoader modLoader = new URLClassLoader(new URL[]{Path.of(agentJar).toUri().toURL()}, gameLoader);
            Class<?> hooks = Class.forName("com.example.alwaysday.hooks.ModHooks", true, modLoader);
            tick = MethodHandles.publicLookup().findStatic(hooks, "onServerTick",
                    MethodType.methodType(void.class, Object.class));
        } catch (Throwable t) {
            failed = true;
            System.err.println("[Always Day] could not start, the mod is off for this session:");
            t.printStackTrace();
        }
    }
}
