using System.Text;
using System.Text.Json;

namespace OpenPredator.DebugSuite;

/// <summary>One raw firmware read (a Get* WMI call). Never produced by a setter.</summary>
public sealed record Reading(string Class, string Method, ulong Input, ulong Raw, bool CallOk, string Note)
{
    /// <summary>Bits 0-7 of the 64-bit result. 0 = OK for the GetGamingSysInfo family.</summary>
    public int Status => (int)(Raw & 0xFF);
    /// <summary>Bits 8-23 of the 64-bit result.</summary>
    public int Value16 => (int)((Raw >> 8) & 0xFFFF);
}

public sealed record Snapshot
{
    public string Tool { get; init; } = "";
    public string CreatedUtc { get; init; } = "";
    public string Os { get; init; } = "";
    public string Backend { get; init; } = "";
    public bool Elevated { get; init; }
    public string Model { get; init; } = "";
    public string Bios { get; init; } = "";
    public string WmiInstanceGaming { get; init; } = "";
    public string WmiInstanceGeneric { get; init; } = "";
    public List<Reading> Readings { get; init; } = new();
    public Dictionary<string, uint> GamingMethods { get; init; } = new();
    public Dictionary<string, uint> GenericMethods { get; init; } = new();
    public List<string> Notes { get; init; } = new();

    public Reading? Find(string method, ulong input) =>
        Readings.FirstOrDefault(r => r.Method == method && r.Input == input);

    public void Write(Stream output)
    {
        using var w = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = true });
        w.WriteStartObject();
        w.WriteString("tool", Tool);
        w.WriteString("createdUtc", CreatedUtc);
        w.WriteString("os", Os);
        w.WriteString("backend", Backend);
        w.WriteBoolean("elevated", Elevated);
        w.WriteString("model", Model);
        w.WriteString("bios", Bios);
        w.WriteString("wmiInstanceGaming", WmiInstanceGaming);
        w.WriteString("wmiInstanceGeneric", WmiInstanceGeneric);

        w.WriteStartArray("readings");
        foreach (var r in Readings)
        {
            w.WriteStartObject();
            w.WriteString("class", r.Class);
            w.WriteString("method", r.Method);
            w.WriteString("input", $"0x{r.Input:X}");
            w.WriteString("raw", $"0x{r.Raw:X16}");
            w.WriteNumber("status", r.Status);
            w.WriteNumber("value16", r.Value16);
            w.WriteBoolean("callOk", r.CallOk);
            w.WriteString("note", r.Note);
            w.WriteEndObject();
        }
        w.WriteEndArray();

        WriteMap(w, "gamingMethods", GamingMethods);
        WriteMap(w, "genericMethods", GenericMethods);

        w.WriteStartArray("notes");
        foreach (var n in Notes) w.WriteStringValue(n);
        w.WriteEndArray();
        w.WriteEndObject();
    }

    private static void WriteMap(Utf8JsonWriter w, string name, Dictionary<string, uint> map)
    {
        w.WriteStartObject(name);
        foreach (var kv in map.OrderBy(k => k.Value)) w.WriteNumber(kv.Key, kv.Value);
        w.WriteEndObject();
    }

    public static Snapshot Read(Stream input)
    {
        using var doc = JsonDocument.Parse(input);
        var root = doc.RootElement;

        string Str(string n) => root.TryGetProperty(n, out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : "";

        var snap = new Snapshot
        {
            Tool = Str("tool"),
            CreatedUtc = Str("createdUtc"),
            Os = Str("os"),
            Backend = Str("backend"),
            Elevated = root.TryGetProperty("elevated", out var el) && el.ValueKind == JsonValueKind.True,
            Model = Str("model"),
            Bios = Str("bios"),
            WmiInstanceGaming = Str("wmiInstanceGaming"),
            WmiInstanceGeneric = Str("wmiInstanceGeneric"),
        };

        if (root.TryGetProperty("readings", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in arr.EnumerateArray())
            {
                snap.Readings.Add(new Reading(
                    e.GetProperty("class").GetString() ?? "",
                    e.GetProperty("method").GetString() ?? "",
                    ParseHex(e.GetProperty("input").GetString()),
                    ParseHex(e.GetProperty("raw").GetString()),
                    e.GetProperty("callOk").GetBoolean(),
                    e.GetProperty("note").GetString() ?? ""));
            }
        }

        ReadMap(root, "gamingMethods", snap.GamingMethods);
        ReadMap(root, "genericMethods", snap.GenericMethods);

        if (root.TryGetProperty("notes", out var notes) && notes.ValueKind == JsonValueKind.Array)
            foreach (var n in notes.EnumerateArray()) snap.Notes.Add(n.GetString() ?? "");

        return snap;
    }

    private static void ReadMap(JsonElement root, string name, Dictionary<string, uint> target)
    {
        if (root.TryGetProperty(name, out var obj) && obj.ValueKind == JsonValueKind.Object)
            foreach (var p in obj.EnumerateObject()) target[p.Name] = p.Value.GetUInt32();
    }

    private static ulong ParseHex(string? s)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        return ulong.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out var v) ? v : 0;
    }
}

/// <summary>Sensor ids of the GetGamingSysInfo family, taken from Acer's own PredatorSense enum.</summary>
public static class SensorCatalog
{
    public const int MaxId = 17;

    public static readonly IReadOnlyDictionary<int, string> Names = new Dictionary<int, string>
    {
        [1] = "CPU temperature",
        [2] = "CPU fan speed",
        [3] = "System temperature",
        [4] = "System fan speed",
        [5] = "System fan speed (external)",
        [6] = "GPU1 fan speed",
        [7] = "System2 temperature",
        [8] = "System2 fan speed",
        [9] = "GPU2 fan speed",
        [10] = "GPU1 temperature",
        [11] = "GPU2 temperature",
        [12] = "CPU fan rate",
        [13] = "System fan rate",
        [14] = "System2 fan rate",
        [15] = "System external fan rate",
        [16] = "GPU1 fan rate",
        [17] = "GPU2 fan rate",
    };

    /// <summary>Sensor ids OpenPredator reads for telemetry (Telemetry.cs).</summary>
    public static readonly IReadOnlySet<int> UsedByTelemetry = new HashSet<int> { 1, 2, 3, 4, 6, 10 };

    /// <summary>Sensor ids touched by CapabilityProbe (mask bits / fallback probe).</summary>
    public static readonly IReadOnlySet<int> UsedByProbe = new HashSet<int> { 2, 4, 5, 6 };

    public static bool IsFan(int id) => id is 2 or 4 or 5 or 6 or 8 or 9;
    public static bool IsRate(int id) => id is >= 12 and <= 17;

    public static ulong InputFor(int id) => 1UL | ((ulong)id << 8); // same layout as SysInfoWire.Query, for ids Core does not name

    public static string NameOf(int id) => Names.TryGetValue(id, out var n) ? n : "(unknown)";
}

/// <summary>WMI methods OpenPredator calls today, collected from src/OpenPredator.Core/Hardware.</summary>
public static class ImplementedMethods
{
    public static readonly IReadOnlySet<string> Gaming = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "GetGamingSysInfo", "GetGamingMiscSetting", "SetGamingMiscSetting",
        "GetGamingFanBehavior", "SetGamingFanBehavior", "SetGamingFanSpeed",
        "GetGamingFanTable", "SetGamingFanTable",
        "GetGamingProfile", "SetGamingProfile",
        "SetGamingLEDColor", "SetGamingLEDBehavior", "SetGamingKBBacklight", "SetGamingRgbKb",
    };

    public static readonly IReadOnlySet<string> Generic = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "GetFunction", "SetFunction",
    };
}

internal static class Text
{
    public static string Hex(ulong v) => $"0x{v:X16}";

    public static string Sanitize(string s)
    {
        var sb = new StringBuilder();
        foreach (char c in s)
            sb.Append(char.IsLetterOrDigit(c) ? c : '_');
        string r = sb.ToString();
        while (r.Contains("__")) r = r.Replace("__", "_");
        r = r.Trim('_');
        return r.Length == 0 ? "unknown" : r;
    }
}
