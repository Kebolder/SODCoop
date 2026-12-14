using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using UnityEngine;

namespace SodCoop
{
    // Only reports a new version and opens the release page. It downloads and installs nothing itself:
    // otherwise a hacked author account would hand foreign code to every player.
    internal static class Updater
    {
        internal static string Latest = "";
        static volatile int state;
        static volatile string error = "";
        static bool started;

        static string PluginDir { get { return Path.GetDirectoryName(typeof(Updater).Assembly.Location); } }

        static bool Newer { get { return Latest != "" && Net.CompareVersions(Latest, Plugin.ModVersion) > 0; } }

        internal static void Start()
        {
            if (started) return;
            started = true;
            // leftovers from old mod versions that updated themselves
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
                    using var c = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
                    c.DefaultRequestHeaders.UserAgent.ParseAdd("SodCoop/" + Plugin.ModVersion);
                    c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
                    string json = await c.GetStringAsync("https://api.github.com/repos/" + repo + "/releases/latest");
                    using var doc = JsonDocument.Parse(json);
                    string tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "";
                    Latest = tag.TrimStart('v', 'V').Trim();
                    state = 1;
                }
                catch (Exception e) { error = e.Message; state = -1; }
            });
        }

        internal static void Tick()
        {
            if (state == -1) { state = 0; Plugin.L.LogWarning("[UPDATE] could not check for updates: " + error); }
            else if (state == 1)
            {
                state = 0;
                Plugin.L.LogInfo($"[UPDATE] latest version on GitHub: {Latest}, mine {Plugin.ModVersion}");
                if (Newer)
                    UiKit.ShowMessage("A new mod version is available",
                        $"Version {Latest} is out, you have {Plugin.ModVersion}.",
                        ("Open page", OpenPage), ("Later", null));
            }
        }

        internal static void OpenPage()
        {
            string url = "https://github.com/" + Plugin.CfgUpdateRepo.Value.Trim() + "/releases/latest";
            Plugin.L.LogInfo("[UPDATE] opening " + url);
            Application.OpenURL(url);
        }
    }
}
