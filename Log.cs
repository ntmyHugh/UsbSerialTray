using System.IO;

namespace UsbSerialTray;

public static class Log
{
    private static readonly object Gate = new();
    private static readonly string FilePath = Path.Combine(AppConfig.Directory, "app.log");

    public static event Action<string>? LineWritten;

    public static void Write(string message)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}";
        lock (Gate)
        {
            try
            {
                System.IO.Directory.CreateDirectory(AppConfig.Directory);
                File.AppendAllText(FilePath, line + Environment.NewLine);
            }
            catch
            {
                // logging must never throw
            }
        }
        LineWritten?.Invoke(line);
    }
}
