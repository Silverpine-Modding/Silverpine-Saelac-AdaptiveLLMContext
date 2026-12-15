#nullable enable

using BepInEx.Configuration;
using BepInEx.Logging;
using System;
using System.Globalization;
using System.Threading;

namespace SilverpineMods.AdaptiveLLMContext;

internal sealed class ContextBudgetSnapshot
{
    internal ContextBudgetSnapshot(int maximumContextTokens)
    {
        MaximumContextTokens = maximumContextTokens;
        ResponseReserveTokens = ContextBudget.Clamp(
            ContextBudget.RoundToQuantum(maximumContextTokens / 16),
            512,
            2048);
        PruneTriggerTokens = maximumContextTokens - ResponseReserveTokens;
        SummaryChunkTokens = ContextBudget.Clamp(
            ContextBudget.RoundToQuantum(maximumContextTokens / 4),
            1536,
            4096);
        RetainedHistoryTokens = Math.Max(
            2048,
            PruneTriggerTokens - SummaryChunkTokens);
        AdvancedMemoryCharacterBudget =
            maximumContextTokens * 75 / 256;
    }

    internal int MaximumContextTokens { get; }
    internal int ResponseReserveTokens { get; }
    internal int PruneTriggerTokens { get; }
    internal int SummaryChunkTokens { get; }
    internal int RetainedHistoryTokens { get; }
    internal int AdvancedMemoryCharacterBudget { get; }
}

internal static class ContextBudget
{
    internal const int DefaultMaximumContextTokens = 16384;
    internal const int MinimumMaximumContextTokens = 4096;
    internal const int MaximumMaximumContextTokens = 32768;
    internal const int TokenQuantum = 256;

    private static ConfigEntry<int> maximumContextTokens = null!;
    private static ManualLogSource log = null!;
    private static volatile ContextBudgetSnapshot effective =
        new(DefaultMaximumContextTokens);
    private static InferenceServerSetupHandler? localOwner;
    private static int localMaximum;
    [ThreadStatic] private static bool updatingSetting;
    private static SynchronizationContext? mainContext;
    private static int mainThread;

    internal static int ConfiguredMaximumContextTokens =>
        maximumContextTokens.Value;

    internal static ContextBudgetSnapshot Effective => effective;

    internal static void Initialize(ConfigFile config, ManualLogSource logger)
    {
        log = logger;
        mainContext = SynchronizationContext.Current;
        mainThread = Thread.CurrentThread.ManagedThreadId;
        maximumContextTokens = config.Bind(
            "Context",
            "MaximumContextTokens",
            DefaultMaximumContextTokens,
            new ConfigDescription(
                "Maximum combined prompt-and-response context. Values are " +
                "normalized to 256-token steps. Local GPU mode requires a " +
                "game restart after changing this value.",
                new AcceptableValueRange<int>(
                    MinimumMaximumContextTokens,
                    MaximumMaximumContextTokens)));

        maximumContextTokens.Value = Normalize(maximumContextTokens.Value);
        SetEffective(maximumContextTokens.Value);
        maximumContextTokens.SettingChanged += OnMaximumContextChanged;
    }

    internal static bool TrySetMaximumContext(
        int requested,
        out string message)
    {
        if (requested < MinimumMaximumContextTokens
            || requested > MaximumMaximumContextTokens)
        {
            message = string.Format(
                CultureInfo.InvariantCulture,
                "Enter a value from {0:N0} through {1:N0} tokens.",
                MinimumMaximumContextTokens,
                MaximumMaximumContextTokens);
            return false;
        }

        int normalized = Normalize(requested);
        int previous = maximumContextTokens.Value;
        if (previous != normalized)
        {
            ConfigFile file = maximumContextTokens.ConfigFile;
            bool autoSave = file.SaveOnConfigSet;
            updatingSetting = true;
            try
            {
                // Publish the new budget only after one successful write.
                file.SaveOnConfigSet = false;
                maximumContextTokens.Value = normalized;
                file.Save();
            }
            catch (Exception error)
            {
                maximumContextTokens.Value = previous;
                log.LogError("Could not save the context limit. " + error);
                message = "Could not save the context limit. Check the BepInEx log.";
                return false;
            }
            finally
            {
                file.SaveOnConfigSet = autoSave;
                updatingSetting = false;
            }
        }

        ApplyToGameDefinitions();
        if (normalized != Effective.MaximumContextTokens)
        {
            message = string.Format(
                CultureInfo.InvariantCulture,
                "Saved {0:N0} tokens. Restart Silverpine to resize the " +
                "local Kobold context. This session remains at {1:N0}.",
                normalized,
                Effective.MaximumContextTokens);
        }
        else
        {
            message = string.Format(
                CultureInfo.InvariantCulture,
                "Active context is {0:N0} tokens.",
                normalized);
        }

        return true;
    }

    internal static bool TryCreatePreview(
        string text,
        out ContextBudgetSnapshot budget,
        out string error)
    {
        // Allow only valid thousands grouping. TryParse alone accepts
        // repeated and trailing commas, e.g. "4,,096" and "16384,".
        string value = text?.Trim() ?? "";
        int comma = value.IndexOf(',');
        if ((comma >= 0 && (comma < 1 || comma > 2 || value.Length != comma + 4
                || value.LastIndexOf(',') != comma))
            || !int.TryParse(value, NumberStyles.AllowThousands,
                CultureInfo.InvariantCulture, out int requested))
        {
            budget = null!;
            error = "Enter a whole number of tokens.";
            return false;
        }

        if (requested < MinimumMaximumContextTokens
            || requested > MaximumMaximumContextTokens)
        {
            budget = null!;
            error = string.Format(
                CultureInfo.InvariantCulture,
                "Enter {0:N0}–{1:N0} tokens.",
                MinimumMaximumContextTokens,
                MaximumMaximumContextTokens);
            return false;
        }

        budget = new ContextBudgetSnapshot(Normalize(requested));
        error = "";
        return true;
    }

    // Local LLM Endpoint customizes this method with a Harmony postfix.
    internal static string GetRuntimeModeDescription()
    {
        var handler = InferenceServerSetupHandler.Instance;
        if (handler == null)
            return "The selected limit will apply when an AI mode starts.";
        if (handler.apiMode)
            return "API mode applies changes to new requests immediately.";
        if (handler.remoteMode)
            return "Remote mode applies changes immediately. The server must support the selected context.";
        if (handler.noAIModelMode)
            return "AI is disabled. The saved limit will apply when an AI mode starts.";
        if (ReferenceEquals(localOwner, handler) || handler.modelLoaded)
            return "Local Kobold reserves its context at startup. Restart Silverpine to change the active limit.";
        return "The selected limit will apply when an AI mode starts.";
    }

    internal static void PrepareInferenceServer(InferenceServerSetupHandler handler)
    {
        mainContext ??= SynchronizationContext.Current;
        if (!ReferenceEquals(localOwner, handler))
        {
            localOwner = null;
            localMaximum = 0;
        }
        Synchronize(handler);
    }

    internal static void BeginLocalStartup(InferenceServerSetupHandler handler)
    {
        // StartLocalMode awaits setup and the first generation before setting
        // modelLoaded. Freeze the budget before it can launch the process.
        localOwner = handler;
        localMaximum = ConfiguredMaximumContextTokens;
        Synchronize(handler);
    }

    internal static void ApplyToGameDefinitions()
    {
        var handler = InferenceServerSetupHandler.Instance;
        // Before Unity has installed its synchronization context a config
        // watcher can only touch managed fields, including for null checks.
        if (ReferenceEquals(handler, null)
            || (Thread.CurrentThread.ManagedThreadId == mainThread && handler == null))
            SetEffective(ConfiguredMaximumContextTokens);
        else
            Synchronize(handler);
    }

    internal static void Synchronize(InferenceServerSetupHandler handler)
    {
        bool local = !handler.apiMode && !handler.remoteMode && !handler.noAIModelMode;
        if (local && handler.modelLoaded && !ReferenceEquals(localOwner, handler))
        {
            // Late initialization must respect an already allocated cache.
            localOwner = handler;
            localMaximum = handler.activeModelDefinition?.maxContextLength
                ?? Effective.MaximumContextTokens;
        }

        // Silverpine temporarily switches to API mode for a key test.
        // Preserve the original local limit so returning restores it.
        int maximum = local && ReferenceEquals(localOwner, handler)
            ? localMaximum : ConfiguredMaximumContextTokens;
        SetEffective(maximum);

        void Apply(LegacyJSON_ModelDefinition? definition)
        {
            if (definition != null && definition.maxContextLength != maximum)
                definition.maxContextLength = maximum;
        }

        Apply(handler.apiDefinition);
        Apply(handler.activeModelDefinition);
        if (handler.apiMode && ReferenceEquals(localOwner, handler))
            return; // The temporary key test must not resize local definitions.
        Apply(handler.gemma4SparseDefinition);
        Apply(handler.gemma4SparseQATDefinition);
        Apply(handler.gemma4DenseSmallDefinition);
        Apply(handler.gemma4DenseLargeDefinition);
        Apply(handler.debugQwenDefinition);
        if (handler.modelDefinitions != null)
            foreach (var definition in handler.modelDefinitions)
                Apply(definition);
    }

    private static void SetEffective(int maximum)
    {
        if (effective.MaximumContextTokens != maximum)
            effective = new ContextBudgetSnapshot(maximum);
    }

    private static void OnMaximumContextChanged(object sender, EventArgs args)
    {
        if (updatingSetting)
            return;
        // Config file watchers can raise this event outside Unity's thread.
        if (mainContext != null && Thread.CurrentThread.ManagedThreadId != mainThread)
        {
            mainContext.Post(_ => ApplyConfigChange(), null);
            return;
        }
        ApplyConfigChange();
    }

    private static void ApplyConfigChange()
    {
        int normalized = Normalize(maximumContextTokens.Value);
        if (normalized != maximumContextTokens.Value)
        {
            updatingSetting = true;
            try { maximumContextTokens.Value = normalized; }
            catch (Exception error)
            {
                log.LogWarning("Could not persist the rounded context setting. " + error.Message);
            }
            finally { updatingSetting = false; }
        }
        ApplyToGameDefinitions();
        if (normalized != Effective.MaximumContextTokens)
            log.LogInfo($"Local context remains at {Effective.MaximumContextTokens:N0} tokens until restart.");
    }

    private static int Normalize(int value)
    {
        int clamped = Clamp(
            value,
            MinimumMaximumContextTokens,
            MaximumMaximumContextTokens);
        return RoundToQuantum(clamped);
    }

    internal static int RoundToQuantum(int value) =>
        ((value + TokenQuantum / 2) / TokenQuantum) * TokenQuantum;

    internal static int Clamp(int value, int minimum, int maximum) =>
        Math.Min(maximum, Math.Max(minimum, value));

    // Harmony replacements use methods rather than fields so a setting change
    // is observed by the very next pruning check.
    internal static int GetResponseReserveTokens() =>
        Effective.ResponseReserveTokens;

    internal static float ResolveRetainedHistoryTarget(
        float vanillaFixedCeiling,
        float vanillaProportionalTarget) =>
        Effective.RetainedHistoryTokens;
}
