using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Forms = System.Windows.Forms;

namespace StarPeripheral;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--verify-alert", var alertOutput])
            return VerifyAlerts(alertOutput);
        if (args is ["--verify-links", var linkOutput])
            return VerifyLinks(linkOutput);
        if (args is ["--verify-removal", var removalOutput])
        {
            var verificationApp = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var folder = Directory.CreateTempSubdirectory("AirLink-removal-check-");
            try
            {
                var results = MainWindow.VerifyRemoval(folder.FullName);
                File.WriteAllText(removalOutput, JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
                return results.Values.All(value => value) ? 0 : 1;
            }
            finally
            {
                verificationApp.Shutdown();
                File.Delete(Path.Combine(folder.FullName, "removed-devices.json"));
                File.Delete(Path.Combine(folder.FullName, "device-types.json"));
                folder.Delete();
            }
        }
        if (args is ["--test-notification"])
            return TestNotification();
        if (args is ["--verify-hud", var cadenceFile, var imageFile])
            return VerifyHud(cadenceFile, imageFile);

        if (args.Length == 2 && args[0] is "--scan" or "--watch")
        {
            var output = args[1];
            try
            {
                bool watch = args[0] == "--watch";
                using var log = new StreamWriter(output) { AutoFlush = true };
                var elapsed = Stopwatch.StartNew();
                do
                {
                    var readings = DeviceScanner.ScanAsync().GetAwaiter().GetResult()
                        .Select(row => new { row.Name, row.Transport, row.Connected, row.Battery, row.Detail,
                            row.BatterySource, row.BatteryTime, row.ActiveTransport, row.OtherConnection });
                    if (!watch)
                        log.Write(JsonSerializer.Serialize(readings, new JsonSerializerOptions { WriteIndented = true }));
                    else
                    {
                        log.WriteLine(JsonSerializer.Serialize(new { Time = DateTimeOffset.Now, Devices = readings }));
                        Thread.Sleep(TimeSpan.FromSeconds(3));
                    }
                } while (watch && elapsed.Elapsed < TimeSpan.FromMinutes(3));
                return 0;
            }
            catch (Exception error)
            {
                File.WriteAllText(output, error.ToString());
                return 1;
            }
        }

        using var instance = new Mutex(true, @"Local\StarPeripheral.Monitor", out bool first);
        if (!first)
            return 0;

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        return app.Run(new MainWindow());
    }

    private static int VerifyAlerts(string output)
    {
        var alerts = new LowBatteryAlerts();
        var sequence = new (bool? Connected, int? Battery, bool Expected)[]
        {
            (true, 21, false), (false, 20, false), (null, 20, false), (true, null, false),
            (true, 20, true), (true, 20, false), (false, 19, false), (true, 19, false),
            (false, 21, false), (true, 19, false), (true, 21, false), (true, 19, true)
        };
        var results = sequence.Select(step => new
        {
            step.Connected, step.Battery, step.Expected,
            Actual = alerts.ShouldNotify(new DeviceReading("alert-test", "Alert test", "Test", step.Connected, step.Battery))
        }).ToArray();
        File.WriteAllText(output, JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
        return results.All(result => result.Actual == result.Expected) ? 0 : 1;
    }

    private static int VerifyLinks(string output)
    {
        var slot1 = new DeviceReading("slot1", "SC900PRO", "低功耗蓝牙", false, 100);
        var slot2 = new DeviceReading("slot2", "SC900PRO", "低功耗蓝牙", false, 51);
        var receiver = new DeviceReading("receiver", "AULA SC900 Pro", "2.4 GHz", null, null, "接收器在位 · 鼠标状态未知");
        var unknown = DeviceScanner.CombineSc900([slot1, slot2], [receiver]).Single();
        var wireless = DeviceScanner.CombineSc900([slot1, slot2],
            [receiver with { Connected = true, Battery = 48, Detail = null }]).Single();
        var bluetooth = DeviceScanner.CombineSc900([slot1, slot2 with { Connected = true }], []).Single();
        var multiple = DeviceScanner.CombineSc900([slot1 with { Connected = true }, slot2 with { Connected = true }], [receiver]);
        var results = new Dictionary<string, bool>
        {
            ["Conflicting history stays unknown"] = unknown.Connected is null && unknown.Battery is null,
            ["Receiver reading wins over offline slots"] = wireless.Connected == true && wireless.Battery == 48,
            ["Bluetooth keeps the same device identity"] = bluetooth.Connected == true && bluetooth.Battery == 51 && bluetooth.Id == wireless.Id,
            ["Multiple active Bluetooth mice stay separate"] = multiple.Count == 3
        };
        File.WriteAllText(output, JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
        return results.Values.All(passed => passed) ? 0 : 1;
    }

    private static int TestNotification()
    {
        var reading = new DeviceReading("test-notification", "测试设备（模拟读数）", "测试", true, 20);
        if (!new LowBatteryAlerts().ShouldNotify(reading))
            return 1;

        using var appIcon = MainWindow.LoadAppIcon();
        using var icon = new Forms.NotifyIcon
        {
            Icon = appIcon,
            Visible = true,
            Text = "Air Link 提醒测试"
        };
        using var timer = new Forms.Timer { Interval = 12500 };
        timer.Tick += (_, _) => Forms.Application.ExitThread();
        MainWindow.ShowLowBatteryNotification(icon, reading.Name, reading.Battery!.Value);
        timer.Start();
        Forms.Application.Run();
        return 0;
    }

    private static int VerifyHud(string cadenceFile, string imageFile)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var window = new MainWindow();
        var samples = new List<(bool Foreground, DateTimeOffset Started)>();
        window.ScanStarted += (foreground, started) => samples.Add((foreground, started));
        window.Loaded += async (_, _) =>
        {
            window.Activate();
            await Task.Delay(2500);
            var capture = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth), (int)Math.Ceiling(window.ActualHeight),
                96, 96, PixelFormats.Pbgra32);
            capture.Render(window);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(capture));
            using (var file = File.Create(imageFile))
                png.Save(file);

            window.Hide();
            await Task.Delay(11200);
            File.WriteAllText(cadenceFile, JsonSerializer.Serialize(samples.Select(sample => new
            {
                sample.Foreground,
                sample.Started
            }), new JsonSerializerOptions { WriteIndented = true }));
            app.Shutdown();
        };
        return app.Run(window);
    }
}
