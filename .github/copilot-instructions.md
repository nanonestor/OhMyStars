# Copilot notes — Oh My Stars (KSA mod)

Last updated: 2026-12-04. Older session details live in
[docs/session-handoff-2026-10-20.md](../docs/session-handoff-2026-10-20.md) (historical; this file supersedes it).

## What this is

"Oh My Stars" is a C# mod for Kitten Space Agency (KSA) that replaces/augments the
star background: Stellarium sky cultures, constellation lines/boundaries, an RA/Dec
grid, star search and selection, a curated multiple-star-system catalog (OMS catalog),
deep sky objects, and a Hubble-style telescope part with its own viewport.

- Mod source: `src/` (project `src/OhMyStars.csproj`, mod version in `packaging/mod.toml`, currently 1.7.0).
- Catalog pipeline: `catalogs/` (generated `oms_catalog.csv`) built by `tools/CatalogBuilder`, tested by `tools/MultiTests`.
- Telescope part assets: `parts/hubble/` (Python mesh/texture generators + `tools/PartBundler`).
- Decompiled game reference: `decompiled/` — KSA `2026.10.19.5638` (see `decompiled/VERSION.txt`);
  refresh with `tools/Refresh-Decompiled.ps1` after game updates.

## The /ksa-modding skill

The user has a user-scoped Copilot skill, invoked as `/ksa-modding`, with extensive KSA +
StarMap modding how-tos (Harmony patching, ImGui, rendering, assets, parts, persistence, etc.)
and analyses of community mods. Use it when researching game modding questions. CAVEAT: the
skill was built against an earlier game version than the currently installed one, so some API
names/behaviors it describes may be stale — when the skill and `decompiled/` disagree, trust
the `decompiled/` sources for the installed game version.

## Build / test commands (Windows, PowerShell, .NET 10)

```powershell
dotnet build .\src\OhMyStars.csproj --no-restore              # builds AND deploys to the game mods folder
dotnet build .\src\OhMyStars.csproj --no-restore -t:Compile   # compile-only, no deployment (use when game is running)
.\catalogs\Generate.ps1                                        # regenerate oms_catalog.csv (source root D:\ksa\stars\catalogs)
dotnet run --project .\tools\CatalogBuilder\CatalogBuilder.csproj -- --self-test
dotnet run --project .\tools\MultiTests\MultiTests.csproj -- .\catalogs\oms_catalog.csv
```

- Deployment target: `C:\Users\Kerry\Documents\My Games\Kitten Space Agency\mods\OhMyStars`.
- A running game locks the mod DLL — never kill the game; fall back to the `Compile` target
  and report deployment pending. Deploy builds overwrite the installed `settings.ini`.
- OMS IDs are the canonical shared star identity throughout the mod; many legacy variable/API
  names say "hip" but actually carry OMS IDs (rename to `omsId` as code is touched). Real HIP
  is only used at external sky-culture/game-body boundaries via `HipToOms`.
- The OMS identity registry has intentional gaps; never renumber/recycle IDs, and never
  auto-rebuild user-generated star binaries (`CuratedBinaryVersion` is pinned).

## Current state (2026-11-30)

### Session 2026-12-04 — stabilizer power
- Stabilize adds 0.5 kW to the telescope's existing consumer, including while
  the telescope is inactive. It does not stop when power runs out. The
  consumer's simulation update is patched without changing the telescope's
  switch; its saved state remains the telescope switch, not the stabilizer.
- The installed KSA assembly is now `2026.11.25.5949`; `decompiled/` still
  contains `2026.10.19.5638`. The power update patch was checked against the
  installed assembly, which has newer power-switch code.

Last commit is v1.7.0 (`ee2aaa3`): deep sky objects, telescope part + mod window tab +
telescope viewport, UI tweaks, multi-star component reclassifications.

The working tree has UNCOMMITTED manual changes by the user in 8 files under `src/`.
**These are intentional, should be KEPT, and are the basis for further work.** The tree
compiles clean (0 warnings / 0 errors, verified 2026-11-30) and `oms_catalog.csv` already
contains the `rv`/`vx`/`vy`/`vz` columns the new code requires. Summary:

### UI plumbing
- `OhMyStarsWindow.cs`: `DrawTopBarToggle` renamed to `DrawCustomButton` (it's a
  general-purpose toggle-styled button now); all callers updated (`DeepSkyView.cs`, etc.).

### Multi-star relative motion now 3D-velocity based
- `MultipleStarCatalog.cs`: `RelativeProperMotionMagnitude` now computes |Δv| from the
  AT-HYG 4.0 Cartesian velocity components `vx`/`vy`/`vz` (km/s) of companion vs primary.
  Fallback when any component is missing: each star's own tangential velocity
  (4.74047 × pm[arcsec/yr] × dist[pc], pm stored as mas/yr) differenced per axis, plus the
  radial `rv` term when both stars have it. Result is km/s on both paths.
  The old 2D `RelativeProperMotion` (pmra/pmdec) method was removed.
  Catalog loading now REQUIRES `rv`, `vx`, `vy`, `vz` columns and parses them as numerics.
  - UNITS (confirmed via https://codeberg.org/astronexus/athyg): AT-HYG stores `vx`/`vy`/`vz`
    in km/s — unlike the legacy HYG catalog, which used parsecs/year. `pmra`/`pmdec` are
    mas/yr, `dist` is parsecs, `rv` is km/s. The catalog docs were corrected accordingly
    on 2026-11-30.
- `MultipleStarView.cs`: component table gained a "vx / vy / vz (km/s)" column (shows "U" for
  unknowns); the relative-motion column is labeled "rel Vel (km/s)".

### Star naming fallbacks
- `StarDesignations.cs`: `BackgroundName` fallback chain extended with AT-HYG (`hyg`) and
  Tycho (`tyc`) after HD, and the final fallback is now `"OMS {id}"` instead of empty —
  background names are never blank anymore.

### Viewport-aware star picking
- `SkyCulturesRenderer.cs`: clarifying hip→omsId renames, plus new
  `TryPickStarFaster(camera, center, radius, mouse, maxPixels, IGameViewport viewport, out omsId, canPick)`
  which projects stars with `viewport.GetCamera().EgoToScreen(...)` so picking works inside a
  secondary viewport (the telescope). Despite the name it still does one linear pass to build
  the candidate set — a real spatial index is future work.

### Telescope view features (WIP)
- `TelescopeView.cs`:
  - `ZoomLevels` entries gained a `zoomMultiple` field.
  - New "Image orientation" combo (`TelescopeType`: no flip / straight-through / star diagonal
    vertical / horizontal). The actual flip application in `DrawBoostedStars` is still
    commented out — not yet working.
  - New "Crosshair" toggle (uses `DrawCustomButton`). When on, draws a center crosshair
    (25% of viewport), identifies the star nearest the viewport center via
    `TryPickStarFaster`, updates the shared `OhMyStarsWindow.SelectedOmsId` selection and
    draws the star's name next to the crosshair.
  - KNOWN BUG (user comment): the mouse/center coordinates come back as the viewport's
    top-left corner instead of its center — needs fixing. `radius` is also hardcoded to 6.
  - Telescope tab now shows the selected star's `DescribeStar`/`BackgroundName` text.
  - Viewport: resizing allowed, default size 560→800 px; star glow radius 2.4→2.0.

### Packaging
- `OhMyStars.csproj`: hubble `*.png` texture `ModContent` is commented out — deliberately
  disabled pending a custom altered texture.

### Session 2026-11-30 (Copilot, user-directed) — window/picker rework
- Telescope electrical readout removed from the window top bar; it now renders inside the
  Telescope tab above the Activate/Deactivate button (`TelescopeView.DrawElectricalReadout`).
  The old duplicate mid-tab "Electrical storage/Consumption" block was removed.
- Top bar row 1 is now: Settings tab button first, then Star Pointer, Disable Mouse Clicking.
  Row 2: Stars / Multi / Deep Sky / Telescope tab buttons.
- Mouse picking consolidated: ONE picker session owned by `OhMyStarsWindow` (owner "OhMyStars",
  `KeepMousePicker()` called once per frame from `Draw`). The visible tab decides the pick kind
  (Star / MultiRing / DeepSky); per-view keeper methods and owners ("StarsMouse", "MultiPrimary",
  "DeepSky") were removed. Views expose `MultipleStarView.PickPrimary` / `DeepSkyView.PickObject`
  + `SetSelectedFromPick`. Selection is held centrally: `SelectedOmsId` (star) and DeepSkyView's
  selected entry; the Multi tab derives its system from the selected star (a selected companion
  resolves to its recorded `primary_oms_id`).
- New persisted setting `SelectionMarkerArrow` ("Selection Highlight: Simple / Draw Arrow"
  button in Main Toggles, default Simple). The shared background marker
  (`SkyCulturesRenderer.DrawSelectionMarker`, driven by `OhMyStarsWindow.TryGetSelectionMarker`)
  follows the visible tab: Stars marks the selected star, Multi marks the selected system
  primary. Simple = white name text (plus the yellow highlight ring for Multi); Draw Arrow =
  the green ring + arrow + name indicator (`StarPicker.DrawIndicator`, shared).
- `StarPicker` continuous mode no longer draws its own indicator after a click — the selection
  marker handles display; the indicator remains for confirm-mode picking (Stars Editor lines).
- Telescope crosshair rework: the crosshair continuously picks whatever the window's *content
  tab* picks — stars (Stars, or Multi with rings off), multi-system rings, or deep-sky
  objects/outlines (`TelescopeView.DrawCrosshairPick`, running after the overlay pass so ring
  targets are in viewport coordinates). The Telescope tab remembers the last content tab
  (`_lastContentTab` / `OhMyStarsWindow.ContentDisplay`) and keeps that tab's background
  overlays, selection sync (`MultipleStarView.SyncSelection`) and mouse picking alive. The
  Telescope tab shows a live name readout of the content tab's selected object
  (`DrawSelectedObjectReadout`); the redundant name text next to the crosshair was removed.
  `TelescopeView.CrosshairPicking` keeps deep-sky target collection running even with mouse
  clicking disabled.
- Deliberate behavior changes: Multi's selected-system highlight now shows even with primary
  rings off; the Stars white name label now also appears for Constellation-mode selections
  (the old dropdown-label suppression was removed with `_dropdownLabelHip`).

### Session 2026-11-30 (later) — velocity-based reclassification + table cleanup
- Multi component table: primary's "rel Vel" cell is blank (it's the comparison baseline);
  the vx/vy/vz display column was removed, leaving "rel Vel (km/s)".
- Catalog classification clean slate: `definitively-correct-systems.csv` and
  `user-component-reviews.csv` reset to header-only; the 1,236 review desired types were
  preserved in NEW `catalogs/velocity-fallback-reviews.csv` (builder input — must be committed).
- New builder classification (CatalogBuilder `Role`, mirrored in Validation.cs): relative space
  velocity vs primary (3D vx/vy/vz km/s; fallback per-star tangential + rv, matching the mod's
  rel Vel): <10 km/s → C; 10–20 km/s → Q within 10″ rho (measured, else coordinate separation;
  unknown rho → Q), V outside; ≥20 km/s → V. ORB6 orbit promotes Q/V→C regardless of velocity.
  Unknown velocity → preserved fallback review types, then the old WDS-flag/extreme-motion rules.
  Curated famous-system role lists (IsCuratedPhysical/VisualCompanion) and user reviews still
  outrank velocity (user's explicit choice).
- Catalog regenerated: 8,226 rows reclassified in place (no rows added/lost);
  roles now S 289,929 / P 36,995 / C 40,035 / Q 1,988 / V 9,483 / U 265;
  1,034 fallback review types applied; ORB6 promoted 81 Q + 120 V → C.
  Builder self-tests + full independent validation green. MultiTests green except the KNOWN
  pre-existing Albireo B (OMS 267899 standalone S row) identity failure — an open
  identity/matching investigation; do not change catalog or assertion to hide it.
- Classification sections rewritten in catalogs/README.md and oms_catalog_readme.md.
- Dev review tools are now opt-in: the in-game review UI (Multi component type dropdowns,
  notes entry, definitive-system approvals) is gated by `#if OMS_DEV_REVIEWS` (was `#if DEBUG`)
  in MultipleStarView.cs / MultipleStarCatalog.cs / OmsCatalog.cs. Regular `dotnet build`
  ships WITHOUT it; flip `<DevReviewTools>true</DevReviewTools>` in src/OhMyStars.csproj
  (or the untracked OhMyStars.csproj.user.props) to include it. MultiTests always defines
  the constant so review persistence stays tested.
- "Asterism" renamed to "Constellation" throughout code, UI text and settings keys
  (showConstellations / showConstellationNames / constellationLineOpacity / constellationLineColor,
  keys ShowConstellations / ShowConstellationNames / ConstellationLine*). LoadSettings still
  reads the old Asterism* keys as fallback for pre-rename settings.ini files.
- Selection highlight default is now Draw Arrow (`Defaults.SelectionMarkerArrow = true`,
  shipped settings.ini `SelectionMarkerArrow=True`); persisted as before.
- Telescope tab gained a "Viewport size" dropdown (0.5x–2x of the 800 px base edge,
  `TelescopeView.ViewportSizeMultipliers`); the stored multiplier applies at viewport claim
  and live-resizes an already-open viewport. Resizing works by resizing the ImGui window
  itself (`ApplyViewportSize` / `SetWindowSize`) because the game derives the render target
  from the window's content region (GameViewport.SettleContentSize).
- While the Telescope tab is open, muted text after the tab button shows the mirrored content
  mode ("< Star Mode" / "< Multi Mode" / "< Deep Sky Mode").
- Multi filters gained opt-in identifier checkboxes above "Exclude WDS-only entries":
  "Show Burnham" (BDS/BU) and "Show F. Struve / O. Struve" (STF/STT), with tooltips; either
  checked restricts background rings to matching systems, both = union
  (`MultipleStarView.MatchesIdentifierFilters`, persisted MultipleShowBurnham/MultipleShowStruve).
- Telescope tab readout: large display-id heading (1.9x) then Bayer (1.5x) then constellation
  full name (1.5x, shared `StarDesignations.ConstellationFullName`) then the full identifier
  list (shared `DrawCatalogIdentifierList`); Deep Sky mode shows label + constellation +
  type/identifiers/magnitude (`DeepSkyView.DrawTelescopeReadout`).
- Star orientation (verified in game): Orient to Star holds the vehicle on a star via the
  `Custom` track. ONE `Vehicle.PrepareWorker` prefix (`StarOrientationObserver`) calls `OhMyStarsWindow.TickStarOrientation`,
  the only place the flight computer is written (UI-thread writes are erased by the worker copy-back).
  The UI (`ToggleOrientToStar`) only records intent in `_orientedVehicles` / `_pendingDisengage`.
  On first tick the pre-hold state is snapshotted (`_previousAttitudeModes`, including CustomAttitudeTarget).
  Each tick reads back the fields the mod last wrote (`_appliedStates`: AttitudeMode/Frame/TrackTarget,
  CustomAttitudeTarget). A mismatch means the player or game changed attitude control: the hold is released
  without writes, except that a game RATE press (track None, CustomAttitudeTarget still our value) gets the
  snapshot's CustomAttitudeTarget back, since the game reads that field as the body rate.
  Known consequence to verify: kitten MMU writes CustomAttitudeTarget each step, so MMU use releases the hold.
- Track Stars (mod-owned RATE-ECL hold) was removed. It did not fix the drift: the game's own RATE ECL hold
  drifts with the mod loaded, while it holds with the mod disabled. The RCS explanation was refuted (RCS was
  already on). The cause is still unknown and needs an A/B test in game with the mod enabled but nothing engaged.
- Limitation: the game has no pluggable flight-computer mode API; a "custom mode" is a mod claim on existing fields.

## Catalog cautions (still current)

- Catalog data are provisional; famous-star fixes (Sirius, Epsilon Lyrae, Almach, Izar — see
  `catalogs/oms-notes.txt`) are deliberate scoped identity corrections, not general rewrites.
  Avoid broad matching-radius increases or treating all WDS associations as physical.
- Never snap recorded WDS observations onto fitted ORB6 orbits merely for visual agreement.
- Known pre-existing test issue: real-catalog MultiTests has an old assertion expecting
  Albireo B / OMS267899 inside Albireo's system (currently an S row) — investigate
  identity/matching separately; don't change catalog or assertion to hide it.
