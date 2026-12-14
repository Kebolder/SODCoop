using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Net;
using System.Net.Sockets;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using LiteNetLib;
using LiteNetLib.Utils;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppInterop.Runtime.Injection;
using UnityEngine;

namespace SodCoop
{
    internal static partial class Net
    {
        static readonly System.Collections.Generic.Dictionary<int, int> printSent = PerSave.New<System.Collections.Generic.Dictionary<int, int>>();
        static readonly System.Collections.Generic.HashSet<int> printAsked = PerSave.New<System.Collections.Generic.HashSet<int>>();
        static readonly System.Collections.Generic.Dictionary<int, int> printFromHost = PerSave.New<System.Collections.Generic.Dictionary<int, int>>();

        static void AssignPrintLetter(Human h)
        {
            var gc = GameplayController.Instance;
            if (gc == null || h == null) return;
            h.fingerprintLoop = gc.printsLetterLoop;
            gc.printsLetterLoop = gc.printsLetterLoop + 1;
            Plugin.L.LogInfo($"[PRINTS] citizen {h.humanID}: fingerprints found by another player, letter no. {h.fingerprintLoop}");
        }

        static void ApplyPrintLetter(int hid, int loop)
        {
            printFromHost[hid] = loop;
            Human h;
            if (!CityData.Instance.GetHuman(hid, out h, false) || h == null) return;
            if (h.fingerprintLoop != loop)
            {
                foreach (var c in CityData.Instance.citizenDirectory) if (c != null && c.humanID != hid && c.fingerprintLoop == loop && !printFromHost.ContainsKey(c.humanID)) { c.fingerprintLoop = -1; printAsked.Remove(c.humanID); }
                h.fingerprintLoop = loop;
            }
            var gc = GameplayController.Instance;
            if (gc != null && gc.printsLetterLoop <= loop) gc.printsLetterLoop = loop + 1;
        }

        static void PrintLettersTick()
        {
            var dir = CityData.Instance != null ? CityData.Instance.citizenDirectory : null;
            if (dir == null) return;
            if (IsHost)
            {
                var w = new NetDataWriter(); w.Put(MsgJob); w.Put((byte)12);
                var fresh = new System.Collections.Generic.List<(int, int)>();
                foreach (var c in dir)
                {
                    if (c == null || c.fingerprintLoop < 0) continue;
                    int old; if (printSent.TryGetValue(c.humanID, out old) && old == c.fingerprintLoop) continue;
                    printSent[c.humanID] = c.fingerprintLoop; fresh.Add((c.humanID, c.fingerprintLoop));
                }
                if (fresh.Count == 0) return;
                w.Put(fresh.Count); foreach (var x in fresh) { w.Put(x.Item1); w.Put(x.Item2); }
                SendMsg(w);
            }
            else
            {
                foreach (var c in dir)
                {
                    if (c == null || c.fingerprintLoop < 0 || printFromHost.ContainsKey(c.humanID) || !printAsked.Add(c.humanID)) continue;
                    var w = new NetDataWriter(); w.Put(MsgJob); w.Put((byte)13); w.Put(c.humanID);
                    SendMsg(w);
                }
            }
        }

        static void SendPrintSnapshot(NetPeer peer)
        {
            var dir = CityData.Instance != null ? CityData.Instance.citizenDirectory : null;
            if (dir == null) return;
            var l = new System.Collections.Generic.List<(int, int)>();
            foreach (var c in dir) if (c != null && c.fingerprintLoop >= 0) l.Add((c.humanID, c.fingerprintLoop));
            var w = new NetDataWriter(); w.Put(MsgJob); w.Put((byte)12); w.Put(l.Count);
            foreach (var x in l) { w.Put(x.Item1); w.Put(x.Item2); }
            SendMsg(w, peer);
        }

        static void EnsureAcceptSent(int jobId)
        {
            var j = JobById(jobId);
            if (j != null && j.accepted && !jobAcceptSent.Contains(jobId)) OnJobAccepted(j);
        }

        internal static void OnObjectiveAdded(Case c, object[] a)
        {
            if (applyingJob || c == null || RtMode == NetMode.Off || !Plugin.CfgJobSync.Value || manager == null || manager.ConnectedPeersCount == 0) return;
            int jobId = c.jobReference;
            if (jobId <= 0) return;
            EnsureAcceptSent(jobId);
            var t = a[1] as Objective.ObjectiveTrigger;
            var w = new NetDataWriter(); w.Put(MsgJob); w.Put((byte)10); w.Put(jobId);
            PutJobChoices(w, JobById(jobId));
            w.Put((string)a[0] ?? "");
            w.Put(t != null);
            if (t != null)
            {
                w.Put((int)t.triggerType); w.Put(t.forceProgressAmount); w.Put(t.progressAdd); w.Put(t.name ?? ""); w.Put(t.hightlightAction ?? ""); w.Put(t.orTrigger);
                w.Put(t.roomID); w.Put(t.interactableID); w.Put(t.evidenceID ?? ""); w.Put(t.nodeCoord.x); w.Put(t.nodeCoord.y); w.Put(t.nodeCoord.z);
                w.Put(t.doorID); w.Put(t.addressID); w.Put(t.streetID); w.Put(t.jobID); w.Put(t.position.x); w.Put(t.position.y); w.Put(t.position.z);
            }
            var pp = (Vector3)a[3];
            w.Put((bool)a[2]); w.Put(pp.x); w.Put(pp.y); w.Put(pp.z); w.Put(Convert.ToInt32(a[4])); w.Put(Convert.ToInt32(a[5])); w.Put((float)a[6]);
            w.Put((bool)a[7]); w.Put((string)a[8] ?? ""); w.Put((bool)a[9]); w.Put((bool)a[10]); w.Put((bool)a[12]); w.Put((bool)a[14]);
            w.Put(a.Length > 15 ? a[15] as string ?? "" : ""); // the question of the case form this objective follows
            SendMsg(w);
            Plugin.L.LogInfo($"[JOB] job {jobId}: new objective '{a[0]}', telling the others");
        }

        internal static bool HasObjective(Case c, string entry, bool done)
        {
            if (c == null || string.IsNullOrEmpty(entry)) return false;
            foreach (var lst in new[] { c.currentActiveObjectives, c.inactiveCurrentObjectives, c.waitForObjectives, c.endedObjectives })
            {
                if (lst == null) continue;
                foreach (var o in lst)
                {
                    if (o == null || o.queueElement == null || o.queueElement.entryRef != entry) continue;
                    if (o.isComplete) { if (done) return true; }
                    else if (!o.isCancelled) return true;
                }
            }
            return false;
        }

        static void AddObjectiveHere(RP rp, NetDataReader r)
        {
            int jobId = r.GetInt();
            int pid = rp != null ? rp.pid : 0;
            var j = JobById(jobId);
            ApplyJobChoices(r, j, pid);
            string entry = r.GetString();
            Objective.ObjectiveTrigger t = null;
            if (r.GetBool())
            {
                var type = (Objective.ObjectiveTriggerType)r.GetInt(); bool force = r.GetBool(); float add = r.GetFloat(); string name = r.GetString(); string hl = r.GetString(); bool or = r.GetBool();
                int room = r.GetInt(), inter = r.GetInt(); string ev = r.GetString(); var node = new Vector3Int(r.GetInt(), r.GetInt(), r.GetInt());
                int door = r.GetInt(), addr = r.GetInt(), street = r.GetInt(), tj = r.GetInt(); var pos = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
                t = new Objective.ObjectiveTrigger(type, name, force, add, null, null, null, null, null, null, j, hl, or, pos);
                t.roomID = room; t.interactableID = inter; t.evidenceID = ev; t.nodeCoord = node; t.doorID = door; t.addressID = addr; t.streetID = street; t.jobID = tj;
            }
            bool usePointer = r.GetBool(); var pp = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
            var icon = (InterfaceControls.Icon)r.GetInt(); var act = (Objective.OnCompleteAction)r.GetInt(); float delay = r.GetFloat();
            bool removePrev = r.GetBool(); string chapter = r.GetString(); bool silent = r.GetBool(); bool crouch = r.GetBool(); bool bottom = r.GetBool(); bool parsing = r.GetBool();
            string question = r.AvailableBytes > 0 ? r.GetString() : "";
            var c = j != null ? j.thisCase : null;
            if (c == null) { Plugin.L.LogInfo($"[JOB] job {jobId}: objective '{entry}' from player {pid} - I have not taken the job"); return; }
            bool haveOpen = false; try { haveOpen = HasObjective(c, entry, false); } catch (Exception __e) { Err.Swallow(__e); }
            if (!haveOpen && !MirrorJobs)
            {
                pendingObjectives.RemoveAll(x => x.job == jobId && x.entry == entry);
                pendingObjectives.Add((jobId, entry, Time.realtimeSinceStartup + 4f, () => ApplyRemoteObjective(j, c, pid, entry, t, usePointer, pp, icon, act, delay, removePrev, chapter, silent, crouch, bottom, parsing, question)));
                Plugin.L.LogInfo($"[JOB] job {jobId}: objective '{entry}' from player {pid} - waiting to see if my game adds it");
                return;
            }
            ApplyRemoteObjective(j, c, pid, entry, t, usePointer, pp, icon, act, delay, removePrev, chapter, silent, crouch, bottom, parsing, question);
        }

        static readonly System.Collections.Generic.HashSet<int> hudNoted = PerSave.New<System.Collections.Generic.HashSet<int>>();
        static float hudAt;
        static string hudLast = "";

        internal static void NoteJobObjective(Case c)
        {
            if (c != null && c.jobReference > 0 && RtMode != NetMode.Off) hudNoted.Add(c.jobReference);
        }

        // The game throws a new objective away when its case is not the selected one, because alone that never happens. Here the other
        // player may move the job on, so it is kept for when the case is selected.
        static readonly System.Collections.Generic.List<(Case c, string entry, float until)> keepObjectives = PerSave.New<System.Collections.Generic.List<(Case c, string entry, float until)>>();

        internal static void KeepObjective(Case c, string entry)
        {
            var sel = CasePanelController.Instance != null ? CasePanelController.Instance.activeCase : null;
            if (RtMode == NetMode.Off || c == null || c.caseStatus >= Case.CaseStatus.submitted || string.IsNullOrEmpty(entry) || (sel != null && sel.Pointer == c.Pointer)) return;
            keepObjectives.Add((c, entry, Time.realtimeSinceStartup + 15f));
        }

        static void KeepObjectivesTick()
        {
            for (int i = keepObjectives.Count - 1; i >= 0; i--)
            {
                var (c, entry, until) = keepObjectives[i];
                Objective lost = null; bool have = false;
                foreach (var o in c.endedObjectives) if (o != null && !o.isComplete && !o.isCancelled && o.queueElement != null && o.queueElement.entryRef == entry) lost = o;
                foreach (var l in new[] { c.currentActiveObjectives, c.inactiveCurrentObjectives }) foreach (var o in l) if (o != null && !o.isComplete && !o.isCancelled && o.queueElement != null && o.queueElement.entryRef == entry) have = true;
                if (lost != null && !have) { c.inactiveCurrentObjectives.Add(lost); Plugin.L.LogInfo($"[JOB] case '{c.name}' (job {c.jobReference}) is not selected: objective '{entry}' kept for later"); }
                if (lost != null || have || Time.realtimeSinceStartup > until) keepObjectives.RemoveAt(i);
            }
        }

        internal static void OnObjectiveCancel(Objective o)
        {
            if (o == null || o.isCancelled || o.isComplete || RtMode == NetMode.Off) return;
            var c = o.thisCase;
            if (c == null || c.jobReference <= 0) return;
            Plugin.L.LogInfo($"[HUD] job {c.jobReference}: objective '{o.name}' cancelled{(applyingJob ? " (while applying from another player)" : " by the game")}");
        }

        static int OpenObjectives(Case c, System.Text.StringBuilder names)
        {
            int n = 0;
            if (c == null) return 0;
            foreach (var lst in new[] { c.currentActiveObjectives, c.inactiveCurrentObjectives })
            {
                if (lst == null) continue;
                foreach (var o in lst)
                    if (o != null && !o.isComplete && !o.isCancelled) { n++; if (names != null) names.Append(names.Length > 0 ? ", " : "").Append(o.name); }
            }
            return n;
        }

        static void ObjectiveHudTick()
        {
            if (Time.realtimeSinceStartup < hudAt) return;
            hudAt = Time.realtimeSinceStartup + 1f;
            KeepObjectivesTick();
            var cp = CasePanelController.Instance;
            if (cp == null || cp.activeCases == null) return;
            if (hudNoted.Count > 0)
            {
                var ids = new System.Collections.Generic.List<int>(hudNoted); hudNoted.Clear();
                foreach (int id in ids)
                {
                    var j = JobById(id); var c = j != null ? j.thisCase : null;
                    if (c == null || !j.accepted || j.state == SideJob.JobState.ended || cp.activeCase != null || OpenObjectives(c, null) == 0) continue; // another selected case is the player's own choice
                    bool listed = false; foreach (var x in cp.activeCases) if (x != null && x.Pointer == c.Pointer) { listed = true; break; }
                    if (!listed) continue;
                    cp.SetActiveCase(c);
                    Plugin.L.LogInfo($"[HUD] job {id}: new objective and no case selected - making the job's case '{c.name}' active so the objectives show on screen");
                }
            }
            var sb = new System.Text.StringBuilder();
            var ac = cp.activeCase;
            sb.Append("active case '").Append(ac != null ? ac.name : "none").Append("' (job ").Append(ac != null ? ac.jobReference : 0).Append(")");
            var ctl = SideJobController.Instance;
            if (ctl != null && ctl.allJobsDictionary != null)
                foreach (var kv in ctl.allJobsDictionary)
                {
                    var j = kv.Value;
                    if (j == null || !j.accepted || j.state == SideJob.JobState.ended || j.thisCase == null) continue;
                    var names = new System.Text.StringBuilder();
                    int n = OpenObjectives(j.thisCase, names);
                    sb.Append("; job ").Append(j.jobID).Append(" phase ").Append(j.phase).Append(": objectives ").Append(n).Append(" [").Append(names).Append("]");
                }
            string st = sb.ToString();
            if (st != hudLast) { hudLast = st; Plugin.L.LogInfo("[HUD] " + st); }
        }

        static readonly System.Collections.Generic.List<(int job, string entry, float at, Action apply)> pendingObjectives = PerSave.New<System.Collections.Generic.List<(int job, string entry, float at, Action apply)>>();

        static void PendingObjectivesTick(int flushJob = 0)
        {
            if (pendingObjectives.Count == 0) return;
            float now = Time.realtimeSinceStartup;
            var due = pendingObjectives.FindAll(x => x.at <= now || x.job == flushJob);
            if (due.Count == 0) return;
            pendingObjectives.RemoveAll(x => x.at <= now || x.job == flushJob);
            foreach (var x in due)
            {
                try { x.apply(); } catch (Exception e) { Plugin.L.LogWarning($"[JOB] objective '{x.entry}' of job {x.job}: {e.Message}"); }
            }
        }

        static void ApplyRemoteObjective(SideJob j, Case c, int pid, string entry, Objective.ObjectiveTrigger t, bool usePointer, Vector3 pp, InterfaceControls.Icon icon,
            Objective.OnCompleteAction act, float delay, bool removePrev, string chapter, bool silent, bool crouch, bool bottom, bool parsing, string question)
        {
            int jobId = j.jobID;
            if (j.thisCase != c || j.state == SideJob.JobState.ended) return;
            bool mineOpen = false; try { mineOpen = HasObjective(c, entry, false); } catch (Exception __e) { Err.Swallow(__e); }
            if (mineOpen && (IsHost || pid != 0)) { Plugin.L.LogInfo($"[JOB] job {jobId}: objective '{entry}' from player {pid} - my game set its own, keeping it"); return; }
            bool doneHere = false; try { doneHere = HasObjective(c, entry, true) && !mineOpen; } catch (Exception __e) { Err.Swallow(__e); }
            if (doneHere) { Plugin.L.LogInfo($"[JOB] job {jobId}: objective '{entry}' from player {pid} - already completed here, not adding it again"); return; }
            if (t != null && t.interactableID != 0 && t.interactableID != -1 && !IsHost && pid == 0)
            {
                Interactable tgt = null;
                if (!idMap.TryGetValue(t.interactableID | SideOf(0), out tgt) || tgt == null) tgt = FindById(t.interactableID);
                if (tgt != null) t.interactableID = tgt.id;
                else
                {
                    bool haveMine = false;
                    foreach (var lst in new[] { c.currentActiveObjectives, c.inactiveCurrentObjectives })
                        if (lst != null) foreach (var o in lst) if (o != null && !o.isComplete && o.queueElement != null && o.queueElement.entryRef == entry) haveMine = true;
                    if (haveMine) { Plugin.L.LogInfo($"[JOB] job {jobId}: host's objective '{entry}' points to its item {t.interactableID}, which I do not have - keeping mine"); return; }
                }
            }
            applyingJob = true;
            try
            {
                if (t != null) t.SetupNonSerialized();
                if (!IsHost && pid == 0)
                {
                    int removed = 0;
                    foreach (var lst in new[] { c.currentActiveObjectives, c.inactiveCurrentObjectives })
                    {
                        if (lst == null) continue;
                        var mine = new System.Collections.Generic.List<Objective>();
                        foreach (var o in lst) if (o != null && !o.isComplete && o.queueElement != null && o.queueElement.entryRef == entry) mine.Add(o);
                        foreach (var o in mine) { try { o.Remove(); removed++; } catch (Exception __e) { Err.Swallow(__e); } }
                    }
                    if (removed > 0) Plugin.L.LogInfo($"[JOB] job {jobId}: my objective '{entry}' replaced by the host's");
                }
                CallAddObjective(c, entry, t, usePointer, pp, icon, act, delay, removePrev, chapter, silent, crouch, j, bottom, false, parsing, question);
                Plugin.L.LogInfo($"[JOB] job {jobId}: objective '{entry}' from player {pid} handed to the game (the game will not add a duplicate)");
            }
            catch (Exception e) { Plugin.L.LogWarning($"[JOB] objective '{entry}' of job {jobId}: {e.Message}"); }
            finally { applyingJob = false; }
        }

        static System.Reflection.MethodInfo addObjMethod;
        static bool addObjLooked;

        internal static System.Reflection.MethodInfo AddObjectiveMethod()
        {
            if (addObjLooked) return addObjMethod;
            addObjLooked = true;
            foreach (var m in typeof(Case).GetMethods())
            {
                if (m.Name != "AddObjective") continue;
                var ps = m.GetParameters();
                if (ps.Length < 2 || ps[1].ParameterType != typeof(Objective.ObjectiveTrigger)) continue;
                if (addObjMethod == null || ps.Length > addObjMethod.GetParameters().Length) addObjMethod = m;
            }
            if (addObjMethod == null) Plugin.L.LogWarning("[JOB] Case.AddObjective not found - job objectives will not sync");
            else
            {
                var names = new System.Collections.Generic.List<string>();
                foreach (var p in addObjMethod.GetParameters()) names.Add(p.Name);
                Plugin.L.LogInfo($"[JOB] Case.AddObjective: parameters {names.Count} ({string.Join(", ", names)})");
            }
            return addObjMethod;
        }

        static void CallAddObjective(Case c, string entry, Objective.ObjectiveTrigger t, bool usePointer, Vector3 pp, InterfaceControls.Icon icon,
            Objective.OnCompleteAction act, float delay, bool removePrev, string chapter, bool silent, bool crouch, SideJob j, bool bottom, bool ignoreDup, bool parsing, string question)
        {
            var m = AddObjectiveMethod();
            if (m == null) throw new MissingMethodException("Case.AddObjective");
            var known = new System.Collections.Generic.Dictionary<string, object>
            {
                ["entryRef"] = entry, ["trigger"] = t, ["usePointer"] = usePointer, ["pointerPosition"] = pp, ["useIcon"] = icon,
                ["onCompleteAction"] = act, ["delay"] = delay, ["removePrevious"] = removePrev, ["chapterString"] = chapter, ["isSilent"] = silent,
                ["allowCrouchPromt"] = crouch, ["jobRef"] = j, ["forceBottomOfList"] = bottom, ["ignoreDuplicates"] = ignoreDup, ["useParsing"] = parsing, ["resolveQ"] = question
            };
            var ordered = new object[] { entry, t, usePointer, pp, icon, act, delay, removePrev, chapter, silent, crouch, j, bottom, ignoreDup, parsing, question };
            var ps = m.GetParameters();
            var args = new object[ps.Length];
            for (int i = 0; i < ps.Length; i++)
            {
                object v;
                if (known.TryGetValue(ps[i].Name ?? "", out v)) { args[i] = v; continue; }
                if (ps.Length == ordered.Length) { args[i] = ordered[i]; continue; }
                var pt = ps[i].ParameterType;
                if (ps[i].HasDefaultValue && ps[i].DefaultValue != null && !(ps[i].DefaultValue is DBNull)) args[i] = ps[i].DefaultValue;
                else args[i] = pt.IsValueType ? Activator.CreateInstance(pt) : null;
            }
            m.Invoke(c, args);
        }

        internal static void OnObjectiveCompleted(Objective o)
        {
            if (applyingJob || o == null || RtMode == NetMode.Off || !Plugin.CfgJobSync.Value) return;
            var c = o.thisCase;
            int jobId = c != null ? c.jobReference : 0;
            if (jobId <= 0 || string.IsNullOrEmpty(o.name)) return;
            if (o.queueElement != null && IsRewardObjective(o.queueElement.entryRef)) return;
            EnsureAcceptSent(jobId);
            Plugin.L.LogInfo($"[JOB] job {jobId}: objective '{o.name}' completed here, telling the others");
            if (manager == null || manager.ConnectedPeersCount == 0) return;
            var w = new NetDataWriter(); w.Put(MsgJob); w.Put((byte)9); w.Put(jobId); w.Put(o.name);
            PutJobChoices(w, JobById(jobId));
            SendMsg(w);
        }

        static readonly System.Collections.Generic.List<(int job, string name, int pid, float until)> pendingCompletes = PerSave.New<System.Collections.Generic.List<(int job, string name, int pid, float until)>>();

        static void PendingCompletesTick()
        {
            if (pendingCompletes.Count == 0) return;
            float now = Time.realtimeSinceStartup;
            for (int i = pendingCompletes.Count - 1; i >= 0; i--)
            {
                var x = pendingCompletes[i];
                var j = JobById(x.job);
                if (j == null || j.state == SideJob.JobState.ended) { pendingCompletes.RemoveAt(i); continue; }
                if (CompleteObjectiveHere(x.job, x.name, x.pid, true)) { pendingCompletes.RemoveAt(i); continue; }
                if (now > x.until)
                {
                    pendingCompletes.RemoveAt(i);
                    Plugin.L.LogWarning($"[JOB] job {x.job}: objective '{x.name}' of player {x.pid} never appeared on my side within 15 s");
                }
            }
        }

        static bool CompleteObjectiveHere(int jobId, string name, int pid, bool retry = false)
        {
            var j = JobById(jobId);
            var c = j != null ? j.thisCase : null;
            if (c == null)
            {
                if (retry) return false;
                pendingCompletes.Add((jobId, name, pid, Time.realtimeSinceStartup + 15f));
                Plugin.L.LogInfo($"[JOB] job {jobId}: objective '{name}' of player {pid} - I have not taken the job, waiting");
                return false;
            }
            var found = new System.Collections.Generic.List<Objective>();
            foreach (var lst in new[] { c.currentActiveObjectives, c.inactiveCurrentObjectives })
                if (lst != null) foreach (var o in lst) if (o != null && !o.isComplete && !o.isCancelled && o.name == name) found.Add(o);
            if (found.Count == 0 && pendingObjectives.Exists(x => x.job == jobId))
            {
                PendingObjectivesTick(jobId);
                foreach (var lst in new[] { c.currentActiveObjectives, c.inactiveCurrentObjectives })
                    if (lst != null) foreach (var o in lst) if (o != null && !o.isComplete && !o.isCancelled && o.name == name) found.Add(o);
            }
            if (found.Count == 0)
            {
                bool doneAlready = false;
                foreach (var lst in new[] { c.currentActiveObjectives, c.inactiveCurrentObjectives, c.endedObjectives })
                    if (lst != null) foreach (var o in lst) if (o != null && o.isComplete && o.name == name) doneAlready = true;
                if (doneAlready) return true;
                if (!retry)
                {
                    pendingCompletes.Add((jobId, name, pid, Time.realtimeSinceStartup + 15f));
                    Plugin.L.LogInfo($"[JOB] job {jobId}: objective '{name}' of player {pid} - I do not have it yet, will complete it when it appears");
                }
                return false;
            }
            applyingJob = true;
            try { foreach (var o in found) o.Complete(); }
            catch (Exception e) { Plugin.L.LogWarning($"[JOB] objective of job {jobId}: {e.Message}"); }
            finally { applyingJob = false; }
            Plugin.L.LogInfo($"[JOB] job {jobId}: objective '{name}' completed (by player {pid}){(retry ? " - waited for it to appear here" : "")}");
            return true;
        }

        internal static void OnJobInfoAcquired(SideJob j, string msg)
        {
            Plugin.L.LogInfo($"[JOB] job {j.jobID}: job giver heard out" + (applyingJob ? " (from another player)" : ", telling the others"));
            if (applyingJob || manager == null || manager.ConnectedPeersCount == 0 || !Plugin.CfgJobSync.Value) return;
            var w = new NetDataWriter(); w.Put(MsgJob); w.Put((byte)7); w.Put(j.jobID); w.Put(msg ?? "");
            SendMsg(w);
        }

        static readonly System.Collections.Generic.Dictionary<int, (string msg, int pid, float at)> pendingJobInfo = PerSave.New<System.Collections.Generic.Dictionary<int, (string msg, int pid, float at)>>();

        static void QueueJobInfo(int jobId, string msg, int pid)
        {
            if (!pendingJobInfo.ContainsKey(jobId)) Plugin.L.LogInfo($"[JOB] job {jobId}: info from player {pid} - will use it if I do not hear out the job giver myself");
            pendingJobInfo[jobId] = (msg, pid, Time.realtimeSinceStartup + (PlayerOnPhone() ? 10f : 1.5f));
        }

        static bool PlayerOnPhone()
        {
            try
            {
                var tc = TelephoneController.Instance;
                if (tc != null && tc.activeCalls != null)
                    foreach (var c in tc.activeCalls) if (c != null && ((c.callerNS != null && c.callerNS.isPlayer) || (c.recevierNS != null && c.recevierNS.isPlayer))) return true;
            }
            catch (Exception __e) { Err.Swallow(__e); }
            return false;
        }

        static float nextJobInfoAt; // the game drops the objectives of a second job heard out right after another one

        static void PendingJobInfoTick()
        {
            float now = Time.realtimeSinceStartup;
            if (pendingJobInfo.Count == 0 || now < nextJobInfoAt) return;
            foreach (var id in new System.Collections.Generic.List<int>(pendingJobInfo.Keys))
            {
                var p = pendingJobInfo[id];
                if (now < p.at) continue;
                var j = JobById(id);
                if (j == null || j.knowHandInLocation || j.state == SideJob.JobState.ended) { pendingJobInfo.Remove(id); continue; }
                if (PlayerOnPhone()) { pendingJobInfo[id] = (p.msg, p.pid, now + 3f); continue; }
                if (!IsHost && j.accepted)
                {
                    try { j.GameWorldLoop(); } catch (Exception __e) { Err.Swallow(__e); }
                    if (j.knowHandInLocation) { pendingJobInfo.Remove(id); Plugin.L.LogInfo($"[JOB] job {id}: I heard out the job giver myself, the other info is not needed"); continue; }
                }
                pendingJobInfo.Remove(id);
                AcquireJobInfoHere(j, p.msg, p.pid > 0 ? "player " + p.pid + " called the client" : "the host heard out the job giver");
                if (j.knowHandInLocation) Toast($"{PlayerLabel(p.pid)} called the client: the job details are on your case board.");
                nextJobInfoAt = now + 1f;
                return;
            }
        }

        static void AcquireJobInfoHere(SideJob j, string msg, string why)
        {
            if (j == null || j.knowHandInLocation) return;
            if (!j.accepted || j.thisCase == null) { Plugin.L.LogWarning($"[JOB] job {j.jobID}: job giver was heard out ({why}), but I have not taken the job"); return; }
            applyingJob = true;
            try { j.OnAcquireJobInfo(msg ?? ""); Plugin.L.LogInfo($"[JOB] job {j.jobID}: job giver's evidence handed out ({why})"); }
            catch (Exception e) { Plugin.L.LogWarning($"[JOB] job giver's evidence of job {j.jobID}: {e}"); }
            finally { applyingJob = false; }
        }

        static void UpdateJob(SideJob cur, SideJob nj)
        {
            if (nj.postID != cur.postID)
            {
                RemoveOwnPost(cur, nj.postID);
                cur.postID = nj.postID;
                try { Interactable p; if (nj.postID > 0 && CityData.Instance.savableInteractableDictionary.TryGetValue(nj.postID, out p)) cur.post = p; } catch (Exception __e) { Err.Swallow(__e); }
            }
            if (nj.knowHandInLocation && !cur.knowHandInLocation) QueueJobInfo(cur.jobID, nj.jobInfoDialogMsg, 0);
            if (MirrorJobs && cur.accepted && cur.state != SideJob.JobState.ended)
            {
                if (cur.phase != nj.phase) Plugin.L.LogInfo($"[JOB] job {cur.jobID}: phase {cur.phase} -> {nj.phase}, same as host");
                cur.phase = nj.phase; cur.phaseChange = nj.phase;
            }
            else if (!IsHost && nj.knowHandInLocation) CatchUpPhase(cur, nj.phase, "host");
            try { SyncJobDialogs(cur, nj); } catch (Exception e) { Plugin.L.LogWarning($"[JOB] dialog lines of job {cur.jobID}: {e.Message}"); }
            if (nj.state != cur.state)
            {
                applyingJob = true;
                try
                {
                    if (nj.state == SideJob.JobState.ended) cur.End();
                    else cur.SetJobState(nj.state, true);
                }
                catch (Exception e) { Plugin.L.LogWarning($"[JOB] state of job {cur.jobID}: {e.Message}"); }
                finally { applyingJob = false; }
                Plugin.L.LogInfo($"[JOB] job {cur.jobID}: {nj.state}");
            }
        }

        static void SyncJobDialogs(SideJob cur, SideJob nj)
        {
            if (IsHost || cur == null || nj == null || nj.dialog == null || cur.state == SideJob.JobState.ended) return;
            foreach (var d in nj.dialog) AddJobDialogHere(cur, d, "same as host");
        }

        static void AddJobDialogHere(SideJob cur, SideJob.AddedDialog d, string why)
        {
            if (cur == null || d == null || string.IsNullOrEmpty(d.dialogRef) || cur.state == SideJob.JobState.ended) return;
            if (cur.dialog != null)
                foreach (var m in cur.dialog) if (m != null && m.humanID == d.humanID && m.dialogRef == d.dialogRef && m.roomID == d.roomID) return;
            var h = d.GetHuman(); var pr = d.GetDialog();
            if (h == null || pr == null) { Plugin.L.LogWarning($"[JOB] job {cur.jobID}: dialog '{d.dialogRef}' for citizen {d.humanID} - {(h == null ? "citizen" : "dialog")} not found"); return; }
            NewRoom room = null; try { room = d.GetRoom(); } catch (Exception __e) { Err.Swallow(__e); }
            applyingJob = true;
            try { cur.AddDialogOption(h, d.key, pr, room); }
            finally { applyingJob = false; }
            Plugin.L.LogInfo($"[JOB] job {cur.jobID}: dialog '{d.dialogRef}' for citizen {d.humanID} - {why}");
        }

        internal static void OnJobDialogAdded(SideJob j, Human person, Evidence.DataKey key, DialogPreset pr, NewRoom room)
        {
            if (IsHost || applyingJob || j == null || person == null || pr == null || manager == null || manager.ConnectedPeersCount == 0 || !Plugin.CfgJobSync.Value) return;
            var w = new NetDataWriter(); w.Put(MsgJob); w.Put((byte)23); w.Put(j.jobID); w.Put(person.humanID); w.Put(pr.name ?? ""); w.Put(room != null ? room.roomID : -1); w.Put((int)key);
            SendMsg(w);
            Plugin.L.LogInfo($"[JOB] job {j.jobID}: my game gave dialog '{pr.name}' to citizen {person.humanID} - telling the host");
        }

        static void CatchUpPhase(SideJob j, int phase, string whose)
        {
            if (j == null || !j.accepted || j.state == SideJob.JobState.ended || !j.knowHandInLocation) return;
            if (phase <= j.phase) return;
            Plugin.L.LogInfo($"[JOB] job {j.jobID}: phase at {whose} is {phase}, mine is {j.phase} - catching up");
            j.phase = phase;
        }

        static readonly System.Collections.Generic.Dictionary<int, (int phase, float at)> phaseSent = PerSave.New<System.Collections.Generic.Dictionary<int, (int phase, float at)>>();
        static float phaseTickAt;

        static void JobPhaseReportTick()
        {
            if (IsHost || MirrorJobs || Time.realtimeSinceStartup < phaseTickAt) return;
            phaseTickAt = Time.realtimeSinceStartup + 1f;
            var ctl = SideJobController.Instance;
            if (ctl == null || ctl.allJobsDictionary == null) return;
            foreach (var kv in ctl.allJobsDictionary)
            {
                var j = kv.Value;
                if (j == null || !j.accepted || j.state == SideJob.JobState.ended || !j.knowHandInLocation) continue;
                (int phase, float at) last;
                bool known = phaseSent.TryGetValue(j.jobID, out last);
                if (known && last.phase == j.phase && Time.realtimeSinceStartup - last.at < 5f) continue;
                phaseSent[j.jobID] = (j.phase, Time.realtimeSinceStartup);
                var w = new NetDataWriter(); w.Put(MsgJob); w.Put((byte)22); w.Put(j.jobID); w.Put(j.phase);
                SendMsg(w);
            }
        }

        static void AcceptJobHere(SideJob j, string why)
        {
            if (j == null || j.accepted) return;
            var gc = GameplayControls.Instance; int max = gc.maxCases;
            applyingJob = true;
            // A job belongs to everyone: with a full board the game would refuse it here, and the host runs only the jobs it has.
            try { gc.maxCases = Math.Max(max, CasePanelController.Instance.activeCases.Count + 1); j.AcceptJob(); Toast("Job taken (" + why + "): it is on your case board."); Plugin.L.LogInfo($"[JOB] job {j.jobID} taken here: {why}"); }
            catch (Exception e) { Plugin.L.LogWarning($"[JOB] taking job {j.jobID}: {e.Message}"); }
            finally { applyingJob = false; gc.maxCases = max; }
            RemoveJobPostHere(j);
        }

        static void RemoveOwnPost(SideJob cur, int hostPostId)
        {
            try
            {
                int id = cur.postID;
                if (id <= 0 || id == hostPostId) return;
                var ctl = SideJobController.Instance;
                if (ctl != null && ctl.allJobsDictionary != null)
                    foreach (var kv in ctl.allJobsDictionary) if (kv.Value != null && kv.Value.jobID != cur.jobID && kv.Value.postID == id) return;
                Interactable post = null;
                CityData.Instance.savableInteractableDictionary.TryGetValue(id, out post);
                if (post == null || post.inInventory != null) return;
                applyingRemote = true;
                try { post.SafeDelete(false); } finally { applyingRemote = false; }
                if (cur.post != null && cur.post.Pointer == post.Pointer) cur.post = null;
                Plugin.L.LogInfo($"[JOB] job {cur.jobID}: my posting {id} removed (host's: {(hostPostId > 0 ? hostPostId.ToString() : "not posted")})");
            }
            catch (Exception e) { Plugin.L.LogWarning($"[JOB] own posting of job {cur.jobID}: {e.Message}"); }
        }

        static void RemoveJobPostHere(SideJob j)
        {
            try
            {
                Interactable post = j.post;
                if (post == null && j.postID > 0) CityData.Instance.savableInteractableDictionary.TryGetValue(j.postID, out post);
                if (post == null || post.inInventory != null) return;
                applyingRemote = true;
                try { post.SafeDelete(false); } finally { applyingRemote = false; }
                Plugin.L.LogInfo($"[JOB] posting of job {j.jobID} removed from the board (another player took it)");
            }
            catch (Exception e) { Plugin.L.LogWarning($"[JOB] removing posting of job {j.jobID}: {e.Message}"); }
        }

        internal static void OnJobAccepted(SideJob j)
        {
            if (applyingJob || j == null || manager == null || manager.ConnectedPeersCount == 0 || !Plugin.CfgJobSync.Value) return;
            if (!j.accepted) return; // the game refused: the case board is full
            if (!jobAcceptSent.Add(j.jobID)) return;
            var w = new NetDataWriter(); w.Put(MsgJob); w.Put((byte)3); w.Put(j.jobID);
            SendMsg(w);
            Plugin.L.LogInfo($"[JOB] I took job {j.jobID}, telling the others");
        }

        internal static void OnJobFailed(SideJob j, string reason)
        {
            if (applyingJob || j == null || !j.accepted || manager == null || manager.ConnectedPeersCount == 0 || !Plugin.CfgJobSync.Value) return;
            var w = new NetDataWriter(); w.Put(MsgJob); w.Put((byte)27); w.Put(j.jobID); w.Put(reason ?? "");
            SendMsg(w);
            Plugin.L.LogInfo($"[JOB] job {j.jobID} failed here ({reason}), telling the others");
        }

        static void OnJobFailedMsg(NetDataReader r, int pid)
        {
            int id = r.GetInt(); string reason = r.GetString(); var j = JobById(id);
            if (j == null || !j.accepted || j.failed || j.state == SideJob.JobState.ended) return;
            applyingJob = true;
            try { j.TriggerFail(reason); Plugin.L.LogInfo($"[JOB] job {id} failed at player {pid} ({reason}), so it failed here too"); }
            catch (Exception e) { Plugin.L.LogWarning($"[JOB] failing job {id}: {e.Message}"); }
            finally { applyingJob = false; }
        }

        // A job or murder case belongs to the team: whoever closes it before it was handed in closes it for everyone.
        internal static bool IsOpenTeamCase(Case c)
        {
            return !applyingJob && c != null && (c.jobReference > 0 || c.caseType == Case.CaseType.murder) && c.caseStatus < Case.CaseStatus.submitted
                && manager != null && manager.ConnectedPeersCount > 0 && Plugin.CfgJobSync.Value;
        }

        internal static void OnTeamCaseClosed(Case c)
        {
            int id = c.caseType == Case.CaseType.murder ? -1 : c.jobReference;
            EndClosedJob(id);
            var w = new NetDataWriter(); w.Put(MsgJob); w.Put((byte)28); w.Put(id);
            SendMsg(w);
            Toast($"You closed '{c.name}': it is over for everyone.");
            Plugin.L.LogInfo($"[JOB] I closed case '{c.name}' ({(id > 0 ? "job " + id : "murder")}) before it was handed in, telling the others");
        }

        static void OnTeamCaseClosedMsg(int id, int pid)
        {
            var c = FindCase(id);
            if (c != null && c.caseStatus < Case.CaseStatus.submitted)
            {
                applyingJob = true;
                try { CasePanelController.Instance.CloseCase(c); }
                catch (Exception e) { Plugin.L.LogWarning($"[JOB] closing case '{c.name}': {e.Message}"); }
                finally { applyingJob = false; }
                Toast($"{PlayerLabel(pid)} closed '{c.name}': it is over for everyone.");
            }
            EndClosedJob(id);
            Plugin.L.LogInfo($"[JOB] {(id > 0 ? "job " + id : "murder case")} closed by player {pid}, closed here: {c != null}");
        }

        static void EndClosedJob(int id)
        {
            var j = id > 0 ? JobById(id) : null;
            if (j == null || j.state == SideJob.JobState.ended) return;
            applyingJob = true;
            try { j.End(); } catch (Exception e) { Plugin.L.LogWarning($"[JOB] ending job {id}: {e.Message}"); }
            finally { applyingJob = false; }
        }

        internal static void OnCaseResolved(Case c, double moneyBefore)
        {
            if (applyingJob || c == null || manager == null || manager.ConnectedPeersCount == 0 || !Plugin.CfgJobSync.Value) return;
            int jobId = c.jobReference;
            bool murder = c.caseType == Case.CaseType.murder;
            if (jobId <= 0 && !murder) return;
            int got = (int)Math.Round(GcGet("money") - moneyBefore);
            if (got <= 0 && jobId > 0) { var jj = JobById(jobId); if (jj != null && jj.reward > 0) got = jj.reward; }
            var w = new NetDataWriter(); w.Put(MsgJob); w.Put((byte)4); w.Put(murder ? -1 : jobId); w.Put(Math.Max(0, got));
            w.Put(answersHandedIn);
            SendMsg(w);
            Plugin.L.LogInfo($"[JOB] I handed in {(murder ? "murder case '" + c.name + "'" : "job " + jobId)}, reward {got} - telling all players");
        }

        static void PutCaseAnswers(NetDataWriter w, Case c)
        {
            var qs = c.resolveQuestions;
            int n = qs != null ? qs.Count : 0;
            w.Put(n);
            for (int i = 0; i < n; i++)
            {
                var q = qs[i];
                w.Put(q != null ? q.name ?? "" : ""); w.Put(q != null ? q.input ?? "" : ""); w.Put(q != null ? q.inputtedEvidence ?? "" : "");
                w.Put(q != null && q.isValid); w.Put(q != null && q.isCorrect); w.Put(q != null ? q.progress : 0f);
                w.Put(q != null ? q.reward : 0); w.Put(q != null ? q.penalty : 0);
            }
            var sd = c.suspectsDetained;
            w.Put(sd != null ? sd.Count : 0);
            if (sd != null) foreach (var x in sd) w.Put(x);
        }

        // Case.Resolve pays for the answers as they are, then lets the suspects go and judges again: by then an arrest counts as wrong.
        static byte[] answersHandedIn = Array.Empty<byte>();

        internal static void BeforeCaseResolved(Case c)
        {
            answersHandedIn = Array.Empty<byte>();
            var w = new NetDataWriter(); PutCaseAnswers(w, c);
            answersHandedIn = w.CopyData();
        }

        sealed class CaseAnswer { public string name, input, ev; public bool valid, correct; public float progress; public int reward, penalty; }

        static Case FindCase(int jobId)
        {
            var cp = CasePanelController.Instance;
            if (cp == null || cp.activeCases == null) return null;
            Case judged = null; // an old murder case may still be on the board next to the new one
            foreach (var c in cp.activeCases)
            {
                if (c == null || c.caseStatus == Case.CaseStatus.submitted || c.caseStatus == Case.CaseStatus.archived) continue;
                if (jobId > 0 ? c.jobReference != jobId : c.caseType != Case.CaseType.murder) continue;
                if (c.caseStatus != Case.CaseStatus.closable) return c;
                judged ??= c;
            }
            return judged;
        }

        static bool MyJobCaseHandedIn(int jobId, out Case.CaseStatus st)
        {
            st = Case.CaseStatus.handInNotCollected;
            var cp = CasePanelController.Instance;
            if (cp == null || cp.activeCases == null) return false;
            foreach (var c in cp.activeCases)
            {
                if (c == null || c.jobReference != jobId) continue;
                st = c.caseStatus;
                if (st == Case.CaseStatus.submitted || st == Case.CaseStatus.closable || st == Case.CaseStatus.archived) return true;
            }
            return false;
        }

        static bool ResolveLikeOther(int jobId, NetDataReader r)
        {
            if (r.AvailableBytes < 4) return false;
            var ans = new System.Collections.Generic.List<CaseAnswer>();
            int n = r.GetInt();
            for (int i = 0; i < n; i++)
                ans.Add(new CaseAnswer { name = r.GetString(), input = r.GetString(), ev = r.GetString(), valid = r.GetBool(), correct = r.GetBool(), progress = r.GetFloat(), reward = r.GetInt(), penalty = r.GetInt() });
            var det = new System.Collections.Generic.List<int>();
            int nd = r.GetInt(); for (int i = 0; i < nd; i++) det.Add(r.GetInt());
            var c = FindCase(jobId);
            if (c == null) return false;
            var qs = c.resolveQuestions;
            for (int i = 0; qs != null && i < qs.Count; i++)
            {
                var q = qs[i]; if (q == null) continue;
                CaseAnswer a = i < ans.Count && ans[i].name == (q.name ?? "") ? ans[i] : null;
                if (a == null) foreach (var x in ans) if (x.name == (q.name ?? "")) { a = x; break; }
                if (a == null) continue;
                q.input = a.input; q.inputtedEvidence = a.ev; q.isValid = a.valid; q.isCorrect = a.correct; q.progress = a.progress; q.reward = a.reward; q.penalty = a.penalty;
            }
            if (c.suspectsDetained == null) c.suspectsDetained = new Il2CppSystem.Collections.Generic.List<int>();
            foreach (var x in det) if (!c.suspectsDetained.Contains(x)) c.suspectsDetained.Add(x);
            applyingJob = true;
            var rsw = System.Diagnostics.Stopwatch.StartNew();
            try { c.Resolve(); Plugin.L.LogInfo($"[LAG] Case.Resolve: {rsw.ElapsedMilliseconds} ms"); }
            catch (Exception e) { Plugin.L.LogWarning($"[JOB] handing in case '{c.name}': {e.Message}"); }
            finally { applyingJob = false; }
            Plugin.L.LogInfo($"[JOB] case '{c.name}' handed in here with another player's answers (questions {ans.Count}, detained {det.Count})");
            return true;
        }

        internal static void OnCaseStatus(Case c, Case.CaseStatus st)
        {
            if (c != null) Plugin.L.LogInfo($"[JOB] case '{c.name}' ({c.caseType}, job {c.jobReference}): status {st}{(applyingJob ? " (from another player)" : "")}");
            if (c != null && !applyingJob && st == Case.CaseStatus.submitted) localSubmitted.Add(CaseKey(c));
            if (applyingJob || c == null || st != Case.CaseStatus.handInCollected || manager == null || manager.ConnectedPeersCount == 0 || !Plugin.CfgJobSync.Value) return;
            int jobId = c.jobReference;
            if (jobId <= 0 && c.caseType != Case.CaseType.murder) return;
            if (c.caseType == Case.CaseType.murder) jobId = -1;
            var w = new NetDataWriter(); w.Put(MsgJob); w.Put((byte)18); w.Put(jobId);
            SendMsg(w);
            Plugin.L.LogInfo($"[JOB] I took the form of case '{c.name}' - telling all players");
        }

        static void OnCaseStatusMsg(RP rp, NetDataReader r)
        {
            int jobId = r.GetInt();
            var c = FindCase(jobId);
            if (c == null) { Plugin.L.LogWarning($"[JOB] form from player {(rp != null ? rp.pid : 0)}: I have no {(jobId > 0 ? "case of job " + jobId : "murder case")}"); return; }
            if (c.caseStatus == Case.CaseStatus.handInCollected) return;
            applyingJob = true;
            try { c.SetStatus(Case.CaseStatus.handInCollected, false); try { CasePanelController.Instance.UpdateCloseCaseButton(); } catch (Exception __e) { Err.Swallow(__e); } }
            catch (Exception e) { Plugin.L.LogWarning("[JOB] form: " + e.Message); }
            finally { applyingJob = false; }
            Toast($"{PlayerLabel(rp != null ? rp.pid : 0)} took the hand-in form for '{c.name}': you have it too.");
            Plugin.L.LogInfo($"[JOB] form of case '{c.name}' taken by another player - I took it too");
        }

        static bool applyingRestrain;

        internal static void OnRestrained(NewAIController ai, bool val, float duration)
        {
            if (applyingRestrain || IsHost || ai == null || manager == null || manager.ConnectedPeersCount == 0 || RtMode != NetMode.Client) return;
            var h = ai.human; if (h == null) return;
            var w = new NetDataWriter(); w.Put(MsgJob); w.Put((byte)19); w.Put(h.humanID); w.Put(val); w.Put(duration);
            SendMsg(w);
            Plugin.L.LogInfo($"[NPC] citizen {h.humanID}: I {(val ? "put on" : "took off")} handcuffs - telling the host");
        }

        static readonly System.Collections.Generic.HashSet<int> gooseDone = PerSave.New<System.Collections.Generic.HashSet<int>>();

        internal static bool OnGooseChaseSuccess(SideJob j)
        {
            if (j == null || applyingJob || manager == null || manager.ConnectedPeersCount == 0 || !Plugin.CfgJobSync.Value) return true;
            if (IsHost)
            {
                if (!gooseDone.Add(j.jobID)) { Plugin.L.LogInfo($"[JOB] job {j.jobID}: answered the call, but the briefcase was already created from another player's answer"); return false; }
                Plugin.L.LogInfo($"[JOB] job {j.jobID}: I answered the call - creating the briefcase with data");
                return true;
            }
            var w = new NetDataWriter(); w.Put(MsgJob); w.Put((byte)20); w.Put(j.jobID);
            SendMsg(w);
            Plugin.L.LogInfo($"[JOB] job {j.jobID}: I answered the call - the host will create the briefcase too, my extra one will be removed");
            return true;
        }

        static void OnRestrainMsg(NetDataReader r)
        {
            int id = r.GetInt(); bool val = r.GetBool(); float dur = r.GetFloat();
            Human h; if (!CityData.Instance.GetHuman(id, out h, false) || h == null || h.ai == null) return;
            if (h.ai.restrained == val) return;
            applyingRestrain = true;
            try { h.ai.SetRestrained(val, dur); Plugin.L.LogInfo($"[NPC] citizen {id}: handcuffs {(val ? "put on" : "taken off")} by another player"); }
            catch (Exception e) { Plugin.L.LogWarning("[NPC] handcuffs: " + e.Message); }
            finally { applyingRestrain = false; }
        }

        static readonly System.Collections.Generic.List<(bool murder, RP rp, byte[] data)> worldMsgQueue = new System.Collections.Generic.List<(bool, RP, byte[])>();

        static bool WorldReady()
        {
            if (IsHost) return true;
            try { return !xferMode && !InMainMenu() && Player.Instance != null && CityData.Instance != null && SideJobController.Instance != null && MurderController.Instance != null; } catch (Exception) { return false; }
        }

        static void WorldMsgQueueTick()
        {
            if (worldMsgQueue.Count == 0 || !WorldReady()) return;
            var list = new System.Collections.Generic.List<(bool murder, RP rp, byte[] data)>(worldMsgQueue);
            worldMsgQueue.Clear();
            Plugin.L.LogInfo($"[JOB] city loaded - processing deferred messages: {list.Count}");
            foreach (var x in list)
            {
                try
                {
                    var rd = new NetDataReader(x.data);
                    if (x.murder) OnMurderMsg(rd); else OnJobMsg(x.rp, rd);
                }
                catch (Exception e) { Plugin.L.LogWarning("[JOB] deferred message: " + e.Message); }
            }
        }

        static void OnJobMsg(RP rp, NetDataReader r)
        {
            if (!WorldReady()) { worldMsgQueue.Add((false, rp, r.GetRemainingBytes())); return; }
            byte op = r.GetByte();
            if (op == JNearPass) { OnNearbyPassMsg(r, rp != null ? rp.pid : 0); return; } // not about jobs: works without the job sync too
            if (!Plugin.CfgJobSync.Value) return;
            if (op == 1 && !IsHost)
            {
                int id = r.GetInt(); var bytes = r.GetBytesWithLength();
                try { ImportJob(id, bytes); } catch (Exception e) { Plugin.L.LogWarning($"[JOB] loading job {id}: {e}"); }
            }
            else if (op == 2 && !IsHost)
            {
                int id = r.GetInt(); var j = JobById(id);
                if (j != null && j.state != SideJob.JobState.ended)
                {
                    applyingJob = true;
                    try { j.End(); } catch (Exception e) { Plugin.L.LogWarning($"[JOB] ending job {id}: {e.Message}"); }
                    finally { applyingJob = false; }
                }
            }
            else if (op == 3)
            {
                int id = r.GetInt(); var j = JobById(id);
                if (j == null) { Plugin.L.LogWarning($"[JOB] job {id} (taken by player {(rp != null ? rp.pid : -1)}) not found on my side"); return; }
                jobAcceptSent.Add(id);
                AcceptJobHere(j, "player " + (rp != null ? rp.pid : 0) + " took it");
            }
            else if (op == 18) { OnCaseStatusMsg(rp, r); }
            else if (op == 19 && IsHost) { OnRestrainMsg(r); }
            else if (op == 27) { OnJobFailedMsg(r, rp != null ? rp.pid : 0); }
            else if (op == 28) { OnTeamCaseClosedMsg(r.GetInt(), rp != null ? rp.pid : 0); }
            else if (op == 22 && IsHost)
            {
                int id = r.GetInt(), phase = r.GetInt();
                CatchUpPhase(JobById(id), phase, "player " + (rp != null ? rp.pid : 0));
            }
            else if (op == 23 && IsHost)
            {
                int id = r.GetInt(); var j = JobById(id);
                var d = new SideJob.AddedDialog();
                d.humanID = r.GetInt(); d.dialogRef = r.GetString(); d.roomID = r.GetInt(); d.key = (Evidence.DataKey)r.GetInt();
                if (j != null) AddJobDialogHere(j, d, "from player " + (rp != null ? rp.pid : 0));
            }
            else if (op == 24 && !IsHost)
            {
                OnJobCallMsg(r);
            }
            else if (op == 26 && !IsHost)
            {
                OnJobGuestPassMsg(r);
            }
            else if (op == 21)
            {
                int adId = r.GetInt(), job = r.GetInt();
                NewAddress ad = null;
                CityData.Instance.addressDictionary.TryGetValue(adId, out ad);
                var me = Player.Instance;
                if (ad == null || me == null) { Plugin.L.LogWarning($"[JOB] keys to address {adId} (job {job}): address not found"); return; }
                applyingKey = true;
                try { me.AddToKeyring(ad, true); }
                finally { applyingKey = false; }
                Plugin.L.LogInfo($"[JOB] job {job}: player {(rp != null ? rp.pid : 0)} got keys to {ad.name} - I have them now too");
            }
            else if (op == 20 && IsHost)
            {
                int id = r.GetInt(); var j = JobById(id);
                if (j == null || !j.accepted) { Plugin.L.LogWarning($"[JOB] job {id}: player {(rp != null ? rp.pid : 0)} answered the call, but I have not taken the job"); return; }
                if (!gooseDone.Add(id)) { Plugin.L.LogInfo($"[JOB] job {id}: player {(rp != null ? rp.pid : 0)} answered the call - briefcase already created"); return; }
                applyingJob = true;
                try { j.OnGooseChaseSuccess(); Plugin.L.LogInfo($"[JOB] job {id}: player {(rp != null ? rp.pid : 0)} answered the call - created the briefcase with data, it will go to everyone"); }
                catch (Exception e) { Plugin.L.LogWarning($"[JOB] briefcase of job {id}: {e.Message}"); }
                finally { applyingJob = false; }
            }
            else if (op == 4)
            {
                int id = r.GetInt(), money = MyShare(r.GetInt());
                Case.CaseStatus myStatus;
                if (id > 0 && MyJobCaseHandedIn(id, out myStatus))
                {
                    Plugin.L.LogInfo($"[JOB] job {id} handed in by player {(rp != null ? rp.pid : 0)}, I already handed it in myself ({myStatus}) - not giving the reward a second time");
                    return;
                }
                bool resolved = false;
                try { resolved = ResolveLikeOther(id, r); } catch (Exception e) { Plugin.L.LogWarning("[JOB] case answers: " + e.Message); }
                if (resolved || id <= 0)
                {
                    if (!resolved && id <= 0)
                    {
                        applyingJob = true;
                        try { if (money > 0 && !RewardRuleActive) GameplayController.Instance.AddMoney(money, true, "case reward"); } catch (Exception e) { Plugin.L.LogWarning("[JOB] reward: " + e.Message); }
                        finally { applyingJob = false; }
                    }
                    Toast($"{PlayerLabel(rp != null ? rp.pid : 0)} solved the case" + (money > 0 ? $": you get the reward too." : "."));
                    Plugin.L.LogInfo($"[JOB] {(id > 0 ? "job " + id : "murder case")} handed in by player {(rp != null ? rp.pid : 0)}, reward {money}, my own case handed in here: {resolved}");
                    return;
                }
                var j = JobById(id);
                bool mine = j != null && j.accepted;
                if (mine && money > 0 && !RewardRuleActive)
                {
                    applyingJob = true;
                    try { GameplayController.Instance.AddMoney(money, true, "case reward"); } catch (Exception e) { Plugin.L.LogWarning("[JOB] reward: " + e.Message); }
                    finally { applyingJob = false; }
                }
                if (j != null && j.state != SideJob.JobState.ended)
                {
                    applyingJob = true;
                    try { j.End(); } catch (Exception e) { Plugin.L.LogWarning($"[JOB] ending job {id}: {e.Message}"); }
                    finally { applyingJob = false; }
                }
                Toast($"{PlayerLabel(rp != null ? rp.pid : 0)} completed the job" + (mine && money > 0 ? $": you get {money} too." : "."));
                Plugin.L.LogInfo($"[JOB] job {id} handed in by player {(rp != null ? rp.pid : 0)}, reward {money}, credited to me: {mine && money > 0}");
            }
            else if (op == 5)
            {
                OnEvidenceShared(rp, r);
            }
            else if (op == JPinList && !IsHost) { OnPinList(r); }
            else if (op == JPinLook) { OnPinLook(r, rp != null ? rp.pid : 0); }
            else if (op == JUnpin) { OnUnpinned(r, rp != null ? rp.pid : 0); }
            else if (op == JLearned) { OnLearnedMsg(r, rp != null ? rp.pid : 0); }
            else if (op == 14) { OnComputerMsg(r, rp != null ? rp.pid : 0); }
            else if (op == 15) { OnPageMsg(r); }
            else if (op == 16 && !IsHost) { OnAlarmMsg(r); }
            else if (op == 17 && !IsHost) { OnAlarmSnapshot(r); }
            else if (op == 12 && !IsHost)
            {
                int n = r.GetInt();
                for (int i = 0; i < n; i++) ApplyPrintLetter(r.GetInt(), r.GetInt());
            }
            else if (op == 13 && IsHost)
            {
                int hid = r.GetInt();
                Human h; if (CityData.Instance.GetHuman(hid, out h, false) && h != null && h.fingerprintLoop < 0) AssignPrintLetter(h);
            }
            else if (op == 11)
            {
                int id = r.GetInt();
                ApplyJobChoices(r, JobById(id), rp != null ? rp.pid : 0);
            }
            else if (op == 10)
            {
                AddObjectiveHere(rp, r);
            }
            else if (op == 9)
            {
                int id = r.GetInt(); string name = r.GetString();
                ApplyJobChoices(r, JobById(id), rp != null ? rp.pid : 0);
                CompleteObjectiveHere(id, name, rp != null ? rp.pid : 0);
            }
            else if (op == 7)
            {
                int id = r.GetInt(); string msg = r.GetString();
                var j = JobById(id);
                if (j == null) { Plugin.L.LogWarning($"[JOB] job {id} (job giver heard out by player {(rp != null ? rp.pid : -1)}) not found on my side"); return; }
                if (j.knowHandInLocation) return;
                QueueJobInfo(j.jobID, msg, rp != null ? rp.pid : 0);
            }
            else if (op == 6 && !IsHost)
            {
                int n = r.GetInt(); var alive = new System.Collections.Generic.HashSet<int>();
                for (int i = 0; i < n; i++) alive.Add(r.GetInt());
                var ctl = SideJobController.Instance; if (ctl == null || ctl.allJobsDictionary == null) return;
                var gone = new System.Collections.Generic.List<SideJob>();
                foreach (var kv in ctl.allJobsDictionary) if (kv.Value != null && !alive.Contains(kv.Value.jobID) && kv.Value.state != SideJob.JobState.ended) gone.Add(kv.Value);
                foreach (var j in gone)
                {
                    applyingJob = true;
                    try { j.End(); } catch (Exception __e) { Err.Swallow(__e); }
                    finally { applyingJob = false; }
                }
                Plugin.L.LogInfo($"[JOB] jobs on host: {n}; extra ones ended on my side (from an old save): {gone.Count}");
            }
        }

        static KeyCode ShareKey()
        {
            string s = Plugin.CfgShareEvidenceKey.Value ?? "F6";
            if (s != shareKeyName) { shareKeyName = s; KeyCode k; shareKey = Enum.TryParse<KeyCode>(s, true, out k) ? k : KeyCode.F6; }
            return shareKey;
        }

        static void EvidenceShareTick()
        {
            if (manager == null || manager.ConnectedPeersCount == 0 || !Plugin.CfgJobSync.Value) return;
            if (string.IsNullOrWhiteSpace(Plugin.CfgShareEvidenceKey.Value) || NetMenu.Open) return; // the key may just be being chosen there
            bool down = false;
            try { down = KeyDown(ShareKey()); } catch (Exception __e) { Err.Swallow(__e); }
            if (!down || Time.realtimeSinceStartup < jobShareKeyAt) return;
            jobShareKeyAt = Time.realtimeSinceStartup + 0.5f;
            var cp0 = CasePanelController.Instance;
            SharePinned(cp0 != null ? cp0.selectedPinned : null);
        }

        const string ShareCmd = "SodCoopShare";

        internal static void AddShareMenuItem(PinnedItemController pin)
        {
            if (pin == null || !Plugin.CfgJobSync.Value || RtMode == NetMode.Off) return;
            var cm = pin.contextMenu;
            if (cm == null) return;
            if (cm.menuButtons == null) cm.menuButtons = new Il2CppSystem.Collections.Generic.List<ContextMenuController.ContextMenuButtonSetup>();
            foreach (var b in cm.menuButtons) if (b != null && b.commandString == ShareCmd) return;
            var s = new ContextMenuController.ContextMenuButtonSetup();
            s.commandString = ShareCmd; s.useText = true; s.overrideText = "Share with players";
            cm.menuButtons.Add(s);
        }

        internal static bool HandleShareCommand(ContextMenuController cm, ContextButtonController button)
        {
            var st = button != null ? button.setup : null;
            if (st == null || st.commandString != ShareCmd) return false;
            PinnedItemController pin = null;
            try { pin = cm != null && cm.commandObject != null ? cm.commandObject.TryCast<PinnedItemController>() : null; } catch (Exception __e) { Err.Swallow(__e); }
            if (pin == null) { try { var cp = CasePanelController.Instance; if (cp != null) pin = cp.selectedPinned; } catch (Exception __e) { Err.Swallow(__e); } }
            Plugin.L.LogInfo($"[JOB] 'Share with players' pressed: evidence {(pin != null && pin.caseElement != null ? pin.caseElement.id : "not found")}");
            SharePinned(pin);
            try { if (cm != null) cm.ForceClose(); } catch (Exception __e) { Err.Swallow(__e); }
            return true;
        }

        static void SharePinned(PinnedItemController sel)
        {
            if (manager == null || manager.ConnectedPeersCount == 0) { Toast("No other players to share with."); return; }
            var cp = CasePanelController.Instance;
            var el = sel != null ? sel.caseElement : null;
            if (el == null || string.IsNullOrEmpty(el.id)) { Toast("Select an item on your case board to share it."); return; }
            int jobRef = 0;
            try { var ac = cp.activeCase; if (ac != null) jobRef = TeamCaseKey(ac); } catch (Exception __e) { Err.Swallow(__e); }
            var ks = new System.Collections.Generic.List<int>();
            if (el.dk != null) for (int i = 0; i < el.dk.Count; i++) ks.Add((int)el.dk[i]);
            Evidence sev = null;
            try { Toolbox.Instance.TryGetEvidence(el.id, out sev); } catch (Exception __e) { Err.Swallow(__e); }
            SendEvidence(sev, el.id, ks, jobRef, false);
            string nm = el.n ?? el.id;
            Toast("Shared with the other players: " + nm);
            Plugin.L.LogInfo($"[JOB] evidence '{el.id}' sent to other players (case of job {jobRef})");
        }

        static void SendEvidence(Evidence sev, string evId, System.Collections.Generic.List<int> keys, int jobRef, bool auto, NetPeer to = null, bool crossed = false)
        {
            var w = new NetDataWriter(); w.Put(MsgJob); w.Put((byte)5); w.Put(evId); w.Put(jobRef);
            w.Put(keys.Count);
            foreach (var k in keys) w.Put(k);
            w.Put(EvidenceSig(sev));
            byte[] ib = null;
            try
            {
                string js = EvidenceItemJson(sev, evId);
                if (js != null) ib = System.Text.Encoding.UTF8.GetBytes(js);
            }
            catch (Exception e) { Plugin.L.LogWarning("[JOB] evidence item: " + e.Message); }
            w.Put(ib != null); if (ib != null) w.PutBytesWithLength(ib);
            w.Put(auto);
            w.Put(CaptureCameraId(sev));
            w.Put(CapturePose(sev));
            w.Put(EvidenceGid(sev));
            w.Put(crossed); w.Put(NoteText(evId)); PutNoteLinks(w, sev);
            if (to != null) SendMsg(w, to); else SendMsg(w);
        }

        internal static string EvidenceItemJson(Evidence sev, string evId)
        {
            var sit = sev != null ? sev.interactable : null;
            if (sit == null) return null;
            var d = new StateSaveData(); d.interactables = new Il2CppSystem.Collections.Generic.List<Interactable>(); d.interactables.Add(sit);
            var es = sev.TryCast<EvidenceSurveillance>();
            var oldSCap = sit.sCap;
            bool addCap = es != null && es.savedCapture != null && (sit.sCap == null || sit.sCap.Count == 0) && (sit.cap == null || sit.cap.Count == 0);
            if (addCap)
            {
                sit.sCap = new Il2CppSystem.Collections.Generic.List<SceneRecorder.SceneCapture>();
                sit.sCap.Add(es.savedCapture);
            }
            try { return JsonUtility.ToJson(d); }
            finally
            {
                if (addCap) { sit.sCap = oldSCap; Plugin.L.LogInfo($"[JOB] evidence '{evId}': camera frame {es.savedCapture.id} is stored only in the evidence - putting it into the item copy"); }
            }
        }

        static string EvidenceSig(Evidence ev)
        {
            if (ev == null) return "";
            try
            {
                var it = ev.interactable;
                string kind = it != null ? PresetNameOf(it) : (ev.preset != null ? ev.preset.name : "");
                return kind + "|" + (ev.belongsTo != null ? ev.belongsTo.humanID : -1) + "|" + (ev.writer != null ? ev.writer.humanID : -1) + "|" + (ev.reciever != null ? ev.reciever.humanID : -1) + CaptureSig(ev);
            }
            catch (Exception) { return ""; }
        }

        static SceneRecorder.SceneCapture EvidenceCapture(Evidence ev)
        {
            if (ev == null) return null;
            var es = ev.TryCast<EvidenceSurveillance>();
            var it = ev.interactable;
            SceneRecorder.SceneCapture cap = es != null ? es.savedCapture : null;
            if (cap == null && it != null && it.sCap != null && it.sCap.Count > 0) cap = it.sCap[0];
            if (cap == null && it != null && it.cap != null && it.cap.Count > 0) cap = it.cap[0];
            return cap;
        }

        static string CaptureSig(Evidence ev)
        {
            try
            {
                var cap = EvidenceCapture(ev);
                if (cap == null) return "";
                return "|" + cap.t.ToString("F3", System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (Exception) { return ""; }
        }

        internal static int CaptureCameraId(Evidence ev, bool log = true)
        {
            try
            {
                var cap = EvidenceCapture(ev);
                if (cap == null) return 0;
                var rec = cap.recorder;
                string how = "in the frame";
                if (rec == null || rec.interactable == null)
                {
                    how = "through the game by frame number";
                    var g = Toolbox.Instance.GetSceneCaptureFromID(cap.id);
                    rec = g != null ? g.recorder : null;
                }
                int id = rec != null && rec.interactable != null ? rec.interactable.id : 0;
                if (log) Plugin.L.LogInfo($"[JOB] frame {cap.id} (time {cap.t:F3}): camera {(id != 0 ? id + ", found " + how : "not found")}");
                return id;
            }
            catch (Exception e) { Plugin.L.LogWarning("[JOB] frame camera: " + e.Message); return 0; }
        }

        static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;

        internal static string CapturePose(Evidence ev, bool log = true)
        {
            try
            {
                var cap = EvidenceCapture(ev);
                if (cap == null) return "";
                int nd = cap.drp != null ? cap.drp.Count : 0;
                var p = cap.GetCaptureWorldPosition(); var q = cap.GetCaptureWorldRotation();
                if (log) Plugin.L.LogInfo($"[JOB] frame {cap.id}: camera points {nd}, camera {(cap.recorder != null ? "present" : "missing")}, position {p}, rotation {q}");
                if (p == Vector3.zero) return "";
                return string.Join(",", new[] { p.x, p.y, p.z, q.x, q.y, q.z }.Select(f => f.ToString("R", Inv)));
            }
            catch (Exception e) { Plugin.L.LogWarning("[JOB] frame position: " + e.Message); return ""; }
        }

        static void ApplyCapturePose(SceneRecorder.SceneCapture cap, string pose, string evId)
        {
            if (cap == null) return;
            int nd = cap.drp != null ? cap.drp.Count : 0;
            string before = "?";
            try { before = cap.GetCaptureWorldPosition().ToString(); } catch (Exception __e) { Err.Swallow(__e); }
            if (nd == 0 && !string.IsNullOrEmpty(pose))
            {
                try
                {
                    var f = pose.Split(',').Select(x => float.Parse(x, Inv)).ToArray();
                    var d = new SceneRecorder.DynamicRecordPosition();
                    d.pos = new Vector3(f[0], f[1], f[2]); d.rot = new Vector3(f[3], f[4], f[5]);
                    if (cap.drp == null) cap.drp = new Il2CppSystem.Collections.Generic.List<SceneRecorder.DynamicRecordPosition>();
                    cap.drp.Add(d);
                }
                catch (Exception e) { Plugin.L.LogWarning($"[JOB] evidence '{evId}': frame position: {e.Message}"); }
            }
            string after = "?";
            try { after = cap.GetCaptureWorldPosition().ToString(); } catch (Exception __e) { Err.Swallow(__e); }
            Plugin.L.LogInfo($"[JOB] evidence '{evId}': frame {cap.id}, camera points {nd}, position was {before}, now {after} (received: {(pose != "" ? pose : "none")})");
        }

        static void LinkCaptureCamera(Interactable it, Evidence ev, int camId, string evId)
        {
            SceneRecorder rec = null;
            string src = "video camera " + camId;
            try { var cam = camId != 0 ? FindById(camId) : null; rec = cam != null ? cam.sceneRecorder : null; } catch (Exception __e) { Err.Swallow(__e); }
            if (rec == null) { src = "my photo camera"; try { rec = Player.Instance != null ? Player.Instance.sceneRecorder : null; } catch (Exception __e) { Err.Swallow(__e); } }
            int n = 0;
            var all = new System.Collections.Generic.List<SceneRecorder.SceneCapture>();
            try
            {
                var es = ev != null ? ev.TryCast<EvidenceSurveillance>() : null;
                if (es != null && es.savedCapture != null) all.Add(es.savedCapture);
                if (it.sCap != null) for (int i = 0; i < it.sCap.Count; i++) if (it.sCap[i] != null) all.Add(it.sCap[i]);
                if (it.cap != null) for (int i = 0; i < it.cap.Count; i++) if (it.cap[i] != null) all.Add(it.cap[i]);
                if (rec != null) foreach (var c in all) if (c.recorder == null) { c.recorder = rec; n++; }
            }
            catch (Exception e) { Plugin.L.LogWarning($"[JOB] evidence '{evId}': frame camera: {e.Message}"); }
            Plugin.L.LogInfo($"[JOB] evidence '{evId}': {(rec != null ? "bound a device to the frames (" + n + "): " + src : "no device found for the frame, the photo will be empty")}");
        }

        /// <param name="onlyMine">Only items this game made for itself, which the other players do not know.</param>
        static Evidence FindEvidenceBySig(string sig, bool onlyMine = false)
        {
            try
            {
                var list = CityData.Instance.interactableDirectory;
                for (int i = 0; list != null && i < list.Count; i++)
                {
                    var it = list[i]; if (it == null) continue;
                    if (onlyMine) { int id = it.id; if (id < RuntimeIdStart || FromHostSave(id) || gidOf.ContainsKey(id) || evCopyGid.ContainsKey(id)) continue; }
                    if (it.evidence == null) continue;
                    if (EvidenceSig(it.evidence) == sig) return it.evidence;
                }
                if (!onlyMine) foreach (var kv in CityData.Instance.savableInteractableDictionary)
                {
                    var it = kv.Value; if (it == null || it.evidence == null) continue;
                    if (EvidenceSig(it.evidence) == sig) return it.evidence;
                }
            }
            catch (Exception e) { Plugin.L.LogWarning("[JOB] evidence search: " + e.Message); }
            return null;
        }

        internal static Evidence ImportSharedItem(byte[] bytes, string evId, int camId, string pose)
        {
            try
            {
                var obj = JsonUtility.FromJson(System.Text.Encoding.UTF8.GetString(bytes), Il2CppInterop.Runtime.Il2CppType.Of<StateSaveData>());
                var data = obj != null ? obj.TryCast<StateSaveData>() : null;
                var it = data != null && data.interactables != null && data.interactables.Count > 0 ? data.interactables[0] : null;
                if (it == null) return null;
                it.id = FreeLocalItemId();
                it.inv = 0;
                int n, u;
                ImportItems(data.interactables, "[JOB]", "evidence " + evId, out n, out u);
                try { it.RemoveFromPlacement(); } catch (Exception __e) { Err.Swallow(__e); }
                EnsureItemEvidence(it, evId);
                LinkCaptureCamera(it, it.evidence, camId, evId);
                if (it.sCap != null && it.sCap.Count > 0) ApplyCapturePose(it.sCap[0], pose, evId);
                Plugin.L.LogInfo($"[JOB] evidence '{evId}': I did not have it, created a copy of item '{it.p}' (number {it.id}, evidence {(it.evidence != null ? it.evidence.evID : "none")})");
                return it.evidence;
            }
            catch (Exception e) { Plugin.L.LogWarning($"[JOB] evidence copy '{evId}': {e.Message}"); return null; }
        }

        static void EnsureItemEvidence(Interactable it, string evId)
        {
            int sc = it.sCap != null ? it.sCap.Count : 0, cc = it.cap != null ? it.cap.Count : 0;
            if (it.evidence == null)
            {
                try
                {
                    it.evidence = Toolbox.Instance.GetOrCreateEvidenceForInteractable(it.preset, "I" + it.id, it, it.belongsTo, it.writer, it.reciever, it.jobParent, null, it.preset != null ? it.preset.retailItem : null, it.pv);
                    Plugin.L.LogInfo($"[JOB] evidence '{evId}': the game did not create evidence for the copy, I created it: {(it.evidence != null ? it.evidence.evID : "failed")}");
                }
                catch (Exception e) { Plugin.L.LogWarning($"[JOB] evidence '{evId}': creating evidence for the copy: {e.Message}"); }
            }
            try
            {
                var es = it.evidence != null ? it.evidence.TryCast<EvidenceSurveillance>() : null;
                var cap = sc > 0 ? it.sCap[0] : (cc > 0 ? it.cap[0] : null);
                if (es != null && (cap != null || es.savedCapture == null))
                {
                    var was = es.savedCapture;
                    if (cap != null) { es.savedCapture = cap; es.captureID = cap.id; }
                    Plugin.L.LogInfo($"[JOB] evidence '{evId}': camera capture {(cap != null ? "replaced with the received one (frame " + cap.id + ")" : "not found")}, the game had {(was != null ? "frame " + was.id + " (time " + was.t.ToString("F3", Inv) + ")" : "none")}, frames in item {sc}/{cc}");
                }
            }
            catch (Exception e) { Plugin.L.LogWarning($"[JOB] evidence '{evId}': capture: {e.Message}"); }
        }

        static void OnEvidenceShared(RP rp, NetDataReader r)
        {
            var data = r.GetRemainingBytes(); r = new NetDataReader(data);
            string evId = r.GetString(); int jobRef = r.GetInt(); int nk = r.GetInt();
            var keys = new Il2CppSystem.Collections.Generic.List<Evidence.DataKey>();
            for (int i = 0; i < nk; i++) keys.Add((Evidence.DataKey)r.GetInt());
            string sig = r.AvailableBytes > 0 ? r.GetString() : "";
            byte[] itemBytes = r.AvailableBytes > 0 && r.GetBool() ? r.GetBytesWithLength() : null;
            bool auto = r.AvailableBytes > 0 && r.GetBool();
            int camId = r.AvailableBytes >= 4 ? r.GetInt() : 0;
            string pose = r.AvailableBytes > 0 ? r.GetString() : "";
            int gid = r.AvailableBytes >= 4 ? r.GetInt() : 0;
            int pid = rp != null ? rp.pid : 0;
            var cp = CasePanelController.Instance;
            if (cp == null) return;
            Case target = jobRef != 0 ? FindCase(jobRef) : null;
            if (target == null && auto) { waitingPins.Add((Time.realtimeSinceStartup + 60f, jobRef, rp, data)); return; }
            var ev = ResolveEvidence(evId, sig, gid, true);
            if (ev == null && itemBytes != null) { ev = ImportSharedItem(itemBytes, evId, camId, pose); NoteCopy(gid, ev); }
            if (ev == null)
            {
                if (!auto) Toast($"{PlayerLabel(pid)} shared evidence you do not have yet.");
                Plugin.L.LogWarning($"[EVID] evidence '{evId}' ('{sig}', item {gid}) from player {pid} not found on my side");
                return;
            }
            try
            {
                if (target == null) target = cp.activeCase;
                if (target == null) target = cp.CreateNewCase(Case.CaseType.custom, Case.CaseStatus.closable, true, "From player " + pid);
            }
            catch (Exception e) { Plugin.L.LogWarning("[JOB] case for evidence: " + e.Message); }
            if (target == null) return;
            try
            {
                if (keys.Count == 0) keys.Add(Evidence.DataKey.name);
                bool crossed = r.AvailableBytes > 0 && r.GetBool(); string text = r.AvailableBytes > 0 ? r.GetString() : "";
                if (r.AvailableBytes > 0) GetNoteLinks(r, ev);
                if (!HasPin(PinsOn(target), ev.evID, KeysOf(keys)))
                {
                    cp.PinToCasePanel(target, ev, keys, true, Vector2.zero, false);
                    if (jobRef != 0 && !auto) NotePins(jobRef, target, ev.evID);
                    Plugin.L.LogInfo($"[EVID] evidence '{evId}' from player {pid} pinned in case '{target.name}' (here it is '{ev.evID}')");
                }
                if (auto) { SetPinLook(target, ev, KeysOf(keys), crossed, text); NotePins(jobRef, target, ev.evID); } else SetNoteText(ev, keys, text);
                if (!auto) Toast($"{PlayerLabel(pid)} shared evidence: it is pinned to your case '{target.name}'.");
            }
            catch (Exception e) { Plugin.L.LogWarning("[JOB] pinning evidence: " + e.Message); }
        }

        static void JobTick()
        {
            JobLoopDepth = 0;
            try { RulesTick(); } catch (Exception e) { Plugin.L.LogWarning("[RULES] " + e.Message); }
            try { ModifiersTick(); } catch (Exception e) { Plugin.L.LogWarning("[MODS] " + e.Message); }
            try { PermaTick(); } catch (Exception e) { Plugin.L.LogWarning("[MODS] " + e.Message); }
            try { WatchTick(); } catch (Exception e) { Plugin.L.LogWarning("[WANTED] " + e.Message); }
            try { FameTick(); } catch (Exception e) { Plugin.L.LogWarning("[FAME] " + e.Message); }
            try { DebtTick(); } catch (Exception e) { Plugin.L.LogWarning("[DEBT] " + e.Message); }
            try { RatTick(); } catch (Exception e) { Plugin.L.LogWarning("[RAT] " + e.Message); }
            try { RatCollisionTick(); } catch (Exception e) { Plugin.L.LogWarning("[RAT] collisions: " + e.Message); }
            try { WorldMsgQueueTick(); } catch (Exception e) { Plugin.L.LogWarning("[JOB] queue: " + e.Message); }
            try { LeverTick(); } catch (Exception e) { Plugin.L.LogWarning("[SWITCH] levers: " + e.Message); }
            long tj = Perf.T();
            if (IsHost && RtMode == NetMode.Host && Plugin.CfgJobSync.Value) { try { JobIndexStep(); } catch (Exception e) { Plugin.L.LogWarning("[JOB] item table: " + e.Message); } }
            Perf.Add("job item table", tj);
            if (!Plugin.CfgJobSync.Value || manager == null || manager.ConnectedPeersCount == 0) return;
            if (IsHost)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                tj = Perf.T();
                JobHostTick();
                Perf.Add("jobs (host)", tj); tj = Perf.T();
                long t1 = sw.ElapsedMilliseconds;
                try { MurderHostTick(); } catch (Exception e) { if (!murderErrLogged) { murderErrLogged = true; Plugin.L.LogWarning("[MURDER] " + e); } }
                Perf.Add("murders (host)", tj); tj = Perf.T();
                long t2 = sw.ElapsedMilliseconds;
                try { AlarmSnapshotTick(); } catch (Exception e) { Plugin.L.LogWarning("[ALARM] " + e.Message); }
                Perf.Add("alarms (host)", tj);
                if (sw.ElapsedMilliseconds > 40) Plugin.L.LogWarning($"[LAG] host: jobs {t1} ms, murders {t2 - t1} ms, alarms {sw.ElapsedMilliseconds - t2} ms");
            }
            else if (Time.realtimeSinceStartup >= clientLoopAt)
            {
                clientLoopAt = Time.realtimeSinceStartup + 2f;
                try { ClientJobWorldLoop(); } catch (Exception e) { Plugin.L.LogWarning("[JOB] " + e.Message); }
            }
            EvidenceShareTick();
            try { EvidenceTick(); } catch (Exception e) { Plugin.L.LogWarning("[EVID] " + e.Message); }
            PendingJobInfoTick();
            try { PendingObjectivesTick(); } catch (Exception e) { Plugin.L.LogWarning("[JOB] deferred objectives: " + e.Message); }
            try { PendingCompletesTick(); } catch (Exception e) { Plugin.L.LogWarning("[JOB] deferred objective completions: " + e.Message); }
            try { ObjectiveHudTick(); } catch (Exception e) { Plugin.L.LogWarning("[HUD] objectives: " + e.Message); }
            try { JobPhaseReportTick(); } catch (Exception e) { Plugin.L.LogWarning("[JOB] phase: " + e.Message); }
            if (Time.realtimeSinceStartup >= printAt) { printAt = Time.realtimeSinceStartup + 1f; try { PrintLettersTick(); } catch (Exception e) { Plugin.L.LogWarning("[PRINTS] " + e.Message); } }
            if (Time.realtimeSinceStartup >= jobChoiceAt) { jobChoiceAt = Time.realtimeSinceStartup + 1f; try { JobChoicesTick(); } catch (Exception e) { Plugin.L.LogWarning("[JOB] choice: " + e.Message); } }
        }

        internal static double MoneyNow() { return GcGet("money"); }
    }
}
