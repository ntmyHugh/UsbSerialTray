using System.Threading;

namespace DshSerialTray.Services;

/// <summary>
/// Watches the CH342 serial and power-cycles a parent USB hub when the board's
/// USB link does not re-enumerate after a reboot.
/// </summary>
public sealed class HubRecoveryService
{
    private readonly PnpService _pnp = new();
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
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    public async Task StopAsync()
    {
        if (_cts is null) return;
        _cts.Cancel();
        if (_loop is not null)
        {
            try { await _loop; } catch (OperationCanceledException) { /* expected */ }
        }
        _cts.Dispose();
        _cts = null;
        _loop = null;
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        DateTime? missingSince = null;
        DateTime cooldownUntil = DateTime.MinValue;
        var attempts = 0;
        bool lastKnown = true;

        while (!ct.IsCancellationRequested)
        {
            var config = _config();
            var present = await _pnp.IsSerialPresentAsync();
            if (present != lastKnown)
            {
                lastKnown = present;
                SerialPresenceChanged?.Invoke(present);
                Log.Write(present ? "串口已出现" : "串口消失");
                StatusChanged?.Invoke(present ? "串口在线" : "串口缺失");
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

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, config.IntervalSeconds)), ct);
            }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task<bool> TryRecoverAsync(int attempt, AppConfig config, CancellationToken ct)
    {
        var chain = await _pnp.GetParentChainAsync(ct);
        if (chain.Count == 0)
        {
            Log.Write("找不到父级 Hub（串口设备或其父设备完全不在）");
            return false;
        }

        // Skip the CH342 composite device itself; reset the first parent hub that is present.
        foreach (var (instanceId, name) in chain)
        {
            if (instanceId.Contains("VID_1A86&PID_55D2", StringComparison.OrdinalIgnoreCase)) continue;
            if (!await _pnp.IsPresentAsync(instanceId, ct)) continue;

            Log.Write($"重置父 Hub：{name} ({instanceId})");
            StatusChanged?.Invoke($"重置 Hub：{name}");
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
}
