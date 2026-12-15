#nullable enable

using Silverpine.ModdingTools;
using System.Globalization;
using UnityEngine;

namespace SilverpineMods.AdaptiveLLMContext;

internal sealed class ContextSettingsWindow : ModToolBehaviour
{
    private const float DesignWidth = 1920f;
    private const float DesignHeight = 1080f;

    private static ContextSettingsWindow? instance;

    private string maximumContextText = "";
    private string status = "";
    private bool open;
    private Vector2 scroll;
    private ContextBudgetSnapshot? preview;
    private string previewError = "";
    private readonly string[] values = new string[6];
    private string activeText = "";
    private int activeMaximum, savedMaximum;
    private static readonly string RangeHint =
        $"Enter {ContextBudget.MinimumMaximumContextTokens:N0}–" +
        $"{ContextBudget.MaximumMaximumContextTokens:N0} in {ContextBudget.TokenQuantum}-token steps.";

    internal static void Open(ModToolSession session)
    {
        GameObject? root = null;
        try
        {
            if (session.IsClosed) return;
            if (instance != null)
            {
                if (ReferenceEquals(instance.FrameworkSession, session)) return;
                instance.Close();
            }
            root = new GameObject("Adaptive LLM Context IMGUI");
            var window = root.AddComponent<ContextSettingsWindow>();
            window.SetText(ContextBudget.ConfiguredMaximumContextTokens.ToString(
                CultureInfo.InvariantCulture));
            window.open = true;
            instance = window;
            window.AttachSession(session);
        }
        catch
        {
            if (root != null) Destroy(root);
            session.Close();
            throw;
        }
    }

    private void Update()
    {
        if (open && (FrameworkSession == null || FrameworkSession.IsClosed
            || Input.GetKeyDown(KeyCode.Escape)))
            Close();
    }

    private void OnGUI()
    {
        if (!open || FrameworkSession == null || FrameworkSession.IsClosed)
            return;

        using ModGuiScope scope = ModGui.BeginScaled(DesignWidth, DesignHeight);
        GUI.enabled = true;
        GUI.contentColor = Color.white;
        GUI.backgroundColor = Color.white;
        GUI.depth = -1000;
        GUI.color = new Color(0.055f, 0.045f, 0.075f, 0.995f);
        GUI.DrawTexture(
            new Rect(0f, 0f, DesignWidth, DesignHeight),
            Texture2D.whiteTexture);
        GUI.color = Color.white;

        GUILayout.BeginArea(new Rect(390f, 90f, 1140f, 900f));
        DrawHeader();
        GUILayout.Space(14f);
        scroll = GUILayout.BeginScrollView(scroll, GUILayout.ExpandHeight(true));
        GUILayout.Label(
            "Choose the combined prompt-and-response context. Every other " +
            "budget is calculated from this value. The base game allows " +
            "512 tokens per reply. Other mods can adjust that limit.",
            GUI.skin.box,
            GUILayout.MinHeight(72f));
        GUILayout.Label(
            ContextBudget.GetRuntimeModeDescription(),
            GUI.skin.box,
            GUILayout.MinHeight(58f));
        if (activeMaximum != ContextBudget.Effective.MaximumContextTokens
            || savedMaximum != ContextBudget.ConfiguredMaximumContextTokens)
        {
            activeMaximum = ContextBudget.Effective.MaximumContextTokens;
            savedMaximum = ContextBudget.ConfiguredMaximumContextTokens;
            activeText = activeMaximum == savedMaximum
                ? $"{activeMaximum:N0} tokens active"
                : $"{activeMaximum:N0} tokens active. {savedMaximum:N0} saved for restart.";
        }
        GUILayout.Label(activeText);

        GUILayout.Space(18f);
        GUILayout.BeginVertical(GUI.skin.box);
        GUILayout.Label("Maximum context tokens");
        GUI.SetNextControlName("AdaptiveLLMContext.MaximumContextTokens");
        string edited = GUILayout.TextField(
            maximumContextText,
            12,
            GUILayout.Height(54f));
        if (edited != maximumContextText) SetText(edited);
        GUILayout.Label(RangeHint);

        GUILayout.BeginHorizontal();
        DrawPresetButton("8K", 8192);
        DrawPresetButton("12K", 12288);
        DrawPresetButton("16K", 16384);
        DrawPresetButton("24K", 24576);
        DrawPresetButton("32K", 32768);
        GUILayout.EndHorizontal();
        GUILayout.EndVertical();

        GUILayout.Space(14f);
        if (preview != null)
            DrawBudget();
        else
            GUILayout.Label(previewError, GUI.skin.box, GUILayout.Height(54f));

        GUILayout.EndScrollView();
        GUILayout.Space(12f);
        GUILayout.BeginHorizontal(GUI.skin.box);
        if (GUILayout.Button("Reset to 16K", GUILayout.Width(170f)))
        {
            SetText(ContextBudget.DefaultMaximumContextTokens.ToString(
                CultureInfo.InvariantCulture));
            status = "Default value loaded. Choose Apply to save it.";
        }
        GUILayout.FlexibleSpace();
        bool previousEnabled = GUI.enabled;
        GUI.enabled = preview != null;
        if (GUILayout.Button("Apply", GUILayout.Width(140f)) && preview != null)
            Apply(preview.MaximumContextTokens);
        GUI.enabled = previousEnabled;
        if (GUILayout.Button("Close", GUILayout.Width(120f)))
            Close();
        GUILayout.EndHorizontal();

        GUILayout.Label(status, GUI.skin.box, GUILayout.MinHeight(54f));
        GUILayout.EndArea();
    }

    private static void DrawHeader()
    {
        GUILayout.BeginHorizontal(GUI.skin.box);
        GUILayout.Label("Adaptive LLM Context", GUILayout.Width(390f));
        GUILayout.FlexibleSpace();
        GUILayout.Label("Version " + Plugin.PluginVersion);
        GUILayout.EndHorizontal();
    }

    private void DrawPresetButton(string label, int value)
    {
        if (GUILayout.Button(label, GUILayout.Height(48f)))
        {
            SetText(value.ToString(CultureInfo.InvariantCulture));
            status = "Preset loaded. Choose Apply to save it.";
        }
    }

    private void SetText(string text)
    {
        maximumContextText = text;
        status = "";
        if (!ContextBudget.TryCreatePreview(text, out var next, out previewError))
        {
            preview = null;
            return;
        }
        if (preview?.MaximumContextTokens == next.MaximumContextTokens) return;
        preview = next;
        values[0] = next.MaximumContextTokens.ToString("N0");
        values[1] = next.ResponseReserveTokens.ToString("N0");
        values[2] = next.PruneTriggerTokens.ToString("N0");
        values[3] = next.RetainedHistoryTokens.ToString("N0");
        values[4] = next.SummaryChunkTokens.ToString("N0");
        values[5] = next.AdvancedMemoryCharacterBudget.ToString("N0");
    }

    private void DrawBudget()
    {
        GUILayout.BeginVertical(GUI.skin.box);
        GUILayout.Label("Budget preview before adjustments from other mods");
        DrawBudgetRow(
            "Maximum context",
            values[0],
            "Combined prompt and possible response");
        DrawBudgetRow(
            "Response headroom",
            values[1],
            "Reserved before pruning begins");
        DrawBudgetRow(
            "Pruning trigger",
            values[2],
            "Compression begins above this prompt size");
        DrawBudgetRow(
            "Post-pruning prompt target",
            values[3],
            "Includes dialogue, character context, and memories");
        DrawBudgetRow(
            "Nominal summary batch",
            values[4],
            "Approximate amount removed during normal pruning");
        DrawBudgetRow(
            "Advanced-memory allowance",
            values[5],
            "Characters, matching Silverpine's existing formula");
        GUILayout.EndVertical();
    }

    private static void DrawBudgetRow(
        string label,
        string value,
        string explanation)
    {
        GUILayout.BeginHorizontal();
        GUILayout.Label(label, GUILayout.Width(310f));
        GUILayout.Label(value, GUILayout.Width(150f));
        GUILayout.Label(explanation);
        GUILayout.EndHorizontal();
    }

    private void Apply(int value)
    {
        if (ContextBudget.TrySetMaximumContext(value, out string message))
        {
            SetText(ContextBudget.ConfiguredMaximumContextTokens.ToString(
                CultureInfo.InvariantCulture));
        }

        status = message;
    }

    private void Close()
    {
        if (!open)
            return;

        open = false;
        try { ReleaseSession(); }
        finally { Destroy(gameObject); }
    }

    protected override void OnDisable()
    {
        bool wasOpen = open && FrameworkSession != null;
        open = false;
        if (ReferenceEquals(instance, this)) instance = null;
        try { base.OnDisable(); }
        finally { if (wasOpen) Destroy(gameObject); }
    }

    protected override void OnDestroy()
    {
        open = false;
        if (ReferenceEquals(instance, this))
            instance = null;
        base.OnDestroy();
    }
}
