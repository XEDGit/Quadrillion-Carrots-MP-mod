using System.Runtime.InteropServices;

namespace Qcmp;

[StructLayout(LayoutKind.Sequential)]
public unsafe struct HostApi
{
    public int Version;
    public delegate* unmanaged<nint, nint, nint*, int> CreateHook;
    public delegate* unmanaged<nint, int> EnableHook;
    public delegate* unmanaged<nint, int> DisableHook;
    public delegate* unmanaged<nint, int> RemoveHook;
    public delegate* unmanaged<nint, nint, int, int> HookBefore;
    public delegate* unmanaged<char*, int> GuardPaths;
    public delegate* unmanaged<char*, int, int> GuardHits;
}

internal static unsafe class Hooks
{
    public static HostApi Api;

    /// <summary>Hooks the native code of an IL2CPP method. Returns the trampoline to the original.</summary>
    public static nint Install(nint methodInfo, nint detour, string label) =>
        InstallAt(Il2Cpp.MethodPointer(methodInfo), detour, label);

    public static nint InstallAt(nint target, nint detour, string label)
    {
        nint original;
        int rc = Api.CreateHook(target, detour, &original);
        if (rc != 0) throw new InvalidOperationException($"MH_CreateHook({label}) = {rc}");
        rc = Api.EnableHook(target);
        if (rc != 0) throw new InvalidOperationException($"MH_EnableHook({label}) = {rc}");
        Log.Info($"hooked {label} @ 0x{target:X}");
        return original;
    }
}
