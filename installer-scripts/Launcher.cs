using System;
using System.Diagnostics;
using System.IO;
using System.Text;

internal static class CollabLauncher
{
    [STAThread]
    private static int Main(string[] args)
    {
        string rootDir = AppDomain.CurrentDomain.BaseDirectory;
        string targetExe = Path.Combine(rootDir, "app", "LazerCollab.exe");

        if (!File.Exists(targetExe))
            return 1;

        var argBuilder = new StringBuilder();
        for (int i = 0; i < args.Length; i++)
        {
            if (i > 0)
                argBuilder.Append(' ');

            string a = args[i] ?? string.Empty;
            if (a.Length == 0 || a.IndexOfAny(new[] { ' ', '\t', '"' }) >= 0)
            {
                argBuilder.Append('"').Append(a.Replace("\"", "\\\"")).Append('"');
            }
            else
            {
                argBuilder.Append(a);
            }
        }

        var psi = new ProcessStartInfo
        {
            FileName = targetExe,
            Arguments = argBuilder.ToString(),
            WorkingDirectory = Path.Combine(rootDir, "app"),
            UseShellExecute = false,
        };

        Process.Start(psi);
        return 0;
    }
}
