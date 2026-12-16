using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BepInEx;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace SodCoop
{
    // Everything worth knowing about the session right now, written to BepInEx\SodCoop-state.txt: by key (Debug/DumpKey),
    // when the logs are collected and by itself after an error. A client also compares its city with the host's.
    internal static partial class Net
    {
        static volatile string dumpWanted;
        static float autoDumpAt = -1000f;
        static bool compareOnly; // the next answer with the host's switches is only compared, nothing is changed
        static string dumpKeyName = ""; static KeyCode dumpKey;

        internal static string DumpPath { get { return Path.Combine(Paths.BepInExRootPath, "SodCoop-state.txt"); } }

        internal static string RoleName()
        {
            if (manager == null || RtMode == NetMode.Off) return "offline";
            return IsHost ? "host" : MyPid > 0 ? "client" + MyPid : "client";
        }

        // Any thread. The state itself is read on the main thread, at most once in five minutes.
        internal static void AskForDump(string why) { if (dumpWanted == null) dumpWanted = why; }

        internal static void DumpTick()
        {
            float now = Time.realtimeSinceStartup;
            string key = Plugin.CfgDumpKey.Value ?? "";
            if (key != dumpKeyName) { dumpKeyName = key; dumpKey = Enum.TryParse(key, true, out KeyCode k) ? k : KeyCode.None; }
            if (dumpKey != KeyCode.None && KeyDown(dumpKey))
            {
                DumpState("key " + dumpKeyName);
                Toast("State written to BepInEx\\SodCoop-state.txt");
            }
            if (dumpWanted != null)
            {
                string why = dumpWanted; dumpWanted = null;
                if (now - autoDumpAt > 300f) { autoDumpAt = now; DumpState(why); }
            }
        }

        // Client: the host sends its switches and loose items, what is different here goes to the log.
        // Switches are a sum there: 1 = on or open, 2, 4 and 8 = its other switches, 16 = locked, 32 = taken.
        static void AskForCompare()
        {
            compareOnly = true;
            var w = new NetDataWriter(); w.Put(MsgWorld); w.Put(WStates);
            SendMsg(w, serverPeer);
        }

        internal static void DumpState(string why)
        {
            var sb = new StringBuilder();
            void Part(string name, Action<StringBuilder> f)
            {
                sb.Append("\n[").Append(name).Append("]\n");
                try { f(sb); } catch (Exception e) { sb.Append("  not available: ").Append(e.GetType().Name).Append(": ").Append(e.Message).Append('\n'); }
            }
            sb.Append($"===== {DateTime.Now:yyyy-MM-dd HH:mm:ss} {RoleName()}, SodCoop {Plugin.ModVersion}, because of: {why} =====\n");
            Part("session", DumpSession);
            Part("me", DumpMe);
            Part("other players", DumpPlayers);
            Part("items", DumpItems);
            Part("jobs", DumpJobs);
            Part("murders", DumpMurders);
            Part("shared evidence", DumpEvidence);
            Part("traces", DumpTraces);
            Part("alarms and crime scenes", DumpPlaces);
            try
            {
                File.AppendAllText(DumpPath, sb.Append("\n").ToString());
                Plugin.L.LogInfo($"[DUMP] state written to {DumpPath} ({why})");
            }
            catch (Exception e) { Plugin.L.LogWarning("[DUMP] cannot write the state: " + e.Message); }
            if (!IsHost && helloOkFlag && serverPeer != null) AskForCompare();
        }

        internal static void DumpReset() { try { File.Delete(DumpPath); } catch (Exception e) { Err.Swallow(e); } }

        static string PlaceOf(Actor a)
        {
            if (a == null) return "?";
            var l = a.currentGameLocation; var r = a.currentRoom; Vector3 p = a.transform.position;
            return $"{(l != null ? l.name : "nowhere")}, room {(r != null ? r.roomID + " " + r.name : "-")}, at ({p.x:F1}, {p.y:F1}, {p.z:F1})";
        }

        static void DumpSession(StringBuilder s)
        {
            s.Append($"  mode {RtMode}, my number {MyPid}, world session {worldSession:x8}, downloading the save: {xferMode}, connection lost for {(lostAt >= 0f ? Time.realtimeSinceStartup - lostAt : 0f):F0} s\n");
            if (manager != null) foreach (var p in manager) s.Append($"  connection {p.Id}: {p.ConnectionState}, {LineInfo(p)}, waiting to be sent {p.GetPacketsCountInReliableQueue((byte)Lane.State, true)} state, {p.GetPacketsCountInReliableQueue((byte)Lane.Event, true)} events, {p.GetPacketsCountInReliableQueue((byte)Lane.Side, true)} other\n");
            s.Append("  autosave: ").Append(AutosaveStatus()).Append('\n');
            s.Append("  city: ").Append(Describe()).Append('\n');
            var sd = SessionData.Instance;
            if (sd != null) s.Append($"  game time {sd.gameTime:F3}, speed {sd.currentTimeSpeed}, running: {sd.play}, rain {sd.currentRain:F2}, wind {sd.currentWind:F2}, snow {sd.currentSnow:F2}\n");
        }

        static void DumpMe(StringBuilder s)
        {
            var p = Player.Instance; if (p == null) { s.Append("  not in a city\n"); return; }
            s.Append("  ").Append(PlaceOf(p)).Append('\n');
            s.Append($"  health {p.currentHealth:F2} of {p.maximumHealth:F2}, downed: {downed}, knocked out: {p.playerKOInProgress}, money {GcGet("money"):F0}, social credit {GcGet("socialCredit"):F0}\n");
            s.Append($"  breaking the law: {p.illegalStatus} (action {p.illegalActionActive}, trespassing {p.isTrespassing} level {p.trespassingEscalation}), chased by {p.persuedBy.Count}, seen by {p.witnessesToIllegalActivity.Count}\n");
            foreach (var f in StatusController.Instance.activeFineRecords) s.Append($"  fine: {f.crime} at address {f.addressID}, item {f.objectID}, confirmed: {f.confirmed}\n");
            foreach (var b in CityBuildings.Instance.buildingDirectory) if (b != null && b.wantedInBuilding > SessionData.Instance.gameTime) s.Append($"  wanted in building {b.buildingID} {b.name} until {b.wantedInBuilding:F2}\n");
            foreach (var kv in GameplayController.Instance.guestPasses) s.Append($"  guest pass: {kv.Key.name} until {PassEnd(kv.Value.x, kv.Value.y):F2}\n");
            foreach (var x in FirstPersonItemController.Instance.slots) { var it = x.GetInteractable(); if (it != null) s.Append($"  carries {PresetNameOf(it)} {GidOf(it)}\n"); }
            var ic = InteractionController.Instance;
            s.Append($"  dialog open: {ic.dialogMode}{(ic.talkingTo != null ? " with " + PresetNameOf(ic.talkingTo) : "")}, locked to: {(ic.lockedInInteraction != null ? PresetNameOf(ic.lockedInInteraction) : "nothing")}\n");
        }

        static void DumpPlayers(StringBuilder s)
        {
            SyncCur();
            if (players.Count == 0) s.Append("  nobody\n");
            foreach (var rp in players)
            {
                s.Append($"  player {rp.pid} '{rp.nick}': at {rp.targetPos}, downed: {rp.downed}, holds '{rp.remoteItem}', avatar: {rp.avatar != null}, packets vary by {rp.clock.Jitter:F0} ms, puppet citizen {PuppetIdOf(rp)}\n");
                if (!IsHost) continue;
                var c = PuppetOf(rp);
                if (c != null) s.Append($"    puppet: {PlaceOf(c)}; chased by {c.persuedBy.Count}, seen by {c.witnessesToIllegalActivity.Count}\n");
                s.Append($"    breaking the law: action {rp.illAction}, trespassing {rp.illTres} level {rp.illEsc}\n");
                ProfileData pd; if (profiles.TryGetValue(rp.profileId ?? "", out pd)) s.Append($"    saved progress: money {pd.money}, items {pd.items.Count}, fines {pd.fines.Count}, wanted in {pd.wanted.Count} buildings, passes {pd.passes.Count}\n");
            }
        }

        static void DumpItems(StringBuilder s)
        {
            s.Append($"  in the city {CityData.Instance.interactableDirectory.Count}, next number {Interactable.worldAssignID}, numbers from the host's save end at {hostSaveIdEnd}\n");
            s.Append($"  changed since loading {dirtyItems.Count}, gone {goneItems.Count}, waiting to be applied {worldQueue.Count}, known under another number {idMap.Count}, hidden {hiddenItems.Count}\n");
            foreach (int g in hiddenItems.Keys) { var it = ResolveIdRaw(g); s.Append($"  hidden: {g} {PresetNameOf(it)}\n"); }
            foreach (var kv in takenBy) s.Append($"  {(kv.Value < 0 ? "broken" : "carried by player " + kv.Value)}: {kv.Key} {PresetNameOf(FindById(kv.Key))}\n");
        }

        static void DumpJobs(StringBuilder s)
        {
            foreach (var kv in SideJobController.Instance.allJobsDictionary)
            {
                var j = kv.Value; if (j == null || !j.accepted) continue;
                s.Append($"  job {j.jobID} {(j.preset != null ? j.preset.name : "?")}: {j.state}, phase {j.phase}\n");
                var c = j.thisCase;
                if (c != null && c.currentActiveObjectives != null) foreach (var o in c.currentActiveObjectives) if (o != null && o.queueElement != null) s.Append($"    objective '{o.queueElement.entryRef}', done: {o.isComplete}\n");
            }
        }

        static void DumpMurders(StringBuilder s)
        {
            var mc = MurderController.Instance;
            if (mc.activeMurders != null) foreach (var m in mc.activeMurders) if (m != null) s.Append($"  murder {m.murderID}: {m.state}, victim {m.victimID}, place {(m.location != null ? m.location.name : "-")}\n");
            s.Append($"  next victim chosen: {mc.currentVictim != null}, my case open: {mc.currentActiveCase != null}\n");
        }

        static void DumpTraces(StringBuilder s)
        {
            var gc = GameplayController.Instance;
            int calls = 0, sales = 0, prints = 0;
            foreach (var b in CityBuildings.Instance.buildingDirectory) if (b != null && b.callLog != null) calls += b.callLog.Count;
            foreach (var c in CityData.Instance.companyDirectory) if (c != null && c.sales != null) sales += c.sales.Count;
            foreach (var i in CityData.Instance.interactableDirectory) if (i != null && i.df != null) prints += i.df.Count;
            s.Append($"  footprints {gc.footprintsList.Count}, prints on items {prints}, blood {gc.spatter.Count}, calls {calls}, sales {sales}, mail threads {gc.messageThreads.Count}\n");
            s.Append($"  newspaper of {NewspaperController.Instance.currentState.time:F2} ({NewspaperController.Instance.currentState.seed}), kept for who joins {recordLog.Count}, memory of citizen {memoryOf}, items to come {itemsToCome.Count}\n");
            int inBins = 0; foreach (var b in bins) if (b != null) inBins += BinContent(b).Count;
            s.Append($"  bins {bins.Count} with {inBins} things in them, bins told {binsSent}, heard {binsApplied}\n");
            var me = Player.Instance;
            if (me != null) s.Append($"  keyring: doors {(me.keyring != null ? me.keyring.Count : 0)}, items {(me.playerKeyringInt != null ? me.playerKeyringInt.Count : 0)}, own apartments kept private {PrivateAddresses().Count}\n");
            foreach (var h in CityData.Instance.citizenDirectory) if (h != null && h.isDead && h.death != null) s.Append($"  dead: {h.humanID}, killer {h.death.killer}, weapon {h.death.weapon}, time {h.death.time:F2}, wounds {(h.currentWounds != null ? h.currentWounds.Count : 0)}\n");
        }

        static void DumpEvidence(StringBuilder s)
        {
            s.Append($"  pin list from the host came: {pinListCame}, pins waiting for their case {waitingPins.Count}, copies of items {evCopies.Count}, learned {learned.Count}, not told yet {toTell.Count}\n");
            foreach (var (key, c) in SharedCases())
            {
                s.Append($"  case {key} '{c.name}'\n");
                foreach (var p in PinsOn(c)) { var ev = EvidenceById(p.id); s.Append($"    pin {p.id} {(ev != null ? ev.name + ", item " + EvidenceGid(ev) : "unknown")}, details {string.Join(" ", p.keys)}{(p.crossed ? ", crossed out" : "")}{(p.text != "" ? ", " + p.text.Length + " letters" : "")}\n"); }
            }
        }

        static void DumpPlaces(StringBuilder s)
        {
            foreach (var b in CityBuildings.Instance.buildingDirectory)
            {
                if (b == null || !b.alarmActive) continue;
                var who = new List<string>(); foreach (var t in b.alarmTargets) who.Add(AlarmTargetLabel(t));
                s.Append($"  alarm in building {b.buildingID} {b.name}, mode {b.targetMode}, after: {string.Join(", ", who)}\n");
            }
            foreach (var x in AlarmAddresses()) if (x.a.alarmActive) s.Append($"  alarm at {x.a.name}, mode {x.a.targetMode}\n");
            foreach (var l in CityData.Instance.gameLocationDirectory) if (l != null && l.isCrimeScene) s.Append($"  crime scene: {l.name}\n");
            foreach (var kv in GameplayController.Instance.enforcerCalls) s.Append($"  police on the way to {kv.Key.name}\n");
        }
    }
}
