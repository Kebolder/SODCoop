using System;
using System.Collections.Generic;
using UnityEngine;

namespace SodCoop
{
    // Every player answers only for their own crimes. A client plays in a copy of the host's save, so fines, wanted
    // status and guest passes of the host must be taken out, and the client's own come from the profile.
    internal static partial class Net
    {
        public sealed class ProfFine { public int address, obj, crime, penalty; public bool confirmed; }
        public sealed class ProfTimed { public int id; public float from, until; }

        // passes that a shared job gave to everyone in this session: address -> game time it ends
        static readonly Dictionary<int, float> jobPasses = PerSave.New<Dictionary<int, float>>();

        // The game keeps a pass as (end, length in hours); the end is always the bigger one.
        static float PassEnd(float x, float y) { return Mathf.Max(x, y); }

        static void CaptureCrime(ProfileData pd)
        {
            foreach (var f in StatusController.Instance.activeFineRecords)
                if (f != null) pd.fines.Add(new ProfFine { address = f.addressID, obj = f.objectID, crime = (int)f.crime, penalty = f.forcedPenalty, confirmed = f.confirmed });
            float now = SessionData.Instance.gameTime;
            foreach (var b in CityBuildings.Instance.buildingDirectory)
                if (b != null && b.wantedInBuilding > now) pd.wanted.Add(new ProfTimed { id = b.buildingID, until = b.wantedInBuilding });
            foreach (var kv in GameplayController.Instance.guestPasses)
                if (kv.Key != null && PassEnd(kv.Value.x, kv.Value.y) > now) pd.passes.Add(new ProfTimed { id = kv.Key.id, from = kv.Value.x, until = kv.Value.y });
        }

        // pd may be null: a new player starts with a clean record
        static void RestoreCrime(Player p, ProfileData pd)
        {
            var cd = CityData.Instance; var sc = StatusController.Instance; var gc = GameplayController.Instance;
            if (cd == null || sc == null || gc == null) return;
            float now = SessionData.Instance.gameTime;
            int hadFines = sc.activeFineRecords.Count, hadPasses = gc.guestPasses.Count, hadWanted = 0;

            sc.activeFineRecords.Clear();
            gc.guestPasses.Clear();
            foreach (var b in CityBuildings.Instance.buildingDirectory)
            {
                if (b == null) continue;
                if (b.wantedInBuilding > now) hadWanted++;
                b.wantedInBuilding = 0f;
            }
            foreach (var kv in cd.addressDictionary)
                if (kv.Value != null && kv.Value.escalation != null && kv.Value.escalation.Count > 0) kv.Value.RemoveEscalation(p, true);

            if (pd != null)
            {
                NewAddress a;
                foreach (var f in pd.fines)
                {
                    cd.addressDictionary.TryGetValue(f.address, out a);
                    sc.AddFineRecord(a, f.obj > 0 ? FindById(f.obj) : null, (StatusController.CrimeType)f.crime, f.confirmed, f.penalty, true);
                }
                foreach (var t in pd.wanted) { var b = BuildingById(t.id); if (b != null && t.until > now) b.wantedInBuilding = t.until; }
                foreach (var t in pd.passes) if (PassEnd(t.from, t.until) > now && cd.addressDictionary.TryGetValue(t.id, out a) && a != null) gc.AddGuestPass(a, new Vector2(t.from, t.until));
            }
            foreach (var kv in jobPasses)
            {
                NewAddress a;
                if (kv.Value > now && cd.addressDictionary.TryGetValue(kv.Key, out a) && a != null && !gc.guestPasses.ContainsKey(a)) { applyingGuestPass = true; try { gc.AddGuestPass(a, kv.Value - now); } finally { applyingGuestPass = false; } }
            }
            Plugin.L.LogInfo($"[CRIME] taken out from the host's save: fines {hadFines}, wanted in {hadWanted} buildings, passes {hadPasses}; mine now: fines {sc.activeFineRecords.Count}, wanted in {(pd != null ? pd.wanted.Count : 0)}, passes {gc.guestPasses.Count}");
        }

        // ---- who sees and chases me: citizens think only on the host, so the client copies the host's answer

        static readonly Dictionary<int, byte> hostWatch = PerSave.New<Dictionary<int, byte>>(); // humanID -> Watch* flags
        const byte WatchSees = 1, WatchChases = 2;
        static int watchShown = -1;

        static byte WatchFlags(Citizen h, Citizen puppet)
        {
            byte f = 0;
            IntPtr ptr = puppet.Pointer;
            if (h.seesIllegal != null && h.seesIllegal.ContainsKey(puppet)) f |= WatchSees;
            var ai = h.ai;
            // the attack target may still be the one from an earlier fight, so it counts only when nobody is being chased
            var after = ai == null ? null : ai.persuitTarget != null ? ai.persuitTarget : ai.inCombat ? ai.attackTarget : null;
            if (after != null && after.Pointer == ptr) f |= WatchChases;
            return f;
        }

        static void ClientApplyWatchers(float now)
        {
            if (now - hostWatchAt > 3f) return;
            var p = Player.Instance;
            var list = CityData.Instance != null ? CityData.Instance.citizenDirectory : null;
            if (p == null || list == null) return;
            int added = 0, removed = 0, sees = 0, chases = 0;
            for (int i = 0; i < list.Count; i++)
            {
                var h = list[i]; if (h == null || h.isPlayer) continue;
                byte want; hostWatch.TryGetValue(h.humanID, out want);
                try
                {
                    bool wantSee = (want & WatchSees) != 0, has = h.seesIllegal != null && h.seesIllegal.ContainsKey(p);
                    if (wantSee) sees++;
                    if (wantSee && !has) { h.AddToSeesIllegal(p, 1f); added++; }
                    else if (!wantSee && has)
                    {
                        h.RemoveFromSeesIllegal(p, 1f);
                        if (h.seesIllegal.ContainsKey(p)) h.seesIllegal.Remove(p);
                        p.witnessesToIllegalActivity.Remove(h); removed++;
                    }
                    bool wantChase = (want & WatchChases) != 0; has = p.persuedBy.Contains(h);
                    if (wantChase) chases++;
                    if (wantChase && !has) { p.AddPersuedBy(h); added++; }
                    else if (!wantChase && has) { p.RemovePersuedBy(h); p.persuedBy.Remove(h); removed++; }
                }
                catch (Exception e) { Err.Swallow(e); }
            }
            // The game confirms a trespassing fine when a citizen sees an illegal action; that check runs only where citizens think.
            if (sees > 0 && p.isTrespassing && p.illegalActionActive && p.currentGameLocation != null && p.currentGameLocation.thisAsAddress != null)
                StatusController.Instance.ConfirmFine(p.currentGameLocation.thisAsAddress, null, StatusController.CrimeType.trespassing);
            if (added + removed > 0) p.UpdateIllegalStatus();
            int shown = sees * 1000 + chases;
            if (shown != watchShown) { watchShown = shown; Plugin.Dbg($"[CRIME] citizens who see me do something illegal: {sees}, who chase me: {chases} (changed here: +{added} -{removed})"); }
        }
    }
}
