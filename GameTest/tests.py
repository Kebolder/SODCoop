"""The tests. Each is a function taking the running games; a failed assert is a failed test."""
import json, math, os, time, traceback
from __main__ import DATA, NET_PORT, PASSWORD, Skip, GameError, attach, check_logs, down, in_city, join, newest_save, say, save_diff, sim_join, sim_wait, start, start_sim, swap, world_diff

SOLO, COOP, SIM = [], [], []


def test(where, areas):
    def add(f): f.areas = set(areas.split()); where.append(f); return f
    return add


def solo(areas): return test(SOLO, areas)  # needs one game
def coop(areas): return test(COOP, areas)  # needs two
def sim(f): SIM.append(f); return f  # works without the game: Fake.cs knows everything it needs. Can be a coop test as well


def pick(what, only):
    """what: solo, coop (everything) or names of areas. Returns the tests and how many games they need."""
    areas = set().union(*(t.areas for t in SOLO + COOP))
    if what == ["sim"]: tests = SIM
    elif what in (["solo"], ["coop"]): tests = SOLO + (COOP if what == ["coop"] else [])
    elif set(what) <= areas: tests = [t for t in SOLO + COOP if t.areas & set(what)]
    else: raise SystemExit(f"say coop (everything), solo, or areas: {', '.join(sorted(areas))}")
    tests = [t for t in tests if only in t.__name__]
    return tests, "sim" if what == ["sim"] else "coop" if any(t in COOP for t in tests) else "solo"


def dist(a, b): return math.dist(a, b)


def until(what, f, timeout=10):
    """Waits for f() to be truthy and returns it; the last value goes into the error."""
    end = time.time() + timeout
    while True:
        v = f()
        if v: return v
        assert time.time() < end, f"{what} (waited {timeout} s)"
        time.sleep(0.1)


# ------------------------------------------------ one game

@solo("start")
def city_is_running(host, **_):
    s = host.state()
    assert s["mode"] == "Host" and s["play"], s
    t = s["time"]
    until("game time goes on", lambda: host.state()["time"] > t)


@solo("chat")
def unknown_player_chat_has_own_name(host, **_):
    """A chat line relayed from a player this client has not met yet must not be shown as the host's."""
    assert host.cmd("recv", 2, "hello") == ["Player 3", "hello"], host.cmd("chatlog")


@solo("chat")
def typing_in_chat_does_not_reach_the_game(host, **_):
    seen = host.key("W")
    assert seen == [True, True], f"control: with chat closed Unity and the game must both see W: {seen}"
    host.key("Slash")
    until("the key / opens chat", lambda: host.state()["chatOpen"], 3)
    for k in ("W", "M", "N", "F", "Alpha1", "X"):
        seen = host.key(k)
        assert seen == [True, False], f"{k} typed in chat: [Unity, the game] saw {seen}"
    host.key("End")
    s = host.state()
    assert s["mode"] == "Host" and s["chatOpen"] and s["play"], f"typing closed, paused or left something: {s}"
    host.key("Return")
    until("Return closes chat", lambda: not host.state()["chatOpen"], 3)
    line = host.cmd("chatlog")[-1][1].lower()
    assert line == "wmnf1x", f"the line sent is {line!r}"
    assert host.key("W") == [True, True], "the game did not get its keyboard back"


@solo("chat")
def escape_closes_chat_only(host, **_):
    host.key("Slash")
    until("the key / opens chat", lambda: host.state()["chatOpen"], 3)
    host.key("Escape")
    time.sleep(1)
    s = host.state()
    assert not s["chatOpen"] and s["play"] and not s["menu"], s


@solo("items")
def item_pickup_and_drop(host, **_):
    it = near_item(host)
    assert host.cmd("pickup", it["id"]), it
    assert host.cmd("item", it["id"])["held"]
    assert host.cmd("drop", it["id"])
    until("item is back in the world", lambda: not host.cmd("item", it["id"])["held"], 5)


@solo("menu")
def menu_buttons_keep_their_size(host, **_):
    """Multiplayer and Character are copies of Settings: copied during its hover animation they stayed too big."""
    size = lambda b: host.cmd("get", f"UiKit.{b}.transform.localScale")[0]
    host.cmd("menu")
    try:
        time.sleep(1)
        caught = 0
        for _ in range(8):
            host.cmd("get", "UiKit.NudgeAll()")
            size("btnTpl"); caught += size("btnTpl") > 1.01
            host.cmd("get", "UiKit.AddMainButtons()")
            time.sleep(1)
            sizes = [size(b) for b in ("btnTpl", "mpBtn", "chBtn")]
            assert max(sizes) - min(sizes) < 0.01, f"Settings, Multiplayer, Character are {sizes} big"
        assert caught, "control: Settings was never copied during its animation"
    finally: host.cmd("resume")


@solo("menu")
def menu_buttons_stay_in_line(host, **_):
    """A row of the game goes away (Bug Report does with Steam) just before the animation of our buttons ends: they stayed at their old place, on top of Load Game."""
    def gaps(*change):
        y = host.cmd("menurows", *change)
        return [round(a - b, 1) for a, b in zip(y, y[1:])]
    host.cmd("menu")
    try:
        time.sleep(1)
        for shown in (0, 1):
            before = gaps("Mods", shown)
            assert max(before) - min(before) > 1, f"control: our buttons did not go to their old place, {before}"
            time.sleep(1)
            after = gaps()
            assert max(after) - min(after) < 0.5, f"distances between the buttons: {after}"
    finally:
        host.cmd("menurows", "Mods", 1)
        host.cmd("resume")


# ------------------------------------------------ two games

def near_item(g):
    items = g.cmd("items", 10)
    if not items: raise Skip("no item to pick up near the player")
    return items[0]


def lockable_door(g, other):
    """A closed, unlocked door that has a lock at all (many do not)."""
    for d in g.cmd("doors", 80):
        if d["ajar"] or d["locked"] or d["jammed"] or other.cmd("door", d["key"])["ajar"]: continue
        g.cmd("doorlock", d["key"], 1)
        has_lock = g.cmd("door", d["key"])["locked"]
        g.cmd("doorlock", d["key"], 0)
        if has_lock:
            time.sleep(0.5)
            return d["key"]
    raise Skip("no closed door with a lock nearby")


@coop("join")
def same_save_and_version(host, client):
    h, c = host.state(), client.state()
    assert h["version"] == c["version"] and h["peers"] == c["peers"] == 1, (h, c)
    assert len(h["players"]) == len(c["players"]) == 1, (h["players"], c["players"])


@sim
@coop("chat")
def chat_both_ways(host, client):
    for a, b in ((host, client), (client, host)):
        text = f"hi from {a.name}"
        a.cmd("chat", text)
        line = until(f"chat reaches {b.name}", lambda: [l for l in b.cmd("chatlog") if l[1] == text])[-1]
        want = b.state()["players"][0]["nick"] or ("Player 1" if a is host else "Player 2")
        assert line[0] == want, f"{b.name} shows the name {line[0]!r}, expected {want!r}"


@coop("join")
def host_keeps_client_progress(host, client):
    """The client sends money, items and case boards to the host every few seconds, so they survive a reconnect."""
    size = client.cmd("profile")
    until(f"the host has the client's progress ({size} bytes)", lambda: host.cmd("profiles"), 45)


@coop("players")
def players_see_each_other_move(host, client):
    for a, b in ((host, client), (client, host)):
        p = b.state()["pos"]
        a.cmd("tp", p[0] + 2, p[1], p[2])
        def close():
            real, seen = a.state()["pos"], b.state()["players"][0]
            return seen["avatar"] and seen["shown"] and dist(real, seen["shown"]) < 1.5
        until(f"{b.name} sees {a.name}'s avatar where {a.name} really is", close, 15)


@coop("players")
def names_and_glow_of_the_other_player(host, client):
    """In sight: the name, no glow. Behind a wall: both with the highlight on, neither with it off. Too far: neither."""
    p = host.state()["pos"]
    def marks(): return tuple(host.cmd("get", f"Net.players[0].{f}") for f in ("showName", "glowing"))
    def option(name, v): host.cmd("set", f"Plugin.{name}.Value", v)
    try:
        option("CfgHighlight", "true")
        client.cmd("stand", p[0] + 0.6, p[1], p[2])  # so close that no wall fits between
        until("name without glow next to each other", lambda: marks() == (True, False), 15)
        for dx, dz in ((9, 0), (-9, 0), (0, 9), (0, -9), (16, 0), (-16, 0), (0, 16), (0, -16)):
            client.cmd("tp", p[0] + dx, p[1], p[2] + dz); time.sleep(2)
            if marks() == (True, True): break
        else: raise Skip("no place behind a wall near the start")
        to = client.state()["pos"]
        host.cmd("look", *to); time.sleep(1); host.shot("glow_on")
        option("CfgHighlight", "false")
        until("behind a wall nothing shows without the highlight", lambda: marks() == (False, False), 5)
        host.shot("glow_off")
        option("CfgHighlight", "true"); option("CfgMarkRange", 1)
        until("nothing shows out of range", lambda: marks() == (False, False), 5)
    finally:
        option("CfgHighlight", "false"); option("CfgMarkRange", 30)


@sim
@coop("players motion")
def walking_looks_smooth(host, client):
    """The host walks straight on; the client must see an even walk. Worth running with SODTEST_LAG="150 50 5".
    Citizens are no measure: the host's game itself moves them in steps of up to a meter where its player does not look."""
    host.cmd("walk", 9, 2)
    time.sleep(2)
    client.cmd("track", 5)
    time.sleep(6)
    path = client.cmd("tracked")["player0"]
    v = sorted((x1 - x0) / (t1 - t0) * 1000 for (t0, x0, _, _), (t1, x1, _, _) in zip(path, path[1:]) if t1 > t0)
    slow, usual, fast = v[len(v) // 20], v[len(v) // 2], v[-len(v) // 20]
    say(f"    walk of 2 m/s seen as {slow:.1f} - {usual:.1f} - {fast:.1f} (5%, half, 95% of frames), ping {client.cmd('get', 'Net.serverPeer.RoundTripTime')} ms")
    assert v[0] > -0.1 and slow > 1.2 and 1.8 < usual < 2.2 and fast < 3, v


def crowd(g):
    """The place with the most walking citizens around it."""
    before = g.cmd("npcs"); time.sleep(3); now = g.cmd("npcs")
    walking = [p for k, p in now.items() if k in before and 0.5 < dist(p, before[k]) < 12]
    if len(walking) < 5: raise Skip("hardly any citizen is walking")
    return max(walking, key=lambda p: sum(dist(p, q) < 25 and abs(p[1] - q[1]) < 2 for q in walking))  # on one floor


def sliding(g, seconds):
    """Seconds the citizens in view moved, all together, and how many of them with legs that stood still."""
    g.cmd("legs", seconds); time.sleep(seconds + 0.5)
    moved = slid = 0
    for seen in g.cmd("legsseen").values():
        j = 0
        for i in range(1, len(seen)):
            while seen[i][0] - seen[j][0] > 150: j += 1
            over, frame = (seen[i][0] - seen[j][0]) / 1000, (seen[i][0] - seen[i - 1][0]) / 1000
            if over < 0.08 or frame > 0.2: continue
            speed = math.dist(seen[i][1:4:2], seen[j][1:4:2]) / over
            if 0.5 < speed < 8: moved += frame; slid += frame * (max(s[4] for s in seen[j:i + 1]) < 0.05)
    say(f"    {g.name}: citizens moved {moved:.0f} s, {slid:.1f} s of it sliding")
    return slid / moved if moved >= 20 else None  # None: too few to tell


@coop("players motion")
def citizens_walk_on_while_a_player_pauses(host, client):
    """Pausing stops the animation of all citizens in view, but the world goes on: they slid along like statues."""
    at = crowd(host)
    for g in (host, client): g.cmd("tp", *at)
    time.sleep(4)
    for g in (client, host):
        g.cmd("pause")
        try:
            slid = sliding(g, 6)
            if slid is None or g.cmd("get", "SessionData.Instance.play"): raise Skip("too few citizens walked in view, or the game ended the pause by itself")
        finally: g.cmd("resume")
        assert slid < 0.05, f"{g.name}: {slid:.0%} of the way without moving the legs"


@coop("players motion")
def legs_stop_together_with_the_body(host, client):
    """Citizens are shown a moment in the past, their legs must be as well. And the host's game moves citizens
    its player does not see in steps and calls them standing in between, so the host stays away."""
    slid = []
    for _ in range(5):
        client.cmd("tp", *crowd(host))
        time.sleep(4)
        slid.append(sliding(client, 10))
    slid = [s for s in slid if s is not None]
    if len(slid) < 2: raise Skip("too few citizens walked in view")
    assert max(slid) < 0.015, f"{max(slid):.1%} of the way without moving the legs"


@coop("players")
def legs_keep_their_pace_while_a_player_is_knocked_out(host, client):
    """The game speeds time up for who is knocked out. The mod keeps the time, but the legs of all citizens went 40 times too fast."""
    before = host.cmd("get", "Plugin.CfgHospitalSeconds.Value")
    home = {g: g.state()["pos"] for g in (client, host)}
    host.cmd("set", "Plugin.CfgHospitalSeconds.Value", 12)
    try:
        for g in (client, host):
            g.cmd("tp", *crowd(host))
            g.cmd("knockout")
            until("the game wants to speed up time", lambda: g.cmd("get", "SessionData.Instance.currentTimeSpeed") == "veryFast", 20)
            g.cmd("legs", 4); time.sleep(4.5)
            pace = [s[4] for seen in g.cmd("legsseen").values() for s in seen]
            assert g.cmd("get", "SessionData.Instance.currentTimeSpeed") == "veryFast", "the knockout was over too soon to tell"
            say(f"    {g.name}: fastest legs {max(pace, default=0):.1f} (1 = running), {sum(p > 0.2 for p in pace)} of {len(pace)} looks at walking citizens")
            if not any(p > 0.2 for p in pace): raise Skip("no citizen walked in view")
            assert max(pace) < 1.1, f"{g.name}: the legs go {max(pace):.0f} times as fast as running"
            until("the hospital is over", lambda: not g.cmd("get", "Player.Instance.playerKOInProgress"), 60)
    finally:
        host.cmd("set", "Plugin.CfgHospitalSeconds.Value", before)
        for g in (client, host):
            until(f"{g.name} is up again", lambda: not g.cmd("get", "Player.Instance.playerKOInProgress"), 60)
            g.cmd("tp", *home[g])


@sim
@coop("doors")
def doors_sync_both_ways(host, client):
    for a, b in ((host, client), (client, host)):
        key = lockable_door(a, b)
        a.cmd("dooropen", key, 1)
        until(f"door {key} opened by {a.name} opens for {b.name}", lambda: abs(b.cmd("door", key)["ajar"]) > 0.5)
        a.cmd("dooropen", key, 0)
        until(f"door {key} closed by {a.name} closes for {b.name}", lambda: abs(b.cmd("door", key)["ajar"]) < 0.05)
        a.cmd("doorlock", key, 1)
        until(f"door {key} locked by {a.name} locks for {b.name}", lambda: b.cmd("door", key)["locked"])
        a.cmd("doorlock", key, 0)
        until(f"door {key} unlocked by {a.name} unlocks for {b.name}", lambda: not b.cmd("door", key)["locked"])


@coop("doors")
def a_door_only_the_client_moved_goes_back(host, client):
    """The joined game sometimes moves a door by itself; the host's door counts."""
    key = lockable_door(client, host)
    time.sleep(3)  # finding it turned its lock; the host's answer to that must not be what puts the door back
    was = host.cmd("door", key)
    client.cmd("doorquiet", key, 1, 1)
    assert client.cmd("door", key)["locked"], "test: the door did not change on the client"
    until("the client's door is like the host's again", lambda: (d := client.cmd("door", key))["locked"] == was["locked"] and abs(d["ajar"] - was["ajar"]) < 0.05, 15)
    assert host.cmd("door", key) == was, "the host's door moved"


@coop("items")
def items_sync_both_ways(host, client):
    for a, b in ((host, client), (client, host)):
        it = near_item(a)
        i = it["id"]
        assert b.cmd("item", i), f"{b.name} does not have item {it}"
        assert a.cmd("pickup", i), it
        until(f"{it['preset']} taken by {a.name} disappears for {b.name}", lambda: not b.cmd("item", i)["visible"])
        assert a.cmd("drop", i)
        until(f"{it['preset']} dropped by {a.name} shows up for {b.name}", lambda: b.cmd("item", i)["visible"])
        until(f"{it['preset']} lies in the same place", lambda: dist(a.cmd("item", i)["pos"], b.cmd("item", i)["pos"]) < 0.5)


@coop("items")
def items_hit_land_the_same(host, client):
    for a in (client, host):
        hit = [it["id"] for it in a.cmd("items", 3)]
        a.cmd("shove", 1, 2, 1, ",".join(map(str, hit)))
        time.sleep(1)
        until(f"items hit by {a.name} lie in the same place", lambda: lie_the_same((host, client), hit), 20)


@coop("items")
def dropped_murder_weapon_stays_one_item(host, client):
    """A weapon made during play reaches the client twice, as a changed item and with the murder: that must not become two."""
    w = host.cmd("weapon", "Katana"); i = w["id"]
    until("the client's killer carries the weapon", lambda: client.cmd("sharedwith", w["gid"]) == 1 and any("Katana" in m for m in client.cmd("murders")))
    assert host.cmd("pickup", i) and host.cmd("drop", i), w
    until("the weapon reaches the client", lambda: client.cmd("sharedwith", w["gid"]) == 1)
    host.cmd("murdersend"); time.sleep(3)
    assert client.cmd("sharedwith", w["gid"]) == 1, "the client has the weapon twice"
    assert host.cmd("item", i)["preset"] == client.cmd("item", i)["preset"], "the murder on the client points at another item"
    assert client.cmd("pickup", i)
    host.cmd("murdersend"); time.sleep(3)
    assert "Katana" in client.cmd("inventory"), "the murder update took the weapon out of the client's hands"
    host.cmd("pickup", i); time.sleep(2)
    assert "Katana" not in host.cmd("inventory"), "both players hold the same weapon"
    client.cmd("drop", i)


def steady_diff(host, client):
    """What differs between the two worlds and stays that way: citizens use things all the time, a message needs a moment."""
    def look():
        return {(k, i): (a, b) for k, v in world_diff({"host": host, "client": client}).items() for i, a, b in v
                if not (k == "item" and any(x and ("phone" in x.split("|")[0].lower() or x.split("|")[3] == "1") for x in (a, b)))}
    d = look()
    for _ in range(3):
        time.sleep(3)
        n = look()
        d = {k: v for k, v in n.items() if k in d}
    return d


@coop("world doors")
def both_worlds_are_the_same(host, client):
    """Every item, door, light, room and place of the city. Not compared: telephones and what the host carries."""
    d = steady_diff(host, client)
    assert len(d) <= 5, f"{len(d)} things stay different (host, client): {list(d.items())[:12]}"


@coop("world")
def world_changes_reach_the_client(host, client):
    """The host's city goes on by itself; whatever it changes must reach the client."""
    item = lambda p: host.cmd("near", p, 1)[0]["id"]
    tv = host.cmd("firstitem", "Television")
    changes = [
        ("switch", tv, ("switch", tv, 1 - (host.cmd("flags", tv)["flags"] & 1)), lambda g: g.cmd("flags", tv)["flags"] & 1),
        ("value", i := item("TakeawayCoffee"), ("setval", i, 0.5), lambda g: g.cmd("flags", i)["val"]),
        ("deleted", x := item("Apple"), ("delete", x), lambda g: g.cmd("flags", x)),
        ("light", r := host.cmd("myroom"), ("light", r, 1 - int(host.cmd("room", r)["light"])), lambda g: g.cmd("room", r)["light"]),
        ("steam", r, ("steam", r, 1), lambda g: g.cmd("room", r)["steam"]),
        ("gas", r, ("gas", r, 0.5), lambda g: round(g.cmd("room", r)["gas"], 1) > 0.2),
        ("crime scene", p := host.cmd("homes")[0]["address"], ("crimescene", p, 1), lambda g: g.cmd("place", p)["crimeScene"]),
    ]
    for what, thing, do, look in changes:
        before = look(host)
        host.cmd(*do)
        assert look(host) != before, f"test: {what} of {thing} did not change on the host: {before}"
        until(f"client sees the new {what} of {thing}: host {look(host)}, client {look(client)}", lambda: look(client) == look(host), 8)
    host.cmd("crimescene", p, 0); host.cmd("steam", r, 0); host.cmd("gas", r, 0)
    until("the crime scene closes for the client too", lambda: not client.cmd("place", p)["crimeScene"], 8)


@coop("crime")
def an_alarm_is_after_the_one_who_set_it_off(host, client):
    a = host.cmd("homes")[0]["address"]
    for who, other, name in ((client, host, "other"), (host, client, "me")):
        for g in (host, client): g.cmd("clearrecord")
        host.cmd("alarm", a, name)
        try:
            until(f"{who.name}'s alarm rings for both, {who.name} is its target", lambda: client.cmd("alarms", a)["on"] and "me" in who.cmd("alarms", a)["targets"], 10)
            time.sleep(4)  # the full list of alarms comes every two seconds
            assert "me" in who.cmd("alarms", a)["targets"], f"{who.name} is not a target any more: {who.cmd('alarms', a)}"
            assert "me" not in other.cmd("alarms", a)["targets"], f"{who.name}'s alarm is after {other.name} too"
            assert not other.cmd("crimes")["wanted"], f"{who.name}'s alarm made {other.name} wanted: {other.cmd('crimes')}, at {other.state()['pos']}, alarm {a}: {other.cmd('alarms', a)}, host {host.cmd('alarms', a)}"
        finally:
            host.cmd("alarm", a, "off")
        until("the alarm is off for both", lambda: not host.cmd("alarms", a)["on"] and not client.cmd("alarms", a)["on"], 10)


@coop("crime")
def security_mode_is_shared(host, client):
    a = host.cmd("homes")[0]["address"]
    was = host.cmd("alarmmode", a)
    for g, o, m in ((host, client, (was + 1) % 4), (client, host, was)):
        g.cmd("alarmmode", a, m)
        until(f"mode {m} set by {g.name} reaches {o.name}", lambda: o.cmd("alarmmode", a) == m, 8)


@coop("crime")
def police_called_by_the_client_come(host, client):
    a = host.cmd("homes")[0]["address"]
    client.cmd("police", a)
    until("the host sends the police", lambda: host.cmd("place", a)["police"], 8)


@coop("items")
def broken_things_are_broken_for_both(host, client):
    home, there = client.state()["pos"], host.cmd("homes")[-1]["pos"]
    for a, b, far in ((client, host, False), (host, client, False), (client, host, True), (host, client, True)):
        if far: a.cmd("tp", *there); time.sleep(12)  # the other player is too far away to have the thing in the scene
        i = next((x["id"] for x in a.cmd("breakable")), None)
        if i is None: raise Skip("nothing breakable near the player")
        a.cmd("break", i)
        state = lambda g: (f := g.cmd("flags", i)) is None or f["taken"] or not g.cmd("item", i)["visible"]
        until(f"{i} breaks for {a.name}", lambda: state(a), 5)
        if far: b.cmd("tp", *there); time.sleep(12)
        until(f"{i} broken by {a.name} is broken for {b.name}{' who comes later' if far else ''}", lambda: state(b), 8)
        for g in (a, b): g.cmd("tp", *home); g.cmd("heal"); g.cmd("clearrecord")
        if far: time.sleep(5)


@coop("items")
def taken_things_are_gone_for_both(host, client):
    """Keys and hairpins are used up when taken, not put in the inventory."""
    for a, b in ((client, host), (host, client)):
        for preset, action in (("Key", "Take"), ("Hairpin", "Take (LockPick)")):
            i = a.cmd("near", preset, 1)[0]["id"]
            a.cmd("use", i, action)
            gone = lambda g: (f := g.cmd("flags", i)) is None or f["taken"]
            until(f"{a.name} takes the {preset} {i}", lambda: gone(a), 5)
            until(f"{preset} {i} taken by {a.name} is gone for {b.name}", lambda: gone(b), 8)


@coop("items crime")
def one_thing_for_one_player(host, client):
    """One player's theft is not the other's; when both take the same thing at once, only one has it and only that one is a thief."""
    for a, b, wait in ((client, host, 2), (host, client, 2), (client, host, 0), (host, client, 0)):
        i = a.cmd("near", "Diamond", 1)[0]["id"]
        for g in (a, b): g.cmd("clearrecord")
        assert a.cmd("pickup", i), f"test: {a.name} cannot pick up {i}"
        time.sleep(wait)
        assert not b.cmd("crimes")["fines"], f"{a.name} took {i}, {b.name} is fined: {b.cmd('crimes')}"
        b.cmd("pickup", i)
        time.sleep(3)
        held = ["Diamond" in g.cmd("inventory") for g in (a, b)]
        assert held.count(True) == 1, f"after {a.name} and then {b.name} took {i}, who has it: {held}"
        assert not (b if held[0] else a).cmd("crimes")["fines"], "the one who had to give it back is fined for the theft"
        assert (a if held[0] else b).cmd("drop", i)
        until("both see it again", lambda: all(g.cmd("item", i)["visible"] for g in (a, b)), 5)


@coop("players")
def citizens_are_in_the_same_places(host, client):
    """Near ones are sent often, so compare those within 40 m of the host."""
    best = 0
    for _ in range(5):
        h, c, p = host.cmd("npcs"), client.cmd("npcs"), host.state()["pos"]
        near = [i for i in h if dist(h[i], p) < 40]
        if len(near) >= 3: best = max(best, sum(dist(h[i], c[i]) < 3 for i in near if i in c) / len(near))
        if best >= 0.9: return
        time.sleep(2)
    if not best and len(near) < 3: raise Skip("fewer than 3 citizens near the host")
    off = sorted(((round(dist(h[i], c[i]), 1), i) for i in near if i in c), reverse=True)[:5]
    raise AssertionError(f"only {best:.0%} of {len(near)} near citizens match; farthest off (metres, id): {off}")


@coop("players")
def looking_at_the_other_player_breaks_nothing(host, client):
    """From a thing in reach straight to the other player: the game's cursor must go, or its interaction code fails every frame."""
    errors = lambda g: (g.dir / "BepInEx/LogOutput.log").read_text(encoding="utf-8", errors="replace").count("at InteractionController.Update ()")
    def go(g, p): g.cmd("tp", *p); time.sleep(0.8)
    for a, b in ((host, client), (client, host)):
        for it in (i for i in a.cmd("items", 40) if i["visible"]):
            p = it["pos"]
            go(a, p); me = a.state()["pos"]
            a.cmd("look", *p); time.sleep(0.5)
            away = math.hypot(p[0] - me[0], p[2] - me[2])
            if not a.cmd("looking")["cursor"] or not away: continue
            b.cmd("stand", me[0] + (p[0] - me[0]) / away * 1.1, me[1], me[2] + (p[2] - me[2]) / away * 1.1); time.sleep(1)
            before, to = errors(a), b.state()["pos"]
            a.cmd("look", to[0], to[1] + 0.3, to[2]); time.sleep(1.5)
            saw = a.cmd("looking")
            if saw["at"] != "other player": continue  # something is in between
            assert not saw["cursor"] and errors(a) == before, f"{a.name} looked from {it['preset']} to {b.name}: cursor {saw['cursor']}, {errors(a) - before} errors"
            break
        else: raise Skip(f"no item near {a.name} with room for both players")


@coop("players")
def hospital_dialog_never_sticks(host, client):
    """The pay/escape question of the hospital bed, then being moved out of the bed while it is open, then going down again."""
    home = host.state()["pos"]
    before = host.cmd("get", "Plugin.CfgHospitalSeconds.Value")
    host.cmd("set", "Plugin.CfgHospitalSeconds.Value", 3)
    def hospital():
        host.cmd("knockout")
        until("the hospital bed asks to pay", lambda: (d := host.cmd("dialog"))["open"] and d["with"] == "BedHospital" and not d["ko"], 60)
        time.sleep(1.5)
    try:
        hospital()
        host.cmd("tp", *home)
        until("the question closes once the player is out of the bed", lambda: not host.cmd("dialog")["open"], 5)
        hospital()
        host.cmd("button", "Primary")
        until("the answer is taken", lambda: not host.cmd("dialog")["open"], 5)
    finally:
        host.cmd("set", "Plugin.CfgHospitalSeconds.Value", before)
        def back(): host.cmd("tp", *home); time.sleep(1); return dist(host.state()["pos"], home) < 3  # not while getting out of the bed
        until("the host is back from the hospital", back, 15)


def two_homes(g):
    """Addresses of two homes with somebody awake inside."""
    h = until("citizens are at home", lambda: (h := g.cmd("homes")) and len(h) >= 2 and h, 60)
    return h[0], h[1]


@coop("crime")
def a_crime_is_only_the_criminals(host, client):
    """Breaking into a home while the citizen is there: the one who does it is seen, chased and fined, the other player is not."""
    home = host.state()["pos"]
    def calm(g):
        for _ in range(8):  # a chaser who lost the player may see them again
            c = g.cmd("crimes")
            if c["chasedBy"] or c["witnesses"]: return False
            time.sleep(1)
        return True
    for g in (host, client): g.cmd("clearrecord"); g.cmd("heal"); until(f"nobody is after {g.name} from before", lambda: calm(g), 120)
    clean = {"fines": [], "illegal": False, "chasedBy": 0, "witnesses": 0}
    for a, b in ((client, host), (host, client)):
        log = []
        for where in list({h["address"]: h for h in host.cmd("homes")}.values())[:6]:  # they may be in another room or asleep
            now = next((h for h in host.cmd("homes") if h["id"] == where["id"]), where)  # they walk around
            a.cmd("tp", *now["pos"])
            a.cmd("illegal", 1)
            try:
                for _ in range(8):
                    time.sleep(1)
                    got, other = a.cmd("crimes"), b.cmd("crimes")
                    log.append((got["trespassing"], got["witnesses"], got["chasedBy"], got["fines"]))
                    for k, v in clean.items(): assert other[k] == v, f"{a.name} broke in, but {b.name} has {k}: {other}; chasers: {host.cmd('chasers')}"
                    if got["witnesses"] and any(f.endswith("confirmed") for f in got["fines"]): break
                else: continue
            finally:
                a.cmd("illegal", 0)
                until(f"{a.name} is back", lambda: a.cmd("stand", *home) or (time.sleep(0.5) or dist(a.state()["pos"], home) < 3), 15)  # "tp" may end in the shop next door, which is trespassing too
                a.cmd("heal")
            break
        else: raise AssertionError(f"{a.name} broke into six homes with people inside and got no confirmed fine; trespassing, witnesses, chasers, fines: {log}")
        until("the chase ends", lambda: calm(a), 120)
        a.cmd("clearrecord")


@coop("crime")
def a_guest_pass_is_for_who_stands_close(host, client):
    """A citizen gives one player a pass: the other one gets it too when close by, but not from far away or from another floor."""
    start = host.state()["pos"]
    def back(g): until(f"{g.name} is back", lambda: g.cmd("stand", *start) or (time.sleep(0.5) or dist(g.state()["pos"], start) < 3), 15)
    until_ = lambda g: g.cmd("place", home["address"])["pass"]
    for a, b in ((client, host), (host, client)):
        for g in (a, b): g.cmd("clearrecord"); back(g)
        home = two_homes(host)[0]
        a.cmd("talk", home["id"]); a.cmd("say", home["id"], "TakeALookAround", "success"); a.cmd("talkend")
        until(f"{b.name} next to {a.name} has the pass", lambda: until_(b), 5)
        short = until_(a)
        assert abs(short - until_(b)) < 0.02, f"not the same end: {short}, {until_(b)}"
        for g in (a, b): g.cmd("clearrecord")

        b.cmd("stand", start[0], start[1] + 3, start[2]); a.cmd("pass", home["address"]); time.sleep(1)  # in the air for a moment
        assert until_(a) and not until_(b), f"{b.name} was 3 m above and has the pass until {until_(b)}"
        a.cmd("clearrecord")

        until(f"{b.name} is far away", lambda: b.cmd("tp", *home["pos"]) and (time.sleep(1.5) or dist(b.state()["pos"], start) > 15), 20)
        a.cmd("pass", home["address"]); time.sleep(1)
        assert until_(a) and not until_(b), f"{b.name} was far away and has the pass until {until_(b)}"
        a.cmd("clearrecord")

        b.cmd("pass", home["address"]); long = until_(b)  # their own, for longer
        back(b); time.sleep(1)
        a.cmd("pass", home["address"], 2); time.sleep(1)
        assert long > until_(a) > 0 and until_(b) == long, f"{a.name} has the pass until {until_(a)}; {b.name}'s own until {long} became {until_(b)}"


@coop("join crime")
def record_does_not_come_with_the_save(host, client):
    """Last but one: the host's fines, wanted status and passes stay with the host when a client joins; the client gets its own back."""
    h, c = two_homes(host)
    for g in (host, client): g.cmd("clearrecord"); g.cmd("heal")
    near = host.cmd("get", "Plugin.CfgGuestPassRange.Value")
    def passes_reach(m):
        host.cmd("set", "Plugin.CfgGuestPassRange.Value", m)
        until("the client has the rule", lambda: float(client.cmd("get", "Rules.GuestPassRange")) == float(m), 10)
    passes_reach(0)  # they stand together, each gets a pass of their own
    try:
        for g, a in ((host, h["address"]), (client, c["address"])): g.cmd("fine", a); g.cmd("wanted", a); g.cmd("pass", a)
        time.sleep(1)
    finally: passes_reach(near)
    mine = lambda g: {k: g.cmd("crimes")[k] for k in ("fines", "wanted", "passes")}
    ch, hh = mine(client), mine(host)
    assert ch["passes"] == hh["passes"] == 1, f"with the range at 0 the host has {hh}, the client {ch}"
    until("the host has the client's record", lambda: host.cmd("record") == [1, 1, 1], 45)
    client.cmd("leave")
    until("host drops the player", lambda: not host.state()["players"], 20)
    client.cmd("menu")
    client.wait("main menu", lambda s: s["menu"], 30)
    join(host, client)
    try: until("same record", lambda: mine(client) == ch, 30)
    except AssertionError: raise AssertionError(f"the client had {ch}, after joining again it has {mine(client)}; the host has {mine(host)}")
    time.sleep(1)
    assert mine(host)["passes"] == 1, f"a pass out of the client's saved progress was given to the host: {mine(host)}"


@coop("world")
def state_dump_is_complete(host, client):
    """What F10 writes: every part could be read, and the client's log has the comparison with the host."""
    for g in (host, client):
        text = open(g.cmd("state-dump"), encoding="utf-8").read().split("=====")[-1]
        assert "not available" not in text and text.count("\n[") == 9, f"{g.name}: {text}"
    log = client.dir / "BepInEx/LogOutput.log"
    until("the client compares its city with the host's", lambda: "[DUMP] compared with the host" in log.read_text(encoding="utf-8", errors="replace"), 10)


@coop("world")
def time_and_weather_match(host, client):
    def same():
        h, c = host.state(), client.state()
        return abs(h["time"] - c["time"]) < 0.05 and abs(h["rain"] - c["rain"]) < 0.05
    until("same time and rain", same, 20)


# ---- what citizens leave behind: only the host's citizens do anything, so all of it has to be told

@coop("evidence")
def both_find_the_same_evidence(host, client):
    """After a murder: everything the game saves is compared, see MAY_DIFFER in gt.py for what is not."""
    new_murder_case(host, client)
    d, n = None, None
    for _ in range(4):  # what is new this second is still on its way; only what stays different counts
        time.sleep(5)
        n = {(k, i): (a, b) for k, v in save_diff({"host": host, "client": client}).items() for i, a, b in v}
        d = n if d is None else {k: v for k, v in n.items() if k in d}
    city = {k: v for k, v in d.items() if not k[0].startswith(("interactables", "rooms", "doors"))}  # these have their own test
    assert not city, f"{len(city)} things stay different (host, client): {str(list(city.items())[:6])[:900]}"
    prints = [k for k in d if k[0] == "interactables.df"]
    assert len(prints) <= 5, f"other prints on {len(prints)} items: {prints[:8]}"


@coop("world")
def litter_is_cleared_away_by_the_host(host, client):
    """Once an hour the game removes the oldest litter. In the client's game that must do nothing: it would pick other things."""
    last = "CleanupController.Instance.trashRemovedLastUpdate"
    if host.cmd("get", "CleanupController.Instance.trash.Count") <= host.cmd("get", "CleanupController.trashLimit"): raise Skip("too little litter for the game to clear, run it with other areas")
    for g in (host, client):
        g.cmd("set", last, 77)
        g.cmd("get", "CleanupController.Instance.TrashUpdate()")
    assert host.cmd("get", last) != 77 and client.cmd("get", last) == 77, (host.cmd("get", last), client.cmd("get", last))


@coop("evidence")
def a_witness_remembers_the_same_for_both(host, client):
    """The client asks in the moment the conversation opens: the answer waits for the memory. Nobody sees the stand-in of the client;
    from before they became it, people may remember them, they really met."""
    pos = client.state()["pos"]; at = host.cmd("npcs")
    stand_in = str(host.cmd("get", "Net.puppetId"))
    for who in sorted(at, key=lambda i: dist(at[i], pos)):
        if len(host.cmd("memory", who)) > 10 and not host.cmd("citizen", who)["dead"]: break
    client.cmd("talk", who); client.cmd("say", who, "SeenOrHeardUnusual", "success")
    try:
        seen = lambda g: {k: round(v, 2) for k, v in g.cmd("memory", who).items() if k not in ("1", stand_in)}
        before = host.cmd("memory", who).get(stand_in)
        def same():
            h, c = seen(host), seen(client)
            return len(h) > 10 and sum(h.get(k) != c.get(k) for k in h.keys() | c.keys()) <= 2  # it goes on seeing people
        until(f"citizen {who} remembers the same people", same, 5)
        time.sleep(5)
        assert host.cmd("memory", who).get(stand_in) == before and stand_in not in client.cmd("memory", who), f"citizen {who} has seen the stand-in {stand_in}"
    finally: client.cmd("talkend")


@coop("evidence")
def blood_is_there_once_for_both(host, client):
    at = host.cmd("blood")  # a wounded player loses blood all the time: only count what is at this spot
    until("the client has it", lambda: client.cmd("bloodat", at) == 1, 10)
    time.sleep(5)
    assert (host.cmd("bloodat", at), client.cmd("bloodat", at)) == (1, 1)


@coop("evidence")
def a_wound_looks_the_same_to_both(host, client):
    """Wounds, the blood around them and the pool below, of somebody the host's game really hurts."""
    who = two_homes(host)[1]["id"]
    for n in (1, 2): assert host.cmd("stab", who) == n
    until("the same wounds", lambda: len(host.cmd("wounds", who)) > 0 and host.cmd("wounds", who) == client.cmd("wounds", who), 15)
    blood = lambda g: g.cmd("stains")
    until("the same blood", lambda: blood(host) == blood(client) > 0, 10)


@coop("evidence")
def what_one_explores_is_on_the_map_of_both(host, client):
    for a, b in ((host, client), (client, host)):
        room = next(r for r in a.cmd("unexplored") if r in set(b.cmd("unexplored")))
        a.cmd("explore", room, 2)
        until(f"room {room} is on the {b.name}'s map", lambda: b.cmd("explore", room) == 2, 5)
        n = a.cmd("ducts", "more")
        until(f"the {b.name} knows {n} air ducts", lambda: b.cmd("ducts") == n, 5)


@coop("evidence")
def a_citizen_in_prison_is_gone_for_both(host, client):
    who = two_homes(host)[0]["id"]
    for on in (1, 0):
        host.cmd("prison", who, on)
        until(f"citizen {who} is {'gone' if on else 'back'} for the client", lambda: client.cmd("prison", who) == bool(on), 10)


# ---- side jobs, murder cases, talking to citizens

def new_job(host, client, kind):
    """Number of a job nobody has taken, by its name or the way it begins, with room for it on both case boards."""
    for g in (host, client): g.cmd("set", "GameplayControls.Instance.maxCases", 50)
    for line in host.cmd("jobs"):
        job, preset, state, taken, _ = line.split()
        if state == "posted" and taken == "taken=False" and (preset.startswith(kind) or host.cmd("job", job)["intro"] == kind) and client.cmd("job", job): return int(job)
    raise Skip(f"no free {kind} job in this save")


def take(host, client, who, job):
    who.cmd("jobtake", job)
    for g in (host, client): until(f"job {job} is on the board of the {g.name}", lambda: g.cmd("job", job)["case"], 10)


def objectives(g, job):
    c = g.cmd("job", job)["case"]
    return c["open"] + "; " + c["later"]


@coop("jobs")
def job_taken_with_a_full_case_board(host, client):
    """A job belongs to everyone: it must reach the host also when the host's board is full. A refused one must not count as taken."""
    job = new_job(host, client, "Arrest_")
    host.cmd("set", "GameplayControls.Instance.maxCases", 0)
    host.cmd("jobtake", job); time.sleep(1)
    assert not client.cmd("job", job)["taken"], "the host's game refused the job, but the client got it"
    take(host, client, client, job)


@coop("jobs")
def failed_job_ends_for_both(host, client):
    for a, b in ((host, client), (client, host)):
        job = new_job(host, client, "Arrest_")
        take(host, client, a, job)
        a.cmd("jobfail", job)
        until(f"the job failed by the {a.name} failed for the {b.name}", lambda: b.cmd("job", job)["failed"] and b.cmd("job", job)["state"] == "ended", 8)


@coop("jobs")
def two_jobs_heard_out_together_keep_their_objectives(host, client):
    """The client hears out two job givers while the host is paused, so the host only has what the client sent."""
    host.cmd("pause")
    try:
        jobs = []
        for _ in range(2):
            jobs.append(new_job(host, client, "Arrest_"))
            take(host, client, client, jobs[-1])
        for job in jobs: client.cmd("jobinfo", job)
        until("the host has the objectives of both", lambda: all("Arrest the target" in objectives(host, job) for job in jobs), 10)
    finally: host.cmd("resume")


@coop("jobs")
def handed_in_job_pays_both(host, client):
    """Includes an arrest: the game lets the suspect go while it judges the case."""
    for a, b in ((client, host), (host, client)):
        job = new_job(host, client, "Arrest_")
        take(host, client, a, job)
        a.cmd("jobinfo", job)
        until("both know what to find out", lambda: all("Arrest the target ?Arrest the target" in objectives(g, job) for g in (host, client)), 20)
        before = [g.cmd("money") for g in (a, b)]
        a.cmd("casesubmit", job)
        until(f"job {job} is solved for both", lambda: all(g.cmd("job", job)["case"]["solved"] for g in (a, b)), 40)
        until("both are paid", lambda: [g.cmd("money") for g in (a, b)] > before and b.cmd("money") > before[1], 5)


@coop("jobs")
def split_reward_is_shared_out(host, client):
    """Server rule: the money of a case is divided between the players instead of everyone getting all of it."""
    job = new_job(host, client, "Arrest_")
    host.cmd("set", "Plugin.CfgRewardSplit.Value", "True")
    try:
        until("the client knows the rule", lambda: client.cmd("get", "Rules.RewardSplit"), 5)
        take(host, client, client, job)
        client.cmd("jobinfo", job)
        until("both know what to find out", lambda: all("Arrest the target" in objectives(g, job) for g in (host, client)), 20)
        reward, before = client.cmd("job", job)["reward"], [g.cmd("money") for g in (host, client)]
        client.cmd("casesubmit", job)
        until(f"job {job} is solved for both", lambda: all(g.cmd("job", job)["case"]["solved"] for g in (host, client)), 40)
        time.sleep(1)
        got = [g.cmd("money") - m for g, m in zip((host, client), before)]
        assert got == [reward // 2] * 2, f"reward {reward}, host and client got {got}"
    finally: host.cmd("set", "Plugin.CfgRewardSplit.Value", "False")


@coop("jobs")
def closed_case_is_over_for_everyone(host, client):
    """With the button on the case's form, and a job of the other player."""
    def close(g, case):
        g.cmd("pause")
        try:
            g.cmd("caseclose", case); time.sleep(0.5)
            until("the question is answered", lambda: not g.cmd("popup", 1), 5)
        finally: g.cmd("resume")
    on_board = lambda g, job: any(c["job"] == job for c in g.cmd("cases"))
    for a, b in ((host, client), (client, host)):
        job = new_job(host, client, "Arrest_")
        take(host, client, b, job)
        close(a, job)
        until(f"the job closed by the {a.name} is over for both", lambda: all(not on_board(g, job) and g.cmd("job", job)["state"] == "ended" for g in (a, b)), 8)
    close(client, "murder")
    until("the murder case is closed for both", lambda: not any(on_board(g, -1) for g in (host, client)), 8)


@coop("jobs")
def dialog_choice_moves_the_job_on(host, client):
    """The client asks the staff while the host reads the case board with another case selected; then the client selects another one too."""
    job = new_job(host, client, "Dossier-PhotoByStaff")
    take(host, client, client, job)
    until("the client can ask the staff", lambda: client.cmd("job", job)["lines"] and "Ask Staff" in objectives(client, job), 15)
    host.cmd("casenew", "other")  # becomes the selected case
    client.cmd("caseshow", job)
    host.cmd("pause")
    try:
        citizen, line = client.cmd("job", job)["lines"][0].split(":")
        client.cmd("talk", citizen); client.cmd("say", citizen, line, "success", job); client.cmd("talkend")
        until("the client's objective is done", lambda: "Ask Staff +" in str(client.cmd("job", job)["case"]), 10)
        client.cmd("casenew", "other")
        until("the next objective is there for both", lambda: all("Find Dossier" in objectives(g, job) for g in (host, client)), 30)
        assert host.cmd("job", job)["phase"] == client.cmd("job", job)["phase"] > 1, (host.cmd("job", job), client.cmd("job", job))
    finally: host.cmd("resume")


def murder_open(g): return any(c["type"] == "murder" and c["status"].startswith("handIn") for c in g.cmd("cases"))


def new_murder_case(host, client):
    """Somebody is killed and the client finds them."""
    dead = host.cmd("kill")
    until("the murder reaches the client", lambda: any(m.startswith(f"{dead['murder']} ") for m in client.cmd("murders")) and client.cmd("citizen", dead["victim"])["dead"], 10)
    client.cmd("victimfound")
    until("both have the case", lambda: murder_open(host) and murder_open(client), 10)
    return dead


def hand_in_murder(host, client, who, dead):
    who.cmd("casesubmit", "murder")
    until("the murder is solved for both", lambda: all(f"{dead['murder']} solved" in " ".join(g.cmd("murders")) for g in (host, client)), 40)
    until("the case is done for both", lambda: not murder_open(host) and not murder_open(client), 20)


@coop("crime")
def body_of_a_victim_lies_the_same(host, client):
    who = new_murder_case(host, client)["victim"]
    until("the body lies the same", lambda: same_body(host, client, who), 25)


@coop("jobs")
def notes_and_crossed_out_pins_are_shared(host, client):
    who = new_murder_case(host, client)["victim"]
    board_is_shared([host, client], client.cmd("citizen", who)["evidence"])


@coop("jobs")
def murder_case_is_shared(host, client):
    """The client finds the victim of a new murder and hands the case in; the second time with the solved case still on the board."""
    for _ in range(2):
        dead = new_murder_case(host, client)
        before = [g.cmd("money") for g in (host, client)]
        hand_in_murder(host, client, client, dead)
        assert all(g.cmd("money") > m for g, m in zip((host, client), before)), "not both were paid"


@coop("join")
def reconnect_brings_progress_back(host, client):
    """Leaves with changed money and an extra item, joins again through the menu and must get both back."""
    it = near_item(client)
    assert client.cmd("pickup", it["id"]), it
    client.cmd("money", 4321)
    inv = client.cmd("inventory")
    assert it["preset"] in inv, (it, inv)
    host.cmd("progress", "add"); done = client.cmd("progress", "add")  # perks, books, hotel rooms: each their own
    until("the host has the new money and items", lambda: [(4321, len(inv))] == [(p["money"], p["items"]) for p in host.cmd("profiles").values()], 45)
    client.cmd("leave")
    until("host drops the player", lambda: not host.state()["players"], 20)
    client.cmd("menu")
    client.wait("main menu", lambda s: s["menu"], 30)
    join(host, client)
    until("money is back", lambda: client.cmd("money") == 4321, 30)
    until(f"the client's own perks, books and hotel rooms are back: {done}", lambda: sorted(client.cmd("progress")) == sorted(done), 10)
    until(f"items are back: {inv}", lambda: sorted(client.cmd("inventory")) == sorted(inv), 30)
    assert client.cmd("get", "Game.Instance.pauseAI") in (True, "true", "True"), "the client's citizens think for themselves after joining again"
    time.sleep(20)  # long enough for them to switch lights and open doors
    d = steady_diff(host, client)
    assert len(d) <= 5, f"after joining again {len(d)} things stay different (host, client): {list(d.items())[:8]}"


@coop("jobs")
def reward_goes_to_who_hands_in(host, client):
    """Server rule, with two murder cases: having handed in the first one must not pay for the second one too."""
    host.cmd("set", "Plugin.CfgRewardOnlyHandIn.Value", "True")
    try:
        until("the client knows the rule", lambda: client.cmd("get", "Rules.RewardOnlyHandIn"), 5)
        for a, b in ((client, host), (host, client)):
            dead = new_murder_case(host, client)
            before = [g.cmd("money") for g in (a, b)]
            hand_in_murder(host, client, a, dead)
            got = [g.cmd("money") - m for g, m in zip((a, b), before)]
            assert got[0] > 0 == got[1], f"the {a.name} handed it in and got {got[0]}, the {b.name} got {got[1]}"
    finally: host.cmd("set", "Plugin.CfgRewardOnlyHandIn.Value", "False")


@coop("join")
def loading_a_save_again_starts_clean(host, client):
    """Both go to the menu and the host loads the save again without a restart: what was done before must sync a second time."""
    job = new_job(host, client, "Arrest_")
    take(host, client, host, job)
    client.cmd("leave"); host.cmd("leave")
    for g in (client, host):
        g.cmd("menu")
        g.wait("main menu", lambda s: s["menu"], 30)
    time.sleep(3)
    host.cmd("host", newest_save(), NET_PORT, PASSWORD)
    host.wait("city loaded and server started", in_city, 180)
    host.cmd("resume")
    join(host, client)
    for g in (host, client):
        g.cmd("set", "GameplayControls.Instance.maxCases", 50)
        assert not g.cmd("job", job)["taken"], f"the save should have job {job} as not taken"
    take(host, client, host, job)


@coop("join")
def joining_a_dying_host_is_safe(host, client):
    """The joiner loads the host's save, with the host's health in it, and must not go down because the host did."""
    client.cmd("leave")
    until("host drops the player", lambda: not host.state()["players"], 20)
    client.cmd("menu")
    client.wait("main menu", lambda s: s["menu"], 30)
    host.cmd("knockout")
    join(host, client)
    c = client.cmd("dialog")
    assert not c["ko"] and not c["downed"], f"the client went down with the host: {c}"


@coop("join")
def leaving_removes_the_player(host, client):
    """Last: ends the session."""
    client.cmd("leave")
    until("host drops the player", lambda: not host.state()["players"], 20)
    s = host.state()
    assert s["mode"] == "Host" and s["play"], s


# ------------------------------------------------ without the game: three players, only what the mod itself does

def pids(g): return sorted(p["pid"] for p in g.state()["players"])


@sim
def everybody_knows_everybody(host, client, third):
    assert [pids(g) for g in (host, client, third)] == [[1, 2], [0, 2], [0, 1]]


@sim
def the_save_arrives_unharmed(host, client):
    sent, got = ((g.dir / "Save/SodCoop_sync.sodb").read_bytes() for g in (host, client))
    assert sent == got and len(sent) > 100000, f"{len(sent)} bytes sent, {len(got)} arrived"


@sim
def chat_of_a_client_reaches_the_other_client(client, third):
    for a, b, name in ((client, third, "Player 2"), (third, client, "Player 3")):
        a.cmd("chat", f"psst from {a.name}")
        until(f"{b.name} reads it with the right name", lambda: [name, f"psst from {a.name}"] in b.cmd("chatlog"), 3)


@sim
def a_client_sees_where_the_other_client_is(client, third):
    for a, b, pid in ((client, third, 1), (third, client, 2)):
        a.cmd("stand", 7 + pid, 0, 3)
        until(f"{b.name} sees {a.name} there", lambda: dist(next(p["pos"] for p in b.state()["players"] if p["pid"] == pid)[::2], (7 + pid, 3)) < 0.1, 3)
        a.cmd("stand", 0, 0, 0)


@sim
def a_door_of_a_client_opens_for_all(host, client, third):
    for a in (client, third):
        for ajar in (1, 0):
            a.cmd("dooropen", 5, ajar)
            until(f"door moved to {ajar} by {a.name} for everybody", lambda: all(g.cmd("door", 5)["ajar"] == ajar for g in (host, client, third)), 3)


def same_body(a, b, who):
    x, y = a.cmd("body", who), b.cmd("body", who)
    return len(x) == len(y) > 0 and all(dist(p, q) < 0.15 for p, q in zip(x, y))


@sim
def a_murdered_citizen_lies_the_same_for_all(host, client, third):
    """Knocked down and dead in the same moment, as a deadly blow does it."""
    host.cmd("strikedead", 4)
    for g in (client, third):
        until(f"the body lies the same for {g.name}", lambda: same_body(host, g, 4), 15)


def lie_the_same(games, items, apart=0.1):
    """Everything has come to rest in every game, at the same spots."""
    for i in items:
        at = [g.cmd("lies", i) for g in games]
        if None in at or any(dist(at[0], p) > apart for p in at): return False
    return True


@sim
def items_hit_by_a_client_land_the_same_for_all(host, client, third):
    was = host.cmd("lies", 101)
    client.cmd("shove", 2, 0, 0, "101,102")
    time.sleep(1.5)
    until("both items lie in the same place for all", lambda: lie_the_same((host, client, third), (101, 102)), 5)
    assert dist(was, host.cmd("lies", 101)) > 0.5, "the item did not move for the host"


@sim
def an_item_hit_in_two_games_at_once_lands_the_same(host, client, third):
    for a, b in ((host, client), (client, third)):
        a.cmd("shove", 0, 0, 2, 103); b.cmd("shove", 0, 0, 2, 103)
        time.sleep(1.5)
        until(f"hit by {a.name} and {b.name}, it lies in the same place", lambda: lie_the_same((host, client, third), (103,)), 5)


def board_is_shared(games, evidence):
    """Everybody pins, crosses out and writes; all boards must look the same."""
    def same(what, *want):
        want = sorted(list(w) for w in want)
        got = lambda g: sorted(x for x in g.cmd("board") if x[0] in [w[0] for w in want] + gone)
        until(what, lambda: all(got(g) == want for g in games), 12)
    gone = []; a, b, c = (games * 2)[:3]
    new = lambda g, *note: [x[0] for x in g.cmd("note", *note) if x[0].startswith("StickyNote")][-1]
    a.cmd("pin", evidence)
    same("the pin is on every board", (evidence, False, "", 0))
    b.cmd("cross", evidence)
    same("it is crossed out for all", (evidence, True, "", 0))
    one, two = new(b, "the butler", evidence), new(a, "no, the cook")  # at the same moment: not one number for two notes
    same("both notes are on every board", (evidence, True, "", 1), (one, False, "the butler", 1), (two, False, "no, the cook", 0))
    c.cmd("write", one, "the gardener"); a.cmd("cross", evidence); a.cmd("cross", two)
    same("the changes are too", (evidence, False, "", 1), (one, False, "the gardener", 1), (two, True, "no, the cook", 0))
    a.cmd("write", two, "cook"); b.cmd("write", two, "nurse")  # both at once: anything, but the same for all
    until("the two agree", lambda: len({str(sorted(x for x in g.cmd("board") if x[0] == two)) for g in games}) == 1, 8)
    time.sleep(3)
    text = [x[2] for x in a.cmd("board") if x[0] == two][0]
    assert text in ("cook", "nurse"), text
    same("and stay so", (two, True, text, 0))
    b.cmd("unpin", two); c.cmd("unpin", one); a.cmd("unpin", evidence); gone = [evidence, one, two]
    same("all of it is taken off for all")


@sim
def notes_and_crossed_out_pins_are_the_same_for_all(host, client, third):
    board_is_shared([host, client, third], "Suspect")


@sim
def who_joins_again_gets_the_notes(host, client, third):
    host.cmd("pin", "Suspect"); host.cmd("cross", "Suspect"); host.cmd("note", "seen at the docks", "Suspect")
    until("the third player has them", lambda: third.cmd("board") == host.cmd("board"), 8)
    third.cmd("leave"); until("the host sees them go", lambda: pids(host) == [1], 5)
    host.cmd("cross", "Suspect"); host.cmd("write", host.cmd("board")[-1][0], "gone"); host.cmd("note", "new")
    third.cmd("client", NET_PORT, PASSWORD)  # still with the old board
    sim_wait(third, "back in the game", lambda s: s["helloOk"] and s["peers"] == 1)
    until("all boards are the same", lambda: third.cmd("board") == host.cmd("board") == client.cmd("board"), 8)
    assert [x[1:3] for x in host.cmd("board")] == [[False, ""], [False, "gone"], [False, "new"]], host.cmd("board")
    for x in host.cmd("board"): host.cmd("unpin", x[0])


@sim
def rules_of_the_host_reach_the_clients(host, client, third):
    for on in ("False", "True"):
        host.cmd("set", "Plugin.CfgPvp.Value", on)
        until(f"pvp {on} for the clients", lambda: all(str(g.cmd("get", "Rules.Pvp")) == on for g in (client, third)), 6)


@sim
def who_joins_late_finds_the_doors_as_they_are(host, client, third):
    third.cmd("leave")
    until("the host sees them go", lambda: pids(host) == [1], 5)
    host.cmd("dooropen", 3, 1); host.cmd("doorlock", 4, 1)
    third.cmd("menu")
    sim_join(host, third)
    until("door 3 is open, door 4 locked", lambda: third.cmd("door", 3)["ajar"] == 1 and third.cmd("door", 4)["locked"], 5)
    host.cmd("dooropen", 3, 0); host.cmd("doorlock", 4, 0)


@sim
def who_leaves_is_gone_for_everybody(host, client, third):
    """Several times: a position that arrives after the news that somebody left must not bring them back."""
    for n in range(8):
        third.cmd("leave")
        until("the host sees them go", lambda: pids(host) == [1], 5); time.sleep(0.5)
        left = pids(client)
        third.cmd("client", NET_PORT, PASSWORD)
        sim_wait(third, "back in the game", lambda s: s["helloOk"] and s["peers"] == 1)
        assert left == [0], f"time {n + 1}: the third player left, the client still has the players {left}"
        until("all are together again", lambda: pids(client) == [0, 2], 5)


@sim
def a_full_server_and_a_wrong_password_keep_people_out(host, client, third):
    third.cmd("leave")
    until("the host sees them go", lambda: pids(host) == [1], 5)
    for what, value, password, why in (("a wrong password", 4, "wrong", "REJECTED"), ("a full server", 2, PASSWORD, "REJECTED")):
        host.cmd("set", "Plugin.CfgMaxPlayers.Value", value)
        third.cmd("client", NET_PORT, password)  # straight into the game, they still have the city
        sim_wait(third, f"turned away because of {what}", lambda s: why in third.cmd("get", "Net.StatusLine()"))
        assert pids(host) == [1], f"{what} did not keep the third player out"
        third.cmd("leave")
    host.cmd("set", "Plugin.CfgMaxPlayers.Value", 4)
    third.cmd("menu")
    sim_join(host, third)


def autosaves(g):
    folder = g.dir / "Save" if (g.dir / "Save").exists() else DATA / "Save"
    return {f.name: f.stat().st_mtime_ns for f in folder.glob("Autosave*.sod*") if not f.name.endswith((".json", ".bak"))}


def autosave(g):
    """The minutes are over: waits for the save and returns its name."""
    old = autosaves(g)
    g.cmd("set", "Net.autoPlayed", 1e6)
    until("the game is saved", lambda: autosaves(g) != old and not g.cmd("get", "Net.SaveBusy"), 60)
    return max(autosaves(g).items(), key=lambda x: x[1])[0]


@sim
def autosaves_replace_the_oldest_and_spare_other_saves(host, client, third):
    folder = host.dir / "Save"; mine = [folder / "sim.sodb", folder / "Autosave Simulated city mine.sodb", folder / "Autosave Simulated city 2.sodb"]
    for f in mine[1:]: f.write_bytes(b"saved by hand")
    before = [f.read_bytes() for f in mine]
    def ours(): return sorted((n for n in autosaves(host) if folder / n not in mine), key=lambda n: autosaves(host)[n])
    for g in (host, client): g.cmd("set", "Plugin.CfgAutosave.Value", True)
    host.cmd("set", "Plugin.CfgAutosaveKeep.Value", 2)
    try:
        names = [autosave(host) for _ in range(3)]
        assert len(set(names)) == 3 and ours() == names[1:], f"made {names}, there are {ours()}"
        assert host.cmd("get", "Net.autoPlayed") < 10, "the count did not start again"
        host.cmd("set", "Plugin.CfgAutosaveOverride.Value", True)
        for _ in range(2):
            autosave(host); time.sleep(0.2)
            assert ours() == ["Autosave Simulated city.sodb"], ours()
        left = sorted(f.name for f in folder.glob("Autosave*.json*"))
        assert [x for x in left if not x.endswith(".bak")] == ["Autosave Simulated city.sodcoop.json"], f"player data without a save, or a save without it: {left}"
        assert [f.read_bytes() for f in mine] == before, "a save of the player was touched"
        host.cmd("set", "Net.autoPlayed", 297)
        until("the host is told", lambda: "Saving the game" in host_log(host), 3)
        assert not host.cmd("get", "Net.SaveBusy"), "saved before the time was over"
        client.cmd("set", "Net.autoPlayed", 1e6); time.sleep(1)
        assert not autosaves(client), "a joined player saved the host's world"
        assert "The host saved the game" in host_log(client), "the others are not told"
    finally:
        for g in (host, client): g.cmd("set", "Plugin.CfgAutosave.Value", False)
        host.cmd("set", "Plugin.CfgAutosaveOverride.Value", False)
        for f in mine[1:]: f.unlink()


def host_log(g): return (g.dir / "BepInEx/LogOutput.log").read_text(encoding="utf-8", errors="replace")


@sim
def an_autosave_waits_for_a_good_moment(host, client, third):
    host.cmd("set", "Plugin.CfgAutosave.Value", True)
    try:
        for field, bad, good in (("Fake.canSave", False, True), ("Player.Instance.playerKOInProgress", True, False), ("MainMenuController.Instance.mainMenuActive", True, False)):
            old = autosaves(host)
            host.cmd("set", field, bad); host.cmd("set", "Net.autoPlayed", 1e6); host.cmd("skip", 3); time.sleep(0.5)
            assert autosaves(host) == old, f"saved although {field} = {bad}"
            host.cmd("set", field, good); host.cmd("skip", 3)
            until(f"saved when {field} = {good}", lambda: autosaves(host) != old and not host.cmd("get", "Net.SaveBusy"), 8)
        # somebody asks for the world while a save is being written: they get it when that is done
        third.cmd("leave"); until("the host sees them go", lambda: pids(host) == [1], 5); third.cmd("menu")
        host.cmd("set", "Net.autoPlayed", 1e6); until("a save is being written", lambda: host.cmd("get", "Net.SaveBusy"), 3)
        sim_join(host, third)
        until("all are together again", lambda: pids(client) == [0, 2], 5)
        # and the other way round
        third.cmd("leave"); until("the host sees them go", lambda: pids(host) == [1], 5); third.cmd("menu")
        third.cmd("join", NET_PORT, PASSWORD); until("the host prepares the world", lambda: host.cmd("get", "Net.sendStage") == 1, 5)
        host.cmd("set", "Net.autoPlayed", 1e6); time.sleep(0.5)
        assert host.cmd("get", "Net.sendStage") == 1 and not host.cmd("get", "Net.SaveBusy"), "saved while a player was being sent the world"
        third.cmd("leave"); third.cmd("menu"); until("the host gave up on them", lambda: host.cmd("get", "Net.sendStage") == 0, 5)
        until("saved then", lambda: host.cmd("skip", 2) or host.cmd("get", "Net.SaveBusy"), 5)
        sim_join(host, third)
    finally: host.cmd("set", "Plugin.CfgAutosave.Value", False)


@coop("join")
def an_autosave_can_be_played_on(host, client):
    """The game's own loading with a save made by the mod, and what the save costs."""
    host.cmd("set", "Plugin.CfgAutosave.Value", True)
    try:
        host.cmd("money", 777); client.cmd("money", 4321)
        name = autosave(host)
        say("    " + [x for x in host_log(host).splitlines() if "[AUTOSAVE]" in x and "written" in x][-1].split("] ", 1)[1])
    finally: host.cmd("set", "Plugin.CfgAutosave.Value", False)
    time.sleep(8); host.cmd("money", 1); client.cmd("money", 2)
    for g in (client, host): g.cmd("leave"); g.cmd("menu")
    for g in (client, host): g.wait("main menu", lambda s: s["menu"], 30)
    time.sleep(3)
    host.cmd("host", name, NET_PORT, PASSWORD)
    host.wait("city loaded and server started", in_city, 180)
    host.cmd("resume")
    join(host, client)
    until("both have the money of the save", lambda: [g.cmd("money") for g in (host, client)] == [777, 4321], 30)


@sim
def an_autosave_brings_the_players_back(host, client, third):
    """Saves, goes on, loads the autosave: the money of then. Loads a save from before that has no profiles: they start over, but what they had is kept."""
    def load(name):
        for g in (third, client, host): g.cmd("leave"); g.cmd("menu")
        for g in (third, client, host): g.wait("main menu", lambda s: s["menu"], 10)
        host.cmd("host", name, NET_PORT, PASSWORD)
        sim_wait(host, "city loaded and server started", in_city)
        for g in (client, third): sim_join(host, g)
    def money(): return sorted(p["money"] for p in host.cmd("profiles").values())
    def earned(n):
        client.cmd("money", n)
        def there(): client.cmd("skip", 1); host.cmd("skip", 1); return n in money()
        until(f"the host has the client's {n}", there, 20)
    host.cmd("set", "Plugin.CfgAutosave.Value", True)
    try:
        earned(1000); name = autosave(host)
        client.cmd("money", 1500); name = autosave(host)  # not sent yet: the save itself asks for it
        snap = host.dir / "Save" / (name.rsplit(".", 1)[0] + ".sodcoop.json")
        until("the money of this moment is in the save", lambda: 1500 in [p["money"] for p in json.loads(snap.read_text(encoding="utf-8")).values()], 5)
        host.cmd("set", "Plugin.CfgAutosave.Value", False)
        host.cmd("skip", 7); earned(9000)  # what arrives within six seconds still goes into the save
        load(name)
        assert 1500 in money() and 9000 not in money(), f"the host loaded {name} with {money()}"
        until("the client has the money of the save", lambda: client.cmd("skip", 1) or client.cmd("money") == 1500, 20)
        earned(7000)
        until("written to the city's profiles", lambda: host.cmd("skip", 5) or any('"money":7000' in f.read_text(encoding="utf-8").replace(" ", "") for f in (host.dir / "Save").glob("SodCoop_profiles_*.json")), 10)
        old = time.time() - 3600; os.utime(host.dir / "Save/sim.sodb", (old, old))
        load("sim.sodb")
        kept = list((host.dir / "Save").glob("SodCoop_profiles_*.before-rollback.json"))
        assert 7000 not in money(), money()
        assert len(kept) == 1 and "7000" in kept[0].read_text(encoding="utf-8"), f"the newer profiles are gone: {kept}"
        host.cmd("set", "Plugin.CfgAutosave.Value", True); time.sleep(0.3)
        assert host.cmd("get", "Net.autoPlayed") >= 240, "a save without profiles should be followed by an autosave within a minute"
    finally: host.cmd("set", "Plugin.CfgAutosave.Value", False)


# ------------------------------------------------ running them

def fresh_start(games, start):
    """What one test leaves behind (an alarm, a knocked out player) must not decide the next one."""
    for g in games.values():
        until(f"{g.name} is on its feet", lambda: g.cmd("reset"), 90)
        def back():  # not "tp": the game ignores it at times, and the neighbouring rooms are a hospital and a police office
            g.cmd("stand", *start[g.name]); time.sleep(0.5)
            pos = g.state()["pos"]; ok = dist(pos, start[g.name]) < 3
            if not ok: say(f"  {g.name} should be at {start[g.name]}, is at {pos}")
            return ok
        until(f"{g.name} is back at the start", back, 20)
        g.cmd("reset")


def run(what, only, running):
    tests, mode = pick(what, only)
    if not tests: raise SystemExit("no such test")
    results, games = [], {}
    try:
        try:
            if running:
                games = attach()
                if ("third" in games) != (mode == "sim"): raise GameError("other games are running: simulated players take 'sim --running', real ones 'test ... --running'")
                swap(games)
            else: games = start_sim() if mode == "sim" else start(mode)
        except GameError as e: results.append(("FAIL", "start", str(e))); say(f"FAIL  start\n      {e}")
        else:
            start_pos = {g.name: g.state()["pos"] for g in games.values()}
            for t in tests:
                began = time.time()
                try:
                    if t in COOP and mode != "sim": fresh_start(games, start_pos)
                    t(**(games if mode != "sim" else {n: games[n] for n in t.__code__.co_varnames[:t.__code__.co_argcount]})); r = ("PASS", t.__name__, "")
                except Skip as e: r = ("SKIP", t.__name__, str(e))
                except AssertionError as e: r = ("FAIL", t.__name__, str(e) or traceback.format_exc().splitlines()[-2].strip())
                except (GameError, OSError) as e: r = ("FAIL", t.__name__, f"{type(e).__name__}: {e}")
                results.append(r)
                say(f"{r[0]}  {r[1]}  ({time.time() - began:.0f} s)" + (f"\n      {r[2]}" if r[2] else ""))
                if r[0] == "FAIL":
                    for g in games.values():
                        try: say("      picture:", g.shot("fail_" + t.__name__))
                        except (GameError, OSError): pass
    finally:
        games = games or attach()
        if not running: down()
    new = check_logs(games.values())
    n = {k: sum(r[0] == k for r in results) for k in ("PASS", "FAIL", "SKIP")}
    say(f"\n{n['PASS']} passed, {n['FAIL']} failed, {n['SKIP']} skipped, {len(new)} new kinds of problems in the logs")
    return 1 if n["FAIL"] or not n["PASS"] else 0
