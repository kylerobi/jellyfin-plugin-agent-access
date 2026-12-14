using System.Globalization;
using System.Text;

namespace Jellyfin.Plugin.AgentAccess.Services;

/// <summary>Cleans text an agent sends before anyone sees it.</summary>
public static class Text
{
    /// <summary>
    /// Trims, cuts to <paramref name="max"/> characters, and removes control characters (except new lines and tabs) and
    /// invisible formatting characters such as right-to-left overrides and zero-width spaces, which could make text on
    /// the approval card read differently from what it really says.
    /// </summary>
    public static string Clean(string? s, int max)
    {
        if (string.IsNullOrEmpty(s))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(Math.Min(s.Length, max + 16));
        foreach (var c in s.Replace("\r\n", "\n", StringComparison.Ordinal))
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(c);
            if ((cat == UnicodeCategory.Control && c != '\n' && c != '\t') || cat == UnicodeCategory.Format)
            {
                continue;
            }

            sb.Append(c);
        }

        var clean = sb.ToString().Trim();
        return clean.Length <= max ? clean : clean[..max];
    }

    /// <summary>True when the text had characters <see cref="Clean"/> would remove.</summary>
    public static bool HadHidden(string? s) =>
        !string.IsNullOrEmpty(s) && s.Any(c => (char.IsControl(c) && c != '\n' && c != '\t' && c != '\r') || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format);
}
