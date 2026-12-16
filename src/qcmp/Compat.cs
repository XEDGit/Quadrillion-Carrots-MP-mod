using System.Runtime.InteropServices;

namespace Qcmp;

/// <summary>
/// After a game update: QCMP_COMPAT=&lt;file&gt; names the game classes the mod uses (one "image|Namespace.Class" or
/// "image|Namespace.Class/Nested" per line); their current fields and methods go to &lt;file&gt;.out, to compare with
/// what the mod expects (harness/compat.py).
/// </summary>
internal static unsafe class Compat
{
    private static string Str(nint p) => Marshal.PtrToStringUTF8(p) ?? "?";

    public static void Run()
    {
        var file = Environment.GetEnvironmentVariable("QCMP_COMPAT");
        if (string.IsNullOrEmpty(file)) return;
        try
        {
            using var w = new StreamWriter(file + ".out");
            foreach (var line in File.ReadAllLines(file))
            {
                if (line.Trim().Length == 0) continue;
                try { Describe(w, line.Trim()); }
                catch (InvalidOperationException e) { w.WriteLine($"class {line.Trim()}\n  MISSING {e.Message}"); }
            }
            Log.Info($"compat: wrote {file}.out");
        }
        catch (Exception e) { Log.Error("compat", e); }
    }

    private static void Describe(StreamWriter w, string spec)
    {
        var typeName = (delegate* unmanaged<nint, nint>)Il2Cpp.Export("il2cpp_type_get_name");
        var getFields = (delegate* unmanaged<nint, nint*, nint>)Il2Cpp.Export("il2cpp_class_get_fields");
        var fieldName = (delegate* unmanaged<nint, nint>)Il2Cpp.Export("il2cpp_field_get_name");
        var fieldType = (delegate* unmanaged<nint, nint>)Il2Cpp.Export("il2cpp_field_get_type");
        var getMethods = (delegate* unmanaged<nint, nint*, nint>)Il2Cpp.Export("il2cpp_class_get_methods");
        var methodName = (delegate* unmanaged<nint, nint>)Il2Cpp.Export("il2cpp_method_get_name");
        var paramCount = (delegate* unmanaged<nint, uint>)Il2Cpp.Export("il2cpp_method_get_param_count");
        var param = (delegate* unmanaged<nint, uint, nint>)Il2Cpp.Export("il2cpp_method_get_param");
        var returns = (delegate* unmanaged<nint, nint>)Il2Cpp.Export("il2cpp_method_get_return_type");
        var parent = (delegate* unmanaged<nint, nint>)Il2Cpp.Export("il2cpp_class_get_parent");

        var bar = spec.IndexOf('|');
        var names = spec[(bar + 1)..].Split('/');
        var klass = Il2Cpp.ClassByFullName(names[0], spec[..bar]);
        foreach (var n in names.Skip(1)) klass = Il2Cpp.Nested(klass, n);
        var up = parent(klass);
        w.WriteLine($"class {spec} : {(up == 0 ? "" : Il2Cpp.ClassName(up))}");
        nint iter = 0, f, m;
        while ((f = getFields(klass, &iter)) != 0) w.WriteLine($"  field {Str(typeName(fieldType(f)))} {Str(fieldName(f))}");
        iter = 0;
        while ((m = getMethods(klass, &iter)) != 0)
        {
            var args = new string[paramCount(m)];
            for (uint i = 0; i < args.Length; i++) args[i] = Str(typeName(param(m, i)));
            w.WriteLine($"  method {Str(typeName(returns(m)))} {Str(methodName(m))}({string.Join(", ", args)})");
        }
    }
}
