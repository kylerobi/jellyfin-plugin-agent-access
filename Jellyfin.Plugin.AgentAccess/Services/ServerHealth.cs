using System.Diagnostics;
using System.Net;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AgentAccess.Services;

/// <summary>
/// Looks whether the server still works. The same look is taken before and after a change, so only something that worked
/// before and doesn't afterwards counts against the change.
/// </summary>
public class ServerHealth
{
    public const string Answers = "Jellyfin still answers";
    public const string WebClient = "The web client still loads";
    public const string PluginsRun = "All plugins still run";
    public const string Folders = "Library folders are still there";
    public const string Encoder = "A short test video can be encoded";

    private readonly ILibraryManager _library;
    private readonly IPluginManager _plugins;
    private readonly IMediaEncoder _encoder;
    private readonly ILogger<ServerHealth> _logger;

    public ServerHealth(ILibraryManager library, IPluginManager plugins, IMediaEncoder encoder, ILogger<ServerHealth> logger)
    {
        _library = library;
        _plugins = plugins;
        _encoder = encoder;
        _logger = logger;
    }

    /// <summary>The address a request came in on, which is known to work, for checking that the server still answers.</summary>
    public static Uri OwnAddress(Microsoft.AspNetCore.Http.HttpContext http)
    {
        var c = http.Connection;
        var ip = c.LocalIpAddress is null ? IPAddress.Loopback : c.LocalIpAddress.IsIPv4MappedToIPv6 ? c.LocalIpAddress.MapToIPv4() : c.LocalIpAddress;
        var secure = http.Features.Get<Microsoft.AspNetCore.Connections.Features.ITlsHandshakeFeature>() is not null;
        return new UriBuilder(secure ? "https" : "http", ip.ToString(), c.LocalPort, http.Request.PathBase.Value?.TrimEnd('/') + "/").Uri;
    }

    /// <summary>What was seen at one moment.</summary>
    public sealed record Look(Dictionary<string, bool> Works, HashSet<string> Plugins, HashSet<string> Folders);

    /// <param name="address">The address the administrator's own request came in on, as Jellyfin sees it.</param>
    public async Task<Look> Take(Uri address, CancellationToken ct = default)
    {
        using var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            // It only ever calls itself, where the certificate is for the public name.
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
        };
        using var http = new HttpClient(handler) { BaseAddress = address, Timeout = TimeSpan.FromSeconds(20) };
        var works = new Dictionary<string, bool>
        {
            [Answers] = await Get(http, "health", ct).ConfigureAwait(false) && await Get(http, "System/Info/Public", ct).ConfigureAwait(false),
            [WebClient] = await Get(http, "web/index.html", ct).ConfigureAwait(false),
        };
        return new Look(
            works,
            _plugins.Plugins.Where(p => p.Manifest.Status == PluginStatus.Active && p.Instance is not null).Select(p => p.Name).ToHashSet(),
            _library.GetVirtualFolders().SelectMany(f => (f.Locations ?? Array.Empty<string>()).Where(Directory.Exists).Select(x => f.Name + "\n" + x)).ToHashSet());
    }

    /// <summary>One line per check. Null means it didn't work before either, so it says nothing about the change.</summary>
    public static List<Data.CheckLine> Compare(Look before, Look after) => new()
    {
        Line(Answers, before, after),
        Line(WebClient, before, after),
        new Data.CheckLine { Name = PluginsRun, Passed = before.Plugins.IsSubsetOf(after.Plugins) },
        new Data.CheckLine { Name = Folders, Passed = before.Folders.IsSubsetOf(after.Folders) },
    };

    private static Data.CheckLine Line(string name, Look before, Look after) => new() { Name = name, Passed = before.Works[name] ? after.Works[name] : null };

    /// <summary>
    /// Encodes one second of a plain picture with the given settings. Wrong graphics card settings are saved without
    /// complaint and only show when someone presses play, so this is the only way to know.
    /// </summary>
    public async Task<bool> CanEncode(EncodingOptions options)
    {
        var program = string.IsNullOrWhiteSpace(options.EncoderAppPath) ? _encoder.EncoderPath : options.EncoderAppPath;
        if (string.IsNullOrEmpty(program))
        {
            return false;
        }

        var encoder = options.EnableHardwareEncoding && options.HardwareAccelerationType != HardwareAccelerationType.none
            ? "h264_" + options.HardwareAccelerationType
            : "libx264";
        var args = new List<string> { "-hide_banner", "-nostdin", "-v", "error" };
        var filter = "format=yuv420p";
        switch (options.HardwareAccelerationType)
        {
            case HardwareAccelerationType.nvenc:
                args.AddRange(new[] { "-init_hw_device", "cuda=hw:0" });
                break;
            case HardwareAccelerationType.qsv:
                args.AddRange(new[] { "-init_hw_device", "qsv=hw" + (OperatingSystem.IsLinux() && !string.IsNullOrEmpty(options.QsvDevice) ? ",child_device=" + options.QsvDevice : string.Empty) });
                filter = "format=nv12";
                break;
            case HardwareAccelerationType.vaapi:
                args.AddRange(new[] { "-init_hw_device", "vaapi=hw:" + options.VaapiDevice, "-filter_hw_device", "hw" });
                filter = "format=nv12,hwupload" + (options.EnableHardwareEncoding ? string.Empty : ",hwdownload,format=nv12");
                break;
            case HardwareAccelerationType.videotoolbox:
                args.AddRange(new[] { "-init_hw_device", "videotoolbox=hw" });
                break;
            case HardwareAccelerationType.rkmpp:
                args.AddRange(new[] { "-init_hw_device", "rkmpp=hw" });
                filter = "format=nv12";
                break;
        }

        args.AddRange(new[] { "-f", "lavfi", "-i", "color=c=gray:s=640x360:r=10:d=1", "-vf", filter, "-c:v", encoder, "-f", "null", "-" });
        try
        {
            using var process = new Process { StartInfo = new ProcessStartInfo(program) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true } };
            args.ForEach(process.StartInfo.ArgumentList.Add);
            process.Start();
            var errors = process.StandardError.ReadToEndAsync();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                process.Kill(true);
                return false;
            }

            if (process.ExitCode != 0)
            {
                _logger.LogInformation("The test video could not be encoded with {Encoder}: {Error}", encoder, (await errors.ConfigureAwait(false)).Trim());
            }

            return process.ExitCode == 0;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            _logger.LogInformation(ex, "The test video could not be encoded");
            return false;
        }
    }

    private static async Task<bool> Get(HttpClient http, string path, CancellationToken ct)
    {
        try
        {
            using var r = await http.GetAsync(path, ct).ConfigureAwait(false);
            return r.StatusCode is HttpStatusCode.OK;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }
}
