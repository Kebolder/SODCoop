using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace SodCoop
{
    // The team works on one board per shared case: what one player pins, unpins, crosses out or writes on a sticky note there, everyone sees
    // (positions, colours and own strings stay personal, except the string a sticky note hangs on). What a player learns is told to everyone too: which details belong together (print, name, photo...),
    // discoveries and facts. Pins are found by comparing the boards once a second, learning by the three Evidence...Patch classes.
    internal static partial class Net
    {
        const byte JPinList = 29, JUnpin = 30, JLearned = 31, JPinLook = 33; // second byte of MsgJob; a new pin is 5
        const int LearnedBatch = 20;
        const float LearnedKept = 600f; // ponytail: a joining player has the rest from the save made for them; who was away longer without a reload misses some

        sealed class BoardPin
        {
            public string id, text = ""; public HashSet<int> keys; public bool crossed; // text: of a sticky note
            public float saidAt = -10f; // when I last told the others that it looks different
            public bool Looks(BoardPin o) { return crossed == o.crossed && text == o.text; }
        }
        sealed class SeenBoard { public IntPtr of; public List<BoardPin> pins; }

        static readonly Dictionary<int, SeenBoard> seenBoards = PerSave.New<Dictionary<int, SeenBoard>>(); // case key -> pins everyone knows about
        static readonly List<(float until, int key, RP rp, byte[] data)> waitingPins = PerSave.New<List<(float until, int key, RP rp, byte[] data)>>();
        static readonly Dictionary<int, Interactable> evCopies = PerSave.New<Dictionary<int, Interactable>>(); // shared item number -> my copy of it
        static readonly Dictionary<int, int> evCopyGid = PerSave.New<Dictionary<int, int>>(); // and back
        static readonly Dictionary<IntPtr, (CaseComponent what, float at)> learned = PerSave.New<Dictionary<IntPtr, (CaseComponent what, float at)>>();
        static readonly Dictionary<IntPtr, CaseComponent> toTell = PerSave.New<Dictionary<IntPtr, CaseComponent>>();
        static bool pinListCame, applyingLearned;
        static float pinsAt, learnedAt;

        // ---------------------------------------------------------------- which case, which evidence

        /// <summary>Job number, -1 for the murder case, 0 for a case of the player's own, which is not shared.</summary>
        static int TeamCaseKey(Case c) { return c.caseType == Case.CaseType.murder ? -1 : c.jobReference > 0 ? c.jobReference : 0; }

        static List<(int key, Case c)> SharedCases()
        {
            var res = new List<(int key, Case c)>();
            var cp = CasePanelController.Instance;
            if (cp == null || cp.activeCases == null) return res;
            foreach (var x in cp.activeCases)
            {
                int key = x != null ? TeamCaseKey(x) : 0;
                if (key == 0 || res.Any(r => r.key == key)) continue;
                var c = FindCase(key);
                if (c != null) res.Add((key, c));
            }
            return res;
        }

        /// <summary>The number all players know this evidence's item by, 0 if it is not about an item.</summary>
        static int EvidenceGid(Evidence ev)
        {
            var it = ev != null ? ev.interactable : null;
            if (it == null || it.evidence == null || it.evidence.Pointer != ev.Pointer) return 0;
            int g;
            return evCopyGid.TryGetValue(it.id, out g) ? g : GidOf(it);
        }

        static void NoteCopy(int gid, Evidence ev)
        {
            var it = ev != null ? ev.interactable : null;
            if (it == null || gid == 0) return;
            evCopies[gid] = it; evCopyGid[it.id] = gid;
        }

        static Evidence EvidenceById(string id)
        {
            Evidence ev = null;
            try { Toolbox.Instance.TryGetEvidence(id, out ev); } catch (Exception e) { Err.Swallow(e); }
            return ev;
        }

        /// <param name="search">Also look for an item of the same kind and people that each game made for itself. Slow: walks all items.</param>
        static Evidence ResolveEvidence(string id, string sig, int gid, bool search)
        {
            Evidence ev;
            if (gid != 0)
            {
                Interactable it;
                if (!evCopies.TryGetValue(gid, out it) || it == null) it = ResolveIdRaw(gid);
                ev = it != null ? it.evidence : null;
                if (ev != null && (sig == "" || EvidenceSig(ev) == sig)) return ev;
            }
            if (gid < RuntimeIdStart)
            {
                // part of the city: the same id in every game
                ev = EvidenceById(id);
                return ev != null && (sig == "" || EvidenceSig(ev).Split('|')[0] == sig.Split('|')[0]) ? ev : null;
            }
            // made during play: the same id may be another thing here
            if (!search || sig == "" || sig.EndsWith("|-1|-1|-1")) return null; // nobody's name on it: a likeness proves nothing
            ev = FindEvidenceBySig(sig, true);
            NoteCopy(gid, ev);
            return ev;
        }

        static void PutEvidence(NetDataWriter w, Evidence ev) { w.Put(ev.evID); w.Put(EvidenceSig(ev)); w.Put(EvidenceGid(ev)); }

        static (string id, string sig, int gid) GetEvidence(NetDataReader r) { return (r.GetString(), r.GetString(), r.GetInt()); }

        static void PutKeys(NetDataWriter w, HashSet<int> keys) { w.Put(keys.Count); foreach (int k in keys) w.Put(k); }

        static HashSet<int> GetKeys(NetDataReader r)
        {
            var res = new HashSet<int>();
            for (int n = r.GetInt(); n > 0; n--) res.Add(r.GetInt());
            return res;
        }

        // ---------------------------------------------------------------- pins

        static HashSet<int> KeysOf(Il2CppSystem.Collections.Generic.List<Evidence.DataKey> dk)
        {
            var res = new HashSet<int>();
            for (int i = 0; dk != null && i < dk.Count; i++) res.Add((int)dk[i]);
            return res;
        }

        static List<BoardPin> PinsOn(Case c)
        {
            var res = new List<BoardPin>();
            if (c.caseElements != null) foreach (var el in c.caseElements) if (el != null && !string.IsNullOrEmpty(el.id)) res.Add(new BoardPin { id = el.id, keys = KeysOf(el.dk), crossed = el.co, text = NoteText(el.id) });
            return res;
        }

        /// <summary>One citizen can be pinned twice, as a photo and as a name, until somebody learns that they are the same.</summary>
        static bool SameKeys(string id, HashSet<int> a, HashSet<int> b)
        {
            if (a.Count == 0 || b.Count == 0 || a.Overlaps(b)) return true;
            var ev = EvidenceById(id);
            return ev != null && WithTied(ev, a).Overlaps(b) && WithTied(ev, b).Overlaps(a);
        }

        static HashSet<int> WithTied(Evidence ev, HashSet<int> keys)
        {
            var res = new HashSet<int>(keys);
            foreach (int k in keys) res.UnionWith(KeysOf(ev.GetTiedKeys((Evidence.DataKey)k)));
            return res;
        }

        static BoardPin FindPin(List<BoardPin> pins, string id, HashSet<int> keys) { return pins.Find(p => p.id == id && SameKeys(id, p.keys, keys)); }

        static bool HasPin(List<BoardPin> pins, string id, HashSet<int> keys) { return FindPin(pins, id, keys) != null; }

        static bool GameRunning() { var sd = SessionData.Instance; return sd != null && sd.startedGame; }

        static void EvidenceTick()
        {
            if (!IsHost && (!helloOkFlag || !pinListCame)) return;
            if (!GameRunning()) return;
            float now = Time.realtimeSinceStartup;
            if (now >= pinsAt) { pinsAt = now + 1f; OwnNoteNumbers(); RetryWaitingPins(now); ScanPins(); }
            if (now >= learnedAt) { learnedAt = now + 0.3f; TellLearned(); }
        }

        static void ScanPins()
        {
            var cases = SharedCases();
            foreach (int key in seenBoards.Keys.ToList()) if (!cases.Any(x => x.key == key)) seenBoards.Remove(key); // closed: nobody unpinned anything
            foreach (var (key, c) in cases)
            {
                var now = PinsOn(c);
                SeenBoard b;
                var was = seenBoards.TryGetValue(key, out b) && b.of == c.Pointer ? b.pins : new List<BoardPin>();
                seenBoards[key] = new SeenBoard { of = c.Pointer, pins = now };
                foreach (var p in now)
                {
                    var old = FindPin(was, p.id, p.keys);
                    if (old == null) { SendPin(key, c, p, null); continue; }
                    p.saidAt = old.saidAt;
                    if (!p.Looks(old)) SendPinLook(key, c, p);
                }
                foreach (var p in was) if (!HasPin(now, p.id, p.keys)) SendUnpin(key, c, p);
            }
        }

        /// <summary>Something another player did was done here: it is not my doing and is not sent back.</summary>
        static void NotePins(int key, Case c, string id)
        {
            SeenBoard b;
            if (!seenBoards.TryGetValue(key, out b) || b.of != c.Pointer) return;
            b.pins.RemoveAll(p => p.id == id);
            b.pins.AddRange(PinsOn(c).Where(p => p.id == id));
        }

        static bool CanShare(Evidence ev) { return ev != null && !string.IsNullOrEmpty(ev.evID); }

        static void SendPin(int key, Case c, BoardPin p, NetPeer to)
        {
            var ev = EvidenceById(p.id);
            if (!CanShare(ev)) return;
            SendEvidence(ev, p.id, p.keys.ToList(), key, true, to, p.crossed);
            Plugin.L.LogInfo($"[EVID] pin '{p.id}' of case '{c.name}' ({key}) sent to {(to != null ? "the joining player" : "everyone")}");
            if (EvidenceGid(ev) < RuntimeIdStart) return;
            // who does not have the item makes a copy, and the copy knows nothing yet
            toTell[ev.Pointer] = ev;
            if (ev.allFacts != null) foreach (var l in ev.allFacts) if (l != null && l.fact != null && l.fact.isFound) toTell[l.fact.Pointer] = l.fact;
        }

        static void SendUnpin(int key, Case c, BoardPin p)
        {
            var ev = EvidenceById(p.id);
            if (!CanShare(ev)) return;
            var w = new NetDataWriter(); w.Put(MsgJob); w.Put(JUnpin); w.Put(key); PutEvidence(w, ev); PutKeys(w, p.keys);
            SendMsg(w);
            Plugin.L.LogInfo($"[EVID] pin '{p.id}' taken off case '{c.name}' ({key}) - telling everyone");
        }

        static void OnUnpinned(NetDataReader r, int pid)
        {
            int key = r.GetInt(); var (id, sig, gid) = GetEvidence(r); var keys = GetKeys(r);
            var c = FindCase(key); var ev = ResolveEvidence(id, sig, gid, false);
            if (c == null || ev == null) { Plugin.Dbg($"[EVID] player {pid} unpinned '{id}' from case {key}: not here (case {c != null}, evidence {ev != null})"); return; }
            int n = UnpinHere(c, ev, keys);
            NotePins(key, c, ev.evID);
            Plugin.L.LogInfo($"[EVID] player {pid} unpinned '{id}' from case '{c.name}': removed here {n}");
        }

        static int UnpinHere(Case c, Evidence ev, HashSet<int> keys)
        {
            var gone = new List<Case.CaseElement>();
            if (c.caseElements != null) foreach (var el in c.caseElements) if (el != null && el.id == ev.evID && SameKeys(el.id, KeysOf(el.dk), keys)) gone.Add(el);
            foreach (var el in gone) CasePanelController.Instance.UnPinFromCasePanel(c, ev, el.dk, false, el);
            return gone.Count;
        }

        // ---------------------------------------------------------------- crossed out pins and sticky notes

        const string NotePrefix = "StickyNote"; // the game's name of a note is this and a number; asked for one it does not have, it makes an empty one
        const int NotesPerPlayer = 100000;

        static bool IsNote(string evId) { return evId.StartsWith(NotePrefix); }

        /// <summary>Every game counts its notes by itself. A client counts in a range of its own, so that no two players write different notes with one number.</summary>
        static void OwnNoteNumbers()
        {
            if (IsHost || InterfaceController.assignStickyNoteID >= MyPid * NotesPerPlayer) return;
            int n = MyPid * NotesPerPlayer; var all = GameplayController.Instance.evidenceDictionary;
            while (all.ContainsKey(NotePrefix + n)) n++; // from an earlier evening, came with the host's save
            InterfaceController.assignStickyNoteID = n;
        }

        static string NoteText(string evId)
        {
            var ev = IsNote(evId) ? EvidenceById(evId) : null;
            if (ev != null && ev.notes != null) foreach (var kv in ev.notes) return kv.Value ?? "";
            return "";
        }

        static void SetNoteText(Evidence ev, Il2CppSystem.Collections.Generic.List<Evidence.DataKey> keys, string text)
        {
            if (!IsNote(ev.evID) || NoteText(ev.evID) == text) return;
            ev.SetNote(keys, text);
            var windows = InterfaceController.Instance.activeWindows;
            if (windows != null) foreach (var win in windows)
                if (win != null && win.passedEvidence != null && win.passedEvidence.Pointer == ev.Pointer)
                    foreach (var note in win.GetComponentsInChildren<StickyNoteController>(true)) if (note.input != null) note.input.SetTextWithoutNotify(text);
        }

        static void SendPinLook(int key, Case c, BoardPin p)
        {
            var ev = EvidenceById(p.id);
            if (!CanShare(ev)) return;
            p.saidAt = Time.realtimeSinceStartup;
            var w = new NetDataWriter(); w.Put(MsgJob); w.Put(JPinLook); w.Put(key); PutEvidence(w, ev); PutKeys(w, p.keys); w.Put(p.crossed); w.Put(p.text);
            SendMsg(w);
            Plugin.L.LogInfo($"[EVID] pin '{p.id}' of case '{c.name}' ({key}) changed: crossed out {p.crossed}, {p.text.Length} letters - telling everyone");
        }

        static void OnPinLook(NetDataReader r, int pid)
        {
            int key = r.GetInt(); var (id, sig, gid) = GetEvidence(r); var keys = GetKeys(r); bool crossed = r.GetBool(); string text = r.GetString();
            var c = FindCase(key); var ev = ResolveEvidence(id, sig, gid, false);
            if (c == null || ev == null) { Plugin.Dbg($"[EVID] player {pid} changed pin '{id}' of case {key}: not here (case {c != null}, evidence {ev != null})"); return; }
            SeenBoard b;
            var known = seenBoards.TryGetValue(key, out b) && b.of == c.Pointer ? FindPin(b.pins, ev.evID, keys) : null;
            var mine = FindPin(PinsOn(c), ev.evID, keys);
            // Both changed it at once: what I have not told yet is newer, otherwise the lower player number wins. Mine differs from what is known then, so the next scan sends it.
            bool keep = known != null && mine != null && (!mine.Looks(known) || (Time.realtimeSinceStartup - known.saidAt < 1f && MyPid < pid));
            if (!keep) SetPinLook(c, ev, keys, crossed, text);
            if (known != null) { known.crossed = crossed; known.text = text; }
            Plugin.L.LogInfo($"[EVID] player {pid} changed pin '{id}' of case '{c.name}': crossed out {crossed}, {text.Length} letters{(keep ? " - I changed it too, mine stays" : "")}");
        }

        static void SetPinLook(Case c, Evidence ev, HashSet<int> keys, bool crossed, string text)
        {
            foreach (var el in c.caseElements)
            {
                if (el == null || el.id != ev.evID || !SameKeys(el.id, KeysOf(el.dk), keys)) continue;
                SetNoteText(ev, el.dk, text);
                if (el.co == crossed) continue;
                el.co = crossed;
                if (el.pinnedController != null) el.pinnedController.VisualUpdate();
            }
        }

        static void PutNoteLinks(NetDataWriter w, Evidence note)
        {
            var links = new List<(Evidence ev, HashSet<int> keys)>();
            if (note != null && IsNote(note.evID) && note.allFacts != null)
                foreach (var l in note.allFacts)
                {
                    var f = l != null ? l.fact : null;
                    if (f != null && f.isCustom && f.fromEvidence != null) foreach (var ev in f.fromEvidence) if (CanShare(ev) && ev.Pointer != note.Pointer) links.Add((ev, KeysOf(f.fromDataKeys)));
                }
            w.Put(links.Count);
            foreach (var (ev, keys) in links) { PutEvidence(w, ev); PutKeys(w, keys); }
        }

        /// <summary>The string between a note and the pin it was written for, made the way the game makes it.</summary>
        static void GetNoteLinks(NetDataReader r, Evidence note)
        {
            for (int n = r.GetInt(); n > 0; n--)
            {
                var (id, sig, gid) = GetEvidence(r); var keys = GetKeys(r);
                var ev = ResolveEvidence(id, sig, gid, false);
                if (ev == null) continue;
                bool there = false;
                if (note.allFacts != null) foreach (var l in note.allFacts) if (l != null && l.fact != null && l.fact.isCustom && SameEvidence(l.fact.fromEvidence, new List<Evidence> { ev })) there = true;
                if (there) continue;
                var from = new Il2CppSystem.Collections.Generic.List<Evidence>(); from.Add(ev);
                var dk = new Il2CppSystem.Collections.Generic.List<Evidence.DataKey>(); foreach (int k in keys) dk.Add((Evidence.DataKey)k);
                EvidenceCreator.Instance.CreateFact("CustomLink", null, note, from, null, false, null, dk, dk, true);
            }
        }

        /// <summary>A pin can arrive a moment before its case.</summary>
        static void RetryWaitingPins(float now)
        {
            foreach (var x in waitingPins.ToList())
            {
                bool here = FindCase(x.key) != null;
                if (!here && now < x.until) continue;
                waitingPins.Remove(x);
                if (!here) { Plugin.L.LogWarning($"[EVID] a pin from player {(x.rp != null ? x.rp.pid : 0)} dropped: case {x.key} never appeared here"); continue; }
                try { OnEvidenceShared(x.rp, new NetDataReader(x.data)); } catch (Exception e) { Plugin.L.LogWarning("[EVID] waiting pin: " + e.Message); }
            }
        }

        // ---------------------------------------------------------------- a player joins

        static void SendEvidenceSnapshot(NetPeer peer)
        {
            if (!Plugin.CfgJobSync.Value) return;
            var pins = new List<(int key, Case c, BoardPin p, Evidence ev)>();
            var cases = SharedCases();
            if (players.Count <= 1)
            {
                // nobody was here to be told, this message covers all of it
                toTell.Clear();
                foreach (var (key, c) in cases) seenBoards[key] = new SeenBoard { of = c.Pointer, pins = PinsOn(c) };
            }
            foreach (var (key, c) in cases) foreach (var p in PinsOn(c)) { var ev = EvidenceById(p.id); if (CanShare(ev)) pins.Add((key, c, p, ev)); }
            var w = new NetDataWriter(); w.Put(MsgJob); w.Put(JPinList); w.Put(cases.Count);
            foreach (var (key, _) in cases)
            {
                var on = pins.Where(x => x.key == key).ToList();
                w.Put(key); w.Put(on.Count);
                foreach (var x in on) { PutEvidence(w, x.ev); PutKeys(w, x.p.keys); }
            }
            SendMsg(w, peer);
            foreach (var x in pins) SendPin(x.key, x.c, x.p, peer);
            float since = Time.realtimeSinceStartup - LearnedKept;
            var recent = learned.Values.Where(x => x.at >= since).Select(x => x.what).ToList();
            SendLearned(recent, peer);
            Plugin.L.LogInfo($"[EVID] snapshot: shared cases {cases.Count}, pins {pins.Count}, learned lately {recent.Count}");
        }

        /// <summary>Client: what the host has on the boards. Pins known to everyone that are not there any more were taken off while I was away.</summary>
        static void OnPinList(NetDataReader r)
        {
            int removed = 0, cases = r.GetInt();
            for (int i = 0; i < cases; i++)
            {
                int key = r.GetInt(), n = r.GetInt();
                var theirs = new List<BoardPin>();
                for (int k = 0; k < n; k++)
                {
                    var (id, sig, gid) = GetEvidence(r); var keys = GetKeys(r);
                    var ev = ResolveEvidence(id, sig, gid, false);
                    if (ev != null) theirs.Add(new BoardPin { id = ev.evID, keys = keys });
                }
                var c = FindCase(key);
                if (c == null) continue;
                SeenBoard b;
                if (!seenBoards.TryGetValue(key, out b) || b.of != c.Pointer) seenBoards[key] = b = new SeenBoard { of = c.Pointer, pins = PinsOn(c) }; // as loaded from the host's save
                foreach (var p in b.pins.ToList())
                {
                    if (HasPin(theirs, p.id, p.keys)) continue;
                    var ev = EvidenceById(p.id);
                    if (!CanShare(ev)) continue;
                    try { removed += UnpinHere(c, ev, p.keys); } catch (Exception e) { Plugin.L.LogWarning($"[EVID] unpinning '{p.id}': {e.Message}"); }
                    NotePins(key, c, p.id);
                }
            }
            pinListCame = true;
            Plugin.L.LogInfo($"[EVID] boards of the host: {cases}, pins removed here: {removed}");
        }

        // ---------------------------------------------------------------- what a player learns

        internal static bool IsTied(Evidence ev, Evidence.DataKey a, Evidence.DataKey b)
        {
            var l = ev.GetTiedKeys(a);
            for (int i = 0; l != null && i < l.Count; i++) if (l[i] == b) return true;
            return false;
        }

        internal static bool IsDiscovered(Evidence ev, Evidence.Discovery d)
        {
            var l = ev.discoveryProgress;
            for (int i = 0; l != null && i < l.Count; i++) if (l[i] == d) return true;
            return false;
        }

        internal static void NoteLearned(CaseComponent c)
        {
            if (c == null || !GameRunning()) return; // loading a save repeats all of it
            learned[c.Pointer] = (c, Time.realtimeSinceStartup);
            if (!applyingLearned) toTell[c.Pointer] = c;
        }

        static void TellLearned()
        {
            if (toTell.Count == 0) return;
            var part = toTell.Take(LearnedBatch).ToList();
            foreach (var x in part) toTell.Remove(x.Key);
            SendLearned(part.Select(x => x.Value).ToList(), null);
        }

        static void SendLearned(List<CaseComponent> what, NetPeer to)
        {
            for (int at = 0; at < what.Count; at += LearnedBatch)
            {
                var parts = new List<byte[]>();
                foreach (var x in what.Skip(at).Take(LearnedBatch))
                {
                    var one = new NetDataWriter();
                    try { if (PutLearned(one, x)) parts.Add(one.CopyData()); } catch (Exception e) { Err.Swallow(e); }
                }
                if (parts.Count == 0) continue;
                var w = new NetDataWriter(); w.Put(MsgJob); w.Put(JLearned); w.Put(parts.Count);
                foreach (var p in parts) w.PutBytesWithLength(p);
                if (to != null) SendMsg(w, to); else SendMsg(w);
                Plugin.Dbg($"[EVID] learned: {parts.Count} pieces of evidence and facts sent");
            }
        }

        static bool PutLearned(NetDataWriter w, CaseComponent x)
        {
            var f = x.TryCast<Fact>();
            if (f != null)
            {
                if (f.isCustom || !f.isFound || f.preset == null) return false;
                w.Put(true); w.Put(f.preset.name); w.Put(f.TryCast<FactMatches>() != null ? "" : f.GetSerializedString() ?? ""); // every game finds matches by itself, and the text does not say what matches
                PutEvidenceList(w, f.fromEvidence); PutEvidenceList(w, f.toEvidence);
                return true;
            }
            var ev = x.TryCast<Evidence>();
            if (!CanShare(ev) || IsNote(ev.evID)) return false; // a note is told with its pin
            // Only details tied both ways were joined by somebody. A name always gives the first name, but not the other way round.
            var ties = new Dictionary<int, HashSet<int>>();
            if (ev.keyTies != null) foreach (var kv in ev.keyTies) ties[(int)kv.Key] = KeysOf(kv.Value);
            var pairs = new List<(int a, int b)>();
            HashSet<int> back;
            foreach (var kv in ties) foreach (int b in kv.Value) if (kv.Key < b && ties.TryGetValue(b, out back) && back.Contains(kv.Key)) pairs.Add((kv.Key, b));
            w.Put(false); PutEvidence(w, ev); w.Put(ev.isFound);
            w.Put(pairs.Count); foreach (var (a, b) in pairs) { w.Put((byte)a); w.Put((byte)b); }
            var disc = ev.discoveryProgress; int n = disc != null ? disc.Count : 0;
            w.Put(n); for (int i = 0; i < n; i++) w.Put((byte)disc[i]);
            return true;
        }

        static void PutEvidenceList(NetDataWriter w, Il2CppSystem.Collections.Generic.List<Evidence> l)
        {
            int n = l != null ? l.Count : 0;
            w.Put(n); for (int i = 0; i < n; i++) PutEvidence(w, l[i]);
        }

        /// <summary>null if something in the list is not known here.</summary>
        static List<Evidence> GetEvidenceList(NetDataReader r, Dictionary<string, string> otherIds)
        {
            var res = new List<Evidence>(); bool all = true;
            for (int n = r.GetInt(); n > 0; n--)
            {
                var (id, sig, gid) = GetEvidence(r);
                var ev = ResolveEvidence(id, sig, gid, false);
                if (ev == null) { all = false; continue; }
                res.Add(ev);
                if (ev.evID != id) otherIds[id] = ev.evID;
            }
            return all ? res : null;
        }

        static void OnLearnedMsg(NetDataReader r, int pid)
        {
            int n = r.GetInt(), done = 0;
            applyingLearned = true;
            try
            {
                for (int i = 0; i < n; i++)
                {
                    var one = new NetDataReader(r.GetBytesWithLength());
                    try { if (one.GetBool() ? ApplyFact(one) : ApplyEvidence(one)) done++; } catch (Exception e) { Err.Swallow(e); }
                }
            }
            finally { applyingLearned = false; }
            Plugin.Dbg($"[EVID] learned from player {pid}: {n}, known here {done}");
        }

        static bool ApplyEvidence(NetDataReader r)
        {
            var (id, sig, gid) = GetEvidence(r);
            var ev = ResolveEvidence(id, sig, gid, false);
            if (ev == null) return false;
            if (r.GetBool() && !ev.isFound) ev.SetFound(true);
            for (int n = r.GetInt(); n > 0; n--)
            {
                var a = (Evidence.DataKey)r.GetByte(); var b = (Evidence.DataKey)r.GetByte();
                if (!IsTied(ev, a, b)) ev.MergeDataKeys(a, b);
            }
            for (int n = r.GetInt(); n > 0; n--)
            {
                var d = (Evidence.Discovery)r.GetByte();
                if (!IsDiscovered(ev, d)) ev.AddDiscovery(d);
            }
            return true;
        }

        static bool ApplyFact(NetDataReader r)
        {
            string preset = r.GetString(), text = r.GetString();
            var otherIds = new Dictionary<string, string>();
            var from = GetEvidenceList(r, otherIds); var to = GetEvidenceList(r, otherIds);
            if (from == null || to == null || from.Count + to.Count == 0) return false;
            if (otherIds.Count > 0)
                text = Regex.Replace(text, "(?<![A-Za-z0-9-])(" + string.Join("|", otherIds.Keys.Select(Regex.Escape)) + ")(?![A-Za-z0-9])", m => otherIds[m.Value]);

            Fact same = null;
            var links = (from.Count > 0 ? from[0] : to[0]).allFacts;
            if (links != null)
                foreach (var l in links)
                {
                    var f = l != null ? l.fact : null;
                    if (f == null || f.isCustom || f.preset == null || f.preset.name != preset || !SameEvidence(f.fromEvidence, from) || !SameEvidence(f.toEvidence, to)) continue;
                    same = f;
                    if (f.GetSerializedString() == text) break;
                }
            if (same == null && text != "") same = EvidenceCreator.Instance.CreateFactFromSerializedString(text);
            if (same == null) return false;
            if (!same.isFound) same.SetFound(true);
            return true;
        }

        static bool SameEvidence(Il2CppSystem.Collections.Generic.List<Evidence> a, List<Evidence> b)
        {
            if ((a != null ? a.Count : 0) != b.Count) return false;
            for (int i = 0; i < b.Count; i++) if (a[i] == null || a[i].Pointer != b[i].Pointer) return false;
            return true;
        }
    }
}
