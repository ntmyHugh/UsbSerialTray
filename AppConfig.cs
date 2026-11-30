using System.IO;
using System.Text.Json;

namespace UsbSerialTray;

public sealed class AppConfig
{
    /// <summary>How long a fast-probe window lasts after the serial disappears.</summary>
    public int ProbeWindowSeconds { get; set; } = 30;

    /// <summary>Check interval inside the probe window.</summary>
    public int ProbeIntervalSeconds { get; set; } = 5;

    /// <summary>Heartbeat when idle; 0 means fully silent until an event or manual check.</summary>
    public int IdleHeartbeatSeconds { get; set; } = 120;

    /// <summary>Seconds the serial must stay missing before a hub reset is attempted.</summary>
    public int DebounceSeconds { get; set; } = 5;

    /// <summary>Maximum resets in one outage before backing off.</summary>
    public int MaxRetries { get; set; } = 3;

    public bool AutoRecover { get; set; } = true;

    /// <summary>Seconds to wait after a reset before checking again.</summary>
    public int SettleSeconds { get; set; } = 8;

    /// <summary>Seconds to pause after all retries failed.</summary>
    public int CooldownSeconds { get; set; } = 300;

    /// <summary>Optional instance IDs to try when auto-detection cannot find a hub.</summary>
    public List<string> HubOverride { get; set; } = [];

    /// <summary>Last observed parent-hub chain, cached so recovery also works while the serial is absent.</summary>
    public List<string> LastHubChain { get; set; } = [];

    /// <summary>VID/PID of the machine-internal hub that carries the serial (never touch other hubs).</summary>
    public string TargetHubVid { get; set; } = "05E3";
    public string TargetHubPid { get; set; } = "0610";

    /// <summary>Exact instance ID of the target hub; disambiguates identical VID/PID hubs.</summary>
    public string TargetHubInstance { get; set; } = "";


    /// <summary>After the serial recovers, re-attach it on the remote host over SSH.</summary>
    public bool AutoAttachRemote { get; set; } = false;

    public string SshHost { get; set; } = "linuxServer";

    public string RemoteAttachCommand { get; set; } = "bash $HOME/.dsh/bin/serial.sh ensure --wait 30";

    /// <summary>Register the app in HKCU Run at logon.</summary>
    public bool Autostart { get; set; } = false;

    public static string Directory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "UsbSerialTray");

    public static string FilePath => Path.Combine(Directory, "config.json");

    /// <summary>Copy the pre-rename DshSerialTray config next to the new one on first run.</summary>
    private static void TryMigrateLegacyConfig()
    {
        try
        {
            if (File.Exists(FilePath)) return;
            var legacy = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DshSerialTray", "config.json");
            if (File.Exists(legacy))
            {
                System.IO.Directory.CreateDirectory(Directory);
                File.Copy(legacy, FilePath);
            }
        }
        catch { /* best effort */ }
    }

    public static AppConfig Load()
    {
        try
        {
            TryMigrateLegacyConfig();
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                return JsonSerializer.Deserialize<AppConfig>(json) ?? new AppConfig();
            }
        }
        catch
        {
            // fall back to defaults on a broken file
        }
        return new AppConfig();
    }

    public void Save()
    {
        System.IO.Directory.CreateDirectory(Directory);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }
}
