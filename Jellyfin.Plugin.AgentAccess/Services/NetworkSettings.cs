using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaBrowser.Common.Net;

namespace Jellyfin.Plugin.AgentAccess.Services;

/// <summary>What is known about Jellyfin's network settings: which values can't work, and which ones wait for a restart.</summary>
internal static partial class NetworkSettings
{
    /// <summary>Used as soon as they're saved. Everything else is only read when Jellyfin starts.</summary>
    private static readonly HashSet<string> Live = new(StringComparer.Ordinal)
    {
        nameof(NetworkConfiguration.EnableRemoteAccess), nameof(NetworkConfiguration.LocalNetworkSubnets), nameof(NetworkConfiguration.RemoteIPFilter),
        nameof(NetworkConfiguration.IsRemoteIPFilterBlacklist), nameof(NetworkConfiguration.PublishedServerUriBySubnet), nameof(NetworkConfiguration.EnablePublishedServerUriByRequest),
        nameof(NetworkConfiguration.PublicHttpPort), nameof(NetworkConfiguration.PublicHttpsPort),
    };

    public static bool NeedsRestart(string setting) => !Live.Contains(setting);

    /// <summary>What is wrong with a value, going only by the value itself.</summary>
    public static string? Check(string setting, JsonNode? value)
    {
        var list = (value as JsonArray)?.Select(x => x!.ToString()).ToList() ?? new List<string>();
        return setting switch
        {
            nameof(NetworkConfiguration.LocalNetworkSubnets) when list.FirstOrDefault(x => !IsRange(x.TrimStart('!'))) is { } bad => NotRange(setting, bad),
            nameof(NetworkConfiguration.RemoteIPFilter) when list.FirstOrDefault(x => !IsRange(x)) is { } bad => NotRange(setting, bad),
            nameof(NetworkConfiguration.KnownProxies) when list.FirstOrDefault(x => !IsRange(x) && !HostName().IsMatch(x)) is { } bad => $"KnownProxies: \"{Text.Clean(bad, 60)}\" isn't an address, range or host name.",
            nameof(NetworkConfiguration.LocalNetworkAddresses) when list.FirstOrDefault(x => !IPAddress.TryParse(x, out _)) is { } bad => $"LocalNetworkAddresses: \"{Text.Clean(bad, 60)}\" isn't an IP address.",
            nameof(NetworkConfiguration.PublishedServerUriBySubnet) when list.FirstOrDefault(x => !Published().IsMatch(x)) is { } bad => $"PublishedServerUriBySubnet: \"{Text.Clean(bad, 60)}\" must look like 192.168.1.0/24=http://example:8096, or use all, internal or external before the =.",
            _ => null,
        };
    }

    /// <summary>Reasons the new settings would not work on this machine. For the administrator only.</summary>
    public static IEnumerable<string> Problems(NetworkConfiguration now, NetworkConfiguration after)
    {
        if (!after.EnableIPv4 && !after.EnableIPv6)
        {
            yield return "EnableIPv4 and EnableIPv6 can't both be off: nothing could connect.";
        }

        if (after.EnableHttps && after.InternalHttpPort == after.InternalHttpsPort)
        {
            yield return "InternalHttpPort and InternalHttpsPort must be different.";
        }

        if ((after.EnableHttps && !now.EnableHttps) || (after.RequireHttps && !now.RequireHttps))
        {
            if (string.IsNullOrWhiteSpace(after.CertificatePath))
            {
                yield return "HTTPS needs a certificate file first (CertificatePath). Behind a reverse proxy that handles HTTPS, leave this off.";
            }
        }

        if (after.CertificatePath != now.CertificatePath && !string.IsNullOrWhiteSpace(after.CertificatePath) && !Opens(after))
        {
            yield return "CertificatePath: that file isn't there, or it can't be opened with the saved certificate password.";
        }

        if (after.InternalHttpPort != now.InternalHttpPort && !PortFree(after.InternalHttpPort))
        {
            yield return $"InternalHttpPort: port {after.InternalHttpPort} is used by another program, or Jellyfin isn't allowed to use it.";
        }

        if (after.EnableHttps && (after.InternalHttpsPort != now.InternalHttpsPort || !now.EnableHttps) && !PortFree(after.InternalHttpsPort))
        {
            yield return $"InternalHttpsPort: port {after.InternalHttpsPort} is used by another program, or Jellyfin isn't allowed to use it.";
        }

        var mine = NetworkInterface.GetAllNetworkInterfaces().SelectMany(x => x.GetIPProperties().UnicastAddresses).Select(x => x.Address).Append(IPAddress.Any).Append(IPAddress.IPv6Any).ToHashSet();
        foreach (var x in after.LocalNetworkAddresses.Except(now.LocalNetworkAddresses).Where(x => IPAddress.TryParse(x, out var ip) && !mine.Contains(ip)))
        {
            yield return $"LocalNetworkAddresses: this server doesn't have the address {x}.";
        }
    }

    public static string? Caution(string setting) => setting switch
    {
        nameof(NetworkConfiguration.InternalHttpPort) or nameof(NetworkConfiguration.InternalHttpsPort) => "Apps, bookmarks, a reverse proxy and Docker port settings that use the old port stop working.",
        nameof(NetworkConfiguration.RequireHttps) or nameof(NetworkConfiguration.EnableHttps) => "Behind a reverse proxy that handles HTTPS itself, this can cause endless redirects.",
        nameof(NetworkConfiguration.EnableRemoteAccess) => "Decides whether anyone outside your home network can connect.",
        nameof(NetworkConfiguration.LocalNetworkSubnets) => "Decides which addresses count as your home network.",
        nameof(NetworkConfiguration.RemoteIPFilter) or nameof(NetworkConfiguration.IsRemoteIPFilterBlacklist) => "Decides which outside addresses may connect.",
        nameof(NetworkConfiguration.KnownProxies) => "Addresses listed here can tell Jellyfin where a visitor comes from. List only your own proxy.",
        nameof(NetworkConfiguration.LocalNetworkAddresses) => "Jellyfin only answers on these addresses.",
        _ => null,
    };

    private static string NotRange(string setting, string bad) => $"{setting}: \"{Text.Clean(bad, 60)}\" isn't an IP address or range such as 192.168.1.0/24.";

    private static bool IsRange(string x) => IPAddress.TryParse(x, out _) || IPNetwork.TryParse(x, out _);

    private static bool PortFree(int port)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Any, port) { ExclusiveAddressUse = true };
            listener.Start();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static bool Opens(NetworkConfiguration c)
    {
        try
        {
            using var cert = X509CertificateLoader.LoadPkcs12FromFile(c.CertificatePath, string.IsNullOrEmpty(c.CertificatePassword) ? null : c.CertificatePassword);
            return cert.HasPrivateKey;
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9]([A-Za-z0-9.\-]{0,250}[A-Za-z0-9])?$")]
    private static partial Regex HostName();

    [GeneratedRegex(@"^[^=\s]{1,60}=https?://[^\s""'<>]{1,300}$")]
    private static partial Regex Published();
}

/// <summary>
/// Protects against network settings Jellyfin can't start with. Before a restart that uses new ones, the old settings file is
/// copied. When Jellyfin then starts a second time without having finished the first start, the copy is put back.
/// </summary>
internal static class NetworkRescue
{
    private const string FileName = "network-restart.json";

    /// <summary>The settings file as it was. A plain copy, so an administrator can put it back by hand.</summary>
    private const string OldFileName = "network-before.xml";

    public sealed record Copy(Guid Proposal, string File, int Starts, bool Restored);

    public static void Prepare(string dataFolder, Guid proposal, string file, string old) 
    {
        Data.PrivateFile.Write(Path.Combine(dataFolder, OldFileName), old);
        Save(dataFolder, new Copy(proposal, file, 0, false));
    }

    public static Copy? Current(string dataFolder)
    {
        var path = Path.Combine(dataFolder, FileName);
        return File.Exists(path) ? System.Text.Json.JsonSerializer.Deserialize<Copy>(File.ReadAllText(path)) : null;
    }

    public static void Clear(string dataFolder)
    {
        File.Delete(Path.Combine(dataFolder, FileName));
        File.Delete(Path.Combine(dataFolder, OldFileName));
    }

    /// <summary>Runs very early in every start, before anything else of this plugin.</summary>
    public static void OnStart(string dataFolder)
    {
        try
        {
            if (Current(dataFolder) is not { } copy || copy.Restored)
            {
                return;
            }

            if (copy.Starts > 0)
            {
                File.WriteAllText(copy.File, File.ReadAllText(Path.Combine(dataFolder, OldFileName)));
            }

            Save(dataFolder, copy with { Starts = copy.Starts + 1, Restored = copy.Starts > 0 });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            // Nothing can be logged this early, and Jellyfin has to go on starting.
            Console.Error.WriteLine("Agent Access could not check for unfinished network settings: " + ex.Message);
        }
    }

    private static void Save(string dataFolder, Copy copy) => Data.PrivateFile.Write(Path.Combine(dataFolder, FileName), System.Text.Json.JsonSerializer.Serialize(copy));
}
