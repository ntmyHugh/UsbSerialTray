using System.Collections.ObjectModel;
using System.Windows;
using UsbSerialTray.Services;

namespace UsbSerialTray;

public partial class MainWindow : Window
{
    private readonly UsbipdService _usbipd = new();
    private readonly PnpService _pnp = new();
    private sealed record HubItem(string InstanceId, string Label)
    {
        public override string ToString() => Label;
    }
    private readonly HubRecoveryService _recovery;
    private readonly ObservableCollection<UsbDevice> _devices = [];
    private readonly AppConfig _config;

    public MainWindow()
    {
        InitializeComponent();
        _config = AppConfig.Load();
        _recovery = new HubRecoveryService(() => _config);
        _recovery.SerialPresenceChanged += present => Dispatcher.Invoke(() => SetSerialStatus(present));
        _recovery.StatusChanged += text => Dispatcher.Invoke(() => MonitorStatusText.Text = text);
        Log.LineWritten += line => Dispatcher.Invoke(() => AppendLog(line));

        DeviceGrid.ItemsSource = _devices;
        LoadSettingsIntoUi();
        _recovery.Start();
        MonitorButton.Content = "停止监控";
        _ = RefreshDevicesAsync();
        _ = RefreshTargetHubListAsync();
    }

    private bool IsExiting =>
        Application.Current is App { Exiting: true };

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!IsExiting)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    private void AppendLog(string line)
    {
        LogBox.AppendText(line + Environment.NewLine);
        LogBox.ScrollToEnd();
    }

    private void SetSerialStatus(bool present)
    {
        SerialStatusText.Text = present ? "CH342 在线" : "CH342 缺失";
        SerialStatusText.Foreground = present
            ? System.Windows.Media.Brushes.Green
            : System.Windows.Media.Brushes.OrangeRed;
    }

    private void LoadSettingsIntoUi()
    {
        ProbeIntervalBox.Text = _config.ProbeIntervalSeconds.ToString();
        ProbeWindowBox.Text = _config.ProbeWindowSeconds.ToString();
        HeartbeatBox.Text = _config.IdleHeartbeatSeconds.ToString();
        DebounceBox.Text = _config.DebounceSeconds.ToString();
        RetriesBox.Text = _config.MaxRetries.ToString();
        SettleBox.Text = _config.SettleSeconds.ToString();
        CooldownBox.Text = _config.CooldownSeconds.ToString();
        AutoRecoverCheck.IsChecked = _config.AutoRecover;
        AutoAttachCheck.IsChecked = _config.AutoAttachRemote;
        SshHostBox.Text = _config.SshHost;
        RemoteCommandBox.Text = _config.RemoteAttachCommand;
        HubOverrideBox.Text = string.Join(", ", _config.HubOverride);
        AutostartCheck.IsChecked = _config.Autostart;
        TargetVidBox.Text = _config.TargetHubVid;
        TargetPidBox.Text = _config.TargetHubPid;
    }

    private static int ParseInt(string text, int fallback, int min, int max)
    {
        return int.TryParse(text.Trim(), out var value) ? Math.Clamp(value, min, max) : fallback;
    }

    private void SaveSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        _config.ProbeIntervalSeconds = ParseInt(ProbeIntervalBox.Text, 5, 1, 60);
        _config.ProbeWindowSeconds = ParseInt(ProbeWindowBox.Text, 30, 5, 600);
        _config.IdleHeartbeatSeconds = ParseInt(HeartbeatBox.Text, 120, 0, 3600);
        _config.DebounceSeconds = ParseInt(DebounceBox.Text, 5, 0, 60);
        _config.MaxRetries = ParseInt(RetriesBox.Text, 3, 1, 20);
        _config.SettleSeconds = ParseInt(SettleBox.Text, 8, 1, 120);
        _config.CooldownSeconds = ParseInt(CooldownBox.Text, 300, 10, 3600);
        _config.AutoRecover = AutoRecoverCheck.IsChecked == true;
        _config.AutoAttachRemote = AutoAttachCheck.IsChecked == true;
        _config.SshHost = string.IsNullOrWhiteSpace(SshHostBox.Text) ? "linuxServer" : SshHostBox.Text.Trim();
        _config.RemoteAttachCommand = string.IsNullOrWhiteSpace(RemoteCommandBox.Text)
            ? "bash $HOME/.dsh/bin/serial.sh ensure --wait 30"
            : RemoteCommandBox.Text.Trim();
        _config.HubOverride = HubOverrideBox.Text
            .Split([',', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        _config.Autostart = AutostartCheck.IsChecked == true;
        _config.TargetHubVid = string.IsNullOrWhiteSpace(TargetVidBox.Text) ? "05E3" : TargetVidBox.Text.Trim().ToUpperInvariant();
        _config.TargetHubPid = string.IsNullOrWhiteSpace(TargetPidBox.Text) ? "0610" : TargetPidBox.Text.Trim().ToUpperInvariant();
        _config.TargetHubInstance = (TargetHubCombo.SelectedItem as HubItem)?.InstanceId ?? _config.TargetHubInstance;
        ApplyAutostart(_config.Autostart);
        _config.Save();
        LoadSettingsIntoUi();
        Log.Write("设置已保存");
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await RefreshDevicesAsync();

    private async Task RefreshDevicesAsync()
    {
        try
        {
            var list = await _usbipd.ListAsync();
            _devices.Clear();
            foreach (var device in list) _devices.Add(device);
            DeviceHintText.Text = $"共 {list.Count} 个设备";
        }
        catch (Exception ex)
        {
            DeviceHintText.Text = "读取设备失败";
            Log.Write("读取 usbipd list 失败：" + ex.Message);
        }
    }

    private async void BindButton_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceGrid.SelectedItem is not UsbDevice device)
        {
            DeviceHintText.Text = "请先选择一个设备";
            return;
        }
        try
        {
            Log.Write($"bind {device.BusId} ({device.Name})");
            await _usbipd.BindAsync(device.BusId);
            await RefreshDevicesAsync();
        }
        catch (Exception ex)
        {
            Log.Write("bind 失败：" + ex.Message);
        }
    }

    private async void UnbindButton_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceGrid.SelectedItem is not UsbDevice device)
        {
            DeviceHintText.Text = "请先选择一个设备";
            return;
        }
        try
        {
            Log.Write($"unbind {device.BusId} ({device.Name})");
            await _usbipd.UnbindAsync(device.BusId);
            await RefreshDevicesAsync();
        }
        catch (Exception ex)
        {
            Log.Write("unbind 失败：" + ex.Message);
        }
    }

    private async void UnbindAllButton_Click(object sender, RoutedEventArgs e)
    {
        var result = MessageBox.Show("将取消所有设备的共享，继续？", "USB Serial Tray",
            MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes) return;
        try
        {
            Log.Write("unbind --all");
            await _usbipd.UnbindAllAsync();
            await RefreshDevicesAsync();
        }
        catch (Exception ex)
        {
            Log.Write("unbind --all 失败：" + ex.Message);
        }
    }

    private async void MonitorButton_Click(object sender, RoutedEventArgs e)
    {
        if (_recovery.Running)
        {
            await _recovery.StopAsync();
            MonitorButton.Content = "启动监控";
            MonitorStatusText.Text = "已停止";
            Log.Write("监控已停止");
        }
        else
        {
            _recovery.Start();
            MonitorButton.Content = "停止监控";
            Log.Write("监控已启动");
        }
    }

    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "UsbSerialTray";

    private async void DiscoverHubsButton_Click(object sender, RoutedEventArgs e) => await RefreshTargetHubListAsync();

    private async Task RefreshTargetHubListAsync()
    {
        try
        {
            var vid = string.IsNullOrWhiteSpace(TargetVidBox.Text) ? _config.TargetHubVid : TargetVidBox.Text.Trim();
            var pid = string.IsNullOrWhiteSpace(TargetPidBox.Text) ? _config.TargetHubPid : TargetPidBox.Text.Trim();
            var hubs = await _pnp.GetUsbHubsAsync();
            var matches = hubs
                .Where(h => h.Vid.Equals(vid, StringComparison.OrdinalIgnoreCase)
                         && h.Pid.Equals(pid, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var items = matches
                .Select(h => new HubItem(h.InstanceId, $"{h.Name}  [{h.InstanceId}]"))
                .ToList();
            TargetHubCombo.ItemsSource = items;

            var selected = items.FirstOrDefault(item =>
                item.InstanceId.Equals(_config.TargetHubInstance, StringComparison.OrdinalIgnoreCase));
            if (selected is not null) TargetHubCombo.SelectedItem = selected;
            else if (items.Count == 1) TargetHubCombo.SelectedIndex = 0;

            Log.Write($"探测到 {matches.Count} 个匹配 VID {vid} PID {pid} 的 Hub");
        }
        catch (Exception ex)
        {
            Log.Write("探测目标 Hub 失败：" + ex.Message);
        }
    }

    private static void ApplyAutostart(bool enabled)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null) return;
            if (enabled)
            {
                var exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe))
                    key.SetValue(RunValueName, "\"" + exe + "\"");
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            Log.Write("设置开机启动失败：" + ex.Message);
        }
    }
}
