using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace OmniAutoBinder;

public enum GameStatus { AutoBound, HasOmniBinding, NoMovement, Excluded }

public sealed class GameInfo
{
    public string AppKey;
    public string Name;
    public string Source;
    public GameStatus Status;
    public string Sets = "";
}

/// <summary>
/// Finds VR games SteamVR has seen and gives each one an Omni One binding copied from the
/// game's own left-stick controls. Only ever writes or removes files named auto_omni_*.json
/// and their entries in omnione_profile.json; any other Omni binding (Virtuix's official ones,
/// Omni Game Manager's, hand-made) makes it skip the game.
/// </summary>
public sealed class Binder
{
    public const string OurPrefix = "auto_omni_";

    static readonly Regex SkipApp = new(@"^(openvr\.component\.|system\.(vrwebhelper|systemui|vrmonitor|vrdashboard)|steam\.overlay\.|steam\.client|htc\.|local\.omniautobinder)|overlay", RegexOptions.IgnoreCase);
    static readonly Regex SkipSet = new(@"menu|(^|[_/])ui([_/]|$)|hud|inventory|pause|dialog|keyboard|lobby|spectat|vehicle|driv|flight|plane|boat|turret|cockpit", RegexOptions.IgnoreCase);
    static readonly string[] RefControllers = { "oculus_touch", "knuckles", "frame_controller", "hpmotioncontroller", "holographic_controller", "vive_cosmos_controller", "khr_generic_controller" };
    static readonly string[] KeepInputs = { "position", "position_x", "position_y", "north", "south", "east", "west", "touch" };
    static readonly string[] MoveInputs = { "position", "position_x", "position_y", "north", "south", "east", "west" };
    static readonly JsonDocumentOptions JsonRead = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
    static readonly JsonSerializerOptions JsonWrite = new() { WriteIndented = true };
    static readonly UTF8Encoding Utf8 = new(false);

    public readonly string DataDir, StoreDir, BackupDir, LogFile, ExcludeFile, StateFile;
    public readonly string SteamDir, VrLogs, DriverInput, ProfilePath, DriverBind, OpenXrDir;

    public event Action<string> Logged;
    public readonly Dictionary<string, GameInfo> Games = new(StringComparer.OrdinalIgnoreCase);
    public readonly List<string> NewlyBound = new();
    public DateTime LastBindUtc { get; private set; }
    public DateTime LastScan { get; private set; }
    public bool DriverFound => File.Exists(ProfilePath);

    readonly Dictionary<string, string> manifests = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, long> logOffsets = new();
    readonly Dictionary<string, string> logRemainder = new();
    readonly Dictionary<string, string> names = new(StringComparer.OrdinalIgnoreCase);
    string lastApp, lastSig;
    bool backedUp;
    readonly object gate = new();

    public Binder(string dataDir)
    {
        DataDir = dataDir;
        StoreDir = Path.Combine(dataDir, "bindings");
        BackupDir = Path.Combine(dataDir, "backups");
        LogFile = Path.Combine(dataDir, "OmniAutoBinder.log");
        StateFile = Path.Combine(dataDir, "state.json");
        ExcludeFile = Path.Combine(Path.GetDirectoryName(dataDir)!, "exclude.txt");
        Directory.CreateDirectory(StoreDir);
        Directory.CreateDirectory(BackupDir);

        SteamDir = (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string)?.Replace('/', '\\')
                   ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam");
        string runtime = Path.Combine(SteamDir, @"steamapps\common\SteamVR");
        VrLogs = Path.Combine(SteamDir, "logs");
        try
        {
            string vrpath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"openvr\openvrpaths.vrpath");
            if (File.Exists(vrpath))
            {
                var vp = JsonNode.Parse(File.ReadAllText(vrpath), null, JsonRead);
                runtime = (string)vp?["runtime"]?[0] ?? runtime;
                VrLogs = (string)vp?["log"]?[0] ?? VrLogs;
            }
        }
        catch { /* fall back to Steam defaults */ }

        DriverInput = Path.Combine(runtime, @"drivers\omnione\resources\input");
        ProfilePath = Path.Combine(DriverInput, "omnione_profile.json");
        DriverBind = Path.Combine(DriverInput, "binding");
        OpenXrDir = Path.Combine(SteamDir, @"config\openxr");
        LoadState();
    }

    // ------------------------------------------------------------------ public API

    /// <summary>Looks for new games and keeps our bindings in place. Cheap when nothing changed.</summary>
    public void Scan(bool force = false)
    {
        lock (gate)
        {
            NewlyBound.Clear();
            if (!DriverFound) return;

            ReadServerLogs();
            string sig = Signature();
            if (!force && sig == lastSig) { LastScan = DateTime.Now; return; }

            var excluded = LoadExcluded();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var g in FindOpenXrGames())
            {
                seen.Add(g.App);
                Evaluate(g.App, "OpenXR", "openxr", g.Profile, g.Bindings, g.HasOwnOmni, excluded);
            }
            foreach (var (app, path) in manifests.ToList())
            {
                if (seen.Contains(app)) continue;
                seen.Add(app);
                EvaluateManifest(app, path, excluded);
            }
            RepairStore(seen, excluded);

            SaveState();
            lastSig = Signature();   // after our own writes
            LastScan = DateTime.Now;
        }
    }

    public bool IsExcluded(string app) => LoadExcluded().Contains(app);

    public void SetExcluded(string app, bool exclude)
    {
        lock (gate)
        {
            var list = File.Exists(ExcludeFile) ? File.ReadAllLines(ExcludeFile).ToList() : new List<string> { "# One app key per line. These games get no auto binding." };
            list.RemoveAll(l => l.Trim().Equals(app, StringComparison.OrdinalIgnoreCase));
            if (exclude) list.Add(app);
            File.WriteAllLines(ExcludeFile, list);
            Log(exclude ? $"Excluded    {Name(app)}" : $"Allowed     {Name(app)}");
        }
        Scan(force: true);
    }

    /// <summary>Removes every binding this app made. Leaves all other Omni bindings alone.</summary>
    public int RemoveAll()
    {
        lock (gate)
        {
            if (!DriverFound) return 0;
            var files = Directory.GetFiles(StoreDir, OurPrefix + "*.json").Select(Path.GetFileName)
                .Concat(ReadEntries().Where(e => e.Url.StartsWith("binding/" + OurPrefix, StringComparison.OrdinalIgnoreCase)).Select(e => e.Url[8..]))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var f in files) RemoveFile(f, "removed by you");
            Games.Clear();
            lastSig = null;
            return files.Count;
        }
    }

    public string Name(string app)
    {
        if (names.TryGetValue(app, out var n)) return n;
        n = app;
        var m = Regex.Match(app, @"^steam\.app\.(\d+)$");
        if (m.Success)
        {
            foreach (var lib in SteamLibraries())
            {
                string acf = Path.Combine(lib, "steamapps", $"appmanifest_{m.Groups[1].Value}.acf");
                if (!File.Exists(acf)) continue;
                var nm = Regex.Match(File.ReadAllText(acf), "\"name\"\\s+\"([^\"]+)\"");
                if (nm.Success) { n = nm.Groups[1].Value; break; }
            }
            // Not installed: fall back to the name in Virtuix's official profile, if there is one.
            if (n == app) n = Tuner.OfficialName(m.Groups[1].Value) ?? app;
        }
        else if ((m = Regex.Match(app, @"^system\.generated\.openxr\.(.+)\.([^.]+)\.exe$")).Success)
        {
            n = m.Groups[1].Value == "unity application" ? m.Groups[2].Value : $"{m.Groups[2].Value} ({m.Groups[1].Value})";
        }
        names[app] = n;
        return n;
    }

    public string StoreFileFor(string app) => Path.Combine(StoreDir, SafeName(app));

    // ------------------------------------------------------------------ evaluation

    void Evaluate(string app, string source, string category, string interactionProfile, JsonObject bindings, bool hasOwnOmni, HashSet<string> excluded)
    {
        if (SkipApp.IsMatch(app)) return;
        if (!Games.TryGetValue(app, out var gi)) Games[app] = gi = new GameInfo { AppKey = app, Name = Name(app) };
        gi.Source = source;

        if (excluded.Contains(app)) { gi.Status = GameStatus.Excluded; RemoveIfOurs(app, "excluded"); return; }
        if (hasOwnOmni || HasForeignEntry(app))
        {
            gi.Status = GameStatus.HasOmniBinding;
            RemoveIfOurs(app, "game already has an Omni binding");
            return;
        }
        var binding = bindings == null ? null : BuildBinding(app, category, interactionProfile, bindings, out gi.Sets);
        if (binding == null) { gi.Status = GameStatus.NoMovement; return; }
        gi.Status = GameStatus.AutoBound;
        Install(app, binding, gi.Sets);
    }

    void EvaluateManifest(string app, string path, HashSet<string> excluded)
    {
        if (SkipApp.IsMatch(app) || !File.Exists(path)) return;
        JsonNode m;
        try { m = JsonNode.Parse(File.ReadAllText(path), null, JsonRead); } catch { return; }
        var defaults = (m?["default_bindings"] as JsonArray)?.OfType<JsonObject>().ToList() ?? new();
        bool hasOwn = defaults.Any(d => (string)d["controller_type"] == "omnione");
        JsonObject bindings = null;
        foreach (var ct in RefControllers)
        {
            var db = defaults.FirstOrDefault(d => (string)d["controller_type"] == ct);
            if (db == null) continue;
            string url = ((string)db["binding_url"] ?? "").Replace("file:///", "").Replace('/', '\\');
            string bp = Path.IsPathRooted(url) ? url : Path.Combine(Path.GetDirectoryName(path)!, url);
            if (!File.Exists(bp)) continue;
            try { bindings = JsonNode.Parse(File.ReadAllText(bp), null, JsonRead)?["bindings"] as JsonObject; } catch { continue; }
            if (bindings != null) break;
        }
        Evaluate(app, "SteamVR Input", "steamvr_input", "", bindings, hasOwn, excluded);
    }

    // Our stored bindings: put back after an Omni Connect update wipes the driver folder.
    void RepairStore(HashSet<string> seen, HashSet<string> excluded)
    {
        foreach (var file in Directory.GetFiles(StoreDir, OurPrefix + "*.json"))
        {
            JsonObject b;
            try { b = JsonNode.Parse(File.ReadAllText(file), null, JsonRead) as JsonObject; } catch { continue; }
            string app = (string)b?["app_key"];
            if (app == null || seen.Contains(app)) continue;
            if (!Games.TryGetValue(app, out var gi)) Games[app] = gi = new GameInfo { AppKey = app, Name = Name(app), Source = "Saved" };
            if (excluded.Contains(app)) { gi.Status = GameStatus.Excluded; RemoveIfOurs(app, "excluded"); continue; }
            if (HasForeignEntry(app)) { gi.Status = GameStatus.HasOmniBinding; RemoveIfOurs(app, "game now has an official Omni binding"); continue; }
            gi.Status = GameStatus.AutoBound;
            gi.Sets = string.Join(", ", (b["bindings"] as JsonObject)?.Select(p => p.Key) ?? Array.Empty<string>());
            Install(app, b, gi.Sets);
        }
    }

    // ------------------------------------------------------------------ building a binding

    static JsonObject BuildBinding(string app, string category, string interactionProfile, JsonObject bindings, out string setNames)
    {
        var sets = new JsonObject();
        bool moves = false;
        foreach (var (setName, setNode) in bindings)
        {
            // "gameplay_ui"-style sets are still gameplay; only skip sets that are purely menus, vehicles etc.
            bool skip = SkipSet.IsMatch(setName) && !setName.Contains("gameplay", StringComparison.OrdinalIgnoreCase);
            if (skip || setNode?["sources"] is not JsonArray sources) continue;
            var outArr = new JsonArray();
            foreach (var src in sources.OfType<JsonObject>())
            {
                var c = ConvertSource(src, ref moves);
                if (c != null) outArr.Add(c);
            }
            if (outArr.Count > 0) sets[setName] = new JsonObject { ["sources"] = outArr };
        }
        setNames = string.Join(", ", sets.Select(p => p.Key));
        if (!moves) return null;
        return new JsonObject
        {
            ["action_manifest_version"] = 0,
            ["alias_info"] = new JsonObject(),
            ["app_key"] = app,
            ["bindings"] = sets,
            ["category"] = category,
            ["controller_type"] = "omnione",
            ["description"] = "Made by Omni Auto-Binder from the game's own left-stick controls.",
            ["interaction_profile"] = interactionProfile ?? "",
            ["name"] = "Omni One Binding (auto)",
            ["options"] = new JsonObject { ["returnBindingsWithLeftHand"] = true },
            ["simulated_actions"] = new JsonArray(),
        };
    }

    static JsonObject ConvertSource(JsonObject src, ref bool moves)
    {
        string path = (string)src["path"];
        if (path == null || !Regex.IsMatch(path, "^/user/hand/left/input/(joystick|thumbstick)$")) return null;
        if (src["inputs"] is not JsonObject inputs) return null;

        var keep = new JsonObject();
        foreach (var (name, val) in inputs)
        {
            string output = (string)val?["output"];
            if (output == null || !KeepInputs.Contains(name)) continue;   // clicks dropped: the Omni can't click
            keep[name] = new JsonObject { ["output"] = output };
            if (MoveInputs.Contains(name)) moves = true;
        }
        if (keep.Count == 0) return null;

        string mode = (string)src["mode"];
        var result = new JsonObject { ["inputs"] = keep, ["mode"] = mode, ["path"] = "/user/treadmill/input/joystick" };
        var parameters = src["parameters"] is JsonObject p ? (JsonObject)p.DeepClone() : new JsonObject();
        if (mode == "dpad") parameters["sub_mode"] = "touch";
        if (parameters.Count > 0) result["parameters"] = parameters;
        return result;
    }

    // ------------------------------------------------------------------ finding games

    record OpenXrGame(string App, JsonObject Bindings, string Profile, bool HasOwnOmni);

    // SteamVR writes each OpenXR game's controls to Steam\config\openxr\<appkey>_<controller>_<n>_binding.json
    IEnumerable<OpenXrGame> FindOpenXrGames()
    {
        if (!Directory.Exists(OpenXrDir)) yield break;
        var byApp = new Dictionary<string, List<(FileInfo File, JsonNode Json, string Type)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in new DirectoryInfo(OpenXrDir).GetFiles("*_binding.json"))
        {
            JsonNode j;
            try { j = JsonNode.Parse(File.ReadAllText(f.FullName), null, JsonRead); } catch { continue; }
            string ct = (string)j?["controller_type"];
            if (string.IsNullOrEmpty(ct)) continue;
            int i = f.Name.LastIndexOf("_" + ct + "_", StringComparison.Ordinal);
            if (i <= 0 || !Regex.IsMatch(f.Name[i..], "^_" + Regex.Escape(ct) + @"_\d+_binding\.json$")) continue;
            string app = f.Name[..i];
            if (!byApp.TryGetValue(app, out var list)) byApp[app] = list = new();
            list.Add((f, j, ct));
        }
        foreach (var (app, list) in byApp)
        {
            bool hasOwn = list.Any(x => x.Type == "omnione");
            // One Steam app can be started by different programs over time (the game, a VR mod, a launcher),
            // each with its own controls. Merge every action set seen, newest first, so the Omni works with all of them.
            var refs = list.Where(x => RefControllers.Contains(x.Type))
                           .OrderByDescending(x => x.File.LastWriteTimeUtc)
                           .ThenBy(x => Array.IndexOf(RefControllers, x.Type))
                           .ToList();
            JsonObject bindings = null;
            // Keep naming the preferred controller's profile (Oculus Touch first), as the bindings that are known to work do.
            string profile = refs.OrderBy(x => Array.IndexOf(RefControllers, x.Type)).Select(x => (string)x.Json["interaction_profile"]).FirstOrDefault(p => !string.IsNullOrEmpty(p)) ?? "";
            foreach (var r in refs)
            {
                if (r.Json["bindings"] is not JsonObject b) continue;
                bindings ??= new JsonObject();
                foreach (var (set, node) in b)
                    if (!bindings.ContainsKey(set) && node != null) bindings[set] = node.DeepClone();
            }
            yield return new OpenXrGame(app, bindings, profile, hasOwn);
        }
    }

    // SteamVR Input games: their action manifest path appears in vrserver.txt
    void ReadServerLogs()
    {
        foreach (var name in new[] { "vrserver.previous.txt", "vrserver.txt" })
        {
            string path = Path.Combine(VrLogs, name);
            if (!File.Exists(path)) continue;
            string text;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                long start = logOffsets.GetValueOrDefault(name);
                if (fs.Length < start) { start = 0; logRemainder[name] = ""; }   // log restarted
                if (fs.Length == start) continue;
                fs.Seek(start, SeekOrigin.Begin);
                using var sr = new StreamReader(fs);
                text = logRemainder.GetValueOrDefault(name, "") + sr.ReadToEnd();
                logOffsets[name] = fs.Length;
            }
            catch (IOException) { continue; }

            int lastNl = text.LastIndexOf('\n');
            logRemainder[name] = lastNl < 0 ? text : text[(lastNl + 1)..];
            if (lastNl < 0) continue;

            foreach (var line in text[..lastNl].Split('\n'))
            {
                Match m;
                if ((m = Regex.Match(line, @"SetApplicationPid: Setting app (.+?) PID to")).Success) lastApp = m.Groups[1].Value;
                else if ((m = Regex.Match(line, @"Using action manifest path from init: (file:\S+)")).Success) AddManifest(lastApp, m.Groups[1].Value);
                else if ((m = Regex.Match(line, @"SetActionManifestPath: Remembering call from (.+?): (file:\S+)")).Success) AddManifest(m.Groups[1].Value, m.Groups[2].Value);
            }
        }
    }

    void AddManifest(string app, string url)
    {
        if (string.IsNullOrEmpty(app) || app.StartsWith("system.generated.openxr.", StringComparison.OrdinalIgnoreCase) || SkipApp.IsMatch(app)) return;
        try { manifests[app] = new Uri(url.Trim()).LocalPath; } catch { }
    }

    // ------------------------------------------------------------------ install / remove

    void Install(string app, JsonObject binding, string sets)
    {
        string file = SafeName(app);
        string json = binding.ToJsonString(JsonWrite);
        string store = Path.Combine(StoreDir, file);
        string driver = Path.Combine(DriverBind, file);

        bool isNew = !SameJson(store, binding);
        if (isNew) File.WriteAllText(store, json, Utf8);
        if (!SameJson(driver, binding)) File.WriteAllText(driver, json, Utf8);

        string text = File.ReadAllText(ProfilePath);
        bool registered = Regex.IsMatch(text, "\"binding_url\"\\s*:\\s*\"binding/" + Regex.Escape(file) + "\"");
        if (!registered)
        {
            var rx = new Regex(@"(\})(\s*\]\s*\}\s*)$");
            if (!rx.IsMatch(text)) { Log("omnione_profile.json has an unexpected layout; not editing it."); return; }
            string entry = $"{{ \"app_key\": \"{app.Replace("\\", "\\\\").Replace("\"", "\\\"")}\", \"binding_url\": \"binding/{file}\" }}";
            SaveProfile(rx.Replace(text, "$1,\r\n    " + entry.Replace("$", "$$") + "$2", 1));
        }

        if (isNew || !registered)
        {
            Log($"{(isNew ? "Bound      " : "Restored   ")} {Name(app)}  [{app}]  {sets}");
            NewlyBound.Add(Name(app));
            LastBindUtc = DateTime.UtcNow;
        }
    }

    void RemoveIfOurs(string app, string why)
    {
        string file = SafeName(app);
        bool any = File.Exists(Path.Combine(StoreDir, file)) || File.Exists(Path.Combine(DriverBind, file))
                   || ReadEntries().Any(e => e.Url.Equals("binding/" + file, StringComparison.OrdinalIgnoreCase));
        if (any) RemoveFile(file, why);
    }

    void RemoveFile(string file, string why)
    {
        string text = File.ReadAllText(ProfilePath);
        string updated = Regex.Replace(text, ",\\s*\\{\\s*\"app_key\"\\s*:\\s*\"[^\"]*\"\\s*,\\s*\"binding_url\"\\s*:\\s*\"binding/" + Regex.Escape(file) + "\"\\s*\\}", "");
        if (updated != text) SaveProfile(updated);
        foreach (var f in new[] { Path.Combine(DriverBind, file), Path.Combine(StoreDir, file) })
            if (File.Exists(f)) File.Delete(f);
        Log($"Removed     {file}  ({why})");
    }

    void SaveProfile(string text)
    {
        JsonNode.Parse(text, null, JsonRead);   // never write broken JSON into the driver
        if (!backedUp)
        {
            File.Copy(ProfilePath, Path.Combine(BackupDir, $"omnione_profile-{DateTime.Now:yyyyMMdd-HHmmss}.json"), true);
            foreach (var old in Directory.GetFiles(BackupDir, "omnione_profile-*.json").OrderByDescending(f => f).Skip(10)) File.Delete(old);
            backedUp = true;
        }
        File.WriteAllText(ProfilePath, text, Utf8);
    }

    // ------------------------------------------------------------------ helpers

    record Entry(string App, string Url);

    List<Entry> ReadEntries()
    {
        try
        {
            var arr = JsonNode.Parse(File.ReadAllText(ProfilePath), null, JsonRead)?["default_bindings"] as JsonArray;
            return arr?.OfType<JsonObject>().Select(e => new Entry((string)e["app_key"] ?? "", (string)e["binding_url"] ?? "")).ToList() ?? new();
        }
        catch { return new(); }
    }

    // Any Omni binding for this game that we did not create.
    bool HasForeignEntry(string app) =>
        ReadEntries().Any(e => e.App.Equals(app, StringComparison.OrdinalIgnoreCase) && !e.Url.StartsWith("binding/" + OurPrefix, StringComparison.OrdinalIgnoreCase));

    static bool SameJson(string path, JsonNode node)
    {
        if (!File.Exists(path)) return false;
        try { return JsonNode.DeepEquals(JsonNode.Parse(File.ReadAllText(path), null, JsonRead), node); }
        catch { return false; }
    }

    static string SafeName(string app) => OurPrefix + Regex.Replace(app, @"[^A-Za-z0-9._-]", "_") + ".json";

    HashSet<string> LoadExcluded()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(ExcludeFile))
            foreach (var l in File.ReadAllLines(ExcludeFile))
                if (l.Trim() is { Length: > 0 } t && !t.StartsWith('#')) set.Add(t);
        return set;
    }

    string Signature()
    {
        static string Stamp(string p) => File.Exists(p) ? new FileInfo(p).LastWriteTimeUtc.Ticks.ToString() : "-";
        var sb = new StringBuilder();
        sb.Append(Stamp(ProfilePath)).Append('|').Append(Stamp(ExcludeFile)).Append('|');
        sb.Append(Directory.GetFiles(StoreDir).Length).Append('|').Append(manifests.Count).Append('|');
        if (Directory.Exists(OpenXrDir))
        {
            var files = new DirectoryInfo(OpenXrDir).GetFiles("*_binding.json");
            sb.Append(files.Length).Append('|').Append(files.Length == 0 ? 0 : files.Max(f => f.LastWriteTimeUtc.Ticks));
        }
        return sb.ToString();
    }

    IEnumerable<string> SteamLibraries()
    {
        yield return SteamDir;
        string lf = Path.Combine(SteamDir, @"steamapps\libraryfolders.vdf");
        if (!File.Exists(lf)) yield break;
        foreach (Match m in Regex.Matches(File.ReadAllText(lf), "\"path\"\\s+\"([^\"]+)\""))
            yield return m.Groups[1].Value.Replace(@"\\", @"\");
    }

    void Log(string msg)
    {
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {msg}";
        try { File.AppendAllText(LogFile, line + Environment.NewLine, Utf8); } catch { }
        Logged?.Invoke(line);
    }

    void LoadState()
    {
        try
        {
            if (!File.Exists(StateFile)) return;
            var s = JsonNode.Parse(File.ReadAllText(StateFile), null, JsonRead);
            if (s?["manifests"] is JsonObject m)
                foreach (var (k, v) in m) if ((string)v is string p) manifests[k] = p;
            if ((string)s?["lastBindUtc"] is string t && DateTime.TryParse(t, null, System.Globalization.DateTimeStyles.RoundtripKind, out var d)) LastBindUtc = d;
        }
        catch { }
    }

    void SaveState()
    {
        var m = new JsonObject();
        foreach (var (k, v) in manifests) m[k] = v;
        var s = new JsonObject { ["manifests"] = m, ["lastBindUtc"] = LastBindUtc.ToString("o") };
        try { File.WriteAllText(StateFile, s.ToJsonString(JsonWrite), Utf8); } catch { }
    }
}
