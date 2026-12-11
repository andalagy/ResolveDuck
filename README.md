# ResolveDuck

ResolveDuck is a free, MIT-licensed Windows companion for DaVinci Resolve. It pauses selected Windows media sessions while the Resolve timeline plays and resumes sessions it paused when you stop editing playback. It reads the timeline transport independently of its audio, so the detection method also applies to silent clips.

ResolveDuck runs locally and requires no account, subscription, telemetry, administrator privileges, or installed Python or .NET runtime. The optional volume ducking mode controls selected app sessions in Windows Volume Mixer.

## Install and use

1. Download the portable **ResolveDuck.exe** for your Windows architecture. Use the x64 build on Intel or AMD PCs, or the ARM64 build on Windows on Arm. Put it in a permanent folder if you plan to enable **Start with Windows**.
2. Open ResolveDuck, select **Detection → Hybrid — Automatic**, and calibrate the timeline viewer’s Play control.
3. Start Spotify or play a video in Chrome, Edge, or Firefox. In **Control**, check the apps ResolveDuck may manage. App selection starts empty and persists across restarts.
4. Leave **Pause & resume** selected and **Enabled** on. Play the Resolve timeline. Media in supported sessions pauses in place. Stop the timeline to let it resume. The app uses native pause and play, so it never seeks the player.
5. Use **Settings** to adjust the pause and resume delays or enable startup at sign-in. **Ctrl+Alt+F9** temporarily suspends or resumes control. The tray menu offers the same controls. Minimize hides the window in the tray by default. Close or choose **Exit** to restore owned media effects and quit.

Windows can display a publisher prompt for the unsigned portable executable. Verify the SHA-256 in the build folder with `Get-FileHash -Algorithm SHA256 .\ResolveDuck.exe` before you run a downloaded copy.

## Resolve detection

| Method | Setup and scope |
| --- | --- |
| **Hybrid — Automatic** | Recommended. Leave **External scripting using** set to **Local** in Studio, or use the Workspace script on Free. Calibrate **Play** once in the timeline viewer and calibrate **Reverse Play** for reverse playback during scripting stalls. ResolveDuck reads the calibrated controls whenever it can see them and keeps the scripting connection available for timeline information. |
| **Workspace script** | Available on compatible **Free** and **Studio** builds. In ResolveDuck, select this method and click **Install Resolve script**. Reinstall a previously installed script to enable per-call diagnostics. Restart Resolve if the menu needs a refresh, then open a timeline and choose **Workspace → Scripts → ResolveDuck** each time Resolve starts. Availability in Free depends on the Resolve build. The script uses Resolve’s bundled Lua. |
| **Local scripting + visual fallback** | On **Studio**, set **Preferences → System → General → External scripting using** to **Local**. A matching calibrated control can take over from timecode, including while the API is busy. The timeline card identifies the active source. |
| **Local scripting only · diagnostic** | Compares direct GetCurrentTimecode calls on one cached timeline in windowed and maximized Resolve windows. This mode keeps screen capture, keyboard inference, and media control off. See [Native API comparison](docs/windows-validation.md#native-api-comparison). |
| **Screen transport indicator** | Works without scripting when Resolve displays a distinct timeline **Play** state. Select this method and click **Calibrate Play button**. With Resolve focused and the timeline stopped, point at the timeline viewer’s Play button and press **Ctrl+Alt+F10**. Move the pointer away and press the shortcut again to sample the stopped state. Start timeline playback with **Space**, then press the shortcut a third time while the timeline plays. Keep the calibrated layout and display scale, with the button visible. Resolve can be behind another window as long as the controls stay uncovered. |

In Hybrid mode, **Space**, **J**, **K**, and **L** are provisional hints while Resolve has focus. They shorten confirmation only when the calibrated button also changes state. Mouse starts, timeline-end stops, and continued loop playback use the same visual confirmation without keyboard input. A stalled API call alone never starts media control. ResolveDuck keeps one request pending and resumes sampling when Resolve answers. The connection card can show **Studio API busy** or **Workspace API busy** while the separate timeline card shows a visually confirmed state.

Screen capture runs on its own loop, independently of the scripting worker. A calibration is tied to the window size, DPI, and control location. Keep the calibrated controls visible. One inactive button alone cannot establish that both directions are stopped. A maximize or restore can invalidate a screen calibration because it changes the client dimensions. Earlier builds also used that calibration behind the Local scripting label. The label now identifies modes with fallback explicitly. If Resolve provides neither responsive timecode nor a matching visual indicator, transport state stays unavailable. Reverse playback during a stall needs a separate Reverse Play calibration if forward and reverse use different indicators.

The script reads the current timecode on Cut, Edit, Color, Fairlight, and Deliver. It checks several consecutive advances against the timeline’s frame rate, recognizes forward and reverse playback at normal speed, and resets when the project, timeline, page, or connection changes. It debounces stops, frame steps, and seeks. A sustained scrub at exactly playback cadence can be indistinguishable from playback to the scripting API. Shuttling at other speeds, loop boundaries, or heavy playback lag can interrupt detection. The screen method reads the Play indicator directly and depends on that control’s visual behavior on the chosen page.

Resolve has no documented timeline playback-state API. Native timecode can stall or remain stationary while Resolve is playing. Local scripting alone is therefore a diagnostic path. Use calibrated visual transport or Hybrid when native timecode is unavailable.

The target detection time for normal-speed playback is under 150 ms. Simulated 23.976–60 fps streams reached that target at the tested sampling intervals. Resolve responsiveness, Windows scheduling, media-player latency, and your delay settings affect real timings. The default added pause delay is 0 ms and the default added resume delay is 160 ms, on top of stop detection.

## Windows media compatibility

Windows 10 version 1809 or newer and Windows 11 provide the required media APIs. The app targets x64 and ARM64. Use an up-to-date Windows build supported by your edition and Resolve version.

- **Spotify Desktop, YouTube in Chrome/Edge/Firefox, and other Windows media apps** can be controlled when they publish a Windows media session with explicit pause and play commands. Use Windows’ media panel to see what a player currently exposes. Some browsers expose a single session for the active tab. A website that does not publish a controllable session cannot be paused by ResolveDuck.
- **Pause & resume** acts only on the selected live session that was playing when ResolveDuck sent Pause. ResolveDuck waits for acknowledgement and a paused state. It skips resume if the session disappears, identifies new media, or reports a manual override. Windows does not provide an atomic compare-and-pause operation, so simultaneous app and user commands can be ambiguous. A restarted player is treated as a new session.
- **Volume ducking** applies the selected ceiling to active per-app Windows audio sessions. An already quieter session stays at its current level. On restoration the app preserves user volume changes it can observe. Ducking allows music or video to continue at a lower level.

## Troubleshooting

| Symptom | Check |
| --- | --- |
| Waiting for Workspace script or handshake pending | Use **Install or update Workspace script** in this build. Run both apps as the same Windows user at the same elevation. In Resolve, open a timeline and launch **Workspace → Scripts → ResolveDuck**. The Lua console reports which pipe failed to open and its error code. If Diagnostics already shows an accepted Workspace handshake, one worker is already running. |
| Studio local scripting unavailable | Confirm you are on Studio, **External scripting using** is **Local**, and both apps are running under the same Windows user and elevation. Try the Workspace script if FuScript is unavailable in your installation. |
| Connection says there is no timeline | Select a timeline on Cut, Edit, Color, Fairlight, or Deliver. Use the timeline viewer, then start playback. Fusion and Media do not expose the documented timeline timecode. |
| Connection says API busy | This can happen during playback, rendering, or dialogs. Use **Hybrid — Automatic** and calibrate the Play indicator. Check **Diagnostics** for the pending method, elapsed time, raw visual classifications, and which source confirmed the transport state. |
| Screen method cannot recognize the Play button | Restore the Resolve window layout and scale used for calibration. Avoid the source viewer, hover highlights, tooltips, overlays, and modal windows. Recalibrate after a page or layout change. If stopped and playing look identical, use a different Resolve page or scripting method. |
| Browser or Spotify missing | Start playback and check Windows’ media panel. Confirm browser media-key integration is enabled. Try a different browser or use Volume ducking if only a Windows audio session is available. |
| Media stays paused after an edit | Check whether the media app restarted, the active tab or track changed, or Windows declined the request in **Diagnostics**. Resume it manually in that case. A forced termination or Windows shutdown may interrupt restoration. |
| Shortcut unavailable | Use the tray or window’s **Suspend** button, or release **Ctrl+Alt+F9** in the other app. |
| Startup fails after moving the executable | Open ResolveDuck at its new location and switch **Start with Windows** off and back on. |

In **Diagnostics**, use the two connection tests to verify a fresh scripting response, or **Test screen detection** to inspect the latest visible patch from each calibrated control. For a media-only check, stop the timeline, play a selected app, and click **Test media pause**. Click **Test media resume** to restore that pause. The test also restores its pause automatically after 10 seconds if timeline control is idle.

Diagnostics live in `%LOCALAPPDATA%\ResolveDuck\ResolveDuck.log`. Logs record connection and control events, timecode, and scripting exception messages. Review the log before sharing it. ResolveDuck stores preferences and the optional small calibration samples locally in the same folder. To uninstall, disable **Start with Windows**, exit from the tray, and delete the executable. You can remove `%APPDATA%\Blackmagic Design\DaVinci Resolve\Support\Fusion\Scripts\Utility\ResolveDuck.lua` and `%LOCALAPPDATA%\ResolveDuck` to remove the script and its local data.

## Audio transitions

**Settings → Audio Transitions** has independent fade-out and fade-in durations from 0 to 2,000 ms, four curves, and a live preview. Smooth transitions default to **Ease in-out**, with 150 ms out and 350 ms in. Playback delays are separate and retain their 0 ms pause and 160 ms resume defaults. **Test fade-out** previews the volume change on selected apps. **Test fade-in** restores it, and a preview releases automatically after 10 seconds.

In **Pause & resume**, ResolveDuck fades to zero when it can uniquely match the selected Windows media session and audio session by application identity. It pauses via GSMTC, resumes its own confirmed pause, and restores the saved volume. If the match is missing or ambiguous, such as with multiple browser sessions, Diagnostics explains why it used direct pause or resume. **Volume ducking** fades selected external audio sessions to the ceiling and back without pausing their media. Per-session control leaves system master volume and Resolve’s audio alone.

A reversed transition starts at the last applied level. ResolveDuck releases volume ownership if it detects a manual adjustment. Stop, deselection, app exit, and audio-session removal trigger restoration where Windows still exposes the owned session. Diagnostics show per-session volume and progress, plus command and restoration results.

## Releases

GitHub Actions publishes each unpublished app version after the Windows builds and Lua bridge tests pass on main. The app project’s version determines the tag. The release includes the x64 and ARM64 ZIPs and SHA-256 checksums. The Publish Windows release workflow also accepts a version tag and a successful main build run for retries.

## Build and test

Install the .NET SDK version pinned in [global.json](global.json). The build restores locked NuGet dependencies, runs the engine test suite, and publishes a self-contained single-file Windows executable with license notices and a SHA-256 checksum. Resolve and Lua are unnecessary for building the executable.

~~~powershell
.\build.ps1
.\build.ps1 -Runtime win-arm64
~~~

~~~bash
./build.sh win-x64
./build.sh win-arm64
~~~

Build output is under `artifacts/win-x64` or `artifacts/win-arm64`. CI also runs the Resolve Lua script against a simulated Resolve installation. To run that check locally, use `lua5.1 tests/bridge/resolve_bridge_test.lua` from the repository root.

| Folder | Contents |
| --- | --- |
| `src/ResolveDuck.Core` | Frame cadence, SMPTE timecode, debounce, calibration classification, and media ownership. |
| `src/ResolveDuck.App` | Windows desktop UI, tray, settings, the Resolve bridge, GSMTC, and Windows audio. |
| `tests` | xUnit tests and the Lua protocol harness. |

The automated checks include a real named-pipe exchange with a simulated blocked Resolve worker, plus detector and media-session tests. The Windows executables were cross-built on Linux. Live Resolve, Windows media sessions, Raw Input, screen calibration, end-to-end latency, and DPI rendering still need a Windows integration pass. See [Windows validation](docs/windows-validation.md) and [API research](docs/api-research.md).

## License

ResolveDuck is open source under the [MIT license](LICENSE). Dependencies and their notices are listed in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt). DaVinci Resolve is a separate application from Blackmagic Design.
