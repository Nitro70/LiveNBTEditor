# LiveNBT

**Edit Minecraft NBT in the *running* game: no file editing, no world reload, no mod loader.**

[![Latest release](https://img.shields.io/github/v/release/Nitro70/LiveNBTEditor?label=download)](https://github.com/Nitro70/LiveNBTEditor/releases/latest)
[![Minecraft](https://img.shields.io/badge/Minecraft-Java%2026.4.1-brightgreen)](https://www.minecraft.net/)
[![Vanilla](https://img.shields.io/badge/mod%20loader-none%20required-blue)](#instant-use-no-install-no-launch-arguments-recommended)
[![License](https://img.shields.io/badge/license-MIT-lightgrey)](LICENSE)

![The LiveNBT editor showing a live player's NBT tree, expanded into an enchanted item's components](docs/images/tree.png)

Change a value and it lands in the running game on the very next tick. Set `Health` and your hearts drop immediately, flip `weather.raining` and it starts raining, pin `Pos` and watch it stream as you walk. **No `.dat` files, no quitting to the title screen, no world reload.**

It works on **26.4.1 specifically** because the 26.x client and server ship **unobfuscated** (official Mojang names), so the agent hooks the game by its real class and method names, with **no mappings, no Fabric/Forge, no mod loader of any kind.** One click loads it into a **stock, already-running Minecraft**: no launch arguments, nothing installed into the game.

LiveNBT is two pieces:

- a **Java agent** (`-javaagent`, ByteBuddy) running a small WebSocket server *inside* the integrated or dedicated server, and
- a **Windows desktop editor** (WPF) showing the live player, world, and inventory NBT as a tree you can edit.

> Works in singleplayer (the integrated server) and on dedicated servers you control, including **Linux** servers you connect to over the network.

---

## Features

- **Player and World pages**: the common settings as plain controls instead of raw NBT. Game mode by name (Survival, Creative, Adventure, Spectator) with one click back to the previous one, health and hunger, XP, abilities, fly and walk speed, effects with readable names and levels, and quick actions (heal, feed, extinguish, clear effects). On the world side: difficulty by name, time of day on a sky dial with presets (Sunrise, Noon, Night...) or an exact time (`13000`, `18:30`, `7am`) that keeps the day count and moon phase, weather with a live countdown, game rules with their in-game names (search finds old names like `keepInventory` too), world border and spawn. Every setting has a **Copy as command** button (`/gamemode`, `/time set`, `/weather`, `/gamerule`, `/tp`, `/effect`).
- **Teleport**: move a player to saved spots, their last death, or another online player. Saved spots are kept in LiveNBT's own settings, never in your world.
- **Easy to find**: a sidebar groups everything into Live, Tools and App pages, and **Ctrl+K** opens a command palette that searches every page and action by name. The connection card always says where things stand: Waiting for Minecraft, Waiting for a world, Connected, Reconnecting (with a countdown) or Wrong access key (with a fix).
- **Several games at once**: when more than one Minecraft or local server is running, attach shows a picker with version, launcher and folder, and remembers your choice. Prism and MultiMC instances read the right folder.
- **Agent mods**: inject a Java agent mod you made or downloaded into the running game or a local server, with no mod loader, using the same proven attach LiveNBT uses itself. Fabric, Forge, NeoForge and Paper jars are recognised and explained. Start your own from the built-in template (`templates/agent-mod`, guide in [`docs/agent-mods.md`](docs/agent-mods.md)).
- **Install and updates**: the app lists every LiveNBT release from GitHub and says which ones support your Minecraft version.
- **Live NBT tree editor**: edit player data (health, food, XP, abilities, position, and so on) and world data (gamerules, time, weather, spawn, world border, difficulty) as a tree and see it apply at once. Every edit is validated against the real NBT type before it's sent; bad input is rejected with a readable message and never written to your save.
- **Watches**: pin any value (or a whole compound subtree) and watch it update live as the game changes, several times a second.
- **Inventory editor**: edit any of a player's 41 slots (hotbar, main, armor, offhand) with **searchable item and enchantment pickers** backed by the **full bundled 26.4.1 registry**, so every real item and enchantment id is one search away. Invalid ids/components are rejected and the player is restored unchanged.

  ![The inventory editor with a slot selected, showing its item id, count and enchantments](docs/images/inventory.png)

- **Edits apply live in-game**: the agent keeps the **integrated server ticking** while the app is connected, so edits take effect immediately even when Minecraft is in the background (no more "tab out and everything freezes"). Path-based edits touch only the field you changed, with no whole-file rewrites and no lost updates.
- **A real editor, not a viewer**: keyboard shortcuts throughout (edit, rename, delete, duplicate, reorder), **undo/redo** for every change you make, and **SNBT copy/paste** that round-trips with [NBT Studio](https://github.com/tryashtar/nbt-studio), so you can copy a tag out of one and paste it into the other. Edit any tag as SNBT text when you'd rather type than click.
- **Deep find**: search every name and value in the loaded tree (substring or regex), jump hit to hit, or list every match and click to jump straight there.

  ![The find window listing matches for a search across the whole tree](docs/images/find.png)
- **Safe by default**: the agent binds `127.0.0.1` (loopback) only and requires a per-install auth token before any operation.

---

## How it works

```
┌─────────────────────────┐   WebSocket (JSON, 127.0.0.1:25599)   ┌──────────────────────────┐
│   LiveNBT.App (WPF)      │ ◄───────────────────────────────────► │   livenbt-agent (-javaagent) │
│   tree view, editing,    │   hello → auth → get / set /          │   ByteBuddy hooks +        │
│   inventory + watches    │   add / delete / watch / registry     │   embedded WS server       │
└─────────────────────────┘                                       └────────────┬─────────────┘
                                                                                │  runs on the server thread
                                                                    ┌───────────▼────────────┐
                                                                    │  live game objects       │
                                                                    │  ServerPlayer, levels,   │
                                                                    │  gamerules, weather …    │
                                                                    └─────────────────────────┘
```

- The agent is attached at JVM start via `-javaagent`. Using ByteBuddy it hooks the (unobfuscated) server internals and stands up a small WebSocket server.
- Every request is authenticated, then **queued and applied on the server thread** at the start of the next tick, so the editor never touches game state off-thread.
- Edits are **path-based** (`abilities.mayfly`, `Inventory[3].count`), so only the field you changed is touched.
- The full wire protocol is documented in [`docs/protocol.md`](docs/protocol.md).

---

## Requirements

- **Minecraft Java 26.4.1**, vanilla (no mod loader). LiveNBT relies on 26.x being unobfuscated; other versions are not supported.
- **Windows**, for the desktop editor app. The **agent is plain Java** and runs anywhere the game does, including Linux dedicated servers.
- To build from source: **Java 21+** (agent) and the **.NET SDK** (app).

---

## Instant use: no install, no launch arguments (recommended)

Just run stock vanilla Minecraft normally, then:

1. Open a world.
2. Run the LiveNBT app and click **⚡ Attach to Minecraft**.

That's it. The app finds the running game and loads the agent into it live via the JVM's Dynamic
Attach API (launched by **Minecraft's own bundled Java**, so nothing extra is required), then reads
the access token and connects automatically. No `-javaagent` argument, no launcher edits, no installer.

> How: the agent only rewrites method bodies, which the JVM allows on already-loaded classes
> (retransformation). This is standard, supported instrumentation, not memory hacking.

## Permanent install: the setup wizard (optional)

If you'd rather the agent load every launch (for a dedicated server, or to skip the Attach click),
use the installer from [**Releases**](../../releases/latest): `LiveNBT-Setup.exe` on Windows,
`LiveNBT-Setup-linux` on a Linux server. Run it and answer a few questions; pressing Enter always
takes the sensible default.

> **Windows will probably warn you the first time.** LiveNBT is not code-signed, so SmartScreen
> shows "Windows protected your PC". Click **More info**, then **Run anyway**. If your antivirus
> asks about `LiveNBT-Setup` (or, later, about the app's **Attach** button, which loads code into a
> running game), choose Allow. The permanent install only adds one startup argument to Minecraft,
> which antivirus programs rarely flag.

1. **Pick what to do:** install on this PC, install into a server folder (drag the folder into the
   window), repair or uninstall, or just list the versions.
2. **Pick the version.** It lists every LiveNBT release from GitHub with its Minecraft version and
   whether it supports the Minecraft it found on your PC or in the server folder, marks the latest,
   and preselects the newest one that fits. Downloads are checked against the size and SHA-256
   that GitHub publishes. Offline, it uses the agent built into the installer.
3. **It shows the plan and asks once.** On this PC it copies the agent to a folder without spaces
   and adds `-javaagent` to the launcher profiles that run that Minecraft version, in both the
   Minecraft Launcher's `launcher_profiles.json` and the Microsoft Store / Xbox app launcher's
   `launcher_profiles_microsoft_store.json`. It keeps a backup and never touches other profiles.
   Snapshot profiles are never wired; a "Latest release" profile only while it runs a supported
   version (the setup warns you later when Minecraft moves on). Installations with their own game
   directory get `-Dlivenbt.config=...` so every profile uses the same token. If the launcher is
   open it offers to close it for you (the launcher would otherwise undo the change). Prism
   Launcher, MultiMC, CurseForge and Modrinth instances are listed with the exact line to paste.
4. **One next step.** The output fits one screen and ends with the single thing left to do. When a
   line has to be pasted by hand, it is already on the clipboard. Launch Minecraft, open a world,
   run the app, and **Connect**: the app's `Singleplayer` connection is set up for you (an existing
   connection is never changed; a new one is added beside it if its token differs).

The app has the same thing built in: **Install and updates** in the sidebar shows your version
against the latest release, every release and whether it supports your game, the version of the
agent in the game you are connected to, and buttons to install into this PC or a server folder
with a preview of every change.

Every question has a flag, so it also runs unattended:

```
LiveNBT-Setup --client --yes                      install on this PC with the defaults
LiveNBT-Setup --client --yes --close-launcher     the same, closing the Minecraft launcher first
LiveNBT-Setup --server <folder> --bind lan --yes  install into a server folder
LiveNBT-Setup --list-versions                     every release and whether it fits your game
LiveNBT-Setup --uninstall --server <folder>       remove it again (scripts restored exactly)
```

Add `--dry-run` to any of them to see every change without writing anything. For a server the
access token is shown masked (`d6c5************`); add `--show-token` to print it in full.
`--help` lists the rest (`--version`, `--port`, `--repair`, `--offline`, `--jar`, `--verbose` and
more).

---

## Manual install

If you'd rather wire it up yourself:

1. Place `livenbt-agent.jar` somewhere stable (e.g. next to your instance).
2. In your launcher profile's **JVM arguments**, add:
   ```
   -javaagent:<path-to>\livenbt-agent.jar -Dnet.bytebuddy.experimental=true
   ```
   (`-Dnet.bytebuddy.experimental=true` lets ByteBuddy instrument the modern JVM.)
3. Launch Minecraft and **open a world** (this starts the integrated server the agent hooks into).
4. Run the desktop app and **Connect** to `127.0.0.1:25599`, using the `token` from `.minecraft/config/livenbt.json`.
   If the installation uses its own game directory, also add
   `-Dlivenbt.config=<path-to>\.minecraft\config\livenbt.json` so it reads the same token (no spaces
   in the path: the Minecraft launcher splits JVM arguments on spaces).

---

## Dedicated server (Linux)

The **same agent jar** runs inside a dedicated server. The app then shows **every online player**
(and their inventories) plus all world data, and connects to the server box by IP. Nothing here is
Windows-specific: the agent is plain Java.

### The easy way

Copy `LiveNBT-Setup-linux` to the server box and run it in the server folder:

```sh
chmod +x LiveNBT-Setup-linux
./LiveNBT-Setup-linux --server /path/to/server
```

It finds the server jar and its Minecraft version, offers the matching LiveNBT release, copies
`livenbt-agent.jar` next to the server jar, writes `config/livenbt.json` (asking who may connect:
this machine only, your LAN address, or every network with a firewall warning; an existing token is
kept), and then wires the launch command:

- **Start scripts** (`start.sh`, `run.sh`, `start.bat`, `start.command` and similar) get
  `-javaagent:livenbt-agent.jar -Dnet.bytebuddy.experimental=true` before `-jar`. Line endings and
  the exec bit are kept, the original is saved as `<script>.livenbt.bak`, and running it twice
  changes nothing. `user_jvm_args.txt` is used when the start script reads it.
- **MCSManager** (`/opt/mcsmanager/daemon/data/InstanceData/<id>`): it prints the instance's new
  start command to paste into the panel's instance settings. The daemon's own files are not edited.
- **systemd** units that start the folder: it prints the new `ExecStart=` line and the
  `daemon-reload` command.
- **Pterodactyl, Crafty, AMP and hosted panels**: it prints exactly what to put in the panel's
  startup or JVM arguments field.

It ends with a summary of every file it changed, any line you still have to paste, and the host,
port and token to enter in the app. `--uninstall` takes it all out again and restores the scripts
byte for byte. On Windows, the same works with `LiveNBT-Setup.exe --server <folder>` or from the
app's **Install and updates** page.

### By hand

On the server box:

1. Put `livenbt-agent.jar` next to `server.jar` and add the agent to your start command:
   ```sh
   java -javaagent:livenbt-agent.jar -Dnet.bytebuddy.experimental=true -jar server.jar nogui
   ```
2. Start the server once. The agent creates **`config/livenbt.json`** (relative to the server's
   working directory) and logs its location and the listen address. Open it, note the `token`, and
   set `"bind"` to the server's **LAN IP** so remote editors are allowed in:
   ```json
   { "bind": "<server LAN IP, e.g. 192.168.1.50>", "port": 25599, "token": "<32 hex chars>" }
   ```
   (`"0.0.0.0"` binds **every** interface, including a public one on a VPS. Only use it behind a
   firewall.)
3. Restart the server. **If the box is reachable from the internet, this step is not optional:**
   either scope a firewall rule to your LAN
   (`sudo ufw allow from 192.168.0.0/16 to any port 25599 proto tcp`), or, better on any box with
   a public IP, keep `"bind": "127.0.0.1"` and use the SSH tunnel from the security note below.

In the app (on your PC): **Profiles… → Add**, set **Host** to the server's IP, port `25599`, and
paste the `token`, then **Connect**. The roots dropdown lists `player:<name>` for everyone online
and `world:` for every dimension.

Notes:

- **Attach instead of `-javaagent`** also works on Linux if the server is already running
  (`java -cp livenbt-agent.jar dev.nitro.livenbt.attach.SelfAttach <pid> /abs/path/livenbt-agent.jar`),
  but it needs a full JDK, the same user as the server process, and survives only until the next
  restart, so prefer the `-javaagent` line.
- **Empty servers are fine**: even when `pause-when-empty-seconds` has paused the world, 26.4.1 still
  invokes the tick entry point, so queued edits keep applying with nobody online. (Edits made while
  paused live in memory until the next save; autosaves resume once a player joins, and a server
  stop always saves.)
- **systemd**: the config path follows the process working directory, so set `WorkingDirectory=` to
  the server folder (or pin it with `-Dlivenbt.config=/path/to/livenbt.json`).
- **Security**: the socket is plain `ws://` and token-authenticated, so treat it as LAN-only. Prefer a
  scoped firewall rule; on an untrusted network keep `bind` at `127.0.0.1` and tunnel instead:
  `ssh -L 25599:127.0.0.1:25599 user@server`, then connect the app to `127.0.0.1`.

---

## Usage

For everyday changes open the **Player** or **World** page (Ctrl+2, Ctrl+3) and use the controls. The tree editor below is for everything else.

1. **Connect** to your world/server (`127.0.0.1:25599` by default) with your token.
2. **Load** a root:
   - a player: `player:<name>`
   - a dimension: `world:minecraft:overworld`
   - an inventory: `inventory:<name>`
3. **Edit** a value by double-clicking it, typing, and pressing **Enter**: it applies instantly in-game (accepted values flash; rejected ones show a reason in the status bar).
4. **Watch** a value from its right-click menu: it appears in the Watches panel and updates live.
5. Right-click for the full editing menu: **Edit as SNBT**, **Add tag / Quick add / Add as SNBT**, **Paste**, **Duplicate**, **Rename**, **Move up/down**, **Cut / Copy**, **Delete**. Items grey out where the game doesn't support the operation (world roots are structurally read-only; inventories edit per slot).
6. In the **inventory** view, use the searchable item and enchantment pickers to build a slot from the bundled 26.4.1 registry, then apply.

### Keyboard shortcuts

| Keys | Action |
|---|---|
| `Ctrl+K` / `Ctrl+Shift+P` | Command palette: search every page and action |
| `Ctrl+1` to `Ctrl+9` | Go to the page at that position in the sidebar |
| `Ctrl+B` | Collapse or expand the sidebar |
| `Ctrl+,` | Settings |
| `Enter` / `Ctrl+E` | Edit the selected value inline |
| `Ctrl+Shift+E` | Edit the selected tag as SNBT (multiline, whole subtree) |
| `F2` | Rename a compound key |
| `Del` | Delete (selection moves to the next sibling) |
| `Ctrl+C` / `Ctrl+Shift+C` | Copy as SNBT / copy path |
| `Ctrl+X` / `Ctrl+V` | Cut / paste SNBT (NBT Studio clipboard round-trips) |
| `Ctrl+D` | Duplicate (auto-named) |
| `Ctrl+Z` / `Ctrl+Shift+Z` | Undo / redo your edits (live: restores your pre-edit snapshot) |
| `Alt+Up` / `Alt+Down` | Move a list element |
| `Space` / `Ctrl+Space` | Expand-collapse / expand-all under the selection |
| `Ctrl+Up` | Jump to parent |
| `Ctrl+F` / `Ctrl+Shift+F` | Filter top-level tags / deep find (names + values, regex) |
| `F5` | Refresh from the game |
| `Ctrl+I` | Inventory editor |
| `Ctrl+mouse wheel` | Zoom the tree |
| `F1` | In-app help (this table + a usage guide) |

Tree-editing keys act on the selected row while the tree has focus; typing in a text box is never intercepted.

What you can edit:

- **Player**: anything in player NBT. Fast paths (applied the way the game's own commands do it) for `Pos`, `Rotation`, `Health`, `foodLevel`, `foodSaturationLevel`, `XpLevel`, `XpP`, `XpTotal`, `Air`, `Fire`, `playerGameType`, `active_effects` and `abilities.*`; everything else round-trips through an entity reload.
- **World**: `gamerules.<rule>`, `time.gameTime`, `time.dayTime` and world-clock ticks, `weather.*` (including `weather.state`: clear, rain or thunder), `spawn.*`, `worldborder.*`, `difficulty` / `difficultyLocked`. (Most of these are server-global in vanilla; see [`docs/protocol.md`](docs/protocol.md).)
- **Inventory**: the 41 slots per player (`0`-`8` hotbar, `9`-`35` main, `36`-`39` armor, `40` offhand).

---

## Configuration

Config lives at **`.minecraft/config/livenbt.json`** and is **auto-created on first run**:

```json
{
  "bind": "127.0.0.1",
  "port": 25599,
  "token": "<32 hex chars>"
}
```

- `bind`: loopback (`127.0.0.1`) by default. Set `0.0.0.0` only for LAN/remote use on a network you trust.
- `port`: WebSocket port (default `25599`).
- `token`: 32 random hex chars, generated on first run. **Treat it like a password**, since anyone with the token and network access to the port can edit your world. Token comparison is constant-time, and on Linux the file is created owner-only (`0600`).

---

## Build from source

**Agent** (`mod/`) needs **Java 21+**:
```sh
cd mod
./gradlew shadowJar        # Windows: .\gradlew.bat shadowJar
# output: mod/build/libs/livenbt-agent-*.jar
```

**App** (`app/`) needs the **.NET SDK** (builds the Windows desktop app):
```sh
dotnet build app/LiveNBT.App
```

---

## Scope

LiveNBT is for editing **your own single-player game** or **a server you control**. It's a power tool: editing live NBT can corrupt data if you write nonsense, so back up worlds you care about.

## License

[MIT](LICENSE)
