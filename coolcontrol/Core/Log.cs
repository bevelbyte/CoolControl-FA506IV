// Simple text log.
using System.IO;

namespace CoolControl.Core;

public static class Log
{
    public static string Path = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CoolControl", "log.txt");
    private static readonly object Gate = new();

    public static void W(string msg)
    {
        try
        {
            lock (Gate)
            {
                string? dir = System.IO.Path.GetDirectoryName(Path);
                if (dir != null && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                if (File.Exists(Path) && new FileInfo(Path).Length > 1048576) File.Delete(Path);
                File.AppendAllText(Path, "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + msg + "\r\n");
            }
        }
        catch { }
    }
}
