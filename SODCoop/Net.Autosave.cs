using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEngine;

namespace SodCoop
{
    // Saves the world by itself every few minutes of play: for the host and for a player on his own. Joined players never
    // save, their progress goes into the host's save (OnGameSaving in Net.Profiles.cs). The autosaves are ordinary saves with
    // names of their own. An old one goes only when the new one is complete; saves made by the player are never touched.
    internal static partial class Net
    {
        internal static readonly int[] AutosaveSteps = { 1, 2, 5, 10, 15, 20, 30 };
        const float AutosaveWarn = 5f, AutosaveRetry = 60f, SaveTimeout = 60f;

        static float autoPlayed, autoTryAt; static bool autoWarned, autoForeign, autoSoon;
        static int autoGen = -1;
        static bool autoCalling, autoFailed;
        static string autoLast = ""; static DateTime autoLastAt; // the last autosave that is really on the disk

        // The save being written now, whoever asked for it
        static string savePath = ""; static bool saveMine; static object saveTask;
        static DateTime saveStartUtc; static float saveAt, saveLookAt, saveLongest; static long saveSize;

        internal static bool SaveBusy { get { return savePath != ""; } }
        static float AutosaveEvery { get { return Mathf.Clamp(Plugin.CfgAutosaveMinutes.Value, 1, 120) * 60f; } }

        /// <summary>In a city that is ours to save: not the copy of a host's world, also not after leaving him.</summary>
        internal static bool OwnWorld()
        {
            var sd = SessionData.Instance;
            if (RtMode == NetMode.Client || Player.Instance == null || sd == null || !sd.startedGame) return false;
            if (autoGen != worldGen)
            {
                autoGen = worldGen; autoPlayed = 0f; autoWarned = false;
                autoForeign = Path.GetFileName(LoadedSavePath()).StartsWith("SodCoop_");
            }
            return !autoForeign;
        }

        /// <summary>What stands in the way of a save right now, or null.</summary>
        static string SaveObstacle()
        {
            if (SaveBusy) return "another save is being written";
            if (sendStage != 0) return "a joining player is being sent the world";
            if (hostReloadAt >= 0f || permaOut || permaReloadAt >= 0f) return "another save is about to be loaded";
            if (downed || Player.Instance.playerKOInProgress) return "the player is down";
            if (!MainMenuController.Instance.IsSaveGameAllowed()) return "the game does not allow it";
            return null;
        }

        internal static void AutosaveTick()
        {
            float now = Time.realtimeSinceStartup, dt = Time.unscaledDeltaTime;
            if (SaveBusy) { SaveWatch(now, dt); return; }
            if (!Plugin.CfgAutosave.Value || !OwnWorld()) return;
            if (SessionData.Instance.play || manager != null && manager.ConnectedPeersCount > 0) autoPlayed += dt;
            if (autoSoon) { autoSoon = false; autoPlayed = Mathf.Max(autoPlayed, AutosaveEvery - AutosaveRetry); }
            float left = AutosaveEvery - autoPlayed;
            if (left > AutosaveWarn) return;
            if (left > 0f)
            {
                if (!autoWarned) Toast("Saving the game in a few seconds...");
                autoWarned = true;
                return;
            }
            if (now < autoTryAt) return;
            autoTryAt = now + 2f;
            string why = InMainMenu() ? "the menu is open" : SaveObstacle();
            if (why != null) { Plugin.Dbg("[AUTOSAVE] waiting: " + why); return; }
            AutosaveNow();
        }

        /// <summary>The loaded save has no player profiles next to it: do not wait long for the first one that has.</summary>
        static void AutosaveSoon() { autoSoon = true; }

        static void AutosaveNow()
        {
            var sw = Stopwatch.StartNew();
            autoCalling = true;
            try
            {
                if (IronOn) InputController.Instance.StartQuickSaveAsync(); // one save only: the game picks its name
                else { object t = SaveStateController.Instance.CaptureSaveStateAsync(Path.Combine(SaveDir(), $"{AutosaveName()} {DateTime.Now:yyyy-MM-dd HH-mm-ss}.sod"), false); saveTask = t; }
                saveLongest = sw.ElapsedMilliseconds;
                if (!SaveBusy) AutosaveFail("the game did not start saving");
            }
            catch (Exception e) { savePath = ""; AutosaveFail(e.Message); }
            finally { autoCalling = false; }
        }

        // No dots: the game takes them out of the names it makes itself
        static string AutosaveName()
        {
            string city = (CityData.Instance.cityName ?? "").Replace('.', ' ');
            foreach (char c in Path.GetInvalidFileNameChars()) city = city.Replace(c, '_');
            return ("Autosave " + city).Trim();
        }

        /// <summary>The new autosave is complete: removes the ones it replaces. Returns the file it is in now.</summary>
        static string AutosaveTidy(string file)
        {
            string name = AutosaveName(), dir = Path.GetDirectoryName(file); bool one = Plugin.CfgAutosaveOverride.Value;
            if (one)
            {
                string to = Path.Combine(dir, name + Path.GetExtension(file)), snap = SnapPathFor(file), toSnap = SnapPathFor(to);
                File.Move(file, to, true); file = to;
                File.Delete(toSnap); File.Delete(toSnap + ".bak"); File.Delete(snap + ".bak");
                if (File.Exists(snap)) File.Move(snap, toSnap);
                if (snapPath != "" && Path.GetFileName(snapPath) == Path.GetFileName(snap)) snapPath = toSnap; // a profile may still be on its way into it
            }
            // Names, not paths: Unity's paths have / where Directory.GetFiles gives \, and the new save must never count as an old one
            string keepName = Path.GetFileName(file);
            var ours = new Regex("^" + Regex.Escape(name) + @"( \d{4}-\d\d-\d\d \d\d-\d\d-\d\d)?$", RegexOptions.IgnoreCase);
            var old = Directory.GetFiles(dir).Where(f => !string.Equals(Path.GetFileName(f), keepName, StringComparison.OrdinalIgnoreCase) && (f.EndsWith(".sod") || f.EndsWith(".sodb")) && ours.IsMatch(Path.GetFileNameWithoutExtension(f)))
                .OrderByDescending(File.GetLastWriteTimeUtc).Skip(one ? 0 : Mathf.Clamp(Plugin.CfgAutosaveKeep.Value, 2, 10) - 1).ToList();
            foreach (var f in old)
            {
                File.Delete(f);
                if (SnapPathFor(f) != SnapPathFor(Path.Combine(dir, keepName))) { File.Delete(SnapPathFor(f)); File.Delete(SnapPathFor(f) + ".bak"); } // .sod and .sodb share it
                Plugin.L.LogInfo("[AUTOSAVE] removed the older " + Path.GetFileName(f));
            }
            return file;
        }

        // The game is told "name.sod" and writes "name.sodb", or "name.sod" when it cannot compress it
        static string NewestOf(string path)
        {
            string best = null;
            foreach (var ext in new[] { ".sodb", ".sod" })
            {
                string f = Path.ChangeExtension(path, ext);
                if (File.Exists(f) && (best == null || File.GetLastWriteTimeUtc(f) > File.GetLastWriteTimeUtc(best))) best = f;
            }
            return best;
        }

        /// <summary>The game starts to write a save: an autosave, or one made by the player, which counts just as well.</summary>
        static void OnSaveStarted(string path)
        {
            savePath = path; saveMine = autoCalling; saveTask = null; saveStartUtc = DateTime.UtcNow;
            saveAt = Time.realtimeSinceStartup; saveLookAt = saveAt + 1f; saveSize = -1; saveLongest = 0f;
            autoPlayed = 0f; autoWarned = false;
        }

        static void SaveWatch(float now, float dt)
        {
            saveLongest = Mathf.Max(saveLongest, dt * 1000f);
            if (now < saveLookAt) return;
            saveLookAt = now + 1f;
            string file = NewestOf(savePath); long size = 0;
            if (file != null && File.GetLastWriteTimeUtc(file) >= saveStartUtc.AddSeconds(-2)) size = new FileInfo(file).Length;
            bool ended = saveTask != null && TaskDone(saveTask);
            if (size > 0 && (ended || saveTask == null && size == saveSize)) // without a task: complete when it stops growing
            {
                if (saveMine)
                {
                    try { if (!IronOn) file = AutosaveTidy(file); } catch (Exception e) { Plugin.L.LogWarning("[AUTOSAVE] could not remove the older ones: " + e.Message); }
                    autoLast = Path.GetFileNameWithoutExtension(file); autoLastAt = DateTime.Now; autoFailed = false;
                    Plugin.L.LogInfo($"[AUTOSAVE] {Path.GetFileName(file)} written, {size / 1024} KB in {now - saveAt:F1} s, longest frame {saveLongest:F0} ms");
                }
                SaveEnded();
            }
            else if (now - saveAt > SaveTimeout || ended && size == 0 && now - saveAt > 3f)
            {
                string info = TaskInfo(saveTask); bool mine = saveMine;
                SaveEnded();
                if (mine) AutosaveFail("no file was written; task: " + info);
            }
            saveSize = size;
        }

        static void SaveEnded()
        {
            savePath = ""; saveTask = null;
            if (sendStage == 0) SendToNext(); // who asked for the world meanwhile
        }

        static void AutosaveFail(string why)
        {
            autoFailed = true; autoWarned = true; autoPlayed = AutosaveEvery - AutosaveRetry;
            Plugin.L.LogWarning("[AUTOSAVE] failed, next try in a minute: " + why);
            Toast("The autosave failed. Trying again in a minute.");
        }

        static string AutosaveStatus()
        {
            string last = autoFailed ? "the last one failed" : autoLast != "" ? $"last one {autoLastAt:HH:mm:ss} {autoLast}" : "none yet";
            return $"{(Plugin.CfgAutosave.Value ? "on" : "off")}, {last}, {autoPlayed:F0} of {AutosaveEvery:F0} s played, own world: {OwnWorld()}, being written: {savePath}";
        }
    }
}
