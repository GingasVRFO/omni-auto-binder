namespace OmniAutoBinder;

static class Program
{
    const string MutexName = @"Local\OmniAutoBinder";
    const string ShowEventName = @"Local\OmniAutoBinder.Show";

    [STAThread]
    static void Main(string[] args)
    {
        if (args.Contains("--selftest"))
        {
            // Turns flat-game mode on for a few seconds and writes what happened to data\selftest.txt.
            string dir = Path.Combine(AppContext.BaseDirectory, "data");
            var lines = new List<string>();
            using var p = new OmniPad(dir);
            p.Logged += lines.Add;
            bool ok = p.Start();
            for (int i = 0; i < 40 && ok; i++) { Thread.Sleep(250); if (p.State == PadState.Running && i > 8) break; }
            lines.Add($"state={p.State} in=({p.InX:0.00},{p.InY:0.00}) out=({p.OutX:0.00},{p.OutY:0.00})");
            p.Stop();
            File.WriteAllLines(Path.Combine(dir, "selftest.txt"), lines);
            return;
        }

        using var mutex = new Mutex(true, MutexName, out bool first);
        if (!first)
        {
            // Already running: bring that window forward instead of starting a second copy.
            try { EventWaitHandle.OpenExisting(ShowEventName).Set(); }
            catch { MessageBox.Show("Omni Auto-Binder is already running (look in the system tray).", "Omni Auto-Binder"); }
            return;
        }

        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        ApplicationConfiguration.Initialize();

        string dataDir = Path.Combine(AppContext.BaseDirectory, "data");
        bool startHidden = args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        var form = new MainForm(new Binder(dataDir), startHidden);

        var listener = new Thread(() =>
        {
            while (showEvent.WaitOne())
                try { form.BeginInvoke(form.ShowFromTray); } catch { return; }
        }) { IsBackground = true };
        listener.Start();

        Application.Run(form);
    }
}
