#nullable enable

using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using Silverpine.ModdingTools;
using System;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("AdaptiveContextChecks")]

namespace SilverpineMods.AdaptiveLLMContext;

[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
[BepInDependency(
    Silverpine.ModdingTools.Plugin.PluginGuid,
    "1.9.3")]
public sealed class Plugin : BaseUnityPlugin
{
    public const string PluginGuid =
        "renegadex.silverpine.adaptivellmcontext";
    public const string PluginName = "Adaptive LLM Context";
    public const string PluginVersion = "1.0.1";

    internal static ManualLogSource Log { get; private set; } = null!;

    private void Awake()
    {
        Log = Logger;
        var harmony = new Harmony(PluginGuid);
        try
        {
            harmony.PatchAll(typeof(Plugin).Assembly);
            ContextBudget.Initialize(Config, Logger);
        }
        catch (Exception error)
        {
            // Roll back only an incomplete installation. The bootstrap host
            // disappearing later is not an unload signal.
            harmony.UnpatchSelf();
            Logger.LogError("Could not initialize Adaptive LLM Context. " + error);
            return;
        }

        PromptOptimizations.Install(harmony);
        ContextBudget.ApplyToGameDefinitions();

        ModdingToolsMenu.RegisterSession(
            PluginGuid + ".settings.main-menu",
            PluginName,
            (_, session) => ContextSettingsWindow.Open(session),
            order: 345);
        InventoryModTools.RegisterSession(
            PluginGuid + ".settings.in-game",
            PluginName,
            (_, session) => ContextSettingsWindow.Open(session),
            order: 345);

        ContextBudgetSnapshot budget = ContextBudget.Effective;
        Logger.LogInfo(
            $"Loaded with a {budget.MaximumContextTokens:N0}-token context, " +
            $"{budget.PruneTriggerTokens:N0}-token prune trigger, and " +
            $"{budget.RetainedHistoryTokens:N0}-token retention target.");
    }

    private void OnDestroy()
    {
        // Silverpine destroys this bootstrap host while the process and game
        // continue. Persistent patches, configuration state, and static
        // Modding Tools registrations must remain installed for process life.
        Logger.LogDebug("Adaptive LLM Context bootstrap host destroyed.");
    }
}
