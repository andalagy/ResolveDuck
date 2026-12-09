# API research

## DaVinci Resolve

Blackmagic Design distributes the scripting reference in `%PROGRAMDATA%\Blackmagic Design\DaVinci Resolve\Support\Developer\Scripting\README.txt` on Windows. For this build I reviewed a public copy dated July 24, 2026, along with notes on the later Resolve 21.1 API surface. Direct access to Blackmagic Design’s support site was blocked by the cloud network and a local Resolve install was unavailable for cross-checking. The reviewed references expose no documented playback-state query, event, or transport subscription for the Resolve timeline. [Blackmagic support](https://www.blackmagicdesign.com/support/family/davinci-resolve-and-fusion) · [Vendor README mirror](https://github.com/samuelgursky/davinci-resolve-mcp/blob/main/docs/reference/resolve_scripting_api.txt) · [21.1 typed API notes](https://github.com/samuelgursky/davinci-resolve-mcp/blob/main/docs/reference/resolve-211-typed-api.md)

The Lua bridge uses:

| API | Purpose |
| --- | --- |
| `bmd.scriptapp("Resolve")` | Gets the Resolve scripting object when the Workspace launch did not supply a `resolve` global. |
| `Resolve:GetProjectManager()` and `ProjectManager:GetCurrentProject()` | Find the active project. |
| `Project:GetCurrentTimeline()` | Find the current timeline. |
| `Project:GetUniqueId()` and `Timeline:GetUniqueId()` | Scope the frame history across project and timeline changes. |
| `Resolve:GetCurrentPage()` | Limit detection to pages with documented timeline timecode. |
| `Timeline:GetSetting("timelineFrameRate")` and `Project:GetSetting("timelineFrameRate")` | Get the timeline rate, with the project rate as fallback. |
| `Timeline:GetCurrentTimecode()` | Read the current playhead timecode. |

The Studio connector uses FuScript’s interactive Lua mode to run the same read-only sampler. The Free connector uses the vendor’s Workspace script entry point, which is distinct from the Studio external scripting permission. Published community testing reports Workspace scripting on selected Resolve Free 21.x Windows versions. ResolveDuck’s Lua script itself still requires live Free and Studio verification. Menu installation is per-user. The app exchanges sample requests and responses with the script through two current-user-only Windows named pipes. It makes no network requests. [FuScript interactive integration reference](https://github.com/rubenphilipp/fuscript-mode) · [Community Workspace script compatibility notes](https://github.com/samuelgursky/davinci-resolve-mcp#davinci-resolve-free-edition)

A published probe reported repeated timeouts when reading timecode during active playback in Resolve Studio 21.0.2.4 on Windows. The app treats a stalled script connection as unavailable. A saved screen calibration can supply transport state while scripting is unavailable or slower than the visible indicator. [Resolve Studio runtime probe](https://github.com/Today20092/Davinci-Resolve-TimeTracker/issues/7)

The screen alternative compares a calibrated patch centered on the timeline Play button’s stopped and playing states. The application checks that Resolve owns the foreground window and the patch is visible, then requires a stable match across frames. It stores only the two calibration patches and does not use screen capture to infer audio activity.

## Windows

- GSMTC was introduced with Windows 10 build 17763. ResolveDuck uses `GlobalSystemMediaTransportControlsSessionManager.RequestAsync`, `GetSessions` and `SessionsChanged` for discovery. It uses each session’s `GetPlaybackInfo`, `PlaybackInfoChanged` and `MediaPropertiesChanged` to check eligibility and observe ownership changes. [Microsoft GSMTC manager](https://learn.microsoft.com/en-us/uwp/api/windows.media.control.globalsystemmediatransportcontrolssessionmanager) · [Microsoft documentation source](https://github.com/MicrosoftDocs/winrt-api/blob/docs/windows.media.control/globalsystemmediatransportcontrolssessionmanager_getsessions_2038394550.md)
- `TryPauseAsync` and `TryPlayAsync` are separate requests on a specific session. Each returns a Boolean. The app also checks the session’s published control flags and uses the underlying session’s COM identity for ownership. The application ID can be shared by several sessions and is used for user preferences. [Microsoft TryPauseAsync](https://learn.microsoft.com/en-us/uwp/api/windows.media.control.globalsystemmediatransportcontrolssession.trypauseasync) · [Microsoft TryPlayAsync](https://learn.microsoft.com/en-us/uwp/api/windows.media.control.globalsystemmediatransportcontrolssession.tryplayasync)
- The optional Volume ducking mode uses Windows Core Audio `ISimpleAudioVolume` via the MIT-licensed NAudio library. It tracks each live audio session by endpoint and session instance ID. It changes per-session volume and leaves system master volume and Resolve untouched. [Microsoft session volume controls](https://learn.microsoft.com/en-us/windows/win32/coreaudio/session-volume-controls) · [NAudio](https://github.com/naudio/NAudio)
