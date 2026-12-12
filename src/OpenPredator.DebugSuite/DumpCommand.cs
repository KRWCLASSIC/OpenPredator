using System.IO.Compression;
using OpenPredator.Core.Backends;
using OpenPredator.Core.Hardware;
using OpenPredator.Core.Services;

namespace OpenPredator.DebugSuite;

public sealed record DumpOptions(
    string? OutDir,
    bool IncludeSerials,
    bool BundleBinaries,
    bool SkipArtifacts,
    bool NoZip);

internal static class DumpCommand
{
    public static int Run(DumpOptions opt)
    {
        Console.WriteLine("OpenPredator DebugSuite: dump");
        Console.WriteLine("Read-only. Only Get* firmware calls are made; no setter is ever invoked.\n");

        if (!ProcessElevation.IsElevated)
            Console.WriteLine("[warn] Not running elevated. WMI (root\\wmi) reads and some service/driver data usually need Administrator.\n");

        IHardwareBackend backend;
        try
        {
            backend = HardwareManager.CreateBestBackend();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[error] No usable backend: {ex.Message}");
            return 1;
        }

        var collector = new Collector(backend);
        Console.WriteLine($"Backend: {backend.BackendName}");
        Console.WriteLine("Querying firmware...");

        var snap = collector.Collect(out var blobs, $"openpredator-debugsuite {Collector.ToolVersion()}");
        Console.WriteLine($"  model : {snap.Model}");
        Console.WriteLine($"  bios  : {snap.Bios}");
        Console.WriteLine($"  reads : {snap.Readings.Count}, BMOF blobs: {blobs.Count}, advertised methods: {snap.GamingMethods.Count} gaming / {snap.GenericMethods.Count} generic");

        if (snap.Readings.Count > 0 && snap.Readings.All(r => !r.CallOk))
            Console.WriteLine($"  [warn] EVERY firmware call failed ({snap.Readings[0].Note}). Run elevated, otherwise the dump only contains tables and software inventory.");

        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string baseName = $"openpredator-dump-{Text.Sanitize(snap.Model.Length > 0 ? snap.Model : "unknown")}-{stamp}";
        string parent = opt.OutDir ?? Directory.GetCurrentDirectory();
        string dir = Path.Combine(parent, baseName);
        Directory.CreateDirectory(dir);
        Console.WriteLine($"Output: {dir}\n");

        var notes = snap.Notes;

        // results.json
        using (var fs = File.Create(Path.Combine(dir, "results.json"))) snap.Write(fs);

        // BMOF blobs
        string bmofDir = Path.Combine(dir, "bmof");
        Directory.CreateDirectory(bmofDir);
        foreach (var (name, data) in blobs)
            File.WriteAllBytes(Path.Combine(bmofDir, $"{Text.Sanitize(name)}.bmf"), data);

        // SMBIOS
        var (smbios, structStart, smbiosSource) = FirmwareTables.ReadSmbios();
        if (smbios != null)
        {
            if (!opt.IncludeSerials)
            {
                int n = FirmwareTables.RedactSmbios(smbios, structStart);
                notes.Add($"SMBIOS: {n} identifying fields (serial numbers, asset tags, UUID) redacted. Use --include-serials to keep them.");
            }
            File.WriteAllBytes(Path.Combine(dir, "smbios.bin"), smbios);
            Console.WriteLine($"  smbios.bin ({smbios.Length} bytes, {smbiosSource})");
        }
        else
        {
            notes.Add($"SMBIOS unavailable from {smbiosSource}");
            Console.WriteLine("  smbios: unavailable");
        }

        // ACPI
        var acpi = FirmwareTables.ReadAcpiTables(notes);
        string acpiDir = Path.Combine(dir, "acpi");
        Directory.CreateDirectory(acpiDir);
        foreach (var (name, data) in acpi)
            File.WriteAllBytes(Path.Combine(acpiDir, $"{Text.Sanitize(name)}.aml"), data);
        Console.WriteLine($"  acpi: {acpi.Count} tables ({string.Join(", ", acpi.Select(a => a.Name).Take(24))}{(acpi.Count > 24 ? ", ..." : "")})");

        // OpenPredator's own capability probe log
        try
        {
            var caps = CapabilityProbe.Probe(backend);
            string log = caps.DiagnosticsLog;
            if (!opt.IncludeSerials && !string.IsNullOrEmpty(caps.SerialNumber))
                log = log.Replace(caps.SerialNumber, "<redacted>");
            File.WriteAllText(Path.Combine(dir, "capabilities.txt"), log);
            Console.WriteLine("  capabilities.txt (OpenPredator CapabilityProbe log)");
        }
        catch (Exception ex)
        {
            notes.Add($"CapabilityProbe failed: {ex.Message}");
        }

        // Acer software inventory (Windows only)
        if (OperatingSystem.IsWindows() && !opt.SkipArtifacts)
        {
            Console.WriteLine("Scanning Acer software (this hashes every file, may take a minute)...");
            string acerDir = Path.Combine(dir, "acer");
            Directory.CreateDirectory(acerDir);

            var files = AcerArtifacts.ScanFiles(notes, out var bundleCandidates);
            var services = AcerArtifacts.ScanServices(notes);
            var processes = AcerArtifacts.ScanProcesses();

            using (var fs = File.Create(Path.Combine(acerDir, "manifest.json")))
                AcerArtifacts.WriteManifest(fs, files, services, processes);
            File.WriteAllText(Path.Combine(acerDir, "registry.txt"), AcerArtifacts.DumpRegistry(opt.IncludeSerials));

            Console.WriteLine($"  acer/manifest.json: {files.Count} files, {services.Count} services, {processes.Count} processes");
            foreach (var s in services.Take(12))
                Console.WriteLine($"    service {s.Name,-28} {s.State,-10} start={s.Start}");

            if (opt.BundleBinaries)
            {
                int copied = AcerArtifacts.Bundle(bundleCandidates, Path.Combine(dir, "binaries"), notes);
                Console.WriteLine($"  binaries/: {copied} files copied (proprietary Acer software, do not publish)");
            }
            else
            {
                Console.WriteLine("  binaries not bundled (use --bundle-binaries); hashes and versions are in the manifest");
            }
        }

        // Refresh results.json with notes added after the first write
        using (var fs = File.Create(Path.Combine(dir, "results.json"))) snap.Write(fs);

        // Human readable report
        string report = CompareCommand.BuildReport(snap);
        File.WriteAllText(Path.Combine(dir, "report.txt"), report);

        if (!opt.NoZip)
        {
            string zip = dir + ".zip";
            if (File.Exists(zip)) File.Delete(zip);
            ZipFile.CreateFromDirectory(dir, zip, CompressionLevel.Optimal, includeBaseDirectory: true);
            Console.WriteLine($"\nArchive: {zip}");
        }

        Console.WriteLine($"Folder : {dir}");
        Console.WriteLine("\nNote: smbios.bin is redacted by default. If --bundle-binaries was used the archive contains proprietary Acer files; share it privately.");
        Console.WriteLine("Run 'compare' on the folder or zip for the analysis.");
        return 0;
    }

}
