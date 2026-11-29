using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

using Json = System.Collections.Generic.Dictionary<string, object>;

internal sealed class CopilotActivity
{
    internal const string GroupName = "Local llama.cpp (compact tools)";
    private static readonly Regex Inkling = new Regex(@"\Ainkling-2-mini(?:-\d+k)?\z");
    private readonly string directory;
    private Dictionary<string, Session> sessions = new Dictionary<string, Session>();

    internal CopilotActivity(string directory = null)
    {
        string home = Environment.GetEnvironmentVariable("COPILOT_HOME");
        if (String.IsNullOrEmpty(home))
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".copilot");
        this.directory = directory ?? Path.Combine(home, "session-state");
    }

    private sealed class Session
    {
        internal DateTime Created;
        internal long Offset;
        internal bool Local;
        internal readonly Dictionary<string, DateTimeOffset> Attempts = new Dictionary<string, DateTimeOffset>();
        internal DateTimeOffset Last;
        internal int? Duration;

        internal void Ingest(Json json)
        {
            Json data = Wire.Child(json, "data");
            string type = Wire.Text(json, "type");
            if (type == "session.start" || type == "session.model_change")
            {
                string model = Wire.Text(data, type == "session.start" ? "selectedModel" : "newModel");
                string prefix = GroupName + "/";
                Local = model != null && model.StartsWith(prefix, StringComparison.Ordinal) &&
                    Inkling.IsMatch(model.Substring(prefix.Length));
                return;
            }
            if (type == "session.shutdown" || type == "session.end")
            {
                Attempts.Clear();
                return;
            }
            string attempt = Wire.Text(data, "compactionAttemptId");
            DateTimeOffset stamp;
            if (attempt == null || !DateTimeOffset.TryParse(Wire.Text(json, "timestamp"),
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out stamp)) return;
            if (type == "session.compaction_start" && Local)
            {
                string model = Wire.Text(data, "model");
                if (model != null && Inkling.IsMatch(model.Substring(model.LastIndexOf('/') + 1)) &&
                    !Attempts.ContainsKey(attempt)) Attempts.Add(attempt, stamp);
            }
            else if (type == "session.compaction_complete")
            {
                DateTimeOffset started;
                if (Attempts.TryGetValue(attempt, out started))
                {
                    Attempts.Remove(attempt);
                    if (stamp >= started && stamp > Last)
                    {
                        Last = stamp;
                        Duration = (int)Math.Round((stamp - started).TotalSeconds);
                    }
                }
            }
        }
    }

    private static bool IsLifecycleEvent(string line)
    {
        return line.Contains("\"session.start\"") || line.Contains("\"session.model_change\"") ||
            line.Contains("\"session.compaction_") || line.Contains("\"session.shutdown\"") || line.Contains("\"session.end\"");
    }

    private static void ReadEvents(string path, Session session)
    {
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var line = new MemoryStream())
        {
            stream.Position = session.Offset;
            bool skipped = false;
            int value;
            while ((value = stream.ReadByte()) >= 0)
            {
                if (value == '\n')
                {
                    session.Offset = stream.Position;
                    if (!skipped)
                    {
                        string text = Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length);
                        if (IsLifecycleEvent(text)) session.Ingest(Wire.ParseObject(text));
                    }
                    line.SetLength(0);
                    skipped = false;
                }
                else if (line.Length < 4 * 1024 * 1024) line.WriteByte((byte)value);
                else skipped = true;
            }
        }
    }

    internal Tuple<bool, int?> Scan(DateTimeOffset? time = null)
    {
        DateTimeOffset now = time ?? DateTimeOffset.UtcNow;
        DateTimeOffset cutoff = now.AddHours(-1);
        var recent = new Dictionary<string, Session>();
        string[] folders;
        try { folders = Directory.Exists(directory) ? Directory.GetDirectories(directory) : new string[0]; }
        catch (IOException) { folders = new string[0]; }
        catch (UnauthorizedAccessException) { folders = new string[0]; }
        foreach (string folder in folders)
        {
            string path = Path.Combine(folder, "events.jsonl");
            try
            {
                var file = new FileInfo(path);
                if (!file.Exists || file.LastWriteTimeUtc < cutoff.UtcDateTime) continue;
                Session session;
                if (!sessions.TryGetValue(path, out session) || file.CreationTimeUtc != session.Created || file.Length < session.Offset)
                    session = new Session { Created = file.CreationTimeUtc };
                recent[path] = session;
                if (file.Length != session.Offset) ReadEvents(path, session);
                foreach (string id in session.Attempts.Where(item => item.Value < cutoff).Select(item => item.Key).ToArray())
                    session.Attempts.Remove(id);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        sessions = recent;
        bool active = sessions.Values.Any(session => session.Attempts.Values.Any(at => at >= cutoff && at <= now));
        Session last = sessions.Values.Where(session => session.Last >= cutoff).OrderByDescending(session => session.Last).FirstOrDefault();
        return Tuple.Create(active, last == null ? (int?)null : last.Duration);
    }
}
