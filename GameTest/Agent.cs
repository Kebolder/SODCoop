// In-game test agent. Compiled only with -p:GameTest=true (see SODCoop.csproj); release builds never contain it.
// Listens on 127.0.0.1:%SODTEST_PORT%. One request line -> one JSON line. Driven by GameTest/gt.py.
using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using BepInEx;
using BepInEx.Unity.IL2CPP;
using UnityEngine;

namespace SodCoop
{
    [BepInPlugin("sodcoop.gametest", "SodCoop GameTest", "1.0.0")]
    public class GameTestPlugin : BasePlugin
    {
        public override void Load()
        {
            int port;
            if (!int.TryParse(Environment.GetEnvironmentVariable("SODTEST_PORT"), out port)) { Log.LogWarning("SODTEST_PORT is not set, test agent is off"); return; }
            GtInput.LeaveMouseAlone();
            AddComponent<GameTestAgent>();
            new HarmonyLib.Harmony("sodcoop.gametest").PatchAll(typeof(GameTestPlugin).Assembly.GetType("SodCoop.GtInput")!);
            var srv = new TcpListener(IPAddress.Loopback, port); srv.Start();
            new Thread(() => Accept(srv)) { IsBackground = true }.Start();
            Log.LogInfo("test agent on 127.0.0.1:" + port);
        }

        internal static void Accept(TcpListener srv)
        {
            while (true)
            {
                var c = srv.AcceptTcpClient();
                new Thread(() => Serve(c)) { IsBackground = true }.Start();
            }
        }

        static void Serve(TcpClient c)
        {
            try
            {
                using (c) using (var rd = new StreamReader(c.GetStream())) using (var wr = new StreamWriter(c.GetStream()) { AutoFlush = true })
                {
                    string? line;
                    while ((line = rd.ReadLine()) != null)
                    {
                        var rq = new GameTestAgent.Request { line = line };
                        GameTestAgent.queue.Enqueue(rq);
                        rq.done.Wait();
                        wr.WriteLine(rq.reply);
                    }
                }
            }
            catch (IOException) { }
        }
    }

    public class GameTestAgent : MonoBehaviour
    {
        public GameTestAgent(IntPtr p) : base(p) { }

        internal sealed class Request { public string line = "", reply = ""; public readonly ManualResetEventSlim done = new ManualResetEventSlim(); }
        internal static readonly ConcurrentQueue<Request> queue = new ConcurrentQueue<Request>();
        static readonly JsonSerializerOptions json = new JsonSerializerOptions { NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals };
        static float fps;
        static readonly bool sound = Environment.GetEnvironmentVariable("SODTEST_SOUND") == "1";

        public void Update()
        {
            Application.runInBackground = true;
            int cap = Net.GtLoading() ? 1000 : 30; // loading does a piece of work per frame; after that leave the PC to whoever is using it
            if (Application.targetFrameRate != cap || QualitySettings.vSyncCount != 0) { QualitySettings.vSyncCount = 0; Application.targetFrameRate = cap; }
            if (!sound && FMODUnity.RuntimeManager.IsInitialized && FMODUnity.RuntimeManager.HaveMasterBanksLoaded && !FMODUnity.RuntimeManager.IsMuted) FMODUnity.RuntimeManager.MuteAllEvents(true);
            fps = Mathf.Lerp(fps, 1f / Mathf.Max(Time.unscaledDeltaTime, 0.0001f), 0.05f);
            Request? rq;
            while (queue.TryDequeue(out rq))
            {
                object? res; bool ok = true;
                try { res = Net.GameTest(rq.line.Split('\t')); }
                catch (Exception e) { ok = false; res = (e is TargetInvocationException && e.InnerException != null ? e.InnerException : e).ToString(); }
                rq.reply = JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = ok, ["result"] = res }, json);
                rq.done.Set();
            }
        }

        public void LateUpdate() { Net.GtFrame(); }

        internal static float Fps { get { return fps; } }
    }

    // Keys and buttons the tests press. The game runs on a desktop of its own, where the real keyboard and mouse do not reach it.
    [HarmonyLib.HarmonyPatch]
    static class GtInput
    {
        static readonly Dictionary<KeyCode, int> keys = new Dictionary<KeyCode, int>(); // the frame it goes down in
        static string button = ""; static int buttonFrame;

        internal static void Key(KeyCode k, bool down)
        {
            if (!down) { keys.Remove(k); return; }
            keys[k] = Time.frameCount + 1;
            var sel = UnityEngine.EventSystems.EventSystem.current.currentSelectedGameObject;
            var field = sel != null ? sel.GetComponent<TMPro.TMP_InputField>() : null;
            string c = k.ToString().Replace("Alpha", "").ToLower();
            if (field != null && field.isFocused && c.Length == 1) { field.ProcessEvent(Event.KeyboardEvent(c)); field.ForceLabelUpdate(); }
        }
        internal static void Button(string name) { button = name; buttonFrame = Time.frameCount + 1; }

        // Windows has one mouse for all desktops: when the game locks it to the middle of its window, it is locked for the person at the PC.
        // So in this process the two calls that can do that only say "done" (mov eax,1; ret). The game still thinks it has the mouse.
        internal static void LeaveMouseAlone()
        {
            var user32 = NativeLibrary.Load("user32.dll"); var code = new byte[] { 0xB8, 1, 0, 0, 0, 0xC3 };
            foreach (var f in new[] { "ClipCursor", "SetCursorPos" })
            {
                var at = NativeLibrary.GetExport(user32, f); uint old;
                if (!VirtualProtect(at, (UIntPtr)code.Length, 0x40, out old)) throw new System.ComponentModel.Win32Exception();
                Marshal.Copy(code, 0, at, code.Length);
                VirtualProtect(at, (UIntPtr)code.Length, old, out old);
            }
        }
        [DllImport("kernel32", SetLastError = true)] static extern bool VirtualProtect(IntPtr at, UIntPtr size, uint mode, out uint old);

        [HarmonyLib.HarmonyPatch(typeof(Input), nameof(Input.GetKey), typeof(KeyCode)), HarmonyLib.HarmonyPostfix]
        static void Held(KeyCode key, ref bool __result) { int f; if (keys.TryGetValue(key, out f) && Time.frameCount >= f) __result = true; }
        [HarmonyLib.HarmonyPatch(typeof(Input), nameof(Input.GetKeyDown), typeof(KeyCode)), HarmonyLib.HarmonyPostfix]
        static void Down(KeyCode key, ref bool __result) { int f; if (keys.TryGetValue(key, out f) && Time.frameCount == f) __result = true; }
        [HarmonyLib.HarmonyPatch(typeof(Rewired.Player), nameof(Rewired.Player.GetButtonDown), typeof(string)), HarmonyLib.HarmonyPostfix]
        static void ButtonDown(string actionName, ref bool __result) { if (Time.frameCount == buttonFrame && actionName == button) __result = true; }
    }

    internal static partial class Net
    {
        internal static bool GtLoading() { var sd = SessionData.Instance; return sd == null || !sd.startedGame; }
        static float F(string s) { return float.Parse(s, CultureInfo.InvariantCulture); }
        static float[] Arr(Vector3 v) { return new[] { v.x, v.y, v.z }; }
        static Dictionary<string, object?> Obj(params object?[] kv) { var d = new Dictionary<string, object?>(); for (int i = 0; i < kv.Length; i += 2) d[(string)kv[i]!] = kv[i + 1]; return d; }

        static partial void Try(ref object? result); // gt.py writes it into .gametest/Try.cs and swaps it in

        internal static object? GameTest(string[] a)
        {
            switch (a[0])
            {
                case "state": return GtState();
                case "host": ApplyHost("gametest", a[3], int.Parse(a[2])); MenuAuto.LoadSave(a[1]); return null;
                case "join": ApplyClient("127.0.0.1", int.Parse(a[1]), a[2]); StartTransfer(); return null;
                case "client": ApplyClient("127.0.0.1", int.Parse(a[1]), a[2]); Start(); return null; // joins with the city that is loaded
                case "leave": LeaveSession(); return null;
                case "lag": GtLag(int.Parse(a[1]), int.Parse(a[2]), int.Parse(a[3]), int.Parse(a[4]), int.Parse(a[5])); return null;
                case "walk": walkFrom = Player.Instance.transform.position; walkStart = Time.unscaledTime; walkFor = F(a[1]); walkSpeed = F(a[2]); return null;
                case "track": paths.Clear(); trackUntil = Time.unscaledTime + F(a[1]); return null;
                case "tracked": return paths.ToDictionary(x => x.Key, x => x.Value.Select(s => new[] { s.t, s.p.x, s.p.y, s.p.z }).ToArray());
                case "legs": legs.Clear(); legsUntil = Time.unscaledTime + F(a[1]); return null;
                case "legsseen": return legs.ToDictionary(x => x.Key, x => x.Value.ToArray()); // citizens in view: ms, position, how fast the legs go (0 = frozen or standing, 1 = running)
                case "menu": OpenMenuForLoad(); return null;
                case "resume": if (!SessionData.Instance.play) SessionData.Instance.ResumeGame(); return SessionData.Instance.play;
                case "shot": ScreenCapture.CaptureScreenshot(a[1]); return null;
                case "chat": ChatSend(a[1]); return null;
                case "chatlog": return chatLines.Select(l => new[] { l.who, l.text }).ToArray();
                case "tp": return GtTeleport(new Vector3(F(a[1]), F(a[2]), F(a[3])));
                case "doors": return GtDoors(int.Parse(a[1]));
                case "door": return GtDoor(int.Parse(a[1]), CityData.Instance.doorDictionary[int.Parse(a[1])]);
                case "dooropen": CityData.Instance.doorDictionary[int.Parse(a[1])].SetOpen(F(a[2]), Player.Instance, false, 1f); return null;
                case "doorquiet": { var d = CityData.Instance.doorDictionary[int.Parse(a[1])]; d.SetOpen(F(a[2]), null, false, 1f); d.SetLocked(a[3] == "1", null, false); return null; } // as if it did it by itself
                case "doorlock": CityData.Instance.doorDictionary[int.Parse(a[1])].SetLocked(a[2] == "1", Player.Instance, false); return null;
                case "items": return GtItems(int.Parse(a[1]));
                case "item": { var it = FindById(int.Parse(a[1])); return it == null ? null : GtItem(it); }
                case "pickup": return FirstPersonItemController.Instance.PickUpItem(FindById(int.Parse(a[1])), false, false, false, false, false);
                case "drop": return GtDrop(int.Parse(a[1]));
                case "money": if (a.Length > 1) GcSet("money", "SetMoney", int.Parse(a[1])); return (int)GcGet("money");
                case "inventory": { var l = new List<string>(); foreach (var s in FirstPersonItemController.Instance.slots) { var it = s.GetInteractable(); if (it != null) l.Add(PresetNameOf(it)); } return l; }
                case "npcs": return GtNpcs();
                case "profile": return System.Text.Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(CaptureProfile(), ProfJson)); // client: size of what it sends to the host
                case "profiles": return profiles.ToDictionary(x => x.Key, x => Obj("money", x.Value.money, "items", x.Value.items.Count)); // host: progress it keeps per player
                case "key": GtInput.Key(Enum.Parse<KeyCode>(a[1], true), a[2] == "1"); return null;
                case "button": GtInput.Button(a[1]); return null; // an action of the game, as named in Rewired
                case "keys": return a.Skip(1).Select(k => Input.GetKey(Enum.Parse<KeyCode>(k, true))).Select(down => new[] { down, down && Rewired.ReInput.controllers.Keyboard.enabled }).ToArray(); // the game reads keys only through Rewired
                case "recv": return GtReceive(byte.Parse(a[1]), a[2]);
                case "get": return GtShow(GtEval(a[1]));
                case "set": GtSet(a[1], a[2]); return GtShow(GtEval(a[1]));
                case "swap": return Swap.Apply(a[1]);
                case "try": { object? r = null; Try(ref r); return GtShow(r); } // the code given to "gt.py try"
                case "skip": Fake.Skip(F(a[1])); return null; // simulation only: seconds to jump ahead
                case "quit": Application.Quit(); return null;
            }
            return GtWorld(a);
        }

        static readonly Dictionary<int, List<float[]>> legs = new Dictionary<int, List<float[]>>(); static float legsUntil;
        static float walkStart, walkFor, walkSpeed, trackUntil; static Vector3 walkFrom;
        static readonly Dictionary<string, List<(double t, Vector3 p)>> paths = new Dictionary<string, List<(double t, Vector3 p)>>();

        // every frame, after everything has moved: where the others are drawn
        internal static void GtFrame()
        {
            if (walkFor > 0f) // straight through walls, then back
            {
                float t = Time.unscaledTime - walkStart;
                if (t > walkFor) { t = 0f; walkFor = 0f; }
                Player.Instance.transform.position = walkFrom + new Vector3(walkSpeed * t, 0f, 0f);
            }
            if (Time.unscaledTime < legsUntil)
                foreach (var kv in npcById)
                {
                    var c = kv.Value; if (c == null || !c.visible || c.isDead || IsPuppetCit(c)) continue;
                    var an = c.animationController != null ? c.animationController.mainAnimator : null; if (an == null) continue;
                    List<float[]>? l; if (!legs.TryGetValue(kv.Key, out l)) legs[kv.Key] = l = new List<float[]>();
                    var p = c.transform.position; l.Add(new[] { (float)(frameMs % 1e6), p.x, p.y, p.z, an.enabled ? an.speed * c.currentNormalizedSpeed : 0f });
                }
            if (Time.unscaledTime > trackUntil) return;
            void Put(string who, Vector3 p) { List<(double t, Vector3 p)>? l; if (!paths.TryGetValue(who, out l)) paths[who] = l = new List<(double t, Vector3 p)>(); l.Add((frameMs, p)); }
            void Note(string who, Transform t) { Put(who, t.position); }
            foreach (var r in players)
                if (r.avatar != null) Note("player" + r.pid, r.avatar.transform);
                else if (r.track.Show(r.clock, out var at, out _)) Put("player" + r.pid, at); // simulation: nobody is drawn, this is where they would be
            Vector3 near = IsHost && players.Count > 0 ? players[0].targetPos : Player.Instance.transform.position; // around the client, in both games
            foreach (var kv in npcById) if (kv.Value != null && !IsPuppetCit(kv.Value) && (paths.ContainsKey("citizen" + kv.Key) || (kv.Value.transform.position - near).sqrMagnitude < 900f)) Note("citizen" + kv.Key, kv.Value.transform);
        }

        // A bad line between client and host: packets take half the round trip plus up to jitter ms, some get lost, some overtake others.
        static bool lagOn;
        static void GtLag(int listen, int host, int roundTrip, int jitter, int lossPercent)
        {
            if (lagOn) return;
            lagOn = true;
            Socket Open(int port) { var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { Blocking = false, ReceiveBufferSize = 1 << 20 }; s.IOControl(-1744830452, new byte[4], null); s.Bind(new IPEndPoint(IPAddress.Loopback, port)); return s; }
            var front = Open(listen); var hostAt = new IPEndPoint(IPAddress.Loopback, host);
            var lines = new Dictionary<int, Socket>(); // client port -> the socket the host sees instead
            var wait = new PriorityQueue<(Socket by, byte[] data, IPEndPoint to), double>(); var rnd = new System.Random(1); var buf = new byte[65536];
            void Take(Socket from, Func<int, (Socket, IPEndPoint)> route)
            {
                while (from.Available > 0)
                {
                    EndPoint ep = new IPEndPoint(IPAddress.Any, 0); int n = from.ReceiveFrom(buf, ref ep); var (by, to) = route(((IPEndPoint)ep).Port);
                    if (rnd.Next(100) >= lossPercent) wait.Enqueue((by, buf.AsSpan(0, n).ToArray(), to), NowMs() + roundTrip / 2.0 + rnd.NextDouble() * jitter);
                }
            }
            new Thread(() =>
            {
                while (true)
                {
                    try
                    {
                        Take(front, p => { Socket? s; if (!lines.TryGetValue(p, out s)) lines[p] = s = Open(0); return (s, hostAt); });
                        foreach (var l in lines) Take(l.Value, _ => (front, new IPEndPoint(IPAddress.Loopback, l.Key)));
                        while (wait.TryPeek(out var x, out double due) && due <= NowMs()) { wait.Dequeue(); x.by.SendTo(x.data, x.to); }
                    }
                    catch (SocketException) { }
                    Thread.Sleep(1);
                }
            }) { IsBackground = true }.Start();
        }

        static object GtState()
        {
            bool menu = InMainMenu();
            var p = Player.Instance; var sd = SessionData.Instance;
            var proc = System.Diagnostics.Process.GetCurrentProcess();
            return Obj(
                "menu", menu, "version", Plugin.ModVersion, "mode", RtMode.ToString(), "pid", MyPid, "started", Started,
                "peers", manager != null ? manager.ConnectedPeersCount : 0, "helloOk", helloOkFlag, "xfer", xferMode ? xferText : "", "notice", MenuAuto.Notice,
                "play", sd != null && sd.play, "time", sd != null ? sd.gameTime : 0f, "rain", sd != null ? sd.desiredRain : 0f,
                "pos", !menu && p != null ? Arr(p.transform.position) : null,
                "players", players.Select(r => Obj("pid", r.pid, "nick", r.nick, "avatar", r.avatar != null && r.avatar.activeInHierarchy, "pos", Arr(r.targetPos), "shown", r.avatar != null ? Arr(r.avatar.transform.position) : null)).ToArray(),
                "chatOpen", chatOpen, "fps", GameTestAgent.Fps, "memMb", proc.WorkingSet64 / 1048576, "swallowed", Err.Summary(),
                "width", Screen.width, "height", Screen.height);
        }

        static object? GtTeleport(Vector3 to)
        {
            NewNode? best = null; float bd = float.MaxValue;
            foreach (var kv in PathFinder.Instance.nodeMap)
            {
                var n = kv.Value; if (n == null || n.room == null || n.floorType == NewNode.FloorTileType.none) continue;
                float d = (n.position - to).sqrMagnitude; if (d < bd) { bd = d; best = n; }
            }
            if (best == null) throw new Exception("no node near " + to);
            Player.Instance.Teleport(best, null, true, false, true);
            return Arr(best.position);
        }

        static object GtDoor(int key, NewDoor d) { return Obj("key", key, "ajar", d.ajar, "locked", d.isLocked, "jammed", d.isJammed, "pos", Arr(d.transform.position)); }

        static object GtDoors(int n)
        {
            Vector3 p = Player.Instance.transform.position; var l = new List<KeyValuePair<int, NewDoor>>();
            foreach (var kv in CityData.Instance.doorDictionary) if (kv.Value != null) l.Add(new KeyValuePair<int, NewDoor>(kv.Key, kv.Value));
            return l.OrderBy(x => (x.Value.transform.position - p).sqrMagnitude).Take(n).Select(x => GtDoor(x.Key, x.Value)).ToArray();
        }

        static object GtItem(Interactable it)
        {
            GameObject? go = it.spawnedObject; if (go == null && it.controller != null) go = it.controller.gameObject;
            return Obj("id", it.id, "gid", GidOf(it), "preset", PresetNameOf(it), "pos", Arr(it.wPos), "spawned", go != null, "visible", go != null && go.activeInHierarchy, "held", it.inInventory != null);
        }

        // Testing there must not set off an alarm.
        static bool GtAllowed(Interactable it) { int esc; return it.node != null && it.node.room != null && !Player.Instance.IsTrespassing(it.node.room, out esc, true); }

        static object GtItems(int n)
        {
            Vector3 p = Player.Instance.transform.position; var l = new List<Interactable>();
            foreach (var it in CityData.Instance.interactableDirectory)
                if (it != null && it.preset != null && it.preset.isInventoryItem && it.inInventory == null && it.controller != null && GtAllowed(it)) l.Add(it);
            return l.OrderBy(x => (x.wPos - p).sqrMagnitude).Take(n).Select(GtItem).ToArray();
        }

        static bool GtDrop(int id)
        {
            var fp = FirstPersonItemController.Instance;
            foreach (var s in fp.slots)
            {
                var it = s.GetInteractable();
                if (it == null || it.id != id) continue;
                fp.EmptySlot(s, false, false, false, false);
                return true;
            }
            return false;
        }

        static object GtNpcs()
        {
            var d = new Dictionary<string, object?>();
            foreach (var c in CityData.Instance.citizenDirectory)
                if (c != null && !IsPuppetCit(c)) d[c.humanID.ToString()] = Arr(c.transform.position);
            return d;
        }

        // feeds this client a chat packet relayed from another player, as if it came from the host
        static object GtReceive(byte fromPid, string text)
        {
            var w = new LiteNetLib.Utils.NetDataWriter(); w.Put(MsgRelay); w.Put(fromPid); w.Put(MsgChat); w.Put(text);
            var r = (LiteNetLib.NetPacketReader)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(LiteNetLib.NetPacketReader)); r.SetSource(w.CopyData());
            var mode = RtMode; int pid = MyPid;
            RtMode = NetMode.Client; MyPid = 1;
            try { OnReceive(null, r); }
            finally { players.RemoveAll(x => x.pid == fromPid); RtMode = mode; MyPid = pid; }
            var l = chatLines[chatLines.Count - 1];
            return new[] { l.who, l.text };
        }

        // Type.member.member[3].Method() - reads any static or instance member of the mod or the game
        const BindingFlags GtAny = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy;

        static Type GtType(string n)
        {
            return typeof(Net).Assembly.GetType("SodCoop." + n) ?? typeof(Player).Assembly.GetType(n)
                ?? AppDomain.CurrentDomain.GetAssemblies().Select(x => x.GetType("UnityEngine." + n)).FirstOrDefault(t => t != null)
                ?? throw new Exception("no type " + n);
        }

        static object? GtEval(string path)
        {
            var parts = path.Split('.');
            Type? t = GtType(parts[0]); object? o = null;
            foreach (var part in parts.Skip(1))
            {
                string name = part; string? idx = null;
                int b = part.IndexOf('['); if (b >= 0) { name = part.Substring(0, b); idx = part.Substring(b + 1).TrimEnd(']'); }
                if (name.EndsWith("()")) o = (t!.GetMethod(name[..^2], GtAny, null, Type.EmptyTypes, null) ?? throw new Exception("no method " + name)).Invoke(o, null);
                else
                {
                    var pi = t!.GetProperty(name, GtAny); var fi = pi == null ? t.GetField(name, GtAny) : null;
                    if (pi == null && fi == null) throw new Exception("no member " + name + " in " + t.Name);
                    o = pi != null ? pi.GetValue(o) : fi!.GetValue(o);
                }
                if (idx != null && o != null) { var ip = o.GetType().GetProperty("Item")!; o = ip.GetValue(o, new[] { Convert.ChangeType(idx, ip.GetIndexParameters()[0].ParameterType) }); }
                if (o == null) return null;
                t = o.GetType();
            }
            return o;
        }

        static void GtSet(string path, string val)
        {
            int cut = path.LastIndexOf('.'); string head = path.Substring(0, cut), name = path.Substring(cut + 1);
            object? o = head.Contains('.') ? GtEval(head) : null;
            Type t = o != null ? o.GetType() : GtType(head);
            var pi = t.GetProperty(name, GtAny); var fi = pi == null ? t.GetField(name, GtAny) : null;
            if (pi == null && fi == null) throw new Exception("no member " + name + " in " + t.Name);
            var vt = pi != null ? pi.PropertyType : fi!.FieldType;
            object v = vt.IsEnum ? Enum.Parse(vt, val, true) : Convert.ChangeType(val, vt, CultureInfo.InvariantCulture);
            if (pi != null) pi.SetValue(o, v); else fi!.SetValue(o, v);
        }

        static object? GtShow(object? o)
        {
            if (o == null || o is string || o.GetType().IsPrimitive) return o;
            if (o is Vector3 v) return Arr(v);
            if (o is IEnumerable e) return e.Cast<object?>().Take(50).Select(x => x?.ToString()).ToArray();
            var cnt = o.GetType().GetProperty("Count");
            return o + (cnt != null ? " Count=" + cnt.GetValue(o) : "");
        }
    }
}
