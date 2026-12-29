using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ScriptPortal.Vegas;

namespace VegasMcpBridge
{
    // Helpers shared by the typed ops and available to execute_csharp scripts (`Mcp.Event(...)` etc.).
    // Times are seconds; track and event indexes are 0-based.
    public static class Mcp
    {
        public static Vegas Host { get; internal set; }

        public static Timecode Tc(double seconds) => Timecode.FromSeconds(seconds);
        public static double Sec(Timecode tc) => tc == null ? 0 : Math.Round(tc.ToMilliseconds() / 1000.0, 4);

        public static Project CurrentProject =>
            Host?.Project ?? throw new InvalidOperationException("No project is open in VEGAS.");

        public static Track Track(int index)
        {
            var p = CurrentProject;
            if (index < 0 || index >= p.Tracks.Count)
                throw new ArgumentException($"No track {index} (project has {p.Tracks.Count} tracks, 0-based).");
            return p.Tracks[index];
        }

        public static TrackEvent Event(int track, int index)
        {
            var t = Track(track);
            if (index < 0 || index >= t.Events.Count)
                throw new ArgumentException($"No event {index} on track {track} (it has {t.Events.Count}, 0-based).");
            return t.Events[index];
        }

        public static IEnumerable<TrackEvent> AllEvents() => CurrentProject.Tracks.SelectMany(t => t.Events.Cast<TrackEvent>());

        // ---- plug-ins -------------------------------------------------------------------------

        public static readonly string[] PluginKinds = { "video_fx", "audio_fx", "transitions", "generators", "composite" };

        public static PlugInNode PluginRoot(string kind)
        {
            switch ((kind ?? "").ToLowerInvariant())
            {
                case "video_fx": return Host.VideoFX;
                case "audio_fx": return Host.AudioFX;
                case "transitions": return Host.Transitions;
                case "generators": return Host.Generators;
                case "composite": return Host.VideoCompositeFX;
                default: throw new ArgumentException($"Unknown plug-in kind '{kind}'. Use one of: {string.Join(", ", PluginKinds)}.");
            }
        }

        // Every plug-in under a root, once each (the same plug-in appears in several folders).
        public static List<PlugInNode> Plugins(string kind)
        {
            var seen = new HashSet<string>();
            var list = new List<PlugInNode>();
            void Walk(PlugInNode node)
            {
                foreach (PlugInNode ch in node)
                {
                    if (ch == null) continue;
                    if (ch.IsContainer) Walk(ch);
                    else if (seen.Add(ch.UniqueID ?? ch.Name ?? "")) list.Add(ch);
                }
            }
            Walk(PluginRoot(kind));
            return list;
        }

        // Finds a plug-in by UniqueID, exact name, or a unique/shortest name containing the text.
        public static PlugInNode Plugin(string kind, string nameOrId)
        {
            if (string.IsNullOrWhiteSpace(nameOrId)) throw new ArgumentException("A plug-in name is required.");
            var all = Plugins(kind);
            nameOrId = nameOrId.Trim();
            var hit = all.FirstOrDefault(p => string.Equals(p.UniqueID, nameOrId, StringComparison.OrdinalIgnoreCase))
                   ?? all.FirstOrDefault(p => string.Equals((p.Name ?? "").Trim(), nameOrId, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit;
            var partial = all.Where(p => (p.Name ?? "").IndexOf(nameOrId, StringComparison.OrdinalIgnoreCase) >= 0)
                             .OrderBy(p => p.Name.Trim().Length).ToList();
            if (partial.Count == 0)
                throw new ArgumentException($"No {kind} plug-in matches '{nameOrId}'. Use list_plugins to search.");
            return partial[0];
        }

        // ---- effects --------------------------------------------------------------------------

        // The effect chain for a target: an event's FX, a track's FX, a media file's FX, or the video output FX.
        public static Effects EffectsOf(int? track, int? @event, bool videoOutput = false, string mediaPath = null)
        {
            if (videoOutput) return CurrentProject.VideoBus.Effects;
            if (mediaPath != null) return FindMedia(mediaPath, false).Effects;
            if (track == null) throw new ArgumentException("Give a track (and event), a media path, or video_output.");
            if (@event == null)
            {
                var t = Track(track.Value);
                if (t is VideoTrack vt) return vt.Effects;
                if (t is AudioTrack at) return at.Effects;
                throw new ArgumentException("That track has no effect chain.");
            }
            var ev = Event(track.Value, @event.Value);
            if (ev is VideoEvent ve) return ve.Effects;
            if (ev is AudioEvent ae) return ae.Effects;
            throw new ArgumentException("That event has no effect chain.");
        }

        // An effect in a chain, or the media generator effect behind a generated event (text, solid color...).
        public static Effect EffectAt(int? track, int? @event, int? effectIndex, bool videoOutput = false,
                                      string mediaPath = null, bool generator = false)
        {
            if (generator)
            {
                if (track == null || @event == null) throw new ArgumentException("generator needs track and event.");
                var media = Event(track.Value, @event.Value).ActiveTake?.Media;
                if (media == null || !media.IsGenerated()) throw new ArgumentException("That event is not generated media.");
                return media.Generator;
            }
            var fx = EffectsOf(track, @event, videoOutput, mediaPath);
            int i = effectIndex ?? fx.Count - 1;
            if (i < 0 || i >= fx.Count) throw new ArgumentException($"No effect {i} (the chain has {fx.Count}, 0-based).");
            return fx[i];
        }

        public static Effect AddEffect(Effects chain, PlugInNode plugin, string preset = null)
        {
            var fx = chain.AddEffect(plugin);
            if (!string.IsNullOrEmpty(preset)) fx.Preset = preset;
            return fx;
        }

        public static Dictionary<string, object> DescribeEffect(Effect fx, bool withParams = true)
        {
            var d = new Dictionary<string, object>
            {
                { "index", fx.Index },
                { "name", fx.PlugIn?.Name?.Trim() },
                { "unique_id", fx.PlugIn?.UniqueID },
                { "bypass", fx.Bypass },
                { "preset", SafeGet(() => fx.CurrentPreset?.Name) },
                { "presets", SafeGet(() => fx.Presets.Cast<EffectPreset>().Select(p => p.Name).ToList()) },
                { "ofx", fx.IsOFX },
            };
            if (withParams && fx.IsOFX && fx.OFXEffect != null)
                d["parameters"] = fx.OFXEffect.Parameters.Cast<OFXParameter>()
                    .Where(p => !p.Secret && p.ParameterType != OFXParameterType.Page && p.ParameterType != OFXParameterType.Group
                                && p.ParameterType != OFXParameterType.PushButton)
                    .Select(DescribeParam).ToList();
            return d;
        }

        public static Dictionary<string, object> DescribeParam(OFXParameter p)
        {
            var d = new Dictionary<string, object>
            {
                { "name", p.Name }, { "label", p.Label }, { "type", p.ParameterType.ToString() },
                { "animated", p.IsAnimated },
            };
            switch (p)
            {
                case OFXDoubleParameter x: d["value"] = x.Value; d["default"] = x.Default; d["min"] = x.DisplayMin; d["max"] = x.DisplayMax; break;
                case OFXIntegerParameter x: d["value"] = x.Value; d["default"] = x.Default; d["min"] = x.DisplayMin; d["max"] = x.DisplayMax; break;
                case OFXBooleanParameter x: d["value"] = x.Value; break;
                case OFXChoiceParameter x: d["value"] = x.Value.Name; d["choices"] = x.Choices.Select(c => c.Name).ToList(); break;
                case OFXStringParameter x: d["value"] = Truncate(x.Value, 400); break;
                case OFXRGBAParameter x: d["value"] = Color(x.Value, true); break;
                case OFXRGBParameter x: d["value"] = Color(x.Value, false); break;
                case OFXDouble2DParameter x: d["value"] = new[] { x.Value.X, x.Value.Y }; break;
                case OFXDouble3DParameter x: d["value"] = new[] { x.Value.X, x.Value.Y, x.Value.Z }; break;
                case OFXInteger2DParameter x: d["value"] = new[] { x.Value.X, x.Value.Y }; break;
            }
            if (!string.IsNullOrEmpty(p.Hint)) d["hint"] = Truncate(p.Hint, 160);
            return d;
        }

        // Sets an OFX parameter by name or label. `time` (seconds from the start of the event/media)
        // adds a keyframe instead of setting the static value.
        public static void SetParam(Effect fx, string name, object value, double? time = null, string interpolation = null)
        {
            if (!fx.IsOFX || fx.OFXEffect == null) throw new ArgumentException($"{fx.PlugIn?.Name} is not an OFX effect; its settings are not scriptable.");
            var p = fx.OFXEffect.FindParameterByName(name)
                    ?? fx.OFXEffect.Parameters.Cast<OFXParameter>().FirstOrDefault(x => string.Equals(x.Label, name, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ArgumentException($"{fx.PlugIn?.Name} has no parameter '{name}'. Use describe_effect.");
            Timecode at = time.HasValue ? Tc(time.Value) : null;
            var interp = ParseEnum<OFXInterpolationType>(interpolation);

            switch (p)
            {
                case OFXDoubleParameter x:
                    var dv = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                    if (at == null) x.Value = dv; else if (interp.HasValue) x.SetValueAtTime(at, dv, interp.Value); else x.SetValueAtTime(at, dv);
                    break;
                case OFXIntegerParameter x:
                    var iv = Convert.ToInt32(value, CultureInfo.InvariantCulture);
                    if (at == null) x.Value = iv; else x.SetValueAtTime(at, iv);
                    break;
                case OFXBooleanParameter x:
                    var bv = Convert.ToBoolean(value, CultureInfo.InvariantCulture);
                    if (at == null) x.Value = bv; else x.SetValueAtTime(at, bv);
                    break;
                case OFXChoiceParameter x:
                    var choice = value is string s
                        ? x.Choices.FirstOrDefault(c => string.Equals(c.Name, s, StringComparison.OrdinalIgnoreCase))
                        : x.Choices.FirstOrDefault(c => c.Index == Convert.ToInt32(value));
                    if (choice == null) throw new ArgumentException($"'{value}' is not a choice of {name}: {string.Join(", ", x.Choices.Select(c => c.Name))}");
                    if (at == null) x.Value = choice; else x.SetValueAtTime(at, choice);
                    break;
                case OFXStringParameter x:
                    if (at == null) x.Value = Convert.ToString(value); else x.SetValueAtTime(at, Convert.ToString(value));
                    break;
                case OFXRGBAParameter x:
                    var ca = ParseColor(value);
                    if (at == null) x.Value = ca; else x.SetValueAtTime(at, ca);
                    break;
                case OFXRGBParameter x:
                    var cr = ParseColor(value);
                    if (at == null) x.Value = cr; else x.SetValueAtTime(at, cr);
                    break;
                case OFXDouble2DParameter x:
                    var v2 = Numbers(value, 2);
                    var d2 = new OFXDouble2D { X = v2[0], Y = v2[1] };
                    if (at == null) x.Value = d2; else if (interp.HasValue) x.SetValueAtTime(at, d2, interp.Value); else x.SetValueAtTime(at, d2);
                    break;
                case OFXDouble3DParameter x:
                    var v3 = Numbers(value, 3);
                    var d3 = new OFXDouble3D { X = v3[0], Y = v3[1], Z = v3[2] };
                    if (at == null) x.Value = d3; else x.SetValueAtTime(at, d3);
                    break;
                case OFXInteger2DParameter x:
                    var i2 = Numbers(value, 2);
                    var n2 = new OFXInteger2D { X = (int)i2[0], Y = (int)i2[1] };
                    if (at == null) x.Value = n2; else x.SetValueAtTime(at, n2);
                    break;
                default:
                    throw new ArgumentException($"Parameter '{name}' has type {p.ParameterType}, which this tool can't set. Use execute_csharp.");
            }
            p.ParameterChanged();
        }

        // ---- media ----------------------------------------------------------------------------

        public static Media FindMedia(string path, bool create)
        {
            var full = System.IO.Path.GetFullPath(path);
            var existing = CurrentProject.MediaPool.Cast<Media>()
                .FirstOrDefault(m => string.Equals(m.FilePath, full, StringComparison.OrdinalIgnoreCase));
            if (existing != null || !create) return existing ?? throw new ArgumentException("Media not in project: " + full);
            if (!System.IO.File.Exists(full)) throw new ArgumentException("File not found: " + full);
            return Media.CreateInstance(CurrentProject, full);
        }

        // Builds simple RTF for Titles & Text.
        public static string Rtf(string text, string font = "Arial", double size = 48, bool bold = false, bool italic = false)
        {
            string Esc(string s) => string.Concat(s.Select(c =>
                c == '\\' || c == '{' || c == '}' ? "\\" + c :
                c == '\n' ? "\\par " :
                c > 127 ? $"\\u{(short)c}?" : c.ToString()));
            var fmt = (bold ? "\\b " : "") + (italic ? "\\i " : "");
            return "{\\rtf1\\ansi\\deff0{\\fonttbl{\\f0 " + Esc(font) + ";}}\\pard\\qc\\f0\\fs" +
                   (int)Math.Round(size * 2) + " " + fmt + Esc(text.Replace("\r\n", "\n")) + "\\par}";
        }

        // ---- value parsing --------------------------------------------------------------------

        public static OFXColor ParseColor(object value)
        {
            if (value is string s)
            {
                s = s.Trim().TrimStart('#');
                if (s.Length != 6 && s.Length != 8) throw new ArgumentException("Colors are '#RRGGBB', '#RRGGBBAA' or [r,g,b(,a)] in 0..1.");
                double C(int i) => int.Parse(s.Substring(i, 2), NumberStyles.HexNumber) / 255.0;
                return new OFXColor(C(0), C(2), C(4), s.Length == 8 ? C(6) : 1.0);
            }
            var n = Numbers(value, 3);
            return new OFXColor(n[0], n[1], n[2], n.Length > 3 ? n[3] : 1.0);
        }

        public static double[] Numbers(object value, int min)
        {
            if (value is IDictionary dict)
            {
                var keys = new[] { "x", "y", "z", "w" };
                value = keys.Where(k => dict.Contains(k)).Select(k => dict[k]).ToArray();
            }
            if (!(value is IEnumerable seq) || value is string)
                throw new ArgumentException($"Expected a list of {min} numbers.");
            var arr = seq.Cast<object>().Select(o => Convert.ToDouble(o, CultureInfo.InvariantCulture)).ToArray();
            if (arr.Length < min) throw new ArgumentException($"Expected at least {min} numbers, got {arr.Length}.");
            return arr;
        }

        public static T? ParseEnum<T>(string s) where T : struct =>
            string.IsNullOrEmpty(s) ? (T?)null :
            Enum.TryParse<T>(s, true, out var v) ? v :
            throw new ArgumentException($"'{s}' is not one of: {string.Join(", ", Enum.GetNames(typeof(T)))}");

        static object Color(OFXColor c, bool alpha) =>
            alpha ? new[] { Math.Round(c.R, 4), Math.Round(c.G, 4), Math.Round(c.B, 4), Math.Round(c.A, 4) }
                  : new[] { Math.Round(c.R, 4), Math.Round(c.G, 4), Math.Round(c.B, 4) };

        static string Truncate(string s, int n) => s == null || s.Length <= n ? s : s.Substring(0, n) + "...";

        static object SafeGet(Func<object> f) { try { return f(); } catch { return null; } }
    }
}
