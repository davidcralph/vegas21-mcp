using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ScriptPortal.Vegas;
using static VegasMcpBridge.Mcp;

namespace VegasMcpBridge
{
    // Discovery, project files, undo, snapshots and rendering. None of these run inside an UndoBlock
    // (describe_plugin makes its own and cancels it).
    static class ProjectOps
    {
        public static readonly HashSet<string> Names = new HashSet<string>
        {
            "list_plugins", "describe_plugin", "describe_effect", "list_render_templates", "api_reference", "list_envelopes",
            "new_project", "open_project", "save_project", "backup_project",
            "render_start", "render_status", "render_cancel",
        };

        public static object Run(string op, Args a)
        {
            switch (op)
            {
                case "list_plugins": return ListPlugins(a);
                case "api_reference": return ApiReference.Run(a);
                case "list_envelopes": return EditOps.EnvelopesOf(a).Cast<Envelope>().Select(EditOps.DescribeEnvelope).ToList();
                case "describe_plugin": return DescribePlugin(a);
                case "describe_effect":
                    return DescribeEffect(EffectAt(a.OptInt("track"), a.OptInt("event"), a.OptInt("effect"),
                        a.Bool("video_output", false), a.Str("media_path"), a.Bool("generator", false)));
                case "list_render_templates": return ListRenderTemplates(a);
                case "new_project": RequireSaved(a); return Host.NewProject(false, false) ? Ops.Ping() : throw new InvalidOperationException("VEGAS did not create a new project.");
                case "open_project":
                    RequireSaved(a);
                    var path = Path.GetFullPath(a.ReqStr("path"));
                    if (!File.Exists(path)) throw new ArgumentException("File not found: " + path);
                    return Host.OpenProject(path) ? Ops.Ping() : throw new InvalidOperationException("VEGAS did not open " + path);
                case "save_project": return Save(a);
                case "backup_project": return Backup();
                case "render_start": return RenderJob.Start(a);
                case "render_status": return RenderJob.Status();
                case "render_cancel": return RenderJob.Cancel();
            }
            throw new ArgumentException("Unknown op " + op);
        }

        // ---- discovery ------------------------------------------------------------------------

        static object ListPlugins(Args a)
        {
            var kinds = a.Has("kind") ? new[] { a.Str("kind") } : PluginKinds;
            var q = a.Str("query");
            int limit = a.OptInt("limit") ?? 100;
            var hits = kinds.SelectMany(k => Plugins(k).Select(p => new { k, p }))
                .Where(x => q == null || (x.p.Name ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0
                                      || (x.p.UniqueID ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                .ToList();
            return new Dictionary<string, object>
            {
                { "total", hits.Count },
                { "plugins", hits.Take(limit).Select(x => new Dictionary<string, object>
                    { { "kind", x.k }, { "name", x.p.Name?.Trim() }, { "unique_id", x.p.UniqueID }, { "ofx", x.p.IsOFX } }).ToList() },
            };
        }

        // OFX parameters only exist once an effect is attached, so this attaches it to a scratch
        // target inside an UndoBlock and cancels the block afterwards.
        static object DescribePlugin(Args a)
        {
            var kind = a.ReqStr("kind");
            var plugin = Plugin(kind, a.ReqStr("name"));
            var p = CurrentProject;
            var undo = new UndoBlock(p, "MCP: describe plug-in");
            try
            {
                Effect fx;
                switch (kind)
                {
                    case "video_fx": fx = p.VideoBus.Effects.AddEffect(plugin); break;
                    case "audio_fx": fx = p.MasterBus.Effects.AddEffect(plugin); break;
                    case "generators": fx = Media.CreateInstance(p, plugin).Generator; break;
                    case "transitions":
                        var track = new VideoTrack(p.Tracks.Count, "mcp-temp");
                        p.Tracks.Add(track);
                        var media = Media.CreateInstance(p, Plugin("generators", "Solid Color"));
                        var ev = track.AddVideoEvent(Tc(0), Tc(2));
                        ev.AddTake(media.GetVideoStreamByIndex(0));
                        ev.FadeIn.Length = Tc(1);
                        fx = new Effect(plugin);
                        ev.FadeIn.Transition = fx;
                        break;
                    default: throw new ArgumentException("describe_plugin supports video_fx, audio_fx, generators and transitions.");
                }
                var d = DescribeEffect(fx);
                d.Remove("index");
                return d;
            }
            finally
            {
                undo.Cancel = true;
                undo.Dispose();
            }
        }

        static object ListRenderTemplates(Args a)
        {
            var q = a.Str("query");
            int limit = a.OptInt("limit") ?? 50;
            var hits = new List<Dictionary<string, object>>();
            int total = 0;
            foreach (Renderer r in Host.Renderers)
            {
                RenderTemplates templates;
                try { templates = r.Templates; } catch { continue; }
                foreach (RenderTemplate t in templates)
                {
                    var label = r.FileTypeName + ": " + t.Name;
                    if (q != null && label.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0
                                  && (r.Name ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    total++;
                    if (hits.Count >= limit) continue;
                    hits.Add(new Dictionary<string, object>
                    {
                        { "renderer", r.FileTypeName }, { "template", t.Name }, { "extension", r.FileExtension },
                        { "video", t.VideoStreamCount > 0 ? $"{t.VideoWidth}x{t.VideoHeight} @ {Math.Round(t.VideoFrameRate, 3)}" : null },
                        { "audio", t.AudioStreamCount > 0 ? $"{t.AudioSampleRate} Hz, {t.AudioChannelCount} ch" : null },
                        { "id", $"{r.ID}:{t.TemplateID}" },
                    });
                }
            }
            return new Dictionary<string, object> { { "total", total }, { "templates", hits } };
        }

        // ---- project files and undo -----------------------------------------------------------

        // Opening or creating a project would otherwise pop a "save changes?" dialog and block VEGAS.
        static void RequireSaved(Args a)
        {
            if (Host.Project != null && Host.Project.IsModified && !a.Bool("discard_changes", false))
                throw new InvalidOperationException("The open project has unsaved changes. Save it (save_project) or pass discard_changes=true.");
        }

        static object Save(Args a)
        {
            var p = CurrentProject;
            bool ok;
            if (a.Has("path"))
            {
                var path = Path.GetFullPath(a.Str("path"));
                if (File.Exists(path) && !string.Equals(path, p.FilePath, StringComparison.OrdinalIgnoreCase) && !a.Bool("overwrite", false))
                    throw new ArgumentException("File exists: " + path + ". Pass overwrite=true to replace it.");
                ok = Host.SaveProject(path);
            }
            else
            {
                if (p.IsUntitled) throw new ArgumentException("The project has never been saved: give a path.");
                ok = Host.SaveProject();
            }
            if (!ok) throw new InvalidOperationException("VEGAS did not save the project.");
            return new Dictionary<string, object> { { "path", Host.Project.FilePath }, { "modified", Host.Project.IsModified } };
        }

        // Copies the saved .veg file. Unsaved changes are not in the copy.
        static object Backup()
        {
            var p = CurrentProject;
            if (p.IsUntitled || !File.Exists(p.FilePath)) throw new InvalidOperationException("The project has no saved file to back up.");
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VegasMcp", "backups");
            Directory.CreateDirectory(dir);
            var dest = Path.Combine(dir, Path.GetFileNameWithoutExtension(p.FilePath) + "." + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".veg");
            File.Copy(p.FilePath, dest);
            return new Dictionary<string, object>
            {
                { "backup", dest },
                { "warning", p.IsModified ? "The project has unsaved changes; they are NOT in this backup." : null },
            };
        }

        // No undo/redo op: VEGAS runs Edit > Undo asynchronously after the menu command returns, and any
        // request that arrives meanwhile deadlocks VEGAS. Users undo MCP edits with Ctrl+Z; each is one step.
    }

    // One background render at a time, driven by BeginRender and the render events.
    static class RenderJob
    {
        static readonly object Gate = new object();
        static Dictionary<string, object> state = new Dictionary<string, object> { { "state", "idle" } };
        static RenderArgs current;

        public static void Hook(Vegas vegas)
        {
            vegas.RenderProgress += (s, e) => Update(e, "rendering");
            vegas.RenderFinished += (s, e) => Update(e, "finished");
        }

        static void Update(RenderStatusEventArgs e, string phase)
        {
            lock (Gate)
                state = new Dictionary<string, object>
                {
                    { "state", phase }, { "status", e.Status.ToString() }, { "percent", e.PercentComplete },
                    { "elapsed", e.TimeElapsed }, { "remaining", e.TimeLeft }, { "path", e.FilePath ?? current?.OutputFile },
                    { "error", string.IsNullOrEmpty(e.ErrorMessage) ? null : e.ErrorMessage },
                };
        }

        public static object Start(Args a)
        {
            lock (Gate)
                if ((string)state["state"] == "rendering" || (string)state["state"] == "starting")
                    throw new InvalidOperationException("A render is already running. Check render_status or render_cancel.");

            var path = Path.GetFullPath(a.ReqStr("path"));
            if (File.Exists(path) && !a.Bool("overwrite", false)) throw new ArgumentException("File exists: " + path + ". Pass overwrite=true.");
            Directory.CreateDirectory(Path.GetDirectoryName(path));

            var template = FindTemplate(a.ReqStr("template"));
            var args = new RenderArgs(CurrentProject) { OutputFile = path, RenderTemplate = template };
            if (a.Has("start")) args.Start = Tc(a.Double("start"));
            if (a.Has("length")) args.Length = Tc(a.Double("length"));
            else if (a.Has("start")) args.Length = Tc(Sec(CurrentProject.Length) - a.Double("start"));

            lock (Gate) { current = args; state = new Dictionary<string, object> { { "state", "starting" }, { "path", path } }; }
            var status = Host.BeginRender(args);
            lock (Gate)
            {
                if (status != RenderStatus.Rendering && status != RenderStatus.Queued && (string)state["state"] == "starting")
                    state = new Dictionary<string, object> { { "state", "finished" }, { "status", status.ToString() }, { "path", path } };
                var result = new Dictionary<string, object>(state) { ["begin_status"] = status.ToString(), ["template"] = template.Name };
                return result;
            }
        }

        public static object Status() { lock (Gate) return new Dictionary<string, object>(state); }

        public static object Cancel()
        {
            lock (Gate) if (current != null) current.CancelRender = true;
            return Status();
        }

        static RenderTemplate FindTemplate(string query)
        {
            var all = new List<(Renderer r, RenderTemplate t)>();
            foreach (Renderer r in Host.Renderers)
            {
                try { foreach (RenderTemplate t in r.Templates) all.Add((r, t)); } catch { }
            }
            var parts = query.Split(':');
            if (parts.Length == 2 && uint.TryParse(parts[0], out var rid) && uint.TryParse(parts[1], out var tid))
            {
                var byId = all.FirstOrDefault(x => x.r.ID == rid && x.t.TemplateID == tid);
                if (byId.t != null) return byId.t;
            }
            var exact = all.Where(x => string.Equals(x.t.Name, query, StringComparison.OrdinalIgnoreCase)).ToList();
            if (exact.Count == 1) return exact[0].t;
            var partial = all.Where(x => (x.r.FileTypeName + ": " + x.t.Name).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            if (partial.Count == 1) return partial[0].t;
            throw new ArgumentException(partial.Count == 0
                ? $"No render template matches '{query}'. Use list_render_templates."
                : $"'{query}' matches {partial.Count} templates; pass the id from list_render_templates.");
        }
    }
}
