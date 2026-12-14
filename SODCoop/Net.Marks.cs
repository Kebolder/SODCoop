using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;

namespace SodCoop
{
    // Names over the other players' heads and their bodies glowing through walls. Only on this PC, nothing is sent.
    internal static partial class Net
    {
        static readonly Dictionary<int, Material> glowMats = new Dictionary<int, Material>();
        static float marksAt;
        static GUIStyle nameStyle, nameShadow;

        static Material GlowMaterial(int pid)
        {
            Material m;
            if (glowMats.TryGetValue(pid, out m) && m != null) return m;
            var c = PlayerColor(pid); c.a = 0.5f;
            m = TranslucentMaterial(c);
            if (m == null) return null;
            m.SetFloat("_ZTestDepthEqualForOpaque", 5f); // Greater: only where something stands in front
            m.SetFloat("_CullMode", 2f);
            m.DisableKeyword("_ENABLE_FOG_ON_TRANSPARENT");
            glowMats[pid] = m;
            return m;
        }

        static void MarksTick()
        {
            if (players.Count == 0 || Time.unscaledTime < marksAt) return;
            marksAt = Time.unscaledTime + 0.2f;
            var cam = Camera.main;
            if (cam == null) return;
            SyncCur();
            foreach (var rp in players)
            {
                rp.showName = false;
                if (rp.avatar == null) { rp.glowing = false; continue; }
                var eye = cam.transform.position; var head = HeadPos(rp);
                bool near = Vector3.Distance(eye, head) <= Plugin.CfgMarkRange.Value;
                bool seen = near && InSight(eye, head, rp.avatar.transform);
                bool glow = near && !seen && Plugin.CfgHighlight.Value;
                rp.showName = Plugin.CfgShowNames.Value && (seen || glow);
                // while glowing also refresh now and then: things taken in hand and a rebuilt avatar have no glow yet
                if (glow != rp.glowing || (glow && Time.unscaledTime >= rp.glowAt)) { rp.glowing = glow; rp.glowAt = Time.unscaledTime + 1f; SetGlow(rp, glow); }
            }
        }

        static Vector3 HeadPos(RP rp)
        {
            if (rp.head == null) rp.head = FindDeep(rp.avatar.transform, "Head");
            return rp.head != null ? rp.head.position : rp.avatar.transform.position + Vector3.up * 1.6f;
        }

        static bool InSight(Vector3 eye, Vector3 head, Transform body)
        {
            var d = head - eye;
            foreach (var h in Physics.RaycastAll(eye, d.normalized, d.magnitude, Toolbox.Instance.aiSightingLayerMask, QueryTriggerInteraction.Ignore))
            {
                var t = h.transform;
                if (t == null || t.IsChildOf(body) || t.GetComponentInParent<Actor>() != null) continue; // people do not hide a name
                return false;
            }
            return true;
        }

        /// <summary>The glow is one more material at the end of each renderer's list: Unity draws the mesh once more with it.</summary>
        static void SetGlow(RP rp, bool on)
        {
            var mat = GlowMaterial(rp.pid);
            if (mat == null) return;
            foreach (var r in rp.avatar.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null || (r.TryCast<MeshRenderer>() == null && r.TryCast<SkinnedMeshRenderer>() == null)) continue;
                var old = r.sharedMaterials;
                int n = old != null ? old.Length : 0;
                if (n == 0) continue;
                bool has = old[n - 1] == mat;
                if (has == on) continue;
                var mats = new Il2CppReferenceArray<Material>(on ? n + 1 : n - 1);
                for (int i = 0; i < mats.Length; i++) mats[i] = i < n ? old[i] : mat;
                r.sharedMaterials = mats;
            }
        }

        static void DrawNames()
        {
            if (Event.current.type != EventType.Repaint) return;
            var cam = Camera.main; var ui = InterfaceController.Instance;
            if (cam == null || (ui != null && ui.desktopMode)) return; // not over the case board
            if (nameStyle == null)
            {
                nameStyle = new GUIStyle(GUI.skin.label) { fontSize = 20, alignment = TextAnchor.LowerCenter };
                nameShadow = new GUIStyle(nameStyle); nameShadow.normal.textColor = new Color(0f, 0f, 0f, 0.9f);
            }
            SyncCur();
            float w = Screen.width * 1080f / Screen.height; // the HUD is drawn as if the screen was 1080 high
            foreach (var rp in players)
            {
                if (!rp.showName || rp.avatar == null) continue;
                var v = cam.WorldToViewportPoint(HeadPos(rp) + Vector3.up * 0.35f);
                if (v.z <= 0f) continue;
                var at = new Rect(v.x * w - 200f, (1f - v.y) * 1080f - 30f, 400f, 30f);
                string name = PlayerLabel(rp.pid);
                nameStyle.normal.textColor = PlayerColor(rp.pid);
                GUI.Label(new Rect(at.x + 1f, at.y + 1f, at.width, at.height), name, nameShadow);
                GUI.Label(at, name, nameStyle);
            }
        }
    }
}
