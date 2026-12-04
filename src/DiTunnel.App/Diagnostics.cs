using System.IO.Compression;
using System.Text.RegularExpressions;

namespace DiTunnel.App;

public static partial class Diagnostics
{
    // Export only the existing sanitized stage log format. Never copy profiles or runtime configs.
    [GeneratedRegex(@"^\S+ (?:STAGE_[A-Z_]+|ERROR_[A-Za-z0-9_-]+|PHYSICAL_INTERFACE_\d+|TAKEOVER_OTHER_VPN|CONNECTED|STOPPED|CANCELLED|EXIT_-?\d+)$")]
    private static partial Regex SafeLine();

    public static void Export(string destination, string? directory = null)
    {
        directory ??= AppPaths.StateDirectory;
        using var zip = ZipFile.Open(destination, ZipArchiveMode.Create);
        using (var writer = new StreamWriter(zip.CreateEntry("version.txt").Open()))
            writer.WriteLine($"Di-Tunnel {UserSettings.Version}\n{Environment.OSVersion}\n{DateTimeOffset.Now:O}");
        if (App.ReadPreviousExitReport?.Invoke() is { } report)
            using (var writer = new StreamWriter(zip.CreateEntry("error-report.txt").Open())) writer.Write(report);
        var files = new List<string>();
        var current = Path.Combine(directory, "last-network.log");
        if (File.Exists(current)) files.Add(current);
        var xray = Path.Combine(directory, "last-xray.log");
        if (File.Exists(xray) && File.GetLastWriteTimeUtc(xray) >= DateTime.UtcNow.AddDays(-3)) files.Add(xray);
        var shell = Path.Combine(directory, "taskbar-icon.log");
        if (File.Exists(shell)) files.Add(shell);
        var history = Path.Combine(directory, "logs");
        if (Directory.Exists(history)) files.AddRange(Directory.GetFiles(history, "network-*.log").Where(path => File.GetLastWriteTimeUtc(path) >= DateTime.UtcNow.AddDays(-3)).OrderByDescending(File.GetLastWriteTimeUtc).Take(30));
        foreach (var file in files)
        {
            using var input = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            using var output = new StreamWriter(zip.CreateEntry(Path.GetFileName(file)).Open());
            if (Path.GetFileName(file).Equals("last-xray.log", StringComparison.OrdinalIgnoreCase))
            {
                for (var count = 0; count < 20 && input.ReadLine() is { } line; count++)
                    if (SafeLine().IsMatch(line)) output.WriteLine(line);
                continue;
            }
            for (var count = 0; count < 10000 && input.ReadLine() is { } line; count++)
                if (SafeLine().IsMatch(line) && DateTimeOffset.TryParse(line.Split(' ', 2)[0], out _)) output.WriteLine(line);
        }
    }
}
