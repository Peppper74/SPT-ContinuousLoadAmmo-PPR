using System.Reflection;
using ContinuousLoadAmmo.Utils;
using EFT;
using EFT.InventoryLogic;
using EFT.UI;
using EFT.UI.Map;
using SPTushonka.Reflection.Patching;

namespace ContinuousLoadAmmo.Patches;

public static class ScreensPatches
{
    private static bool _toSkip;
    private static int _inventoryTransitionDepth;
    private static int _explicitStopDepth;
    private static bool _preserveLoadAcrossInventoryTransition;

    public static void BeginInventoryTransition()
    {
        _inventoryTransitionDepth++;
        if (RegisterPlayerPatch.IsLoadingActive)
        {
            // The game may call StopProcesses asynchronously, after the patched UI
            // method has returned. Keep the guard until this load actually ends.
            _preserveLoadAcrossInventoryTransition = true;
        }
        L.Info($"Inventory UI transition entered (depth={_inventoryTransitionDepth}, loadingActive={RegisterPlayerPatch.IsLoadingActive})");
    }

    public static void BeginExplicitStop() => _explicitStopDepth++;

    public static void EndExplicitStop()
    {
        if (_explicitStopDepth > 0)
        {
            _explicitStopDepth--;
        }
    }

    public static void ClearLoadPreservation()
    {
        _preserveLoadAcrossInventoryTransition = false;
    }

    private static bool ShouldPreserveActiveLoad =>
        _preserveLoadAcrossInventoryTransition && RegisterPlayerPatch.IsLoadingActive && _explicitStopDepth == 0;

    public static void EndInventoryTransition()
    {
        if (_inventoryTransitionDepth > 0)
        {
            _inventoryTransitionDepth--;
        }
        L.Info($"Inventory UI transition exited (depth={_inventoryTransitionDepth})");
    }

    private static void Pre()
    {
        if (ContinuousLoadAmmo.InventoryTabs.Value)
        {
            _toSkip = true;
        }
    }

    private static void Post()
    {
        if (ContinuousLoadAmmo.InventoryTabs.Value)
        {
            _toSkip = false;
        }
    }

    public class TasksScreenShowPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
        {
            return typeof(TasksScreen).GetMethod(nameof(TasksScreen.Show));
        }

        [PatchPrefix]
        protected static void Prefix()
        {
            Pre();
        }

        [PatchPostfix]
        protected static void Postfix()
        {
            Post();
        }
    }

    public class ItemsPanelShowPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
        {
            return typeof(ItemsPanel).GetMethod(nameof(ItemsPanel.Show));
        }

        [PatchPrefix]
        protected static void Prefix()
        {
            Pre();
        }

        [PatchPostfix]
        protected static void Postfix()
        {
            Post();
        }
    }

    public class MapScreenPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
        {
            return typeof(MapScreen).GetMethod(nameof(MapScreen.Show));
        }

        [PatchPrefix]
        protected static void Prefix()
        {
            Pre();
        }

        [PatchPostfix]
        protected static void Postfix()
        {
            Post();
        }
    }

    public class PlayerModelPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
        {
            return typeof(InventoryPlayerModelWithStatsWindow).GetMethod(
                nameof(InventoryPlayerModelWithStatsWindow.Show),
                [
                    typeof(IPlayerProfileDataContainer), typeof(IEftSession), typeof(int), typeof(EMemberCategory), typeof(ProfileStats),
                    typeof(PlayerVisualRepresentation), typeof(InventoryController), typeof(bool), typeof(string), typeof(bool), typeof(bool),
                ]
            );
        }

        [PatchPrefix]
        protected static void Prefix()
        {
            Pre();
        }

        [PatchPostfix]
        protected static void Postfix()
        {
            Post();
        }
    }

    public class SkillsAndMasteringPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
        {
            return typeof(SkillsAndMasteringScreen).GetMethod(nameof(SkillsAndMasteringScreen.Show));
        }

        [PatchPrefix]
        protected static void Prefix()
        {
            Pre();
        }

        [PatchPostfix]
        protected static void Postfix()
        {
            Post();
        }
    }

    /// <summary>
    /// Skip StopProcesses when called from Screens
    /// </summary>
    public class StopProcessesPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
        {
            return typeof(Player.PlayerInventoryController).GetMethod(nameof(Player.PlayerInventoryController.StopProcesses));
        }

        [PatchPrefix]
        protected static bool Prefix(Player.PlayerInventoryController __instance)
        {
            if (_toSkip && _explicitStopDepth == 0)
            {
                L.Info("StopProcesses skipped during an inventory tab transition");
                return false;
            }

            if (ShouldPreserveActiveLoad)
            {
                L.Info($"StopProcesses skipped to preserve active load across inventory transition (depth={_inventoryTransitionDepth}, activeProcess={__instance._loadProcess is not null})");
                return false;
            }

            L.Info($"StopProcesses allowed (inventoryTransitionDepth={_inventoryTransitionDepth}, loadingActive={RegisterPlayerPatch.IsLoadingActive})");
            return true;
        }
    }

    /// <summary>
    /// Keep an active magazine load running while the raid inventory or a loot container opens.
    /// </summary>
    public class InventoryScreenOpenPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
        {
            return typeof(EftGamePlayerOwner).GetMethod(
                "ShowInventoryScreen",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic
            );
        }

        [PatchPrefix]
        protected static void Prefix()
        {
            ScreensPatches.BeginInventoryTransition();
        }

        [PatchPostfix]
        protected static void Postfix()
        {
            ScreensPatches.EndInventoryTransition();
        }
    }

    /// <summary>
    /// MultiSelect patches StopProcesses to run MultiSelect.StopLoading.
    /// Even if StopProcesses is skipped, MultiSelect's patch still runs to call StopLoading
    /// </summary>
    [IgnoreAutoPatch]
    public class MultiSelectStopLoadingPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
        {
            return MultiSelectInterop.StopLoadingMethod;
        }

        [PatchPrefix]
        protected static bool Prefix()
        {
            if ((_toSkip && _explicitStopDepth == 0) || ShouldPreserveActiveLoad)
            {
                L.Info("MultiSelect StopLoading skipped during an inventory screen transition");
                return false;
            }
            return true;
        }
    }
}
