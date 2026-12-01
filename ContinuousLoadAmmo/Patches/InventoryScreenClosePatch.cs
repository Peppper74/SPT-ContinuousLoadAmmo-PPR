using System;
using System.Reflection;
using ContinuousLoadAmmo.Utils;
using EFT;
using EFT.InventoryLogic;
using EFT.UI;
using SPTushonka.Reflection.Patching;

namespace ContinuousLoadAmmo.Patches;

public class InventoryScreenClosePatch : ModulePatch
{
    public static event Action OnInventoryClose;

    protected override MethodBase GetTargetMethod()
    {
        return typeof(InventoryScreen.InventoryScreenController).GetMethod(
            nameof(InventoryScreen.InventoryScreenController.CloseAction),
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic
        );
    }

    /// <summary>
    /// UI, Patch to NOT stop loading ammo on close
    /// </summary>
    [PatchPrefix]
    protected static void Prefix(InventoryScreen.InventoryScreenController __instance)
    {
        if (!CommonUtils.InRaid) return;

        ScreensPatches.BeginInventoryTransition();

        if (__instance.InventoryController is Player.PlayerInventoryController playerInventoryController)
        {
            // It looks like only Load/UnloadMagazine checks for process locked, this should be fine
            playerInventoryController.SetNextProcessLocked(false);
        }

        // Skip StopProcesses and SetNextProcessLocked(true) after prefix
        __instance.InventoryController = null;

        OnInventoryClose?.Invoke();
    }

    [PatchPostfix]
    protected static void Postfix()
    {
        if (!CommonUtils.InRaid) return;
        ScreensPatches.EndInventoryTransition();
    }
}
