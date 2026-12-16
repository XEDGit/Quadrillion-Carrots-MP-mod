using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows")]

namespace QcmpSetup;

/// <summary>
/// QCMP-Setup.exe: installs, updates and uninstalls the Quadrillion Carrots multiplayer mod.
///   QCMP-Setup.exe                      ask, find the game through Steam, install / update / uninstall
///   QCMP-Setup.exe /uninstall           uninstall (what Windows' "Installed apps" runs)
///   /S                                  silent: no questions, no message boxes (exit code 0 = done)
///   /D=&lt;game folder&gt;                    the folder with Quadrillion_Carrots.exe (skips the Steam lookup)
///   /noregistry                         don't touch the "Installed apps" entry (tests)
///   /log=&lt;file&gt;                         write what happened to a file
/// Nothing of the game itself is changed: the mod is version.dll next to the exe plus the QCMP folder.
/// A version.dll that isn't ours is kept as version.dll.qcmp-backup and put back on uninstall.
/// </summary>
internal static unsafe class Program
{
    private const string AppId = "5152560";
    private const string ExeName = "Quadrillion_Carrots.exe";
    private const string Title = "Quadrillion Carrots multiplayer mod";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\QCMP";
    private const string Manifest = @"QCMP\install-manifest.json";
    private const string DevManifest = @"QCMP\deploy-manifest.json"; // python harness/qc.py deploy
    // Player data the mod keeps in QCMP: never deleted by an uninstall.
    private static readonly string[] PlayerData = ["client-save", "qcmp-inventory", "qcmp-player-id.txt"];

    private static bool _silent, _noRegistry;
    private static readonly StringBuilder LogText = new();
    private static string? _logPath;

    private static string Version =>
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    [STAThread]
    private static int Main(string[] args)
    {
        bool uninstall = false;
        string? dir = null;
        foreach (var a in args)
        {
            var l = a.ToLowerInvariant();
            if (l is "/s" or "-s" or "/silent") _silent = true;
            else if (l is "/uninstall" or "-uninstall" or "/u") uninstall = true;
            else if (l is "/noregistry") _noRegistry = true;
            else if (l.StartsWith("/d=")) dir = a[3..].Trim('"');
            else if (l.StartsWith("/log=")) _logPath = a[5..].Trim('"');
        }
        try
        {
            return Run(uninstall, dir, args);
        }
        catch (UnauthorizedAccessException e)
        {
            return Fail($"Windows didn't let the setup write to the game folder ({e.Message}).\n\nRight-click QCMP-Setup.exe and choose \"Run as administrator\". If you already did, restart the PC and run the setup before opening the game.");
        }
        catch (IOException e)
        {
            return Fail($"A file is in use or can't be written: {e.Message}\n\nClose the game (and Steam's \"Verify files\", if running) and try again.");
        }
        catch (Exception e)
        {
            return Fail("Something went wrong: " + e);
        }
        finally
        {
            if (_logPath != null) try { File.AppendAllText(_logPath, LogText.ToString()); } catch { }
        }
    }

    private static int Run(bool uninstall, string? dir, string[] args)
    {
        Log($"QCMP setup {Version}, {(uninstall ? "uninstall" : "install")}, args: {string.Join(' ', args)}");
        if (args.Any(a => a.Equals("/find", StringComparison.OrdinalIgnoreCase)))
            return FindGame() is string found ? Done("game: " + found) : Fail("game not found"); // tests: the Steam lookup only
        dir ??= uninstall ? InstalledDir() ?? FindGame() : FindGame();
        if (dir == null || !File.Exists(Path.Combine(dir, ExeName)))
        {
            if (_silent) return Fail(dir == null ? "Quadrillion Carrots not found (pass /D=<game folder>)" : $"no {ExeName} in {dir}");
            Ask("The setup couldn't find Quadrillion Carrots through Steam.\n\nPick the game folder (the one with Quadrillion_Carrots.exe). " +
                "In Steam: right-click the game > Manage > Browse local files.", MB_OK | MB_ICONINFORMATION);
            dir = PickFolder();
            if (dir == null) return Cancelled();
            if (!File.Exists(Path.Combine(dir, ExeName))) return Fail($"There's no {ExeName} in\n{dir}");
        }
        dir = RealCase(Path.GetFullPath(dir));
        Log("game folder: " + dir);

        // Running from the copy inside the game folder (Installed apps > Uninstall): work from a temporary copy,
        // so the QCMP folder can go.
        var self = Environment.ProcessPath!;
        if (self.StartsWith(Path.Combine(dir, "QCMP") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            var tmp = Path.Combine(Path.GetTempPath(), $"QCMP-Setup-{Guid.NewGuid():N}.exe");
            File.Copy(self, tmp);
            var rest = args.Where(a => !a.StartsWith("/d=", StringComparison.OrdinalIgnoreCase)).Append($"/D={dir}").Append("/cleanup");
            var p = Process.Start(new ProcessStartInfo(tmp) { UseShellExecute = false, Arguments = string.Join(' ', rest.Select(Quote)) })!;
            if (_silent) { p.WaitForExit(); return p.ExitCode; }
            return 0;
        }
        bool cleanupSelf = args.Any(a => a.Equals("/cleanup", StringComparison.OrdinalIgnoreCase));

        bool installed = File.Exists(Path.Combine(dir, Manifest)) || File.Exists(Path.Combine(dir, "QCMP", "qcmp.dll"));
        if (!_silent)
        {
            if (uninstall)
            {
                if (Ask($"Remove the multiplayer mod from\n{dir}?\n\nThe game and your saves are not touched.", MB_OKCANCEL | MB_ICONQUESTION) != IDOK)
                    return Cancelled();
            }
            else if (installed)
            {
                var r = Ask($"The multiplayer mod is already installed in\n{dir}\n\nYes: install version {Version} (your settings are kept)\nNo: uninstall it\nCancel: do nothing",
                    MB_YESNOCANCEL | MB_ICONQUESTION);
                if (r == IDCANCEL) return Cancelled();
                uninstall = r == IDNO;
            }
            else if (Ask($"Install the multiplayer mod {Version} into\n{dir}?\n\nNothing of the game itself is changed; the setup can remove the mod again.",
                         MB_OKCANCEL | MB_ICONQUESTION) != IDOK)
                return Cancelled();
        }

        while (Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ExeName)).Length > 0)
        {
            if (_silent) return Fail("Quadrillion Carrots is running: close it first");
            if (Ask("Quadrillion Carrots is running. Close the game, then press Retry.", MB_RETRYCANCEL | MB_ICONWARNING) != IDRETRY)
                return Cancelled();
        }

        RemoveOldFiles(dir);
        int rc = uninstall ? Uninstall(dir) : Install(dir, self);
        if (cleanupSelf) DeleteLater(self);
        return rc;
    }

    // ---------------------------------------------------------------- install

    private static int Install(string dir, string self)
    {
        var m = LoadManifest(dir);
        var qdir = Path.Combine(dir, "QCMP");
        Directory.CreateDirectory(qdir);

        void Place(string rel, byte[] data)
        {
            var path = Path.Combine(dir, rel);
            bool ours = m.Created.Contains(rel) || m.Backups.ContainsKey(rel);
            if (File.Exists(path) && !ours)
            {
                if (File.ReadAllBytes(path).AsSpan().SequenceEqual(data)) { m.Created.Add(rel); return; }
                var bak = rel + ".qcmp-backup";
                File.Copy(path, Path.Combine(dir, bak), overwrite: true);
                m.Backups[rel] = bak;
                Log($"kept the existing {rel} as {bak}");
            }
            else if (!ours) m.Created.Add(rel);
            WriteAtomic(path, data);
            Log("installed " + rel);
        }

        Place("version.dll", Resource("version.dll"));
        Place(@"QCMP\qcmp.dll", Resource("qcmp.dll"));
        Place(@"QCMP\README.txt", Resource("INSTALL.txt"));

        // Settings: a new file, the player's own file as it is, or an old-format one upgraded (keeping their choices).
        var ini = Path.Combine(qdir, "qcmp.ini");
        var template = Encoding.UTF8.GetString(Resource("qcmp.ini"));
        if (!File.Exists(ini))
        {
            WriteAtomic(ini, Encoding.UTF8.GetBytes(template));
            m.Created.Add(@"QCMP\qcmp.ini");
            Log("installed QCMP\\qcmp.ini");
        }
        else
        {
            m.Created.Add(@"QCMP\qcmp.ini");
            var old = File.ReadAllText(ini);
            var upgraded = UpgradeIni(old, template);
            if (upgraded != old)
            {
                File.Copy(ini, ini + ".old", overwrite: true);
                m.Created.Add(@"QCMP\qcmp.ini.old");
                WriteAtomic(ini, Encoding.UTF8.GetBytes(upgraded));
                Log("upgraded QCMP\\qcmp.ini (old one in qcmp.ini.old)");
            }
            else Log("kept QCMP\\qcmp.ini");
        }

        // A copy of the setup for uninstalling later.
        var setupCopy = Path.Combine(qdir, "QCMP-Setup.exe");
        if (!string.Equals(Path.GetFullPath(self), setupCopy, StringComparison.OrdinalIgnoreCase))
        {
            try { File.Copy(self, setupCopy, overwrite: true); }
            catch (IOException e) when (File.Exists(setupCopy)) { Log("kept the old QCMP-Setup.exe (in use): " + e.Message); }
            m.Created.Add(@"QCMP\QCMP-Setup.exe");
        }
        m.Version = Version;
        SaveManifest(dir, m);
        if (!_noRegistry) Register(dir, setupCopy);
        Log("installed " + Version);
        if (!_silent)
            Ask($"The multiplayer mod {Version} is installed.\n\nStart Quadrillion Carrots through Steam: the Multiplayer panel is in the top-right " +
                "corner of the main menu and of the pause menu (Esc).\n\nTo remove it, run this setup again or use Windows' Installed apps.",
                MB_OK | MB_ICONINFORMATION);
        return 0;
    }

    // ---------------------------------------------------------------- uninstall

    private static int Uninstall(string dir)
    {
        var m = LoadManifest(dir);
        foreach (var (rel, bak) in m.Backups)
        {
            var src = Path.Combine(dir, bak);
            if (!File.Exists(src)) continue;
            File.Move(src, Path.Combine(dir, rel), overwrite: true);
            Log($"put back the original {rel}");
        }
        foreach (var rel in m.Created.Where(r => !m.Backups.ContainsKey(r) && !r.EndsWith("QCMP-Setup.exe", StringComparison.OrdinalIgnoreCase)))
            Delete(Path.Combine(dir, rel));
        // Without a manifest (copied by hand), remove the mod's own files.
        Delete(Path.Combine(dir, @"QCMP\qcmp.dll"));
        if (!m.Backups.ContainsKey("version.dll") && LooksLikeOurProxy(Path.Combine(dir, "version.dll"))) Delete(Path.Combine(dir, "version.dll"));
        var qdir = Path.Combine(dir, "QCMP");
        foreach (var f in new[] { "qcmp.ini", "qcmp.ini.old", "README.txt", "boot.log", "install-manifest.json", "deploy-manifest.json" })
            Delete(Path.Combine(qdir, f));
        var setupCopy = Path.Combine(qdir, "QCMP-Setup.exe");
        bool setupLater = false;
        try { Delete(setupCopy); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // It started this uninstall and is still waiting for it: it goes a moment after it exits.
            setupLater = true;
            Log("QCMP-Setup.exe still running: removing it once it exits");
        }
        if (Directory.Exists(Path.Combine(qdir, "logs"))) { Directory.Delete(Path.Combine(qdir, "logs"), recursive: true); Log("removed QCMP\\logs"); }
        bool kept = Directory.Exists(qdir) && Directory.EnumerateFileSystemEntries(qdir).Any(e => !setupLater || !e.Equals(setupCopy, StringComparison.OrdinalIgnoreCase));
        if (setupLater) DeleteLater(setupCopy, kept ? null : qdir);
        else if (Directory.Exists(qdir) && !kept) Directory.Delete(qdir);
        if (!_noRegistry) Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);
        Log("uninstalled" + (kept ? "; kept player data in QCMP" : ""));
        if (!_silent)
            Ask("The multiplayer mod is removed." + (kept
                    ? "\n\nThe QCMP folder still holds your multiplayer data (friends' worlds you played in, your player id); delete it if you don't need it."
                    : ""), MB_OK | MB_ICONINFORMATION);
        return 0;
    }

    /// <summary>Our proxy exports qcmp's loader string; another mod's version.dll won't have it.</summary>
    private static bool LooksLikeOurProxy(string path)
    {
        if (!File.Exists(path)) return false;
        var bytes = File.ReadAllBytes(path);
        var needle = Encoding.Unicode.GetBytes("qcmp.dll");
        return bytes.AsSpan().IndexOf(needle) >= 0 || bytes.AsSpan().IndexOf("qcmp_init"u8) >= 0;
    }

    private static void Delete(string path)
    {
        if (!File.Exists(path)) return;
        File.Delete(path);
        Log("removed " + path);
    }

    // ---------------------------------------------------------------- manifest

    private sealed class InstallManifest
    {
        public string Version = "";
        public readonly HashSet<string> Created = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, string> Backups = new(StringComparer.OrdinalIgnoreCase);
    }

    private static InstallManifest LoadManifest(string dir)
    {
        var m = new InstallManifest();
        // Our own manifest, plus one left by the developers' deploy script (its backups are ours to put back).
        foreach (var rel in new[] { Manifest, DevManifest })
        {
            var path = Path.Combine(dir, rel);
            if (!File.Exists(path)) continue;
            try
            {
                var j = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
                if (j["version"] is JsonNode v) m.Version = v.GetValue<string>();
                if (j["created"] is JsonArray created)
                    foreach (var c in created) m.Created.Add(c!.GetValue<string>());
                if (j["backups"] is JsonObject backups)
                    foreach (var (k, b) in backups) m.Backups[k] = b!.GetValue<string>();
            }
            catch (Exception e) { Log($"ignoring a broken {rel}: {e.Message}"); }
        }
        return m;
    }

    private static void SaveManifest(string dir, InstallManifest m)
    {
        var created = new JsonArray();
        foreach (var c in m.Created.Where(c => !m.Backups.ContainsKey(c)).Order()) created.Add((JsonNode?)JsonValue.Create(c));
        var backups = new JsonObject();
        foreach (var (k, b) in m.Backups) backups[k] = b;
        var j = new JsonObject { ["version"] = m.Version, ["created"] = created, ["backups"] = backups };
        WriteAtomic(Path.Combine(dir, Manifest), Encoding.UTF8.GetBytes(j.ToJsonString(new JsonSerializerOptions { WriteIndented = true })));
        Delete(Path.Combine(dir, DevManifest)); // merged into ours
    }

    // ---------------------------------------------------------------- settings upgrade (same rules as qc.py deploy)

    private static readonly string[] IniKeys = ["role", "host", "port", "name", "control_port", "join", "save_dir"];

    private static Dictionary<string, string> ParseIni(string text)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is '#' or ';' or '[' || !line.Contains('=')) continue;
            var eq = line.IndexOf('=');
            d[line[..eq].Trim().ToLowerInvariant()] = line[(eq + 1)..].Trim();
        }
        return d;
    }

    /// <summary>Settings from before Steam multiplayer (role = off, name = Player hid the panel and the Steam name):
    /// rewrite from the current template, keeping what the player chose. Anything else is the player's: kept.</summary>
    internal static string UpgradeIni(string old, string template)
    {
        if (!old.Contains("# role: off | host | client")) return old;
        var keep = ParseIni(old);
        if (keep.TryGetValue("role", out var role) && role.Equals("off", StringComparison.OrdinalIgnoreCase)) keep.Remove("role");
        if (keep.TryGetValue("name", out var name) && name == "Player") keep.Remove("name");
        var nl = template.Contains("\r\n") ? "\r\n" : "\n";
        var lines = new List<string>();
        foreach (var raw in template.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw;
            var s = raw.Trim();
            if (s.Contains('='))
            {
                var key = s.TrimStart('#').Split('=')[0].Trim().ToLowerInvariant();
                if (IniKeys.Contains(key) && keep.TryGetValue(key, out var v) && (!s.StartsWith('#') || key == "save_dir"))
                    line = $"{key} = {v}";
            }
            lines.Add(line);
        }
        return string.Join(nl, lines).TrimEnd() + nl;
    }

    // ---------------------------------------------------------------- finding the game

    private static string? InstalledDir()
    {
        using var k = Registry.CurrentUser.OpenSubKey(UninstallKey);
        return k?.GetValue("InstallLocation") as string;
    }

    /// <summary>Steam's library folders (libraryfolders.vdf) and the game's app manifest.</summary>
    private static string? FindGame()
    {
        var roots = new List<string>();
        foreach (var (hive, key, value) in new[] {
                     (Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath"),
                     (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
                     (Registry.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath") })
        {
            try
            {
                using var k = hive.OpenSubKey(key);
                if (k?.GetValue(value) is string p && p.Length > 0) roots.Add(Path.GetFullPath(p.Replace('/', '\\')));
            }
            catch (Exception) { }
        }
        roots.Add(@"C:\Program Files (x86)\Steam");
        var libraries = new List<string>();
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            libraries.Add(root);
            var vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdf)) continue;
            foreach (var line in File.ReadAllLines(vdf))
            {
                var parts = line.Split('"', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(p => p.Length > 0).ToArray();
                if (parts.Length == 2 && parts[0].Equals("path", StringComparison.OrdinalIgnoreCase))
                    libraries.Add(parts[1].Replace(@"\\", @"\"));
            }
        }
        foreach (var lib in libraries.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var acf = Path.Combine(lib, "steamapps", $"appmanifest_{AppId}.acf");
            string folder = "Quadrillion Carrots";
            if (File.Exists(acf))
                foreach (var line in File.ReadAllLines(acf))
                {
                    var parts = line.Split('"', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(p => p.Length > 0).ToArray();
                    if (parts.Length == 2 && parts[0].Equals("installdir", StringComparison.OrdinalIgnoreCase)) folder = parts[1];
                }
            var dir = Path.Combine(lib, "steamapps", "common", folder);
            if (File.Exists(Path.Combine(dir, ExeName))) { Log("found the game through Steam: " + dir); return dir; }
        }
        return null;
    }

    // ---------------------------------------------------------------- registry, files

    private static void Register(string dir, string setup)
    {
        using var k = Registry.CurrentUser.CreateSubKey(UninstallKey);
        k.SetValue("DisplayName", Title);
        k.SetValue("DisplayVersion", Version);
        k.SetValue("Publisher", "QCMP");
        k.SetValue("InstallLocation", dir);
        k.SetValue("DisplayIcon", Path.Combine(dir, ExeName));
        k.SetValue("UninstallString", $"\"{setup}\" /uninstall");
        k.SetValue("QuietUninstallString", $"\"{setup}\" /uninstall /S");
        k.SetValue("NoModify", 1, RegistryValueKind.DWord);
        k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        k.SetValue("EstimatedSize", (int)(new FileInfo(setup).Length / 1024 + 4096), RegistryValueKind.DWord);
        Log("registered in Installed apps");
    }

    private static byte[] Resource(string name)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name) ?? throw new InvalidOperationException("setup is missing " + name);
        var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    private static void WriteAtomic(string path, byte[] data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".qcmp-new";
        File.WriteAllBytes(tmp, data);
        if (File.Exists(path)) File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
        try { File.Move(tmp, path, overwrite: true); }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException && File.Exists(path))
        {
            // A program still has the old file loaded (the game's crash handler loads version.dll too and can outlive the
            // game). Windows won't replace a loaded dll, not even for an administrator, but it can be renamed.
            var old = $"{path}.{DateTime.Now.Ticks:x}{OldSuffix}";
            try { File.Move(path, old); }
            catch (Exception) { try { File.Delete(tmp); } catch (Exception) { } throw e; }
            try { File.Move(tmp, path); }
            catch (Exception) { File.Move(old, path); throw; }
            Log($"{Path.GetFileName(path)} was in use: the old one is now {Path.GetFileName(old)}");
        }
    }

    private const string OldSuffix = ".qcmp-old";

    /// <summary>Old files that were in use when they were replaced: gone as soon as nothing uses them any more.</summary>
    private static void RemoveOldFiles(string dir)
    {
        foreach (var d in new[] { dir, Path.Combine(dir, "QCMP") })
            if (Directory.Exists(d))
                foreach (var f in Directory.GetFiles(d, "*" + OldSuffix))
                    try { File.Delete(f); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log("still in use: " + f); }
    }

    private static void DeleteLater(string path, string? emptyDir = null)
    {
        try
        {
            var rd = emptyDir != null ? $" & rmdir \"{emptyDir}\"" : "";
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c ping 127.0.0.1 -n 3 >nul & del /f /q \"{path}\"{rd}")
                { CreateNoWindow = true, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden });
        }
        catch (Exception) { }
    }

    /// <summary>The path as the file system spells it (Steam's registry value is all lower case).</summary>
    private static string RealCase(string path)
    {
        try
        {
            var parts = path.TrimEnd('\\').Split('\\');
            var cur = parts[0].ToUpperInvariant() + "\\";
            foreach (var part in parts.Skip(1))
            {
                var match = new DirectoryInfo(cur).GetDirectories(part).FirstOrDefault();
                cur = Path.Combine(cur, match?.Name ?? part);
            }
            return cur;
        }
        catch (Exception) { return path; }
    }

    private static string Quote(string a) => a.Contains(' ') ? $"\"{a}\"" : a;

    // ---------------------------------------------------------------- UI

    private static void Log(string msg) => LogText.AppendLine($"{DateTime.Now:HH:mm:ss} {msg}");

    private static int Fail(string msg)
    {
        Log("ERROR: " + msg);
        if (!_silent) Ask(msg, MB_OK | MB_ICONERROR);
        return 1;
    }

    private static int Done(string msg)
    {
        Log(msg);
        return 0;
    }

    private static int Cancelled()
    {
        Log("cancelled");
        return 2;
    }

    private const uint MB_OK = 0, MB_OKCANCEL = 1, MB_YESNOCANCEL = 3, MB_RETRYCANCEL = 5,
        MB_ICONERROR = 0x10, MB_ICONQUESTION = 0x20, MB_ICONWARNING = 0x30, MB_ICONINFORMATION = 0x40, MB_SETFOREGROUND = 0x10000;
    private const int IDOK = 1, IDCANCEL = 2, IDRETRY = 4, IDYES = 6, IDNO = 7;

    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int MessageBoxW(nint hwnd, string text, string caption, uint type);

    private static int Ask(string text, uint type) => MessageBoxW(0, text, Title, type | MB_SETFOREGROUND);

    [StructLayout(LayoutKind.Sequential)]
    private struct BrowseInfo
    {
        public nint Owner, Root, DisplayName, Title;
        public uint Flags;
        public nint Callback, Param;
        public int Image;
    }

    [DllImport("shell32", CharSet = CharSet.Unicode)] private static extern nint SHBrowseForFolderW(ref BrowseInfo bi);
    [DllImport("shell32", CharSet = CharSet.Unicode)] private static extern int SHGetPathFromIDListW(nint pidl, char* path);
    [DllImport("ole32")] private static extern void CoTaskMemFree(nint p);
    [DllImport("ole32")] private static extern int CoInitializeEx(nint reserved, uint coinit);

    private static unsafe string? PickFolder()
    {
        CoInitializeEx(0, 2); // apartment threaded, for the shell dialog
        var title = Marshal.StringToHGlobalUni("Pick the Quadrillion Carrots folder (with Quadrillion_Carrots.exe)");
        var display = Marshal.AllocHGlobal(520 * 2);
        try
        {
            var bi = new BrowseInfo { Title = title, DisplayName = display, Flags = 0x1 | 0x40 /* return dirs, new dialog */ };
            var pidl = SHBrowseForFolderW(ref bi);
            if (pidl == 0) return null;
            var buf = stackalloc char[1024];
            var ok = SHGetPathFromIDListW(pidl, buf) != 0;
            CoTaskMemFree(pidl);
            return ok ? new string(buf) : null;
        }
        finally
        {
            Marshal.FreeHGlobal(title);
            Marshal.FreeHGlobal(display);
        }
    }
}
