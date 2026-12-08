using System.Runtime.InteropServices;

namespace Qcmp;

[StructLayout(LayoutKind.Sequential)]
public struct Vec3(float x, float y, float z)
{
    public float X = x, Y = y, Z = z;
    public static Vec3 Lerp(Vec3 a, Vec3 b, float t) => new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t);
    public float DistanceTo(Vec3 o) => MathF.Sqrt((X - o.X) * (X - o.X) + (Y - o.Y) * (Y - o.Y) + (Z - o.Z) * (Z - o.Z));
    public override string ToString() => $"({X:F2}, {Y:F2}, {Z:F2})";
}

[StructLayout(LayoutKind.Sequential)]
public struct Quat(float x, float y, float z, float w)
{
    public float X = x, Y = y, Z = z, W = w;
}

/// <summary>UnityEngine calls through il2cpp_runtime_invoke. Main thread only.</summary>
internal static unsafe class Unity
{
    private const string Core = "UnityEngine.CoreModule";

    private static nint _component_get_transform, _gameobject_get_transform, _transform_get_position,
        _transform_set_position, _transform_get_rotation, _transform_set_rotation, _transform_set_localScale,
        _transform_set_localPosition, _transform_SetParent, _object_set_name, _object_Destroy, _gameobject_CreatePrimitive,
        _gameobject_GetComponent, _time_get_frameCount, _time_get_realtimeSinceStartup, _application_Quit,
        _scenemanager_GetActiveScene, _scene_GetNameInternal, _quaternion_Euler, _gameobject_SetActive,
        _object_op_Implicit, _object_FindAnyObjectByType, _screen_get_width, _screen_get_height, _screen_SetResolution;

    private static nint _colliderType;

    public static void Init()
    {
        var component = Il2Cpp.Class(Core, "UnityEngine", "Component");
        var gameObject = Il2Cpp.Class(Core, "UnityEngine", "GameObject");
        var transform = Il2Cpp.Class(Core, "UnityEngine", "Transform");
        var obj = Il2Cpp.Class(Core, "UnityEngine", "Object");
        var time = Il2Cpp.Class(Core, "UnityEngine", "Time");
        var app = Il2Cpp.Class(Core, "UnityEngine", "Application");
        var sceneManager = Il2Cpp.Class(Core, "UnityEngine.SceneManagement", "SceneManager");
        var scene = Il2Cpp.Class(Core, "UnityEngine.SceneManagement", "Scene");
        var quaternion = Il2Cpp.Class(Core, "UnityEngine", "Quaternion");

        _component_get_transform = Il2Cpp.Method(component, "get_transform", 0);
        _gameobject_get_transform = Il2Cpp.Method(gameObject, "get_transform", 0);
        _gameobject_CreatePrimitive = Il2Cpp.Method(gameObject, "CreatePrimitive", 1);
        _gameobject_GetComponent = Il2Cpp.Method(gameObject, "GetComponent", 1);
        _gameobject_SetActive = Il2Cpp.Method(gameObject, "SetActive", 1);
        _transform_get_position = Il2Cpp.Method(transform, "get_position", 0);
        _transform_set_position = Il2Cpp.Method(transform, "set_position", 1);
        _transform_get_rotation = Il2Cpp.Method(transform, "get_rotation", 0);
        _transform_set_rotation = Il2Cpp.Method(transform, "set_rotation", 1);
        _transform_set_localScale = Il2Cpp.Method(transform, "set_localScale", 1);
        _transform_set_localPosition = Il2Cpp.Method(transform, "set_localPosition", 1);
        _transform_SetParent = Il2Cpp.Method(transform, "SetParent", 2);
        _object_set_name = Il2Cpp.Method(obj, "set_name", 1);
        _object_Destroy = Il2Cpp.Method(obj, "Destroy", 1);
        _object_op_Implicit = Il2Cpp.Method(obj, "op_Implicit", 1);
        var screen = Il2Cpp.Class(Core, "UnityEngine", "Screen");
        _screen_get_width = Il2Cpp.Method(screen, "get_width", 0);
        _screen_get_height = Il2Cpp.Method(screen, "get_height", 0);
        _screen_SetResolution = Il2Cpp.Method(screen, "SetResolution", "System.Int32", "System.Int32", "UnityEngine.FullScreenMode");
        _object_FindAnyObjectByType = Il2Cpp.Method(obj, "FindAnyObjectByType", "System.Type");
        _time_get_frameCount = Il2Cpp.Method(time, "get_frameCount", 0);
        _time_get_realtimeSinceStartup = Il2Cpp.Method(time, "get_realtimeSinceStartup", 0);
        _application_Quit = Il2Cpp.Method(app, "Quit", 0);
        _scenemanager_GetActiveScene = Il2Cpp.Method(sceneManager, "GetActiveScene", 0);
        _scene_GetNameInternal = Il2Cpp.Method(scene, "GetNameInternal", 1);
        _quaternion_Euler = Il2Cpp.Method(quaternion, "Euler", 3);

        _colliderType = Il2Cpp.TypeObject(Il2Cpp.Class("UnityEngine.PhysicsModule", "UnityEngine", "Collider"));
    }

    public static int FrameCount => Il2Cpp.UnboxValue<int>(Il2Cpp.Invoke(_time_get_frameCount, 0));
    public static float RealTime => Il2Cpp.UnboxValue<float>(Il2Cpp.Invoke(_time_get_realtimeSinceStartup, 0));

    /// <summary>Unity's overloaded bool operator: false for destroyed objects.</summary>
    public static bool Alive(nint unityObject)
    {
        if (unityObject == 0) return false;
        return Il2Cpp.UnboxValue<byte>(Il2Cpp.Invoke(_object_op_Implicit, 0, unityObject)) != 0;
    }

    public static string ActiveSceneName()
    {
        var boxed = Il2Cpp.Invoke(_scenemanager_GetActiveScene, 0);
        // Scene is a struct wrapping SceneHandle(EntityId); pass a pointer to the unboxed bytes, whatever their size.
        return Il2Cpp.ReadString(Il2Cpp.Invoke(_scene_GetNameInternal, 0, (nint)Il2Cpp.Unbox(boxed))) ?? "";
    }

    public static nint ComponentTransform(nint component) => Il2Cpp.Invoke(_component_get_transform, component);
    public static nint GameObjectTransform(nint go) => Il2Cpp.Invoke(_gameobject_get_transform, go);

    public static Vec3 GetPosition(nint transform) => Il2Cpp.UnboxValue<Vec3>(Il2Cpp.Invoke(_transform_get_position, transform));
    public static void SetPosition(nint transform, Vec3 v) => Il2Cpp.Invoke(_transform_set_position, transform, (nint)(&v));
    public static void SetLocalPosition(nint transform, Vec3 v) => Il2Cpp.Invoke(_transform_set_localPosition, transform, (nint)(&v));
    public static Quat GetRotation(nint transform) => Il2Cpp.UnboxValue<Quat>(Il2Cpp.Invoke(_transform_get_rotation, transform));
    public static void SetRotation(nint transform, Quat q) => Il2Cpp.Invoke(_transform_set_rotation, transform, (nint)(&q));
    public static void SetLocalScale(nint transform, Vec3 v) => Il2Cpp.Invoke(_transform_set_localScale, transform, (nint)(&v));

    public static void SetParent(nint transform, nint parent, bool worldPositionStays)
    {
        byte b = worldPositionStays ? (byte)1 : (byte)0;
        Il2Cpp.Invoke(_transform_SetParent, transform, parent, (nint)(&b));
    }

    public static Quat Euler(float x, float y, float z) =>
        Il2Cpp.UnboxValue<Quat>(Il2Cpp.Invoke(_quaternion_Euler, 0, (nint)(&x), (nint)(&y), (nint)(&z)));

    public enum Primitive { Sphere = 0, Capsule = 1, Cylinder = 2, Cube = 3, Plane = 4, Quad = 5 }

    public static nint CreatePrimitive(Primitive type, string name, bool keepCollider = false)
    {
        int t = (int)type;
        var go = Il2Cpp.Invoke(_gameobject_CreatePrimitive, 0, (nint)(&t));
        Il2Cpp.Invoke(_object_set_name, go, Il2Cpp.NewString(name));
        if (!keepCollider)
        {
            var col = Il2Cpp.Invoke(_gameobject_GetComponent, go, _colliderType);
            if (col != 0) Destroy(col);
        }
        return go;
    }

    public static void SetActive(nint go, bool active)
    {
        byte b = active ? (byte)1 : (byte)0;
        Il2Cpp.Invoke(_gameobject_SetActive, go, (nint)(&b));
    }

    public static void Destroy(nint unityObject) => Il2Cpp.Invoke(_object_Destroy, 0, unityObject);

    /// <summary>Any live instance of a component class, or 0.</summary>
    public static nint FindAny(nint klass) => Il2Cpp.Invoke(_object_FindAnyObjectByType, 0, Il2Cpp.TypeObject(klass));

    public static string PersistentDataPath =>
        Il2Cpp.ReadString(Il2Cpp.Invoke(Il2Cpp.Method(Il2Cpp.Class(Core, "UnityEngine", "Application"), "get_persistentDataPath", 0), 0)) ?? "";

    public static int ScreenWidth => Il2Cpp.UnboxValue<int>(Il2Cpp.Invoke(_screen_get_width, 0));
    public static int ScreenHeight => Il2Cpp.UnboxValue<int>(Il2Cpp.Invoke(_screen_get_height, 0));

    public static void SetWindowed(int width, int height)
    {
        int mode = 3; // FullScreenMode.Windowed
        Il2Cpp.Invoke(_screen_SetResolution, 0, (nint)(&width), (nint)(&height), (nint)(&mode));
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Color(float r, float g, float b, float a = 1f) { public float R = r, G = g, B = b, A = a; }

    private static nint _litShader;

    /// <summary>A URP Lit material with a base colour (primitives default to a magenta built-in material under URP).</summary>
    public static nint MakeMaterial(Color color)
    {
        var shaderClass = Il2Cpp.Class(Core, "UnityEngine", "Shader");
        var materialClass = Il2Cpp.Class(Core, "UnityEngine", "Material");
        if (_litShader == 0)
        {
            var find = Il2Cpp.Method(shaderClass, "Find", 1);
            foreach (var name in new[] { "Universal Render Pipeline/Lit", "Universal Render Pipeline/Simple Lit", "Universal Render Pipeline/Unlit" })
            {
                var sh = Il2Cpp.Invoke(find, 0, Il2Cpp.NewString(name));
                if (sh != 0) { _litShader = Il2Cpp.Pin(sh); Log.Info($"avatar shader: {name}"); break; }
            }
        }
        var mat = Il2Cpp.New(materialClass);
        Il2Cpp.Invoke(Il2Cpp.Method(materialClass, ".ctor", "UnityEngine.Shader"), mat, Il2Cpp.Target(_litShader));
        var setColor = Il2Cpp.Method(materialClass, "SetColor", "System.String", "UnityEngine.Color");
        Il2Cpp.Invoke(setColor, mat, Il2Cpp.NewString("_BaseColor"), (nint)(&color));
        Il2Cpp.Invoke(setColor, mat, Il2Cpp.NewString("_Color"), (nint)(&color));
        return mat;
    }

    public static void SetMaterial(nint go, nint material)
    {
        var rendererClass = Il2Cpp.Class(Core, "UnityEngine", "Renderer");
        var r = Il2Cpp.Invoke(_gameobject_GetComponent, go, Il2Cpp.TypeObject(rendererClass));
        if (r != 0) Il2Cpp.Invoke(Il2Cpp.Method(rendererClass, "set_sharedMaterial", 1), r, material);
    }

    private static nint _goCtor, _goAddComponent, _transformFind, _transformSetLocalRotation, _componentGetGameObject;

    private static void InitExtra()
    {
        if (_goCtor != 0) return;
        var gameObject = Il2Cpp.Class(Core, "UnityEngine", "GameObject");
        var transform = Il2Cpp.Class(Core, "UnityEngine", "Transform");
        _goCtor = Il2Cpp.Method(gameObject, ".ctor", "System.String");
        _goAddComponent = Il2Cpp.Method(gameObject, "AddComponent", "System.Type");
        _transformFind = Il2Cpp.Method(transform, "Find", "System.String");
        _transformSetLocalRotation = Il2Cpp.Method(transform, "set_localRotation", 1);
        _componentGetGameObject = Il2Cpp.Method(Il2Cpp.Class(Core, "UnityEngine", "Component"), "get_gameObject", 0);
    }

    /// <summary>new GameObject(name): an empty object with just a Transform.</summary>
    public static nint NewGameObject(string name)
    {
        InitExtra();
        var go = Il2Cpp.New(Il2Cpp.Class(Core, "UnityEngine", "GameObject"));
        Il2Cpp.Invoke(_goCtor, go, Il2Cpp.NewString(name));
        return go;
    }

    public static nint AddComponent(nint go, nint klass) { InitExtra(); return Il2Cpp.Invoke(_goAddComponent, go, Il2Cpp.TypeObject(klass)); }
    public static nint GetComponent(nint go, nint klass) => Il2Cpp.Invoke(_gameobject_GetComponent, go, Il2Cpp.TypeObject(klass));
    public static nint ComponentGameObject(nint component) { InitExtra(); return Il2Cpp.Invoke(_componentGetGameObject, component); }
    public static nint Find(nint transform, string path) { InitExtra(); return Il2Cpp.Invoke(_transformFind, transform, Il2Cpp.NewString(path)); }
    public static void SetLocalRotation(nint transform, Quat q) { InitExtra(); Il2Cpp.Invoke(_transformSetLocalRotation, transform, (nint)(&q)); }

    public static void Quit() => Il2Cpp.Invoke(_application_Quit, 0);
}
