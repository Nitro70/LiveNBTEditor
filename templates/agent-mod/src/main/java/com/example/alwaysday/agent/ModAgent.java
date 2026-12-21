package com.example.alwaysday.agent;

import com.example.alwaysday.boot.ModBoot;
import net.bytebuddy.agent.builder.AgentBuilder;
import net.bytebuddy.asm.Advice;

import java.io.IOException;
import java.lang.instrument.Instrumentation;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.jar.JarEntry;
import java.util.jar.JarFile;
import java.util.jar.JarOutputStream;
import java.util.zip.ZipEntry;

import static net.bytebuddy.matcher.ElementMatchers.named;

/**
 * The entry point of the mod. The JVM calls one of two methods, depending on how the mod got in:
 *
 * <ul>
 *   <li>{@link #premain}: the game was started with {@code -javaagent:always_day-1.0.0.jar}.
 *       This runs before any Minecraft class is loaded.</li>
 *   <li>{@link #agentmain}: the LiveNBT app injected the jar into a game that was already running
 *       ("dynamic attach"). Minecraft's classes are already loaded, so ByteBuddy re-transforms
 *       them in place.</li>
 * </ul>
 *
 * <p>Rules this class follows (each one was learned the hard way on real servers):
 * <ol>
 *   <li>Never mention a Minecraft class here. This class is loaded by the JVM's system class
 *       loader, and on a dedicated server the game's classes are NOT visible from it.</li>
 *   <li>The code we weave into the game (the {@code Advice} classes below) only calls
 *       {@link ModBoot}, which we put in the bootstrap class loader so every loader can see it.</li>
 *   <li>Every Advice uses {@code suppress = Throwable.class}: if your code throws, the exception
 *       is swallowed and the game keeps running. A broken hook must never crash the game.</li>
 * </ol>
 */
public final class ModAgent {

    /** Installing twice would weave every hook twice, so remember that we already did it. */
    private static final AtomicBoolean INSTALLED = new AtomicBoolean();

    private ModAgent() {}

    /** Called when the game starts with -javaagent. {@code args} is the text after "=" (or null). */
    public static void premain(String args, Instrumentation inst) {
        install(args, inst, "premain (-javaagent)");
    }

    /** Called when the jar is injected into a running game (dynamic attach). */
    public static void agentmain(String args, Instrumentation inst) {
        install(args, inst, "agentmain (dynamic attach)");
    }

    private static void install(String args, Instrumentation inst, String how) {
        if (!INSTALLED.compareAndSet(false, true)) {
            System.out.println("[Always Day] already installed in this game, ignoring the second load");
            return;
        }
        Path jar = ownJar();
        try {
            // Must happen BEFORE the first line below that touches ModBoot.
            injectBootClass(inst, jar);
        } catch (Exception e) {
            System.err.println("[Always Day] could not set up the bootstrap bridge, dedicated servers will not work: " + e);
        }
        ModBoot.agentJar = jar.toString();
        ModBoot.agentArgs = args;

        new AgentBuilder.Default()
                // Needed for dynamic attach: rewrite classes that are already loaded.
                .with(AgentBuilder.RedefinitionStrategy.RETRANSFORMATION)
                // Print weaving errors to the game log instead of failing silently.
                .with(AgentBuilder.Listener.StreamWriting.toSystemError().withErrorsOnly())
                // HOOK: MinecraftServer.tickServer runs 20 times a second, on the client's built-in
                // server (singleplayer) and on a dedicated server alike. Find method names with
                //   javap -cp <minecraft jar> net.minecraft.server.MinecraftServer
                .type(named("net.minecraft.server.MinecraftServer"))
                .transform((builder, type, loader, module, domain) -> builder
                        .visit(Advice.to(TickAdvice.class).on(named("tickServer"))))
                .installOn(inst);

        System.out.println("[Always Day] loaded via " + how + ", hooked MinecraftServer.tickServer"
                + (args == null || args.isBlank() ? "" : ", options: " + args));
    }

    /**
     * Copies ONLY ModBoot.class into a tiny temporary jar and adds that jar to the bootstrap class
     * loader. Why only that one class: if the whole mod jar were on the bootstrap path, all of your
     * classes would load there, where the Minecraft classes are invisible.
     */
    private static void injectBootClass(Instrumentation inst, Path agentJar) throws IOException {
        // A plain string on purpose: writing ModBoot.class here would load ModBoot from the wrong
        // (system) class loader before the bootstrap copy exists.
        String entry = "com/example/alwaysday/boot/ModBoot.class";
        Path bootJar = Files.createTempFile("always_day-boot", ".jar");
        bootJar.toFile().deleteOnExit();
        try (JarFile self = new JarFile(agentJar.toFile());
             JarOutputStream out = new JarOutputStream(Files.newOutputStream(bootJar))) {
            ZipEntry cls = self.getEntry(entry);
            if (cls == null) throw new IOException(entry + " is missing from " + agentJar);
            out.putNextEntry(new JarEntry(entry));
            self.getInputStream(cls).transferTo(out);
            out.closeEntry();
        }
        inst.appendToBootstrapClassLoaderSearch(new JarFile(bootJar.toFile()));
    }

    /** The path of this mod's own jar file. */
    private static Path ownJar() {
        try {
            return Path.of(ModAgent.class.getProtectionDomain().getCodeSource().getLocation().toURI());
        } catch (Exception e) {
            throw new IllegalStateException("cannot find the mod's own jar", e);
        }
    }

    /**
     * This code is copied INTO MinecraftServer.tickServer at the very start of the method.
     * Keep it tiny: just hand over to the bridge. {@code @Advice.This} is the server object.
     */
    public static class TickAdvice {
        @Advice.OnMethodEnter(suppress = Throwable.class)
        static void enter(@Advice.This Object server) {
            ModBoot.onTick(server);
        }
    }
}
