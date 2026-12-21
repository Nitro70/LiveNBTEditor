package com.example.alwaysday.hooks;

import java.io.IOException;
import java.io.Reader;
import java.io.Writer;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.Properties;

/**
 * A tiny config file: {@code config/<mod_id>.properties} in the game folder (for a dedicated server,
 * the server folder). It is created with defaults the first time and re-read whenever you save it,
 * so you can change settings without restarting the game.
 */
final class ModConfig {

    private final Path file;
    private long lastModified = -1;

    private boolean enabled = true;
    private long nightStartsAt = 12000;   // sunset
    private long resetTo = 1000;          // early morning

    ModConfig(String modId) {
        // user.dir is the folder the game (or server) was started in.
        this.file = Path.of(System.getProperty("user.dir"), "config", modId + ".properties");
    }

    Path file() { return file; }
    boolean enabled() { return enabled; }
    long nightStartsAt() { return nightStartsAt; }
    long resetTo() { return resetTo; }

    void reloadIfChanged() {
        try {
            if (!Files.exists(file)) writeDefaults();
            long modified = Files.getLastModifiedTime(file).toMillis();
            if (modified == lastModified) return;
            lastModified = modified;
            Properties p = new Properties();
            try (Reader r = Files.newBufferedReader(file, StandardCharsets.UTF_8)) {
                p.load(r);
            }
            enabled = Boolean.parseBoolean(p.getProperty("enabled", "true").trim());
            nightStartsAt = parse(p.getProperty("night_starts_at"), 12000);
            resetTo = parse(p.getProperty("reset_to"), 1000);
        } catch (IOException e) {
            // A config problem should never stop the game: keep the last good values.
            System.err.println("[Always Day] could not read " + file + ": " + e);
        }
    }

    private void writeDefaults() throws IOException {
        Files.createDirectories(file.getParent());
        try (Writer w = Files.newBufferedWriter(file, StandardCharsets.UTF_8)) {
            w.write("# Always Day settings. Saved changes apply within a second, no restart needed.\n");
            w.write("enabled=true\n");
            w.write("# time of day (0 to 23999) at which night counts as started\n");
            w.write("night_starts_at=12000\n");
            w.write("# time of day to jump back to\n");
            w.write("reset_to=1000\n");
        }
    }

    private static long parse(String value, long fallback) {
        try {
            return value == null ? fallback : Long.parseLong(value.trim());
        } catch (NumberFormatException e) {
            return fallback;
        }
    }
}
