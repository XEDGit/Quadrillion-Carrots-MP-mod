namespace Qcmp;

/// <summary>Settings from QCMP\qcmp.ini, overridable by QCMP_* environment variables (used by the test harness).</summary>
internal sealed class Config
{
    public string Role = "steam";        // off | steam (in-game menu) | host | client (plain UDP)
    public string HostAddress = "127.0.0.1";
    public int Port = 1234;              // UDP game port (host listens here)
    public int ControlPort = 0;           // TCP JSON control port on 127.0.0.1, 0 = disabled
    public string Name = Environment.UserName;
    public bool NameSet;                  // name given in the ini/env (else Steam mode uses the Steam name)
    public int SendRateHz = 20;
    public string Tag = "game";           // used in log file names
    public string SaveDir = "";           // redirect the game's save files here (testing), "" = default
    public bool SaveDirSet;               // save_dir given: every save file goes there (else only the world, for clients)
    public bool AutoJoin = true;          // client: load the host's world from the main menu
    public int WindowWidth, WindowHeight; // force windowed mode at this size (testing), 0 = leave alone
    public int TimeoutSec = 15;           // silence after which another player (or the host) counts as gone
    public string Warning = "";           // a problem with the settings, logged at startup

    public static Config Load(string dir)
    {
        var c = new Config();
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var ini = Path.Combine(dir, "qcmp.ini");
        if (File.Exists(ini))
        {
            foreach (var raw in File.ReadAllLines(ini))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] is '#' or ';' or '[') continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var value = line[(eq + 1)..];
                // "role = steam   # comment": drop a trailing comment (only after whitespace, so paths with # survive).
                var hash = value.IndexOfAny(['#', ';']);
                while (hash > 0 && !char.IsWhiteSpace(value[hash - 1])) hash = value.IndexOfAny(['#', ';'], hash + 1);
                if (hash >= 0 && (hash == 0 || char.IsWhiteSpace(value[hash - 1]))) value = value[..hash];
                values[line[..eq].Trim()] = value.Trim();
            }
        }
        foreach (var key in new[] { "role", "host", "port", "control_port", "name", "send_rate", "tag", "window", "save_dir", "join", "timeout", "save_all" })
        {
            var env = Environment.GetEnvironmentVariable("QCMP_" + key.ToUpperInvariant());
            if (!string.IsNullOrEmpty(env)) values[key] = env;
        }
        if (values.TryGetValue("role", out var v)) c.Role = v.ToLowerInvariant();
        if (c.Role is not ("off" or "steam" or "host" or "client"))
        {
            c.Warning = $"unknown role '{c.Role}' in qcmp.ini (use steam, host, client or off): using steam";
            c.Role = "steam";
        }
        if (values.TryGetValue("host", out v)) c.HostAddress = v;
        if (values.TryGetValue("port", out v) && int.TryParse(v, out var i) && i is > 0 and < 65536) c.Port = i;
        if (values.TryGetValue("control_port", out v) && int.TryParse(v, out i)) c.ControlPort = i;
        if (values.TryGetValue("name", out v) && v.Length > 0) { c.Name = v; c.NameSet = true; }
        if (values.TryGetValue("send_rate", out v) && int.TryParse(v, out i) && i > 0) c.SendRateHz = i;
        if (values.TryGetValue("tag", out v)) c.Tag = v;
        if (values.TryGetValue("timeout", out v) && int.TryParse(v, out i) && i >= 2) c.TimeoutSec = i;
        if (values.TryGetValue("save_dir", out v) && v.Length > 0) { c.SaveDir = v; c.SaveDirSet = true; }
        // save_all = 0: save_dir only takes the world (as for a client in a friend's world); used by the tests.
        if (c.SaveDirSet && values.TryGetValue("save_all", out v) && v is "0" or "off" or "false") c.SaveDirSet = false;
        if (values.TryGetValue("join", out v)) c.AutoJoin = v is not ("0" or "off" or "false");
        // A client's world comes from the host, so keep it away from the player's own single-player save.
        if (c.SaveDir.Length == 0 && c.Role == "client") c.SaveDir = Path.Combine(dir, "client-save");
        if (values.TryGetValue("window", out v))
        {
            var parts = v.ToLowerInvariant().Split('x');
            if (parts.Length == 2 && int.TryParse(parts[0], out var ww) && int.TryParse(parts[1], out var hh)) { c.WindowWidth = ww; c.WindowHeight = hh; }
        }
        return c;
    }

    public override string ToString() =>
        $"role={Role} host={HostAddress} port={Port} control_port={ControlPort} name={Name} send_rate={SendRateHz} save_dir={SaveDir} join={AutoJoin} timeout={TimeoutSec}s";
}
