using System;

namespace OpenPredator.Core.Backends.Linux;

/// <summary>
/// Linux hardware backend.
/// Inherits full Acer gaming control logic from AcerHardwareBackend, dispatching directly
/// to firmware via /proc/acpi/call (LinuxAcpiCall).
/// </summary>
public class LinuxHardwareBackend : AcerHardwareBackend
{
    public override string BackendName => "Linux ACPI / Direct WMI (/proc/acpi/call)";
    public override bool IsSupported => OperatingSystem.IsLinux() && LinuxAcpiCall.IsAvailable;

    public override ulong InvokeGamingFunctionSync(string methodName, ulong input) =>
        LinuxAcpiCall.ExecuteGamingFunction(methodName, input);

    public override ulong InvokeGenericMethodSync(string methodName, ulong input) =>
        LinuxAcpiCall.ExecuteGenericMethod(methodName, input);

    // LinuxAcpiCall returns 0 for failures and gives no way to tell them apart yet, so these always report success.
    public override bool TryInvokeGamingFunctionSync(string methodName, ulong input, out ulong result)
    {
        result = InvokeGamingFunctionSync(methodName, input);
        return true;
    }

    public override bool TryInvokeGenericMethodSync(string methodName, ulong input, out ulong result)
    {
        result = InvokeGenericMethodSync(methodName, input);
        return true;
    }
}
