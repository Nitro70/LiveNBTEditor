# LiveNBT WebSocket Protocol v1

Transport: WebSocket, text frames, one JSON object per frame. Default port 25599.
URL: `ws://<host>:<port>/`

## Typed NBT-node encoding

Every NBT value crosses the wire as `{"t": <type>, "v": <value>}`:

| t | v |
|---|---|
| `byte` `short` `int` | JSON number |
| `long` | **JSON string** (precision) e.g. `"9223372036854775807"` |
| `float` | JSON number |
| `double` | **JSON string** (precision) e.g. `"1.5"` |
| `string` | JSON string |
| `list` | JSON array of nodes |
| `compound` | JSON object: key → node |
| `byte_array` `int_array` | JSON array of numbers |
| `long_array` | JSON array of **strings** |

There is no boolean type: NBT booleans are `byte` 0/1.

Non-finite `float` values (NaN/Infinity) are not representable on the wire; both sides reject them.

## Roots and paths

- Roots: `player:<name>` (online player), `world:<dimension-id>` (e.g. `world:minecraft:overworld`)
  and `inventory:<name>` (see Inventory root).
- Paths: dotted names with `[index]` for lists, e.g. `abilities.mayfly`, `Inventory[3].count`.
  Empty path `""` = the whole root.
- `[index]` also works on the three number arrays (`byte_array`, `int_array`, `long_array`), so
  `UUID[0]` or `LastDeathLocation.pos[1]` read, set and delete one element (added in round 2; older
  agents reply with an error, so an app that must support them rewrites the whole array with one
  `set`). Rules:
  - `get` returns the element as a plain node of the element type (`int` for an int array).
  - `set` replaces the element, or appends when the index equals the length. The value must be a
    whole-number node (`byte`, `short`, `int` or `long`) whose value fits the element type; it is
    stored as the array's element type, so the array keeps its type. Anything else (a `double`, a
    string, `300` into a byte array) is refused with `bad_value`, never truncated.
  - `delete` removes the element and shifts the rest down.
  - `add` on the array's own path appends one element (same value rules).
  - An index past the end is `no_such_path`; the message says which indexes exist.

## Client → server requests

All requests carry a client-chosen numeric `id`; the reply echoes it.

```json
{"id": 1, "op": "auth",    "token": "<hex>"}
{"id": 2, "op": "roots"}
{"id": 3, "op": "get",     "root": "player:Nitro70", "path": ""}
{"id": 4, "op": "set",     "root": "player:Nitro70", "path": "abilities.mayfly", "value": {"t":"byte","v":1}}
{"id": 5, "op": "add",     "root": "player:Nitro70", "path": "Tags", "value": {"t":"string","v":"vip"}}
{"id": 6, "op": "delete",  "root": "player:Nitro70", "path": "Tags[0]"}
{"id": 7, "op": "watch",   "root": "player:Nitro70", "path": "Pos"}
{"id": 8, "op": "unwatch", "root": "player:Nitro70", "path": "Pos"}
{"id": 9, "op": "registry"}
{"id": 10, "op": "info"}
```

Semantics:
- `auth` must be the first successful op; everything else replies with code `not_authenticated` until then.
- `get` → reply `value` is the node at path (error if the path doesn't exist).
- `set` → create-or-replace at path. Parent must exist. List index must be `0..size` (`size` appends).
- `add` → append to the list AT `path`, or create a new compound key (error if key exists: use `set`).
- `delete` → remove compound key or list element (error if missing).
- `watch` → server pushes an initial `update` at the next sample (within 5 ticks, about 250 ms) and
  then whenever the value changes, rate limited (see Watch limits). Watching a compound watches its
  whole subtree. Watching a path that does not exist yet (or a player who is offline) is accepted;
  it pushes `value: null` until it appears. Watching the same root and path twice is a no-op `ok`.
- `registry` → reply `value` is the live registry data for the app's dropdowns (see below).
- `info` → reply `value` describes the running world (see Info). Needs auth.

### Watch limits (round 2)

- Watches, the roots listing and info are sampled every 5 server ticks (250 ms at 20 TPS).
- A watch is pushed only when its value changed since its last push, and at most once every
  240 ms, so at most about 4 pushes a second even when a lagging server runs ticks back to back. A
  change inside that window is sent by the first sample after it, carrying the newest value (values
  in between are skipped). An unchanged value is never pushed again.
- Size budget: a watched value may have at most **2000 NBT nodes** (every tag counts one, every
  array entry counts one) and at most **256 KiB** of JSON text. `watch` on a bigger value is refused
  with code `too_large`. A watch whose value later grows past the budget is stopped: the agent sends
  one last `update` with `value: null` plus `code: "too_large"` and `error`, and the watch is gone
  (send `watch` again on a smaller part). Old clients read that push as "gone". Server operators
  can change the node budget with the JVM flag `-Dlivenbt.watch.maxNodes=<n>` (10 to 100000).
- At most 64 watches per connection; the 65th is refused with code `busy`.

## Server → client

Reply (one per request):
```json
{"id": 3, "ok": true, "value": {"t":"compound","v":{...}}}
{"id": 4, "ok": true}
{"id": 4, "ok": false, "code": "no_such_path",
 "error": "No such path: abilities.mayflyy. It does not exist in this root right now; reload the tree to see what is there."}
```

### Error codes (round 2)

Every error reply carries `code` next to `error` (additive: older agents send only `error`, so
treat a missing `code` as unknown and show `error`). `error` is a plain sentence meant for the user
that says what went wrong and how to fix it; show it as is. Match on `code`, never on the text.
To stay readable for apps from before codes, a few messages keep the words those apps looked for
("not authenticated", "No such path", "Path is not editable on world roots", "not online").

| code | when | example `error` |
|---|---|---|
| `not_authenticated` | any op before a successful `auth` | Not authenticated yet. Send auth with the token from config/livenbt.json first. |
| `bad_token` | `auth` with the wrong token | Wrong token. Use the token from config/livenbt.json in the game or server folder (Attach in the LiveNBT app fills it in for you). |
| `no_such_root` | malformed root id, or a dimension that does not exist | Unknown root "bogus:x". Use player:&lt;name&gt;, world:&lt;dimension&gt; ... |
| `no_such_path` | missing key or index, wrong container type, unknown gamerule or clock, a world path that is not in the tree, an inventory path that is not `slot.<n>` | No such path: Inventory[9] (index [9] is past the end: it has 4 entries, so use [0] to [3], or [4] to add one). |
| `player_offline` | a `player:` or `inventory:` root whose player is not in the game | Steve is not online right now. Wait until they join the game, then refresh the player list. |
| `bad_value` | wrong node type, out of range, malformed request or value node, bad path syntax, missing `value`, or Minecraft refused the edit (the player is put back as before) | Wrong kind of value for difficulty: it needs a string. |
| `read_only` | the path exists but cannot be changed (`time.day`, `time.clock`, a container such as `weather` on a world root) | time.day is read-only: it is counted from the clock. ... |
| `unsupported` | unknown op; `add`/`delete` on world roots; `add` on inventory roots; time of day in a dimension without a clock | Unknown op "frob". This agent (0.7.0) understands auth, roots, info, ... |
| `too_large` | a request over 1 MiB of text; a watch over the size budget | That value is too big to watch live: Inventory has more than 2000 entries. Watch a smaller part instead ... |
| `busy` | the 65th watch on a connection; more than 10000 requests waiting for the server thread | You are already watching 64 values on this connection, the most allowed. Unwatch some first. |
| `internal` | a bug or unexpected failure inside the agent (also logged in the game log) | Something went wrong inside the LiveNBT agent (...). Try again; if it keeps happening, the game log has the details on lines from livenbt. |

A request that is not valid JSON gets an error reply with `id: -1`.

Hello (on connect, before auth):
```json
{"op": "hello", "protocol": 1, "authRequired": true,
 "agent": "0.7.0", "minecraft": "26.4.1", "side": "client", "session": "3f9c0a7e5b21d4c8"}
```

`protocol` stays 1: every round 2 addition is additive, so detect features by the presence of the
fields (older agents send only the first three). Nothing in hello is secret (it is sent before auth).

| field | meaning |
|---|---|
| `agent` | LiveNBT agent version (`mod_version` of the jar), `unknown` if the jar lacks it |
| `minecraft` | the game version the server reports (`MinecraftServer.getServerVersion()`) |
| `side` | `client` for the integrated server inside a game (singleplayer, Open to LAN), `server` for a dedicated server |
| `session` | 16 random hex characters, new for every MinecraftServer instance. Opening another world in the same game, or reopening the same world, starts a new MinecraftServer, so the session changes; reconnecting to the world that is still running (a network blip, a second app) gives the same session. A client keeps its undo history and watches only while the session stays the same. |

### Info (round 2)

`info` (auth required) replies with plain JSON, answered off the server thread like `roots` (so it
works while singleplayer is paused); the values are at most 250 ms old:
```json
{"id": 10, "ok": true, "value": {"world": "New World", "session": "3f9c0a7e5b21d4c8", "agent": "0.7.0",
 "minecraft": "26.4.1", "side": "client", "players": 1, "maxPlayers": 8, "paused": false}}
```
`world` is the level name (the save's name, `level-name` on a dedicated server). `players` and
`maxPlayers` are the server's online and maximum player counts. `paused` is the server's own pause
state (singleplayer paused in a menu); it is left out when unknown. Note that while an editor is
connected the agent keeps singleplayer from pausing, so `paused` is normally false then.

`roots` reply value:
```json
{"id": 2, "ok": true, "value": {"players": ["Nitro70"], "worlds": ["minecraft:overworld", "minecraft:the_nether", "minecraft:the_end"]}}
```

Watch push (no id). `value: null` means the path or root is gone (player logged off, key deleted):
```json
{"op": "update", "root": "player:Nitro70", "path": "Pos", "value": {"t":"list","v":[...]}}
{"op": "update", "root": "player:Nitro70", "path": "Pos", "value": null}
```
A watch the agent stopped because it grew too large (see Watch limits) ends with:
```json
{"op": "update", "root": "player:Nitro70", "path": "", "value": null, "code": "too_large",
 "error": "Stopped watching the whole root because it has grown past 2000 entries, too big to watch live. ..."}
```

Roots push (round 2, no id): sent to every authenticated client whenever the roots listing changes
(a player joined or left, a dimension appeared), carrying exactly what a `roots` reply carries. The
listing is compared every 250 ms, so each join or leave is pushed once. Clients that predate it
ignore unknown ops. A client still asks `roots` once after connecting; pushes only report changes.
```json
{"op": "roots", "value": {"players": ["Nitro70", "Alex"], "worlds": ["minecraft:overworld", "minecraft:the_nether", "minecraft:the_end"]}}
```

## Registry reply

`registry` replies with plain JSON (not typed nodes):

```json
{
  "items": ["minecraft:acacia_boat", "..."],
  "enchantments": ["minecraft:aqua_affinity", "..."],
  "gamerules": [
    {"id": "keep_inventory", "type": "bool", "category": "player", "categoryName": "Player",
     "name": "Keep inventory after death", "default": false},
    {"id": "max_snow_accumulation_height", "type": "int", "category": "updates", "categoryName": "World Updates",
     "name": "Snow accumulation height",
     "description": "When it snows, layers of snow form on the ground up to at most this number of layers.",
     "default": 1, "min": 0, "max": 8}
  ]
}
```

`gamerules` (added in the rework; older agents omit it, so treat a missing field as "no catalog")
lists every gamerule the running server has enabled, sorted by `id`. Feature-gated rules (such
as `max_minecart_speed`) only appear when their feature is on. Fields:

| field | type | meaning |
|---|---|---|
| `id` | string | the rule id, exactly the key under `gamerules.` in the world tree (`minecraft:` dropped for vanilla rules) |
| `type` | `"bool"` or `"int"` | value type; the world tree holds bool rules as `byte` 0/1 and int rules as `int` |
| `category` | string | the rule's category id: `player`, `mobs`, `spawning`, `drops`, `updates`, `chat`, `misc` |
| `categoryName` | string, optional | the category's English label ("World Updates") |
| `name` | string, optional | the English display name the vanilla gamerule screen shows |
| `description` | string, optional | the English tooltip text; only about half of the vanilla rules have one |
| `default` | bool or number | the rule's default value |
| `min`, `max` | number, optional | int rules only: the inclusive bounds a `set` enforces; absent means unbounded on that side |

Names and descriptions come from the game jar's own `en_us.json` with its deprecated-key renames
applied (the same table the vanilla gamerule screen resolves through), so they are English even
when the client runs another language. A key the table lacks is left out; the app should fall back
to its own catalog or the id. On a 26.4.1 dedicated server all 58 rules carry a `name`.

## World root tree (26.4.1)

Virtual tree: every leaf maps to a live getter/setter. `add`/`delete` are not
supported on world roots. 26.1 note: vanilla replaced `dayTime` with registry
"world clocks", and weather lives in a `WeatherData` store.

Scope note: gamerules, weather, spawn, gameTime, clocks and difficulty are
**server-global** in vanilla: editing them through any `world:` root affects
every dimension. Only `worldborder.*` is truly per-dimension.

Weather gotcha: while `clearWeatherTime > 0` the game forces `raining`/
`thundering` back to false each tick, so set `clearWeatherTime` to 0 first
(or use `weather.state`, which does it for you).

```
gamerules.<rule-id>           byte (boolean rules) or int: all registered rules, auto-discovered
time.gameTime                 long (rw)
time.clocks.<clock-id>.totalTicks   long (rw)
time.clock                    string (ro)   the dimension's default clock id        [only with a default clock]
time.dayTime                  long (rw)     time of day, see below                  [only with a default clock]
time.day                      long (ro)     days elapsed, see below                 [only with a day timeline]
weather.clearWeatherTime      int
weather.raining               byte
weather.rainTime              int
weather.thundering            byte
weather.thunderTime           int
weather.state                 string (rw)   clear | rain | thunder
weather.duration              int (rw)      ticks until the current state ends on its own
spawn.x  spawn.y  spawn.z     int
spawn.yaw  spawn.pitch        float
worldborder.centerX .centerZ  double
worldborder.size              double
worldborder.damagePerBlock    double
worldborder.warningBlocks     int
worldborder.warningTime       int
worldborder.safeZone          double
difficulty                    string (peaceful|easy|normal|hard)
difficultyLocked              byte
```

### Time of day (`time.dayTime`, `time.day`, `time.clock`)

26.x has no `/time query daytime` and no single day time. Each dimension type names a
**default clock** (`default_clock` in its dimension type JSON), and vanilla `/time` acts on that
clock: the overworld uses `minecraft:overworld`, the end uses `minecraft:the_end`, the nether has
none (vanilla `/time` there fails with "There is no default clock in dimension
minecraft:the_nether"). The day cycle is the `minecraft:day` timeline (period 24000 ticks), which
runs on the overworld clock.

- `time.clock`: the default clock id. Read only.
- `time.dayTime` **get**: the clock's total ticks modulo the `minecraft:day` period, i.e. exactly
  what `/time query minecraft:day` prints (0..23999: 0 sunrise, 1000 day, 6000 noon, 12000 sunset,
  13000 night, 18000 midnight). For a clock without the day timeline (the end) it is the raw total,
  exactly what `/time query time` prints there.
- `time.dayTime` **set** `n`: does exactly what `/time set <n>` does: the default clock's total
  ticks become `n` (absolute, so it also resets the day counter, the moon phase and the
  `early_game` timeline, same as the command). Values below 0 are rejected. Any `byte`/`short`/
  `int`/`long` node is accepted. A get right after a set of `n` (below 24000) returns `n`.
  To change the time of day **without** resetting the day count, write
  `time.clocks.<clock>.totalTicks = day * 24000 + n` instead.
- `time.day`: whole days elapsed (`total / 24000`), exactly what
  `/time query minecraft:day repetition` prints. Read only. Only present when the default clock
  drives the day timeline (the overworld; not the end).
- Dimensions without a default clock (the nether): `time.clock`, `time.dayTime` and `time.day`
  are absent from the snapshot, and `set time.dayTime` fails with a readable error pointing at
  `time.clocks.<clock-id>.totalTicks`.
- Clocks are server-global: setting the overworld's `time.dayTime` through any root that uses the
  overworld clock moves it everywhere. Setting the end's `time.dayTime` moves only the end clock.
- While the `advance_time` gamerule is false the clocks do not move.

### Weather (`weather.state`, `weather.duration`)

- `weather.state` **get**: `thunder` when raining and thundering, `rain` when raining, else
  `clear` (thunder needs rain, the same as the game's own check).
- `weather.state` **set** `"clear" | "rain" | "thunder"` (string node, case-insensitive): exactly
  `/weather clear|rain|thunder` with no duration: the duration is drawn the way the command does,
  uniformly from clear 12000..180000, rain 12000..24000, thunder 3600..15600 ticks, then
  `MinecraftServer.setWeatherParameters` is called with the command's arguments (clear: forced
  clear time = duration, rain/thunder counters 0; rain: clear time 0, rain and thunder counters =
  duration, raining; thunder: the same plus thundering). Other strings are rejected.
- `weather.duration` **get**: ticks until the current state ends on its own: for clear, the forced
  clear time if one is set, otherwise the natural countdown to the next rain; for rain, the rain
  countdown; for thunder, whichever of the rain and thunder countdowns ends first. A state set by
  the command (or by `weather.state`) reads back the duration it was given.
- `weather.duration` **set** `n` (int, 1 or more): `/weather <current state> <n>`, i.e. keeps the
  current state and makes it last `n` ticks.
- Weather is server-global; every `world:` root reports the same values.

## Player root fast paths

`set` on these paths uses dedicated game APIs instead of snapshot→reload, so the change is
immediate and the client is told:

| path | value | API | notes |
|---|---|---|---|
| `Pos` | list of 3 doubles | teleport | |
| `Pos[0..2]` | double | teleport | |
| `Rotation` | list of 2 floats | teleport with rotation | |
| `Health` | float | `setHealth` | |
| `foodLevel` | int | `FoodData.setFoodLevel` | |
| `foodSaturationLevel` | float, 0 or more | `FoodData.setSaturation` | |
| `XpLevel` | int | `setExperienceLevels` | |
| `XpP` | float 0..1 | sets the progress bar exactly, then sends the experience packet | vanilla's `setExperiencePoints` only takes whole points |
| `XpTotal` | int, 0 or more | sets the total (the death screen score), sends the experience packet | |
| `Air` | int in short range | `setAirSupply` | 300 is a full bar |
| `Fire` | int in short range | `setRemainingFireTicks` | ticks left burning; 0 or below means not burning (vanilla rests at -20) |
| `playerGameType` | int 0..3 | `ServerPlayer.setGameMode`, the call `/gamemode` makes | 0 survival, 1 creative, 2 adventure, 3 spectator; the client is told, abilities update, spectator drops riding/shoulder entities. Other values are rejected with `invalid game mode N for playerGameType (0 survival, 1 creative, 2 adventure, 3 spectator)`. Setting the current mode is a no-op `ok` |
| `active_effects` | list of effect compounds | `/effect clear` then `/effect give` per entry | entries use the same shape the snapshot shows (`id`, `amplifier`, `duration`, `ambient`, `show_particles`, `show_icon`, ...). The whole list is validated before anything is removed; an empty list clears every effect (the key then disappears from the snapshot, as in vanilla) |
| `abilities.invulnerable` `flying` `mayfly` `instabuild` `mayBuild` `flySpeed` `walkSpeed` | byte / float | ability fields + `onUpdateAbilities` | |

`get` on all of these keeps returning the plain NBT value (e.g. `playerGameType` stays an int).
Everything else round-trips through entity NBT reload.

Note: generic (non-fast-path) player edits round-trip through the entity's NBT
load. Keys the entity loader does not consume (including unknown `abilities.*`
keys) are silently discarded by the game: the op replies `ok` but the value
will not appear in subsequent reads.

## Inventory root

`inventory:<player>` exposes the player's 41 slots as a virtual compound keyed by
slot number: `0` to `8` hotbar, `9` to `35` main, `36` to `39` armor (`36` feet, `37` legs,
`38` chest, `39` head) and `40` offhand. Every slot is present; an empty slot is an empty compound `{}`.
Slots `0` to `35` are the player's `Inventory` list; armor and the offhand are the `equipment`
compound (`feet`, `legs`, `chest`, `head`, `offhand`), which is where the game saves them since 1.21.5.

- `get inventory:<player> ""` → the 41-slot compound. Each occupied slot is an item
  compound `{id, count, components}` (the `Slot` key is stripped from the view).
- `set inventory:<player> slot.<n>` with `{id, count, components?}` replaces slot `<n>`.
  `delete inventory:<player> slot.<n>` (or `set` with `{}`) empties it.
- `add` is unsupported. Edits reload the entity, so an invalid id/components is rejected
  with a readable error and the player is restored unchanged.

## Dynamic attach

`java -cp livenbt-agent.jar dev.nitro.livenbt.attach.SelfAttach <pid> <agent-jar> [agent-options]`
loads any agent jar into a running JVM. The optional third argument is passed verbatim as the
agent's options string (what `agentmain(String, Instrumentation)` receives, the same as the text
after `=` in `-javaagent:jar=options`). Exit codes: 0 attached, 1 attach/load failed, 2 bad arguments.

## Auth & security

Config `config/livenbt.json` (created on first run): `{"bind": "127.0.0.1", "port": 25599, "token": "<32 hex chars>"}`.
Token compare is constant-time. Default bind is loopback; set `0.0.0.0` for LAN use.

## Agent log lines

The agent logs under the `livenbt` logger in the game or server log, in the same plain words as
the error messages, and says how to fix a problem. The ones you are most likely to see:

- `LiveNBT config: <path>. Only this computer can connect. ...` at world start.
- `LiveNBT 0.7.0 ready for Minecraft 26.4.1 on ws://127.0.0.1:25599/ (session ...)` once listening.
- `LiveNBT could not start, so live editing is off for this world: port 25599 on 127.0.0.1 is
  already in use by another program (often a second Minecraft with LiveNBT). Close that program,
  or set "port" in <path> to a free port such as 25600, then reopen the world.` Similar lines
  cover a `bind` address that is not this computer's and a broken config file.
