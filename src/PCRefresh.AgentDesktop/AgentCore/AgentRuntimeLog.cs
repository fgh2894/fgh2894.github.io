using System.IO;

namespace PCRefresh.AgentDesktop.AgentCore;

public static class AgentRuntimeLog
{
    public static string GetLogPath()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCRefresh", "Logs");
        Directory.CreateDirectory(root);
        return Path.Combine(root, $"agent-{DateTime.Now:yyyyMMdd}.log");
    }

    public static void Write(string message)
    {
        File.AppendAllText(GetLogPath(), $"[{DateTimeOffset.Now:O}] {message}{Environment.NewLine}");
    }
}
