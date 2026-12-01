using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Threading;
using System.Threading.Tasks;

using Json = System.Collections.Generic.Dictionary<string, object>;

internal sealed class StateFiles
{
    private readonly Dictionary<string, Tuple<DateTime, Json>> cache = new Dictionary<string, Tuple<DateTime, Json>>();

    internal Json Read(string name)
    {
        string path = Path.Combine(Program.State, name);
        try
        {
            DateTime modified = File.GetLastWriteTimeUtc(path);
            Tuple<DateTime, Json> saved;
            if (cache.TryGetValue(name, out saved) && saved.Item1 == modified) return saved.Item2;
            string text;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream)) text = reader.ReadToEnd();
            Json contents = Wire.ParseObject(text);
            cache[name] = Tuple.Create(modified, contents);
            return contents;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    internal static bool Publish(string name, Json value)
    {
        string path = Path.Combine(Program.State, name);
        string pending = path + ".tmp";
        try
        {
            File.WriteAllText(pending, Wire.Serializer().Serialize(value));
            if (File.Exists(path)) File.Replace(pending, path, null);
            else File.Move(pending, path);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}

internal sealed class WidgetBackend
{
    private static readonly string[] ActivityFields = { "activity", "tone", "input_phase", "output_active", "input_hint" };
    private static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private readonly RuntimeInventory inventory = new RuntimeInventory();
    private readonly KernelVersions kernels = new KernelVersions();
    private string kernelError;
    private readonly Func<string, Json> readState;
    private readonly Func<bool> isManaged;
    private readonly CopilotActivity copilot = new CopilotActivity();
    private readonly Dictionary<string, Dictionary<string, Json>> history = new Dictionary<string, Dictionary<string, Json>>();
    private readonly Dictionary<int, long?> memory = new Dictionary<int, long?>();
    private LoadedModel[] models = new LoadedModel[0];
    private string selected, transition, commandError;
    private bool external, details;
    private double transitionUntil, memoryAfter;
    internal Tuple<bool, int?> Compaction { get; set; }

    internal WidgetBackend(Func<string, Json> readState = null, Func<bool> isManaged = null)
    {
        this.readState = readState ?? new StateFiles().Read;
        this.isManaged = isManaged ?? InklingSupervisor.IsManaged;
        Compaction = Tuple.Create(false, (int?)null);
    }

    internal static double Timestamp() { return (DateTime.UtcNow - Epoch).TotalSeconds; }
    private static double Tick() { return (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency; }

    private LoadedModel Selected { get { return models.FirstOrDefault(model => model.Key == selected); } }

    internal void UpdateInventory(Tuple<LoadedModel[], bool> result)
    {
        models = result.Item1;
        external = result.Item2;
        if (Selected == null)
        {
            LoadedModel first = models.FirstOrDefault(model => model.Monitored) ?? models.FirstOrDefault();
            selected = first == null ? null : first.Key;
            memoryAfter = 0;
            Compaction = Tuple.Create(false, (int?)null);
        }
        foreach (int pid in memory.Keys.Where(pid => !models.Any(model => model.Server.Pid == pid)).ToArray())
            memory.Remove(pid);
        foreach (string key in history.Keys.Where(key => !models.Any(model => model.Key == key)).ToArray())
            history.Remove(key);
    }

    private Tuple<LoadedModel[], bool> Discover() { return Tuple.Create(inventory.Scan(), InklingSupervisor.ControlledExternal()); }

    private string ControlState(out string action)
    {
        bool managed = isManaged();
        string persisted = Wire.Text(readState("runtime.json"), "state");
        if ((transition == "starting" && (persisted == "running" && managed || persisted == "error" && !managed)) ||
            (transition == "stopping" && !(managed || external)) || Tick() >= transitionUntil)
            transition = null;
        action = null;
        if (transition == "stopping") return transition;
        if (managed || external)
        {
            action = "Stop";
            return managed ? (persisted == "running" ? "running" : "starting") : "external";
        }
        if (transition == "starting") return transition;
        action = "Start";
        return persisted == "error" ? "error" : "off";
    }

    internal void Command(Json command)
    {
        string action = Wire.Text(command, "action");
        if (action == "select")
        {
            string key = Wire.Text(command, "key");
            if (key != selected && models.Any(model => model.Key == key))
            {
                selected = key;
                memoryAfter = 0;
            }
        }
        else if (action == "details" && Wire.Get(command, "open") is bool)
        {
            details = (bool)command["open"];
            memoryAfter = 0;
        }
        else if (action == "kernel_select" || action == "kernel_import")
        {
            kernelError = null;
            try
            {
                if (action == "kernel_import") kernels.Import(Wire.Text(command, "file"));
                else kernels.Select(Wire.Text(command, "key"), Wire.Text(command, "file"));
            }
            catch (Exception error) { if (!IsKernelError(error)) throw; kernelError = error.Message; }
        }
        else if (action == "power")
        {
            string intent;
            ControlState(out intent);
            commandError = null;
            try
            {
                if (intent == "Start")
                {
                    InklingSupervisor.Start();
                    transition = "starting";
                    transitionUntil = Tick() + 8;
                }
                else if (intent == "Stop")
                {
                    InklingSupervisor.Stop();
                    transition = "stopping";
                    transitionUntil = Tick() + 12;
                }
            }
            catch (InvalidOperationException error) { transition = null; commandError = error.Message; }
            catch (System.ComponentModel.Win32Exception error) { transition = null; commandError = error.Message; }
        }
    }

    private static bool IsKernelError(Exception error)
    {
        return error is IOException || error is InvalidDataException || error is UnauthorizedAccessException ||
            error is ArgumentException || error is InvalidOperationException || error is NotSupportedException;
    }

    private Json KernelView(string status)
    {
        if (!details) return null;
        try { return kernels.View(readState("runtime.json"), status == "running"); }
        catch (Exception error) { if (!IsKernelError(error)) throw; kernelError = error.Message; return null; }
    }

    private static Json Retain(Dictionary<string, Json> measurements, string key, Json[] requests, Func<Json, bool> available)
    {
        Json previous;
        measurements.TryGetValue(key, out previous);
        Json sample = requests.LastOrDefault(available);
        if (sample != null && (previous == null || Wire.Number(sample, "started") >= Wire.Number(previous, "started")))
            measurements[key] = previous = sample;
        return previous;
    }

    private static Json SessionView(Json session)
    {
        string profile = Wire.Text(session, "profile") ?? "";
        int index = profile.LastIndexOf(" · ", StringComparison.Ordinal);
        if (index >= 0) profile = profile.Substring(index + 3);
        long count = Wire.Integer(session, "count") ?? 0;
        double? prompt = Wire.Number(session, "prompt");
        string client = Wire.Text(session, "client");
        string label = (String.IsNullOrEmpty(client) ? "" : client + " · ") +
            Wire.Text(session, "id") + " · " + profile + " · " + count +
            (count == 1 ? " request · " : " requests · ") +
            (prompt.HasValue ? prompt.Value.ToString("N0", CultureInfo.InvariantCulture) : "—") + " tokens";
        double? updated = Wire.Number(session, "updated");
        if (!updated.HasValue) return Wire.Map("label", label, "time", "—", "hint", "Last request time unavailable");
        DateTime at = Epoch.AddSeconds(updated.Value).ToLocalTime();
        return Wire.Map("label", label, "time", at.ToString("MMM dd HH:mm", CultureInfo.InvariantCulture),
            "hint", "Last observed request · " + at.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " (local time)");
    }

    internal Json Project()
    {
        string action;
        string status = ControlState(out action);
        LoadedModel model = Selected;
        bool observed = model != null && model.Monitored && status == "running";
        Json telemetry = observed ? readState("telemetry.json") : null;
        Json[] requests = Wire.Rows(telemetry, "requests").ToArray();
        Json[] active = requests.Where(row => Wire.Text(row, "phase") != "done").ToArray();
        Json loading = active.LastOrDefault(row => Wire.Text(row, "phase") == "prefill" &&
            Wire.Number(row, "prefill_loaded").HasValue);
        Json running = loading ?? active.LastOrDefault(row => Wire.Text(row, "phase") == "decode") ?? active.LastOrDefault();
        Dictionary<string, Json> measurements = new Dictionary<string, Json>();
        if (observed && !history.TryGetValue(model.Key, out measurements))
            history[model.Key] = measurements = new Dictionary<string, Json>();
        Json context = Retain(measurements, "context", requests, row => Wire.Number(row, "prompt").HasValue);
        if (Wire.Number(running, "prompt").HasValue) context = running;
        Json input = Retain(measurements, "input", requests, row => Wire.Number(row, "prefill_rate").HasValue);
        Json output = Retain(measurements, "output", requests, row => Wire.Number(row, "decode_rate").HasValue ||
            Wire.Number(row, "live_rate").HasValue);
        Json latest = context ?? running;
        double? exact = Wire.Number(output, "decode_rate");
        double? estimated = Wire.Number(output, "live_rate");
        string inputPhase = null, hint = "Input idle", activity, tone;
        bool outputActive = false;
        if (commandError != null || status == "error")
        {
            activity = commandError ?? Wire.Text(readState("runtime.json"), "error") ?? "Could not start Inkling";
            tone = "error";
        }
        else if (status == "starting" || status == "stopping")
        {
            activity = status == "starting" ? "Starting Inkling…" : "Stopping Inkling…";
            tone = "pending";
        }
        else if (observed)
        {
            bool incoming = active.Any(row => Wire.Text(row, "phase") != "decode");
            outputActive = active.Any(row => Wire.Text(row, "phase") == "decode");
            bool openCodeActive = Wire.Text(running, "client") == InferenceRelay.OpenCode;
            if (!openCodeActive && Compaction.Item1)
            {
                inputPhase = "compacting";
                hint = "Compacting context";
            }
            else if (incoming)
            {
                inputPhase = outputActive && loading == null ? "queued" : "prefill";
                hint = inputPhase == "queued" ? "Input queued" : "Loading context";
            }
            else if (Wire.Text(running ?? requests.LastOrDefault(), "client") != InferenceRelay.OpenCode &&
                Compaction.Item2.HasValue)
            {
                int seconds = Compaction.Item2.Value;
                hint = "Last compaction · " + (seconds < 60 ? seconds + " s" :
                    (seconds / 60) + " min " + (seconds % 60).ToString("00") + " s");
            }
            activity = inputPhase != null ? hint : outputActive ? "Generating" : "Idle";
            tone = "ready";
        }
        else
        {
            activity = model == null ? "No models loaded" : "No client telemetry";
            tone = "muted";
        }
        double? inputLimit = Wire.Number(latest, "input_limit"), outputLimit = Wire.Number(latest, "output_limit");
        double? capacity = (inputLimit + outputLimit) ?? (model != null ? (double?)model.Context : null);
        double? prompt = Wire.Number(latest, "prompt"), exactOutput = Wire.Number(latest, "output");
        double generated = exactOutput ?? Wire.Number(latest, "chunks") ?? 0;
        double entry = inputLimit ?? capacity ?? 0, used = Math.Min(entry, prompt ?? 0);
        double width = capacity.GetValueOrDefault() > 0 ? capacity.Value : 1;
        long? memoryBytes = null;
        if (model != null) memory.TryGetValue(model.Server.Pid, out memoryBytes);
        long? vram = model == null ? null : model.Vram ?? memoryBytes;
        Json[] sessions = details ? Wire.Rows(telemetry, "sessions").ToArray() : new Json[0];
        bool lastContext = context != null && Wire.Get(context, "started") != null &&
            !Object.Equals(Wire.Get(context, "started"), Wire.Get(running, "started"));
        bool loadingContext = inputPhase == "prefill" && !lastContext;
        double? loaded = loadingContext ? Wire.Number(loading, "prefill_loaded") : null;
        double? inputRate = (loadingContext ? Wire.Number(loading, "prefill_rate_live") : null) ??
            Wire.Number(input, "prefill_rate");
        string contextHeading = status == "starting" ? "Starting model" : lastContext ? "Last context" :
            inputPhase == "prefill" ? "Loading context" : "Context";
        return Wire.Map("activity", activity, "tone", tone, "input_phase", inputPhase, "output_active", outputActive, "input_hint", hint,
            "power", Wire.Map("label", action ?? (status == "stopping" ? "Stopping…" : "Starting…"),
                "enabled", action != null, "accent", action == "Start",
                "hint", action != null && tone != "error" ? action + " Inkling 2 Mini" : activity),
            "models", models.Select(item => Wire.Map("key", item.Key, "label", item.Name, "source", item.Server.Runtime)).ToArray(),
            "selected", selected,
            "context", Wire.Map("heading", contextHeading,
                "used", loaded ?? (prompt + generated), "total", capacity, "approximate", !loaded.HasValue && !exactOutput.HasValue && generated > 0,
                "input_limit", inputLimit, "output_limit", outputLimit, "bar_used", used / width,
                "bar_boundary", entry / width, "bar_generated", Math.Min(outputLimit ?? 0, generated) / width,
                "bar_alert", entry > 0 && used / entry >= 0.9, "bar_loading", loadingContext,
                "bar_loaded", loaded.HasValue ? (double?)Math.Min(used, loaded.Value) / width : null),
            "rates", Wire.Map("input", inputRate, "output", exact ?? estimated,
                "approximate", !exact.HasValue && estimated.HasValue),
            "kernel", KernelView(status), "kernel_error", kernelError,
            "details", Wire.Map("runtime", model == null ? "—" : model.Server.Runtime,
                "pid", model == null ? (int?)null : model.Server.Pid, "vram", vram / 1073741824.0,
                "sessions_title", sessions.Length == 0 ? "Sessions" : "Sessions · " + sessions.Length,
                "empty", model != null && !observed ? "No sessions observed for this model." :
                    "Use the model in Copilot or OpenCode to see sessions here.",
                "sessions", sessions.Take(3).Select(SessionView).ToArray()));
    }

    private static long? ProcessVram(int pid)
    {
        try
        {
            using (var searcher = new ManagementObjectSearcher("SELECT DedicatedUsage FROM " +
                "Win32_PerfFormattedData_GPUPerformanceCounters_GPUProcessMemory WHERE Name LIKE 'pid_" + pid + "_%'"))
            using (var results = searcher.Get())
            {
                var values = results.Cast<ManagementBaseObject>().Select(row => Convert.ToInt64(row["DedicatedUsage"])).ToArray();
                return values.Length == 0 ? (long?)null : values.Sum();
            }
        }
        catch (ManagementException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (System.Runtime.InteropServices.COMException) { return null; }
    }

    internal void Run(bool once)
    {
        Directory.CreateDirectory(Program.State);
        var serializer = Wire.Serializer();
        if (once)
        {
            UpdateInventory(Discover());
            details = true;
            if (models.Any(model => model.Monitored)) Compaction = copilot.Scan();
            Console.WriteLine(serializer.Serialize(Project()));
            return;
        }
        using (var commands = new BlockingCollection<Json>())
        {
            var reader = new Thread(() => {
                try
                {
                    string line;
                    while ((line = Console.ReadLine()) != null)
                    {
                        Json command = Wire.ParseObject(line);
                        if (command != null) commands.Add(command);
                    }
                }
                catch (IOException) { }
                finally { commands.CompleteAdding(); }
            }) { IsBackground = true };
            reader.Start();
            Task<Tuple<LoadedModel[], bool>> scan = null;
            Task<Tuple<bool, int?>> copilotScan = null;
            Task<long?> memoryScan = null;
            int memoryPid = 0;
            double inventoryAfter = 0, copilotAfter = 0;
            var previous = new Dictionary<string, string>();
            while (true)
            {
                Json command;
                if (commands.TryTake(out command, previous.Count == 0 ? 0 : 360)) Command(command);
                else if (commands.IsCompleted) return;
                double now = Tick();
                if (scan != null && scan.IsCompleted)
                {
                    if (!scan.IsFaulted) UpdateInventory(scan.Result);
                    else Debug.WriteLine(scan.Exception);
                    scan = null;
                }
                if (scan == null && now >= inventoryAfter)
                {
                    inventoryAfter = now + 2;
                    scan = Task.Run(() => Discover());
                }
                LoadedModel model = Selected;
                if (copilotScan != null && copilotScan.IsCompleted)
                {
                    if (!copilotScan.IsFaulted) Compaction = copilotScan.Result;
                    else Debug.WriteLine(copilotScan.Exception);
                    copilotScan = null;
                }
                if (model != null && model.Monitored && copilotScan == null && now >= copilotAfter)
                {
                    copilotAfter = now + 0.8;
                    copilotScan = Task.Run(() => copilot.Scan());
                }
                if (memoryScan != null && memoryScan.IsCompleted)
                {
                    if (!memoryScan.IsFaulted && models.Any(item => item.Server.Pid == memoryPid))
                        memory[memoryPid] = memoryScan.Result;
                    else Debug.WriteLine(memoryScan.Exception);
                    memoryScan = null;
                }
                if (details && model != null && !model.Vram.HasValue && memoryScan == null && now >= memoryAfter)
                {
                    memoryAfter = now + 4;
                    memoryPid = model.Server.Pid;
                    int pid = memoryPid;
                    memoryScan = Task.Run(() => ProcessVram(pid));
                }
                Json view = Project();
                var changed = new Json();
                foreach (var pair in view)
                {
                    string serialized = serializer.Serialize(pair.Value), original;
                    if (!previous.TryGetValue(pair.Key, out original) || serialized != original) changed[pair.Key] = pair.Value;
                    previous[pair.Key] = serialized;
                }
                if (changed.Count == 0) continue;
                if (changed.ContainsKey("models") || changed.ContainsKey("selected"))
                {
                    changed["models"] = view["models"];
                    changed["selected"] = view["selected"];
                }
                if (ActivityFields.Any(changed.ContainsKey))
                    foreach (string key in ActivityFields) changed[key] = view[key];
                Console.WriteLine(serializer.Serialize(changed));
                Console.Out.Flush();
            }
        }
    }
}
