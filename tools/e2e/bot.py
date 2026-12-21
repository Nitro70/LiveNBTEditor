"""A minimal offline-mode Minecraft 26.4.1 client, just enough to join a local dedicated server as a
player and stay connected (answers keep-alives and pings). Used by the E2E to test the agent's
player-dependent features (roots push on join/leave, array paths on a real player).

Needs server.properties: online-mode=false and network-compression-threshold=-1 (no compression).
Packet ids are from the server jar's own data reports (packets.json, 26.4.1, protocol 779)."""
import socket, struct, threading, time, uuid

PROTOCOL = 779
# login
S_LOGIN_HELLO, S_LOGIN_ACK, S_OPTIONS_APPLIED = 0, 3, 5
C_LOGIN_DISCONNECT, C_LOGIN_FINISHED, C_SET_COMPRESSION, C_APPLY_OPTIONS = 0, 2, 3, 6
# configuration
C_CFG_DISCONNECT, C_CFG_FINISH, C_CFG_KEEPALIVE, C_CFG_PING, C_CFG_KNOWN_PACKS = 2, 3, 4, 5, 15
S_CFG_CLIENT_INFO, S_CFG_FINISH, S_CFG_KEEPALIVE, S_CFG_PONG, S_CFG_KNOWN_PACKS = 0, 3, 4, 5, 7
# play
C_PLAY_DISCONNECT, C_PLAY_KEEPALIVE, C_PLAY_LOGIN, C_PLAY_PING, C_PLAY_CHUNK_BATCH_DONE = 33, 46, 51, 63, 12
S_PLAY_KEEPALIVE, S_PLAY_PONG, S_PLAY_LOADED, S_PLAY_CHUNK_BATCH_RECEIVED = 28, 45, 44, 11
# packets the integration run inspects (ids from packets.json, 26.4.1): what the player's game sees
WATCHED = {40: "game_event", 107: "set_health", 136: "update_mob_effect", 80: "remove_mob_effect",
           116: "set_time", 21: "container_set_slot", 19: "container_set_content", 111: "set_player_inventory",
           105: "set_equipment"}


def varint(n):
    n &= 0xFFFFFFFF
    out = bytearray()
    while True:
        b = n & 0x7F
        n >>= 7
        if n:
            out.append(b | 0x80)
        else:
            out.append(b)
            return bytes(out)


def string(s):
    b = s.encode()
    return varint(len(b)) + b


class Bot:
    def __init__(self, host, port, name):
        self.host, self.port, self.name = host, port, name
        self.sock = None
        self.state = "login"
        self.in_play = threading.Event()
        self.error = None
        self.log = []
        self._thread = None
        self._lock = threading.Lock()
        self.packets = []   # (time, name, body) for WATCHED play packets

    def summary(self, since=0.0):
        """What the client saw since a time: game mode changes (game_event 3), health updates, effect
        adds and removes, time updates."""
        out = {"gamemodes": [], "health": [], "effects_added": [], "effects_removed": 0, "time": 0, "slots": 0}
        with self._lock:
            pk = [p for p in self.packets if p[0] >= since]
        for _, name, body in pk:
            if name == "game_event" and body and body[0] == 3:
                out["gamemodes"].append(struct.unpack(">f", body[1:5])[0])
            elif name == "set_health":
                hp = struct.unpack(">f", body[:4])[0]
                food, i = self._read_varint(body, 4)
                out["health"].append([hp, food])
            elif name == "update_mob_effect":
                _, i = self._read_varint(body, 0)
                eff, i = self._read_varint(body, i)
                out["effects_added"].append(eff)
            elif name == "remove_mob_effect":
                out["effects_removed"] += 1
            elif name == "set_time":
                out["time"] += 1
            elif name in ("container_set_slot", "container_set_content", "set_player_inventory"):
                out["slots"] += 1
        return out

    # ---- framing ----
    def _recv_exact(self, n):
        buf = bytearray()
        while len(buf) < n:
            chunk = self.sock.recv(n - len(buf))
            if not chunk:
                raise ConnectionError("server closed the connection")
            buf += chunk
        return bytes(buf)

    def _read_varint_sock(self):
        n = shift = 0
        while True:
            b = self._recv_exact(1)[0]
            n |= (b & 0x7F) << shift
            if not b & 0x80:
                return n
            shift += 7

    @staticmethod
    def _read_varint(data, i):
        n = shift = 0
        while True:
            b = data[i]
            i += 1
            n |= (b & 0x7F) << shift
            if not b & 0x80:
                return n, i
            shift += 7

    def _read_packet(self):
        length = self._read_varint_sock()
        data = self._recv_exact(length)
        pid, i = self._read_varint(data, 0)
        return pid, data[i:]

    def _send(self, pid, body=b""):
        payload = varint(pid) + body
        with self._lock:
            self.sock.sendall(varint(len(payload)) + payload)

    # ---- lifecycle ----
    def join(self, timeout=30):
        self.sock = socket.create_connection((self.host, self.port), timeout=timeout)
        self._send(0, varint(PROTOCOL) + string(self.host) + struct.pack(">H", self.port) + varint(2))
        offline_uuid = uuid.uuid3(uuid.NAMESPACE_DNS, "OfflinePlayer:" + self.name)  # any uuid works offline
        self._send(S_LOGIN_HELLO, string(self.name) + offline_uuid.bytes)
        self.sock.settimeout(None)
        self._thread = threading.Thread(target=self._loop, daemon=True)
        self._thread.start()
        if not self.in_play.wait(timeout):
            raise TimeoutError(f"bot did not reach play state: {self.error or self.log[-5:]}")
        return self

    def leave(self):
        try:
            self.sock.shutdown(socket.SHUT_RDWR)
        except OSError:
            pass
        self.sock.close()
        if self._thread:
            self._thread.join(5)

    def _loop(self):
        try:
            while True:
                pid, body = self._read_packet()
                if self.state == "login":
                    if pid == C_LOGIN_FINISHED:
                        self.log.append("login finished")
                        self._send(S_LOGIN_ACK)
                        self.state = "config"
                    elif pid == C_APPLY_OPTIONS:
                        self.log.append(f"apply options {body.hex()}")
                        self._send(S_OPTIONS_APPLIED)
                    elif pid == C_SET_COMPRESSION:
                        raise RuntimeError("server enabled compression; set network-compression-threshold=-1")
                    elif pid == C_LOGIN_DISCONNECT:
                        raise RuntimeError(f"login disconnect: {body[:200]!r}")
                    else:
                        self.log.append(f"login packet {pid}")
                elif self.state == "config":
                    if pid == C_CFG_KNOWN_PACKS:
                        self._send(S_CFG_KNOWN_PACKS, body)   # same codec both ways: claim we know them all
                    elif pid == C_CFG_KEEPALIVE:
                        self._send(S_CFG_KEEPALIVE, body)
                    elif pid == C_CFG_PING:
                        self._send(S_CFG_PONG, body)
                    elif pid == C_CFG_FINISH:
                        self._send(S_CFG_FINISH)
                        self.state = "play"
                        self.log.append("configuration finished")
                    elif pid == C_CFG_DISCONNECT:
                        raise RuntimeError(f"configuration disconnect: {body[:200]!r}")
                else:
                    if pid == C_PLAY_LOGIN:
                        self._send(S_PLAY_LOADED)
                        self.in_play.set()
                        self.log.append("in play")
                    elif pid == C_PLAY_KEEPALIVE:
                        self._send(S_PLAY_KEEPALIVE, body)
                    elif pid == C_PLAY_PING:
                        self._send(S_PLAY_PONG, body)
                    elif pid == C_PLAY_CHUNK_BATCH_DONE:
                        self._send(S_PLAY_CHUNK_BATCH_RECEIVED, struct.pack(">f", 20.0))
                    elif pid == C_PLAY_DISCONNECT:
                        raise RuntimeError(f"play disconnect: {body[:200]!r}")
                    elif pid in WATCHED:
                        with self._lock:
                            self.packets.append((time.time(), WATCHED[pid], body))
        except Exception as e:  # noqa: BLE001 (the test reads it)
            self.error = e
            self.log.append(f"stopped: {e!r}")
