# LiveNBT installer

`LiveNBT-Setup.exe` (Windows) and `LiveNBT-Setup-linux` (Linux x64) are self-contained, single-file
setup wizards. They install the LiveNBT agent into this PC's Minecraft launcher or into a server
folder, so nobody edits JVM arguments by hand. The install logic lives in `app/LiveNBT.Setup`, which
the desktop app's **Install and updates** page and its install window use too.

## What it does

Run it with no options for the step-by-step wizard (arrow keys or a number, Enter for the default):

1. **Install on this PC.** Finds `.minecraft` (including the Microsoft Store launcher), the
   installed versions and the launcher profiles, and works out which Minecraft you play (the most
   recently used profile, with `latest-release` resolved to the newest installed release).
2. **Install into a server folder.** Type, paste or drag the folder in. It reads the server jar's
   `version.json`, `server.properties`, start scripts, `user_jvm_args.txt`, an existing
   `config/livenbt.json`, MCSManager instance configs and systemd units.
3. **Choose the version.** Every release from the GitHub API (unauthenticated, cached for ten
   minutes, rate limits and offline handled), with its Minecraft version and whether it supports the
   detected game. The Minecraft version comes from the release's `livenbt-release.json`, else its
   notes, else a built-in table. The download is checked against the size and SHA-256 digest that
   GitHub publishes; without a network the agent built into the installer is used.
4. **Install**, then a summary: every file changed, and the exact line(s) to paste anywhere it could
   not patch (MCSManager start command, systemd `ExecStart`, Pterodactyl, Crafty, AMP, Prism and
   other launchers).

Client installs copy the agent to a folder without spaces (the launcher splits JVM arguments on
spaces), add `-javaagent:... -Dnet.bytebuddy.experimental=true` to the profiles that run the agent's
Minecraft version (refusing while the launcher is open, backing up `launcher_profiles.json` once),
write `.minecraft/config/livenbt.json` with a token, seed the app's connection profile, and install
the desktop app with a Start menu shortcut when it ships beside the installer (`.\app\`).

Server installs copy `livenbt-agent.jar` next to the server jar, write `config/livenbt.json` (bind,
port, token; an existing token is kept) and insert the agent before `-jar` in start scripts. Each
edit keeps line endings, the BOM and the exec bit, saves `<file>.livenbt.bak` once, and is
idempotent. Uninstall removes the arguments and the jar and deletes the backup when the file is back
to the original byte for byte; repair restores a broken script from its backup and installs again.
Jars without a `Premain-Class` are never wired in (the JVM would refuse to start).

## Options

```
--client | --server <folder>      skip the first question
--version <tag|latest|builtin>    which release (default: newest that supports the game)
--bind <loopback|lan|all|IP>      server: who may connect      --port <n>   server: LiveNBT port
--uninstall | --repair            remove, or fix and reinstall
--list-versions                   the version table only
--yes                             take every default            --dry-run    write nothing
--offline                         skip GitHub                   --jar <file> install this jar
--mc <version>                    assume this Minecraft version
--show-token                      server: print the token in full (masked by default)
--close-launcher                  client: close an open Minecraft launcher and continue
--no-clipboard                    do not copy the line to add by hand to the clipboard
--verbose                         every report line and full file paths
--minecraft-dir, --user-root, --app-dir, --agent-dir, --mcsmanager-data, --systemd-dir
                                  point detection at other folders (testing)
--launcher-state <open|closed>    pretend the launcher is open or closed (testing; never
                                  looks at or closes a real launcher)
```

Client installs read and patch both `launcher_profiles.json` (Minecraft Launcher) and
`launcher_profiles_microsoft_store.json` (Microsoft Store / Xbox app launcher). Snapshot profiles
are never wired; "Latest release" only while it resolves to the agent's Minecraft version, and
`livenbt-install.json` in the agent folder lets a later run warn when it has moved on. Profiles
with their own `gameDir` get `-Dlivenbt.config=<.minecraft\config\livenbt.json>` so every profile
uses one token (when that path has a space, the token is copied into the game dir's own config
instead). The app's connection profiles are only ever added to, never overwritten, and a fresh
game config adopts the token of an existing `Singleplayer` app profile.

`LIVENBT_CACHE_DIR` moves the release cache and downloads (default `%LOCALAPPDATA%\LiveNBT\cache`
or `~/.cache/LiveNBT/cache`).

## Building the release

From this directory:

```powershell
.\build.ps1                      # gradle shadowJar, the app, both installers
.\build.ps1 -AgentJar <jar>      # reuse an agent jar that is already built
.\build.ps1 -SkipApp             # installers only
```

That stages everything under `dist\`:

```
dist\LiveNBT-Setup.exe       <- Windows wizard
dist\LiveNBT-Setup-linux     <- Linux wizard (chmod +x)
dist\livenbt-agent.jar       <- the agent on its own
dist\livenbt-release.json    <- {version, minecraft, agentAsset, appAsset, setupAssets}
dist\app\LiveNBT.App.exe     <- bundled desktop app
```

Attach all of them to the GitHub release (the app as `LiveNBT.App.exe`). `livenbt-release.json` is
what tells the installers and the app which Minecraft version a release supports, so always include
it.

> The embedded jar and manifest (`LiveNBT.Installer\Resources\`) and `dist\` are build artifacts and
> are git-ignored; `build.ps1` regenerates them.
