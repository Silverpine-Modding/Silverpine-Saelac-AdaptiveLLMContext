#nullable enable

using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Dialog = NeuralNPC.DialogElement;
using Memory = NeuralNPC.AdvancedMemoryElement;

namespace SilverpineMods.AdaptiveLLMContext;

internal static class PromptOptimizations
{
    internal static void Install(Harmony harmony)
    {
        // These two optional call-site optimizations can independently fall
        // back to the game's original implementation on a different build.
        if (typeof(Dialog).GetFields(BindingFlags.Public | BindingFlags.NonPublic
                | BindingFlags.Instance).Length == 4)
            TryPatch(() => CompressionTriggerPatch.AsyncBody(nameof(NeuralNPC.GetCombinedPrompt)),
                nameof(PatchCopy));
        else
            Plugin.Log.LogWarning("Dialogue fields changed. Keeping Silverpine's original prompt copy.");
        TryPatch(() => AccessTools.Method(typeof(NeuralNPC), "GetAdvancedMemories"),
            nameof(PatchMemories));

        void TryPatch(Func<MethodInfo> target, string transpiler)
        {
            try
            {
                harmony.Patch(target(), transpiler: new HarmonyMethod(
                    typeof(PromptOptimizations), transpiler));
            }
            catch (Exception error)
            {
                Plugin.Log.LogWarning($"Skipped {transpiler}. {error.GetBaseException().Message}");
            }
        }
    }

    internal static IEnumerable<CodeInstruction> PatchCopy(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var call = code.Single(i => i.opcode == OpCodes.Call && i.operand is MethodInfo m
            && m.DeclaringType == typeof(SerializableDeepCloner)
            && m.Name == nameof(SerializableDeepCloner.DeepClone)
            && m.ReturnType == typeof(List<Dialog>)
            && m.GetParameters().Single().ParameterType == typeof(List<Dialog>));
        CompressionTriggerPatch.PreserveFaultExit(code, typeof(AsyncTaskMethodBuilder<string>));
        call.operand = AccessTools.Method(typeof(PromptOptimizations), nameof(CopyHistory));
        return code;
    }

    internal static List<Dialog> CopyHistory(List<Dialog> history)
    {
        // GetCombinedPrompt awaits the environment after taking its snapshot.
        // Keep mutable lines and action lists isolated across that await.
        var copy = new List<Dialog>(history.Count + 1);
        foreach (Dialog line in history)
        {
            if (line == null || line.GetType() != typeof(Dialog))
                return history.DeepClone();
            var item = new Dialog(line.speakerType, line.contents, line.turnCount);
            if (line.usedNPCActions != null && line.usedNPCActions.Count != 0)
                item.usedNPCActions.AddRange(line.usedNPCActions);
            copy.Add(item);
        }
        return copy;
    }

    internal static IEnumerable<CodeInstruction> PatchMemories(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var call = code.Single(i => i.opcode == OpCodes.Call && i.operand is MethodInfo m
            && m.DeclaringType == typeof(Enumerable) && m.Name == nameof(Enumerable.ToList)
            && m.ReturnType == typeof(List<Memory>));
        if (!code.Any(i => i.LoadsConstant(75f / 256f)))
            throw new InvalidOperationException("Unexpected memory character budget.");
        code.Insert(code.IndexOf(call) + 1, new CodeInstruction(OpCodes.Call,
            AccessTools.Method(typeof(PromptOptimizations), nameof(TrimImpossiblePrefixes))));
        return code;
    }

    internal static List<Memory> TrimImpossiblePrefixes(List<Memory> ordered)
    {
        if (ordered.Count < 2) return ordered;
        int context = InferenceServerSetupHandler.Instance.activeModelDefinition.maxContextLength;
        int limit = (int)(context * (75f / 256f));
        // Every candidate includes the raw memory text and at least one
        // separator between lines. Leave the final fit, time grouping and
        // oversized-single-memory behavior to Silverpine. This list is the
        // temporary sorted ToList result, never the NPC's saved memories.
        for (int i = ordered.Count - 1; i >= 0; i--)
        {
            int length = ordered[i].memory?.Length ?? 0;
            if (length > limit)
            {
                ordered.RemoveRange(0, Math.Min(i + 1, ordered.Count - 1));
                break;
            }
            limit -= length + 1;
        }
        return ordered;
    }
}
