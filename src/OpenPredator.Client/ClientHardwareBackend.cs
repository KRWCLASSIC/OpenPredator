using System;
using System.Buffers.Binary;
using OpenPredator.Core.Backends;
using OpenPredator.Core.Enums;

namespace OpenPredator.Client;

/// <summary>
/// Hardware backend proxy that routes all ACPI/WMI method queries through the elevated named pipe service.
/// Provides unelevated client tools (CLI, GUI) with unprivileged access to verified motherboard telemetry.
/// 100% wire-compatible with OpenPredator.Service and OEM Acer PSSvc.
/// </summary>
public sealed class ClientHardwareBackend : AcerHardwareBackend
{
    private readonly IOpenPredatorClient _client;

    public override string BackendName => "OpenPredator Named Pipe (Elevated IPC Proxy)";
    public override bool IsSupported => _client.IsConnected;

    public ClientHardwareBackend(IOpenPredatorClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    private static ServiceCommand GamingCommand(string methodName) => methodName switch
    {
        "GetGamingSysInfo" => ServiceCommand.GetGamingSysInfoFunction,
        "GetGamingMiscSetting" => ServiceCommand.WmiGetGamingMiscSetting,
        "SetGamingMiscSetting" => ServiceCommand.WmiSetGamingMiscSetting,
        "GetGamingProfile" => ServiceCommand.GamingProfileWmiGetFunction,
        "SetGamingProfile" => ServiceCommand.GamingProfileWmiSetFunction,
        "SetGamingKBBacklight" => ServiceCommand.WmiSetGamingKbBacklight,
        "SetGamingRgbKb" => ServiceCommand.WmiSetGamingRgbKbSetting,
        "SetGamingLEDColor" => ServiceCommand.GamingLedGroupColorSetFunction,
        "SetGamingLEDBehavior" => ServiceCommand.WmiSetGamingLedBehavior,
        _ => (ServiceCommand)(-1)
    };

    private static ServiceCommand GenericCommand(string methodName) => methodName switch
    {
        "GetFunction" => ServiceCommand.WmiGetFunction,
        "SetFunction" => ServiceCommand.WmiSetFunction,
        _ => (ServiceCommand)(-1)
    };

    /// <summary>Sends one command through the pipe. False when the method has no wire command, the client is not connected or no answer came back.</summary>
    private bool TrySend(ServiceCommand cmd, ulong input, out ulong result)
    {
        result = 0UL;
        if ((short)cmd == -1) return false;
        if (_client is not OpenPredatorClient opClient) return false;

        var res = opClient.SendCommandAsync(cmd, new object[] { input > uint.MaxValue ? input : (uint)input }).GetAwaiter().GetResult();
        if (res.Count == 0 || res[0].Length < 4) return false;

        result = res[0].Length >= 8
            ? BinaryPrimitives.ReadUInt64LittleEndian(res[0])
            : BinaryPrimitives.ReadUInt32LittleEndian(res[0]);
        return true;
    }

    public override bool TryInvokeGamingFunctionSync(string methodName, ulong input, out ulong result) =>
        TrySend(GamingCommand(methodName), input, out result);

    public override bool TryInvokeGenericMethodSync(string methodName, ulong input, out ulong result) =>
        TrySend(GenericCommand(methodName), input, out result);

    public override ulong InvokeGamingFunctionSync(string methodName, ulong input) =>
        TryInvokeGamingFunctionSync(methodName, input, out ulong result) ? result : 0UL;

    public override ulong InvokeGenericMethodSync(string methodName, ulong input) =>
        TryInvokeGenericMethodSync(methodName, input, out ulong result) ? result : 0UL;
}
