using System.Runtime.InteropServices;
using System.Text;

namespace OpenPredator.DebugSuite;

/// <summary>Raw SMBIOS and ACPI table access (Windows firmware-table API, Linux sysfs).</summary>
internal static class FirmwareTables
{
    private const uint SigRsmb = 0x52534D42; // 'RSMB'
    private const uint SigAcpi = 0x41435049; // 'ACPI'

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetSystemFirmwareTable(uint providerSignature, uint tableId, byte[]? buffer, uint bufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint EnumSystemFirmwareTables(uint providerSignature, byte[]? buffer, uint bufferSize);

    private static byte[]? ReadWindowsTable(uint provider, uint id)
    {
        uint size = GetSystemFirmwareTable(provider, id, null, 0);
        if (size == 0) return null;
        var buf = new byte[size];
        uint read = GetSystemFirmwareTable(provider, id, buf, size);
        if (read == 0) return null;
        if (read < size) Array.Resize(ref buf, (int)read);
        return buf;
    }

    /// <summary>Returns the raw SMBIOS blob. On Windows this includes the 8-byte RawSMBIOSData header.</summary>
    public static (byte[]? Data, int StructStart, string Source) ReadSmbios()
    {
        if (OperatingSystem.IsWindows())
        {
            var data = ReadWindowsTable(SigRsmb, 0);
            return (data, 8, "GetSystemFirmwareTable('RSMB')");
        }
        if (OperatingSystem.IsLinux())
        {
            const string path = "/sys/firmware/dmi/tables/DMI";
            try { return (File.ReadAllBytes(path), 0, path); }
            catch { return (null, 0, path); }
        }
        return (null, 0, "unsupported platform");
    }

    /// <summary>Returns every ACPI table as (signature, bytes). Duplicate signatures (multiple SSDTs) are numbered.</summary>
    public static List<(string Name, byte[] Data)> ReadAcpiTables(List<string> notes)
    {
        var result = new List<(string, byte[])>();

        if (OperatingSystem.IsWindows())
        {
            uint listSize = EnumSystemFirmwareTables(SigAcpi, null, 0);
            if (listSize == 0) { notes.Add("EnumSystemFirmwareTables('ACPI') returned nothing"); return result; }
            var list = new byte[listSize];
            listSize = EnumSystemFirmwareTables(SigAcpi, list, listSize);

            // Windows resolves a table by signature only: every SSDT in the list returns the first SSDT again.
            // Keep one copy per distinct content and say how many were listed.
            var listed = new Dictionary<string, int>();
            var firstBytes = new Dictionary<string, byte[]>();
            for (int i = 0; i + 4 <= listSize; i += 4)
            {
                uint id = BitConverter.ToUInt32(list, i);
                string sig = Encoding.ASCII.GetString(list, i, 4);
                listed[sig] = listed.TryGetValue(sig, out int n) ? n + 1 : 1;

                var data = ReadWindowsTable(SigAcpi, id);
                if (data == null) { notes.Add($"ACPI table {sig}: read failed"); continue; }

                if (firstBytes.TryGetValue(sig, out var first))
                {
                    if (first.AsSpan().SequenceEqual(data)) continue; // same bytes again, not a new table
                    result.Add(($"{sig}-{listed[sig]}", data));
                }
                else
                {
                    firstBytes[sig] = data;
                    result.Add((sig, data));
                }
            }

            foreach (var kv in listed.Where(k => k.Value > 1))
                notes.Add($"ACPI {kv.Key}: Windows lists {kv.Value} tables but only returns the first one for every entry. The others need Linux (/sys/firmware/acpi/tables) or acpidump.");
            return result;
        }

        if (OperatingSystem.IsLinux())
        {
            const string dir = "/sys/firmware/acpi/tables";
            if (!Directory.Exists(dir)) { notes.Add($"{dir} missing"); return result; }
            foreach (var f in Directory.GetFiles(dir))
            {
                try { result.Add((Path.GetFileName(f), File.ReadAllBytes(f))); }
                catch (Exception ex) { notes.Add($"{f}: {ex.Message}"); }
            }
            const string dyn = dir + "/dynamic";
            if (Directory.Exists(dyn))
                foreach (var f in Directory.GetFiles(dyn))
                {
                    try { result.Add(($"dynamic_{Path.GetFileName(f)}", File.ReadAllBytes(f))); }
                    catch (Exception ex) { notes.Add($"{f}: {ex.Message}"); }
                }
        }
        return result;
    }

    /// <summary>
    /// Overwrites serial numbers, asset tags and the system UUID inside a raw SMBIOS blob.
    /// String lengths are preserved so the table still parses. Returns the number of fields redacted.
    /// </summary>
    public static int RedactSmbios(byte[] buf, int start)
    {
        int redacted = 0;
        int offset = start;

        while (offset + 4 <= buf.Length)
        {
            byte type = buf[offset];
            byte length = buf[offset + 1];
            if (length < 4 || offset + length > buf.Length) break;

            int strStart = offset + length;

            // Fields holding string indexes that identify the unit: (type -> offsets of the string index byte)
            int[] fields = type switch
            {
                1 => new[] { 7 },            // System: serial number
                2 => new[] { 7, 8 },         // Baseboard: serial, asset tag
                3 => new[] { 7, 8 },         // Chassis: serial, asset tag
                4 => new[] { 0x20, 0x21 },   // Processor: serial, asset tag
                17 => new[] { 0x18, 0x19 },  // Memory device: serial, asset tag
                22 => new[] { 7 },           // Portable battery: serial
                _ => Array.Empty<int>(),
            };

            foreach (int f in fields)
            {
                if (f >= length) continue;
                int idx = buf[offset + f];
                if (idx == 0) continue;
                if (RedactString(buf, strStart, idx)) redacted++;
            }

            if (type == 1 && length >= 24)
            {
                Array.Clear(buf, offset + 8, 16); // UUID
                redacted++;
            }

            // Advance past the string-set (terminated by a double NUL)
            int p = strStart;
            while (p + 1 < buf.Length && !(buf[p] == 0 && buf[p + 1] == 0)) p++;
            offset = p + 2;
            if (type == 127) break;
        }

        return redacted;
    }

    private static bool RedactString(byte[] buf, int strStart, int index)
    {
        int p = strStart;
        for (int i = 1; i < index; i++)
        {
            while (p < buf.Length && buf[p] != 0) p++;
            p++;
            if (p >= buf.Length) return false;
        }

        bool any = false;
        while (p < buf.Length && buf[p] != 0)
        {
            buf[p++] = (byte)'X';
            any = true;
        }
        return any;
    }
}
