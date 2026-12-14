// The game as the mod sees it in the simulation (gt.py sim): no game runs, see Sim/Program.cs. Every method of the game's classes ends up
// in Call. What is not listed here behaves like this: a property keeps what was put in it, a list is empty, each controller is there once
// a city is loaded, anything else does nothing.
#nullable disable
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using BepInEx;
using BepInEx.Logging;
using UnityEngine;
using Num = System.Numerics;
using Ic = Il2CppSystem.Collections.Generic;

namespace SodCoop
{
    public static class Fake
    {
        delegate object Act(object self, object[] a, Type ret);
        static readonly Dictionary<string, Act> acts = new Dictionary<string, Act>();
        static readonly ConditionalWeakTable<object, Dictionary<string, object>> props = new ConditionalWeakTable<object, Dictionary<string, object>>();
        static readonly Dictionary<string, object> statics = new Dictionary<string, object>();

        public static void Call(string key, object self, object[] a) { Do(key, self, a, typeof(void)); }
        public static T Get<T>(string key, object self, object[] a) { var r = Do(key, self, a, typeof(T)); return r is T t ? t : default; }
        static readonly ConditionalWeakTable<object, object> addresses = new ConditionalWeakTable<object, object>(); static int addressed;
        /// <summary>What tells one object of the game from another. There is no memory behind it.</summary>
        public static IntPtr Address(object o) { return (IntPtr)(int)addresses.GetValue(o, _ => Interlocked.Increment(ref addressed)); }
        public static T Arg<T>(object[] a, int i) { return a[i] is T t ? t : default; }

        static object Do(string key, object self, object[] a, Type ret)
        {
            if (acts.TryGetValue(key, out var act)) return act(self, a, ret);
            int dot = key.LastIndexOf('.'); string name = key.Substring(dot + 1);
            if (a.Length == 0 && name.StartsWith("get_"))
            {
                string p = name.Substring(4); object v = Prop(self, key.Substring(0, dot), p);
                if (v == null && (ret.Namespace == "Il2CppSystem.Collections.Generic" && !ret.IsAbstract || self != null && (ret == typeof(Transform) && p == "transform" || ret == typeof(GameObject) && p == "gameObject")
                    || self == null && p == "Instance" && inCity && ret.IsClass && !ret.IsAbstract))
                    Put(self, key.Substring(0, dot), p, v = New(ret));
                return v ?? NoArray(ret);
            }
            if (a.Length == 1 && name.StartsWith("set_")) Put(self, key.Substring(0, dot), name.Substring(4), a[0]);
            return NoArray(ret);
        }

        static object NoArray(Type t)
        {
            if (t.Namespace != "Il2CppInterop.Runtime.InteropTypes.Arrays") return null;
            return New(t.IsAbstract ? typeof(Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<>).MakeGenericType(t.GetGenericArguments()) : t);
        }
        static object New(Type t) { return RuntimeHelpers.GetUninitializedObject(t); }
        static object Prop(object self, string type, string name)
        {
            object v; lock (statics) { if (self == null) statics.TryGetValue(type + "." + name, out v); else props.GetOrCreateValue(self).TryGetValue(name, out v); }
            return v;
        }
        static void Put(object self, string type, string name, object v) { lock (statics) { if (self == null) statics[type + "." + name] = v; else props.GetOrCreateValue(self)[name] = v; } }
        /// <summary>What is behind one of the game's lists.</summary>
        static T Inner<T>(object self) where T : new() { var v = Prop(self, "", "inner"); if (v == null) Put(self, "", "inner", v = new T()); return (T)v; }

        // ---------------------------------------------------------------- libraries of Unity and .NET

        static Vector3 V(object o) { return (Vector3)o; }
        static Vector3 V(float x, float y, float z) { return new Vector3(x, y, z); }
        static Num.Quaternion Q(object o) { var q = (Quaternion)o; return new Num.Quaternion(q.x, q.y, q.z, q.w); }
        static object U(Num.Quaternion q) { return new Quaternion(q.X, q.Y, q.Z, q.W); }
        static float Sq(Vector3 v) { return v.x * v.x + v.y * v.y + v.z * v.z; }
        static float F01(object k) { return Math.Clamp((float)k, 0f, 1f); }

        static void Maths()
        {
            const string v = "UnityEngine.Vector3.", q = "UnityEngine.Quaternion.", m = "UnityEngine.Mathf.", v2 = "UnityEngine.Vector2.";
            acts[v + "op_Addition"] = (s, a, r) => { var x = V(a[0]); var y = V(a[1]); return V(x.x + y.x, x.y + y.y, x.z + y.z); };
            acts[v + "op_Subtraction"] = (s, a, r) => { var x = V(a[0]); var y = V(a[1]); return V(x.x - y.x, x.y - y.y, x.z - y.z); };
            acts[v + "op_UnaryNegation"] = (s, a, r) => { var x = V(a[0]); return V(-x.x, -x.y, -x.z); };
            acts[v + "op_Multiply"] = (s, a, r) => { var x = V(a[0] is Vector3 ? a[0] : a[1]); float k = (float)(a[0] is float ? a[0] : a[1]); return V(x.x * k, x.y * k, x.z * k); };
            acts[v + "op_Division"] = (s, a, r) => { var x = V(a[0]); float k = (float)a[1]; return V(x.x / k, x.y / k, x.z / k); };
            Act same = (s, a, r) => { var x = V(a[0]); var y = V(a[1]); return Sq(V(x.x - y.x, x.y - y.y, x.z - y.z)) < 9.99999944e-11f; };
            acts[v + "op_Equality"] = same; acts[v + "op_Inequality"] = (s, a, r) => !(bool)same(s, a, r);
            acts[v + "get_sqrMagnitude"] = (s, a, r) => Sq(V(s)); acts[v + "get_magnitude"] = (s, a, r) => MathF.Sqrt(Sq(V(s)));
            acts[v + "get_normalized"] = (s, a, r) => { var x = V(s); float l = MathF.Sqrt(Sq(x)); return l < 1e-5f ? V(0, 0, 0) : V(x.x / l, x.y / l, x.z / l); };
            acts[v + "Distance"] = (s, a, r) => { var x = V(a[0]); var y = V(a[1]); return MathF.Sqrt(Sq(V(x.x - y.x, x.y - y.y, x.z - y.z))); };
            acts[v + "Dot"] = (s, a, r) => { var x = V(a[0]); var y = V(a[1]); return x.x * y.x + x.y * y.y + x.z * y.z; };
            acts[v + "Lerp"] = (s, a, r) => { var x = V(a[0]); var y = V(a[1]); float k = F01(a[2]); return V(x.x + (y.x - x.x) * k, x.y + (y.y - x.y) * k, x.z + (y.z - x.z) * k); };
            foreach (var (n, d) in new[] { ("one", V(1, 1, 1)), ("up", V(0, 1, 0)), ("down", V(0, -1, 0)), ("forward", V(0, 0, 1)), ("back", V(0, 0, -1)), ("right", V(1, 0, 0)), ("left", V(-1, 0, 0)) }) acts[v + "get_" + n] = (s, a, r) => d;
            acts[v2 + "get_magnitude"] = (s, a, r) => { var x = (Vector2)s; return MathF.Sqrt(x.x * x.x + x.y * x.y); };

            acts[q + "get_identity"] = (s, a, r) => new Quaternion(0f, 0f, 0f, 1f);
            acts[q + "Euler"] = (s, a, r) => { var e = a.Length == 1 ? V(a[0]) : V((float)a[0], (float)a[1], (float)a[2]); const float k = MathF.PI / 180f; return U(Num.Quaternion.CreateFromYawPitchRoll(e.y * k, e.x * k, e.z * k)); };
            acts[q + "get_eulerAngles"] = (s, a, r) => { var x = Q(s); const float k = 180f / MathF.PI; float D(float y) { return (y * k + 360f) % 360f; } return V(D(MathF.Asin(Math.Clamp(2f * (x.W * x.X - x.Y * x.Z), -1f, 1f))), D(MathF.Atan2(2f * (x.W * x.Y + x.X * x.Z), 1f - 2f * (x.X * x.X + x.Y * x.Y))), D(MathF.Atan2(2f * (x.W * x.Z + x.X * x.Y), 1f - 2f * (x.X * x.X + x.Z * x.Z)))); };
            acts[q + "Slerp"] = (s, a, r) => U(Num.Quaternion.Slerp(Q(a[0]), Q(a[1]), F01(a[2])));
            acts[q + "Inverse"] = (s, a, r) => U(Num.Quaternion.Conjugate(Q(a[0])));
            acts[q + "op_Multiply"] = (s, a, r) => { if (a[1] is Quaternion) return U(Q(a[0]) * Q(a[1])); var p = V(a[1]); var o = Num.Vector3.Transform(new Num.Vector3(p.x, p.y, p.z), Q(a[0])); return V(o.X, o.Y, o.Z); };
            acts[q + "op_Equality"] = (s, a, r) => Num.Quaternion.Dot(Q(a[0]), Q(a[1])) > 0.999999f;
            acts[q + "op_Inequality"] = (s, a, r) => !(Num.Quaternion.Dot(Q(a[0]), Q(a[1])) > 0.999999f);

            acts[m + "Exp"] = (s, a, r) => MathF.Exp((float)a[0]); acts[m + "Sqrt"] = (s, a, r) => MathF.Sqrt((float)a[0]);
            acts[m + "Lerp"] = (s, a, r) => (float)a[0] + ((float)a[1] - (float)a[0]) * F01(a[2]); acts[m + "Clamp01"] = (s, a, r) => F01(a[0]);
            acts[m + "Clamp"] = (s, a, r) => a[0] is int ? Math.Clamp((int)a[0], (int)a[1], (int)a[2]) : (object)Math.Clamp((float)a[0], (float)a[1], (float)a[2]);
            acts[m + "Max"] = (s, a, r) => a.Length < 2 ? null : a[0] is int ? Math.Max((int)a[0], (int)a[1]) : (object)Math.Max((float)a[0], (float)a[1]);
            acts[m + "Min"] = (s, a, r) => a.Length < 2 ? null : a[0] is int ? Math.Min((int)a[0], (int)a[1]) : (object)Math.Min((float)a[0], (float)a[1]);
            acts[m + "Abs"] = (s, a, r) => a[0] is int ? Math.Abs((int)a[0]) : (object)Math.Abs((float)a[0]);
            acts[m + "RoundToInt"] = (s, a, r) => (int)MathF.Round((float)a[0]); acts[m + "FloorToInt"] = (s, a, r) => (int)MathF.Floor((float)a[0]); acts[m + "CeilToInt"] = (s, a, r) => (int)MathF.Ceiling((float)a[0]);
            acts[m + "DeltaAngle"] = (s, a, r) => { float d = ((float)a[1] - (float)a[0]) % 360f; return d > 180f ? d - 360f : d < -180f ? d + 360f : d; };
        }

        static void Lists()
        {
            const string g = "Il2CppSystem.Collections.Generic.";
            foreach (string l in new[] { g + "List`1.", g + "HashSet`1." })
            {
                acts[l + "Add"] = (s, a, r) => { var i = Inner<List<object>>(s); if (r == typeof(bool) && i.Contains(a[0])) return false; i.Add(a[0]); return true; };
                acts[l + "get_Count"] = (s, a, r) => Inner<List<object>>(s).Count;
                acts[l + "get_Item"] = (s, a, r) => Inner<List<object>>(s)[(int)a[0]];
                acts[l + "set_Item"] = (s, a, r) => Inner<List<object>>(s)[(int)a[0]] = a[1];
                acts[l + "Contains"] = (s, a, r) => Inner<List<object>>(s).Contains(a[0]);
                acts[l + "Remove"] = (s, a, r) => Inner<List<object>>(s).Remove(a[0]);
                acts[l + "RemoveAt"] = (s, a, r) => { Inner<List<object>>(s).RemoveAt((int)a[0]); return null; };
                acts[l + "Clear"] = (s, a, r) => { Inner<List<object>>(s).Clear(); return null; };
                acts[l + "GetEnumerator"] = (s, a, r) => Walk(r, Inner<List<object>>(s).ToArray());
                acts[l + "Enumerator.MoveNext"] = Next; acts[l + "Enumerator.get_Current"] = Current;
            }
            string d = g + "Dictionary`2.";
            acts[d + "Add"] = acts[d + "set_Item"] = (s, a, r) => Inner<Dictionary<object, object>>(s)[a[0]] = a[1];
            acts[d + "get_Count"] = (s, a, r) => Inner<Dictionary<object, object>>(s).Count;
            acts[d + "get_Item"] = (s, a, r) => Inner<Dictionary<object, object>>(s)[a[0]];
            acts[d + "ContainsKey"] = (s, a, r) => Inner<Dictionary<object, object>>(s).ContainsKey(a[0]);
            acts[d + "TryGetValue"] = (s, a, r) => Inner<Dictionary<object, object>>(s).TryGetValue(a[0], out a[1]);
            acts[d + "Remove"] = (s, a, r) => Inner<Dictionary<object, object>>(s).Remove(a[0]);
            acts[d + "Clear"] = (s, a, r) => { Inner<Dictionary<object, object>>(s).Clear(); return null; };
            acts[d + "GetEnumerator"] = (s, a, r) =>
            {
                var pair = typeof(Ic.KeyValuePair<,>).MakeGenericType(s.GetType().GetGenericArguments());
                return Walk(r, Inner<Dictionary<object, object>>(s).Select(x => { var p = New(pair); Put(p, "", "Key", x.Key); Put(p, "", "Value", x.Value); return p; }).ToArray());
            };
            acts[d + "Enumerator.MoveNext"] = Next; acts[d + "Enumerator.get_Current"] = Current;
        }
        static object Walk(Type enumerator, object[] all) { var e = New(enumerator); Put(e, "", "inner", ((IEnumerable<object>)all).GetEnumerator()); return e; }
        static object Next(object s, object[] a, Type r) { return ((IEnumerator<object>)Prop(s, "", "inner")).MoveNext(); }
        static object Current(object s, object[] a, Type r) { return ((IEnumerator<object>)Prop(s, "", "inner")).Current; }

        static readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        static float ahead, now, step; static int frame;

        static void Unity(string dir)
        {
            foreach (var n in new[] { "realtimeSinceStartup", "unscaledTime", "time" }) acts["UnityEngine.Time.get_" + n] = (s, a, r) => now;
            foreach (var n in new[] { "unscaledDeltaTime", "deltaTime" }) acts["UnityEngine.Time.get_" + n] = (s, a, r) => step;
            acts["UnityEngine.Time.get_frameCount"] = (s, a, r) => frame;
            acts["UnityEngine.Application.get_persistentDataPath"] = (s, a, r) => dir.Replace((char)92, (char)47); // with / like Unity; the only place saves are read from and written to
            acts["UnityEngine.Application.get_dataPath"] = (s, a, r) => Path.Combine(dir, "Simulation_Data");
            acts["UnityEngine.Application.Quit"] = (s, a, r) => { Environment.Exit(0); return null; };
            const string o = "UnityEngine.Object.";
            Act gone = (s, a, r) => a[0] == null || Prop(a[0], "", "destroyed") != null;
            Act same = (s, a, r) => (bool)gone(s, new[] { a[0] }, r) ? gone(s, new[] { a[1] }, r) : ReferenceEquals(a[0], a[1]);
            acts[o + "op_Equality"] = same; acts[o + "op_Inequality"] = (s, a, r) => !(bool)same(s, a, r); acts[o + "op_Implicit"] = (s, a, r) => !(bool)gone(s, a, r);
            acts[o + "Destroy"] = acts[o + "DestroyImmediate"] = (s, a, r) => { if (a[0] != null) Put(a[0], "", "destroyed", true); return null; };
        }

        // ---------------------------------------------------------------- the game: a small city

        static int loading = -1; static bool inCity;

        static T Single<T>() where T : class { var o = (T)New(typeof(T)); Put(null, typeof(T).FullName, "Instance", o); return o; }

        static void TheGame(string dir)
        {
            acts["NewDoor.SetOpen"] = (s, a, r) => { ((NewDoor)s).ajar = (float)a[0]; return null; };
            acts["NewDoor.SetLocked"] = (s, a, r) => { ((NewDoor)s).isLocked = (bool)a[0]; return null; };
            acts["NewDoor.SetJammed"] = (s, a, r) => { ((NewDoor)s).isJammed = (bool)a[0]; return null; };
            acts["NewAIController.SetKO"] = (s, a, r) => // falls down its own way in every game, like with real physics
            {
                var ai = (NewAIController)s; var c = CityData.Instance.citizenDirectory; bool ko = (bool)a[0]; ai.ko = ai.isRagdoll = ko;
                foreach (var x in c) if (ReferenceEquals(x.ai, ai))
                    {
                        var rbs = x.animationController.createdRBs; rbs.Clear(); if (!ko) continue;
                        foreach (var n in new[] { "UpperTorso", "Head" }) { var rb = (Rigidbody)New(typeof(Rigidbody)); rb.name = n; rb.position = x.transform.position + V(System.Random.Shared.NextSingle() + 0.5f, 0, 0); rbs.Add(rb); }
                        x.animationController.upperTorsoRB = rbs[0];
                    }
                return null;
            };
            acts["InteractableController.SetPhysics"] = (s, a, r) =>
            {
                var c = (InteractableController)s; var all = GameplayController.Instance.activePhysics; c.physicsOn = (bool)a[0];
                if (c.physicsOn) all.Add(c.interactable); else { all.Remove(c.interactable); flying.Remove(c.interactable); }
                return null;
            };
            acts["Interactable.ForcePhysicsActive"] = (s, a, r) => { var i = (Interactable)s; i.controller.SetPhysics(true, null); flying[i] = (now + 1f, V(a[2]) * (0.5f + System.Random.Shared.NextSingle())); return null; }; // flies its own way in every game
            acts["Interactable.MoveInteractable"] = (s, a, r) => { var i = (Interactable)s; i.wPos = i.controller.transform.position = V(a[0]); i.wEuler = V(a[1]); return null; };
            acts["CityData.GetHuman"] = (s, a, r) => { foreach (var c in CityData.Instance.citizenDirectory) if (c.humanID == (int)a[0]) { a[1] = c; return true; } return false; };
            Act create = (s, a, r) => { var ev = (Evidence)New(((string)a[1]).StartsWith("StickyNote") ? typeof(EvidenceStickyNote) : typeof(Evidence)); ev.evID = (string)a[1]; GameplayController.Instance.evidenceDictionary.Add(ev.evID, ev); return ev; };
            acts["EvidenceCreator.CreateEvidence"] = create;
            acts["Toolbox.TryGetEvidence"] = (s, a, r) =>
            {
                Evidence ev; string id = (string)a[0]; if (id == null) return false;
                if (!GameplayController.Instance.evidenceDictionary.TryGetValue(id, out ev)) ev = (Evidence)create(null, new object[] { null, id }, null);
                a[1] = ev; return true;
            };
            acts["EvidenceCreator.CreateFact"] = (s, a, r) =>
            {
                var f = (Fact)New(typeof(Fact)); f.isCustom = (bool)a[9]; f.fromDataKeys = (Ic.List<Evidence.DataKey>)a[7]; f.fromEvidence = (Ic.List<Evidence>)a[3]; f.toEvidence.Add((Evidence)a[2]);
                foreach (var ev in new[] { (Evidence)a[2], f.fromEvidence[0] }) { var l = (Evidence.FactLink)New(typeof(Evidence.FactLink)); l.fact = f; ev.allFacts.Add(l); }
                return f;
            };
            acts["Evidence.SetNote"] = (s, a, r) => { foreach (var k in (Ic.List<Evidence.DataKey>)a[0]) ((Evidence)s).notes[k] = (string)a[1]; return null; };
            acts["CasePanelController.PinToCasePanel"] = (s, a, r) =>
            {
                var el = (Case.CaseElement)New(typeof(Case.CaseElement)); el.id = ((Evidence)a[1]).evID; foreach (var k in (Ic.List<Evidence.DataKey>)a[2]) el.dk.Add(k);
                ((Case)a[0]).caseElements.Add(el); return null;
            };
            acts["CasePanelController.UnPinFromCasePanel"] = (s, a, r) => { ((Case)a[0]).caseElements.Remove((Case.CaseElement)a[4]); return null; };
            acts["GameplayController.SetMoney"] = (s, a, r) => { ((GameplayController)s).money = (int)a[0]; return null; };
            acts["SaveStateController.CaptureSaveStateAsync"] = (s, a, r) => { var b = new byte[200000]; new System.Random(1).NextBytes(b); File.WriteAllBytes(Path.ChangeExtension((string)a[0], ".sodb"), b); return null; };
            acts["Il2CppSystem.IO.FileInfo..ctor"] = (s, a, r) => { Put(s, "", "FullName", a[0]); return null; };
            acts["MainMenuController.IsSaveGameAllowed"] = (s, a, r) => canSave;
            acts["MainMenuController.SetMenuComponent"] = (s, a, r) => { if (a[0] is MainMenuController.Component.loadingCity) loading = 5; return null; };
            acts["MainMenuController.EnableMainMenu"] = (s, a, r) => { Menu(); return null; };
            Single<MainMenuController>(); Single<RestartSafeController>(); Single<SaveStateController>(); Single<Game>().buildID = "sim";
            ofTheMenu = statics.Keys.ToArray();
            Menu();
        }

        static readonly Dictionary<Interactable, (float until, Vector3 speed)> flying = new Dictionary<Interactable, (float, Vector3)>();

        static void Fly()
        {
            foreach (var (i, f) in flying.ToArray())
            {
                var t = i.controller.transform; t.position += f.speed * step; i.wPos = t.position;
                if (now > f.until) i.controller.SetPhysics(false, null);
            }
        }

        static string[] ofTheMenu;
        static bool No() { return false; }
        internal static bool canSave = true; // the game says no in a phone call, a cutscene and between two places

        static void Menu()
        {
            inCity = false;
            lock (statics) foreach (var k in statics.Keys.Where(k => k.EndsWith(".Instance") && !ofTheMenu.Contains(k)).ToArray()) statics.Remove(k);
            MainMenuController.Instance.mainMenuActive = true;
        }

        static void City()
        {
            Net.OnWorldLoading();
            var city = Single<CityData>(); city.seed = "simulated"; city.cityName = "Simulated city";
            for (int i = 1; i <= 8; i++) { var d = (NewDoor)New(typeof(NewDoor)); d.transform.position = V(i * 3, 0, 0); city.doorDictionary.Add(i, d); }
            var me = Single<Player>(); me.isPlayer = true; me.charController = (CharacterController)New(typeof(CharacterController));
            for (int i = 2; i <= 6; i++) { var c = (Citizen)New(typeof(Citizen)); c.humanID = i; c.ai = (NewAIController)New(typeof(NewAIController)); c.animationController = (CitizenAnimationController)New(typeof(CitizenAnimationController)); c.transform.position = V(0, 0, i * 4); city.citizenDictionary.Add(i, c); city.citizenDirectory.Add(c); }
            for (int i = 1; i <= 4; i++)
            {
                var it = (Interactable)New(typeof(Interactable)); it.id = 100 + i; it.preset = (InteractablePreset)New(typeof(InteractablePreset)); it.preset.name = "Cup";
                it.controller = (InteractableController)New(typeof(InteractableController)); it.controller.interactable = it;
                it.wPos = it.controller.transform.position = V(i, 1, 5); city.interactableDirectory.Add(it);
            }
            flying.Clear(); Single<GameplayController>(); InterfaceController.assignStickyNoteID = 1;
            var murder = (Case)New(typeof(Case)); murder.name = "Murder"; murder.caseType = Case.CaseType.murder; murder.caseStatus = Case.CaseStatus.handInNotCollected; Single<CasePanelController>().activeCases.Add(murder);
            var time = Single<SessionData>(); time.gameTime = 30f; time.startedGame = true; time.play = true;
            MainMenuController.Instance.mainMenuActive = false; inCity = true;
        }

        // ---------------------------------------------------------------- running

        /// <summary>Lets time jump, so that nobody has to wait for something that takes a minute.</summary>
        internal static void Skip(float seconds) { ahead += seconds; }

        static void Run(string dir)
        {
            Directory.CreateDirectory(Path.Combine(dir, "Simulation_Data")); Directory.CreateDirectory(Path.Combine(dir, "Save")); File.WriteAllText(Path.Combine(dir, "Save", "sim.sodb"), "x");
            Paths.SetExecutablePath(Path.Combine(dir, "Simulation.exe"), Path.Combine(dir, "BepInEx"));
            BepInEx.Logging.Logger.Listeners.Add(new DiskLogListener("LogOutput.log", LogLevel.All, false, false, 1));
            Maths(); Lists(); Unity(dir); TheGame(dir);
            Input.GetKeyDown(KeyCode.None); // the mod looks for this class among the loaded libraries
            new Plugin().Load();
            new HarmonyLib.Harmony("sim").Patch(HarmonyLib.AccessTools.Method(typeof(Net), "ScanItems"), prefix: new HarmonyLib.HarmonyMethod(typeof(Fake), nameof(No))); // reads the items right out of the game's memory
            var srv = new TcpListener(IPAddress.Loopback, int.Parse(Environment.GetEnvironmentVariable("SODTEST_PORT"))); srv.Start();
            new Thread(() => GameTestPlugin.Accept(srv)) { IsBackground = true }.Start();
            var driver = new SodCoopDriver(IntPtr.Zero); var agent = new GameTestAgent(IntPtr.Zero);
            while (true)
            {
                float t = (float)clock.Elapsed.TotalSeconds + ahead; step = t - now; now = t; frame++;
                if (loading >= 0 && --loading < 0) City();
                Fly();
                driver.Update();
                var me = Player.Instance; if (me != null) me.Update();
                agent.Update(); agent.LateUpdate();
                Thread.Sleep(10);
            }
        }
    }
}
