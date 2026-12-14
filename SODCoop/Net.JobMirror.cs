using System;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace SodCoop
{
    internal static partial class Net
    {
        const byte JNearPass = 32; // second byte of MsgJob
        internal static int JobLoopDepth;
        static bool applyingJobCall, applyingGuestPass;
        static Dictionary<string, DialogPreset> dialogByName;

        internal static bool MirrorJobs
        {
            get { return !IsHost && RtMode == NetMode.Client && manager != null && serverPeer != null && Plugin.CfgJobSync.Value && Plugin.CfgJobHostAuthority.Value; }
        }

        internal static bool MirrorJob(SideJob j)
        {
            try { return j != null && j.accepted && j.state != SideJob.JobState.ended && MirrorJobs; } catch (Exception) { return false; }
        }

        static bool HostJobLoopSync
        {
            get { return IsHost && JobLoopDepth > 0 && manager != null && manager.ConnectedPeersCount > 0 && Plugin.CfgJobSync.Value && Plugin.CfgJobHostAuthority.Value; }
        }

        // The game moves a job on only while its case is the selected one. The host runs the jobs of everyone, so here the selected
        // case must not matter: for the time of the loop every job counts as selected. Returns the case to put to sleep again.
        internal static Case WakeJobCase(SideJob j)
        {
            if (!IsHost || manager == null || manager.ConnectedPeersCount == 0 || !j.accepted || j.state == SideJob.JobState.ended) return null;
            var c = j.thisCase;
            if (c == null || c.isActive) return null;
            c.isActive = true;
            return c;
        }

        internal static void OnJobGuestPass(NewAddress loc, float hours)
        {
            if (loc == null || applyingGuestPass) return;
            if (!HostJobLoopSync) { SharePassNearby(loc, hours); return; }
            jobPasses[loc.id] = SessionData.Instance.gameTime + hours;
            var w = new NetDataWriter(); w.Put(MsgJob); w.Put((byte)26); w.Put(loc.id); w.Put(hours);
            SendMsg(w);
            Plugin.L.LogInfo($"[JOB] the game gave a guest pass to {loc.name} for {hours} h - sending to clients");
        }

        // A pass from a citizen is for whoever stands there. Each player measures the distance from their own position, which is the exact one.
        static void SharePassNearby(NewAddress loc, float hours)
        {
            var me = Player.Instance;
            if (me == null || manager == null || manager.ConnectedPeersCount == 0 || Rules.GuestPassRange <= 0f) return;
            var p = me.transform.position;
            var w = new NetDataWriter(); w.Put(MsgJob); w.Put(JNearPass); w.Put(loc.id); w.Put(SessionData.Instance.gameTime + hours);
            w.Put(p.x); w.Put(p.y); w.Put(p.z);
            SendMsg(w);
            Plugin.L.LogInfo($"[PASS] I got a guest pass to {loc.name} for {hours} h - players within {Rules.GuestPassRange:0.#} m get it too");
        }

        static void OnNearbyPassMsg(NetDataReader r, int pid)
        {
            int id = r.GetInt(); float end = r.GetFloat(); var at = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
            var me = Player.Instance; var gc = GameplayController.Instance;
            if (me == null || gc == null) return;
            NewAddress a;
            if (!CityData.Instance.addressDictionary.TryGetValue(id, out a) || a == null) { Plugin.L.LogWarning($"[PASS] player {pid} got a guest pass: address {id} not found"); return; }
            var d = me.transform.position - at;
            if (d.magnitude > Rules.GuestPassRange || Mathf.Abs(d.y) > 2f) // the height keeps it on one floor
            {
                Plugin.L.LogInfo($"[PASS] player {pid} got a guest pass to {a.name}, I am {d.magnitude:F1} m away ({Mathf.Abs(d.y):F1} m in height) - not for me");
                return;
            }
            float hours = end - SessionData.Instance.gameTime;
            Vector2 have;
            if (hours <= 0f || (gc.guestPasses.TryGetValue(a, out have) && PassEnd(have.x, have.y) > end - 0.05f)) return; // mine lasts as long or longer
            applyingGuestPass = true;
            try { gc.AddGuestPass(a, hours); }
            finally { applyingGuestPass = false; }
            Plugin.L.LogInfo($"[PASS] player {pid} got a guest pass to {a.name}, I am {d.magnitude:F1} m away - I have it too for {hours:F1} h");
            Toast($"{PlayerLabel(pid)} got a guest pass to {a.name}: you have it too.");
        }

        static void SendJobPasses(NetPeer peer)
        {
            float now = SessionData.Instance.gameTime;
            foreach (var kv in jobPasses)
            {
                if (kv.Value <= now) continue;
                var w = new NetDataWriter(); w.Put(MsgJob); w.Put((byte)26); w.Put(kv.Key); w.Put(kv.Value - now);
                SendMsg(w, peer);
            }
        }

        static void OnJobGuestPassMsg(NetDataReader r)
        {
            int id = r.GetInt(); float hours = r.GetFloat();
            NewAddress a;
            if (!CityData.Instance.addressDictionary.TryGetValue(id, out a) || a == null) { Plugin.L.LogWarning($"[JOB] guest pass: address {id} not found"); return; }
            jobPasses[id] = SessionData.Instance.gameTime + hours;
            applyingGuestPass = true;
            try { GameplayController.Instance.AddGuestPass(a, hours); Plugin.L.LogInfo($"[JOB] guest pass to {a.name} for {hours} h - same as the host"); }
            catch (Exception e) { Plugin.L.LogWarning("[JOB] guest pass: " + e.Message); }
            finally { applyingGuestPass = false; }
        }

        static void SendJobCall(int from, int to, Human caller, TelephoneController.CallSource src, float ring, bool specific)
        {
            var w = new NetDataWriter(); w.Put(MsgJob); w.Put((byte)24);
            w.Put(from); w.Put(to); w.Put(caller != null && !caller.isPlayer ? caller.humanID : -1);
            w.Put((int)src.callType); w.Put(src.dds ?? ""); w.Put(src.audio ?? ""); w.Put(src.dialog ?? ""); w.Put(src.job); w.Put((int)src.convoType);
            w.Put(src.dialogGreeting != null ? src.dialogGreeting.name : ""); w.Put(ring); w.Put(specific);
            SendMsg(w);
            Plugin.L.LogInfo($"[PHONE] job {src.job} phone call {from} -> {to} ('{src.dialog}') - also sent to clients");
        }

        static void OnJobCallMsg(NetDataReader r)
        {
            int from = r.GetInt(), to = r.GetInt(), callerId = r.GetInt();
            var type = (TelephoneController.CallType)r.GetInt();
            string dds = r.GetString(), audio = r.GetString(), dialog = r.GetString(); int job = r.GetInt();
            var convo = (InteractionController.ConversationType)r.GetInt();
            string greet = r.GetString(); float ring = r.GetFloat(); bool specific = r.GetBool();
            var tc = TelephoneController.Instance; var p = Player.Instance;
            if (tc == null || p == null) return;
            try
            {
                var cs = new TelephoneController.CallSource(type, dds);
                cs.dds = dds; cs.audio = audio; cs.dialog = dialog; cs.job = job; cs.convoType = convo;
                cs.dialogGreeting = FindDialogPreset(greet);
                Human caller = null;
                if (callerId >= 0) CityData.Instance.GetHuman(callerId, out caller, false);
                applyingJobCall = true;
                var call = tc.CreateNewCall(from, to, caller, p, cs, ring, specific);
                Plugin.L.LogInfo($"[PHONE] job {job} phone call from the host: {from} -> {to} ('{dialog}'), created: {call != null}");
            }
            catch (Exception e) { Plugin.L.LogWarning("[PHONE] job phone call: " + e.Message); }
            finally { applyingJobCall = false; }
        }

        static DialogPreset FindDialogPreset(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (dialogByName == null)
            {
                dialogByName = new Dictionary<string, DialogPreset>();
                foreach (var d in Resources.FindObjectsOfTypeAll<DialogPreset>())
                    if (d != null && !string.IsNullOrEmpty(d.name) && !dialogByName.ContainsKey(d.name)) dialogByName[d.name] = d;
            }
            DialogPreset res; dialogByName.TryGetValue(name, out res);
            return res;
        }
    }
}
