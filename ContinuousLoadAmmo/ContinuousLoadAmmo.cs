using BepInEx;
using BepInEx.Configuration;
using BepInEx.Unity.IL2CPP;
using Comfort.Common;
using ContinuousLoadAmmo.Models;
using ContinuousLoadAmmo.Patches;
using ContinuousLoadAmmo.Utils;
using EFT;
using Il2CppInterop.Runtime.Injection;
using SPTushonka.Reflection.Patching;
using UnityEngine;

namespace ContinuousLoadAmmo;

[BepInPlugin("com.ozen.continuousloadammo", "Continuous Load Ammo", "1.2.0")]
[BepInDependency("com.sptushonka.core", "5.0.0")]
[BepInDependency("com.tyfon.uifixes", BepInDependency.DependencyFlags.SoftDependency)]
[BepInDependency("com.fika.core", BepInDependency.DependencyFlags.SoftDependency)]
public class ContinuousLoadAmmo : BasePlugin
{
    private PatchManager _patchManager;

    public static ConfigEntry<float> SpeedLimit { get; private set; }
    public static ConfigEntry<bool> ReachableOnly { get; private set; }
    public static ConfigEntry<bool> InventoryTabs { get; private set; }
    public static ConfigEntry<bool> MagPresetFallback { get; private set; }
    public static ConfigEntry<bool> QuickLoadNotify { get; private set; }
    public static ConfigEntry<QuickLoadMode> QuickLoadMode { get; private set; }
    public static ConfigEntry<KeyCode> QuickLoadHotkey { get; private set; }
    public static ConfigEntry<bool> HolsterWeapon { get; private set; }

    public override void Load()
    {
        L.SetLogger(Log);
        ClassInjector.RegisterTypeInIl2Cpp<Components.QuickAmmoSelector>();
        MainThread.Initialize();

        SpeedLimit = Config.Bind(
            "General",
            "Speed Limit",
            0.45f,
            new ConfigDescription(
                "The speed limit, as a percentage of the walk speed, set to the player while loading ammo",
                new AcceptableValueRange<float>(0f, 1f),
                new ConfigurationManagerAttributes { Order = 6, ShowRangeAsPercent = true }
            )
        );
        HolsterWeapon = Config.Bind(
            "General",
            "Holster Weapon",
            true,
            new ConfigDescription(
                "Put the weapon away while loading ammo outside the inventory, and take it back out when loading ends",
                null,
                new ConfigurationManagerAttributes { Order = 7 }
            )
        );
        ReachableOnly = Config.Bind(
            "General",
            "Reachable Places Only",
            true,
            new ConfigDescription(
                "Allow loading ammo outside the inventory only when Magazine and Ammo is in your Vest, Pockets, or Secure Container",
                null,
                new ConfigurationManagerAttributes { Order = 5 }
            )
        );
        InventoryTabs = Config.Bind(
            "General",
            "Inventory Tabs",
            true,
            new ConfigDescription(
                "Do not interrupt loading ammo when switching inventory tabs (maps tab, tasks tab, etc.)",
                null,
                new ConfigurationManagerAttributes { Order = 4 }
            )
        );
        MagPresetFallback = Config.Bind(
            "General",
            "Mag Preset Fallback",
            true,
            new ConfigDescription(
                "Fallback to quick load if magazine preset is unavailable",
                null,
                new ConfigurationManagerAttributes { Order = 3 }
            )
        );
        QuickLoadHotkey = Config.Bind(
            "Quick Load",
            "Hotkey",
            KeyCode.K,
            new ConfigDescription("Key used to load ammo outside the inventory", null, new ConfigurationManagerAttributes { Order = 2 })
        );
        QuickLoadMode = Config.Bind(
            "Quick Load",
            "Mode",
            Models.QuickLoadMode.HighestPenetration,
            new ConfigDescription(
                "Highest Penetration Available - choose ammo that has the highest penetration power.\nLast Bullet in Magazine - prioritize the last ammo of the current weapon's magazine.\nLast Used Magazine Preset - load the last used magazine preset",
                null,
                new ConfigurationManagerAttributes { Order = 1 }
            )
        );
        QuickLoadNotify = Config.Bind(
            "Quick Load",
            "Notify",
            true,
            new ConfigDescription(
                "When using Quick Load, notify the player of the ammo being loaded",
                null,
                new ConfigurationManagerAttributes { Order = 0 }
            )
        );

        _patchManager = new PatchManager(this, true);
        _patchManager.EnablePatches();
        LoadingEndPatches.Enable();

        if (MultiSelectInterop.StopLoadingMethod is not null)
        {
            new ScreensPatches.MultiSelectStopLoadingPatch().Enable();
        }

        ProfileMagazinePresetStore.LoadProfileLastPresets();

#if DEBUG
        if (Singleton<GameWorld>.Instance is { MainPlayer: { } player } gameWorld)
        {
            RegisterPlayerPatch.Postfix(gameWorld, player);
        }
#endif
    }

#if DEBUG
    public override bool Unload()
    {
        _patchManager.DisablePatches();
        LoadingEndPatches.Disable();

        if (MultiSelectInterop.StopLoadingMethod is not null)
        {
            new ScreensPatches.MultiSelectStopLoadingPatch().Disable();
        }

        RegisterPlayerPatch.DisposeLoadAmmoController();
        return true;
    }
#endif
}
