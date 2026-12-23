# FocusRgb.Core

Portable .NET 10 application logic. Configuration, pure profile selection, atomic local
selection commands, and provider-neutral output coordination are implemented. The project has no platform
or provider dependencies. Device access stays behind the output gateway.

```text
Configuration/
  SettingsDocument.cs       typed settings and separate native snapshot; unknown-field storage
  SettingsValidator.cs      structural checks, ID uniqueness, references, fallback cycles
  SettingsJson.cs           in-memory load/serialize, seed loading, empty native snapshot
  ConfigurationError.cs     path-specific errors and load result
  default-settings.json     editable acceptance mappings, embedded as seed data
Commands/
  ApplicationStateService.cs shared UI and MCP command serialization
  PreviewSession.cs          temporary profile output and cancellation
  SnapshotProjection.cs      document copies and runtime status projection
  SelectionCommandService.cs persisted select-profile, set-mode, save, and local status
Coordination/
  BindingResolver.cs         resource lookup and device scope comparison
  NativeRendering.cs         native scene selection, clock and offline frames
  OutputCoordinator.cs       desired/applied/fallback state, ownership, and recovery consent
Selection/
  SelectionModels.cs        observation, mode, decision, and reason types
  SelectionEngine.cs        manual/automatic arbitration and focus debounce
Persistence/
  PersistenceModels.cs      startup snapshot, recovery notice, and result types
  ISelectionStateStore.cs   narrow write boundary used by shared selection commands
  LocalStateStore.cs        validated load/save and startup recovery
  StateFiles.cs             atomic writes, retries, backup and recovery files
```

## Loading settings

Call `SettingsJson.Load(json)` and check `IsSuccess`. Invalid input returns `Errors` with
JSON paths and no settings object. `LoadDefaults()` loads the seed resource through that same
validation path. `SettingsValidator.Validate(document)` also validates programmatically edited
settings. Serialization preserves unknown fields on each modeled object and opaque provider
IDs; it does not validate or write a file. Call validation before accepting/saving edits.
The `default` profile ID is protected: validation requires it and requires
`selection.defaultProfile` to keep referencing it. Seeded unmatched selection is always
`default-profile`.

Missing fields stay distinguishable from valid zero/false values. Settings schema versions 1
and 2 migrate to version 3 with application preferences and disabled-by-default plugin
enablement. Unsupported newer versions are preserved and reported rather than overwritten.
Application authority and reserved game/device scope shapes can validate, but this does not
claim runtime support.

`NativeSetupJson.CreateDefault()` returns an independent empty app-default snapshot, and
`LocalStateStore` keeps this fallback snapshot separate from the layout catalog. Runtime intent
is stored in `state.json`.

## Offline rendering

Fresh installs use `built-in` on the empty `starter` layout. Assign LEDs to see output.
Default and Programming use Aurora, Movie uses Screen Ambience and Music uses Rainbow.
Existing v1 through v8 files without `application.lightingSource` still load as `external`.
External profiles without a binding follow their fallback list. Choosing `built-in` keeps
provider bindings intact. Each profile can store `builtIn.effectId` and `builtIn.layoutId`.
Omitting `builtIn` selects `warm-white` and `starter`. A missing target layout clears the sink.

For `builtIn.effectId` set to `screen-ambience`, omit `builtIn.screenAmbience` to follow the primary
monitor or save a specific Windows display interface ID in `builtIn.screenAmbience.monitorId`.
The choice stays with the profile when changing effects. Only active output with drivers captures
the desktop. Missing monitors and failed captures produce black until capture succeeds again.
The picker retains an unavailable ID. The Layout preview uses synthetic presets.

Each placed, included LED samples the mean RGB of its canvas grid cell on the selected screen.
Normalized X and Y span the full width and height independently, with the origin at top left.
Transformed positions clamp to the nearest edge cell, including coordinates equal to 1.
Excluded and direct-only strips receive no Screen Ambience samples.

`native-layouts.json` v1 and `native-layouts.last-known-good.json` store the layouts. The selected
layout assigns its non-excluded strips to the profile. A target key consists of device, zone and
LED IDs. Array order defines physical indices. With a placement, the renderer samples local LED
positions (defaulting to a unit horizontal line), scales each axis, rotates about the local origin
in degrees and translates to normalized canvas coordinates. Without placement, a strip samples
its own normalized length. Reversal changes sampling order while keeping target IDs and indices.

Set `FOCUSRGB_FRAME_DIRECTORY` to an isolated run folder when running the headless tests to
export PNGs of the in-memory frames in physical LED order.

## Selecting a profile

Construct `SelectionEngine` with validated settings, then pass `SelectionMode`, the retained
manual profile ID, an `ApplicationObservation`, and its timestamp to `Select`. Automatic mode
uses case-insensitive executable matching and saved rule order; the first eligible rule wins.
Focus-only rules wait for `application.switchingSpeed` (Fast 300 ms, Normal 750 ms, Smooth 2000 ms);
schema v6 migrates existing settings to Normal. Schema v7 adds default-off `application.debuggingMode`;
schema v8 adds `application.notification` (size, opaque background preset and duration) while preserving
the independent debugging/logging choices in v7.
older settings with diagnostic logging enabled migrate with Debugging mode enabled. Recovery through
`settings.last-known-good.json` applies the same migration. The legacy `selection.debounceMs` field is retained
for document compatibility; the application preset controls selection. Ignored foreground executables preserve the
previous stable focus. An unmapped window keeps the supplied current profile while its originating
matched executable is still running, without letting background rules preempt that task. It also
cancels an interrupted mapped-app debounce. When that executable exits or its catalog match is
removed, selection falls back to the first eligible while-running rule or protected Default.
The result reports
`manual`, `rule` (with its rule ID), `observation-pending`, or `unmatched-default`. On startup
and whenever manual mode returns to automatic, the engine clears old focus history and retains
the supplied current profile until a mapped application gains focus. While-running rules can still
win immediately on a mapped foreground; unmapped startup windows keep the saved profile. Settings
updates retain the last settled task/source while validating it against the updated rules/catalog.

The caller owns process observation and time. The selector does not read the OS or call an
integration or device. `LocalStateStore` persists its desired result independently of output.
Windows observations arrive in slice 12; slice 13 wires them to automatic selection and persistence.

## Persisting startup state

Construct `LocalStateStore` with the per-user data directory selected by the application, then
call `InitializeAsync`. It owns `settings.json`, its internal
`settings.last-known-good.json` recovery copy, `state.json`, and `native-setup.json` within that
directory. Missing files receive validated defaults; the first missing state starts in manual
Default. A valid restart restores the saved mode and desired profile before detection.

Writes serialize and flush a unique temporary file before atomically replacing the target. A
validation, serialization, or replacement failure leaves the prior target untouched. Malformed
documents are renamed with a timestamp before a replacement is seeded, and the returned startup
snapshot includes a `RecoveryNotice`. Unknown state profile references are archived and reset
to manual Default with `invalid-state-reset`. Only a numeric schema version above the supported
version is left in place and returned as an error; missing or malformed versions follow corrupt
document recovery. An invalid current settings file restores the validated last-known-good copy
before defaults are considered. JSON readers accept comments and trailing commas for hand-edited
files.

Use `SaveSettingsAsync`, `SaveStateAsync`, and `SaveNativeSetupAsync` only for their named
documents. Saving desired state requires no applied output. Provider edits, previews, and
fallback activation must never call `SaveNativeSetupAsync`; only an explicit user-applied
native setup owns that snapshot.

The store does not choose an OS data path, read processes, or call an integration or device.
The Windows app stores these files under `%LOCALAPPDATA%\FocusRGB`.

## Running local selection commands

Construct `SelectionCommandService` with an `ISelectionStateStore` and optional
`OutputCoordinator`. `SelectProfileAsync` and `SetModeAsync` save replacement intent before output,
so failed persistence never changes lighting. The coordinator resolves provider resources and
capabilities, prevents an unconfirmed second writer, walks validated fallbacks, and reports
native fallback as pending until native output exists. Recovered plugins remain blocked behind a
coalesced Accept/Decline notification; Accept reapplies current intent. The Avalonia UI uses this
service, and the future local MCP adapter can call the same boundary without desktop controls.

## Adding a profile

1. Add a profile with a stable lowercase ID, display name, bindings, and fallback list to
   user settings (or `default-settings.json` for a deliberate first-run seed change).
2. Choose a plugin ID and rendering authority. Provider bindings need an effect reference;
   an unresolved resource ID is null with a display name. Omit/null layout to retain provider
   placements. An empty bindings array requires a valid `builtIn` selection. Otherwise supply one binding.
3. Add an optional rule targeting that profile with executable names, eligibility, priority,
   and enabled state. Array order is the saved priority tie order.
4. Validate the whole document. The protected `default` profile cannot be removed or replaced.
   Repeated profile/rule IDs, duplicate bindings within a profile, missing references, and
   fallback cycles are rejected with field paths.
5. Add an acceptance case in `tests/FocusRgb.Core.Tests/SettingsTests.cs` if new behavior is
   introduced. Do not add plugin-specific C# constants or resolve provider catalogs here.

Run from the repository root:

```powershell
dotnet build FocusRGB.slnx -c Release
dotnet test --solution FocusRGB.slnx -c Release
```
