// Puts changed code of the mod into a running game (gt.py swap, gt.py try, test --running): methods whose code differs from the mod
// the game was started with are redirected to the new build. All data stays in the old mod: wherever the new code uses a class, field
// or method the old one has too, it is made to use the old one. Values that new code gives to existing fields at the start do not count.
#nullable disable
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.RuntimeDetour;

[assembly: System.Runtime.CompilerServices.IgnoresAccessChecksTo("SODCoop")]
namespace System.Runtime.CompilerServices { [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)] sealed class IgnoresAccessChecksToAttribute : Attribute { public IgnoresAccessChecksToAttribute(string name) { } } } // .NET looks for it by name

namespace SodCoop
{
    sealed class Swap
    {
        static readonly List<Detour> active = new List<Detour>();
        static readonly List<HarmonyLib.Harmony> patched = new List<HarmonyLib.Harmony>();
        static int count;

        readonly Dictionary<string, TypeDefinition> old;
        readonly ModuleDefinition mod; readonly AssemblyNameReference oldName;
        readonly List<string> restart = new List<string>();

        Swap(ModuleDefinition was, ModuleDefinition now)
        {
            old = was.GetTypes().ToDictionary(t => t.FullName); mod = now;
            oldName = new AssemblyNameReference(was.Assembly.Name.Name, was.Assembly.Name.Version); mod.AssemblyReferences.Add(oldName);
        }

        /// <summary>Returns the names of the methods that run the new code now.</summary>
        internal static string[] Apply(string dll)
        {
            var mine = typeof(Net).Assembly;
            var find = new DefaultAssemblyResolver(); foreach (var d in AppDomain.CurrentDomain.GetAssemblies().Where(a => !a.IsDynamic && a.Location != "").Select(a => Path.GetDirectoryName(a.Location)).Distinct()) find.AddSearchDirectory(d);
            var how = new ReaderParameters { AssemblyResolver = find, InMemory = true };
            using var was = ModuleDefinition.ReadModule(mine.Location, how); using var now = ModuleDefinition.ReadModule(dll, how);
            var s = new Swap(was, now);
            var changed = s.Changed(); // before anything is rewritten
            if (s.restart.Count > 0) throw new Exception("needs a restart of the game: " + string.Join(", ", s.restart));
            s.Rewrite();
            now.Assembly.Name.Name = oldNameOf(mine) + "_swap" + ++count; now.Mvid = Guid.NewGuid();
            var image = new MemoryStream(); now.Write(image); image.Position = 0;
            var ids = new Dictionary<string, int>(); using (var again = ModuleDefinition.ReadModule(new MemoryStream(image.ToArray()), how)) foreach (var t in again.GetTypes()) foreach (var m in t.Methods) ids[m.FullName] = m.MetadataToken.ToInt32();
            var code = AssemblyLoadContext.GetLoadContext(mine).LoadFromStream(image);

            foreach (var d in active) d.Dispose(); active.Clear();
            foreach (var h in patched) h.UnpatchSelf(); patched.Clear();
            foreach (var (o, n) in changed) active.Add(new Detour(mine.ManifestModule.ResolveMethod(o), code.ManifestModule.ResolveMethod(ids[n])));
            foreach (var t in code.GetTypes()) if (!s.old.ContainsKey(t.FullName.Replace('+', '/')) && t.GetCustomAttributes().Any(a => a.GetType().Name == "HarmonyPatch")) patched.Add(HarmonyLib.Harmony.CreateAndPatchAll(t));
            return changed.Select(c => c.Item2.Substring(c.Item2.IndexOf(' ') + 1)).ToArray();
            static string oldNameOf(Assembly a) { return a.GetName().Name; }
        }

        static bool Made(string name) { return name.Contains('<'); } // by the compiler: lambdas, iterators. They are numbered, so the same name may be something else
        TypeDefinition Old(TypeDefinition t) { TypeDefinition o; return !Made(t.FullName) && old.TryGetValue(t.FullName, out o) ? o : null; }
        MethodDefinition Old(MethodDefinition m) { return Made(m.Name) ? null : Old(m.DeclaringType)?.Methods.FirstOrDefault(x => x.FullName == m.FullName); }
        FieldDefinition Old(FieldDefinition f) { return Old(f.DeclaringType)?.Fields.FirstOrDefault(x => x.FullName == f.FullName); }

        // ---------------------------------------------------------------- what is different

        List<(int, string)> Changed()
        {
            var l = new List<(int, string)>();
            foreach (var t in mod.GetTypes())
            {
                var o = Old(t); if (o == null || t.IsEnum) continue;
                foreach (var f in t.Fields) if (!f.IsStatic && Old(f) == null && !Made(f.DeclaringType.FullName)) restart.Add("new field " + f.DeclaringType.Name + "." + f.Name);
                foreach (var m in t.Methods)
                {
                    var om = Old(m); if (om == null) { if (m.IsVirtual && !Made(m.Name)) restart.Add("new virtual method " + t.Name + "." + m.Name); continue; }
                    if (!m.HasBody || m.IsConstructor && m.IsStatic || Text(m, new HashSet<string>()) == Text(om, new HashSet<string>())) continue;
                    if (m.HasGenericParameters || t.HasGenericParameters) restart.Add("generic method " + t.Name + "." + m.Name + " changed");
                    else l.Add((om.MetadataToken.ToInt32(), m.FullName));
                }
            }
            return l;
        }

        /// <summary>The code of a method, with that of the lambdas and iterators in it and without the numbers the compiler gives them.</summary>
        static string Text(MethodDefinition m, HashSet<string> done)
        {
            var s = new StringBuilder(); if (!m.HasBody || !done.Add(m.FullName)) return "";
            var at = new Dictionary<Instruction, int>(); foreach (var i in m.Body.Instructions) at[i] = at.Count;
            string Plain(string n) { return System.Text.RegularExpressions.Regex.Replace(n, @"(?<=[>_|]|DisplayClass)\d+", "#"); }
            foreach (var h in m.Body.ExceptionHandlers) s.Append($"{h.HandlerType} {h.CatchType} {at[h.TryStart]} {at[h.HandlerStart]};");
            foreach (var i in m.Body.Instructions)
            {
                s.Append(i.OpCode.Code).Append(' ');
                switch (i.Operand)
                {
                    case Instruction to: s.Append(at[to]); break;
                    case Instruction[] to: foreach (var x in to) s.Append(at[x]).Append(','); break;
                    case VariableDefinition v: s.Append(v.Index); break;
                    case ParameterDefinition p: s.Append(p.Index); break;
                    case IFormattable n: s.Append(n.ToString(null, System.Globalization.CultureInfo.InvariantCulture)); break;
                    case MemberReference r:
                        if (!Made(r.FullName)) { s.Append(r.FullName); break; }
                        s.Append(Plain(r.FullName));
                        var d = (r as MethodSpecification)?.ElementMethod ?? r;
                        if (d is MethodDefinition md && (Made(md.Name) || Made(md.DeclaringType.FullName))) { s.Append('{').Append(Text(md, done)); if (md.IsConstructor) foreach (var x in md.DeclaringType.Methods) if (x.Name == "MoveNext") s.Append(Text(x, done)); s.Append('}'); }
                        break;
                    default: s.Append(i.Operand); break;
                }
                s.Append('\n');
            }
            return s.ToString();
        }

        // ---------------------------------------------------------------- make the new code use the old data

        TypeReference T(TypeReference t)
        {
            switch (t)
            {
                case null: case GenericParameter _: return t;
                case TypeDefinition d:
                    if (Old(d) == null) return d;
                    var r = new TypeReference(d.Namespace, d.Name, mod, oldName, d.IsValueType) { DeclaringType = d.DeclaringType != null ? T(d.DeclaringType) : null };
                    foreach (var p in d.GenericParameters) r.GenericParameters.Add(new GenericParameter(p.Name, r));
                    return r;
                case GenericInstanceType g: var n = new GenericInstanceType(T(g.ElementType)); foreach (var a in g.GenericArguments) n.GenericArguments.Add(T(a)); return n;
                case ArrayType a: return a.IsVector ? new ArrayType(T(a.ElementType)) : new ArrayType(T(a.ElementType), a.Rank);
                case ByReferenceType b: return new ByReferenceType(T(b.ElementType));
                case PointerType p: return new PointerType(T(p.ElementType));
                case PinnedType p: return new PinnedType(T(p.ElementType));
                case RequiredModifierType m: return new RequiredModifierType(T(m.ModifierType), T(m.ElementType));
                default: return t;
            }
        }

        FieldReference F(FieldReference f)
        {
            if (f is FieldDefinition d) return Old(d) == null ? d : new FieldReference(d.Name, T(d.FieldType), T(d.DeclaringType));
            return f.DeclaringType is GenericInstanceType ? new FieldReference(f.Name, T(f.FieldType), T(f.DeclaringType)) : f;
        }

        MethodReference M(MethodReference m)
        {
            if (m is GenericInstanceMethod g) { var n = new GenericInstanceMethod(M(g.ElementMethod)); foreach (var a in g.GenericArguments) n.GenericArguments.Add(T(a)); return n; }
            if (m is MethodDefinition d ? Old(d) == null : !(m.DeclaringType is TypeSpecification)) return m;
            var r = new MethodReference(m.Name, m.ReturnType, T(m.DeclaringType)) { HasThis = m.HasThis, ExplicitThis = m.ExplicitThis, CallingConvention = m.CallingConvention };
            foreach (var p in m.GenericParameters) r.GenericParameters.Add(new GenericParameter(p.Name, r));
            r.ReturnType = T(m.ReturnType); foreach (var p in m.Parameters) r.Parameters.Add(new ParameterDefinition(T(p.ParameterType)));
            return r;
        }

        void Rewrite()
        {
            var work = new List<Action>(); // first find out everything, then change it: the search goes by names and types
            foreach (var t in mod.GetTypes())
            {
                foreach (var x in t.Interfaces) { var y = T(x.InterfaceType); work.Add(() => x.InterfaceType = y); }
                foreach (var f in t.Fields) { var y = T(f.FieldType); work.Add(() => f.FieldType = y); }
                foreach (var m in t.Methods)
                {
                    var ret = T(m.ReturnType); work.Add(() => m.ReturnType = ret);
                    foreach (var p in m.Parameters) { var y = T(p.ParameterType); work.Add(() => p.ParameterType = y); }
                    for (int i = 0; i < m.Overrides.Count; i++) { int k = i; var y = M(m.Overrides[i]); work.Add(() => m.Overrides[k] = y); }
                    if (!m.HasBody) continue;
                    foreach (var v in m.Body.Variables) { var y = T(v.VariableType); work.Add(() => v.VariableType = y); }
                    foreach (var h in m.Body.ExceptionHandlers) { var y = T(h.CatchType); work.Add(() => h.CatchType = y); }
                    bool starting = m.IsConstructor && m.IsStatic && !Made(t.FullName); // gives the fields their first values: must not touch the old ones, which are in use
                    foreach (var i in m.Body.Instructions)
                    {
                        object y = i.Operand switch { FieldReference f => starting && f.DeclaringType == t ? f : F(f), MethodReference x => M(x), TypeReference x => T(x), _ => i.Operand };
                        if (!ReferenceEquals(y, i.Operand)) work.Add(() => i.Operand = y);
                    }
                }
            }
            foreach (var w in work) w();
        }
    }
}
