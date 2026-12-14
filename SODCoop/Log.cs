using System;
using System.Collections.Generic;
using BepInEx.Logging;

namespace SodCoop
{
    // Every log line of the mod goes through here: "12:34:56.7 host [TAG] text". The time and the role make it possible to
    // lay the logs of two players side by side. The same text within ten seconds is counted, not written again.
    internal sealed class ModLog
    {
        sealed class Last { public long until; public int skipped; }

        readonly ManualLogSource log;
        readonly Dictionary<string, Last> recent = new Dictionary<string, Last>();

        internal ModLog(ManualLogSource log) { this.log = log; }

        internal void LogInfo(object m) { Put(LogLevel.Info, m); }
        internal void LogWarning(object m) { Put(LogLevel.Warning, m); }
        internal void LogError(object m) { Put(LogLevel.Error, m); Net.AskForDump("error in the log"); }

        void Put(LogLevel level, object m)
        {
            string text = m != null ? m.ToString() : "", more = "";
            long now = Environment.TickCount64;
            lock (recent)
            {
                Last l;
                if (recent.TryGetValue(text, out l))
                {
                    if (now < l.until) { l.skipped++; return; }
                    if (l.skipped > 0) more = $" (and {l.skipped} more times before)";
                }
                else
                {
                    if (recent.Count > 2000) recent.Clear();
                    recent[text] = l = new Last();
                }
                l.until = now + 10000; l.skipped = 0;
            }
            log.Log(level, $"{DateTime.Now:HH:mm:ss.f} {Net.RoleName()} {text}{more}");
        }
    }
}
