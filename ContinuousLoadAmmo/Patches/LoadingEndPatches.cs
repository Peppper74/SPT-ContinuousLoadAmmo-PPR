using System;
using System.Collections.Generic;
using System.Reflection;
using Comfort.Common;
using ContinuousLoadAmmo.Utils;
using EFT.InventoryLogic;
using HarmonyLib;
using Il2CppInterop.Runtime;

#pragma warning disable VSTHRD003

namespace ContinuousLoadAmmo.Patches;

public class LoadingEndPatches
{
    public static event Action OnLoadingEnd;
    private static Harmony _harmony;

    public static void Enable()
    {
        _harmony?.UnpatchSelf();
        _harmony = new Harmony($"{nameof(ContinuousLoadAmmo)}.{nameof(LoadingEndPatches)})");
        _harmony.CreateClassProcessor(typeof(LoadingEndPatches), true).Patch();
        L.Info($"Enabled patch {nameof(LoadingEndPatches)}");
    }

    public static void Disable()
    {
        _harmony?.UnpatchSelf();
        _harmony = null;
        L.Info($"Disabled patch {nameof(LoadingEndPatches)}");
    }

    /// <summary>
    /// Get all methods implementing <see cref="IMagazineLoadingProcess.Start"/> and patch those
    /// </summary>
    private static List<MethodBase> TargetMethods()
    {
        var methods = new List<MethodBase>();

        var interfaceType = typeof(IMagazineLoadingProcess);
        var interfaceStartMethod = interfaceType.GetMethod(nameof(IMagazineLoadingProcess.Start));

        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                // Keep the types that did load; unrelated broken types from another plugin
                // must not prevent this patch from finding magazine loading implementations.
                types = ex.Types;
                foreach (var loaderException in ex.LoaderExceptions)
                {
                    if (loaderException is not null)
                    {
                        L.Warning($"Could not load some types from {assembly.GetName().Name}: {loaderException.Message}");
                    }
                }
            }

            foreach (var type in types)
            {
                if (type is null || type.IsInterface || type.IsAbstract)
                {
                    continue;
                }
                if (!interfaceType.IsAssignableFrom(type))
                {
                    continue;
                }

                var interfaceMap = type.GetInterfaceMap(interfaceType);
                var startMethodIndex = Array.IndexOf(interfaceMap.InterfaceMethods, interfaceStartMethod);
                if (startMethodIndex != -1)
                {
                    var targetMethod = interfaceMap.TargetMethods[startMethodIndex];
                    // IL2CPP interface methods can share a native body with thousands of unrelated methods.
                    // Patch only concrete implementations with their own method bodies.
                    if (targetMethod.DeclaringType?.IsInterface != true)
                    {
                        methods.Add(targetMethod);
                    }
                }
            }
        }

        foreach (var method in methods)
        {
            L.Info($"Found {method.DeclaringType}.{method.Name}");
        }
        return methods;
    }

    public static void Postfix(Il2CppSystem.Threading.Tasks.Task<IResult> __result)
    {
        if (__result is null)
        {
            OnLoadingEnd?.Invoke();
            return;
        }

        var continuation = DelegateSupport.ConvertDelegate<Il2CppSystem.Action<Il2CppSystem.Threading.Tasks.Task<IResult>>>(
            new Action<Il2CppSystem.Threading.Tasks.Task<IResult>>(_ => OnLoadingEnd?.Invoke())
        );
        __result.ContinueWith(continuation);
    }
}
