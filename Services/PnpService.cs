using System.Management;

namespace UsbSerialTray.Services;

/// <summary>USB/PnP queries and hub recovery through the Windows PnP cmdlets and pnputil.</summary>
public sealed class PnpService
{
    private const string SerialIdPrefix = @"USB\VID_1A86&PID_55D2";

    /// <summary>True when any CH342 interface (COM3/COM4) is present.</summary>
    public Task<bool> IsSerialPresentAsync()
    {
        return Task.Run(() =>
        {
            try
            {
                using var searcher = new ManagementObjectSearcher(
                    @"SELECT DeviceID FROM Win32_PnPEntity WHERE DeviceID LIKE 'USB\\VID_1A86&PID_55D2%'");
                using var results = searcher.Get();
                return results.Count > 0;
            }
            catch (Exception ex)
            {
                // Treat "unknown" as present: a transient WMI failure must not
                // trigger a hub reset.
                Log.Write("查询串口状态失败（按在线处理）：" + ex.Message);
                return true;
            }
        });
    }

    /// <summary>
    /// Parent chain above the CH342 composite device, immediate parent first.
    /// Entries are USB instance IDs with their friendly names.
    /// </summary>
    public async Task<List<(string InstanceId, string Name)>> GetParentChainAsync(CancellationToken ct = default)
    {
        var script = $@"
$child = (Get-PnpDevice -PresentOnly | Where-Object {{ $_.InstanceId -like '{SerialIdPrefix}*' }} | Select-Object -First 1).InstanceId
if (-not $child) {{ exit 2 }}
while ($true) {{
  $parent = (Get-PnpDeviceProperty -InstanceId $child -KeyName 'DEVPKEY_Device_Parent').Data
  if (-not $parent) {{ break }}
  $child = $parent
  $name = (Get-PnpDevice -InstanceId $child).FriendlyName
  Write-Output ($child + ""`t"" + $name)
}}
";
        var (code, stdout, _) = await Proc.RunPowerShellAsync(script, ct);
        if (code != 0) return [];

        var chain = new List<(string, string)>();
        foreach (var raw in stdout.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var tab = line.IndexOf('\t');
            var id = tab < 0 ? line : line[..tab];
            var name = tab < 0 ? string.Empty : line[(tab + 1)..];
            if (id.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase))
                chain.Add((id, name));
        }
        return chain;
    }

    /// <summary>A USB hub present on the system, with its VID/PID parsed from the instance ID.</summary>
    public sealed record UsbHub(string InstanceId, string Name, string Vid, string Pid);

    /// <summary>List present USB hubs (root hubs excluded: they have no USB\VID_ instance).</summary>
    public async Task<List<UsbHub>> GetUsbHubsAsync(CancellationToken ct = default)
    {
        var script = @"
Get-PnpDevice -PresentOnly -Class USB -ErrorAction SilentlyContinue |
  Where-Object { $_.InstanceId -like 'USB\VID_*' } |
  ForEach-Object { $_.InstanceId + ""`t"" + $_.FriendlyName }
";
        var (code, stdout, _) = await Proc.RunPowerShellAsync(script, ct);
        var hubs = new List<UsbHub>();
        if (code != 0) return hubs;

        foreach (var raw in stdout.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var tab = line.IndexOf('\t');
            var id = tab < 0 ? line : line[..tab];
            var name = tab < 0 ? string.Empty : line[(tab + 1)..];
            var m = System.Text.RegularExpressions.Regex.Match(id, @"VID_([0-9A-Fa-f]{4})&PID_([0-9A-Fa-f]{4})");
            if (!m.Success) continue;
            hubs.Add(new UsbHub(id, name, m.Groups[1].Value.ToUpperInvariant(), m.Groups[2].Value.ToUpperInvariant()));
        }
        return hubs;
    }

    /// <summary>True when the given device instance currently exists.</summary>
    public async Task<bool> IsPresentAsync(string instanceId, CancellationToken ct = default)
    {
        var script = $@"
$d = Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue | Where-Object {{ $_.InstanceId -eq '{instanceId}' }}
if ($d) {{ 'yes' }} else {{ 'no' }}
";
        var (code, stdout, _) = await Proc.RunPowerShellAsync(script, ct);
        return code == 0 && stdout.Trim().Equals("yes", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when the device is present but disabled (CM_PROB_DISABLED).</summary>
    public async Task<bool> IsDisabledAsync(string instanceId, CancellationToken ct = default)
    {
        var script = $@"
$d = Get-PnpDevice -InstanceId '{instanceId}' -ErrorAction SilentlyContinue
if ($d -and ($d.Status -eq 'Error' -or $d.Problem -eq 'CM_PROB_DISABLED')) {{ 'yes' }} else {{ 'no' }}
";
        var (code, stdout, _) = await Proc.RunPowerShellAsync(script, ct);
        return code == 0 && stdout.Trim().Equals("yes", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Enable a device, retrying and verifying it is no longer disabled.</summary>
    public async Task<(bool Ok, string Message)> EnableAsync(string instanceId, int attempts = 3, CancellationToken ct = default)
    {
        var messages = new List<string>();
        for (var i = 1; i <= attempts; i++)
        {
            var (code, stdout, stderr) = await Proc.RunAsync("pnputil", $"/enable-device \"{instanceId}\"", ct);
            var text = Short(stdout, stderr);
            messages.Add($"try{i} exit={code}{(text.Length > 0 ? $" ({text})" : "")}");
            if (!await IsDisabledAsync(instanceId, ct))
                return (true, string.Join("; ", messages));
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
        return (false, string.Join("; ", messages));
    }

    /// <summary>
    /// Force downstream re-enumeration. Tries pnputil restart first (most
    /// reliable for hubs), then a disable/enable cycle, then the PnP cmdlets.
    /// </summary>
    public async Task<(bool Ok, string Message)> ResetAsync(string instanceId, int offSeconds = 2, CancellationToken ct = default)
    {
        var steps = new List<string>();

        // 1) Restart the device stack.
        var (code, stdout, stderr) = await Proc.RunAsync("pnputil", $"/restart-device \"{instanceId}\" /force", ct);
        var detail = Short(stdout, stderr);
        steps.Add($"restart-device exit={code}" + (detail.Length > 0 ? $" ({detail})" : ""));
        if (code == 0) return (true, string.Join("; ", steps));

        // 2) Disable, wait, enable via pnputil.
        var (offCode, offOut, offErr) = await Proc.RunAsync("pnputil", $"/disable-device \"{instanceId}\" /force", ct);
        var offDetail = Short(offOut, offErr);
        steps.Add($"disable-device exit={offCode}" + (offDetail.Length > 0 ? $" ({offDetail})" : ""));
        if (offCode == 0)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, offSeconds)), ct);
                var (enabled, enableMessage) = await EnableAsync(instanceId, 3, ct);
                steps.Add("enable-device " + enableMessage);
                return (enabled, string.Join("; ", steps));
            }
            finally
            {
                // Never leave a hub disabled: that can take a keyboard or mouse
                // offline until the next manual re-enable.
                if (await IsDisabledAsync(instanceId, ct))
                {
                    var (safetyOk, safetyMessage) = await EnableAsync(instanceId, 3, ct);
                    steps.Add("SAFETY-enable " + (safetyOk ? "ok" : "FAILED") + " " + safetyMessage);
                    Log.Write($"严重：Hub 仍被禁用，安全重试{(safetyOk ? "成功" : "失败")}：{instanceId}");
                }
            }
        }

        // 3) Fallback to the PnP cmdlets.
        var script = $@"
$ErrorActionPreference = 'Stop'
try {{
  Disable-PnpDevice -InstanceId '{instanceId}' -Confirm:$false
  Start-Sleep -Seconds {Math.Max(1, offSeconds)}
  Enable-PnpDevice -InstanceId '{instanceId}' -Confirm:$false
  'ok'
}} catch {{
  'err: ' + $_.Exception.Message
}}
";
        var (psCode, psOut, psErr) = await Proc.RunPowerShellAsync(script, ct);
        var text = (psOut + " " + psErr).Trim();
        steps.Add($"pnp-cmdlets exit={psCode}{(text.Length > 0 ? $" ({text})" : "")}");
        return (psCode == 0 && psOut.Contains("ok", StringComparison.OrdinalIgnoreCase), string.Join("; ", steps));
    }

    private static string Short(string stdout, string stderr)
    {
        var text = (stdout + " " + stderr).Replace("\r", " ").Replace("\n", " ").Trim();
        return text.Length > 160 ? text[..160] : text;
    }
}
