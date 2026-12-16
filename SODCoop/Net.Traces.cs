using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace SodCoop
{
    // What citizens leave behind: deaths, wounds, calls, purchases, mail, the newspaper, memories, footprints. Citizens think on the host
    // alone, so only the host's game writes these down. It tells the clients what is new. What a player leaves (human 1 in every game) stays
    // in that player's game. Prints on items travel with the item (Net.World.cs).
    internal static partial class Net
    {
        const byte MsgTrace = 49;
        const byte TrDeath = 1, TrWounds = 2, TrCall = 3, TrSale = 4, TrMail = 5, TrNews = 6, TrMemory = 7, TrFeet = 8, TrBlood = 9, TrMap = 10;
        const int NewestRecords = 20; // how far back a list of calls or sales is checked every two seconds
        const int FeetBatch = 60;

        static readonly Dictionary<string, string> recordSeen = PerSave.New<Dictionary<string, string>>();
        static readonly HashSet<(int, int, int, float)> callsSeen = PerSave.New<HashSet<(int, int, int, float)>>(); // building, from, to, when
        static readonly HashSet<(int, int, float)> salesSeen = PerSave.New<HashSet<(int, int, float)>>(); // company, buyer, when
        static readonly HashSet<(float, Vector3, Vector3)> bloodSeen = PerSave.New<HashSet<(float, Vector3, Vector3)>>(); // one hit has blood in front and behind
        static readonly Dictionary<int, int> mailSeen = PerSave.New<Dictionary<int, int>>(); // thread -> messages in it
        static readonly Dictionary<string, (byte[] data, float at)> recordLog = PerSave.New<Dictionary<string, (byte[] data, float at)>>(); // for who joins next: what may not be in their save yet
        static readonly Dictionary<string, (int gid, Action<Interactable> then)> itemsToCome = PerSave.New<Dictionary<string, (int gid, Action<Interactable> then)>>(); // client: who waits for an item that is not here yet
        static bool recordsReady, traceErrLogged;
        static float recordsAt, feetAt, feetTold;

        /// <summary>Another city: called by OnWorldLoading.</summary>
        static void ClearTraces() { recordsReady = false; feetTold = -1f; memoryOf = -1; heldLine = null; }

        internal static bool IsClientInGame { get { return RtMode == NetMode.Client && manager != null; } }

        static void TraceTick(float now)
        {
            if (!GameRunning() || CityData.Instance == null) return;
            if ((IsHost || helloOkFlag) && now >= mapAt) { mapAt = now + 2f; LookAtMap(); }
            if (IsHost || helloOkFlag) BinTick(now);
            if (!IsHost) { HeldLineTick(); if (itemsToCome.Count > 0 && now >= recordsAt) { recordsAt = now + 1f; ItemsToComeTick(); } return; }
            if (now >= recordsAt) { recordsAt = now + 2f; FindRecords(); recordsReady = true; }
            if (now >= feetAt) { feetAt = now + 1f; TellFeet(); }
        }

        /// <summary>Prints and footprints: in a client's game only its own player leaves any, the rest comes from the host.</summary>
        internal static bool LeavesTraces(Human h) { return h == null || h.isPlayer || (IsClientInGame ? !GameRunning() : !IsStandIn(h)); }

        static NetDataWriter Trace(byte kind) { var w = new NetDataWriter(); w.Put(MsgTrace); w.Put(kind); return w; }

        static string Js(Il2CppSystem.Object o) { return JsonUtility.ToJson(o); }

        static T FromJs<T>(string s) where T : Il2CppObjectBase
        {
            var o = JsonUtility.FromJson(s, Il2CppType.Of<T>());
            return o != null ? o.TryCast<T>() : null;
        }

        // ---------------------------------------------------------------- host: what is new

        static void Tell(string key, NetDataWriter w)
        {
            recordLog[key] = (w.CopyData(), Time.realtimeSinceStartup);
            SendMsg(w);
        }

        /// <summary>Host: a save for a joining player is being made. It has all the records so far; the last 15 minutes stay for those who are still loading an earlier one.</summary>
        static void ForgetOldRecords()
        {
            foreach (var kv in new List<KeyValuePair<string, (byte[] data, float at)>>(recordLog)) if (kv.Value.at < Time.realtimeSinceStartup - 900f) recordLog.Remove(kv.Key);
        }

        static bool IsNew(string key, string sig)
        {
            string old; if (recordSeen.TryGetValue(key, out old) && old == sig) return false;
            recordSeen[key] = sig;
            return recordsReady; // the first look only learns what the save already had
        }

        static void FindRecords()
        {
            foreach (var h in CityData.Instance.citizenDirectory)
            {
                if (h == null) continue;
                if (h.isDead && h.death != null && h.death.isDead) FindDeath(h);
                var wounds = h.currentWounds;
                if (wounds != null && wounds.Count > 0) FindWounds(h, wounds);
            }
            foreach (var b in CityBuildings.Instance.buildingDirectory)
            {
                var l = b != null ? b.callLog : null; if (l == null) continue;
                for (int i = l.Count - 1; i >= 0 && i >= l.Count - NewestRecords; i--) // newest last
                {
                    var c = l[i]; if (c == null || c.state != TelephoneController.CallState.ended || !callsSeen.Add((b.buildingID, c.from, c.to, c.time)) || !recordsReady) continue;
                    var w = Trace(TrCall); w.Put(b.buildingID); w.Put(Js(c)); Tell($"call {b.buildingID} {c.from} {c.to} {c.time}", w);
                }
            }
            foreach (var co in CityData.Instance.companyDirectory)
            {
                var l = co != null ? co.sales : null; if (l == null) continue;
                for (int i = 0; i < l.Count && i < NewestRecords; i++) // newest first
                {
                    var s = l[i]; if (s == null || s.punterID == 1 || !salesSeen.Add((co.companyID, s.punterID, s.time)) || !recordsReady) continue;
                    var w = Trace(TrSale); w.Put(co.companyID); w.Put(Js(s)); Tell($"sale {co.companyID} {s.punterID} {s.time}", w);
                }
            }
            foreach (var kv in GameplayController.Instance.messageThreads)
            {
                int n = kv.Value != null && kv.Value.messages != null ? kv.Value.messages.Count : 0, old;
                if (mailSeen.TryGetValue(kv.Key, out old) && old == n) continue;
                mailSeen[kv.Key] = n;
                if (!recordsReady || n == 0) continue;
                var w = Trace(TrMail); w.Put(Js(kv.Value)); Tell("mail " + kv.Key, w);
            }
            foreach (var s in GameplayController.Instance.spatter)
                if (s != null && bloodSeen.Add((s.createdAt, s.worldOrigin, s.worldTarget)) && recordsReady) SendBlood(s, null);
            var news = NewspaperController.Instance != null ? NewspaperController.Instance.currentState : null;
            if (news != null && IsNew("news", news.seed + news.time)) { var w = Trace(TrNews); w.Put(Js(news)); Tell("news", w); }
        }

        static void FindDeath(Human h)
        {
            var d = h.death;
            // A client acts through a citizen nobody sees (Net.Puppet.cs), who has nothing to do with it.
            if (activePuppets.Contains(d.killer)) d.killer = 1;
            if (activePuppets.Contains(d.discoveredBy)) d.discoveredBy = 1;
            if (!IsNew("death " + h.humanID, $"{d.time}|{d.killer}|{d.weapon}|{d.murder}|{d.discoveredBy}|{d.discoveredAt}|{d.reported}|{(int)d.reportType}")) return;
            var w = Trace(TrDeath); w.Put(h.humanID); w.Put(Js(d)); w.Put(d.weapon > 0 ? HostGid(d.weapon) : d.weapon);
            Tell("death " + h.humanID, w);
            Plugin.L.LogInfo($"[TRACE] death of citizen {h.humanID} sent: killer {d.killer}, time {d.time:F2}, found by {d.discoveredBy}");
        }

        static void FindWounds(Human h, Il2CppSystem.Collections.Generic.List<Human.Wound> wounds)
        {
            string sig = wounds.Count.ToString();
            foreach (var x in wounds) sig += "|" + (x != null ? x.bloodPoolID : 0);
            if (!IsNew("wounds " + h.humanID, sig)) return;
            var w = Trace(TrWounds); w.Put(h.humanID); w.Put(wounds.Count);
            foreach (var x in wounds) { w.Put(Js(x)); w.Put(x.bloodPoolID > 0 ? HostGid(x.bloodPoolID) : x.bloodPoolID); }
            Tell("wounds " + h.humanID, w);
        }

        static void SendTraceSnapshot(NetPeer peer)
        {
            foreach (var kv in recordLog) { var w = new NetDataWriter(); w.Put(kv.Value.data, 0, kv.Value.data.Length); SendMsg(w, peer); }
            var news = NewspaperController.Instance != null ? NewspaperController.Instance.currentState : null;
            if (news != null) { var w = Trace(TrNews); w.Put(Js(news)); SendMsg(w, peer); } // the joining game printed its own paper while it loaded
            foreach (var s in GameplayController.Instance.spatter) if (s != null) SendBlood(s, peer); // the client skips what its save had
            var l = GameplayController.Instance.footprintsList; // the game does not load the ones in the save
            int n = l != null ? l.Count : 0; while (n > 0 && l[n - 1].t > feetTold) n--; // TellFeet brings the newest
            SendFeet(l, 0, n, peer);
            Plugin.L.LogInfo($"[TRACE] told the new player {recordLog.Count} records and {n} footprints");
        }

        // ---------------------------------------------------------------- client: writing it down

        static void OnTraceMsg(NetDataReader r)
        {
            byte kind = r.GetByte();
            if (kind == TrMap) { ApplyMap(r); return; } // the only one that goes both ways
            if (IsHost) return;
            if (kind == TrDeath) ApplyDeath(r);
            else if (kind == TrWounds) ApplyWounds(r);
            else if (kind == TrCall) ApplyCall(r);
            else if (kind == TrSale) ApplySale(r);
            else if (kind == TrMail) ApplyMail(FromJs<StateSaveData.MessageThreadSave>(r.GetString()));
            else if (kind == TrNews)
            {
                var s = FromJs<NewspaperController.NewspaperState>(r.GetString()); if (s == null) return;
                NewspaperController.Instance.currentState = s;
                NewspaperController.Instance.UpdateText(true);
            }
            else if (kind == TrMemory) ApplyMemory(r);
            else if (kind == TrFeet) ApplyFeet(r);
            else if (kind == TrBlood) ApplyBlood(r);
        }

        static void ApplyDeath(NetDataReader r)
        {
            var h = CitizenById(r.GetInt()); var d = FromJs<Human.Death>(r.GetString()); int gid = r.GetInt();
            if (h == null || d == null) return;
            if (gid > 0) { d.weapon = -1; WithItem("weapon of death " + h.humanID, gid, it => d.weapon = it.id); }
            h.death = d; // the record only: the body itself comes with the citizen's state (ApplyNpcState)
            foreach (var x in AllMurders()) if (x.m.murderID == d.murder) x.m.death = d; // the paper says where it happened from this
            Plugin.L.LogInfo($"[TRACE] death of citizen {h.humanID}: killer {d.killer}, time {d.time:F2}, found by {d.discoveredBy}");
        }

        /// <summary>Client: does it with the host's item, as soon as it is here. key: what it is for, only the newest item counts.</summary>
        static void WithItem(string key, int gid, Action<Interactable> then)
        {
            var it = ResolveIdRaw(gid);
            if (it != null) { itemsToCome.Remove(key); then(it); } else itemsToCome[key] = (gid, then);
        }

        static void ItemsToComeTick()
        {
            foreach (var kv in new List<KeyValuePair<string, (int gid, Action<Interactable> then)>>(itemsToCome)) WithItem(kv.Key, kv.Value.gid, kv.Value.then);
        }

        static void ApplyWounds(NetDataReader r)
        {
            var h = CitizenById(r.GetInt()); int n = r.GetInt();
            if (h == null) return;
            if (h.currentWounds == null) h.currentWounds = new Il2CppSystem.Collections.Generic.List<Human.Wound>();
            for (int i = 0; i < n; i++)
            {
                var x = FromJs<Human.Wound>(r.GetString()); int gid = r.GetInt(); if (x == null) continue;
                if (gid > 0) x.bloodPoolID = -1;
                Human.Wound have = null; foreach (var y in h.currentWounds) if (y != null && y.timestamp == x.timestamp && (y.closestLocal - x.closestLocal).sqrMagnitude < 0.0001f) have = y;
                if (have == null) { h.currentWounds.Add(x); x.Load(); have = x; }
                if (gid > 0) WithItem($"pool of wound {h.humanID} {i}", gid, it => { have.bloodPoolID = it.id; have.bloodPool = it; });
            }
        }

        static void ApplyCall(NetDataReader r)
        {
            int id = r.GetInt(); var c = FromJs<TelephoneController.PhoneCall>(r.GetString()); if (c == null) return;
            foreach (var b in CityBuildings.Instance.buildingDirectory)
            {
                if (b == null || b.buildingID != id) continue;
                if (b.callLog == null) b.callLog = new Il2CppSystem.Collections.Generic.List<TelephoneController.PhoneCall>();
                int at = b.callLog.Count;
                c.SetupNonSerializedData();
                for (; at > 0 && b.callLog[at - 1].time >= c.time; at--)
                {
                    var y = b.callLog[at - 1];
                    if (y.time == c.time && y.from == c.from && y.to == c.to) { b.callLog[at - 1] = c; return; } // the save may have it as still going on
                }
                b.callLog.Insert(at, c);
                return;
            }
        }

        static void ApplySale(NetDataReader r)
        {
            int id = r.GetInt(); var s = FromJs<Company.SalesRecord>(r.GetString()); if (s == null) return;
            foreach (var co in CityData.Instance.companyDirectory)
            {
                if (co == null || co.companyID != id) continue;
                if (co.sales == null) co.sales = new Il2CppSystem.Collections.Generic.List<Company.SalesRecord>();
                int at = 0;
                for (; at < co.sales.Count && co.sales[at].time >= s.time; at++) if (co.sales[at].time == s.time && co.sales[at].punterID == s.punterID) return;
                co.sales.Insert(at, s);
                return;
            }
        }

        static void ApplyMail(StateSaveData.MessageThreadSave t)
        {
            if (t == null) return;
            var gc = GameplayController.Instance; StateSaveData.MessageThreadSave old;
            if (gc.messageThreads.TryGetValue(t.threadID, out old) && old != null)
            {
                if (old.treeID == t.treeID && old.participantA == t.participantA)
                {
                    old.messages = t.messages; old.senders = t.senders; old.recievers = t.recievers; old.timestamps = t.timestamps; old.time = t.time;
                    return;
                }
                int id = 1000000 + t.threadID; while (gc.messageThreads.ContainsKey(id)) id++; // one of my own in the way
                old.threadID = id; gc.messageThreads[id] = old;
            }
            gc.messageThreads[t.threadID] = t;
            if (gc.assignMessageThreadID <= t.threadID) gc.assignMessageThreadID = t.threadID + 1;
            foreach (int id in new HashSet<int> { t.participantA, t.participantB, t.participantC, t.participantD }) { Human h; if (id > 0 && CityData.Instance.GetHuman(id, out h, true) && h != null) h.messageThreadFeatures.Add(t); }
            if (t.cc != null) foreach (int id in t.cc) { Human h; if (CityData.Instance.GetHuman(id, out h, true) && h != null) h.messageThreadCCd.Add(t); }
        }

        // ---------------------------------------------------------------- whom a witness has seen

        static int memoryOf = -1; // client: the citizen I talk to, once their memory has come
        sealed class HeldLine { public int hid; public float until; public Action say; }
        static HeldLine heldLine;
        static bool sayingHeld;

        /// <summary>Host: the hidden citizen of a client is not a person anyone saw.</summary>
        internal static bool IsStandIn(Human h) { return activePuppets.Count > 0 && h != null && activePuppets.Contains(h.humanID); }

        static void SendMemory(RP rp, Human h)
        {
            var w = Trace(TrMemory); w.Put(h.humanID);
            var l = new List<(int id, Human.Sighting s)>();
            foreach (var kv in h.lastSightings) if (kv.Key != null && kv.Value != null && !kv.Key.isPlayer && !IsStandIn(kv.Key)) l.Add((kv.Key.humanID, kv.Value));
            w.Put(l.Count);
            foreach (var (id, s) in l)
            {
                w.Put(id); w.Put(s.time); PutV(w, s.node); PutV(w, s.dest); w.Put(s.exp); w.Put(s.sound);
                w.Put((byte)((s.mov ? 1 : 0) | (s.run ? 2 : 0) | (s.drunk ? 4 : 0) | (s.phone ? 8 : 0) | (s.poi ? 16 : 0)));
            }
            SendMsg(w, rp.peer);
        }

        static void PutV(NetDataWriter w, Vector3 v) { w.Put(v.x); w.Put(v.y); w.Put(v.z); }
        static Vector3 GetV(NetDataReader r) { return new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat()); }

        static void ApplyMemory(NetDataReader r)
        {
            int hid = r.GetInt(), n = r.GetInt(); var h = CitizenById(hid); if (h == null) return;
            var mem = new Il2CppSystem.Collections.Generic.Dictionary<Human, Human.Sighting>();
            foreach (var kv in h.lastSightings) if (kv.Key != null && kv.Key.isPlayer) mem[kv.Key] = kv.Value;
            for (; n > 0; n--)
            {
                int id = r.GetInt();
                var s = new Human.Sighting { time = r.GetFloat(), node = GetV(r), dest = GetV(r), exp = r.GetInt(), sound = r.GetInt() };
                byte f = r.GetByte(); s.mov = (f & 1) != 0; s.run = (f & 2) != 0; s.drunk = (f & 4) != 0; s.phone = (f & 8) != 0; s.poi = (f & 16) != 0;
                var who = CitizenById(id); if (who != null) mem[who] = s;
            }
            h.lastSightings = mem;
            memoryOf = hid;
            Plugin.Dbg($"[TRACE] citizen {hid} remembers {mem.Count} people");
        }

        /// <summary>Client: a line said before the citizen's memory has come waits for it. True = it waits.</summary>
        internal static bool HoldLine(DialogController dc, EvidenceWitness.DialogOption line, Interactable to, NewNode where, Actor by, DialogController.ForceSuccess force, Human.InteractionDialogInstance inst)
        {
            if (sayingHeld || !IsClientInGame || to == null || to.isActor == null) return false;
            var h = to.isActor.TryCast<Human>(); var ic = InteractionController.Instance;
            if (h == null || h.isPlayer || h.humanID == memoryOf || !ic.dialogMode || ic.talkingTo == null || ic.talkingTo.Pointer != to.Pointer) return false;
            ClientTalkTick(); // tells the host whom I talk to, the answer brings the memory
            heldLine = new HeldLine { hid = h.humanID, until = Time.unscaledTime + 2f, say = () => dc.ExecuteDialog(line, to, where, by, force, inst) };
            return true;
        }

        static void HeldLineTick()
        {
            if (clientTalkHid < 0) memoryOf = -1;
            var x = heldLine; if (x == null || (x.hid != memoryOf && Time.unscaledTime < x.until)) return;
            heldLine = null;
            var ic = InteractionController.Instance; if (!ic.dialogMode) return;
            if (x.hid != memoryOf) Plugin.L.LogWarning($"[TRACE] the memory of citizen {x.hid} did not come, they answer from my own game");
            sayingHeld = true;
            try { x.say(); } finally { sayingHeld = false; }
        }

        // ---------------------------------------------------------------- the map and the air vents: what one explores, all know

        const byte MapRoom = 0, MapVent = 1, MapDuct = 2;

        // Looked at every 2 s: the game marks vents and ducts in ways no patch notices, also while it loads.
        sealed class MapThing
        {
            internal byte what; internal int id; internal Vector3Int at; // at: only ducts, their index is 0 everywhere
            internal NewRoom room; internal AirDuctGroup.AirVent vent; internal AirDuctGroup.AirDuctSection duct;
            internal int told;
            internal int Level { get { return what == MapRoom ? room.explorationLevel : (what == MapVent ? vent.discovered : duct.discovered) ? 1 : 0; } }
        }

        static readonly Dictionary<(byte, int, Vector3Int), MapThing> mapThings = PerSave.New<Dictionary<(byte, int, Vector3Int), MapThing>>();
        static float mapAt; static int mapTold;

        static Dictionary<(byte, int, Vector3Int), MapThing> MapThings()
        {
            if (mapThings.Count > 0) return mapThings;
            Action<MapThing> add = t => { if (IsHost) t.told = t.Level; mapThings[(t.what, t.id, t.at)] = t; }; // the host's map so far is in the save of who joins
            foreach (var kv in CityData.Instance.roomDictionary) if (kv.Value != null && kv.Value.roomID > 0) add(new MapThing { what = MapRoom, id = kv.Value.roomID, room = kv.Value });
            foreach (var v in CityData.Instance.airVentDirectory) if (v != null) add(new MapThing { what = MapVent, id = v.ventID, vent = v });
            foreach (var g in CityData.Instance.airDuctGroupDirectory)
                if (g != null) foreach (var d in g.airDucts) if (d != null) add(new MapThing { what = MapDuct, id = g.ductID, at = d.duct, duct = d });
            return mapThings;
        }

        static void LookAtMap()
        {
            var news = new List<MapThing>();
            foreach (var t in MapThings().Values) { int l = t.Level; if (l > t.told) { t.told = l; news.Add(t); } }
            TellMap(news);
        }

        static void TellMap(List<MapThing> news)
        {
            if (news.Count == 0) return;
            var w = Trace(TrMap); w.Put(news.Count);
            foreach (var t in news) { w.Put(t.what); w.Put(t.id); if (t.what == MapDuct) { w.Put(t.at.x); w.Put(t.at.y); w.Put(t.at.z); } w.Put((byte)Math.Min(t.told, 2)); }
            if (IsHost) Tell("map " + ++mapTold, w); else SendMsg(w);
            Plugin.Dbg($"[TRACE] map: told the others about {news.Count} rooms, vents and ducts");
        }

        static void ApplyMap(NetDataReader r)
        {
            var news = new List<MapThing>(); var all = MapThings();
            for (int n = r.GetInt(); n > 0; n--)
            {
                byte what = r.GetByte(); int id = r.GetInt(); var at = what == MapDuct ? new Vector3Int(r.GetInt(), r.GetInt(), r.GetInt()) : default(Vector3Int); int level = r.GetByte();
                MapThing t; if (!all.TryGetValue((what, id, at), out t) || t.Level >= level) continue;
                if (what == MapRoom) t.room.SetExplorationLevel(level); else if (what == MapVent) t.vent.SetDiscovered(true); else t.duct.SetDiscovered(true);
                t.told = level; news.Add(t);
            }
            if (IsHost) TellMap(news); // the others too
        }

        // ---------------------------------------------------------------- blood and prints

        static void SendBlood(SpatterSimulation s, NetPeer to)
        {
            var w = Trace(TrBlood); PutV(w, s.worldOrigin); PutV(w, s.worldTarget); w.Put(s.presetStr); w.Put((int)s.eraseMode); w.Put(s.spatterCountMultiplier); w.Put(s.stickToActors); w.Put(s.createdAt);
            if (to != null) SendMsg(w, to); else SendMsg(w);
        }

        static void ApplyBlood(NetDataReader r)
        {
            Vector3 from = GetV(r), to = GetV(r); var pattern = FindSpatter(r.GetString()); var erase = (SpatterSimulation.EraseMode)r.GetInt(); float mp = r.GetFloat(); bool stick = r.GetBool(); float at = r.GetFloat();
            var l = GameplayController.Instance.spatter;
            foreach (var x in l) if (x != null && Mathf.Abs(x.createdAt - at) < 0.0001f && (x.worldOrigin - from).sqrMagnitude < 0.0001f && (x.worldTarget - to).sqrMagnitude < 0.0001f) return;
            if (pattern == null) return;
            int n = l.Count;
            var s = new SpatterSimulation(from, to, pattern, erase, mp, stick) { createdAt = at };
            Plugin.Dbg($"[TRACE] blood at {from}: {n} -> {l.Count}, done {s.isExecuted}");
        }

        /// <summary>Host: the prints on an item changed. The item scan finds it different when it comes by, and sends all of it.</summary>
        internal static void NotePrints(Interactable it)
        {
            ItemSeen s; if (!IsHost || it == null || !seen.TryGetValue(it.id, out s)) return;
            s.flags |= FlNewPrints; seen[it.id] = s;
        }

        static void PutPrints(NetDataWriter w, Interactable it)
        {
            var l = it.df; int n = 0;
            if (l != null) foreach (var p in l) if (p != null && p.id != 1) n++;
            w.Put((byte)n); if (n == 0) return;
            foreach (var p in l) if (p != null && p.id != 1) { w.Put(p.id); w.Put(p.created); w.Put(p.seed ?? ""); w.Put((byte)p.life); }
        }

        static List<Interactable.DynamicFingerprint> GetPrints(NetDataReader r)
        {
            var l = new List<Interactable.DynamicFingerprint>();
            for (int n = r.GetByte(); n > 0; n--) l.Add(new Interactable.DynamicFingerprint { id = r.GetInt(), created = r.GetFloat(), seed = r.GetString(), life = (Interactable.PrintLife)r.GetByte() });
            return l;
        }

        static void ApplyPrints(Interactable it, List<Interactable.DynamicFingerprint> prints)
        {
            if (it.df == null) { if (prints.Count == 0) return; it.df = new Il2CppSystem.Collections.Generic.List<Interactable.DynamicFingerprint>(); }
            for (int i = it.df.Count - 1; i >= 0; i--) if (it.df[i] == null || it.df[i].id != 1) it.df.RemoveAt(i);
            foreach (var p in prints) it.df.Add(p);
        }

        // ---------------------------------------------------------------- footprints

        static void TellFeet()
        {
            var l = GameplayController.Instance.footprintsList; if (l == null) return;
            float now = SessionData.Instance.gameTime;
            int end = l.Count; while (end > 0 && l[end - 1].t >= now) end--; // more may come with this very time
            int from = end; while (from > 0 && l[from - 1].t > feetTold) from--;
            if (feetTold >= 0f && players.Count > 0) SendFeet(l, from, end, null);
            feetTold = end > 0 ? l[end - 1].t : 0f;
        }

        static void SendFeet(Il2CppSystem.Collections.Generic.List<GameplayController.Footprint> l, int from, int end, NetPeer to)
        {
            for (int at = from; at < end; at += FeetBatch)
            {
                var w = Trace(TrFeet); int n = Math.Min(FeetBatch, end - at); w.Put((byte)n);
                for (int i = at; i < at + n; i++)
                {
                    var f = l[i]; var room = RoomById(f.rID); // position as it is, not rounded: the game finds a scanned footprint by its exact position
                    w.Put(f.hID); w.Put(f.rID); PutV(w, f.wP); PutV(w, f.eU); w.Put(f.str); w.Put(f.bl); w.Put(f.t); w.Put((byte)Math.Min(FeetIn(room), 255));
                }
                if (to != null) SendMsg(w, to); else SendMsg(w);
            }
        }

        /// <summary>How many footprints of citizens a room has. The game takes out the oldest when there are too many for its size.</summary>
        static int FeetIn(NewRoom room)
        {
            Il2CppSystem.Collections.Generic.List<GameplayController.Footprint> l; int n = 0;
            if (room != null && GameplayController.Instance.activeFootprints.TryGetValue(room, out l) && l != null) foreach (var f in l) if (f != null && f.hID != 1) n++;
            return n;
        }

        static void ApplyFeet(NetDataReader r)
        {
            var gc = GameplayController.Instance;
            var rooms = new Dictionary<int, (NewRoom room, int most)>();
            for (int n = r.GetByte(); n > 0; n--)
            {
                int hid = r.GetInt(), rid = r.GetInt(); Vector3 pos = GetV(r), euler = GetV(r); float str = r.GetFloat(), blood = r.GetFloat(), t = r.GetFloat(); int most = r.GetByte();
                var h = CitizenById(hid); var room = RoomById(rid); if (h == null || room == null) continue; // the host's own player leaves none here
                new GameplayController.Footprint(h, pos, euler, str, blood, room) { hID = hid, rID = rid, wP = pos, eU = euler, str = str, bl = blood, t = t }; // puts itself in both lists
                rooms[rid] = (room, most);
            }
            foreach (var (room, most) in rooms.Values)
            {
                var l = gc.activeFootprints[room];
                for (int i = 0, over = FeetIn(room) - most; over > 0 && i < l.Count;) if (l[i].hID == 1) i++; else { gc.footprintsList.Remove(l[i]); l.RemoveAt(i); over--; }
                room.QueueFootprintUpdate();
            }
        }
    }
}
