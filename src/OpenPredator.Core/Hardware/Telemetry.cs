using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using OpenPredator.Core.Hardware;
using OpenPredator.Core.Models;
using OpenPredator.Core.Services;

namespace OpenPredator.Core.Backends;

public abstract partial class AcerHardwareBackend
{
    private static readonly ConcurrentDictionary<SysInfoSensor, bool> _sysInfoFailLogged = new();

    /// <summary>
    /// Reads one GetGamingSysInfo sensor. Null when the call itself failed or the firmware reported a
    /// non-zero status, so a failed read is never shown as a real 0.
    /// </summary>
    private int? ReadSensor(SysInfoSensor sensor, int valueMask)
    {
        try
        {
            if (!TryInvokeGamingFunctionSync("GetGamingSysInfo", SysInfoWire.Query(sensor), out ulong raw))
            {
                if (_sysInfoFailLogged.TryAdd(sensor, true))
                    AppLogger.Warn($"[Telemetry] GetGamingSysInfo({sensor}) call failed");
                return null;
            }
            return SysInfoWire.Decode(raw, valueMask);
        }
        catch (Exception ex)
        {
            if (_sysInfoFailLogged.TryAdd(sensor, true))
                AppLogger.Warn($"[Telemetry] GetGamingSysInfo({sensor}) threw: {ex.Message}");
            return null;
        }
    }

    private bool? _systemFanListed;

    /// <summary>
    /// False when the firmware says this laptop has no system fan. If the list cannot be read it stays
    /// true (read the sensor as before) and is asked again next time.
    /// </summary>
    private bool SystemFanListed()
    {
        if (_systemFanListed.HasValue) return _systemFanListed.Value;
        if (!TryInvokeGamingFunctionSync("GetGamingSysInfo", SysInfoWire.SupportedSensorsQuery, out ulong raw)
            || (raw & 0xFF) != 0)
            return true;
        _systemFanListed = SysInfoWire.IsListed(raw, SysInfoSensor.SystemFan);
        return _systemFanListed.Value;
    }

    public virtual async Task<SensorData> GetSensorDataAsync()
    {
        return await Task.Run(() =>
        {
            // Temperatures keep the existing convention: 0 means unavailable (the UI shows "--").
            int cpuTemp = ReadSensor(SysInfoSensor.CpuTemperature, SysInfoWire.TemperatureMask) ?? 0;
            int sysTemp = ReadSensor(SysInfoSensor.SystemTemperature, SysInfoWire.TemperatureMask) ?? 0;
            int parsedGpuTemp = ReadSensor(SysInfoSensor.GpuTemperature, SysInfoWire.TemperatureMask) ?? 0;

            // If the GPU sensor returned a valid temperature, use it; otherwise fall back to the system temperature
            int gpuTemp = parsedGpuTemp > 0 ? parsedGpuTemp : sysTemp;

            return new SensorData
            {
                CpuTemperature = cpuTemp,
                GpuTemperature = gpuTemp,
                SystemTemperature = sysTemp,
                CpuFanRpm = ReadSensor(SysInfoSensor.CpuFan, SysInfoWire.FanRpmMask),
                SystemFanRpm = SystemFanListed() ? ReadSensor(SysInfoSensor.SystemFan, SysInfoWire.FanRpmMask) : null,
                GpuFanRpm = ReadSensor(SysInfoSensor.GpuFan, SysInfoWire.FanRpmMask),
                GpuCount = 1,
                GpuUsagePercent = 0,
                GpuFrequencyMhz = 0
            };
        });
    }
}
