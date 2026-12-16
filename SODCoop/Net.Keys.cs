using System;
using System.Collections.Generic;
using LiteNetLib.Utils;
using UnityEngine;

namespace SodCoop
{
    // One keyring for the team: a key one player gets (found, from a job, to a locked item) every player gets. Keys to an apartment
    // a player owns stay with that player; the roommate invite (Net.Roommates.cs) shares those. A joining player and the host swap
    // whole keyrings once the joining player's profile is in.
    internal static partial class Net
    {
        const byte MsgKeys = 51;
        const byte KeysLive = 0, KeysJoin = 1, KeysAnswer = 2;

        static bool keysQuiet; // keys given here by the mod: not sent on
        internal static int keysOfAddress; // inside the game's AddToKeyring(address), which adds each door and the mailbox

        internal static void OnKeyAdded(NewDoor d, NewAddress ad, Interactable it)
        {
            if (keysQuiet || profileApplying || buying || (ad == null && keysOfAddress > 0) || !GameRunning() || manager == null || manager.ConnectedPeersCount == 0) return;
            if ((ad != null && IsPrivate(ad)) || (d != null && IsPrivate(d))) return;
            var doors = new List<int>(); var ads = new List<int>(); var items = new List<int>();
            if (d != null) { int k = DoorKey(d); if (k < 0) return; doors.Add(k); }
            if (ad != null) ads.Add(ad.id);
            if (it != null) items.Add(GidOf(it));
            SendKeys(KeysLive, doors, ads, items, null);
            Plugin.L.LogInfo($"[KEYS] I got the key to {(ad != null ? ad.name : d != null ? "door " + doors[0] : PresetNameOf(it) + " (" + items[0] + ")")} - giving it to everyone");
        }

        /// <summary>Addresses whose keys stay with me: what I own and where I live.</summary>
        static List<NewAddress> PrivateAddresses()
        {
            var res = new List<NewAddress>(); var p = Player.Instance;
            if (p == null) return res;
            if (p.apartmentsOwned != null) foreach (var a in p.apartmentsOwned) if (a != null) res.Add(a);
            var home = p.residence != null ? p.residence.address : null;
            if (home != null) res.Add(home);
            return res;
        }

        static bool IsPrivate(NewAddress ad) { return PrivateAddresses().Exists(a => a.id == ad.id); }

        static bool IsPrivate(NewDoor d)
        {
            foreach (var a in PrivateAddresses())
                if (a.entrances != null) foreach (var en in a.entrances) if (en != null && en.door != null && en.door.Pointer == d.Pointer) return true;
            return false;
        }

        /// <summary>Client, once its profile is in: my whole keyring to the host, who answers with its own.</summary>
        static void SendAllKeys(byte kind, LiteNetLib.NetPeer to)
        {
            var p = Player.Instance;
            if (p == null) return;
            var doors = new List<int>(); var items = new List<int>();
            if (p.keyring != null) foreach (var d in p.keyring) { if (d == null || IsPrivate(d)) continue; int k = DoorKey(d); if (k >= 0) doors.Add(k); }
            if (p.playerKeyringInt != null) foreach (var it in p.playerKeyringInt) if (it != null) items.Add(GidOf(it));
            SendKeys(kind, doors, new List<int>(), items, to);
            Plugin.L.LogInfo($"[KEYS] my keyring sent ({(kind == KeysJoin ? "joining" : "answer")}): doors {doors.Count}, items {items.Count}");
        }

        static void SendKeys(byte kind, List<int> doors, List<int> ads, List<int> items, LiteNetLib.NetPeer to)
        {
            var w = new NetDataWriter(); w.Put(MsgKeys); w.Put(kind);
            foreach (var l in new[] { doors, ads, items }) { w.Put(l.Count); foreach (int x in l) w.Put(x); }
            if (to != null) SendMsg(w, to); else SendMsg(w);
        }

        static void OnKeysMsg(NetDataReader r, RP rp)
        {
            byte kind = r.GetByte();
            var lists = new List<int>[3];
            for (int i = 0; i < 3; i++) { lists[i] = new List<int>(); for (int n = r.GetInt(); n > 0; n--) lists[i].Add(r.GetInt()); }
            var p = Player.Instance;
            if (p == null) return;
            bool tell = kind == KeysLive; // the game's own "key added" note, not a list of them when a player joins
            int got = 0;
            keysQuiet = true;
            try
            {
                foreach (int k in lists[0]) { var d = DoorByKey(k); if (d != null && (p.keyring == null || !p.keyring.Contains(d))) { p.AddToKeyring(d, tell); got++; } }
                foreach (int id in lists[1]) { NewAddress ad; if (CityData.Instance.addressDictionary.TryGetValue(id, out ad) && ad != null) { p.AddToKeyring(ad, tell); got++; } }
                foreach (int g in lists[2]) { var it = ResolveIdRaw(g); if (it != null && (p.playerKeyringInt == null || !p.playerKeyringInt.Contains(it))) { p.AddToKeyring(it, tell); got++; } }
            }
            catch (Exception e) { Plugin.L.LogWarning("[KEYS] " + e.Message); }
            finally { keysQuiet = false; }
            Plugin.L.LogInfo($"[KEYS] player {(rp != null ? rp.pid : 0)} gave keys ({kind}): doors {lists[0].Count}, addresses {lists[1].Count}, items {lists[2].Count} - new here {got}");
            if (kind == KeysJoin && IsHost && rp != null && rp.peer != null) SendAllKeys(KeysAnswer, rp.peer);
        }
    }
}
