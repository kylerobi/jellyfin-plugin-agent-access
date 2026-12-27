using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.AgentAccess.Services;

/// <summary>
/// Jellyfin doesn't tell a refresh's caller that a metadata site failed; it only writes it to its log. This reads
/// what was added to the log since a moment, and keeps the site's name only.
/// </summary>
internal sealed partial class LogPosition
{
    private readonly string _folder;
    private readonly Dictionary<string, long> _sizes;

    private LogPosition(string folder, Dictionary<string, long> sizes)
    {
        _folder = folder;
        _sizes = sizes;
    }

    public static LogPosition Now(string folder) => new(folder, Files(folder).ToDictionary(f => f.FullName, f => f.Length));

    public Dictionary<string, int> SiteErrors()
    {
        var found = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in NewLines())
        {
            if (SiteError().Match(line) is { Success: true } m)
            {
                var site = m.Groups[1].Value;
                found[site] = found.GetValueOrDefault(site) + 1;
            }
        }

        return found;
    }

    /// <summary>Error lines added since. For the administrator only: they can hold names and paths.</summary>
    public List<string> Errors() => NewLines().Where(x => x.Contains("] [ERR] ", StringComparison.Ordinal) || x.Contains("] [FTL] ", StringComparison.Ordinal)).ToList();

    /// <summary>Errors per metadata site in the last 24 hours.</summary>
    public static Dictionary<string, int> SiteErrorsLastDay(string folder) => LastDay(folder).Select(x => SiteError().Match(x)).Where(m => m.Success)
        .GroupBy(m => m.Groups[1].Value, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

    public static int CountLastDay(string folder, string text) => LastDay(folder).Count(x => x.Contains("] [ERR] ", StringComparison.Ordinal) && x.Contains(text, StringComparison.Ordinal));

    /// <summary>There is one file for each day, and its lines start with the time only: [HH:mm:ss.fff].</summary>
    private static IEnumerable<string> LastDay(string folder)
    {
        const long Most = 20_000_000;
        var now = DateTime.Now;
        foreach (var file in Files(folder).Where(f => f.LastWriteTime > now.AddDays(-1)))
        {
            var today = file.Name.StartsWith("log_" + now.ToString("yyyyMMdd", CultureInfo.InvariantCulture), StringComparison.Ordinal);
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            stream.Seek(Math.Max(0, stream.Length - Most), SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (reader.ReadLine() is { } line)
            {
                if (today || (line.Length > 9 && line[0] == '[' && TimeSpan.TryParseExact(line.AsSpan(1, 8), @"hh\:mm\:ss", CultureInfo.InvariantCulture, out var time) && time > now.TimeOfDay))
                {
                    yield return line;
                }
            }
        }
    }

    private IEnumerable<string> NewLines()
    {
        foreach (var file in Files(_folder))
        {
            var from = _sizes.GetValueOrDefault(file.FullName);
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length <= from)
            {
                continue;
            }

            stream.Seek(from, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (reader.ReadLine() is { } line)
            {
                yield return line;
            }
        }
    }

    private static IEnumerable<FileInfo> Files(string folder) => new DirectoryInfo(folder).EnumerateFiles("log_*.log");

    [GeneratedRegex(@"MetadataService: Error in ""?([^/\\""]{1,60}?)""? for ")]
    private static partial Regex SiteError();
}
