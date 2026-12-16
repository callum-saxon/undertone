using Undertone.Engine.Storage;

namespace Undertone.Desktop.Platform;

/// <summary>A small log in %LOCALAPPDATA%\Undertone\undertone.log, for when something goes wrong.</summary>
internal static class Log
{
    private static readonly object Gate = new();

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(AppPaths.LocalFolder);
                var file = AppPaths.LogFile;
                if (File.Exists(file) && new FileInfo(file).Length > 1_000_000) File.Move(file, file + ".old", overwrite: true);
                File.AppendAllText(file, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
        }
        catch (Exception)
        {
            // Logging must never stop the app.
        }
    }
}
