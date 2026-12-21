# Always Day: an agent mod template

A minimal Minecraft 26.4.1 mod that runs **without a mod loader**. It is a Java agent: load it
with `-javaagent:always_day-1.0.0.jar`, or inject it into a running game from the LiveNBT app
(Agent mods page). It works in singleplayer and on dedicated servers.

The example keeps it daytime: once a second it checks the overworld's time and, when night
starts, sets it back to morning. Settings are in `config/always_day.properties` in the game or
server folder, re-read whenever you save the file.

## Build

Gradle 8.12 runs on Java 17 to 24 (use JDK 21). It compiles with Java 25, which it downloads by
itself if you do not have it.

```
gradlew.bat --no-daemon build
```

The mod is `build/libs/always_day-1.0.0.jar`.

## Where to change things

- `gradle.properties`: id, name, version, description, side, Minecraft version.
- `src/main/java/.../hooks/ModHooks.java`: what the mod does. Use any Minecraft class here.
- `src/main/java/.../agent/ModAgent.java`: which game methods are hooked.
- `src/main/java/.../boot/ModBoot.java`: the bridge that makes hooks work on dedicated servers.
  Usually left alone.

Read the full guide, including how to find method names with `javap` and how to test on a
headless server: https://github.com/Nitro70/LiveNBTEditor/blob/main/docs/agent-mods.md
