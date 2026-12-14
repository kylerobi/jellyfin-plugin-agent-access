using Jellyfin.Plugin.AgentAccess.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.AgentAccess;

/// <summary>
/// Gives AI assistants and scripts their own revocable, low-power token. They can read what the token's scopes allow and
/// propose changes, which run only when an administrator approves them in the Dashboard.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public const string PluginGuid = "7b04564c-354b-4c2b-b0f6-e496908cb81a";

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "Agent Access";

    public override string Description => "Scoped, revocable, read-mostly API access for AI assistants and scripts. Every change waits for your approval.";

    public override Guid Id => Guid.Parse(PluginGuid);

    public IEnumerable<PluginPageInfo> GetPages()
    {
        return new[]
        {
            new PluginPageInfo
            {
                Name = Name,
                DisplayName = "Agent Access",
                EmbeddedResourcePath = $"{GetType().Namespace}.Web.configPage.html",
                EnableInMainMenu = true,
                MenuIcon = "smart_toy"
            }
        };
    }
}
