using Brutal.ImGuiApi;
using Brutal.ImGuiApi.Extensions;
using Brutal.Logging;
using Brutal.Numerics;
using HarmonyLib;
using KSA;
using System.Globalization;
using ImGui = Brutal.ImGuiApi.ImGui;

namespace OhMyStars;

internal static class OhMyStarsWindow {
    private const string SettingsFileName = "settings.ini";

    internal enum WindowDisplay {
        Settings,
        Information,
        SpectrumLegend,
        Multi,
        MultiHelp,
        DeepSky,
        Telescope
    }

    // Keep Information's persisted enum value while displaying the tab as Stars.
    private enum StarSelectionMode {
        Constellation,
        Proper,
        Bayer,
        All,
        Catalog
    }

    private static class Defaults {
        public const bool ShowStarNames = false;
        public const bool FilterBySpectral = false;
        public const int SpectralTypeMask = 0xFF;
        public const float SpectralDistanceLightYears = 100f;
        public const bool ShowIAUConstellations = false;
        public const bool ShowConstellations = true;
        public const bool ShowConstellationNames = true;
        public const bool ShowNavballMarker = false;
        public const bool ShowNavballMarkerLabel = true;
        public const bool ShowRaDecGrid = false;
        // Draw Arrow is the default selection highlight style.
        public const bool SelectionMarkerArrow = true;
        public const int DecSpacingDegrees = 10;
        public const bool ShowRaMinuteBands = false;
        public const float GridLineThickness = 1f;
        public const WindowDisplay Tab = WindowDisplay.Settings;
        public const float IAULineOpacity = 0.4f;
        public static readonly float3 IAULineColor = new float3(1f, 1f, 1f);
        public const float ConstellationLineOpacity = 0.4f;
        public static readonly float3 ConstellationLineColor = new float3(0f, 0f, 1f);
        public const float AlignmentRotationXDegrees = 0f;
        public const float AlignmentRotationYDegrees = 0f;
        public const float AlignmentRotationZDegrees = 0f;
        public const bool StarPointerDualLines = false;
        public static readonly float3 StarPointerColor = new float3(1f, 1f, 0f);
        public const bool StarPointerRainbow = false;
    }

    private static bool _showWindow = true;

    private static bool _skyCultureExpanded = false;
    private static bool _spectralFilterExpanded = false;
    private static bool _constellationsExpanded = false;
    private static bool _iauConstellationsExpanded = false;
    private static bool _raDecGridExpanded = false;
    private static bool _starPointerExpanded = false;
    private static bool _alignmentExpanded = false;
    private static WindowDisplay _display = WindowDisplay.Settings;
    private static WindowDisplay _spectrumLegendReturnTab = WindowDisplay.Information;
    private static StarSelectionMode _starSelectionMode = StarSelectionMode.All;
    private static string? _selectedConstellationId;

    // True while the Stars (Information) tab is the one being drawn this frame, mirroring
    // MultipleStarView.TabVisible / DeepSkyView.TabVisible for the shared selection marker.
    public static bool InformationTabVisible { get; private set; }

    // Text filters for the Proper/Bayer "Star" combo boxes - an empty filter shows every result.
    private static readonly ImInputString _properSearchBuffer = new ImInputString(256);
    private static readonly ImInputString _bayerSearchBuffer = new ImInputString(256);
    private static readonly ImInputString _catalogSearchBuffer = new(256);
    private static readonly ImInputString _constellationSearchBuffer = new(256);
    private static readonly ImInputString _constellationStarSearchBuffer = new(256);
    private static string _identifierColumn = "oms_id";
    private static string? _cachedIdentifierColumn;
    private static string? _cachedIdentifierQuery;
    private static (long Id, string Label)[] _catalogSearchResults = [];
    private static Task<(long Id, string Label)[]>? _catalogSearchTask;
    private static CancellationTokenSource? _catalogSearchCancellation;
    private static long _catalogSearchChangedAt;
    private static string? _catalogSearchError;
    private static bool _showStarIdentifiers;
    private static float _identifierLabelWidth;
    private static float _identifierFontSize;
    private static ImFontPtr _identifierFont;
    public static long? SelectedOmsId { get; private set; }
    private static int _selectedStarHip {
        get => checked((int)(SelectedOmsId ?? 0));
        set => SelectedOmsId = value > 0 ? value : null;
    }
    private static bool _disableMouseClicking;
    public static bool MousePointerEnabled => !_disableMouseClicking;
    private const string MousePickerOwner = "OhMyStars";
    internal static bool IsWindowPickerActive => StarPicker.IsActiveFor(MousePickerOwner);
    // Draw Arrow marker style for the background selection highlight; false = Simple (name text).
    public static bool SelectionMarkerArrow;

    // The last content tab (Stars / Multi / Deep Sky) that was open. The Telescope tab keeps this
    // tab's background overlays, mouse picking, selection and crosshair picking alive.
    private static WindowDisplay _lastContentTab = WindowDisplay.Information;

    // The content tab whose picking and selection currently apply: the open tab when it is one of
    // the three content tabs, otherwise the last one that was open.
    internal static WindowDisplay ContentDisplay =>
        _display is WindowDisplay.Information or WindowDisplay.Multi or WindowDisplay.DeepSky
            ? _display : _lastContentTab;
    // What a mouse click selects, decided by the visible tab (and the Multi rings toggle).
    private enum MousePickKind { None, Star, MultiRing, DeepSky }
    private static MousePickKind _activePickKind;
    public static void SetSelectedOmsStar(long id) {
        SelectedOmsId = id;
    }
    private static bool _showStarPointer;
    private static float2 _windowPosition;
    private static float2 _windowSize;

    // Per-vehicle Information tab selection: each vehicle remembers the constellation/star the user
    // last had selected while controlling it, so switching control restores that vehicle's selection
    // instead of leaving a stale one behind. Keyed by vehicle; vehicles with no entry fall back to
    // the global selection.
    private static readonly Dictionary<Vehicle, (string? ConstellationId, int StarHip)> _vehicleSelections = new();
    private static Vehicle? _lastSelectionVehicle;

    // Per-vehicle star orientation memory: each vehicle (regular vessel or kitten) independently
    // remembers whether the mod's star orientation mode is engaged on it and which star it tracks.
    // The game's own attitude modes are already per-vehicle state on each FlightComputer; this map
    // is the mod-side equivalent, so switching control neither transfers star orientation to another
    // vehicle nor loses the state a vehicle was left in.
    private static readonly Dictionary<Vehicle, int> _orientedVehicles = new();

    // The flight computer state the vehicle had when star orientation was first applied to it. Its
    // CustomAttitudeTarget is the player's rate command (rate hold reads that field as the body rate),
    // and the star hold overwrites it with euler angles, so restoring this snapshot on exit is what
    // keeps the game's own rate hold from spinning.
    private static readonly Dictionary<Vehicle, PreviousAttitudeMode> _previousAttitudeModes = new();

    // Vehicles whose star orientation is to be released on the next PrepareWorker tick. The UI only
    // records intent here; the flight computer is only written from the PrepareWorker prefix.
    private static readonly HashSet<Vehicle> _pendingDisengage = new();

    internal sealed record PreviousAttitudeMode {
        public required FlightComputerAttitudeMode AttitudeMode;
        public required VehicleReferenceFrame AttitudeFrame;
        public required FlightComputerAttitudeTrackTarget AttitudeTrackTarget;
        public required double3 CustomAttitudeTarget;
        public required VehicleReferenceFrame NavballFrame;
    }

    private static readonly float2 DefaultWindowSize = new float2(860f, 1000f);

    public static void OpenWindow() {
        _showWindow = true;
    }

    public static void ToggleWindow() {
        _showWindow = !_showWindow;
        if(!_showWindow)
            SuspendMousePicker();
    }

    private static void SuspendMousePicker() {
        DeepSkyView.FlushPendingSettings(force: true);
        if(StarPicker.IsActiveFor(MousePickerOwner))
            StarPicker.Cancel();
        _activePickKind = MousePickKind.None;
    }

    // The single mouse-picking session for the whole window. The content tab decides what a click
    // selects: a catalog star (Stars tab, or Multi with rings off), a multi-system ring, or a
    // deep-sky object. The Telescope tab keeps the last content tab's picking alive. Selection is
    // held centrally (SelectedOmsId / DeepSkyView's entry), and the session restarts whenever the
    // pick kind changes.
    private static void KeepMousePicker() {
        WindowDisplay content = _display switch {
            WindowDisplay.Information or WindowDisplay.Multi or WindowDisplay.DeepSky => _display,
            WindowDisplay.Telescope => _lastContentTab,
            _ => WindowDisplay.Settings, // no picking
        };
        MousePickKind kind = content switch {
            WindowDisplay.Information => MousePickKind.Star,
            WindowDisplay.Multi => MultipleStarView.ShowPrimaryRings ? MousePickKind.MultiRing : MousePickKind.Star,
            WindowDisplay.DeepSky => MousePickKind.DeepSky,
            _ => MousePickKind.None,
        };
        if(kind == MousePickKind.None || !MousePointerEnabled || StarsEditWindow.VanillaMode) {
            SuspendMousePicker();
            return;
        }
        // Another UI (the Stars Editor's sky-culture picker) owns picking; don't steal its session.
        if(StarPicker.Active && !IsWindowPickerActive)
            return;
        if(!IsWindowPickerActive || _activePickKind != kind) {
            switch(kind) {
                case MousePickKind.Star:
                    StarPicker.Start(MousePickerOwner, hip => SetSelectedOmsStar(hip),
                        id => OmsCatalog.Value.Stars.TryGetValue(id, out var entry) && !entry.IsSystemCompanion);
                    break;
                case MousePickKind.MultiRing:
                    StarPicker.StartCustom(MousePickerOwner, MultipleStarView.PickPrimary, SetSelectedOmsStar);
                    break;
                case MousePickKind.DeepSky:
                    StarPicker.StartCustom(MousePickerOwner, DeepSkyView.PickObject, DeepSkyView.SetSelectedFromPick);
                    break;
            }
            _activePickKind = kind;
        }
        StarPicker.KeepAlive(MousePickerOwner);
    }

    // Open/closed state last written to settings.ini; ImGui's imgui.ini only keeps position/size, not visibility.
    private static bool _savedShowWindow = true;
    private static bool _savedShowStarEditor = true;

    // Called every frame so toggles from the mod menu and the windows' close (X) buttons both get persisted.
    public static void PersistWindowOpenStates() {
        if(_showWindow != _savedShowWindow || StarsEditWindow.IsOpen != _savedShowStarEditor) {
            SaveSettings();
        }
    }

    public static void LoadSettings() {
        string? settingsPath = GetSettingsFilePath();
        if(string.IsNullOrWhiteSpace(settingsPath)) {
            return;
        }

        if(!File.Exists(settingsPath)) {
            SaveSettings();
            return;
        }

        Dictionary<string, string> values = ReadSettingsFile(settingsPath);
        DeepSkyView.Settings = DeepSkySettings.Read(values);

        _showWindow = ReadBool(values, "ShowWindow", true);
        StarsEditWindow.IsOpen = ReadBool(values, "ShowStarEditor", true);
        _savedShowWindow = _showWindow;
        _savedShowStarEditor = StarsEditWindow.IsOpen;
        MultipleStarView.ShowPrimaryRings = ReadBool(values, "ShowMultiplePrimaryRings", false);
        MultipleStarView.LimitRingsToCenter = ReadBool(values, "MultipleLimitRingsToCenter", false);
        float ringRadiusPercent = ReadFloat(values, "MultipleRingRadiusPercent", MultipleStarView.DefaultRingRadiusPercent);
        MultipleStarView.RingRadiusPercent = float.IsFinite(ringRadiusPercent)
            ? Math.Clamp(ringRadiusPercent, 0f, 50f) : MultipleStarView.DefaultRingRadiusPercent;
        MultipleStarView.ExcludeWdsOnly = ReadBool(values, "MultipleExcludeWdsOnly", false);
        MultipleStarView.ExcludeVisual = ReadBool(values, "MultipleExcludeVisual", false);
        MultipleStarView.ShowBurnham = ReadBool(values, "MultipleShowBurnham", false);
        MultipleStarView.ShowStruve = ReadBool(values, "MultipleShowStruve", false);
        float multipleMagnitudeCutoff = ReadFloat(values, "MultipleMagnitudeCutoff", (float)MultipleStarView.DefaultMagnitudeCutoff);
        MultipleStarView.MagnitudeCutoff = float.IsFinite(multipleMagnitudeCutoff)
            ? Math.Round(Math.Clamp(multipleMagnitudeCutoff, MultipleStarView.MinMagnitudeCutoff, MultipleStarView.MaxMagnitudeCutoff), 2)
            : MultipleStarView.DefaultMagnitudeCutoff;
        float componentMagnitudeCutoff = ReadFloat(values, "MultipleComponentMagnitudeCutoff", (float)MultipleStarView.DefaultComponentMagnitudeCutoff);
        MultipleStarView.ComponentMagnitudeCutoff = float.IsFinite(componentMagnitudeCutoff)
            ? Math.Round(Math.Clamp(componentMagnitudeCutoff, MultipleStarView.MinMagnitudeCutoff, MultipleStarView.MaxMagnitudeCutoff), 2)
            : MultipleStarView.DefaultComponentMagnitudeCutoff;

        StellariumRenderer.showStarNames = ReadBool(values, "ShowStarNames", Defaults.ShowStarNames);
        StellariumRenderer.filterBySpectral = ReadBool(values, "FilterBySpectral", Defaults.FilterBySpectral);
        StellariumRenderer.spectralTypeMask = ReadInt(values, "SpectralTypeMask", Defaults.SpectralTypeMask) & 0xFF;
        float spectralDistance = ReadFloat(values, "SpectralDistanceLightYears", Defaults.SpectralDistanceLightYears);
        StellariumRenderer.spectralDistanceLightYears = float.IsFinite(spectralDistance)
            ? Math.Clamp(spectralDistance, 0f, 1_000_000f)
            : Defaults.SpectralDistanceLightYears;
        StellariumRenderer.showIAUConstellations = ReadBool(values, "ShowIAUConstellations", Defaults.ShowIAUConstellations);
        StellariumRenderer.showConstellations = ReadBool(values, "ShowConstellations",
            ReadBool(values, "ShowAsterisms", Defaults.ShowConstellations));
        StellariumRenderer.showConstellationNames = ReadBool(values, "ShowConstellationNames",
            ReadBool(values, "ShowAsterismNames", Defaults.ShowConstellationNames));
        NavballMarkerRenderer.showNavballMarker = ReadBool(values, "ShowNavballMarker", Defaults.ShowNavballMarker);
        NavballMarkerRenderer.showMarkerLabel = ReadBool(values, "ShowNavballMarkerLabel", Defaults.ShowNavballMarkerLabel);
        StellariumRenderer.showRaDecGrid = ReadBool(values, "ShowRaDecGrid", Defaults.ShowRaDecGrid);
        SelectionMarkerArrow = ReadBool(values, "SelectionMarkerArrow", Defaults.SelectionMarkerArrow);
        int decSpacing = ReadInt(values, "DecSpacingDegrees", Defaults.DecSpacingDegrees);
        StellariumRenderer.decSpacingDegrees = decSpacing is 1 or 5 ? decSpacing : Defaults.DecSpacingDegrees;
        StellariumRenderer.showRaMinuteBands = ReadBool(values, "ShowRaMinuteBands", Defaults.ShowRaMinuteBands);
        StellariumRenderer.gridLineThickness = ReadFloat(values, "GridLineThickness", Defaults.GridLineThickness);

        _display = ReadTab(values, "Tab", Defaults.Tab);

        StellariumRenderer.iauLineOpacity = ReadFloat(values, "IAULineOpacity", Defaults.IAULineOpacity);
        StellariumRenderer.iauLineColor = new float3(
            ReadFloat(values, "IAULineColorR", Defaults.IAULineColor.X),
            ReadFloat(values, "IAULineColorG", Defaults.IAULineColor.Y),
            ReadFloat(values, "IAULineColorB", Defaults.IAULineColor.Z));

        // Settings written before the asterism -> constellation rename fall back to the old keys.
        StellariumRenderer.constellationLineOpacity = ReadFloat(values, "ConstellationLineOpacity",
            ReadFloat(values, "AsterismLineOpacity", Defaults.ConstellationLineOpacity));
        StellariumRenderer.constellationLineColor = new float3(
            ReadFloat(values, "ConstellationLineColorR", ReadFloat(values, "AsterismLineColorR", Defaults.ConstellationLineColor.X)),
            ReadFloat(values, "ConstellationLineColorG", ReadFloat(values, "AsterismLineColorG", Defaults.ConstellationLineColor.Y)),
            ReadFloat(values, "ConstellationLineColorB", ReadFloat(values, "AsterismLineColorB", Defaults.ConstellationLineColor.Z)));

        StellariumRenderer.alignmentRotationXDegrees = ReadFloat(values, "AlignmentRotationXDegrees", Defaults.AlignmentRotationXDegrees);
        StellariumRenderer.alignmentRotationYDegrees = ReadFloat(values, "AlignmentRotationYDegrees", Defaults.AlignmentRotationYDegrees);
        StellariumRenderer.alignmentRotationZDegrees = ReadFloat(values, "AlignmentRotationZDegrees", Defaults.AlignmentRotationZDegrees);

        StellariumRenderer.starPointerDualLines = ReadBool(values, "StarPointerDualLines", Defaults.StarPointerDualLines);
        StellariumRenderer.starPointerRainbow = ReadBool(values, "StarPointerRainbow", Defaults.StarPointerRainbow);
        StellariumRenderer.starPointerColor = new float3(
            ReadFloat(values, "StarPointerColorR", Defaults.StarPointerColor.X),
            ReadFloat(values, "StarPointerColorG", Defaults.StarPointerColor.Y),
            ReadFloat(values, "StarPointerColorB", Defaults.StarPointerColor.Z));
    }

    public static void SaveSettings() {
        string? settingsPath = GetSettingsFilePath();
        if(string.IsNullOrWhiteSpace(settingsPath)) {
            return;
        }

        string[] lines = new[] {
            "[Window]",
            $"ShowWindow={_showWindow.ToString(CultureInfo.InvariantCulture)}",
            $"ShowStarEditor={StarsEditWindow.IsOpen.ToString(CultureInfo.InvariantCulture)}",
            $"Tab={GetPersistableTab()}",
            $"ShowStarNames={StellariumRenderer.showStarNames.ToString(CultureInfo.InvariantCulture)}",
            $"ShowMultiplePrimaryRings={MultipleStarView.ShowPrimaryRings.ToString(CultureInfo.InvariantCulture)}",
            $"MultipleLimitRingsToCenter={MultipleStarView.LimitRingsToCenter.ToString(CultureInfo.InvariantCulture)}",
            $"MultipleRingRadiusPercent={MultipleStarView.RingRadiusPercent.ToString(CultureInfo.InvariantCulture)}",
            $"MultipleMagnitudeCutoff={MultipleStarView.MagnitudeCutoff.ToString(CultureInfo.InvariantCulture)}",
            $"MultipleComponentMagnitudeCutoff={MultipleStarView.ComponentMagnitudeCutoff.ToString(CultureInfo.InvariantCulture)}",
            $"MultipleExcludeWdsOnly={MultipleStarView.ExcludeWdsOnly.ToString(CultureInfo.InvariantCulture)}",
            $"MultipleExcludeVisual={MultipleStarView.ExcludeVisual.ToString(CultureInfo.InvariantCulture)}",
            $"MultipleShowBurnham={MultipleStarView.ShowBurnham.ToString(CultureInfo.InvariantCulture)}",
            $"MultipleShowStruve={MultipleStarView.ShowStruve.ToString(CultureInfo.InvariantCulture)}",
            $"FilterBySpectral={StellariumRenderer.filterBySpectral.ToString(CultureInfo.InvariantCulture)}",
            $"SpectralTypeMask={StellariumRenderer.spectralTypeMask.ToString(CultureInfo.InvariantCulture)}",
            $"SpectralDistanceLightYears={StellariumRenderer.spectralDistanceLightYears.ToString(CultureInfo.InvariantCulture)}",
            $"ShowIAUConstellations={StellariumRenderer.showIAUConstellations.ToString(CultureInfo.InvariantCulture)}",
            $"ShowConstellations={StellariumRenderer.showConstellations.ToString(CultureInfo.InvariantCulture)}",
            $"ShowConstellationNames={StellariumRenderer.showConstellationNames.ToString(CultureInfo.InvariantCulture)}",
            $"ShowNavballMarker={NavballMarkerRenderer.showNavballMarker.ToString(CultureInfo.InvariantCulture)}",
            $"ShowNavballMarkerLabel={NavballMarkerRenderer.showMarkerLabel.ToString(CultureInfo.InvariantCulture)}",
            $"ShowRaDecGrid={StellariumRenderer.showRaDecGrid.ToString(CultureInfo.InvariantCulture)}",
            $"SelectionMarkerArrow={SelectionMarkerArrow.ToString(CultureInfo.InvariantCulture)}",
            $"DecSpacingDegrees={StellariumRenderer.decSpacingDegrees.ToString(CultureInfo.InvariantCulture)}",
            $"ShowRaMinuteBands={StellariumRenderer.showRaMinuteBands.ToString(CultureInfo.InvariantCulture)}",
            $"GridLineThickness={StellariumRenderer.gridLineThickness.ToString(CultureInfo.InvariantCulture)}",
            $"IAULineOpacity={StellariumRenderer.iauLineOpacity.ToString(CultureInfo.InvariantCulture)}",
            $"IAULineColorR={StellariumRenderer.iauLineColor.X.ToString(CultureInfo.InvariantCulture)}",
            $"IAULineColorG={StellariumRenderer.iauLineColor.Y.ToString(CultureInfo.InvariantCulture)}",
            $"IAULineColorB={StellariumRenderer.iauLineColor.Z.ToString(CultureInfo.InvariantCulture)}",
            $"ConstellationLineOpacity={StellariumRenderer.constellationLineOpacity.ToString(CultureInfo.InvariantCulture)}",
            $"ConstellationLineColorR={StellariumRenderer.constellationLineColor.X.ToString(CultureInfo.InvariantCulture)}",
            $"ConstellationLineColorG={StellariumRenderer.constellationLineColor.Y.ToString(CultureInfo.InvariantCulture)}",
            $"ConstellationLineColorB={StellariumRenderer.constellationLineColor.Z.ToString(CultureInfo.InvariantCulture)}",
            $"AlignmentRotationXDegrees={StellariumRenderer.alignmentRotationXDegrees.ToString(CultureInfo.InvariantCulture)}",
            $"AlignmentRotationYDegrees={StellariumRenderer.alignmentRotationYDegrees.ToString(CultureInfo.InvariantCulture)}",
            $"AlignmentRotationZDegrees={StellariumRenderer.alignmentRotationZDegrees.ToString(CultureInfo.InvariantCulture)}",
            $"StarPointerDualLines={StellariumRenderer.starPointerDualLines.ToString(CultureInfo.InvariantCulture)}",
            $"StarPointerColorR={StellariumRenderer.starPointerColor.X.ToString(CultureInfo.InvariantCulture)}",
            $"StarPointerColorG={StellariumRenderer.starPointerColor.Y.ToString(CultureInfo.InvariantCulture)}",
            $"StarPointerColorB={StellariumRenderer.starPointerColor.Z.ToString(CultureInfo.InvariantCulture)}",
            $"StarPointerRainbow={StellariumRenderer.starPointerRainbow.ToString(CultureInfo.InvariantCulture)}",
        };

        File.WriteAllLines(settingsPath, lines.Concat(DeepSkyView.Settings.Serialize()));
        _savedShowWindow = _showWindow;
        _savedShowStarEditor = StarsEditWindow.IsOpen;
    }

    private static void ResetToDefaults() {
        DeepSkyView.Settings = new();
        MultipleStarView.ShowPrimaryRings = false;
        MultipleStarView.LimitRingsToCenter = false;
        MultipleStarView.RingRadiusPercent = MultipleStarView.DefaultRingRadiusPercent;
        MultipleStarView.MagnitudeCutoff = MultipleStarView.DefaultMagnitudeCutoff;
        MultipleStarView.ComponentMagnitudeCutoff = MultipleStarView.DefaultComponentMagnitudeCutoff;
        MultipleStarView.ExcludeWdsOnly = false;
        MultipleStarView.ExcludeVisual = false;
        MultipleStarView.ShowBurnham = false;
        MultipleStarView.ShowStruve = false;
        StellariumRenderer.showIAUConstellations = Defaults.ShowIAUConstellations;
        StellariumRenderer.filterBySpectral = Defaults.FilterBySpectral;
        StellariumRenderer.spectralTypeMask = Defaults.SpectralTypeMask;
        StellariumRenderer.spectralDistanceLightYears = Defaults.SpectralDistanceLightYears;
        StellariumRenderer.showConstellations = Defaults.ShowConstellations;
        StellariumRenderer.showConstellationNames = Defaults.ShowConstellationNames;
        NavballMarkerRenderer.showNavballMarker = Defaults.ShowNavballMarker;
        NavballMarkerRenderer.showMarkerLabel = Defaults.ShowNavballMarkerLabel;
        StellariumRenderer.showRaDecGrid = Defaults.ShowRaDecGrid;
        SelectionMarkerArrow = Defaults.SelectionMarkerArrow;
        StellariumRenderer.decSpacingDegrees = Defaults.DecSpacingDegrees;
        StellariumRenderer.showRaMinuteBands = Defaults.ShowRaMinuteBands;
        StellariumRenderer.gridLineThickness = Defaults.GridLineThickness;
        _display = Defaults.Tab;
        StellariumRenderer.iauLineOpacity = Defaults.IAULineOpacity;
        StellariumRenderer.iauLineColor = Defaults.IAULineColor;
        StellariumRenderer.constellationLineOpacity = Defaults.ConstellationLineOpacity;
        StellariumRenderer.constellationLineColor = Defaults.ConstellationLineColor;
        StellariumRenderer.alignmentRotationXDegrees = Defaults.AlignmentRotationXDegrees;
        StellariumRenderer.alignmentRotationYDegrees = Defaults.AlignmentRotationYDegrees;
        StellariumRenderer.alignmentRotationZDegrees = Defaults.AlignmentRotationZDegrees;
        StellariumRenderer.starPointerDualLines = Defaults.StarPointerDualLines;
        StellariumRenderer.starPointerColor = Defaults.StarPointerColor;
        StellariumRenderer.starPointerRainbow = Defaults.StarPointerRainbow;

        SaveSettings();
    }

    public static void Draw() {
        DeepSkyView.FlushPendingSettings();
        MultipleStarView.TabVisible = false;
        DeepSkyView.TabVisible = false;
        InformationTabVisible = false;
        if(!_showWindow) {
            SuspendMousePicker();
            return;
        }

        // ConsoleStyle.BeginWindow forces NoSavedSettings, so a plain ImGui window is used instead to stay
        // resizable/movable/scrollable and to persist position+size in imgui.ini; ConsoleStyle only supplies widget colors.
        ImGui.SetNextWindowSize(DefaultWindowSize, ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowBgAlpha(1f);
        bool expanded = ImGui.Begin("Oh My Stars", ref _showWindow, ImGuiWindowFlags.None);
        if(!expanded || !_showWindow) {
            SuspendMousePicker();
            ImGui.End();
            return;
        }

        _windowPosition = ImGui.GetWindowPos();
        _windowSize = ImGui.GetWindowSize();

        ConsoleStyle.PushWidgetStyle();

        // Top bar line 1: Settings tab button first, then utility toggles.
        DrawTabButton("Settings", WindowDisplay.Settings);
        ImGui.SameLine();
        if(DrawCustomButton("Star Pointer", _showStarPointer))
            _showStarPointer = !_showStarPointer;
        ImGui.SameLine();
        if(DrawCustomButton("Disable Mouse Clicking", _disableMouseClicking)) {
            _disableMouseClicking = !_disableMouseClicking;
            if(!MousePointerEnabled)
                SuspendMousePicker();
        }

        // Top bar line 2: tab buttons.
        DrawTabButton("Stars", WindowDisplay.Information);
        ImGui.SameLine();
        DrawTabButton("Multi", WindowDisplay.Multi);
        ImGui.SameLine();
        DrawTabButton("Deep Sky", WindowDisplay.DeepSky);
        if(TelescopeView.TelescopePresent) {
            ImGui.SameLine();
            DrawTabButton("Telescope", WindowDisplay.Telescope);
            // While the telescope tab is open, show which content mode it is mirroring.
            if(_display == WindowDisplay.Telescope) {
                ImGui.SameLine();
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(in ConsoleStyle.TextMuted, _lastContentTab switch {
                    WindowDisplay.Multi => "< Multi Mode",
                    WindowDisplay.DeepSky => "< Deep Sky Mode",
                    _ => "< Star Mode",
                });
            }
        }
        else if(_display == WindowDisplay.Telescope) {
            _display = WindowDisplay.Settings;
        }
        if(_display is WindowDisplay.Information or WindowDisplay.Multi or WindowDisplay.DeepSky)
            _lastContentTab = _display;
        KeepMousePicker();
        DrawThickSeparator();

        if(StarsEditWindow.VanillaMode) {
            ImGui.TextColored(in ConsoleStyle.Pending, "Vanilla mode: a non-OhMyStars star binary is loaded.");
            ImGui.TextColored(in ConsoleStyle.TextMuted, "OhMyStars features are disabled until only OhMyStars binaries are enabled in Stars Edit.");
            ImGui.Separator();
        }

        if(_display == WindowDisplay.MultiHelp) {
            MultipleStarView.DrawHelp();
            ConsoleStyle.PopWidgetStyle();
            ImGui.End();
            return;
        }
        if(_display == WindowDisplay.Multi) {
            MultipleStarView.TabVisible = true;
            MultipleStarView.Draw();
            ConsoleStyle.PopWidgetStyle();
            ImGui.End();
            return;
        }
        if(_display == WindowDisplay.DeepSky) {
            DeepSkyView.TabVisible = true;
            DeepSkyView.Draw();
            ConsoleStyle.PopWidgetStyle();
            ImGui.End();
            return;
        }
        if(_display == WindowDisplay.Telescope) {
            // Keep the last content tab's background overlays and selection alive behind the
            // telescope view, so its picking, highlights and names continue working.
            switch(_lastContentTab) {
                case WindowDisplay.Multi:
                    MultipleStarView.TabVisible = true;
                    MultipleStarView.SyncSelection();
                    break;
                case WindowDisplay.DeepSky:
                    DeepSkyView.TabVisible = true;
                    break;
                default:
                    InformationTabVisible = true;
                    break;
            }
            TelescopeView.Draw();
            ConsoleStyle.PopWidgetStyle();
            ImGui.End();
            return;
        }
        if(_display == WindowDisplay.Information) {
            InformationTabVisible = true;
            DrawInformation();
            ConsoleStyle.PopWidgetStyle();
            ImGui.End();
            return;
        }
        if(_display == WindowDisplay.SpectrumLegend) {
            DrawSpectrumLegend();
            ConsoleStyle.PopWidgetStyle();
            ImGui.End();
            return;
        }
        ImGui.NewLine();
        ImGui.Text("Main Toggles");
        bool showStarNamesTop = StellariumRenderer.showStarNames;
        // ConsoleWidgets.BeginRow("Show Star Names");
        // if(ConsoleWidgets.Checkbox("ShowStarNames", ref showStarNamesTop, pending: false)) {
        //     StellariumRenderer.showStarNames = showStarNamesTop;
        //     SaveSettings();
        // }
        // Now instead we're going to make thes settings as buttons rather than checkboxes.  For now repurpose drawtopbartoggle
        // indents the following toggle two spaces
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + ImGui.CalcTextSize("  ").X);
        if(DrawCustomButton("Show Star Names", showStarNamesTop)) {
            StellariumRenderer.showStarNames = !showStarNamesTop;
            SaveSettings();
        }

        // bool showConstellationNamesTop = StellariumRenderer.showConstellationNames;
        // ConsoleWidgets.BeginRow("Show Constellation Names");
        // if(ConsoleWidgets.Checkbox("ShowNames", ref showConstellationNamesTop, pending: false)) {
        //     StellariumRenderer.showConstellationNames = showConstellationNamesTop;
        //     SaveSettings();
        // }
        // ConsoleWidgets.EndRow();
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + ImGui.CalcTextSize("  ").X);
        if(DrawCustomButton("Show Constellation Names", StellariumRenderer.showConstellationNames)) {
            StellariumRenderer.showConstellationNames = !StellariumRenderer.showConstellationNames;
            SaveSettings();
        }

        // bool showConstellationsTop = StellariumRenderer.showConstellations;
        // ConsoleWidgets.BeginRow("Show Constellations");
        // if(ConsoleWidgets.Checkbox("ShowConstellations", ref showConstellationsTop, pending: false)) {
        //     StellariumRenderer.showConstellations = showConstellationsTop;
        //     SaveSettings();
        // }
        // ConsoleWidgets.EndRow();
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + ImGui.CalcTextSize("  ").X);
        if(DrawCustomButton("Show Constellations", StellariumRenderer.showConstellations)) {
            StellariumRenderer.showConstellations = !StellariumRenderer.showConstellations;
            SaveSettings();
        }

        // bool showIAUConstellationsTop = StellariumRenderer.showIAUConstellations;
        // ConsoleWidgets.BeginRow("Show Constellation Boundaries");
        // if(ConsoleWidgets.Checkbox("ShowConstellationBoundaries", ref showIAUConstellationsTop, pending: false)) {
        //     StellariumRenderer.showIAUConstellations = showIAUConstellationsTop;
        //     SaveSettings();
        // }
        // ConsoleWidgets.EndRow();
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + ImGui.CalcTextSize("  ").X);
        if(DrawCustomButton("Show Constellation Boundaries", StellariumRenderer.showIAUConstellations)) {
            StellariumRenderer.showIAUConstellations = !StellariumRenderer.showIAUConstellations;
            SaveSettings();
        }

        // bool showRaDecGridTop = StellariumRenderer.showRaDecGrid;
        // ConsoleWidgets.BeginRow("Show RA/Dec Grid");
        // if(ConsoleWidgets.Checkbox("ShowRaDecGrid", ref showRaDecGridTop, pending: false)) {
        //     StellariumRenderer.showRaDecGrid = showRaDecGridTop;
        //     SaveSettings();
        // }
        // ConsoleWidgets.EndRow();
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + ImGui.CalcTextSize("  ").X);
        if(DrawCustomButton("Show RA/Dec Grid", StellariumRenderer.showRaDecGrid)) {
            StellariumRenderer.showRaDecGrid = !StellariumRenderer.showRaDecGrid;
            SaveSettings();
        }

        // How the selected star (Stars tab) / multi system (Multi tab) is marked on the background:
        // Simple = white name text (plus the highlight ring for systems); Draw Arrow = the green
        // ring + arrow + name indicator.
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + ImGui.CalcTextSize("  ").X);
        if(DrawCustomButton(SelectionMarkerArrow ? "Selection Highlight: Draw Arrow" : "Selection Highlight: Simple",
            SelectionMarkerArrow)) {
            SelectionMarkerArrow = !SelectionMarkerArrow;
            SaveSettings();
        }
        ImGui.NewLine();
        DrawThickSeparator();
        DrawSectionHeader("Spectral Filter", "Shows spectral types beside matching stars in the sky. Select one or more spectral classes and a maximum catalog distance from the solar-system origin.", ref _spectralFilterExpanded);
        if(_spectralFilterExpanded) {
            ImGui.Separator();
            BeginEntryIndent();

            bool filterBySpectral = StellariumRenderer.filterBySpectral;
            // ConsoleWidgets.BeginRow("Filter by Spectral");
            // if(ConsoleWidgets.Checkbox("FilterBySpectral", ref filterBySpectral, pending: false)) {
            //     StellariumRenderer.filterBySpectral = filterBySpectral;
            //     SaveSettings();
            // }
            // ConsoleWidgets.EndRow();
            // makes it as a button like the other settings
            if(DrawCustomButton("Show Spectral Types", StellariumRenderer.filterBySpectral)) {
                StellariumRenderer.filterBySpectral = !StellariumRenderer.filterBySpectral;
                SaveSettings();
            }

            int spectralMask = StellariumRenderer.spectralTypeMask;
            bool spectralTypesChanged = false;
            DrawSpectralTypeCheckbox("O", 1 << 0, ref spectralMask, ref spectralTypesChanged);
            ImGui.SameLine();
            DrawSpectralTypeCheckbox("B", 1 << 1, ref spectralMask, ref spectralTypesChanged);
            ImGui.SameLine();
            DrawSpectralTypeCheckbox("A", 1 << 2, ref spectralMask, ref spectralTypesChanged);
            ImGui.SameLine();
            DrawSpectralTypeCheckbox("F", 1 << 3, ref spectralMask, ref spectralTypesChanged);
            ImGui.SameLine();
            DrawSpectralTypeCheckbox("G", 1 << 4, ref spectralMask, ref spectralTypesChanged);
            ImGui.SameLine();
            DrawSpectralTypeCheckbox("K", 1 << 5, ref spectralMask, ref spectralTypesChanged);
            ImGui.SameLine();
            DrawSpectralTypeCheckbox("M", 1 << 6, ref spectralMask, ref spectralTypesChanged);
            ImGui.SameLine();
            DrawSpectralTypeCheckbox("Other", 1 << 7, ref spectralMask, ref spectralTypesChanged);
            if(spectralTypesChanged) {
                StellariumRenderer.spectralTypeMask = spectralMask;
                SaveSettings();
            }

            float spectralDistance = StellariumRenderer.spectralDistanceLightYears;
            ImGui.Text("Maximum Distance (light-years)");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(120f);
            if(ImGui.InputFloat("##SpectralDistanceLightYears", ref spectralDistance, 0f, 0f, "%.1f", ImGuiInputTextFlags.CharsDecimal)) {
                StellariumRenderer.spectralDistanceLightYears = float.IsFinite(spectralDistance)
                    ? Math.Clamp(spectralDistance, 0f, 1_000_000f)
                    : Defaults.SpectralDistanceLightYears;
                SaveSettings();
            }
            EndEntryIndent();
        }
        DrawThickSeparator();
        DrawSectionHeader("Sky Culture", "Selects the Stellarium sky culture that provides the constellation lines, constellation names, and star labels.", ref _skyCultureExpanded);

        if(_skyCultureExpanded) {
            ImGui.Separator();
            BeginEntryIndent();

            SkyCulture? activeSkyCulture = SkyCulturesRenderer.ActiveSkyCulture;
            string previewName = activeSkyCulture?.Name ?? "None";

            if(ImGui.BeginCombo("Sky Culture", previewName)) {
                // Pin a duplicate "Modern" entry at the top of the list for quick access; both this
                // and its regular entry select the same culture, the rest of the list keeps its
                // original order.
                int modernIndex = FindSkyCultureIndexByName("Modern");
                if(modernIndex >= 0) {
                    bool modernSelected = modernIndex == SkyCulturesRenderer.ActiveSkyCultureIndex;
                    // The ## suffix keeps the displayed text identical to the regular Modern entry
                    // while giving this pinned duplicate its own ImGui ID.
                    if(ImGui.Selectable(SkyCulturesRenderer.SkyCultures[modernIndex].Name + "##PinnedModern", modernSelected)) {
                        SkyCulturesRenderer.ActiveSkyCultureIndex = modernIndex;
                    }
                }

                for(int i = 0; i < SkyCulturesRenderer.SkyCultures.Count; i++) {
                    SkyCulture skyCulture = SkyCulturesRenderer.SkyCultures[i];
                    bool selected = i == SkyCulturesRenderer.ActiveSkyCultureIndex;

                    if(ImGui.Selectable(skyCulture.Name, selected)) {
                        SkyCulturesRenderer.ActiveSkyCultureIndex = i;
                    }
                }

                ImGui.EndCombo();
            }
            EndEntryIndent();
        }

        DrawThickSeparator();
        DrawSectionHeader("Constellations", "Constellations are culturally defined patterns that connect selected stars into familiar shapes.", ref _constellationsExpanded);

        if(_constellationsExpanded) {
            ImGui.Separator();
            BeginEntryIndent();

            float constellationLineOpacity = StellariumRenderer.constellationLineOpacity;
            ConsoleWidgets.BeginRow("Constellation Line Brightness");
            if(ConsoleWidgets.SliderFloat("ConstellationLineOpacity", ref constellationLineOpacity, 0f, 1f, constellationLineOpacity.ToString("F2", CultureInfo.InvariantCulture), pending: false)) {
                StellariumRenderer.constellationLineOpacity = constellationLineOpacity;
                SaveSettings();
            }
            ConsoleWidgets.EndRow();

            DrawColorEditRow(
                "Constellation Line Color",
                "ConstellationColor",
                () => StellariumRenderer.constellationLineColor,
                color => {
                    StellariumRenderer.constellationLineColor = color;
                    SaveSettings();
                });
            EndEntryIndent();
        }

        DrawThickSeparator();
        DrawSectionHeader("IAU Constellations", "The International Astronomical Union's modern 88-constellation scheme and its standardized constellation boundaries.", ref _iauConstellationsExpanded);

        if(_iauConstellationsExpanded) {
            ImGui.Separator();
            BeginEntryIndent();

            float iauLineOpacity = StellariumRenderer.iauLineOpacity;
            ConsoleWidgets.BeginRow("IAU Line Brightness");
            if(ConsoleWidgets.SliderFloat("IAULineOpacity", ref iauLineOpacity, 0f, 1f, iauLineOpacity.ToString("F2", CultureInfo.InvariantCulture), pending: false)) {
                StellariumRenderer.iauLineOpacity = iauLineOpacity;
                SaveSettings();
            }
            ConsoleWidgets.EndRow();

            DrawColorEditRow(
                "IAU Line Color",
                "IAUColor",
                () => StellariumRenderer.iauLineColor,
                color => {
                    StellariumRenderer.iauLineColor = color;
                    SaveSettings();
                });
            EndEntryIndent();
        }

        DrawThickSeparator();
        DrawSectionHeader("RA/Dec Grid", "Draws celestial coordinate lines of right ascension and declination over the sky background.", ref _raDecGridExpanded);

        if(_raDecGridExpanded) {
            ImGui.Separator();
            BeginEntryIndent();

            ImGui.Text("Dec Spacing (degrees)");
            DrawDecSpacingButton(1);
            ImGui.SameLine();
            DrawDecSpacingButton(5);
            ImGui.SameLine();
            DrawDecSpacingButton(10);

            if(StellariumRenderer.showRaMinuteBands) {
                if(ConsoleWidgets.PositiveButton("RA 10-Minute Bands", "RaMinuteBands", default)) {
                    StellariumRenderer.showRaMinuteBands = false;
                    SaveSettings();
                }
                ImGui.SameLine();
                ImGui.TextColored(in ConsoleStyle.Positive, "Bands On");
            } else {
                if(ConsoleWidgets.Button("RA 10-Minute Bands", "RaMinuteBands", default)) {
                    StellariumRenderer.showRaMinuteBands = true;
                    SaveSettings();
                }
            }

            float gridLineThickness = StellariumRenderer.gridLineThickness;
            ConsoleWidgets.BeginRow("Grid Line Thickness");
            if(ConsoleWidgets.SliderFloat("GridLineThickness", ref gridLineThickness, 0.5f, 5f, gridLineThickness.ToString("F1", CultureInfo.InvariantCulture), pending: false)) {
                StellariumRenderer.gridLineThickness = gridLineThickness;
                SaveSettings();
            }
            ConsoleWidgets.EndRow();
            EndEntryIndent();
        }

        DrawThickSeparator();
        DrawSectionHeader("Star Pointer", "Point from the window to the current tab's selected object.", ref _starPointerExpanded);

        if(_starPointerExpanded) {
            ImGui.Separator();
            BeginEntryIndent();
            DrawStarPointerSection();
            EndEntryIndent();
        }

        DrawThickSeparator();
        DrawSectionHeader("Alignment", "Fine-tunes the rotation of the constellation and IAU boundary lines - mainly a debug feature.", ref _alignmentExpanded);

        if(_alignmentExpanded) {
            ImGui.Separator();
            BeginEntryIndent();

            DrawAlignmentAxisRow(
                "Rotation X",
                "AlignmentRotationX",
                "Fine-tunes the alignment of the lines with the game's star field by rotating around the X axis.",
                () => StellariumRenderer.alignmentRotationXDegrees,
                value => StellariumRenderer.alignmentRotationXDegrees = value);

            DrawAlignmentAxisRow(
                "Rotation Y",
                "AlignmentRotationY",
                "Fine-tunes the alignment of the lines with the game's star field by rotating around the Y axis.",
                () => StellariumRenderer.alignmentRotationYDegrees,
                value => StellariumRenderer.alignmentRotationYDegrees = value);

            DrawAlignmentAxisRow(
                "Rotation Z",
                "AlignmentRotationZ",
                "Fine-tunes the alignment of the lines with the game's star field by rotating around the Z axis.",
                () => StellariumRenderer.alignmentRotationZDegrees,
                value => StellariumRenderer.alignmentRotationZDegrees = value);
            EndEntryIndent();
        }

        ImGui.Dummy(new float2(0f, 4f));
        ImGui.Separator();
        ImGui.NewLine();

        // Puts the next button on the right hand side of the window.
        ImGui.SameLine(ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize("Reset to Defaults").X - (ImGui.GetStyle().ItemSpacing.X * 3));
        if(ConsoleWidgets.Button("Reset to Defaults")) {
            ResetToDefaults();
        }

        ConsoleStyle.PopWidgetStyle();
        ImGui.End();
    }

    // Thicker category rule replacing a plain Separator between sections. ImGui's Separator draws
    // a 1px hairline on the line at the current cursor Y and then advances past it; this paints a
    // 3px rule centered on that same separator line position, so it sits exactly where the normal
    // separator would instead of overlapping the widgets below.
    internal static void DrawThickSeparator() {
        ImDrawListPtr drawList = ImGui.GetWindowDrawList();
        float2 pos = ImGui.GetCursorScreenPos();
        float startX = pos.X + ImGui.GetCursorPosX();
        float endX = startX + ImGui.GetContentRegionAvail().X;
        float y = pos.Y;
        uint color = ConsoleStyle.ApplyAlpha(ConsoleStyle.HairlineU32);

        drawList.AddLine(new float2(startX, y), new float2(endX, y), color, 3f);

        // Reserve the separator's vertical slot so the widgets below start below the rule.
        ImGui.Dummy(new float2(0f, 3f));
    }

    // Declination band spacing buttons: the active spacing is drawn as a filled positive button,
    // the others as plain buttons; clicking one sets how many degrees apart the Dec parallels are.
    private static void DrawDecSpacingButton(int spacingDegrees) {
        string label = spacingDegrees.ToString(CultureInfo.InvariantCulture);
        bool active = StellariumRenderer.decSpacingDegrees == spacingDegrees;
        bool clicked = active
            ? ConsoleWidgets.PositiveButton(label, "DecSpacing" + label, default)
            : ConsoleWidgets.Button(label, "DecSpacing" + label, default);

        if(clicked && !active) {
            StellariumRenderer.decSpacingDegrees = spacingDegrees;
            SaveSettings();
        }
    }

    // Collapsible section header: a button that toggles the items below it on and off, in the same
    // style the Alignment section uses ("v" expanded, ">" collapsed), plus the "(?)" help tooltip.
    // The button is indented two text spaces from the left edge to visually set it apart.
    private static void DrawSectionHeader(string title, string helpText, ref bool expanded) {
       // ImGui.SetCursorPosX(ImGui.GetCursorPosX() + ImGui.CalcTextSize("  ").X);

        if(ImGui.Button(expanded ? title + " v" : title + " >")) {
            expanded = !expanded;
        }

        ImGui.SameLine();
        ImGui.Text("(?)");
        if(ImGui.IsItemHovered(ImGuiHoveredFlags.None)) {
            ConsoleWidgets.Tooltip(helpText);
        }
    }

    private static void DrawSpectralTypeCheckbox(string label, int bit, ref int mask, ref bool changed) {
        bool selected = (mask & bit) != 0;
        if(ImGui.Checkbox(label, ref selected)) {
            mask = selected ? mask | bit : mask & ~bit;
            changed = true;
        }
    }

    // A standalone "(?)" hover tooltip placed after a preceding widget via SameLine, for widgets
    // (like combo boxes) that don't have their own label+help row helper.
    private static void DrawHelpMarker(string helpText) {
        ImGui.SameLine();
        ImGui.Text("(?)");
        if(ImGui.IsItemHovered(ImGuiHoveredFlags.None)) {
            ConsoleWidgets.Tooltip(helpText);
        }
    }

    // Indents every widget row inside an expanded category four text spaces from the left edge.
    // ImGui.Indent shifts the cursor origin persistently (unlike a one-off SetCursorPosX), which is
    // what makes it stick for ConsoleWidgets.BeginRow rows: BeginRowCore captures the cursor as the
    // row origin and EndRow resets back to it, so a pre-BeginRow nudge would only survive one row.
    private static float EntryIndentWidth => ImGui.CalcTextSize("    ").X;
    private static void BeginEntryIndent() {
        ImGui.Indent(EntryIndentWidth);
    }
    private static void EndEntryIndent() {
        ImGui.Unindent(EntryIndentWidth);
    }

    // Star Pointer settings: one line from the nearest window corner or one from each of the two
    // nearest corners, the line color, and a rainbow override that cycles the line color through
    // the spectrum while the pointer is drawn.
    private static void DrawStarPointerSection() {
        bool dualLines = StellariumRenderer.starPointerDualLines;
        ConsoleWidgets.BeginRow("Pointer Lines");
        if(ConsoleWidgets.Button(dualLines ? "Two Lines" : "One Line", "StarPointerLineMode", default)) {
            StellariumRenderer.starPointerDualLines = !dualLines;
            SaveSettings();
        }
        ConsoleWidgets.EndRow();

        bool rainbow = StellariumRenderer.starPointerRainbow;
        float3 pointerColor = StellariumRenderer.starPointerColor;
        ConsoleWidgets.BeginRow("Pointer Color");
        using(new ImGuiDisabledScope(rainbow)) {
            if(ImGui.ColorEdit3(new ImString("##StarPointerColor"), ref pointerColor, ImGuiColorEditFlags.NoInputs)) {
                StellariumRenderer.starPointerColor = pointerColor;
                SaveSettings();
            }
        }
        ConsoleWidgets.EndRow();

        if(rainbow) {
            if(ConsoleWidgets.PositiveButton("Rainbow Spectrum", "StarPointerRainbow", default)) {
                StellariumRenderer.starPointerRainbow = false;
                SaveSettings();
            }
        } else {
            if(ConsoleWidgets.Button("Rainbow Spectrum", "StarPointerRainbow", default)) {
                StellariumRenderer.starPointerRainbow = true;
                SaveSettings();
            }
        }
        if(rainbow) {
            ImGui.SameLine();
            ImGui.TextColored(in ConsoleStyle.Positive, "Rainbow On");
        }
    }

    // Identifier list shared by the Stars tab dropdown and the Telescope tab readout.
    private static void DrawCatalogIdentifierList(MultipleStarCatalog.Star catalogStar) {
        if(_identifierLabelWidth == 0 || !_identifierFont.Equals(ImGui.GetFont()) ||
            _identifierFontSize != ImGui.GetFontSize()) {
            _identifierFont = ImGui.GetFont();
            _identifierFontSize = ImGui.GetFontSize();
            _identifierLabelWidth = CatalogIdentifiers.Catalogs.Select(c => c.Name)
                .Concat(new[] { "Proper", "Bayer" }).Max(name => ImGui.CalcTextSize($"{name}:").X);
        }
        float valueX = ImGui.GetCursorPosX() + _identifierLabelWidth + ImGui.GetStyle().ItemSpacing.X;
        foreach(var (name, value) in CatalogIdentifiers.Entries(catalogStar, includeCatalogNames: false,
            struveSymbols: SupportsStruveSymbols)) {
            ImGui.Text($"{name}:");
            ImGui.SameLine();
            ImGui.SetCursorPosX(valueX);
            ImGui.Text(value);
        }
    }

    // Constellation header for the Telescope tab readout: the object's full constellation name,
    // drawn below the large display-id heading at the smaller heading size.
    internal static void DrawConstellationHeader(string abbreviation) {
        string name = StarDesignations.ConstellationFullName(abbreviation);
        if(name.Length > 0)
            DrawRegionHeaderLarge(name, 1.5f);
    }

    // Large header line for the Telescope tab readout (deep-sky object label).
    internal static void DrawTelescopeHeader(string text) {
        if(text.Length > 0)
            DrawRegionHeaderLarge(text, 1.9f);
    }

    // The selected star's display-id heading drawn large (as the Stars tab draws it, scaled up),
    // then the constellation, then its full identifier list - used by the Telescope tab readout.
    internal static void DrawStarHeadingAndIdentifiers(long omsId) {
        if(!OmsCatalog.Value.Stars.TryGetValue(omsId, out var star))
            return;
        string heading = StarDesignations.PrimaryHeading(star, SupportsStruveSymbols);
        string bayer = StarDesignations.Bayer(star["bayer"], star["con"]);
        if(heading.Length > 0)
            DrawRegionHeaderLarge(heading, 1.9f);
        if(bayer.Length > 0)
            DrawRegionHeaderLarge(bayer, 1.5f);
        DrawConstellationHeader(star["con"]);
        DrawCatalogIdentifierList(star);
    }

    // Same as ConsoleWidgets.RegionHeader (uppercase muted label plus trailing hairline rule),
    // but with the label font scaled up so the selected star name stands out.
    private static void DrawRegionHeaderLarge(string label, float scale) {
        string upper = label.ToUpperInvariant();

        ConsoleStyle.PushLabelFont();
        float fontSize = ImGui.GetFontSize() * scale;
        ConsoleStyle.PopFont();

        ImGui.PushFont(ImGui.GetFont(), fontSize);
        float2 cursorScreenPos = ImGui.GetCursorScreenPos();
        ImGui.TextColored(in ConsoleStyle.TextMuted, upper);
        float textWidth = ImGui.CalcTextSize(upper).X;
        ImGui.PopFont();

        float ruleY = cursorScreenPos.Y + fontSize * 0.5f;
        float ruleStart = cursorScreenPos.X + textWidth + ConsoleWidgets.RegionHeaderRuleGapPx;
        float ruleEnd = cursorScreenPos.X + ImGui.GetContentRegionAvail().X + ImGui.GetCursorPosX();
        if(ruleEnd > ruleStart) {
            ImDrawListPtr windowDrawList = ImGui.GetWindowDrawList();
            windowDrawList.AddLine(new float2(ruleStart, ruleY), new float2(ruleEnd, ruleY), ConsoleStyle.ApplyAlpha(ConsoleStyle.HairlineU32), ConsoleStyle.WindowBorderThicknessPx);
        }
    }

    // The active tab is shaded with a filled button in the same color the game uses for ImGui
    // window title bars, read live from the ImGui style so it follows any theme change.
    private static void DrawTabButton(string label, WindowDisplay tab) {
        bool selected = _display == tab;
        bool clicked = selected
            ? DrawColoredTabButton(label)
            : ConsoleWidgets.Button(label, label, default);

        if(clicked && !selected) {
            SuspendMousePicker();
            _display = tab;
            SaveSettings();
        }
    }

    public static bool DrawCustomButton(string label, bool enabled) {
        ConsoleStyle.PushLabelFont();
        float2 textSize = ImGui.CalcTextSize(label);
        float fontSize = ImGui.GetFontSize();
        ConsoleStyle.PopFont();
        float2 size = new(textSize.X + ConsoleWidgets.ButtonHorizontalPaddingPx * 2f,
            fontSize + ConsoleWidgets.ButtonVerticalPaddingPx * 2f);
        float2 pMin = ImGui.GetCursorScreenPos();
        float2 pMax = pMin + size;
        bool clicked = ImGui.InvisibleButton(new ImString(label), in size, ImGuiButtonFlags.None);
        bool hovered = ImGui.IsItemHovered();
        uint border = ConsoleStyle.ApplyAlpha(enabled ? ConsoleStyle.PositiveU32 : ConsoleStyle.FrameU32);
        uint text = ConsoleStyle.ApplyAlpha(enabled ? ConsoleStyle.PositiveU32 : ConsoleStyle.TextLabelU32);
        ImDrawListPtr drawList = ImGui.GetWindowDrawList();
        drawList.AddRect(in pMin, in pMax, border, ConsoleStyle.FrameRoundingPx, ImDrawFlags.None,
            ConsoleStyle.WindowBorderThicknessPx);
        // now if hovered over the button make the button border lighter
        if(hovered && !enabled) {
            border = ConsoleStyle.ApplyAlpha(ConsoleStyle.TextLabelU32);
        }
        drawList.AddRect(in pMin, in pMax, ConsoleStyle.ApplyAlpha(border), ConsoleStyle.FrameRoundingPx, ImDrawFlags.None, ConsoleStyle.WindowBorderThicknessPx);
        ConsoleStyle.PushLabelFont();
        drawList.AddText(pMin + (size - textSize) * 0.5f, text, label);
        ConsoleStyle.PopFont();
        return clicked;
    }

    // Same layout/rounding/padding as ConsoleWidgets' filled buttons (see PrimaryButton in
    // ConsoleWidgets.DrawButtonCore), but filled with the window title bar color and white text.
    internal static bool DrawColoredTabButton(string label) {
        ConsoleStyle.PushLabelFont();
        float2 textSize = ImGui.CalcTextSize(label);
        float fontSize = ImGui.GetFontSize();
        ConsoleStyle.PopFont();

        float2 size = new float2(
            textSize.X + ConsoleWidgets.ButtonHorizontalPaddingPx * 2f,
            fontSize + ConsoleWidgets.ButtonVerticalPaddingPx * 2f);
        float2 pMin = ImGui.GetCursorScreenPos();
        float2 pMax = pMin + size;

        bool clicked = ImGui.InvisibleButton(new ImString($"##Tab_{label}"), in size, ImGuiButtonFlags.None);
        bool hovered = ImGui.IsItemHovered();

        float4 titleBarColor = ImGui.GetStyleColorVec4(ImGuiCol.TitleBgActive);
        uint fill = ImGui.ColorConvertFloat4ToU32(new float4(titleBarColor.X, titleBarColor.Y, titleBarColor.Z, 1f));
        uint border = ConsoleStyle.FrameU32;
        uint textColor = ImGui.ColorConvertFloat4ToU32(new float4(1f, 1f, 1f, 1f));

        ImDrawListPtr drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(in pMin, in pMax, ConsoleStyle.ApplyAlpha(fill), ConsoleStyle.FrameRoundingPx);
        if(hovered) {
            drawList.AddRectFilled(in pMin, in pMax, ConsoleStyle.ApplyAlpha(ConsoleStyle.ButtonHoverLightenU32), ConsoleStyle.FrameRoundingPx);
        }
        drawList.AddRect(in pMin, in pMax, ConsoleStyle.ApplyAlpha(border), ConsoleStyle.FrameRoundingPx, ImDrawFlags.None, ConsoleStyle.WindowBorderThicknessPx);

        ConsoleStyle.PushLabelFont();
        drawList.AddText(pMin + (size - textSize) * 0.5f, ConsoleStyle.ApplyAlpha(textColor), label);
        ConsoleStyle.PopFont();
        return clicked;
    }

    private static void DrawInformation() {
        float searchByWidth = ImGui.CalcItemWidth() * 0.5f;
        float searchByRowWidth = ImGui.CalcTextSize("Search By:").X + ImGui.GetStyle().ItemSpacing.X + searchByWidth;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0, (ImGui.GetContentRegionAvail().X - searchByRowWidth) * 0.5f));
        ImGui.AlignTextToFramePadding();
        ImGui.Text("Search By:");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(searchByWidth);
        string modeName = _starSelectionMode == StarSelectionMode.Constellation ? "Constellations" :
            _starSelectionMode == StarSelectionMode.Catalog
                ? CatalogIdentifiers.Catalogs.Single(c => c.Column == _identifierColumn).Name : _starSelectionMode.ToString();
        if(ImGui.BeginCombo("##StarSearchBy", modeName)) {
            foreach(var (label, mode) in new[] {
                ("All", StarSelectionMode.All),
                ("Constellations", StarSelectionMode.Constellation), ("Proper", StarSelectionMode.Proper),
                ("Bayer", StarSelectionMode.Bayer)
            })
                if(ImGui.Selectable(label, _starSelectionMode == mode))
                    _starSelectionMode = mode;
            foreach(var (name, column) in CatalogIdentifiers.Catalogs)
                if(ImGui.Selectable(name, _starSelectionMode == StarSelectionMode.Catalog && _identifierColumn == column)) {
                    _identifierColumn = column;
                    _starSelectionMode = StarSelectionMode.Catalog;
                }
            ImGui.EndCombo();
        }
        ImGui.Separator();

        IReadOnlyList<ConstellationInformation> constellations = SkyCulturesRenderer.GetActiveConstellationInformation();

        // On a control switch, stash the outgoing vehicle's selection and load the incoming
        // vehicle's remembered selection (or fall back to its oriented star if it has one).
        Vehicle? controlledVehicle = Program.ControlledVehicle;
        if(!ReferenceEquals(controlledVehicle, _lastSelectionVehicle)) {
            if(_lastSelectionVehicle != null) {
                _vehicleSelections[_lastSelectionVehicle] = (_selectedConstellationId, _selectedStarHip);
            }

            if(controlledVehicle != null) {
                if(_vehicleSelections.TryGetValue(controlledVehicle, out var saved)) {
                    _selectedConstellationId = saved.ConstellationId;
                    _selectedStarHip = saved.StarHip;
                } else if(_orientedVehicles.TryGetValue(controlledVehicle, out int orientedHip) && orientedHip > 0) {
                    SelectStar(constellations, orientedHip);
                }
            }

            _lastSelectionVehicle = controlledVehicle;
        }

        (StarInformation Star, string DisplayName)? selection = _starSelectionMode switch {
            StarSelectionMode.Proper => DrawProperSelector(),
            StarSelectionMode.Bayer => DrawBayerSelector(),
            StarSelectionMode.All => DrawCatalogSelector(),
            StarSelectionMode.Catalog => DrawCatalogSelector(),
            _ => DrawConstellationSelector(constellations),
        };
        if(SkyCulturesRenderer.TryGetStarInformation(_selectedStarHip, out var selectedInfo))
            selection = (selectedInfo, selectedInfo.DisplayName);
        else if(SelectedOmsId.HasValue)
            selection = null;

        if(selection == null) {
            ImGui.TextColored(in ConsoleStyle.TextMuted, "No star selected for Stars. Select a star above or with the cursor.");
            return;
        }

        StarInformation star = selection.Value.Star;
        string starDisplayName = StarDisplayName(star);
        _selectedStarHip = star.Hip;

        ImGui.NewLine();
        ImGui.Separator();
        if(OmsCatalog.Value.Stars.TryGetValue(star.Hip, out var headingStar)) {
            string heading = StarDesignations.PrimaryHeading(headingStar, SupportsStruveSymbols);
            string bayer = StarDesignations.Bayer(headingStar["bayer"], headingStar["con"]);
            if(heading.Length > 0)
                DrawRegionHeaderLarge(heading, 1.5f);
            if(bayer.Length > 0)
                DrawRegionHeaderLarge(bayer, 1.5f);
        }
        ImGui.Separator();
        if(MultipleStarView.HasPrimary(star.Hip)) {
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(in ConsoleStyle.Positive, ">");
            ImGui.SameLine();
            if(ImGui.Button("Multiple Star info")) {
                _display = WindowDisplay.Multi;
                SaveSettings();
            }
            ImGui.SameLine();
            ImGui.TextColored(in ConsoleStyle.Positive, "<");
        }
        DrawInformationValue("RA (hrs:min:sec)", star.RightAscension);
        DrawInformationValue("Dec (deg)", star.Declination);
        DrawInformationValueWithHelp(
            "Apparent Magnitude",
            star.Magnitude,
            "How bright the star appears from Earth. Smaller or negative values are brighter.");
        DrawInformationValueWithHelp(
            "Absolute Magnitude",
            star.AbsoluteMagnitude,
            "How bright the star would appear from a standard distance of 10 parsecs (about 32.6 light years). Smaller or negative values are brighter.");
        DrawSpectrumInformationValue(star.SpectralType);
        DrawInformationValue("Distance (LY)", star.Distance);
        if(ImGui.ArrowButton("##StarCatalogIdentifiers", _showStarIdentifiers ? ImGuiDir.Down : ImGuiDir.Right))
            _showStarIdentifiers = !_showStarIdentifiers;
        if(_showStarIdentifiers && OmsCatalog.Value.Stars.TryGetValue(star.Hip, out var catalogStar))
            DrawCatalogIdentifierList(catalogStar);

        ImGui.Dummy(new float2(0f, 4f));
        ImGui.NewLine();
        ImGui.Separator();

        bool isOriented = IsOrientedToStar(star.Hip);
        Vehicle? vehicle = Program.ControlledVehicle;
        bool hasVehicle = vehicle != null;

        using(new ImGuiDisabledScope(!hasVehicle)) {
            if(isOriented) {
                if(ConsoleWidgets.PositiveButton("Orient to Star", "OrientToStar", default)) {
                    ToggleOrientToStar(star.Hip);
                }
            } else {
                if(ConsoleWidgets.Button("Orient to Star", "OrientToStar", default)) {
                    ToggleOrientToStar(star.Hip);
                }
            }
        }

        if(isOriented) {
            ImGui.SameLine();
            ImGui.TextColored(in ConsoleStyle.Positive, "Active Orientation " + starDisplayName);
        } else if(!hasVehicle) {
            ImGui.SameLine();
            ImGui.TextColored(in ConsoleStyle.TextMuted, "(No active vehicle)");
        }

        ImGui.Dummy(new float2(0f, 4f));
        ImGui.Separator();

        bool showNavballMarker = NavballMarkerRenderer.showNavballMarker;
        if(showNavballMarker) {
            if(ConsoleWidgets.PositiveButton("Mark Navball", "MarkNavball", default)) {
                NavballMarkerRenderer.showNavballMarker = false;
                SaveSettings();
            }
        } else {
            if(ConsoleWidgets.Button("Mark Navball", "MarkNavball", default)) {
                NavballMarkerRenderer.showNavballMarker = true;
                SaveSettings();
            }
        }
        if(showNavballMarker) {
            ImGui.SameLine();
            ImGui.TextColored(in ConsoleStyle.Positive, "Marker On " + starDisplayName);
        }

        ImGui.Dummy(new float2(0f, 4f));
        ImGui.Separator();

        bool showNavballMarkerLabel = NavballMarkerRenderer.showMarkerLabel;
        ConsoleWidgets.BeginRow("Navball Show Name");
        if(ConsoleWidgets.Checkbox("ShowNavballMarkerLabel", ref showNavballMarkerLabel, pending: false)) {
            NavballMarkerRenderer.showMarkerLabel = showNavballMarkerLabel;
            SaveSettings();
        }
        ConsoleWidgets.EndRow();

        // Persist the current selection onto the controlled vehicle so it is remembered across
        // control switches even when the user only browses without switching away first.
        if(vehicle != null) {
            _vehicleSelections[vehicle] = (_selectedConstellationId, _selectedStarHip);
        }
    }

    private static string StarDisplayName(StarInformation star) {
        string heading = StarDesignations.StarHeading(star.HasProperName ? star.DisplayName : "",
            star.Bayer, star.ConstellationAbbrev);
        return heading.Length > 0 ? heading : star.DisplayName;
    }

    private static (StarInformation Star, string DisplayName)? DrawConstellationSelector(
        IReadOnlyList<ConstellationInformation> constellations) {
        if(constellations.Count == 0) {
            ImGui.Text("No constellation information is available for the active sky culture.");
            return null;
        }

        int selectedConstellationIndex = FindConstellationIndex(constellations, _selectedConstellationId);
        if(selectedConstellationIndex < 0) {
            selectedConstellationIndex = 0;
            _selectedConstellationId = constellations[0].Id;
        }

        ConstellationInformation constellation = constellations[selectedConstellationIndex];
        if(ImGui.BeginCombo("Constellation", constellation.Name)) {
            ImGui.InputText(new ImString("Search"), _constellationSearchBuffer);
            string query = _constellationSearchBuffer.Value;
            for(int index = 0; index < constellations.Count; index++) {
                ConstellationInformation candidate = constellations[index];
                if(!candidate.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                    continue;
                bool selected = candidate.Id == _selectedConstellationId;

                if(ImGui.Selectable(candidate.Name, selected)) {
                    _selectedConstellationId = candidate.Id;
                }
            }

            ImGui.EndCombo();
        }

        selectedConstellationIndex = FindConstellationIndex(constellations, _selectedConstellationId);
        constellation = constellations[selectedConstellationIndex];
        if(constellation.Stars.Count == 0) {
            ImGui.Text("No catalog stars are available for this constellation.");
            return null;
        }

        int selectedStarIndex = FindStarIndex(constellation.Stars, _selectedStarHip);
        DrawStarSearchLabel();
        if(ImGui.BeginCombo("##ConstellationStar", selectedStarIndex >= 0 ? StarDisplayName(constellation.Stars[selectedStarIndex]) : "Select a star")) {
            ImGui.InputText(new ImString("Search"), _constellationStarSearchBuffer);
            string query = _constellationStarSearchBuffer.Value;
            for(int index = 0; index < constellation.Stars.Count; index++) {
                StarInformation candidate = constellation.Stars[index];
                if(!StarDisplayName(candidate).Contains(query, StringComparison.OrdinalIgnoreCase))
                    continue;
                bool selected = candidate.Hip == _selectedStarHip;

                if(ImGui.Selectable($"{StarDisplayName(candidate)}##ConstellationStar{candidate.Hip}", selected)) {
                    _selectedStarHip = candidate.Hip;
                }
            }

            ImGui.EndCombo();
        }

        selectedStarIndex = FindStarIndex(constellation.Stars, _selectedStarHip);
        if(selectedStarIndex < 0)
            return null;
        StarInformation star = constellation.Stars[selectedStarIndex];
        return (star, star.DisplayName);
    }

    // Proper selection mode: browse every catalog star that has a proper name.
    private static (StarInformation Star, string DisplayName)? DrawProperSelector() {
        IReadOnlyList<StarInformation> stars = SkyCulturesRenderer.GetAllNamedStars();
        if(stars.Count == 0) {
            ImGui.Text("No named stars are available in the catalog.");
            return null;
        }

        int selectedIndex = FindStarIndex(stars, _selectedStarHip);
        DrawStarSearchLabel();
        if(ImGui.BeginCombo("##ProperStar", selectedIndex >= 0 ? stars[selectedIndex].DisplayName : "Select a star")) {
            ImGui.InputText(new ImString("Search"), _properSearchBuffer);

            string properSearch = _properSearchBuffer.Value;
            IEnumerable<StarInformation> filteredStars = properSearch.Length == 0
                ? stars
                : stars.Where(s => s.DisplayName.Contains(properSearch, StringComparison.OrdinalIgnoreCase));

            foreach(StarInformation candidate in filteredStars) {
                bool selected = candidate.Hip == _selectedStarHip;

                if(ImGui.Selectable($"{candidate.DisplayName}##Proper{candidate.Hip}", selected)) {
                    _selectedStarHip = candidate.Hip;
                }
            }
            ImGui.EndCombo();
        }
        DrawHelpMarker("A proper name is an individually assigned traditional or official name for a star, such as \"Sirius\" or \"Betelgeuse\", rather than a catalog designation.");

        selectedIndex = FindStarIndex(stars, _selectedStarHip);
        if(selectedIndex < 0)
            return null;
        StarInformation star = stars[selectedIndex];
        return (star, star.DisplayName);
    }

    // Bayer selection mode uses the same full designation as the selected-star heading.
    private static (StarInformation Star, string DisplayName)? DrawBayerSelector() {
        IReadOnlyList<BayerStarInformation> stars = SkyCulturesRenderer.GetAllBayerStars();
        if(stars.Count == 0) {
            ImGui.Text("No stars with Bayer designations are available in the catalog.");
            return null;
        }

        int selectedIndex = FindBayerStarIndex(stars, _selectedStarHip);
        DrawStarSearchLabel();
        if(ImGui.BeginCombo("##BayerStar", selectedIndex >= 0 ? stars[selectedIndex].DisplayName : "Select a star")) {
            ImGui.InputText(new ImString("Search"), _bayerSearchBuffer);

            string bayerSearch = _bayerSearchBuffer.Value;
            foreach(var alias in CatalogIdentifiers.SearchSystemBayerAliases(OmsCatalog.Value, bayerSearch))
                if(ImGui.Selectable($"{alias.Label}##BayerSystem{alias.Id}", SelectedOmsId == alias.Id))
                    SetSelectedOmsStar(alias.Id);
            IEnumerable<BayerStarInformation> filteredStars = bayerSearch.Length == 0
                ? stars
                : stars.Where(s => StarDesignations.MatchesBayerSearch(s.DisplayName, bayerSearch));

            foreach(BayerStarInformation candidate in filteredStars) {
                bool selected = candidate.Star.Hip == _selectedStarHip;

                if(ImGui.Selectable($"{candidate.DisplayName}##Bayer{candidate.Star.Hip}", selected)) {
                    _selectedStarHip = candidate.Star.Hip;
                }
            }

            ImGui.EndCombo();
        }
        DrawHelpMarker("A Bayer designation identifies a star within its constellation by a Greek letter (or, once those run out, a Roman letter) usually assigned in rough order of brightness, such as \"Alpha\" for the brightest star in a constellation.");

        selectedIndex = FindBayerStarIndex(stars, _selectedStarHip);
        if(selectedIndex < 0)
            return null;
        BayerStarInformation star = stars[selectedIndex];
        return (star.Star, star.DisplayName);
    }

    internal static bool SupportsStruveSymbols =>
        ImGui.GetFont().IsGlyphInFont(0x03a3) && ImGui.GetFont().IsGlyphInFont(0x039f);

    private static void DrawStarSearchLabel() {
        ImGui.AlignTextToFramePadding();
        ImGui.Text("Star");
        ImGui.SameLine();
    }

    private static (StarInformation Star, string DisplayName)? DrawCatalogSelector() {
        string column = _starSelectionMode == StarSelectionMode.All ? "" : _identifierColumn;
        string preview = SelectedOmsId.HasValue && OmsCatalog.Value.Stars.TryGetValue(SelectedOmsId.Value, out var current)
            ? CatalogIdentifiers.SearchLabel(current, column) : "";
        if(preview.Length == 0)
            preview = "Select a star";
        DrawStarSearchLabel();
        if(ImGui.BeginCombo("##CatalogSearch", preview)) {
            ImGui.InputText(new ImString("Search"), _catalogSearchBuffer);
            string query = ((string)_catalogSearchBuffer.Value).Trim();
            if(_cachedIdentifierColumn != column || _cachedIdentifierQuery != query) {
                _catalogSearchCancellation?.Cancel();
                _catalogSearchCancellation?.Dispose();
                _catalogSearchCancellation = null;
                _catalogSearchTask = null;
                _catalogSearchResults = [];
                _catalogSearchError = null;
                _catalogSearchChangedAt = Environment.TickCount64;
                _cachedIdentifierColumn = column;
                _cachedIdentifierQuery = query;
            }
            bool emptyAll = column.Length == 0 && query.Length == 0;
            if(!emptyAll && _catalogSearchTask is null && _catalogSearchError is null &&
                Environment.TickCount64 - _catalogSearchChangedAt >= 150) {
                var catalog = OmsCatalog.Value;
                _catalogSearchCancellation?.Dispose();
                _catalogSearchCancellation = new CancellationTokenSource();
                CancellationToken token = _catalogSearchCancellation.Token;
                _catalogSearchTask = Task.Run(() =>
                    CatalogIdentifiers.Search(catalog, column, query, token, partialLimit: 201).Take(201).ToArray(), token);
                _ = _catalogSearchTask.ContinueWith(task =>
                    Console.WriteLine($"OhMyStars: catalog identifier search failed: {task.Exception}"),
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            }
            if(_catalogSearchTask is { IsCompleted: true } search) {
                if(search.IsFaulted)
                    _catalogSearchError = search.Exception!.GetBaseException().Message;
                else if(!search.IsCanceled)
                    _catalogSearchResults = search.GetAwaiter().GetResult();
            }
            foreach(var result in _catalogSearchResults.Take(200)) {
                if(ImGui.Selectable($"{result.Label}##Catalog{result.Id}_{result.Label}", SelectedOmsId == result.Id))
                    SetSelectedOmsStar(result.Id);
            }
            if(emptyAll)
                ImGui.TextColored(in ConsoleStyle.TextMuted, "Enter text to search all identifiers.");
            else if(_catalogSearchError is not null) {
                ImGui.TextWrapped($"Catalog search failed: {_catalogSearchError}");
                if(ImGui.Button("Retry search")) {
                    _catalogSearchTask = null;
                    _catalogSearchError = null;
                }
            } else if(_catalogSearchTask is null || !_catalogSearchTask.IsCompleted)
                ImGui.TextColored(in ConsoleStyle.TextMuted, "Searching...");
            else if(_catalogSearchResults.Length > 200)
                ImGui.TextColored(in ConsoleStyle.TextMuted, "Showing the first 200 matches. Enter more of the identifier to narrow the search.");
            else if(_catalogSearchResults.Length == 0)
                ImGui.TextColored(in ConsoleStyle.TextMuted, "No matching catalog identifiers.");
            ImGui.EndCombo();
        }
        return null;
    }

    private static int FindBayerStarIndex(IReadOnlyList<BayerStarInformation> stars, int hip) {
        for(int index = 0; index < stars.Count; index++) {
            if(stars[index].Star.Hip == hip)
                return index;
        }

        return -1;
    }


    public static int SelectedStarHip => _selectedStarHip;

    // The star the shared background selection marker should mark, decided by the visible tab:
    // the Stars tab marks the selected star, the Multi tab marks the selected system's primary.
    // Other tabs (and a hidden window) draw no marker.
    public static bool TryGetSelectionMarker(out int omsId, out bool multiSystem) {
        omsId = 0;
        multiSystem = false;
        if(MultipleStarView.TabVisible) {
            multiSystem = true;
            omsId = checked((int)(MultipleStarView.SelectedPrimaryId ?? 0));
        } else if(InformationTabVisible) {
            omsId = _selectedStarHip;
        }
        return omsId > 0;
    }

    // The flight computer fields the mod last wrote for each oriented vehicle, read back after the
    // write. A later mismatch means the player or the game changed the vehicle's attitude state.
    private static readonly Dictionary<Vehicle, AppliedFlightState> _appliedStates = new();

    internal sealed record AppliedFlightState {
        public required FlightComputerAttitudeMode AttitudeMode;
        public required VehicleReferenceFrame AttitudeFrame;
        public required FlightComputerAttitudeTrackTarget AttitudeTrackTarget;
        public required double3 CustomAttitudeTarget;
    }

    public static bool TryGetOrientedStar(Vehicle vehicle, out int hip) {
        hip = 0;
        return vehicle != null && _orientedVehicles.TryGetValue(vehicle, out hip) && hip > 0;
    }

    // Clears every remembered star orientation (save/load reset). Flight computer fields are not
    // touched here: on a fresh load the vehicles themselves are new instances anyway.
    public static void ClearOrientedStar() {
        _orientedVehicles.Clear();
        _previousAttitudeModes.Clear();
        _pendingDisengage.Clear();
        _appliedStates.Clear();
    }

    // Ends the mod's hold on a vehicle. Only called from the PrepareWorker tick. With restorePrevious
    // the vehicle gets back the mode it had before the mod engaged. Otherwise the player (or game) has
    // already changed attitude control, so nothing is restored except one case: a rate hold on the
    // mod's leftover star angles. The game's RATE button only changes the track target, so the star
    // angles would remain a live body-rate command, and they are replaced with the pre-star value.
    private static void ReleaseHold(Vehicle vehicle, bool restorePrevious) {
        _orientedVehicles.Remove(vehicle);
        _pendingDisengage.Remove(vehicle);
        bool applied = _appliedStates.Remove(vehicle, out AppliedFlightState? appliedState);
        bool hadSnapshot = _previousAttitudeModes.Remove(vehicle, out PreviousAttitudeMode? previous);
        if(!applied || !hadSnapshot || previous == null || appliedState == null)
            return;

        if(restorePrevious) {
            ApplyPreviousAttitudeMode(vehicle, previous);
            return;
        }

        // Under track None the game reads CustomAttitudeTarget as a body rate, so the leftover star
        // angles must not survive a RATE takeover. The snapshot value is the pre-hold rate command.
        FlightComputer flightComputer = vehicle.FlightComputer;
        if(flightComputer.AttitudeTrackTarget == FlightComputerAttitudeTrackTarget.None) {
            flightComputer.CustomAttitudeTarget = previous.CustomAttitudeTarget;
            flightComputer.AttitudeTarget = AttitudeTarget.Zero;
        }
    }

    // Whether the mod's star orientation is currently assigned to the controlled vehicle for the
    // given star. The dictionary is the source of truth: once the mod engages a vehicle's mode the
    // entry is what keeps it oriented, and the game buttons are the only thing that removes it.
    public static bool IsOrientedToStar(int hip) {
        if(hip <= 0)
            return false;

        Vehicle? vehicle = Program.ControlledVehicle;
        if(vehicle == null)
            return false;

        return _orientedVehicles.TryGetValue(vehicle, out int orientedHip) && orientedHip == hip;
    }

    internal static PreviousAttitudeMode SnapshotAttitudeMode(Vehicle vehicle) {
        FlightComputer flightComputer = vehicle.FlightComputer;
        return new PreviousAttitudeMode {
            AttitudeMode = flightComputer.AttitudeMode,
            AttitudeFrame = flightComputer.AttitudeFrame,
            AttitudeTrackTarget = flightComputer.AttitudeTrackTarget,
            CustomAttitudeTarget = flightComputer.CustomAttitudeTarget,
            NavballFrame = vehicle.NavBallData.Frame
        };
    }

    // Applies a remembered attitude mode using the same calls the game's own mode buttons run: a
    // named track target goes through TrackTarget, rate-hold through RateHold on the remembered
    // frame. CustomAttitudeTarget is restored/zeroed FIRST because the patches fire before the mode
    // flips (still Custom) and rate-hold reads that field as the body rate command - leaving the
    // mod's star angles there is what caused the wild spin.
    internal static void ApplyPreviousAttitudeMode(Vehicle vehicle, PreviousAttitudeMode previous) {
        FlightComputer flightComputer = vehicle.FlightComputer;
        if(previous.AttitudeTrackTarget is FlightComputerAttitudeTrackTarget.None or FlightComputerAttitudeTrackTarget.Custom) {
            flightComputer.CustomAttitudeTarget = previous.CustomAttitudeTarget;
        } else {
            flightComputer.CustomAttitudeTarget = double3.Zero;
        }
        flightComputer.AttitudeTarget = AttitudeTarget.Zero;

        if(previous.AttitudeTrackTarget != FlightComputerAttitudeTrackTarget.None &&
           previous.AttitudeTrackTarget != FlightComputerAttitudeTrackTarget.Custom) {
            flightComputer.TrackTarget(previous.AttitudeTrackTarget);
        } else {
            flightComputer.RateHold(previous.AttitudeFrame);
        }

        // The buttons always leave Auto engaged for these paths; restore Manual if that is what the
        // vehicle was in before the mod took over.
        flightComputer.AttitudeMode = previous.AttitudeMode;

        // The navball display frame is set by the game's buttons alongside the mode (SetEnum), so
        // hand it back too; _navBallData is only exposed read-only, hence the field access.
        AccessTools.FieldRefAccess<Vehicle, NavBallData>(vehicle, "_navBallData").Frame = previous.NavballFrame;
    }

    // Toggles star orientation for the given star on the currently controlled vehicle. Pressing the
    // button while the vehicle is already oriented to that star disengages it, restoring the mode the
    // vehicle had before. This runs on the UI thread, so it only records intent; the flight computer
    // is written from TickStarOrientation in the PrepareWorker prefix (writes made here get erased by
    // the worker copy-back). Leaving star orientation any other way (game mode buttons, keybinds, MMU,
    // trim) is noticed by the per-tick state check and releases the hold without fighting it.
    public static void ToggleOrientToStar(int hip) {
        Vehicle? vehicle = Program.ControlledVehicle;
        if(vehicle == null || hip <= 0)
            return;

        if(IsOrientedToStar(hip)) {
            DefaultCategory.Log.Info($"[OhMyStars] ToggleOrientToStar disengage vehicle={vehicle.Id} hip={hip}");
            _orientedVehicles.Remove(vehicle);
            _pendingDisengage.Add(vehicle);
            return;
        }

        bool alreadyOriented = _orientedVehicles.ContainsKey(vehicle);
        _orientedVehicles[vehicle] = hip;
        _pendingDisengage.Remove(vehicle);
        DefaultCategory.Log.Info($"[OhMyStars] ToggleOrientToStar engage vehicle={vehicle.Id} hip={hip} (alreadyOriented={alreadyOriented})");
    }

    private static void ApplyStarOrientation(Vehicle vehicle, int hip) {
        if(hip <= 0 || vehicle == null)
            return;

        double3 starDirEcl;
        // The vessel is what gets rotated (and what the navball shows), so it is the observer.
        Camera? camera = Program.GetMainCamera();
        double3 observerPositionEcl = vehicle.GetPositionEcl();
        double3 observerPc = observerPositionEcl * GameStarSpace.ParsecsPerMeter;
        double observerSunDistanceSq = observerPc.X * observerPc.X + observerPc.Y * observerPc.Y + observerPc.Z * observerPc.Z;
        double hideRadius = GameStarSpace.OutsideSolarSystemPc;
        bool observerInSolarSystem = observerSunDistanceSq <= hideRadius * hideRadius;

        if(camera != null && SkyCulturesRenderer.TryGetGameBodyVectorFrom(hip, camera, vehicle, out double3 bodyVector)) {
            // Stars that exist as game bodies (Sol, Alpha Centauri, Barnard's Star, Tau Ceti, ...) are
            // oriented toward their real in-game position; no fixed-star alignment applies.
            double bodyDistance = VectorMath.Length(bodyVector);
            if(bodyDistance <= 1e-6)
                return;

            starDirEcl = bodyVector / bodyDistance;
        } else if(SkyCulturesRenderer.IsCentralStar(hip) && observerInSolarSystem) {
            // The central star sits at the ecliptic origin, so the direction to it from the observer is
            // just the negative of the observer's own (exact) position - no fixed-star alignment applies.
            double observerDistance = VectorMath.Length(observerPositionEcl);
            if(observerDistance <= 1e-6)
                return;

            starDirEcl = -observerPositionEcl / observerDistance;
        } else {
            // The direction is shifted for the vessel position using the game's 3D star model
            // (Sol included once the vessel has left the solar system).
            if(!SkyCulturesRenderer.TryGetStarDirectionFrom(hip, observerPc, out double3 rawDir))
                return;

            starDirEcl = StellariumRenderer.ApplyAlignment(rawDir);
            double len = VectorMath.Length(starDirEcl);
            if(len <= 1e-12)
                return;
            starDirEcl /= len;
        }

        // In KSA, VehicleReferenceFrame.EclBody is the ecliptic body-reference frame,
        // which relates to Ecliptic (CCE) coordinates via BODY2UPFRAME (negating Y and Z).
        // For EclBody, Euler angles (roll, yaw, pitch) map to unit forward as:
        // forward vector = (cos(pitch)*cos(yaw), sin(pitch), -cos(pitch)*sin(yaw)).
        // Since starDirEcl in EclBody coordinates is (starDirEcl.X, -starDirEcl.Y, -starDirEcl.Z),
        // we can solve directly for pitch and yaw:
        double dx = starDirEcl.X;
        double dy = -starDirEcl.Y;
        double dz = -starDirEcl.Z;

        double pitch = Math.Asin(Math.Clamp(dy, -1.0, 1.0));
        double yaw = Math.Atan2(-dz, dx);
        double roll = 0.0;

        // Kittens face along body +X like regular vehicles, but their body up axis is -Z instead of
        // +Z (see KittenServoPrecomp/PoseIntegratorCallbacks: KittenBodyForwardAxisBody=+X,
        // KittenBodyUpAxisBody=-Z). So for kittens build a look-at frame with -Z up instead and
        // convert it back to EclBody euler angles using the game's own helpers.
        if(vehicle is KittenEva) {
            double3 fwd = new double3(dx, dy, dz);
            double3 upHint = new double3(0.0, 0.0, -1.0);
            double3 right = double3.Cross(upHint, fwd);
            double rightLen = VectorMath.Length(right);
            if(rightLen <= 1e-12) {
                // Star is along the up hint; yaw straight at it with a zeroed-out right axis.
                pitch = -Math.Sign(dz) * Math.PI / 2.0;
                right = double3.UnitX;
            } else {
                right /= rightLen;
            }
            double3 up = double3.Cross(fwd, right);
            doubleQuat desired2Frame = doubleQuat.CreateFromRotationMatrix(new double4x4(
                fwd.X, fwd.Y, fwd.Z, 0.0,
                right.X, right.Y, right.Z, 0.0,
                up.X, up.Y, up.Z, 0.0,
                0.0, 0.0, 0.0, 1.0));
            double3 euler = VehicleReferenceFrame.EclBody.QuaternionToEulerAngles(desired2Frame);
            roll = euler.X;
            yaw = euler.Y;
            pitch = euler.Z;
        }

        vehicle.FlightComputer.AttitudeMode = FlightComputerAttitudeMode.Auto;
        vehicle.FlightComputer.AttitudeFrame = VehicleReferenceFrame.EclBody;
        vehicle.FlightComputer.AttitudeTrackTarget = FlightComputerAttitudeTrackTarget.Custom;
        vehicle.FlightComputer.CustomAttitudeTarget = new double3(roll, yaw, pitch);
        _appliedStates[vehicle] = ReadAppliedState(vehicle);
    }

    internal static AppliedFlightState ReadAppliedState(Vehicle vehicle) {
        FlightComputer flightComputer = vehicle.FlightComputer;
        return new AppliedFlightState {
            AttitudeMode = flightComputer.AttitudeMode,
            AttitudeFrame = flightComputer.AttitudeFrame,
            AttitudeTrackTarget = flightComputer.AttitudeTrackTarget,
            CustomAttitudeTarget = flightComputer.CustomAttitudeTarget
        };
    }

    internal static bool MatchesAppliedState(AppliedFlightState live, AppliedFlightState applied) {
        return live.AttitudeMode == applied.AttitudeMode
            && live.AttitudeFrame == applied.AttitudeFrame
            && live.AttitudeTrackTarget == applied.AttitudeTrackTarget
            && live.CustomAttitudeTarget.X == applied.CustomAttitudeTarget.X
            && live.CustomAttitudeTarget.Y == applied.CustomAttitudeTarget.Y
            && live.CustomAttitudeTarget.Z == applied.CustomAttitudeTarget.Z;
    }

    // Per-tick driver, called from the Vehicle.PrepareWorker prefix: the only window in which the
    // flight computer may be written (anything written elsewhere is overwritten by the worker
    // copy-back). A disengage restores the previous mode if the mod's hold is still intact. If the
    // live flight computer no longer matches what the mod last wrote, the player or game took over
    // attitude control, so the hold is released without fighting that change. Otherwise the star
    // hold is (re)applied, taking the pre-hold snapshot on the first tick.
    public static void TickStarOrientation(Vehicle vehicle) {
        if(vehicle == null)
            return;

        if(_pendingDisengage.Contains(vehicle)) {
            bool intact = _appliedStates.TryGetValue(vehicle, out AppliedFlightState? pendingApplied)
                && MatchesAppliedState(ReadAppliedState(vehicle), pendingApplied);
            ReleaseHold(vehicle, restorePrevious: intact);
            return;
        }

        if(!_orientedVehicles.TryGetValue(vehicle, out int hip) || hip <= 0)
            return;

        if(_appliedStates.TryGetValue(vehicle, out AppliedFlightState? applied)) {
            AppliedFlightState live = ReadAppliedState(vehicle);
            if(!MatchesAppliedState(live, applied)) {
                string snapshotRate = _previousAttitudeModes.TryGetValue(vehicle, out PreviousAttitudeMode? snap)
                    ? $"{snap.CustomAttitudeTarget} (snapshot track={snap.AttitudeTrackTarget})"
                    : "none";
                DefaultCategory.Log.Info($"[OhMyStars] Star orientation released by external attitude change vehicle={vehicle.Id} " +
                    $"expected mode={applied.AttitudeMode} frame={applied.AttitudeFrame} track={applied.AttitudeTrackTarget} " +
                    $"live mode={live.AttitudeMode} frame={live.AttitudeFrame} track={live.AttitudeTrackTarget} " +
                    $"live custom={live.CustomAttitudeTarget} snapshot custom={snapshotRate} " +
                    $"body rates={vehicle.BodyRates} integrals={vehicle.FlightComputer.ErrorAngleIntegrals}");
                ReleaseHold(vehicle, restorePrevious: false);
                return;
            }
        } else if(!_previousAttitudeModes.ContainsKey(vehicle)) {
            _previousAttitudeModes[vehicle] = SnapshotAttitudeMode(vehicle);
        }

        ApplyStarOrientation(vehicle, hip);
    }

    public static bool TryGetStarPointer(out int hip, out double3? catalogDirection,
        out float2 windowPosition, out float2 windowSize) {
        hip = 0;
        catalogDirection = null;
        windowPosition = _windowPosition;
        windowSize = _windowSize;
        if(!_showWindow || !_showStarPointer)
            return false;
        if(_display == WindowDisplay.DeepSky) {
            if(!DeepSkyView.TryGetSelectedDirection(out double3 direction))
                return false;
            catalogDirection = direction;
            return true;
        }
        if(_display is not (WindowDisplay.Information or WindowDisplay.Multi))
            return false;
        hip = _selectedStarHip;
        return hip > 0;
    }

    // Screen rect currently occupied by the mod's own window, so the navball marker can hide
    // when it is covered by this window (it renders above the navball like the marker does).
    public static bool TryGetWindowRect(out float2 windowPosition, out float2 windowSize) {
        windowPosition = _windowPosition;
        windowSize = _windowSize;
        return _showWindow;
    }

    private static void DrawSpectrumInformationValue(string spectralType) {
        float2 rowPosition = ImGui.GetCursorScreenPos();
        ConsoleWidgets.BeginRow("Spectral");
        float2 valuePosition = ImGui.GetCursorScreenPos();

        ImGui.SetCursorScreenPos(new float2(
            rowPosition.X + ImGui.CalcTextSize("Spectral ").X + 8f,
            rowPosition.Y));
        if(ImGui.SmallButton("(Legend)")) {
            OpenSpectrumLegend();
        }

        ImGui.SetCursorScreenPos(valuePosition);
        ImGui.Text(string.IsNullOrWhiteSpace(spectralType) ? "N/A" : spectralType);
        ConsoleWidgets.EndRow();
    }

    private static void DrawSpectrumLegend() {
        if(ImGui.Button("Back")) {
            _display = _spectrumLegendReturnTab;
            return;
        }

        ImGui.Separator();
        ConsoleWidgets.RegionHeader("Spectral Type");
        ImGui.Separator();
        DrawWrappedText("Classifies a star by surface temperature and color.");
        ImGui.NewLine();
        DrawWrappedText("O: Blue; hottest, at least 30,000 K.");
        DrawWrappedText("B: Blue-white; 10,000 to 30,000 K.");
        DrawWrappedText("A: White; 7,500 to 10,000 K.");
        DrawWrappedText("F: Yellow-white; 6,000 to 7,500 K.");
        DrawWrappedText("G: Yellow; 5,200 to 6,000 K. The Sun is G2.");
        DrawWrappedText("K: Orange; 3,700 to 5,200 K.");
        DrawWrappedText("M: Red; below 3,700 K.");
        ImGui.NewLine();
        DrawWrappedText("Other types: L, T, and Y describe progressively cooler brown dwarfs. C and S are cool carbon-rich stars. W or WR identifies hot Wolf-Rayet stars with strong stellar winds.");
        ImGui.NewLine();

        ImGui.Separator();
        ConsoleWidgets.RegionHeader("Digit");
        ImGui.Separator();
        DrawWrappedText("The digit after the letter refines temperature within that class. 0 is hotter and 9 is cooler.");

        ImGui.NewLine();
        ImGui.Separator();
        ConsoleWidgets.RegionHeader("Luminosity Class");
        ImGui.Separator();
        DrawWrappedText("Roman numerals describe luminosity class. I is a supergiant, III a giant, IV a subgiant, and V a main-sequence dwarf.");
        ImGui.NewLine();
        DrawWrappedText("0 / Ia-0 / Ia+: Hypergiants or extremely luminous supergiants");
        DrawWrappedText("Ia: Luminous supergiants");
        DrawWrappedText("Iab: Intermediate-luminosity supergiants");
        DrawWrappedText("Ib: Less luminous supergiants");
        DrawWrappedText("II: Bright giants");
        DrawWrappedText("III: Giants");
        DrawWrappedText("IV: Subgiants");
        DrawWrappedText("V: Main-sequence dwarfs");
        DrawWrappedText("sd / VI: Subdwarfs");
        DrawWrappedText("D / VII: White dwarfs");
        ImGui.NewLine();

        ImGui.Separator();
        ConsoleWidgets.RegionHeader("Prefixes and Suffixes");
        ImGui.Separator();
        DrawWrappedText("Prefixes and suffixes add details (a few examples)");
        DrawWrappedText("He Wk: Weak helium lines");
        DrawWrappedText("m: Metal-rich spectra");
        DrawWrappedText("n: Broadening of spectral lines due to rapid rotation");
        DrawWrappedText("p: Peculiar spectra");
        DrawWrappedText("v / var: Variable spectra");
        ImGui.NewLine();
    }

    private static void DrawWrappedText(string text) {
        float wrapPosition = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;
        ImGui.PushTextWrapPos(wrapPosition);
        ImGui.Text(text);
        ImGui.PopTextWrapPos();
    }

    private static int FindConstellationIndex(IReadOnlyList<ConstellationInformation> constellations, string? id) {
        for(int index = 0; index < constellations.Count; index++) {
            if(constellations[index].Id == id)
                return index;
        }

        return -1;
    }

    private static int FindSkyCultureIndexByName(string name) {
        IReadOnlyList<SkyCulture> skyCultures = SkyCulturesRenderer.SkyCultures;
        for(int index = 0; index < skyCultures.Count; index++) {
            if(string.Equals(skyCultures[index].Name, name, StringComparison.OrdinalIgnoreCase))
                return index;
        }

        return -1;
    }

    private static int FindStarIndex(IReadOnlyList<StarInformation> stars, int hip) {
        for(int index = 0; index < stars.Count; index++) {
            if(stars[index].Hip == hip)
                return index;
        }

        return -1;
    }

    // Selects the given star and the constellation containing it in the Information tab.
    private static void SelectStar(IReadOnlyList<ConstellationInformation> constellations, int hip) {
        foreach(ConstellationInformation constellation in constellations) {
            if(FindStarIndex(constellation.Stars, hip) >= 0) {
                _selectedConstellationId = constellation.Id;
                _selectedStarHip = hip;
                return;
            }
        }
    }

    private static void DrawInformationValue(string label, string value) {
        ConsoleWidgets.BeginRow(label);
        ImGui.Text(string.IsNullOrWhiteSpace(value) ? "N/A" : value);
        ConsoleWidgets.EndRow();
    }

    private static void DrawInformationValueWithHelp(string label, string value, string helpText) {
        float2 rowPosition = ImGui.GetCursorScreenPos();
        ConsoleWidgets.BeginRow(label);
        float2 valuePosition = ImGui.GetCursorScreenPos();

        ImGui.SetCursorScreenPos(new float2(
            rowPosition.X + ImGui.CalcTextSize(label).X + 8f,
            rowPosition.Y));
        ImGui.Text("(?)");
        if(ImGui.IsItemHovered(ImGuiHoveredFlags.None)) {
            ConsoleWidgets.Tooltip(helpText);
        }

        ImGui.SetCursorScreenPos(valuePosition);
        ImGui.Text(string.IsNullOrWhiteSpace(value) ? "N/A" : value);
        ConsoleWidgets.EndRow();
    }

    private static void DrawAlignmentAxisRow(
        string rowLabel,
        string idPrefix,
        string tooltip,
        Func<float> getValue,
        Action<float> setValue) {

        float value = getValue();
        bool changed = false;

        ImGui.Text(rowLabel);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(100f);
        if(ImGui.InputFloat("##" + idPrefix, ref value, 0f, 0f, "%.2f", ImGuiInputTextFlags.None)) {
            changed = true;
        }
        ImGui.SameLine();
        if(ConsoleWidgets.Button("-0.01", idPrefix + "Minus001", default)) {
            value -= 0.01f;
            changed = true;
        }
        ImGui.SameLine();
        if(ConsoleWidgets.Button("-0.1", idPrefix + "Minus01", default)) {
            value -= 0.1f;
            changed = true;
        }
        ImGui.SameLine();
        if(ConsoleWidgets.Button("+0.1", idPrefix + "Plus01", default)) {
            value += 0.1f;
            changed = true;
        }
        ImGui.SameLine();
        if(ConsoleWidgets.Button("+0.01", idPrefix + "Plus001", default)) {
            value += 0.01f;
            changed = true;
        }

        if(changed) {
            setValue(value);
            SaveSettings();
        }
    }

    // Color picker row: a ColorEdit3 swatch that opens ImGui's full color picker popup (hue
    // bar/wheel plus RGB/HSV/hex inputs). NoInputs hides the inline per-channel float boxes so
    // only the swatch shows; the picker popup still provides them.
    private static void DrawColorEditRow(
        string rowLabel,
        string idPrefix,
        Func<float3> getColor,
        Action<float3> setColor) {

        float3 color = getColor();
        ConsoleWidgets.BeginRow(rowLabel);
        if(ImGui.ColorEdit3(new ImString("##" + idPrefix), ref color, ImGuiColorEditFlags.NoInputs)) {
            setColor(color);
        }
        ConsoleWidgets.EndRow();
    }

    private static string? GetSettingsFilePath() {
        return ModPaths.Combine(SettingsFileName);
    }

    private static Dictionary<string, string> ReadSettingsFile(string settingsPath) {
        Dictionary<string, string> values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach(string rawLine in File.ReadAllLines(settingsPath)) {
            string line = rawLine.Trim();
            if(line.Length == 0 || line.StartsWith(";", StringComparison.Ordinal) ||
               line.StartsWith("#", StringComparison.Ordinal) || line.StartsWith("[", StringComparison.Ordinal)) {
                continue;
            }

            int separatorIndex = line.IndexOf('=');
            if(separatorIndex <= 0) {
                continue;
            }

            string key = line[..separatorIndex].Trim();
            string value = line[(separatorIndex + 1)..].Trim();
            values[key] = value;
        }

        return values;
    }

    private static bool ReadBool(Dictionary<string, string> values, string key, bool defaultValue) {
        if(values.TryGetValue(key, out string? rawValue) && bool.TryParse(rawValue, out bool parsed)) {
            return parsed;
        }

        return defaultValue;
    }

    private static WindowDisplay ReadTab(Dictionary<string, string> values, string key, WindowDisplay defaultValue) {
        if(values.TryGetValue(key, out string? rawValue) &&
           Enum.TryParse(rawValue, ignoreCase: true, out WindowDisplay parsed)) {
            return NormalizeTab(parsed);
        }

        return defaultValue;
    }

    internal static void OpenMultipleStarHelp() => _display = WindowDisplay.MultiHelp;

    internal static void CloseMultipleStarHelp() => _display = WindowDisplay.Multi;

    internal static void OpenSpectrumLegend() {
        _spectrumLegendReturnTab = _display == WindowDisplay.Multi ? WindowDisplay.Multi : WindowDisplay.Information;
        _display = WindowDisplay.SpectrumLegend;
    }

    // Informational sub-views are persisted as their parent tabs.
    private static WindowDisplay NormalizeTab(WindowDisplay display) {
        return display switch {
            WindowDisplay.SpectrumLegend => WindowDisplay.Information,
            WindowDisplay.MultiHelp => WindowDisplay.Multi,
            _ => display
        };
    }

    private static WindowDisplay GetPersistableTab() {
        return _display == WindowDisplay.SpectrumLegend ? _spectrumLegendReturnTab : NormalizeTab(_display);
    }

    private static float ReadFloat(Dictionary<string, string> values, string key, float defaultValue) {
        if(values.TryGetValue(key, out string? rawValue) &&
           float.TryParse(rawValue, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out float parsed)) {
            return parsed;
        }

        return defaultValue;
    }

    private static int ReadInt(Dictionary<string, string> values, string key, int defaultValue) {
        if(values.TryGetValue(key, out string? rawValue) &&
           int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)) {
            return parsed;
        }

        return defaultValue;
    }
}
