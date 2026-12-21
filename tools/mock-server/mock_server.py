"""Mock LiveNBT agent for UI work and screenshots, no Minecraft needed.

Speaks the LiveNBT WebSocket protocol (docs/protocol.md) against invented data: one player
"Steve", the three vanilla dimensions (world data is a real snapshot of a fresh 26.4.1 server),
and Steve's inventory. Time advances 20 ticks a second so live refresh is visible.

It mirrors the agent's friendly fields too: player fast paths (playerGameType with the ability
side effects of /gamemode, XpP, XpTotal, foodSaturationLevel, Air, Fire, active_effects, with the
agent's validation errors), world time.dayTime / time.day / time.clock (no time of day in the
nether), weather.state / weather.duration (WeatherCommand durations), server-global gamerules,
clocks and weather, and the registry reply's `gamerules` catalog (gamerules.json, captured from a
real 26.4.1 server).

    python tools/mock-server/mock_server.py [--port 25598] [--token demo-token] [--players Steve,Alex]

Round 2 protocol additions are mirrored as well: hello carries agent/minecraft/side/session, the
`info` op, error replies carry a `code` with the agent's plain messages, watches are pushed at most
every 250 ms and refused with `too_large` above the node budget, array element paths (`UUID[0]`)
work for get/set/delete, and `{"op":"roots"}` is pushed whenever the player list changes.

Extra flags (all optional, old invocations keep working):
    --side client|server     what hello/info report (default client, like singleplayer)
    --world-name NAME        info.world (default "New World")
    --session HEX            fixed session id instead of a random one
    --world-switch SECONDS   every SECONDS simulate closing the world and opening another: new
                             session, other world name, fresh data, every client disconnected
    --churn SECONDS          every SECONDS a player "Notch" joins or leaves (roots push)
    --watch-max-nodes N      watch size budget in NBT nodes (default 2000, like the agent)

Needs the `websockets` package. Nothing here is real user data.
"""
import argparse, asyncio, copy, json, pathlib, random, re, secrets

import websockets

HERE = pathlib.Path(__file__).parent
RES = HERE.parent.parent / "app" / "LiveNBT.App" / "Resources"
# The registry reply's gamerule catalog, captured from a real 26.4.1 dedicated server.
GAMERULES = json.loads((HERE / "gamerules.json").read_text(encoding="utf-8"))
RULES = {g["id"]: g for g in GAMERULES}
MINECRAFT = "26.4.1"


def agent_version():
    """The agent version the real jar would report (mod_version in mod/gradle.properties)."""
    try:
        props = (HERE.parent.parent / "mod" / "gradle.properties").read_text(encoding="utf-8")
        m = re.search(r"^mod_version=(.+)$", props, re.M)
        return m.group(1).strip() if m else "0.0.0"
    except OSError:
        return "0.0.0"


AGENT_VERSION = agent_version()
WATCH_MAX_CHARS = 256 * 1024   # same as the agent
WATCH_INTERVAL = 0.25          # the agent samples every 5 ticks and pushes a watch at most every 240 ms
MAX_WATCHES = 64


class ProtoError(Exception):
    """An error reply: code plus the plain message the agent would send."""

    def __init__(self, code, message):
        super().__init__(message)
        self.code = code


def offline(name):
    return ProtoError("player_offline",
                      f"{name} is not online right now. Wait until they join the game, then refresh the player list.")


def no_such_path(path, why=None):
    if why:
        return ProtoError("no_such_path", f"No such path: {path} ({why}).")
    return ProtoError("no_such_path",
                      f"No such path: {path}. It does not exist in this root right now; reload the tree to see what is there.")


def n(t, v):
    return {"t": t, "v": v}


def comp(**kv):
    return n("compound", kv)


def item(slot, iid, count=1, components=None):
    c = {"Slot": n("byte", slot), "id": n("string", iid), "count": n("int", count)}
    if components:
        c["components"] = components
    return n("compound", c)


def make_player(name, x):
    return comp(
        Pos=n("list", [n("double", str(x)), n("double", "64.0"), n("double", "-12.5")]),
        Rotation=n("list", [n("float", 90.0), n("float", 12.0)]),
        Motion=n("list", [n("double", "0.0"), n("double", "-0.0784"), n("double", "0.0")]),
        Health=n("float", 17.0),
        foodLevel=n("int", 18),
        foodSaturationLevel=n("float", 3.2),
        foodExhaustionLevel=n("float", 1.1),
        foodTickTimer=n("int", 0),
        XpLevel=n("int", 12),
        XpP=n("float", 0.42),
        XpTotal=n("int", 240),
        XpSeed=n("int", 123456),
        Score=n("int", 240),
        playerGameType=n("int", 0),
        previousPlayerGameType=n("int", -1),
        Air=n("short", 300),
        Fire=n("short", -20),
        FallDistance=n("double", "0.0"),
        OnGround=n("byte", 1),
        Invulnerable=n("byte", 0),
        SelectedItemSlot=n("int", 0),
        Dimension=n("string", "minecraft:overworld"),
        UUID=n("int_array", [11, 22, 33, 44 + len(name)]),
        abilities=comp(
            flying=n("byte", 0), instabuild=n("byte", 0), invulnerable=n("byte", 0),
            mayBuild=n("byte", 1), mayfly=n("byte", 0),
            flySpeed=n("float", 0.05), walkSpeed=n("float", 0.1)),
        active_effects=n("list", [
            comp(id=n("string", "minecraft:speed"), amplifier=n("byte", 1), duration=n("int", 2400),
                 ambient=n("byte", 0), show_particles=n("byte", 1), show_icon=n("byte", 1)),
            comp(id=n("string", "minecraft:night_vision"), amplifier=n("byte", 0), duration=n("int", 9600),
                 ambient=n("byte", 0), show_particles=n("byte", 0), show_icon=n("byte", 1)),
        ]),
        attributes=n("list", [
            comp(id=n("string", "minecraft:max_health"), base=n("double", "20.0")),
            comp(id=n("string", "minecraft:movement_speed"), base=n("double", "0.1")),
        ]),
        Tags=n("list", [n("string", "builder")]),
        Inventory=n("list", [
            item(0, "minecraft:netherite_sword", 1, comp(**{
                "minecraft:custom_name": n("string", "Widowmaker"),
                "minecraft:enchantments": comp(**{"minecraft:sharpness": n("int", 5), "minecraft:looting": n("int", 3)}),
            })),
            item(1, "minecraft:bow", 1),
            item(2, "minecraft:cooked_beef", 32),
            item(3, "minecraft:torch", 64),
            item(8, "minecraft:cobblestone", 64),
            item(100, "minecraft:diamond_boots", 1),
            item(103, "minecraft:diamond_helmet", 1),
            item(-106, "minecraft:shield", 1),
        ]),
    )


# ---- path handling (same syntax as the agent: dotted names, [i] list indexes) ----
SEG = re.compile(r"([^.\[\]]+)|\[(\d+)\]")


def parse_path(path):
    if not path:
        return []
    out = []
    for name, idx in SEG.findall(path):
        out.append(int(idx) if idx else name)
    return out


def walk(node, segs):
    for s in segs:
        if isinstance(s, int):
            if node["t"] not in ("list", "byte_array", "int_array", "long_array") or s >= len(node["v"]):
                raise KeyError
            v = node["v"][s]
            node = v if isinstance(v, dict) else {"t": node["t"].replace("_array", ""), "v": v}
        else:
            if node["t"] != "compound" or s not in node["v"]:
                raise KeyError
            node = node["v"][s]
    return node


class State:
    def __init__(self, players):
        snap = json.loads((HERE / "world_snapshot.json").read_text())
        self.worlds = {k: v for k, v in snap.items()}
        self.players = {p: make_player(p, 120.5 + i * 3) for i, p in enumerate(players)}
        for w in self.worlds:
            refresh_world(self, w)

    def inventory(self, player):
        p = self.players[player]
        # every slot is present, an empty one as {}, like the agent
        out = {str(i): n("compound", {}) for i in range(41)}
        slot_map = {v: k for k, v in INV_TO_NBT.items()}
        for it in p["v"]["Inventory"]["v"]:
            s = it["v"]["Slot"]["v"]
            if s in slot_map:
                c = {k: v for k, v in it["v"].items() if k != "Slot"}
                out[str(slot_map[s])] = n("compound", c)
        return n("compound", out)

    def root(self, root):
        kind, _, name = root.partition(":")
        if kind == "player" and name in self.players:
            return self.players[name]
        if kind == "world" and name in self.worlds:
            return self.worlds[name]
        if kind == "inventory" and name in self.players:
            return self.inventory(name)
        if kind in ("player", "inventory") and name:
            raise offline(name)
        if kind == "world" and name:
            raise ProtoError("no_such_root", f"There is no dimension {name} in this world."
                             " Refresh the list of worlds to see the ones that exist.")
        raise ProtoError("no_such_root", f"Unknown root \"{root}\". Use player:<name>, world:<dimension>"
                         " (for example world:minecraft:overworld) or inventory:<name>.")

    def tick(self, ticks):
        for name, w in self.worlds.items():
            t = w["v"]["time"]["v"]
            t["gameTime"]["v"] = str(int(t["gameTime"]["v"]) + ticks)
            if w["v"]["gamerules"]["v"].get("advance_time", n("byte", 1))["v"]:
                for c in t["clocks"]["v"].values():
                    c["v"]["totalTicks"]["v"] = str(int(c["v"]["totalTicks"]["v"]) + ticks)
            wt = w["v"]["weather"]["v"]
            if w["v"]["gamerules"]["v"].get("advance_weather", n("byte", 1))["v"]:
                key = "clearWeatherTime" if wt["clearWeatherTime"]["v"] > 0 else "rainTime"
                wt[key]["v"] = max(1, wt[key]["v"] - ticks)
                if wt["thundering"]["v"]:
                    wt["thunderTime"]["v"] = max(1, wt["thunderTime"]["v"] - ticks)
            refresh_world(self, name)


# ---- friendly virtual fields (mirror the agent: docs/protocol.md "World root tree") ----
# Which clock /time uses per dimension (DimensionType.default_clock) and the day timeline period.
DEFAULT_CLOCK = {"minecraft:overworld": "minecraft:overworld", "minecraft:the_end": "minecraft:the_end"}
DAY_PERIOD = {"minecraft:overworld": 24000}  # only the overworld clock drives the minecraft:day timeline
GAME_MODES = ["survival", "creative", "adventure", "spectator"]
# WeatherCommand default durations (ServerLevel.RAIN_DELAY / RAIN_DURATION / THUNDER_DURATION)
WEATHER_DEFAULT = {"clear": (12000, 180000), "rain": (12000, 24000), "thunder": (3600, 15600)}


def weather_state(wt):
    if not wt["raining"]["v"]:
        return "clear"
    return "thunder" if wt["thundering"]["v"] else "rain"


def weather_duration(state, wt):
    if state == "clear":
        return wt["clearWeatherTime"]["v"] if wt["clearWeatherTime"]["v"] > 0 else wt["rainTime"]["v"]
    if state == "rain":
        return wt["rainTime"]["v"]
    return min(wt["rainTime"]["v"], wt["thunderTime"]["v"])


def refresh_world(state, name):
    """Recompute the derived leaves (time.dayTime/day/clock, weather.state/duration) of one world."""
    v = state.worlds[name]["v"]
    t = v["time"]["v"]
    for k in ("dayTime", "day", "clock"):
        t.pop(k, None)
    clock = DEFAULT_CLOCK.get(name)
    if clock and clock in t["clocks"]["v"]:
        total = int(t["clocks"]["v"][clock]["v"]["totalTicks"]["v"])
        period = DAY_PERIOD.get(clock, 0)
        t["clock"] = n("string", clock)
        t["dayTime"] = n("long", str(total % period if period else total))
        if period:
            t["day"] = n("long", str(total // period))
    wt = v["weather"]["v"]
    st = weather_state(wt)
    wt["state"] = n("string", st)
    wt["duration"] = n("int", weather_duration(st, wt))


def set_weather(state, st, duration=-1):
    if st not in WEATHER_DEFAULT:
        raise ValueError(f"unknown weather '{st}' (clear|rain|thunder)")
    d = random.randint(*WEATHER_DEFAULT[st]) if duration == -1 else duration
    clear, wtime, rain, thunder = {"clear": (d, 0, 0, 0), "rain": (0, d, 1, 0), "thunder": (0, d, 1, 1)}[st]
    for name, w in state.worlds.items():  # weather is server-global
        wt = w["v"]["weather"]["v"]
        wt["clearWeatherTime"]["v"], wt["rainTime"]["v"], wt["thunderTime"]["v"] = clear, wtime, wtime
        wt["raining"]["v"], wt["thundering"]["v"] = rain, thunder
        refresh_world(state, name)


def num(value, path, kinds=("byte", "short", "int", "long")):
    if not isinstance(value, dict) or value.get("t") not in kinds:
        raise ValueError(f"expected {kinds[-1] if len(kinds) == 1 else 'number'} for {path}")
    return int(value["v"]) if value["t"] in ("byte", "short", "int", "long") else float(value["v"])


def world_virtual_set(state, root, path, value):
    """Handles the agent's virtual world paths. Returns True when handled."""
    name = root.split(":", 1)[1]
    if path == "time.dayTime":
        clock = DEFAULT_CLOCK.get(name)
        if not clock:
            raise ProtoError("unsupported", f"dimension {name} has no default clock, so it has no time of day"
                             " (vanilla /time fails there too); use time.clocks.<clock-id>.totalTicks")
        if not isinstance(value, dict) or value.get("t") not in ("byte", "short", "int", "long"):
            raise ValueError("expected long for time.dayTime")
        ticks = int(value["v"])
        if ticks < 0:
            raise ValueError(f"time.dayTime must be 0 or more, got {ticks}")
        set_clock(state, clock, ticks)
        return True
    if path == "time.day":
        raise ProtoError("read_only", "time.day is read-only: it is counted from the clock. To change the day,"
                         " set time.clocks.<clock-id>.totalTicks to day * 24000 + time of day.")
    if path == "time.clock":
        raise ProtoError("read_only", "time.clock is read-only: it names the clock this dimension uses.")
    if path.startswith("time.clocks.") and path.endswith(".totalTicks"):
        set_clock(state, path[len("time.clocks."):-len(".totalTicks")], int(value["v"]))
        return True
    if path == "weather.state":
        if not isinstance(value, dict) or value.get("t") != "string":
            raise ValueError("expected string for weather.state")
        set_weather(state, value["v"].strip().lower())
        return True
    if path == "weather.duration":
        d = num(value, path)
        if d < 1:
            raise ValueError(f"weather.duration must be 1 or more ticks, got {d}")
        set_weather(state, weather_state(state.worlds[name]["v"]["weather"]["v"]), d)
        return True
    if path.startswith("gamerules."):
        rule = RULES.get(path[len("gamerules."):])
        if rule is None:
            raise ProtoError("no_such_path", f"There is no gamerule called {path[len('gamerules.'):]} on this server."
                             " The registry op lists every rule (names are snake_case, like keep_inventory).")
        v = num(value, path)
        if rule["type"] == "bool":
            v = 1 if v else 0
        elif not (rule.get("min", -2**31) <= v <= rule.get("max", 2**31 - 1)):
            raise ValueError(f"invalid value '{v}' for gamerule {rule['id']}")
        for w in state.worlds.values():  # gamerules are server-global
            w["v"]["gamerules"]["v"][rule["id"]] = n("byte" if rule["type"] == "bool" else "int", v)
        return True
    return False


def set_clock(state, clock, ticks):
    for name, w in state.worlds.items():  # clocks are server-global
        clocks = w["v"]["time"]["v"]["clocks"]["v"]
        if clock not in clocks:
            raise ValueError(f"unknown clock: {clock}")
        clocks[clock]["v"]["totalTicks"]["v"] = str(ticks)
        refresh_world(state, name)


def player_fast_set(p, path, value):
    """Validation and side effects of the agent's player fast paths. Returns True when handled."""
    v = p["v"]
    if path == "playerGameType":
        mode = num(value, path)
        if not 0 <= mode <= 3:
            raise ValueError(f"invalid game mode {mode} for playerGameType"
                             " (0 survival, 1 creative, 2 adventure, 3 spectator)")
        old = v["playerGameType"]["v"]
        if mode != old:
            v["previousPlayerGameType"] = n("int", old)
            v["playerGameType"] = n("int", mode)
            ab = v["abilities"]["v"]  # GameType.updatePlayerAbilities
            if mode == 1:
                ab["mayfly"]["v"], ab["instabuild"]["v"], ab["invulnerable"]["v"] = 1, 1, 1
            elif mode == 3:
                ab["mayfly"]["v"], ab["instabuild"]["v"], ab["invulnerable"]["v"], ab["flying"]["v"] = 1, 0, 1, 1
            else:
                ab["mayfly"]["v"], ab["instabuild"]["v"], ab["invulnerable"]["v"], ab["flying"]["v"] = 0, 0, 0, 0
            ab["mayBuild"]["v"] = 0 if mode in (2, 3) else 1
        return True
    if path == "XpP":
        f = num(value, path, ("float", "double", "int"))
        if not 0 <= f <= 1:
            raise ValueError(f"XpP must be between 0 and 1, got {f}")
        v["XpP"] = n("float", f)
        return True
    if path in ("XpTotal", "foodSaturationLevel"):
        f = num(value, path, ("float", "double", "int", "short", "byte"))
        if f < 0:
            raise ValueError(f"{path} must be 0 or more, got {f}")
        v[path] = n("int", int(f)) if path == "XpTotal" else n("float", f)
        return True
    if path in ("Air", "Fire"):
        i = num(value, path)
        if not -32768 <= i <= 32767:
            raise ValueError(f"{path} must fit in a short (-32768..32767), got {i}")
        v[path] = n("short", i)
        return True
    if path == "active_effects":
        if not isinstance(value, dict) or value.get("t") != "list":
            raise ValueError("expected list of effect compounds for active_effects")
        for e in value["v"]:
            if e.get("t") != "compound" or "id" not in e["v"]:
                raise ValueError("invalid active_effects: each entry needs an id")
        if value["v"]:
            v["active_effects"] = copy.deepcopy(value)
        else:
            v.pop("active_effects", None)  # vanilla omits the key when there are no effects
        return True
    return False


INV_TO_NBT = {**{i: i for i in range(36)}, 36: 100, 37: 101, 38: 102, 39: 103, 40: -106}
SLOT_HELP = "Inventory paths are slot.<n>: 0 to 8 hotbar, 9 to 35 main, 36 to 39 armor (feet to head), 40 offhand."


def inventory_slot(path):
    """The agent's slot.<n> path (0..40) as the mock's internal NBT slot number. A bare number is
    still accepted so older test scripts keep working."""
    text = path[len("slot."):] if path.startswith("slot.") else path
    try:
        slot = int(text)
    except ValueError:
        raise ProtoError("no_such_path", f"{SLOT_HELP} Got: {path}")
    if slot not in INV_TO_NBT:
        raise ProtoError("no_such_path", f"There is no inventory slot {slot}. {SLOT_HELP}")
    return INV_TO_NBT[slot]


def set_at(state, root, path, value, add=False):
    if root.startswith("inventory:"):
        player = root.split(":", 1)[1]
        state.root(root)  # player_offline for an unknown player, like the agent
        if add:
            raise ProtoError("unsupported", "Inventory roots do not support add. Use set on a slot, for example slot.0.")
        nbt_slot = inventory_slot(path)
        if not isinstance(value, dict) or value.get("t") != "compound":
            raise ProtoError("bad_value", "An inventory slot needs an item compound such as"
                             f" {{id, count, components}}, or {{}} to empty it ({path}).")
        inv = state.players[player]["v"]["Inventory"]["v"]
        inv[:] = [it for it in inv if it["v"]["Slot"]["v"] != nbt_slot]
        if value["v"]:  # {} empties the slot
            it = copy.deepcopy(value)
            it["v"]["Slot"] = n("byte", nbt_slot)
            inv.append(it)
        return
    r = state.root(root)
    segs = parse_path(path)
    if root.startswith("world:") and not add and world_virtual_set(state, root, path, value):
        return
    if root.startswith("player:") and not add and player_fast_set(r, path, value):
        return
    if root.startswith("world:") and (add or not segs):
        raise ProtoError("unsupported", "World roots do not support add: their tree is fixed."
                         " Use set on an existing value instead.")
    if not segs:
        raise ProtoError("bad_value", "The whole root cannot be replaced or deleted. Change one of its entries instead.")
    if add:
        try:
            target = walk(r, segs)
        except KeyError:
            target = None
        if target is None:   # a new compound key (the agent's add creates it)
            parent, key = walk_parent(r, segs, path)
            if parent["t"] != "compound" or isinstance(key, int):
                raise ProtoError("bad_value", f"add cannot create {path}. To add to a list use the list's own path"
                                 " (add appends); to set one entry use set.")
            parent["v"][key] = value
            return
        if target["t"] == "list":
            target["v"].append(value)
            return
        if target["t"] in ARRAY_RANGE:
            target["v"].append(array_element(target["t"], value, f"{path}[{len(target['v'])}]"))
            return
        raise ProtoError("bad_value", f"{path} already exists and is not a list, so add cannot append to it."
                         " Use set to replace it.")
    parent, key = walk_parent(r, segs, path)
    if root.startswith("world:"):
        try:
            target = walk(r, segs)  # world tree is fixed: the leaf must exist
        except KeyError:
            raise ProtoError("no_such_path", f"Path is not editable on world roots: {path} does not exist in the"
                             " world tree. See docs/protocol.md for the values that can be set.")
        if target["t"] == "compound":
            raise ProtoError("read_only", f"Path is not editable on world roots: {path} is shown for information"
                             " only. Change one of the values inside it, or see docs/protocol.md for the values"
                             " that can be set.")
    if isinstance(key, int):
        lst = parent["v"]
        if parent["t"] in ARRAY_RANGE:
            stored = array_element(parent["t"], value, path)
        elif parent["t"] == "list":
            stored = value
        else:
            raise no_such_path(path, f"[{key}] needs a list or array to look in, but that part is a {parent['t']}")
        if key == len(lst):
            lst.append(stored)
        elif key < len(lst):
            lst[key] = stored
        else:
            raise no_such_path(path, index_help(key, len(lst), True))
    else:
        if parent["t"] != "compound":
            raise no_such_path(path, f"'{key}' needs a compound to look in, but that part is a {parent['t']}")
        parent["v"][key] = value
    if root.startswith("world:"):
        refresh_world(state, root.split(":", 1)[1])


# number arrays: element kind and range (A6, same rules as the agent's NbtPath)
ARRAY_RANGE = {"byte_array": ("byte", -2**7, 2**7 - 1), "int_array": ("int", -2**31, 2**31 - 1),
               "long_array": ("long", -2**63, 2**63 - 1)}


def array_element(array_t, value, path):
    """The raw element to store in a number array; refuses anything that is not a fitting whole number."""
    kind, lo, hi = ARRAY_RANGE[array_t]
    whole = isinstance(value, dict) and value.get("t") in ("byte", "short", "int", "long")
    v = int(value["v"]) if whole else None
    if not whole or not lo <= v <= hi:
        got = str(v) if whole else "a " + str(value.get("t") if isinstance(value, dict) else type(value).__name__)
        art = "an" if kind == "int" else "a"
        raise ProtoError("bad_value", f"{path} is an entry of {art} {kind} array, so it needs a whole number"
                         f" from {lo} to {hi}; got {got}.")
    return str(v) if kind == "long" else v   # long array entries travel as strings


def index_help(idx, size, for_set):
    if size == 0:
        allowed = "it is empty, so only [0] (to add the first entry) works" if for_set else "it is empty"
    elif for_set:
        allowed = f"it has {size} entries, so use [0] to [{size - 1}], or [{size}] to add one"
    else:
        allowed = f"it has {size} entries, so use [0] to [{size - 1}]"
    return f"index [{idx}] is past the end: {allowed}"


def walk_parent(r, segs, path):
    try:
        return walk(r, segs[:-1]), segs[-1]
    except KeyError:
        raise no_such_path(path, "a part of it does not exist")


def delete_at(state, root, path):
    if root.startswith("world:"):
        raise ProtoError("unsupported", "World roots do not support delete: their tree is fixed."
                         " Use set on an existing value instead.")
    if root.startswith("inventory:"):
        player = root.split(":", 1)[1]
        state.root(root)
        nbt_slot = inventory_slot(path)
        inv = state.players[player]["v"]["Inventory"]["v"]
        inv[:] = [it for it in inv if it["v"]["Slot"]["v"] != nbt_slot]
        return
    segs = parse_path(path)
    if not segs:
        raise ProtoError("bad_value", "The whole root cannot be replaced or deleted. Change one of its entries instead.")
    parent, key = walk_parent(state.root(root), segs, path)
    if isinstance(key, int):
        if parent["t"] not in ARRAY_RANGE and parent["t"] != "list":
            raise no_such_path(path, f"[{key}] needs a list or array to look in, but that part is a {parent['t']}")
        if key >= len(parent["v"]):
            raise no_such_path(path, index_help(key, len(parent["v"]), False))
        del parent["v"][key]
    else:
        if parent["t"] != "compound" or key not in parent["v"]:
            raise no_such_path(path, f"there is no key '{key}', so there is nothing to delete")
        del parent["v"][key]


def registry():
    def read(f):
        return [l.strip() for l in (RES / f).read_text(encoding="utf-8-sig").splitlines() if l.strip()]
    return {"items": read("items.txt"), "enchantments": read("enchantments.txt"), "gamerules": GAMERULES}


def count_nodes(node, stop_at):
    """NBT nodes in a typed node, counted like the agent: one per tag plus one per array entry."""
    total = 0
    stack = [node]
    while stack and total < stop_at:
        cur = stack.pop()
        total += 1
        t = cur.get("t")
        if t == "compound":
            stack.extend(cur["v"].values())
        elif t == "list":
            stack.extend(cur["v"])
        elif t in ARRAY_RANGE:
            total += len(cur["v"])
    return total


def too_large_message(path, what):
    return (f"That value is too big to watch live: {path or 'the whole root'} {what}."
            " Watch a smaller part instead, such as one item or one field, or refresh it by hand.")


UNKNOWN_OP = ("Unknown op \"{op}\". This agent ({ver}) understands auth, roots, info, get, set, add, delete, watch,"
              " unwatch and registry. Update the LiveNBT agent if the app needs more.")
NOT_AUTHED = "Not authenticated yet. Send auth with the token from config/livenbt.json first."
BAD_TOKEN = ("Wrong token. Use the token from config/livenbt.json in the game or server folder"
             " (Attach in the LiveNBT app fills it in for you).")
WORLD_NAMES = ["New World", "Second World"]


class Game:
    """One simulated MinecraftServer: its data, session id and world name. A world switch replaces it."""

    def __init__(self, args, index):
        self.state = State([p for p in args.players.split(",") if p])
        self.session = args.session if (args.session and index == 0) else secrets.token_hex(8)
        self.world = args.world_name if index == 0 else WORLD_NAMES[index % len(WORLD_NAMES)]
        self.index = index

    def hello(self, args):
        return {"op": "hello", "protocol": 1, "authRequired": True, "agent": AGENT_VERSION,
                "minecraft": MINECRAFT, "side": args.side, "session": self.session}

    def info(self, args):
        return {"world": self.world, "session": self.session, "agent": AGENT_VERSION, "minecraft": MINECRAFT,
                "side": args.side, "players": len(self.state.players), "maxPlayers": 8 if args.side == "client" else 20,
                "paused": False}

    def roots(self):
        return {"players": list(self.state.players), "worlds": list(self.state.worlds)}


async def serve(args):
    game = Game(args, 0)
    clients = {}   # ws -> session dict of every open connection

    async def ticker():
        while True:
            await asyncio.sleep(0.25)
            game.state.tick(5)

    async def roots_watcher():
        """Push {"op":"roots"} to every authenticated client whenever the listing changes (A10)."""
        last = json.dumps(game.roots())
        last_game = game
        while True:
            await asyncio.sleep(WATCH_INTERVAL)
            now = json.dumps(game.roots())
            if game is not last_game:      # a new world: its clients are new, nothing to compare
                last, last_game = now, game
                continue
            if now != last:
                last = now
                msg = json.dumps({"op": "roots", "value": game.roots()})
                for ws, sess in list(clients.items()):
                    if sess["authed"]:
                        try:
                            await ws.send(msg)
                        except websockets.ConnectionClosed:
                            pass

    async def churn():
        """A player joins and leaves every --churn seconds."""
        while True:
            await asyncio.sleep(args.churn)
            players = game.state.players
            if "Notch" in players:
                del players["Notch"]
            else:
                players["Notch"] = make_player("Notch", 130.5)
            print(f"churn: players now {list(players)}", flush=True)

    async def world_switch():
        """Close the world and open another every --world-switch seconds, like the agent does."""
        nonlocal game
        while True:
            await asyncio.sleep(args.world_switch)
            game = Game(args, game.index + 1)
            print(f"world switch: now '{game.world}', session {game.session}", flush=True)
            for ws in list(clients):
                await ws.close(1001, "world closed")

    async def handler(ws):
        mine = game   # this connection belongs to the world that was open when it connected
        await ws.send(json.dumps(mine.hello(args)))
        sess = {"authed": False}
        clients[ws] = sess
        watches = {}   # (root, path) -> [last value or sentinel, last push time]

        async def pusher():
            loop = asyncio.get_running_loop()
            while True:
                await asyncio.sleep(WATCH_INTERVAL)
                for key, slot in list(watches.items()):
                    root, path = key
                    if slot[0] is not FIRST and loop.time() - slot[1] < 0.24:
                        continue
                    try:
                        cur = walk(mine.state.root(root), parse_path(path))
                    except (KeyError, ProtoError):
                        cur = None
                    if cur is not None and count_nodes(cur, args.watch_max_nodes + 1) > args.watch_max_nodes:
                        watches.pop(key, None)
                        await ws.send(json.dumps({"op": "update", "root": root, "path": path, "value": None,
                                                  "code": "too_large",
                                                  "error": f"Stopped watching {path or 'the whole root'} because it has"
                                                           f" grown past {args.watch_max_nodes} entries, too big to watch"
                                                           " live. Watch a smaller part instead, such as one item or"
                                                           " one field."}))
                        continue
                    if cur != slot[0]:
                        slot[0], slot[1] = copy.deepcopy(cur), loop.time()
                        await ws.send(json.dumps({"op": "update", "root": root, "path": path, "value": cur}))

        push = asyncio.create_task(pusher())
        try:
            async for raw in ws:
                state = mine.state
                rid = -1
                try:
                    if len(raw) > (1 << 20):
                        raise ProtoError("too_large", "That request is too large (over 1 MiB of text). Send smaller"
                                         " edits, for example one list entry at a time.")
                    try:
                        req = json.loads(raw)
                    except ValueError as e:
                        raise ProtoError("bad_value", f"That request could not be read: malformed JSON: {e}."
                                         " Requests are JSON objects like {\"id\":1,\"op\":\"roots\"}.")
                    rid, op = req.get("id", -1), req.get("op")
                    root, path, value = req.get("root"), req.get("path", ""), req.get("value")

                    def ok(v=None):
                        m = {"id": rid, "ok": True}
                        if v is not None:
                            m["value"] = v
                        return m

                    try:
                        if op == "auth":
                            sess["authed"] = req.get("token") == args.token
                            if not sess["authed"]:
                                raise ProtoError("bad_token", BAD_TOKEN)
                            reply = ok()
                        elif not sess["authed"]:
                            raise ProtoError("not_authenticated", NOT_AUTHED)
                        elif op == "roots":
                            reply = ok(mine.roots())
                        elif op == "info":
                            reply = ok(mine.info(args))
                        elif op == "get":
                            reply = ok(copy.deepcopy(walk(state.root(root), parse_path(path))))
                        elif op in ("set", "add"):
                            if not isinstance(value, dict):
                                raise ProtoError("bad_value", "This op needs a 'value' node, for example"
                                                 " {\"t\":\"int\",\"v\":5}.")
                            set_at(state, root, path, value, add=(op == "add"))
                            reply = ok()
                        elif op == "delete":
                            delete_at(state, root, path)
                            reply = ok()
                        elif op == "watch":
                            if (root, path) not in watches:
                                if len(watches) >= MAX_WATCHES:
                                    raise ProtoError("busy", f"You are already watching {MAX_WATCHES} values on this"
                                                     " connection, the most allowed. Unwatch some first.")
                                if not str(root or "").startswith(("player:", "world:", "inventory:")):
                                    state.root(root)   # raises no_such_root, like the agent's root id check
                                try:
                                    cur = walk(state.root(root), parse_path(path))
                                except (KeyError, ProtoError):
                                    cur = None
                                if cur is not None:
                                    if count_nodes(cur, args.watch_max_nodes + 1) > args.watch_max_nodes:
                                        raise ProtoError("too_large", too_large_message(
                                            path, f"has more than {args.watch_max_nodes} entries"))
                                    chars = len(json.dumps(cur))
                                    if chars > WATCH_MAX_CHARS:
                                        raise ProtoError("too_large", too_large_message(
                                            path, f"is {chars // 1024} KB of data (limit {WATCH_MAX_CHARS // 1024} KB)"))
                                watches[(root, path)] = [FIRST, 0.0]  # forces an initial push
                            reply = ok()
                        elif op == "unwatch":
                            watches.pop((root, path), None)
                            reply = ok()
                        elif op == "registry":
                            reply = ok(registry())
                        else:
                            raise ProtoError("unsupported", UNKNOWN_OP.format(op=op, ver=AGENT_VERSION))
                    except KeyError:
                        raise no_such_path(path)
                    except (ValueError, TypeError) as e:
                        raise ProtoError("bad_value", str(e))
                except ProtoError as e:
                    reply = {"id": rid, "ok": False, "error": str(e), "code": e.code}
                await ws.send(json.dumps(reply))
        except websockets.ConnectionClosed:
            pass
        finally:
            push.cancel()
            clients.pop(ws, None)

    asyncio.create_task(ticker())
    asyncio.create_task(roots_watcher())
    if args.churn:
        asyncio.create_task(churn())
    if args.world_switch:
        asyncio.create_task(world_switch())
    async with websockets.serve(handler, "127.0.0.1", args.port, max_size=None):
        print(f"mock LiveNBT on ws://127.0.0.1:{args.port}/ token={args.token} session={game.session}", flush=True)
        await asyncio.Future()


FIRST = object()   # watch sentinel: never pushed yet


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, default=25598)
    ap.add_argument("--token", default="demo-token")
    ap.add_argument("--players", default="Steve,Alex")
    ap.add_argument("--side", choices=("client", "server"), default="client")
    ap.add_argument("--world-name", default="New World")
    ap.add_argument("--session", default=None, help="fixed session id (hex) for the first world")
    ap.add_argument("--world-switch", type=float, default=0, metavar="SECONDS")
    ap.add_argument("--churn", type=float, default=0, metavar="SECONDS")
    ap.add_argument("--watch-max-nodes", type=int, default=2000)
    asyncio.run(serve(ap.parse_args()))
