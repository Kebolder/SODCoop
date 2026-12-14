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
        static bool cheatKeysBroken;
        static bool lastPause;
        static bool moneyDumped;

        internal static bool CheatsActive
        {
            get
            {
                if (ClientOfHost) return Rules.ClientCheats;
                return Plugin.CfgCheatKeys.Value || (IsHost && Plugin.CfgClientCheats.Value);
            }
        }

        internal static void CheatKeys()
        {
            if (cheatKeysBroken) return;
            try
            {
                KeyCode mk;
                string ks = (Plugin.CfgCheatMenuKey.Value ?? "").Trim();
                bool pressed = ks != "" && Enum.TryParse<KeyCode>(ks, true, out mk) && KeyDown(mk);
                if (!CheatsActive)
                {
                    if (cheatOpen) CloseCheatMenu();
                    if (pressed) Plugin.L.LogInfo($"[CHEAT] {ks}: cheats unavailable (mode {RtMode}, host {IsHost}, client of host {ClientOfHost}, Hotkeys {Plugin.CfgCheatKeys.Value}, rule {Plugin.CfgClientCheats.Value}/{Rules.ClientCheats})");
                    return;
                }
                if (pressed && !chatOpen) ToggleCheatMenu();
            }
            catch (Exception e)
            {
                cheatKeysBroken = true;
                Plugin.L.LogWarning($"[CHEAT] cheat menu key unavailable ({e.GetType().Name}); use the config values");
            }
        }

        static System.Reflection.MethodInfo keyDownMethod;

        // mod hotkeys stay quiet while the chat is open (for example, End in the chat line must not kick you from the server)
        internal static bool KeyDown(KeyCode k) { return !chatOpen && KeyDownRaw(k) && !TypingInGame(); }

        /// <summary>Into a sticky note, the search line of the map and so on.</summary>
        static bool TypingInGame() { var ic = InterfaceController.Instance; return ic != null && ic.playerTextInputActive; }

        static bool KeyDownRaw(KeyCode k)
        {
            if (keyDownMethod == null)
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    try
                    {
                        var t = asm.GetType("UnityEngine.Input");
                        if (t == null) continue;
                        keyDownMethod = t.GetMethod("GetKeyDown", new[] { typeof(KeyCode) });
                        if (keyDownMethod != null) break;
                    }
                    catch (Exception __e) { Err.Swallow(__e); }
                }
                if (keyDownMethod == null) throw new InvalidOperationException("Input.GetKeyDown not found");
            }
            return (bool)keyDownMethod.Invoke(null, new object[] { k });
        }

        internal static void CheatsSecond()
        {
            try
            {
                if (Plugin.CfgAddMoney.Value != 0)
                {
                    int a = Plugin.CfgAddMoney.Value;
                    Plugin.CfgAddMoney.Value = 0;
                    GiveMoney(a);
                    Plugin.Cfg.Save();
                }
                if (Plugin.CfgAddSocial.Value != 0)
                {
                    int a = Plugin.CfgAddSocial.Value;
                    Plugin.CfgAddSocial.Value = 0;
                    GiveSocial(a);
                    Plugin.Cfg.Save();
                }
                if (Plugin.CfgSpawnNow.Value)
                {
                    Plugin.CfgSpawnNow.Value = false;
                    SpawnItem(Plugin.CfgItemPreset.Value);
                    Plugin.Cfg.Save();
                }
                string q = Plugin.CfgSearchPreset.Value;
                if (!string.IsNullOrEmpty(q))
                {
                    Plugin.CfgSearchPreset.Value = "";
                    SearchPresets(q);
                    Plugin.Cfg.Save();
                }
                ApplyPause();
                AvatarLightFix(false);
                BreakTrace.MaybeInstall();
            }
            catch (Exception e) { Plugin.L.LogWarning($"[CHEAT] {e.Message}"); }
        }

        static void ApplyPause()
        {
            if (ClientOfHost || RtMode == NetMode.Client) return;
            bool v = Plugin.CfgPauseNpc.Value && CheatsActive;
            bool cur = v;
            try { cur = Game.Instance.pauseAI; } catch (Exception __e) { Err.Swallow(__e); }
            if (v == lastPause && v == cur) return;
            lastPause = v;
            try { Game.Instance.SetPauseAI(v); Plugin.L.LogInfo($"[CHEAT] citizen AI {(v ? "paused" : "on")}"); }
            catch (Exception e) { Plugin.L.LogWarning($"[CHEAT] SetPauseAI: {e.Message}"); }
        }

        static readonly Dictionary<string, Type> typeCache = new Dictionary<string, Type>();

        static Type FindType(string name)
        {
            Type found;
            if (typeCache.TryGetValue(name, out found)) return found;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = asm.GetTypes(); }
                catch (System.Reflection.ReflectionTypeLoadException e) { types = e.Types; }
                catch (Exception __e) { Err.Swallow(__e); continue; }
                foreach (var t in types)
                    if (t != null && t.Name == name && t.Namespace == null) { found = t; break; }
                if (found != null) break;
            }
            if (found != null) typeCache[name] = found;
            return found;
        }

        static void GiveMoney(int amount)
        {
            try
            {
                var t = FindType("GameplayController");
                if (t == null) { Plugin.L.LogWarning("[CHEAT] class GameplayController not found"); return; }
                var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance;
                if (!moneyDumped)
                {
                    moneyDumped = true;
                    var names = new System.Collections.Generic.List<string>();
                    foreach (var m in t.GetMembers(flags))
                        if (m.Name.IndexOf("oney", StringComparison.OrdinalIgnoreCase) >= 0 && !m.Name.StartsWith("NativeFieldInfoPtr") && !m.Name.StartsWith("NativeMethodInfoPtr")) names.Add(m.MemberType + " " + m.Name);
                    Plugin.L.LogInfo("[CHEAT] GameplayController members about money: " + string.Join(", ", names.ToArray()));
                }
                object inst = null;
                var ip = t.GetProperty("Instance", flags);
                if (ip != null) inst = ip.GetValue(null, null);
                if (inst == null) { Plugin.L.LogWarning("[CHEAT] GameplayController.Instance is null"); return; }
                foreach (var m in t.GetMethods(flags))
                {
                    if (m.Name != "AddMoney") continue;
                    var ps = m.GetParameters();
                    var args = new object[ps.Length];
                    bool first = true;
                    for (int i = 0; i < ps.Length; i++)
                    {
                        var pt = ps[i].ParameterType;
                        if (pt == typeof(int)) args[i] = amount;
                        else if (pt == typeof(float)) args[i] = (float)amount;
                        else if (pt == typeof(bool)) args[i] = first ? true : false;
                        else if (pt == typeof(string)) args[i] = "cheat";
                        else args[i] = null;
                        if (pt == typeof(bool)) first = false;
                    }
                    m.Invoke(inst, args);
                    Plugin.L.LogInfo($"[CHEAT] money added: {amount} (AddMoney)");
                    return;
                }
                var mp = t.GetProperty("money", flags);
                if (mp != null && mp.PropertyType == typeof(int))
                {
                    mp.SetValue(inst, (int)mp.GetValue(inst, null) + amount, null);
                    Plugin.L.LogInfo($"[CHEAT] money added: {amount} (money field)");
                    return;
                }
                Plugin.L.LogWarning("[CHEAT] did not find AddMoney / money on GameplayController, see the member list in the log above");
            }
            catch (Exception e) { Plugin.L.LogWarning($"[CHEAT] money: {(e.InnerException != null ? e.InnerException.Message : e.Message)}"); }
        }

        static bool socialDumped;

        static void GiveSocial(int amount)
        {
            try
            {
                var t = FindType("GameplayController");
                if (t == null) { Plugin.L.LogWarning("[CHEAT] class GameplayController not found"); return; }
                var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance;
                if (!socialDumped)
                {
                    socialDumped = true;
                    var names = new System.Collections.Generic.List<string>();
                    foreach (var m in t.GetMembers(flags))
                        if (m.Name.IndexOf("ocial", StringComparison.OrdinalIgnoreCase) >= 0 && !m.Name.StartsWith("NativeFieldInfoPtr") && !m.Name.StartsWith("NativeMethodInfoPtr")) names.Add(m.MemberType + " " + m.Name);
                    Plugin.L.LogInfo("[CHEAT] GameplayController members about social credit: " + string.Join(", ", names.ToArray()));
                }
                object inst = null;
                var ip = t.GetProperty("Instance", flags);
                if (ip != null) inst = ip.GetValue(null, null);
                if (inst == null) { Plugin.L.LogWarning("[CHEAT] GameplayController.Instance is null"); return; }
                foreach (var m in t.GetMethods(flags))
                {
                    if (!m.Name.StartsWith("Add") || m.Name.IndexOf("ocial", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    var ps = m.GetParameters();
                    var args = new object[ps.Length];
                    bool ok = true;
                    for (int i = 0; i < ps.Length; i++)
                    {
                        var pt = ps[i].ParameterType;
                        if (pt == typeof(int)) args[i] = amount;
                        else if (pt == typeof(float)) args[i] = (float)amount;
                        else if (pt == typeof(bool)) args[i] = false;
                        else if (pt == typeof(string)) args[i] = "cheat";
                        else if (!pt.IsValueType) args[i] = null;
                        else ok = false;
                    }
                    if (!ok) continue;
                    m.Invoke(inst, args);
                    Plugin.L.LogInfo($"[CHEAT] social credit +{amount} ({m.Name})");
                    return;
                }
                foreach (var pr in t.GetProperties(flags))
                {
                    if (pr.Name.IndexOf("ocialcredit", StringComparison.OrdinalIgnoreCase) < 0 || !pr.CanRead || !pr.CanWrite) continue;
                    if (pr.PropertyType == typeof(int)) { pr.SetValue(inst, (int)pr.GetValue(inst, null) + amount, null); Plugin.L.LogInfo($"[CHEAT] social credit +{amount} (field {pr.Name})"); return; }
                    if (pr.PropertyType == typeof(float)) { pr.SetValue(inst, (float)pr.GetValue(inst, null) + amount, null); Plugin.L.LogInfo($"[CHEAT] social credit +{amount} (field {pr.Name})"); return; }
                }
                Plugin.L.LogWarning("[CHEAT] did not find a social credit method/field, see the member list in the log above");
            }
            catch (Exception e) { Plugin.L.LogWarning($"[CHEAT] social credit: {(e.InnerException != null ? e.InnerException.Message : e.Message)}"); }
        }

        static void SpawnItem(string preset)
        {
            try
            {
                var pr = FindPreset(preset);
                if (pr == null) { Plugin.L.LogWarning($"[CHEAT] preset '{preset}' not found (use Cheats.SearchPreset)"); return; }
                var cam = Camera.main;
                Vector3 pos = cam != null ? cam.transform.position + cam.transform.forward * 1.0f : Player.Instance.transform.position + Vector3.up;
                var it = InteractableCreator.Instance.CreateWorldInteractable(pr, null, null, null, pos, Vector3.zero, null, null, "");
                Plugin.L.LogInfo(it != null ? $"[CHEAT] item '{preset}' created (id={it.id})" : $"[CHEAT] could not create '{preset}'");
            }
            catch (Exception e) { Plugin.L.LogWarning($"[CHEAT] item: {e.Message}"); }
        }

        static System.Collections.Generic.List<InteractablePreset> weaponPresets;
        static int weaponIdx;

        static void SpawnNextWeapon()
        {
            try
            {
                if (weaponPresets == null)
                {
                    weaponPresets = new System.Collections.Generic.List<InteractablePreset>();
                    foreach (var p in Resources.FindObjectsOfTypeAll<InteractablePreset>())
                        if (p != null && p.weapon != null && !string.IsNullOrEmpty(p.name)) weaponPresets.Add(p);
                    weaponPresets.Sort((a, b) => string.CompareOrdinal(a.name, b.name));
                    var names = new System.Collections.Generic.List<string>();
                    foreach (var p in weaponPresets) names.Add(p.name + "(" + p.weapon.type + ")");
                    Plugin.L.LogInfo($"[CHEAT] weapons in the game ({weaponPresets.Count}): " + string.Join(", ", names.ToArray()));
                }
                if (weaponPresets.Count == 0) { Plugin.L.LogWarning("[CHEAT] no weapon presets found"); return; }
                var w = weaponPresets[weaponIdx % weaponPresets.Count];
                weaponIdx++;
                var cam = Camera.main;
                Vector3 pos = cam != null ? cam.transform.position + cam.transform.forward * 1.0f : Player.Instance.transform.position + Vector3.up;
                var it = InteractableCreator.Instance.CreateWorldInteractable(w, null, null, null, pos, Vector3.zero, null, null, "");
                Plugin.L.LogInfo($"[CHEAT] weapon '{w.name}' ({w.weapon.type}) created in front of you: {(it != null ? "ok" : "error")}");
                Net.Toast("Weapon spawned: " + w.name + " - pick it up (F12 = next)");
            }
            catch (Exception e) { Plugin.L.LogWarning($"[CHEAT] weapon: {e.Message}"); }
        }

        static void SearchPresets(string q)
        {
            FindPreset("");
            var found = new System.Collections.Generic.List<string>();
            if (presetCache != null)
                foreach (var k in presetCache.Keys)
                    if (k.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) found.Add(k);
            found.Sort();
            Plugin.L.LogInfo($"[CHEAT] presets matching '{q}' ({found.Count}): " + string.Join(", ", found.ToArray()));
        }
    }
}
