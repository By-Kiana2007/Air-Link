using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Windows.Devices.Enumeration;
using Windows.Devices.HumanInterfaceDevice;

namespace StarPeripheral;

internal static class Sc900Receiver
{
    private const int ReportLength = 33;
    private static readonly TimeSpan ReportLifetime = TimeSpan.FromSeconds(45);
    private static readonly object Sync = new();
    private static Task? listener;
    private static Sample? latest;

    internal static Sample? Observe()
    {
        lock (Sync)
        {
            if (listener is null || listener.IsCompleted)
            {
                latest = null;
                listener = Task.Run(ListenAsync);
            }
            return latest is { } report && DateTimeOffset.UtcNow - report.Time <= ReportLifetime ? report : null;
        }
    }

    internal static void Clear()
    {
        lock (Sync)
            latest = null;
    }

    private static async Task ListenAsync()
    {
        try
        {
            var selector = HidDevice.GetDeviceSelector(0xFF05, 1, 0x093A, 0x522C);
            var collections = await DeviceInformation.FindAllAsync(selector);
            var matching = collections.Where(device =>
                device.Id.StartsWith(@"\\?\HID#VID_093A&PID_522C&MI_03#", StringComparison.OrdinalIgnoreCase)).ToList();
            if (matching.Count != 1)
                return;

            const uint genericRead = 0x80000000;
            const uint shareReadWrite = 3;
            const uint openExisting = 3;
            const uint overlapped = 0x40000000;
            using var handle = CreateFileW(matching[0].Id, genericRead, shareReadWrite, IntPtr.Zero,
                openExisting, overlapped, IntPtr.Zero);
            if (handle.IsInvalid || !HasExpectedReportSize(handle))
                return;

            using var stream = new FileStream(handle, FileAccess.Read, bufferSize: 1, isAsync: true);
            byte[] report = new byte[ReportLength];
            int length;
            while ((length = await stream.ReadAsync(report)) > 0)
            {
                if (length != ReportLength || report[0] != 0x09)
                    continue;

                // The SC900 Pro reports the percentage in the first payload byte, plus 128 when charging.
                // Zero is also observed as a possible inactive report and cannot prove an active wireless link.
                int battery = report[1] >= 128 ? report[1] - 128 : report[1];
                if (battery is < 1 or > 100)
                    continue;

                lock (Sync)
                    latest = new(battery, DateTimeOffset.UtcNow);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException)
        {
            // A read handle can fail when the receiver is removed or otherwise unavailable.
        }
        finally
        {
            lock (Sync)
                latest = null;
        }
    }

    private static bool HasExpectedReportSize(SafeFileHandle handle)
    {
        if (!HidD_GetPreparsedData(handle, out IntPtr preparsed))
            return false;
        try
        {
            // HIDP_CAPS starts with 16-bit Usage, UsagePage, and InputReportByteLength fields.
            byte[] caps = new byte[64];
            return HidP_GetCaps(preparsed, caps) == 0x00110000
                && BitConverter.ToUInt16(caps, 0) == 1
                && BitConverter.ToUInt16(caps, 2) == 0xFF05
                && BitConverter.ToUInt16(caps, 4) == ReportLength;
        }
        finally
        {
            HidD_FreePreparsedData(preparsed);
        }
    }

    internal sealed record Sample(int Battery, DateTimeOffset Time);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DllImport("hid.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle handle, out IntPtr preparsed);

    [DllImport("hid.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_FreePreparsedData(IntPtr preparsed);

    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(IntPtr preparsed, [Out] byte[] caps);
}
