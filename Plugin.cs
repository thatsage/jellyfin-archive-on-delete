using System;
using System.Collections.Generic;
using System.Globalization;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.ArchiveOnDelete;

public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public override string Name => "Archive on Delete";

    public override Guid Id => Guid.Parse("7c9f2a1e-9b3d-4f6a-b8e1-2d5a8c4e9f17");

    public static Plugin Instance { get; private set; }

    public static PluginConfiguration Config => Instance?.Configuration ?? new PluginConfiguration();

    public static StubRegistry Registry => PluginServiceRegistrator.RegistryInstance;

    public IEnumerable<PluginPageInfo> GetPages() => new[]
    {
        new PluginPageInfo
        {
            Name = Name,
            EmbeddedResourcePath = string.Format(CultureInfo.InvariantCulture, "{0}.Configuration.configPage.html", GetType().Namespace)
        }
    };
}
