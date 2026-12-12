using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace OpenPredator.DebugSuite;

public sealed record FileEntry(
    string Path, long Size, string Sha256, string FileVersion, string ProductVersion,
    string Company, string Product, string Description, string Signer);

public sealed record ServiceEntry(string Name, string DisplayName, string ImagePath, int Start, int Type, string State, string Account);

public sealed record ProcessEntry(int Pid, string Name, string Path);

/// <summary>Inventory of Acer / PredatorSense / NitroSense / Treadstone software on this machine. Read-only.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal static class AcerArtifacts
{
    private static readonly string[] Tokens =
        { "acer", "predator", "nitro", "treadstone", "pssvc" };

    private const long MaxHashBytes = 512L * 1024 * 1024;
    private const long MaxBundleBytes = 64L * 1024 * 1024;
    private const int MaxFilesPerRoot = 400;

    private static readonly string[] BundleExtensions = { ".exe", ".dll", ".sys", ".inf", ".cat", ".json", ".xml", ".ini", ".config" };

    // A token counts only at the start of a word, so "Tracer" does not match "acer".
    private static bool IsOwnProduct(string? s) =>
        s != null && s.Contains("OpenPredator", StringComparison.OrdinalIgnoreCase);

    private static bool Matches(string? s)
    {
        if (string.IsNullOrEmpty(s) || IsOwnProduct(s)) return false;
        foreach (var t in Tokens)
        {
            int from = 0;
            while (from < s.Length)
            {
                int i = s.IndexOf(t, from, StringComparison.OrdinalIgnoreCase);
                if (i < 0) break;
                if (i == 0 || !char.IsLetter(s[i - 1]) || char.IsUpper(s[i])) return true;
                from = i + 1;
            }
        }
        return false;
    }

    // ---------------------------------------------------------------- files

    private static IEnumerable<string> Roots()
    {
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string pd = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        foreach (var baseDir in new[] { pf, pf86, pd })
        {
            if (string.IsNullOrEmpty(baseDir) || !Directory.Exists(baseDir)) continue;
            IEnumerable<string> dirs = Enumerable.Empty<string>();
            try { dirs = Directory.GetDirectories(baseDir); } catch { }
            foreach (var d in dirs)
                if (Matches(System.IO.Path.GetFileName(d))) yield return d;
        }

        string store = System.IO.Path.Combine(win, "System32", "DriverStore", "FileRepository");
        if (Directory.Exists(store))
        {
            IEnumerable<string> dirs = Enumerable.Empty<string>();
            try { dirs = Directory.GetDirectories(store); } catch { }
            foreach (var d in dirs)
                if (Matches(System.IO.Path.GetFileName(d))) yield return d;
        }
    }

    public static List<FileEntry> ScanFiles(List<string> notes, out List<string> bundleCandidates)
    {
        var entries = new List<FileEntry>();
        var candidates = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddFile(string path)
        {
            if (!seen.Add(path)) return;
            var entry = Describe(path, notes);
            if (entry == null) return;
            entries.Add(entry);
            string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
            if (entry.Size <= MaxBundleBytes && BundleExtensions.Contains(ext)) candidates.Add(path);
        }

        foreach (var root in Roots())
        {
            try
            {
                int count = 0;
                foreach (var f in Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
                {
                    if (++count > MaxFilesPerRoot)
                    {
                        notes.Add($"{root}: more than {MaxFilesPerRoot} files, remaining files not listed");
                        break;
                    }
                    AddFile(f);
                }
            }
            catch (Exception ex) { notes.Add($"scan {root}: {ex.Message}"); }
        }

        // Kernel drivers: match on version resource instead of file name.
        string drivers = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "drivers");
        if (Directory.Exists(drivers))
        {
            foreach (var f in Directory.EnumerateFiles(drivers, "*.sys"))
            {
                try
                {
                    var vi = FileVersionInfo.GetVersionInfo(f);
                    if (Matches(vi.CompanyName) || Matches(vi.ProductName) || Matches(System.IO.Path.GetFileName(f)))
                        AddFile(f);
                }
                catch { }
            }
        }

        // Binaries of running Acer services/processes that live elsewhere.
        foreach (var svc in ScanServices(notes))
        {
            string? exe = ExtractExePath(svc.ImagePath);
            if (exe != null && File.Exists(exe)) AddFile(exe);
        }

        bundleCandidates = candidates;
        return entries.OrderBy(e => e.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static FileEntry? Describe(string path, List<string> notes)
    {
        try
        {
            var info = new FileInfo(path);
            string hash = "(skipped: too large)";
            if (info.Length <= MaxHashBytes)
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                hash = Convert.ToHexString(SHA256.HashData(fs));
            }

            string fileVer = "", prodVer = "", company = "", product = "", desc = "";
            try
            {
                var vi = FileVersionInfo.GetVersionInfo(path);
                fileVer = vi.FileVersion ?? ""; prodVer = vi.ProductVersion ?? "";
                company = vi.CompanyName ?? ""; product = vi.ProductName ?? ""; desc = vi.FileDescription ?? "";
            }
            catch { }

            string signer = "";
            string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
            if (ext is ".exe" or ".dll" or ".sys" or ".cat")
            {
#pragma warning disable SYSLIB0057 // no replacement exists for reading the Authenticode signer of a signed file
                try { signer = X509Certificate.CreateFromSignedFile(path).Subject; }
#pragma warning restore SYSLIB0057
                catch { signer = "(unsigned or unreadable)"; }
            }

            return new FileEntry(path, info.Length, hash, fileVer, prodVer, company, product, desc, signer);
        }
        catch (Exception ex)
        {
            notes.Add($"{path}: {ex.Message}");
            return null;
        }
    }

    private static string? ExtractExePath(string imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath)) return null;
        string s = Environment.ExpandEnvironmentVariables(imagePath.Trim());
        if (s.StartsWith('"'))
        {
            int end = s.IndexOf('"', 1);
            return end > 1 ? s[1..end] : null;
        }
        int exe = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exe > 0) return s[..(exe + 4)];
        int sys = s.IndexOf(".sys", StringComparison.OrdinalIgnoreCase);
        if (sys > 0) return s[..(sys + 4)];
        return s.StartsWith(@"\??\") ? s[4..] : s;
    }

    /// <summary>Copies the given files into destDir, keeping drive-relative structure. Returns copied count.</summary>
    public static int Bundle(IEnumerable<string> files, string destDir, List<string> notes)
    {
        int copied = 0;
        foreach (var f in files)
        {
            try
            {
                string rel = f.Replace(":", "");
                rel = rel.TrimStart('\\', '/');
                string dest = System.IO.Path.Combine(destDir, rel);
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(dest)!);
                using var src = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var dst = File.Create(dest);
                src.CopyTo(dst);
                copied++;
            }
            catch (Exception ex) { notes.Add($"bundle {f}: {ex.Message}"); }
        }
        return copied;
    }

    // ------------------------------------------------------------- services

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr scm, string name, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(IntPtr service, int infoLevel, byte[] buffer, uint size, out uint needed);

    [DllImport("advapi32.dll")]
    private static extern bool CloseServiceHandle(IntPtr handle);

    private static string QueryState(IntPtr scm, string name)
    {
        IntPtr svc = OpenServiceW(scm, name, 0x4 /* SERVICE_QUERY_STATUS */);
        if (svc == IntPtr.Zero) return "unknown";
        try
        {
            var buf = new byte[36];
            if (!QueryServiceStatusEx(svc, 0 /* SC_STATUS_PROCESS_INFO */, buf, (uint)buf.Length, out _)) return "unknown";
            return BitConverter.ToUInt32(buf, 4) switch
            {
                1 => "stopped", 2 => "start-pending", 3 => "stop-pending", 4 => "running",
                5 => "continue-pending", 6 => "pause-pending", 7 => "paused", _ => "unknown",
            };
        }
        finally { CloseServiceHandle(svc); }
    }

    public static List<ServiceEntry> ScanServices(List<string> notes)
    {
        var list = new List<ServiceEntry>();
        IntPtr scm = OpenSCManagerW(null, null, 0x1 /* SC_MANAGER_CONNECT */);
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
            if (root == null) { notes.Add("Services registry key not readable"); return list; }

            foreach (var name in root.GetSubKeyNames())
            {
                try
                {
                    using var k = root.OpenSubKey(name);
                    if (k == null) continue;
                    string display = k.GetValue("DisplayName")?.ToString() ?? "";
                    string image = k.GetValue("ImagePath")?.ToString() ?? "";
                    string desc = k.GetValue("Description")?.ToString() ?? "";
                    if (!(Matches(name) || Matches(display) || Matches(image) || Matches(desc))) continue;

                    list.Add(new ServiceEntry(
                        name, display, image,
                        k.GetValue("Start") is int st ? st : -1,
                        k.GetValue("Type") is int ty ? ty : -1,
                        scm != IntPtr.Zero ? QueryState(scm, name) : "unknown",
                        k.GetValue("ObjectName")?.ToString() ?? ""));
                }
                catch { }
            }
        }
        finally { if (scm != IntPtr.Zero) CloseServiceHandle(scm); }
        return list.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static List<ProcessEntry> ScanProcesses()
    {
        var list = new List<ProcessEntry>();
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                string path = "";
                try { path = p.MainModule?.FileName ?? ""; } catch { }
                if (Matches(p.ProcessName) || Matches(path))
                    list.Add(new ProcessEntry(p.Id, p.ProcessName, path));
            }
            catch { }
            finally { p.Dispose(); }
        }
        return list.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // ------------------------------------------------------------- registry

    private static readonly string[] RegistryRoots =
    {
        @"HKLM\SOFTWARE\OEM",
        @"HKLM\SOFTWARE\WOW6432Node\OEM",
        @"HKLM\SOFTWARE\Acer",
        @"HKLM\SOFTWARE\WOW6432Node\Acer",
        @"HKCU\SOFTWARE\OEM",
        @"HKCU\SOFTWARE\Acer",
        @"HKLM\HARDWARE\DESCRIPTION\System\BIOS",
    };

    public static string DumpRegistry(bool includeSerials)
    {
        var sb = new StringBuilder();
        foreach (var path in RegistryRoots)
        {
            int slash = path.IndexOf('\\');
            RegistryKey hive = path[..slash] == "HKLM" ? Registry.LocalMachine : Registry.CurrentUser;
            using var key = hive.OpenSubKey(path[(slash + 1)..]);
            if (key == null) { sb.AppendLine($"[{path}] (absent)"); sb.AppendLine(); continue; }
            DumpKey(key, path, sb, includeSerials, 0);
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static void DumpKey(RegistryKey key, string path, StringBuilder sb, bool includeSerials, int depth)
    {
        if (depth > 8) return;
        sb.AppendLine($"[{path}]");
        foreach (var name in key.GetValueNames())
        {
            string text;
            try
            {
                var kind = key.GetValueKind(name);
                object? v = key.GetValue(name);
                text = v switch
                {
                    byte[] b => $"hex:{Convert.ToHexString(b.AsSpan(0, Math.Min(b.Length, 64)))}{(b.Length > 64 ? $"...(+{b.Length - 64} bytes)" : "")}",
                    string[] arr => string.Join(" | ", arr),
                    null => "(null)",
                    _ => v.ToString() ?? "",
                };
                text = $"{kind}: {text}";
            }
            catch (Exception ex) { text = $"(unreadable: {ex.Message})"; }

            if (!includeSerials && (name.Contains("serial", StringComparison.OrdinalIgnoreCase) || name.Contains("uuid", StringComparison.OrdinalIgnoreCase)))
                text = "<redacted>";

            sb.AppendLine($"  \"{(name.Length == 0 ? "@" : name)}\" = {text}");
        }

        foreach (var sub in key.GetSubKeyNames())
        {
            try
            {
                using var sk = key.OpenSubKey(sub);
                if (sk != null) DumpKey(sk, $"{path}\\{sub}", sb, includeSerials, depth + 1);
            }
            catch { }
        }
    }

    // ------------------------------------------------------------ manifest

    public static void WriteManifest(Stream output, List<FileEntry> files, List<ServiceEntry> services, List<ProcessEntry> processes)
    {
        using var w = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = true });
        w.WriteStartObject();

        w.WriteStartArray("files");
        foreach (var f in files)
        {
            w.WriteStartObject();
            w.WriteString("path", f.Path);
            w.WriteNumber("size", f.Size);
            w.WriteString("sha256", f.Sha256);
            w.WriteString("fileVersion", f.FileVersion);
            w.WriteString("productVersion", f.ProductVersion);
            w.WriteString("company", f.Company);
            w.WriteString("product", f.Product);
            w.WriteString("description", f.Description);
            w.WriteString("signer", f.Signer);
            w.WriteEndObject();
        }
        w.WriteEndArray();

        w.WriteStartArray("services");
        foreach (var s in services)
        {
            w.WriteStartObject();
            w.WriteString("name", s.Name);
            w.WriteString("displayName", s.DisplayName);
            w.WriteString("imagePath", s.ImagePath);
            w.WriteNumber("start", s.Start);
            w.WriteNumber("type", s.Type);
            w.WriteString("state", s.State);
            w.WriteString("account", s.Account);
            w.WriteEndObject();
        }
        w.WriteEndArray();

        w.WriteStartArray("processes");
        foreach (var p in processes)
        {
            w.WriteStartObject();
            w.WriteNumber("pid", p.Pid);
            w.WriteString("name", p.Name);
            w.WriteString("path", p.Path);
            w.WriteEndObject();
        }
        w.WriteEndArray();

        w.WriteEndObject();
    }
}
