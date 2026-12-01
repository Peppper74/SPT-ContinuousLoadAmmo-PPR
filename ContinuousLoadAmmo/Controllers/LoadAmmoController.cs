using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Comfort.Common;
using ContinuousLoadAmmo.Models;
using ContinuousLoadAmmo.Patches;
using ContinuousLoadAmmo.Utils;
using EFT;
using EFT.Communications;
using EFT.InventoryLogic;
using Il2CppInterop.Runtime;
using UnityEngine;
using static EFT.Player;

namespace ContinuousLoadAmmo.Controllers;

public class LoadAmmoController : IDisposable
{
    private readonly Player _player;
    private readonly MagazinePresetLoader _magazinePresetLoader;
    private Magazine _magazine;
    private bool _isReachable = true;
    private bool _weaponHolstered;
    private bool _loadAmmoAnimCompatLogged;
    private bool _loadAmmoAnimHandsChangeLogged;

    private Action<Result<IEmptyHandsController>> _emptyHandsCallbackAction;
    private Callback<IEmptyHandsController> _emptyHandsCallback;
    private Action<IResult> _restoreWeaponCallbackAction;
    private Callback _restoreWeaponCallback;

    public event Action<float, int, int> OnStartLoading;
    public event Action<Item> OnCloseInventoryLoading;
    public event Action OnEndLoading;
    public event Action OnDispose;

    public bool IsActive => PlayerInventoryController._loadProcess is not null || _magazinePresetLoader.PresetLoaderIsActive;
    public bool CanLoadOutsideInventory => !PlayerInventoryController.HasAnyHandsActionNonLinq() && _isReachable;
    public bool IsInventoryOpened => _player.IsInventoryOpened;
    public PlayerInventoryController PlayerInventoryController { get; }

    public LoadAmmoController(Player player)
    {
        _player = player;
        if (_player.InventoryController is not PlayerInventoryController playerInvCont)
        {
            throw new InvalidOperationException("Player.InventoryController is not Player.PlayerInventoryController");
        }

        PlayerInventoryController = playerInvCont;
        PlayerInventoryController.SetNextProcessLocked(false);

        InitializeHandsCallbacks();

        PlayerInventoryController.ActiveEventAdded += LoadingStart;
        LoadingEndPatches.OnLoadingEnd += LoadingEnd;
        InventoryScreenClosePatch.OnInventoryClose += LoadingOutsideInventory; // Sucks to have to use this workaround
        // _player.OnInventoryOpened += LoadingOutsideInventory; // Why does BSG CALL THIS _TWICE_
        _player.OnHandsControllerChanged += StopLoadingOnHandsChange;
        _player.OnIPlayerDeadOrUnspawn += OnDestroyPlayer;

        _magazinePresetLoader = new MagazinePresetLoader(this);
    }

    public bool IsQuickLoadAvailable(out List<Ammo> reachableAmmo, out Magazine foundMagazine, string caliber = null)
    {
        reachableAmmo = null;
        foundMagazine = null;
        return GetReachableAmmoOfCaliber(out reachableAmmo, caliber) && GetMagazineForAmmo(reachableAmmo[0], out foundMagazine);
    }

    public void TryQuickLoadAmmo()
    {
        if (!IsQuickLoadAvailable(out var reachableAmmo, out var foundMagazine))
        {
            CommonUtils.DisplayNotification(
                "No reachable ammo or magazines found for the current weapon",
                ENotificationIconType.Alert,
                true
            );
            return;
        }

        Ammo chosenAmmo = null;
        if (ContinuousLoadAmmo.QuickLoadMode.Value == QuickLoadMode.LastBulletMagazine)
        {
            var currentMagazine = _player.LastEquippedWeaponOrKnifeItem.GetCurrentMagazine();
            if (currentMagazine is not null)
            {
                foreach (var currAmmo in reachableAmmo)
                {
                    if (currentMagazine.FirstRealAmmo() is not Ammo ammoInsideMag
                        || ammoInsideMag.TemplateId != currAmmo.TemplateId)
                    {
                        continue;
                    }

                    // Magazine ammo matched with current reachable ammo
                    chosenAmmo = currAmmo;
                    break;
                }
            }
        }
        // PrioritizeHighestPenetration is false or if no ammo matched from magazine's first ammo, choose first reachable ammo available
        chosenAmmo ??= reachableAmmo[0];
        _ = LoadQuickAmmoAsync(chosenAmmo, foundMagazine);
    }

    public void TryQuickLoadLastPreset()
    {
        if (_magazinePresetLoader.IsPresetAvailableForCurrentWeapon(out var preset))
        {
            _magazinePresetLoader.QuickLoadMagPreset(preset);
            return;
        }

        // Fallback, no preset selected yet through context menu or preset not compatible with weapon
        TryQuickLoadAmmo();
    }

    public void LoadMagazine(Ammo ammo, Magazine magazine)
    {
        var loadCount = Mathf.Min(ammo.StackObjectsCount, magazine.MaxCount - magazine.Count);
        _ = PlayerInventoryController.LoadMagazine(ammo, magazine, loadCount, false);
    }

    private async Task LoadQuickAmmoAsync(Ammo ammo, Magazine magazine)
    {
        while (PlayerInventoryController.Locked)
        {
            await Task.Yield();
        }

        var loadCount = Mathf.Min(ammo.StackObjectsCount, magazine.MaxCount - magazine.Count);
        if (loadCount <= 0)
        {
            CommonUtils.DisplayNotification("Magazine is already full", ENotificationIconType.Alert, true);
            return;
        }

        PlayerInventoryController.SetNextProcessLocked(false);
        CommonUtils.DisplayNotification($"Loading {ammo.LocalizedShortName()}", ENotificationIconType.Note);

        try
        {
            var result = await PlayerInventoryController.LoadMagazine(ammo, magazine, loadCount, false);
            if (result is null || !result.Succeed)
            {
                var reason = result is null ? "The game returned no result" : $"{result.Error} (code {result.ErrorCode})";
                L.Error($"Quick load failed: {reason}");
                CommonUtils.DisplayNotification($"Quick load failed: {reason}", ENotificationIconType.Alert, true);
                return;
            }

            L.Info($"Quick load completed: {loadCount} x {ammo.LocalizedShortName()}");
        }
        catch (Exception ex)
        {
            L.Error($"Quick load threw an exception: {ex}");
            CommonUtils.DisplayNotification("Quick load failed; see BepInEx log", ENotificationIconType.Alert, true);
        }
    }

    public async Task LoadMagazineAsync(Ammo ammo, Magazine magazine, int? ammoCount = null, CancellationToken token = default)
    {
        var loadCount = ammoCount ?? Mathf.Min(ammo.StackObjectsCount, magazine.MaxCount - magazine.Count);
        while (PlayerInventoryController.Locked)
        {
            token.ThrowIfCancellationRequested();
            await Task.Yield();
        }
        await PlayerInventoryController.LoadMagazine(ammo, magazine, loadCount, false);
    }

    private readonly List<Magazine> _reachableMagazinesScratch = [];
    private readonly Il2CppSystem.Collections.Generic.List<Magazine> _reachableMagazinesIl2CppScratch = new();

    /// <summary>
    /// Find reachable magazine for ammo
    /// </summary>
    /// <param name="ammo">Ammo that should be compatible with the magazine</param>
    public bool GetMagazineForAmmo(Ammo ammo, out Magazine foundMagazine)
    {
        foundMagazine = null;
        _reachableMagazinesScratch.Clear();
        if (ContinuousLoadAmmo.ReachableOnly.Value)
        {
            // Only get top level container's items for quick load, non-recursive
            _reachableMagazinesIl2CppScratch.Clear();
            var magazinePredicate = DelegateSupport.ConvertDelegate<Il2CppSystem.Predicate<Magazine>>(
                new Predicate<Magazine>(mag =>
                    PlayerInventoryController.Examined(mag) && mag.Count != mag.MaxCount && mag.CheckCompatibility(ammo))
            );
            var containerPredicate = DelegateSupport.ConvertDelegate<Il2CppSystem.Predicate<ContainerCollection>>(
                new Predicate<ContainerCollection>(ContainerPredicate)
            );
            PlayerInventoryController.GetAcceptableItemsNonAlloc<Magazine>(
                ReachableSlots,
                _reachableMagazinesIl2CppScratch,
                magazinePredicate,
                containerPredicate
            );
            for (var i = 0; i < _reachableMagazinesIl2CppScratch.Count; i++)
            {
                _reachableMagazinesScratch.Add(_reachableMagazinesIl2CppScratch[i]);
            }
        }
        else
        {
            // Can be recursive
            GetReachableItems(
                _reachableMagazinesScratch,
                (mag) => PlayerInventoryController.Examined(mag) && mag.Count != mag.MaxCount && mag.CheckCompatibility(ammo)
            );
        }
        if (_reachableMagazinesScratch.Count <= 0) return false;

        // Some magazines can have multiple calibers
        _reachableMagazinesScratch.RemoveAll(mag => mag.HasAmmoWithDifferentCaliber(ammo));

        // Sort by almost full
        _reachableMagazinesScratch.Sort((a, b) => (a.MaxCount - a.Count).CompareTo(b.MaxCount - b.Count));

        // Mag with most amount
        foundMagazine = _reachableMagazinesScratch[0];
        return true;
    }

    private static readonly List<Ammo> _reachableAmmoScratch = [];
    private static readonly Il2CppSystem.Collections.Generic.List<Ammo> _reachableAmmoIl2CppScratch = new();

    /// <summary>
    /// Find reachable ammo of specified caliber. Used by quick load
    /// </summary>
    /// <param name="reachableAmmo">One of each ammo type found then sorted by Penetration Power descending</param>
    /// <param name="ammoCaliber">Optional, fallbacks to current weapon's caliber</param>
    public bool GetReachableAmmoOfCaliber(out List<Ammo> reachableAmmo, string ammoCaliber = null)
    {
        _reachableAmmoScratch.Clear();
        reachableAmmo = _reachableAmmoScratch;

        ammoCaliber ??= GetCurrentWeaponCaliber();
        if (ammoCaliber.IsNullOrEmpty())
        {
            return false;
        }

        if (ContinuousLoadAmmo.ReachableOnly.Value)
        {
            // Only get top level container's items for quick load, non-recursive
            _reachableAmmoIl2CppScratch.Clear();
            var ammoPredicate = DelegateSupport.ConvertDelegate<Il2CppSystem.Predicate<Ammo>>(
                new Predicate<Ammo>(ammo => PlayerInventoryController.Examined(ammo) && ammo.Caliber == ammoCaliber)
            );
            var containerPredicate = DelegateSupport.ConvertDelegate<Il2CppSystem.Predicate<ContainerCollection>>(
                new Predicate<ContainerCollection>(ContainerPredicate)
            );
            PlayerInventoryController.GetAcceptableItemsNonAlloc<Ammo>(
                ReachableSlots,
                _reachableAmmoIl2CppScratch,
                ammoPredicate,
                containerPredicate
            );
            for (var i = 0; i < _reachableAmmoIl2CppScratch.Count; i++)
            {
                reachableAmmo.Add(_reachableAmmoIl2CppScratch[i]);
            }
        }
        else
        {
            // Can be recursive
            GetReachableItems(reachableAmmo, (ammo) => PlayerInventoryController.Examined(ammo) && ammo.Caliber == ammoCaliber);
        }
        if (reachableAmmo.Count <= 0) return false;

        // Sort penetration power highest to lowest, then stack count ascending
        reachableAmmo.Sort((a, b) =>
            {
                var result = b.PenetrationPower.CompareTo(a.PenetrationPower);
                if (result == 0)
                {
                    result = a.StackObjectsCount.CompareTo(b.StackObjectsCount);
                }
                return result;
            }
        );

        return true;
    }

    /// <summary>
    /// Find ammo for <paramref name="magazine"/>. Used by loading mag presets in the inventory screen
    /// </summary>
    /// <param name="magazine">Magazine to be checked compatible with</param>
    public bool GetAllAmmoForMagazine(out List<Ammo> allAmmo, Magazine magazine)
    {
        allAmmo = [];
        PlayerInventoryController.Inventory.Equipment.GetAcceptableItemsNonAlloc(
            _reachableAll,
            allAmmo,
            (ammo) => PlayerInventoryController.Examined(ammo) && magazine.CheckCompatibility(ammo),
            ContainerPredicate
        );
        if (allAmmo.Count <= 0) return false;

        // Sort penetration power highest to lowest, then stack count ascending
        allAmmo.Sort((a, b) =>
            {
                var result = b.PenetrationPower.CompareTo(a.PenetrationPower);
                if (result == 0)
                {
                    result = a.StackObjectsCount.CompareTo(b.StackObjectsCount);
                }
                return result;
            }
        );
        return true;
    }

    public void StopLoading()
    {
        L.Info($"StopLoading entered (active={IsActive}, inventoryOpen={IsInventoryOpened}, controllerLocked={PlayerInventoryController.Locked}, loadProcessNull={PlayerInventoryController._loadProcess is null}, presetLoaderActive={_magazinePresetLoader.PresetLoaderIsActive})");
        ScreensPatches.BeginExplicitStop();
        try
        {
            L.Info("StopLoading: cancelling magazine preset load");
            _magazinePresetLoader.CancelMagPresetLoading();
            L.Info($"StopLoading: calling PlayerInventoryController.StopProcesses (controllerLocked={PlayerInventoryController.Locked}, loadProcessNull={PlayerInventoryController._loadProcess is null})");
            PlayerInventoryController.StopProcesses();
        }
        finally
        {
            ScreensPatches.EndExplicitStop();
        }
        L.Info($"StopLoading returned (active={IsActive}, controllerLocked={PlayerInventoryController.Locked}, loadProcessNull={PlayerInventoryController._loadProcess is null})");

        if (_weaponHolstered)
        {
            MainThread.Post(RestorePlayerState);
        }
    }

    public string GetMagAmmoCountByLevel()
    {
        if (_magazine is null)
        {
            L.Error("Magazine is null while trying to get ammo count");
            return "MAG NULL";
        }

        var skill = Mathf.Max(
            _player.Profile.MagDrillsMastering,
            Mathf.Max(_player.Profile.CheckedMagazineSkillLevel(_magazine.Id), _magazine.CheckOverride)
        );
        // bool @checked = player.InventoryController.CheckedMagazine(StartPatch.Magazine) // Is mag checked?

        return _magazine.GetAmmoCountByLevel(
            _magazine.Count,
            _magazine.MaxCount,
            skill,
            "#ffffff",
            true,
            false,
            "<color={2}>{0}</color>/{1}"
        );
    }

    public string GetCurrentWeaponCaliber()
    {
        // The current is the last equipped
        if (_player.LastEquippedWeaponOrKnifeItem is Weapon weapon)
        {
            return weapon.GetWeaponCaliber();
        }

        return string.Empty;
    }

    public void Dispose()
    {
        if (_weaponHolstered)
        {
            RestorePlayerState(); // dispose runs on the main thread
        }

        _magazinePresetLoader.Dispose();
        if (PlayerInventoryController is not null)
        {
            ScreensPatches.BeginExplicitStop();
            try
            {
                PlayerInventoryController.StopProcesses();
            }
            finally
            {
                ScreensPatches.EndExplicitStop();
                ScreensPatches.ClearLoadPreservation();
            }
            PlayerInventoryController.ActiveEventAdded -= LoadingStart;
        }
        if (_player != null)
        {
            LoadingEndPatches.OnLoadingEnd -= LoadingEnd;
            InventoryScreenClosePatch.OnInventoryClose -= LoadingOutsideInventory;
            _player.OnHandsControllerChanged -= StopLoadingOnHandsChange;
            _player.OnIPlayerDeadOrUnspawn -= OnDestroyPlayer;
        }
        OnDispose?.Invoke();
        OnStartLoading = null;
        OnCloseInventoryLoading = null;
        OnEndLoading = null;
        OnDispose = null;
    }

    private void LoadingStart(ItemEventArgs eventArgs)
    {
        switch (eventArgs)
        {
            case LoadMagazineEventArgs loadEvent:
                if (loadEvent.TargetItem is not Magazine loadMagazine || loadEvent.Item is not Ammo ammo)
                {
                    return;
                }

                _magazine = loadMagazine;
                _isReachable = IsAtReachablePlace(_magazine, ammo);
                L.Info($"LoadingStart: load event received (count={loadEvent.LoadCount}, inventoryOpen={IsInventoryOpened}, loadProcessNull={PlayerInventoryController._loadProcess is null})");
                OnStartLoading?.Invoke(loadEvent.LoadTime, loadEvent.LoadCount, 0);
                break;
            case UnloadMagazineEventArgs unloadEvent:
                _magazine = unloadEvent.FromItem;
                _isReachable = IsAtReachablePlace(_magazine);
                L.Info($"LoadingStart: unload event received (count={unloadEvent.UnloadCount}, inventoryOpen={IsInventoryOpened}, loadProcessNull={PlayerInventoryController._loadProcess is null})");
                OnStartLoading?.Invoke(unloadEvent.UnloadTime, unloadEvent.UnloadCount, unloadEvent.StartCount);
                break;
            default:
                return;
        }

        // Started loading from outside the inventory
        if (!_player.IsInventoryOpened)
        {
            LoadingOutsideInventory();
        }
    }

    private void LoadingOutsideInventory()
    {
        L.Info($"LoadingOutsideInventory invoked (active={IsActive}, canLoadOutsideInventory={CanLoadOutsideInventory}, inventoryOpen={IsInventoryOpened}, controllerLocked={PlayerInventoryController.Locked})");
        if (IsActive && CanLoadOutsideInventory)
        {
            _ = SetPlayerStateAsync(true);
            OnCloseInventoryLoading?.Invoke(_magazine);
            return;
        }
        StopLoading();
    }

    private void LoadingEnd()
    {
        L.Info($"LoadingEnd received (active={IsActive}, controllerLocked={PlayerInventoryController.Locked}, loadProcessNull={PlayerInventoryController._loadProcess is null})");
        ScreensPatches.ClearLoadPreservation();
        _ = SetPlayerStateAsync(false);
        ResetLoading();
        OnEndLoading?.Invoke();
    }

    private async Task SetPlayerStateAsync(bool startAnim)
    {
        _player.MovementContext.SetPhysicalCondition(EPhysicalCondition.SprintDisabled, startAnim);

        if (startAnim)
        {
            HolsterWeaponForLoading();
            _player.MovementContext.ChangeSpeedLimit(
                ContinuousLoadAmmo.SpeedLimit.Value * _player.MovementContext.MaxSpeed,
                ESpeedLimit.BarbedWire
            );
            return;
        }

        // Timing delay, then restore on the main thread: this continuation runs on the thread
        // pool, and hands/movement calls are only safe on Unity's main thread.
        await Task.Delay(800);

        if (MultiSelectInterop.MultiSelectLoadSerializerIsActive)
        {
            L.Info("Player-state restore skipped: MultiSelect loader is still active");
            return;
        }

        if (_magazinePresetLoader.PresetLoaderIsActive)
        {
            L.Info("Player-state restore skipped: magazine preset loader is still active");
            return;
        }

        MainThread.Post(RestorePlayerState);
    }

    /// <summary>
    /// Put the weapon away for the duration of the load. Main thread only.
    /// </summary>
    private void HolsterWeaponForLoading()
    {
        if (!ContinuousLoadAmmo.HolsterWeapon.Value)
        {
            return;
        }
        if (_player is null || _player.HandsIsEmpty || !_player.IsWeaponOrKnifeInHands)
        {
            return;
        }

        // LoadAmmoAnim swaps the hands controller for an animated magazine of its own and
        // blocks SetEmptyHands while it runs. Two owners of the hands break the load process.
        if (LoadAmmoAnimInterop.Installed)
        {
            if (!_loadAmmoAnimCompatLogged)
            {
                _loadAmmoAnimCompatLogged = true;
                L.Info("LoadAmmoAnim is installed: it owns the hands during loading, holstering is skipped");
            }
            return;
        }

        _weaponHolstered = true;
        try
        {
            _player.TrySaveLastItemInHands();
            _player.SetEmptyHands(_emptyHandsCallback);
            L.Info("Weapon put away for loading");
        }
        catch (Exception ex)
        {
            _weaponHolstered = false;
            L.Error($"Could not put the weapon away: {ex}");
        }
    }

    /// <summary>
    /// Take the weapon back out and release the loading speed limit. Main thread only.
    /// </summary>
    private void RestorePlayerState()
    {
        if (_player is null) return;

        try
        {
            if (_weaponHolstered)
            {
                _weaponHolstered = false;
                if (_player.HandsIsEmpty)
                {
                    _player.TrySetLastEquippedWeapon(false, _restoreWeaponCallback);
                    L.Info("Taking the weapon back out after loading");
                }
                else
                {
                    L.Info("Hands are not empty after loading, weapon restore skipped");
                }
            }

            _player.MovementContext.RemoveStateSpeedLimit(ESpeedLimit.BarbedWire);
        }
        catch (Exception ex)
        {
            L.Error($"Player-state restore failed: {ex}");
        }
    }

    /// <summary>
    /// The game invokes these callbacks from native code, so they must never be null, and they
    /// must stay rooted in fields - a collected delegate would crash the game mid-callback.
    /// </summary>
    private void InitializeHandsCallbacks()
    {
        _emptyHandsCallbackAction = result =>
            L.Info($"SetEmptyHands finished (succeed={result.Succeed}, error={result.Error})");
        _emptyHandsCallback = _emptyHandsCallbackAction;

        _restoreWeaponCallbackAction = result =>
            L.Info($"TrySetLastEquippedWeapon finished (succeed={result.Succeed}, error={result.Error})");
        _restoreWeaponCallback = _restoreWeaponCallbackAction;
    }

    private void ResetLoading()
    {
        _isReachable = true;
        _magazine = null;
    }

    private readonly List<Item> _reachablePlaceItemScratch = [];

    /// <summary>
    /// Check if item is reachable, recursively
    /// </summary>
    private bool IsAtReachablePlace(Item item)
    {
        if (item.CurrentAddress is null) return false;

        _reachablePlaceItemScratch.Clear();
        GetReachableItems(_reachablePlaceItemScratch);
        return _reachablePlaceItemScratch.Contains(item) && PlayerInventoryController.Examined(item);
    }

    /// <summary>
    /// Check if item is reachable, recursively
    /// </summary>
    private bool IsAtReachablePlace(Item item, Item item2)
    {
        if (item.CurrentAddress is null || item2.CurrentAddress is null) return false;

        _reachablePlaceItemScratch.Clear();
        GetReachableItems(_reachablePlaceItemScratch);
        return _reachablePlaceItemScratch.Contains(item)
               && PlayerInventoryController.Examined(item)
               && _reachablePlaceItemScratch.Contains(item2)
               && PlayerInventoryController.Examined(item2);
    }

    private void GetReachableItems<TItem>(List<TItem> preAllocatedList, Predicate<TItem> predicate = null) where TItem : Item
    {
        PlayerInventoryController.Inventory.Equipment.GetAcceptableItemsNonAlloc(
            ReachableSlots,
            preAllocatedList,
            predicate,
            ContainerPredicate
        );
    }

    /// <summary>
    /// Do not pull ammo inside magazines/ammo boxes and only searched containers
    /// </summary>
    private bool ContainerPredicate(ContainerCollection container)
    {
        return container is not IAmmoContainer
               && (container is not SearchableItem searchable
                   || PlayerInventoryController.SearchController.IsSearched(searchable));
    }

    private void StopLoadingOnHandsChange(AbstractHandsController oldHands, AbstractHandsController newHands)
    {
        if (!IsActive) return;

        // LoadAmmoAnim swaps the hands controller constantly (its animated item in, then the
        // weapon back). Reading that as "the player drew a weapon" aborts every load a couple
        // of rounds in, so its hands changes are not a cancel signal.
        if (LoadAmmoAnimInterop.Installed)
        {
            if (!_loadAmmoAnimHandsChangeLogged)
            {
                _loadAmmoAnimHandsChangeLogged = true;
                L.Info("Hands change ignored: LoadAmmoAnim swaps the hands controller during loading");
            }
            return;
        }

        if (newHands is not (null or EmptyHandsController))
        {
            L.Info($"Stopping load after hands-controller change (old={oldHands?.GetType().Name ?? "null"}, new={newHands?.GetType().Name ?? "null"})");
            StopLoading();
        }
    }

    private void OnDestroyPlayer(IPlayer player)
    {
        Dispose();
    }

    private static EquipmentSlot[] ReachableSlots => ContinuousLoadAmmo.ReachableOnly.Value ? _reachableOnly : _reachableAll;

    private static readonly EquipmentSlot[] _reachableOnly =
    [
        EquipmentSlot.Pockets,
        EquipmentSlot.TacticalVest,
        EquipmentSlot.ArmBand,
        EquipmentSlot.SecuredContainer,
    ];

    private static readonly EquipmentSlot[] _reachableAll =
    [
        EquipmentSlot.Pockets,
        EquipmentSlot.TacticalVest,
        EquipmentSlot.ArmBand,
        EquipmentSlot.SecuredContainer,
        EquipmentSlot.Backpack,
    ];
}
