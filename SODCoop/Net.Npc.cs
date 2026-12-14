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
        static System.Collections.Generic.Dictionary<int, Citizen> npcById;
        static float npcMapAt, npcSendAt, npcLogAt;
        static int npcRoll;
        static bool npcErrLogged, npcClientPaused, npcMissLogged;
        static int npcSentCount, npcRecvCount;

        class NpcTarget
        {
            public Citizen c;
            public Vector3 pos; public float yaw, speed;
            public byte flags, flags2, idle, arms, carryItem, combatArms, outfit = 255;
            public int apOutfit = -1, apKo = -1; public float outfitTry;
            public bool fresh = true, snap = true, wasTalking;
            public float lastLoc; public Vector3 lastLocPos;
            public float lastSpeed = -1f;
            public int ap = -1;
            public int apIdle = -1, apArms = -1, apCarry = -1, apCombat = -1;
            public float atkUntil, combatHoldUntil; public bool atkHeld; public int curCombat = -1;
            public int rev, doneRev = -1; public bool settled; public int slot;
            public float getUpCheckAt;
            public readonly Track track = new Track(); public uint stamp; public bool leftAlone; // somebody else moved the body
        }
        static readonly PeerClock npcClock = new PeerClock(); // client: the host's, for citizens

        static int npcFrame;
        static readonly System.Collections.Generic.Dictionary<int, NpcTarget> npcTargets = new System.Collections.Generic.Dictionary<int, NpcTarget>();

        static void BuildNpcMap()
        {
            npcMapAt = Time.unscaledTime;
            if (npcById == null) npcById = new System.Collections.Generic.Dictionary<int, Citizen>();
            var list = CityData.Instance.citizenDirectory;
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                var c = list[i];
                if (c == null) continue;
                try { npcById[c.humanID] = c; } catch (Exception __e) { Err.Swallow(__e); }
            }
        }

        internal static bool ForcingPlay;
        static bool invokesKept, worldAliveLogged;

        static bool KeepWorld()
        {
            return Rules.WorldNeverPauses && manager != null && RtMode != NetMode.Off && Started;
        }

        internal static bool ForcePlayBegin()
        {
            if (ForcingPlay || !KeepWorld()) return false;
            var sd = SessionData.Instance;
            if (sd == null || sd.play) return false;
            try { if (!sd.startedGame) return false; } catch (Exception) { return false; }
            if (CitizensFrozen) { CitizensFrozen = false; UnfreezeCitizens(); }
            sd.play = true; ForcingPlay = true;
            if (!worldAliveLogged) { worldAliveLogged = true; Plugin.L.LogInfo("[PAUSE] game is paused, but the world keeps running (multiplayer)"); }
            return true;
        }

        /// <summary>The game has been paused: it stops the animation of every citizen in view. Where the world keeps running they would slide along like statues.</summary>
        internal static bool CitizensFrozen;

        static void UnfreezeCitizens()
        {
            foreach (var c in CityData.Instance.citizenDirectory)
                try
                {
                    var ac = c != null ? c.animationController : null;
                    if (ac != null && ac.mainAnimator != null && ac.mainAnimator.speed != ac.unpausedAnimatorSpeed) ac.mainAnimator.speed = ac.unpausedAnimatorSpeed;
                }
                catch (Exception e) { Err.Swallow(e); }
        }

        static bool forcePlayStuckLogged;

        internal static void ForcePlayWatch()
        {
            if (!ForcingPlay) return;
            ForcePlayEnd();
            if (!forcePlayStuckLogged) { forcePlayStuckLogged = true; Plugin.L.LogWarning("[PAUSE] pause stayed locked after a game error - lock released"); }
        }

        internal static void ForcePlayEnd()
        {
            ForcingPlay = false;
            try { var sd = SessionData.Instance; if (sd != null) sd.play = false; } catch (Exception __e) { Err.Swallow(__e); }
        }

        internal static bool OnGameSpeedChange(CitizenBehaviour cb)
        {
            var sd = SessionData.Instance;
            if (sd == null) return true;
            if (!sd.play)
            {
                if (!KeepWorld()) return true;
                invokesKept = true;
                worldAliveLogged = false;
                return false;
            }
            if (invokesKept) { invokesKept = false; try { cb.CancelInvoke(); } catch (Exception __e) { Err.Swallow(__e); } }
            return true;
        }

        static readonly System.Collections.Generic.HashSet<int> tickRaised = PerSave.New<System.Collections.Generic.HashSet<int>>();
        static readonly System.Collections.Generic.List<Vector3> remoteSpots = new System.Collections.Generic.List<Vector3>();
        static float tickRaiseAt, remoteSpotsAt;
        static int tickRaiseLogN;

        static void RefreshRemoteSpots()
        {
            if (Time.unscaledTime - remoteSpotsAt < 0.5f) return;
            remoteSpotsAt = Time.unscaledTime;
            remoteSpots.Clear();
            SyncCur();
            foreach (var rp in players) if (rp.avatar != null) remoteSpots.Add(rp.targetPos);
        }

        static NewAIController.AITickRate RateNearPlayers(Human h)
        {
            RefreshRemoteSpots();
            if (remoteSpots.Count == 0) return NewAIController.AITickRate.veryLow;
            Vector3 p = h.transform.position;
            float d2 = float.MaxValue;
            foreach (var v in remoteSpots) d2 = Mathf.Min(d2, (p - v).sqrMagnitude);
            if (d2 < 15f * 15f) return NewAIController.AITickRate.veryHigh;
            if (d2 < 35f * 35f) return NewAIController.AITickRate.high;
            if (d2 < 70f * 70f) return NewAIController.AITickRate.medium;
            return NewAIController.AITickRate.veryLow;
        }

        internal static void RaiseTickNearPlayers(Human h)
        {
            if (!IsHost || manager == null || manager.ConnectedPeersCount == 0 || h == null || h.isPlayer) return;
            var ai = h.ai; if (ai == null) return;
            var want = RateNearPlayers(h);
            if (want == NewAIController.AITickRate.veryLow) return;
            if ((int)ai.desiredTickRate < (int)want) ai.SetDesiredTickRate(want, false);
            tickRaised.Add(h.humanID);
        }

        static bool applyingKey;

        internal static void OnKeyringAddress(Actor a, NewAddress ad)
        {
            if (applyingKey || a == null || ad == null || !a.isPlayer || manager == null || manager.ConnectedPeersCount == 0 || !Plugin.CfgJobSync.Value) return;
            int job = 0;
            var ctl = SideJobController.Instance;
            if (ctl != null && ctl.allJobsDictionary != null)
                foreach (var kv in ctl.allJobsDictionary)
                {
                    var j = kv.Value;
                    if (j == null || !j.accepted || j.state == SideJob.JobState.ended) continue;
                    if ((j.poster != null && j.poster.home != null && j.poster.home.id == ad.id) || (j.purp != null && j.purp.home != null && j.purp.home.id == ad.id)) { job = j.jobID; break; }
                }
            if (job <= 0) { Plugin.L.LogInfo($"[JOB] I was given keys to {ad.name} - not from a job, not sharing them"); return; }
            var w = new NetDataWriter(); w.Put(MsgJob); w.Put((byte)21); w.Put(ad.id); w.Put(job);
            SendMsg(w);
            Plugin.L.LogInfo($"[JOB] job {job}: I was given keys to {ad.name} (doors, mailbox) - giving them to all players");
        }

        static float lookLogAt;

        internal static void BeforeLookAround(DialogPreset p, Citizen c)
        {
            if (p == null || c == null || (int)p.specialCase != 10 || IsHost || manager == null || manager.ConnectedPeersCount == 0) return;
            c.UpdateGameLocation(0f, false);
        }

        internal static void AfterLookAround(DialogPreset p, Citizen c, bool ok)
        {
            if (p == null || c == null || (int)p.specialCase != 10 || manager == null || manager.ConnectedPeersCount == 0) return;
            if (Time.unscaledTime - lookLogAt < 3f) return;
            lookLogAt = Time.unscaledTime;
            var home = c.home; var loc = c.currentGameLocation;
            bool pass = false;
            try { var gc = GameplayController.Instance; pass = home != null && gc != null && gc.guestPasses != null && gc.guestPasses.ContainsKey(home); } catch (Exception __e) { Err.Swallow(__e); }
            Plugin.L.LogInfo($"[DIALOG] 'look around' with citizen {c.humanID}: {(ok ? "allowed" : "not allowed")}; home {(home != null ? home.name : "none")}, " +
                $"the citizen is now in {(loc != null ? loc.name : "nowhere")}, pass {(pass ? "already have it" : "none")}");
        }

        static int cctvCalls, cctvShots;
        static float cctvLogAt;

        internal static void OnCctvCapture(bool made) { cctvCalls++; if (made) cctvShots++; }

        static void CctvTick()
        {
            float now = Time.unscaledTime;
            if (now - cctvLogAt < 60f) return;
            cctvLogAt = now;
            int recs = 0, stored = 0, maxCap = 0; float oldest = float.MaxValue, newest = 0f;
            var cb = CitizenBehaviour.Instance;
            var list = cb != null ? cb.sceneRecorders : null;
            if (list != null)
                foreach (var r in list)
                {
                    if (r == null) continue;
                    recs++;
                    var it = r.interactable;
                    int n = it != null && it.cap != null ? it.cap.Count : 0;
                    stored += n; if (n > maxCap) maxCap = n;
                    if (r.lastCaptureAt < oldest) oldest = r.lastCaptureAt;
                    if (r.lastCaptureAt > newest) newest = r.lastCaptureAt;
                }
            var sd = SessionData.Instance;
            if (sd != null && list != null && newest > sd.gameTime + 0.05f)
            {
                float back = sd.gameTime - 1f; int fixedN = 0;
                foreach (var r in list) if (r != null && r.lastCaptureAt > sd.gameTime + 0.05f) { r.lastCaptureAt = back; fixedN++; }
                Plugin.L.LogInfo($"[CCTV] {fixedN} cameras had a last capture 'from the future' ({oldest:F2}..{newest:F2} at time {sd.gameTime:F2}) - they were waiting for it and not recording. Reset");
            }
            Plugin.Dbg($"[CCTV] per minute: cameras tried to record {cctvCalls} times, recorded {cctvShots}; cameras {recs}, frames in memory {stored} (up to {maxCap} on one); " +
                $"game time {(sd != null ? sd.gameTime : 0f):F2}, last camera captures from {(recs > 0 ? oldest : 0f):F2} to {newest:F2}");
            cctvCalls = cctvShots = 0;
        }

        static void TickRateTick()
        {
            float now = Time.unscaledTime;
            if (now < tickRaiseAt) return;
            tickRaiseAt = now + 1f;
            int up = 0, back = 0;
            foreach (var kv in npcById)
            {
                var c = kv.Value; if (c == null) continue;
                try
                {
                    if (c.isDead || c.ai == null) continue;
                    var want = RateNearPlayers(c);
                    if (want != NewAIController.AITickRate.veryLow)
                    {
                        if ((int)c.ai.desiredTickRate < (int)want) { c.ai.SetDesiredTickRate(want, false); up++; }
                        tickRaised.Add(kv.Key);
                    }
                    else if (tickRaised.Remove(kv.Key)) { c.UpdateTickRateOnProx(); back++; }
                }
                catch (Exception __e) { Err.Swallow(__e); }
            }
            if ((up > 0 || back > 0) && tickRaiseLogN++ % 20 == 0) Plugin.Dbg($"[NPC] host: citizens near other players sped up {up}, returned to the game {back}, total sped up {tickRaised.Count}");
        }

        static void NpcTick(float dt)
        {
            if (!Plugin.CfgNpcSync.Value || manager == null || manager.ConnectedPeersCount == 0) return;
            if (npcById == null || npcById.Count == 0 || Time.unscaledTime - npcMapAt > 30f) BuildNpcMap();
            if (npcById.Count == 0) return;
            long tq = Perf.T();
            PuppetsFrame(dt);
            Perf.Add("citizens: puppets", tq); tq = Perf.T();
            CorpseTick();
            Perf.Add("citizens: bodies", tq); tq = Perf.T();
            try { CctvTick(); } catch (Exception __e) { Err.Swallow(__e); }
            Perf.Add("citizens: cameras", tq);
            try { if (IsHost) HostTalkHoldTick(); else ClientTalkTick(); } catch (Exception __e) { Err.Swallow(__e); }
            if (!IsHost) { tq = Perf.T(); NpcClientTick(dt); Perf.Add("citizens: client movement", tq); return; }
            if (IsHost) { NpcSendTick(); try { TickRateTick(); } catch (Exception e) { if (!npcErrLogged) { npcErrLogged = true; Plugin.L.LogWarning("[NPC] tick rate: " + e.Message); } } }
            else NpcClientTick(dt);
        }

        static void PutNpc(NetDataWriter w, Citizen c)
        {
            Vector3 p = c.transform.position;
            w.Put(c.humanID);
            w.Put(p.x); w.Put(p.y); w.Put(p.z);
            w.Put(c.transform.eulerAngles.y);
            float sp = 0f; try { sp = c.currentNormalizedSpeed; } catch (Exception __e) { Err.Swallow(__e); }
            w.Put(sp);
            int f = 0;
            try { if (c.isDead) f |= 1; } catch (Exception __e) { Err.Swallow(__e); }
            try { if (c.ai != null && c.ai.ko) f |= 2; } catch (Exception __e) { Err.Swallow(__e); }
            try { if (c.ai != null && c.ai.inCombat) f |= 4; } catch (Exception __e) { Err.Swallow(__e); }
            try { if (c.isInBed) f |= 8; } catch (Exception __e) { Err.Swallow(__e); }
            try { if (c.isInLowBed) f |= 16; } catch (Exception __e) { Err.Swallow(__e); }
            try { if (c.isRunning) f |= 128; } catch (Exception __e) { Err.Swallow(__e); }
            int f2 = 0;
            try { if (c.isMoving) f2 |= 1; } catch (Exception __e) { Err.Swallow(__e); }
            try { if (c.ai != null && c.ai.restrained) f2 |= 2; } catch (Exception __e) { Err.Swallow(__e); }
            if (c.removedFromWorld) f2 |= 4; // in prison, or has left the city
            int idle = 0, arms = 0, carry = 0, comb = 0;
            try
            {
                var ac = c.animationController;
                if (ac != null)
                {
                    idle = (int)ac.idleAnimationState; arms = (int)ac.armsBoolAnimationState;
                    var an = ac.mainAnimator;
                    if (an != null)
                    {
                        if (an.GetBool("carryingItem")) f |= 32;
                        carry = an.GetInteger("carryItem"); comb = an.GetInteger("combatArmsOverride");
                    }
                }
            }
            catch (Exception __e) { Err.Swallow(__e); }
            int outfit = 255;
            try { var oc = c.outfitController; if (oc != null) outfit = (int)oc.currentOutfit; } catch (Exception __e) { Err.Swallow(__e); }
            w.Put((byte)f); w.Put((byte)f2); w.Put((byte)idle); w.Put((byte)arms); w.Put((byte)carry); w.Put((byte)comb); w.Put((byte)outfit);
        }

        sealed class NpcSent { public byte[] data = new byte[48]; public int len; public float at = -100f; public byte repeat; }
        const int NpcPerPacket = 28;                                             // keeps a packet below the 1023 bytes that can go unreliably
        static NetDataWriter npcScratch = new NetDataWriter();
        static int npcBytes, npcSkipped;

        static void NpcSendTick()
        {
            float now = Time.unscaledTime;
            if (now - npcSendAt < Mathf.Max(0.03f, Plugin.CfgNpcRate.Value)) return;
            npcSendAt = now;
            SyncCur();
            float rMid = Plugin.CfgNpcRange.Value; float rNear = rMid * 0.33f;
            float rNear2 = rNear * rNear, rMid2 = rMid * rMid;
            float baseIv = Mathf.Max(0.03f, Plugin.CfgNpcRate.Value);
            var all = new System.Collections.Generic.List<Citizen>(npcById.Values);
            NpcActPoll(all);
            var recs = new System.Collections.Generic.List<(NpcSent, byte)>[players.Count];
            for (int pi = 0; pi < recs.Length; pi++) recs[pi] = new System.Collections.Generic.List<(NpcSent, byte)>();
            for (int i = 0; i < all.Count; i++)
            {
                var c = all[i];
                if (c == null || IsPuppetCit(c)) continue;
                Vector3 p; try { p = c.transform.position; } catch (Exception) { continue; }
                int len = 0;
                for (int pi = 0; pi < players.Count; pi++)
                {
                    var rp = players[pi];
                    float d2 = (p - rp.targetPos).sqrMagnitude, iv, keep;
                    if (d2 < rNear2) { iv = baseIv; keep = 1f; }
                    else if (d2 < rMid2) { iv = baseIv * 3f; keep = 1.5f; }
                    else { iv = baseIv * 8f; keep = 3f; }
                    NpcSent st;
                    if (!rp.npcSent.TryGetValue(c.humanID, out st)) rp.npcSent[c.humanID] = st = new NpcSent();
                    float age = now - st.at;
                    if (age < iv) { npcSkipped++; continue; }
                    if (len == 0)
                    {
                        npcScratch.Reset();
                        try { PutNpc(npcScratch, c); } catch (Exception) { break; }
                        len = npcScratch.Length;
                        if (len > st.data.Length) break;
                    }
                    if (st.len != len || !new ReadOnlySpan<byte>(npcScratch.Data, 0, len).SequenceEqual(new ReadOnlySpan<byte>(st.data, 0, len)))
                    {
                        Buffer.BlockCopy(npcScratch.Data, 0, st.data, 0, len); st.len = len;
                        st.repeat = 2; // the last change before standing still may get lost: say it twice more
                    }
                    else if (st.repeat > 0) st.repeat--;
                    else if (age < keep) { npcSkipped++; continue; }
                    st.at = now;
                    recs[pi].Add((st, (byte)Mathf.Clamp(Mathf.RoundToInt(iv * 100f), 1, 255)));
                }
            }
            for (int pi = 0; pi < recs.Length; pi++)
                for (int pos = 0; pos < recs[pi].Count; pos += NpcPerPacket)
                {
                    int n = Math.Min(NpcPerPacket, recs[pi].Count - pos);
                    var w = new NetDataWriter();
                    w.Put(MsgNpc); w.Put(StampNow()); w.Put((byte)n);
                    for (int i = 0; i < n; i++) { var (st, every) = recs[pi][pos + i]; w.Put(every); w.Put(st.data, 0, st.len); }
                    SendMsg(w, players[pi].peer);
                    npcSentCount += n; npcBytes += w.Length;
                }
            if (now - npcLogAt > 15f)
            {
                npcLogAt = now;
                Plugin.Dbg($"[NPC] host: records sent in 15 s: {npcSentCount} (~{npcBytes / 15 / 1024f:F1} KB/s), skipped as unchanged/distant: {npcSkipped}, citizens: {all.Count}");
                npcSentCount = 0; npcBytes = 0; npcSkipped = 0;
            }
        }

        static void OnNpcMessage(NetDataReader r)
        {
            uint stamp = r.GetUInt();
            npcClock.Note(stamp);
            int n = r.GetByte();
            for (int i = 0; i < n; i++)
            {
                float every = r.GetByte() * 10f;
                int id = r.GetInt();
                Vector3 p = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat());
                float yaw = r.GetFloat(); float sp = r.GetFloat();
                byte f = r.GetByte(), f2 = r.GetByte(), idle = r.GetByte(), arms = r.GetByte(), carry = r.GetByte(), comb = r.GetByte(), outfit = r.GetByte();
                if (npcById == null || !npcById.ContainsKey(id)) { try { BuildNpcMap(); } catch (Exception __e) { Err.Swallow(__e); } }
                Citizen c; if (npcById == null || !npcById.TryGetValue(id, out c) || c == null)
                {
                    if (!npcMissLogged && npcById != null && npcById.Count > 0) { npcMissLogged = true; Plugin.L.LogWarning($"[NPC] citizen {id} not found on my side"); }
                    continue;
                }
                NpcTarget t;
                if (!npcTargets.TryGetValue(id, out t)) { t = new NpcTarget { c = c }; npcTargets[id] = t; }
                if (!Newer(stamp, ref t.stamp)) continue;
                t.track.Add(stamp, every, p, Quaternion.Euler(0f, yaw, 0f), 4f, sp);
                t.c = c; t.pos = p; t.yaw = yaw; t.speed = sp; t.flags = f; t.flags2 = f2; t.idle = idle; t.arms = arms; t.carryItem = carry; t.combatArms = comb; t.outfit = outfit;
                t.rev++; t.settled = false;
                npcRecvCount++;
            }
        }

        static void NpcClientTick(float dt)
        {
            CasingTick();
            if (npcTargets.Count == 0) return;
            if (!npcClientPaused || !Game.Instance.pauseAI) // loading a city turns it off again
            {
                try { Game.Instance.SetPauseAI(true); npcClientPaused = true; Plugin.L.LogInfo("[NPC] client: citizen AI stopped, following the host"); }
                catch (Exception e) { Plugin.L.LogWarning($"[NPC] SetPauseAI: {e.Message}"); }
            }
            if (Time.unscaledTime - npcLogAt > 15f)
            {
                npcLogAt = Time.unscaledTime;
                Plugin.L.LogInfo($"[NPC] client: records received in 15 s: {npcRecvCount}, citizens driven: {npcTargets.Count}");
                npcRecvCount = 0;
            }
            npcFrame++;
            float now = Time.unscaledTime;
            Vector3 eye = Vector3.zero; bool haveEye = false;
            try { var cm = Camera.main; if (cm != null) { eye = cm.transform.position; haveEye = true; } } catch (Exception __e) { Err.Swallow(__e); }
            int locBudget = 8, slotSeq = 0;
            foreach (var kv in npcTargets)
            {
                var t = kv.Value; var c = t.c;
                t.slot = slotSeq++;
                if (t.settled && t.doneRev == t.rev && ((npcFrame + t.slot) % 90) != 0 && now >= t.atkUntil && !t.atkHeld && now >= t.combatHoldUntil && t.curCombat != 1) continue;
                bool far = haveEye && (t.pos - eye).sqrMagnitude > 1600f;
                if (far && !t.snap && t.doneRev == t.rev && ((npcFrame + t.slot) % 3) != 0) continue;
                try
                {
                    if (c == null) continue;
                    if (IsPuppetId(kv.Key)) continue;
                    var tr = c.transform;
                    if (tr == null) continue;
                    bool talking = false;
                    try { talking = c.inConversation || kv.Key == clientTalkHid; } catch (Exception __e) { Err.Swallow(__e); }
                    if (talking)
                    {
                        if (!t.wasTalking) { t.wasTalking = true; Plugin.L.LogInfo($"[NPC] conversation with citizen {kv.Key}: my y={tr.position.y:F2}, host's y={t.pos.y:F2}; not touching the position"); }
                        if (kv.Key == clientTalkHid) FaceLocalPlayer(tr, dt);
                        ApplyNpcState(t); LegSpeed(t, t.speed); t.leftAlone = true;
                        continue;
                    }
                    t.wasTalking = false;
                    if ((t.flags & 2) != 0 && !t.snap) { ApplyNpcState(t); t.leftAlone = true; continue; }
                    Vector3 cur = tr.position;
                    Vector3 to; Quaternion face;
                    if (!t.track.Show(npcClock, out to, out face)) continue;
                    if (t.leftAlone && !t.snap && (cur - to).sqrMagnitude < 16f) { t.track.Ease(cur - to, tr.rotation * Quaternion.Inverse(face)); to = cur; face = tr.rotation; }
                    t.leftAlone = false; t.snap = false;
                    tr.position = to; tr.rotation = face;
                    float legs = t.track.Speed;
                    // the host's game moves citizens its player does not see in steps and calls them standing in between
                    if (t.track.Pace > 0.3f && (t.flags & (1 | 8 | 16)) == 0) legs = Mathf.Max(legs, Mathf.Min(c.movementWalkSpeed, t.track.Pace) / c.movementRunSpeed);
                    LegSpeed(t, legs);
                    t.settled = t.track.Resting;
                    if (t.doneRev != t.rev || (t.outfit != 255 && t.apOutfit != t.outfit)) { ApplyNpcState(t); if (t.apOutfit == t.outfit || t.outfit == 255) t.doneRev = t.rev; }
                    ArmsLayerForAttack(t);
                    CombatSync(t);
                    if (locBudget > 0 && Time.unscaledTime - t.lastLoc > 0.5f && (t.lastLocPos - tr.position).sqrMagnitude > 0.25f)
                    {
                        t.lastLoc = Time.unscaledTime; t.lastLocPos = tr.position; locBudget--;
                        try { c.UpdateGameLocation(0f, false); } catch (Exception __e) { Err.Swallow(__e); }
                    }
                }
                catch (Exception __e) { Err.Swallow(__e); }
            }
        }

        /// <summary>The legs go as fast as the body is shown to move, not as fast as it does by now on the host.</summary>
        static void LegSpeed(NpcTarget t, float speed)
        {
            if (speed == t.lastSpeed || (Mathf.Abs(speed - t.lastSpeed) < 0.01f && speed != t.speed)) return;
            t.lastSpeed = speed;
            try { t.c.currentNormalizedSpeed = t.c.desiredNormalizedSpeed = speed; t.c.UpdateMovementSpeed(); } catch (Exception e) { Err.Swallow(e); }
        }

        static void ArmsLayerForAttack(NpcTarget t)
        {
            if (!t.atkHeld && Time.unscaledTime >= t.atkUntil) return;
            var c = t.c; if (c == null) return;
            var ac = c.animationController; if (ac == null) return;
            var an = ac.mainAnimator; if (an == null || an.layerCount < 2) return;
            if (Time.unscaledTime < t.atkUntil)
            {
                try { an.SetLayerWeight(1, 1f); } catch (Exception __e) { Err.Swallow(__e); }
                try { ac.armsLayerDesiredWeight = 1f; } catch (Exception __e) { Err.Swallow(__e); }
                t.atkHeld = true;
            }
            else if (t.atkHeld)
            {
                t.atkHeld = false;
                if (t.arms == 0 && t.carryItem == 0)
                {
                    try { an.SetLayerWeight(1, 0f); } catch (Exception __e) { Err.Swallow(__e); }
                    try { ac.armsLayerDesiredWeight = 0f; } catch (Exception __e) { Err.Swallow(__e); }
                }
            }
        }

        static void CombatSync(NpcTarget t)
        {
            var c = t.c; if (c == null) return;
            float now = Time.unscaledTime;
            if ((t.flags & 4) != 0) t.combatHoldUntil = Math.Max(t.combatHoldUntil, now + 1.0f);
            int want = now < t.combatHoldUntil ? 1 : 0;
            if (t.curCombat == want) return;
            bool first = t.curCombat < 0;
            t.curCombat = want;
            if (first && want == 0) return;
            bool cmb = want == 1;
            try { if (c.ai != null) { c.ai.SetInCombat(cmb, true); if (cmb) c.ai.UpdateCurrentWeapon(); } } catch (Exception e) { if (!combatErrLogged) { combatErrLogged = true; Plugin.L.LogWarning($"[NPCACT] ai.SetInCombat: {e.Message}"); } }
            try { var ac = c.animationController; if (ac != null) ac.SetInCombat(cmb); } catch (Exception __e) { Err.Swallow(__e); }
        }

        static void MakeCorpseSearchable(Citizen c)
        {
            var cc = CitizenControls.Instance;
            var pr = cc != null ? cc.deadBodySearchInteractable : null;
            if (pr == null || c == null || c.outfitController == null) return;
            if (c.interactable != null && c.interactable.preset == pr) return;
            var anchor = c.outfitController.GetBodyAnchor(CitizenOutfitController.CharacterAnchor.upperTorso);
            if (anchor == null) return;
            var old = c.interactableController;
            if (old != null)
            {
                try { if (old.coll != null) UnityEngine.Object.Destroy(old.coll); } catch (Exception __e) { Err.Swallow(__e); }
                UnityEngine.Object.Destroy(old);
            }
            var it = InteractableCreator.Instance.CreateCitizenInteractable(pr, c, anchor, c.evidenceEntry);
            var ic = anchor.gameObject.AddComponent<InteractableController>();
            var mc = anchor.gameObject.AddComponent<MeshCollider>();
            if (mc != null) { mc.convex = true; mc.isTrigger = true; }
            ic.coll = mc;
            ic.Setup(it);
            if (it != null) { it.objectRef = c; c.interactable = it; c.interactableController = ic; try { it.UpdateCurrentActions(); } catch (Exception __e) { Err.Swallow(__e); } }
            Plugin.L.LogInfo($"[NPC] citizen {c.humanID}: body can be searched");
        }
    }
}
