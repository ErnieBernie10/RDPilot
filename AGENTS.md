BE BRIEF.

# Agent Notes

## Project Overview

This is an RDP client with:

- `RDPilot.Client`: .NET/Avalonia UI.
- `RDPilot.Wrapper`: native C shared library wrapping FreeRDP 3 APIs.

The client uses `DllImport("freerdp_wrapper")` to load the native wrapper copied beside the .NET output. Linux builds produce `RDPilot.Wrapper/build/native/libfreerdp_wrapper.so`.

Native sessions are handle-based. `rdp_session_connect` returns an opaque `rdp_session*`; resize, input, clipboard, disconnect, and free calls must use that handle. Do not reintroduce singleton native state for connection/session data.

Native module boundaries: `freerdp_wrapper.c` allocates/joins/frees sessions; `freerdp_wrapper_connection.c` owns FreeRDP instance setup and the event loop; `freerdp_wrapper_channels.c` routes channel attach/detach; `freerdp_wrapper_graphics.c` owns GDI/RDPGFX lifecycle; `freerdp_wrapper_display.c` applies queued monitor layouts; `freerdp_wrapper_frame.c` owns dirty-frame publication and locked presentation. Clipboard, pointer and input keep their existing modules. Module headers are private; `freerdp_wrapper.h` remains the public ABI.

## Build And Run

Use the solution build; the .NET project configures/builds the native CMake wrapper automatically.

```sh
dotnet build RDPilot.slnx
dotnet run --project RDPilot.Client/RDPilot.Client.csproj
```

System dependencies currently expected on Linux:

- .NET SDK 10+
- CMake
- C compiler
- pkg-config/pkgconf
- FreeRDP 3 development files: `freerdp3`, `freerdp-client3`, `winpr3`

## Native/Managed Boundary

Policy lives in safe C#. The native wrapper is a thin FreeRDP host shim with no policy decisions.

**Managed-owned (safe C#, no `unsafe` blocks):**
- Resize debounce/coalescing: `ViewportResolutionUpdateScheduler` (quiet-period + min-interval).
- Pointer-move coalescing/throttling: `PointerInputSender` (latest-only, ~125 Hz min interval).
- Option normalization: `RdpSessionOptions` (color depth, connection type, DPI scale clamping, resolution clamping, port, NLA, direct-connect host pre-resolution). `RdpSessionStartRequest.CreateConnectPlan` is the single place that computes every connect-time wire value; DNS and keyboard-layout lookups come in through `RdpConnectEnvironment` so it is testable off Windows. `NativeRdpSession.Connect` only copies the plan into the `rdp_session_config` struct.
- Clipboard file-list shaping: C# sends paths via native `clear/add/commit` primitives.
- All callback marshaling uses safe `Marshal.PtrToStringUTF8` / `Marshal.ReadIntPtr`.

**Native-owned (FreeRDP mechanics only):**
- FreeRDP event loop, channel setup/callbacks, GDI/RDPGFX framebuffer lifecycle.
- CLIPRDR protocol handling (text, files, bitmap format negotiation).
- RDP-thread input delivery via a simple ordered queue (no coalescing/throttling policy).
- RDP-thread resolution application via `SendMonitorLayout` (no debounce policy).
- Direct FreeRDP settings writes (values are pre-normalized by C#). `rdp_session_connect` takes one `rdp_session_config` (leading `size`, UTF-8 string pointers, fixed-width scalars, `uint8_t` flags) plus the callbacks; append new fields at the end and keep `NativeWrapper.RdpSessionConfig` in the same order.

Do not reintroduce `unsafe` into `RDPilot.Client.csproj`. Do not reintroduce policy logic (debounce, coalescing, normalization) into the native wrapper.

## Native Wrapper Notes

Important FreeRDP 3 details discovered during dynamic-resolution work:

- Raw `freerdp_new()` does not automatically load client channels.
- The wrapper must set `g_instance->LoadChannels = freerdp_client_load_channels` before connect.
- The wrapper must register the static addin provider with `freerdp_register_addin_provider(freerdp_channels_load_static_addin_entry, 0)`.
- `FreeRDP_SupportDisplayControl = TRUE` enables the `disp` dynamic channel through FreeRDP's client channel loader.
- `FreeRDP_DynamicResolutionUpdate = TRUE` is also set for dynamic-resolution behavior.
- Dynamic resolution uses `DispClientContext->SendMonitorLayout` after the `DisplayControlCaps` callback fires.
- Do not send monitor layout updates directly from Avalonia/UI thread. Queue them and send from the RDP thread.

Current resize behavior (managed-owned policy):

- `ViewportResolutionService` ignores sizes below `640x480` and minimized-window events.
- `ViewportResolutionUpdateScheduler` applies a quiet-period and minimum-interval debounce before forwarding to `RdpSessionViewModel.UpdateResolution`, which normalizes via `RdpSessionOptions` and forwards to native.
- Native queues the latest target size and applies `SendMonitorLayout` on the next RDP loop iteration (no debounce policy).
- Native resizes local GDI framebuffer after a successful layout send so Avalonia can resize its bitmap.

Input behavior (managed-owned policy):

- Do not call FreeRDP input APIs directly from Avalonia/UI event handlers.
- `PointerInputSender` owns all pointer input (move, press, release, wheel) for the selected session and scales DIPs to desktop pixels with the session's render scaling. Moves are coalesced latest-only and throttled to ~125 Hz (8 ms min interval); the throttled send is posted to the UI thread. Press/release/wheel send the pending move synchronously first, so native always receives the move before the button. Never route that flush through `Post`: a posted move lands after the button and drags the remote pointer back.
- Keyboard input goes from `RdpViewportPresenter` straight to `SelectedSession.Send(KeyInput)`; `MainWindowViewModel` does not forward input.
- Native input is a simple ordered FIFO queue drained on the RDP thread. No coalescing or throttling policy in native code.
- The RDP loop is the canonical FreeRDP event-driven form (matches `wfreerdp`/`xfreerdp`): `freerdp_get_event_handles` → `WaitForManyObjects(..., INPUT_LOOP_TIMEOUT_MS=10)` → `freerdp_check_event_handles` (single call). Network data wakes the loop immediately; idle polls are capped at ~100 Hz.
- Current low-latency profile uses 16-bit color, compression, bitmap cache, WAN connection type, disabled audio/device redirection, and disabled desktop visual effects.

## Rendering Notes

The default rendering mode is now `gfx-gdi` (RDPGFX with FreeRDP's standard `gdi_graphics_pipeline_init`, aligned with `wfreerdp`). The custom `rdpgfx-surface` path has been removed; only `gfx-gdi` and the legacy `classic-gdi` mode remain. `classic-gdi` is kept for fallback only and is not the production path. Set `RDPILOT_RENDERING_MODE=classic-gdi` to force the legacy path.

Shared-buffer presentation (mirrors `wfreerdp.exe`):

- `FreeRDP_SoftwareGdi` is now `TRUE` in gfx mode and the wrapper uses FreeRDP's standard `gdi_graphics_pipeline_init` (no `gdi_graphics_pipeline_init_ex`, no `SurfaceCommand`/`EndFrame`/`UpdateSurfaceArea` overrides, no surface-renderer dirty tracking).
- FreeRDP decodes RDPEGFX surfaces directly into the GDI primary buffer (`gdi->primary_buffer`) using `PIXEL_FORMAT_BGRX32`.
- `on_end_paint` (native, RDP thread) unions `hwnd->cinvalid[]` into a single extents rect, stores it into the native pending slot under `frame_lock`, and invokes the C# `FrameCallback` with the *live* `gdi->primary_buffer` pointer plus the dirty extents. **No pixel copy happens on the RDP thread.** This mirrors `wf_end_paint`, which only calls `InvalidateRect`.
- `rdp_session_present` (UI thread) atomically copies the dirty rect from the live `gdi->primary_buffer` into a caller-provided destination buffer **under `frame_lock`**, which is also held across `gdi_resize`. This prevents the primary buffer from being freed/reallocated mid-copy (unlike `wfreerdp`, which runs decode and present on a single message thread, our RDP thread and UI thread are separate). The function returns the dirty rect or signals a resize race so the caller can recreate its bitmap.
- `resize_local_framebuffer` holds `frame_lock` across `gdi_resize`, then resets the pending dirty rect to full screen and notifies C# via the `FrameCallback`.
- The C# `FrameCallback` (`OnFrameReceived`) does not copy bytes; it records the dirty rect/dims and posts a UI-thread present. `ManagedFramePresenter.Present` runs on the UI thread, calls `rdp_session_present` (which does the locked copy natively), recreates the `WriteableBitmap` on resize, and triggers one `InvalidateVisual` per logical desktop frame.
- The managed renderer keeps only the newest pending frame geometry (last-write-wins with dirty-rect union across frames that arrive while a present is already queued). Intermediate frames are intentionally dropped to bound latency under drag, exactly like Windows coalescing `InvalidateRect` calls.

RDPGFX investigation notes (historical context):

- If switching back from the old experimental branch/stash to a clean tree, delete `RDPilot.Wrapper/build/vcpkg-msvc` if CMake complains about missing root `vcpkg.json`; the stale CMake cache may still point at the manifest from the experimental branch.
- `wfreerdp.exe` was used for historical Windows diagnostics. If you use it again, ensure the matching FreeRDP runtime DLLs are beside the executable.
- `wfreerdp` uses `PIXEL_FORMAT_BGRX32` local framebuffer and FreeRDP's standard Windows GDI presentation (`InvalidateRect`/`BitBlt`) with `gdi_graphics_pipeline_init`. RDPilot now matches that path on the native side and only deviates on the present primitive (Avalonia `WriteableBitmap` instead of `BitBlt`).
- FreeRDP with `ffmpeg` enabled defines `WITH_GFX_H264`; without the manifest/ffmpeg build it does not advertise/decode RDPGFX H.264/AVC.
- Even with `WITH_GFX_H264`, tested servers confirmed `RDPGFX_CAPVERSION_81` with AVC420 flag `0x00000002` but still sent `avc=0`; actual updates were ClearCodec/progressive.
- The smoother server was smoother because it delivered far steadier ClearCodec updates, often around 26-31 FPS. The slower server delivered far fewer completed frames despite similar caps.
- Frame acknowledgements are required for these servers. Disabling RDPGFX frame ack froze the session. QoE ack did not resolve pacing issues.
- RDPGFX honors the configured color depth, connection type, and visual-effect quality settings. Its local GDI primary buffer remains `PIXEL_FORMAT_BGRX32` regardless of the negotiated color depth.
- Managed option normalization represents `Autodetect` as `NetworkAutoDetect=TRUE` with no server quality hint (`ConnectionType=0`). Sending connection type 7 lets Windows select a high-quality experience that can override explicit visual-effect flags.
- The default `RDPILOT_GFX_CODEC_POLICY` is now `server` (don't filter caps, let the server pick the best codec — matches `wfreerdp`). Forcing `avc420`/`sharp` filters out ClearCodec/Progressive and made tested servers send 2-20 fps with 100-1500 ms frame gaps during drag; `wfreerdp` advertises all caps and the server picks ClearCodec for sharp content. Override with `avc`/`avc420`/`sharp` only for diagnostics.

Do not treat `SurfaceBits` as a full-frame callback. It may represent partial/alternate-surface bitmap data. Full-frame delivery to C# must use the GDI primary framebuffer from `EndPaint`/resize notifications.

Perf logs:

- `[PERF_NATIVE]` reports FreeRDP frame cadence and estimated full-frame throughput.
- `[PERF_UI]` reports managed receive/present/dropped rates, copied MiB/s, queue delay, and approximate input-to-next-render delay.
- `[PERF_LOOP]` reports RDP loop phase timings; under drag the `checkFdsMax` phase should no longer carry a per-frame memcpy.
- `[PERF_INPUT]` appears only when input drops or large mouse-move coalescing batches happen.

## Cursor Notes

FreeRDP does **not** composite the pointer into the framebuffer, so the remote cursor never arrives
through the frame path. It comes from the `rdpPointer` class in `freerdp_wrapper_pointer.c` and is
applied as a real OS cursor on `RdpImage`.

- `register_pointer_class` must run before connect **and** after every `gdi_init` (startup and
  `on_graphics_reset`), next to the update re-hooks. Unregistered, every shape is silently dropped.
- Threading mirrors the frame path: `Pointer_Set` fires a metadata-only `CursorCallback` on the RDP
  thread; the UI thread pulls pixels with `rdp_session_copy_cursor_image` under `cursor_lock`.
- **Cursor bitmaps are `AlphaFormat.Unpremul`** (the framebuffer is `Premul`) — FreeRDP produces
  straight alpha. Wrong here means haloed cursors, not a crash.
- `Pointer_SetPosition` is an intentional no-op; honouring it would warp the physical mouse.

## Clipboard Notes

Clipboard redirection currently supports text and file copy/paste in both directions:

- Native wrapper enables `FreeRDP_RedirectClipboard` and handles the static `cliprdr` channel.
- The wrapper sends cliprdr client capabilities on `MonitorReady` before advertising local formats.
- Text uses `CF_UNICODETEXT`.
- Local-to-remote files use `FileGroupDescriptorW` / `FileContents` streaming on `cliprdr` and currently advertise long format names with file paths omitted (matches the working `wfreerdp` behavior used during implementation). C# sends file paths through native `rdp_session_clipboard_clear_local_files` / `rdp_session_clipboard_add_local_file` / `rdp_session_clipboard_commit_local_files` primitives (no managed pointer-array construction).
- C# owns interaction with Avalonia's `TopLevel.Clipboard`; native calls back with remote UTF-8 text and C# writes it to the local OS clipboard.
- `Services/ClipboardSync` is the one managed clipboard module: polling, echo suppression (bitmaps by a hash of the converted DIB, so same-size images with different content are still sent), empty-read debounce, download cancellation and remote-to-local writes. It subscribes directly to the selected session's `RemoteClipboardTextReceived` / `RemoteClipboardFilesReceived` (raised on the RDP thread, posted to the UI thread) and follows selection through `ISelectedSessionSource` (implemented by `MainWindowViewModel`). Do not relay clipboard data through the shell, view or presenter again.
- Local-to-remote clipboard uses an Avalonia-side polling timer. Text is cached as the latest non-empty string in native code so the RDP thread can answer remote paste requests synchronously; file offers are rebuilt from the current Avalonia clipboard file list.
- Empty local clipboard reads are ignored because Avalonia/platform clipboard reads may transiently return empty values and should not clear the remote clipboard offer.
- Remote-to-local files are read on demand, never downloaded eagerly by native. Native fetches only the server's `FileGroupDescriptorW` and hands it to C# verbatim with its `remote_generation` (`ClipboardFilesCallback`). C# reads contents through `rdp_session_clipboard_request_remote_file_contents` (caller-chosen stream id, answered exactly once by `ClipboardFileContentsCallback`, including on clipboard change or channel close). `RdpSessionRuntime` matches answers to requests by stream id; `RemoteFileReader` keeps a window of 8 × 256 KiB range requests in flight, because one request per round trip caps throughput at about 1 MB/s.
- Windows: `WindowsVirtualFileClipboard` puts an OLE `IDataObject` (FileGroupDescriptorW + FileContents `IStream`s) on the clipboard from its own STA thread, like mstsc, so Explorer pulls bytes only on paste and shows its own progress. Stream reads block on network round trips, which is why it is not the Avalonia UI thread. While it owns the clipboard, local polling is skipped; reading it back would announce an empty clipboard to the server and take ownership away mid-paste.
- Other platforms cannot paste virtual files, so `RemoteFileDownloader` writes the offer into `AppDataPaths.ClipboardCacheDirectory` (one directory per offer, previous ones deleted, partial downloads removed) and then publishes the paths. A remote text copy, a local copy, or a tab change cancels the download; an empty local clipboard is not announced while one runs.
- Remote data requests are matched to responses FIFO (`remote_requests` queue); CLIPRDR responses carry no id. Every server format list bumps `remote_generation`; answers for an older generation are dropped, and outstanding file contents requests are failed. Never go back to a single "pending format id": back-to-back server copies then misparse text as a file descriptor (and vice versa) and drop the copy.
- A failed remote data request is retried with backoff (25 ms … 800 ms) from the RDP loop; a file list that never renders falls back to the offered text. rdpclip fails requests while the source app still holds the server clipboard, and we fetch eagerly at exactly that moment.
- Each RDP loop iteration takes the queued input (`take_pending_input`), then runs `process_pending_clipboard` and flushes channel writes (`freerdp_channels_check_fds`) when it queued a cliprdr PDU, then sends the input (`send_input_batch`), so "copy locally, Ctrl+V in the session" reaches the server as format list then keystroke. Take the input before checking the clipboard: checking first lets a copy and a key queued in between go out key first.
- The view also polls the local clipboard immediately on window activation, not only on the 500 ms timer.
- Bitmap, HTML, and custom clipboard formats are not implemented yet.

## End-to-End Tests

`RDPilot.Wrapper/tests/clipboard_e2e.c` hosts a scriptable FreeRDP server in-process and drives the wrapper's public API against it (no .NET, no real RDP server). It covers clipboard both ways, large payloads, rdpclip-style failed/slow answers, bursts, files-then-text, pipelined remote file reads, a clipboard change during a file read, and copy-then-paste ordering. Build with `-DRDPILOT_BUILD_E2E_TESTS=ON` (needs `freerdp-server3` and `openssl`), run `ctest` or `rdpilot_clipboard_e2e --iterations N [--scenario NAME] [--verbose]`. It reports a pass rate per scenario; flaky behaviour shows up as less than N/N. Add a scenario here before fixing any clipboard bug.

Credential-less connects set `FreeRDP_ExtSecurity` off together with `NlaSecurity`; otherwise FreeRDP still offers HYBRID_EX and a server that allows but does not require NLA picks it and the connect fails with `SEC_E_NO_CREDENTIALS`.

## Avalonia Notes

Connection management UI:

- `MainWindow` is a management shell: navigation rail, session tab strip, RDP viewport and status bar. With no session selected the viewport shows the launcher; with one selected the rail opens the connections overlay. Both host the same `ConnectionListView` (filter, rows with Connect, Edit and Delete), filtered by `MainWindowViewModel.ConnectionFilter`.
- Colors come from the `Rp*` brushes and the Fluent palettes in `App.axaml` (Dark and Light variants); do not hard-code colors in views. Fluent's primary button class is lowercase `accent`.
- Each connection gets a stable monogram and color from `ConnectionMarks` (keyed by connection ID), shown in the launcher, the overlay and its session tab.
- Add/edit runs through `ConnectionEditorWindow`; keep password fields out of the main shell.
- `MainWindowViewModel` owns saved profile loading, selected connection state, tab collection, and connect/disconnect/close-tab commands.
- `RdpSessionRuntime` owns one native session handle, the rooted native callback delegates, callback marshalling, native free and all liveness gating. It exposes typed operations (`Send(KeyInput|PointerInput)`, `OfferText/Files/Bitmap`, `Resize`, `PresentInto`, `CopyCursor`, `DisconnectAsync`) and `RdpSessionStatus` events; native status ints never leave its callback adapter. `INativeRdpSession` is its private seam to native and is never handed out. `RdpSessionViewModel` owns bindable session state, UI-thread posting and managed frame/cursor presentation, and calls those operations without guarding them itself. Tests drive status through the fake native adapters (`SessionTestContext`), not through test-only hooks. `RdpSessionStartRequest` groups normalized, transient connection inputs (including credentials); never persist or log it.
- Session constructors must not connect. `RdpSessionFactory` calls explicit `Start(request)` only after presentation and runtime subscriptions are assembled; credentials are not retained by the view model. Runtime disposal during startup must free any subsequently returned handle instead of publishing it.
- `Connect` creates a new tab/session even when another tab for the same saved connection already exists.
- Switching tabs must not disconnect background sessions. Input, resize, and local clipboard updates should route only to `SelectedSession`.
- `RdpViewportView` owns the `ClipboardSync` lifetime (start on attach, stop on detach, `UseSource` on data-context change); it invalidates in-flight work on tab changes/detach. `FullscreenWindowController` owns fullscreen layout, toolbar reveal timing and the visibility of the rail and status bar (persisted `ShowNavigationRail`/`ShowStatusBar`, toggled from the tab bar's `...` menu); `MainWindow` remains responsible for platform keyboard-grab lifecycle.
- `TitleBarController` puts the tab row in the window title bar. The hint works on Windows and on Wayland compositors without server-side decorations (GNOME); X11 and KDE ignore it and keep the tabs in their own row, so follow `Window.IsExtendedIntoWindowDecorations`, never the OS. Inside the title bar only elements with `WindowDecorationProperties.ElementRole="User"` get clicks; anything else drags the window. On Wayland the controller does dragging and double-click-to-maximize itself, because Avalonia turns every press on a `TitleBar` element into a move. In fullscreen it swaps in an empty decorations theme, because Avalonia otherwise reveals its own title bar over the toolbar.
- `SessionTabsPanel` keeps the tabs on one row: they shrink to `MinTabWidth`, then the row scrolls. The title bar has a fixed height, so tabs must never wrap.
- `ClipboardSync` increments a generation on every selection transition, including A → B → A, and checks session identity plus generation in its single `IsCurrent`. Identity checks alone cannot reject stale async work when the original tab becomes selected again.
- `ConnectionStore` stores non-secret metadata in per-user `connections.json` via `AppDataPaths`.
- `connection.local.json` is only a local development/import convenience and must remain ignored by Git.

Credential storage:

- Do not store passwords in `connections.json` or source files.
- `SecretStore.CreateDefault()` selects Windows Credential Manager, macOS Keychain, or Linux Secret Service via `secret-tool`.
- Linux password save/load requires a working Secret Service session and `secret-tool`; do not silently fall back to plaintext.
- Secret keys are derived from the saved connection ID with `SecretStore.PasswordKey` and `SecretStore.GatewayPasswordKey`.

The initial RDP size comes from the measured `ScrollViewer` viewport (in DIPs) multiplied by `Window.RenderScaling` to get physical pixels. The `Image` uses `Stretch="Fill"` with explicit `Width`/`Height` bound to `SelectedSession.DisplayWidth`/`DisplayHeight` (= framebuffer pixels / render scaling), so the bitmap maps 1:1 to physical display pixels → sharp on both 100% and scaled displays.

The startup window is intentionally large (`1440x900`) with `MinWidth="900"` and `MinHeight="600"` so the first connection gets a usable initial desktop size.

Keyboard handling is scoped to the RDP image but registered on the window's tunnel route with handled events included. This keeps chords such as `Ctrl+Tab` from losing key-up events while still allowing connection text boxes to receive normal typing when focused. This is the ungrabbed path; see "Keyboard Grab" below for the other one.

## Keyboard Grab

There are two mutually exclusive keyboard input paths and they must never both be live:

- **Ungrabbed (default, all platforms):** Avalonia tunnel handlers → `RdpViewportPresenter.HandleKeyDown/Up` → `RdpKeyboardInputMapper.TryMapKey` (Avalonia `Key` → PC/XT set-1 scancode).
- **Grabbed (Windows only):** a `WH_KEYBOARD_LL` hook in `Services/WindowsKeyboardGrab.cs` suppresses every key locally (returns `1`) and raises `KeyIntercepted` → `RdpViewportPresenter.HandleGrabbedKey`. Scancodes come straight from `KBDLLHOOKSTRUCT` via `Services/KeyboardGrabScanCodeMapper.cs`, so this path is layout-independent and does not use `RdpKeyboardInputMapper.TryMapKey`.

`RdpViewportPresenter.SetKeyboardGrabActive` switches between them and flushes the outgoing path's held keys, otherwise modifiers stick on the remote host. `ShouldHandleKeyboardEvent` returns `false` while grabbed so the two paths can never double-send.

Rules:

- The hook callback runs on the Avalonia UI thread. Keep it fast, lock-free and log-free — exceeding `LowLevelHooksTimeout` (~300 ms) makes Windows silently drop the hook. `MainWindow.OnWindowActivated` re-arms it.
- Never leave the hook installed while disengaged; it is global and sees every keystroke on the machine.
- Interception is scoped to `GetForegroundWindow() == our HWND`, and `MainWindow.OnWindowDeactivated` force-releases the grab. With no release hotkey, that is the user's only escape route.
- Grab state is transient per session (`RdpSessionViewModel.IsKeyboardGrabbed`), mirrored to `MainWindowViewModel.IsKeyboardGrabActive` for the toolbar. Do not persist it to `connections.json` or `settings.json`.
- `IKeyboardGrab.IsSupported` is false on Linux (`NullKeyboardGrab`); the toolbar toggle binds `IsEnabled` to it. X11 `XGrabKeyboard` would be a *different* design — it redirects rather than suppresses, so it keeps the Avalonia path as the transport and would need `LWin`/`RWin` added to `RdpKeyboardInputMapper`. Wayland cannot grab at all without `zwp_keyboard_shortcuts_inhibit_manager_v1`.
- `Ctrl+Alt+Del` is unhookable; `RdpSessionViewModel.SendCtrlAltDel` emits the scancode sequence explicitly.

## Test Notes

Use `RDPilot.Client.Tests/AvaloniaTestEnvironment` for any test that touches Avalonia objects or code paths that use `Dispatcher.UIThread`.

Tests run on xUnit v3 through `xunit.v3.mtp-off`, so `dotnet test` stays on VSTest with `xunit.runner.visualstudio` (the .NET 10 SDK rejects Microsoft Testing Platform projects in VSTest mode). xUnit v3 gives tests no `SynchronizationContext`, so `RunOnUiThreadAsync` hops back to the thread pool before resuming the test; resuming on the headless UI thread deadlocks the next `RunOnUiThread`.

- Call `AvaloniaTestEnvironment.EnsureInitialized()` at the start of UI-sensitive tests.
- Use `AvaloniaTestEnvironment.RunOnUiThread(Action)` and `RunOnUiThread<T>(Func<T>)` to create/dispose Avalonia objects and to invoke methods that must run on the real headless UI thread.
- Use `RunPendingDispatcherJobs()` only to flush work that was queued with `Dispatcher.UIThread.Post` from a non-UI thread. This is important for race tests where the production code intentionally posts back to the UI thread.
- For race-style tests, preserve the real ordering. Example: call the callback on the non-UI test thread so it queues UI work, then dispose/mutate state, then call `RunPendingDispatcherJobs()` and assert the queued work was dropped.
- Do not call `Dispatcher.UIThread.RunJobs()` or `Dispatcher.UIThread.MainLoop()` directly in tests. On the Avalonia 12.x headless platform these can hang when used from the wrong thread or outside the headless session flow.
- Do not add test-only hooks, fake `Post` delegates, or production behavior changes just to make tests pass. Fix the test harness to use the real headless UI thread instead.
- Keep pure logic tests free of Avalonia when possible. `ViewportResolutionUpdateScheduler`, `RdpSessionOptions`, input mappers, and other non-UI helpers should be tested without the headless session.
- For `ManagedFramePresenter` tests specifically, create the presenter on the UI thread and invoke `EnqueueFrame` on the UI thread for normal presentation/coalescing cases. For dispose-before-present races, queue work from the test thread, dispose on the UI thread, then flush posted jobs.
- For `RdpSessionViewModel` callback tests, distinguish between synchronous UI-thread execution and posted UI-thread work. `OnStatusChanged` posts; clipboard text/file callbacks do not. Structure tests accordingly.

## HiDPI Notes

- The host's render scaling is read from `Window.RenderScaling` (a `TopLevel` property). The view (`RdpViewportView`) computes physical pixel dimensions = DIP viewport size × render scaling, and passes them to the native wrapper as `DesktopWidth`/`DesktopHeight`.
- The two scale factors have **different valid ranges** and are normalized separately in `RdpSessionOptions`: `ClampDpiScalePercent` keeps the real percentage for `desktopScaleFactor` (100–500), `ToDeviceScalePercent` snaps `deviceScaleFactor` to the nearest of 100/140/180. Both cross the boundary as `rdp_session_config` fields; native does not reinterpret them. Snapping *both* is what makes a 150% display render ~20% too large, and an out-of-range device factor makes the server discard the desktop factor too.
- DPI scale is **locked at connect time** — `rdp_session_update_resolution` does NOT change the DPI factors. The Windows RDP server does not reliably handle mid-session `desktopScaleFactor` changes (UWP processes like the Start Menu don't reflow). Only the pixel resolution changes dynamically when the window moves between monitors with different DPI. This matches mstsc behaviour.
- Because of that lock, the scale must reach `MainWindowViewModel` **before** the first session is created. `RdpViewportPresenter` therefore reports scale and size independently: `UpdateRenderScaling` always fires, `UpdateResolution` only once there is a viewport big enough to measure. Do not fold them back together — the viewport `ScrollViewer` is collapsed until a session is live, so gating the scale on a measurable size strands every first connect at 100%.
- Viewport size is measured from `ViewportHost` (the always-visible `Grid`), not from the collapsed `RdpScrollViewer`. Both report the same size once a session is up.
- `RdpSessionViewModel._renderScaling` owns coordinate scaling (pointer DIP coords × scaling → desktop coords) and `DisplayWidth`/`DisplayHeight`. `ManagedFramePresenter` keeps its own copy but never reads it.
- `Window.LayoutUpdated` is monitored for render-scaling changes (e.g. window dragged to a different-DPI monitor). The handler triggers a resolution update with the new physical pixel size while keeping the connect-time DPI scale.
- Skia (Avalonia's default renderer) **ignores bitmap DPI** — `IBitmap.Dpi` always returns 96 DPI regardless of the `Vector` passed to the `WriteableBitmap` constructor. This is why we use explicit `Image.Width`/`Height` binding + `Stretch="Fill"` instead of relying on bitmap DPI for display sizing.

## Update Notes

- `AppUpdateEnvironment.Detect` picks the channel: Inno installs on Windows (`unins000.exe` beside the exe) update in-app, other Linux installs only get a "use your package manager" notice, Flatpak and local `0.1.0` builds never check.
- The in-app update runs the same Inno installer winget installs (same `AppId`, per-user), so the Add/Remove Programs version winget reads stays in sync. Never shell out to `winget upgrade`.
- The installer is downloaded from the latest GitHub release and must match the release's `.sha256` asset before it runs. Installer and checksum asset names are coupled to `windows-installer.yml`.
- The updater passes `/relaunch=1`; the `.iss` restarts the app only then, because winget also installs silently.
- Tagged releases open the winget-pkgs PR through `winget-releaser`, which needs the `WINGET_TOKEN` secret (classic PAT, `public_repo`).

## Security Notes

Credentials were previously hardcoded in the view model. Do not reintroduce real credentials into source files.

The native wrapper sets `FreeRDP_IgnoreCertificate = FALSE` and provides a `CertificateDecisionCallback` so the host can prompt the user to accept/reject certificates. Trusted fingerprints can be persisted via `ICertificateTrustStore`.

## Flatpak Notes

App ID is `io.github.ErnieBernie10.RDPilot`. Everything lives in `packaging/flatpak/` and is
laid out flat so the directory can be copied straight into the Flathub repo.

- The Flatpak build has **no network**. Every NuGet package is declared in
  `nuget-sources.json`, regenerated by `generate-nuget-sources.sh` (needs Linux + flatpak).
  Regenerate and commit it whenever a `PackageReference` changes, or the build breaks.
- `nuget-sources.json` is also coupled to the SDK patch inside the `dotnet10` extension.
  `microsoft.netcore.app.host.linux-x64` (the apphost for `--self-contained false -r
  linux-x64`) is not bundled with the extension, so its version must match what that SDK
  asks for. An NU1101 on that package after a runtime bump means: regenerate the file.
- The manifest deletes the repo `NuGet.config` before `dotnet publish`; its remote feeds are
  unreachable in the sandbox.
- FreeRDP 3 is **not** in the freedesktop runtime, so the manifest builds it. Keep the
  pkg-config discovery path in `RDPilot.Wrapper/CMakeLists.txt` working — that is what lets
  the wrapper find it in `/app` with no code changes.
- `secret-tool` is not in the runtime either; `libsecret` is built as a module purely to
  supply that binary, which `SecretStore` shells out to. Dropping the module needs
  `SecretStore` to stop shelling out — it is not a permissions question.
- **Inside the sandbox libsecret does not use the Secret Service.**
  `backend_get_impl_type()` selects its `file` backend whenever `/.flatpak-info` exists and
  `org.freedesktop.portal.Secret` answers a version query; it takes a per-app master key
  from that portal and encrypts its own `$XDG_DATA_HOME/keyrings/default.keyring` (whose
  header is the legacy `GnomeKeyring\n\r\0\n` magic — that says nothing about
  gnome-keyring). `secret-tool store/lookup/clear` route through `secret_backend_get()`, so
  all three of `SecretStore`'s calls take that path; only its `search`/`lock` verbs would
  hit D-Bus. Consequence: saved passwords are app-private, invisible to
  seahorse/kwalletmanager, **not shared with the native Arch package**, and destroyed by
  `flatpak uninstall --delete-data`.
- `--talk-name=org.freedesktop.secrets` is kept as the **fallback leg**, not for the portal
  path. With no `org.freedesktop.impl.portal.Secret` backend (Plasma older than the KWallet
  ksecretd bridge, KeePassXC as the Secret Service provider, bare WMs) the version check
  fails and libsecret falls back to D-Bus. `SecretStore` refuses to degrade to plaintext, so
  removing the permission turns that into a hard failure. Reproduce the fallback branch with
  `flatpak run --env=SECRET_BACKEND=service [--no-talk-name=org.freedesktop.secrets] …`.
- Keep `finish-args` minimal. No `--filesystem` is currently justified. Remote-to-local
  clipboard files are downloaded to `$XDG_CACHE_HOME` (`~/.var/app/<id>/cache`), which host
  file managers can read without extra permissions.
- H.264 RDPGFX only decodes when `org.freedesktop.Platform.codecs-extra//25.08-extra` is
  installed — the base runtime builds ffmpeg with `--disable-decoder="h264,hevc,vc1,vvc"`.
  The manifest deliberately has **no** `add-extensions` block for it: the Platform declares
  that extension point itself (`directory: %{lib}/codecs-extra`, `add-ld-path: lib`). Note
  the branch is `25.08-extra`, not `25.08`. This extension was called
  `org.freedesktop.Platform.ffmpeg-full` in freedesktop-sdk 24.08 and earlier.
- App icon for packaging is `RDPilot.Client/Assets/rdpilot-app-icon.svg` (plus a 256x256
  PNG). The older `screen-alt-2-red-corner-line.svg` has no background fill and must not be
  used as an app icon.

Traps that cost a CI round-trip each; do not undo these:

- `build-options` must use **`prepend-path`**, not `append-path` (which the dotnet10 README
  suggests). The `dotnet` module's `install.sh` creates `/app/bin/dotnet`, a runtime-only
  copy, and `/app/bin` precedes an appended SDK path — `dotnet publish` then fails with
  "No .NET SDKs were found".
- cmake modules need **`builddir: true`**. flatpak-builder configures in-source otherwise,
  and FreeRDP's `cmake/PreventInSourceBuilds.cmake` aborts.
- FreeRDP options whose default is a computed variable rather than a literal switch
  themselves on and then hard-require a dependency. `WITH_FUSE` is the live example
  (`pkg_check_modules(FUSE3 REQUIRED ...)`); it only powers FreeRDP's own client clipboard
  file paste, which RDPilot does not use. Pin them all explicitly.
- The SDK ships CMake 4, which dropped `cmake_minimum_required` below 3.5. cJSON still
  declares 3.0, hence `-DCMAKE_POLICY_VERSION_MINIMUM=3.5` on that module.
- Only files under `packaging/flatpak/` come from the manifest directory. Icons and `LICENSE`
  are read from the **pinned git checkout**, so the pin must be at or after the commit that
  introduced them.
- `appstream-external-screenshot-url` and `appstream-remote-icon-not-mirrored` cannot pass
  outside Flathub's pipeline; the workflow filters exactly those two. See
  `packaging/flatpak/README.md`.

## Current Verification

At the time these notes were written:

```sh
dotnet build RDPilot.slnx
```

passes with zero errors. The C# layer has no `unsafe` blocks (`AllowUnsafeBlocks` is removed from `RDPilot.Client.csproj`). All option normalization, resize debounce, and input coalescing policy is tested via focused managed tests.

## Project Status

Open work items are this repo's GitHub issues labeled `agent-inbox`; the issue list is the work ledger and the only project-management store. Read the open issues before planning work. Standing architecture rules stay in this file.
