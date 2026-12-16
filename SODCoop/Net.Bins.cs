using System;
using System.Collections.Generic;
using System.Text;
using LiteNetLib.Utils;
using UnityEngine;

namespace SodCoop
{
    // What is in the bins. What somebody throws away becomes a meta object on a page of the bin's evidence: receipts, wrappers, notes.
    // Citizens throw things away in the host's game, players in their own, and anybody takes things out. Each game looks at its bins
    // and tells the others the whole content of a bin that changed; who hears it puts exactly that in. Meta object numbers are each
    // game's own, so only what the things are travels.
    internal static partial class Net
    {
        const byte MsgBin = 50;
        const int MetaOwnNumber = 16; // passed value the game gives every meta object, with a number of its own game

        static readonly List<Interactable> bins = PerSave.New<List<Interactable>>();
        static readonly Dictionary<int, string> binSeen = PerSave.New<Dictionary<int, string>>(); // item id -> content last seen or heard
        static readonly Dictionary<int, float> binChangedAt = PerSave.New<Dictionary<int, float>>(); // host: for who joins, whose save may be older
        static float binsAt, binListAt;
        static int binsSent, binsApplied;

        static void BinTick(float now)
        {
            if (now < binsAt) return;
            binsAt = now + 2f;
            bool first = bins.Count == 0; // the first look after loading only learns what the save had
            if (first || now >= binListAt) { binListAt = now + 60f; FindBins(); }
            foreach (var it in bins)
            {
                if (it == null) continue;
                string sig = BinSig(it), old;
                if (!binSeen.TryGetValue(it.id, out old)) old = "";
                if (sig == old) continue;
                binSeen[it.id] = sig;
                if (!first) { binChangedAt[it.id] = now; SendBin(it, null); }
            }
        }

        static void FindBins()
        {
            bins.Clear();
            foreach (var it in CityData.Instance.interactableDirectory)
                if (it != null && it.preset != null && it.preset.spawnEvidence != null && it.preset.spawnEvidence.name == "Bin") bins.Add(it);
        }

        /// <summary>What is in the bin, first page first.</summary>
        static List<MetaObject> BinContent(Interactable it)
        {
            var res = new List<MetaObject>();
            var mp = it.evidence != null ? it.evidence.TryCast<EvidenceMultiPage>() : null;
            if (mp == null || mp.pageContent == null) return res;
            var pages = new List<(int page, MetaObject m)>();
            foreach (var p in mp.pageContent)
            {
                var m = p != null && p.meta != 0 ? CityData.Instance.FindMetaObject(p.meta) : null;
                if (m != null) pages.Add((p.page, m));
            }
            pages.Sort((a, b) => a.page.CompareTo(b.page));
            foreach (var x in pages) res.Add(x.m);
            return res;
        }

        static string BinSig(Interactable it)
        {
            var sb = new StringBuilder();
            foreach (var m in BinContent(it)) sb.Append(m.preset).Append('|').Append(m.owner).Append('|').Append(m.writer).Append('|').Append(m.reciever).Append('|').Append(m.dds).Append(';');
            return sb.ToString();
        }

        /// <summary>Host: bins that changed while the joining player's save was made and loaded.</summary>
        static void SendBinSnapshot(LiteNetLib.NetPeer peer)
        {
            int n = 0; float since = Time.unscaledTime - 900f;
            foreach (var it in bins) if (it != null && binChangedAt.TryGetValue(it.id, out float at) && at >= since) { SendBin(it, peer); n++; }
            Plugin.L.LogInfo($"[BIN] told the new player {n} bins that changed lately");
        }

        static void SendBin(Interactable it, LiteNetLib.NetPeer to)
        {
            var content = BinContent(it);
            var w = new NetDataWriter(); w.Put(MsgBin); w.Put(GidOf(it)); w.Put(content.Count);
            foreach (var m in content)
            {
                w.Put(m.preset ?? ""); w.Put(m.owner); w.Put(m.writer); w.Put(m.reciever); w.Put(m.dds ?? ""); w.Put(m.cd);
                w.Put(m.n.x); w.Put(m.n.y); w.Put(m.n.z);
                var passed = new List<Interactable.Passed>();
                if (m.passed != null) foreach (var p in m.passed) if (p != null && (int)p.varType != MetaOwnNumber) passed.Add(p);
                w.Put(passed.Count);
                foreach (var p in passed) { w.Put((int)p.varType); w.Put(p.value); w.Put(p.str ?? ""); }
            }
            if (to != null) SendMsg(w, to); else { SendMsg(w); binsSent++; }
            Plugin.Dbg($"[BIN] {PresetNameOf(it)} ({it.id}): {content.Count} things in it now - telling {(to != null ? "the new player" : "the others")}");
        }

        static void OnBinMsg(NetDataReader r, int pid)
        {
            int gid = r.GetInt(), n = r.GetInt();
            var want = new List<(string preset, int owner, int writer, int reciever, string dds, bool cd, Vector3Int at, List<(int type, float value, string str)> passed)>();
            for (int i = 0; i < n; i++)
            {
                string preset = r.GetString(); int owner = r.GetInt(), writer = r.GetInt(), reciever = r.GetInt(); string dds = r.GetString(); bool cd = r.GetBool();
                var at = new Vector3Int(r.GetInt(), r.GetInt(), r.GetInt());
                var passed = new List<(int, float, string)>();
                for (int k = r.GetInt(); k > 0; k--) passed.Add((r.GetInt(), r.GetFloat(), r.GetString()));
                want.Add((preset, owner, writer, reciever, dds, cd, at, passed));
            }
            var it = ResolveIdRaw(gid);
            var mp = it != null && it.evidence != null ? it.evidence.TryCast<EvidenceMultiPage>() : null;
            if (mp == null) { Plugin.Dbg($"[BIN] player {pid} changed bin {gid}: not here (item {it != null})"); return; }

            var old = BinContent(it);
            for (int i = mp.pageContent.Count - 1; i >= 0; i--) if (mp.pageContent[i] != null && mp.pageContent[i].meta != 0) mp.pageContent.RemoveAt(i);
            foreach (var m in old) m.Remove();
            int made = 0;
            foreach (var x in want)
            {
                var preset = FindPreset(x.preset);
                if (preset == null) { Plugin.L.LogWarning($"[BIN] bin {it.id}: no item kind '{x.preset}' here"); continue; }
                var passed = new Il2CppSystem.Collections.Generic.List<Interactable.Passed>();
                foreach (var p in x.passed) passed.Add(new Interactable.Passed((Interactable.PassedVarType)p.type, p.value, p.str));
                var m = new MetaObject(preset, null, null, null, passed);
                m.owner = x.owner; m.writer = x.writer; m.reciever = x.reciever; m.dds = x.dds; m.cd = x.cd; m.n = x.at;
                mp.AddContainedMetaObjectToNewPage(m);
                made++;
            }
            binSeen[it.id] = BinSig(it); binChangedAt[it.id] = Time.unscaledTime;
            binsApplied++;
            Plugin.Dbg($"[BIN] player {pid} changed {PresetNameOf(it)} ({it.id}): {old.Count} things before, {made} now");
        }
    }
}
