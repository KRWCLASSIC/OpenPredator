namespace OpenPredator.DebugSuite;

public static class Program
{
    private const string Usage = """
        OpenPredator DebugSuite: firmware and Acer software dump / compare tool (read-only)

        Usage:
          openpredator-debugsuite dump [options]
          openpredator-debugsuite compare [<dump>] [<dump2>]
          openpredator-debugsuite help

        dump
          Collects into a folder and a zip: SMBIOS (raw, serials redacted), all ACPI tables, BMOF blobs,
          every Get* sensor/setting read with its status byte, OpenPredator's capability probe log, and
          (Windows) an inventory of Acer/PredatorSense/NitroSense/Treadstone files, services and registry.
          No setter is ever called.

          --out <dir>            parent folder for the dump (default: current directory)
          --include-serials      keep serial numbers, asset tags and UUID in smbios.bin and registry.txt
          --bundle-binaries      also copy the Acer executables/drivers into binaries/ (proprietary, share privately)
          --no-artifacts         skip the Acer software inventory
          --no-zip               do not create the zip

        compare
          (no argument)          read this machine live and compare firmware with what OpenPredator implements
          <dump folder|zip>      analyse a previous dump (report is also stored in report.txt)
          <dumpA> <dumpB>        diff two dumps: sensors, WMI methods, ACPI tables

        Run elevated (Administrator / root) for complete results.
        """;

    public static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "help" or "--help" or "-h" or "/?")
        {
            Console.WriteLine(Usage);
            return args.Length == 0 ? 1 : 0;
        }

        // Core logs every mapped WMI method at Info level; keep the console readable.
        OpenPredator.Core.Services.AppLogger.MinimumLogLevel = OpenPredator.Core.Services.LogLevel.Warn;

        try
        {
            switch (args[0].ToLowerInvariant())
            {
                case "dump":
                    return DumpCommand.Run(ParseDump(args[1..]));
                case "compare":
                    return CompareCommand.Run(args[1..]);
                default:
                    Console.Error.WriteLine($"Unknown command '{args[0]}'.\n");
                    Console.WriteLine(Usage);
                    return 1;
            }
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"[error] {ex.Message}");
            return 2;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[error] {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    private static DumpOptions ParseDump(string[] args)
    {
        string? outDir = null;
        bool serials = false, bundle = false, noArtifacts = false, noZip = false;

        string Next(ref int i, string flag)
        {
            if (i + 1 >= args.Length) throw new ArgumentException($"{flag} needs a value");
            return args[++i];
        }

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--out": outDir = Next(ref i, "--out"); break;
                case "--include-serials": serials = true; break;
                case "--bundle-binaries": bundle = true; break;
                case "--no-artifacts": noArtifacts = true; break;
                case "--no-zip": noZip = true; break;
                default: throw new ArgumentException($"Unknown option '{args[i]}'");
            }
        }

        return new DumpOptions(outDir, serials, bundle, noArtifacts, noZip);
    }
}
