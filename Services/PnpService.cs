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
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, offSeconds)), ct);
            var (onCode, onOut, onErr) = await Proc.RunAsync("pnputil", $"/enable-device \"{instanceId}\"", ct);
            var onDetail = Short(onOut, onErr);
            steps.Add($"enable-device exit={onCode}" + (onDetail.Length > 0 ? $" ({onDetail})" : ""));
            return (onCode == 0, string.Join("; ", steps));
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
