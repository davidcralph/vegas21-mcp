using System;
using System.CodeDom.Compiler;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.CSharp;
using ScriptPortal.Vegas;

namespace VegasMcpBridge
{
    // Compiles a C# method body and runs it on the UI thread. In scope: `vegas`, `project` (may be null)
    // and the `Mcp` helper class. Console output is captured.
    //
    // Compilation happens off the UI thread, in a separate process, using the .NET SDK's Roslyn
    // (modern C#). Roslyn can't be loaded into VEGAS itself: VEGAS pins older versions of its
    // dependencies. If no SDK is found, the in-process .NET Framework compiler (C# 5) is used.
    static class ScriptRunner
    {
        const string Template = @"using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using ScriptPortal.Vegas;
using VegasMcpBridge;
{0}
public static class McpScript
{{
    public static object Run(Vegas vegas, Project project)
    {{
#line 1 ""script""
{1}
#line default
        return null;
    }}
}}
";

        static readonly string[] FrameworkRefs =
        {
            "mscorlib.dll", "System.dll", "System.Core.dll", "System.Drawing.dll", "System.Windows.Forms.dll",
            "System.Xml.dll", "System.Xml.Linq.dll", "Microsoft.CSharp.dll", "System.Numerics.dll", "System.Data.dll",
        };

        static readonly Lazy<string> CscDll = new Lazy<string>(FindCsc);

        public static string CompilerName => CscDll.Value != null ? "Roslyn (C# latest) via " + CscDll.Value : "CodeDom (C# 5)";

        // Off the UI thread.
        public static MethodInfo Compile(Dictionary<string, object> args)
        {
            var code = args.TryGetValue("code", out var c) ? c as string : null;
            if (string.IsNullOrWhiteSpace(code)) throw new ArgumentException("'code' is required.");
            var usings = args.TryGetValue("usings", out var u) && u is IEnumerable list && !(u is string)
                ? string.Join("\n", list.Cast<object>().Select(x => "using " + x.ToString().Trim().TrimEnd(';') + ";"))
                : "";
            var source = string.Format(Template, usings, code);
            var asm = CscDll.Value != null ? CompileRoslyn(source) : CompileCodeDom(source);
            return asm.GetType("McpScript").GetMethod("Run");
        }

        // On the UI thread.
        public static object Invoke(Vegas vegas, MethodInfo run, Dictionary<string, object> args)
        {
            var a = new Args(args);
            var output = new StringWriter();
            var oldOut = Console.Out;
            object result;
            Console.SetOut(output);
            var project = vegas.Project;
            UndoBlock undo = project != null && a.Bool("undo_block", true)
                ? new UndoBlock(project, a.Str("undo_label") ?? "MCP script") : null;
            bool keep = false;
            try
            {
                result = run.Invoke(null, new object[] { vegas, project });
                keep = !a.Bool("dry_run", false);
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                throw new Exception(ex.InnerException.GetType().Name + ": " + ex.InnerException.Message +
                                    "\n" + FirstScriptFrame(ex.InnerException) +
                                    "Changes from this run were rolled back.\nOutput so far:\n" + output, ex.InnerException);
            }
            finally
            {
                Console.SetOut(oldOut);
                if (undo != null) { undo.Cancel = !keep; undo.Dispose(); }
            }
            return new Dictionary<string, object>
            {
                { "result", ToPlain(result, 0) }, { "output", output.ToString() },
                { "dry_run", a.Bool("dry_run", false) ? (object)true : null },
            };
        }

        static string FirstScriptFrame(Exception ex)
        {
            var line = (ex.StackTrace ?? "").Split('\n').FirstOrDefault(l => l.Contains("McpScript"));
            return line == null ? "" : line.Trim() + "\n";
        }

        // ---- Roslyn, out of process -----------------------------------------------------------

        static string FindCsc()
        {
            var dotnet = Dotnet();
            if (dotnet == null) return null;
            var sdkRoot = Path.Combine(Path.GetDirectoryName(dotnet), "sdk");
            if (!Directory.Exists(sdkRoot)) return null;
            return Directory.GetDirectories(sdkRoot)
                .Select(d => new { d, v = Version.TryParse(Regex.Match(Path.GetFileName(d), @"^\d+(\.\d+){1,3}").Value, out var v) ? v : null })
                .Where(x => x.v != null && File.Exists(Path.Combine(x.d, "Roslyn", "bincore", "csc.dll")))
                .OrderByDescending(x => x.v)
                .Select(x => Path.Combine(x.d, "Roslyn", "bincore", "csc.dll"))
                .FirstOrDefault();
        }

        static string Dotnet()
        {
            var candidates = new List<string>();
            var root = Environment.GetEnvironmentVariable("DOTNET_ROOT");
            if (!string.IsNullOrEmpty(root)) candidates.Add(Path.Combine(root, "dotnet.exe"));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe"));
            candidates.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')
                .Where(p => p.Length > 0).Select(p => Path.Combine(p.Trim(), "dotnet.exe")));
            return candidates.FirstOrDefault(File.Exists);
        }

        static Assembly CompileRoslyn(string source)
        {
            var dir = Path.Combine(Path.GetTempPath(), "VegasMcp", "scripts");
            Directory.CreateDirectory(dir);
            var name = "script_" + Guid.NewGuid().ToString("N");
            var cs = Path.Combine(dir, name + ".cs");
            var dll = Path.Combine(dir, name + ".dll");
            var rsp = Path.Combine(dir, name + ".rsp");
            File.WriteAllText(cs, source);

            var fw = RuntimeEnvironment.GetRuntimeDirectory();
            var refs = FrameworkRefs.Select(r => Path.Combine(fw, r))
                .Concat(new[] { typeof(Vegas).Assembly.Location, typeof(ScriptRunner).Assembly.Location });
            File.WriteAllLines(rsp, new[]
            {
                "-noconfig", "-nostdlib+", "-nologo", "-target:library", "-langversion:latest", "-nullable:disable",
                "-debug-", "-optimize+", "-warn:0", "-utf8output", "-out:\"" + dll + "\"",
            }.Concat(refs.Select(r => "-r:\"" + r + "\"")).Concat(new[] { "\"" + cs + "\"" }));

            var psi = new ProcessStartInfo(Dotnet(), $"exec \"{CscDll.Value}\" -shared @\"{rsp}\"")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            string stdout, stderr;
            using (var proc = Process.Start(psi))
            {
                var errTask = proc.StandardError.ReadToEndAsync();
                stdout = proc.StandardOutput.ReadToEnd();
                if (!proc.WaitForExit(60000)) { try { proc.Kill(); } catch { } throw new TimeoutException("The C# compiler took over 60s."); }
                stderr = errTask.Result;
            }
            try
            {
                if (!File.Exists(dll))
                {
                    var errors = (stdout + "\n" + stderr).Split('\n').Select(l => l.Trim())
                        .Where(l => l.Contains("error ")).Select(l => Regex.Replace(l, @"^.*?script\((\d+),(\d+)\):", "line $1, col $2:"))
                        .Distinct().Take(20).ToList();
                    throw new ArgumentException("Compile failed:\n" + (errors.Count > 0 ? string.Join("\n", errors) : (stdout + stderr).Trim()));
                }
                return Assembly.Load(File.ReadAllBytes(dll));
            }
            finally
            {
                foreach (var f in new[] { cs, dll, rsp }) try { File.Delete(f); } catch { }
            }
        }

        // ---- CodeDom fallback (C# 5) ----------------------------------------------------------

        static Assembly CompileCodeDom(string source)
        {
            var parameters = new CompilerParameters { GenerateInMemory = true, GenerateExecutable = false };
            parameters.ReferencedAssemblies.AddRange(FrameworkRefs.Where(r => r != "mscorlib.dll")
                .Concat(new[] { typeof(Vegas).Assembly.Location, typeof(ScriptRunner).Assembly.Location }).ToArray());
            CompilerResults compiled;
            using (var provider = new CSharpCodeProvider())
                compiled = provider.CompileAssemblyFromSource(parameters, source);
            var errors = compiled.Errors.Cast<CompilerError>().Where(e => !e.IsWarning).ToList();
            if (errors.Count > 0)
                throw new ArgumentException("Compile failed (C# 5 fallback compiler):\n" + string.Join("\n",
                    errors.Select(e => $"line {e.Line}: {e.ErrorNumber} {e.ErrorText}")));
            return compiled.CompiledAssembly;
        }

        // ---- results --------------------------------------------------------------------------

        // Turns the script's return value into something JavaScriptSerializer can write without walking the VEGAS object graph.
        static object ToPlain(object o, int depth)
        {
            if (o == null || o is string || o is bool || o is char) return o;
            if (o is Timecode tc) return Math.Round(tc.ToMilliseconds() / 1000.0, 4);
            if (o is Enum || o is DateTime || o is Guid) return o.ToString();
            if (o.GetType().IsPrimitive || o is decimal) return o;
            if (depth >= 8) return o.ToString();
            if (o is IDictionary dict)
            {
                var d = new Dictionary<string, object>();
                foreach (DictionaryEntry e in dict) d[Convert.ToString(e.Key)] = ToPlain(e.Value, depth + 1);
                return d;
            }
            if (o is IEnumerable seq)
                return seq.Cast<object>().Take(2000).Select(x => ToPlain(x, depth + 1)).ToList();
            var type = o.GetType();
            if (type.Name.Contains("AnonymousType") || type.IsValueType && type.Namespace == null)
                return type.GetProperties().ToDictionary(p => p.Name, p => ToPlain(p.GetValue(o), depth + 1));
            if (type.IsGenericType && type.FullName.StartsWith("System.ValueTuple"))
                return type.GetFields().ToDictionary(f => f.Name, f => ToPlain(f.GetValue(o), depth + 1));
            return o.ToString();
        }
    }
}
