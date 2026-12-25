// Structured JSONL operation log.
using System.IO;
using System.Text;

namespace CoolControl.Core;

public static class StructuredLog
{
    private static readonly object Gate = new();
    private static string Path => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CoolControl", "operations.jsonl");

    private static string Esc(string? s)
    {
        if (s == null) return "";
        return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n");
    }

    public static void Op(string component, string operation, string result, string errorCode, long durationMs, string detail)
    {
        try
        {
            string? dir = System.IO.Path.GetDirectoryName(Path);
            if (dir != null && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            string line = "{\"timestamp\":\"" + DateTime.UtcNow.ToString("o") + "\",\"component\":\"" + Esc(component)
                + "\",\"operation\":\"" + Esc(operation) + "\",\"result\":\"" + Esc(result)
                + "\",\"errorCode\":\"" + Esc(errorCode) + "\",\"durationMs\":" + durationMs
                + ",\"detail\":\"" + Esc(detail) + "\"}";
            lock (Gate) File.AppendAllText(Path, line + Environment.NewLine, Encoding.UTF8);
        }
        catch { }
    }
}
