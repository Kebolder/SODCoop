using System;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace SodCoop
{
    internal static partial class Net
    {
        const byte MsgWatch = 42;
        static bool illSentArrest;
        static float watchSendAt, watchCleanAt, hostWatchAt = -10f;

        static bool OnlyHouseArrestTrespass(Player p)
        {
            var mc = ModifiersController.Instance;
            if (mc == null || !mc.houseArrestModifierEnabled) return false;
            bool normal = true;
            mc.houseArrestModifierEnabled = false;
            try { int e; normal = p.IsTrespassing(p.currentRoom, out e, true); }
            catch (Exception) { normal = true; }
            finally { mc.houseArrestModifierEnabled = true; }
            return !normal;
        }

        static RP ArrestOnlyPuppetRp(Actor target)
        {
            if (!IsHost || target == null || players.Count == 0) return null;
            IntPtr ptr = target.Pointer;
            for (int i = 0; i < players.Count; i++)
            {
                var rp = players[i];
                var c = PuppetOf(rp);
                if ((object)c == null || c.Pointer != ptr) continue;
                return rp.illArrestOnly && !rp.illAction ? rp : null;
            }
            return null;
        }

        internal static bool OnlyPoliceReacts(Actor observer, Actor target)
        {
            if (observer == null || target == null) return false;
            try
            {
                if (IsHost && IsPuppetCit(observer.TryCast<Citizen>())) return true;
                if (RatTooFar(observer, target)) return true;
                if (observer.isEnforcer) return false;
                return ArrestOnlyPuppetRp(target) != null;
            }
            catch (Exception) { return false; }
        }

        static void WatchTick()
        {
            float now = Time.realtimeSinceStartup;
            if (manager == null || manager.ConnectedPeersCount == 0) return;
            if (IsHost) { if (now >= watchSendAt) { watchSendAt = now + 1f; HostSendWatchers(); } return; }
            if (now >= watchCleanAt) { watchCleanAt = now + 0.5f; ClientApplyWatchers(now); }
        }

        static void HostSendWatchers()
        {
            var list = CityData.Instance != null ? CityData.Instance.citizenDirectory : null;
            if (list == null) return;
            foreach (var rp in players)
            {
                if (rp.peer == null) continue;
                var c = PuppetOf(rp);
                var seen = new List<KeyValuePair<int, byte>>();
                if ((object)c != null && c != null)
                    for (int i = 0; i < list.Count; i++)
                    {
                        var h = list[i]; if (h == null || h.Pointer == c.Pointer) continue;
                        byte f = 0;
                        try { f = WatchFlags(h, c); } catch (Exception __e) { Err.Swallow(__e); }
                        if (f != 0) seen.Add(new KeyValuePair<int, byte>(h.humanID, f));
                    }
                var wr = new NetDataWriter(); wr.Put(MsgWatch); wr.Put(seen.Count); foreach (var x in seen) { wr.Put(x.Key); wr.Put(x.Value); }
                SendMsg(wr, rp.peer);
            }
        }

        static void OnWatchMsg(NetDataReader r)
        {
            int n = r.GetInt();
            hostWatch.Clear();
            for (int i = 0; i < n; i++) { int id = r.GetInt(); hostWatch[id] = r.GetByte(); }
            hostWatchAt = Time.realtimeSinceStartup;
        }
    }
}
