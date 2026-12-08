using System.Text.Json;

namespace Qcmp;

/// <summary>Scene inspection for the control port: hierarchy and component dumps (used to find models/animators).</summary>
internal static unsafe class Probe
{
    private const string Core = "UnityEngine.CoreModule";
    private static nint _getName, _getGameObject, _getParent, _childCount, _getChild, _getComponents, _activeSelf,
        _findAllOfType, _componentType, _goType, _compClass, _goClass;

    private static void Init()
    {
        if (_getName != 0) return;
        var obj = Il2Cpp.Class(Core, "UnityEngine", "Object");
        var comp = Il2Cpp.Class(Core, "UnityEngine", "Component");
        var go = Il2Cpp.Class(Core, "UnityEngine", "GameObject");
        var tr = Il2Cpp.Class(Core, "UnityEngine", "Transform");
        _getName = Il2Cpp.Method(obj, "get_name", 0);
        _getGameObject = Il2Cpp.Method(comp, "get_gameObject", 0);
        _getParent = Il2Cpp.Method(tr, "get_parent", 0);
        _childCount = Il2Cpp.Method(tr, "get_childCount", 0);
        _getChild = Il2Cpp.Method(tr, "GetChild", 1);
        _getComponents = Il2Cpp.Method(go, "GetComponentsInternal", 6);
        _activeSelf = Il2Cpp.Method(go, "get_activeInHierarchy", 0);
        _findAllOfType = Il2Cpp.Method(Il2Cpp.Class(Core, "UnityEngine", "Resources"), "FindObjectsOfTypeAll", "System.Type");
        _componentType = Il2Cpp.TypeObject(comp);
        _compClass = comp; _goClass = go;
        _goType = Il2Cpp.TypeObject(go);
    }

    public static string Name(nint o) => Il2Cpp.ReadString(Il2Cpp.Invoke(_getName, o)) ?? "?";

    public static string Path(nint transform)
    {
        var parts = new List<string>();
        for (var t = transform; t != 0 && parts.Count < 30; t = Il2Cpp.Invoke(_getParent, t)) parts.Add(Name(t));
        parts.Reverse();
        return string.Join("/", parts);
    }

    public static nint GetComponents(nint go, nint type, bool recursive = false)
    {
        Init();
        byte f = 0, t = 1, rec = recursive ? (byte)1 : (byte)0;
        return Il2Cpp.Invoke(_getComponents, go, type, (nint)(&f), (nint)(&rec), (nint)(&t), (nint)(&f), 0);
    }

    private static List<string> ComponentNames(nint go) =>
        Il2Cpp.ArrayItems(GetComponents(go, _componentType))
            .Select(c => c == 0 ? "null" : Il2Cpp.ClassName(Il2Cpp.ObjectClass(c))).ToList();

    private static void Tree(Utf8JsonWriter w, nint t, int depth, int maxDepth)
    {
        var go = Il2Cpp.Invoke(_getGameObject, t);
        w.WriteStartObject();
        w.WriteString("name", Name(t));
        w.WriteBoolean("active", Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(_activeSelf, go)) != 0);
        w.WriteStartArray("components");
        foreach (var c in ComponentNames(go)) w.WriteStringValue(c);
        w.WriteEndArray();
        int n = Il2Cpp.UnboxValue<int>(Il2Cpp.Invoke(_childCount, t));
        if (n > 0)
        {
            w.WriteStartArray("children");
            if (depth < maxDepth)
                for (int i = 0; i < n; i++) Tree(w, Il2Cpp.Invoke(_getChild, t, (nint)(&i)), depth + 1, maxDepth);
            else w.WriteStringValue($"... {n} children");
            w.WriteEndArray();
        }
        w.WriteEndObject();
    }

    /// <summary>
    /// {"cmd":"scan","types":["UnityEngine.Animator", ...]}: every loaded object of those types (scene and assets),
    /// plus {"cmd":"scan","tree":"PlayerCharacter","depth":6} for the player's hierarchy.
    /// </summary>
    public static bool Handle(string cmd, JsonElement req, Utf8JsonWriter w, nint player)
    {
        if (cmd != "scan") return false;
        Init();
        if (req.TryGetProperty("types", out var types))
        {
            w.WriteStartObject("found");
            foreach (var tn in types.EnumerateArray())
            {
                var full = tn.GetString()!;
                var klass = Il2Cpp.ClassByFullName(full);
                w.WriteStartArray(full);
                foreach (var o in Il2Cpp.ArrayItems(Il2Cpp.Invoke(_findAllOfType, 0, Il2Cpp.TypeObject(klass))))
                {
                    try
                    {
                        if (o == 0) continue;
                        var oc = Il2Cpp.ObjectClass(o);
                        if (!Il2Cpp.IsSubclass(oc, _compClass) && !Il2Cpp.IsSubclass(oc, _goClass))
                        {
                            w.WriteStringValue($"{Il2Cpp.ClassName(oc)} {Name(o)}");
                            continue;
                        }
                        bool isComp = Il2Cpp.IsSubclass(oc, _compClass);
                        var t = isComp ? Unity.ComponentTransform(o) : Unity.GameObjectTransform(o);
                        var go = isComp ? Il2Cpp.Invoke(_getGameObject, o) : o;
                        w.WriteStartObject();
                        w.WriteString("path", Path(t));
                        w.WriteString("class", Il2Cpp.ClassName(Il2Cpp.ObjectClass(o)));
                        w.WriteBoolean("active", Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(_activeSelf, go)) != 0);
                        w.WriteEndObject();
                    }
                    catch (Exception e) { w.WriteStringValue("error: " + e.Message); }
                }
                w.WriteEndArray();
            }
            w.WriteEndObject();
        }
        if (req.TryGetProperty("tree", out _) && player != 0)
        {
            int depth = req.TryGetProperty("depth", out var d) ? d.GetInt32() : 6;
            // Climb to the root of the player's hierarchy.
            var t = Unity.ComponentTransform(player);
            for (var p = Il2Cpp.Invoke(_getParent, t); p != 0; p = Il2Cpp.Invoke(_getParent, t)) t = p;
            w.WritePropertyName("tree");
            Tree(w, t, 0, depth);
        }
        return true;
    }
}
