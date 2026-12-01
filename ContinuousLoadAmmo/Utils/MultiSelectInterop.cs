using System;
using System.Reflection;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;

namespace ContinuousLoadAmmo.Utils;

internal static class MultiSelectInterop
{
    private static readonly SemanticVersioning.Version _requiredVersion = new(6, 0, 0);

    private static bool? _uiFixesLoaded;
    private static Func<object> _loadUnloadSerializerGetter;
    private static FieldInfo _totalTaskField;
    private static PropertyInfo _taskProperty;
    private static PropertyInfo _isCompletedProperty;
    private static MethodInfo _stopLoadingMethod;

    public static bool MultiSelectLoadSerializerIsActive
    {
        get
        {
            if (!Loaded()) return false;

            var serializer = _loadUnloadSerializerGetter.Invoke();
            if (serializer is null) return false;

            // Read the completion source reflectively: under IL2CPP the field's
            // TaskCompletionSource is a proxied type, so a generic FieldRefAccess
            // bound to the BCL type is rejected at bind time.
            var completionSource = _totalTaskField.GetValue(serializer);
            if (completionSource is null) return false;

            var task = _taskProperty.GetValue(completionSource);
            return task is not null && !(bool)_isCompletedProperty.GetValue(task);
        }
    }

    public static MethodInfo StopLoadingMethod => Loaded() ? _stopLoadingMethod : null;

    private static bool Loaded()
    {
        if (_uiFixesLoaded.HasValue) return _uiFixesLoaded.Value;

        var present = IL2CPPChainloader.Instance.Plugins.TryGetValue("com.tyfon.uifixes", out var pluginInfo);
        var correctVersion = present && pluginInfo.Metadata.Version.CompareTo(_requiredVersion) >= 0;
        _uiFixesLoaded = present && correctVersion;

        if (_uiFixesLoaded.Value)
        {
            try
            {
                var multiSelectType = Type.GetType("UIFixes.MultiSelect, Tyfon.UIFixes");
                var taskSerializerType = Type.GetType("UIFixes.MultiSelectItemContextTaskSerializer, Tyfon.UIFixes");
                var loadUnloadSerializerMethod = AccessTools.PropertyGetter(multiSelectType, "LoadUnloadSerializer");
                _loadUnloadSerializerGetter = AccessTools.MethodDelegate<Func<object>>(loadUnloadSerializerMethod);
                _stopLoadingMethod = AccessTools.Method(multiSelectType, "StopLoading");
                _totalTaskField = AccessTools.Field(taskSerializerType, "_totalTask");
                _taskProperty = _totalTaskField?.FieldType.GetProperty(
                    "Task",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic
                );
                _isCompletedProperty = _taskProperty?.PropertyType.GetProperty(
                    "IsCompleted",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic
                );

                if (_loadUnloadSerializerGetter is null
                    || _stopLoadingMethod is null
                    || _totalTaskField is null
                    || _taskProperty is null
                    || _isCompletedProperty is null)
                {
                    throw new InvalidOperationException(
                        "UI Fixes interop: required members could not be found "
                        + $"(totalTask field: {_totalTaskField?.FieldType.FullName ?? "missing"}, "
                        + $"Task property: {_taskProperty?.Name ?? "missing"}, "
                        + $"IsCompleted property: {_isCompletedProperty?.Name ?? "missing"})."
                    );
                }

                L.Info($"UI Fixes interop loaded successfully (completion source type: {_totalTaskField.FieldType.FullName})");
            }
            catch (Exception ex)
            {
                L.Warning(
                    $"UI Fixes {pluginInfo!.Metadata.Version} is present but something went wrong, interop will not work\n{ex}"
                );
                _uiFixesLoaded = false;
            }
        }

        if (present && !correctVersion)
        {
            L.Warning(
                $"UI Fixes {pluginInfo.Metadata.Version} is present but minimum version: {_requiredVersion} is required, interop will not work"
            );
        }

        return _uiFixesLoaded.Value;
    }
}
