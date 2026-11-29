using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using Json = System.Collections.Generic.Dictionary<string, object>;

internal sealed class CopilotTools
{
    private const int MaxQuestion = 8192, MaxToolStream = 128 * 1024;
    private const string QuestionPrefix = "{\"name\":\"ask_user\",\"args\":";
    private readonly bool questions, tasks;
    private static readonly string[] ReviewFields = { "name", "agent_type", "prompt", "description" };
    private static readonly Dictionary<string, string> Descriptions = new Dictionary<string, string> {
        { "view", "Read a file, line range, or directory." },
        { "glob", "Find workspace paths by pattern." },
        { "grep", "Search file contents with optional filters." },
        { "edit", "Replace an exact match in an existing file." },
        { "create", "Write the contents of a new file." },
        { "powershell", "Run a PowerShell command. Keep dependent setup and commands in one call. " +
            "Synchronous calls may return a shell ID if still running. Use read_powershell to read it and stop_powershell to stop it." },
        { "read_powershell", "Read output and status for the given shell ID." },
        { "write_powershell", "Send input to the given shell ID." },
        { "stop_powershell", "Stop the given shell ID." },
        { "skill", "Load a skill by its advertised name." },
        { "sql", "Query or update the session database." },
        { "ask_user", "Open a question dialog using the advertised schema." }
    };

    internal CopilotTools(Json request)
    {
        Json question = Wire.Child(Parameters(request, "ask_user"), "properties");
        questions = question != null && question.ContainsKey("message") && question.ContainsKey("requestedSchema");
        Json parameters = Parameters(request, "task"), props = Wire.Child(parameters, "properties");
        var required = Wire.Get(parameters, "required") as IList;
        Json name = Wire.Child(props, "name");
        var agents = Wire.Get(Wire.Child(props, "agent_type"), "enum") as IList;
        tasks = required != null && new HashSet<string>(required.OfType<string>()).SetEquals(ReviewFields)
            && ReviewFields.All(field => Wire.Text(Wire.Child(props, field), "type") == "string")
            && name.Keys.All(field => field == "type" || field == "description") && agents != null && agents.Contains("code-review");
        foreach (Json tool in Wire.Rows(request, "tools")) Compact(Wire.Child(tool, "function"));
    }

    private static Json Parameters(Json request, string tool)
    {
        object value = Wire.Get(request, "tool_choice");
        string choice = value == null ? "auto" : value as string ?? Wire.Text(Wire.Child(value as Json, "function"), "name");
        if ((choice != "auto" && choice != "required" && choice != tool) || (Wire.Integer(request, "n") ?? 1) != 1)
            return null;
        Json definition = Wire.Rows(request, "tools").Where(row => Wire.Text(row, "type") == "function")
            .Select(row => Wire.Child(row, "function")).FirstOrDefault(function => Wire.Text(function, "name") == tool);
        return Wire.Child(definition, "parameters");
    }

    private void Compact(Json function)
    {
        string name = Wire.Text(function, "name"), original = Wire.Text(function, "description"), shortened;
        if (name == null || original == null) return;
        if (Descriptions.TryGetValue(name, out shortened))
        {
            if (name == "skill" && tasks) shortened += " For code review without a matching skill, use the code-review task agent.";
            if (shortened.Length < original.Length) function["description"] = shortened;
        }
        Json parameters = Wire.Child(function, "parameters"), props = Wire.Child(parameters, "properties");
        if (name == "skill") Shorten(Wire.Child(props, "skill"), "Exact name of an installed skill.");
        if (name == "powershell")
        {
            Shorten(Wire.Child(props, "command"), "PowerShell command to run.");
            Shorten(Wire.Child(props, "description"), "Short user-facing description of the command.");
            Shorten(Wire.Child(props, "mode"), "Run synchronously or asynchronously.");
            Shorten(Wire.Child(props, "initial_wait"), "Initial wait in seconds for a synchronous command.");
            Shorten(Wire.Child(props, "detach"), "Detach an asynchronous, long-lived process when requested and approved.");
        }
        if (name == "task" && tasks)
        {
            function["description"] = "For code review without a matching skill, use agent_type=\"code-review\". " +
                "Include the required name in every task call.\n\n" + original;
            var ordered = Wire.Map("name", props["name"]);
            foreach (var pair in props) ordered[pair.Key] = pair.Value;
            parameters["properties"] = ordered;
        }
    }

    private static void Shorten(Json field, string description)
    {
        string original = Wire.Text(field, "description");
        if (original != null && description.Length < original.Length) field["description"] = description;
    }

    private static Json Question(string text)
    {
        if (text == null || text.Length > MaxQuestion) return null;
        text = text.Trim();
        if (!text.EndsWith("}", StringComparison.Ordinal)) return null;
        Json envelope = Wire.ParseObject(text) ?? Wire.ParseObject(text + "}");
        if (envelope == null || envelope.Count != 2 || Wire.Text(envelope, "name") != "ask_user") return null;
        Json args = Wire.Child(envelope, "args");
        if (args == null || args.Count != 2 || String.IsNullOrWhiteSpace(Wire.Text(args, "message"))) return null;
        Json fields = Wire.Child(Wire.Child(args, "requestedSchema"), "properties");
        if (fields == null || fields.Count != 1) return null;
        var choices = Wire.Get(fields.Values.First() as Json, "enum") as IList;
        if (choices == null || choices.Count == 0 || choices.Cast<object>().Any(value => String.IsNullOrWhiteSpace(value as string)))
            return null;
        return Wire.Map("id", "call_" + Guid.NewGuid().ToString("N"), "type", "function",
            "function", Wire.Map("name", "ask_user", "arguments", Wire.Serializer().Serialize(args)));
    }

    private static string ReviewName(string arguments)
    {
        Json fields = arguments == null ? null : Wire.ParseObject(arguments);
        if (fields == null || fields.ContainsKey("name") || Wire.Text(fields, "agent_type") != "code-review" ||
            String.IsNullOrWhiteSpace(Wire.Text(fields, "prompt")) || String.IsNullOrWhiteSpace(Wire.Text(fields, "description")))
            return null;
        return ",\"name\":\"task-" + Guid.NewGuid().ToString("N").Substring(0, 12) + "\"";
    }

    internal void FormatResponse(Json response)
    {
        Json[] choices = Wire.Rows(response, "choices").Take(2).ToArray();
        if (choices.Length != 1) return;
        Json choice = choices[0], message = Wire.Child(choice, "message");
        if (message == null) return;
        if (questions && Wire.Text(choice, "finish_reason") == "stop" && !Wire.Rows(message, "tool_calls").Any())
        {
            Json call = Question(Wire.Text(message, "content"));
            if (call != null)
            {
                message["content"] = null;
                message["tool_calls"] = new[] { call };
                choice["finish_reason"] = "tool_calls";
            }
        }
        if (tasks && Wire.Text(choice, "finish_reason") == "tool_calls")
            foreach (Json function in Wire.Rows(message, "tool_calls").Select(call => Wire.Child(call, "function")))
            {
                if (Wire.Text(function, "name") != "task") continue;
                string arguments = Wire.Text(function, "arguments"), suffix = ReviewName(arguments);
                if (suffix != null) function["arguments"] = arguments.Insert(arguments.LastIndexOf('}'), suffix);
            }
    }

    private static Json Frame(string line)
    {
        return line.StartsWith("data: {", StringComparison.Ordinal) ? Wire.ParseObject(line.Substring(6)) : null;
    }

    private static string Encode(Json item) { return "data: " + Wire.Serializer().Serialize(item); }

    private static IEnumerable<string> Questions(IEnumerable<string> source)
    {
        var held = new List<string>();
        var candidate = new StringBuilder();
        bool enabled = true;
        int bytes = 0;
        foreach (string line in source)
        {
            if (!enabled) { yield return line; continue; }
            Json response = Frame(line);
            Json[] choices = Wire.Rows(response, "choices").Take(2).ToArray();
            Json choice = choices.Length == 1 ? choices[0] : null;
            Json delta = Wire.Child(choice, "delta");
            string finish = Wire.Text(choice, "finish_reason");
            string piece = Wire.Text(delta, "content");
            if (piece != null) candidate.Append(piece);
            if (held.Count != 0 && line.Length == 0 && bytes < MaxToolStream)
            {
                held.Add(line);
                bytes++;
                continue;
            }
            if (finish == "stop" && !Wire.Rows(delta, "tool_calls").Any())
            {
                Json call = Question(candidate.ToString());
                if (call != null)
                {
                    call["index"] = 0;
                    var invoke = new Json(response);
                    var toolChoice = new Json(choice);
                    toolChoice["delta"] = Wire.Map("tool_calls", new[] { call });
                    toolChoice["finish_reason"] = null;
                    invoke["choices"] = new[] { toolChoice };
                    yield return Encode(invoke);
                    yield return "";
                    choice["delta"] = new Json();
                    choice["finish_reason"] = "tool_calls";
                    yield return Encode(response);
                    held.Clear();
                    enabled = false;
                    continue;
                }
            }
            if (candidate.Length == 0 && delta != null && finish == null && !Wire.Rows(delta, "tool_calls").Any())
            {
                yield return line;
                continue;
            }
            string prefix = candidate.Length <= MaxQuestion ? new string(candidate.ToString().Where(c => !Char.IsWhiteSpace(c)).ToArray()) : "";
            if (prefix.Length != 0 && delta != null && finish == null && !Wire.Rows(delta, "tool_calls").Any() &&
                bytes + line.Length < MaxToolStream &&
                (QuestionPrefix.StartsWith(prefix, StringComparison.Ordinal) || prefix.StartsWith(QuestionPrefix, StringComparison.Ordinal)))
            {
                held.Add(line);
                bytes += line.Length + 1;
                continue;
            }
            if (held.Count == 0 && line.Length == 0) { yield return line; continue; }
            foreach (string pending in held) yield return pending;
            held.Clear();
            enabled = false;
            yield return line;
        }
        foreach (string pending in held) yield return pending;
    }

    private static IEnumerable<string> Tasks(IEnumerable<string> source)
    {
        var held = new List<string>();
        var fragments = new Dictionary<long, List<Tuple<int, Json, Json>>>();
        int bytes = 0;
        bool finished = false;
        foreach (string line in source)
        {
            if (finished) { yield return line; continue; }
            Json response = Frame(line);
            Json[] choices = Wire.Rows(response, "choices").Take(2).ToArray();
            Json choice = choices.Length == 1 ? choices[0] : null;
            foreach (Json call in Wire.Rows(Wire.Child(choice, "delta"), "tool_calls"))
            {
                long? id = Wire.Integer(call, "index");
                Json function = Wire.Child(call, "function");
                if (!id.HasValue) continue;
                if (Wire.Text(function, "name") == "task" && !fragments.ContainsKey(id.Value))
                    fragments[id.Value] = new List<Tuple<int, Json, Json>>();
                List<Tuple<int, Json, Json>> parts;
                if (fragments.TryGetValue(id.Value, out parts) && Wire.Text(function, "arguments") != null)
                    parts.Add(Tuple.Create(held.Count, response, function));
            }
            if (fragments.Count == 0) { yield return line; continue; }
            held.Add(line);
            bytes += line.Length + 1;
            string finish = Wire.Text(choice, "finish_reason");
            if (bytes <= MaxToolStream && finish == null && line != "data: [DONE]") continue;
            if (bytes <= MaxToolStream && finish == "tool_calls")
                foreach (var parts in fragments.Values)
                {
                    string suffix = ReviewName(String.Concat(parts.Select(part => Wire.Text(part.Item3, "arguments"))));
                    if (suffix == null) continue;
                    var tail = parts.LastOrDefault(part => Wire.Text(part.Item3, "arguments").Contains("}"));
                    if (tail == null) continue;
                    string arguments = Wire.Text(tail.Item3, "arguments");
                    tail.Item3["arguments"] = arguments.Insert(arguments.LastIndexOf('}'), suffix);
                    held[tail.Item1] = Encode(tail.Item2);
                }
            foreach (string pending in held) yield return pending;
            held.Clear();
            finished = true;
        }
        foreach (string pending in held) yield return pending;
    }

    internal IEnumerable<string> FormatStream(IEnumerable<string> lines)
    {
        if (questions) lines = Questions(lines);
        if (tasks) lines = Tasks(lines);
        return lines;
    }
}
