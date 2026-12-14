// Runs the mod without the game: Sim <folder with the mod> <interop folder of the game> <folder for the stand-ins> <folder of this player>
// Whenever the mod asks for one of the game's libraries it gets a stand-in with the same classes and methods, in which every
// method only asks SodCoop.Fake (GameTest/Fake.cs) what to do. The game's own files are read and never run.
using System.Reflection;
using System.Runtime.Loader;
using Mono.Cecil;
using Mono.Cecil.Cil;

string mod = args[0], interop = args[1], made = args[2];
Directory.CreateDirectory(made);
var find = new DefaultAssemblyResolver(); find.AddSearchDirectory(interop); find.AddSearchDirectory(mod); find.AddSearchDirectory(Path.GetDirectoryName(typeof(object).Assembly.Location));
AssemblyLoadContext.Default.Resolving += (ctx, name) =>
{
    string real = Path.Combine(interop, name.Name + ".dll"), dll = Path.Combine(mod, name.Name + ".dll");
    bool runtime = name.Name == "Il2CppInterop.Runtime";
    if (runtime) real = dll;
    else if (!File.Exists(real)) return File.Exists(dll) ? ctx.LoadFromAssemblyPath(dll) : null;
    string to = Path.Combine(made, name.Name + ".dll");
    var newest = new[] { real, typeof(StandIn).Assembly.Location }.Max(File.GetLastWriteTimeUtc);
    if (!File.Exists(to) || File.GetLastWriteTimeUtc(to) < newest)
    {
        string part = to + "." + Environment.ProcessId;
        using (var a = AssemblyDefinition.ReadAssembly(real, new ReaderParameters { AssemblyResolver = find })) { if (runtime) StandIn.Runtime(a.MainModule); else StandIn.Make(a.MainModule); a.Write(part); }
        try { File.Move(part, to, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { File.Delete(part); } // another player made the same one meanwhile
    }
    return ctx.LoadFromAssemblyPath(to);
};
var entry = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(mod, "SODCoop.dll")).GetType("SodCoop.Fake", true)!.GetMethod("Run", BindingFlags.Static | BindingFlags.NonPublic)!;
entry.Invoke(null, new object[] { args[3] });

static class StandIn
{
    static bool Ref(TypeReference t, out TypeReference of)
    {
        if (t is RequiredModifierType m) t = m.ElementType;
        of = t is ByReferenceType b ? b.ElementType : t;
        return t is ByReferenceType;
    }

    /// <summary>The classes of the interop library that talk to the game's memory: here its objects are plain .NET objects.</summary>
    public static void Runtime(ModuleDefinition mod)
    {
        var t = mod.GetType("Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase");
        foreach (var m in t.Methods)
        {
            if (!m.HasBody || m.IsConstructor && m.IsStatic) continue;
            var il = Clear(m);
            if (m.Name is "Cast" or "TryCast") { il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Isinst, m.GenericParameters[0]); il.Emit(OpCodes.Unbox_Any, m.GenericParameters[0]); }
            else if (m.Name == "get_Pointer")
            {
                var address = new MethodReference("Address", mod.TypeSystem.IntPtr, Fake(mod)); address.Parameters.Add(new ParameterDefinition(mod.TypeSystem.Object));
                il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Call, address);
            }
            else if (m.Name is ".ctor" or "Finalize") { }
            else if (m.ReturnType.FullName != "System.Void") { var v = new VariableDefinition(m.ReturnType); m.Body.Variables.Add(v); il.Emit(OpCodes.Ldloca, v); il.Emit(OpCodes.Initobj, m.ReturnType); il.Emit(OpCodes.Ldloc, v); }
            il.Emit(OpCodes.Ret);
        }
        var length = mod.GetType("Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppArrayBase`1").Methods.First(m => m.Name == "get_Length");
        var none = Clear(length); none.Emit(OpCodes.Ldc_I4_0); none.Emit(OpCodes.Ret); // ponytail: the game's arrays are always empty; give them a real one behind when a test needs it
    }

    static TypeReference Fake(ModuleDefinition mod)
    {
        var sod = new AssemblyNameReference("SODCoop", new Version(1, 0, 0, 0)); mod.AssemblyReferences.Add(sod);
        return new TypeReference("SodCoop", "Fake", mod, sod);
    }

    static ILProcessor Clear(MethodDefinition m) { m.Body = new Mono.Cecil.Cil.MethodBody(m) { InitLocals = true }; return m.Body.GetILProcessor(); }

    public static void Make(ModuleDefinition mod)
    {
        var fake = Fake(mod); var obj = mod.TypeSystem.Object; var objs = new ArrayType(obj);
        MethodReference Helper(string name, bool generic, params TypeReference[] ps)
        {
            var r = new MethodReference(name, mod.TypeSystem.Void, fake);
            if (generic) { var g = new GenericParameter("T", r); r.GenericParameters.Add(g); r.ReturnType = g; }
            foreach (var p in ps) r.Parameters.Add(new ParameterDefinition(p));
            return r;
        }
        var call = Helper("Call", false, mod.TypeSystem.String, obj, objs); var get = Helper("Get", true, mod.TypeSystem.String, obj, objs); var arg = Helper("Arg", true, objs, mod.TypeSystem.Int32);
        MethodReference Of(MethodReference m, TypeReference t) { var g = new GenericInstanceMethod(m); g.GenericArguments.Add(t); return g; }

        foreach (var t in mod.GetTypes())
        {
            if (t.IsEnum || t.IsInterface) continue;
            TypeReference self = t;
            if (t.HasGenericParameters) { var g = new GenericInstanceType(t); foreach (var p in t.GenericParameters) g.GenericArguments.Add(p); self = g; }
            foreach (var m in t.Methods)
            {
                if (!m.HasBody) continue;
                m.ImplAttributes |= Mono.Cecil.MethodImplAttributes.NoInlining; // or patches on it would not run
                var il = Clear(m);
                if (m.IsConstructor && m.IsStatic) { il.Emit(OpCodes.Ret); continue; }
                if (m.ReturnType is ByReferenceType or PointerType) { il.Emit(OpCodes.Ldnull); il.Emit(OpCodes.Throw); continue; }
                if (m.IsConstructor && t.IsValueType)
                {
                    il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Initobj, self);
                    foreach (var p in m.Parameters)
                    {
                        var f = t.Fields.FirstOrDefault(x => !x.IsStatic && x.Name.Equals(p.Name, StringComparison.OrdinalIgnoreCase) && x.FieldType.FullName == p.ParameterType.FullName);
                        if (f == null) continue;
                        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg, p); il.Emit(OpCodes.Stfld, new FieldReference(f.Name, f.FieldType, self));
                    }
                    il.Emit(OpCodes.Ret); continue;
                }
                if (m.IsConstructor && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.IntPtr") { il.Emit(OpCodes.Ret); continue; }

                var a = new VariableDefinition(objs); m.Body.Variables.Add(a);
                il.Emit(OpCodes.Ldc_I4, m.Parameters.Count); il.Emit(OpCodes.Newarr, obj); il.Emit(OpCodes.Stloc, a);
                foreach (var p in m.Parameters)
                {
                    bool by = Ref(p.ParameterType, out var pt);
                    if (p.IsOut && by || pt is PointerType) continue;
                    il.Emit(OpCodes.Ldloc, a); il.Emit(OpCodes.Ldc_I4, p.Index); il.Emit(OpCodes.Ldarg, p);
                    if (by) il.Emit(OpCodes.Ldobj, pt);
                    il.Emit(OpCodes.Box, pt); il.Emit(OpCodes.Stelem_Ref);
                }
                il.Emit(OpCodes.Ldstr, t.FullName.Replace('/', '.') + "." + m.Name);
                if (m.IsStatic) il.Emit(OpCodes.Ldnull);
                else { il.Emit(OpCodes.Ldarg_0); if (t.IsValueType) { il.Emit(OpCodes.Ldobj, self); il.Emit(OpCodes.Box, self); } }
                il.Emit(OpCodes.Ldloc, a);
                il.Emit(OpCodes.Call, m.ReturnType.FullName == "System.Void" ? call : Of(get, m.ReturnType));
                foreach (var p in m.Parameters)
                {
                    if (!Ref(p.ParameterType, out var pt) || pt is PointerType) continue;
                    il.Emit(OpCodes.Ldarg, p); il.Emit(OpCodes.Ldloc, a); il.Emit(OpCodes.Ldc_I4, p.Index); il.Emit(OpCodes.Call, Of(arg, pt)); il.Emit(OpCodes.Stobj, pt);
                }
                il.Emit(OpCodes.Ret);
            }
        }
    }
}
