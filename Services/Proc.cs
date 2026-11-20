using System.Diagnostics;
using System.Text;

namespace UsbSerialTray.Services;

/// <summary>Small helper around child processes with captured output.</summary>
public static class Proc
{
    public static async Task<(int Code, string Out, string Err)> RunAsync(
        string fileName,
        string arguments,
        CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo(fileName, arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        using var process = new Process { StartInfo = psi };
        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* ignore */ }
            throw;
        }
        return (process.ExitCode, await stdout, await stderr);
    }

    /// <summary>Run a PowerShell script through -EncodedCommand to avoid quoting issues.</summary>
    public static Task<(int Code, string Out, string Err)> RunPowerShellAsync(
        string script,
        CancellationToken ct = default)
    {
        var wrapped = "$ProgressPreference = 'SilentlyContinue'\n[Console]::OutputEncoding = [System.Text.Encoding]::UTF8\n" + script;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(wrapped));
        return RunAsync("powershell.exe", $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}", ct);
    }
}
