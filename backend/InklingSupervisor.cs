using System;
using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

internal static class InklingSupervisor
{
    internal const int EnginePort = 8090, RelayPort = 8091;
    internal const int StartupTimeoutMs = 90000;
    private const string StopEvent = @"Local\InklingWidget.Stop";
    private const string EngineVariable = "INKLING_WIDGET_ENGINE";
    private const string InstallVariable = "INKLING_WIDGET_INKLING_DIR";
    private const string ArgumentsVariable = "INKLING_WIDGET_ENGINE_ARGUMENTS";
    private static readonly object LogGate = new object();
    internal static readonly string CopilotConfig = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Code", "User", "chatLanguageModels.json");
    internal static string EngineLog { get { return Path.Combine(Program.State, "engine.log"); } }

    internal static void Log(string message)
    {
        lock (LogGate)
        {
            try
            {
                string path = Path.Combine(Program.State, "supervisor.log");
                bool full = File.Exists(path) && new FileInfo(path).Length > 512 * 1024;
                if (full)
                    File.Copy(path, Path.Combine(Program.State, "supervisor.previous.log"), true);
                string entry = DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture) + " " + message + Environment.NewLine;
                if (full) File.WriteAllText(path, entry);
                else File.AppendAllText(path, entry);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        internal long ProcessTime, JobTime;
        internal uint Flags;
        internal UIntPtr MinimumWorkingSet, MaximumWorkingSet;
        internal uint ActiveProcessLimit;
        internal UIntPtr Affinity;
        internal uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        internal BasicLimits Basic;
        internal ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        internal UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int kind, ref JobLimits limits, int length);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int length);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    internal static string Setting(string variable)
    {
        return Environment.GetEnvironmentVariable(variable) ??
            Environment.GetEnvironmentVariable(variable, EnvironmentVariableTarget.User);
    }

    private static string ConfiguredPath(string variable)
    {
        string value = Setting(variable);
        if (String.IsNullOrWhiteSpace(value) || !Path.IsPathRooted(value) ||
            (value.Length > 1 && value[1] == ':' && (value.Length < 3 || value[2] != '\\' && value[2] != '/')) ||
            (value[0] == '\\' && (value.Length < 2 || value[1] != '\\')) || value[0] == '/') return null;
        return Path.GetFullPath(value);
    }

    private static string RequirePath(string variable)
    {
        string path = ConfiguredPath(variable);
        if (path == null) throw new InvalidOperationException("Set " + variable + " to an absolute path for your Inkling installation.");
        return path;
    }

    private static bool IsConfiguredEngine(IntPtr process, string engine)
    {
        var buffer = new StringBuilder(32768);
        int length = buffer.Capacity;
        return QueryFullProcessImageName(process, 0, buffer, ref length) &&
            String.Equals(Path.GetFullPath(buffer.ToString()), engine, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool ControlledExternal()
    {
        string engine = ConfiguredPath(EngineVariable);
        int pid = engine == null ? 0 : RuntimeDiscovery.ListenerPid(EnginePort);
        if (pid == 0) return false;
        IntPtr process = OpenProcess(0x1000, false, pid);
        if (process == IntPtr.Zero) return false;
        try { return IsConfiguredEngine(process, engine); }
        finally { RuntimeDiscovery.CloseHandle(process); }
    }

    internal static bool IsManaged()
    {
        EventWaitHandle signal;
        if (!EventWaitHandle.TryOpenExisting(StopEvent, out signal)) return false;
        signal.Dispose();
        return true;
    }

    internal static void Start()
    {
        var start = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--supervise") {
            WorkingDirectory = Program.Root, UseShellExecute = false, CreateNoWindow = true
        };
        start.EnvironmentVariables["INKLING_WIDGET_STATE"] = Program.State;
        using (Process process = Process.Start(start)) { }
    }

    internal static void Stop()
    {
        EventWaitHandle signal;
        if (EventWaitHandle.TryOpenExisting(StopEvent, out signal))
        {
            using (signal) signal.Set();
            return;
        }
        string engine = RequirePath(EngineVariable);
        int pid = RuntimeDiscovery.ListenerPid(EnginePort);
        if (pid == 0) return;
        IntPtr process = OpenProcess(0x1001, false, pid);
        if (process == IntPtr.Zero) throw new Win32Exception();
        try
        {
            if (!IsConfiguredEngine(process, engine) || RuntimeDiscovery.ListenerPid(EnginePort) != pid)
                throw new InvalidOperationException("The Inkling port belongs to another process.");
            if (!TerminateProcess(process, 0)) throw new Win32Exception();
        }
        finally { RuntimeDiscovery.CloseHandle(process); }
    }

    private static string QuoteArgument(string value)
    {
        return "\"" + Regex.Replace(value, @"(\\*)""|(\\+)$", match =>
            match.Groups[1].Success ? match.Groups[1].Value + match.Groups[1].Value + "\\\"" :
                match.Groups[2].Value + match.Groups[2].Value) + "\"";
    }

    private static ProcessStartInfo EngineStart()
    {
        string engine = RequirePath(EngineVariable);
        if (!File.Exists(engine)) throw new InvalidOperationException("Missing Inkling executable at " + engine);
        string engineArguments = Setting(ArgumentsVariable);
        if (!String.IsNullOrWhiteSpace(engineArguments))
        {
            IList args;
            try { args = Wire.Parse(engineArguments) as IList; }
            catch (ArgumentException) { args = null; }
            catch (InvalidOperationException) { args = null; }
            if (args == null || args.Cast<object>().Any(arg => !(arg is string)))
                throw new InvalidOperationException("Set " + ArgumentsVariable + " to a JSON array of strings.");
            return new ProcessStartInfo(engine, String.Join(" ", args.Cast<string>().Select(QuoteArgument))) {
                WorkingDirectory = Path.GetDirectoryName(engine)
            };
        }
        string install = RequirePath(InstallVariable);
        string launcher = Path.Combine(install, "start-inkling-rdna4.ps1");
        if (!File.Exists(launcher)) throw new InvalidOperationException("Missing Inkling launcher at " + launcher);
        string shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        return new ProcessStartInfo(shell, "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File " + QuoteArgument(launcher)) {
            WorkingDirectory = install
        };
    }

    private static IntPtr CreateJob()
    {
        IntPtr job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero) throw new Win32Exception();
        var limits = new JobLimits();
        limits.Basic.Flags = 0x2000; // Closing the job terminates the launcher and its children.
        if (SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf(typeof(JobLimits)))) return job;
        var error = new Win32Exception();
        RuntimeDiscovery.CloseHandle(job);
        throw error;
    }

    private static Process LaunchEngine(IntPtr job, ProcessStartInfo start, StreamWriter log)
    {
        start.UseShellExecute = false;
        ConfigurePromptCache(start, ConfiguredPath("INKLING_WIDGET_PROMPT_CACHE"));
        start.CreateNoWindow = true;
        start.RedirectStandardOutput = start.RedirectStandardError = true;
        var child = new Process { StartInfo = start };
        DataReceivedEventHandler write = (sender, args) => {
            if (args.Data != null) lock (log) log.WriteLine(args.Data);
        };
        child.OutputDataReceived += write;
        child.ErrorDataReceived += write;
        try
        {
            child.Start();
            if (!AssignProcessToJobObject(job, child.Handle))
            {
                var error = new Win32Exception();
                if (!child.HasExited) child.Kill();
                throw error;
            }
            child.BeginOutputReadLine();
            child.BeginErrorReadLine();
            return child;
        }
        catch
        {
            child.Dispose();
            throw;
        }
    }

    internal static void ConfigurePromptCache(ProcessStartInfo start, string directory)
    {
        if (directory == null || !String.IsNullOrEmpty(start.EnvironmentVariables["IE_DISK_CACHE"])) return;
        start.EnvironmentVariables["IE_DISK_CACHE"] = directory;
        var env = start.EnvironmentVariables;
        if (env["IE_DISK_CACHE_GB"] == null) env["IE_DISK_CACHE_GB"] = "8";
        if (env["IE_DISK_RAM_GB"] == null) env["IE_DISK_RAM_GB"] = "0";
        if (env["IE_DISK_PINNED_GB"] == null) env["IE_DISK_PINNED_GB"] = "0.125";
        if (env["IE_DISK_QUEUE_GB"] == null) env["IE_DISK_QUEUE_GB"] = "0.125";
    }

    internal static void Supervise()
    {
        bool created;
        using (var stop = new EventWaitHandle(false, EventResetMode.ManualReset, StopEvent, out created))
        {
            if (!created) return;
            Directory.CreateDirectory(Program.State);
            string error = null;
            long started = (long)(WidgetBackend.Timestamp() * 1000);
            IntPtr job = IntPtr.Zero;
            Process child = null;
            try
            {
                Log("Starting Inkling.");
                ProcessStartInfo start = EngineStart();
                foreach (DictionaryEntry setting in Environment.GetEnvironmentVariables(EnvironmentVariableTarget.User))
                {
                    string name = (string)setting.Key;
                    if (name.StartsWith("IE_", StringComparison.OrdinalIgnoreCase) && start.EnvironmentVariables[name] == null)
                        start.EnvironmentVariables[name] = (string)setting.Value;
                }
                string expectedKernel = new KernelVersions().Configure(start);
                if (RuntimeDiscovery.ListenerPid(EnginePort) != 0 || RuntimeDiscovery.ListenerPid(RelayPort) != 0)
                    throw new InvalidOperationException("An active process is already using an Inkling port.");
                StateFiles.Publish("runtime.json", Wire.Map("state", "starting", "started", started));
                StateFiles.Publish("telemetry.json", Wire.Map("requests", new object[0], "sessions", new object[0]));
                try
                {
                    if (File.Exists(EngineLog))
                        File.Copy(EngineLog, Path.Combine(Program.State, "engine.previous.log"), true);
                }
                catch (IOException) { Log("Could not preserve the previous engine log."); }
                catch (UnauthorizedAccessException) { Log("Could not preserve the previous engine log."); }
                job = CreateJob();
                using (var log = new StreamWriter(new FileStream(EngineLog, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true })
                using (var relay = new InferenceRelay())
                {
                    try
                    {
                        child = LaunchEngine(job, start, log);
                        var startup = Stopwatch.StartNew();
                        Stopwatch awaitingKernelLog = null;
                        int activePid = 0;
                        while (!stop.WaitOne(450))
                        {
                            if (child.HasExited) throw new InvalidOperationException("Inkling exited. Open Logs for details.");
                            if (activePid == 0)
                            {
                                if (Wire.Text(Wire.GetHttp("http://127.0.0.1:" + EnginePort + "/health", 450), "status") == "ok")
                                {
                                    if (stop.WaitOne(0)) break;
                                    int pid = RuntimeDiscovery.ListenerPid(EnginePort);
                                    string loaded = KernelVersions.Loaded(EngineLog, start.WorkingDirectory, started);
                                    if (expectedKernel != null && loaded == null)
                                    {
                                        if (awaitingKernelLog == null) awaitingKernelLog = Stopwatch.StartNew();
                                        if (awaitingKernelLog.ElapsedMilliseconds < 3000) continue;
                                    }
                                    if (expectedKernel != null && loaded != expectedKernel)
                                        throw new InvalidOperationException("The engine did not confirm the selected kernel. Open Logs for details.");
                                    if (pid != 0 && StateFiles.Publish("runtime.json", Wire.Map("state", "running", "started", started, "pid", pid, "kernel_sha256", loaded)))
                                    {
                                        activePid = pid;
                                        Log("Inkling ready. PID " + pid + ", startup " + startup.ElapsedMilliseconds + " ms.");
                                        relay.SetReady();
                                    }
                                }
                                if (activePid == 0 && startup.ElapsedMilliseconds > StartupTimeoutMs)
                                    throw new InvalidOperationException("Inkling took more than 90 seconds to start. Open Logs for details.");
                            }
                            relay.Publish();
                        }
                        Log("Stop requested.");
                    }
                    finally
                    {
                        relay.Dispose();
                        RuntimeDiscovery.CloseHandle(job);
                        job = IntPtr.Zero;
                        if (child != null)
                        {
                            if (child.WaitForExit(5000)) child.WaitForExit();
                            child.Dispose();
                        }
                    }
                }
            }
            catch (InvalidOperationException reason) { error = reason.Message; }
            catch (InvalidDataException reason) { error = reason.Message; }
            catch (Win32Exception reason) { error = reason.Message; }
            catch (IOException reason) { error = reason.Message; }
            catch (UnauthorizedAccessException reason) { error = reason.Message; }
            finally
            {
                if (job != IntPtr.Zero) RuntimeDiscovery.CloseHandle(job);
                Log(error == null ? "Inkling stopped." : "Inkling error: " + error);
                StateFiles.Publish("runtime.json", Wire.Map("state", error == null ? "off" : "error", "error", error));
            }
        }
    }
}
