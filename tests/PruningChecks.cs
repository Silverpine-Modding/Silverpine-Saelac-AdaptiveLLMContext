using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using BepInEx.Configuration;
using HarmonyLib;
using KoboldSharp;
using SilverpineMods.AdaptiveLLMContext;
using Dialog = NeuralNPC.DialogElement;

internal static partial class Checks
{
    private static bool Include(Dialog line) => line.speakerType != SpeakerType.NewDialogMarker;
    private static bool IsNpc(Dialog line) => line.speakerType == SpeakerType.NPC;
    private static bool Start(Dialog line) => line.speakerType == SpeakerType.Player
        || line.speakerType == SpeakerType.System;

    private static void TestPruning()
    {
        int originalCounts = 0, newCounts = 0;
        var random = new Random(713);
        var npc = Blank<NeuralNPC>();
        for (int iteration = 0; iteration < 600; iteration++)
        {
            var original = Enumerable.Range(0, random.Next(5, 120))
                .Select(i => Line((SpeakerType)random.Next(6), i)).ToList();
            original.Add(Line(SpeakerType.Player, 120));
            var expected = original.ToList();
            var removed = new List<Dialog>();
            int target = random.Next(1, original.Sum(item => item.contents.Length));
            bool Over(List<Dialog> lines) => lines.Sum(item => item.contents.Length) > target;
            while ((Over(expected) && expected.Count(IsNpc) > 2) || !Start(expected.First(Include)))
            {
                var first = expected.First(Include);
                expected.Remove(first);
                removed.Add(first);
                originalCounts++;
            }
            var live = npc.dialogElements = original.ToList();
            var batch = new Pruning(npc);
            while ((Over(live) && Pruning.CountForPruning(live, IsNpc) > 2)
                || !Start(Pruning.FirstOrBoundary(live, Include)))
            {
                var first = live.First(Include);
                live.Remove(first);
                Pruning.RecordRemoval(batch, first);
                newCounts++;
            }
            Require(live.SequenceEqual(expected) && batch.SequenceEqual(removed),
                "identical retained history and summary order");
            Pruning.Recover(batch);
            Require(live.SequenceEqual(original), "exact rollback including markers");
        }
        Console.WriteLine($"600 histories: {originalCounts} original recounts, {newCounts} grouped recounts");
        Require(newCounts < originalCounts, "redundant recounts skipped");
        foreach (var lines in new[] { new List<Dialog>(), new List<Dialog> { Line(SpeakerType.NewDialogMarker, 0) },
            Enumerable.Range(0, 6).Select(i => Line(SpeakerType.NPC, i)).ToList() })
            Require(Pruning.CountForPruning(lines, IsNpc) <= 2 &&
                Start(Pruning.FirstOrBoundary(lines, Include)), "unprunable history terminates");
        var entries = npc.dialogElements = Example();
        var changed = new Pruning(npc);
        changed.Add(entries[0]);
        entries.RemoveAt(0);
        entries.Add(Line(SpeakerType.Player, 99));
        Pruning.Recover(changed);
        Require(entries[0] != changed[0] && entries.Last().turnCount == 99, "concurrent edits survive");
        var committed = new Pruning(npc);
        committed.Add(entries[0]);
        entries.RemoveAt(0);
        Pruning.Commit(committed);
        Pruning.Recover(committed);
        Require(!entries.Contains(committed[0]), "committed history stays removed");
    }

    private static List<Dialog> Example() => new()
    {
        Line(SpeakerType.System, 1), Line(SpeakerType.NewDialogMarker, 2),
        Line(SpeakerType.NPC, 3), Line(SpeakerType.Player, 4),
        Line(SpeakerType.NPC, 5), Line(SpeakerType.Player, 6),
        Line(SpeakerType.NPC, 7), Line(SpeakerType.Player, 8)
    };

    private static int calls, generationCalls;
    private static string failure = "";
    private static TaskCompletionSource<string>? pendingText;
    private static Task<GenParams> Prompt(NeuralNPC npc, bool newline) =>
        failure == "prompt" && calls == 1
            ? Task.FromException<GenParams>(new Exception("prompt failed"))
            : Task.FromResult(Blank<GenParams>());
    private static Task<int> CountTokens(KoboldClient client, GenParams parameters)
    {
        calls++;
        if (failure == "count" && calls == 2)
            return Task.FromException<int>(new Exception("count failed"));
        return Task.FromResult(failure == "boundary" ? 15360 : calls == 1 ? 15361 : 9000);
    }
    private static Task<string> Summary(InferenceServerSetupHandler handler, string system,
        List<string> messages, bool deterministic, string prefill, string grammar, int max, bool reasoning)
    {
        generationCalls++;
        if (generationCalls == 2)
            return failure == "knowledge" ? Task.FromException<string>(new Exception("knowledge failed"))
                : Task.FromResult("");
        if (failure == "empty") return Task.FromResult(" ... ");
        if (pendingText != null) return pendingText.Task;
        return Task.FromException<string>(new Exception("summary failed"));
    }
    private static string Name(NeuralNPC npc) => "Robin";
    private static string FormatHint(object obj) => "";
    private static Task<string> EnvironmentText(NeuralNPC npc, bool agentic) => pendingText!.Task;
    private static void IgnoreLog(object value) { }
    private static bool NoDebug() => false;
    private static Task NoRelationship(NeuralNPC npc) => Task.CompletedTask;

    private static IEnumerable<CodeInstruction> Offline(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var i in instructions)
        {
            if (i.operand is MethodInfo m && (i.opcode == OpCodes.Call || i.opcode == OpCodes.Callvirt))
            {
                string? replacement = m.Name switch
                {
                    "GetDialogGenParams" => nameof(Prompt),
                    "GetTokenCount" => nameof(CountTokens),
                    "GenerateSimpleLowTemp" => nameof(Summary),
                    "UpdateRelationshipLevelTotalCap" => nameof(NoRelationship),
                    "GetFinalName" or "GetWorldLore" => nameof(Name),
                    "GetJSONFormatPrompt" => nameof(FormatHint),
                    "GetEnvironmentString" => nameof(EnvironmentText),
                    "Log" when m.DeclaringType == typeof(UnityEngine.Debug) => nameof(IgnoreLog),
                    "get_isEditor" or "get_isDebugBuild" => nameof(NoDebug),
                    _ => null
                };
                if (replacement != null)
                {
                    i.opcode = OpCodes.Call;
                    i.operand = AccessTools.Method(typeof(Checks), replacement);
                }
            }
            yield return i;
        }
    }

    private static void TestHooksAndFailures()
    {
        var methods = Hooks.GetPatchedMethods().ToList();
        Require(methods.Count == 9, "all required and optional Harmony targets installed, got " + methods.Count);
        var handler = InferenceServerSetupHandler.Instance;
        handler.activeModelDefinition.maxContextLength = 5000;
        SettingsUI.Instance = Blank<SettingsUI>();
        Require(new GenParams("test").max_context_length == 16384
            && new GenParams("test", "", true).max_context_length == 0, "real request constructor and probe");
        handler.SetInstructFormat();
        Require(handler.activeModelDefinition.maxContextLength == 16384, "real mode change resynchronizes context");
        var body = CompressionTriggerPatch.AsyncBody("CheckMemoryCompression");
        var display = CompressionDebugDisplayPatch.FindCompilerGeneratedMethod(
            "<CheckMemoryCompression>g__PrintRemainingTokensDebug|");
        var offline = new HarmonyMethod(typeof(Checks), nameof(Offline)) { after = new[] { Plugin.PluginGuid } };
        TestHooks.Patch(body, transpiler: offline);
        TestHooks.Patch(display, transpiler: offline);
        TestHooks.Patch(AccessTools.Method(typeof(NeuralNPC), "AddMemory"), transpiler: offline);
        TestHooks.Patch(CompressionTriggerPatch.AsyncBody("GetCombinedPrompt"), transpiler: offline);
        var run = AccessTools.MethodDelegate<Func<NeuralNPC, bool, Task>>(
            AccessTools.Method(typeof(NeuralNPC), "CheckMemoryCompression"));
        Player.Instance = Blank<Player>();
        Player.Instance.playerName = "Pat";
        foreach (var invalid in new[] { new List<Dialog>(), new List<Dialog> { Line(SpeakerType.NewDialogMarker, 1) },
            Enumerable.Range(0, 5).Select(i => Line(SpeakerType.NPC, i)).ToList() })
        {
            calls = generationCalls = 0;
            var npc = Blank<NeuralNPC>();
            npc.dialogElements = invalid;
            var entries = invalid.ToArray();
            run(npc, false).GetAwaiter().GetResult();
            Require(calls == 1 && generationCalls == 0 && entries.SequenceEqual(npc.dialogElements),
                "unprunable native history remains intact");
        }
        foreach (var mode in new[] { "count", "prompt", "summary", "clear", "empty" })
        {
            calls = generationCalls = 0;
            failure = mode;
            var npc = Blank<NeuralNPC>();
            npc.dialogElements = Example();
            var original = npc.dialogElements.ToArray();
            bool threw = false;
            string expected = mode switch {
                "prompt" or "count" => mode + " failed",
                "empty" => "empty dialogue summary",
                _ => "summary failed"
            };
            try { run(npc, mode == "clear").GetAwaiter().GetResult(); }
            catch (Exception error) when (error.Message.Contains(expected))
            { threw = true; }
            Require(threw && calls == (mode == "clear" || mode == "prompt" ? 1 : 2)
                && npc.dialogElements.SequenceEqual(original), "native recovery after " + mode);
        }
        foreach (string mode in new[] { "boundary", "success", "late", "knowledge", "full" })
        {
            calls = generationCalls = 0;
            failure = mode;
            var npc = Blank<NeuralNPC>();
            npc.dialogElements = Example();
            npc.advancedMemories = new();
            var original = npc.dialogElements.ToArray();
            pendingText = new TaskCompletionSource<string>();
            Task work = run(npc, mode == "full");
            if (mode == "boundary")
            {
                work.GetAwaiter().GetResult();
                Require(calls == 1 && generationCalls == 0 && npc.dialogElements.SequenceEqual(original),
                    "exact trigger keeps history");
                continue;
            }
            Require(!work.IsCompleted && generationCalls == 1, "awaiting summary");
            if (mode == "late") pendingText.SetException(new Exception("late failed"));
            else pendingText.SetResult("learned about rain.");
            bool threw = false;
            try { work.GetAwaiter().GetResult(); }
            catch (Exception error) when (error.Message.Contains(mode + " failed")) { threw = true; }
            Require(threw == (mode == "late" || mode == "knowledge"), "propagate original failure");
            if (mode == "late")
                Require(npc.dialogElements.SequenceEqual(original) && npc.advancedMemories.Count == 0,
                    "rollback across an actual await");
            else
                Require(npc.advancedMemories.Single().memory == "Pat learned about rain."
                    && npc.advancedMemories.Single().turnCount == (mode == "full" ? 8 : 3)
                    && generationCalls == 2 && (mode == "full" ? npc.dialogElements.Count == 0
                        : npc.dialogElements.SequenceEqual(original.Where((_, i) => i != 0 && i != 2))),
                    "commit once after " + mode);
        }
        var actor = Blank<NeuralNPC>();
        pendingText = new TaskCompletionSource<string>();
        var prompt = actor.GetCombinedPrompt(Example(), false);
        Require(!prompt.IsCompleted, "prompt awaits environment");
        pendingText.SetException(new Exception("environment failed"));
        bool failed = false;
        try { prompt.GetAwaiter().GetResult(); }
        catch (Exception e) when (e.Message == "environment failed") { failed = true; }
        Require(failed, "prompt preserves asynchronous failure");
        pendingText = new TaskCompletionSource<string>();
        var live = Example();
        var initial = live[0].contents;
        var result = actor.GetCombinedPrompt(live, false);
        live[0].contents = "edited while awaiting";
        pendingText.SetResult("fixture");
        var completed = result.GetAwaiter().GetResult();
        Require(completed.Contains(initial) && !completed.Contains(live[0].contents),
            "real prompt retains an independent snapshot across awaits");
        Console.WriteLine("PASS real compression, pending requests, commit, rollback and prompt failures");
    }

    private static void TestOtherMods(ConfigFile config)
    {
        string multiplier = Path.Combine(game, "BepInEx/plugins/NPCResponseMultiplier/NPCResponseMultiplier.dll");
        if (File.Exists(multiplier))
        {
            var response = Assembly.LoadFrom(multiplier);
            var plugin = response.GetType("SilverpineMods.NPCResponseMultiplier.Plugin")!;
            AccessTools.Field(plugin, "Enabled").SetValue(null, config.Bind("Fixture", "Enabled", true));
            AccessTools.Field(plugin, "Multiplier").SetValue(null, config.Bind("Fixture", "Multiplier", 4d));
            var integration = new Harmony("renegadex.silverpine.npcresponsemultiplier");
            foreach (string name in new[] { "ResponseReservePatch", "RetainedHistoryPatch" })
                integration.CreateClassProcessor(response.GetType("SilverpineMods.NPCResponseMultiplier." + name)!).Patch();
            Require(integration.GetPatchedMethods().Count() == 3, "response multiplier patch composition");
            var npc = Blank<NeuralNPC>();
            npc.dialogElements = Example();
            calls = generationCalls = 0;
            failure = "boundary";
            pendingText = null;
            bool triggered = false;
            try
            {
                var task = (Task)AccessTools.Method(typeof(NeuralNPC), "CheckMemoryCompression")
                    .Invoke(npc, new object[] { false })!;
                task.GetAwaiter().GetResult();
            }
            catch (Exception error) when (error.Message.Contains("summary failed")) { triggered = true; }
            Require(triggered && calls == 2 && npc.dialogElements.Count == 8,
                "4x reserve prunes sooner and retains rollback");
            Console.WriteLine("PASS installed NPC Response Multiplier hooks after Adaptive LLM Context");
        }
        string endpoint = Path.Combine(game, "BepInEx/plugins/LocalLLMEndpoint/LocalLLMEndpoint.dll");
        if (File.Exists(endpoint))
        {
            var local = Assembly.LoadFrom(endpoint).GetType("Silverpine.LocalLLM.Plugin")!;
            TestHooks.Patch(AccessTools.Method(typeof(ContextBudget), "GetRuntimeModeDescription"),
                postfix: new HarmonyMethod(local, "ContextDescription"));
            AccessTools.Field(local, "Selected").SetValue(null, config.Bind("Fixture", "Endpoint", false));
            InferenceServerSetupHandler.Instance.apiMode = true;
            Require(ContextBudget.GetRuntimeModeDescription().Contains("API mode"), "unselected endpoint leaves mode alone");
            Console.WriteLine("PASS installed Local LLM Endpoint description hook");
        }
    }
}
