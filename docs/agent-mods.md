# Agent mods: load your own mod into Minecraft without a mod loader

LiveNBT itself is a Java agent: a jar that the Java runtime loads into Minecraft, which then
rewrites a few game methods while the game runs. No Fabric, no Forge, no modified game files.
The **Agent mods** page in the LiveNBT app lets you do the same with any agent mod, one you
wrote or one you found online, using the exact method LiveNBT uses for itself.

This guide covers what works, how it works, how to make your own mod from our template, and
what to do when something goes wrong.

## What can and cannot be loaded

Without a mod loader, only **Java agents** can run. A jar is an agent when its
`META-INF/MANIFEST.MF` has a `Premain-Class` (loaded at game start) and/or an `Agent-Class`
(loaded into a game that is already running). They are usually built with ByteBuddy or ASM.

The app reads every jar you add and tells you what it is:

| The jar contains | It is | Runs without a loader? | What it needs instead |
|---|---|---|---|
| `Agent-Class` and/or `Premain-Class` | Agent mod | Yes | Nothing |
| `fabric.mod.json` | Fabric mod | No | Fabric Loader (and usually Fabric API), jar in `mods/` |
| `quilt.mod.json` | Quilt mod | No | Quilt Loader, jar in `mods/` |
| `META-INF/mods.toml`, `mcmod.info` | Forge mod | No | Minecraft Forge, jar in `mods/` |
| `META-INF/neoforge.mods.toml` | NeoForge mod | No | NeoForge, jar in `mods/` |
| `plugin.yml`, `paper-plugin.yml` | Server plugin | No | A Paper (or Spigot) server, jar in `plugins/` |
| Mixin configs only | Mixin mod | No | A loader that runs Mixin (Fabric, NeoForge, ...) |
| Classes, no agent entry | Library | No | Usually a dependency of some other mod |

Agents are not a way to run Fabric or Forge mods: those mods are written against their loader's
APIs and events, and Mixin needs the loader to apply it. The page says so instead of failing.

Two more limits worth knowing:

- **Agent-Class vs Premain-Class.** Only jars with `Agent-Class` can be injected into a running
  game. Jars with only `Premain-Class` must be installed so they load at game start.
- **Java cannot unload a mod.** Once injected, a mod stays until the game closes. Injecting a
  newer build into the same game run does not replace the old code. Restart the game to switch.

## Using the Agent mods page

1. **Add a mod.** Press **Add mod jar**, or drop jars onto the page. Agent mods go into your
   library (`%APPDATA%\LiveNBT\mods`). Other kinds are explained and not added.
2. **Mods from the internet.** Download the jar in your browser and add it, or paste a direct
   link under **Add a mod from a link**. The app downloads it, shows its size, SHA-256 and what
   it is, and only adds it when you press **Add to library**. It never runs a download.
3. **Pick the game.** The **Inject into** list shows every Minecraft client and dedicated server
   running on this PC, with its version. It refreshes every few seconds while the page is open.
4. **Inject now** loads the mod into the selected game right away. Before injecting, the app
   asks if the mod was already injected into that game, if its declared Minecraft version does
   not match, or if a client-only mod is about to go into a server. If the injection fails, the
   card shows what went wrong in plain words plus the raw output of the attacher.
5. **Install permanently** makes the mod load every time the game or server starts (it adds a
   `-javaagent` argument). If your LiveNBT build has no installer feature, the card shows the
   exact argument to add by hand, and **Copy -javaagent argument** puts it on the clipboard.
6. **Details** shows the manifest entries (`Premain-Class`, `Agent-Class`,
   `Can-Redefine-Classes`, `Can-Retransform-Classes`, `Boot-Class-Path`), the Java version the
   mod was compiled for, its SHA-256, and the `livenbt-mod.json` data. Disable a mod to keep it
   in the library but skip it in **Install all enabled permanently**.

### Agent options

Agents can take an option string, the part after `=` in `-javaagent:mod.jar=options`. The Details
panel has an **Options** box for injection. Passing options to a running game needs a LiveNBT
build whose attach helper (`SelfAttach`) accepts a third `<options>` argument. With an older
helper the mod is injected without them and the app tells you so.

## How it works (the proven method)

These are the same steps LiveNBT uses to load itself, tested on real 26.4.1 clients and
dedicated servers.

**Two ways in.** `-javaagent:mod.jar` on the Java command line calls the mod's `premain` before
the game starts. Dynamic attach calls `agentmain` in a game that is already running: a second
Java process connects to the game's JVM through the Attach API and asks it to load the jar.

**Minecraft's own Java does the attaching.** Every Java runtime Mojang ships includes the
`jdk.attach` module, so the app runs the game's own `java.exe`:

```
<game java.exe> --add-modules jdk.attach -cp livenbt-agent.jar dev.nitro.livenbt.attach.SelfAttach <pid> <mod.jar> [options]
```

Nothing else needs to be installed. The running game is found from its command line
(`net.minecraft.client.main.Main` for clients; a server jar with `net/minecraft/bundler/Main`
or `net/minecraft/server/Main` for dedicated servers).

**The jar is placed where the game can read it.** Some launchers run Minecraft sandboxed away
from arbitrary folders, so the app copies the mod into `<game folder>\livenbt-agents\` (or
`C:\ProgramData\LiveNBT\agents\`) first. The copy's name includes part of its hash, so a rebuilt
jar never collides with one the game still has open.

**The dedicated-server bridge.** A 26.x dedicated server starts through a "bundler" that loads
the game in its own isolated class loader. That loader cannot see the agent jar, so code woven
into a game method that calls your classes directly fails with `NoClassDefFoundError` on a
server, while working fine on the client. The fix, used by LiveNBT and by the template:

1. The agent copies one tiny class (`ModBoot`) into a temporary jar and adds it to the
   **bootstrap** class loader, which every class loader can see.
2. Woven code only ever calls `ModBoot`.
3. On the first call, `ModBoot` loads your real code (`ModHooks`) in a new class loader whose
   parent is the game's own loader, so it sees both Minecraft and your jar.

`ModBoot` may only use `java.*` classes, and the agent must not touch `ModBoot.class` before it
is in the bootstrap loader (the template uses the class name as a plain string for that reason).

**A broken hook must never crash the game.** Every ByteBuddy `Advice` in the template uses
`@Advice.OnMethodEnter(suppress = Throwable.class)`, and `ModBoot` turns the mod off on the first
error instead of throwing into the game every tick.

**Unobfuscated names.** Minecraft 26.1 and newer ship with their real names, so there is no
remapping. The name you hook is the name in the game.

## Making your own mod

### Start from the template

In the app: **Developer tools**, **New agent mod from template**. Enter a name, an id
(`my_mod`) and a Java package that is yours (`com.yourname.mymod`), then choose a folder. You can
also copy `templates/agent-mod` from this repository by hand.

The package must be unique: two agent mods with the same package would share one bootstrap
class inside the game.

The example mod, **Always Day**, checks the overworld's time once a second and sets it back to
morning when night starts. Its settings live in `config/<mod_id>.properties` in the game (or
server) folder and are re-read when you save the file.

### Build it

You need a JDK 21 (for Gradle 8.12) and Java 25 (Minecraft 26.x). The template's settings ask
Gradle to download Java 25 by itself if it is missing.

```
gradlew.bat --no-daemon build
```

On Git Bash or Linux: `JAVA_HOME="C:/Program Files/Java/jdk-21.0.12" ./gradlew --no-daemon build`.

The mod is `build/libs/<mod_id>-<version>.jar` (the `-slim` jar next to it is missing ByteBuddy
and will not work in the game). In the app, **Rebuild and inject** runs the same build in the
project folder you chose, puts the new jar in your library and injects it into the selected game.

### Project layout

| File | What it is |
|---|---|
| `gradle.properties` | Mod id, name, version, side, Minecraft version |
| `build.gradle` | Unimined (Minecraft on the compile classpath, official names), ByteBuddy shaded and relocated into your package, the agent manifest, `livenbt-mod.json` filled in |
| `agent/ModAgent.java` | `premain` and `agentmain`, the bootstrap bridge set-up, the list of hooks |
| `boot/ModBoot.java` | The bridge. Usually left alone |
| `hooks/ModHooks.java` | Your mod. Use any Minecraft class here |
| `hooks/ModConfig.java` | The small properties file |
| `src/main/resources/livenbt-mod.json` | Metadata the LiveNBT app shows on the card |

`livenbt-mod.json` is optional for other agent mods too. The fields are
`id`, `name`, `version`, `minecraft` (for example `26.4.1`, `26.4.x` or `>=26.4`),
`description`, `authors` (a list), `side` (`client`, `server` or `both`) and `homepage`.

### Adding a hook

1. Find the class and method with `javap` (it ships with every JDK):

   ```
   javap -cp minecraft-26.4.1.jar net.minecraft.server.players.PlayerList
   ```

   The jar can be the client jar (`.minecraft\versions\26.4.1\26.4.1.jar`), the server jar
   inside `server.jar` at `META-INF/versions/26.4.1/server-26.4.1.jar` (a dedicated server also
   extracts it to its `versions` folder), or the one Gradle downloaded (search the
   `.gradle\caches\unimined` folder for `minecraft-26.4.1`).
2. Add a `.type(named(...)).transform(...)` block in `ModAgent` with a small Advice class that
   calls a new static method on `ModBoot`, and give `ModBoot` a matching method handle that
   calls into `ModHooks`. Copy the tick hook: it is the pattern.
3. Keep Advice small and always use `suppress = Throwable.class`.

Things that keep a mod working under dynamic attach:

- Advice may only change method bodies. Adding fields or methods to a game class that is
  already loaded is not allowed by the JVM when retransforming.
- Hook a method that runs on both client and server when you can. `MinecraftServer.tickServer`
  runs in singleplayer (the built-in server) and on dedicated servers.
- Pick methods that a subclass does not call twice through `super`, or the hook fires twice.
- Change the world on the server thread (from a tick hook), never from your own threads.

### Testing on a dedicated server

No game window needed. In an empty folder with the 26.4.1 `server.jar`:

```
echo eula=true> eula.txt
java -javaagent:path\to\my_mod-1.0.0.jar -jar server.jar nogui
```

Then type commands into the console and watch the log. For the example mod:

```
time set 13000
time query time
```

The log shows the mod at each step:

```
[Always Day] loaded via premain (-javaagent), hooked MinecraftServer.tickServer
[Server thread/INFO]: [Always Day] running on DedicatedServer (config: ...\config\always_day.properties, enabled=true)
[Server thread/INFO]: System chat: Set minecraft:overworld to 13000 tick(s)
[Server thread/INFO]: [Always Day] night was starting (time 13007), set the time back to 1000
[Server thread/INFO]: System chat: Clock minecraft:overworld is at 1053 tick(s)
```

To test dynamic attach, start the server without `-javaagent`, wait for `Done`, then use
**Inject now** in the app (the server shows up in the list). The first line then reads
`loaded via agentmain (dynamic attach)`.

Note that 26.x renamed some time commands: `time query daytime` no longer exists, use
`time query time`.

## Installing permanently

- **Client:** in the Minecraft Launcher, Installations, your installation, More options, add
  `-javaagent:"C:\full\path\to\mod.jar"` to the JVM arguments. Other launchers have the same
  field (often called Java arguments).
- **Dedicated server:** put `-javaagent:mod.jar` before `-jar server.jar` in the start command.
- **Install permanently** in the app does this for you when the installer feature is present.

## Common errors

| What you see | What it means | Fix |
|---|---|---|
| `Module jdk.attach not found` | The game runs on a Java without attach support | Run the game or server on a full JDK 25 (for example Temurin), or install permanently |
| `no Agent-Class attribute` | The jar cannot be injected | Install it permanently if it has `Premain-Class` |
| `Access is denied` | Windows blocked the attach | Run LiveNBT and the game as the same user, both elevated or both not; allow it in your antivirus |
| `AttachNotSupportedException`, `Unable to open socket` | The game refused the attach | The game may use `-XX:+DisableAttachMechanism`, run as another user, or be blocked by antivirus |
| `AgentInitializationException` | The mod's own start-up code threw | Read the game log right after the injection |
| `UnsupportedClassVersionError` | The mod targets a newer Java than the game | Build for Java 25 or older (the template emits Java 21 bytecode) |
| `NoClassDefFoundError` only on servers | Woven code calls your classes directly | Use the `ModBoot` bridge from the template |
| Nothing happens on a second inject | Java keeps the first copy | Restart the game to load a new build |
| Gradle `Unsupported class file major version 69` | Gradle itself is running on Java 25 | Set `JAVA_HOME` to a JDK 21 for Gradle |

## Safety

An agent mod is a program. Once injected it can do anything you can do on your PC: read and
change files, use the network, and change the game in any way. Only use mods from people you
trust. When a download page lists a SHA-256, compare it with the one the app shows before you
add the jar. Be careful with jars that set `Boot-Class-Path`, a rarely needed manifest entry
the app points out. LiveNBT never runs a jar you have not chosen to inject or install.
