using System.IO;
using System.Text;

namespace DeWebPcShellPoc;

/// <summary>Plain-text diagnostics for headless PoC runs. Never writes cookie values.</summary>
internal static class Log
{
    private static readonly object Gate = new();

    public static string Path => AppPaths.FilePath("poc.log");

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                AppPaths.Ensure();
                if (File.Exists(Path) && new FileInfo(Path).Length > 2 * 1024 * 1024)
                {
                    try { File.Move(Path, Path + ".1", overwrite: true); }
                    catch { }
                }
                File.AppendAllText(
                    Path,
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + message + Environment.NewLine,
                    Encoding.UTF8);
            }
        }
        catch
        {
            // Diagnostics must never take the shell down.
        }
    }
}
