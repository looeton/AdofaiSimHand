# AdofaiSimHand

An in-game Unity Mod Manager (UMM) C# mod for *A Dance of Fire and Ice* (ADOFAI) that reads the currently loaded chart and plans/simulates authentic **16-key (16K) human fingering** (modeled after Jipper / Jate_Valery style rolling and tabub splitting) for chart learning and demonstration.

## Project Structure

- `src/AdofaiSimHand.Core` (`netstandard2.0`) — Unity-free core engine:
  - Chart tile expansion (`TileToActionExpander`) supporting normal tiles, midspins, holds (`Normal` / `CanHitEnd` / `NoHoldNeeded`), multi-taps, and FreeRoam detection
  - Anatomical 16K layout model & presets (`Key16Presets`, `JipperConfigImporter`)
  - Human 16K planner (`Human16KPlanner`) with pattern detection, beat-accent splitting, adaptive tiering (`2K/4K/8K/16K`), actuator/key cooldown feasibility checking, and `LockOriginal1x` / `ReplanAtCurrentSpeed` speed projection
  - Deterministic cursor-driven playback scheduler (`PlaybackSchedulerCore`) & live real-player coach matcher (`LiveCoachMatcher`)
  - Plan exporter (`PlanExporter` — Markdown / CSV / JSON)
- `src/AdofaiSimHand.Mod` (`net481`) — ADOFAI / UMM runtime integration:
  - Live chart & key-limiter reader (`LiveChartExtractor`, compatible with vanilla KeyLimiter, JipperResourcePack 1.6, and AdofaiTweaks 2.9+)
  - Input drivers: `SafeInternalDriver` (in-process async `SkyHookEvent` / sync `RDInput`) and `SafeMappedSendInputDriver` (foreground-gated Win32 `SendInput` with automatic safe key remapping)
  - Standalone 2×8 uGUI teaching keyboard HUD (`TeachingHudOverlay`) & JRP / Standalone KeyViewer bridges
  - Tabbed UMM settings GUI (`ModSettingsGui`)
- `tests/AdofaiSimHand.Tests` (`net10.0`) — xUnit test suite covering anatomy, constraints, scheduler, coach matcher, speed projection, and cache invariants.
- `tools/Locate-AdofaiRefs.ps1` — Locates local ADOFAI managed references, writes `Directory.Build.user.props`, and optionally deploys the built bundle to `Mods/AdofaiSimHand`.

## Build & Test

1. Run unit tests (no game install required):
   ```powershell
   dotnet test tests\AdofaiSimHand.Tests\AdofaiSimHand.Tests.csproj -c Release
   ```
2. Configure local ADOFAI managed assembly path (or copy `Directory.Build.user.props.example` to `Directory.Build.user.props`):
   ```powershell
   pwsh -File tools\Locate-AdofaiRefs.ps1
   ```
3. Build the Mod and deploy to your ADOFAI `Mods/AdofaiSimHand` directory:
   ```powershell
   dotnet build src\AdofaiSimHand.Mod\AdofaiSimHand.Mod.csproj -c Release
   pwsh -File tools\Locate-AdofaiRefs.ps1 -Deploy
   ```

## Usage In-Game

- Open the UMM menu (`Ctrl+F10`) → **AdofaiSimHand**:
  - **纯指法提示跟打 (Coach)** — Zero simulated input; shows upcoming 16K cues and measures your real keystrokes.
  - **安全内注入演示 (SafeInternal)** — Injects timestamped inputs directly inside ADOFAI (Alt-Tab safe, sub-frame async precision) and bridges to the built-in HUD & JipperResourcePack KeyViewer.
  - **真实系统 SendInput** — Sends real Win32 scan-code keystrokes while ADOFAI is focused (auto-remaps lock/modifier keys, stops immediately on focus loss; emergency stop: `F11`).
