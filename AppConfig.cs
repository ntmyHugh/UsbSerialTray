using System.IO;
using System.Text.Json;

namespace DshSerialTray;

public sealed class AppConfig
{
    /// <summary>Seconds between serial-presence checks.</summary>
    public int IntervalSeconds { get; set; } = 2;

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

    /// <summary>After the serial recovers, re-attach it on the remote host over SSH.</summary>
    public bool AutoAttachRemote { get; set; } = false;

    public string SshHost { get; set; } = "linuxServer";

    public string RemoteAttachCommand { get; set; } = "bash $HOME/.dsh/bin/serial.sh ensure --wait 30";

    /// <summary>Register the app in HKCU Run at logon.</summary>
    public bool Autostart { get; set; } = false;

    public static string Directory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DshSerialTray");

    public static string FilePath => Path.Combine(Directory, "config.json");

    public static AppConfig Load()
    {
        try
        {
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
