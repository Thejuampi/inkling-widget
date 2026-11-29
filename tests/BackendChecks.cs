using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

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
        Expect(view, "flow", "input");
        Expect(Wire.Child(view, "context"), "heading", "Last context");
        Expect(Wire.Child(view, "context"), "used", 1152.0);
        telemetry["requests"] = new[] { Request(2, "decode", 2500, live: 72, chunks: 20) };
        view = widget.Project();
        Expect(view, "flow", "output");
        Expect(Wire.Child(view, "context"), "used", 2520.0);
        Expect(Wire.Child(view, "context"), "total", 4608.0);
        Expect(Wire.Child(view, "rates"), "input", 4200.0);
        Expect(Wire.Child(view, "rates"), "output", 72.0);
        Expect(Wire.Child(view, "rates"), "approximate", true);
        telemetry["requests"] = new[] { Request(2, "decode", 2500, chunks: 20), Request(3, "prefill") };
        widget.Compaction = Tuple.Create(true, (int?)null);
        view = widget.Project();
        Expect(view, "flow", "both");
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
        telemetry["sessions"] = new[] { Wire.Map("id", "fixture", "profile", "Inkling · 128K", "count", 1, "prompt", 192183) };
        Json entry = Wire.Rows(Wire.Child(widget.Project(), "details"), "sessions").Single();
        Expect(entry, "label", "fixture · 128K · 1 request · 192,183 tokens");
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

    private static void Main(string[] args)
    {
        if (args.Length != 1) throw new ArgumentException("Pass an isolated test directory.");
        AdapterChecks();
        ProjectionChecks();
        CopilotChecks(args[0]);
        RelayChecks();
        Console.WriteLine("Native backend checks passed.");
    }
}
