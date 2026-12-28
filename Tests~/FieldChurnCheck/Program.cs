using dnlib.DotNet;
using Obfuz.ObfusPasses.SymbolObfus;
using Obfuz.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

class ScriptAndSerializablePolicy : IObfuscationPolicy
{
    public bool NeedRename(TypeDef t)
    {
        if (t.IsSerializable) return false;
        return !MetaUtil.IsScriptType(t);
    }
    public bool NeedRename(MethodDef m) => true;
    public bool NeedRename(FieldDef f) => true;
    public bool NeedRename(PropertyDef p) => true;
    public bool NeedRename(EventDef e) => true;
}

static class Program
{
    static int failures;
    static void Check(bool ok, string what)
    {
        if (!ok) { Console.WriteLine("FAIL  " + what); failures++; }
    }

    static bool Locked(FieldDef f)
    {
        if (f.IsStatic || f.IsLiteral || f.IsNotSerialized || f.IsInitOnly) return false;
        if (f.IsPublic) return true;
        return f.CustomAttributes.Any(c => c.TypeFullName == "UnityEngine.SerializeField"
            || c.TypeFullName == "UnityEngine.SerializeReference");
    }

    static TypeDef Base(TypeDef t)
    {
        try { return t.BaseType?.ResolveTypeDef(); } catch { return null; }
    }

    static bool IsScript(TypeDef t)
    {
        for (var b = Base(t); b != null; b = Base(b))
        {
            if ((b.Name == "MonoBehaviour" || b.Name == "ScriptableObject") && b.Namespace == "UnityEngine")
                return true;
        }
        return false;
    }

    static bool HardPinned(TypeDef t)
        => t.IsEnum || t.IsValueType || t.IsSequentialLayout || t.IsExplicitLayout || t.Fields.Any(f => f.FieldOffset != null);

    static HashSet<TypeDef> SerBases(ModuleDefMD mod)
    {
        var s = new HashSet<TypeDef>();
        foreach (var t in mod.GetTypes())
        {
            if (!t.IsSerializable) continue;
            for (var b = Base(t); b != null && s.Add(b); b = Base(b)) { }
        }
        return s;
    }

    static bool ChurnTarget(TypeDef t, HashSet<TypeDef> serBases)
    {
        if (t.IsGlobalModuleType || t.IsInterface) return false;
        if (HardPinned(t)) return false;
        if (t.IsSerializable || IsScript(t)) return true;
        return serBases.Contains(t);
    }

    static int SigBytes(TypeSig sig)
    {
        sig = sig.RemovePinnedAndModifiers();
        switch (sig.ElementType)
        {
            case ElementType.Boolean:
            case ElementType.I1:
            case ElementType.U1: return 1;
            case ElementType.I2:
            case ElementType.U2:
            case ElementType.Char: return 2;
            case ElementType.I4:
            case ElementType.U4:
            case ElementType.R4: return 4;
            case ElementType.I8:
            case ElementType.U8:
            case ElementType.R8: return 8;
            case ElementType.ValueType:
                if (sig.TypeName == "Vector2") return 8;
                if (sig.TypeName == "Vector3") return 12;
                return 8;
            default: return 8;
        }
    }

    static ModuleContext MakeContext(string dllDir, string[] unityDirs)
    {
        var ctx = ModuleDef.CreateModuleContext();
        var res = (AssemblyResolver)ctx.AssemblyResolver;
        res.EnableTypeDefCache = true;
        res.DefaultModuleContext = ctx;
        res.PreSearchPaths.Add(dllDir);
        foreach (var d in unityDirs) res.PreSearchPaths.Add(d);
        res.PreSearchPaths.Add(Path.GetDirectoryName(typeof(object).Assembly.Location));
        return ctx;
    }

    static Dictionary<string, List<(string name, string type, bool locked)>> SnapshotFields(ModuleDefMD mod, HashSet<string> targets)
    {
        var d = new Dictionary<string, List<(string, string, bool)>>();
        foreach (var t in mod.GetTypes())
        {
            if (!targets.Contains(t.FullName)) continue;
            d[t.FullName] = t.Fields.Select(f => (f.Name.String, f.FieldSig?.Type?.TypeName ?? "?", Locked(f))).ToList();
        }
        return d;
    }

    static void PrintOrder(string title, List<(string name, string type, bool locked)> fields)
    {
        Console.WriteLine($"  {title} ({fields.Count} fields, first 40):");
        foreach (var f in fields.Take(40))
            Console.WriteLine($"    {(f.locked ? "L" : " ")} {f.type,-16} {f.name}");
    }

    static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.WriteLine("usage: fieldchurncheck <Assembly-CSharp.dll copy> <UnityManagedDir> [extraDir...]");
            return 2;
        }
        string dll = args[0];
        var unityDirs = args.Skip(1).ToArray();
        string dllDir = Path.GetDirectoryName(Path.GetFullPath(dll));

        var before = ModuleDefMD.Load(dll, MakeContext(dllDir, unityDirs));
        var serBasesBefore = SerBases(before);
        var targets = before.GetTypes().Where(t => ChurnTarget(t, serBasesBefore)).Select(t => t.FullName).ToList();
        var targetSet = new HashSet<string>(targets);
        var beforeFields = SnapshotFields(before, targetSet);

        int lockedTotal = beforeFields.Values.Sum(l => l.Count(f => f.locked));
        int movableTotal = beforeFields.Values.Sum(l => l.Count(f => !f.locked));

        var work = ModuleDefMD.Load(dll, MakeContext(dllDir, unityDirs));
        new MemberReorder(0x5f3759df, new ScriptAndSerializablePolicy(), true, 2, 10).Process(new List<ModuleDef> { work });

        int junkTotal = 0;
        var perTypeJunkBytes = new List<(string name, int junk, int bytes)>();
        foreach (var full in targets)
        {
            var bf = beforeFields[full];
            var origNames = new HashSet<string>(bf.Select(x => x.name));
            var lockedBefore = bf.Where(x => x.locked).Select(x => x.name).ToList();

            var wt = work.Find(full, false);
            var afterFieldDefs = wt.Fields.ToList();
            var lockedAfter = afterFieldDefs.Where(Locked).Select(f => f.Name.String).ToList();
            Check(lockedBefore.SequenceEqual(lockedAfter), "locked order preserved: " + full);

            var afterNames = afterFieldDefs.Select(f => f.Name.String).ToList();
            Check(origNames.All(n => afterNames.Count(x => x == n) == 1), "all original fields survive: " + full);

            var junk = afterFieldDefs.Where(f => !origNames.Contains(f.Name.String)).ToList();
            junkTotal += junk.Count;
            int bytes = junk.Sum(f => SigBytes(f.FieldSig.Type));
            perTypeJunkBytes.Add((full, junk.Count, bytes));
        }

        Console.WriteLine("=== Field churn on real Assembly-CSharp.dll ===");
        Console.WriteLine($"script/serializable churn-target types : {targets.Count}");
        Console.WriteLine($"locked (serialized) fields across them : {lockedTotal}");
        Console.WriteLine($"movable (non-locked) fields           : {movableTotal}");
        Console.WriteLine($"junk fields injected                  : {junkTotal}");
        Console.WriteLine();
        Console.WriteLine("largest types by estimated junk bytes added per instance:");
        foreach (var e in perTypeJunkBytes.OrderByDescending(x => x.bytes).Take(15))
            Console.WriteLine($"    {e.bytes,6} B  ({e.junk} junk)  {e.name}");
        Console.WriteLine();

        foreach (var anchor in new[] { "Player", "WorldController" })
        {
            var bt = before.GetTypes().FirstOrDefault(t => t.Name == anchor);
            if (bt == null) { Console.WriteLine($"[anchor {anchor} not found]"); continue; }
            Console.WriteLine($"--- {bt.FullName} ---");
            PrintOrder("BEFORE", beforeFields.TryGetValue(bt.FullName, out var bl) ? bl
                : bt.Fields.Select(f => (f.Name.String, f.FieldSig?.Type?.TypeName ?? "?", Locked(f))).ToList());
            var wt = work.Find(bt.FullName, false);
            PrintOrder("AFTER ", wt.Fields.Select(f => (f.Name.String, f.FieldSig?.Type?.TypeName ?? "?", Locked(f))).ToList());
            var origNames = new HashSet<string>(before.Find(bt.FullName, false).Fields.Select(f => f.Name.String));
            var aJunk = wt.Fields.Where(f => !origNames.Contains(f.Name.String)).ToList();
            Console.WriteLine($"  junk added: {aJunk.Count} fields, ~{aJunk.Sum(f => SigBytes(f.FieldSig.Type))} bytes/instance");
            Console.WriteLine();
        }

        Console.WriteLine(failures == 0
            ? "PASS  every churn-target type kept its serialized-field order and all original fields"
            : failures + " FAILURE(S)");
        return failures == 0 ? 0 : 1;
    }
}
