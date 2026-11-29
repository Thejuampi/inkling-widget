using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;

using Json = System.Collections.Generic.Dictionary<string, object>;

internal static class Wire
{
    internal static Json Map(params object[] pairs)
    {
        var result = new Json();
        for (int i = 0; i < pairs.Length; i += 2) result.Add((string)pairs[i], pairs[i + 1]);
        return result;
    }

    internal static object Get(Json value, string key)
    {
        object item;
        return value != null && value.TryGetValue(key, out item) ? item : null;
    }

    internal static string Text(Json value, string key) { return Get(value, key) as string; }
    internal static Json Child(Json value, string key) { return Get(value, key) as Json; }

    internal static IEnumerable<Json> Rows(object value)
    {
        var array = value as IList;
        return array == null ? Enumerable.Empty<Json>() : array.OfType<Json>();
    }

    internal static IEnumerable<Json> Rows(Json value, string key) { return Rows(Get(value, key)); }

    internal static double? Number(Json value, string key)
    {
        object item = Get(value, key);
        return item is int || item is long || item is double || item is decimal
            ? (double?)Convert.ToDouble(item, CultureInfo.InvariantCulture) : null;
    }

    internal static long? Integer(Json value, string key)
    {
        object item = Get(value, key);
        if (item is int) return (int)item;
        return item as long?;
    }

    internal static JavaScriptSerializer Serializer()
    {
        return new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
    }

    internal static object Parse(string value) { return Serializer().DeserializeObject(value); }

    internal static Json ParseObject(string value)
    {
        try { return Parse(value) as Json; }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    internal static Json GetHttp(string url, int timeout = 500)
    {
        try
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Proxy = null;
            request.AllowAutoRedirect = false;
            request.Timeout = request.ReadWriteTimeout = timeout;
            using (var response = (HttpWebResponse)request.GetResponse())
            using (var stream = response.GetResponseStream())
            using (var buffer = new MemoryStream())
            {
                if (response.StatusCode != HttpStatusCode.OK) return null;
                var chunk = new byte[8192];
                int read;
                while ((read = stream.Read(chunk, 0, chunk.Length)) != 0)
                {
                    if (buffer.Length + read > 4 * 1024 * 1024) return null;
                    buffer.Write(chunk, 0, read);
                }
                return ParseObject(Encoding.UTF8.GetString(buffer.ToArray()));
            }
        }
        catch (WebException) { return null; }
        catch (IOException) { return null; }
    }
}

internal sealed class RuntimeServer
{
    internal int Pid, Parent, Port;
    internal string Host, Runtime;
    internal string Key { get { return Pid + ":" + Parent + ":" + Port + ":" + Host + ":" + Runtime; } }
}

internal sealed class LoadedModel
{
    internal string Key, Name;
    internal RuntimeServer Server;
    internal long? Context, Vram;
    internal bool Monitored;
}

internal static class RuntimeDiscovery
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public int Size, Usage, Pid;
        public UIntPtr Heap;
        public int Module, Threads, Parent, Priority, Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string Name;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll")]
    internal static extern bool CloseHandle(IntPtr handle);
    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int length, bool order,
        int family, int tableClass, uint reserved);

    private static readonly Dictionary<string, string> RuntimeNames =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
            { "ie-serve", "RDNA4" }, { "llama-server", "llama.cpp" }, { "ollama", "Ollama" },
            { "LM Studio", "LM Studio" }, { "lmstudio", "LM Studio" }, { "llmster", "LM Studio" }
        };

    private static Dictionary<int, ProcessEntry> Processes()
    {
        var result = new Dictionary<int, ProcessEntry>();
        IntPtr snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot == new IntPtr(-1)) return result;
        try
        {
            var row = new ProcessEntry { Size = Marshal.SizeOf(typeof(ProcessEntry)) };
            if (Process32First(snapshot, ref row))
                do { result[row.Pid] = row; } while (Process32Next(snapshot, ref row));
        }
        finally { CloseHandle(snapshot); }
        return result;
    }

    private static IEnumerable<RuntimeServer> Listeners(int family)
    {
        int size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, 3, 0);
        for (int attempt = 0; attempt < 3 && size >= 4; attempt++)
        {
            int allocated = size;
            IntPtr table = Marshal.AllocHGlobal(allocated);
            try
            {
                uint status = GetExtendedTcpTable(table, ref size, false, family, 3, 0);
                if (status == 122) continue;
                if (status != 0) yield break;
                bool v4 = family == 2;
                int stride = v4 ? 24 : 56;
                int count = Math.Min(Marshal.ReadInt32(table), (allocated - 4) / stride);
                for (int i = 0; i < count; i++)
                {
                    int offset = 4 + i * stride;
                    int address = Marshal.ReadInt32(table, offset + (v4 ? 4 : 12));
                    if (v4 ? address != 0 && address != 0x0100007f :
                        Marshal.ReadInt64(table, offset) != 0 || Marshal.ReadInt32(table, offset + 8) != 0 ||
                        (address != 0 && address != 0x01000000)) continue;
                    int port = Marshal.ReadInt32(table, offset + (v4 ? 8 : 20));
                    yield return new RuntimeServer {
                        Host = v4 ? "127.0.0.1" : "[::1]",
                        Port = (ushort)IPAddress.NetworkToHostOrder((short)port),
                        Pid = Marshal.ReadInt32(table, offset + (v4 ? 20 : 52))
                    };
                }
                yield break;
            }
            finally { Marshal.FreeHGlobal(table); }
        }
    }

    internal static int ListenerPid(int port)
    {
        return Listeners(2).Where(row => row.Port == port).Select(row => row.Pid).FirstOrDefault();
    }

    internal static IEnumerable<RuntimeServer> Servers()
    {
        var processes = Processes();
        var seen = new HashSet<string>();
        foreach (RuntimeServer server in Listeners(2).Concat(Listeners(23)))
        {
            ProcessEntry owner;
            if (processes.TryGetValue(server.Pid, out owner))
            {
                server.Parent = owner.Parent;
                string runtime;
                if (RuntimeNames.TryGetValue(Path.GetFileNameWithoutExtension(owner.Name), out runtime))
                    server.Runtime = runtime;
            }
            if (server.Runtime == null)
                server.Runtime = server.Port == 11434 ? "Ollama" : server.Port == 1234 ? "LM Studio" : null;
            if (server.Runtime != null && seen.Add(server.Pid + ":" + server.Port)) yield return server;
        }
    }
}

internal sealed class RuntimeClient
{
    private readonly RuntimeServer server;
    private readonly Func<string, Json> fetch;
    private long? context;

    internal RuntimeClient(RuntimeServer server, Func<string, Json> fetch = null)
    {
        this.server = server;
        this.fetch = fetch ?? (route => Wire.GetHttp("http://" + server.Host + ":" + server.Port + route));
    }
    internal RuntimeServer Server { get { return server; } }
    internal bool Router { get; private set; }

    private Json Get(string route) { return fetch(route); }

    private LoadedModel Model(string identifier, long? size, string name = null, string instance = null, long? vram = null)
    {
        if (String.IsNullOrWhiteSpace(identifier)) return null;
        bool monitored = server.Runtime == "RDNA4" && server.Port == 8090 && identifier == "inkling-2-mini";
        return new LoadedModel {
            Key = server.Pid + ":" + server.Port + ":" + (instance ?? identifier),
            Name = monitored ? "Inkling 2 Mini" : String.IsNullOrWhiteSpace(name) ? identifier : name,
            Server = server, Context = size > 0 ? size : null, Vram = vram >= 0 ? vram : null, Monitored = monitored
        };
    }

    internal IEnumerable<LoadedModel> Loaded()
    {
        Router = false;
        if (server.Runtime == "Ollama")
            return Wire.Rows(Get("/api/ps"), "models").Select(row =>
                Model(Wire.Text(row, "name") ?? Wire.Text(row, "model"), Wire.Integer(row, "context_length"),
                    vram: Wire.Integer(row, "size_vram")));
        if (server.Runtime == "LM Studio")
        {
            Json data = Get("/api/v1/models");
            if (data == null)
                return Wire.Rows(Get("/api/v0/models"), "data").Where(row => Wire.Text(row, "state") == "loaded")
                    .Select(row => Model(Wire.Text(row, "id"), Wire.Integer(row, "loaded_context_length")));
            return from row in Wire.Rows(data, "models")
                   from instance in Wire.Rows(row, "loaded_instances")
                   select Model(Wire.Text(row, "key"), Wire.Integer(Wire.Child(instance, "config"), "context_length"),
                       Wire.Text(row, "display_name"), Wire.Text(instance, "id"));
        }
        if (server.Runtime == "llama.cpp")
        {
            Json[] listed = Wire.Rows(Get("/models"), "data").ToArray();
            Router = listed.Any(row => Wire.Child(row, "status") != null);
            if (Router)
                return listed.Where(row => Wire.Text(Wire.Child(row, "status"), "value") == "loaded")
                    .Select(row => Model(Wire.Text(row, "id"),
                        Wire.Integer(Wire.Child(Wire.Child(row, "memory"), "effective"), "n_ctx")));
        }
        if (Wire.Text(Get("/health"), "status") != "ok") return new LoadedModel[0];
        if (server.Runtime == "llama.cpp" && !context.HasValue)
            context = Wire.Integer(Wire.Child(Get("/props"), "default_generation_settings"), "n_ctx");
        return Wire.Rows(Get("/v1/models"), "data")
            .Select(row => Model(Wire.Text(row, "id"), Wire.Integer(row, "context_length") ?? context));
    }
}

internal sealed class RuntimeInventory
{
    private Dictionary<string, RuntimeClient> clients = new Dictionary<string, RuntimeClient>();

    internal LoadedModel[] Scan()
    {
        var current = new Dictionary<string, RuntimeClient>();
        foreach (RuntimeServer server in RuntimeDiscovery.Servers())
        {
            RuntimeClient client;
            current[server.Key] = clients.TryGetValue(server.Key, out client) ? client : new RuntimeClient(server);
        }
        clients = current;
        var models = current.Values.SelectMany(client => client.Loaded()).Where(model => model != null).ToArray();
        var routers = new HashSet<int>(current.Values.Where(client => client.Router).Select(client => client.Server.Pid));
        return models.Where(model => model.Server.Runtime != "llama.cpp" || !routers.Contains(model.Server.Parent))
            .GroupBy(model => model.Key).Select(group => group.Last())
            .OrderBy(model => model.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(model => model.Server.Port).ThenBy(model => model.Key, StringComparer.Ordinal).ToArray();
    }
}
