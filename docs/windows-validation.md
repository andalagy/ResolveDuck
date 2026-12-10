# Live Windows validation

The automated suite exercises simulated timecode and media sessions and the Lua harness checks requests and responses against the documented Resolve API shape. To verify the Windows integration, run these checks on an interactive Windows 10 or 11 PC with Resolve and a normal user account.

1. **Install and connect.** Launch the portable executable without a separately installed Python or .NET runtime. Confirm the window and tray icon appear. Install the Workspace script, start it inside Resolve, and verify that the connection status reports the editing page. Repeat on Free and Studio where available. On Studio, repeat using **Local scripting + visual fallback**, then restart Resolve to check automatic reconnection. On Free, restart Resolve and verify the Workspace script reconnects when reopened.
2. **Verify silent transport.** Create or open a test timeline containing silent footage with a duration of several seconds. Play a track in Spotify Desktop and opt in to Spotify. Start timeline playback. Confirm Spotify reports **Paused** and its playhead stops advancing. Stop Resolve. Confirm the same track resumes from the paused position. Compare the actual timings with the configured delays.
3. **Reject navigation.** With Spotify playing, scrub quickly, jump to another clip, single-step several frames, and switch to another timeline or project. Repeat the silent playback check in the new timeline. Try quick play/stop/play and confirm the resume delay avoids an unnecessary interruption.
4. **Check exclusions and ownership.** Repeat with YouTube in Chrome, Edge, and Firefox, leaving another detected application unchecked. Confirm excluded apps and sessions that were paused before editing are untouched. Close or restart a paused player during an edit and verify its replacement stays paused unless you start it. Manually change the track/tab while paused and check that ResolveDuck skips resuming the new media.
5. **Check restoration.** While a selected session is paused, test master disable, the temporary hotkey, Resolve exit, and ResolveDuck exit separately. In Volume ducking mode, compare individual levels in Windows Volume Mixer before, during, and after playback. Change a ducked app’s volume manually and check that your change survives.
6. **Calibrate the screen method.** Use the timeline viewer Play button and repeat the silent transport and navigation checks. Move another window over the button, switch focus, resize Resolve, and try another DPI setting. Confirm the app releases media when detection is unavailable. Repeat after calibrating the new layout.
7. **Check Windows controls.** Verify startup at sign-in, tray minimize and restore, and the log. Confirm the executable and generated assets run on each Windows architecture you plan to distribute.

Record the Windows build, Resolve edition and version, detection method, timeline frame rate, media app and version, video site, and whether the native media panel showed a controllable session. For latency, measure from the Resolve transport transition to the first confirmed external session state change and report the selected pause/resume delays alongside the result.


## Hybrid regression and DPI

- In **Hybrid — Automatic**, calibrate the forward and reverse buttons on the Edit timeline viewer. Play a silent timeline with Space, then click the forward Play button. Use J for reverse and K to stop. Confirm that the timeline card follows actual playback even when the connection card reports **API busy**.
- Let the timeline run off its end, and then turn on looping and cross the loop boundary several times. Confirm external media resumes at the end and stays paused throughout a loop. Repeat with rapid play/stop and check the configured delays.
- Open a Resolve dialog or start a render with the timeline stopped. An API timeout alone must never pause an external player. Close the dialog and confirm the connection recovers without restarting either app.
- In **Diagnostics**, compare **Probe UI Automation** output with the timeline stopped and playing. Record each named candidate’s toggle and selection states and whether a provider delays the probe.
- Set Windows display scaling to 100%, 125%, 150%, 175%, and 200%. At each scale, check the 42-DIP vector header, the native title-bar and taskbar icons, the notification tray, and the executable icon in Explorer. Confirm the detector calibration panel and Diagnostics can be read at the window’s minimum size. Recalibrate the transport after changing Resolve’s DPI or layout.


## Workspace handshake and media command isolation

1. Quit older ResolveDuck instances. In this build, select **Workspace script** and install or update the per-user script. Run it once from Workspace and verify the console reports an RD2 handshake. In Diagnostics, confirm **Test Workspace script connection** gets a fresh timecode.
2. Run the same Workspace script again. Confirm an earlier worker retains its connection and the second invocation reports an actionable pipe error. Switch to screen-only mode and back within the retry window. Confirm the original worker can reconnect. Repeat across a quick ResolveDuck restart with Resolve still open.
3. With the timeline stopped, start an opted-in media app and leave an unrelated app already paused. Use **Test media pause**, then **Test media resume**. Confirm the selected player resumes from its paused position and the unrelated app remains paused. Repeat with a silent Resolve timeline in place of the diagnostic buttons and check both keyboard and mouse transport.
4. Open the Resolve console or another window away from the calibrated buttons. Verify the screen detector can still see the uncovered timeline controls. Cover the controls and confirm the detector reports unknown when timecode is also unavailable. Move the window away and check recovery without recalibration when size and DPI match.


## Native API comparison

1. In Resolve Studio, open a timeline on the Edit page and set external scripting to **Local**. Select **Detection → Local scripting only · diagnostic**. This mode disables media control for the comparison.
2. Keep the same project, timeline, and Edit page. With Resolve stopped, use **Reset native timing** in Diagnostics and allow the worker to bind the timeline. The main card identifies native cached timecode as the source when it can establish motion or a stationary timecode.
3. Restore Resolve to a regular window. Leave it focused, play a section at normal speed for a consistent interval such as 10 seconds, then stop. Repeat the same sequence while maximized without resetting the counters between the two states.
4. Compare the windowed and maximized GetCurrentTimecode rows in Diagnostics. Report call times, timeouts, timecode changes, and whether Playing appeared during each interval. A stationary timecode is evidence about the returned frames only. If a blocked call later completes after playback stops, it can appear as both a timeout and a slow response.
5. If you switch timeline or page, reset native timing to bind it again. Include both comparisons when sharing **Copy all diagnostic logs**. If the native probe behaves the same in both states and the regular mode changes source, compare the screen calibration dimensions and active detector.
