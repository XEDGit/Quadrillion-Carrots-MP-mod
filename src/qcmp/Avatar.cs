namespace Qcmp;

/// <summary>
/// Another player's body. The game is first person and has no player model (only tool viewmodels under
/// Player/Body/PlayerCamera/Hands), so this is a small figure built from primitives, animated procedurally from
/// the synced state (walk/sprint cycle, crouch, jump pose, head pitch, digging), holding a copy of the game's own
/// mesh for the tool that player has selected, posed where it sits in their first-person view.
/// </summary>
internal sealed unsafe class RemoteAvatar
{
    private const string Core = "UnityEngine.CoreModule";

    private nint _rootHandle;
    private nint _root, _body, _head, _armL, _armR, _legL, _legR, _view, _torso, _grip;
    private nint _toolHandle; // gchandle of the cloned tool holder
    public int Tool = -1;     // what _toolHandle shows (-1 = nothing built yet; 254 is the propeller)
    public int ToolParts;

    public Vec3 Pos;
    public bool Placed;
    public float Speed;       // smoothed horizontal speed, m/s
    private float _phase, _crouch, _air, _use, _useTime, _time;
    private Vec3 _lastPos;
    public string Pose = "idle";

    // ---------------------------------------------------------------- building

    private static nint _skin, _dark, _orange, _pants;
    private static readonly Dictionary<int, nint> ShirtMats = new();

    private static nint Mat(ref nint cache, Unity.Color c)
    {
        if (cache == 0) cache = Il2Cpp.Pin(Unity.MakeMaterial(c));
        return Il2Cpp.Target(cache);
    }

    private static nint Pivot(string name, nint parent, Vec3 local)
    {
        var t = Unity.GameObjectTransform(Unity.NewGameObject(name));
        Unity.SetParent(t, parent, false);
        Unity.SetLocalPosition(t, local);
        return t;
    }

    private static nint Part(Unity.Primitive kind, string name, nint parent, Vec3 local, Vec3 scale, nint mat)
    {
        var go = Unity.CreatePrimitive(kind, name);
        var t = Unity.GameObjectTransform(go);
        Unity.SetParent(t, parent, false);
        Unity.SetLocalPosition(t, local);
        Unity.SetLocalScale(t, scale);
        if (mat != 0) Unity.SetMaterial(go, mat);
        return t;
    }

    public static RemoteAvatar Create(byte id)
    {
        var a = new RemoteAvatar();
        var rootGo = Unity.NewGameObject($"QCMP_Player_{id}");
        a._rootHandle = Il2Cpp.Pin(rootGo);
        a._root = Unity.GameObjectTransform(rootGo);
        nint skin = 0, dark = 0, orange = 0, pants = 0, shirt = 0;
        try
        {
            skin = Mat(ref _skin, new Unity.Color(1f, 0.8f, 0.62f));
            dark = Mat(ref _dark, new Unity.Color(0.08f, 0.08f, 0.1f));
            orange = Mat(ref _orange, new Unity.Color(1f, 0.5f, 0.08f));
            pants = Mat(ref _pants, new Unity.Color(0.22f, 0.27f, 0.4f));
            int ci = PlayerColors.Index(id);
            if (!ShirtMats.TryGetValue(ci, out var sh)) ShirtMats[ci] = sh = Il2Cpp.Pin(Unity.MakeMaterial(PlayerColors.For(id)));
            shirt = Il2Cpp.Target(sh);
        }
        catch (Exception e) { Log.Error("avatar materials", e); }

        // Feet at the root; about 1.8 m tall like the player's capsule.
        a._body = Pivot("Body", a._root, new Vec3(0, 0, 0));
        a._legL = Pivot("LegL", a._body, new Vec3(-0.12f, 0.86f, 0));
        a._legR = Pivot("LegR", a._body, new Vec3(0.12f, 0.86f, 0));
        foreach (var leg in new[] { a._legL, a._legR })
        {
            Part(Unity.Primitive.Capsule, "Leg", leg, new Vec3(0, -0.42f, 0), new Vec3(0.2f, 0.43f, 0.2f), pants);
            Part(Unity.Primitive.Cube, "Shoe", leg, new Vec3(0, -0.82f, 0.05f), new Vec3(0.18f, 0.08f, 0.3f), dark);
        }
        a._torso = Part(Unity.Primitive.Capsule, "Torso", a._body, new Vec3(0, 1.2f, 0), new Vec3(0.5f, 0.38f, 0.32f), shirt);
        a._armL = Pivot("ArmL", a._body, new Vec3(-0.31f, 1.46f, 0));
        a._armR = Pivot("ArmR", a._body, new Vec3(0.31f, 1.46f, 0));
        foreach (var arm in new[] { a._armL, a._armR })
        {
            Part(Unity.Primitive.Capsule, "Sleeve", arm, new Vec3(0, -0.2f, 0), new Vec3(0.15f, 0.21f, 0.15f), shirt);
            Part(Unity.Primitive.Sphere, "Hand", arm, new Vec3(0, -0.52f, 0), new Vec3(0.12f, 0.12f, 0.12f), skin);
            Part(Unity.Primitive.Capsule, "Forearm", arm, new Vec3(0, -0.42f, 0), new Vec3(0.12f, 0.12f, 0.12f), skin);
        }
        a._grip = Pivot("Grip", a._armR, new Vec3(0, -0.55f, 0));
        a._head = Pivot("Head", a._body, new Vec3(0, 1.6f, 0));
        Part(Unity.Primitive.Sphere, "Skull", a._head, new Vec3(0, 0.14f, 0), new Vec3(0.34f, 0.36f, 0.34f), skin);
        Part(Unity.Primitive.Sphere, "EyeL", a._head, new Vec3(-0.07f, 0.17f, 0.155f), new Vec3(0.055f, 0.07f, 0.04f), dark);
        Part(Unity.Primitive.Sphere, "EyeR", a._head, new Vec3(0.07f, 0.17f, 0.155f), new Vec3(0.055f, 0.07f, 0.04f), dark);
        // A carrot nose: the game is about carrots, and it shows which way they face.
        Rotate(Part(Unity.Primitive.Capsule, "Nose", a._head, new Vec3(0, 0.11f, 0.2f), new Vec3(0.05f, 0.06f, 0.05f), orange), 90, 0, 0);
        // A cap in the player's colour.
        Part(Unity.Primitive.Sphere, "Cap", a._head, new Vec3(0, 0.25f, -0.01f), new Vec3(0.36f, 0.2f, 0.36f), shirt);
        Part(Unity.Primitive.Cube, "Brim", a._head, new Vec3(0, 0.26f, 0.17f), new Vec3(0.3f, 0.03f, 0.16f), shirt);
        // Where that player's first-person camera is: the held tool is posed relative to it.
        a._view = Pivot("View", a._head, new Vec3(0, 0.12f, 0));
        a._id = id;
        try { a.BuildTag(); }
        catch (Exception e) { _tagBroken = true; Log.Error("avatar name tag (names hidden)", e); }
        Log.Info($"spawned avatar for player {id}");
        return a;
    }

    private static nint Rotate(nint t, float x, float y, float z)
    {
        Unity.SetLocalRotation(t, Unity.Euler(x, y, z));
        return t;
    }

    public bool Alive => Unity.Alive(Il2Cpp.Target(_rootHandle));

    public void Destroy()
    {
        var go = Il2Cpp.Target(_rootHandle);
        if (Unity.Alive(go)) Unity.Destroy(go);
        Il2Cpp.Free(_rootHandle);
        Il2Cpp.Free(_toolHandle);
        _rootHandle = _toolHandle = 0;
    }

    // ---------------------------------------------------------------- name above the head

    private const float TagHeight = 2.2f;   // above the feet: a little over the cap
    private byte _id;
    private nint _tag, _tagText;            // the tag's transform and its TextMeshPro
    private string _tagName = "";
    private static bool _tagBroken;
    /// <summary>The name shown above the head ("" if the tag couldn't be made).</summary>
    public string TagText => _tagText != 0 && !_tagBroken ? _tagName : "";
    private static nint _tmp3dClass, _tmpSetText, _tmpSetSize, _tmpSetAlign, _tmpSetFont, _tmpSetWrap, _tmpSetStyle, _tmpSetOutline;

    private static void InitTag()
    {
        const string asm = "Unity.TextMeshPro";
        var text = Il2Cpp.Class(asm, "TMPro", "TMP_Text");
        _tmpSetText = Il2Cpp.Method(text, "set_text", 1);
        _tmpSetSize = Il2Cpp.Method(text, "set_fontSize", 1);
        _tmpSetAlign = Il2Cpp.Method(text, "set_alignment", 1);
        _tmpSetFont = Il2Cpp.Method(text, "set_font", 1);
        _tmpSetWrap = Il2Cpp.Method(text, "set_textWrappingMode", 1);
        _tmpSetStyle = Il2Cpp.Method(text, "set_fontStyle", 1);
        _tmpSetOutline = Il2Cpp.Method(text, "set_outlineWidth", 1);
        _tmp3dClass = Il2Cpp.Class(asm, "TMPro", "TextMeshPro"); // the world-space one (not the UI one)
    }

    private void BuildTag()
    {
        if (_tagBroken) return;
        if (_tmp3dClass == 0) InitTag();
        var go = Unity.NewGameObject("NameTag");
        _tag = Unity.GameObjectTransform(go);
        Unity.SetParent(_tag, _root, false);
        Unity.SetLocalPosition(_tag, new Vec3(0, TagHeight, 0));
        var tmp = Unity.AddComponent(go, _tmp3dClass);
        _tag = Unity.GameObjectTransform(go); // TextMeshPro swaps in a RectTransform
        var font = Menu.TextFont();
        if (font != 0) Il2Cpp.Invoke(_tmpSetFont, tmp, font);
        float size = 2.4f;    // about a quarter of a metre tall
        Il2Cpp.Invoke(_tmpSetSize, tmp, (nint)(&size));
        int align = 514;      // Center
        Il2Cpp.Invoke(_tmpSetAlign, tmp, (nint)(&align));
        int wrap = 0;         // NoWrap
        Il2Cpp.Invoke(_tmpSetWrap, tmp, (nint)(&wrap));
        int bold = 1;
        Il2Cpp.Invoke(_tmpSetStyle, tmp, (nint)(&bold));
        try { float outline = 0.25f; Il2Cpp.Invoke(_tmpSetOutline, tmp, (nint)(&outline)); } // dark rim: readable on sky and grass
        catch (Exception e) { Log.Error("avatar name tag outline", e); }
        _tagText = tmp;
    }

    /// <summary>Every frame after Update: shows the player's name in their colour, turned to face our camera.</summary>
    public void UpdateTag(string name, nint camera)
    {
        if (_tagBroken || _tagText == 0) return;
        try
        {
            if (name != _tagName)
            {
                _tagName = name;
                var shown = name.Length > 0 ? name : $"Player {_id}";
                Il2Cpp.Invoke(Il2Cpp.Virtual(_tagText, _tmpSetText), _tagText,
                    Il2Cpp.NewString($"<color={PlayerColors.Hex(_id)}>{Menu.Plain(shown)}</color>"));
            }
            Unity.SetLocalPosition(_tag, new Vec3(0, TagHeight - 0.38f * _crouch, 0));
            if (camera == 0) return;
            Unity.SetRotation(_tag, Unity.GetRotation(camera)); // face the screen
            // Grow with distance so a far away name can still be read.
            float k = Math.Clamp(Unity.GetPosition(camera).DistanceTo(Unity.GetPosition(_tag)) / 12f, 1f, 6f);
            Unity.SetLocalScale(_tag, new Vec3(k, k, k));
        }
        catch (Exception e)
        {
            _tagBroken = true;
            Log.Error("avatar name tag (names hidden)", e);
        }
    }

    // ---------------------------------------------------------------- tool copy

    private static nint _toolSelectorClass, _selectorAll, _toolGetType, _meshRendererClass, _meshFilterClass, _smrClass,
        _rendererClass, _getSharedMaterials, _setSharedMaterials, _mfGetMesh, _mfSetMesh, _smrGetMesh, _getComponentsInternal;

    private static void InitTools()
    {
        if (_toolSelectorClass != 0) return;
        _toolSelectorClass = Il2Cpp.Class("Assembly-CSharp", "QuadrillionCarrots", "ToolSelector");
        _selectorAll = Il2Cpp.Method(_toolSelectorClass, "get_All", 0);
        _toolGetType = Il2Cpp.Method(Il2Cpp.Class("Assembly-CSharp", "QuadrillionCarrots", "Tool"), "get_Type", 0);
        _meshRendererClass = Il2Cpp.Class(Core, "UnityEngine", "MeshRenderer");
        _meshFilterClass = Il2Cpp.Class(Core, "UnityEngine", "MeshFilter");
        _smrClass = Il2Cpp.Class(Core, "UnityEngine", "SkinnedMeshRenderer");
        _rendererClass = Il2Cpp.Class(Core, "UnityEngine", "Renderer");
        _getSharedMaterials = Il2Cpp.Method(_rendererClass, "get_sharedMaterials", 0);
        _setSharedMaterials = Il2Cpp.Method(_rendererClass, "set_sharedMaterials", 1);
        _mfGetMesh = Il2Cpp.Method(_meshFilterClass, "get_sharedMesh", 0);
        _mfSetMesh = Il2Cpp.Method(_meshFilterClass, "set_sharedMesh", 1);
        _smrGetMesh = Il2Cpp.Method(_smrClass, "get_sharedMesh", 0);
        _getComponentsInternal = Il2Cpp.Method(Il2Cpp.Class(Core, "UnityEngine", "GameObject"), "GetComponentsInternal", 6);
    }

    private static List<nint> ComponentsInChildren(nint go, nint klass)
    {
        byte no = 0, yes = 1;
        return Il2Cpp.ArrayItems(Il2Cpp.Invoke(_getComponentsInternal, go, Il2Cpp.TypeObject(klass),
            (nint)(&no), (nint)(&yes), (nint)(&yes), (nint)(&no), 0));
    }

    /// <summary>
    /// Copy the meshes of the local player's tool of this type (renderers only, no game scripts), keeping their
    /// pose relative to the first-person camera, and hang them on this avatar's View node.
    /// </summary>
    private void SetTool(byte type, nint localPlayer)
    {
        Il2Cpp.Free(_toolHandle);
        _toolHandle = 0;
        var old = Unity.Find(_grip, "Tool");
        if (old != 0) Unity.Destroy(Unity.ComponentGameObject(old));
        Tool = type;
        ToolParts = 0;
        if (type == 255 || localPlayer == 0) return;
        InitTools();
        nint sourceGo, cam;
        if (type == Sync.ToolPropeller)
        {
            // Carrying a propeller: copy a robot's mounted one, posed as it is on the robot.
            sourceGo = Sync.PropellerModel();
            if (sourceGo == 0) return;
            cam = Unity.GameObjectTransform(sourceGo);
        }
        else
        {
            var selector = Unity.GetComponent(Unity.ComponentGameObject(localPlayer), _toolSelectorClass);
            if (selector == 0) return;
            var tool = Il2Cpp.ListItems(Il2Cpp.Invoke(_selectorAll, selector))
                .FirstOrDefault(t => t != 0 && Il2Cpp.UnboxValue<int>(Il2Cpp.Invoke(_toolGetType, t)) == type);
            cam = Unity.Find(Unity.ComponentTransform(localPlayer), "Body/PlayerCamera");
            if (tool == 0 || cam == 0) return;
            sourceGo = Unity.ComponentGameObject(tool);
        }

        var holderGo = Unity.NewGameObject("Tool");
        var holder = Unity.GameObjectTransform(holderGo);
        Unity.SetParent(holder, cam, false);
        var renderers = ComponentsInChildren(sourceGo, _meshRendererClass)
            .Concat(ComponentsInChildren(sourceGo, _smrClass));
        foreach (var r in renderers)
        {
            if (r == 0) continue;
            var rGo = Unity.ComponentGameObject(r);
            bool skinned = Il2Cpp.IsSubclass(Il2Cpp.ObjectClass(r), _smrClass);
            nint mesh;
            if (skinned) mesh = Il2Cpp.Invoke(_smrGetMesh, r);
            else
            {
                var mf = Unity.GetComponent(rGo, _meshFilterClass);
                mesh = mf != 0 ? Il2Cpp.Invoke(_mfGetMesh, mf) : 0;
            }
            if (mesh == 0) continue;
            var part = Unity.NewGameObject("Part");
            var pt = Unity.GameObjectTransform(part);
            Unity.SetParent(pt, Unity.ComponentTransform(r), false);
            Unity.SetParent(pt, holder, true);
            Il2Cpp.Invoke(_mfSetMesh, Unity.AddComponent(part, _meshFilterClass), mesh);
            Il2Cpp.Invoke(_setSharedMaterials, Unity.AddComponent(part, _meshRendererClass), Il2Cpp.Invoke(_getSharedMaterials, r));
            ToolParts++;
        }
        // Centre the copy on the right hand (it was posed around the camera), keeping its camera-relative
        // orientation: the hand node cancels the arm's raise so the tool points where the player looks.
        if (ToolParts > 0)
        {
            var parts = new List<nint>();
            int n = Il2Cpp.UnboxValue<int>(Il2Cpp.Invoke(Il2Cpp.Method(Il2Cpp.Class(Core, "UnityEngine", "Transform"), "get_childCount", 0), holder));
            var getChild = Il2Cpp.Method(Il2Cpp.Class(Core, "UnityEngine", "Transform"), "GetChild", 1);
            var getLocal = Il2Cpp.Method(Il2Cpp.Class(Core, "UnityEngine", "Transform"), "get_localPosition", 0);
            float cx = 0, cy = 0, cz = 0;
            for (int i = 0; i < n; i++)
            {
                var ct = Il2Cpp.Invoke(getChild, holder, (nint)(&i));
                var lp = Il2Cpp.UnboxValue<Vec3>(Il2Cpp.Invoke(getLocal, ct));
                parts.Add(ct); cx += lp.X; cy += lp.Y; cz += lp.Z;
            }
            cx /= n; cy /= n; cz /= n;
            foreach (var ct in parts)
            {
                var lp = Il2Cpp.UnboxValue<Vec3>(Il2Cpp.Invoke(getLocal, ct));
                Unity.SetLocalPosition(ct, new Vec3(lp.X - cx, lp.Y - cy, lp.Z - cz + 0.15f));
            }
        }
        Unity.SetParent(holder, _grip, false);
        _toolHandle = Il2Cpp.Pin(holderGo);
        Log.Info($"avatar tool {type}: {ToolParts} mesh parts");
    }

    // ---------------------------------------------------------------- animation

    private static float Approach(float v, float target, float rate, float dt) => v + (target - v) * Math.Min(1f, rate * dt);

    public void Update(in PlayerState s, float dt, nint localPlayer)
    {
        _time += dt;
        var target = s.Pos;
        Pos = Placed && Pos.DistanceTo(target) < 20f ? Vec3.Lerp(Pos, target, Math.Min(1f, dt * 12f)) : target;
        if (!Placed) _lastPos = Pos;
        Placed = true;
        if (dt > 0)
        {
            float dx = Pos.X - _lastPos.X, dz = Pos.Z - _lastPos.Z;
            Speed = Approach(Speed, Math.Min(MathF.Sqrt(dx * dx + dz * dz) / dt, 15f), 10f, dt);
        }
        _lastPos = Pos;
        Unity.SetPosition(_root, Pos);
        Unity.SetRotation(_root, Unity.Euler(0, s.Yaw, 0));

        var f = (Mod.StateFlags)s.Flags;
        if (s.Tool != Tool)
        {
            try { SetTool(s.Tool, localPlayer); }
            catch (Exception e) { Log.Error("avatar tool", e); Tool = s.Tool; }
        }
        bool using_ = (f & Mod.StateFlags.UsingTool) != 0;
        _crouch = Approach(_crouch, (f & Mod.StateFlags.Crouched) != 0 ? 1 : 0, 10f, dt);
        _air = Approach(_air, (f & Mod.StateFlags.Airborne) != 0 ? 1 : 0, 10f, dt);
        _use = Approach(_use, using_ ? 1 : 0, 12f, dt);
        if (using_) _useTime += dt;

        // Walk cycle: stride frequency grows with speed; amplitude fades in from standstill.
        float walk = Math.Clamp(Speed / 3f, 0f, 1f) * (1 - _air);
        _phase += dt * (3.5f + Speed * 1.1f);
        float sw = MathF.Sin(_phase) * (Speed > 6 ? 45f : 32f) * walk;
        float bob = MathF.Abs(MathF.Cos(_phase)) * 0.05f * walk;
        float breathe = MathF.Sin(_time * 2f) * 0.01f;

        // Crouch: drop the body, bend the legs forward and lean in.
        float drop = 0.38f * _crouch;
        Unity.SetLocalPosition(_body, new Vec3(0, bob - drop + breathe, 0));
        float digBow = _use * (s.Tool == 0 ? 25f : 5f);
        Unity.SetLocalRotation(_body, Unity.Euler(12f * _crouch + digBow * 0.5f + 6f * walk * (Speed > 6 ? 1 : 0), 0, 0));
        float legBend = -55f * _crouch;
        Unity.SetLocalRotation(_legL, Unity.Euler(sw + legBend - 20f * _air, 0, 0));
        Unity.SetLocalRotation(_legR, Unity.Euler(-sw + legBend + 25f * _air, 0, 0));

        // Head follows the camera pitch (positive pitch looks down).
        float pitch = Math.Clamp(s.Pitch, -70f, 70f);
        Unity.SetLocalRotation(_head, Unity.Euler(pitch * 0.6f - digBow * 0.5f, 0, 0));
        Unity.SetLocalRotation(_view, Unity.Euler(pitch * 0.4f, 0, 0));

        // Arms: swing with the stride; up and out in the air; reach for the tool when holding one;
        // a pulling/digging motion while the tool is in use.
        bool holding = Tool is not (-1 or 255 or 0) && ToolParts > 0;
        float sway = MathF.Sin(_time * 1.6f) * 3f;
        float armL = -sw * 0.9f - 30f * _air, armR = sw * 0.9f - 30f * _air;
        float armLz = -6f - sway - 35f * _air, armRz = 6f + sway + 35f * _air;
        if (holding)
        {
            armR = -70f + pitch * 0.5f;
            armRz = -10f;
        }
        if (_use > 0.01f)
        {
            float cycle = MathF.Sin(_useTime * 9f);
            if (s.Tool == 0)
            {
                // Bare hands: both hands grab low in front and tug back.
                float pull = -75f + cycle * 18f;
                armL = armL + (pull - armL) * _use;
                armR = armR + (pull - armR) * _use;
                armLz += (8f - armLz) * _use;
                armRz += (-8f - armRz) * _use;
            }
            else
            {
                armR += cycle * 20f * _use;
                armL = armL + (-55f - armL) * _use;
            }
        }
        Unity.SetLocalRotation(_armL, Unity.Euler(armL, 0, armLz));
        Unity.SetLocalRotation(_armR, Unity.Euler(armR, 0, armRz));
        // The grip undoes the arm's pitch so the tool keeps facing the view direction, plus a swing while in use.
        Unity.SetLocalRotation(_grip, Unity.Euler(-armR + pitch * 0.6f + MathF.Sin(_useTime * 9f) * 15f * _use, 0, -armRz));

        Pose = (f & Mod.StateFlags.Airborne) != 0 ? "air" : _use > 0.5f ? "use" : _crouch > 0.5f ? "crouch"
            : Speed > 6 ? "sprint" : Speed > 0.5f ? "walk" : "idle";
    }
}
