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
        class XFile { public string Name = "", Dest = ""; public byte Kind; public long Size, Got; public bool Need; public FileStream Fs; }
        static bool xferMode, xferFinish; static string xferFailMsg; static string xferText = "", xferSaveName = ""; static float xferAt;
        static readonly List<XFile> xfFiles = new List<XFile>();
        static NetPeer sendPeer; static int sendStage, sendIdx; static object snapTask; static float snapAt; static List<XFile> sendFiles;
        static int snapVariant; static DateTime snapStartUtc;
        const string SyncName = "SodCoop_sync.sodb";
        const int XferMaxFiles = 64;
        const long XferMaxBytes = 2L * 1024 * 1024 * 1024;

        internal static string SaveDir() { var d = Path.Combine(Application.persistentDataPath, "Save"); try { Directory.CreateDirectory(d); } catch (Exception __e) { Err.Swallow(__e); } return d; }
        internal static string CityDir() { var d = Path.Combine(Application.persistentDataPath, "Cities"); try { Directory.CreateDirectory(d); } catch (Exception __e) { Err.Swallow(__e); } return d; }

        internal static void StartTransfer()
        {
            xferMode = true; xferFinish = false; xferFailMsg = null; xferText = "Connecting to the host..."; xferAt = Time.realtimeSinceStartup; xferSaveName = "";
            xfFiles.Clear();
            Start();
        }

        static void XferFail(string m)
        {
            Plugin.L.LogWarning("[XFER] " + m);
            XferDropParts();
            xferMode = false; xferFinish = false; xferText = "Transfer failed: " + m;
            Shutdown();
            RtMode = NetMode.Off;
            MenuAuto.Notice = "Could not get the host's save: " + m;
        }

        static void XferDropParts()
        {
            foreach (var f in xfFiles)
            {
                if (!f.Need) continue;
                try { if (f.Fs != null) f.Fs.Close(); File.Delete(f.Dest + ".part"); } catch (Exception __e) { Err.Swallow(__e); }
                f.Fs = null;
            }
            xfFiles.Clear();
        }

        // Names, types and sizes come from the host and cannot be trusted. The save is always written under our own name SodCoop_sync:
        // otherwise the host could name a file like a player's save and overwrite it.
        static string XferCheckMeta(List<XFile> files)
        {
            long left = XferMaxBytes; int saves = 0;
            foreach (var f in files)
            {
                string ext = Path.GetExtension(f.Name).ToLowerInvariant();
                if (f.Size < 0 || f.Size > left) return "the files are too large";
                left -= f.Size;
                if (f.Kind == 0)
                {
                    if (ext != ".sodb" && ext != ".sod") return "unexpected save file " + f.Name;
                    f.Name = Path.ChangeExtension(SyncName, ext); saves++;
                }
                else if (f.Kind != 1 || (ext != ".citb" && ext != ".txt")) return "unexpected file " + f.Name;
            }
            return saves == 1 ? null : "expected one save, got " + saves;
        }

        static void XferFinish()
        {
            try
            {
                foreach (var f in xfFiles)
                {
                    if (!f.Need) continue;
                    if (f.Fs != null) { f.Fs.Close(); f.Fs = null; }
                    if (f.Got != f.Size) { XferFail("file " + f.Name + " incomplete (" + f.Got + "/" + f.Size + ")"); return; }
                    if (File.Exists(f.Dest)) File.Delete(f.Dest);
                    File.Move(f.Dest + ".part", f.Dest);
                }
            }
            catch (Exception e) { XferFail("saving files: " + e.Message); return; }
            string name = xferSaveName;
            Plugin.L.LogInfo("[XFER] save received: " + name);
            xferMode = false; xferFinish = false; xferText = "";
            keepModsOnce = true;
            Shutdown();
            followHost = false;
            if (!InMainMenu()) { ClientReleaseWorld(); OpenMenuForLoad(); Toast("Loading the host's save..."); }
            MenuAuto.LoadSave(name);
        }

        static void XferTick()
        {
            HostSendTick();
            if (xferFailMsg != null) { var m = xferFailMsg; xferFailMsg = null; XferFail(m); return; }
            if (xferFinish) { XferFinish(); return; }
            if (xferMode && Time.realtimeSinceStartup - xferAt > (followHost ? 900f : 90f)) XferFail("timed out waiting for the host (is the host in a loaded city?)");
        }

        static void ClientOnMeta(NetDataReader r)
        {
            XferDropParts();
            int n = r.GetInt();
            if (n < 1 || n > XferMaxFiles) { xferFailMsg = "bad file list from the host"; return; }
            for (int i = 0; i < n; i++)
            {
                var f = new XFile(); f.Name = Path.GetFileName(r.GetString()); f.Kind = r.GetByte(); f.Size = r.GetLong();
                xfFiles.Add(f);
            }
            worldSession = r.AvailableBytes >= 4 ? r.GetInt() : 0;
            string bad = XferCheckMeta(xfFiles);
            if (bad != null) { xfFiles.Clear(); xferFailMsg = bad; return; }
            var w = new NetDataWriter(); w.Put(MsgSaveWant); w.Put(n);
            foreach (var f in xfFiles)
            {
                f.Dest = Path.Combine(f.Kind == 0 ? SaveDir() : CityDir(), f.Name);
                bool have = f.Kind == 1 && File.Exists(f.Dest) && new FileInfo(f.Dest).Length == f.Size;
                f.Need = !have;
                if (f.Kind == 0) xferSaveName = f.Name;
                w.Put(f.Need);
                Plugin.L.LogInfo($"[XFER] file {f.Name}: {f.Size} B, {(f.Need ? "needed" : "already present")}");
            }
            SendMsg(w, serverPeer);
            xferAt = Time.realtimeSinceStartup;
            xferText = "Receiving the save...";
        }

        static void ClientOnChunk(NetDataReader r)
        {
            int idx = r.GetByte(); int n = r.GetInt();
            if (idx >= xfFiles.Count || xferFailMsg != null) return;
            var f = xfFiles[idx];
            if (!f.Need || n <= 0 || n > r.AvailableBytes || n > f.Size - f.Got) { xferFailMsg = "unexpected data for " + f.Name; return; }
            var buf = new byte[n]; r.GetBytes(buf, 0, n);
            if (f.Fs == null) f.Fs = new FileStream(f.Dest + ".part", FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            f.Fs.Write(buf, 0, n); f.Got += n;
            xferAt = Time.realtimeSinceStartup;
            long tot = 0, got = 0; foreach (var x in xfFiles) if (x.Need) { tot += x.Size; got += x.Got; }
            xferText = "Receiving the save: " + (got / 1048576.0).ToString("F1") + " / " + (tot / 1048576.0).ToString("F1") + " MB";
        }

        static void HostFail(string m)
        {
            Plugin.L.LogWarning("[XFER] " + m);
            try { if (sendPeer != null) { var w = new NetDataWriter(); w.Put(MsgSaveFail); w.Put(m); SendMsg(w, sendPeer); } } catch (Exception __e) { Err.Swallow(__e); }
            HostEndSend();
        }

        static void HostEndSend()
        {
            try { if (sendFiles != null) foreach (var f in sendFiles) { if (f.Fs != null) f.Fs.Close(); f.Fs = null; } } catch (Exception __e) { Err.Swallow(__e); }
            sendStage = 0; sendPeer = null; sendFiles = null; snapTask = null;
            SendToNext();
        }

        static void SendToNext()
        {
            while (sendQueue.Count > 0)
            {
                var next = sendQueue[0]; sendQueue.RemoveAt(0);
                if (next != null && next.ConnectionState == ConnectionState.Connected) { HostBeginSend(next); break; }
            }
        }

        static readonly List<NetPeer> sendQueue = new List<NetPeer>();
    }
}
