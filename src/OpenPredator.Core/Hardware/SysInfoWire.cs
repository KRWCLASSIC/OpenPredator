namespace OpenPredator.Core.Hardware;

/// <summary>Sensor ids of AcerGamingFunction.GetGamingSysInfo that OpenPredator reads (ids from Acer's own PredatorSense enum).</summary>
public enum SysInfoSensor : byte
{
    CpuTemperature = 1,
    CpuFan = 2,
    SystemTemperature = 3,
    SystemFan = 4,
    GpuFan = 6,
    GpuTemperature = 10,
}

/// <summary>
/// The one place that knows the GetGamingSysInfo wire format, shared by telemetry (firmware side),
/// the IPC client and the service (both OEM PSSvc wire compatible):
///   input  = 0x01 | (sensorId &lt;&lt; 8)
///   output = bits 0-7 status (0 = OK), bits 8-23 value
/// </summary>
public static class SysInfoWire
{
    public const int TemperatureMask = 0xFF;
    public const int FanRpmMask = 0xFFFF;

    /// <summary>Sub-function 0: the list of sensors this laptop really has.</summary>
    public const ulong SupportedSensorsQuery = 0;

    public static ulong Query(SysInfoSensor sensor) => 1UL | ((ulong)sensor << 8);

    /// <summary>
    /// True when the sensor is in the firmware's supported-sensor list (result of <see cref="SupportedSensorsQuery"/>).
    /// The list sits in bits 24+, bit n = sensor id n+1 (verified on AN515-57: 0x227000000 -> ids 1, 2, 3, 6, 10).
    /// Sensors that are not listed still answer "OK, 0", so the status alone cannot tell they do not exist.
    /// </summary>
    public static bool IsListed(ulong supportedRaw, SysInfoSensor sensor) =>
        (supportedRaw & 0xFF) == 0 && ((supportedRaw >> 24) & (1UL << ((int)sensor - 1))) != 0;

    /// <summary>Recognises a query built by <see cref="Query"/> for one of the known sensors.</summary>
    public static bool TryGetSensor(uint query, out SysInfoSensor sensor)
    {
        sensor = (SysInfoSensor)((query >> 8) & 0xFF);
        return (query & 0xFF) == 1 && Enum.IsDefined(sensor);
    }

    /// <summary>The value of a result, or null when the firmware reported a non-zero status (sensor unavailable).</summary>
    public static int? Decode(ulong raw, int valueMask) =>
        (raw & 0xFF) != 0 ? null : (int)((raw >> 8) & (uint)valueMask);

    /// <summary>Builds a result in the firmware layout. Null becomes status 1 (unavailable).</summary>
    public static ulong Encode(int? value) => value.HasValue ? (ulong)(uint)value.Value << 8 : 1UL;
}
