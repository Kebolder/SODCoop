using System;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;

namespace SodCoop
{
    internal static partial class Net
    {
        internal static bool ClientOfHost { get { return !IsHost && RtMode == NetMode.Client && serverPeer != null; } }

        static string rulesSent = "";
        static float rulesAt;
        static readonly HashSet<int> localSubmitted = PerSave.New<HashSet<int>>();

        static void SendRules(NetPeer peer)
        {
            var w = new NetDataWriter(); w.Put(MsgRules); Rules.Write(w);
            if (peer != null) SendMsg(w, peer); else SendMsg(w);
        }

        static void RulesTick()
        {
            if (!IsHost || manager == null || manager.ConnectedPeersCount == 0 || Time.realtimeSinceStartup < rulesAt) return;
            rulesAt = Time.realtimeSinceStartup + 2f;
            string sig = Rules.Signature();
            if (sig == rulesSent) return;
            rulesSent = sig;
            SendRules(null);
            Plugin.L.LogInfo("[RULES] server rules broadcast: " + Rules.Summary());
        }

        static int CaseKey(Case c) { return c.jobReference > 0 ? c.jobReference : -1 - c.id; } // own number per murder case

        internal static double SocialNow() { return GcGet("socialCredit"); }

        static bool RewardRuleActive { get { return Rules.RewardOnlyHandIn && manager != null && manager.ConnectedPeersCount > 0 && RtMode != NetMode.Off; } }

        /// <summary>My part of a case's money when the rules say it is split.</summary>
        static int MyShare(int money) { return Rules.RewardSplit ? money / PlayerCount : money; }

        internal static void ApplyRewardRule(Case c, double money0, double social0)
        {
            if (c == null) return;
            if (Rules.RewardSplit && PlayerCount > 1 && (c.jobReference > 0 || c.caseType == Case.CaseType.murder))
            {
                int all = (int)Math.Round(MoneyNow() - money0), mine = MyShare(all);
                if (all != mine) GcSet("money", "SetMoney", money0 + mine);
                Plugin.L.LogInfo($"[RULES] case '{c.name}': {all} money split between {PlayerCount} players, mine {mine}");
                return;
            }
            if (!RewardRuleActive) return;
            int key = CaseKey(c);
            if (localSubmitted.Contains(key)) { Plugin.L.LogInfo($"[RULES] case '{c.name}' submitted by me - reward is mine"); return; }
            double m1 = MoneyNow(), s1 = SocialNow();
            if (m1 > money0) GcSet("money", "SetMoney", money0);
            if (s1 > social0) GcSet("socialCredit", "SetSocialCredit", social0);
            Plugin.L.LogInfo($"[RULES] case '{c.name}' submitted by another player - not taking the reward ({m1 - money0:F0} money, {s1 - social0:F0} social credit)");
        }

        internal static bool SkipJobReward(SideJob j)
        {
            if (!RewardRuleActive || j == null || localSubmitted.Contains(j.jobID)) return false;
            Plugin.L.LogInfo($"[RULES] job {j.jobID} submitted by another player - not putting the reward in my mailbox");
            return true;
        }
    }

    internal static class Rules
    {
        static bool fromHost;
        static bool pvp, downed, clean, neverPause, cheats;
        static float downSec, holdSec, revHealth, hospSec, passRange;
        static int money, picks, reward;

        static bool UseHost { get { return fromHost && Net.ClientOfHost; } }

        internal static bool Pvp { get { return UseHost ? pvp : Plugin.CfgPvp.Value; } }
        internal static bool Downed { get { return UseHost ? downed : Plugin.CfgDowned.Value; } }
        internal static float DownedSeconds { get { return UseHost ? downSec : Plugin.CfgDownedSeconds.Value; } }
        internal static float ReviveHoldSeconds { get { return UseHost ? holdSec : Plugin.CfgReviveHoldSeconds.Value; } }
        internal static float ReviveHealth { get { return UseHost ? revHealth : Plugin.CfgReviveHealth.Value; } }
        internal static float HospitalSeconds { get { return UseHost ? hospSec : Plugin.CfgHospitalSeconds.Value; } }
        internal static int NewPlayerMoney { get { return UseHost ? money : Plugin.CfgNewPlayerMoney.Value; } }
        internal static int NewPlayerLockpicks { get { return UseHost ? picks : Plugin.CfgNewPlayerLockpicks.Value; } }
        internal static bool NewPlayerClean { get { return UseHost ? clean : Plugin.CfgNewPlayerClean.Value; } }
        internal static bool WorldNeverPauses { get { return UseHost ? neverPause : Plugin.CfgWorldNeverPauses.Value; } }
        internal static bool ClientCheats { get { return UseHost ? cheats : Plugin.CfgClientCheats.Value; } }
        internal static float GuestPassRange { get { return UseHost ? passRange : Plugin.CfgGuestPassRange.Value; } }
        internal static int MyReward { get { return Plugin.CfgRewardOnlyHandIn.Value ? 1 : Plugin.CfgRewardSplit.Value ? 2 : 0; } } // 0 = everyone gets all of it
        static int Reward { get { return UseHost ? reward : MyReward; } }
        internal static bool RewardOnlyHandIn { get { return Reward == 1; } }
        internal static bool RewardSplit { get { return Reward == 2; } }

        internal static void Write(NetDataWriter w)
        {
            w.Put(Plugin.CfgPvp.Value); w.Put(Plugin.CfgDowned.Value); w.Put(Plugin.CfgDownedSeconds.Value); w.Put(Plugin.CfgReviveHoldSeconds.Value);
            w.Put(Plugin.CfgReviveHealth.Value); w.Put(Plugin.CfgHospitalSeconds.Value); w.Put(Plugin.CfgNewPlayerMoney.Value); w.Put(Plugin.CfgNewPlayerLockpicks.Value);
            w.Put(Plugin.CfgNewPlayerClean.Value); w.Put(Plugin.CfgWorldNeverPauses.Value); w.Put(Plugin.CfgClientCheats.Value); w.Put((byte)MyReward);
            Net.WriteModifiers(w);
            w.Put(Plugin.CfgGuestPassRange.Value);
        }

        internal static string Signature()
        {
            var w = new NetDataWriter(); Write(w);
            return Convert.ToBase64String(w.CopyData());
        }

        internal static void Read(NetDataReader r)
        {
            bool first = !fromHost;
            pvp = r.GetBool(); downed = r.GetBool(); downSec = r.GetFloat(); holdSec = r.GetFloat();
            revHealth = r.GetFloat(); hospSec = r.GetFloat(); money = r.GetInt(); picks = r.GetInt();
            clean = r.GetBool(); neverPause = r.GetBool(); cheats = r.GetBool(); reward = r.GetByte();
            fromHost = true;
            if (r.AvailableBytes > 0) { try { Net.ReadModifiers(r); } catch (Exception e) { Plugin.L.LogWarning("[MODS] host modifiers: " + e.Message); } }
            passRange = r.AvailableBytes >= 4 ? r.GetFloat() : 0f;
            Plugin.L.LogInfo("[RULES] host rules: " + Summary());
            if (first) Net.Toast("Server rules: " + Summary());
        }

        internal static void Clear() { fromHost = false; }

        internal static string Summary()
        {
            string on = "on", off = "off";
            return "PvP " + (Pvp ? on : off)
                + "; revive " + (Downed ? DownedSeconds.ToString("0") + " s" : off)
                + "; reward " + (RewardOnlyHandIn ? "to who hands in" : RewardSplit ? "split" : "to everyone")
                + "; cheats " + (ClientCheats ? on : off);
        }
    }
}
