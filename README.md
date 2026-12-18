# Omni Auto-Binder

Walk in (almost) any game on the **Virtuix Omni One** treadmill, without writing binding files by hand.

Omni Connect for PC only moves you in games that have an Omni One binding. Omni Auto-Binder fills the gaps:

- **VR games:** it watches for VR games that SteamVR sees and gives each one an Omni One binding. The binding is copied from the game's own left-stick controls, so walking on the Omni does what the left stick does. This covers OpenXR games and mods (BetterVR, UEVR-style mods and others) and SteamVR Input games.
- **Flat games:** it turns your Omni walking into a virtual **Xbox controller**'s left stick, so flat games and gamepad-based VR mods see you walking. It includes a KAT Walk-style **Calibrate** button.

> Unofficial community tool. Not made by, affiliated with or endorsed by Virtuix.

## Download

Get `Omni Auto-Binder.exe` from the [latest release](../../releases/latest). It's a single file, so no install and no .NET download is needed. The app keeps its settings in a `data` folder next to the exe, so keep them together.

Windows SmartScreen may warn about an unrecognized app because the exe isn't code-signed. Click **More info > Run anyway**.

### Requirements

- Windows 10/11 (64-bit)
- Steam and SteamVR
- [Omni Connect for PC](https://support.virtuix.com/), with your Omni One working in at least one supported game
- For flat-game mode only: the [ViGEmBus](https://github.com/nefarius/ViGEmBus/releases) driver, which creates the virtual Xbox controller

## VR games

1. Start the app. It watches in the background (Start/Stop at the top right).
2. Launch a new VR game once with SteamVR running. The app adds an Omni binding within a few seconds.
3. **Restart SteamVR.** From then on, walking on the Omni moves you in that game.

The game list shows what happened to each game:

| Status | Meaning |
| --- | --- |
| ✔ Auto binding | The app made an Omni binding for it. |
| Has its own Omni binding (kept) | Virtuix (or someone else) already supports it, so the app leaves it alone. |
| No left-stick walking found | The game doesn't walk with the left stick (often a gamepad game; try flat-game mode). |
| Off (you turned it off) | You chose **Don't bind this game**. |

### It doesn't change bindings it didn't make

- **Other bindings are skipped.** Games that already have an Omni One binding are left alone, whether it's Virtuix's official binding, another tool's, or your own.
- **It steps aside for Virtuix.** If Virtuix later ships a binding for a game the app covered, the app removes its own.
- **Your choice wins.** A binding you pick yourself in SteamVR > Controller Bindings always beats the app's default.
- **It only touches its own files.** It writes files named `auto_omni_*.json` and their lines in the Omni driver's `omnione_profile.json`, nothing else. It backs up that file before every change (`data\backups`).
- **It survives Omni Connect updates.** Updates reset the Omni driver folder, and the app puts its bindings back automatically.
- **Undo is one click.** **Remove all auto bindings…** takes every one of them out again.

## Movement tuning

A binding makes a game walk; tuning makes it walk *right*. Omni Connect reads a tuning profile per Steam game (speed, dead zone, walk/run balance, direction). Games without one fall back to Virtuix's bare default, which is often too slow and lets slow steps fall into the game's stick dead zone.

- **Starter tuning:** an auto-bound Steam game with no profile gets one with typical values, taken from the middle of Virtuix's own tuned games (currently speed 1.5×, start push 0.2). It never replaces an official profile or one you made.
- **Live tuning:** the **Movement tuning** tab has sliders for each game. Omni Connect applies changes right away, even mid-game. With **Jump to the game I'm playing** on, the tab follows the game you're in.
- **Hotkeys in the headset:** Ctrl+Alt+= / Ctrl+Alt+- change speed, Ctrl+Alt+] / Ctrl+Alt+[ change start push, for the game you're playing. A higher or lower beep confirms.
- **Non-Steam games** (like BetterVR) use **All other games**, which is Omni Connect's default profile.

| If… | Try |
| --- | --- |
| Slow or small steps don't move you, or movement stutters | Raise **Start push** |
| Walking is fine but jogging is too slow | Raise **Speed** and lower **Full speed at** |
| You hit full speed too easily | Raise **Walk gentleness** or lower **Top speed limit** |
| You drift toward where you look | Move **Direction** toward body |

**It only writes its own profiles** in Omni Connect's `custom` folder. If you move a slider for a game that has your own custom profile, that profile is backed up first, and **Reset** puts it back. Official profiles are never edited.

## Flat games (virtual Xbox controller)

1. Open the **Flat games** tab and press **Start**. A virtual Xbox 360 controller appears.
2. Face the way you want to walk in the game, press **Calibrate**, then take 3–4 steps straight forward.
3. Play. Walking on the Omni moves the controller's left stick.

**Calibrating with the headset on:** press **Ctrl+Alt+O**, **long-press the left thumbstick**, or use **Calibrate** in the tray menu. To move the thumbstick shortcut to a different button, change it in SteamVR > Controller Bindings > Omni Auto-Binder.

**Options:**
- **Speed only:** walking always pushes the stick forward, and you steer with the mouse or right stick.
- **Speed:** a slider from 0.5× to 2×.
- **Live stick view:** shows what the Omni sends and what the game receives.

**Notes:**
- SteamVR and Omni Connect must be running.
- Turn flat-game mode off when you play a VR game that already walks with the Omni, so the game doesn't get movement twice.
- Speed and direction tuning in Omni Connect's game profiles still applies.

## Tips

- **Start with Windows** puts the app in the tray at sign-in.
- **Closing the window** keeps it running in the tray. Right-click the tray icon to stop or exit.
- **Double-click a game** to open the binding the app made for it.
- **The activity log** shows everything the app does (`data\OmniAutoBinder.log`).

## Build from source

Needs the .NET 10 SDK.

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

This produces `Omni Auto-Binder.exe` in the repository folder. The source is in `src/OmniAutoBinder`:

- `Binder.cs`: finds games and writes the bindings.
- `OmniPad.cs`: flat-game mode.
- `MainForm.cs`: the window.

## License

MIT. See [LICENSE](LICENSE). It uses [ViGEm Client](https://github.com/nefarius/ViGEm.NET) (MIT) and [OpenVR](https://github.com/ValveSoftware/openvr) through [OVRSharp](https://github.com/OVRTools/OVRSharp) (BSD-3/MIT).
