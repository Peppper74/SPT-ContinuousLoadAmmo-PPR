using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime.Injection;
using UnityEngine;

namespace ContinuousLoadAmmo.Utils;

/// <summary>
/// Runs work on Unity's main thread. Loading-end continuations arrive on the thread pool,
/// and hand/movement calls must not be made from there.
/// </summary>
public static class MainThread
{
    private static readonly Queue<Action> Pending = new();
    private static readonly object Gate = new();
    private static bool _initialized;

    public static void Initialize()
    {
        if (_initialized) return;

        try
        {
            ClassInjector.RegisterTypeInIl2Cpp<MainThreadPump>();
            var pumpObject = new GameObject(nameof(MainThreadPump));
            pumpObject.hideFlags = HideFlags.HideAndDontSave; // survives scene loads, never unloaded as unused
            pumpObject.AddComponent<MainThreadPump>();
            _initialized = true;
            L.Info("Main-thread pump created");
        }
        catch (Exception ex)
        {
            // Keep the plugin alive: without the pump, posted work runs inline instead.
            L.Error($"Could not create the main-thread pump, falling back to inline execution: {ex}");
        }
    }

    public static void Post(Action action)
    {
        if (action is null) return;

        if (!_initialized)
        {
            // No pump yet - callers are still on the main thread here.
            action();
            return;
        }

        lock (Gate)
        {
            Pending.Enqueue(action);
        }
    }

    internal static bool TryDequeue(out Action action)
    {
        lock (Gate)
        {
            if (Pending.Count == 0)
            {
                action = null;
                return false;
            }

            action = Pending.Dequeue();
            return true;
        }
    }
}

public sealed class MainThreadPump : MonoBehaviour
{
    public MainThreadPump(IntPtr pointer) : base(pointer)
    {
    }

    private void Update()
    {
        while (MainThread.TryDequeue(out var action))
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                L.Error($"Main-thread action failed: {ex}");
            }
        }
    }
}
