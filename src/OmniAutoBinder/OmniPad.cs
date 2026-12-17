using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Targets;
using Nefarius.ViGEm.Client.Targets.Xbox360;
using Valve.VR;

namespace OmniAutoBinder;

public enum PadState { Off, NoDriver, WaitingForSteamVR, NoOmniInput, Running }

/// <summary>
/// Flat-game mode: reads Omni One walking from SteamVR (after Omni Connect's own speed and
/// direction processing) and plays it on a virtual Xbox 360 controller's left stick.
/// "Calibrate" sets which way counts as forward: press it, then take a few steps forward.
/// </summary>
public sealed class OmniPad : IDisposable
{
    public const string AppKey = "local.omniautobinder";
    const double CalibrateTimeoutSeconds = 8;
    const int CalibrateSamplesNeeded = 60;   // ~0.7 s of walking at 90 Hz
    const float CalibrateMinMagnitude = 0.3f;

    readonly string vrDir;
    public event Action<string> Logged;
    public event Action Calibrated;

    // Settings (set from the UI thread; read by the worker; plain floats/bools are fine here).
    public volatile float OffsetDegrees;
    public volatile bool ForwardOnly;
    public volatile float Speed = 1f;

    // Live values for the UI.
    public PadState State { get; private set; } = PadState.Off;
    public float InX { get; private set; }
    public float InY { get; private set; }
    public float OutX { get; private set; }
    public float OutY { get; private set; }
    public bool Calibrating { get; private set; }
    public string CalibrationMessage { get; private set; } = "";
    public bool IsOn => running;

    Thread worker;
    volatile bool running;
    volatile bool calibrateRequested;
    ViGEmClient client;
    IXbox360Controller pad;
    bool vrUp;
    DateTime nextVrTry, calibrateStarted;
    ulong actionSet, moveAction, calibrateAction;
    double sumX, sumY;
    int samples;
    short lastX = short.MinValue, lastY = short.MinValue;

    static bool resolverSet;

    public OmniPad(string dataDir)
    {
        vrDir = Path.Combine(dataDir, "openvr");
        Directory.CreateDirectory(vrDir);
        PrepareOpenVrLibrary(dataDir);
    }

    // ------------------------------------------------------------------ public API

    public bool Start()
    {
        if (running) return true;
        try
        {
            client = new ViGEmClient();
            pad = client.CreateXbox360Controller();
            pad.AutoSubmitReport = false;
            pad.Connect();
        }
        catch (Exception ex)
        {
            DisposePad();
            State = PadState.NoDriver;
            Log("Flat-game mode can't start: the ViGEmBus driver isn't installed or isn't working (" + ex.GetType().Name + ").");
            return false;
        }
        running = true;
        nextVrTry = DateTime.MinValue;
        worker = new Thread(Loop) { IsBackground = true, Name = "OmniPad" };
        worker.Start();
        Log("Flat-game mode on: virtual Xbox controller connected.");
        return true;
    }

    public void Stop()
    {
        if (!running) return;
        running = false;
        worker?.Join(2000);
        DisposePad();
        State = PadState.Off;
        InX = InY = OutX = OutY = 0;
        Calibrating = false;
        Log("Flat-game mode off: virtual Xbox controller removed.");
    }

    /// <summary>Start calibrating: the next few steps forward on the Omni define "forward".</summary>
    public void RequestCalibration() => calibrateRequested = true;

    public void Dispose() => Stop();

    // ------------------------------------------------------------------ worker

    void Loop()
    {
        while (running)
        {
            try
            {
                if (!vrUp)
                {
                    Neutral();
                    State = PadState.WaitingForSteamVR;
                    if (DateTime.UtcNow >= nextVrTry) TryConnectVr();
                    if (!vrUp) { Thread.Sleep(250); continue; }
                }

                var ev = new VREvent_t();
                uint evSize = (uint)Marshal.SizeOf<VREvent_t>();
                while (vrUp && OpenVR.System.PollNextEvent(ref ev, evSize))
                {
                    if (ev.eventType == (uint)EVREventType.VREvent_Quit)
                    {
                        OpenVR.System.AcknowledgeQuit_Exiting();
                        DisconnectVr("SteamVR is closing.");
                    }
                }
                if (!vrUp) continue;

                var sets = new[] { new VRActiveActionSet_t { ulActionSet = actionSet } };
                OpenVR.Input.UpdateActionState(sets, (uint)Marshal.SizeOf<VRActiveActionSet_t>());

                var move = new InputAnalogActionData_t();
                OpenVR.Input.GetAnalogActionData(moveAction, ref move, (uint)Marshal.SizeOf<InputAnalogActionData_t>(), 0);
                var cal = new InputDigitalActionData_t();
                OpenVR.Input.GetDigitalActionData(calibrateAction, ref cal, (uint)Marshal.SizeOf<InputDigitalActionData_t>(), 0);
                if (cal.bActive && cal.bState && cal.bChanged) calibrateRequested = true;

                State = move.bActive ? PadState.Running : PadState.NoOmniInput;
                Process(move.bActive ? move.x : 0f, move.bActive ? move.y : 0f);
                Thread.Sleep(11);
            }
            catch (Exception ex)
            {
                Log("Flat-game mode error: " + ex.Message);
                DisconnectVr(null);
                Thread.Sleep(1000);
            }
        }
        if (vrUp) DisconnectVr(null);
    }

    void Process(float x, float y)
    {
        InX = x;
        InY = y;
        float mag = MathF.Sqrt(x * x + y * y);

        if (calibrateRequested)
        {
            calibrateRequested = false;
            Calibrating = true;
            calibrateStarted = DateTime.UtcNow;
            sumX = sumY = 0;
            samples = 0;
            CalibrationMessage = "Calibrating: take a few steps straight forward…";
            Log("Calibrating: walk forward on the Omni.");
        }
        if (Calibrating)
        {
            if (mag > CalibrateMinMagnitude) { sumX += x / mag; sumY += y / mag; samples++; }
            if (samples >= CalibrateSamplesNeeded)
            {
                OffsetDegrees = (float)(Math.Atan2(sumX, sumY) * 180 / Math.PI);
                Calibrating = false;
                CalibrationMessage = $"Calibrated at {DateTime.Now:HH:mm:ss} (forward correction {OffsetDegrees:+0;-0;0}°).";
                Log($"Calibrated: forward correction {OffsetDegrees:+0;-0;0}°.");
                Calibrated?.Invoke();
            }
            else if ((DateTime.UtcNow - calibrateStarted).TotalSeconds > CalibrateTimeoutSeconds)
            {
                Calibrating = false;
                CalibrationMessage = "Calibration timed out. Press Calibrate, then walk forward within a few seconds.";
                Log("Calibration timed out (no walking detected).");
            }
        }

        // Rotate so the calibrated direction becomes straight ahead.
        double a = OffsetDegrees * Math.PI / 180;
        float ox = (float)(x * Math.Cos(a) - y * Math.Sin(a));
        float oy = (float)(x * Math.Sin(a) + y * Math.Cos(a));
        if (ForwardOnly)
        {
            // Speed only: steer with the mouse/right stick; walking backwards still goes backwards.
            oy = oy >= -0.3f * mag ? mag : -mag;
            ox = 0;
        }
        ox *= Speed;
        oy *= Speed;
        float outMag = MathF.Sqrt(ox * ox + oy * oy);
        if (outMag > 1) { ox /= outMag; oy /= outMag; }
        OutX = ox;
        OutY = oy;
        Send(ox, oy);
    }

    void Send(float x, float y)
    {
        if (pad == null) return;
        short sx = (short)Math.Clamp(x * 32767f, -32767f, 32767f);
        short sy = (short)Math.Clamp(y * 32767f, -32767f, 32767f);
        if (sx == lastX && sy == lastY) return;
        lastX = sx; lastY = sy;
        pad.SetAxisValue(Xbox360Axis.LeftThumbX, sx);
        pad.SetAxisValue(Xbox360Axis.LeftThumbY, sy);
        pad.SubmitReport();
    }

    void Neutral()
    {
        InX = InY = OutX = OutY = 0;
        Send(0, 0);
    }

    // ------------------------------------------------------------------ SteamVR

    void TryConnectVr()
    {
        var err = EVRInitError.None;
        OpenVR.Init(ref err, EVRApplicationType.VRApplication_Background, "");
        if (err != EVRInitError.None)
        {
            nextVrTry = DateTime.UtcNow.AddSeconds(3);   // SteamVR not running yet
            return;
        }
        try
        {
            string actions = WriteVrFiles(out string vrmanifest);
            OpenVR.Applications.AddApplicationManifest(vrmanifest, true);
            OpenVR.Applications.IdentifyApplication((uint)Environment.ProcessId, AppKey);
            var ie = OpenVR.Input.SetActionManifestPath(actions);
            if (ie != EVRInputError.None) throw new Exception("SteamVR rejected the action manifest: " + ie);
            OpenVR.Input.GetActionSetHandle("/actions/omnipad", ref actionSet);
            OpenVR.Input.GetActionHandle("/actions/omnipad/in/move", ref moveAction);
            OpenVR.Input.GetActionHandle("/actions/omnipad/in/calibrate", ref calibrateAction);
            vrUp = true;
            Log("Flat-game mode connected to SteamVR.");
        }
        catch (Exception ex)
        {
            Log("Flat-game mode couldn't set up SteamVR input: " + ex.Message);
            OpenVR.Shutdown();
            nextVrTry = DateTime.UtcNow.AddSeconds(10);
        }
    }

    void DisconnectVr(string why)
    {
        if (vrUp)
        {
            try { OpenVR.Shutdown(); } catch { }
            vrUp = false;
            if (why != null) Log("Flat-game mode: " + why + " Waiting for SteamVR…");
        }
        nextVrTry = DateTime.UtcNow.AddSeconds(5);
        Neutral();
    }

    string WriteVrFiles(out string vrmanifest)
    {
        static JsonObject Binding(string controller, string path, string mode, string input, string output) => new()
        {
            ["controller_type"] = controller,
            ["category"] = "steamvr_input",
            ["name"] = "Omni Auto-Binder default",
            ["bindings"] = new JsonObject
            {
                ["/actions/omnipad"] = new JsonObject
                {
                    ["sources"] = new JsonArray(new JsonObject
                    {
                        ["path"] = path,
                        ["mode"] = mode,
                        ["inputs"] = new JsonObject { [input] = new JsonObject { ["output"] = output } },
                    }),
                },
            },
        };

        const string calibrate = "/actions/omnipad/in/calibrate";
        var files = new Dictionary<string, JsonObject>
        {
            ["binding_omnione.json"] = Binding("omnione", "/user/treadmill/input/joystick", "joystick", "position", "/actions/omnipad/in/move"),
            // Calibrate: long-press the left stick (change it in SteamVR > Controller Bindings > Omni Auto-Binder).
            ["binding_knuckles.json"] = Binding("knuckles", "/user/hand/left/input/thumbstick", "button", "long", calibrate),
            ["binding_frame_controller.json"] = Binding("frame_controller", "/user/hand/left/input/thumbstick", "button", "long", calibrate),
            ["binding_oculus_touch.json"] = Binding("oculus_touch", "/user/hand/left/input/joystick", "button", "long", calibrate),
        };
        var opts = new JsonSerializerOptions { WriteIndented = true };
        foreach (var (name, json) in files) File.WriteAllText(Path.Combine(vrDir, name), json.ToJsonString(opts));

        var manifest = new JsonObject
        {
            ["actions"] = new JsonArray(
                new JsonObject { ["name"] = "/actions/omnipad/in/move", ["type"] = "vector2" },
                new JsonObject { ["name"] = calibrate, ["type"] = "boolean" }),
            ["action_sets"] = new JsonArray(new JsonObject { ["name"] = "/actions/omnipad", ["usage"] = "single" }),
            ["default_bindings"] = new JsonArray(files.Keys.Select(f => (JsonNode)new JsonObject
            {
                ["controller_type"] = files[f]["controller_type"]!.GetValue<string>(),
                ["binding_url"] = f,
            }).ToArray()),
            ["localization"] = new JsonArray(new JsonObject
            {
                ["language_tag"] = "en_US",
                ["/actions/omnipad"] = "Omni flat-game mode",
                ["/actions/omnipad/in/move"] = "Omni walking",
                [calibrate] = "Calibrate forward",
            }),
        };
        string actionsPath = Path.Combine(vrDir, "actions.json");
        File.WriteAllText(actionsPath, manifest.ToJsonString(opts));

        var app = new JsonObject
        {
            ["source"] = "builtin",
            ["applications"] = new JsonArray(new JsonObject
            {
                ["app_key"] = AppKey,
                ["launch_type"] = "binary",
                ["binary_path_windows"] = Environment.ProcessPath,
                ["is_dashboard_overlay"] = false,
                ["action_manifest_path"] = actionsPath,
                ["strings"] = new JsonObject { ["en_us"] = new JsonObject { ["name"] = "Omni Auto-Binder", ["description"] = "Omni One flat-game mode (virtual Xbox controller)" } },
            }),
        };
        vrmanifest = Path.Combine(vrDir, "omniautobinder.vrmanifest");
        File.WriteAllText(vrmanifest, app.ToJsonString(opts));
        return actionsPath;
    }

    // openvr_api.dll is embedded in the exe; unpack it next to our data and point the bindings at it.
    static void PrepareOpenVrLibrary(string dataDir)
    {
        if (resolverSet) return;
        resolverSet = true;
        string dll = Path.Combine(dataDir, "openvr_api.dll");
        try
        {
            using var res = Assembly.GetExecutingAssembly().GetManifestResourceStream("openvr_api.dll");
            if (res != null && (!File.Exists(dll) || new FileInfo(dll).Length != res.Length))
            {
                using var fs = File.Create(dll);
                res.CopyTo(fs);
            }
        }
        catch { /* in use by an earlier run: keep the existing copy */ }

        NativeLibrary.SetDllImportResolver(typeof(OpenVR).Assembly, (name, _, _) =>
            name.StartsWith("openvr_api", StringComparison.OrdinalIgnoreCase) && File.Exists(dll) ? NativeLibrary.Load(dll) : IntPtr.Zero);
    }

    void DisposePad()
    {
        try { pad?.Disconnect(); } catch { }
        try { client?.Dispose(); } catch { }
        pad = null;
        client = null;
        lastX = lastY = short.MinValue;
    }

    void Log(string msg) => Logged?.Invoke($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {msg}");
}
