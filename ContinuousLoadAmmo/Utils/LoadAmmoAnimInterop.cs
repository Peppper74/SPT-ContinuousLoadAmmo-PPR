using System;
using BepInEx.Unity.IL2CPP;

namespace ContinuousLoadAmmo.Utils;

/// <summary>
/// Manimal's LoadAmmoAnim replaces the hands controller with its own animated magazine while
/// a load runs, and explicitly blocks CLA's SetEmptyHands in the same window. Holstering on
/// top of that fight is what kills the load process, so the feature stands down when it is present.
/// </summary>
internal static class LoadAmmoAnimInterop
{
    private const string GuidFragment = "manimal.loadammoanim";

    private static bool? _installed;

    public static bool Installed
    {
        get
        {
            if (_installed.HasValue) return _installed.Value;

            _installed = false;
            try
            {
                var plugins = IL2CPPChainloader.Instance is { } chainloader ? chainloader.Plugins : null;
                if (plugins is not null)
                {
                    foreach (var guid in plugins.Keys)
                    {
                        if (guid is null) continue;
                        if (guid.IndexOf(GuidFragment, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            _installed = true;
                            break;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                L.Warning($"Could not detect LoadAmmoAnim, assuming it is absent: {ex}");
            }

            return _installed.Value;
        }
    }
}
