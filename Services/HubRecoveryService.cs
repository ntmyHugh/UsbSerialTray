using System.Threading;

namespace UsbSerialTray.Services;

/// <summary>
/// Watches the CH342 serial with a three-state machine:
///   Active  -> no polling; wakes on USB hub device events (plus a slow heartbeat)
///   Probing -> after a disappearance, checks every ProbeIntervalSeconds for
///              ProbeWindowSeconds and attempts a hub reset when needed
///   Idle    -> silent; waits for an event, the idle heartbeat or a manual check
///
/// The WMI PnP queries used earlier were removed: a single Win32_PnPEntity
/// enumeration takes seconds and a WITHIN-1 WMI event subscription keeps the
/// provider busy permanently.
/// </summary>
public sealed class HubRecoveryService
{
    private enum State { Active, Probing, Idle }

    private readonly PnpService _pnp = new();
    private readonly UsbipdService _usbipd = new();
    private readonly DeviceEventWatcher _deviceEvents = new();
    private readonly ManualResetEventSlim _wake = new(false);
    private readonly Func<AppConfig> _config;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public HubRecoveryService(Func<AppConfig> config) => _config = config;

    public event Action<bool>? SerialPresenceChanged;
    public event Action<string>? StatusChanged;

    public bool Running => _loop is { IsCompleted: false };

    public void Start()
    {
        if (Running) return;
        _cts = new CancellationTokenSource();
        _deviceEvents.Changed += Wake;
        _deviceEvents.Start();
        _ = Task.Run(() => ReenableDisabledTargetAsync(_cts.Token));
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    public async Task StopAsync()
    {
        if (_cts is null) return;
        _cts.Cancel();
        _wake.Set();
        _deviceEvents.Changed -= Wake;
        _deviceEvents.Dispose();
        if (_loop is not null)
        {
            try { await _loop; } catch (OperationCanceledException) { /* expected */ }
        }
        _cts.Dispose();
        _cts = null;
        _loop = null;
        _wake.Reset();
    }

    private void Wake()
    {
        _wake.Set();
    }

    private async Task<bool> IsSerialPresentAsync(CancellationToken ct = default)
    {
        var listed = await _usbipd.HasDeviceAsync("1a86:55d2", ct);
        if (listed.HasValue) return listed.Value;
        Log.Write("usbipd list 不可用，无法判断串口状态");
        return false;
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        State? state = null;
        DateTime probeDeadline = default;
        var attempts = 0;
        var lastAttempt = DateTime.MinValue;
        bool? lastKnown = null;

        while (!ct.IsCancellationRequested)
        {
            var config = _config();
            var present = await IsSerialPresentAsync(ct);

            if (lastKnown != present)
            {
                var wasMissing = lastKnown == false;
                lastKnown = present;
                SerialPresenceChanged?.Invoke(present);
                Log.Write(present ? "串口在线" : "串口不可用");
                StatusChanged?.Invoke(present ? "串口在线" : "串口不可用");
                if (present && wasMissing && config.AutoAttachRemote)
                {
                    _ = AttachRemoteAsync(config, ct);
                }
            }

            if (present)
            {
                if (state != State.Active)
                {
                    state = State.Active;
                    StatusChanged?.Invoke("串口在线（事件驱动）");
                }
                attempts = 0;
            }
            else
            {
                if (state is null or State.Active)
                {
                    state = State.Probing;
                    probeDeadline = DateTime.UtcNow.AddSeconds(Math.Max(5, config.ProbeWindowSeconds));
                    attempts = 0;
                    lastAttempt = DateTime.MinValue;
                    Log.Write($"串口不可用，进入 {Math.Max(5, config.ProbeWindowSeconds)}s 探测窗口");
                }

                if (state == State.Probing)
                {
                    var now = DateTime.UtcNow;
                    if (now >= probeDeadline || attempts >= config.MaxRetries)
                    {
                        state = State.Idle;
                        Log.Write($"探测窗口结束（重置 {attempts} 次），进入静默，等待事件或心跳");
                        StatusChanged?.Invoke("静默等待串口事件");
                    }
                    else if ((now - lastAttempt).TotalSeconds >= Math.Max(1, config.DebounceSeconds))
                    {
                        attempts++;
                        lastAttempt = now;
                        StatusChanged?.Invoke($"尝试恢复（{attempts}/{config.MaxRetries}）…");
                        await TryRecoverAsync(attempts, config, ct);
                    }
                }
            }

            var wait = state switch
            {
                State.Probing => TimeSpan.FromSeconds(Math.Max(1, config.ProbeIntervalSeconds)),
                State.Active => TimeSpan.FromSeconds(Math.Max(30, config.IdleHeartbeatSeconds)),
                _ => TimeSpan.FromSeconds(Math.Max(0, config.IdleHeartbeatSeconds)),
            };

            try
            {
                if (wait <= TimeSpan.Zero)
                {
                    _wake.Wait(ct);
                }
                else
                {
                    _wake.Wait(wait, ct);
                }
                _wake.Reset();
            }
            catch (OperationCanceledException) { break; }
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

    /// <summary>Safety net: if the configured target hub is disabled, enable it again.</summary>
    private async Task ReenableDisabledTargetAsync(CancellationToken ct)
    {
        var instanceId = _config().TargetHubInstance;
        if (string.IsNullOrWhiteSpace(instanceId)) return;
        try
        {
            if (!await _pnp.IsDisabledAsync(instanceId, ct)) return;
            Log.Write($"启动检查：目标 Hub 被禁用，正在恢复 {instanceId}");
            var (ok, message) = await _pnp.EnableAsync(instanceId, 3, ct);
            Log.Write($"启动检查：Hub 恢复{(ok ? "成功" : "失败")}：{message}");
        }
        catch (Exception ex)
        {
            Log.Write("启动安全检查失败：" + ex.Message);
        }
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
