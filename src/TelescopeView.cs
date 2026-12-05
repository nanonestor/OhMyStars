using Brutal.ImGuiApi;
using Brutal.Numerics;
using Core;
using HarmonyLib;
using KSA;
using System.Globalization;
using System.Reflection.Emit;

namespace OhMyStars;

// Telescope tab + secondary-viewport camera for the Hubble tube part
// (HubbleTube_Prefab_MainTube, see parts/hubble). Activation drives the
// part's stock PowerConsumer. The game's update loop also bills the stabilizer's
// 0.5 kW through that consumer without changing the telescope switch. The view uses
// the stock secondary-viewport lease (the docking-camera mechanism) with the
// camera aimed along the fore connector = telescope boresight.
internal static class TelescopeView {

    public static bool shouldStabilize = false;
    private const float StabilizeWatts = 500f;
    private const string PartTemplateId = "HubbleTube_Prefab_MainTube";
    private const string BoresightConnectorId = "_connector1";

    private sealed class ViewportOwner : IViewportOwner {
    }

    private static readonly ViewportOwner Owner = new();

    // Zoom presets: label + field of view. ~50 degrees is the default game
    // camera, so 20 degrees reads as roughly 2.5x and so on.
    private static readonly (string Label, float FovDegrees, float zoomMultiple)[] ZoomLevels = {
        ("1x (50\u00b0)", 50f, 1f),
        ("2.5x (20\u00b0)", 20f, 2.5f),
        ("5x (10\u00b0)", 10f, 5f),
        ("10x (5\u00b0)", 5f, 10f),
        ("25x (2\u00b0)", 2f, 25f),
        ("50x (1\u00b0)", 1f, 50f),
        ("100x (0.5\u00b0)", 0.5f, 100f),
        ("200x (0.25\u00b0)", 0.25f, 200f),
        ("300x (0.167\u00b0)", 0.167f, 300f),
        ("400x (0.125\u00b0)", 0.125f, 400f)
    };

    private static readonly (string label, int index, bool flipHorizontal, bool flipVertical)[] TelescopeType =
    {
        ("No image flip", 0, false, false),
        ("Telescope standard / straight through", 1, true, true),
        ("Telescope w/ star diagonal vertical", 2, true, false),
        ("Telescope w/ star diagonal horizontal", 3, false, true),
        
    };

    private static bool drawCrosshair = false;
    private static int _zoomIndex = 3;
    // private static int _telescopeTypeIndex = 0;
    private static bool _viewportClaimFailed;

    // Viewport size: the base edge length in pixels, scaled by the multiplier the size dropdown
    // selects. The selection is stored regardless of whether the viewport currently exists and is
    // applied when it gets claimed, or immediately when it is already open.
    private const int BaseViewportSizePixels = 600;
    private static readonly float[] ViewportSizeMultipliers = { 0.5f, 0.75f, 1f, 1.25f, 1.5f, 1.75f, 2f };
    private static int _viewportSizeIndex = 2; // 1.0x
    private const string ViewportWindowName = "Telescope##OhMyStarsTelescope";
    private static int2 ViewportSizePixels {
        get {
            int edge = (int)MathF.Round(BaseViewportSizePixels * ViewportSizeMultipliers[_viewportSizeIndex]);
            return new int2(edge, edge);
        }
    }

    // The game derives the render-target size from the ImGui window's content region every frame
    // (GameViewport.SettleContentSize re-requests the content size after it stabilizes), so a bare
    // RequestResize only holds for a frame. The ImGui window itself must be resized: the target
    // content size plus the window decorations (padding and title bar).
    private static void ApplyViewportSize(IGameViewport viewport) {
        int2 target = ViewportSizePixels;
        viewport.RequestResize(target);
        float2 windowSize = new float2(
            target.X + ImGui.GetStyle().WindowPadding.X * 2f,
            target.Y + ImGui.GetStyle().WindowPadding.Y * 2f + ImGui.GetFrameHeight());
        ImGui.SetWindowSize(ViewportWindowName, in windowSize, ImGuiCond.Always);
    }

    // True while the telescope crosshair is live-picking, so background overlays keep collecting
    // pick targets even when mouse clicking is disabled.
    internal static bool CrosshairPicking => TelescopePresent && IsActive && IsPowered && drawCrosshair;

    internal static bool TelescopePresent { get; private set; }

    private static Vehicle? _vehicle;
    private static Part? _part;
    private static PowerConsumer? _consumer;
    private static volatile PowerConsumer? _powerConsumer;
    private static Part.Connector? _boresight;
    private static KeyframeAnimationModule? _doorAnimation;

    internal static bool IsActive => _consumer is { LightIsActive: true };

    private static bool IsPowered => _consumer?.IsSwitchedOn() ?? false;

    internal static void ApplyPatches(Harmony harmony) {
        harmony.CreateClassProcessor(typeof(PowerUpdatePatch)).Patch();
        harmony.CreateClassProcessor(typeof(PowerSavePatch)).Patch();
    }

    private static bool UsesStabilizerPower(PowerConsumer consumer) =>
        shouldStabilize && consumer == _powerConsumer &&
        consumer.Parent.Tree?.OwningVehicle is Vehicle vehicle && vehicle == Program.ControlledVehicle;

    private static bool ConsumerRequested(PowerConsumer consumer) =>
        consumer.LightIsActive || UsesStabilizerPower(consumer);

    private static Watts ConsumerDraw(PowerConsumer consumer) {
        if(!UsesStabilizerPower(consumer))
            return consumer.Consumed;
        return consumer.LightIsActive ? consumer.Consumed + StabilizeWatts : new Watts(StabilizeWatts);
    }

    private static Joules ConsumerEnergy(PowerConsumer consumer, double seconds) =>
        ConsumerDraw(consumer).Integrate(seconds);

    [HarmonyPatch(typeof(PowerConsumer), nameof(PowerConsumer.UpdateModules))]
    private static class PowerUpdatePatch {
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) {
            var switchField = AccessTools.Field(typeof(PowerConsumer), nameof(PowerConsumer.LightIsActive));
            var drawField = AccessTools.Field(typeof(PowerConsumer), nameof(PowerConsumer.Consumed));
            var requestedMethod = AccessTools.Method(typeof(TelescopeView), nameof(ConsumerRequested));
            var integrateMethod = AccessTools.Method(typeof(Watts), nameof(Watts.Integrate));
            var energyMethod = AccessTools.Method(typeof(TelescopeView), nameof(ConsumerEnergy));
            int switches = 0;
            int draws = 0;
            int integrations = 0;
            foreach(CodeInstruction instruction in instructions) {
                if(instruction.LoadsField(switchField)) {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = requestedMethod;
                    switches++;
                }
                else if(instruction.opcode == OpCodes.Ldflda && Equals(instruction.operand, drawField)) {
                    instruction.opcode = OpCodes.Nop;
                    instruction.operand = null;
                    draws++;
                }
                else if(instruction.Calls(integrateMethod)) {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = energyMethod;
                    integrations++;
                }
                yield return instruction;
            }
            if(switches != 1 || draws != 1 || integrations != 1)
                throw new InvalidOperationException("PowerConsumer.UpdateModules no longer has the expected power switch and draw fields.");
        }
    }

    // The consumer's active state includes stabilization, but its saved switch represents the telescope.
    [HarmonyPatch(typeof(PowerConsumer), nameof(PowerConsumer.GetSaveData))]
    private static class PowerSavePatch {
        private static void Postfix(PowerConsumer __instance, ModuleBase.SaveDataBase? __result) {
            if(__instance == _powerConsumer && !__instance.LightIsActive &&
               __result is PowerConsumer.SaveData data)
                data.Active = false;
        }
    }

    private static KeyframeAnimationModule.DeploymentState DoorState {
        get {
            if(_doorAnimation == null || _part?.Tree == null ||
               !_part.Tree.States.TryGetTypeList(out ModuleStateful<KeyframeAnimationModule,
                   KeyframeAnimationModule.State, EmptyStruct, EmptyStruct>.StateList? states)) {
                return KeyframeAnimationModule.DeploymentState.Deployed; // no door animation: act as always open
            }
            return states.GetModuleAndState(_doorAnimation).State.DeploymentState;
        }
    }

    // Runs every frame (also while the mod window is closed) to keep the
    // viewport in sync with the part and vehicle state.
    internal static void Update() {
        FindTelescope();
        _powerConsumer = _consumer;

        if(!TelescopePresent) {
            ReleaseViewport();
            return;
        }

        // The aperture door follows the telescope state: open while active,
        // shut otherwise. The game's animation module does the movement.
        if(_doorAnimation != null) {
            _doorAnimation.TimeGoal = IsActive ? _doorAnimation.Shared.Duration : 0f;
        }

        if(!IsActive) {
            ReleaseViewport();
            return;
        }

        if(ViewportRegistry.TryGetOwned(Owner, out IGameViewport? viewport)) {
            if(!viewport.Visible) {
                // The user closed the viewport window: treat it as deactivation.
                Deactivate();
                return;
            }
            viewport.FixedController.DockingConnector = _boresight;
            viewport.GetCamera().SetFieldOfView(ZoomLevels[_zoomIndex].FovDegrees);
        }
        else if(DoorState == KeyframeAnimationModule.DeploymentState.Deployed) {
            // The view opens once the aperture door has finished opening.
            ClaimViewport();
        }
    }

    private static void FindTelescope() {
        _vehicle = null;
        _part = null;
        _consumer = null;
        _boresight = null;
        _doorAnimation = null;
        TelescopePresent = false;

        if(Program.EditorFlag || !Program.IsControlledVehicleActive) {
            return;
        }
        Vehicle? vehicle = Program.ControlledVehicle;
        if(vehicle == null) {
            return;
        }

        foreach(Part part in vehicle.Parts.Parts) {
            if(part.Template?.Id != PartTemplateId) {
                continue;
            }
            Span<PowerConsumer> consumers = part.Modules.Get<PowerConsumer>();
            if(consumers.IsEmpty) {
                return; // part predates the telescope game data
            }
            _vehicle = vehicle;
            _part = part;
            _consumer = consumers[0];
            Span<KeyframeAnimationModule> animations = part.Modules.Get<KeyframeAnimationModule>();
            if(!animations.IsEmpty) {
                _doorAnimation = animations[0];
            }
            foreach(Part.Connector connector in part.Connectors) {
                if(connector.Id == BoresightConnectorId) {
                    _boresight = connector;
                    break;
                }
            }
            TelescopePresent = true;
            return;
        }
    }

    internal static void Activate() {
        if(_consumer == null) {
            return;
        }
        _consumer.LightIsActive = true;
        // The viewport is claimed by Update() once the aperture door opens.
    }

    internal static void Deactivate() {
        if(_consumer != null) {
            _consumer.LightIsActive = false;
        }
        ReleaseViewport();
    }

    private static void ClaimViewport() {
        if(_vehicle == null) {
            return;
        }
        if(!ViewportRegistry.TryClaimSecondaryViewport(Owner, out IGameViewport? viewport)) {
            _viewportClaimFailed = true;
            return;
        }
        _viewportClaimFailed = false;
        viewport.SetVisible(inValue: true);
        viewport.SetResizeAllowed(true);
        ApplyViewportSize(viewport);
        viewport.SetCameraMode(CameraMode.Fixed);
        viewport.FixedController.Camera.SetFollow(_vehicle, tidalLocking: true, changeControl: false);
        viewport.FixedController.DockingConnector = _boresight;
        // rotates the viewport 180 degrees using the Rotate arguments Rotate(double3 axis, float angle)
        //viewport.GetCamera().Rotate(new double3(0, 0, 0), angle: 180);
        viewport.GetCamera().SetFieldOfView(ZoomLevels[_zoomIndex].FovDegrees);
        viewport.SetName(ViewportWindowName);
    }

    private static void ReleaseViewport() {
        if(ViewportRegistry.TryGetOwned(Owner, out IGameViewport? viewport)) {
            viewport.FixedController.DockingConnector = null;
            ViewportRegistry.ReleaseSecondaryViewport(Owner);
        }
        _viewportClaimFailed = false;
    }

    // Sums every battery on the controlled vehicle using the game's module
    // state lists (the same data the stock part info window shows).
    internal static bool TryGetElectrical(out double chargeJoules, out double capacityJoules, out double drawWatts) {
        chargeJoules = 0.0;
        capacityJoules = 0.0;
        drawWatts = 0.0;
        if(_vehicle == null) {
            return false;
        }
        PartTree tree = _vehicle.Parts;
        foreach(Part part in tree.Parts) {
            foreach(Battery battery in part.Modules.Get<Battery>()) {
                capacityJoules += battery.MaximumCapacity.Value();
                chargeJoules += tree.Batteries.GetState(battery).Charge.Value();
            }
        }
        if(_consumer != null) {
            drawWatts = tree.PowerConsumers.GetState(_consumer).Consumed.Value();
        }
        return capacityJoules > 0.0;
    }

    internal static string FormatEnergy(double joules) {
        return $"{joules / 3.6e6:0.00} kWh";
    }

    internal static string FormatPower(double watts) {
        return watts >= 1000.0 ? $"{watts / 1000.0:0.00} kW" : $"{watts:0} W";
    }

    // Charge / draw readout shown in the Telescope tab above the activation button.
    internal static void DrawElectricalReadout() {
        if(!TelescopePresent || !TryGetElectrical(out double charge, out double capacity, out double draw)) {
            return;
        }
        string text = $"Charge {FormatEnergy(charge)} / {FormatEnergy(capacity)}";
        if(IsActive || shouldStabilize) {
            text += $"   Draw {FormatPower(draw)}";
        }
        ImGui.TextColored(in ConsoleStyle.TextMuted, text);
    }

    internal static void Draw() {
        if(!TelescopePresent) {
            ImGui.TextColored(in ConsoleStyle.TextMuted,
                "No telescope part on the controlled vehicle.");
            return;
        }

        DrawElectricalReadout();

        bool active = IsActive;
        if (OhMyStarsWindow.DrawCustomButton("Telescope Main Power", active)) {
            if(active) {
                Deactivate();
            }
            else {
                Activate();
            }
        }

        if(active && !IsPowered) {
            ImGui.TextColored(in ConsoleStyle.Pending,
                "Insufficient electrical power - telescope is not operating.");
        }
        if(active && _viewportClaimFailed) {
            ImGui.TextColored(in ConsoleStyle.Pending,
                "No camera viewport is available (close a docking camera and reactivate).");
        }
        if(_doorAnimation != null) {
            string doorText = DoorState switch {
                KeyframeAnimationModule.DeploymentState.Deployed => "Aperture door: open",
                KeyframeAnimationModule.DeploymentState.Deploying => "Aperture door: opening...",
                KeyframeAnimationModule.DeploymentState.Retracting => "Aperture door: closing...",
                _ => "Aperture door: closed",
            };
            ImGui.TextColored(in ConsoleStyle.TextMuted, doorText);
        }

        OhMyStarsWindow.DrawThickSeparator();

        int zoomIndex = _zoomIndex;
        ImGui.SetNextItemWidth(ImGui.CalcTextSize("100x (0.5\u00b0)").X * 2f);
        if(ImGui.BeginCombo("Zoom", ZoomLevels[zoomIndex].Label)) {
            for(int i = 0; i < ZoomLevels.Length; i++) {
                if(ImGui.Selectable(ZoomLevels[i].Label, i == zoomIndex)) {
                    _zoomIndex = i;
                }
            }
            ImGui.EndCombo();
        }

        // Viewport size multiplier: always drawn so the stored selection applies whenever the
        // viewport gets made, and resizes it live when it is already open.
        string SizeLabel(int index) => ViewportSizeMultipliers[index].ToString("0.##", CultureInfo.InvariantCulture) + "x";
        if(ImGui.BeginCombo("Viewport size", SizeLabel(_viewportSizeIndex))) {
            for(int i = 0; i < ViewportSizeMultipliers.Length; i++) {
                if(ImGui.Selectable(SizeLabel(i), i == _viewportSizeIndex) && _viewportSizeIndex != i) {
                    _viewportSizeIndex = i;
                    if(ViewportRegistry.TryGetOwned(Owner, out IGameViewport? sizedViewport))
                        ApplyViewportSize(sizedViewport);
                }
            }
            ImGui.EndCombo();
        }
        // Makes a button to toggle the telescope viewport crosshair using the mod's special button maker
        if (OhMyStarsWindow.DrawCustomButton("Crosshair", drawCrosshair)) 
            drawCrosshair = !drawCrosshair;

        // Toggles Stabilize, which the vehicle prefix applies each tick to small residual rotation rates.
        if (OhMyStarsWindow.DrawCustomButton("Stabilize", shouldStabilize)) {
            shouldStabilize = !shouldStabilize;

        }
        if (ImGui.IsItemHovered()) {
            ImGui.SetTooltip("Stabilize small residual rotation rates. Adds 0.5 kW of power draw.");
        }

        ImGui.Separator();
        ImGui.NewLine();
        DrawSelectedObjectReadout();
    }

    // Live feed of whichever object is currently selected for the window's content tab: the
    // selected star (Stars), the selected system primary (Multi) or the deep-sky object (Deep Sky).
    private static void DrawSelectedObjectReadout() {
        if(OhMyStarsWindow.ContentDisplay == OhMyStarsWindow.WindowDisplay.DeepSky) {
            DeepSkyView.DrawTelescopeReadout();
            return;
        }
        long selectedId = OhMyStarsWindow.ContentDisplay == OhMyStarsWindow.WindowDisplay.Multi
            ? MultipleStarView.SelectedPrimaryId ?? OhMyStarsWindow.SelectedOmsId ?? 0
            : OhMyStarsWindow.SelectedOmsId ?? 0;
        // Large heading (as the Stars tab draws it) plus the full identifier list.
        OhMyStarsWindow.DrawStarHeadingAndIdentifiers(selectedId);
    }

    // --- telescope viewport overlay -------------------------------------

    private static List<GameStarSpace.LoadedStar>? _starCache;
    private static int _starCacheCount = -1;

    // Draws the mod's sky overlays plus light-gathering boosted stars over
    // the telescope viewport window. Called after the main overlay pass.
    internal static void DrawViewportOverlay() {
        if(StarsEditWindow.VanillaMode || !TelescopePresent || !IsActive || !IsPowered) {
            return;
        }
        if(!ViewportRegistry.TryGetOwned(Owner, out IGameViewport? viewport) || !viewport.Visible) {
            return;
        }
        Camera camera = viewport.GetCamera();
        float2 origin = viewport.Position;
        float2 size = new float2(viewport.Size.X, viewport.Size.Y);
        if(size.X <= 0f || size.Y <= 0f) {
            return;
        }

        ImDrawListPtr drawList = ImGui.GetForegroundDrawList();
        float2 clipMax = origin + size;
        ImDrawListExtensions.PushClipRect(drawList, in origin, in clipMax, true);
        StellariumRenderer.OverlayOffsetOverride = origin;
        try {
            DrawBoostedStars(drawList, camera, origin);
            StellariumRenderer.DrawOverlaySet(drawList, camera, origin, size, interactive: false);
            // Crosshair mode runs after the overlay pass so the multi-system / deep-sky pick
            // targets it uses are the ones just collected in telescope-viewport coordinates.
            if(drawCrosshair)
                DrawCrosshairPick(drawList, viewport, camera, origin, size);
        }
        finally {
            StellariumRenderer.OverlayOffsetOverride = null;
            ImDrawListExtensions.PopClipRect(drawList);
        }

    }

    // Draw the crosshair at the center of the telescope viewport when enabled - the crosshair is
    // only drawn 25% of the viewport width and height. Whatever the window's content tab picks
    // with the mouse (stars, multi-system rings, or deep-sky objects / nebula outlines) is
    // continuously picked at the crosshair center. No name text is drawn here - the background
    // overlays already draw the selected object's name.
    private static void DrawCrosshairPick(ImDrawListPtr drawList, IGameViewport viewport, Camera camera, float2 origin, float2 size) {
        float2 center = origin + size * 0.5f;
        ImDrawListExtensions.AddLine(drawList, new float2(center.X, center.Y - size.Y * 0.125f), new float2(center.X, center.Y + size.Y * 0.125f), 0xFFFFFFFF);
        ImDrawListExtensions.AddLine(drawList, new float2(center.X - size.X * 0.125f, center.Y), new float2(center.X + size.X * 0.125f, center.Y), 0xFFFFFFFF);

        switch(OhMyStarsWindow.ContentDisplay) {
            case OhMyStarsWindow.WindowDisplay.Multi when MultipleStarView.ShowPrimaryRings:
                if(MultipleStarView.PickPrimary(center) is long primaryId)
                    OhMyStarsWindow.SetSelectedOmsStar(primaryId);
                break;
            case OhMyStarsWindow.WindowDisplay.DeepSky:
                if(DeepSkyView.PickObject(center) is long objectId)
                    DeepSkyView.SetSelectedFromPick(objectId);
                break;
            default:
                // Stars tab, or Multi with rings off: regular star picking.
                PickCenterStar(viewport, camera);
                break;
        }
    }

    // Find the star whose direction has the smallest angular separation from the telescope's forward direction.  This does not use the game's standard star information - it uses the mapped star data information that the mod loads as the reference which uses the same coordinates as the game's stars.
    // it does NOT use Gamestarspace's loaded star list.
    // similar to the mouse picker's SkyCulturesRenderer.TryPickStar(camera, center, radius, mouse, PickRadiusPx, out int hip, _canPick)
    private static void PickCenterStar(IGameViewport viewport, Camera camera) {
        // center use the vehicle's pointed to direction
        double3 forward = camera.GetForwardEcl().XYZ;
        // radius is the distance from the origin to the star sphere used to project catalog stars into screen space.
        double radius = 6;
        // the 'mouse value' is the viewport center in viewport-local coordinates (half width / half height).
        float2 mouse = new float2(viewport.Size.X / 2f, viewport.Size.Y / 2f);
        // PickRadiusPx is the maximum screen-space distance from the crosshair to a star's projected position.
        const float PickRadiusPx = 20;

        if(SkyCulturesRenderer.TryPickStarFaster(camera, forward, radius, mouse, PickRadiusPx, viewport, out int omsId, _ => true)) {
            // if the omsId was successfully picked and not 0 AND it's not already selected, update the selection.
            if(omsId != 0 && omsId != OhMyStarsWindow.SelectedOmsId) {
                OhMyStarsWindow.SetSelectedOmsStar(omsId);
            }
        }
    }

    // Light gathering: redraw the loaded star field brighter inside the
    // telescope view. Every star the game renders sub-pixel becomes a
    // visible dot, and bright stars get a soft glow.
    private static void DrawBoostedStars(ImDrawListPtr drawList, Camera camera, float2 offset) {
        InstancedStarTechnique? technique = GameStarSpace.GetTechnique();
        if(technique == null) {
            return;
        }
        int count = GameStarSpace.GetLoadedCount(technique);
        if(_starCache == null || count != _starCacheCount) {
            _starCache = GameStarSpace.GetLoadedStars(technique);
            _starCacheCount = count;
        }

        double3 observerPc = GameStarSpace.GetObserverPc(camera);
        double3 forward = camera.GetForwardEcl();
        // Cheap cone pre-filter: the full FOV as half-angle leaves margin for
        // the viewport aspect while skipping ~99% of the sky at high zoom.
        double cosLimit = Math.Cos(ZoomLevels[_zoomIndex].FovDegrees * (Math.PI / 180.0));
        double radius = StellariumRenderer.StarDistance;

        List<GameStarSpace.LoadedStar> stars = _starCache;
        for(int i = 0; i < stars.Count; i++) {
            GameStarSpace.LoadedStar star = stars[i];
            // uses the telescopeTypeIndex to determine the image orientation and makes the resulting viewport image that eventually gets made flipped on it's vertical and/or horizontal axis.
            //var telescopeType = TelescopeType[_telescopeTypeIndex];
            double3 direction = GameStarSpace.Shift(
                new double3(star.Direction.X, star.Direction.Y, star.Direction.Z),
                star.InverseParsecs, observerPc, out bool hidden);
            if(hidden || double3.Dot(direction, forward) < cosLimit) {
                continue;
            }
            float2 screen = camera.EgoToScreen(direction * radius);
            if(float.IsNaN(screen.X)) {
                continue;
            }
            float2 point = screen + offset;
            // if(!telescopeType.flipVertical) {
            //     point.Y = offset.Y * 2 - point.Y;
            // }
            // if(!telescopeType.flipHorizontal) {
            //     point.X = offset.X * 2 - point.X;
            // }

            // This appropriately scales the dot radius with star.Scale which is what the game's star information uses as the only factor for brightness/size.
            float dotRadius = 0.9f + star.Scale * 0.055f;

            // This adds a faint glow around stars brighter than magnitude 24 by drawing first a circle with a larger radius and low alpha, then drawing the solid star dot on top.
            if(star.Scale > 24) {
                ImDrawListExtensions.AddCircleFilled(drawList, in point, dotRadius * 2f,
                    new ImColor8(star.R, star.G, star.B, 36), 0);
            }
            // This actually draws the circle meant for the star
            ImDrawListExtensions.AddCircleFilled(drawList, in point, dotRadius,
                new ImColor8(star.R, star.G, star.B, 255), 0);
        }
    }
}
