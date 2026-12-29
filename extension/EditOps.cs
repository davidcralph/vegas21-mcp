using System;
using System.Collections.Generic;
using System.Linq;
using ScriptPortal.Vegas;
using static VegasMcpBridge.Mcp;

namespace VegasMcpBridge
{
    // Timeline edits. Each runs inside one UndoBlock (see Ops.Mutate); `dry_run` cancels it.
    static class EditOps
    {
        public static readonly HashSet<string> Names = new HashSet<string>
        {
            "add_track", "update_track", "delete_track", "add_media", "add_generated", "add_text",
            "update_event", "split_event", "delete_event", "crossfade", "set_transition",
            "add_effect", "set_effect", "remove_effect", "pan_crop", "set_envelope", "track_motion",
            "add_marker", "add_region", "delete_marker", "set_cursor", "set_selection",
        };

        public static object Run(string op, Args a)
        {
            switch (op)
            {
                case "add_track": return AddTrack(a);
                case "update_track": return UpdateTrack(a);
                case "delete_track": CurrentProject.Tracks.Remove(Track(a.Int("track"))); return "deleted";
                case "add_media": return AddMedia(a);
                case "add_generated": return AddGenerated(a, a.ReqStr("plugin"));
                case "add_text": return AddText(a);
                case "update_event": return UpdateEvent(a);
                case "split_event": return SplitEvent(a);
                case "delete_event": return DeleteEvent(a);
                case "crossfade": return Crossfade(a);
                case "set_transition": return SetTransition(a);
                case "add_effect": return AddEffectOp(a);
                case "set_effect": return SetEffect(a);
                case "remove_effect":
                    var chain = EffectsOf(a.OptInt("track"), a.OptInt("event"), a.Bool("video_output", false), a.Str("media_path"));
                    chain.Remove(chain[a.Int("effect")]); return "removed";
                case "pan_crop": return PanCrop(a);
                case "set_envelope": return SetEnvelope(a);
                case "track_motion": return TrackMotionOp(a);
                case "add_marker":
                    var m = new Marker(Tc(a.Double("time")), a.Str("label") ?? "");
                    CurrentProject.Markers.Add(m); return new Dictionary<string, object> { { "index", m.Index } };
                case "add_region":
                    var r = new Region(Tc(a.Double("start")), Tc(a.Double("length")), a.Str("label") ?? "");
                    CurrentProject.Regions.Add(r); return new Dictionary<string, object> { { "index", r.Index } };
                case "delete_marker":
                    if (a.Str("kind") == "region") CurrentProject.Regions.RemoveAt(a.Int("index"));
                    else CurrentProject.Markers.RemoveAt(a.Int("index"));
                    return "deleted";
                case "set_cursor": Host.Transport.CursorPosition = Tc(a.Double("time")); return "ok";
                case "set_selection":
                    Host.Transport.SelectionStart = Tc(a.Double("start"));
                    Host.Transport.SelectionLength = Tc(a.Double("length"));
                    return "ok";
            }
            throw new ArgumentException("Unknown op " + op);
        }

        // ---- tracks ---------------------------------------------------------------------------

        static object AddTrack(Args a)
        {
            var p = CurrentProject;
            int index = a.OptInt("index") ?? p.Tracks.Count;
            string name = a.Str("name");
            Track t = (a.Str("type") ?? "video").ToLowerInvariant() == "audio"
                ? (Track)new AudioTrack(index, name) : new VideoTrack(index, name);
            p.Tracks.Add(t);
            return new Dictionary<string, object> { { "track", t.Index } };
        }

        static object UpdateTrack(Args a)
        {
            var t = Track(a.Int("track"));
            if (a.Has("name")) t.Name = a.Str("name");
            if (a.Has("mute")) t.Mute = a.Bool("mute", false);
            if (a.Has("solo")) t.Solo = a.Bool("solo", false);
            if (a.Has("selected")) t.Selected = a.Bool("selected", false);
            if (t is AudioTrack at)
            {
                if (a.Has("volume")) at.Volume = (float)a.Double("volume");
                if (a.Has("pan")) at.PanX = (float)a.Double("pan");
            }
            if (t is VideoTrack vt)
            {
                if (a.Has("composite_level")) vt.CompositeLevel = (float)a.Double("composite_level");
                if (a.Has("composite_mode")) vt.CompositeMode = ParseEnum<CompositeMode>(a.Str("composite_mode")).Value;
            }
            return "ok";
        }

        static VideoTrack FirstVideoTrack(int? index, bool create)
        {
            if (index.HasValue) return Track(index.Value) as VideoTrack ?? throw new ArgumentException($"Track {index} is not a video track.");
            var t = CurrentProject.Tracks.OfType<VideoTrack>().FirstOrDefault();
            if (t == null && create) { t = new VideoTrack(0, null); CurrentProject.Tracks.Add(t); }
            return t;
        }

        static AudioTrack FirstAudioTrack(int? index, bool create)
        {
            if (index.HasValue) return Track(index.Value) as AudioTrack ?? throw new ArgumentException($"Track {index} is not an audio track.");
            var t = CurrentProject.Tracks.OfType<AudioTrack>().FirstOrDefault();
            if (t == null && create) { t = new AudioTrack(CurrentProject.Tracks.Count, null); CurrentProject.Tracks.Add(t); }
            return t;
        }

        // ---- media and generated events -------------------------------------------------------

        static object AddMedia(Args a)
        {
            var media = FindMedia(a.ReqStr("path"), true);
            double start = a.OptDouble("start") ?? 0, offset = a.OptDouble("offset") ?? 0;
            double mediaLen = Sec(media.Length);
            double length = a.OptDouble("length") ?? (mediaLen > 0 ? mediaLen - offset : 5.0);
            if (length <= 0) throw new ArgumentException("Length must be positive (offset may be past the end of the media).");

            var created = new List<TrackEvent>();
            if (media.HasVideo() && a.Bool("video", true))
            {
                var ev = FirstVideoTrack(a.OptInt("video_track"), true).AddVideoEvent(Tc(start), Tc(length));
                ev.AddTake(media.GetVideoStreamByIndex(0));
                created.Add(ev);
            }
            if (media.HasAudio() && a.Bool("audio", true))
            {
                var ev = FirstAudioTrack(a.OptInt("audio_track"), true).AddAudioEvent(Tc(start), Tc(length));
                ev.AddTake(media.GetAudioStreamByIndex(0));
                created.Add(ev);
            }
            if (created.Count == 0) throw new ArgumentException("Nothing added: the media has no matching video/audio stream.");
            foreach (var ev in created) if (offset != 0) ev.ActiveTake.Offset = Tc(offset);
            if (created.Count > 1)
            {
                var g = new TrackEventGroup(CurrentProject);
                CurrentProject.TrackEventGroups.Add(g);
                foreach (var ev in created) g.Add(ev);
            }
            return new Dictionary<string, object> { { "events", created.Select(Ops.DescribeEvent).ToList() } };
        }

        static Dictionary<string, object> AddGenerated(Args a, string pluginName)
        {
            var plugin = Plugin("generators", pluginName);
            var track = FirstVideoTrack(a.OptInt("track"), true);
            double start = a.OptDouble("start") ?? Sec(Host.Transport.CursorPosition), length = a.OptDouble("length") ?? 5;
            var media = Media.CreateInstance(CurrentProject, plugin, a.Str("preset"));
            media.Length = Tc(length);
            var ev = track.AddVideoEvent(Tc(start), Tc(length));
            ev.AddTake(media.GetVideoStreamByIndex(0));
            foreach (var kv in a.Dict("params")) SetParam(media.Generator, kv.Key, kv.Value);
            return new Dictionary<string, object> { { "event", Ops.DescribeEvent(ev) } };
        }

        static object AddText(Args a)
        {
            var result = AddGenerated(a, "Titles & Text");
            var ev = (Dictionary<string, object>)result["event"];
            var fx = Event((int)ev["track"], (int)ev["index"]).ActiveTake.Media.Generator;
            SetParam(fx, "Text", Rtf(a.ReqStr("text"), a.Str("font") ?? "Arial", a.OptDouble("size") ?? 48,
                                     a.Bool("bold", false), a.Bool("italic", false)));
            if (a.Has("color")) SetParam(fx, "TextColor", a.Raw("color"));
            if (a.Has("position")) { var xy = Numbers(a.Raw("position"), 2); SetParam(fx, "Location", new[] { xy[0], 1 - xy[1] }); }
            return result;
        }

        // ---- events ---------------------------------------------------------------------------

        static IEnumerable<TrackEvent> WithGroup(TrackEvent ev, bool include) =>
            include && ev.IsGrouped ? ev.Group.Cast<TrackEvent>().ToList() : new List<TrackEvent> { ev };

        static object UpdateEvent(Args a)
        {
            var ev = Event(a.Int("track"), a.Int("event"));
            var group = WithGroup(ev, a.Bool("move_group", true)).ToList();

            if (a.Has("trim_start"))
            {
                // Moves the in-point: positive trims material off the start, keeping the end in place.
                var d = a.Double("trim_start");
                foreach (var e in group)
                {
                    e.Start = Tc(Sec(e.Start) + d);
                    e.Length = Tc(Sec(e.Length) - d);
                    if (e.ActiveTake != null) e.ActiveTake.Offset = Tc(Sec(e.ActiveTake.Offset) + d * e.PlaybackRate);
                }
            }
            if (a.Has("start"))
            {
                var delta = a.Double("start") - Sec(ev.Start);
                foreach (var e in group) e.Start = Tc(Sec(e.Start) + delta);
            }
            if (a.Has("length")) foreach (var e in group) e.Length = Tc(a.Double("length"));
            if (a.Has("offset")) foreach (var e in group) if (e.ActiveTake != null) e.ActiveTake.Offset = Tc(a.Double("offset"));
            if (a.Has("playback_rate")) foreach (var e in group) e.AdjustPlaybackRate(a.Double("playback_rate"), true);
            if (a.Has("mute")) ev.Mute = a.Bool("mute", false);
            if (a.Has("locked")) ev.Locked = a.Bool("locked", false);
            if (a.Has("selected")) ev.Selected = a.Bool("selected", false);
            if (a.Has("fade_in")) ev.FadeIn.Length = Tc(a.Double("fade_in"));
            if (a.Has("fade_out")) ev.FadeOut.Length = Tc(a.Double("fade_out"));
            if (a.Has("fade_in_curve")) ev.FadeIn.Curve = ParseEnum<CurveType>(a.Str("fade_in_curve")).Value;
            if (a.Has("fade_out_curve")) ev.FadeOut.Curve = ParseEnum<CurveType>(a.Str("fade_out_curve")).Value;
            if (a.Has("to_track"))
            {
                var target = Track(a.Int("to_track"));
                if (target.MediaType != ev.MediaType) throw new ArgumentException("to_track must be the same type (video/audio) as the event.");
                ev.Track = target;
            }
            return Ops.DescribeEvent(ev);
        }

        static object SplitEvent(Args a)
        {
            var ev = Event(a.Int("track"), a.Int("event"));
            double at = a.Double("time");
            if (at <= Sec(ev.Start) || at >= Sec(ev.End))
                throw new ArgumentException($"time {at} is not inside the event ({Sec(ev.Start)} to {Sec(ev.End)}).");
            var right = new List<TrackEvent>();
            foreach (var e in WithGroup(ev, a.Bool("include_group", true)))
                if (at > Sec(e.Start) && at < Sec(e.End)) right.Add(e.Split(Tc(at - Sec(e.Start))));
            return new Dictionary<string, object> { { "new_events", right.Select(Ops.DescribeEvent).ToList() } };
        }

        static object DeleteEvent(Args a)
        {
            var ev = Event(a.Int("track"), a.Int("event"));
            bool ripple = a.Bool("ripple", false);
            foreach (var e in WithGroup(ev, a.Bool("include_group", true)).ToList())
                if (ripple) e.RemoveWithRipple(); else e.Track.Events.Remove(e);
            return "deleted";
        }

        // Overlaps an event with the next one on its track so they crossfade. With ripple, everything
        // from the next event onward (on every track) slides left by the overlap needed, keeping sync.
        static object Crossfade(Args a)
        {
            var ev = Event(a.Int("track"), a.Int("event"));
            double len = a.Double("length");
            var next = ev.Track.Events.Cast<TrackEvent>().Where(e => e != ev && Sec(e.Start) >= Sec(ev.Start))
                         .OrderBy(e => Sec(e.Start)).FirstOrDefault()
                       ?? throw new ArgumentException("No later event on this track to crossfade into.");
            double aEnd = Sec(ev.End), bStart = Sec(next.Start);
            double shift = bStart - (aEnd - len);
            if (Math.Abs(shift) > 1e-6)
            {
                var moving = a.Bool("ripple", true)
                    ? AllEvents().Where(e => Sec(e.Start) >= bStart - 1e-4).ToList()
                    : WithGroup(next, true).ToList();
                foreach (var e in moving) e.Start = Tc(Sec(e.Start) - shift);
            }
            // Fade every pair that now meets at this cut (the clip and its grouped audio/video companions).
            double newB = bStart - shift;
            foreach (var t in CurrentProject.Tracks)
            {
                var left = t.Events.Cast<TrackEvent>().FirstOrDefault(e => Math.Abs(Sec(e.End) - aEnd) < 1e-3);
                var right = t.Events.Cast<TrackEvent>().FirstOrDefault(e => Math.Abs(Sec(e.Start) - newB) < 1e-3);
                if (left == null || right == null) continue;
                left.FadeOut.Length = Tc(len);
                right.FadeIn.Length = Tc(len);
            }
            if (a.Has("transition") && next is VideoEvent)
                ApplyTransition(next.FadeIn, a.Str("transition"), a.Str("preset"), a.Dict("params"));
            return new Dictionary<string, object> { { "shifted_by", Math.Round(-shift, 4) }, { "next_event", Ops.DescribeEvent(next) } };
        }

        static object SetTransition(Args a)
        {
            var ev = Event(a.Int("track"), a.Int("event"));
            var fade = (a.Str("side") ?? "in") == "out" ? ev.FadeOut : ev.FadeIn;
            if (a.Has("length")) fade.Length = Tc(a.Double("length"));
            if (a.Has("curve")) fade.Curve = ParseEnum<CurveType>(a.Str("curve")).Value;
            if (!a.Has("transition")) { fade.RemoveTransition(); return "transition removed"; }
            var fx = ApplyTransition(fade, a.Str("transition"), a.Str("preset"), a.Dict("params"));
            return DescribeEffect(fx, false);
        }

        static Effect ApplyTransition(Fade fade, string name, string preset, Dictionary<string, object> parameters)
        {
            var fx = new Effect(Plugin("transitions", name));
            fade.Transition = fx;
            if (!string.IsNullOrEmpty(preset)) fx.Preset = preset;
            foreach (var kv in parameters) SetParam(fx, kv.Key, kv.Value);
            return fx;
        }

        // ---- effects --------------------------------------------------------------------------

        static string KindFor(Args a)
        {
            if (a.Has("kind")) return a.Str("kind");
            if (a.Bool("video_output", false)) return "video_fx";
            if (a.Has("track")) return Track(a.Int("track")).IsAudio() ? "audio_fx" : "video_fx";
            return "video_fx";
        }

        static object AddEffectOp(Args a)
        {
            var chain = EffectsOf(a.OptInt("track"), a.OptInt("event"), a.Bool("video_output", false), a.Str("media_path"));
            var fx = AddEffect(chain, Plugin(KindFor(a), a.ReqStr("plugin")), a.Str("preset"));
            foreach (var kv in a.Dict("params")) SetParam(fx, kv.Key, kv.Value);
            return DescribeEffect(fx, a.Bool("describe", true));
        }

        static object SetEffect(Args a)
        {
            var fx = EffectAt(a.OptInt("track"), a.OptInt("event"), a.OptInt("effect"), a.Bool("video_output", false),
                              a.Str("media_path"), a.Bool("generator", false));
            if (a.Has("preset")) fx.Preset = a.Str("preset");
            if (a.Has("bypass")) fx.Bypass = a.Bool("bypass", false);
            foreach (var kv in a.Dict("params")) SetParam(fx, kv.Key, kv.Value, a.OptDouble("time"), a.Str("interpolation"));
            // keyframes: [{time, params:{...}, interpolation}]
            foreach (var k in a.Objects("keyframes"))
                foreach (var kv in k.Dict("params")) SetParam(fx, kv.Key, kv.Value, k.Double("time"), k.Str("interpolation") ?? a.Str("interpolation"));
            return DescribeEffect(fx, false);
        }

        // ---- envelopes ------------------------------------------------------------------------

        // Track envelopes (Volume, Pan, Composite = opacity, FadeToColor, Mute, BusA..., FX1...) use timeline
        // time; video event envelopes (Composite, Velocity = speed, ...) use time from the event start.
        public static Envelopes EnvelopesOf(Args a)
        {
            if (a.Has("event"))
                return (Event(a.Int("track"), a.Int("event")) as VideoEvent)?.Envelopes
                       ?? throw new ArgumentException("Only video events have envelopes in the scripting API; use the track's envelope for audio.");
            var t = Track(a.Int("track"));
            return t is VideoTrack vt ? vt.Envelopes : ((AudioTrack)t).Envelopes;
        }

        public static Dictionary<string, object> DescribeEnvelope(Envelope e) => new Dictionary<string, object>
        {
            { "type", e.Type.ToString() }, { "min", e.Min }, { "max", e.Max }, { "neutral", e.Neutral },
            { "points", e.Points.Cast<EnvelopePoint>().Select(p => new object[] { Sec(p.X), Math.Round(p.Y, 4), p.Curve.ToString() }).ToList() },
        };

        static object SetEnvelope(Args a)
        {
            var envs = EnvelopesOf(a);
            var type = ParseEnum<EnvelopeType>(a.ReqStr("type")).Value;
            var env = envs.FindByType(type);
            if (a.Bool("remove", false))
            {
                if (env != null) envs.Remove(env);
                return "removed";
            }
            if (env == null) { env = new Envelope(type); envs.Add(env); }
            if (a.Bool("replace", true) && a.List("points").Count > 0) env.Points.Clear();
            foreach (var pt in a.Objects("points"))
            {
                var at = Tc(pt.Double("time"));
                double y = pt.Double("value");
                if (y < env.Min || y > env.Max) throw new ArgumentException($"{type} values run from {env.Min} to {env.Max} (neutral {env.Neutral}); got {y}.");
                var curve = ParseEnum<CurveType>(pt.Str("curve")) ?? CurveType.Linear;
                var existing = env.Points.GetPointAtX(at);
                if (existing != null) { existing.Y = y; existing.Curve = curve; }
                else env.Points.Add(new EnvelopePoint(at, y, curve));
            }
            return DescribeEnvelope(env);
        }

        // ---- track motion ---------------------------------------------------------------------

        // keyframes: [{time (timeline s), x, y (pixels from the frame centre, y up), width, height (pixels) or
        //              scale (1 = full frame), rotation (degrees), type, smoothness}]
        static object TrackMotionOp(Args a)
        {
            var track = Track(a.Int("track")) as VideoTrack ?? throw new ArgumentException("track_motion needs a video track.");
            var p = CurrentProject;
            var kfs = track.TrackMotion.MotionKeyframes;
            if (a.Bool("replace", true))
            {
                while (kfs.Count > 1) kfs.RemoveAt(kfs.Count - 1);
                var first = kfs[0];
                first.PositionX = 0; first.PositionY = 0; first.Width = p.Video.Width; first.Height = p.Video.Height; first.RotationZ = 0;
            }
            foreach (var k in a.Objects("keyframes"))
            {
                var at = Tc(k.OptDouble("time") ?? 0);
                var kf = kfs.Cast<TrackMotionKeyframe>().FirstOrDefault(x => Math.Abs(Sec(x.Position) - Sec(at)) < 1e-3)
                         ?? track.TrackMotion.InsertMotionKeyframe(at);
                if (k.Has("x")) kf.PositionX = k.Double("x");
                if (k.Has("y")) kf.PositionY = k.Double("y");
                if (k.Has("scale")) { kf.Width = p.Video.Width * k.Double("scale"); kf.Height = p.Video.Height * k.Double("scale"); }
                if (k.Has("width")) kf.Width = k.Double("width");
                if (k.Has("height")) kf.Height = k.Double("height");
                if (k.Has("rotation")) kf.RotationZ = k.Double("rotation"); // track motion uses degrees (Pan/Crop uses radians)
                if (k.Has("smoothness")) kf.Smoothness = k.Double("smoothness");
                if (k.Has("type")) kf.Type = ParseEnum<VideoKeyframeType>(k.Str("type")).Value;
            }
            return kfs.Cast<TrackMotionKeyframe>().Select(x => new Dictionary<string, object>
            {
                { "time", Sec(x.Position) }, { "x", Math.Round(x.PositionX, 2) }, { "y", Math.Round(x.PositionY, 2) },
                { "width", Math.Round(x.Width, 2) }, { "height", Math.Round(x.Height, 2) },
                { "rotation_deg", Math.Round(x.RotationZ, 3) }, { "type", x.Type.ToString() },
            }).ToList();
        }

        // ---- pan/crop -------------------------------------------------------------------------

        // keyframes: [{time (s from event start), zoom (1 = full frame), x, y (0..1 centre in the source frame),
        //              rotation (degrees), smoothness, type}]
        static object PanCrop(Args a)
        {
            var ev = Event(a.Int("track"), a.Int("event")) as VideoEvent ?? throw new ArgumentException("pan_crop needs a video event.");
            var p = CurrentProject;
            double W = p.Video.Width, H = p.Video.Height;
            if (ev.ActiveTake?.MediaStream is VideoStream vs && vs.Width > 0) { W = vs.Width; H = vs.Height; }
            double outAspect = p.Video.Width * p.Video.PixelAspectRatio / p.Video.Height;
            double bw = W, bh = H;
            if (W / H > outAspect) bh = W / outAspect; else bw = H * outAspect; // VEGAS fits the source inside the output frame

            var kfs = ev.VideoMotion.Keyframes;
            if (a.Bool("replace", true)) while (kfs.Count > 1) kfs.RemoveAt(kfs.Count - 1);

            foreach (var k in a.Objects("keyframes"))
            {
                double t = k.OptDouble("time") ?? 0;
                VideoMotionKeyframe kf = kfs.Cast<VideoMotionKeyframe>().FirstOrDefault(x => Math.Abs(Sec(x.Position) - t) < 1e-3);
                if (kf == null) { kf = new VideoMotionKeyframe(p, Tc(t)); kfs.Add(kf); }
                double z = k.OptDouble("zoom") ?? 1, cx = (k.OptDouble("x") ?? 0.5) * W, cy = (k.OptDouble("y") ?? 0.5) * H;
                float w2 = (float)(bw / z / 2), h2 = (float)(bh / z / 2);
                kf.Bounds = new VideoMotionBounds((float)cx - w2, (float)cy - h2, (float)cx + w2, (float)cy - h2,
                                                  (float)cx + w2, (float)cy + h2, (float)cx - w2, (float)cy + h2);
                kf.Center = new VideoMotionVertex((float)cx, (float)cy);
                if (k.Has("rotation")) kf.Rotation = k.Double("rotation") * Math.PI / 180.0;
                if (k.Has("smoothness")) kf.Smoothness = (float)k.Double("smoothness");
                if (k.Has("type")) kf.Type = ParseEnum<VideoKeyframeType>(k.Str("type")).Value;
            }
            return kfs.Cast<VideoMotionKeyframe>().Select(x => new Dictionary<string, object>
            {
                { "time", Sec(x.Position) }, { "rotation_deg", Math.Round(x.Rotation * 180 / Math.PI, 3) }, { "type", x.Type.ToString() },
                { "bounds", new[] { x.Bounds.TopLeft.X, x.Bounds.TopLeft.Y, x.Bounds.BottomRight.X, x.Bounds.BottomRight.Y } },
            }).ToList();
        }
    }
}
