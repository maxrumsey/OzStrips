# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

OzStrips is a **vatSys plugin** (Windows Forms, .NET Framework 4.8.1, x86) that provides electronic flight progress strips for VATSIM Australia tower/ground controllers. Strip and bay state is shared between controllers at the same aerodrome through a SignalR server (separate repo). User docs live in `docs/` (MkDocs Material, published to GitHub Pages from `master`); `docs/changelog.md` is the release changelog.

## Building

There are no tests and no separate lint step. StyleCop and Roslynator analyzers run on every build (configured in `Directory.Build.props` and `stylecop.json`), and warnings are not treated as errors.

- **vatSys must be installed.** `GUI.csproj` references `$(VatSysDir)\bin\vatSys.exe`. `VatSysDir` defaults to `C:\Program Files (x86)\vatSys`.
- **Build with Visual Studio's MSBuild, not `dotnet build`.** `dotnet build` fails on GUI's `.resx` files, which contain non-string resources (errors MSB3822/MSB3823). To find MSBuild from a shell:
  `"C:/Program Files (x86)/Microsoft Visual Studio/Installer/vswhere.exe" -latest -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe'`
  Then run `MSBuild.exe GUI/GUI.csproj -t:build -m -v:minimal`.
- **The GUI output path is the live vatSys profile plugin folder** (`%HOMEPATH%\Documents\vatSys Files\Profiles\Australia\Plugins\OzStrips\`), so a default build deploys straight into vatSys. Restart vatSys to load the new build, and close it first if the DLL is locked. To only check that the code compiles, pass `-p:OutDir=<some temp dir>`.
- CI build (`.github/workflows/dotnet.yml`), to mirror it or override paths:
  `msbuild /t:build /m /v:minimal /p:"VatSysDir=<vatsys dir>;OutDir=<out dir>" /p:TargetFrameworks=net481`
- Release: push a git tag, and CI zips the build output into a GitHub release.

## Versioning

Bump the version in **both** places:
- `GUI/OzStripsConfig.resx`, key `version`, which becomes `OzStripsConfig.version` and is the version the plugin reports.
- `Version.json`. The plugin fetches the copy on `master` from raw.githubusercontent.com to tell users an update is available.

`OzStripsConfig.resx` also holds `socketioaddr`, the server URL. Production is `https://ozstripsserver.maxrumsey.xyz/`. It is often switched to `http://localhost:5153/` for local server testing: do not commit the localhost value.

## Projects

- **GUI**: the plugin itself (namespace `MaxRumsey.OzStripsPlugin.GUI`). It is loaded by vatSys through MEF (`[Export(typeof(IPlugin))]` on `OzStrips` in `GUI/ozstrips.cs`).
- **GUI.Shared**: DTOs and shared logic (`StripDTO`, `BayDTO`, CDM types, `AssignmentRule`/`RuleCondition`, `StripKey`, ...). It multi-targets `net9.0` and `net481` because **the server also consumes it**. Changing a DTO here changes the wire contract with the server.
- **GUI.Connector**: the `IStripsWindow` interface, implemented by `MainForm`/`MainFormController`, so other plugins can query strip data without referencing GUI.

## Architecture

**Entry point (`ozstrips.cs`)**: implements vatSys `IPlugin`/`ILabelPlugin`. It hooks vatSys events (`OnFDRUpdate`, `OnRadarTrackUpdate`, network connect/disconnect, selected track changes), adds menu items, runs the version check, and opens `MainForm`. vatSys FDR updates enter the plugin here and go to `MainForm` → `StripRepository`.

**UI layer**: `MainForm` is a thin WinForms shell. Logic lives in `MainFormController`, which is its "ViewModel". The controller owns the `BayManager` and the `SocketConn`.

**Model**:
- `BayManager` is the hub for one open aerodrome. It owns `StripRepository` (all `Strip`s) and `BayRepository` (all `Bay`s), and tracks the picked strip, the active layout, and the current aerodrome.
- `Strip` (the largest class) wraps a vatSys `FDP2.FDR` plus OzStrips-specific state: bay, cock, CFL, remarks, CDM, PDC, and so on. It is identified by `StripKey`, which is callsign plus metadata. `StripController` handles strip-level operations.
- `Bay` holds an ordered list of strips, bars and queue dividers (`StripListItem`, `StripItemType`).

**Rendering**: strips and bays are drawn with **SkiaSharp**, not WinForms controls. `BayRenderController` owns an `SKControl` per bay and paints the `IRenderedStripItem`s (`StripView` for strips, `BarView` for bars). `CDMStatsRenderController` draws the CDM stats panel the same way. Strip cell layout and the click actions on each cell are data-driven by `GUI/Strip.xml` (`StripElement` with `Value`/`LeftClick`/`RightClick`), deserialized through `DTO/XML/*`.

**Networking (`SocketConn.cs`)**: a SignalR `HubConnection` to `{socketioaddr}ozstrips/hub/v2`.
- Inbound handlers are registered with `RegisterListener(name, ...)`. Each handler receives `MessageMetadata` and must marshal onto the UI thread with `InvokeOnGUI`.
- Outbound calls (`StripChange`, `BayChange`, `UplinkCDMAircraft`, `SendPDC`, and others) attach `GetMessageMetadata()`. Most are fire-and-forget.
- Sync only happens when `CanSendDTO` holds: connected, a real ATC login (or debug), synchronised, and not disposed.
- On subscribe, a fresh client receives a `StripCache` from the server. Established clients are asked to upload theirs through `UpdateCache`/`SendCDM`.

**Aerodrome configuration (`AerodromeManager` + `GUI/AerodromeSettings.xml`)**: default aerodromes, bay layouts (`LayoutDefinition`), auto-open positions, strip colours, SID rules, auto-assignment rules, and PDC format. A copy in the user's profile (`Plugins/AerodromeSettings.xml`) **replaces** the bundled file entirely. The two files are not merged. `scripts/generateautoopens.py` generates `<AutoOpen>` entries from a vatSys positions XML file.

**Other subsystems**:
- `AutoAssigner` moves strips into bays based on `AssignmentRule`s.
- `PDCWatcher` with `Controls/PDCControl` handles Pre-Departure Clearances.
- CDM (`CDMAircraftList`, CDM DTOs in Shared) handles departure slot management.
- `KeybindManager` handles keyboard shortcuts.
- `Telemetry` provides OpenTelemetry logging, metrics, and traces. Use `Telemetry.ActivitySource`/`LoggerFactory`/`Meter`, and log exceptions with `Util.LogError`.

## Conventions

- File-scoped namespaces, 4-space indentation, and XML doc comments on public members (`GenerateDocumentationFile` is on, and StyleCop enforces it).
- Nullable reference types are enabled.
- Modals derive from `BaseModal` and host a UserControl from `Controls/`, returning a result through `ModalReturnArgs`.
- Any UI mutation from a background or socket thread must go through `MMI.InvokeOnGUI` or `SocketConn.InvokeOnGUI`.
