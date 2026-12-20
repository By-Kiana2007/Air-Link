using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace StarPeripheral;

public partial class MainWindow : Window
{
    private const string StartupKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupName = "StarPeripheral";
    private static readonly TimeSpan ForegroundInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan BackgroundInterval = TimeSpan.FromSeconds(5);
    private static readonly Brush ActiveColor = CreateBrush(52, 69, 47);
    private static readonly Brush InactiveColor = CreateBrush(83, 88, 78);
    private static readonly Brush LowColor = CreateBrush(138, 61, 15);
    private readonly string aliasFile;
    private readonly string removedFile;
    private readonly string deviceTypeFile;
    private readonly Dictionary<string, string> aliases;
    private Dictionary<string, string> removed;
    private Dictionary<string, string> deviceTypes;
    private readonly Dictionary<string, Sample> samples = [];
    private readonly LowBatteryAlerts alerts = new();
    private readonly ObservableCollection<DeviceRow> rows = [];
    private IReadOnlyList<DeviceReading> devices = [];
    private readonly Forms.NotifyIcon tray;
    private readonly System.Drawing.Icon appIcon;
    private readonly DispatcherTimer timer;
    private bool refreshing;
    private bool exiting;
    private bool foreground;
    private bool updatingRows;
    private long selectionVersion;
    private DeviceRow? requestedRow;
    private DeviceRow? contextRow;
    private bool pointerContext;
    internal event Action<bool, DateTimeOffset>? ScanStarted;

    public MainWindow() : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StarPeripheral"))
    {
    }

    private MainWindow(string settingsFolder)
    {
        InitializeComponent();
        aliasFile = Path.Combine(settingsFolder, "aliases.json");
        removedFile = Path.Combine(settingsFolder, "removed-devices.json");
        deviceTypeFile = Path.Combine(settingsFolder, "device-types.json");
        aliases = LoadNames(aliasFile);
        removed = LoadNames(removedFile);
        deviceTypes = LoadNames(deviceTypeFile);
        using (var settings = Registry.CurrentUser.OpenSubKey(StartupKey))
            StartupCheck.IsChecked = settings?.GetValue(StartupName) is string;

        var menu = new Forms.ContextMenuStrip();
        appIcon = LoadAppIcon();
        menu.Items.Add("打开 Air Link", null, (_, _) => ShowPanel());
        menu.Items.Add("刷新设备", null, async (_, _) => await RefreshAsync());
        menu.Items.Add("退出", null, (_, _) => { exiting = true; Application.Current.Shutdown(); });
        tray = new Forms.NotifyIcon
        {
            Icon = appIcon,
            Text = "Air Link",
            ContextMenuStrip = menu,
            Visible = true
        };
        tray.DoubleClick += (_, _) => ShowPanel();

        DeviceList.ItemsSource = rows;
        timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = BackgroundInterval };
        timer.Tick += async (_, _) => await RefreshAsync();
        Activated += (_, _) => UpdateRefreshMode();
        Deactivated += (_, _) => UpdateRefreshMode();
        StateChanged += (_, _) => UpdateRefreshMode();
        IsVisibleChanged += (_, _) => UpdateRefreshMode();
        Loaded += async (_, _) =>
        {
            UpdateRefreshMode();
            timer.Start();
            await RefreshAsync();
        };
        Closed += (_, _) => { timer.Stop(); tray.Dispose(); appIcon.Dispose(); menu.Dispose(); };
    }

    private void UpdateRefreshMode()
    {
        bool active = IsVisible && IsActive && WindowState != WindowState.Minimized;
        if (active == foreground && ScanMode.Text != "连接与电量")
            return;

        foreground = active;
        timer.Interval = active ? ForegroundInterval : BackgroundInterval;
        ScanMode.Text = active ? "前台监测 · 0.5 秒" : "后台监测 · 5 秒";
        ModeLight.Opacity = active ? 1 : 0.52;
        if (active && timer.IsEnabled)
            _ = RefreshAsync();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!exiting && e is { Cancel: false })
        {
            e.Cancel = true;
            Hide();
        }
        base.OnClosing(e);
    }

    private void ShowPanel()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    private async void RefreshClicked(object sender, RoutedEventArgs e) => await RefreshAsync();

    internal static System.Drawing.Icon LoadAppIcon()
    {
        var resource = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/AirLink.ico"));
        if (resource is null)
            return (System.Drawing.Icon)System.Drawing.SystemIcons.Application.Clone();
        using var stream = resource.Stream;
        using var icon = new System.Drawing.Icon(stream);
        return (System.Drawing.Icon)icon.Clone();
    }

    private async Task RefreshAsync()
    {
        if (refreshing || exiting)
            return;
        refreshing = true;
        try
        {
            ScanStarted?.Invoke(foreground, DateTimeOffset.Now);
            devices = await DeviceScanner.ScanAsync(waitForLiveBattery: false);
            var now = DateTimeOffset.Now;
            foreach (var device in devices)
            {
                if (device.Battery is not int battery)
                    continue;

                if (device.BatteryTime is { } received)
                    samples[device.Id] = new(battery, received.ToLocalTime(), true, device.BatterySource);
                else if (!samples.TryGetValue(device.Id, out var previous)
                    || previous.Value != battery || (!previous.ObservedOnline && device.Connected == true))
                    samples[device.Id] = new(battery, now, device.Connected == true, device.BatterySource);

                if (!removed.ContainsKey(device.Id) && alerts.ShouldNotify(device))
                    ShowLowBatteryNotification(tray, NameFor(device), battery);
            }
            RenderRows();
            Status.Text = $"上次扫描  {now:HH:mm:ss}";
            Status.ToolTip = null;
        }
        catch (Exception error)
        {
            Status.Text = "扫描失败 · 右键重试";
            Status.ToolTip = error.Message;
            devices = devices.Select(device => device with { Connected = null, Battery = null, Detail = null }).ToList();
            RenderRows();
            if (rows.Count == 0)
                EmptyDetails.Text = "设备暂时无法读取。右键可重试。";
        }
        finally
        {
            refreshing = false;
        }
    }

    internal static void ShowLowBatteryNotification(Forms.NotifyIcon icon, string name, int battery) =>
        icon.ShowBalloonTip(6500, "外设电量低", $"{name} · {battery}%", Forms.ToolTipIcon.Warning);

    private void RenderRows()
    {
        var selectedId = (DeviceList.SelectedItem as DeviceRow)?.Id;
        var ordered = devices.Where(device => !removed.ContainsKey(device.Id))
            .OrderBy(device => NameFor(device), StringComparer.CurrentCultureIgnoreCase).ToList();
        var currentIds = ordered.Select(device => device.Id).ToHashSet();
        updatingRows = true;
        try
        {
            for (int index = rows.Count - 1; index >= 0; index--)
                if (!currentIds.Contains(rows[index].Id))
                    rows.RemoveAt(index);

            var existing = rows.ToDictionary(row => row.Id);
            for (int index = 0; index < ordered.Count; index++)
            {
                var device = ordered[index];
                var view = BuildView(device);
                if (!existing.TryGetValue(device.Id, out var row))
                {
                    rows.Insert(index, new DeviceRow(device.Id, device.PreviousIds, view));
                    continue;
                }

                row.Update(device.PreviousIds, view);
                int previous = rows.IndexOf(row);
                if (previous != index)
                    rows.Move(previous, index);
            }
            var selected = rows.FirstOrDefault(row => row.Id == selectedId) ?? rows.FirstOrDefault();
            if (!ReferenceEquals(DeviceList.SelectedItem, selected))
                DeviceList.SelectedItem = selected;
        }
        finally
        {
            updatingRows = false;
        }
        Summary.Text = $"{rows.Count:00}";
        EmptyDetails.Text = removed.Count == 0 ? "未发现已配对的蓝牙设备或受支持的接收器。"
            : "没有显示的设备。右键可恢复已删除设备。";
        UpdateSelectedDetail(animate: false);
    }

    private RowView BuildView(DeviceReading device)
    {
        samples.TryGetValue(device.Id, out var sample);
        bool current = device.Connected == true && device.Battery.HasValue;
        bool low = current && sample is { Value: <= LowBatteryAlerts.Threshold };
        var color = low ? LowColor : device.Connected == true ? ActiveColor : InactiveColor;
        string shortState = device.Connected switch { true => "在线", false => "离线", _ => "未知" };
        string connection = low ? "在线 · 低电量" : device.Detail ??
            (device.Connected is null ? "状态未知" : shortState);
        string batteryTitle = sample is null ? "电量" : current ? "当前电量" : "上次电量";
        string note = low ? $"已达 {LowBatteryAlerts.Threshold}% 提醒阈值"
            : sample is null ? "暂无读数" : current ? "按设备上报更新" : "显示最后一次读数";
        var shape = ReadDeviceType(device.Id, device.PreviousIds) ?? DetectDeviceType(device.Name);
        return new(NameFor(device), device.Transport, shortState, low ? "低电量" : "",
            connection, device.OtherConnection, color, sample is null ? "—" : $"{sample.Value}%",
            sample is null ? "暂无" : current ? "" : "上次", batteryTitle, note,
            device.ActiveTransport ?? device.Transport, sample?.Time.ToString("HH:mm:ss") ?? "—",
            sample?.Source ?? "—", sample?.Value ?? 0, shape);
    }

    private static DeviceShape DetectDeviceType(string name)
    {
        if (Matches(name, "SC900", "Mouse", "鼠标"))
            return DeviceShape.Mouse;
        if (Matches(name, "G75", "Keyboard", "键盘"))
            return DeviceShape.Keyboard;
        if (Matches(name, "Enco", "MOONDROP", "AirPods", "Buds", "Headphone", "Headset", "耳机"))
            return DeviceShape.Headphones;
        if (Matches(name, "Xiaomi", "Redmi", "iPhone", "Pixel", "Galaxy", "手机"))
            return DeviceShape.Phone;
        return DeviceShape.Link;
    }

    private static bool Matches(string name, params string[] markers) =>
        markers.Any(marker => name.Contains(marker, StringComparison.OrdinalIgnoreCase));

    private DeviceShape? ReadDeviceType(string id, IReadOnlyList<string>? previousIds)
    {
        var saved = deviceTypes.GetValueOrDefault(id);
        if (saved is null && previousIds is not null)
        {
            foreach (var previousId in previousIds)
                if (deviceTypes.TryGetValue(previousId, out saved))
                    break;
        }
        return Enum.TryParse(saved, out DeviceShape shape) && Enum.IsDefined(shape) ? shape : null;
    }

    private void DeviceSelected(object sender, SelectionChangedEventArgs e)
    {
        if (!updatingRows)
            UpdateSelectedDetail(animate: true);
    }

    private void UpdateSelectedDetail(bool animate)
    {
        var row = DeviceList.SelectedItem as DeviceRow;
        if (ReferenceEquals(row, requestedRow))
            return;
        requestedRow = row;
        long version = ++selectionVersion;
        CurtainScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        Curtain.BeginAnimation(OpacityProperty, null);
        TransitionShade.BeginAnimation(OpacityProperty, null);
        Curtain.Visibility = Visibility.Collapsed;

        if (row is null || Details.DataContext is null || !animate || !IsActive || !SystemParameters.ClientAreaAnimation)
        {
            ShowDetails(row, false);
            return;
        }

        Curtain.Visibility = Visibility.Visible;
        Curtain.Opacity = 1;
        CurtainScale.ScaleX = 1;
        var shade = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
        shade.KeyFrames.Add(new LinearDoubleKeyFrame(.20, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(65))));
        shade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(180))));
        TransitionShade.BeginAnimation(OpacityProperty, shade);
        var sweep = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        sweep.Completed += (_, _) =>
        {
            if (version != selectionVersion)
                return;
            ShowDetails(row, true);
            var reveal = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(235))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            reveal.Completed += (_, _) =>
            {
                if (version == selectionVersion)
                    Curtain.Visibility = Visibility.Collapsed;
            };
            Curtain.BeginAnimation(OpacityProperty, reveal);
        };
        CurtainScale.BeginAnimation(ScaleTransform.ScaleXProperty, sweep);
    }

    private void ShowDetails(DeviceRow? row, bool animate)
    {
        Details.DataContext = row;
        Details.Visibility = row is null ? Visibility.Collapsed : Visibility.Visible;
        EmptyDetails.Visibility = row is null ? Visibility.Visible : Visibility.Collapsed;
        if (row is not null)
            Cloud.ChangeDevice(row.View.Shape, animate);
    }

    private static Brush CreateBrush(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }

    private string AliasFor(string id, IReadOnlyList<string>? previousIds)
    {
        if (aliases.TryGetValue(id, out var name))
            return name;
        if (previousIds is not null)
            foreach (var previousId in previousIds)
                if (aliases.TryGetValue(previousId, out name))
                    return name;
        return "";
    }

    private string NameFor(DeviceReading device)
    {
        var alias = AliasFor(device.Id, device.PreviousIds);
        return alias.Length > 0 ? alias : device.Name;
    }

    private ListBoxItem? RowContainer(DependencyObject? source) =>
        source is null ? null : ItemsControl.ContainerFromElement(DeviceList, source) as ListBoxItem;

    private void RememberContextRow(object sender, MouseButtonEventArgs e)
    {
        pointerContext = true;
        contextRow = RowContainer(e.OriginalSource as DependencyObject)?.DataContext as DeviceRow;
    }

    private void ActionsOpening(object sender, ContextMenuEventArgs e)
    {
        if (!pointerContext)
            contextRow = e.CursorLeft < 0 ? DeviceList.SelectedItem as DeviceRow
                : RowContainer(e.OriginalSource as DependencyObject)?.DataContext as DeviceRow;
        pointerContext = false;
        RenameAction.Visibility = contextRow is null ? Visibility.Collapsed : Visibility.Visible;
        DeleteAction.Visibility = RenameAction.Visibility;
        DeviceTypeAction.Visibility = RenameAction.Visibility;
        if (contextRow is { } row)
        {
            string selected = ReadDeviceType(row.Id, row.PreviousIds)?.ToString() ?? "Auto";
            foreach (var item in DeviceTypeAction.Items.OfType<MenuItem>())
                item.IsChecked = Equals(item.Tag, selected);
        }
        RestoreAction.Visibility = removed.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DeviceTypeClicked(object sender, RoutedEventArgs e)
    {
        if (contextRow is not { } row || sender is not MenuItem { Tag: string label })
            return;
        SetDeviceType(row, label);
    }

    private void SetDeviceType(DeviceRow row, string label)
    {
        var updated = new Dictionary<string, string>(deviceTypes);
        foreach (var previousId in row.PreviousIds)
            updated.Remove(previousId);
        if (label == "Auto")
            updated.Remove(row.Id);
        else
            updated[row.Id] = label;
        try
        {
            SaveNames(deviceTypeFile, updated);
            deviceTypes = updated;
            RenderRows();
            if (ReferenceEquals(Details.DataContext, row))
                Cloud.ChangeDevice(row.View.Shape, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "无法保存设备类型。", "Air Link", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RowPressed(object sender, MouseButtonEventArgs e)
    {
        if (RowContainer(e.OriginalSource as DependencyObject) is { } row)
            AnimatePress(row);
    }

    private void MenuPressed(object sender, MouseButtonEventArgs e)
    {
        if (sender is MenuItem item)
            AnimatePress(item);
    }

    private static void AnimatePress(UIElement element)
    {
        if (!SystemParameters.ClientAreaAnimation)
            return;
        var pulse = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
        pulse.KeyFrames.Add(new LinearDoubleKeyFrame(0.76, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(37))));
        pulse.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(155)),
            new QuadraticEase { EasingMode = EasingMode.EaseOut }));
        element.BeginAnimation(OpacityProperty, pulse);
    }

    private void DeleteClicked(object sender, RoutedEventArgs e)
    {
        if (contextRow is { } row)
            ChangeRemovedDevices(row.Id, row.View.Name);
    }

    private void RestoreClicked(object sender, RoutedEventArgs e)
    {
        if (removed.Count == 0)
            return;
        var dialog = new Window
        {
            Owner = this, Title = "恢复已删除设备", Width = 380, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock
        {
            Text = "选择要恢复到列表的设备。",
            Margin = new Thickness(0, 0, 0, 8)
        });
        var choices = new ListBox
        {
            ItemsSource = removed.OrderBy(entry => entry.Value, StringComparer.CurrentCultureIgnoreCase).ToArray(),
            DisplayMemberPath = "Value", SelectedIndex = 0, MinHeight = 42, MaxHeight = 224
        };
        AutomationProperties.SetName(choices, "已删除的设备");
        panel.Children.Add(choices);
        var restore = new Button
        {
            Content = "恢复", IsDefault = true, Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Right
        };
        restore.Click += (_, _) => { if (choices.SelectedIndex >= 0) dialog.DialogResult = true; };
        panel.Children.Add(restore);
        dialog.Content = panel;
        dialog.Loaded += (_, _) => choices.Focus();
        if (dialog.ShowDialog() == true && choices.SelectedItem is KeyValuePair<string, string> entry)
            ChangeRemovedDevices(entry.Key, null);
    }

    private void ChangeRemovedDevices(string id, string? removedName)
    {
        var updated = new Dictionary<string, string>(removed);
        if (removedName is null)
            updated.Remove(id);
        else
            updated[id] = removedName;

        try
        {
            SaveNames(removedFile, updated);
            removed = updated;
            RenderRows();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "无法更新设备列表。", "Air Link", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RenameClicked(object sender, RoutedEventArgs e)
    {
        if (contextRow is not { } row)
            return;

        var window = new Window
        {
            Owner = this, Title = "修改设备名称", SizeToContent = SizeToContent.Height, Width = 390,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = "自定义名称（留空可恢复系统名称）", Margin = new Thickness(0, 0, 0, 8) });
        var input = new TextBox { Text = AliasFor(row.Id, row.PreviousIds), MaxLength = 60, Padding = new Thickness(6) };
        panel.Children.Add(input);
        var save = new Button { Content = "保存", IsDefault = true, Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(12, 6, 12, 6) };
        save.Click += (_, _) => window.DialogResult = true;
        panel.Children.Add(save);
        window.Content = panel;
        window.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        if (window.ShowDialog() != true)
            return;

        var updated = new Dictionary<string, string>(aliases);
        foreach (var previousId in row.PreviousIds)
            updated.Remove(previousId);
        var name = input.Text.Trim();
        if (name.Length == 0)
            updated.Remove(row.Id);
        else
            updated[row.Id] = name;

        try
        {
            SaveNames(aliasFile, updated);
            aliases.Clear();
            foreach (var entry in updated)
                aliases.Add(entry.Key, entry.Value);
            RenderRows();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "无法保存设备名称。", "Air Link", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static Dictionary<string, string> LoadNames(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? [];
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static void SaveNames(string path, Dictionary<string, string> names)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporaryFile = path + ".tmp";
        File.WriteAllText(temporaryFile, JsonSerializer.Serialize(names));
        File.Move(temporaryFile, path, true);
    }

    internal static Dictionary<string, bool> VerifyRemoval(string folder)
    {
        var first = new MainWindow(folder);
        var device = new DeviceReading("test-device", "测试外设", "蓝牙", true, 80);
        var other = new DeviceReading("second-device", "测试键盘", "蓝牙", true, 55);
        var results = new Dictionary<string, bool>();
        try
        {
            first.devices = [device, other];
            first.RenderRows();
            first.SetDeviceType(first.rows.First(row => row.Id == other.Id), nameof(DeviceShape.Headphones));
            first.ChangeRemovedDevices(device.Id, device.Name);
            results["Only the chosen device disappears"] = first.rows.Select(row => row.Id).SequenceEqual([other.Id]);
            first.devices = [device with { Battery = 79 }, other];
            first.RenderRows();
            results["Refreshing keeps the device removed"] = first.rows.Select(row => row.Id).SequenceEqual([other.Id]);
        }
        finally
        {
            first.exiting = true;
            first.Close();
        }

        var reopened = new MainWindow(folder);
        try
        {
            reopened.devices = [device, other];
            reopened.RenderRows();
            results["Removal survives restart"] = reopened.rows.Select(row => row.Id).SequenceEqual([other.Id]);
            results["Manual type survives restart"] = reopened.rows.Single().View.Shape == DeviceShape.Headphones;
            reopened.SetDeviceType(reopened.rows.Single(), "Auto");
            results["Automatic type can be restored"] = reopened.ReadDeviceType(other.Id, null) is null &&
                DetectDeviceType("OPPO Enco Air5") == DeviceShape.Headphones && DetectDeviceType("Xiaomi 15 Pro") == DeviceShape.Phone;
            reopened.ChangeRemovedDevices(device.Id, null);
            results["Restore returns the device and saves the change"] = reopened.rows.Count == 2 &&
                !LoadNames(reopened.removedFile).ContainsKey(device.Id);
        }
        finally
        {
            reopened.exiting = true;
            reopened.Close();
        }
        return results;
    }

    private void StartupClicked(object sender, RoutedEventArgs e)
    {
        bool enabled = StartupCheck.IsChecked == true;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(StartupKey);
            if (enabled)
                key.SetValue(StartupName, $"\"{Environment.ProcessPath}\"");
            else
                key.DeleteValue(StartupName, false);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            StartupCheck.IsChecked = !enabled;
            MessageBox.Show(this, "无法更新开机启动设置。", "Air Link", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private sealed record Sample(int Value, DateTimeOffset Time, bool ObservedOnline, string? Source);
    private sealed record RowView(string Name, string Transport, string ShortState, string ListAlert,
        string Connection, string? OtherConnection, Brush StateColor, string Battery, string ListBatteryLabel,
        string BatteryTitle, string BatteryNote, string ActiveTransport, string BatteryTime, string BatterySource,
        double Level, DeviceShape Shape)
    {
        public string AccessibleName => $"{Name} {ShortState} {ListAlert} {ListBatteryLabel} {Battery}";
    }

    private sealed class DeviceRow(string id, IReadOnlyList<string>? previousIds, RowView view) : INotifyPropertyChanged
    {
        public string Id { get; } = id;
        public IReadOnlyList<string> PreviousIds { get; private set; } = previousIds ?? [];
        public RowView View { get; private set; } = view;
        public event PropertyChangedEventHandler? PropertyChanged;

        internal void Update(IReadOnlyList<string>? alternateIds, RowView replacement)
        {
            if (alternateIds is not null)
                PreviousIds = PreviousIds.Concat(alternateIds).Distinct().ToArray();
            if (replacement == View)
                return;
            View = replacement;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(View)));
        }
    }
}
