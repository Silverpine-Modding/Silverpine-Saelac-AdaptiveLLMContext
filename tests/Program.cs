using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using System.Threading;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using KoboldSharp;
using SilverpineMods.AdaptiveLLMContext;
using Dialog = NeuralNPC.DialogElement;
using Memory = NeuralNPC.AdvancedMemoryElement;

internal static partial class Checks
{
    private static int count;
    private static string game = "";
    private static readonly ManualLogSource Log = new("Adaptive LLM Context checks");
    private static readonly Harmony TestHooks = new("silverpine.verification.adaptive");
    private static readonly Harmony Hooks = new(Plugin.PluginGuid);

    private static int Main(string[] args)
    {
        try
        {
            game = args[0];
            var configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                Guid.NewGuid().ToString("N") + ".cfg");
            typeof(BepInEx.Paths).GetProperty("BepInExConfigPath",
                BindingFlags.Public | BindingFlags.Static)!.SetValue(null, configPath + ".core");
            typeof(Plugin).GetProperty("Log", AccessTools.all)!.SetValue(null, Log);
            try { Run(configPath); }
            finally
            {
                File.Delete(configPath);
                File.Delete(configPath + ".core");
            }
            Console.WriteLine($"PASS {count} checks");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static void Require(bool ok, string label)
    {
        if (!ok) throw new Exception(label);
        count++;
    }

    private static T Blank<T>() where T : class =>
        (T)FormatterServices.GetUninitializedObject(typeof(T));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Run(string configPath)
    {
        Console.WriteLine("Testing " + typeof(Plugin).Assembly.Location);
        Require(typeof(Plugin).Assembly.GetName().Version!.ToString() == "1.0.1.0",
            "tests must use the newly built plugin");
        var config = new ConfigFile(configPath, false);
        var queue = new ConfigQueue();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(queue);
        try { ContextBudget.Initialize(config, Log); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        TestWatcher(config, queue);
        TestBudgets(config);
        TestModes();
        Console.WriteLine("PASS configuration, mode changes and request settings");
        TestHistory();
        Console.WriteLine("PASS isolated prompt copies and action lists");
        TestPruning();
        Console.WriteLine("PASS pruning equivalence, boundaries and rollback checks");
        TestMemoryFormatter();
        TestHooksAndFailures();
        TestLifecycle();
        TestOtherMods(config);
    }

    private sealed class ConfigQueue : SynchronizationContext
    {
        public Action? Pending;
        public override void Post(SendOrPostCallback callback, object? state) =>
            Pending += () => callback(state);
    }

    private static void TestWatcher(ConfigFile config, ConfigQueue queue)
    {
        var entry = config.Bind("Context", "MaximumContextTokens", 16384);
        var worker = new Thread(() => entry.Value = 8181);
        worker.Start();
        worker.Join();
        Require(queue.Pending != null && ContextBudget.Effective.MaximumContextTokens == 16384,
            "external config changes deferred to Unity");
        queue.Pending!();
        Require(ContextBudget.Effective.MaximumContextTokens == 8192 && entry.Value == 8192,
            "apply and normalize queued setting");
        entry.Value = 16384;
    }

    private static void TestLifecycle()
    {
        bool Calls(Type type, string method, string target) =>
            PatchProcessor.GetOriginalInstructions(AccessTools.Method(type, method))
                .Any(i => i.operand is MethodBase m && m.Name == target);
        var plugin = typeof(Plugin);
        var window = typeof(ContextSettingsWindow);
        Require(Calls(plugin, "Awake", "PatchAll") && Calls(plugin, "Awake", "RegisterSession")
            && !Calls(plugin, "OnDestroy", "UnpatchSelf") && !Calls(plugin, "OnDestroy", "Unregister"),
            "bootstrap lifetime");
        Require(window.BaseType == typeof(Silverpine.ModdingTools.ModToolBehaviour)
            && Calls(window, "Open", "AttachSession") && Calls(window, "Close", "ReleaseSession")
            && Calls(window, "OnDisable", "OnDisable") && Calls(window, "OnDestroy", "OnDestroy")
            && Calls(window, "OnGUI", "BeginScaled"), "shared settings session and GUI scope");
        Console.WriteLine("PASS bootstrap and Modding Tools lifecycle inspection");
    }

    private static void TestBudgets(ConfigFile config)
    {
        var budget = ContextBudget.Effective;
        Require(budget.MaximumContextTokens == 16384 && budget.ResponseReserveTokens == 1024
            && budget.PruneTriggerTokens == 15360 && budget.RetainedHistoryTokens == 11264
            && budget.AdvancedMemoryCharacterBudget == 4800, "16K default");
        for (int n = 4096; n <= 32768; n++)
        {
            Require(ContextBudget.TryCreatePreview(n.ToString(), out var preview, out _)
                && preview.MaximumContextTokens % 256 == 0
                && Math.Abs(preview.MaximumContextTokens - n) <= 128
                && preview.ResponseReserveTokens >= 512 && preview.ResponseReserveTokens <= 2048
                && preview.SummaryChunkTokens >= 1536 && preview.SummaryChunkTokens <= 4096
                && preview.RetainedHistoryTokens >= 2048
                && preview.RetainedHistoryTokens + preview.SummaryChunkTokens
                    + preview.ResponseReserveTokens == preview.MaximumContextTokens,
                "budget consistency at " + n);
        }
        foreach (string s in new[] { "", " ", "4095", "32769", "-4096", "1.6", "4,,096", "16,384,", "12,34", "999999999999" })
            Require(!ContextBudget.TryCreatePreview(s, out _, out _), "reject " + s);
        Require(ContextBudget.TryCreatePreview(" 16,384 ", out var grouped, out _)
            && grouped.MaximumContextTokens == 16384, "valid grouped value");
        Require(!ContextBudget.TrySetMaximumContext(1024, out _) && ContextBudget.Effective == budget,
            "invalid input leaves active limit unchanged");
        var entry = config.Bind("Context", "MaximumContextTokens", 16384);
        entry.Value = 8111;
        Require(entry.Value == 8192 && ContextBudget.Effective.MaximumContextTokens == 8192,
            "external setting normalization");
        config.SaveOnConfigSet = false;
        Require(ContextBudget.TrySetMaximumContext(12500, out _) && !config.SaveOnConfigSet
            && File.ReadAllText(config.ConfigFilePath).Contains("MaximumContextTokens = 12544"),
            "round and persist with autosave disabled");
        config.SaveOnConfigSet = true;
        var saved = ContextBudget.Effective;
        using (File.Open(config.ConfigFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Require(!ContextBudget.TrySetMaximumContext(16384, out string error)
                && error.Contains("Could not save") && config.SaveOnConfigSet
                && ContextBudget.ConfiguredMaximumContextTokens == 12544
                && ContextBudget.Effective == saved, "failed save leaves both limits unchanged");
        }
        Require(ContextBudget.TrySetMaximumContext(16384, out _), "recover from failed save");
    }

    private static InferenceServerSetupHandler Handler()
    {
        var h = Blank<InferenceServerSetupHandler>();
        // Unity's managed null check treats an uninitialized MonoBehaviour
        // as destroyed. No engine calls are made on this test instance.
        AccessTools.Field(typeof(UnityEngine.Object), "m_CachedPtr").SetValue(h, new IntPtr(1));
        h.gemma4SparseDefinition = Blank<LegacyJSON_ModelDefinition>();
        h.apiDefinition = Blank<LegacyJSON_ModelDefinition>();
        h.activeModelDefinition = h.gemma4SparseDefinition;
        h.modelDefinitions = new List<LegacyJSON_ModelDefinition> {
            h.gemma4SparseDefinition, Blank<LegacyJSON_ModelDefinition>(), null!
        };
        h.client = Blank<KoboldClient>();
        return h;
    }

    private static void TestModes()
    {
        var h = InferenceServerSetupHandler.Instance = Handler();
        ContextBudget.PrepareInferenceServer(h);
        ContextBudget.BeginLocalStartup(h);
        Require(ContextBudget.TrySetMaximumContext(8192, out var message)
            && message.Contains("Restart") && ContextBudget.GetRuntimeModeDescription().Contains("Restart"),
            "warmup shows pending change");
        Require(h.activeModelDefinition.maxContextLength == 16384
            && ContextBudget.Effective.MaximumContextTokens == 16384, "local warmup");
        h.modelLoaded = true;
        ContextBudget.Synchronize(h);
        Require(h.modelDefinitions[1].maxContextLength == 16384, "local loaded and extra definitions");
        h.apiMode = h.remoteMode = true;
        h.activeModelDefinition = h.apiDefinition;
        ContextBudget.Synchronize(h);
        Require(h.apiDefinition.maxContextLength == 8192
            && h.gemma4SparseDefinition.maxContextLength == 16384, "key test leaves local definition intact");
        h.apiMode = h.remoteMode = false;
        h.activeModelDefinition = h.gemma4SparseDefinition;
        ContextBudget.Synchronize(h);
        Require(h.activeModelDefinition.maxContextLength == 16384, "local restored after API probe");
        var parameters = Blank<GenParams>();
        parameters.max_length = 512;
        GenerationContextPatch.Postfix(parameters, true);
        Require(parameters.max_context_length == 0, "untouched demo probe");
        GenerationContextPatch.Postfix(parameters, false);
        Require(parameters.max_context_length == 16384 && parameters.max_length == 512,
            "local request honors real cache while resize pending");
        h.remoteMode = true;
        ContextBudget.Synchronize(h);
        Require(h.activeModelDefinition.maxContextLength == 8192, "remote transition");
        Require(ContextBudget.TrySetMaximumContext(12288, out _)
            && h.activeModelDefinition.maxContextLength == 12288, "remote live update");
        var next = InferenceServerSetupHandler.Instance = Handler();
        ContextBudget.PrepareInferenceServer(next);
        Require(next.activeModelDefinition.maxContextLength == 12288, "fresh handler applies pending limit");
        var late = InferenceServerSetupHandler.Instance = Handler();
        late.modelLoaded = true;
        late.activeModelDefinition.maxContextLength = 4096;
        ContextBudget.PrepareInferenceServer(late);
        Require(ContextBudget.Effective.MaximumContextTokens == 4096, "already running cache");
        ContextBudget.TrySetMaximumContext(16384, out _);
        InferenceServerSetupHandler.Instance = Handler();
        ContextBudget.PrepareInferenceServer(InferenceServerSetupHandler.Instance);
    }

    private static Dialog Line(SpeakerType speaker, int turn) =>
        new(speaker, "line " + turn + " 🌱 " + new string('x', turn % 8 * 60), turn);

    private static void TestHistory()
    {
        var history = Enumerable.Range(0, 160).Select(i => Line((SpeakerType)(i % 6), i)).ToList();
        history[3].usedNPCActions.Add("inspect");
        var original = history.DeepClone();
        var copy = PromptOptimizations.CopyHistory(history);
        for (int i = 0; i < original.Count; i++)
            Require(copy[i].contents == original[i].contents && copy[i].speakerType == original[i].speakerType
                && copy[i].turnCount == original[i].turnCount
                && copy[i].usedNPCActions.SequenceEqual(original[i].usedNPCActions)
                && copy[i] != history[i] && copy[i].usedNPCActions != history[i].usedNPCActions,
                "snapshot fidelity and isolation");
        copy[3].usedNPCActions.Clear();
        copy.RemoveAt(0);
        Require(history.Count == 160 && history[3].usedNPCActions.Count == 1, "live history isolated");
        Measure("160-message native copy", () => history.DeepClone(), 40);
        Measure("160-message direct copy", () => PromptOptimizations.CopyHistory(history), 40);
        Player.Instance = Blank<Player>();
        Player.Instance.playerName = "Pat";
        history[2].contents = "END OF SCENE\n\nNew scene";
        for (int i = 0; i < 12; i++)
        {
            var section = history.Skip(i).ToList();
            Require(Pruning.Conversation(section, true, int.MaxValue, false)
                == section.GetConversation(true, int.MaxValue, false), "same transcript text");
        }
        Measure("160-message original transcript", () => history.GetConversation(true, int.MaxValue, false), 20);
        Measure("160-message buffered transcript", () => Pruning.Conversation(history, true, int.MaxValue, false), 20);
    }

    private static void TestMemoryFormatter()
    {
        var random = new Random(412);
        WorldInfoManager.Instance = Blank<WorldInfoManager>();
        var npc = Blank<NeuralNPC>();
        AccessTools.Field(typeof(NeuralNPC), "thingsThatHappened").SetValue(npc,
            new List<Memory> { new(-500, "rumor", Memory.MemoryType.Rumor) });
        AccessTools.Field(typeof(NeuralNPC), "activityChangeAdvancedMemoryElements").SetValue(npc,
            new List<Memory> { new(-200, "event", Memory.MemoryType.ActivityChangeMajor) });
        var formatter = AccessTools.Method(typeof(NeuralNPC), "GetAdvancedMemories");
        string Format() => (string)formatter.Invoke(npc, null)!;
        var cases = new List<(int, List<Memory>, string)>();
        foreach (int n in new[] { 4096, 8192, 16384, 32768 })
        {
            InferenceServerSetupHandler.Instance.activeModelDefinition.maxContextLength = n;
            for (int attempt = 0; attempt < 12; attempt++)
            {
                npc.advancedMemories = Enumerable.Range(0, random.Next(0, 201)).Select(i =>
                    new Memory(-random.Next(0, 40000), i + new string('a', random.Next(0, 350)),
                        Memory.MemoryType.Default)).ToList();
                cases.Add((n, npc.advancedMemories, Format()));
            }
        }
        ContextBudget.Synchronize(InferenceServerSetupHandler.Instance);
        var full = npc.advancedMemories = Enumerable.Range(0, 200).Select(i =>
            new Memory(-i * 120, new string('x', 160), Memory.MemoryType.Default)).ToList();
        string expected = Format();
        Measure("200-memory original formatter", Format, 8);
        Hooks.PatchAll(typeof(Plugin).Assembly);
        PromptOptimizations.Install(Hooks);
        Require(Format() == expected && full.Count == 200, "same complete memory output");
        Measure("200-memory patched formatter", Format, 8);
        foreach (var (limit, memories, output) in cases)
        {
            InferenceServerSetupHandler.Instance.activeModelDefinition.maxContextLength = limit;
            npc.advancedMemories = memories;
            var entries = memories.ToArray();
            Require(Format() == output && entries.SequenceEqual(memories), "original memory formatter match");
        }
        ContextBudget.Synchronize(InferenceServerSetupHandler.Instance);
        Console.WriteLine("PASS real game memory text and order at all four tested limits");
    }

    private static void Measure<T>(string label, Func<T> work, int times)
    {
        work();
        var allocated = typeof(GC).GetMethod("GetAllocatedBytesForCurrentThread");
        long Bytes() => (long?)allocated?.Invoke(null, null) ?? 0;
        long start = Bytes();
        var timer = Stopwatch.StartNew();
        for (int i = 0; i < times; i++) GC.KeepAlive(work());
        timer.Stop();
        long bytes = Bytes() - start;
        Console.WriteLine($"{label}: {timer.Elapsed.TotalMilliseconds / times:F3} ms per call, " +
            (bytes <= 0 ? "allocation counter unavailable" : $"{bytes / times:N0} bytes per call"));
    }
}
