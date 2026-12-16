using System.Runtime.InteropServices;

namespace Qcmp;

/// <summary>
/// Where the game's saves go. Test copies (save_dir) and a player in a friend's world must never touch the player's own
/// save. Two layers:
/// 1. Redirect: the game's storage code is pointed at the other folder. It builds paths in two places: GetSystemPath,
///    and (since December 2026) FileRecovery, which keeps the path of the save and of its history in fields, filled in
///    once when the game starts. Those are set again before every read, write and reset.
/// 2. Guard: whatever the game does, Windows calls in this process that would write under the real folders fail. On
///    2026-12-15 the game update went around the redirect and a test wrote over a real save: never again.
/// </summary>
internal static unsafe class Saves
{
    private static string _persistent = "";
    private static nint _fileRecovery;
    private static int _primaryOff, _historyOff, _hashOff;
    /// <summary>The hash the game last saw at a path (null = no file): it refuses to write over a file it doesn't know.</summary>
    private static readonly Dictionary<string, string?> Seen = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Redirected path -> the normal one.</summary>
    private static readonly Dictionary<string, string> Normal = new(StringComparer.OrdinalIgnoreCase);
    public static int Retargeted;

    /// <summary>Where Unity puts this game's data; the early guard can't ask Unity yet.</summary>
    private static string DefaultPersistent => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow", "OWN IT SOLUTIONS", "Quadrillion Carrots");

    /// <summary>Before the game has started anything. Throws if the guard can't be put in place: then no mod.</summary>
    public static void InitGuard(Config cfg)
    {
        if (Hooks.Api.Version < 2) throw new InvalidOperationException("version.dll is older than qcmp.dll: install the mod again");
        _persistent = DefaultPersistent;
        Guard(cfg.SaveDir, cfg.SaveDirSet);
    }

    /// <summary>dir = "" : the player's own saves, nothing guarded. all: every file, else only the world.</summary>
    public static void Guard(string dir, bool all)
    {
        var list = new List<string>();
        if (dir.Length > 0)
            foreach (var root in new[] { DefaultPersistent, _persistent }.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (all) list.AddRange([root + @"\Game\", root + @"\Platform\", root + @".recovery\"]);
                else list.AddRange([root + @"\Game\World", root + @".recovery\Game\World"]);
            }
        fixed (char* p = string.Join('\0', list) + "\0\0")
        {
            int rc = Hooks.Api.GuardPaths(p);
            if (rc != 0) throw new InvalidOperationException($"the save guard failed ({rc})");
        }
        Log.Info(list.Count > 0 ? "save guard: no writes to " + string.Join(", ", list) : "save guard: off, normal saves");
    }

    public static int GuardHits(out string last)
    {
        var buf = stackalloc char[1024];
        buf[0] = '\0';
        int n = Hooks.Api.GuardHits(buf, 1024);
        last = new string(buf);
        return n;
    }

    public static string PersistentPath => _persistent;

    public static void InitHooks() => InitHooks(Unity.PersistentDataPath);

    private static void InitHooks(string persistent) // apart, so harness/names/savecheck can run it on a scratch folder
    {
        _persistent = persistent;
        Guard(Session.SaveRedirect, Session.RedirectAll);
        _fileRecovery = Il2Cpp.Class("TryMyGames.Platform", "TryMyGames.Platform", "FileRecovery");
        _primaryOff = Il2Cpp.FieldOffset(_fileRecovery, "_primary");
        _historyOff = Il2Cpp.FieldOffset(_fileRecovery, "_history");
        _hashOff = Il2Cpp.FieldOffset(_fileRecovery, "_expectedHash");
        // Read returns a tuple: its first argument is where to put it, the object comes second.
        Before("Read", 1, 1);
        Before("Write", 1, 0);
        Before("ArchiveAndReset", 0, 0);
    }

    private static void Before(string name, int argc, int selfArg)
    {
        int rc = Hooks.Api.HookBefore(Il2Cpp.MethodPointer(Il2Cpp.Method(_fileRecovery, name, argc)),
            (nint)(delegate* unmanaged<nint, void>)&Retarget, selfArg);
        if (rc != 0) throw new InvalidOperationException($"hook FileRecovery.{name} = {rc}");
        Log.Info($"hooked FileRecovery.{name}");
    }

    /// <summary>Where a path of the game's own goes right now (the same path if it isn't redirected).</summary>
    public static string Map(string path)
    {
        var dir = Session.SaveRedirect;
        if (dir.Length == 0 || !Session.RedirectAll && !Path.GetFileName(path).StartsWith("World", StringComparison.OrdinalIgnoreCase)) return path;
        var full = Path.GetFullPath(path);
        var root = Path.GetFullPath(_persistent);
        if (full.StartsWith(root + @".recovery\", StringComparison.OrdinalIgnoreCase)) return Path.Combine(dir, "recovery") + full[(root.Length + 9)..];
        if (full.StartsWith(root + @"\", StringComparison.OrdinalIgnoreCase)) return dir + full[root.Length..];
        return path;
    }

    /// <summary>Runs before FileRecovery reads, writes or resets: from any thread of the game.</summary>
    [UnmanagedCallersOnly]
    private static void Retarget(nint self)
    {
        try
        {
            if (self == 0) return;
            lock (Seen)
            {
                var now = Il2Cpp.ReadString(*(nint*)(self + _primaryOff));
                var history = Il2Cpp.ReadString(*(nint*)(self + _historyOff));
                if (now == null || history == null) return;
                var want = Target(now);
                if (want == now) return;
                Seen[now] = Il2Cpp.ReadString(*(nint*)(self + _hashOff));
                Directory.CreateDirectory(Path.GetDirectoryName(want)!);
                Il2Cpp.SetRef(self, _primaryOff, Il2Cpp.NewString(want));
                Il2Cpp.SetRef(self, _historyOff, Il2Cpp.NewString(Target(history)));
                var hash = Seen.GetValueOrDefault(want);
                Il2Cpp.SetRef(self, _hashOff, hash == null ? 0 : Il2Cpp.NewString(hash));
                Retargeted++;
                Log.Info($"save file {now} -> {want}");
            }
        }
        catch (Exception e) { Log.Error("save redirect (the guard still protects the real save)", e); }
    }

    private static string Target(string now)
    {
        var normal = Normal.GetValueOrDefault(now, now);
        var want = Map(normal);
        if (want != normal) Normal[want] = normal;
        return want;
    }
}
