using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmniAutoBinder;

/// <summary>One Omni Connect game profile line (speed, dead zone, walk/run curve, direction).</summary>
public sealed class Tuning
{
    public string Game = "Default";
    public float Multiplier = 1f, MinSpeed = 0f, MinRange = 0f, MaxRange = 1f, MaxSpeed = 0f, Coupling = 0.7f;

    public Tuning Clone() => (Tuning)MemberwiseClone();

    public static Tuning Parse(string line)
    {
        var t = new Tuning();
        var tokens = (line ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i + 1 < tokens.Length; i++)
        {
            string key = tokens[i].ToLowerInvariant(), val = tokens[i + 1];
            if (key == "-game") { t.Game = val; i++; continue; }
            if (!float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out float f)) continue;
            switch (key)
            {
                case "-multiplier": t.Multiplier = f; i++; break;
                case "-minspeed": t.MinSpeed = f; i++; break;
                case "-minrange": t.MinRange = f; i++; break;
                case "-maxrange": t.MaxRange = f; i++; break;
                case "-maxspeed": t.MaxSpeed = f; i++; break;
                case "-omnicoupling": t.Coupling = f; i++; break;
            }
        }
        return t;
    }

    public string ToLine() =>
        $"-game {Game} -multiplier {F(Multiplier)} -minspeed {F(MinSpeed)} -minrange {F(MinRange)} -maxrange {F(MaxRange)} -maxspeed {F(MaxSpeed)} -omnicoupling {F(Coupling)}";

    static string F(float v) => Math.Round(v, 2).ToString("0.##", CultureInfo.InvariantCulture);
}

public enum ProfileKind { None, Official, Yours, Ours }

/// <summary>
/// Reads and writes Omni Connect game profiles (C:\ProgramData\Virtuix\OmniConnect\GameProfile).
/// Only ever writes files in the custom folder. A custom profile counts as "ours" only while its
/// text is exactly what this app last wrote; one you made or edited by hand is yours, and it is
/// never changed unless you move a slider for that game (it is backed up first, and Reset puts it back).
/// Omni Connect polls the active profile file, so changes apply while the game is running.
/// </summary>
public sealed class Tuner
{
    public const string DefaultId = "default";
    public static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Virtuix\OmniConnect");
    static readonly string OfficialDir = Path.Combine(Root, @"GameProfile\official");
    static readonly string CustomDir = Path.Combine(Root, @"GameProfile\custom");
    static readonly string OmniLog = Path.Combine(Root, @"Log\OmniConnect.log");
    static readonly Encoding Ascii = new UTF8Encoding(false);

    readonly string ownFile, backupDir;
    readonly object gate = new();
    JsonObject own;
    Tuning starter;

    public event Action<string> Logged;
    public bool Available => Directory.Exists(OfficialDir);

    public Tuner(string dataDir)
    {
        ownFile = Path.Combine(dataDir, "profiles.json");
        backupDir = Path.Combine(dataDir, @"backups\profiles");
        try { own = JsonNode.Parse(File.ReadAllText(ownFile)) as JsonObject; } catch { }
        own ??= new JsonObject();
    }

    public static string SteamId(string appKey)
    {
        var m = Regex.Match(appKey ?? "", @"^steam\.app\.(\d+)$");
        return m.Success ? m.Groups[1].Value : null;
    }

    static string CustomPath(string id) => Path.Combine(CustomDir, $"profile_{id}.txt");
    static string OfficialPath(string id) => Path.Combine(OfficialDir, $"profile_{id}.txt");

    public ProfileKind Kind(string id)
    {
        lock (gate)
        {
            if (File.Exists(CustomPath(id))) return IsOurs(id) ? ProfileKind.Ours : ProfileKind.Yours;
            return File.Exists(OfficialPath(id)) ? ProfileKind.Official : ProfileKind.None;
        }
    }

    /// <summary>The settings Omni Connect uses for this game right now (same lookup order it uses).</summary>
    public Tuning Effective(string id)
    {
        foreach (var p in new[] { CustomPath(id), OfficialPath(id), CustomPath(DefaultId), OfficialPath(DefaultId) })
            if (File.Exists(p))
                try { return Tuning.Parse(File.ReadAllText(p)); } catch { }
        return new Tuning();
    }

    /// <summary>
    /// Typical settings: the middle value of each setting across Virtuix's own tuned games.
    /// Their bare default (speed 1, no start push) leaves small steps stuck in most games' dead zone.
    /// </summary>
    public Tuning Starter
    {
        get
        {
            if (starter != null) return starter;
            var all = Directory.Exists(OfficialDir)
                ? Directory.GetFiles(OfficialDir, "profile_*.txt").Where(f => !f.EndsWith("profile_default.txt", StringComparison.OrdinalIgnoreCase))
                    .Select(f => { try { return Tuning.Parse(File.ReadAllText(f)); } catch { return null; } }).Where(t => t != null).ToList()
                : new List<Tuning>();
            float Med(Func<Tuning, float> pick, float fallback)
            {
                if (all.Count < 10) return fallback;
                var v = all.Select(pick).OrderBy(x => x).ToList();
                return v[v.Count / 2];
            }
            starter = new Tuning
            {
                Multiplier = Med(t => t.Multiplier, 1.5f),
                MinSpeed = Med(t => t.MinSpeed, 0.2f),
                MinRange = Med(t => t.MinRange, 0f),
                MaxRange = Med(t => t.MaxRange, 1f),
                MaxSpeed = Med(t => t.MaxSpeed, 0f),
                Coupling = Med(t => t.Coupling, 0.7f),
            };
            return starter;
        }
    }

    /// <summary>Gives a Steam game with no profile at all a starter profile. Never touches one that has a profile.</summary>
    public bool EnsureStarter(string id, string name)
    {
        lock (gate)
        {
            if (!Available || id == null || id == DefaultId) return false;
            if (File.Exists(CustomPath(id)) || File.Exists(OfficialPath(id))) return false;
            if ((bool?)own[id]?["noStarter"] == true) return false;   // you reset it: leave it on Virtuix's default
            var t = Starter.Clone();
            t.Game = GameToken(name);
            Write(id, t);
            Log($"Tuning     {name}: starter tuning added (speed {t.Multiplier:0.##}, start push {t.MinSpeed:0.##})");
            return true;
        }
    }

    /// <summary>Saves settings you chose for a game. Backs up a profile you made yourself before replacing it.</summary>
    public void Save(string id, Tuning t, string name)
    {
        lock (gate)
        {
            string path = CustomPath(id);
            if (File.Exists(path) && !IsOurs(id))
            {
                Directory.CreateDirectory(backupDir);
                string bak = Path.Combine(backupDir, $"profile_{id}.txt");
                if (!File.Exists(bak)) File.Copy(path, bak);
                Rec(id)["backup"] = bak;
            }
            if (string.IsNullOrWhiteSpace(t.Game) || t.Game == "Default" && id != DefaultId) t.Game = GameToken(name);
            Write(id, t);
        }
    }

    /// <summary>Undoes this app's profile for a game: deletes it, or puts back the one you had before.</summary>
    public bool Reset(string id, string name)
    {
        lock (gate)
        {
            if (!IsOurs(id)) return false;
            string path = CustomPath(id), bak = (string)own[id]?["backup"];
            if (bak != null && File.Exists(bak)) { File.Copy(bak, path, true); File.Delete(bak); }
            else File.Delete(path);
            own[id] = new JsonObject { ["noStarter"] = true };
            SaveOwn();
            Log($"Tuning     {name}: reset ({(bak != null ? "your own profile put back" : "back to Virtuix's settings")})");
            return true;
        }
    }

    /// <summary>Undoes every profile this app wrote.</summary>
    public int RemoveAll()
    {
        lock (gate)
        {
            int n = 0;
            foreach (var id in own.Select(p => p.Key).ToList())
                if (IsOurs(id) && Reset(id, $"profile_{id}")) n++;
            own.Clear();
            SaveOwn();
            return n;
        }
    }

    /// <summary>The game ID Omni Connect is using now ("default" when no profiled game is running), or null if unknown.</summary>
    public string ActiveGameId()
    {
        try
        {
            if (Process.GetProcessesByName("OmniConnect").Length == 0 || !File.Exists(OmniLog)) return null;
            using var fs = new FileStream(OmniLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long start = Math.Max(0, fs.Length - 256 * 1024);
            fs.Seek(start, SeekOrigin.Begin);
            string tail = new StreamReader(fs).ReadToEnd();
            var m = Regex.Matches(tail, @"Updating game ID to: (\S+)");
            if (m.Count == 0) return null;
            string id = m[^1].Groups[1].Value;
            // SteamVR quitting ends the game, even if Omni Connect hasn't logged the switch back.
            int quit = tail.LastIndexOf("Received VREvent_Quit", StringComparison.Ordinal);
            return quit > m[^1].Index ? DefaultId : id;
        }
        catch { return null; }
    }

    public static string OfficialName(string id)
    {
        try
        {
            string p = OfficialPath(id);
            if (!File.Exists(p)) return null;
            string g = Tuning.Parse(File.ReadAllText(p)).Game;
            return g == "Default" ? null : Regex.Replace(g, @"(?<=[a-z0-9])(?=[A-Z])", " ");
        }
        catch { return null; }
    }

    public string ProfileFile(string id) => File.Exists(CustomPath(id)) ? CustomPath(id) : File.Exists(OfficialPath(id)) ? OfficialPath(id) : null;

    // ------------------------------------------------------------------ helpers

    bool IsOurs(string id)
    {
        string mine = (string)own[id]?["content"];
        if (mine == null || !File.Exists(CustomPath(id))) return false;
        try { return File.ReadAllText(CustomPath(id)).Trim() == mine.Trim(); } catch { return false; }
    }

    void Write(string id, Tuning t)
    {
        Directory.CreateDirectory(CustomDir);
        string line = t.ToLine();
        File.WriteAllText(CustomPath(id), line, Ascii);
        Rec(id)["content"] = line;
        Rec(id).Remove("noStarter");
        SaveOwn();
    }

    JsonObject Rec(string id)
    {
        if (own[id] is not JsonObject r) own[id] = r = new JsonObject();
        return r;
    }

    void SaveOwn()
    {
        try { File.WriteAllText(ownFile, own.ToJsonString(new() { WriteIndented = true })); } catch { }
    }

    static string GameToken(string name)
    {
        string g = Regex.Replace(name ?? "", @"[^A-Za-z0-9:'\-]", "");
        return g.Length == 0 ? "Game" : g;
    }

    void Log(string msg) => Logged?.Invoke($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {msg}");
}
