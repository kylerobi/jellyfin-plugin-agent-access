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
