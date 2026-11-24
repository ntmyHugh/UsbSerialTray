using System.Management;
using System.Threading;

namespace UsbSerialTray.Services;

/// <summary>
/// Watches the CH342 serial and power-cycles a parent USB hub when the board's
/// USB link does not re-enumerate after a reboot.
///
/// Presence is checked by polling (configurable interval) and awoken early by a
/// WMI PnP event. The parent-hub chain is cached while the serial is present,
/// because that is the only time it can be discovered — recovery needs it
/// exactly when the serial has disappeared.
/// </summary>
public sealed class HubRecoveryService
{
    private readonly PnpService _pnp = new();
    private readonly UsbipdService _usbipd = new();
    private readonly Func<AppConfig> _config;
    private readonly SemaphoreSlim _wake = new(0, 1);
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private ManagementEventWatcher? _watcher;
    private List<string> _lastChain;

    public HubRecoveryService(Func<AppConfig> config)
    {
        _config = config;
        _lastChain = config().LastHubChain.ToList();
    }

    public event Action<bool>? SerialPresenceChanged;
    public event Action<string>? StatusChanged;

    public bool Running => _loop is { IsCompleted: false };

    public void Start()
    {
        if (Running) return;
        _cts = new CancellationTokenSource();
        StartWatcher();
        _ = Task.Run(() => ReenableDisabledHubsAsync(_cts.Token));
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

    /// <summary>
    /// Safety net on startup: if a cached hub was left disabled by an earlier
    /// reset, enable it again (a disabled hub can take the keyboard offline).
    /// </summary>
    private async Task ReenableDisabledHubsAsync(CancellationToken ct)
    {
        var targets = new List<string>();
        var configured = _config().TargetHubInstance;
        if (!string.IsNullOrWhiteSpace(configured)) targets.Add(configured);
        targets.AddRange(_lastChain);
        foreach (var instanceId in targets.Distinct())
        {
            try
            {
                if (!await _pnp.IsDisabledAsync(instanceId, ct)) continue;
                Log.Write($"启动检查：发现被禁用的 Hub，正在恢复 {instanceId}");
                var (ok, message) = await _pnp.EnableAsync(instanceId, 3, ct);
                Log.Write($"启动检查：Hub 恢复{(ok ? "成功" : "失败")}：{message}");
            }
            catch (Exception ex)
            {
                Log.Write("启动安全检查失败：" + ex.Message);
            }
        }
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


    /// <summary>
    /// Presence via usbipd (bound devices have no PnP node/COM port), with the
    /// PnP query as a fallback when usbipd itself is unavailable.
    /// </summary>
    private async Task<bool> IsSerialPresentAsync(CancellationToken ct = default)
    {
        var listed = await _usbipd.HasDeviceAsync("1a86:55d2", ct);
        if (listed.HasValue) return listed.Value;
        return await _pnp.IsSerialPresentAsync();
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

            // Leaving cooldown must re-arm the retry budget, otherwise a single
            // outage would permanently disable recovery.
            if (cooldownUntil != DateTime.MinValue && DateTime.UtcNow >= cooldownUntil)
            {
                cooldownUntil = DateTime.MinValue;
                attempts = 0;
                Log.Write("冷却结束，重新允许自动恢复");
            }

            var present = await IsSerialPresentAsync(ct);

            if (present)
            {
                await RememberChainAsync(config, ct);
            }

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
                        Log.Write($"连续 {config.MaxRetries} 次恢复失败，进入冷却 {config.CooldownSeconds}s");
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

    /// <summary>Cache the hub chain while the serial is present; it is the recovery target later.</summary>
    private async Task RememberChainAsync(AppConfig config, CancellationToken ct)
    {
        try
        {
            var chain = await _pnp.GetParentChainAsync(ct);
            var hubs = chain
                .Select(item => item.InstanceId)
                .Where(id => !id.Contains("VID_1A86&PID_55D2", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (hubs.Count == 0) return;
            if (hubs.SequenceEqual(_lastChain)) return;

            _lastChain = hubs;
            config.LastHubChain = hubs;
            config.Save();
            Log.Write("已缓存父 Hub 链：" + string.Join(" -> ", hubs));
        }
        catch (Exception ex)
        {
            Log.Write("缓存父 Hub 链失败：" + ex.Message);
        }
    }

    private async Task<bool> TryRecoverAsync(int attempt, AppConfig config, CancellationToken ct)
    {
        var target = await ResolveTargetHubAsync(config, ct);
        if (target is null) return false;

        Log.Write($"目标 Hub：{target.Name} {target.InstanceId} (VID {target.Vid} PID {target.Pid})");
        StatusChanged?.Invoke("正在重置机器内部 Hub…");
        var (ok, message) = await _pnp.ResetAsync(target.InstanceId, 2, ct);
        if (!ok)
        {
            Log.Write($"重置失败：{message}");
            return false;
        }

        await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, config.SettleSeconds)), ct);
        if (await IsSerialPresentAsync(ct))
        {
            Log.Write("Hub 重置后串口恢复");
            StatusChanged?.Invoke("Hub 重置成功，串口恢复");
            return true;
        }
        Log.Write($"第 {attempt} 次重置后串口仍未出现");
        return false;
    }

    /// <summary>
    /// Resolve the single machine-internal hub by VID/PID (plus an optional exact
    /// instance ID). Recovery never walks up to other hubs.
    /// </summary>
    private async Task<PnpService.UsbHub?> ResolveTargetHubAsync(AppConfig config, CancellationToken ct)
    {
        var hubs = await _pnp.GetUsbHubsAsync(ct);
        var matches = hubs
            .Where(h => h.Vid.Equals(config.TargetHubVid, StringComparison.OrdinalIgnoreCase)
                     && h.Pid.Equals(config.TargetHubPid, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matches.Count == 0)
        {
            Log.Write($"未找到 VID {config.TargetHubVid} PID {config.TargetHubPid} 的 Hub（USB 链路可能整体掉电）");
            return null;
        }

        if (!string.IsNullOrWhiteSpace(config.TargetHubInstance))
        {
            var exact = matches.FirstOrDefault(h =>
                h.InstanceId.Equals(config.TargetHubInstance, StringComparison.OrdinalIgnoreCase));
            if (exact is not null) return exact;
            Log.Write("配置的目标实例不在当前匹配列表中：" + config.TargetHubInstance);
        }

        if (matches.Count == 1) return matches[0];

        Log.Write("匹配到多个同型号 Hub，请选择目标实例：" +
                  string.Join(", ", matches.Select(h => h.InstanceId)));
        return null;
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
