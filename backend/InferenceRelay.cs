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

internal sealed class InferenceRelay : IDisposable
{
    internal const string Copilot = "Copilot", OpenCode = "OpenCode";
    private const string ChatRoute = "/v1/chat/completions", EngineModel = "inkling-2-mini";
    private const int MaximumBody = 16 * 1024 * 1024, MaximumHeaders = 16 * 1024;
    private readonly TcpListener listener;
    private readonly HashSet<TcpClient> clients = new HashSet<TcpClient>();
    private readonly Dictionary<string, Json> profiles;
    private readonly string key;
    private readonly int enginePort;
    private readonly RelayMetrics metrics = new RelayMetrics();
    private readonly TaskCompletionSource<bool> readiness = new TaskCompletionSource<bool>();
    private bool stopped;

    private static Json CopilotGroup()
    {
        if (!File.Exists(InklingSupervisor.CopilotConfig)) return null;
        string config = File.ReadAllText(InklingSupervisor.CopilotConfig);
        object entries;
        try { entries = Wire.Parse(config); }
        catch (ArgumentException) { throw new InvalidOperationException("The VS Code Copilot model configuration is invalid JSON."); }
        catch (InvalidOperationException) { throw new InvalidOperationException("The VS Code Copilot model configuration is invalid JSON."); }
        return Wire.Rows(entries).FirstOrDefault(row => Wire.Text(row, "name") == CopilotActivity.GroupName);
    }

    internal InferenceRelay() : this(CopilotGroup(), Environment.GetEnvironmentVariable("INKLING_WIDGET_RELAY_KEY"),
        InklingSupervisor.RelayPort, InklingSupervisor.EnginePort) { }

    internal InferenceRelay(Json group, string fallbackKey, int port, int enginePort)
    {
        string existingKey = Wire.Text(group, "apiKey");
        key = existingKey != null && existingKey.Length >= 32 ? existingKey : fallbackKey;
        if (key == null || key.Length < 32)
            throw new InvalidOperationException("Set INKLING_WIDGET_RELAY_KEY or configure the Copilot compact tools API key.");
        profiles = Wire.Rows(group, "models").Where(row => !String.IsNullOrWhiteSpace(Wire.Text(row, "id")))
            .GroupBy(row => Wire.Text(row, "id")).ToDictionary(rows => rows.Key, rows => rows.Last());
        this.enginePort = enginePort;
        listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start(32);
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        new Thread(Accept) { IsBackground = true }.Start();
        InklingSupervisor.Log("Relay listening on port " + Port + ".");
    }

    internal int Port { get; private set; }
    private bool EngineReady { get { return readiness.Task.IsCompleted && readiness.Task.Result; } }

    internal void SetReady() { readiness.TrySetResult(true); }

    private void Accept()
    {
        try
        {
            while (true)
            {
                TcpClient client = listener.AcceptTcpClient();
                lock (clients)
                {
                    if (stopped || clients.Count >= 32) { client.Close(); continue; }
                    clients.Add(client);
                }
                ThreadPool.QueueUserWorkItem(unused => Serve(client));
            }
        }
        catch (SocketException) { }
        catch (InvalidOperationException) { }
    }

    private void Serve(TcpClient client)
    {
        try
        {
            client.ReceiveTimeout = client.SendTimeout = 20000;
            client.NoDelay = true;
            using (NetworkStream stream = client.GetStream()) Handle(stream, client.Client);
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
        finally
        {
            lock (clients) clients.Remove(client);
            client.Close();
        }
    }

    private static string ReadHeaders(Stream stream)
    {
        using (var bytes = new MemoryStream())
        {
            int tail = 0, value;
            while (bytes.Length < MaximumHeaders && (value = stream.ReadByte()) >= 0)
            {
                bytes.WriteByte((byte)value);
                tail = (tail << 8) | value;
                if (tail == 0x0d0a0d0a) return Encoding.UTF8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length - 4);
            }
            return null;
        }
    }

    private static string Header(Dictionary<string, string> headers, string name)
    {
        string value;
        return headers.TryGetValue(name, out value) ? value : "";
    }

    internal static string Identify(Dictionary<string, string> headers, out string session)
    {
        session = Header(headers, "X-OpenCode-Session-Id");
        if (session.Length != 0 || Header(headers, "User-Agent").StartsWith("opencode/", StringComparison.OrdinalIgnoreCase))
        {
            if (session.Length == 0) session = Header(headers, "X-Session-Id");
            return OpenCode;
        }
        session = Header(headers, "X-Copilot-Session-Id");
        if (session.Length == 0) session = Header(headers, "X-Session-Id");
        return Copilot;
    }

    internal static void RequestUsage(Json payload)
    {
        if (!Object.Equals(Wire.Get(payload, "stream"), true)) return;
        Json options = Wire.Child(payload, "stream_options") ?? new Json();
        options["include_usage"] = true;
        payload["stream_options"] = options;
    }

    private static bool KeyMatches(string actual, string expected)
    {
        byte[] left = Encoding.UTF8.GetBytes(actual), right = Encoding.UTF8.GetBytes(expected);
        int difference = left.Length ^ right.Length;
        for (int i = 0; i < right.Length; i++) difference |= right[i] ^ (i < left.Length ? left[i] : 0);
        return difference == 0;
    }

    private static void Send(Stream stream, string text)
    {
        byte[] data = Encoding.UTF8.GetBytes(text);
        stream.Write(data, 0, data.Length);
    }

    private static void ResponseHeaders(Stream stream, int status, string type)
    {
        Send(stream, "HTTP/1.1 " + status + " " + ((HttpStatusCode)status).ToString() + "\r\n" +
            "Content-Type: " + type + "\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
    }

    private static void Respond(Stream stream, int status, Json value)
    {
        ResponseHeaders(stream, status, "application/json");
        Send(stream, Wire.Serializer().Serialize(value));
    }

    private static void Error(Stream stream, int status, string message)
    {
        Respond(stream, status, Wire.Map("error", message));
    }

    private void Handle(Stream stream, Socket connection)
    {
        string text = ReadHeaders(stream);
        if (text == null) return;
        string[] lines = text.Split(new[] { "\r\n" }, StringSplitOptions.None);
        string[] parts = lines[0].Split(' ');
        if (parts.Length != 3) { Error(stream, 400, "Invalid HTTP request."); return; }
        if (parts[0] == "GET" && parts[1] == "/health")
        {
            bool ready = EngineReady;
            Respond(stream, ready ? 200 : 503, Wire.Map("status", ready ? "ok" : "starting", "service", "inkling-compact-tools"));
            return;
        }
        if (parts[0] != "POST" || parts[1] != ChatRoute) { Error(stream, 404, "Unknown endpoint."); return; }
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines.Skip(1))
        {
            int separator = line.IndexOf(':');
            if (separator <= 0) { Error(stream, 400, "Invalid HTTP header."); return; }
            string name = line.Substring(0, separator);
            if (headers.ContainsKey(name) && (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Host", StringComparison.OrdinalIgnoreCase) || name.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("X-Inkling-Key", StringComparison.OrdinalIgnoreCase)))
            {
                Error(stream, 400, "Duplicate HTTP header.");
                return;
            }
            headers[name] = line.Substring(separator + 1).Trim();
        }
        if (Header(headers, "Host") != "127.0.0.1:" + Port ||
            !(KeyMatches(Header(headers, "X-Inkling-Key"), key) || KeyMatches(Header(headers, "Authorization"), "Bearer " + key)))
        {
            Error(stream, 403, "Invalid relay credentials.");
            return;
        }
        int count;
        if (headers.ContainsKey("Transfer-Encoding") ||
            !Int32.TryParse(Header(headers, "Content-Length"), NumberStyles.None, CultureInfo.InvariantCulture, out count) ||
            count <= 0 || count > MaximumBody)
        {
            Error(stream, 413, "The request needs a supported content length.");
            return;
        }
        if (Header(headers, "Expect").Equals("100-continue", StringComparison.OrdinalIgnoreCase))
            Send(stream, "HTTP/1.1 100 Continue\r\n\r\n");
        var body = new byte[count];
        for (int offset = 0; offset < count;)
        {
            int read = stream.Read(body, offset, count - offset);
            if (read == 0) return;
            offset += read;
        }
        Json payload = Wire.ParseObject(Encoding.UTF8.GetString(body));
        string model = Wire.Text(payload, "model");
        Json profile;
        if (model == null || model != EngineModel && !profiles.ContainsKey(model))
        {
            Error(stream, 400, "Unknown Inkling model profile.");
            return;
        }
        if (!profiles.TryGetValue(model, out profile))
            profile = Wire.Map("name", "Inkling 2 Mini · 256K", "maxInputTokens", 237568, "maxOutputTokens", 24576);
        string session;
        string source = Identify(headers, out session);
        if (!EngineReady)
        {
            var wait = Stopwatch.StartNew();
            InklingSupervisor.Log(source + " request waiting for Inkling to start.");
            while (!readiness.Task.IsCompleted && wait.ElapsedMilliseconds < InklingSupervisor.StartupTimeoutMs)
            {
                if (ClientDisconnected(connection)) break;
                readiness.Task.Wait(200);
            }
            if (ClientDisconnected(connection))
            {
                InklingSupervisor.Log(source + " disconnected while waiting for Inkling.");
                return;
            }
            if (!EngineReady)
            {
                InklingSupervisor.Log(source + " request could not reach Inkling after " + wait.ElapsedMilliseconds + " ms.");
                Error(stream, 503, "Local Inkling is unavailable.");
                return;
            }
            InklingSupervisor.Log(source + " request resumed after " + wait.ElapsedMilliseconds + " ms of startup.");
        }
        if (source == OpenCode) RequestUsage(payload);
        RelayMetrics.Request sample = metrics.Begin(payload, profile, source, session.Length == 0 ? null : session);
        try
        {
            var tools = source == Copilot ? new CopilotTools(payload) : null;
            payload["model"] = EngineModel;
            Forward(stream, payload, model, tools, sample);
        }
        finally { metrics.End(sample); }
    }

    private static bool ClientDisconnected(Socket connection)
    {
        return connection.Poll(0, SelectMode.SelectRead) && connection.Available == 0;
    }

    private static string ReadBody(Stream stream)
    {
        using (var body = new MemoryStream())
        {
            var chunk = new byte[8192];
            int read;
            while ((read = stream.Read(chunk, 0, chunk.Length)) != 0)
            {
                if (body.Length + read > MaximumBody) throw new IOException("The Inkling response exceeded the relay limit.");
                body.Write(chunk, 0, read);
            }
            return Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length);
        }
    }

    private IEnumerable<string> Lines(Stream stream, RelayMetrics.Request sample)
    {
        using (var reader = new StreamReader(stream, Encoding.UTF8))
        {
            string line;
            while ((line = reader.ReadLine()) != null)
                if (!metrics.ObservePrefill(sample, line)) yield return line;
        }
    }

    private void Forward(Stream downstream, Json payload, string model, CopilotTools tools, RelayMetrics.Request sample)
    {
        var upstream = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + enginePort + ChatRoute);
        upstream.Proxy = null;
        upstream.Method = "POST";
        upstream.ContentType = "application/json";
        upstream.AllowAutoRedirect = false;
        upstream.Timeout = upstream.ReadWriteTimeout = 480000;
        upstream.ServicePoint.Expect100Continue = false;
        upstream.ServicePoint.ConnectionLimit = 32;
        if (Object.Equals(Wire.Get(payload, "stream"), true)) upstream.Headers["X-Inkling-Prefill"] = "1";
        byte[] body = Encoding.UTF8.GetBytes(Wire.Serializer().Serialize(payload));
        upstream.ContentLength = body.Length;
        bool headersSent = false;
        try
        {
            using (Stream outgoing = upstream.GetRequestStream()) outgoing.Write(body, 0, body.Length);
            HttpWebResponse response;
            try { response = (HttpWebResponse)upstream.GetResponse(); }
            catch (WebException failure)
            {
                response = failure.Response as HttpWebResponse;
                if (response == null) throw;
            }
            using (response)
            using (Stream incoming = response.GetResponseStream())
            {
                if ((int)response.StatusCode >= 400)
                    InklingSupervisor.Log(Wire.Text(sample.Values, "client") + " request received Inkling HTTP " + (int)response.StatusCode + ".");
                string type = String.IsNullOrEmpty(response.ContentType) ? "application/json" : response.ContentType;
                if (type.IndexOf("text/event-stream", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    ResponseHeaders(downstream, (int)response.StatusCode, type);
                    headersSent = true;
                    IEnumerable<string> lines = Lines(incoming, sample);
                    foreach (string line in tools == null ? lines : tools.FormatStream(lines))
                    {
                        Json item = line.StartsWith("data: {", StringComparison.Ordinal) ? Wire.ParseObject(line.Substring(6)) : null;
                        metrics.Observe(sample, item);
                        if (item != null && model != EngineModel && Wire.Text(item, "model") == EngineModel)
                        {
                            item["model"] = model;
                            Send(downstream, "data: " + Wire.Serializer().Serialize(item) + "\n");
                        }
                        else Send(downstream, line + "\n");
                        downstream.Flush();
                    }
                }
                else
                {
                    string content = ReadBody(incoming);
                    Json item = Wire.ParseObject(content);
                    if (item != null)
                    {
                        if (tools != null) tools.FormatResponse(item);
                        if (model != EngineModel && Wire.Text(item, "model") == EngineModel) item["model"] = model;
                        metrics.Observe(sample, item);
                        content = Wire.Serializer().Serialize(item);
                    }
                    ResponseHeaders(downstream, (int)response.StatusCode, type);
                    headersSent = true;
                    Send(downstream, content);
                }
            }
        }
        catch (WebException failure)
        {
            InklingSupervisor.Log(Wire.Text(sample.Values, "client") + " relay failure: " + failure.Status + ".");
            if (!headersSent) Error(downstream, 502, "Local Inkling endpoint unavailable.");
        }
        catch (IOException)
        {
            InklingSupervisor.Log(Wire.Text(sample.Values, "client") + " relay stream closed.");
            if (!headersSent) Error(downstream, 502, "Local Inkling endpoint unavailable.");
        }
        finally { upstream.Abort(); }
    }

    internal void Publish() { metrics.Publish(); }

    public void Dispose()
    {
        lock (clients)
        {
            if (stopped) return;
            stopped = true;
            readiness.TrySetResult(false);
            listener.Stop();
            foreach (TcpClient client in clients) client.Close();
        }
    }
}
