using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Media;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace OmniAutoBinder;

public sealed class MainForm : Form
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunValue = "OmniAutoBinder";
    const int HotkeyId = 0x4F4D;   // Ctrl+Alt+O: calibrate
    const int WM_HOTKEY = 0x0312;

    static readonly Color Accent = Color.FromArgb(30, 142, 62);
    static readonly Color Stopped = Color.FromArgb(107, 114, 128);
    static readonly Color Danger = Color.FromArgb(185, 28, 28);
    static readonly Color Warn = Color.FromArgb(202, 138, 4);
    static readonly Color Muted = Color.FromArgb(90, 90, 90);

    readonly Binder binder;
    readonly OmniPad pad;
    readonly string settingsFile;
    bool watching, busy, allowShow, exiting, trayTipShown, hotkeyOk;

    // VR games tab
    readonly Label statusDot = new(), statusTitle = new(), statusDetail = new();
    readonly Button toggle = new(), scanNow = new(), excludeBtn = new(), allowBtn = new(), openFolder = new(), removeAll = new();
    readonly Panel banner = new();
    readonly Label bannerText = new();
    readonly ListView list = new();
    readonly TextBox log = new();
    readonly CheckBox startWithWindows = new(), watchOnOpen = new();

    // Flat games tab
    readonly Label padDot = new(), padTitle = new(), padDetail = new(), calMessage = new(), speedValue = new();
    readonly Button padToggle = new(), calibrate = new(), resetCal = new();
    readonly CheckBox forwardOnly = new();
    readonly TrackBar speed = new();
    readonly StickView stick = new();

    // Movement tuning tab
    readonly Tuner tuner;
    readonly Label tuneNow = new(), tuneGame = new(), tuneKind = new(), tuneSaved = new();
    readonly ListBox tuneList = new();
    readonly Button tuneReset = new(), tuneOpen = new();
    readonly CheckBox starterOn = new(), followGame = new();
    readonly List<SliderDef> sliders = new();
    readonly System.Windows.Forms.Timer tuneSave = new() { Interval = 400 };
    readonly System.Windows.Forms.Timer tuneTimer = new() { Interval = 2000 };
    string tuneId, lastActive = "?";
    Tuning tuneCur;
    bool tuneLoading, tuneKeysOk;

    sealed record SliderDef(TrackBar Bar, Label Value, Func<Tuning, float> Get, Action<Tuning, float> Set, Func<float, string> Show);
    sealed record TuneItem(string Id, string Name, bool Playing)
    {
        public override string ToString() => (Playing ? "▶  " : "") + Name;
    }

    readonly TabControl tabs = new();
    readonly NotifyIcon tray = new();
    readonly ToolStripMenuItem trayToggle = new(), trayPad = new();
    readonly System.Windows.Forms.Timer timer = new() { Interval = 5000 };
    readonly System.Windows.Forms.Timer padTimer = new() { Interval = 50 };

    public MainForm(Binder binder, bool startHidden)
    {
        this.binder = binder;
        pad = new OmniPad(binder.DataDir);
        tuner = new Tuner(binder.DataDir);
        settingsFile = Path.Combine(binder.DataDir, "settings.json");
        allowShow = !startHidden;

        AutoScaleDimensions = new SizeF(96f, 96f);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "Omni Auto-Binder";
        Font = new Font("Segoe UI", 11f);
        BackColor = Color.White;
        MinimumSize = new Size(960, 720);
        Size = new Size(1180, 880);
        StartPosition = FormStartPosition.CenterScreen;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        tabs.Dock = DockStyle.Fill;
        tabs.Font = new Font("Segoe UI Semibold", 12f);
        tabs.Padding = new Point(18, 6);
        var vrTab = new TabPage("VR games (auto bindings)") { BackColor = Color.White };
        var tuneTab = new TabPage("Movement tuning") { BackColor = Color.White };
        var flatTab = new TabPage("Flat games (Xbox controller)") { BackColor = Color.White };
        tabs.TabPages.Add(vrTab);
        tabs.TabPages.Add(tuneTab);
        tabs.TabPages.Add(flatTab);
        Controls.Add(tabs);

        BuildVrTab(vrTab);
        BuildTuneTab(tuneTab);
        BuildFlatTab(flatTab);
        BuildTray();
        _ = Handle;   // so log lines from the first scan can be shown even while hidden in the tray

        binder.Logged += line => { if (IsHandleCreated) BeginInvoke(() => AppendLog(line)); };
        pad.Logged += line =>
        {
            try { File.AppendAllText(binder.LogFile, line + Environment.NewLine); } catch { }
            if (IsHandleCreated) BeginInvoke(() => AppendLog(line));
        };
        tuner.Logged += line =>
        {
            try { File.AppendAllText(binder.LogFile, line + Environment.NewLine); } catch { }
            if (IsHandleCreated) BeginInvoke(() => AppendLog(line));
        };
        tuneSave.Tick += (_, _) => FlushTune();
        tuneTimer.Tick += (_, _) => RefreshActiveGame();
        pad.Calibrated += () => BeginInvoke(() =>
        {
            WriteSetting("padOffset", pad.OffsetDegrees);
            SystemSounds.Asterisk.Play();
        });
        timer.Tick += (_, _) => RunScan(false);
        padTimer.Tick += (_, _) => RefreshPad();

        LoadRecentLog();
        startWithWindows.Checked = Registry.CurrentUser.OpenSubKey(RunKey)?.GetValue(RunValue) != null;
        watchOnOpen.Checked = ReadSetting("watchOnOpen", true);
        pad.OffsetDegrees = ReadSetting("padOffset", 0f);
        pad.ForwardOnly = forwardOnly.Checked = ReadSetting("padForwardOnly", false);
        speed.Value = Math.Clamp((int)Math.Round(ReadSetting("padSpeed", 1f) * 100), speed.Minimum, speed.Maximum);
        pad.Speed = speed.Value / 100f;
        UpdateSpeedLabel();
        starterOn.Checked = ReadSetting("starterTuning", true);
        followGame.Checked = ReadSetting("followGame", true);
        starterOn.CheckedChanged += (_, _) => { WriteSetting("starterTuning", starterOn.Checked); if (starterOn.Checked) RunScan(true); };
        followGame.CheckedChanged += (_, _) => { WriteSetting("followGame", followGame.Checked); lastActive = "?"; RefreshActiveGame(); };
        tuneTimer.Start();

        if (startHidden || watchOnOpen.Checked) SetWatching(true);
        else { RunScan(true); RefreshUi(); }
        RefreshPad();
        RefreshActiveGame();
    }

    // ------------------------------------------------------------------ VR games tab

    void BuildVrTab(TabPage page)
    {
        // Plain docking (no auto-sized table rows): the list and log always fill the window.
        // Controls added later dock first, so the order below is: list, buttons, log, options, banner, header.
        page.Padding = new Padding(16, 12, 16, 12);

        var split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Horizontal,
            SplitterWidth = 8,
            Panel1MinSize = 150,
            Panel2MinSize = 90,
        };
        page.Controls.Add(split);

        list.Dock = DockStyle.Fill;
        list.View = View.Details;
        list.FullRowSelect = true;
        list.HeaderStyle = ColumnHeaderStyle.Nonclickable;
        list.BorderStyle = BorderStyle.FixedSingle;
        list.Font = new Font("Segoe UI", 12.5f);
        list.SmallImageList = new ImageList { ImageSize = new Size(1, 36) };   // taller, easier-to-read rows
        list.Columns.Add("Game", 330);
        list.Columns.Add("Omni movement", 300);
        list.Columns.Add("Type", 150);
        list.Columns.Add("SteamVR app key", 420);
        list.SelectedIndexChanged += (_, _) => UpdateSelectionButtons();
        list.DoubleClick += (_, _) => OpenSelectedBinding();
        split.Panel1.Controls.Add(list);

        var gameButtons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 52, WrapContents = false, Padding = new Padding(0, 8, 0, 0) };
        Setup(scanNow, "Scan now", (_, _) => RunScan(true));
        Setup(excludeBtn, "Don't bind this game", (_, _) => SetSelectedExcluded(true));
        Setup(allowBtn, "Bind this game again", (_, _) => SetSelectedExcluded(false));
        Setup(openFolder, "Open data folder", (_, _) => Process.Start("explorer.exe", binder.DataDir));
        gameButtons.Controls.AddRange(new Control[] { scanNow, excludeBtn, allowBtn, openFolder });
        split.Panel1.Controls.Add(gameButtons);

        log.Dock = DockStyle.Fill;
        log.Multiline = true;
        log.ReadOnly = true;
        log.ScrollBars = ScrollBars.Vertical;
        log.BackColor = Color.FromArgb(248, 248, 248);
        log.Font = new Font("Consolas", 11.5f);
        log.BorderStyle = BorderStyle.FixedSingle;
        split.Panel2.Controls.Add(log);
        split.Panel2.Controls.Add(new Label { Text = "Activity log  (drag the bar above to resize)", Dock = DockStyle.Top, Height = 26, ForeColor = Muted });
        // Give the game list about 60% once the window has its real size.
        page.Layout += (_, _) => { if (split.Height > 300 && split.Tag == null) { split.SplitterDistance = (int)(split.Height * 0.6); split.Tag = true; } };

        var options = new Panel { Dock = DockStyle.Bottom, Height = 50, Padding = new Padding(0, 10, 0, 0) };
        var checks = new FlowLayoutPanel { WrapContents = false, Dock = DockStyle.Fill };
        startWithWindows.Text = "Start with Windows (in the tray)";
        startWithWindows.AutoSize = true;
        startWithWindows.CheckedChanged += (_, _) => SetStartWithWindows(startWithWindows.Checked);
        watchOnOpen.Text = "Start watching when the app opens";
        watchOnOpen.AutoSize = true;
        watchOnOpen.CheckedChanged += (_, _) => WriteSetting("watchOnOpen", watchOnOpen.Checked);
        checks.Controls.Add(startWithWindows);
        checks.Controls.Add(watchOnOpen);
        Setup(removeAll, "Remove all auto bindings…", (_, _) => RemoveAllBindings());
        removeAll.ForeColor = Danger;
        removeAll.AutoSize = false;
        removeAll.Width = 250;
        removeAll.Dock = DockStyle.Right;
        options.Controls.Add(checks);
        options.Controls.Add(removeAll);
        page.Controls.Add(options);

        banner.BackColor = Color.FromArgb(255, 244, 206);
        banner.Dock = DockStyle.Top;
        banner.Height = 42;
        banner.Padding = new Padding(12, 0, 12, 0);
        bannerText.Dock = DockStyle.Fill;
        bannerText.TextAlign = ContentAlignment.MiddleLeft;
        bannerText.AutoEllipsis = true;
        banner.Controls.Add(bannerText);
        banner.Visible = false;
        page.Controls.Add(banner);

        var header = Header(statusDot, statusTitle, statusDetail, toggle, (_, _) => SetWatching(!watching));
        header.Padding = new Padding(0, 0, 0, 12);
        page.Controls.Add(header);

        var tips = new ToolTip();
        tips.SetToolTip(toggle, "Stopping only stops looking for new games. Bindings already made keep working.");
        tips.SetToolTip(excludeBtn, "Remove this game's auto binding and never make one for it.");
        tips.SetToolTip(removeAll, "Stops watching and removes every binding this app made. Virtuix's own bindings are never touched.");
        tips.SetToolTip(list, "Double-click a game to open its binding file.");
    }

    // ------------------------------------------------------------------ Movement tuning tab

    void BuildTuneTab(TabPage page)
    {
        // Docking order: settings (fill), game list (left), options (bottom), header (top).
        page.Padding = new Padding(16, 12, 16, 12);

        var right = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(22, 0, 0, 0) };
        var flow = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Dock = DockStyle.Top };
        tuneGame.Font = new Font("Segoe UI Semibold", 16f);
        tuneGame.AutoSize = true;
        tuneKind.AutoSize = true;
        tuneKind.MaximumSize = new Size(640, 0);
        tuneKind.ForeColor = Muted;
        tuneKind.Margin = new Padding(3, 2, 3, 6);
        flow.Controls.Add(tuneGame);
        flow.Controls.Add(tuneKind);

        AddSlider(flow, "Speed", "How fast you move in the game for the same pace on the Omni.",
            30, 300, t => t.Multiplier, (t, v) => t.Multiplier = v, v => $"{v:0.00}×");
        AddSlider(flow, "Start push", "Raise it if slow or small steps don't move you, or movement stutters (the game's stick dead zone).",
            0, 60, t => t.MinSpeed, (t, v) => t.MinSpeed = v, v => $"{v:0.00}");
        AddSlider(flow, "Walk gentleness", "Raise it if you hit full speed too easily while walking.",
            0, 60, t => t.MinRange, (t, v) => t.MinRange = v, v => $"{v:0.00}");
        AddSlider(flow, "Full speed at", "Lower it if jogging never reaches the game's run speed.",
            40, 100, t => t.MaxRange, (t, v) => t.MaxRange = v, v => $"{v:0.00}");
        AddSlider(flow, "Top speed limit", "Lower it if jogging makes you go too fast. All the way right = no limit.",
            10, 100, t => t.MaxSpeed <= 0 ? 1f : t.MaxSpeed, (t, v) => t.MaxSpeed = v >= 0.995f ? 0f : v, v => v >= 0.995f ? "off" : $"{v:0.00}");
        AddSlider(flow, "Direction", "Right: you move where your body faces. Left: where you look. Move it right if you drift toward where you look.",
            0, 100, t => t.Coupling, (t, v) => t.Coupling = v, v => $"{v:0.00}" + (v >= 0.85f ? " body" : v <= 0.3f ? " head" : ""));

        var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 16, 0, 0) };
        Setup(tuneReset, "Reset to Virtuix's settings", (_, _) => ResetTune());
        Setup(tuneOpen, "Open profile file", (_, _) => { string f = tuneId == null ? null : tuner.ProfileFile(tuneId); if (f != null) Process.Start("notepad.exe", $"\"{f}\""); });
        buttons.Controls.Add(tuneReset);
        buttons.Controls.Add(tuneOpen);
        flow.Controls.Add(buttons);
        tuneSaved.AutoSize = true;
        tuneSaved.MaximumSize = new Size(640, 0);
        tuneSaved.ForeColor = Accent;
        tuneSaved.Margin = new Padding(3, 8, 3, 0);
        flow.Controls.Add(tuneSaved);
        right.Controls.Add(flow);
        page.Controls.Add(right);

        var left = new Panel { Dock = DockStyle.Left, Width = 400 };
        tuneList.Dock = DockStyle.Fill;
        tuneList.Font = new Font("Segoe UI", 12.5f);
        tuneList.DrawMode = DrawMode.OwnerDrawFixed;
        tuneList.ItemHeight = 36;
        tuneList.IntegralHeight = false;
        tuneList.BorderStyle = BorderStyle.FixedSingle;
        tuneList.DrawItem += (_, e) =>
        {
            if (e.Index < 0) return;
            e.DrawBackground();
            var it = (TuneItem)tuneList.Items[e.Index];
            bool sel = (e.State & DrawItemState.Selected) != 0;
            var color = sel ? SystemColors.HighlightText : it.Playing ? Accent : ForeColor;
            TextRenderer.DrawText(e.Graphics, it.ToString(), e.Font, new Rectangle(e.Bounds.X + 8, e.Bounds.Y, e.Bounds.Width - 8, e.Bounds.Height),
                color, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        };
        tuneList.SelectedIndexChanged += (_, _) => { if (tuneList.SelectedItem is TuneItem it && it.Id != tuneId) LoadTune(it.Id); };
        left.Controls.Add(tuneList);
        left.Controls.Add(new Label { Text = "Games  (▶ = playing now)", Dock = DockStyle.Top, Height = 28, ForeColor = Muted });
        page.Controls.Add(left);

        var options = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 50, WrapContents = false, Padding = new Padding(0, 10, 0, 0) };
        followGame.Text = "Jump to the game I'm playing";
        followGame.AutoSize = true;
        starterOn.Text = "Give games without a Virtuix profile a starter tuning";
        starterOn.AutoSize = true;
        options.Controls.Add(followGame);
        options.Controls.Add(starterOn);
        page.Controls.Add(options);

        var header = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(0, 0, 0, 12) };
        header.Controls.Add(new Label { Text = "Movement tuning", Font = new Font("Segoe UI Semibold", 18f), AutoSize = true });
        tuneNow.AutoSize = true;
        tuneNow.MaximumSize = new Size(1100, 0);
        tuneNow.Font = new Font("Segoe UI Semibold", 12f);
        header.Controls.Add(tuneNow);
        header.Controls.Add(new Label
        {
            AutoSize = true,
            MaximumSize = new Size(1100, 0),
            ForeColor = Muted,
            Text = "Omni Connect applies changes right away, even mid-game. In the headset: Ctrl+Alt+= / Ctrl+Alt+- for speed, " +
                   "Ctrl+Alt+] / Ctrl+Alt+[ for start push (you'll hear a higher or lower beep).",
        });
        page.Controls.Add(header);

        var tips = new ToolTip();
        tips.SetToolTip(starterOn, "Uses the typical values from Virtuix's own tuned games. Never replaces an official profile or one you made. Turning it off keeps the ones already added.");
        tips.SetToolTip(tuneReset, "Removes this app's profile for the game (or puts back the one you had before).");
    }

    void AddSlider(Control parent, string name, string hint, int min, int max, Func<Tuning, float> get, Action<Tuning, float> set, Func<float, string> show)
    {
        var box = new TableLayoutPanel { ColumnCount = 3, RowCount = 2, AutoSize = true, Margin = new Padding(0, 12, 0, 0) };
        box.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 210));
        box.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 330));
        box.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var label = new Label { Text = name, Font = new Font("Segoe UI Semibold", 12f), AutoSize = true, Margin = new Padding(0, 6, 8, 0) };
        var bar = new TrackBar { Minimum = min, Maximum = max, Width = 330, TickStyle = TickStyle.None, SmallChange = 1, LargeChange = 5, AutoSize = true };
        var value = new Label { AutoSize = true, Font = new Font("Segoe UI Semibold", 12f), Margin = new Padding(8, 6, 0, 0), MinimumSize = new Size(90, 0) };
        var hintLabel = new Label { Text = hint, AutoSize = true, ForeColor = Muted, MaximumSize = new Size(620, 0), Margin = new Padding(0, 0, 0, 4) };
        box.Controls.Add(label, 0, 0);
        box.Controls.Add(bar, 1, 0);
        box.Controls.Add(value, 2, 0);
        box.Controls.Add(hintLabel, 0, 1);
        box.SetColumnSpan(hintLabel, 3);
        parent.Controls.Add(box);
        var def = new SliderDef(bar, value, get, set, show);
        sliders.Add(def);
        bar.ValueChanged += (_, _) =>
        {
            value.Text = show(bar.Value / 100f);
            if (tuneLoading || tuneCur == null) return;
            set(tuneCur, bar.Value / 100f);
            tuneSaved.Text = "";
            tuneSave.Stop();
            tuneSave.Start();
        };
    }

    string TuneName(string id) => id == Tuner.DefaultId ? "All other games (Virtuix default)" : binder.Name("steam.app." + id);

    void RefreshTuneList()
    {
        var items = new List<TuneItem> { new(Tuner.DefaultId, TuneName(Tuner.DefaultId), lastActive == Tuner.DefaultId) };
        var ids = binder.Games.Keys.Select(Tuner.SteamId).Where(i => i != null).ToHashSet();
        if (lastActive != null && lastActive != "?" && lastActive != Tuner.DefaultId) ids.Add(lastActive);
        items.AddRange(ids.Select(i => new TuneItem(i, TuneName(i), i == lastActive)).OrderBy(i => !i.Playing).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase));

        string keep = tuneId;
        tuneLoading = true;
        tuneList.BeginUpdate();
        tuneList.Items.Clear();
        foreach (var it in items) tuneList.Items.Add(it);
        int idx = items.FindIndex(i => i.Id == keep);
        tuneList.SelectedIndex = idx >= 0 ? idx : -1;
        tuneList.EndUpdate();
        tuneLoading = false;
        if (keep == null && items.Count > 0) tuneList.SelectedIndex = 0;
    }

    void RefreshActiveGame()
    {
        if (!tuner.Available) { tuneNow.Text = "Omni Connect's game profiles weren't found. Install Omni Connect for PC."; tuneNow.ForeColor = Danger; return; }
        string active = tuner.ActiveGameId();
        if (active == lastActive) return;
        lastActive = active;
        tuneNow.ForeColor = active == null || active == Tuner.DefaultId ? Muted : Accent;
        tuneNow.Text = active == null ? "Omni Connect isn't running, or hasn't seen a game yet."
            : active == Tuner.DefaultId ? "No game with its own Steam profile is running. Non-Steam games (like BetterVR) use “All other games”."
            : $"Playing now: {TuneName(active)}. Changes apply right away.";
        RefreshTuneList();
        if (followGame.Checked && active != null && active != tuneId)
        {
            int idx = tuneList.Items.Cast<TuneItem>().ToList().FindIndex(i => i.Id == active);
            if (idx >= 0) tuneList.SelectedIndex = idx;
        }
    }

    void LoadTune(string id)
    {
        FlushTune();
        tuneId = id;
        tuneCur = tuner.Effective(id).Clone();
        tuneLoading = true;
        foreach (var s in sliders)
        {
            s.Bar.Value = Math.Clamp((int)Math.Round(s.Get(tuneCur) * 100), s.Bar.Minimum, s.Bar.Maximum);
            s.Value.Text = s.Show(s.Bar.Value / 100f);
        }
        tuneLoading = false;
        tuneGame.Text = TuneName(id);
        tuneSaved.Text = "";
        UpdateTuneKind();
    }

    void UpdateTuneKind()
    {
        if (tuneId == null) return;
        var kind = tuner.Kind(tuneId);
        tuneKind.Text = tuneId == Tuner.DefaultId
            ? "Used by every game with no profile of its own, including non-Steam games like BetterVR. " +
              (kind == ProfileKind.None ? "These are Virtuix's default settings." : kind == ProfileKind.Ours ? "Changed here." : "Changes here replace your own default (a backup is kept).")
            : kind switch
            {
                ProfileKind.Ours => "Tuning made by this app. Reset goes back to Virtuix's settings.",
                ProfileKind.Yours => "Your own custom profile. Moving a slider saves over it; a backup is kept and Reset puts it back.",
                ProfileKind.Official => "Virtuix's official tuning. Moving a slider saves your own copy; Reset goes back to Virtuix's.",
                _ => "No profile yet, so this game uses the “All other games” settings. Moving a slider gives it its own.",
            };
        tuneReset.Enabled = kind == ProfileKind.Ours;
        tuneOpen.Enabled = tuner.ProfileFile(tuneId) != null;
        foreach (var s in sliders) s.Bar.Enabled = tuner.Available;
    }

    void FlushTune()
    {
        if (!tuneSave.Enabled) return;
        tuneSave.Stop();
        if (tuneId == null || tuneCur == null) return;
        try
        {
            tuner.Save(tuneId, tuneCur, TuneName(tuneId));
            tuneSaved.Text = $"Saved at {DateTime.Now:HH:mm:ss}." + (tuneId == lastActive ? " Omni Connect is using it now." : " It's used the next time the game starts.");
        }
        catch (Exception ex) { tuneSaved.Text = "Couldn't save: " + ex.Message; }
        UpdateTuneKind();
    }

    void ResetTune()
    {
        if (tuneId == null) return;
        tuneSave.Stop();
        tuner.Reset(tuneId, TuneName(tuneId));
        LoadTune(tuneId);
        tuneSaved.Text = "Reset.";
    }

    // Ctrl+Alt+= / - : speed; Ctrl+Alt+] / [ : start push. Acts on the game Omni Connect is using now.
    void HotkeyTune(int which)
    {
        string id = tuner.Available ? tuner.ActiveGameId() : null;
        if (id == null) { SystemSounds.Hand.Play(); return; }
        FlushTune();
        var t = id == tuneId && tuneCur != null ? tuneCur : tuner.Effective(id).Clone();
        float level;
        string what;
        if (which < 2)
        {
            t.Multiplier = (float)Math.Round(Math.Clamp(t.Multiplier + (which == 0 ? 0.1f : -0.1f), 0.3f, 3f), 2);
            level = t.Multiplier / 3f;
            what = $"speed {t.Multiplier:0.00}×";
        }
        else
        {
            t.MinSpeed = (float)Math.Round(Math.Clamp(t.MinSpeed + (which == 2 ? 0.05f : -0.05f), 0f, 0.6f), 2);
            level = t.MinSpeed / 0.6f;
            what = $"start push {t.MinSpeed:0.00}";
        }
        tuner.Save(id, t, TuneName(id));
        int freq = 350 + (int)(level * 1000);
        Task.Run(() => { try { Console.Beep(freq, 140); } catch { } });
        AppendLog($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  Tuning     {TuneName(id)}: {what} (hotkey)");
        if (id == tuneId) LoadTune(id);
    }

    // ------------------------------------------------------------------ Flat games tab

    void BuildFlatTab(TabPage page)
    {
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(16, 12, 16, 12), Font = Font };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        page.Controls.Add(root);

        root.Controls.Add(Header(padDot, padTitle, padDetail, padToggle, (_, _) => SetPad(!pad.IsOn)));

        // Calibrate.
        var calRow = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Margin = new Padding(0, 6, 0, 14) };
        calRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        calRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        StyleButton(calibrate, Color.FromArgb(37, 99, 235), Color.White, 18f);
        calibrate.Text = "Calibrate";
        calibrate.Size = new Size(260, 78);
        calibrate.Margin = new Padding(0, 0, 18, 0);
        calibrate.Click += (_, _) => StartCalibration();
        var calText = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Dock = DockStyle.Fill };
        var how = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(760, 0),
            Font = new Font("Segoe UI", 12f),
            Text = "Face the way you want to walk in the game, press Calibrate, then take 3–4 steps straight forward.\n" +
                   "In the headset: Ctrl+Alt+O on the keyboard, or long-press the left thumbstick.",
        };
        calMessage.AutoSize = true;
        calMessage.MaximumSize = new Size(760, 0);
        calMessage.Font = new Font("Segoe UI Semibold", 12f);
        calMessage.Margin = new Padding(3, 8, 3, 0);
        calText.Controls.Add(how);
        calText.Controls.Add(calMessage);
        calRow.Controls.Add(calibrate, 0, 0);
        calRow.Controls.Add(calText, 1, 0);
        root.Controls.Add(calRow);

        // Live stick + options.
        var mid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2 };
        mid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 360));
        mid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        stick.Dock = DockStyle.Fill;
        stick.Margin = new Padding(0, 0, 20, 0);
        mid.Controls.Add(stick, 0, 0);

        var opts = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, Dock = DockStyle.Fill, AutoScroll = true };
        var legend = new Label { AutoSize = true, MaximumSize = new Size(620, 0), ForeColor = Muted, Text = "Gray dot: what the Omni sends.  Green dot: the Xbox controller's left stick (after calibration and speed)." };
        forwardOnly.Text = "Speed only: walking always pushes the stick forward (steer with the mouse or right stick)";
        forwardOnly.AutoSize = true;
        forwardOnly.MaximumSize = new Size(620, 0);
        forwardOnly.Margin = new Padding(3, 16, 3, 3);
        forwardOnly.CheckedChanged += (_, _) => { pad.ForwardOnly = forwardOnly.Checked; WriteSetting("padForwardOnly", forwardOnly.Checked); };
        var speedLabel = new Label { AutoSize = true, Text = "Speed", Margin = new Padding(3, 18, 3, 0) };
        var speedRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        speed.Minimum = 50;
        speed.Maximum = 200;
        speed.TickFrequency = 25;
        speed.SmallChange = 5;
        speed.LargeChange = 25;
        speed.Width = 360;
        speed.ValueChanged += (_, _) => { pad.Speed = speed.Value / 100f; UpdateSpeedLabel(); WriteSetting("padSpeed", pad.Speed); };
        speedValue.AutoSize = true;
        speedValue.Font = new Font("Segoe UI Semibold", 12f);
        speedValue.Margin = new Padding(6, 8, 3, 3);
        speedRow.Controls.Add(speed);
        speedRow.Controls.Add(speedValue);
        Setup(resetCal, "Reset calibration", (_, _) =>
        {
            pad.OffsetDegrees = 0;
            WriteSetting("padOffset", 0f);
            AppendLog($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  Calibration reset (no forward correction).");
        });
        resetCal.Margin = new Padding(3, 16, 3, 3);
        opts.Controls.AddRange(new Control[] { legend, forwardOnly, speedLabel, speedRow, resetCal });
        mid.Controls.Add(opts, 1, 0);
        root.Controls.Add(mid);

        var note = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(1100, 0),
            ForeColor = Muted,
            Margin = new Padding(3, 12, 3, 0),
            Text = "Needs SteamVR and Omni Connect running. Games see a normal Xbox 360 controller; turn this off when you play a VR game, " +
                   "or the game may get walking from both the controller and the Omni binding. Speed and direction tuning from Omni Connect still apply.",
        };
        root.Controls.Add(note);
    }

    TableLayoutPanel Header(Label dot, Label title, Label detail, Button button, EventHandler click)
    {
        var header = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, Margin = new Padding(0, 0, 0, 10) };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        dot.Text = "●";
        dot.Font = new Font("Segoe UI", 22f);
        dot.AutoSize = true;
        dot.Margin = new Padding(0, 0, 8, 0);
        var texts = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Dock = DockStyle.Fill };
        title.Font = new Font("Segoe UI Semibold", 18f);
        title.AutoSize = true;
        detail.ForeColor = Muted;
        detail.AutoSize = true;
        detail.MaximumSize = new Size(760, 0);
        texts.Controls.Add(title);
        texts.Controls.Add(detail);
        StyleButton(button, Accent, Color.White, 16f);
        button.Size = new Size(170, 58);
        button.Anchor = AnchorStyles.Right;
        button.Click += click;
        header.Controls.Add(dot, 0, 0);
        header.Controls.Add(texts, 1, 0);
        header.Controls.Add(button, 2, 0);
        return header;
    }

    static void StyleButton(Button b, Color back, Color fore, float size)
    {
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderSize = 0;
        b.BackColor = back;
        b.ForeColor = fore;
        b.Font = new Font("Segoe UI Semibold", size);
        b.Cursor = Cursors.Hand;
    }

    static void Setup(Button b, string text, EventHandler click)
    {
        b.Text = text;
        b.AutoSize = true;
        b.Padding = new Padding(8, 3, 8, 3);
        b.FlatStyle = FlatStyle.System;
        b.Font = new Font("Segoe UI", 11f);
        b.Click += click;
    }

    void BuildTray()
    {
        tray.Text = "Omni Auto-Binder";
        tray.Icon = Icon ?? SystemIcons.Application;
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open Omni Auto-Binder", null, (_, _) => ShowFromTray());
        trayToggle.Click += (_, _) => SetWatching(!watching);
        menu.Items.Add(trayToggle);
        trayPad.Click += (_, _) => SetPad(!pad.IsOn);
        menu.Items.Add(trayPad);
        menu.Items.Add("Calibrate (Ctrl+Alt+O)", null, (_, _) => StartCalibration());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitApp());
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += (_, _) => ShowFromTray();
        tray.Visible = true;
    }

    // ------------------------------------------------------------------ VR games behaviour

    void SetWatching(bool on)
    {
        watching = on;
        if (on) { timer.Start(); RunScan(true); }
        else timer.Stop();
        RefreshUi();
    }

    void RunScan(bool force)
    {
        if (busy) return;
        busy = true;
        bool starter = starterOn.Checked;
        Task.Run(() =>
        {
            string error = null;
            try
            {
                binder.Scan(force);
                // Auto-bound Steam games with no profile at all get typical settings instead of Virtuix's bare default.
                if (starter && tuner.Available)
                    foreach (var g in binder.Games.Values.Where(g => g.Status == GameStatus.AutoBound).ToList())
                        tuner.EnsureStarter(Tuner.SteamId(g.AppKey), g.Name);
            }
            catch (Exception ex) { error = ex.Message; }
            return (error, binder.NewlyBound.ToList());
        }).ContinueWith(t =>
        {
            busy = false;
            var (error, added) = t.Result;
            if (error != null) AppendLog($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  ERROR {error}");
            if (added.Count > 0 && !Visible)
                tray.ShowBalloonTip(6000, "Omni Auto-Binder", $"Omni One movement added for {Summarize(added)}. Restart SteamVR to use it.", ToolTipIcon.Info);
            RefreshUi();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    void RefreshUi()
    {
        var games = binder.Games.Values.ToList();
        int bound = games.Count(g => g.Status == GameStatus.AutoBound);

        if (!binder.DriverFound)
        {
            statusDot.ForeColor = Danger;
            statusTitle.Text = "Omni One driver not found";
            statusDetail.Text = "Install Omni Connect for PC, then start SteamVR once.";
        }
        else if (watching)
        {
            statusDot.ForeColor = Accent;
            statusTitle.Text = "Watching for VR games";
            statusDetail.Text = $"{bound} games have an auto binding · last check {binder.LastScan:HH:mm:ss}";
        }
        else
        {
            statusDot.ForeColor = Stopped;
            statusTitle.Text = "Stopped";
            statusDetail.Text = $"{bound} games have an auto binding (they keep working) · new games won't be bound";
        }
        toggle.Text = watching ? "Stop" : "Start";
        toggle.BackColor = watching ? Stopped : Accent;
        trayToggle.Text = watching ? "Stop watching for VR games" : "Start watching for VR games";
        UpdateTrayText();

        // Restart banner: bindings made after the running SteamVR started aren't loaded yet.
        DateTime? vrStart = null;
        try { vrStart = Process.GetProcessesByName("vrserver").Select(p => p.StartTime.ToUniversalTime()).DefaultIfEmpty().Max(); } catch { }
        banner.Visible = vrStart is DateTime s && s != default && binder.LastBindUtc > s;
        bannerText.Text = "New Omni bindings were added while SteamVR was running. Restart SteamVR to walk in those games.";

        string selected = list.SelectedItems.Count > 0 ? (string)list.SelectedItems[0].Tag : null;
        list.BeginUpdate();
        list.Items.Clear();
        foreach (var g in games.OrderBy(g => g.Status).ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase))
        {
            var (text, color) = g.Status switch
            {
                GameStatus.AutoBound => ("✔ Auto binding", Accent),
                GameStatus.HasOmniBinding => ("Has its own Omni binding (kept)", Color.FromArgb(37, 99, 235)),
                GameStatus.Excluded => ("Off (you turned it off)", Muted),
                _ => ("No left-stick walking found", Muted),
            };
            var item = new ListViewItem(new[] { g.Name, text, g.Source ?? "", g.AppKey }) { Tag = g.AppKey, UseItemStyleForSubItems = false };
            item.SubItems[1].ForeColor = color;
            if (g.AppKey == selected) item.Selected = true;
            list.Items.Add(item);
        }
        list.EndUpdate();
        UpdateSelectionButtons();
        RefreshTuneList();
        UpdateTuneKind();
    }

    void UpdateSelectionButtons()
    {
        var g = SelectedGame();
        excludeBtn.Enabled = g != null && g.Status != GameStatus.Excluded && g.Status != GameStatus.HasOmniBinding;
        allowBtn.Enabled = g != null && g.Status == GameStatus.Excluded;
    }

    GameInfo SelectedGame() =>
        list.SelectedItems.Count > 0 && binder.Games.TryGetValue((string)list.SelectedItems[0].Tag, out var g) ? g : null;

    void SetSelectedExcluded(bool exclude)
    {
        var g = SelectedGame();
        if (g == null) return;
        Task.Run(() => binder.SetExcluded(g.AppKey, exclude)).ContinueWith(_ => RefreshUi(), TaskScheduler.FromCurrentSynchronizationContext());
    }

    void OpenSelectedBinding()
    {
        var g = SelectedGame();
        if (g == null) return;
        string f = binder.StoreFileFor(g.AppKey);
        if (File.Exists(f)) Process.Start("notepad.exe", $"\"{f}\"");
    }

    void RemoveAllBindings()
    {
        if (MessageBox.Show(this,
                "Stop watching and remove every Omni binding and tuning profile this app made?\n\n" +
                "Virtuix's own bindings and profiles are not touched, and any profile of yours that this app changed is put back. Restart SteamVR afterwards.",
                "Remove all auto bindings", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        SetWatching(false);
        starterOn.Checked = false;
        int n = binder.RemoveAll();
        int p = tuner.RemoveAll();
        AppendLog($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  Removed {n} auto bindings and {p} tuning profiles.");
        if (tuneId != null) LoadTune(tuneId);
        RefreshUi();
    }

    void SetStartWithWindows(bool on)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) key.SetValue(RunValue, $"\"{Environment.ProcessPath}\" --minimized");
        else key.DeleteValue(RunValue, false);
    }

    // ------------------------------------------------------------------ flat games behaviour

    void SetPad(bool on)
    {
        if (on)
        {
            if (!pad.Start())
            {
                MessageBox.Show(this,
                    "Flat-game mode needs the ViGEmBus driver, which creates the virtual Xbox controller.\n\nInstall ViGEmBus, restart your PC, then try again.",
                    "Omni Auto-Binder", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        else pad.Stop();
        padTimer.Enabled = pad.IsOn;
        RefreshPad();
    }

    void StartCalibration()
    {
        if (!pad.IsOn) SetPad(true);
        if (!pad.IsOn) return;
        pad.RequestCalibration();
        SystemSounds.Exclamation.Play();
        RefreshPad();
    }

    void RefreshPad()
    {
        var (color, title, detail) = pad.State switch
        {
            PadState.Running => (Accent, "Flat-game mode is on", "The Omni is driving a virtual Xbox controller's left stick."),
            PadState.WaitingForSteamVR => (Warn, "Waiting for SteamVR", "Start SteamVR (with Omni Connect running). The controller stays still until then."),
            PadState.NoOmniInput => (Warn, "Connected, no Omni input yet", "SteamVR is running but the Omni isn't sending movement. Check that Omni Connect shows the Omni as ready."),
            PadState.NoDriver => (Danger, "Virtual controller driver missing", "Install ViGEmBus to use flat-game mode."),
            _ => (Stopped, "Flat-game mode is off", "Turn it on to play flat games (and gamepad VR mods) with the Omni."),
        };
        padDot.ForeColor = color;
        padTitle.Text = title;
        padDetail.Text = detail;
        padToggle.Text = pad.IsOn ? "Stop" : "Start";
        padToggle.BackColor = pad.IsOn ? Stopped : Accent;
        trayPad.Text = pad.IsOn ? "Turn off flat-game mode" : "Turn on flat-game mode (Xbox controller)";

        calMessage.ForeColor = pad.Calibrating ? Color.FromArgb(37, 99, 235) : Muted;
        calMessage.Text = pad.Calibrating ? pad.CalibrationMessage
            : !string.IsNullOrEmpty(pad.CalibrationMessage) ? pad.CalibrationMessage
            : $"Current forward correction: {pad.OffsetDegrees:+0;-0;0}°";
        calibrate.Text = pad.Calibrating ? "Walk forward…" : "Calibrate";

        stick.Set(pad.InX, pad.InY, pad.OutX, pad.OutY, pad.OffsetDegrees);
        UpdateTrayText();
    }

    void UpdateSpeedLabel() => speedValue.Text = $"{speed.Value / 100f:0.00}×";

    void UpdateTrayText()
    {
        string t = "Omni Auto-Binder: " + (watching ? "watching" : "stopped") + (pad.IsOn ? " · flat-game mode on" : "");
        tray.Text = t.Length > 63 ? t[..63] : t;
    }

    // ------------------------------------------------------------------ window / tray / hotkey

    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        hotkeyOk = RegisterHotKey(Handle, HotkeyId, 0x0001 | 0x0002 | 0x4000, (uint)Keys.O);   // Ctrl+Alt+O, no repeat
        tuneKeysOk = true;
        for (int i = 0; i < TuneKeys.Length; i++)
            tuneKeysOk &= RegisterHotKey(Handle, TuneHotkeyBase + i, 0x0001 | 0x0002, (uint)TuneKeys[i]);   // Ctrl+Alt+key
    }

    // Ctrl+Alt+ =  -  ]  [
    static readonly Keys[] TuneKeys = { Keys.Oemplus, Keys.OemMinus, Keys.OemCloseBrackets, Keys.OemOpenBrackets };
    const int TuneHotkeyBase = 0x4F60;

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY)
        {
            int id = m.WParam.ToInt32();
            if (id == HotkeyId) StartCalibration();
            else if (id >= TuneHotkeyBase && id < TuneHotkeyBase + TuneKeys.Length) HotkeyTune(id - TuneHotkeyBase);
        }
        base.WndProc(ref m);
    }

    protected override void SetVisibleCore(bool value)
    {
        if (!allowShow) { value = false; if (!IsHandleCreated) CreateHandle(); }
        base.SetVisibleCore(value);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        log.SelectionStart = log.TextLength;   // show the newest log lines
        log.ScrollToCaret();
    }

    public void ShowFromTray()
    {
        allowShow = true;
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        RefreshUi();
        RefreshPad();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Closing the window keeps things running from the tray; "Exit" in the tray menu quits.
        if (!exiting && (watching || pad.IsOn) && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            if (!trayTipShown)
            {
                tray.ShowBalloonTip(4000, "Omni Auto-Binder", "Still running in the tray. Right-click the icon to stop, calibrate or exit.", ToolTipIcon.Info);
                trayTipShown = true;
            }
            return;
        }
        timer.Stop();
        padTimer.Stop();
        tuneTimer.Stop();
        FlushTune();
        pad.Stop();
        if (hotkeyOk) UnregisterHotKey(Handle, HotkeyId);
        for (int i = 0; i < TuneKeys.Length; i++) UnregisterHotKey(Handle, TuneHotkeyBase + i);
        tray.Visible = false;
        base.OnFormClosing(e);
    }

    void ExitApp()
    {
        exiting = true;
        Close();
        Application.Exit();
    }

    // ------------------------------------------------------------------ log & settings

    void AppendLog(string line) => log.AppendText(line + Environment.NewLine);

    void LoadRecentLog()
    {
        try
        {
            if (File.Exists(binder.LogFile))
                foreach (var l in File.ReadLines(binder.LogFile).TakeLast(200)) log.AppendText(l + Environment.NewLine);
        }
        catch { }
        if (!hotkeyOk) log.AppendText("Note: Ctrl+Alt+O is used by another program, so the calibrate hotkey is off. Use the Calibrate button or the left-stick long-press." + Environment.NewLine);
        if (!tuneKeysOk) log.AppendText("Note: another program already uses one of the tuning hotkeys (Ctrl+Alt+= - ] [). Use the Movement tuning tab instead." + Environment.NewLine);
    }

    static string Summarize(List<string> names) =>
        names.Count <= 3 ? string.Join(", ", names) : $"{string.Join(", ", names.Take(3))} and {names.Count - 3} more";

    T ReadSetting<T>(string name, T fallback)
    {
        try
        {
            var n = JsonNode.Parse(File.ReadAllText(settingsFile))?[name];
            return n == null ? fallback : n.GetValue<T>();
        }
        catch { return fallback; }
    }

    void WriteSetting<T>(string name, T value)
    {
        JsonObject s;
        try { s = JsonNode.Parse(File.ReadAllText(settingsFile)) as JsonObject ?? new(); } catch { s = new(); }
        s[name] = JsonValue.Create(value);
        try { File.WriteAllText(settingsFile, s.ToJsonString()); } catch { }
    }
}

/// <summary>Live picture of the Omni input (gray) and the virtual stick output (green).</summary>
sealed class StickView : Control
{
    float inX, inY, outX, outY, offset;

    public StickView()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Color.White;
    }

    public void Set(float ix, float iy, float ox, float oy, float off)
    {
        if (ix == inX && iy == inY && ox == outX && oy == outY && off == offset) return;
        (inX, inY, outX, outY, offset) = (ix, iy, ox, oy, off);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float size = Math.Min(Width, Height - 30) - 20;
        if (size < 40) return;
        float cx = Width / 2f, cy = 30 + size / 2f, r = size / 2f;

        using var ring = new Pen(Color.FromArgb(210, 210, 210), 2);
        using var cross = new Pen(Color.FromArgb(235, 235, 235), 1);
        g.FillEllipse(new SolidBrush(Color.FromArgb(250, 250, 250)), cx - r, cy - r, size, size);
        g.DrawEllipse(ring, cx - r, cy - r, size, size);
        g.DrawLine(cross, cx - r, cy, cx + r, cy);
        g.DrawLine(cross, cx, cy - r, cx, cy + r);
        using var f = new Font("Segoe UI", 10f);
        var fs = g.MeasureString("Game forward", f);
        g.DrawString("Game forward", f, Brushes.Gray, cx - fs.Width / 2, cy - r - fs.Height - 2);

        void Dot(float x, float y, Color c, float d)
        {
            float px = cx + x * r, py = cy - y * r;
            using var b = new SolidBrush(c);
            g.FillEllipse(b, px - d / 2, py - d / 2, d, d);
        }
        if (inX != outX || inY != outY) Dot(inX, inY, Color.FromArgb(160, 160, 160), 20);
        using (var line = new Pen(Color.FromArgb(120, 30, 142, 62), 4)) g.DrawLine(line, cx, cy, cx + outX * r, cy - outY * r);
        Dot(outX, outY, Color.FromArgb(30, 142, 62), 26);
    }
}
