using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

using Json = System.Collections.Generic.Dictionary<string, object>;

internal sealed class RelayMetrics
{
    internal sealed class Request
    {
        internal Json Values;
        internal long LogOffset;
        internal readonly Queue<double> Emitted = new Queue<double>();
    }

    private static readonly Regex Queued = new Regex(@"(?m)^\[\d+\] queued: (\d+) prompt tokens, max (\d+) output tokens,");
    private const string PrefillComment = ": inkling-prefill ";
    private static readonly string[] OutputFields = { "reasoning_content", "content", "tool_calls" };
    private readonly object gate = new object();
    private readonly List<Request> requests = new List<Request>();
    private readonly Dictionary<string, Json> sessions = new Dictionary<string, Json>();
    private readonly byte[] salt = new byte[32];
    private string lastPublished;

    internal RelayMetrics()
    {
        using (RandomNumberGenerator random = RandomNumberGenerator.Create()) random.GetBytes(salt);
    }

    private string SessionId(string client, string header, Json payload)
    {
        object identity = header;
        if (identity == null)
            identity = Wire.Get(Wire.Rows(payload, "messages").FirstOrDefault(row => Wire.Text(row, "role") == "user"), "content");
        if (identity == null || Object.Equals(identity, "")) return null;
        using (var hash = new HMACSHA256(salt))
            return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(client + ":" + Wire.Serializer().Serialize(identity))), 0, 4)
                .Replace("-", "").ToLowerInvariant();
    }

    internal Request Begin(Json payload, Json profile, string client, string header)
    {
        string sessionId = SessionId(client, header, payload);
        double now = WidgetBackend.Timestamp();
        long offset;
        try { offset = new FileInfo(InklingSupervisor.EngineLog).Length; }
        catch (IOException) { offset = 0; }
        var request = new Request { LogOffset = offset, Values = Wire.Map(
            "profile", Wire.Text(profile, "name"), "input_limit", Wire.Integer(profile, "maxInputTokens"),
            "output_limit", Wire.Integer(profile, "maxOutputTokens"), "session", sessionId, "client", client,
            "phase", "prefill", "started", now, "chunks", 0, "prompt", null, "output", null) };
        lock (gate)
        {
            requests.Add(request);
            if (sessionId != null)
            {
                Json session;
                if (!sessions.TryGetValue(sessionId, out session))
                    sessions[sessionId] = session = Wire.Map("id", sessionId, "count", 0, "client", client);
                session["profile"] = request.Values["profile"];
                session["updated"] = now;
                session["count"] = (Wire.Integer(session, "count") ?? 0) + 1;
                if (sessions.Count > 24)
                    sessions.Remove(sessions.OrderBy(row => Wire.Number(row.Value, "updated")).First().Key);
            }
        }
        return request;
    }

    private static bool HasOutput(Json delta, string name)
    {
        object value = Wire.Get(delta, name);
        if (value is string) return ((string)value).Length != 0;
        var list = value as System.Collections.IList;
        return list != null && list.Count != 0;
    }

    private static void CopyMetric(Json values, string name, Json usage, string field)
    {
        double? sample = Wire.Number(usage, field);
        if (sample.HasValue) values[name] = sample.Value;
    }

    internal bool ObservePrefill(Request request, string line)
    {
        if (!line.StartsWith(PrefillComment, StringComparison.Ordinal)) return false;
        string[] counts = line.Substring(PrefillComment.Length).Split(' ');
        uint loaded, total;
        if ((counts.Length != 2 && counts.Length != 4) ||
            !UInt32.TryParse(counts[0], NumberStyles.None, CultureInfo.InvariantCulture, out loaded) ||
            !UInt32.TryParse(counts[1], NumberStyles.None, CultureInfo.InvariantCulture, out total) ||
            total == 0 || loaded > total) return true;
        uint computed = 0, elapsed = 0;
        if (counts.Length == 4 &&
            (!UInt32.TryParse(counts[2], NumberStyles.None, CultureInfo.InvariantCulture, out computed) ||
            !UInt32.TryParse(counts[3], NumberStyles.None, CultureInfo.InvariantCulture, out elapsed) ||
            computed > loaded)) return true;
        lock (gate)
        {
            Json values = request.Values;
            double? previous = Wire.Number(values, "prefill_loaded");
            if (Wire.Text(values, "phase") != "prefill" ||
                previous.HasValue && (loaded <= previous.Value || Wire.Number(values, "prompt") != total))
                return true;
            values["prompt"] = (long)total;
            values["prefill_loaded"] = (long)loaded;
            if (computed != 0 && elapsed >= 200)
                values["prefill_rate_live"] = Math.Round(1000.0 * computed / elapsed);
        }
        return true;
    }

    internal void Observe(Request request, Json item)
    {
        if (item == null) return;
        lock (gate)
        {
            double now = WidgetBackend.Timestamp();
            Json values = request.Values;
            foreach (Json choice in Wire.Rows(item, "choices"))
            {
                Json delta = Wire.Child(choice, "delta");
                if (OutputFields.Any(name => HasOutput(delta, name)))
                {
                    if (!values.ContainsKey("first_ms"))
                        values["first_ms"] = Math.Round((now - (double)values["started"]) * 1000);
                    values["phase"] = "decode";
                    request.Emitted.Enqueue(now);
                    values["chunks"] = (int)values["chunks"] + 1;
                }
                string finish = Wire.Text(choice, "finish_reason");
                if (!String.IsNullOrEmpty(finish)) values["finish"] = finish;
            }
            Json usage = Wire.Child(item, "usage");
            CopyMetric(values, "prompt", usage, "prompt_tokens");
            CopyMetric(values, "output", usage, "completion_tokens");
            CopyMetric(values, "prefill_rate", usage, "prompt_token/s");
            CopyMetric(values, "decode_rate", usage, "response_token/s");
            CopyMetric(values, "cached", Wire.Child(usage, "prompt_tokens_details"), "cached_tokens");
        }
    }

    internal void End(Request request)
    {
        lock (gate)
        {
            Json values = request.Values;
            values["phase"] = "done";
            values["ended"] = WidgetBackend.Timestamp();
            string id = Wire.Text(values, "session");
            Json session;
            if (id != null && values["prompt"] != null && sessions.TryGetValue(id, out session))
                session["prompt"] = values["prompt"];
            Request[] finished = requests.Where(row => Wire.Text(row.Values, "phase") == "done").ToArray();
            foreach (Request old in finished.Take(Math.Max(0, finished.Length - 10))) requests.Remove(old);
        }
    }

    private static void ReadQueued(Request request)
    {
        if (request.Values["prompt"] != null) return;
        try
        {
            using (var log = new FileStream(InklingSupervisor.EngineLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                log.Position = request.LogOffset;
                var buffer = new byte[65536];
                int read = log.Read(buffer, 0, buffer.Length);
                MatchCollection matches = Queued.Matches(Encoding.UTF8.GetString(buffer, 0, read));
                if (matches.Count != 1) return;
                long prompt, maximum;
                if (Int64.TryParse(matches[0].Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out prompt) &&
                    Int64.TryParse(matches[0].Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out maximum))
                {
                    request.Values["prompt"] = prompt;
                    request.Values["request_max"] = maximum;
                }
            }
        }
        catch (IOException) { }
    }

    internal void Publish()
    {
        Json snapshot;
        lock (gate)
        {
            Request[] active = requests.Where(row => Wire.Text(row.Values, "phase") != "done").Take(2).ToArray();
            if (active.Length == 1) ReadQueued(active[0]);
            double now = WidgetBackend.Timestamp();
            var rows = new List<Json>();
            foreach (Request request in requests)
            {
                while (request.Emitted.Count != 0 && request.Emitted.Peek() < now - 2) request.Emitted.Dequeue();
                var row = new Json(request.Values);
                if (Wire.Text(row, "phase") == "decode" && request.Emitted.Count >= 2)
                    row["live_rate"] = Math.Round((request.Emitted.Count - 1) / Math.Max(0.1, now - request.Emitted.Peek()), 1);
                rows.Add(row);
            }
            snapshot = Wire.Map("requests", rows, "sessions",
                sessions.Values.OrderByDescending(row => Wire.Number(row, "updated")).Select(row => new Json(row)).ToArray());
        }
        string current = Wire.Serializer().Serialize(snapshot);
        if (current != lastPublished && StateFiles.Publish("telemetry.json", snapshot)) lastPublished = current;
    }
}
