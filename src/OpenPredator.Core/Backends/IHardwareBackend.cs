using System.Threading.Tasks;
using OpenPredator.Core.Enums;
using OpenPredator.Core.Models;

namespace OpenPredator.Core.Backends;

public interface IHardwareBackend
{
    string BackendName { get; }
    bool IsSupported { get; }

    Task<SensorData> GetSensorDataAsync();
    Task<bool> SetFanModeAsync(FanMode mode, bool coolBoost, int cpuPercentage = 50, int gpuPercentage = 50, bool cpuAuto = true, bool gpuAuto = true, FanMode? cpuMode = null, FanMode? gpuMode = null);
    Task<bool> SetCoolBoostAsync(bool enabled);
    Task<bool> GetCoolBoostAsync();
    CoolBoostStatus QueryCoolBoost();
    Task<bool> SetFanSpeedAsync(int fanIndex, int percentage);
    Task<bool> SetPowerModeAsync(PowerMode mode);
    Task<bool> SetRgbKeyboardAsync(RgbConfig config);
    Task<bool> SetKbBacklightAsync(int brightnessPercentage);
    Task<int> GetKbBacklightAsync();
    Task<bool> SetKbTimeoutAsync(bool enabled);
    Task<bool> GetKbTimeoutAsync();
    Task<PowerMode> GetPowerModeAsync();
    Task<bool> SetMiscSettingAsync(uint settingId, uint value);
    Task<ulong> GetMiscSettingAsync(uint settingId);
    Task<bool> SetLcdOverdriveAsync(bool enabled);
    Task<bool> GetLcdOverdriveAsync();
    Task<bool> SetWinKeyLockAsync(bool locked);
    Task<bool> GetWinKeyLockAsync();

    // Raw WMI / ACPI Pass-Through
    ulong InvokeGamingFunctionSync(string methodName, ulong input);
    ulong InvokeGenericMethodSync(string methodName, ulong input);

    /// <summary>Like InvokeGamingFunctionSync, but returns false when the call itself failed, so a failure is not mistaken for a result of 0.</summary>
    bool TryInvokeGamingFunctionSync(string methodName, ulong input, out ulong result);
    bool TryInvokeGenericMethodSync(string methodName, ulong input, out ulong result);
    Task<ulong> InvokeGamingFunctionAsync(string methodName, ulong input);
    Task<ulong> InvokeGenericMethodAsync(string methodName, ulong input);
}
