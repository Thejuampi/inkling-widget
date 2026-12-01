using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Json = System.Collections.Generic.Dictionary<string, object>;

// Kernels are imported from the backend workbench catalog and stored by digest.
// Selecting one only affects the environment of the next managed engine process.
internal sealed class KernelVersions
{
    private const string Settings = "kernels.json";
    private readonly Json versions;
    private string selected, defaultDigest, loadedDigest;
    private long defaultStamp = -1, loadedStart = -1;
    private Json lastView;
    private string viewState;
    private DateTime refresh;
    private static readonly Regex Hash = new Regex("^[0-9a-f]{64}$");
    private static readonly Regex Name = new Regex("^[a-zA-Z0-9][a-zA-Z0-9._-]{0,47}$");
    private static string Cache { get { return Path.Combine(Program.State, "kernels"); } }

    internal KernelVersions()
    {
        Json settings = new StateFiles().Read(Settings);
        versions = Wire.Child(settings, "versions") ?? new Json();
        selected = Wire.Text(settings, "selected");
    }

    private static string Cached(string digest)
    {
        if (digest == null || !Hash.IsMatch(digest)) throw new InvalidDataException("Invalid kernel checksum.");
        return Path.Combine(Cache, digest + ".hsaco");
    }

    private static string Digest(string path)
    {
        if (!File.Exists(path)) return null;
        using (var stream = File.OpenRead(path))
        using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
    }

    internal static string DefaultModule()
    {
        string external = InklingSupervisor.Setting("IE_INKLING_KERNELS");
        string engine = InklingSupervisor.Setting("INKLING_WIDGET_ENGINE");
        if (String.IsNullOrEmpty(engine) || !Path.IsPathRooted(engine) || external == "0") return null;
        string root = Path.GetDirectoryName(engine);
        if (!String.IsNullOrEmpty(external)) return Path.GetFullPath(Path.Combine(root, external));
        string args = InklingSupervisor.Setting("INKLING_WIDGET_ENGINE_ARGUMENTS");
        IList argv = String.IsNullOrEmpty(args) ? null : Wire.Parse(args) as IList;
        if (argv == null) return null; // A custom launcher owns its arguments.
        int pos = argv.IndexOf("--hsaco");
        if (pos >= 0 && pos + 1 < argv.Count && argv[pos + 1] is string)
            root = Path.GetDirectoryName(Path.GetFullPath(Path.Combine(root, (string)argv[pos + 1])));
        return Path.Combine(root, "ie_inkling_kernels.hsaco");
    }

    private static void Store(string path, string digest)
    {
        string dest = Cached(digest);
        if (Digest(dest) == digest) return;
        Directory.CreateDirectory(Cache);
        string temp = Path.Combine(Cache, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.Copy(path, temp);
            if (Digest(temp) != digest) throw new InvalidDataException("The module does not match the catalog checksum.");
            if (File.Exists(dest)) File.Replace(temp, dest, null);
            else File.Move(temp, dest);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private void Commit(Json next, string key)
    {
        if (!StateFiles.Publish(Settings, Wire.Map("versions", next, "selected", key)))
            throw new IOException("Could not save the kernel selection.");
        selected = key;
        if (next != versions) { versions.Clear(); foreach (var row in next) versions.Add(row.Key, row.Value); }
        lastView = null;
    }

    internal void Import(string file)
    {
        Json catalog = Wire.ParseObject(File.ReadAllText(file));
        Json rows = Wire.Child(catalog, "versions");
        if (Wire.Text(catalog, "target") != "gfx1201" || rows == null || rows.Count == 0)
            throw new InvalidDataException("Choose a gfx1201 Workbench kernel catalog.");
        string directory = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file), "..", "work", "kernel-cache"));
        string installed = DefaultModule(), fallback = Digest(installed);
        var next = new Json(versions);
        foreach (var row in rows)
        {
            string digest = Wire.Text(row.Value as Json, "sha256");
            if (!Name.IsMatch(row.Key) || digest == null || !Hash.IsMatch(digest))
                throw new InvalidDataException("Invalid kernel name or checksum.");
            if (next.ContainsKey(row.Key) && (string)next[row.Key] != digest)
                throw new InvalidDataException("This version name already identifies a different module.");
            string source = Path.Combine(directory, digest + ".hsaco");
            if (File.Exists(source)) Store(source, digest);
            else if (digest == fallback) Store(installed, digest);
            next[row.Key] = digest;
        }
        Commit(next, selected);
    }

    internal void Select(string key, string file)
    {
        if (String.IsNullOrEmpty(key)) { Commit(versions, null); return; }
        string digest = Wire.Text(versions, key);
        string path = Cached(digest);
        if (file != null) Store(file, digest);
        if (Digest(path) != digest) throw new InvalidDataException("Locate the matching kernel module or import its catalog again.");
        Commit(versions, key);
    }

    internal string Configure(ProcessStartInfo start)
    {
        if (selected == null) return null;
        string digest = Wire.Text(versions, selected), path = Cached(digest);
        if (Digest(path) != digest) throw new InvalidDataException("Selected kernel unavailable. Open Details and choose another kernel.");
        start.EnvironmentVariables["IE_INKLING_KERNELS"] = path;
        return digest;
    }

    internal static string Loaded(string log, string engineDirectory, long started)
    {
        if (!File.Exists(log)) return null;
        using (var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            byte[] header = new byte[32768];
            string text = Encoding.UTF8.GetString(header, 0, fs.Read(header, 0, header.Length));
            Match m = Regex.Match(text, @"^gpu: loaded (.+?) \(mask 0x", RegexOptions.Multiline);
            if (!m.Success) return null;
            string path = Path.GetFullPath(Path.Combine(engineDirectory, m.Groups[1].Value));
            // An older supervisor may only have a log. A file modified after startup cannot identify its loaded bytes.
            if (File.GetLastWriteTimeUtc(path) > new DateTime(1970,1,1,0,0,0,DateTimeKind.Utc).AddMilliseconds(started))
                return null;
            return Digest(path);
        }
    }

    internal Json View(Json runtime, bool running)
    {
        long started = Wire.Integer(runtime, "started") ?? 0;
        string state = (running ? "on" : "off") + started;
        if (lastView != null && viewState == state && DateTime.UtcNow < refresh) return lastView;
        viewState = state;
        refresh = DateTime.UtcNow.AddSeconds(3);
        string path = DefaultModule();
        long stamp = File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks : 0;
        if (stamp != defaultStamp) { defaultDigest = Digest(path); defaultStamp = stamp; }
        if (running && started != loadedStart)
        {
            loadedDigest = Wire.Text(runtime, "kernel_sha256");
            string engine = InklingSupervisor.Setting("INKLING_WIDGET_ENGINE");
            if (loadedDigest == null && engine != null)
                loadedDigest = Loaded(InklingSupervisor.EngineLog, Path.GetDirectoryName(engine), started);
            loadedStart = started;
        }
        string next = selected ?? versions.Keys.FirstOrDefault(k => Wire.Text(versions, k) == defaultDigest);
        string active = running ? versions.Keys.FirstOrDefault(k => Wire.Text(versions, k) == loadedDigest) : null;
        bool pending = running && next != null && active != next;
        return lastView = Wire.Map("label", (pending ? "Next  " : "Kernel  ") + (next ?? "") + " ▾",
            "hint", "Kernel for next start: " + (next ?? "engine default") +
                (running ? ". Running: " + (active ?? "unverified") : ""),
            "selected", next, "active", active, "override", selected != null,
            "versions", versions.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                .Select(k => Wire.Map("key", k, "available", File.Exists(Cached(Wire.Text(versions, k))))).ToArray());
    }
}
