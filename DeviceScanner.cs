using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Storage.Streams;

namespace StarPeripheral;

internal record DeviceReading(string Id, string Name, string Transport, bool? Connected, int? Battery,
    string? Detail = null, string? BatterySource = null, DateTimeOffset? BatteryTime = null,
    string? ActiveTransport = null, string? OtherConnection = null, IReadOnlyList<string>? PreviousIds = null);

internal static class DeviceScanner
{
    private const string AddressProperty = "System.Devices.Aep.DeviceAddress";
    private const string ContainerProperty = "System.Devices.Aep.ContainerId";
    private static readonly Regex AddressPattern = new(@"(?:DEV_|&)([0-9A-F]{12})(?:_|&|\\|$)", RegexOptions.IgnoreCase);
    private static readonly DevicePropertyKey BatteryKey = new(new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5"), 2);
    private static readonly DevicePropertyKey BusNameKey = new(new Guid("540B947E-8B40-45BC-A8A2-6A0B894CBDA2"), 4);
    private static readonly HashSet<string> SeenReceivers = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, LiveBatteryState> LiveBatteries = new(StringComparer.OrdinalIgnoreCase);

    internal static async Task<IReadOnlyList<DeviceReading>> ScanAsync(bool waitForLiveBattery = true)
    {
        var classic = ReadBluetoothAsync(false, waitForLiveBattery);
        var le = ReadBluetoothAsync(true, waitForLiveBattery);
        var usb = Task.Run(ReadUsb);
        await Task.WhenAll(classic, le, usb);

        var bluetooth = classic.Result.Concat(le.Result)
            .GroupBy(item => item.Identity, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var rows = group.OrderByDescending(item => item.Connected).ThenByDescending(item => item.Battery.HasValue).ToList();
                var first = rows[0];
                var battery = rows.Where(item => item.Connected == first.Connected && item.Battery.HasValue)
                    .OrderByDescending(item => item.BatteryTime).FirstOrDefault();
                var transport = rows.Any(item => item.Transport != first.Transport) ? "蓝牙 / BLE" : first.Transport;
                return new DeviceReading(first.Identity, first.Name, transport, first.Connected, battery?.Battery,
                    BatterySource: battery?.Source, BatteryTime: battery?.BatteryTime, ActiveTransport: first.Transport);
            })
            .ToList();
        return CombineSc900(bluetooth, usb.Result);
    }

    internal static IReadOnlyList<DeviceReading> CombineSc900(List<DeviceReading> bluetooth, IReadOnlyList<DeviceReading> receivers)
    {
        const string model = "AULA SC900 Pro";
        var mice = bluetooth.Where(item => item.Name.Equals("SC900PRO", StringComparison.OrdinalIgnoreCase)).ToList();
        if (mice.Count == 0 || receivers.Count > 1 || mice.Count(item => item.Connected == true) > 1)
            return bluetooth.Concat(receivers).ToList();

        var connectedBluetooth = mice.FirstOrDefault(item => item.Connected == true);
        var paired = connectedBluetooth ?? mice[0];
        var receiver = receivers.FirstOrDefault();
        var current = connectedBluetooth ?? (receiver?.Connected != false ? receiver : null);
        var allConnections = mice.Concat(receivers).ToList();
        var history = allConnections.Where(item => item.Battery.HasValue).ToList();
        var reading = current?.Connected == true
            ? current
            : history.Where(item => item.BatteryTime.HasValue).OrderByDescending(item => item.BatteryTime).FirstOrDefault()
                ?? (history.Select(item => item.Battery).Distinct().Count() == 1 ? history[0] : null);
        bool useBluetooth = connectedBluetooth is not null || receiver is null || receiver.Connected == false;
        string other = useBluetooth
            ? "2.4 GHz · " + (receiver?.Detail ?? (receiver?.Connected == true ? "在线" : "接收器未插入"))
            : "蓝牙 · 离线";
        var aggregate = paired with
        {
            Id = "local:aula-sc900pro",
            Name = model,
            Transport = "2.4 GHz / 蓝牙",
            ActiveTransport = current is null ? "—" : useBluetooth ? "蓝牙" : "2.4 GHz 接收器",
            OtherConnection = other,
            Detail = current is null ? "离线" : current.Detail ?? (current.Connected == true ? "在线" : "状态未知"),
            Connected = current is null ? false : current.Connected,
            Battery = reading?.Battery,
            BatterySource = reading?.BatterySource,
            BatteryTime = reading?.BatteryTime,
            PreviousIds = allConnections.Select(item => item.Id).ToArray()
        };
        return bluetooth.Where(item => !mice.Contains(item)).Append(aggregate).ToList();
    }

    private static async Task<List<BluetoothReading>> ReadBluetoothAsync(bool lowEnergy, bool waitForLiveBattery)
    {
        var pairedSelector = lowEnergy
            ? BluetoothLEDevice.GetDeviceSelectorFromPairingState(true)
            : BluetoothDevice.GetDeviceSelectorFromPairingState(true);
        var connectedSelector = lowEnergy
            ? BluetoothLEDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected)
            : BluetoothDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected);
        string[] properties = [AddressProperty, ContainerProperty];
        var paired = DeviceInformation.FindAllAsync(pairedSelector, properties, DeviceInformationKind.AssociationEndpoint).AsTask();
        var connected = DeviceInformation.FindAllAsync(connectedSelector, properties, DeviceInformationKind.AssociationEndpoint).AsTask();
        var batteries = Task.Run(() => ReadBatteryProperties(lowEnergy));
        await Task.WhenAll(paired, connected, batteries);
        var connectedIds = connected.Result.Select(device => device.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rows = new List<BluetoothReading>();
        foreach (var device in paired.Result)
        {
            var address = (Property(device, AddressProperty) as string)?.Replace(":", "").Replace("-", "");
            var identity = Property(device, ContainerProperty) is Guid container && container != Guid.Empty
                ? "bt:" + container.ToString("D")
                : "bt:" + (string.IsNullOrEmpty(address) ? device.Id : address);
            int? battery = address != null && batteries.Result.TryGetValue(address, out var value) ? value : null;
            var transport = lowEnergy ? "低功耗蓝牙" : "经典蓝牙";
            string name = device.Name.Trim();
            bool isConnected = connectedIds.Contains(device.Id);
            LiveBatterySample? fresh = null;
            if (lowEnergy && name.Equals("MCHOSE G75 5.0", StringComparison.OrdinalIgnoreCase))
            {
                if (isConnected && waitForLiveBattery)
                    fresh = await FetchLiveBatteryAsync(device.Id);
                else if (isConnected)
                    fresh = ObserveLiveBattery(device.Id);
                else
                    ForgetLiveBattery(device.Id);
            }
            rows.Add(new(identity, name, transport, isConnected, fresh?.Value ?? battery,
                fresh is not null ? "设备电池服务" : battery.HasValue ? "Windows 蓝牙读数" : null, fresh?.Time));
        }
        return rows;
    }

    private static object? Property(DeviceInformation device, string key) =>
        device.Properties.TryGetValue(key, out var value) ? value : null;

    private static LiveBatterySample? ObserveLiveBattery(string id)
    {
        lock (LiveBatteries)
        {
            if (!LiveBatteries.TryGetValue(id, out var state))
                LiveBatteries[id] = state = new();

            if (state.Pending is { IsCompleted: true } pending)
            {
                if (!state.DiscardPending && pending.IsCompletedSuccessfully && pending.Result is { } sample)
                    state.Latest = sample;
                state.Pending = null;
                state.DiscardPending = false;
            }
            state.Pending ??= FetchLiveBatteryAsync(id);
            return state.Latest is { } latest && DateTimeOffset.UtcNow - latest.Time < TimeSpan.FromSeconds(15)
                ? latest : null;
        }
    }

    private static void ForgetLiveBattery(string id)
    {
        lock (LiveBatteries)
        {
            if (LiveBatteries.TryGetValue(id, out var state) && state.Pending is { IsCompleted: false })
            {
                state.Latest = null;
                state.DiscardPending = true;
            }
            else
                LiveBatteries.Remove(id);
        }
    }

    private static async Task<LiveBatterySample?> FetchLiveBatteryAsync(string id)
    {
        var value = await ReadLiveBatteryAsync(id);
        return value is int percent ? new(percent, DateTimeOffset.UtcNow) : null;
    }

    private static async Task<int?> ReadLiveBatteryAsync(string id)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var token = timeout.Token;
        try
        {
            using var device = await BluetoothLEDevice.FromIdAsync(id).AsTask(token);
            if (device?.ConnectionStatus != BluetoothConnectionStatus.Connected)
                return null;

            var result = await device.GetGattServicesForUuidAsync(GattServiceUuids.Battery,
                BluetoothCacheMode.Cached).AsTask(token);
            try
            {
                if (result.Status != GattCommunicationStatus.Success)
                    return null;
                foreach (var service in result.Services)
                {
                    var characteristics = await service.GetCharacteristicsForUuidAsync(GattCharacteristicUuids.BatteryLevel,
                        BluetoothCacheMode.Cached).AsTask(token);
                    if (characteristics.Status != GattCommunicationStatus.Success)
                        continue;
                    var battery = characteristics.Characteristics.FirstOrDefault(item =>
                        item.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Read));
                    if (battery is null)
                        continue;
                    var reading = await battery.ReadValueAsync(BluetoothCacheMode.Uncached).AsTask(token);
                    if (reading.Status != GattCommunicationStatus.Success || reading.Value.Length != 1)
                        continue;
                    using var reader = DataReader.FromBuffer(reading.Value);
                    var value = reader.ReadByte();
                    if (value <= 100)
                        return value;
                }
            }
            finally
            {
                foreach (var service in result.Services)
                    service.Dispose();
            }
        }
        catch (Exception error) when (error is OperationCanceledException or UnauthorizedAccessException or COMException)
        {
            // The device can go to sleep or switch connection modes during the scan.
        }
        return null;
    }

    private static Dictionary<string, int> ReadBatteryProperties(bool lowEnergy)
    {
        var values = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in DeviceIds(lowEnergy ? "BTHLE" : "BTHENUM", false))
        {
            var address = AddressPattern.Match(id);
            if (!address.Success || !TryProperty(id, BatteryKey, out var type, out var data)
                || type != 3 || data.Length != 1 || data[0] > 100)
                continue;

            // Prefer the endpoint's own reading if Windows also exposes a profile reading.
            if (id.Contains(@"\DEV_", StringComparison.OrdinalIgnoreCase))
                values[address.Groups[1].Value] = data[0];
            else
                values.TryAdd(address.Groups[1].Value, data[0]);
        }
        return values;
    }

    private static List<DeviceReading> ReadUsb()
    {
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in DeviceIds("USB", true))
        {
            if (!id.StartsWith(@"USB\VID_093A&PID_522C\", StringComparison.OrdinalIgnoreCase)
                || !TryProperty(id, BusNameKey, out var type, out var data) || type != 18)
                continue;

            var name = System.Text.Encoding.Unicode.GetString(data).TrimEnd('\0');
            if (name.Equals("SC900PRO", StringComparison.OrdinalIgnoreCase))
                present.Add("usb:" + id);
        }

        lock (SeenReceivers)
        {
            SeenReceivers.UnionWith(present);
            var report = present.Count == 1 ? Sc900Receiver.Observe() : null;
            if (present.Count != 1)
                Sc900Receiver.Clear();

            return SeenReceivers.Select(id =>
            {
                if (!present.Contains(id))
                    return new DeviceReading(id, "AULA SC900 Pro", "2.4 GHz", false, null, "接收器未插入");
                return new DeviceReading(id, "AULA SC900 Pro", "2.4 GHz", report is null ? null : true, report?.Battery,
                    report is null ? "接收器在位 · 鼠标状态未知" : null, report is null ? null : "接收器报告", report?.Time);
            }).ToList();
        }
    }

    private static string[] DeviceIds(string enumerator, bool presentOnly)
    {
        const uint filterEnumerator = 1;
        uint flags = filterEnumerator | (presentOnly ? 0x100u : 0);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (CM_Get_Device_ID_List_SizeW(out uint length, enumerator, flags) != 0 || length == 0)
                break;
            var buffer = new char[length];
            var result = CM_Get_Device_ID_ListW(enumerator, buffer, length, flags);
            if (result == 0)
                return new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries);
            if (result != 0x1A) // Device list grew between calls.
                break;
        }
        return [];
    }

    private static bool TryProperty(string id, DevicePropertyKey key, out uint type, out byte[] data)
    {
        type = 0;
        data = new byte[1024];
        uint size = (uint)data.Length;
        if (CM_Locate_DevNodeW(out uint node, id, 0) != 0
            || CM_Get_DevNode_PropertyW(node, in key, out type, data, ref size, 0) != 0)
            return false;

        Array.Resize(ref data, (int)size);
        return true;
    }

    private record BluetoothReading(string Identity, string Name, string Transport, bool Connected, int? Battery,
        string? Source, DateTimeOffset? BatteryTime);

    private sealed record LiveBatterySample(int Value, DateTimeOffset Time);

    private sealed class LiveBatteryState
    {
        internal Task<LiveBatterySample?>? Pending;
        internal LiveBatterySample? Latest;
        internal bool DiscardPending;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct DevicePropertyKey(Guid format, uint id)
    {
        private readonly Guid Format = format;
        private readonly uint Id = id;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_ID_List_SizeW(out uint length, string filter, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_ID_ListW(string filter, [Out] char[] buffer, uint length, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Locate_DevNodeW(out uint node, string deviceId, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_DevNode_PropertyW(uint node, in DevicePropertyKey key, out uint type,
        [Out] byte[] buffer, ref uint size, uint flags);
}
