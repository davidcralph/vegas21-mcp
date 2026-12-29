# VEGAS Pro 21 MCP

Lets Claude inspect, edit, render, look at and listen to VEGAS Pro 21 projects.

```
Claude ──stdio──> server/vegas_mcp.py ──TCP 127.0.0.1:52121──> VegasMcpBridge.dll (inside VEGAS, UI thread)
                        │
                        └── ffmpeg · librosa · faster-whisper (frames, audio analysis, transcription)
```

- **`extension/`**: a .NET Framework 4.8 VEGAS extension. It listens on loopback and runs each request on the VEGAS UI thread, with a 60 s timeout.
  - `Mcp.cs` is a helper library. The typed tools use it, and so can `execute_csharp` scripts.
  - Start-up problems are logged to `%LOCALAPPDATA%\VegasMcp\bridge.log`.
- **`server/`**: the Python MCP server (`mcp` v2, run with uv). It forwards timeline tools to the extension, and runs the seeing and hearing tools itself.

## Install

> **Security:** the bridge has no authentication. While VEGAS is open, any program on your computer can run C# inside it through port 52121 (it only listens on 127.0.0.1).

Close VEGAS first, then run:

```powershell
.\install.ps1
```

This builds the DLL, copies it to `Documents\Vegas Application Extensions\`, and runs `uv sync`. VEGAS loads extensions only at startup and locks the DLL while it runs, so every extension rebuild means restarting VEGAS. Changes to the Python server don't need a restart.

`.mcp.json` registers the server for Claude Code in this folder. To use it from anywhere:

```powershell
claude mcp add vegas -s user -- uv run --directory C:/path/to/vegas21-mcp/server vegas_mcp.py
```

Requirements:
- **Windows** with **VEGAS Pro 21**. If it isn't in `C:\Program Files\VEGAS\VEGAS Pro 21.0`, set the `VegasDir` environment variable to its folder before running `install.ps1`.
- **[uv](https://docs.astral.sh/uv/)** on PATH.
- **ffmpeg** on PATH.
- **A .NET SDK**, which builds the extension and provides the modern C# compiler for scripts. If it is removed later, scripts fall back to C# 5.
- **Whisper models** download on first use. Transcription runs on the CPU unless the CUDA 12 cuBLAS and cuDNN libraries are installed.

## Tools (47)

Times are in seconds, and indexes start at 0.

| Group | Tools |
|---|---|
| Inspect | `ping`, `get_project`, `list_tracks`, `list_events`, `list_media`, `list_markers`, `get_selection` |
| Discover | `api_reference` (search or list any type in the live VEGAS scripting API: 364 types, about 5,400 members), `list_plugins` (search the installed plugins: about 1,000 video FX and 280 transitions here), `describe_plugin` (parameters and presets, leaves no trace), `describe_effect`, `list_render_templates` |
| Edit | `add_track`, `update_track`, `delete_track`, `add_media`, `add_generated`, `add_text`, `update_event` (move, trim, slip, speed, fades), `split_event`, `delete_event`, `crossfade`, `set_transition`, `add_effect`, `set_effect` (parameters and keyframes), `remove_effect`, `pan_crop`, `track_motion` (picture-in-picture, slides, spins), `list_envelopes`, `set_envelope` (volume, pan and opacity automation, speed ramps), `add_marker`, `add_region`, `delete_marker`, `set_cursor`, `set_selection` |
| Project | `backup_project`, `save_project`, `new_project`, `open_project` |
| Render | `render_start` (in the background, optionally waiting), `render_status`, `render_cancel` |
| See | `snapshot` (timeline frames as an image or contact sheet), `source_frames` (frames from any media file) |
| Hear | `analyze_audio` (tempo, beats, onsets, loudness, silences), `transcribe` (Whisper, word timings) |
| Script | `execute_csharp` (modern C# against the full ScriptPortal API, plus the `Mcp.*` helpers). The typed tools cover common jobs; scripts plus `api_reference` cover the rest of the API. |

## Behaviour and limits

- **Undo:**
  - Each edit tool call, and each `execute_csharp` run, should be one step in VEGAS's undo history, so you can undo it with Ctrl+Z. This is confirmed for simple edits; edits that change many things at once (such as `crossfade` with ripple) haven't been checked.
  - **Don't press Ctrl+Z while Claude is in the middle of a VEGAS operation.** A request that reaches VEGAS while it is undoing deadlocks it, and snapshots and render polling send requests several times a second.
  - If an edit or script fails partway, its changes are rolled back.
  - `dry_run=True` performs the edit, reports the result, and then rolls it back.
- **No undo tool:** VEGAS runs Edit > Undo asynchronously, and any request that arrives while it is running deadlocks VEGAS. The tool was removed after this happened in testing.
- **Snapshots** are single-frame renders through the Image Sequence renderer, about 1 s per frame. An all-black frame is re-rendered once automatically; if one is still black, re-check it before trusting it. `Vegas.SaveSnapshot` was dropped because it waits on the preview window and hangs when VEGAS is in the background.
- **Text positions** use 0..1 from the top-left, the same as `pan_crop`. The extension converts them for Titles & Text, which measures y from the bottom.
- **`open_project` and `new_project`** refuse to run when there are unsaved changes, unless you pass `discard_changes=True`. Otherwise VEGAS would show a blocking "save changes?" dialog.
- **`backup_project`** copies the saved `.veg` file, so unsaved changes are not in the backup.
- **Script memory:** each script run loads an assembly that is never unloaded.
- **Script timeout:** a request that times out can still run later on the UI thread.

## Port

The default port is 52121. To change it, set `VEGAS_MCP_PORT` for both VEGAS and the MCP server.

## License

[MIT No Attribution](LICENSE)
