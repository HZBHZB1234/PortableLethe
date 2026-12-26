using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Doorstop
{
    // Best effort only. The startup thread never waits for the UI or pipe.
    public sealed class StartupProgress : IDisposable
    {
        readonly object gate = new object();
        readonly Queue<string> lines = new Queue<string>();
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly string root;
        Timer timer;
        bool launched, terminal, handoff;
        string status = "S|check|2";

        public StartupProgress(string gameRoot)
        {
            root = gameRoot;
            try { timer = new Timer(_ => Launch(), null, 800, Timeout.Infinite); }
            catch (Exception ex) { Trace.Write("Progress disabled: " + ex.Message); }
        }

        void Launch()
        {
            lock (gate)
            {
                if (launched || (handoff && !terminal)) return;
                launched = true;
            }
            try { Pump(); }
            catch (Exception ex) { Trace.Write("Progress unavailable: " + ex.Message); }
        }

        public void Report(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            lock (gate)
            {
                if (terminal) return;
                if (message.StartsWith("PL_STAGE|", StringComparison.Ordinal))
                {
                    status = "S|" + message.Substring(9);
                    return;
                }
                if (message.StartsWith("阶段 ") || message.Contains("[metadata] 需要解密"))
                    status = "S|metadata|5";
                if (message.StartsWith("Starting isolated mapping worker")) status = "S|check|8";
                if (message.StartsWith("Ready:")) status = "S|activate|98";
                if (message.Contains("[probe]") || message.Contains("seed=") || message.StartsWith("gameRoot:") ||
                    message.StartsWith("BepInEx:") || message.StartsWith("encrypted metadata:")) return;
                string clean = message.Replace('\r', ' ').Replace('\n', ' ').Replace('\0', ' ').Trim();
                clean = clean.Replace(root, "<game>", StringComparison.OrdinalIgnoreCase);
                string profile = Environment.GetEnvironmentVariable("USERPROFILE");
                if (!string.IsNullOrEmpty(profile))
                    clean = clean.Replace(profile, "<user>", StringComparison.OrdinalIgnoreCase);
                if (lines.Count >= 64) lines.Dequeue();
                lines.Enqueue("L|" + (clean.Length > 800 ? clean.Substring(0, 800) : clean));
            }
        }

        public void Handoff()
        {
            lock (gate)
            {
                if (terminal) return;
                handoff = true;
                status = "S|handoff|99";
                timer?.Dispose();
            }
        }

        public void Fail(string error)
        {
            lock (gate)
            {
                if (terminal) return;
                Report(error);
                terminal = true;
                status = "E|failed";
                timer?.Dispose();
                if (!launched)
                {
                    try { ThreadPool.QueueUserWorkItem(_ => Launch()); }
                    catch (Exception ex) { Trace.Write("Progress unavailable: " + ex.Message); }
                }
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                timer?.Dispose();
                if (terminal) return;
                terminal = true;
                handoff = true;
                status = "D|done";
                if (!launched) launched = true; // suppress a queued delay callback
            }
        }

        [DllImport("kernel32.dll")] static extern IntPtr GetConsoleWindow();
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);

        void Pump()
        {
            if (!OperatingSystem.IsWindows()) return;
            string exe = Path.Combine(root, "PortableLethe", "PortableLethe.Progress.exe");
            if (!File.Exists(exe)) return;
            string name = "PortableLethe-" + Guid.NewGuid().ToString("N");
            using var pipe = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 4096, 65536);
            var start = new ProcessStartInfo(exe)
            {
                WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true
            };
            start.ArgumentList.Add(name);
            start.ArgumentList.Add(Environment.ProcessId.ToString());
            start.ArgumentList.Add(clock.ElapsedMilliseconds.ToString());
            lock (gate) { if (status == "D|done") return; }
            using var child = Process.Start(start);
            if (child == null || !pipe.WaitForConnectionAsync().Wait(5000)) return;
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { NewLine = "\n" };
            string last = "";
            while (!child.HasExited)
            {
                string[] batch;
                string current;
                bool forwarding;
                lock (gate)
                {
                    batch = lines.ToArray();
                    lines.Clear();
                    current = status;
                    forwarding = handoff;
                }
                if (forwarding && current != "E|failed" && IsWindowVisible(GetConsoleWindow()))
                    current = "D|done";
                foreach (var line in batch) writer.WriteLine(line);
                if (current != last) writer.WriteLine(current);
                writer.Flush();
                last = current;
                if (current == "E|failed")
                {
                    // A cold renderer can still be loading when startup fails early.
                    // Keep the failure queued until read. Only the pipe thread waits.
                    pipe.WaitForPipeDrain();
                    return;
                }
                if (current == "D|done") return;
                Thread.Sleep(120);
            }
        }
    }
}
