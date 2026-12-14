using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using UnityEngine;

namespace SodCoop
{
    // Tells about a new version and installs it, but only when the player clicks Install: whoever gets into the GitHub account
    // could hand code to every player, so nothing is ever downloaded or installed by itself.
    internal static class Updater
    {
        internal static string Latest = "";
        static string zipUrl = "", zipHash = "";
        static volatile int state; // 1 = version known, 2 = installed, -1 = no answer from GitHub, -2 = not installed
        static volatile string error = "";
        static bool started, installed, installing;

        static string PluginDir { get { return Path.GetDirectoryName(typeof(Updater).Assembly.Location); } }

        static bool Newer { get { return Latest != "" && Net.CompareVersions(Latest, Plugin.ModVersion) > 0; } }

        static bool InGame { get { return Net.Started || SessionData.Instance != null && SessionData.Instance.startedGame; } }

        static HttpClient Client()
        {
            var c = new HttpClient { Timeout = TimeSpan.FromSeconds(60), MaxResponseContentBufferSize = 50 << 20 };
            c.DefaultRequestHeaders.UserAgent.ParseAdd("SodCoop/" + Plugin.ModVersion);
            return c;
        }

        internal static void Start()
        {
            if (started) return;
            started = true;
            // the version before the last update: its files were in use while the new ones were put in place
            foreach (var n in new[] { "SODCoop.dll.old", "LiteNetLib.dll.old" })
            {
                try { string p = Path.Combine(PluginDir, n); if (File.Exists(p)) File.Delete(p); } catch (Exception e) { Err.Swallow(e); }
            }
            if (!Plugin.CfgUpdateCheck.Value || string.IsNullOrWhiteSpace(Plugin.CfgUpdateRepo.Value)) return;
            string repo = Plugin.CfgUpdateRepo.Value.Trim();
            Task.Run(async () =>
            {
                try
                {
                    using var c = Client();
                    c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
                    Read(await c.GetStringAsync("https://api.github.com/repos/" + repo + "/releases/latest"));
                    state = 1;
                }
                catch (Exception e) { error = e.Message; state = -1; }
            });
        }

        /// <summary>What GitHub says about the latest release. Without a zip or its checksum there is only the page to open.</summary>
        internal static void Read(string json)
        {
            using var doc = JsonDocument.Parse(json);
            zipUrl = zipHash = "";
            if (doc.RootElement.TryGetProperty("assets", out var assets))
                foreach (var a in assets.EnumerateArray())
                {
                    string hash = a.TryGetProperty("digest", out var d) ? d.GetString() ?? "" : "";
                    if (!(a.GetProperty("name").GetString() ?? "").EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || !hash.StartsWith("sha256:")) continue;
                    zipUrl = a.GetProperty("browser_download_url").GetString() ?? ""; zipHash = hash.Substring(7);
                    break;
                }
            Latest = (doc.RootElement.GetProperty("tag_name").GetString() ?? "").TrimStart('v', 'V').Trim();
        }

        internal static void Tick()
        {
            if (state == -1) { state = 0; Plugin.L.LogWarning("[UPDATE] could not check for updates: " + error); }
            else if (state == 1 && !InGame)
            {
                state = 0;
                Plugin.L.LogInfo($"[UPDATE] latest version on GitHub: {Latest}, mine {Plugin.ModVersion}");
                if (Newer) Offer("A new mod version is available", $"Version {Latest} is out, you have {Plugin.ModVersion}.", "Later");
            }
            else if (state == 2)
            {
                state = 0; installed = true; installing = false;
                Plugin.L.LogInfo($"[UPDATE] version {Latest} installed in {PluginDir}, used after a restart");
                Offer("Mod updated", "", "Later");
            }
            else if (state == -2)
            {
                state = 0; installing = false;
                Plugin.L.LogWarning("[UPDATE] not installed: " + error);
                UiKit.ShowMessage("Update failed", "Nothing was changed. You can download the new version from its page.\n" + error, ("Open page", OpenPage), ("OK", null));
            }
        }

        /// <summary>A message with the step that is next: install, restart, or only the page while a game is running.</summary>
        internal static void Offer(string title, string text, string close)
        {
            if (installed) UiKit.ShowMessage(title, $"Version {Latest} is installed.\nRestart the game to use it.", InGame ? new (string, Action)[] { ("OK", null) } : new (string, Action)[] { ("Restart now", Restart), (close, null) });
            else if (Newer && zipUrl != "" && !InGame && !installing) UiKit.ShowMessage(title, text, ("Install", Install), ("What's new", OpenPage), (close, null));
            else UiKit.ShowMessage(title, text, ("Open page", OpenPage), (close, null));
        }

        internal static void OpenPage()
        {
            string url = "https://github.com/" + Plugin.CfgUpdateRepo.Value.Trim() + "/releases/latest";
            Plugin.L.LogInfo("[UPDATE] opening " + url);
            Application.OpenURL(url);
        }

        static void Install()
        {
            string url = zipUrl, hash = zipHash, dir = PluginDir;
            installing = true;
            Plugin.L.LogInfo("[UPDATE] downloading " + url);
            UiKit.ShowMessage("Mod update", $"Installing version {Latest}...", ("Hide", null));
            Task.Run(async () =>
            {
                try { using var c = Client(); Unpack(await c.GetByteArrayAsync(url), hash, dir); state = 2; }
                catch (Exception e) { error = e.Message; state = -2; }
            });
        }

        /// <summary>Puts the dlls of the zip in place. All of them or none: after an error the old files are back.</summary>
        internal static void Unpack(byte[] data, string sha256, string dir)
        {
            if (!Convert.ToHexString(SHA256.HashData(data)).Equals(sha256, StringComparison.OrdinalIgnoreCase)) throw new Exception("the download is damaged");
            using var zip = new ZipArchive(new MemoryStream(data), ZipArchiveMode.Read);
            var dlls = zip.Entries.Where(e => e.FullName == e.Name && e.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).ToList(); // no folders, so nothing can land elsewhere
            if (!dlls.Any(e => e.Name.Equals("SODCoop.dll", StringComparison.OrdinalIgnoreCase))) throw new Exception("the mod is not in the zip");
            var undo = new Stack<Action>();
            try
            {
                foreach (var e in dlls)
                {
                    string part = Path.Combine(dir, e.Name + ".new");
                    undo.Push(() => File.Delete(part));
                    e.ExtractToFile(part, true);
                }
                foreach (var e in dlls)
                {
                    string to = Path.Combine(dir, e.Name), old = to + ".old";
                    if (File.Exists(to)) { File.Move(to, old, true); undo.Push(() => File.Move(old, to, true)); } // Windows lets a dll in use be renamed, not overwritten
                    File.Move(to + ".new", to);
                    undo.Push(() => File.Delete(to));
                }
            }
            catch
            {
                foreach (var back in undo) try { back(); } catch (Exception e) { Err.Swallow(e); }
                throw;
            }
        }

        /// <summary>Starts the game again the way it was started (r2modman names its profile on the command line), then quits this one.</summary>
        static void Restart()
        {
            try
            {
                var p = new ProcessStartInfo(Environment.ProcessPath) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(Environment.ProcessPath) };
                foreach (var a in Environment.GetCommandLineArgs().Skip(1)) p.ArgumentList.Add(a);
                foreach (var k in p.Environment.Keys.Where(k => k.StartsWith("DOORSTOP_", StringComparison.OrdinalIgnoreCase)).ToList()) p.Environment.Remove(k); // the loader leaves a note there not to load twice
                Plugin.L.LogInfo("[UPDATE] restarting the game: " + string.Join(" ", p.ArgumentList));
                Process.Start(p);
                foreach (var log in BepInEx.Logging.Logger.Listeners.ToList()) { BepInEx.Logging.Logger.Listeners.Remove(log); log.Dispose(); } // the new game writes the same log files
                Application.Quit();
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning("[UPDATE] restart: " + e);
                UiKit.ShowMessage("Restart failed", "The new version is installed. Quit the game and start it again.", ("Quit game", () => Application.Quit()), ("Later", null));
            }
        }
    }
}
