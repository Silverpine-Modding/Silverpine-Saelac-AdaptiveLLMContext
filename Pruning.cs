#nullable enable

using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using Dialog = NeuralNPC.DialogElement;

namespace SilverpineMods.AdaptiveLLMContext;

// Silverpine keeps the removed list in its async state machine across awaits.
// Keep rollback data there too, so concurrent NPCs never share history.
internal sealed class Pruning : List<Dialog>
{
    private readonly NeuralNPC owner;
    private readonly List<Dialog> history;
    private Dialog[]? before;

    internal Pruning(NeuralNPC npc)
    {
        owner = npc;
        history = npc.dialogElements;
        before = history.ToArray();
    }

    private static bool IsStart(Dialog line) =>
        line.speakerType == SpeakerType.Player || line.speakerType == SpeakerType.System;

    // Valid() normally calls First() even on an empty or marker-only list.
    // There is no safe cut when the remaining history has no possible start.
    private static readonly Dialog EmptyStart = new(SpeakerType.System, "", -1);

    internal static Dialog FirstOrBoundary(IEnumerable<Dialog> source, Func<Dialog, bool> include)
    {
        var lines = (List<Dialog>)source;
        Dialog? first = null;
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (!include(line)) continue;
            first ??= line;
            if (IsStart(line)) return first;
        }
        return EmptyStart;
    }

    internal static int CountForPruning(IEnumerable<Dialog> source, Func<Dialog, bool> isNpc)
    {
        // The only consumer asks if there are more than two NPC replies.
        // Preserve the final exchange if removing it would leave no valid lead.
        var lines = (List<Dialog>)source;
        int replies = 0;
        bool sawLine = false, canCut = false;
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.speakerType == SpeakerType.NewDialogMarker) continue;
            if (sawLine && IsStart(line)) canCut = true;
            sawLine = true;
            if (isNpc(line)) replies++;
            if (replies > 2 && canCut) return 3;
        }
        return Math.Min(2, replies);
    }

    internal static void RecordRemoval(List<Dialog> removed, Dialog first)
    {
        removed.Add(first);
        if (!(removed is Pruning batch) || !ReferenceEquals(batch.owner.dialogElements, batch.history))
            return;

        // Every intervening non-marker before the next player/system line
        // would fail Valid() regardless of its token count. Recount only at
        // that boundary. Keep markers and the original summary order.
        var lines = batch.history;
        int end = 0;
        while (end < lines.Count && !IsStart(lines[end])) end++;
        if (end == lines.Count) return;
        int keep = 0;
        for (int i = 0; i < end; i++)
        {
            var line = lines[i];
            if (line.speakerType == SpeakerType.NewDialogMarker)
                lines[keep++] = line;
            else
                removed.Add(line);
        }
        if (end > keep) lines.RemoveRange(keep, end - keep);
    }

    internal static void Commit(List<Dialog>? removed)
    {
        if (removed is Pruning batch) batch.before = null;
    }

    internal static string TrimSummary(string? text)
    {
        // The game prefixes the result with the player's name and appends
        // a period. An empty completion would otherwise look like a memory.
        string value = text?.Trim() ?? "";
        if (!value.Any(char.IsLetterOrDigit))
            throw new InvalidOperationException("The model returned an empty dialogue summary.");
        return value;
    }

    internal static string Conversation(List<Dialog> lines, bool includeSystem, int takeLast, bool useDialogMarker)
    {
        // Only the two full transcripts for summary and knowledge extraction
        // have these arguments. Preserve any other mod's formatter patches.
        if (!includeSystem || takeLast != int.MaxValue || useDialogMarker
            || Harmony.GetPatchInfo(ConversationMethod) != null)
            return lines.GetConversation(includeSystem, takeLast, useDialogMarker);

        var text = new StringBuilder();
        foreach (var line in lines)
        {
            if (line.speakerType == SpeakerType.NewDialogMarker) continue;
            if (text.Length != 0) text.Append('\n');
            text.Append(line.GetNamedContents());
        }
        return text.ToString();
    }

    private static readonly MethodInfo ConversationMethod = AccessTools.Method(
        typeof(DialogElementListExtensions), nameof(DialogElementListExtensions.GetConversation));

    internal static void Recover(List<Dialog>? removed)
    {
        if (!(removed is Pruning batch) || batch.before == null || batch.Count == 0)
            return;
        var original = batch.before;
        batch.before = null;
        var live = batch.history;
        if (!ReferenceEquals(batch.owner.dialogElements, live)) return;

        // Verify the exact prefix that was consumed and the exact live
        // suffix. A full clear also removes the scene marker.
        int taken = 0, left = 0;
        foreach (var line in original)
        {
            if (line.speakerType == SpeakerType.NewDialogMarker && live.Count == 0)
                continue;
            if (line.speakerType != SpeakerType.NewDialogMarker && taken < batch.Count)
            {
                if (!ReferenceEquals(batch[taken++], line)) return;
            }
            else if (left >= live.Count || !ReferenceEquals(live[left++], line))
                return;
        }
        if (taken != batch.Count || left != live.Count) return;
        live.Clear();
        live.AddRange(original);
        Plugin.Log?.LogWarning("Restored dialogue after memory compression failed before a summary was stored.");
    }

    private static MethodInfo Helper(string name) => AccessTools.Method(typeof(Pruning), name);

    internal static IEnumerable<CodeInstruction> PatchValidation(List<CodeInstruction> code)
    {
        foreach (string name in new[] { nameof(Enumerable.Count), nameof(Enumerable.First) })
        {
            var call = code.Single(i => i.operand is MethodInfo m
                && m.DeclaringType == typeof(Enumerable) && m.Name == name
                && m.IsGenericMethod && m.GetGenericArguments()[0] == typeof(Dialog)
                && m.GetParameters().Length == 2);
            call.operand = Helper(name == nameof(Enumerable.Count)
                ? nameof(CountForPruning) : nameof(FirstOrBoundary));
        }
        return code;
    }

    internal static IEnumerable<CodeInstruction> PatchLoop(List<CodeInstruction> code)
    {
        var create = code.Single(i => i.opcode == OpCodes.Newobj
            && i.operand is ConstructorInfo ctor && ctor.DeclaringType == typeof(List<Dialog>)
            && ctor.GetParameters().Length == 0);
        int index = code.IndexOf(create);
        if (code[index + 1].opcode != OpCodes.Stfld
            || !(code[index + 1].operand is FieldInfo removed)
            || removed.FieldType != typeof(List<Dialog>))
            throw new InvalidOperationException("Missing compression batch field.");
        var owner = removed.DeclaringType!.GetFields(AccessTools.allDeclared)
            .Single(field => field.FieldType == typeof(NeuralNPC));
        var addMethod = AccessTools.Method(typeof(List<Dialog>), "Add");
        var saveMethod = AccessTools.Method(typeof(NeuralNPC), "AddMemory");
        var trimMethod = AccessTools.Method(typeof(string), nameof(string.Trim), Type.EmptyTypes);
        var add = code.Single(i => i.Calls(addMethod));
        var saved = code.Single(i => i.Calls(saveMethod));
        var trim = code.Single(i => i.Calls(trimMethod));
        if (code.IndexOf(trim) >= code.IndexOf(saved))
            throw new InvalidOperationException("Unexpected summary formatting order.");
        var failed = CompressionTriggerPatch.PreserveFaultExit(code, typeof(AsyncTaskMethodBuilder));
        foreach (var instruction in code.Where(i => i.Calls(ConversationMethod)))
            instruction.operand = Helper(nameof(Conversation));

        code.InsertRange(index, new[] {
            new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(create).MoveBlocksFrom(create),
            new CodeInstruction(OpCodes.Ldfld, owner)
        });
        create.operand = AccessTools.Constructor(typeof(Pruning), new[] { typeof(NeuralNPC) });
        add.opcode = OpCodes.Call;
        add.operand = Helper(nameof(RecordRemoval));
        trim.opcode = OpCodes.Call;
        trim.operand = Helper(nameof(TrimSummary));

        // Preserve the original await, exception and summary code. Once
        // AddMemory succeeds, a later knowledge extraction failure must
        // never duplicate the summarized messages.
        CodeInstruction[] Callback(string name) => new[] {
            new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Ldfld, removed),
            new CodeInstruction(OpCodes.Call, Helper(name))
        };
        code.InsertRange(code.IndexOf(saved) + 1, Callback(nameof(Commit)));
        code.InsertRange(code.IndexOf(failed), Callback(nameof(Recover)));
        return code;
    }
}
