using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Json = System.Collections.Generic.Dictionary<string, object>;

internal static class BackendChecks
{
    private static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
    }

    private static void Expect(Json json, string key, object value)
    {
        Check(Object.Equals(Wire.Get(json, key), value), "Unexpected " + key);
    }

    private static void AdapterChecks()
    {
        var server = new RuntimeServer { Pid = 1, Port = 10000, Runtime = "llama.cpp" };
        var llama = new RuntimeClient(server, route => Wire.ParseObject(
            "{\"data\":[{\"id\":\"resident\",\"status\":{\"value\":\"loaded\"},\"memory\":{\"effective\":{\"n_ctx\":2048}}}," +
            "{\"id\":\"downloaded\",\"status\":{\"value\":\"unloaded\"}}]}"));
        LoadedModel[] models = llama.Loaded().ToArray();
        Check(llama.Router && models.Length == 1 && models[0].Name == "resident" && models[0].Context == 2048,
            "The llama.cpp router must show only loaded models.");
        var lm = new RuntimeClient(new RuntimeServer { Pid = 1, Port = 10000, Runtime = "LM Studio" }, route => Wire.ParseObject(
            "{\"models\":[{\"key\":\"one\",\"loaded_instances\":[{\"id\":\"a\"},{\"id\":\"b\"}]},{\"key\":\"unused\",\"loaded_instances\":[]}]}"));
        Check(lm.Loaded().Select(model => model.Key).Distinct().Count() == 2, "LM Studio instances must have distinct keys.");
        var ollama = new RuntimeClient(new RuntimeServer { Pid = 1, Port = 10000, Runtime = "Ollama" }, route => Wire.ParseObject(
            "{\"models\":[{\"name\":\"resident\",\"context_length\":8192,\"size_vram\":3221225472}]}"));
        LoadedModel resident = ollama.Loaded().Single();
        Check(resident.Context == 8192 && resident.Vram == 3221225472L, "Ollama must supply context and VRAM.");
    }

    private static Json Request(int started, string phase, double? prompt = null, double? input = null,
        double? exact = null, double? live = null, int chunks = 0)
    {
        return Wire.Map("phase", phase, "started", started, "prompt", prompt, "input_limit", 4096,
            "output_limit", 512, "prefill_rate", input, "decode_rate", exact, "live_rate", live, "chunks", chunks);
    }

    private static void ProjectionChecks()
    {
        Json runtime = Wire.Map("state", "running");
        Json telemetry = Wire.Map("requests", new Json[0], "sessions", new Json[0]);
        var widget = new WidgetBackend(name => name == "runtime.json" ? runtime : telemetry, () => true);
        var model = new LoadedModel {
            Key = "one", Name = "Inkling 2 Mini", Monitored = true, Context = 8192,
            Server = new RuntimeServer { Pid = 1, Port = 8090, Runtime = "RDNA4" }
        };
        var other = new LoadedModel {
            Key = "two", Name = "Second model", Context = 1024,
            Server = new RuntimeServer { Pid = 2, Port = 10000, Runtime = "llama.cpp" }
        };
        widget.UpdateInventory(Tuple.Create(new[] { model, other }, false));
        Json finished = Request(1, "done", 1024, 4200, 110);
        finished["output"] = 128;
        telemetry["requests"] = new[] { finished };
        Json view = widget.Project();
        Expect(Wire.Child(view, "context"), "used", 1152.0);
        telemetry["requests"] = new[] { finished, Request(2, "prefill") };
        view = widget.Project();
        Expect(view, "input_phase", "prefill");
        Expect(view, "input_hint", "Loading context");
        Expect(view, "output_active", false);
        Expect(Wire.Child(view, "context"), "heading", "Last context");
        Expect(Wire.Child(view, "context"), "used", 1152.0);
        telemetry["requests"] = new[] { Request(2, "decode", 2500, live: 72, chunks: 20) };
        view = widget.Project();
        Expect(view, "input_phase", null);
        Expect(view, "output_active", true);
        Expect(Wire.Child(view, "context"), "used", 2520.0);
        Expect(Wire.Child(view, "context"), "total", 4608.0);
        Expect(Wire.Child(view, "rates"), "input", 4200.0);
        Expect(Wire.Child(view, "rates"), "output", 72.0);
        Expect(Wire.Child(view, "rates"), "approximate", true);
        telemetry["requests"] = new[] { Request(2, "decode", 2500, chunks: 20), Request(3, "prefill") };
        view = widget.Project();
        Expect(view, "input_phase", "queued");
        Expect(view, "input_hint", "Input queued");
        Expect(view, "output_active", true);
        widget.Compaction = Tuple.Create(true, (int?)null);
        view = widget.Project();
        Expect(view, "input_phase", "compacting");
        Expect(view, "output_active", true);
        Expect(view, "input_hint", "Compacting context");
        Expect(Wire.Child(view, "rates"), "output", 72.0);
        telemetry["requests"] = new[] { Request(2, "done", 2500, 0, 83) };
        widget.Compaction = Tuple.Create(false, (int?)191);
        view = widget.Project();
        Expect(view, "input_hint", "Last compaction · 3 min 11 s");
        Expect(Wire.Child(view, "rates"), "input", 0.0);
        Expect(Wire.Child(view, "rates"), "output", 83.0);
        Expect(Wire.Child(view, "rates"), "approximate", false);
        widget.Command(Wire.Map("action", "details", "open", true));
        telemetry["sessions"] = new[] { Wire.Map("id", "fixture", "profile", "Inkling · 128K", "count", 1, "prompt", 192183,
            "client", InferenceRelay.OpenCode) };
        Json entry = Wire.Rows(Wire.Child(widget.Project(), "details"), "sessions").Single();
        Expect(entry, "label", "OpenCode · fixture · 128K · 1 request · 192,183 tokens");
        Json openCode = Request(3, "prefill", 3600);
        openCode["client"] = InferenceRelay.OpenCode;
        telemetry["requests"] = new[] { openCode };
        widget.Compaction = Tuple.Create(true, (int?)191);
        view = widget.Project();
        Expect(view, "input_phase", "prefill");
        Expect(view, "input_hint", "Loading context");
        Expect(view, "output_active", false);
        Expect(Wire.Child(view, "context"), "used", 3600.0);
        Expect(Wire.Child(view, "context"), "heading", "Loading context");
        Expect(Wire.Child(view, "context"), "bar_loaded", null);

        openCode["prefill_loaded"] = 1800;
        openCode["prefill_rate_live"] = 2600;
        Json later = Request(4, "prefill", 250);
        later["client"] = InferenceRelay.OpenCode;
        telemetry["requests"] = new[] { openCode, later };
        view = widget.Project();
        Expect(view, "input_phase", "prefill");
        Expect(Wire.Child(view, "context"), "used", 1800.0);
        Expect(Wire.Child(view, "context"), "bar_loading", true);
        Expect(Wire.Child(view, "context"), "bar_loaded", 1800.0 / 4608.0);
        Expect(Wire.Child(view, "rates"), "input", 2600.0);
        openCode["prefill_loaded"] = 2200;
        openCode["prefill_rate_live"] = 2750;
        view = widget.Project();
        Expect(Wire.Child(view, "context"), "used", 2200.0);
        Expect(Wire.Child(view, "rates"), "input", 2750.0);
        openCode["phase"] = "decode";
        view = widget.Project();
        Expect(view, "input_phase", "queued");
        Expect(Wire.Child(view, "context"), "bar_loading", false);
        Expect(Wire.Child(view, "context"), "bar_loaded", null);
        Expect(Wire.Child(view, "rates"), "input", 0.0);

        runtime["state"] = "starting";
        view = widget.Project();
        Expect(Wire.Child(view, "context"), "heading", "Starting model");
        Expect(Wire.Child(view, "context"), "used", null);
        runtime["state"] = "running";
        widget.Command(Wire.Map("action", "select", "key", "two"));
        view = widget.Project();
        Expect(Wire.Child(view, "rates"), "output", null);
        Expect(Wire.Child(view, "context"), "total", 1024.0);
    }

    private static void CopilotChecks(string workspace)
    {
        string folder = Directory.CreateDirectory(Path.Combine(workspace, "example")).FullName;
        string file = Path.Combine(folder, "events.jsonl");
        var watcher = new CopilotActivity(workspace);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Func<string, int, Json, string> line = (kind, seconds, data) => Wire.Serializer().Serialize(Wire.Map(
            "type", "session." + kind, "timestamp", now.AddSeconds(seconds).ToString("o", CultureInfo.InvariantCulture), "data", data));
        File.WriteAllLines(file, new[] {
            line("start", -30, Wire.Map("selectedModel", "Remote provider/inkling-2-mini")),
            line("compaction_start", -25, Wire.Map("compactionAttemptId", "remote", "model", "inkling-2-mini")),
            line("model_change", -21, Wire.Map("newModel", CopilotActivity.GroupName + "/inkling-2-mini-74k"))
        });
        File.AppendAllText(file, line("compaction_start", -20, Wire.Map("compactionAttemptId", "local", "model", "inkling-2-mini-74k")));
        Check(!watcher.Scan(now).Item1, "An incomplete log line must not activate compaction.");
        File.AppendAllText(file, Environment.NewLine);
        Check(watcher.Scan(now).Item1, "A complete local event must activate compaction.");
        File.AppendAllText(file, line("compaction_complete", -13, Wire.Map("compactionAttemptId", "local")) + Environment.NewLine);
        Tuple<bool, int?> observed = watcher.Scan(now);
        Check(!observed.Item1 && observed.Item2 == 7, "Only the completed local compaction should be measured.");
    }

    private static Json Tool(string name, Json properties, string[] required)
    {
        return Wire.Map("type", "function", "function", Wire.Map("name", name, "description", "A tool",
            "parameters", Wire.Map("properties", properties, "required", required)));
    }

    private static void RelayChecks()
    {
        string session;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
            { "x-opencode-session-id", "opencode-id" }, { "X-Session-Id", "common-id" }
        };
        Check(InferenceRelay.Identify(headers, out session) == InferenceRelay.OpenCode && session == "opencode-id",
            "Use OpenCode's native session header in preference to the compatibility header.");
        headers.Remove("x-opencode-session-id");
        headers["User-Agent"] = "opencode/1.19.4";
        Check(InferenceRelay.Identify(headers, out session) == InferenceRelay.OpenCode && session == "common-id",
            "OpenCode can send its session through the compatibility header.");
        headers.Remove("User-Agent");
        Check(InferenceRelay.Identify(headers, out session) == InferenceRelay.Copilot && session == "common-id",
            "Keep identifying existing Copilot requests.");
        var metrics = new RelayMetrics();
        RelayMetrics.Request openCode = metrics.Begin(new Json(), new Json(), InferenceRelay.OpenCode, session);
        RelayMetrics.Request copilot = metrics.Begin(new Json(), new Json(), InferenceRelay.Copilot, session);
        Check(!Object.Equals(openCode.Values["session"], copilot.Values["session"]),
            "A session identifier reused across clients must create two telemetry sessions.");
        Check(!metrics.ObservePrefill(openCode, ": ordinary comment"), "Other SSE comments must reach the client.");
        Check(metrics.ObservePrefill(openCode, ": inkling-prefill 0 186125 0 0"), "Consume the engine-only progress frame.");
        Check(metrics.ObservePrefill(openCode, ": inkling-prefill 60000 186125 0 800"), "Report restored context.");
        Expect(openCode.Values, "prefill_rate_live", null);
        Check(metrics.ObservePrefill(openCode, ": inkling-prefill 62000 186125 2000 1600"), "Consume measured work.");
        Expect(openCode.Values, "prefill_rate_live", 1250.0);
        Check(metrics.ObservePrefill(copilot, ": inkling-prefill 4000 7000"), "Track concurrent requests independently.");
        metrics.ObservePrefill(openCode, ": inkling-prefill 15000 186125");
        metrics.ObservePrefill(openCode, ": inkling-prefill 70000 186124");
        metrics.ObservePrefill(openCode, ": inkling-prefill 200000 186125");
        Expect(openCode.Values, "prefill_loaded", 62000L);
        Expect(openCode.Values, "prompt", 186125L);
        Expect(copilot.Values, "prefill_loaded", 4000L);
        Expect(copilot.Values, "prompt", 7000L);
        Json openCodeRequest = Wire.Map("stream", true, "stream_options", Wire.Map("custom_option", "keep"));
        InferenceRelay.RequestUsage(openCodeRequest);
        Expect(Wire.Child(openCodeRequest, "stream_options"), "include_usage", true);
        Expect(Wire.Child(openCodeRequest, "stream_options"), "custom_option", "keep");
        Json bufferedRequest = new Json();
        InferenceRelay.RequestUsage(bufferedRequest);
        Expect(bufferedRequest, "stream_options", null);

        Json questionSchema = Wire.Map("message", Wire.Map("type", "string"), "requestedSchema", Wire.Map("type", "object"));
        Json tasks = Wire.Map("name", Wire.Map("type", "string"), "description", Wire.Map("type", "string"),
            "prompt", Wire.Map("type", "string"), "agent_type", Wire.Map("type", "string", "enum", new[] { "code-review" }));
        var tools = new CopilotTools(Wire.Map("tools", new[] {
            Tool("ask_user", questionSchema, new[] { "message", "requestedSchema" }),
            Tool("task", tasks, new[] { "name", "description", "prompt", "agent_type" })
        }));
        string question = "{\"name\":\"ask_user\",\"args\":{\"message\":\"Continue?\",\"requestedSchema\":{\"properties\":{\"answer\":{\"enum\":[\"Yes\",\"No\"]}}}}}";
        Func<Json, string, string> frame = (delta, finish) => "data: " + Wire.Serializer().Serialize(Wire.Map(
            "choices", new[] { Wire.Map("index", 0, "delta", delta, "finish_reason", finish) }));
        string[] frames = tools.FormatStream(new[] {
            frame(Wire.Map("content", question.Substring(0, 14)), null), "",
            frame(Wire.Map("content", question.Substring(14)), null), "",
            frame(new Json(), "stop"), "", "data: [DONE]", ""
        }).ToArray();
        Check(frames.Any(item => item.Contains("\"name\":\"ask_user\"")) && frames.Any(item => item.Contains("\"finish_reason\":\"tool_calls\"")),
            "A split question envelope must produce a native tool call.");
        string ordinary = frame(Wire.Map("content", "Ordinary output."), null);
        Check(tools.FormatStream(new[] { ordinary, "", "data: [DONE]", "" }).First() == ordinary, "Ordinary output must stream unchanged.");
        Func<string, string, Json> task = (name, args) => Wire.Map("tool_calls", new[] {
            Wire.Map("index", 0, "function", Wire.Map("name", name, "arguments", args))
        });
        frames = tools.FormatStream(new[] {
            frame(task("task", "{\"agent_type\":\"code-review\","), null), "",
            frame(task(null, "\"prompt\":\"Example\",\"description\":\"Review\"}"), null), "",
            frame(new Json(), "tool_calls"), "", "data: [DONE]", ""
        }).ToArray();
        Check(frames.Any(item => item.Contains("task-")), "A streamed review task must include the required name.");
    }

    private static void OpenCodeProfileChecks(string path)
    {
        Json config = Wire.ParseObject(File.ReadAllText(path));
        string id = Wire.Text(config, "default_agent"), model = Wire.Text(config, "model");
        Check(id == "inkling-minimal" && model == "inkling-local/inkling-2-mini",
            "The native Desktop profile must select Inkling for new sessions.");
        Json agent = Wire.Child(Wire.Child(config, "agents"), id);
        Expect(agent, "mode", "primary");
        Expect(agent, "model", model);
        Check(!String.IsNullOrWhiteSpace(Wire.Text(agent, "system")), "The native agent needs its compact system prompt.");
        Json provider = Wire.Child(Wire.Child(config, "providers"), "inkling-local");
        Expect(Wire.Child(provider, "settings"), "baseURL", "http://127.0.0.1:" + InklingSupervisor.RelayPort + "/v1");
        Check((Wire.Text(Wire.Child(provider, "settings"), "apiKey") ?? "").StartsWith("{file:", StringComparison.Ordinal),
            "The native profile must refer to a local credential file.");
        Json inkling = Wire.Child(Wire.Child(provider, "models"), "inkling-2-mini");
        Json limits = Wire.Child(inkling, "limit");
        Check(Wire.Integer(limits, "input") + Wire.Integer(limits, "output") == Wire.Integer(limits, "context") &&
            Wire.Integer(limits, "output") == 24576, "The native profile must preserve the output reserve.");
        Json xhigh = Wire.Rows(inkling, "variants").Single(variant => Wire.Text(variant, "id") == "xhigh");
        Expect(Wire.Child(xhigh, "body"), "reasoning_effort", "xhigh");
        Check(Wire.Rows(agent, "permissions").Any(rule => Wire.Text(rule, "action") == "shell" &&
            Wire.Text(rule, "effect") == "ask"), "The native profile must ask before running a shell command.");
    }

    private static int RelayHealth(int port)
    {
        var request = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + "/health");
        request.Proxy = null;
        request.Timeout = 5000;
        try { using (var response = (HttpWebResponse)request.GetResponse()) return (int)response.StatusCode; }
        catch (WebException error)
        {
            var response = error.Response as HttpWebResponse;
            if (response == null) throw;
            using (response) return (int)response.StatusCode;
        }
    }

    private static string OpenCodeRequest(int port, string key)
    {
        using (var client = new WebClient { Proxy = null })
        {
            client.Headers[HttpRequestHeader.Authorization] = "Bearer " + key;
            client.Headers[HttpRequestHeader.ContentType] = "application/json";
            client.Headers["X-OpenCode-Session-Id"] = "same-session";
            return client.UploadString("http://127.0.0.1:" + port + "/v1/chat/completions",
                "{\"model\":\"inkling-2-mini\",\"messages\":[{\"role\":\"user\",\"content\":\"Reply briefly\"}]}");
        }
    }

    private static void WaitForRelayLog(string path, string entry, int count)
    {
        Check(SpinWait.SpinUntil(() => {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var log = new StreamReader(stream))
                return log.ReadToEnd().Split(new[] { entry }, StringSplitOptions.None).Length > count;
        }, 5000), "The relay did not log " + entry + ".");
    }

    private static void ReplyFromFakeEngine(TcpListener engine)
    {
        Check(SpinWait.SpinUntil(engine.Pending, 5000), "The restarted relay did not forward the waiting request.");
        using (TcpClient client = engine.AcceptTcpClient())
        using (NetworkStream stream = client.GetStream())
        using (var reader = new StreamReader(stream, Encoding.UTF8))
        {
            client.ReceiveTimeout = 5000;
            int length = 0;
            string line;
            while (!String.IsNullOrEmpty(line = reader.ReadLine()))
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    length = Int32.Parse(line.Substring("Content-Length:".Length), CultureInfo.InvariantCulture);
            Check(length > 0 && reader.ReadBlock(new char[length], 0, length) == length,
                "The waiting request body did not reach the engine.");
            const string body = "{\"model\":\"inkling-2-mini\",\"startup_check\":\"ok\"}";
            byte[] bytes = Encoding.UTF8.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                body.Length + "\r\nConnection: close\r\n\r\n" + body);
            stream.Write(bytes, 0, bytes.Length);
        }
    }

    private static void RelayRestartChecks(string workspace)
    {
        string key = "test-key-for-startup-restart-only";
        string logPath = Path.Combine(workspace, "supervisor.log");
        var engine = new TcpListener(IPAddress.Loopback, 0);
        engine.Start();
        try
        {
            int enginePort = ((IPEndPoint)engine.LocalEndpoint).Port;
            int port;
            using (var relay = new InferenceRelay(null, key, 0, enginePort))
            {
                port = relay.Port;
                relay.SetReady();
                Check(RelayHealth(port) == 200, "A ready engine must advertise a healthy relay.");
            }
            using (var relay = new InferenceRelay(null, key, port, enginePort))
            {
                Check(RelayHealth(port) == 503, "A restart must clear readiness before accepting inference.");
                Task<string> client = Task.Run(() => OpenCodeRequest(port, key));
                WaitForRelayLog(logPath, "OpenCode request waiting", 1);
                Check(!engine.Pending() && !client.IsCompleted, "The restarting relay must hold the request until the engine is ready.");
                relay.SetReady();
                ReplyFromFakeEngine(engine);
                Check(client.Wait(5000), "OpenCode did not receive the response after the restart.");
                Expect(Wire.ParseObject(client.Result), "startup_check", "ok");
                Check(RelayHealth(port) == 200, "The relay must report ready after the engine starts.");
            }
            using (var relay = new InferenceRelay(null, key, port, enginePort))
            {
                using (var cancelled = new TcpClient("127.0.0.1", port))
                {
                    const string body = "{\"model\":\"inkling-2-mini\",\"messages\":[]}";
                    byte[] data = Encoding.UTF8.GetBytes("POST /v1/chat/completions HTTP/1.1\r\nHost: 127.0.0.1:" +
                        port + "\r\nAuthorization: Bearer " + key + "\r\nX-OpenCode-Session-Id: cancelled" +
                        "\r\nContent-Length: " + body.Length + "\r\n\r\n" + body);
                    cancelled.GetStream().Write(data, 0, data.Length);
                    WaitForRelayLog(logPath, "OpenCode request waiting", 2);
                }
                WaitForRelayLog(logPath, "OpenCode disconnected while waiting", 1);
                Check(!engine.Pending(), "A cancelled client must not reach the model.");
                Task<bool> client = Task.Run(() => {
                    try { OpenCodeRequest(port, key); return false; }
                    catch (WebException) { return true; }
                });
                WaitForRelayLog(logPath, "OpenCode request waiting", 3);
                relay.Dispose();
                Check(client.Wait(5000) && client.Result && !engine.Pending(),
                    "Stopping during startup must release waiting callers without forwarding their requests.");
            }
        }
        finally { engine.Stop(); }
    }

    private static void PromptCacheChecks(string directory)
    {
        var start = new ProcessStartInfo();
        start.EnvironmentVariables.Clear();
        InklingSupervisor.ConfigurePromptCache(start, null);
        Check(start.EnvironmentVariables.Count == 0, "Cache configuration must be opt-in.");
        start.EnvironmentVariables["IE_DISK_QUEUE_GB"] = "0.25";
        InklingSupervisor.ConfigurePromptCache(start, directory);
        Check(start.EnvironmentVariables["IE_DISK_CACHE"] == directory &&
            start.EnvironmentVariables["IE_DISK_RAM_GB"] == "0" && start.EnvironmentVariables["IE_DISK_CACHE_GB"] == "8" &&
            start.EnvironmentVariables["IE_DISK_PINNED_GB"] == "0.125" && start.EnvironmentVariables["IE_DISK_QUEUE_GB"] == "0.25",
            "Managed cache defaults must honor explicit engine settings.");
        InklingSupervisor.ConfigurePromptCache(start, directory + "-other");
        Check(start.EnvironmentVariables["IE_DISK_CACHE"] == directory, "Preserve an existing engine cache path.");
    }

    private static void KernelChecks(string directory)
    {
        string catalogDir = Directory.CreateDirectory(Path.Combine(directory, "workbench", "rdna4")).FullName;
        string cache = Directory.CreateDirectory(Path.Combine(directory, "workbench", "work", "kernel-cache")).FullName;
        string file = Path.Combine(catalogDir, "kernel-versions.json");
        string engine = Environment.GetEnvironmentVariable("INKLING_WIDGET_ENGINE");
        string args = Environment.GetEnvironmentVariable("INKLING_WIDGET_ENGINE_ARGUMENTS");
        string env = Environment.GetEnvironmentVariable("IE_INKLING_KERNELS");
        try
        {
            Environment.SetEnvironmentVariable("INKLING_WIDGET_ENGINE", Path.Combine(directory, "ie-serve.exe"));
            Environment.SetEnvironmentVariable("INKLING_WIDGET_ENGINE_ARGUMENTS", "[\"--hsaco\",\"ie_kernels.hsaco\"]");
            Environment.SetEnvironmentVariable("IE_INKLING_KERNELS", null);
            var rows = new Json();
            var digests = new List<string>();
            foreach (string name in new[] { "stable", "candidate" })
            {
                byte[] bytes = Encoding.ASCII.GetBytes(name);
                string digest;
                using (var sha = System.Security.Cryptography.SHA256.Create())
                    digest = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
                digests.Add(digest);
                rows[name] = Wire.Map("sha256", digest);
                File.WriteAllBytes(Path.Combine(cache, digest + ".hsaco"), bytes);
                if (name == "stable") File.WriteAllBytes(KernelVersions.DefaultModule(), bytes);
            }
            File.WriteAllText(file, Wire.Serializer().Serialize(Wire.Map("target", "gfx1201", "versions", rows)));
            var kernels = new KernelVersions();
            kernels.Import(file);
            Json running = Wire.Map("started", 10L, "kernel_sha256", digests[0]);
            Expect(kernels.View(running, true), "selected", "stable");
            kernels.Select("candidate", null);
            Json view = new KernelVersions().View(running, true);
            Expect(view, "active", "stable");
            Expect(view, "selected", "candidate");
            var proc = new ProcessStartInfo();
            Check(new KernelVersions().Configure(proc) == digests[1], "Persist selected kernel across launches.");
            string module = proc.EnvironmentVariables["IE_INKLING_KERNELS"];
            Check(File.ReadAllText(module) == "candidate", "Pass selected bytes to the engine.");
            File.WriteAllText(module, "changed");
            try { kernels.Configure(proc); throw new Exception("Corrupt module accepted."); }
            catch (InvalidDataException) { }
            kernels.Select("stable", null);
            Check(new KernelVersions().Configure(proc) == digests[0], "Restore the exact previous kernel.");
            File.WriteAllText(Path.Combine(directory, "engine-test.log"), "gpu: loaded " +
                KernelVersions.DefaultModule() + " (mask 0xab) mask2 0xcd\n");
            Check(KernelVersions.Loaded(Path.Combine(directory, "engine-test.log"), directory,
                (long)(WidgetBackend.Timestamp() * 1000) + 1000) == digests[0], "Identify the module in the engine load log.");
            kernels.Select(null, null);
            Check(new KernelVersions().Configure(new ProcessStartInfo()) == null, "Restore the engine default.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("INKLING_WIDGET_ENGINE", engine);
            Environment.SetEnvironmentVariable("INKLING_WIDGET_ENGINE_ARGUMENTS", args);
            Environment.SetEnvironmentVariable("IE_INKLING_KERNELS", env);
        }
    }

    private static void Main(string[] args)
    {
        if (args.Length != 2) throw new ArgumentException("Pass an isolated test directory and the native OpenCode profile.");
        Environment.SetEnvironmentVariable("INKLING_WIDGET_STATE", args[0]);
        AdapterChecks();
        KernelChecks(args[0]);
        PromptCacheChecks(args[0]);
        ProjectionChecks();
        CopilotChecks(args[0]);
        RelayChecks();
        RelayRestartChecks(args[0]);
        OpenCodeProfileChecks(args[1]);
        Console.WriteLine("Native backend checks passed.");
    }
}
