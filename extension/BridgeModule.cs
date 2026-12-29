using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using ScriptPortal.Vegas;

namespace VegasMcpBridge
{
    // Loaded by VEGAS at startup from an "Application Extensions" folder.
    // Listens on 127.0.0.1 for newline-delimited JSON requests {"op": "...", "args": {...}}
    // and answers {"ok": true, "result": ...} or {"ok": false, "error": "..."}.
    // Every request runs on the VEGAS UI thread; the scripting API is not thread-safe.
    public class BridgeModule : ICustomCommandModule
    {
        public const int DefaultPort = 52121;
        static readonly TimeSpan UiTimeout = TimeSpan.FromSeconds(60);

        Vegas vegas;
        Control uiInvoker;
        TcpListener listener;
        int port;
        string status = "not started";
        readonly CustomCommand statusCommand = new CustomCommand(CommandCategory.Tools, "VegasMcpBridgeStatus");

        public void InitializeModule(Vegas vegas)
        {
            try { Initialize(vegas); }
            catch (Exception ex) { status = "failed to start: " + ex; Log(status); }
        }

        // %LOCALAPPDATA%\VegasMcp\bridge.log, for problems that happen before anyone can connect.
        public static void Log(string message)
        {
            try
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VegasMcp");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "bridge.log"), DateTime.Now.ToString("s") + " " + message + Environment.NewLine);
            }
            catch { }
        }

        void Initialize(Vegas vegas)
        {
            this.vegas = vegas;
            Mcp.Host = vegas;
            RenderJob.Hook(vegas);
            // Scripts are loaded from bytes, so point their references back at the assemblies already loaded.
            AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
            {
                var name = new System.Reflection.AssemblyName(e.Name).Name;
                if (name == typeof(BridgeModule).Assembly.GetName().Name) return typeof(BridgeModule).Assembly;
                if (name == typeof(Vegas).Assembly.GetName().Name) return typeof(Vegas).Assembly;
                return null;
            };
            uiInvoker = new Control();
            var _ = uiInvoker.Handle; // force handle creation on the UI thread so Invoke works

            port = DefaultPort;
            int envPort;
            if (int.TryParse(Environment.GetEnvironmentVariable("VEGAS_MCP_PORT"), out envPort)) port = envPort;

            try
            {
                listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                status = "listening on 127.0.0.1:" + port;
                Log("started: " + status + ", VEGAS " + vegas.Version);
                var t = new Thread(AcceptLoop) { IsBackground = true, Name = "VegasMcpBridge" };
                t.Start();
            }
            catch (Exception ex)
            {
                status = "failed to listen on port " + port + ": " + ex.Message;
                Log(status);
            }
        }

        public ICollection GetCustomCommands()
        {
            statusCommand.DisplayName = "MCP Bridge Status";
            statusCommand.Invoked += (s, e) =>
                MessageBox.Show("VEGAS MCP bridge: " + status, "MCP Bridge");
            return new[] { statusCommand };
        }

        void AcceptLoop()
        {
            while (true)
            {
                TcpClient client;
                try { client = listener.AcceptTcpClient(); }
                catch { return; }
                ThreadPool.QueueUserWorkItem(_ => Serve(client));
            }
        }

        void Serve(TcpClient client)
        {
            using (client)
            using (var stream = client.GetStream())
            using (var reader = new StreamReader(stream, new UTF8Encoding(false)))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true })
            {
                var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 256 };
                string line;
                try { line = reader.ReadLine(); }
                catch { return; }
                if (line == null) return;

                var response = new Dictionary<string, object>();
                try
                {
                    var req = json.Deserialize<Dictionary<string, object>>(line);
                    var op = req.ContainsKey("op") ? req["op"] as string : null;
                    var args = (req.ContainsKey("args") ? req["args"] as Dictionary<string, object> : null)
                               ?? new Dictionary<string, object>();
                    if (op == "execute_csharp")
                    {
                        var run = ScriptRunner.Compile(args); // off the UI thread: VEGAS stays responsive while compiling
                        response["result"] = RunOnUi(() => ScriptRunner.Invoke(vegas, run, args));
                    }
                    else response["result"] = RunOnUi(() => Ops.Dispatch(vegas, op, args));
                    response["ok"] = true;
                }
                catch (Exception ex)
                {
                    response["ok"] = false;
                    response["error"] = Describe(ex);
                }

                string text;
                try { text = json.Serialize(response); }
                catch (Exception ex)
                {
                    text = json.Serialize(new Dictionary<string, object> { { "ok", false }, { "error", "Could not serialize result: " + ex.Message } });
                }
                try { writer.WriteLine(text); } catch { }
            }
        }

        object RunOnUi(Func<object> fn)
        {
            object result = null;
            Exception error = null;
            var done = new ManualResetEventSlim(false);
            uiInvoker.BeginInvoke(new Action(() =>
            {
                try { result = fn(); }
                catch (Exception ex) { error = ex; }
                finally { done.Set(); }
            }));
            if (!done.Wait(UiTimeout))
                throw new TimeoutException("VEGAS did not run the request within " + UiTimeout.TotalSeconds +
                                           "s (is a modal dialog open or a render running?). It may still run later.");
            if (error != null) throw error;
            return result;
        }

        static string Describe(Exception ex)
        {
            while (ex is System.Reflection.TargetInvocationException && ex.InnerException != null) ex = ex.InnerException;
            return ex.GetType() == typeof(Exception) ? ex.Message : ex.GetType().Name + ": " + ex.Message;
        }
    }
}
