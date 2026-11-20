using System.Management;

namespace UsbSerialTray.Services;

/// <summary>USB/PnP queries and hub recovery through the Windows PnP cmdlets.</summary>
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
$ErrorActionPreference = 'SilentlyContinue'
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

    /// <summary>Disable then enable a hub, forcing downstream re-enumeration.</summary>
    public async Task<(bool Ok, string Message)> ResetAsync(string instanceId, int offSeconds = 2, CancellationToken ct = default)
    {
        var script = $@"
$ErrorActionPreference = 'Stop'
try {{
  Disable-PnpDevice -InstanceId '{instanceId}' -Confirm:$false
  Start-Sleep -Seconds {offSeconds}
  Enable-PnpDevice -InstanceId '{instanceId}' -Confirm:$false
  'ok'
}} catch {{
  'err: ' + $_.Exception.Message
}}
";
        var (code, stdout, stderr) = await Proc.RunPowerShellAsync(script, ct);
        var text = (stdout + " " + stderr).Trim();
        return (code == 0 && stdout.Contains("ok", StringComparison.OrdinalIgnoreCase), text);
    }
}
