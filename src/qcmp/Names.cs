using System.Reflection;

namespace Qcmp;

/// <summary>
/// Since the December 2026 expansion the game ships with most of its method names (and some class names) scrambled.
/// The mod keeps asking for the real names; names.txt says what the current build calls them. Fields, Unity messages
/// and most class names are unchanged. The scrambled names can change with every game update: then names.txt has to
/// be made again (NOTES.md, "Scrambled names").
/// </summary>
internal static class Names
{
    private static readonly Dictionary<string, string> Classes = new(), ClassesBack = new();
    private static readonly Dictionary<(string klass, string method), List<(string name, string[] types)>> Methods = new();

    public static void Load()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("names.txt")
                      ?? throw new InvalidOperationException("names.txt is missing from the mod");
        using var r = new StreamReader(s);
        while (r.ReadLine() is { } line)
        {
            var p = line.Split(' ');
            if (p[0] == "c") { Classes[p[1]] = p[2]; ClassesBack[p[2]] = p[1]; }
            else if (p[0] == "m")
            {
                if (!Methods.TryGetValue((p[1], p[2]), out var list)) Methods[(p[1], p[2])] = list = new();
                list.Add((p[3], p.Length > 4 ? p[4].Split(';') : []));
            }
        }
        Log.Info($"names: {Classes.Count} classes, {Methods.Count} methods");
    }

    /// <summary>What this build calls a class ("Namespace.Name"), or null if the table doesn't rename it.</summary>
    public static string? Class(string fullName) => Classes.GetValueOrDefault(fullName);

    /// <summary>The real short name of a class of this build.</summary>
    public static string RealClassName(string ns, string name) =>
        ClassesBack.TryGetValue(ns + "." + name, out var real) ? real[(real.LastIndexOf('.') + 1)..] : name;

    /// <summary>What this build calls a method with this many parameters (as they are now), or null.</summary>
    public static string? Method(string klass, string name, int argc)
    {
        if (Methods.TryGetValue((klass, name), out var list))
            foreach (var (n, types) in list) if (types.Length == argc) return n;
        return null;
    }

    public static string? Method(string klass, string name, string[] paramTypes)
    {
        if (Methods.TryGetValue((klass, name), out var list))
            foreach (var (n, types) in list) if (types.SequenceEqual(paramTypes)) return n;
        return null;
    }
}
