"""MCP server for VEGAS Pro 21.

Timeline tools are forwarded to the VegasMcpBridge extension running inside VEGAS
(127.0.0.1, port 52121 or VEGAS_MCP_PORT). Seeing and hearing tools (frames, audio
analysis, transcription) run here with ffmpeg, librosa and faster-whisper.

All times are in seconds. Track, event and effect indexes are 0-based.
"""

import base64
import io
import json
import math
import os
import shutil
import socket
import subprocess
import tempfile
import time
from pathlib import Path
from typing import Any

import numpy as np
from mcp.server import MCPServer
from mcp.server.mcpserver.exceptions import ToolError
from mcp.types import ImageContent, TextContent
from PIL import Image as PILImage, ImageDraw, ImageFont

HOST = "127.0.0.1"
PORT = int(os.environ.get("VEGAS_MCP_PORT", "52121"))
TIMEOUT_S = 150  # the bridge gives up on the VEGAS UI thread after 60s; compiling a script can add more
MAX_AUDIO_S = 900
SNAPSHOT_TEMPLATE = "Image Sequence: JPEG"  # VEGAS's built-in image sequence renderer  # cap for analysis and transcription, so one call can't run for an hour

mcp = MCPServer(
    "vegas",
    instructions=(
        "Control VEGAS Pro 21. Times are seconds, indexes are 0-based. Each edit tool call is one "
        "step in VEGAS's undo history (the user can Ctrl+Z it; there is no undo tool, so to revert "
        "an edit yourself apply the opposite edit). dry_run=True previews an edit without keeping it. "
        "Before big edits to a real project call backup_project. Use snapshot to look at the result of an edit, source_frames to look "
        "inside media files, analyze_audio for beats/loudness/silence and transcribe for speech. "
        "Use list_plugins/describe_plugin before add_effect or set_transition. For anything the "
        "typed tools can't do, use execute_csharp (modern C#, with the Mcp.* helpers): it reaches the whole "
        "scripting API, and api_reference shows exactly what that API contains."
    ),
)


# ---- bridge -------------------------------------------------------------------------------


def call(op: str, **args: Any) -> Any:
    """Send one request to the bridge and return its result, or raise ToolError."""
    payload = json.dumps({"op": op, "args": {k: v for k, v in args.items() if v is not None}}) + "\n"
    try:
        with socket.create_connection((HOST, PORT), timeout=TIMEOUT_S) as sock:
            sock.sendall(payload.encode("utf-8"))
            chunks = []
            while True:
                chunk = sock.recv(1 << 16)
                if not chunk:
                    break
                chunks.append(chunk)
                if chunk.endswith(b"\n"):
                    break
    except ConnectionRefusedError:
        raise ToolError(
            f"Nothing is listening on {HOST}:{PORT}. Start VEGAS Pro 21 with the VegasMcpBridge "
            "extension installed (its 'MCP Bridge Status' command, under Tools > Extensions, shows its state)."
        )
    except socket.timeout:
        raise ToolError("Timed out waiting for VEGAS. A modal dialog or render may be blocking it.")
    response = json.loads(b"".join(chunks).decode("utf-8"))
    if not response.get("ok"):
        raise ToolError(response.get("error", "Unknown error from VEGAS"))
    return response.get("result")


# ---- inspect ------------------------------------------------------------------------------


@mcp.tool()
def ping() -> dict:
    """Check that VEGAS is reachable. Returns version, open project path and the script compiler in use."""
    return call("ping")


@mcp.tool()
def get_project() -> dict:
    """Summary of the open project: path, length, video/audio settings, counts, cursor and selection."""
    return call("get_project")


@mcp.tool()
def list_tracks() -> dict:
    """List every track with its index, name, type (Video/Audio), mute/solo/selected and event count."""
    return {"tracks": call("list_tracks")}


@mcp.tool()
def list_events(track: int | None = None, offset: int = 0, limit: int = 200) -> dict:
    """List timeline events (clips), optionally for one track, paged with offset/limit.

    Each event has track/index, start/length/end, mute, selection, playback rate, fades and the
    active take (media path and `offset` = where in the media file the event starts). A timeline
    time t inside an event maps to media time take.offset + (t - start) * playback_rate.
    """
    return call("list_events", track=track, offset=offset, limit=limit)


@mcp.tool()
def list_media() -> dict:
    """List the project media pool: file path, length, offline/generated, video/audio, use count."""
    return {"media": call("list_media")}


@mcp.tool()
def list_markers() -> dict:
    """List the project's markers, regions and command markers."""
    return call("list_markers")


@mcp.tool()
def get_selection() -> dict:
    """Cursor position, time selection, loop region, selected tracks and selected events."""
    return call("get_selection")


# ---- discover -----------------------------------------------------------------------------


@mcp.tool()
def list_plugins(query: str | None = None, kind: str | None = None, limit: int = 100) -> dict:
    """Search installed plug-ins by name (case-insensitive substring).

    kind: video_fx, audio_fx, transitions, generators or composite (default: all).
    Thousands are installed, so pass a query, e.g. "blur", "glow", "zoom", "wipe".
    """
    return call("list_plugins", query=query, kind=kind, limit=limit)


@mcp.tool()
def describe_plugin(kind: str, name: str) -> dict:
    """Parameters (names, types, ranges, defaults, choices) and presets of a plug-in before using it.

    kind: video_fx, audio_fx, generators or transitions. name: a name or unique_id from
    list_plugins. Leaves no trace in the project. Only OFX plug-ins expose parameters.
    """
    return call("describe_plugin", kind=kind, name=name)


@mcp.tool()
def describe_effect(
    track: int | None = None,
    event: int | None = None,
    effect: int | None = None,
    video_output: bool = False,
    media_path: str | None = None,
    generator: bool = False,
) -> dict:
    """Current parameter values of an applied effect.

    Target: an event's FX (track+event), a track's FX (track), a media file's FX (media_path),
    the video output FX (video_output), or the generator behind a generated event such as
    text (track+event+generator=true). effect is the index in that chain (default: last).
    """
    return call("describe_effect", track=track, event=event, effect=effect,
                video_output=video_output, media_path=media_path, generator=generator)


@mcp.tool()
def list_render_templates(query: str | None = None, limit: int = 50) -> dict:
    """Search render templates (e.g. "1080p", "MAGIX AVC", "Wave"). Returns renderer, template name and id."""
    return call("list_render_templates", query=query, limit=limit)


@mcp.tool()
def api_reference(query: str | None = None, type: str | None = None, inherited: bool = True, limit: int = 80) -> dict:
    """Look up the VEGAS scripting API (read live from the installed ScriptPortal.Vegas.dll) before writing
    execute_csharp code. Also covers the Mcp helper class.

    query: search type, member and enum-value names (e.g. "Envelope", "Preset", "Render").
    type: full member list of one type (e.g. "VideoEvent", "TrackMotionKeyframe", "EnvelopeType"): constructors,
    properties with get/set, methods with signatures, events, enum values. inherited=False hides base-class members.
    """
    return call("api_reference", query=query, type=type, inherited=inherited, limit=limit)


# ---- edit ---------------------------------------------------------------------------------
# Every edit is one undo step. dry_run=True performs it, reports the result, then rolls it back.


@mcp.tool()
def add_track(type: str = "video", name: str | None = None, index: int | None = None, dry_run: bool = False) -> dict:
    """Add a video or audio track (type "video"/"audio") at index (default: end). Video tracks at lower indexes are on top."""
    return call("add_track", type=type, name=name, index=index, dry_run=dry_run)


@mcp.tool()
def update_track(
    track: int,
    name: str | None = None,
    mute: bool | None = None,
    solo: bool | None = None,
    selected: bool | None = None,
    volume: float | None = None,
    pan: float | None = None,
    composite_level: float | None = None,
    composite_mode: str | None = None,
    dry_run: bool = False,
) -> str:
    """Change track settings. volume is linear (1 = 0 dB), pan -1..1 (audio tracks); composite_level 0..1
    (opacity) and composite_mode (SrcAlpha, Add, Multiply, Screen, Overlay, ...) for video tracks."""
    return call("update_track", track=track, name=name, mute=mute, solo=solo, selected=selected, volume=volume,
                pan=pan, composite_level=composite_level, composite_mode=composite_mode, dry_run=dry_run)


@mcp.tool()
def delete_track(track: int, dry_run: bool = False) -> str:
    """Delete a track and everything on it."""
    return call("delete_track", track=track, dry_run=dry_run)


@mcp.tool()
def add_media(
    path: str,
    start: float = 0,
    length: float | None = None,
    offset: float = 0,
    video_track: int | None = None,
    audio_track: int | None = None,
    video: bool = True,
    audio: bool = True,
    dry_run: bool = False,
) -> dict:
    """Put a media file on the timeline at `start`. offset = where in the file to start; length defaults to the rest
    of the file (5 s for images). Video and audio go to the given tracks (default: first of each kind, created
    if missing) and are grouped together."""
    return call("add_media", path=path, start=start, length=length, offset=offset, video_track=video_track,
                audio_track=audio_track, video=video, audio=audio, dry_run=dry_run)


@mcp.tool()
def add_generated(
    plugin: str,
    track: int | None = None,
    start: float | None = None,
    length: float = 5,
    preset: str | None = None,
    params: dict | None = None,
    dry_run: bool = False,
) -> dict:
    """Add generated media (e.g. "Solid Color", "Color Gradient", "Checkerboard", "Noise Texture", any generator
    from list_plugins kind=generators) as an event. params sets OFX parameters (see describe_plugin)."""
    return call("add_generated", plugin=plugin, track=track, start=start, length=length, preset=preset,
                params=params, dry_run=dry_run)


@mcp.tool()
def add_text(
    text: str,
    track: int | None = None,
    start: float | None = None,
    length: float = 5,
    font: str = "Arial",
    size: float = 48,  # points; 48 is the VEGAS default, 72+ is very large
    bold: bool = False,
    italic: bool = False,
    color: str | list | None = None,
    position: list | None = None,
    preset: str | None = None,
    params: dict | None = None,
    dry_run: bool = False,
) -> dict:
    """Add a Titles & Text event. color: "#RRGGBB[AA]" or [r,g,b,a] 0..1. position: [x, y] 0..1 from the top-left (0.5,0.5 = centre, y 0.85 = lower third).
    Put text on a video track above the footage (lower index). Further styling (outline, shadow, scale,
    animation) via params or set_effect with generator=true; see describe_plugin generators "Titles & Text"."""
    return call("add_text", text=text, track=track, start=start, length=length, font=font, size=size, bold=bold,
                italic=italic, color=color, position=position, preset=preset, params=params, dry_run=dry_run)


@mcp.tool()
def update_event(
    track: int,
    event: int,
    start: float | None = None,
    length: float | None = None,
    offset: float | None = None,
    trim_start: float | None = None,
    playback_rate: float | None = None,
    fade_in: float | None = None,
    fade_out: float | None = None,
    fade_in_curve: str | None = None,
    fade_out_curve: str | None = None,
    mute: bool | None = None,
    locked: bool | None = None,
    selected: bool | None = None,
    to_track: int | None = None,
    move_group: bool = True,
    dry_run: bool = False,
) -> dict:
    """Move, trim, slip, speed up/down or fade an event.

    start moves it; length trims the end; trim_start trims (positive) or extends (negative) the in-point
    keeping the end fixed; offset slips the media inside the event; playback_rate changes speed (0.5 = half).
    Position/length/rate changes also apply to grouped companions (its audio/video) unless move_group=false.
    Curves: Linear, Fast, Slow, Smooth, Sharp. Note: moving an event changes indexes; re-list after edits.
    """
    return call("update_event", track=track, event=event, start=start, length=length, offset=offset,
                trim_start=trim_start, playback_rate=playback_rate, fade_in=fade_in, fade_out=fade_out,
                fade_in_curve=fade_in_curve, fade_out_curve=fade_out_curve, mute=mute, locked=locked,
                selected=selected, to_track=to_track, move_group=move_group, dry_run=dry_run)


@mcp.tool()
def split_event(track: int, event: int, time: float, include_group: bool = True, dry_run: bool = False) -> dict:
    """Cut an event at timeline time `time` (also its grouped companions). Returns the new right-hand events."""
    return call("split_event", track=track, event=event, time=time, include_group=include_group, dry_run=dry_run)


@mcp.tool()
def delete_event(track: int, event: int, ripple: bool = False, include_group: bool = True, dry_run: bool = False) -> str:
    """Delete an event (and its grouped companions). ripple=True closes the gap."""
    return call("delete_event", track=track, event=event, ripple=ripple, include_group=include_group, dry_run=dry_run)


@mcp.tool()
def crossfade(
    track: int,
    event: int,
    length: float,
    transition: str | None = None,
    preset: str | None = None,
    params: dict | None = None,
    ripple: bool = True,
    dry_run: bool = False,
) -> dict:
    """Crossfade an event into the next event on its track by overlapping them by `length`.

    With ripple (default) the next event and everything after it on all tracks slides left to make the
    overlap, keeping audio/video sync. transition: a transition plug-in name (default: plain crossfade).
    """
    return call("crossfade", track=track, event=event, length=length, transition=transition, preset=preset,
                params=params, ripple=ripple, dry_run=dry_run)


@mcp.tool()
def set_transition(
    track: int,
    event: int,
    side: str = "in",
    transition: str | None = None,
    length: float | None = None,
    curve: str | None = None,
    preset: str | None = None,
    params: dict | None = None,
    dry_run: bool = False,
) -> Any:
    """Set an event's fade-in (side="in") or fade-out ("out") length, curve and transition plug-in.
    transition=None removes the transition (the fade stays)."""
    return call("set_transition", track=track, event=event, side=side, transition=transition, length=length,
                curve=curve, preset=preset, params=params, dry_run=dry_run)


@mcp.tool()
def add_effect(
    plugin: str,
    track: int | None = None,
    event: int | None = None,
    video_output: bool = False,
    media_path: str | None = None,
    kind: str | None = None,
    preset: str | None = None,
    params: dict | None = None,
    dry_run: bool = False,
) -> dict:
    """Add a video/audio effect to an event (track+event), a whole track (track), a media file (media_path) or
    the video output (video_output=true). kind defaults from the target. Returns its parameters."""
    return call("add_effect", plugin=plugin, track=track, event=event, video_output=video_output,
                media_path=media_path, kind=kind, preset=preset, params=params, dry_run=dry_run)


@mcp.tool()
def set_effect(
    track: int | None = None,
    event: int | None = None,
    effect: int | None = None,
    video_output: bool = False,
    media_path: str | None = None,
    generator: bool = False,
    params: dict | None = None,
    time: float | None = None,
    keyframes: list[dict] | None = None,
    interpolation: str | None = None,
    preset: str | None = None,
    bypass: bool | None = None,
    dry_run: bool = False,
) -> dict:
    """Set effect parameters, a preset or bypass. Same targets as describe_effect.

    params: {name_or_label: value}. Values: numbers, booleans, choice names, "#RRGGBB" colours, [x, y] points.
    time: set params as a keyframe at this time (seconds from the start of the event) instead of statically.
    keyframes: [{"time": 0, "params": {...}}, {"time": 2, "params": {...}}] animates over time.
    interpolation: Linear, Fast, Slow, Smooth, Sharp, Hold.
    """
    return call("set_effect", track=track, event=event, effect=effect, video_output=video_output,
                media_path=media_path, generator=generator, params=params, time=time, keyframes=keyframes,
                interpolation=interpolation, preset=preset, bypass=bypass, dry_run=dry_run)


@mcp.tool()
def remove_effect(effect: int, track: int | None = None, event: int | None = None, video_output: bool = False,
                  media_path: str | None = None, dry_run: bool = False) -> str:
    """Remove the effect at index `effect` from a target's chain."""
    return call("remove_effect", effect=effect, track=track, event=event, video_output=video_output,
                media_path=media_path, dry_run=dry_run)


@mcp.tool()
def pan_crop(track: int, event: int, keyframes: list[dict], replace: bool = True, dry_run: bool = False) -> dict:
    """Animate a video event's Pan/Crop: zooms, pans, Ken Burns moves, rotation.

    keyframes: [{"time": seconds from event start, "zoom": 1 (full frame) / 2 (2x in), "x": 0..1, "y": 0..1
    (centre of the view in the source frame), "rotation": degrees, "type": Linear|Smooth|Slow|Fast|Sharp|Hold}].
    replace=True removes existing keyframes first. Example slow push-in:
    [{"time":0,"zoom":1},{"time":4,"zoom":1.3,"x":0.6,"y":0.4,"type":"Smooth"}]
    """
    return {"keyframes": call("pan_crop", track=track, event=event, keyframes=keyframes, replace=replace, dry_run=dry_run)}


@mcp.tool()
def list_envelopes(track: int, event: int | None = None) -> dict:
    """Automation envelopes on a track (or a video event): type, value range (min/max/neutral) and points
    [time, value, curve]."""
    return {"envelopes": call("list_envelopes", track=track, event=event)}


@mcp.tool()
def set_envelope(
    track: int,
    type: str,
    points: list[dict] | None = None,
    event: int | None = None,
    replace: bool = True,
    remove: bool = False,
    dry_run: bool = False,
) -> Any:
    """Automate a track or video event over time with an envelope; it is created if missing.

    Track types: Volume (linear gain, 1 = 0 dB), Pan (-1..1), Composite (video opacity 0..1), FadeToColor,
    Mute, BusA..BusZ (sends). Video event types (pass event): Composite (opacity), Velocity (speed ramp).
    points: [{"time": s, "value": v, "curve": "Linear|Fast|Slow|Smooth|Sharp"}]. Track envelope times are
    timeline seconds; event envelope times are seconds from the event start. The result shows the valid
    min/max/neutral. replace=True clears existing points first; remove=True deletes the envelope.
    Example: duck music on audio track 2 from 10-20 s:
    [{"time":9.5,"value":1},{"time":10,"value":0.3},{"time":20,"value":0.3},{"time":20.5,"value":1}]
    """
    return call("set_envelope", track=track, type=type, points=points, event=event, replace=replace,
                remove=remove, dry_run=dry_run)


@mcp.tool()
def track_motion(track: int, keyframes: list[dict], replace: bool = True, dry_run: bool = False) -> dict:
    """Animate a whole video track's position/size/rotation (picture-in-picture, slides, spins), on top of
    each event's Pan/Crop.

    keyframes: [{"time": timeline s, "x": px, "y": px (offset of the track's centre from the frame centre),
    "scale": 1 = full frame (or "width"/"height" in px), "rotation": degrees clockwise, "type": Linear|Smooth|...}].
    Positive x is right, positive y is up.
    replace=True resets the track to full frame and removes other keyframes first.
    Example PiP in a corner: [{"time":0,"scale":0.35,"x":560,"y":300}]
    """
    return {"keyframes": call("track_motion", track=track, keyframes=keyframes, replace=replace, dry_run=dry_run)}


@mcp.tool()
def add_marker(time: float, label: str = "", dry_run: bool = False) -> dict:
    """Add a timeline marker."""
    return call("add_marker", time=time, label=label, dry_run=dry_run)


@mcp.tool()
def add_region(start: float, length: float, label: str = "", dry_run: bool = False) -> dict:
    """Add a timeline region."""
    return call("add_region", start=start, length=length, label=label, dry_run=dry_run)


@mcp.tool()
def delete_marker(index: int, kind: str = "marker", dry_run: bool = False) -> str:
    """Delete a marker (kind="marker") or region (kind="region") by its list index."""
    return call("delete_marker", index=index, kind=kind, dry_run=dry_run)


@mcp.tool()
def set_cursor(time: float) -> str:
    """Move the edit cursor."""
    return call("set_cursor", time=time)


@mcp.tool()
def set_selection(start: float, length: float) -> str:
    """Set the timeline time selection (length 0 clears it)."""
    return call("set_selection", start=start, length=length)


# ---- project ------------------------------------------------------------------------------


@mcp.tool()
def backup_project() -> dict:
    """Copy the project's saved .veg to %LOCALAPPDATA%/VegasMcp/backups. Unsaved changes are not included."""
    return call("backup_project")


@mcp.tool()
def save_project(path: str | None = None, overwrite: bool = False) -> dict:
    """Save the project. With path, saves as a new file (the open project then points at it)."""
    return call("save_project", path=path, overwrite=overwrite)


@mcp.tool()
def new_project(discard_changes: bool = False) -> dict:
    """Close the current project and start an empty one. Refuses if there are unsaved changes unless discard_changes."""
    return call("new_project", discard_changes=discard_changes)


@mcp.tool()
def open_project(path: str, discard_changes: bool = False) -> dict:
    """Open a .veg project. Refuses if the current one has unsaved changes unless discard_changes."""
    if discard_changes and call("get_project")["modified"]:
        # VEGAS's OpenProject refuses to replace a modified untitled project, but NewProject discards cleanly.
        call("new_project", discard_changes=True)
    return call("open_project", path=path, discard_changes=discard_changes)


# ---- render -------------------------------------------------------------------------------


@mcp.tool()
def render_start(path: str, template: str, start: float | None = None, length: float | None = None,
                 overwrite: bool = False, wait: float = 0) -> dict:
    """Render the project (or start/length) to `path` with a template name or id from list_render_templates.

    Runs in the background; poll render_status. wait=N blocks up to N seconds for it to finish
    (handy for short renders you then inspect with source_frames or analyze_audio).
    """
    status = call("render_start", path=path, template=template, start=start, length=length, overwrite=overwrite)
    deadline = time.monotonic() + max(0.0, wait)
    while wait and status.get("state") in ("starting", "rendering") and time.monotonic() < deadline:
        time.sleep(1)
        status = call("render_status")
    return status


@mcp.tool()
def render_status() -> dict:
    """State of the current/last render: state, percent, time left, output path, error."""
    return call("render_status")


@mcp.tool()
def render_cancel() -> dict:
    """Cancel the running render."""
    return call("render_cancel")


# ---- see ----------------------------------------------------------------------------------


def _times(times: list[float] | None, start: float | None, end: float | None, count: int, length: float) -> list[float]:
    if times:
        return [float(t) for t in times]
    s = 0.0 if start is None else start
    e = length if end is None else end
    if count <= 1:
        return [s]
    step = (e - s) / count
    return [round(s + step * (i + 0.5), 3) for i in range(count)]  # middle of each slice: avoids black first/last frames


def _sheet(frames: list[tuple[float, Path]], max_width: int, label: str) -> list:
    """One image (single frame) or a labelled grid (several), as MCP content."""
    images = [(t, PILImage.open(p).convert("RGB")) for t, p in frames if p.exists()]
    if not images:
        raise ToolError("No frames were produced.")
    if len(images) == 1:
        img = images[0][1]
        img.thumbnail((max_width, max_width * 4))
    else:
        cols = min(4, math.ceil(math.sqrt(len(images))))
        rows = math.ceil(len(images) / cols)
        tile_w = max(160, max_width // cols)
        w0, h0 = images[0][1].size
        tile_h = int(tile_w * h0 / w0)
        img = PILImage.new("RGB", (cols * tile_w, rows * (tile_h + 18)), "black")
        draw = ImageDraw.Draw(img)
        font = ImageFont.load_default()
        for i, (t, im) in enumerate(images):
            x, y = (i % cols) * tile_w, (i // cols) * (tile_h + 18)
            img.paste(im.resize((tile_w, tile_h)), (x, y + 18))
            draw.text((x + 4, y + 3), f"{label} {t:.2f}s", fill="white", font=font)
    buf = io.BytesIO()
    img.save(buf, "JPEG", quality=82)
    data = buf.getvalue()
    caption = ", ".join(f"{t:.2f}s" for t, _ in images)
    return [
        TextContent(type="text", text=f"{len(images)} frame(s) at {caption}"),
        ImageContent(type="image", data=base64.b64encode(data).decode(), mime_type="image/jpeg"),
    ]


@mcp.tool()
def snapshot(
    times: list[float] | None = None,
    start: float | None = None,
    end: float | None = None,
    count: int = 1,
    max_width: int = 1024,
) -> list:
    """Look at the rendered timeline (all tracks, effects, transitions, text) as an image.

    Give exact `times`, or `count` frames spread over start..end (default: whole project). Several frames
    come back as one labelled contact sheet. Without arguments: the frame at the cursor. Each frame is a
    full-quality single-frame render (about a second each), so it works even when VEGAS is in the background.
    """
    if not times and start is None and end is None and count == 1:
        times = [call("get_selection")["cursor"]]
    project = call("get_project")
    ts = _times(times, start, end, min(count, 24), project["length"])
    frame = 1.0 / (project["video"]["frame_rate"] or 30)
    tmp = Path(tempfile.mkdtemp(prefix="vegas_snap_"))

    def render_frame(name: str, t: float) -> Path | None:
        status = call("render_start", path=str(tmp / f"{name}.jpg"), template=SNAPSHOT_TEMPLATE,
                      start=t, length=frame, overwrite=True)
        deadline = time.monotonic() + 60
        while status.get("state") in ("starting", "rendering") and time.monotonic() < deadline:
            time.sleep(0.2)
            status = call("render_status")
        if status.get("status") != "Complete":
            raise ToolError(f"Frame render at {t}s did not complete: {status}")
        # The image-sequence renderer appends a frame number: f000_000000.jpg
        written = sorted(tmp.glob(f"{name}_*.jpg"))
        return written[0] if written else None

    try:
        frames = []
        for i, t in enumerate(ts):
            path = render_frame(f"f{i:03d}", t)
            # One test render came back pure black once and never again; re-render such frames once.
            if path and PILImage.open(path).convert("L").getextrema()[1] == 0:
                path = render_frame(f"r{i:03d}", t) or path
            frames.append((t, path or tmp / "missing"))
        return _sheet(frames, max_width, "t")
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


def _ffprobe_duration(path: str) -> float:
    out = subprocess.run(["ffprobe", "-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", path],
                         capture_output=True, text=True)
    try:
        return float(out.stdout.strip())
    except ValueError:
        raise ToolError(f"ffprobe could not read {path}: {out.stderr.strip()[:300]}")


@mcp.tool()
def source_frames(
    path: str,
    times: list[float] | None = None,
    start: float | None = None,
    end: float | None = None,
    count: int = 8,
    max_width: int = 1024,
) -> list:
    """Look inside a media file (not the timeline) with ffmpeg: frames at `times` (seconds into the file)
    or `count` frames spread over start..end, as a labelled contact sheet. Use it to find the shots you want
    before placing them, or to check a render."""
    if not Path(path).exists():
        raise ToolError(f"File not found: {path}")
    ts = _times(times, start, end, min(count, 24), _ffprobe_duration(path))
    tmp = Path(tempfile.mkdtemp(prefix="vegas_src_"))
    try:
        frames = []
        for i, t in enumerate(ts):
            out = tmp / f"{i:03d}.png"
            subprocess.run(["ffmpeg", "-v", "error", "-ss", f"{t:.3f}", "-i", path, "-frames:v", "1",
                            "-vf", f"scale='min({max_width},iw)':-2", "-y", str(out)], capture_output=True)
            frames.append((t, out))
        return _sheet(frames, max_width, "src")
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


# ---- hear ---------------------------------------------------------------------------------


def _decode(path: str, start: float, duration: float | None, sr: int) -> np.ndarray:
    if not Path(path).exists():
        raise ToolError(f"File not found: {path}")
    dur = min(duration or MAX_AUDIO_S, MAX_AUDIO_S)
    proc = subprocess.run(
        ["ffmpeg", "-v", "error", "-ss", f"{start:.3f}", "-t", f"{dur:.3f}", "-i", path,
         "-vn", "-ac", "1", "-ar", str(sr), "-f", "f32le", "-"],
        capture_output=True,
    )
    y = np.frombuffer(proc.stdout, dtype=np.float32)
    if y.size == 0:
        raise ToolError(f"No audio decoded from {path}: {proc.stderr.decode(errors='replace')[:300]}")
    return y


def _r(x: float, n: int = 3) -> float:
    return round(float(x), n)


@mcp.tool()
def analyze_audio(
    path: str,
    start: float = 0,
    duration: float | None = None,
    beats: bool = True,
    onsets: bool = False,
    loudness: bool = True,
    silence: bool = True,
    loudness_step: float = 0.5,
    silence_db: float = 40,
    min_silence: float = 0.5,
) -> dict:
    """Hear a media file's audio as numbers (Claude can't listen directly). Times are in the FILE's timeline
    (start + offset into the analysed range); map to the project with the event's take offset.

    beats: tempo (BPM) and beat times, for cutting to music. onsets: note/hit times (dense). loudness: RMS dBFS
    every loudness_step seconds plus peak. silence: ranges of at least min_silence seconds quieter than -silence_db relative to the peak,
    for trimming dead air. Analyses at most 15 minutes per call.
    """
    import librosa

    sr = 22050
    y = _decode(path, start, duration, sr)
    out: dict[str, Any] = {"path": path, "start": start, "duration": _r(len(y) / sr)}
    peak = float(np.max(np.abs(y))) or 1e-9
    out["peak_dbfs"] = _r(20 * math.log10(peak), 1)
    if beats or onsets:
        hop = 128  # ~6 ms frames: the default 512 (~23 ms) skews beat spacing and tempo
        env = librosa.onset.onset_strength(y=y, sr=sr, hop_length=hop)
        if beats:
            tempo, bt = librosa.beat.beat_track(onset_envelope=env, sr=sr, hop_length=hop, units="time")
            out["tempo_bpm"] = _r(np.atleast_1d(tempo)[0], 1)
            if len(bt) > 2:  # the tracker's tempo is coarse; the median beat spacing is usually closer
                out["tempo_from_beats_bpm"] = _r(60 / float(np.median(np.diff(bt))), 2)
            out["beats"] = [_r(t + start) for t in bt]
        if onsets:
            ot = librosa.onset.onset_detect(onset_envelope=env, sr=sr, hop_length=hop, units="time")
            out["onsets"] = [_r(t + start) for t in ot[:1000]]
    if loudness:
        hop = max(1, int(loudness_step * sr))
        frames = [y[i:i + hop] for i in range(0, len(y), hop)]
        out["loudness_dbfs"] = [
            [_r(start + i * loudness_step, 2), _r(20 * math.log10(max(1e-5, float(np.sqrt(np.mean(f ** 2))))), 1)]
            for i, f in enumerate(frames) if f.size
        ]
    if silence:
        loud = librosa.effects.split(y, top_db=silence_db)
        gaps, prev = [], 0
        for s, e in list(loud) + [(len(y), len(y))]:
            if (s - prev) / sr >= min_silence:
                gaps.append([_r(start + prev / sr), _r(start + s / sr)])
            prev = e
        out["silences"] = gaps
    return out


_whisper_models: dict[str, Any] = {}
_cuda_ok = True  # set False after CUDA fails once, so later calls go straight to CPU


def _whisper(model: str):
    from faster_whisper import WhisperModel

    global _cuda_ok
    if model in _whisper_models:
        return _whisper_models[model]
    if _cuda_ok:
        try:
            m = WhisperModel(model, device="cuda", compute_type="float16")
            _whisper_models[model] = (m, "cuda")
            return _whisper_models[model]
        except Exception:
            _cuda_ok = False
    _whisper_models[model] = (WhisperModel(model, device="cpu", compute_type="int8"), "cpu")
    return _whisper_models[model]


@mcp.tool()
def transcribe(
    path: str,
    start: float = 0,
    duration: float | None = None,
    model: str = "small",
    language: str | None = None,
    words: bool = True,
) -> dict:
    """Transcribe speech in a media file with Whisper, with timestamps in the FILE's timeline.

    model: tiny, base, small, medium, large-v3 (bigger = slower, better; downloaded on first use).
    language: e.g. "en", "ja" (default: auto-detect). words=True adds per-word timings, for cutting on
    words or removing filler. Unreliable on sung vocals. At most 15 minutes per call.
    """
    y = _decode(path, start, duration, 16000)
    global _cuda_ok
    m, device = _whisper(model)
    try:
        segments, info = m.transcribe(y, language=language, word_timestamps=words, vad_filter=True)
        segments = list(segments)
    except Exception as e:
        if device != "cuda":
            raise
        # CUDA can load yet fail at inference (e.g. missing cuBLAS); fall back to CPU for good.
        _cuda_ok = False
        _whisper_models.pop(model, None)
        m, device = _whisper(model)
        device += f" (cuda failed: {str(e)[:100]})"
        segments, info = m.transcribe(y, language=language, word_timestamps=words, vad_filter=True)
        segments = list(segments)
    return {
        "language": info.language,
        "device": device,
        "segments": [
            {
                "start": _r(s.start + start), "end": _r(s.end + start), "text": s.text.strip(),
                **({"words": [[_r(w.start + start), _r(w.end + start), w.word.strip()] for w in (s.words or [])]}
                   if words else {}),
            }
            for s in segments
        ],
    }


# ---- script -------------------------------------------------------------------------------


@mcp.tool()
def execute_csharp(
    code: str,
    usings: list[str] | None = None,
    undo_label: str = "MCP script",
    dry_run: bool = False,
    undo_block: bool = True,
) -> dict:
    """Compile and run C# inside VEGAS against the ScriptPortal.Vegas scripting API, for anything the typed
    tools don't cover.

    `code` is the BODY of `static object Run(Vegas vegas, Project project)`; `return` a value to get it back
    as JSON (Timecodes become seconds, collections become lists, anonymous objects become dicts).
    Console.WriteLine output is returned as `output`. Modern C# (latest) is supported.
    Imported: System, System.Collections.Generic, System.IO, System.Linq, System.Text, System.Windows.Forms,
    ScriptPortal.Vegas, VegasMcpBridge. Add namespaces with `usings`.

    Helpers (static class Mcp): Tc(seconds) -> Timecode, Sec(tc), Track(i), Event(track, i), AllEvents(),
    Plugin(kind, name), Plugins(kind), EffectsOf(track, event), AddEffect(chain, plugin, preset),
    SetParam(effect, name, value, time?), DescribeEffect(effect), FindMedia(path, create), Rtf(text, ...).

    The whole run is one undo step (undo_label); if it throws, its changes are rolled back. dry_run=True
    runs it and then rolls back. Runs on the VEGAS UI thread: avoid long loops and modal dialogs.

    Example: return project.Tracks.Select(t => new { t.Index, t.Name, Events = t.Events.Count });
    """
    return call("execute_csharp", code=code, usings=usings, undo_label=undo_label, dry_run=dry_run,
                undo_block=undo_block)


if __name__ == "__main__":
    mcp.run()
