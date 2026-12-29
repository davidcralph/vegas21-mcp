using System;
using System.Collections.Generic;
using System.Linq;
using ScriptPortal.Vegas;

namespace VegasMcpBridge
{
    // Read-only inspection ops plus the C# escape hatch. Times are in seconds.
    static class Ops
    {
        public static object Dispatch(Vegas vegas, string op, Dictionary<string, object> args)
        {
            switch (op)
            {
                case "ping": return Ping();
                case "get_project": return GetProject();
                case "list_tracks": return ListTracks(vegas);
                case "list_events": return ListEvents(vegas, args);
                case "list_media": return ListMedia(vegas);
                case "list_markers": return ListMarkers(vegas);
                case "get_selection": return GetSelection(vegas);
            }
            var a = new Args(args);
            if (EditOps.Names.Contains(op)) return Mutate(op, a, () => EditOps.Run(op, a));
            if (ProjectOps.Names.Contains(op)) return ProjectOps.Run(op, a);
            throw new ArgumentException("Unknown op: " + (op ?? "(none)"));
        }

        // Runs an edit inside one UndoBlock. A failure cancels the block so no half-done edit is left;
        // dry_run cancels it too and reports what would have happened.
        public static object Mutate(string op, Args a, Func<object> edit)
        {
            var undo = new UndoBlock(Mcp.CurrentProject, a.Str("undo_label") ?? "MCP: " + op.Replace('_', ' '));
            bool keep = false;
            try
            {
                var result = edit();
                keep = !a.Bool("dry_run", false);
                return keep ? result : new Dictionary<string, object> { { "dry_run", true }, { "would_return", result } };
            }
            finally
            {
                undo.Cancel = !keep;
                undo.Dispose();
            }
        }

        public static object Ping() => new Dictionary<string, object>
        {
            { "app", Mcp.Host.LongAppName },
            { "version", Mcp.Host.Version },
            { "project_path", Mcp.Host.Project?.FilePath },
            { "script_compiler", ScriptRunner.CompilerName },
        };

        public static object GetProject()
        {
            var vegas = Mcp.Host;
            var p = Proj(vegas);
            var t = vegas.Transport;
            return new Dictionary<string, object>
            {
                { "path", p.FilePath },
                { "untitled", p.IsUntitled },
                { "modified", p.IsModified },
                { "length", Sec(p.Length) },
                { "video", new Dictionary<string, object> {
                    { "width", p.Video.Width }, { "height", p.Video.Height },
                    { "frame_rate", p.Video.FrameRate }, { "pixel_aspect_ratio", p.Video.PixelAspectRatio },
                    { "field_order", p.Video.FieldOrder.ToString() } } },
                { "audio", new Dictionary<string, object> {
                    { "sample_rate", p.Audio.SampleRate }, { "bit_depth", p.Audio.BitDepth } } },
                { "track_count", p.Tracks.Count },
                { "event_count", p.Tracks.Sum(tr => tr.Events.Count) },
                { "media_count", p.MediaPool.Count },
                { "marker_count", p.Markers.Count },
                { "region_count", p.Regions.Count },
                { "cursor", Sec(t.CursorPosition) },
                { "selection", Range(t.SelectionStart, t.SelectionLength) },
            };
        }

        static object ListTracks(Vegas vegas) =>
            Proj(vegas).Tracks.Select(tr => new Dictionary<string, object>
            {
                { "index", tr.Index },
                { "name", tr.Name },
                { "type", tr.MediaType.ToString() },
                { "mute", tr.Mute },
                { "solo", tr.Solo },
                { "selected", tr.Selected },
                { "event_count", tr.Events.Count },
                { "length", Sec(tr.Length) },
            }).ToList();

        static object ListEvents(Vegas vegas, Dictionary<string, object> args)
        {
            var p = Proj(vegas);
            int? trackIndex = OptInt(args, "track");
            int offset = OptInt(args, "offset") ?? 0;
            int limit = OptInt(args, "limit") ?? 200;

            IEnumerable<Track> tracks = p.Tracks;
            if (trackIndex.HasValue)
            {
                if (trackIndex < 0 || trackIndex >= p.Tracks.Count)
                    throw new ArgumentException("No track at index " + trackIndex + " (project has " + p.Tracks.Count + ")");
                tracks = new[] { p.Tracks[trackIndex.Value] };
            }

            var all = tracks.SelectMany(tr => tr.Events.Cast<TrackEvent>()).ToList();
            var page = all.Skip(offset).Take(limit).Select(DescribeEvent).ToList();
            return new Dictionary<string, object>
            {
                { "total", all.Count }, { "offset", offset }, { "returned", page.Count }, { "events", page },
            };
        }

        public static Dictionary<string, object> DescribeEvent(TrackEvent ev)
        {
            var take = ev.ActiveTake;
            return new Dictionary<string, object>
            {
                { "track", ev.Track.Index },
                { "index", ev.Index },
                { "type", ev.MediaType.ToString() },
                { "name", ev.Name },
                { "start", Sec(ev.Start) },
                { "length", Sec(ev.Length) },
                { "end", Sec(ev.End) },
                { "mute", ev.Mute },
                { "locked", ev.Locked },
                { "selected", ev.Selected },
                { "playback_rate", ev.PlaybackRate },
                { "fade_in", Sec(ev.FadeIn.Length) },
                { "fade_out", Sec(ev.FadeOut.Length) },
                { "take_count", ev.Takes.Count },
                { "active_take", take == null ? null : new Dictionary<string, object> {
                    { "name", take.Name }, { "media_path", take.MediaPath }, { "offset", Sec(take.Offset) } } },
            };
        }

        // Enumerate the pool directly: MediaPool.Values throws NotSupportedException.
        static object ListMedia(Vegas vegas) =>
            Proj(vegas).MediaPool.Cast<Media>().Select(m => new Dictionary<string, object>
            {
                { "path", m.FilePath },
                { "title", m.Title },
                { "length", Sec(m.Length) },
                { "offline", m.IsOffline() },
                { "generated", m.IsGenerated() },
                { "has_video", m.HasVideo() },
                { "has_audio", m.HasAudio() },
                { "use_count", m.UseCount },
            }).ToList();

        static object ListMarkers(Vegas vegas)
        {
            var p = Proj(vegas);
            return new Dictionary<string, object>
            {
                { "markers", p.Markers.Select(m => new Dictionary<string, object> {
                    { "index", m.Index }, { "position", Sec(m.Position) }, { "label", m.Label } }).ToList() },
                { "regions", p.Regions.Select(r => new Dictionary<string, object> {
                    { "index", r.Index }, { "start", Sec(r.Position) }, { "length", Sec(r.Length) },
                    { "end", Sec(r.End) }, { "label", r.Label } }).ToList() },
                { "command_markers", p.CommandMarkers.Select(c => new Dictionary<string, object> {
                    { "index", c.Index }, { "position", Sec(c.Position) }, { "label", c.Label } }).ToList() },
            };
        }

        static object GetSelection(Vegas vegas)
        {
            var p = Proj(vegas);
            var t = vegas.Transport;
            return new Dictionary<string, object>
            {
                { "cursor", Sec(t.CursorPosition) },
                { "selection", Range(t.SelectionStart, t.SelectionLength) },
                { "loop_region", Range(t.LoopRegionStart, t.LoopRegionLength) },
                { "loop_mode", t.LoopMode },
                { "selected_tracks", p.Tracks.Where(tr => tr.Selected).Select(tr => tr.Index).ToList() },
                { "selected_events", p.Tracks.SelectMany(tr => tr.Events.Cast<TrackEvent>())
                    .Where(ev => ev.Selected).Select(DescribeEvent).ToList() },
            };
        }

        static Project Proj(Vegas vegas) =>
            vegas.Project ?? throw new InvalidOperationException("No project is open in VEGAS.");

        static double Sec(Timecode tc) => tc == null ? 0 : Math.Round(tc.ToMilliseconds() / 1000.0, 4);

        static object Range(Timecode start, Timecode length) => new Dictionary<string, object>
        {
            { "start", Sec(start) }, { "length", Sec(length) }, { "end", Sec(start) + Sec(length) },
        };

        static int? OptInt(Dictionary<string, object> args, string key)
        {
            object v;
            if (!args.TryGetValue(key, out v) || v == null) return null;
            return Convert.ToInt32(v);
        }
    }
}
