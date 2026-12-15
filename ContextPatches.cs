#nullable enable

using HarmonyLib;
using KoboldSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace SilverpineMods.AdaptiveLLMContext;

[HarmonyPatch(typeof(InferenceServerSetupHandler), "Awake")]
internal static class InferenceServerContextPatch
{
    private static void Postfix(InferenceServerSetupHandler __instance)
    {
        ContextBudget.PrepareInferenceServer(__instance);
    }
}

[HarmonyPatch(typeof(InferenceServerSetupHandler), "StartLocalMode")]
internal static class LocalStartupPatch
{
    private static void Prefix(InferenceServerSetupHandler __instance) =>
        ContextBudget.BeginLocalStartup(__instance);
}

[HarmonyPatch(typeof(InferenceServerSetupHandler), "SetInstructFormat")]
internal static class ModeChangePatch
{
    private static void Postfix(InferenceServerSetupHandler __instance) =>
        ContextBudget.Synchronize(__instance);
}

[HarmonyPatch(
    typeof(GenParams),
    MethodType.Constructor,
    typeof(string),
    typeof(string),
    typeof(bool))]
internal static class GenerationContextPatch
{
    internal static void Postfix(GenParams __instance, bool __2)
    {
        // The demo-server connectivity probe explicitly opts out of model defaults.
        if (__2)
            return;
        __instance.max_context_length =
            ContextBudget.Effective.MaximumContextTokens;
    }
}

[HarmonyPatch]
internal static class CompressionTriggerPatch
{
    private static readonly FieldInfo MaxContextLengthField =
        AccessTools.Field(
            typeof(LegacyJSON_ModelDefinition),
            nameof(LegacyJSON_ModelDefinition.maxContextLength));
    private static readonly MethodInfo ReserveGetter =
        AccessTools.Method(
            typeof(ContextBudget),
            nameof(ContextBudget.GetResponseReserveTokens));

    private static MethodBase TargetMethod() => AsyncBody("CheckMemoryCompression");

    internal static MethodInfo AsyncBody(string method)
    {
        AsyncStateMachineAttribute? stateMachine = AccessTools.Method(
            typeof(NeuralNPC), method)?.GetCustomAttribute<AsyncStateMachineAttribute>();
        if (stateMachine == null)
        {
            throw new MissingMethodException(
                $"Could not find the async state machine for NeuralNPC.{method}.");
        }

        return AccessTools.Method(stateMachine.StateMachineType, "MoveNext")
            ?? throw new MissingMethodException(
                $"Could not find NeuralNPC.{method}.MoveNext.");
    }

    internal static CodeInstruction PreserveFaultExit(List<CodeInstruction> code, Type builder)
    {
        var setException = AccessTools.Method(builder, nameof(AsyncTaskMethodBuilder.SetException));
        var failed = code.Single(i => i.Calls(setException));
        int exit = code.IndexOf(failed) + 1;
        var leave = code[exit];
        if ((leave.opcode != OpCodes.Leave && leave.opcode != OpCodes.Leave_S)
            || !(leave.operand is Label))
            throw new InvalidOperationException("Unexpected async fault exit.");

        // Silverpine's HarmonyX omits a leave on or immediately before an
        // exception boundary. Its implicit exit would then reach SetResult
        // after SetException. Keep the compiler's jump to ret inside the catch.
        if (leave.blocks.Any(b => b.blockType == ExceptionBlockType.EndExceptionBlock))
        {
            code.Insert(exit + 1, new CodeInstruction(OpCodes.Nop));
            code.Insert(exit + 2, new CodeInstruction(OpCodes.Nop).MoveBlocksFrom(leave));
        }
        return failed;
    }

    private static IEnumerable<CodeInstruction> Transpiler(
        IEnumerable<CodeInstruction> instructions)
    {
        List<CodeInstruction> code = instructions.ToList();
        int replacements = ReplaceReserveConstants(code);
        if (replacements != 1)
        {
            throw new InvalidOperationException(
                "Expected one CheckMemoryCompression response reserve, but " +
                $"found {replacements}.");
        }

        return Pruning.PatchLoop(code);
    }

    internal static int ReplaceReserveConstants(List<CodeInstruction> code)
    {
        int replacements = 0;
        for (int index = 1; index + 1 < code.Count; index++)
        {
            if (!LoadsInteger(code[index], 512)
                || code[index - 1].opcode != OpCodes.Ldfld
                || !Equals(code[index - 1].operand, MaxContextLengthField)
                || code[index + 1].opcode != OpCodes.Sub)
            {
                continue;
            }

            code[index].opcode = OpCodes.Call;
            code[index].operand = ReserveGetter;
            replacements++;
        }

        return replacements;
    }

    private static bool LoadsInteger(CodeInstruction instruction, int value)
    {
        if (instruction.opcode == OpCodes.Ldc_I4)
            return instruction.operand is int integer && integer == value;
        if (instruction.opcode == OpCodes.Ldc_I4_S)
        {
            return instruction.operand is sbyte shortInteger
                && shortInteger == value;
        }

        return false;
    }
}

[HarmonyPatch]
internal static class CompressionDebugDisplayPatch
{
    private static MethodBase TargetMethod() =>
        FindCompilerGeneratedMethod(
            "<CheckMemoryCompression>g__PrintRemainingTokensDebug|");

    private static IEnumerable<CodeInstruction> Transpiler(
        IEnumerable<CodeInstruction> instructions)
    {
        List<CodeInstruction> code = instructions.ToList();
        int replacements =
            CompressionTriggerPatch.ReplaceReserveConstants(code);
        if (replacements != 2)
        {
            throw new InvalidOperationException(
                "Expected two debug-display response reserves, but found " +
                replacements + ".");
        }

        return code;
    }

    internal static MethodInfo FindCompilerGeneratedMethod(string prefix)
    {
        return typeof(NeuralNPC).GetNestedTypes(AccessTools.all)
            .SelectMany(type => type.GetMethods(AccessTools.allDeclared))
            .Single(candidate => candidate.Name.StartsWith(prefix, StringComparison.Ordinal));
    }
}

[HarmonyPatch]
internal static class RetainedHistoryTargetPatch
{
    private static readonly MethodInfo VanillaMin =
        AccessTools.Method(
            typeof(Mathf),
            nameof(Mathf.Min),
            new[] { typeof(float), typeof(float) });
    private static readonly MethodInfo TargetResolver =
        AccessTools.Method(
            typeof(ContextBudget),
            nameof(ContextBudget.ResolveRetainedHistoryTarget));

    private static MethodBase TargetMethod() =>
        CompressionDebugDisplayPatch.FindCompilerGeneratedMethod(
            "<CheckMemoryCompression>g__Valid|");

    private static IEnumerable<CodeInstruction> Transpiler(
        IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        int index = code.FindIndex(i => i.Calls(VanillaMin));
        if (index < 7 || !code[index - 7].LoadsConstant(3400f)
            || !code[index - 4].LoadsField(AccessTools.Field(
                typeof(LegacyJSON_ModelDefinition), "maxContextLength"))
            || !code[index - 2].LoadsConstant(75f / 128f)
            || code[index - 1].opcode != OpCodes.Mul
            || code.Count(i => i.Calls(VanillaMin)) != 1)
            throw new InvalidOperationException("Unexpected Silverpine retention formula.");

        code[index].operand = TargetResolver;
        return Pruning.PatchValidation(code);
    }
}
