using System.Collections.Generic;

namespace StarPeripheral;

internal sealed class LowBatteryAlerts
{
    internal const int Threshold = 20;
    private readonly HashSet<string> alreadyAlerted = [];

    internal bool ShouldNotify(DeviceReading device)
    {
        if (device.Connected != true || device.Battery is not int battery)
            return false;
        if (battery <= Threshold)
            return alreadyAlerted.Add(device.Id);

        alreadyAlerted.Remove(device.Id);
        return false;
    }
}
