using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace SodCoop
{
    // The host owns the state of the city. It keeps walking through all items, doors, rooms and places, and tells the
    // clients what changed, whoever changed it: a citizen, the game or a player. Everything that changed since the world
    // was loaded is kept and sent to a player who joins, so nothing is lost between the save and the first message.
    // A client reports only the items its own player has just used; the host applies that and tells everyone.
    internal static partial class Net
    {
        const byte MsgWorld = 48;
        const byte WItems = 1, WGone = 2, WDoors = 3, WRooms = 4, WPlaces = 5, WDeny = 6, WStates = 7, WWant = 8, WAlarms = 9, WPolice = 10;
        const byte FlLocked = 16, FlTaken = 32, FlCarried = 64;                  // flags 1..8 are the four switches
        const byte FlNewPrints = 128;                                           // only in "seen", never sent
        const byte MorePose = 1, MoreState = 2, MoreHolder = 4, MorePrints = 8;
        const int WorldBatch = 40;

        struct ItemSeen { public byte flags; public float val; public int holder; public short x, y, z; public int pass; }

        static readonly Dictionary<int, ItemSeen> seen = PerSave.New<Dictionary<int, ItemSeen>>(); // raw item id -> what was last looked at
        static readonly HashSet<int> dirtyItems = PerSave.New<HashSet<int>>();
        static readonly HashSet<int> goneItems = PerSave.New<HashSet<int>>();
        static readonly List<Interactable> changed = PerSave.New<List<Interactable>>();
        static int scanPos, scanPass, worldSent, worldApplied;
        static bool scanReady, worldErrLogged;
        static float worldLogAt;

        static int oId, oSw0, oSw1, oSw2, oSw3, oLocked, oRem, oVal, oInv, oPos, oHumanId;

        static int Off<T>(string field) { return (int)IL2CPP.il2cpp_field_get_offset(IL2CPP.GetIl2CppField(Il2CppClassPointerStore<T>.NativeClassPtr, field)); }

        /// <summary>Another save or a new city starts loading: nothing of the old one may be used or sent any more.</summary>
        internal static void OnWorldLoading()
        {
            worldGen++;
            PerSave.Clear();
            ClearTraces();
            scanPos = 0; scanPass = 0; scanReady = false;
            slowKeys = null; idCache = null; npcById = null; elevById = null; secDoorsCache = null; alarmAddrCache = null;
        }

        // ---------------------------------------------------------------- host: look for changes

        static void WorldTick()
        {
            float now = Time.realtimeSinceStartup;
            if (IsHost)
            {
                if (CityData.Instance == null) return;
                ScanItems();
                if (Plugin.CfgDoorSync.Value) ScanSlow();
            }
            else { TouchTick(now); WorldApplyTick(now); AlarmModeTick(now); HostDoorsTick(now); }
            if (now > worldLogAt)
            {
                worldLogAt = now + 60f;
                if (worldSent + worldApplied > 0) Plugin.Dbg($"[WORLD] last minute: sent {worldSent}, applied {worldApplied}, waiting {worldQueue.Count}; changed since loading: {dirtyItems.Count} items, {goneItems.Count} gone");
                worldSent = 0; worldApplied = 0;
            }
        }

        // How much to look at this frame: n at 60 fps, more when frames are slow, so that a change is noticed equally soon on a slow PC.
        static int Share(int n) { return Mathf.CeilToInt(n * Mathf.Clamp(Time.unscaledDeltaTime * 60f, 1f, 8f)); }

        // 60 000 items: plain memory reads, a wrapper object per item would cost a hundred times more.
        static void ScanItems()
        {
            FindOffsets();
            var dir = CityData.Instance.interactableDirectory;
            if (dir == null || dir.Count == 0) return;
            int count = dir.Count;
            IntPtr items = dir._items.Pointer, me = Player.Instance.Pointer;
            for (int budget = scanReady ? Share(1500) : count; budget > 0 && scanPos < count; budget--, scanPos++)
            {
                IntPtr p = Marshal.ReadIntPtr(items, 0x20 + scanPos * IntPtr.Size);
                if (p == IntPtr.Zero) continue;
                int id = Marshal.ReadInt32(p, oId);
                IntPtr inv = Marshal.ReadIntPtr(p, oInv);
                var s = new ItemSeen { pass = scanPass, flags = FlagsAt(p), val = BitConverter.Int32BitsToSingle(Marshal.ReadInt32(p, oVal)) };
                if (inv == me) s.flags |= FlCarried;
                else if (inv != IntPtr.Zero) s.holder = Marshal.ReadInt32(inv, oHumanId);
                if (takenBy.Count > 0 && takenBy.ContainsKey(id)) s.flags |= FlCarried;
                s.x = Snap(p, 0); s.y = Snap(p, 4); s.z = Snap(p, 8);

                ItemSeen old;
                if (seen.TryGetValue(id, out old))
                {
                    bool held = s.holder != 0 || (s.flags & FlCarried) != 0;
                    bool same = old.flags == s.flags && old.holder == s.holder && (held || (old.x == s.x && old.y == s.y && old.z == s.z && Mathf.Abs(old.val - s.val) < 0.01f));
                    if (same || (moving.Count > 0 && moving.ContainsKey(id))) { old.pass = scanPass; seen[id] = old; continue; }
                }
                seen[id] = s;
                if (scanReady) { dirtyItems.Add(id); changed.Add(dir[scanPos]); }
            }
            if (scanPos < count) { if (changed.Count >= WorldBatch) FlushItems(); return; }

            // A whole pass is done. The list shifts while it is being walked, so one missed look does not mean the item is gone.
            if (scanReady)
            {
                List<int> gone = null;
                foreach (var kv in seen) if (kv.Value.pass < scanPass - 2) (gone ?? (gone = new List<int>())).Add(kv.Key);
                if (gone != null) ItemsGone(gone);
            }
            else Plugin.L.LogInfo($"[WORLD] watching {seen.Count} items for changes");
            FlushItems();
            scanReady = true; scanPos = 0; scanPass++;
        }

        static void FindOffsets()
        {
            if (oId != 0) return;
            oSw0 = Off<Interactable>("sw0"); oSw1 = Off<Interactable>("sw1"); oSw2 = Off<Interactable>("sw2"); oSw3 = Off<Interactable>("sw3");
            oLocked = Off<Interactable>("locked"); oRem = Off<Interactable>("rem"); oVal = Off<Interactable>("val"); oInv = Off<Interactable>("inInventory");
            oPos = Off<Interactable>("wPos"); oHumanId = Off<Human>("humanID"); oId = Off<Interactable>("id");
        }

        static byte FlagsAt(IntPtr p)
        {
            return (byte)(Marshal.ReadByte(p, oSw0) | Marshal.ReadByte(p, oSw1) << 1 | Marshal.ReadByte(p, oSw2) << 2 | Marshal.ReadByte(p, oSw3) << 3
                | Marshal.ReadByte(p, oLocked) << 4 | Marshal.ReadByte(p, oRem) << 5);
        }

        static short Snap(IntPtr p, int at) { return (short)Mathf.RoundToInt(BitConverter.Int32BitsToSingle(Marshal.ReadInt32(p, oPos + at)) * 16f); }

        static void ItemsGone(List<int> ids)
        {
            var w = new NetDataWriter(); w.Put(MsgWorld); w.Put(WGone); w.Put(ids.Count);
            foreach (int id in ids)
            {
                seen.Remove(id); dirtyItems.Remove(id); takenBy.Remove(id);
                int g = HostGid(id);
                goneItems.Add(g); gidOf.Remove(id); idMap.Remove(g);
                w.Put(g);
            }
            SendWorld(w, null);
        }

        static void SendWorld(NetDataWriter w, NetPeer to)
        {
            if (to != null) SendMsg(w, to); else SendMsg(w);
        }

        static void FlushItems()
        {
            if (changed.Count == 0) return;
            if (players.Count > 0) SendItems(changed, null);
            changed.Clear();
        }

        static void SendItems(List<Interactable> list, NetPeer to)
        {
            for (int from = 0; from < list.Count; from += WorldBatch)
            {
                int n = Math.Min(WorldBatch, list.Count - from);
                var w = new NetDataWriter(); w.Put(MsgWorld); w.Put(WItems); w.Put(n);
                for (int i = 0; i < n; i++) PutItem(w, list[from + i], true);
                worldSent += n;
                SendWorld(w, to);
            }
        }

        static byte FlagsOf(Interactable it)
        {
            return (byte)((it.sw0 ? 1 : 0) | (it.sw1 ? 2 : 0) | (it.sw2 ? 4 : 0) | (it.sw3 ? 8 : 0) | (it.locked ? FlLocked : 0) | (it.rem ? FlTaken : 0));
        }

        static void PutItem(NetDataWriter w, Interactable it, bool fromHost)
        {
            byte flags = FlagsOf(it), more = 0; int holder = 0;
            if (fromHost)
            {
                var h = it.inInventory;
                if (takenBy.ContainsKey(it.id) || (h != null && (h.isPlayer || IsPuppetId(h.humanID)))) flags |= FlCarried;
                else if (h != null) { holder = h.humanID; more |= MoreHolder; }
                else more |= MorePose;
                if (it.id >= RuntimeIdStart) more |= MoreState;
                more |= MorePrints;
            }
            w.Put(GidOf(it)); w.Put(NameHash(PresetNameOf(it))); w.Put(flags); w.Put(it.val); w.Put(more);
            if ((more & MoreHolder) != 0) w.Put(holder);
            if ((more & MorePose) != 0) { Vector3 p = it.wPos, e = it.wEuler; w.Put(p.x); w.Put(p.y); w.Put(p.z); w.Put(e.x); w.Put(e.y); w.Put(e.z); }
            if ((more & MoreState) != 0) { w.Put(PresetNameOf(it)); WriteState(w, it); w.Put(it.belongsTo != null ? it.belongsTo.humanID : 0); }
            if ((more & MorePrints) != 0) PutPrints(w, it);
        }

        sealed class ItemRec
        {
            public int id, hash, holder, owner; public byte flags, more; public float val, at; public Vector3 pos, euler; public string preset; public ItemState st; public bool gone; public List<Interactable.DynamicFingerprint> prints;
        }

        static ItemRec GetItem(NetDataReader r)
        {
            var x = new ItemRec { id = r.GetInt(), hash = r.GetInt(), flags = r.GetByte(), val = r.GetFloat(), more = r.GetByte() };
            if ((x.more & MoreHolder) != 0) x.holder = r.GetInt();
            if ((x.more & MorePose) != 0) { x.pos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat()); x.euler = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat()); }
            if ((x.more & MoreState) != 0) { x.preset = r.GetString(); x.st = ReadState(r); x.owner = r.GetInt(); }
            if ((x.more & MorePrints) != 0) x.prints = GetPrints(r);
            return x;
        }

        // ---------------------------------------------------------------- applying

        static readonly Queue<ItemRec> worldQueue = PerSave.New<Queue<ItemRec>>();

        static void OnWorldMsg(NetDataReader r, RP from)
        {
            byte kind = r.GetByte();
            if (IsHost)
            {
                if (from == null) return;
                if (kind == WWant)
                {
                    var ids = new List<Interactable>(); for (int n = r.GetInt(); n > 0; n--) { var it = ResolveIdRaw(r.GetInt()); if (it != null) ids.Add(it); }
                    SendItems(ids, from.peer);
                    return;
                }
                if (kind == WStates) { SendStates(from.peer); return; } // a client wants to compare
                if (kind == WAlarms) { for (int n = r.GetInt(); n > 0; n--) { int key = r.GetInt(); SetAlarmMode(key, r.GetInt()); } return; }
                if (kind == WPolice)
                {
                    int i = r.GetInt(); bool force = r.GetBool(); var dir = CityData.Instance.gameLocationDirectory;
                    if (i < 0 || i >= dir.Count) return;
                    Plugin.L.LogInfo($"[CRIME] player {from.pid} called the police to {dir[i].name}");
                    GameplayController.Instance.CallEnforcers(dir[i], force, false, 0f);
                    return;
                }
                if (kind != WItems) return;
                for (int n = r.GetInt(); n > 0; n--) { var x = GetItem(r); x.more = 0; ApplyItem(x, true); }
                return;
            }
            if (kind == WDeny) { GiveBack(r.GetInt()); return; }
            if (kind == WStates) { OnStates(r); return; }
            int cnt = r.GetInt();
            for (int i = 0; i < cnt; i++)
            {
                if (kind == WItems) worldQueue.Enqueue(GetItem(r));
                else if (kind == WGone) worldQueue.Enqueue(new ItemRec { id = r.GetInt(), gone = true });
                else
                {
                    int key = r.GetInt(), val = r.GetInt();
                    try { ApplySlow(kind, key, val); } catch (Exception e) { Plugin.L.LogWarning($"[WORLD] kind {kind}, number {key}, value {val}: {e.Message}"); }
                }
            }
        }

        static void WorldApplyTick(float now)
        {
            double until = Time.realtimeSinceStartupAsDouble + 0.003;
            for (int left = worldQueue.Count; left > 0 && Time.realtimeSinceStartupAsDouble < until; left--)
            {
                var x = worldQueue.Dequeue();
                if (x.at > now) { worldQueue.Enqueue(x); continue; }
                try
                {
                    var it = ResolveIdRaw(x.id);
                    Touch t;
                    if (it != null && touched.TryGetValue(it.id, out t) && now < t.changedAt + 1f) { x.at = now + 1f; worldQueue.Enqueue(x); continue; } // my own use is on its way to the host
                    if (x.gone) ItemGone(x.id, it); else ApplyItem(x, false);
                    worldApplied++;
                }
                catch (Exception e) { Plugin.L.LogWarning($"[WORLD] item {x.id} '{x.preset}': {e.Message}"); }
            }
        }

        static bool IsMine(Interactable it) { var h = it.inInventory; return h != null && h.isPlayer; }

        static void ItemGone(int id, Interactable it)
        {
            hiddenItems.Remove(id);
            if (it == null || IsMine(it)) return;
            idMap.Remove(id); sharedLocal.Remove(it.id);
            applyingRemote = true;
            try { it.SafeDelete(false); } finally { applyingRemote = false; }
        }

        // fromClient: the player used the item, only its state counts. Otherwise it is the host's full word.
        static void ApplyItem(ItemRec x, bool fromClient)
        {
            var it = ResolveIdRaw(x.id);
            if (it == null)
            {
                if (fromClient || x.preset == null || (x.more & (MorePose | MoreHolder)) == 0 || (x.flags & (FlTaken | FlCarried)) != 0) return;
                // A job's note or item: the job sync (ImportJob) loads it on its furniture with its job; made here it would be empty, loose, and the job would reuse it.
                if ((x.more & MorePose) != 0 && x.st != null && Plugin.CfgJobSync.Value && x.st.pv.Exists(p => p.type == (int)Interactable.PassedVarType.jobID)) return;
                if ((x.more & MoreHolder) != 0) { var by = CitizenById(x.holder); if (by == null) return; x.pos = by.transform.position; } // a citizen got it during play
                var pr = FindPreset(x.preset);
                if (pr == null) { Plugin.L.LogWarning($"[WORLD] unknown item type '{x.preset}', item {x.id} not created"); return; }
                applyingRemote = true;
                try { it = InteractableCreator.Instance.CreateWorldInteractable(pr, CitizenById(x.owner), null, null, x.pos, x.euler, null, null, ""); } finally { applyingRemote = false; }
                if (it == null) return;
                idMap[x.id] = it; gidOf[it.id] = x.id; sharedLocal.Add(it.id);
                ApplyState(it, x.st);
            }
            else if (NameHash(PresetNameOf(it)) != x.hash) { Plugin.L.LogWarning($"[WORLD] item {x.id} is '{PresetNameOf(it)}' here and something else there ({x.preset}): ignored"); return; }
            if (x.prints != null && !fromClient) ApplyPrints(it, x.prints);
            if (rewardLocal.Contains(it.id) || (IsMine(it) && !fromClient)) return;

            bool doorWas = applyingDoor, remoteWas = applyingRemote;
            applyingDoor = true; applyingRemote = true;
            try
            {
                string name = PresetNameOf(it);
                // telephones: the switches are the call itself (ringing, picked up), which only the game where the call is knows about
                if (!name.Contains("Telephone") && !name.Contains("Payphone") && !IsSecuritySwitch(it))
                    for (int i = 0; i < 4; i++)
                    {
                        bool want = (x.flags & 1 << i) != 0;
                        if (SwGet(it, i) == want) continue;
                        if (i == 0) it.SetSwitchState(want, null, false, true, true);
                        else if (i == 1) it.SetCustomState1(want, null, false, true, true);
                        else if (i == 2) it.SetCustomState2(want, null, false, true, true);
                        else it.SetCustomState3(want, null, false, true, true);
                    }
                if (it.locked != ((x.flags & FlLocked) != 0)) it.SetLockedState((x.flags & FlLocked) != 0, null, false, true);
                if (Mathf.Abs(it.val - x.val) > 0.01f) it.SetValue(x.val);
                if ((x.flags & FlTaken) != 0 && !it.rem) it.RemoveFromPlacement();
                else if ((x.flags & FlTaken) == 0 && it.rem) { it.rem = false; it.SpawnCheck(); }
                if (x.more == 0) return; // only the state is known

                var holder = it.inInventory;
                int have = holder != null ? holder.humanID : 0;
                if ((x.flags & FlCarried) != 0) { TakeOut(it, holder); Hide(x.id, it); return; }
                Unhide(x.id, it);
                if ((x.more & MoreHolder) != 0)
                {
                    if (have == x.holder) return;
                    var h = CitizenById(x.holder);
                    if (h != null) it.SetInInventory(h); else Hide(x.id, it);
                }
                else if ((x.more & MorePose) != 0 && !moving.ContainsKey(it.id) && !robjs.ContainsKey(x.id)) // what moves right now is told with its end
                {
                    TakeOut(it, holder);
                    if ((it.wPos - x.pos).sqrMagnitude > 0.01f) MoveTo(it, x.pos, x.euler);
                }
            }
            finally { applyingDoor = doorWas; applyingRemote = remoteWas; }
        }

        static Citizen CitizenById(int id)
        {
            Citizen c;
            if (id == 0) return null;
            if (npcById == null || npcById.Count == 0) BuildNpcMap();
            return npcById.TryGetValue(id, out c) ? c : null;
        }

        static void TakeOut(Interactable it, Human holder)
        {
            if (holder != null && !holder.isPlayer) it.SetAsNotInventory(holder.currentNode);
        }

        static GameObject ObjectOf(Interactable it)
        {
            var go = it.spawnedObject;
            return go == null && it.controller != null ? it.controller.gameObject : go;
        }

        static void Hide(int gid, Interactable it)
        {
            var go = ObjectOf(it);
            if (go != null) go.SetActive(false);
            hiddenItems[gid] = go; // not in the scene yet: HiddenTick hides it when it appears
        }

        static void Unhide(int gid, Interactable it)
        {
            if (!hiddenItems.Remove(gid)) return;
            var go = it != null ? ObjectOf(it) : null;
            if (go != null && !go.activeSelf) go.SetActive(true);
        }

        static void MoveTo(Interactable it, Vector3 pos, Vector3 euler)
        {
            if (!moving.ContainsKey(it.id)) StopPhysics(it);
            it.MoveInteractable(pos, euler, false);
            var go = ObjectOf(it);
            if (go == null) return;
            if (!go.activeSelf) go.SetActive(true);
            var tr = it.controller != null ? RootOf(it.controller) : go.transform;
            tr.position = pos; tr.eulerAngles = euler;
        }

        // ---------------------------------------------------------------- two players and one item

        static readonly Dictionary<int, int> takenBy = PerSave.New<Dictionary<int, int>>(); // host: raw item id -> number of the client who carries it, -1 = broken

        // The game keeps no mark on a broken item, its object is just gone. For everybody else it counts as taken by nobody.
        static void NoteBroken(Interactable it) { if (IsHost && it != null) takenBy[it.id] = -1; }

        // Host: a client picked the item up. False = somebody else already has it, the client has to give it back.
        static bool ClaimItem(RP who, int gid, string preset)
        {
            var it = ResolveIdRaw(gid);
            if (it == null || PresetNameOf(it) != preset) return true;
            int other;
            if (IsMine(it) || (takenBy.TryGetValue(it.id, out other) && other != who.pid))
            {
                var w = new NetDataWriter(); w.Put(MsgWorld); w.Put(WDeny); w.Put(gid); SendMsg(w, who.peer);
                Plugin.L.LogInfo($"[ITEM] player {who.pid} picked up '{preset}' {gid}, but it is already taken: told them to give it back");
                return false;
            }
            TakeOut(it, it.inInventory);
            takenBy[it.id] = who.pid;
            return true;
        }

        static void GiveBack(int gid)
        {
            var it = ResolveIdRaw(gid);
            if (it == null || !IsMine(it)) return;
            var fp = FirstPersonItemController.Instance;
            applyingRemote = true;
            try
            {
                for (int i = 0; i < fp.slots.Count; i++)
                {
                    var sl = fp.slots[i]; var x = sl != null ? sl.GetInteractable() : null;
                    if (x != null && x.Pointer == it.Pointer) { fp.EmptySlot(sl, false, false, false, false); break; }
                }
            }
            finally { applyingRemote = false; }
            Hide(gid, it);
            StatusController.Instance.RemoveFineRecord(null, it, StatusController.CrimeType.theft, false, false); // no thing, no theft
            Toast("Another player took it first.");
            Plugin.L.LogInfo($"[ITEM] gave back '{PresetNameOf(it)}' {gid}: another player took it first");
        }

        // ---------------------------------------------------------------- client: what my player uses

        sealed class Touch { public Interactable it; public byte flags; public float val, until, changedAt = -10f; }
        static readonly Dictionary<int, Touch> touched = PerSave.New<Dictionary<int, Touch>>();

        internal static void NoteTouched(Interactable it, Actor who)
        {
            if (IsHost || it == null || manager == null || serverPeer == null || !helloOkFlag || !IsPlayerActor(who)) return;
            Touch t;
            if (!touched.TryGetValue(it.id, out t)) touched[it.id] = t = new Touch { it = it, flags = FlagsOf(it), val = it.val };
            t.until = Time.realtimeSinceStartup + 20f;
        }

        static void TouchTick(float now)
        {
            if (touched.Count == 0) return;
            List<int> done = null;
            foreach (var kv in touched)
            {
                var t = kv.Value;
                if (now > t.until) { (done ?? (done = new List<int>())).Add(kv.Key); continue; }
                byte f = FlagsOf(t.it); float v = t.it.val;
                if (f == t.flags && Mathf.Abs(v - t.val) < 0.01f) continue;
                Plugin.Dbg($"[WORLD] I used '{PresetNameOf(t.it)}' {GidOf(t.it)}: state {t.flags} -> {f}, value {t.val:0.##} -> {v:0.##}");
                t.flags = f; t.val = v; t.changedAt = now;
                if (serverPeer == null) continue;
                var w = new NetDataWriter(); w.Put(MsgWorld); w.Put(WItems); w.Put(1); PutItem(w, t.it, false);
                SendMsg(w, serverPeer);
            }
            if (done != null) foreach (int id in done) touched.Remove(id);
        }

        // ---------------------------------------------------------------- doors, rooms, places: few, so ordinary reads

        static List<(byte kind, int key, Il2CppSystem.Object obj)> slowKeys;
        static readonly Dictionary<(byte, int), int> slowSeen = PerSave.New<Dictionary<(byte, int), int>>();
        static readonly HashSet<(byte, int)> slowDirty = PerSave.New<HashSet<(byte, int)>>();
        static int slowPos;

        static void ScanSlow()
        {
            var cd = CityData.Instance;
            bool first = slowKeys == null;
            if (first)
            {
                slowKeys = new List<(byte, int, Il2CppSystem.Object)>(); slowPos = 0;
                foreach (var kv in cd.doorDictionary) if (kv.Value != null) slowKeys.Add((WDoors, kv.Key, kv.Value));
                foreach (var kv in cd.roomDictionary) if (kv.Value != null) slowKeys.Add((WRooms, kv.Key, kv.Value));
                for (int i = 0; i < cd.gameLocationDirectory.Count; i++) slowKeys.Add((WPlaces, i, cd.gameLocationDirectory[i]));
                foreach (var x in AlarmAddresses()) slowKeys.Add((WAlarms, x.key, x.a));
                foreach (var b in CityBuildings.Instance.buildingDirectory) if (b != null) slowKeys.Add((WAlarms, -1 - b.buildingID, b));
            }
            var diff = new List<(byte kind, int key, int val)>();
            for (int budget = first ? slowKeys.Count : Share(60); budget > 0 && slowKeys.Count > 0; budget--)
            {
                if (slowPos >= slowKeys.Count) slowPos = 0;
                var x = slowKeys[slowPos++];
                int v = SlowState(x.kind, x.obj), old;
                if (!slowSeen.TryGetValue((x.kind, x.key), out old)) { slowSeen[(x.kind, x.key)] = v; continue; }
                if (old == v) continue;
                slowSeen[(x.kind, x.key)] = v; slowDirty.Add((x.kind, x.key)); diff.Add((x.kind, x.key, v));
            }
            if (diff.Count > 0 && players.Count > 0) SendSlow(diff, null);
        }

        static void SendSlow(List<(byte kind, int key, int val)> diff, NetPeer to)
        {
            foreach (byte kind in new[] { WDoors, WRooms, WPlaces, WAlarms })
            {
                var part = diff.FindAll(d => d.kind == kind);
                if (part.Count == 0) continue;
                var w = new NetDataWriter(); w.Put(MsgWorld); w.Put(kind); w.Put(part.Count);
                foreach (var d in part) { w.Put(d.key); w.Put(d.val); }
                worldSent += part.Count;
                SendWorld(w, to);
            }
        }

        static int SlowState(byte kind, Il2CppSystem.Object o)
        {
            if (kind == WDoors) { var d = o.Cast<NewDoor>(); return (d.isLocked ? 1 : 0) | (d.isJammed ? 2 : 0) | (d.policeTapeSpawned ? 4 : 0) | (d.forbiddenForPublic ? 8 : 0) | AjarBits(d.ajar); }
            if (kind == WRooms) { var r = o.Cast<NewRoom>(); return (r.mainLightStatus ? 1 : 0) | (r.steamOn ? 2 : 0) | Mathf.RoundToInt(Mathf.Clamp01(r.gasLevel) * 10f) << 2; }
            if (kind == WAlarms) { var b = o.TryCast<NewBuilding>(); return (int)(b != null ? b.targetMode : o.Cast<NewAddress>().targetMode); }
            var g = o.Cast<NewGameLocation>();
            return (g.isCrimeScene ? 1 : 0) | (GameplayController.Instance.enforcerCalls.ContainsKey(g) ? 2 : 0);
        }

        // Client: the host's police are called there. Only that there is a call counts: "Explore Reported Crime Scene" is done the moment there is none.
        // Responding with nobody on the way, because a logged call makes this game send police of its own.
        internal static void SetPoliceCall(NewGameLocation g, bool on)
        {
            var calls = GameplayController.Instance.enforcerCalls;
            if (IsHost || g == null || calls.ContainsKey(g) == on) return;
            if (!on) { calls.Remove(g); Plugin.Dbg($"[CRIME] the police left {g.name}"); return; }
            var st = g.TryCast<StreetController>(); var ad = g.TryCast<NewAddress>();
            if (st == null && ad == null) return;
            calls[g] = new GameplayController.EnforcerCall { isStreet = st != null, id = st != null ? st.streetID : ad.id, state = GameplayController.EnforcerCallState.responding, response = new Il2CppSystem.Collections.Generic.List<int>(), guard = -1, logTime = SessionData.Instance.gameTime };
            Plugin.Dbg($"[CRIME] the host's police are on the way to {g.name}");
        }

        // Whom the security system goes for is a setting of the building or address (key: address, or -1 - building), the same for everyone.
        static void SetAlarmMode(int key, int mode)
        {
            NewAddress a; alarmModes[key] = mode;
            if (key < 0) { var b = BuildingById(-1 - key); if (b != null && (int)b.targetMode != mode) b.SetTargetMode((NewBuilding.AlarmTargetMode)mode, true); }
            else if (CityData.Instance.addressDictionary.TryGetValue(key, out a) && (int)a.targetMode != mode) a.SetTargetMode((NewBuilding.AlarmTargetMode)mode, true);
        }

        static readonly Dictionary<int, int> alarmModes = PerSave.New<Dictionary<int, int>>(); // client: what was last seen
        static float alarmModeAt;

        // Client: my player set another mode at a security computer.
        static void AlarmModeTick(float now)
        {
            if (now < alarmModeAt || !helloOkFlag || serverPeer == null) return;
            alarmModeAt = now + 1f;
            void Look(int key, int mode)
            {
                int old; bool known = alarmModes.TryGetValue(key, out old);
                alarmModes[key] = mode;
                if (!known || old == mode) return;
                var w = new NetDataWriter(); w.Put(MsgWorld); w.Put(WAlarms); w.Put(1); w.Put(key); w.Put(mode);
                SendMsg(w, serverPeer);
                Plugin.L.LogInfo($"[ALARM] I set the security of {(key < 0 ? "building " + (-1 - key) : "address " + key)} to {(NewBuilding.AlarmTargetMode)mode}");
            }
            foreach (var x in AlarmAddresses()) Look(x.key, (int)x.a.targetMode);
            foreach (var b in CityBuildings.Instance.buildingDirectory) if (b != null) Look(-1 - b.buildingID, (int)b.targetMode);
        }

        // Only the host's citizens think, so only the host's police can come.
        internal static bool ForwardPoliceCall(NewGameLocation place, bool forceCrimeScene)
        {
            if (IsHost || manager == null || serverPeer == null || !helloOkFlag || place == null) return false;
            var dir = CityData.Instance.gameLocationDirectory; int i = dir.IndexOf(place);
            if (i < 0) return false;
            var w = new NetDataWriter(); w.Put(MsgWorld); w.Put(WPolice); w.Put(i); w.Put(forceCrimeScene);
            SendMsg(w, serverPeer);
            Plugin.L.LogInfo($"[CRIME] police called to {place.name}: the host sends them");
            return true;
        }

        // Client: the doors as the host has them (bits of SlowState). My own game opens and locks some by itself, like those of a shop
        // at closing time, and the host sends a door only when it changes there: so what stays different here is put back.
        // Not at once: a citizen walking through opens the door in both games, here often before the host's message comes.
        static readonly Dictionary<int, (int v, float at)> hostDoors = PerSave.New<Dictionary<int, (int v, float at)>>();
        static readonly List<int> hostDoorKeys = PerSave.New<List<int>>();
        static readonly Dictionary<int, float> doorOffSince = PerSave.New<Dictionary<int, float>>();
        static int hostDoorPos;

        static int AjarBits(float ajar) { return ajar > 0.5f ? 16 : ajar < -0.5f ? 32 : 0; }

        static void NoteDoor(int key, int mask, int bits)
        {
            if (IsHost) return;
            (int v, float at) x; if (!hostDoors.TryGetValue(key, out x)) hostDoorKeys.Add(key);
            hostDoors[key] = ((x.v & ~mask) | bits, Time.realtimeSinceStartup);
        }

        static void HostDoorsTick(float now)
        {
            if (!helloOkFlag || doorSnap != null) return;
            for (int budget = Mathf.Min(Share(60), hostDoorKeys.Count); budget > 0; budget--)
            {
                if (hostDoorPos >= hostDoorKeys.Count) hostDoorPos = 0;
                int key = hostDoorKeys[hostDoorPos++]; var x = hostDoors[key];
                var d = DoorByKey(key); if (d == null) continue;
                int mine = SlowState(WDoors, d);
                if ((mine & 3) == (x.v & 3) && (mine & 48) != 0 == ((x.v & 48) != 0)) { doorOffSince.Remove(key); continue; }
                float since; if (!doorOffSince.TryGetValue(key, out since)) doorOffSince[key] = since = now;
                if (now < Mathf.Max(since, x.at) + 4f) continue;
                doorOffSince.Remove(key);
                Plugin.Dbg($"[DOOR] door {key} changed by itself on my side, put back: was {mine}, host {x.v} (1 locked, 2 jammed, 16 or 32 open)");
                ApplySlow(WDoors, key, (x.v & 51) | (mine & 12));
                hostDoors[key] = (x.v, now);
            }
        }

        static void ApplySlow(byte kind, int key, int v)
        {
            if (kind == WDoors)
            {
                NoteDoor(key, -1, v);
                var d = DoorByKey(key); if (d == null) return;
                // doors which fall shut by themselves come only this way, nobody closes them
                float ajar = (v & 16) != 0 ? 1f : (v & 32) != 0 ? -1f : 0f;
                if (Mathf.Abs(d.ajar) > 0.5f != (ajar != 0f)) ApplyDoorOpen(d, ajar, false);
                if (d.isLocked != ((v & 1) != 0)) ApplyDoorLock(d, (v & 1) != 0);
                if (d.isJammed != ((v & 2) != 0)) ApplyDoorJam(d, (v & 2) != 0, (v & 2) != 0);
                if (d.policeTapeSpawned != ((v & 4) != 0)) d.SetPoliceTape((v & 4) != 0);
                if (d.forbiddenForPublic != ((v & 8) != 0)) d.SetForbidden((v & 8) != 0);
            }
            else if (kind == WRooms)
            {
                var r = RoomById(key); if (r == null) return;
                if (r.mainLightStatus != ((v & 1) != 0)) ApplyRoomLights(key, (v & 1) != 0, false);
                if (r.steamOn != ((v & 2) != 0)) r.SetSteam((v & 2) != 0);
                float gas = (v >> 2) / 10f;
                if (Mathf.Abs(r.gasLevel - gas) > 0.06f) r.AddGas(gas - r.gasLevel);
            }
            else if (kind == WAlarms) SetAlarmMode(key, v);
            else
            {
                var dir = CityData.Instance.gameLocationDirectory;
                if (key >= dir.Count) return;
                bool scene = (v & 1) != 0;
                if (dir[key].isCrimeScene != scene) { dir[key].SetAsCrimeScene(scene); Plugin.L.LogInfo($"[WORLD] crime scene {(scene ? "opened" : "closed")}: {dir[key].name}"); }
                SetPoliceCall(dir[key], (v & 2) != 0);
            }
            worldApplied++;
        }

        // ---------------------------------------------------------------- a player joins

        // The game does not save every switch (televisions, chairs, cookers), so a loaded city starts with other ones.
        // Goes out as: flags -> numbers of the items which have them; every item not named has none.
        static void SendStates(NetPeer peer)
        {
            var groups = new Dictionary<byte, List<int>>();
            foreach (var kv in seen)
            {
                byte f = (byte)(kv.Value.flags & ~FlCarried);
                if (f == 0) continue;
                int g = HostGid(kv.Key);
                List<int> l; if (!groups.TryGetValue(f, out l)) groups[f] = l = new List<int>();
                l.Add(g);
            }
            var w = new NetDataWriter(); w.Put(MsgWorld); w.Put(WStates); w.Put(groups.Count);
            foreach (var kv in groups) { w.Put(kv.Key); w.Put(kv.Value.Count); foreach (int g in kv.Value) w.Put(g); }
            // loose things: litter is not saved at all, and some are lost or doubled by loading
            var loose = new List<int>();
            foreach (var kv in seen) if (kv.Key >= RuntimeIdStart) loose.Add(HostGid(kv.Key));
            w.Put(loose.Count); foreach (int g in loose) w.Put(g);
            SendWorld(w, peer);
        }

        static int HostGid(int id)
        {
            int g;
            return gidOf.TryGetValue(id, out g) ? g : id >= RuntimeIdStart && (id & SideMask) == 0 ? id | SideOf(0) : id;
        }

        static void OnStates(NetDataReader r)
        {
            var want = new Dictionary<int, byte>();
            for (int n = r.GetInt(); n > 0; n--) { byte f = r.GetByte(); for (int k = r.GetInt(); k > 0; k--) want[r.GetInt()] = f; }
            var loose = new HashSet<int>(); for (int n = r.GetInt(); n > 0; n--) loose.Add(r.GetInt());
            FindOffsets();
            var dir = CityData.Instance.interactableDirectory;
            IntPtr items = dir._items.Pointer; int fix = 0, extra = 0;
            bool only = compareOnly; compareOnly = false;
            var diff = new List<string>();
            for (int i = 0; i < dir.Count; i++)
            {
                IntPtr p = Marshal.ReadIntPtr(items, 0x20 + i * IntPtr.Size);
                if (p == IntPtr.Zero) continue;
                int id = Marshal.ReadInt32(p, oId);
                if (id >= RuntimeIdStart && !FromHostSave(id)) continue;
                int g = HostGid(id);
                if (id >= RuntimeIdStart && !loose.Remove(g) && (id & SideMask) == 0) 
                {
                    if (only) diff.Add($"{g} {PresetNameOf(dir[i])} is not there at the host"); else worldQueue.Enqueue(new ItemRec { id = g, gone = true });
                    extra++; continue;
                }
                byte f; want.TryGetValue(g, out f);
                if (f == FlagsAt(p)) continue;
                var it = dir[i];
                if (only) diff.Add($"{g} {PresetNameOf(it)} switches {FlagsAt(p)}, host {f}"); else worldQueue.Enqueue(new ItemRec { id = g, hash = NameHash(PresetNameOf(it)), flags = f, val = it.val }); fix++;
            }
            if (only)
            {
                foreach (int g in loose) diff.Add($"{g} is missing here");
                Plugin.L.LogInfo($"[DUMP] compared with the host: {diff.Count} things differ{(diff.Count > 40 ? ", the first 40" : "")}{string.Concat(diff.GetRange(0, Math.Min(40, diff.Count)).ConvertAll(x => "\n    " + x))}");
                return;
            }
            Plugin.L.LogInfo($"[WORLD] switches and locks of the host's city: {want.Count} set, {fix} were different here; loose items: {extra} too many, asking for {loose.Count} more");
            var w = new NetDataWriter(); w.Put(MsgWorld); w.Put(WWant); w.Put(loose.Count); foreach (int g in loose) w.Put(g);
            SendMsg(w, serverPeer);
        }

        static void SendWorldSnapshot(NetPeer peer)
        {
            if (!scanReady) return;
            SendStates(peer);
            var w = new NetDataWriter(); w.Put(MsgWorld); w.Put(WGone); w.Put(goneItems.Count); foreach (int g in goneItems) w.Put(g);
            SendWorld(w, peer);
            var items = new List<Interactable>();
            foreach (int id in dirtyItems) { var it = FindById(id); if (it != null) items.Add(it); }
            SendItems(items, peer);
            var all = new List<(byte, int, int)>(); foreach (var k in slowDirty) all.Add((k.Item1, k.Item2, slowSeen[k]));
            SendSlow(all, peer);
            Plugin.L.LogInfo($"[WORLD] told the new player what changed since the city was loaded: {dirtyItems.Count} items, {goneItems.Count} gone, {all.Count} doors, rooms and places");
        }
    }
}
