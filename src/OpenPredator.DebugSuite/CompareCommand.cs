using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using OpenPredator.Core.Backends;
using OpenPredator.Core.Services;

namespace OpenPredator.DebugSuite;

internal static class CompareCommand
{
    // ------------------------------------------------------------------ entry

    public static int Run(string[] paths)
    {
        if (paths.Length == 0)
        {
            Console.WriteLine("OpenPredator DebugSuite: compare (live firmware vs OpenPredator)\n");
            IHardwareBackend backend;
            try { backend = HardwareManager.CreateBestBackend(); }
            catch (Exception ex) { Console.Error.WriteLine($"[error] No usable backend: {ex.Message}"); return 1; }

            if (!ProcessElevation.IsElevated)
                Console.WriteLine("[warn] Not running elevated; WMI reads may fail.\n");

            var snap = new Collector(backend).Collect(out _, $"openpredator-debugsuite {Collector.ToolVersion()}");
            Console.WriteLine(BuildReport(snap));
            return 0;
        }

        var cleanup = new List<string>();
        try
        {
            if (paths.Length == 1)
            {
                string dir = Resolve(paths[0], cleanup);
                var snap = LoadSnapshot(dir);
                if (snap == null) return 1;
                Console.WriteLine(BuildReport(snap));
                return 0;
            }

            if (paths.Length == 2)
            {
                string dirA = Resolve(paths[0], cleanup);
                string dirB = Resolve(paths[1], cleanup);
                var a = LoadSnapshot(dirA);
                var b = LoadSnapshot(dirB);
                if (a == null || b == null) return 1;
                Console.WriteLine(BuildDiff(a, dirA, b, dirB));
                return 0;
            }

            Console.Error.WriteLine("compare takes zero (live), one (dump) or two (diff) arguments.");
            return 1;
        }
        finally
        {
            foreach (var d in cleanup)
                try { Directory.Delete(d, true); } catch { }
        }
    }

    private static string Resolve(string path, List<string> cleanup)
    {
        if (Directory.Exists(path)) return path;
        if (File.Exists(path) && path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            string tmp = Path.Combine(Path.GetTempPath(), "opdbg-" + Guid.NewGuid().ToString("N"));
            ZipFile.ExtractToDirectory(path, tmp);
            cleanup.Add(tmp);
            // Archives hold a single base folder.
            var inner = Directory.GetDirectories(tmp);
            return File.Exists(Path.Combine(tmp, "results.json")) || inner.Length != 1 ? tmp : inner[0];
        }
        throw new FileNotFoundException($"Not a dump folder or zip: {path}");
    }

    private static Snapshot? LoadSnapshot(string dir)
    {
        string p = Path.Combine(dir, "results.json");
        if (!File.Exists(p)) { Console.Error.WriteLine($"[error] {p} not found"); return null; }
        using var fs = File.OpenRead(p);
        return Snapshot.Read(fs);
    }

    // ----------------------------------------------------------------- report

    public static string BuildReport(Snapshot snap)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== OpenPredator DebugSuite report ===");
        sb.AppendLine($"tool     : {snap.Tool}");
        sb.AppendLine($"created  : {snap.CreatedUtc}");
        sb.AppendLine($"model    : {snap.Model}");
        sb.AppendLine($"bios     : {snap.Bios}");
        sb.AppendLine($"os       : {snap.Os}");
        sb.AppendLine($"backend  : {snap.Backend}");
        sb.AppendLine($"elevated : {snap.Elevated}");
        if (snap.WmiInstanceGaming.Length > 0) sb.AppendLine($"wmi inst : {snap.WmiInstanceGaming}");
        sb.AppendLine();

        if (snap.Readings.Count > 0 && snap.Readings.All(r => !r.CallOk))
        {
            sb.AppendLine("!!! EVERY firmware call failed. Nothing below reflects the hardware.");
            sb.AppendLine($"    first error: {snap.Readings[0].Note}");
            sb.AppendLine("    Run the tool elevated (Administrator) and make sure the Acer WMI driver is present.");
            sb.AppendLine();
        }

        AppendSensors(sb, snap);
        AppendMask(sb, snap);
        AppendFanDiagnosis(sb, snap);
        AppendMethodCoverage(sb, snap);
        AppendOtherReadings(sb, snap);

        if (snap.Notes.Count > 0)
        {
            sb.AppendLine("--- Notes ---");
            foreach (var n in snap.Notes) sb.AppendLine($"  {n}");
        }
        return sb.ToString();
    }

    private static string StatusText(Reading r) =>
        !r.CallOk ? "CALL FAILED" : r.Status == 0 ? "ok" : $"status 0x{r.Status:X2}";

    private static string UsedBy(int id)
    {
        var parts = new List<string>();
        if (SensorCatalog.UsedByTelemetry.Contains(id)) parts.Add("telemetry");
        if (SensorCatalog.UsedByProbe.Contains(id)) parts.Add("probe");
        return parts.Count == 0 ? "-" : string.Join("+", parts);
    }

    private static void AppendSensors(StringBuilder sb, Snapshot snap)
    {
        sb.AppendLine("--- GetGamingSysInfo sensors (input = 0x01 | id << 8) ---");
        sb.AppendLine("  id  name                          raw                 status        value  used by OpenPredator");
        var any = false;
        for (int id = 1; id <= 32; id++)
        {
            var r = snap.Find("GetGamingSysInfo", SensorCatalog.InputFor(id));
            if (r == null) continue;
            any = true;
            // Ids above the known enum are shown only when they report a real value.
            if (id > SensorCatalog.MaxId && !(r.CallOk && r.Status == 0 && r.Value16 != 0)) continue;
            sb.AppendLine($"  {id,2}  {SensorCatalog.NameOf(id),-28}  {Text.Hex(r.Raw)}  {StatusText(r),-12}  {r.Value16,5}  {UsedBy(id)}");
        }
        if (!any) sb.AppendLine("  (no GetGamingSysInfo readings in this snapshot)");
        sb.AppendLine();
    }

    private static HashSet<int> IdsFromBits(ulong bits, int maxBits)
    {
        var set = new HashSet<int>();
        for (int n = 0; n < maxBits; n++)
            if ((bits & (1UL << n)) != 0) set.Add(n + 1); // bit n = sensor id n+1
        return set;
    }

    private static string IdList(IEnumerable<int> ids) =>
        string.Join(",", ids.OrderBy(i => i)) is { Length: > 0 } s ? s : "(none)";

    private static void AppendMask(StringBuilder sb, Snapshot snap)
    {
        sb.AppendLine("--- Supported-sensor mask GetGamingSysInfo(0x00) ---");
        var mask = snap.Find("GetGamingSysInfo", 0);
        if (mask == null) { sb.AppendLine("  not read\n"); return; }

        sb.AppendLine($"  raw = {Text.Hex(mask.Raw)}  status = 0x{mask.Status:X2}  callOk = {mask.CallOk}");

        var oldDecode = IdsFromBits((mask.Raw >> 8) & 0xFFFF, 16);                // what CapabilityProbe used before the fix
        var currentDecode = IdsFromBits(mask.Raw >> 24, 32);                       // CapabilityProbe now, same as OpenSense
        // Unsupported sensors also answer status 0 with value 0, so only sensors reporting a non-zero value count as present.
        var withValue = new HashSet<int>();
        for (int id = 1; id <= SensorCatalog.MaxId; id++)
        {
            var r = snap.Find("GetGamingSysInfo", SensorCatalog.InputFor(id));
            if (r != null && r.CallOk && r.Status == 0 && r.Value16 != 0) withValue.Add(id);
        }

        sb.AppendLine($"  current decode (raw >> 24)              -> ids {IdList(currentDecode)}");
        sb.AppendLine($"  old decode ((raw >> 8) & 0xFFFF)        -> ids {IdList(oldDecode)}");
        sb.AppendLine($"  ids reporting a non-zero value right now -> ids {IdList(withValue)}");
        sb.AppendLine($"  current decode covers every sensor with a value: {(withValue.IsSubsetOf(currentDecode) ? "yes" : "NO")}   old decode: {(withValue.IsSubsetOf(oldDecode) ? "yes" : "NO")}");
        sb.AppendLine("  (a listed sensor reading 0 is fine, e.g. an idle fan; a sensor with a value that is not listed means the decode is wrong)\n");
    }

    private static void AppendFanDiagnosis(StringBuilder sb, Snapshot snap)
    {
        sb.AppendLine("--- Fan RPM diagnosis ---");
        var fanIds = new[] { 2, 4, 5, 6, 8, 9 };
        bool anyRead = false;

        // Sensors missing from the firmware's list do not exist on this laptop, even though they answer "OK, 0".
        var mask = snap.Find("GetGamingSysInfo", 0);
        bool maskKnown = mask != null && mask.CallOk && mask.Status == 0;
        var listed = maskKnown ? IdsFromBits(mask!.Raw >> 24, 32) : new HashSet<int>();

        foreach (int id in fanIds)
        {
            var r = snap.Find("GetGamingSysInfo", SensorCatalog.InputFor(id));
            if (r == null) continue;
            anyRead = true;

            if (maskKnown && !listed.Contains(id))
            {
                sb.AppendLine($"  id {id} {SensorCatalog.NameOf(id),-28} not on this laptop (not in the firmware's sensor list)");
                continue;
            }

            string verdict;
            if (!r.CallOk) verdict = "WMI call failed, value meaningless";
            else if (r.Status != 0) verdict = "firmware reports the sensor unavailable (OpenPredator now shows N/A)";
            else if (r.Value16 == 0) verdict = "status OK but 0 RPM: fan stopped, or the EC tachometer reads 0 below a threshold";
            else verdict = $"{r.Value16} RPM";

            string ratePart = "";
            int rateId = id switch { 2 => 12, 4 => 13, 8 => 14, 5 => 15, 6 => 16, 9 => 17, _ => 0 };
            var rate = rateId > 0 ? snap.Find("GetGamingSysInfo", SensorCatalog.InputFor(rateId)) : null;
            if (rate != null && rate.CallOk && rate.Status == 0)
            {
                ratePart = $"  | fan rate id {rateId} = {rate.Value16}";
                if (r.CallOk && r.Status == 0 && r.Value16 == 0 && rate.Value16 > 0)
                    ratePart += "  <- RPM reads 0 while the rate sensor is non-zero: the fan is probably spinning (this is the issue #2 pattern)";
            }
            sb.AppendLine($"  id {id} {SensorCatalog.NameOf(id),-28} {verdict}{ratePart}");
        }
        if (!anyRead) sb.AppendLine("  (no fan sensors read)");
        sb.AppendLine();
    }

    private static void AppendMethodCoverage(StringBuilder sb, Snapshot snap)
    {
        sb.AppendLine("--- WMI method coverage (firmware BMOF vs OpenPredator) ---");
        if (snap.GamingMethods.Count == 0 && snap.GenericMethods.Count == 0)
        {
            sb.AppendLine("  BMOF methods unavailable in this snapshot (run elevated, or the Acer WMI classes are absent).\n");
            return;
        }

        void Section(string title, Dictionary<string, uint> advertised, IReadOnlySet<string> implemented)
        {
            var unused = advertised.Where(k => !implemented.Contains(k.Key)).OrderBy(k => k.Value).ToList();
            var missing = implemented.Where(m => !advertised.ContainsKey(m)).OrderBy(m => m).ToList();

            sb.AppendLine($"  {title}: firmware advertises {advertised.Count} methods, OpenPredator uses {implemented.Count - missing.Count}");
            if (unused.Count > 0)
            {
                sb.AppendLine("    advertised but not used by OpenPredator:");
                foreach (var u in unused) sb.AppendLine($"      id {u.Value,3}  {u.Key}");
            }
            if (missing.Count > 0)
            {
                sb.AppendLine("    used by OpenPredator but NOT advertised by this firmware (calls will fail):");
                foreach (var m in missing) sb.AppendLine($"      {m}");
            }
            if (unused.Count == 0 && missing.Count == 0) sb.AppendLine("    exact match");
        }

        Section("AcerGamingFunction", snap.GamingMethods, ImplementedMethods.Gaming);
        Section("APGeAction", snap.GenericMethods, ImplementedMethods.Generic);
        sb.AppendLine();
    }

    private static void AppendOtherReadings(StringBuilder sb, Snapshot snap)
    {
        sb.AppendLine("--- Other getters ---");
        var others = snap.Readings.Where(r => r.Method != "GetGamingSysInfo").ToList();
        if (others.Count == 0) { sb.AppendLine("  none\n"); return; }

        var rejected = others.Where(r => r.Note.Contains(Collector.NoAnswerMarker, StringComparison.Ordinal)).ToList();
        var failedCalls = others.Where(r => !r.CallOk && !rejected.Contains(r)).ToList();
        if (failedCalls.Count > 0)
            sb.AppendLine($"  {failedCalls.Count} of {others.Count} calls failed (first: {failedCalls[0].Method}: {failedCalls[0].Note})");
        foreach (var r in rejected)
            sb.AppendLine($"  {r.Method,-24} no answer to input 0: unsupported on this model, or it needs a specific input");

        foreach (var r in others.Where(r => r.CallOk && !rejected.Contains(r)))
        {
            // Misc-setting sweep is long; show only ids that answered with something.
            if (r.Method == "GetGamingMiscSetting" && r.Raw == 0) continue;
            string input = r.Method == "GetGamingMiscSetting" ? $"id 0x{r.Input:X2}" : $"in 0x{r.Input:X}";
            sb.AppendLine($"  {r.Method,-24} {input,-12} {Text.Hex(r.Raw)}  status 0x{r.Status:X2}{(r.Note.Length > 0 ? "  // " + r.Note : "")}");
        }
        sb.AppendLine("  (GetGamingMiscSetting ids that returned 0 are hidden)\n");
    }

    // ------------------------------------------------------------------- diff

    private static string BuildDiff(Snapshot a, string dirA, Snapshot b, string dirB)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== OpenPredator DebugSuite diff ===");
        sb.AppendLine($"A: {a.Model} | BIOS {a.Bios} | {Path.GetFileName(dirA)}");
        sb.AppendLine($"B: {b.Model} | BIOS {b.Bios} | {Path.GetFileName(dirB)}\n");

        sb.AppendLine("--- Sensors (status/value) ---");
        sb.AppendLine("  id  name                          A                  B");
        for (int id = 0; id <= 32; id++)
        {
            var ra = a.Find("GetGamingSysInfo", id == 0 ? 0 : SensorCatalog.InputFor(id));
            var rb = b.Find("GetGamingSysInfo", id == 0 ? 0 : SensorCatalog.InputFor(id));
            if (ra == null && rb == null) continue;
            string Fmt(Reading? r) => r == null ? "-" : id == 0 ? Text.Hex(r.Raw) : !r.CallOk ? "call failed" : r.Status == 0 ? $"ok {r.Value16}" : $"status 0x{r.Status:X2}";
            string fa = Fmt(ra), fb = Fmt(rb);
            bool interesting = id <= SensorCatalog.MaxId || fa.StartsWith("ok") || fb.StartsWith("ok");
            if (!interesting) continue;
            string name = id == 0 ? "supported-sensor mask" : SensorCatalog.NameOf(id);
            sb.AppendLine($"  {id,2}  {name,-28}  {fa,-17}  {fb,-17}{(fa.Split(' ')[0] != fb.Split(' ')[0] ? "  <- differs" : "")}");
        }
        sb.AppendLine();

        void MethodDiff(string title, Dictionary<string, uint> ma, Dictionary<string, uint> mb)
        {
            var onlyA = ma.Keys.Except(mb.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(k => k).ToList();
            var onlyB = mb.Keys.Except(ma.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(k => k).ToList();
            var idDiff = ma.Where(k => mb.TryGetValue(k.Key, out var v) && v != k.Value).Select(k => $"{k.Key}: A={k.Value} B={mb[k.Key]}").ToList();
            sb.AppendLine($"  {title}: A {ma.Count} methods, B {mb.Count} methods");
            if (onlyA.Count > 0) sb.AppendLine($"    only in A: {string.Join(", ", onlyA)}");
            if (onlyB.Count > 0) sb.AppendLine($"    only in B: {string.Join(", ", onlyB)}");
            foreach (var d in idDiff) sb.AppendLine($"    different WmiMethodId: {d}");
            if (onlyA.Count == 0 && onlyB.Count == 0 && idDiff.Count == 0) sb.AppendLine("    identical");
        }

        sb.AppendLine("--- WMI methods ---");
        MethodDiff("AcerGamingFunction", a.GamingMethods, b.GamingMethods);
        MethodDiff("APGeAction", a.GenericMethods, b.GenericMethods);
        sb.AppendLine();

        sb.AppendLine("--- ACPI tables ---");
        var ta = HashDir(Path.Combine(dirA, "acpi"));
        var tb = HashDir(Path.Combine(dirB, "acpi"));
        foreach (var name in ta.Keys.Union(tb.Keys).OrderBy(k => k))
        {
            ta.TryGetValue(name, out var ia);
            tb.TryGetValue(name, out var ib);
            string state = ia == default ? "only in B" : ib == default ? "only in A" : ia.Hash == ib.Hash ? "identical" : "DIFFERENT";
            sb.AppendLine($"  {name,-12} A {(ia == default ? "-" : ia.Size.ToString()),7}  B {(ib == default ? "-" : ib.Size.ToString()),7}  {state}");
        }
        if (ta.Count == 0 && tb.Count == 0) sb.AppendLine("  (no acpi/ folders in either dump)");

        return sb.ToString();
    }

    private static Dictionary<string, (long Size, string Hash)> HashDir(string dir)
    {
        var map = new Dictionary<string, (long, string)>();
        if (!Directory.Exists(dir)) return map;
        foreach (var f in Directory.GetFiles(dir, "*.aml"))
            map[Path.GetFileNameWithoutExtension(f)] = (new FileInfo(f).Length, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))));
        return map;
    }
}
