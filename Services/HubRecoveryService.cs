using System.Management;
using System.Threading;

namespace UsbSerialTray.Services;

/// <summary>
/// Watches the CH342 serial and power-cycles a parent USB hub when the board's
/// USB link does not re-enumerate after a reboot.
///
/// Presence is checked by polling (configurable interval) and awoken early by a
/// WMI PnP event, so a disconnect is noticed within roughly a second while the
/// poll remains the fallback.
/// </summary>
public sealed class HubRecoveryService
{
    private readonly PnpService _pnp = new();
    private readonly Func<AppConfig> _config;
    private readonly SemaphoreSlim _wake = new(0, 1);
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private ManagementEventWatcher? _watcher;

    public HubRecoveryService(Func<AppConfig> config) => _config = config;

    public event Action<bool>? SerialPresenceChanged;
    public event Action<string>? StatusChanged;

    public bool Running => _loop is { IsCompleted: false };

    public void Start()
    {
        if (Running) return;
        _cts = new CancellationTokenSource();
        StartWatcher();
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    public async Task StopAsync()
    {
        if (_cts is null) return;
        _cts.Cancel();
        StopWatcher();
        if (_loop is not null)
        {
            try { await _loop; } catch (OperationCanceledException) { /* expected */ }
        }
        _cts.Dispose();
        _cts = null;
        _loop = null;
    }

    private void StartWatcher()
    {
        try
        {
            var query = new WqlEventQuery(
                "SELECT * FROM __InstanceOperationEvent WITHIN 1 " +
                "WHERE TargetInstance ISA 'Win32_PnPEntity' " +
                @"AND TargetInstance.DeviceID LIKE 'USB\\VID_1A86&PID_55D2%'");
            _watcher = new ManagementEventWatcher(query);
            _watcher.EventArrived += (_, _) => Wake();
            _watcher.Start();
        }
        catch (Exception ex)
        {
            Log.Write("WMI 事件订阅失败，退回纯轮询：" + ex.Message);
            _watcher = null;
        }
    }

    private void StopWatcher()
    {
        try { _watcher?.Stop(); } catch { /* ignore */ }
        _watcher?.Dispose();
        _watcher = null;
    }

    private void Wake()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { /* a wake-up is already pending */ }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        DateTime? missingSince = null;
        DateTime cooldownUntil = DateTime.MinValue;
        var attempts = 0;
        bool? lastKnown = null;

        while (!ct.IsCancellationRequested)
        {
            var config = _config();
            var present = await _pnp.IsSerialPresentAsync();

            if (lastKnown != present)
            {
                var wasMissing = lastKnown == false;
                lastKnown = present;
                SerialPresenceChanged?.Invoke(present);
                Log.Write(present ? "串口已出现" : "串口消失");
                StatusChanged?.Invoke(present ? "串口在线" : "串口缺失");
                if (present && wasMissing && config.AutoAttachRemote)
                {
                    _ = AttachRemoteAsync(config, ct);
                }
            }

            if (present)
            {
                missingSince = null;
                attempts = 0;
            }
            else if (config.AutoRecover)
            {
                missingSince ??= DateTime.UtcNow;
                var missingFor = DateTime.UtcNow - missingSince.Value;
                if (missingFor.TotalSeconds >= config.DebounceSeconds &&
                    DateTime.UtcNow >= cooldownUntil &&
                    attempts < config.MaxRetries)
                {
                    attempts++;
                    StatusChanged?.Invoke($"尝试恢复 Hub（第 {attempts}/{config.MaxRetries} 次）…");
                    var ok = await TryRecoverAsync(attempts, config, ct);
                    if (ok)
                    {
                        attempts = 0;
                        missingSince = null;
                    }
                    else if (attempts >= config.MaxRetries)
                    {
                        cooldownUntil = DateTime.UtcNow.AddSeconds(config.CooldownSeconds);
                        StatusChanged?.Invoke($"Hub 恢复失败，暂停 {config.CooldownSeconds}s");
                        Log.Write($"连续 {config.MaxRetries} 次恢复失败，进入冷却");
                    }
                }
            }

            var delay = TimeSpan.FromSeconds(Math.Max(1, config.IntervalSeconds));
            try
            {
                await _wake.WaitAsync(delay, ct);
            }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task<bool> TryRecoverAsync(int attempt, AppConfig config, CancellationToken ct)
    {
        var chain = await _pnp.GetParentChainAsync(ct);
        var candidates = new List<string>();
        foreach (var (instanceId, _) in chain)
        {
            if (instanceId.Contains("VID_1A86&PID_55D2", StringComparison.OrdinalIgnoreCase)) continue;
            candidates.Add(instanceId);
        }
        candidates.AddRange(config.HubOverride.Where(id => !string.IsNullOrWhiteSpace(id)));

        if (candidates.Count == 0)
        {
            Log.Write("找不到父级 Hub（串口设备或其父设备完全不在）");
            return false;
        }

        foreach (var instanceId in candidates)
        {
            if (!await _pnp.IsPresentAsync(instanceId, ct)) continue;

            Log.Write($"重置父 Hub：{instanceId}");
            StatusChanged?.Invoke("正在重置父 Hub…");
            var (ok, message) = await _pnp.ResetAsync(instanceId, 2, ct);
            if (!ok)
            {
                Log.Write($"重置失败：{message}");
                return false;
            }

            await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, config.SettleSeconds)), ct);
            if (await _pnp.IsSerialPresentAsync())
            {
                Log.Write("Hub 重置后串口恢复");
                StatusChanged?.Invoke("Hub 重置成功，串口恢复");
                return true;
            }
            Log.Write($"第 {attempt} 次重置后串口仍未出现");
            return false;
        }

        Log.Write("父级链上没有可用的 Hub（可能整条链路都掉电）");
        return false;
    }

    private async Task AttachRemoteAsync(AppConfig config, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(config.SshHost)) return;
        StatusChanged?.Invoke("串口恢复，正在远端重新挂载…");
        Log.Write($"SSH {config.SshHost}: {config.RemoteAttachCommand}");
        try
        {
            var arguments =
                $"-o BatchMode=yes -o ConnectTimeout=8 {config.SshHost} \"{config.RemoteAttachCommand}\"";
            var (code, stdout, stderr) = await Proc.RunAsync("ssh", arguments, ct);
            var tail = (stdout + " " + stderr).Trim();
            if (tail.Length > 400) tail = tail[^400..];
            if (code == 0)
            {
                Log.Write("远端挂载完成：" + tail);
                StatusChanged?.Invoke("远端串口已重新挂载");
            }
            else
            {
                Log.Write($"远端挂载失败（exit {code}）：{tail}");
                StatusChanged?.Invoke("远端挂载失败，见日志");
            }
        }
        catch (Exception ex)
        {
            Log.Write("远端挂载异常：" + ex.Message);
        }
    }
}
