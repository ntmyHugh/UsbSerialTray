using System.IO;
using System.Text.RegularExpressions;

namespace UsbSerialTray.Services;

public sealed record UsbDevice(string BusId, string VidPid, string Name, string State)
{
    public bool IsSharedOrAttached => !State.Equals("Not shared", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Thin wrapper around the usbipd-win CLI.</summary>
public sealed class UsbipdService
{
    private static readonly string[] Candidates =
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "usbipd-win", "usbipd.exe"),
        "usbipd",
    ];

    private static readonly Regex DeviceLine = new(
        @"^(?<busid>\S+)\s+(?<vidpid>[0-9A-Fa-f]{4}:[0-9A-Fa-f]{4})\s+(?<name>.+?)\s{2,}(?<state>Not shared|Shared|Attached)\s*$",
        RegexOptions.Compiled);

    public string Executable { get; }

    public UsbipdService()
    {
        Executable = Candidates.FirstOrDefault(File.Exists) ?? "usbipd";
    }

    public async Task<List<UsbDevice>> ListAsync(CancellationToken ct = default)
    {
        var (code, stdout, stderr) = await Proc.RunAsync(Executable, "list", ct);
        if (code != 0)
            throw new InvalidOperationException($"usbipd list failed ({code}): {stderr.Trim()}");

        var devices = new List<UsbDevice>();
        foreach (var raw in stdout.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var m = DeviceLine.Match(line);
            if (m.Success)
            {
                devices.Add(new UsbDevice(
                    m.Groups["busid"].Value,
                    m.Groups["vidpid"].Value.ToLowerInvariant(),
                    m.Groups["name"].Value.Trim(),
                    m.Groups["state"].Value));
            }
        }
        return devices;
    }

    public async Task<string> BindAsync(string busId, CancellationToken ct = default)
    {
        var (code, stdout, stderr) = await Proc.RunAsync(Executable, $"bind --busid {busId}", ct);
        return code == 0 ? stdout.Trim() : throw new InvalidOperationException(stderr.Trim());
    }

    public async Task<string> UnbindAsync(string busId, CancellationToken ct = default)
    {
        var (code, stdout, stderr) = await Proc.RunAsync(Executable, $"unbind --busid {busId}", ct);
        return code == 0 ? stdout.Trim() : throw new InvalidOperationException(stderr.Trim());
    }

    public async Task<string> UnbindAllAsync(CancellationToken ct = default)
    {
        var (code, stdout, stderr) = await Proc.RunAsync(Executable, "unbind --all", ct);
        return code == 0 ? stdout.Trim() : throw new InvalidOperationException(stderr.Trim());
    }
}
