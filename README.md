# Adaptive LLM Context

Adaptive LLM Context replaces Silverpine 1.7.3's fixed LLM context and
dialogue-pruning thresholds with one adjustable maximum and a formula-derived
budget. It keeps more recent roleplay dialogue verbatim while preserving the
base game's one-sentence episodic summaries and structured long-term memories.

[Download the latest release](https://github.com/Silverpine-Modding/Silverpine-Saelac-AdaptiveLLMContext/releases/latest).
Created by Saelac and ChatGPT.

## Requirements

- Silverpine 1.7.3
- BepInEx 5
- [Modding Tools](https://github.com/Silverpine-Modding/Silverpine-Saelac-Modding-Tools/releases/latest) 1.9.3 or newer

Close Silverpine and extract the release ZIP into `BepInEx/plugins/`. You can
also place the standalone DLL in `BepInEx/plugins/AdaptiveLLMContext/`. Keep
only one copy of each plugin, leave the shared `ModdingTools.dll` in its own
folder, and preserve your existing configuration. Restart Silverpine.

## Configuration

Open **Adaptive LLM Context** from either the main-menu Modding Tools menu or
the inventory **Mods** tab. Choose a preset or type a limit, review the
calculated budget, then select **Apply**. The setting is stored in

```text
BepInEx/config/renegadex.silverpine.adaptivellmcontext.cfg
```

`MaximumContextTokens` defaults to `16384`, accepts `4096` through `32768`, and
rounds to the nearest 256 tokens. OpenRouter and remote endpoints use the new
limit for subsequent requests. Silverpine reserves local Kobold's cache during
startup. Changes made during or after local startup take effect on restart.
The settings window shows both the active limit and any pending limit.

## Derived budget

The plugin derives each budget from the selected maximum.

```text
response headroom = clamp(round256(max / 16), 512, 2048)
pruning trigger    = max - response headroom
summary batch      = clamp(round256(max / 4), 1536, 4096)
retention target   = max(2048, pruning trigger - summary batch)
advanced memories = max * 75 / 256 characters
```

The default 16K setting gives the following budget.

| Budget | Tokens/characters |
|---|---:|
| Maximum context | 16,384 tokens |
| Response headroom | 1,024 tokens |
| Pruning trigger | 15,360 tokens |
| Post-pruning prompt target | 11,264 tokens |
| Nominal summary batch | 4,096 tokens |
| Advanced-memory allowance | 4,800 characters |

The retention target covers the complete input prompt, including dialogue,
character information, instructions, and memories. Silverpine removes whole
messages, so the amount summarized depends on the size of the last message,
the next valid start of a conversation, and the minimum history the game
keeps. A full-history clear can summarize a larger batch. In API mode,
Silverpine estimates prompt tokens by dividing the character count by 4.3.
The provider's actual count can differ.

The base game allows up to 512 tokens per normal NPC reply. Response headroom
sets when pruning starts. NPC Response Multiplier can raise the reply limit
and adjust headroom and retention after the values shown in the preview.

## Behavior and compatibility

- All built-in local definitions, the API definition, debug Qwen, and loaded
  model definitions receive the selected effective maximum.
- Normal generation requests use the effective context. The demo server
  connectivity test keeps its own request settings.
- The local Kobold process starts with the selected context through the base
  game's existing `--contextsize` argument.
- The fixed 3,400-token post-pruning ceiling is replaced by the derived
  retention target.
- Silverpine still writes the summary and extracts knowledge. If a prompt,
  token count or summary fails before the summary is saved, the plugin
  restores the removed messages and scene markers when the remaining list
  still matches. It leaves concurrent edits alone and propagates the error.
  A later knowledge-extraction failure keeps the saved summary.
- Empty histories, scene markers alone and histories with no safe next
  player or system line can leave the prompt above target. The plugin keeps
  the remaining exchange in those cases.
- The plugin deliberately stops at 32K. Larger windows need broader prompt and
  hierarchical-memory changes and can impose very large local KV-cache costs.

## Lifetime behavior

Harmony patches and Modding Tools registrations are installed during plugin
`Awake` and intentionally remain installed for process lifetime. Silverpine
destroys the initial BepInEx plugin host during its bootstrap transition, so
the plugin does not unpatch Harmony or unregister static callbacks from that
host's `OnDestroy`. Temporary settings windows derive from `ModToolBehaviour`
and release their individual sessions normally when closed, disabled, or
destroyed.

## Memory and performance

The plugin copies dialogue and action lists directly for each prompt. It
skips memory combinations whose text alone exceeds the character allowance.
Silverpine still groups the remaining memories by time and checks the final
length. During pruning, token counts run only at positions where the retained
dialogue can start. Summary transcripts use a text buffer to avoid repeatedly
copying the entire conversation.

Increasing local context can increase VRAM or system RAM use and prompt
processing time. GPU offload and backend settings determine where the extra
cache is stored. Silverpine enables sliding-window attention for its built-in
Gemma models, so total memory does not scale directly with the context setting.
Choose a lower maximum if the model no longer fits comfortably. API inference
keeps model memory on the provider, but longer prompts may increase cost and
latency. Remote servers must be configured to accept the selected context.

## Building

With the repository at `<Silverpine>/Plugin Development/AdaptiveLLMContext`,
build from that directory with

```powershell
dotnet build AdaptiveLLMContext.csproj -c Release
```

The release DLL is written to `bin/Release/AdaptiveLLMContext.dll`.
For a checkout elsewhere, supply the game installation directory with

```powershell
dotnet build AdaptiveLLMContext.csproj -c Release -p:GameDir="C:\Games\Silverpine"
```

Game, Unity, BepInEx, and Modding Tools assemblies are local build references.

## Offline verification

Run `.\Verify.ps1` on Windows with the .NET 9 SDK and .NET Framework 4.8
reference assemblies available. For another checkout, pass `-GameDir` with the
Silverpine installation path. The script builds the plugin and runs the
checks under the game's Mono runtime. It uses temporary configuration files
and simulated model responses. It checks the installed NPC Response Multiplier
and Local LLM Endpoint integrations when present.

The checks compare dialogue snapshots, pruning decisions, transcripts and
memory text with Silverpine's behavior and exercise failures across async
requests. Timings cover individual operations on synthetic data. Live
generation speed, roleplay quality, GPU memory use and the on-screen layout
require an in-game session.
