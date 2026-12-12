using System.Reflection;
using Microsoft.Win32;
using OpenPredator.Core.Backends;
using OpenPredator.Core.Backends.Linux;
using OpenPredator.Core.Models;
using OpenPredator.Core.Services;

namespace OpenPredator.DebugSuite;

/// <summary>
/// Performs read-only firmware queries. Only Get* WMI methods are ever invoked.
/// </summary>
public sealed class Collector
{
    private static readonly HashSet<string> HandledGetters = new(StringComparer.OrdinalIgnoreCase)
    {
        "GetGamingSysInfo", "GetGamingMiscSetting", "GetGamingFanTable", "GetGamingFanBehavior",
        "GetGamingProfile", "GetGamingFanSpeed", "GetFunction",
    };

    private readonly IHardwareBackend _backend;

    public Collector(IHardwareBackend backend) => _backend = backend;

    public string BackendName => _backend.BackendName;

    /// <summary>Invokes one getter. Refuses anything not starting with "Get".</summary>
    public Reading Call(string cls, string method, ulong input, string note = "")
    {
        if (!method.StartsWith("Get", StringComparison.Ordinal))
            throw new InvalidOperationException($"DebugSuite only calls getters, refused: {method}");

        bool callOk;
        string callNote = note;
        ulong raw;
        try
        {
            if (OperatingSystem.IsWindows()) NativeWmi.LastError = "None";

            callOk = cls == "APGeAction"
                ? _backend.TryInvokeGenericMethodSync(method, input, out raw)
                : _backend.TryInvokeGamingFunctionSync(method, input, out raw);

            if (!callOk && OperatingSystem.IsWindows())
            {
                string err = NativeWmi.LastError;
                callNote = string.IsNullOrEmpty(note) ? err : $"{note}; {err}";
            }
        }
        catch (Exception ex)
        {
            callOk = false;
            raw = 0;
            callNote = string.IsNullOrEmpty(note) ? ex.Message : $"{note}; {ex.Message}";
        }

        return new Reading(cls, method, input, raw, callOk, callNote);
    }

    /// <summary>Marker used in Reading.Note for probes the firmware rejected because input 0 is not a valid argument.</summary>
    public const string NoAnswerMarker = "no usable answer to input 0";

    /// <summary>
    /// Probes an advertised getter whose input format is unknown with input 0. WBEM_E_INVALID_PARAMETER (0x80041008)
    /// only means 0 is the wrong argument, so it is recorded as "needs a specific input" instead of a failed call.
    /// </summary>
    private Reading ProbeUnknownGetter(string cls, string method)
    {
        var r = Call(cls, method, 0, "advertised getter, probed with input 0");
        if (!r.CallOk && r.Note.Contains("0x80041008", StringComparison.Ordinal))
            return r with { Note = $"advertised getter; {NoAnswerMarker}: rejected as invalid parameter" };
        if (r.CallOk && r.Status != 0)
            return r with { Note = $"advertised getter; {NoAnswerMarker} (status 0x{r.Status:X2})" };
        return r;
    }

    /// <summary>Reads one sensor id through GetGamingSysInfo.</summary>
    private Reading ReadSensor(int id) =>
        Call("AcerGamingFunction", "GetGamingSysInfo", SensorCatalog.InputFor(id), $"sensor {id}: {SensorCatalog.NameOf(id)}");

    public Snapshot Collect(out List<(string Name, byte[] Data)> bmofBlobs, string tool)
    {
        bmofBlobs = ReadBmofBlobs(out string bmofError);

        var gaming = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        var generic = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        var notes = new List<string>();

        if (bmofBlobs.Count == 0) notes.Add($"No BMOF blobs read: {bmofError}");
        foreach (var (name, data) in bmofBlobs)
        {
            if (BmofReader.TryParseBlob(data, out var g, out var ge, out string err))
            {
                foreach (var kv in g) gaming[kv.Key] = kv.Value;
                foreach (var kv in ge) generic[kv.Key] = kv.Value;
                notes.Add($"BMOF '{name}': {g.Count} AcerGamingFunction + {ge.Count} APGeAction methods");
            }
            else
            {
                notes.Add($"BMOF '{name}': not an Acer gaming MOF ({err})");
            }
        }

        var snap = new Snapshot
        {
            Tool = tool,
            CreatedUtc = DateTime.UtcNow.ToString("o"),
            Os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            Backend = _backend.BackendName,
            Elevated = ProcessElevation.IsElevated,
            WmiInstanceGaming = OperatingSystem.IsWindows() ? NativeWmi.GamingInstancePath : "",
            WmiInstanceGeneric = OperatingSystem.IsWindows() ? NativeWmi.GenericInstancePath : "",
            Notes = notes,
        };
        foreach (var kv in gaming) snap.GamingMethods[kv.Key] = kv.Value;
        foreach (var kv in generic) snap.GenericMethods[kv.Key] = kv.Value;

        (string model, string bios) = ReadIdentity();
        var withIdentity = snap with { Model = model, Bios = bios };

        // Make the instance paths reflect the resolved ones after the first call below.
        bool known(string m, bool isGeneric) =>
            (isGeneric ? withIdentity.GenericMethods : withIdentity.GamingMethods).Count == 0
            || (isGeneric ? withIdentity.GenericMethods : withIdentity.GamingMethods).ContainsKey(m);

        var rs = withIdentity.Readings;

        // 1. GetGamingSysInfo: raw low-byte sub-functions (0 = supported-sensor mask) and every sensor id.
        if (known("GetGamingSysInfo", false))
        {
            for (ulong sub = 0; sub <= 0x0F; sub++)
                rs.Add(Call("AcerGamingFunction", "GetGamingSysInfo", sub, sub == 0 ? "supported-sensor mask" : "sub-function"));

            for (int id = 1; id <= 32; id++)
                rs.Add(ReadSensor(id));
        }

        // 2. Misc settings (documented ids: 9 dGPU, 0x0A supported modes, 0x0B current mode).
        if (known("GetGamingMiscSetting", false))
            for (ulong id = 0; id <= 0x20; id++)
                rs.Add(Call("AcerGamingFunction", "GetGamingMiscSetting", id));

        // 3. Other getters OpenPredator already uses, input 0.
        foreach (var m in new[] { "GetGamingFanBehavior", "GetGamingFanTable", "GetGamingProfile" })
            if (known(m, false)) rs.Add(Call("AcerGamingFunction", m, 0));

        // 4. GetGamingFanSpeed is not used by OpenPredator; probe the fan selectors OpenPredator writes (1 = CPU, 2/4 = GPU).
        if (withIdentity.GamingMethods.ContainsKey("GetGamingFanSpeed"))
            foreach (ulong sel in new ulong[] { 1, 2, 3, 4 })
                rs.Add(Call("AcerGamingFunction", "GetGamingFanSpeed", sel, "fan selector"));

        // 5. APGeAction.GetFunction queries OpenPredator uses (CoolBoost, keyboard backlight timeout).
        if (known("GetFunction", true))
        {
            rs.Add(Call("APGeAction", "GetFunction", 0x0207, "CoolBoost query"));
            rs.Add(Call("APGeAction", "GetFunction", 1UL | (132UL << 8) | 0x80000UL, "keyboard backlight/timeout query (hotkey 132)"));
        }

        // 6. Every other Get* the firmware advertises, input 0 (unknown semantics, informational only).
        foreach (var m in withIdentity.GamingMethods.Keys.Where(k => k.StartsWith("Get", StringComparison.OrdinalIgnoreCase) && !HandledGetters.Contains(k)).OrderBy(k => k))
            rs.Add(ProbeUnknownGetter("AcerGamingFunction", m));
        foreach (var m in withIdentity.GenericMethods.Keys.Where(k => k.StartsWith("Get", StringComparison.OrdinalIgnoreCase) && !HandledGetters.Contains(k)).OrderBy(k => k))
            rs.Add(ProbeUnknownGetter("APGeAction", m));

        // What OpenPredator itself would display, so it can be compared with the raw readings above.
        try
        {
            var view = _backend.GetSensorDataAsync().GetAwaiter().GetResult();
            withIdentity.Notes.Add($"OpenPredator telemetry shows: CPU fan {SensorData.FormatRpm(view.CpuFanRpm)}, GPU fan {SensorData.FormatRpm(view.GpuFanRpm)}, system fan {SensorData.FormatRpm(view.SystemFanRpm)}, CPU {view.CpuTemperature} C, GPU {view.GpuTemperature} C, system {view.SystemTemperature} C");
        }
        catch (Exception ex)
        {
            withIdentity.Notes.Add($"OpenPredator telemetry failed: {ex.Message}");
        }

        return withIdentity with
        {
            WmiInstanceGaming = OperatingSystem.IsWindows() ? NativeWmi.GamingInstancePath : "",
            WmiInstanceGeneric = OperatingSystem.IsWindows() ? NativeWmi.GenericInstancePath : "",
        };
    }

    private static List<(string Name, byte[] Data)> ReadBmofBlobs(out string error)
    {
        var list = new List<(string, byte[])>();
        error = "";

        if (OperatingSystem.IsWindows())
        {
            foreach (var (instance, data) in NativeWmi.EnumerateByteArrayProperty("MSWmi_MofData", "BinaryMofData", out error))
                list.Add((instance, data));
            return list;
        }

        if (OperatingSystem.IsLinux())
        {
            const string root = "/sys/bus/wmi/devices";
            if (!Directory.Exists(root)) { error = $"{root} missing"; return list; }
            foreach (var dir in Directory.GetDirectories(root))
            {
                string f = Path.Combine(dir, "bmof");
                if (!File.Exists(f)) continue;
                try { list.Add((Path.GetFileName(dir), File.ReadAllBytes(f))); }
                catch (Exception ex) { error = ex.Message; }
            }
            return list;
        }

        error = "unsupported platform";
        return list;
    }

    private static (string Model, string Bios) ReadIdentity()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var smbios = SmbiosReader.GetSystemInfo();
                string model = $"{smbios.Manufacturer} {smbios.ProductName}".Trim();
                if (!string.IsNullOrWhiteSpace(smbios.Family)) model += $" (family: {smbios.Family})";
                string bios = "";
                using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
                if (key != null) bios = $"{key.GetValue("BIOSVersion")} {key.GetValue("BIOSReleaseDate")}".Trim();
                return (model, bios);
            }

            if (OperatingSystem.IsLinux())
            {
                string Read(string f) { try { return File.ReadAllText($"/sys/class/dmi/id/{f}").Trim(); } catch { return ""; } }
                return ($"{Read("sys_vendor")} {Read("product_name")} (family: {Read("product_family")})".Trim(),
                        $"{Read("bios_version")} {Read("bios_date")}".Trim());
            }
        }
        catch { }

        return ("", "");
    }

    public static string ToolVersion() =>
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "unknown";
}
