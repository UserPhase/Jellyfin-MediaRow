using System.Reflection;
using System.Runtime.Loader;

namespace Jellyfin.Plugin.Mediarow.Services;

/// <summary>
/// Read-only detection of a co-installed Intro Skipper plugin, so Mediarow's Jellyfin Web skip button logic can
/// step aside when Intro Skipper already patches the skip button (File Transformation).
/// </summary>
public static class IntroSkipperInterop
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(1);
    private static (DateTime At, bool Installed, bool ManagesButton)? _cached;

    /// <summary>Gets whether Intro Skipper is loaded and whether its File Transformation skip-button patch is active.</summary>
    public static (bool Installed, bool ManagesSkipButton) Detect()
    {
        var cached = _cached;
        if (cached is { } value && DateTime.UtcNow - value.At < CacheDuration)
        {
            return (value.Installed, value.ManagesButton);
        }

        bool installed = false;
        bool manages = false;
        try
        {
            var assembly = AssemblyLoadContext.All
                .SelectMany(context => context.Assemblies)
                .FirstOrDefault(candidate => candidate.GetName().Name == "IntroSkipper");
            var plugin = assembly?.GetType("IntroSkipper.Plugin")
                ?.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)
                ?.GetValue(null);
            installed = plugin != null;
            var config = plugin?.GetType().GetProperty("Configuration")?.GetValue(plugin);
            manages = ReadBool(config, "UseFileTransformationPlugin") && ReadBool(config, "FileTransformationPluginEnabled");
        }
        catch (Exception)
        {
            // Another plugin's internals are best effort only.
        }

        _cached = (DateTime.UtcNow, installed, manages);
        return (installed, manages);
    }

    private static bool ReadBool(object? target, string name) =>
        target?.GetType().GetProperty(name)?.GetValue(target) is true;
}
