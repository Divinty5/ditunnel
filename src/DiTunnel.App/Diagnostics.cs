using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;

namespace DiTunnel.App;

public static partial class Diagnostics
{
    // Export only the existing sanitized stage log format. Never copy profiles or runtime configs.
    [GeneratedRegex(@"^\S+ (?:STAGE_[A-Z_]+|ERROR_[A-Za-z0-9_-]+|PHYSICAL_INTERFACE_\d+|TAKEOVER_OTHER_VPN|CONNECTED|STOPPED|CANCELLED|EXIT_-?\d+)$")]
    private static partial Regex SafeLine();

    // Only the sanitized desktop stage history is copied, never profile files,
    // raw Xray output, addresses, or arbitrary native exception messages.
    [GeneratedRegex(@"^\S+ (?:STAGE_[A-Z_]+|ERROR_[A-Za-z0-9_-]+|PHYSICAL_INTERFACE_\d+|TUNNEL_INTERFACE_\d+|DNS_(?:INTERFACE|NRPT)_READY|TAKEOVER_OTHER_VPN|CORPORATE_DNS_PRESERVED|PROBE_WARNING|PROBE_RESULT_(?:CONFIRMED|UNCONFIRMED|TIMEOUT|TLS|DNS|CONNECTION|OFFLINE|CONTROL_SERVICE|RUNTIME|SERVICE_STOPPED|CONFIGURATION|PERMISSION|CANCELLED|OTHER)|PROBE_EXCEPTION_[A-Za-z0-9_]+|PROBE_SOCKET_\d+|KILL_SWITCH_(?:ACTIVE|INACTIVE)|CONNECTED|STOPPED|CANCELLED|EXIT_-?\d+)$")]
    private static partial Regex NetworkLine();

    internal static string NetworkJournal(string? directory = null, DateTimeOffset? clock = null)
    {
        const int limit = 96;
        directory ??= AppPaths.StateDirectory;
        var now = clock ?? DateTimeOffset.Now;
        var files = new List<string> { Path.Combine(directory, "last-network.log") };
        try
        {
            var history = Path.Combine(directory, "logs");
            if (Directory.Exists(history))
                files.AddRange(Directory.EnumerateFiles(history, "network-*.log")
                    .Select(path => new FileInfo(path)).Where(file => file.LastWriteTimeUtc >= now.UtcDateTime.AddDays(-3))
                    .OrderByDescending(file => file.LastWriteTimeUtc).Take(30).Select(file => file.FullName));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        var events = new HashSet<(DateTimeOffset Time, string Code)>();
        foreach (var file in files)
        {
            try
            {
                // The live file may be rotated or appended while the user copies.
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length > 2 * 1024 * 1024) continue;
                using var input = new StreamReader(stream);
                for (var count = 0; count < 10000 && input.ReadLine() is { } line; count++)
                {
                    if (line.Length > 200 || !NetworkLine().IsMatch(line)) continue;
                    var split = line.IndexOf(' ');
                    if (!DateTimeOffset.TryParse(line[..split], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
                        || time < now.AddDays(-3) || time > now.AddMinutes(5)) continue;
                    events.Add((time, line[(split + 1)..]));
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        var recent = events.OrderBy(item => item.Time).ThenBy(item => item.Code, StringComparer.Ordinal).TakeLast(limit).ToArray();
        if (recent.Length == 0) return "";
        return $"Сетевой журнал Windows · последние 72 ч · {events.Count} событий\n"
            + (recent.Length < events.Count ? $"Показаны последние {recent.Length} событий.\n" : "")
            + string.Join("\n", recent.Select(item => $"{item.Time.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz} | {item.Code}"));
    }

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
