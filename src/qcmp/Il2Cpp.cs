using System.Runtime.InteropServices;
using System.Text;

namespace Qcmp;

/// <summary>Thin binding over the IL2CPP C API exported by GameAssembly.dll.</summary>
internal static unsafe class Il2Cpp
{
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? name);
    [DllImport("kernel32")] private static extern nint GetProcAddress(nint module, [MarshalAs(UnmanagedType.LPStr)] string name);

    public static nint Module;

    private static delegate* unmanaged<nint> _get_corlib;
    private static delegate* unmanaged<nint> _domain_get;
    private static delegate* unmanaged<nint, nint> _thread_attach;
    private static delegate* unmanaged<nint, nuint*, nint*> _domain_get_assemblies;
    private static delegate* unmanaged<nint, nint> _assembly_get_image;
    private static delegate* unmanaged<nint, nint> _image_get_name;
    private static delegate* unmanaged<nint, byte*, byte*, nint> _class_from_name;
    private static delegate* unmanaged<nint, byte*, int, nint> _class_get_method_from_name;
    private static delegate* unmanaged<nint, byte*, nint> _class_get_field_from_name;
    private static delegate* unmanaged<nint, nint> _class_get_type;
    private static delegate* unmanaged<nint, nint> _class_get_name;
    private static delegate* unmanaged<nint, nint> _type_get_object;
    private static delegate* unmanaged<nint, nuint> _field_get_offset;
    private static delegate* unmanaged<nint, void*, void> _field_static_get_value;
    private static delegate* unmanaged<nint, nint, void**, nint*, nint> _runtime_invoke;
    private static delegate* unmanaged<byte*, nint> _string_new;
    private static delegate* unmanaged<nint, void*> _object_unbox;
    private static delegate* unmanaged<nint, nint> _object_get_class;
    private static delegate* unmanaged<nint, byte, nint> _gchandle_new;
    private static delegate* unmanaged<nint, nint> _gchandle_get_target;
    private static delegate* unmanaged<nint, void> _gchandle_free;
    private static delegate* unmanaged<byte*, nint> _resolve_icall;
    private static delegate* unmanaged<nint, nint, nint> _value_box;

    private static readonly Dictionary<string, nint> Images = new();

    public static bool TryBind()
    {
        Module = GetModuleHandleW("GameAssembly.dll");
        if (Module == 0) return false;
        _get_corlib = (delegate* unmanaged<nint>)Proc("il2cpp_get_corlib");
        _domain_get = (delegate* unmanaged<nint>)Proc("il2cpp_domain_get");
        _thread_attach = (delegate* unmanaged<nint, nint>)Proc("il2cpp_thread_attach");
        _domain_get_assemblies = (delegate* unmanaged<nint, nuint*, nint*>)Proc("il2cpp_domain_get_assemblies");
        _assembly_get_image = (delegate* unmanaged<nint, nint>)Proc("il2cpp_assembly_get_image");
        _image_get_name = (delegate* unmanaged<nint, nint>)Proc("il2cpp_image_get_name");
        _class_from_name = (delegate* unmanaged<nint, byte*, byte*, nint>)Proc("il2cpp_class_from_name");
        _class_get_method_from_name = (delegate* unmanaged<nint, byte*, int, nint>)Proc("il2cpp_class_get_method_from_name");
        _class_get_field_from_name = (delegate* unmanaged<nint, byte*, nint>)Proc("il2cpp_class_get_field_from_name");
        _class_get_type = (delegate* unmanaged<nint, nint>)Proc("il2cpp_class_get_type");
        _class_get_name = (delegate* unmanaged<nint, nint>)Proc("il2cpp_class_get_name");
        _type_get_object = (delegate* unmanaged<nint, nint>)Proc("il2cpp_type_get_object");
        _field_get_offset = (delegate* unmanaged<nint, nuint>)Proc("il2cpp_field_get_offset");
        _field_static_get_value = (delegate* unmanaged<nint, void*, void>)Proc("il2cpp_field_static_get_value");
        _runtime_invoke = (delegate* unmanaged<nint, nint, void**, nint*, nint>)Proc("il2cpp_runtime_invoke");
        _string_new = (delegate* unmanaged<byte*, nint>)Proc("il2cpp_string_new");
        _object_unbox = (delegate* unmanaged<nint, void*>)Proc("il2cpp_object_unbox");
        _object_get_class = (delegate* unmanaged<nint, nint>)Proc("il2cpp_object_get_class");
        _gchandle_new = (delegate* unmanaged<nint, byte, nint>)Proc("il2cpp_gchandle_new");
        _gchandle_get_target = (delegate* unmanaged<nint, nint>)Proc("il2cpp_gchandle_get_target");
        _gchandle_free = (delegate* unmanaged<nint, void>)Proc("il2cpp_gchandle_free");
        _resolve_icall = (delegate* unmanaged<byte*, nint>)Proc("il2cpp_resolve_icall");
        _value_box = (delegate* unmanaged<nint, nint, nint>)Proc("il2cpp_value_box");
        return true;
    }

    public static nint RuntimeInvokeExport => Proc("il2cpp_runtime_invoke");

    /// <summary>Finds an overload by exact parameter type names (e.g. "System.Type"), skipping generic methods.</summary>
    public static nint Method(nint klass, string name, params string[] paramTypes)
    {
        var getMethods = (delegate* unmanaged<nint, nint*, nint>)Proc("il2cpp_class_get_methods");
        var getName = (delegate* unmanaged<nint, nint>)Proc("il2cpp_method_get_name");
        var getCount = (delegate* unmanaged<nint, uint>)Proc("il2cpp_method_get_param_count");
        var getParam = (delegate* unmanaged<nint, uint, nint>)Proc("il2cpp_method_get_param");
        var typeName = (delegate* unmanaged<nint, nint>)Proc("il2cpp_type_get_name");
        var isGeneric = (delegate* unmanaged<nint, byte>)Proc("il2cpp_method_is_generic");
        var now = Names.Method(FullName(klass), name, paramTypes);
        nint iter = 0, m;
        while ((m = getMethods(klass, &iter)) != 0)
        {
            var n = Marshal.PtrToStringUTF8(getName(m));
            if ((n != name && n != now) || isGeneric(m) != 0) continue;
            if (getCount(m) != paramTypes.Length) continue;
            bool match = true;
            for (uint i = 0; i < paramTypes.Length && match; i++)
                match = Marshal.PtrToStringUTF8(typeName(getParam(m, i))) == paramTypes[i];
            if (match) return m;
        }
        throw new InvalidOperationException($"method not found: {ClassName(klass)}.{name}({string.Join(", ", paramTypes)})");
    }

    public static nint Nested(nint klass, string name)
    {
        var getNested = (delegate* unmanaged<nint, nint*, nint>)Proc("il2cpp_class_get_nested_types");
        nint iter = 0, k;
        while ((k = getNested(klass, &iter)) != 0)
            if (ClassName(k) == name) return k;
        throw new InvalidOperationException($"nested class not found: {ClassName(klass)}/{name}");
    }

    /// <summary>Elements of a System.Collections.Generic.List of reference types.</summary>
    public static List<nint> ListItems(nint list)
    {
        var result = new List<nint>();
        if (list == 0) return result;
        var items = *(nint*)(list + 0x10);
        int size = *(int*)(list + 0x18);
        for (int i = 0; i < size; i++) result.Add(*(nint*)(items + 0x20 + i * 8));
        return result;
    }

    /// <summary>Elements of a reference-type array.</summary>
    public static List<nint> ArrayItems(nint arr)
    {
        var list = new List<nint>();
        if (arr == 0) return list;
        long n = *(long*)(arr + 0x18);
        for (long i = 0; i < n; i++) list.Add(*(nint*)(arr + 0x20 + i * 8));
        return list;
    }

    /// <summary>Elements of an int[] (null array → null).</summary>
    public static int[]? IntArray(nint arr)
    {
        if (arr == 0) return null;
        long n = *(long*)(arr + 0x18);
        var result = new int[n];
        for (long i = 0; i < n; i++) result[i] = *(int*)(arr + 0x20 + i * 4);
        return result;
    }

    private static nint _int32Class;

    /// <summary>A new managed int[] with these values.</summary>
    public static nint NewIntArray(int[] values)
    {
        if (_int32Class == 0) _int32Class = Class("mscorlib", "System", "Int32");
        var arr = ((delegate* unmanaged<nint, nuint, nint>)Proc("il2cpp_array_new"))(_int32Class, (nuint)values.Length);
        for (int i = 0; i < values.Length; i++) *(int*)(arr + 0x20 + i * 4) = values[i];
        return arr;
    }

    /// <summary>"Namespace.Name" → class, searching all loaded images (or a specific one).</summary>
    public static nint ClassByFullName(string fullName, string? image = null)
    {
        var dot = fullName.LastIndexOf('.');
        var ns = dot < 0 ? "" : fullName[..dot];
        var nm = dot < 0 ? fullName : fullName[(dot + 1)..];
        if (image != null) return Class(image, ns, nm);
        foreach (var img in Images.Keys)
        {
            try { return Class(img, ns, nm); } catch (InvalidOperationException) { }
        }
        throw new InvalidOperationException($"class not found in any image: {fullName}");
    }

    /// <summary>After hooking il2cpp_runtime_invoke, our own calls must go through the trampoline.</summary>
    public static void UseRuntimeInvoke(nint fn) => _runtime_invoke = (delegate* unmanaged<nint, nint, void**, nint*, nint>)fn;

    public static nint Export(string name) => Proc(name);

    private static nint Proc(string name)
    {
        var p = GetProcAddress(Module, name);
        if (p == 0) throw new InvalidOperationException($"GameAssembly export missing: {name}");
        return p;
    }

    /// <summary>True once il2cpp_init has finished setting up corlib.</summary>
    public static bool IsInitialized => _get_corlib != null && _get_corlib() != 0;

    public static nint Domain => _domain_get();

    public static void AttachThread() => _thread_attach(_domain_get());

    public static void LoadImages()
    {
        nuint count;
        var asms = _domain_get_assemblies(_domain_get(), &count);
        for (nuint i = 0; i < count; i++)
        {
            var img = _assembly_get_image(asms[i]);
            var name = Marshal.PtrToStringUTF8(_image_get_name(img)) ?? "";
            Images[name] = img;
        }
    }

    public static IEnumerable<string> ImageNames => Images.Keys;

    public static nint Class(string image, string ns, string name)
    {
        if (!image.EndsWith(".dll")) image += ".dll";
        if (image == "Assembly-CSharp.dll" && Names.Class(ns + "." + name) is { } now)
        {
            int dot = now.LastIndexOf('.');
            (ns, name) = (now[..dot], now[(dot + 1)..]);
        }
        if (!Images.TryGetValue(image, out var img)) throw new InvalidOperationException($"image not loaded: {image}");
        var nsb = Utf8(ns);
        var nb = Utf8(name);
        nint k;
        fixed (byte* pns = nsb)
        fixed (byte* pn = nb)
            k = _class_from_name(img, pns, pn);
        if (k == 0) throw new InvalidOperationException($"class not found: {image}:{ns}.{name}");
        return k;
    }

    public static nint Method(nint klass, string name, int argc)
    {
        nint m = Named(klass, name, argc);
        // Scrambled in this build: look up what it's called now, in the class or the ones it derives from.
        for (var k = klass; m == 0 && k != 0; k = Parent(k))
            if (Names.Method(FullName(k), name, argc) is { } now) m = Named(k, now, argc);
        if (m == 0) throw new InvalidOperationException($"method not found: {ClassName(klass)}.{name}/{argc}");
        return m;
    }

    private static nint Named(nint klass, string name, int argc)
    {
        fixed (byte* pn = Utf8(name)) return _class_get_method_from_name(klass, pn, argc);
    }

    private static nint Parent(nint klass) => ((delegate* unmanaged<nint, nint>)Proc("il2cpp_class_get_parent"))(klass);

    private static string Namespace(nint klass) =>
        Marshal.PtrToStringUTF8(((delegate* unmanaged<nint, nint>)Proc("il2cpp_class_get_namespace"))(klass)) ?? "";

    /// <summary>"Namespace.Name" as this build has it.</summary>
    private static string FullName(nint klass) => Namespace(klass) + "." + (Marshal.PtrToStringUTF8(_class_get_name(klass)) ?? "?");

    /// <summary>The native code pointer of a MethodInfo (first field of the struct).</summary>
    public static nint MethodPointer(nint method) => *(nint*)method;

    public static nint Field(nint klass, string name)
    {
        var nb = Utf8(name);
        nint f;
        fixed (byte* pn = nb) f = _class_get_field_from_name(klass, pn);
        if (f == 0) throw new InvalidOperationException($"field not found: {ClassName(klass)}.{name}");
        return f;
    }

    public static int FieldOffset(nint klass, string name) => (int)_field_get_offset(Field(klass, name));

    public static nint StaticFieldObject(nint klass, string name)
    {
        nint value = 0;
        _field_static_get_value(Field(klass, name), &value);
        return value;
    }

    /// <summary>The class's real name, also when this build scrambles it.</summary>
    public static string ClassName(nint klass) =>
        Names.RealClassName(Namespace(klass), Marshal.PtrToStringUTF8(_class_get_name(klass)) ?? "?");

    public static nint ObjectClass(nint obj) => _object_get_class(obj);

    /// <summary>True if klass is or derives from baseClass.</summary>
    public static bool IsSubclass(nint klass, nint baseClass)
    {
        var parent = (delegate* unmanaged<nint, nint>)Proc("il2cpp_class_get_parent");
        for (var k = klass; k != 0; k = parent(k)) if (k == baseClass) return true;
        return false;
    }

    public static nint TypeObject(nint klass) => _type_get_object(_class_get_type(klass));

    /// <summary>il2cpp_runtime_invoke. Value-type args are passed as pointers to the value.</summary>
    public static nint Invoke(nint method, nint obj, params nint[] args)
    {
        nint exc = 0;
        nint result;
        fixed (nint* pa = args)
            result = _runtime_invoke(method, obj, (void**)pa, &exc);
        if (exc != 0) throw new Il2CppException(DescribeException(exc));
        return result;
    }

    /// <summary>Resolves a virtual/abstract method to the override for this object's class.</summary>
    public static nint Virtual(nint obj, nint method) =>
        ((delegate* unmanaged<nint, nint, nint>)Proc("il2cpp_object_get_virtual_method"))(obj, method);

    public static nint New(nint klass) => ((delegate* unmanaged<nint, nint>)Proc("il2cpp_object_new"))(klass);

    public static void* Unbox(nint obj) => _object_unbox(obj);

    public static T UnboxValue<T>(nint obj) where T : unmanaged => *(T*)_object_unbox(obj);

    public static nint NewString(string s)
    {
        var b = Utf8(s);
        fixed (byte* p = b) return _string_new(p);
    }

    /// <summary>Reads a System.String object: header(0x10), int length(0x10), chars(0x14).</summary>
    public static string? ReadString(nint str)
    {
        if (str == 0) return null;
        int len = *(int*)(str + 0x10);
        return new string((char*)(str + 0x14), 0, len);
    }

    // Unity 6 IL2CPP: GC handles are pointer-sized (Il2CppGCHandle).
    /// <summary>Stores a reference in an object's field, telling the garbage collector.</summary>
    public static void SetRef(nint obj, int offset, nint value) =>
        ((delegate* unmanaged<nint, nint, nint, void>)Proc("il2cpp_gc_wbarrier_set_field"))(obj, obj + offset, value);

    public static nint Pin(nint obj) => _gchandle_new(obj, 0);
    public static nint Target(nint handle) => handle == 0 ? 0 : _gchandle_get_target(handle);
    public static void Free(nint handle) { if (handle != 0) _gchandle_free(handle); }

    public static nint ResolveICall(string name)
    {
        var b = Utf8(name);
        fixed (byte* p = b) return _resolve_icall(p);
    }

    private static string DescribeException(nint exc)
    {
        try
        {
            var k = ObjectClass(exc);
            // System.Exception._message is at a fixed spot in corlib; look it up by name.
            var msgOff = FieldOffset(k, "_message");
            var msg = ReadString(*(nint*)(exc + msgOff));
            return $"{ClassName(k)}: {msg}";
        }
        catch
        {
            return "il2cpp exception";
        }
    }

    private static byte[] Utf8(string s)
    {
        var b = new byte[Encoding.UTF8.GetByteCount(s) + 1];
        Encoding.UTF8.GetBytes(s, 0, s.Length, b, 0);
        return b;
    }
}

internal sealed class Il2CppException(string message) : Exception(message);
