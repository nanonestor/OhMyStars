using Brutal.ImGuiApi;
using Brutal.Logging;
using Brutal.Numerics;
using KSA;
using System;
using System.Collections.Generic;
using System.Text;
using static KSA.Rendering.Lighting.CascadedShadowSystem;

namespace OhMyStars;

internal unsafe static class StellariumRenderer {
    internal const double StarDistance = 19.5d;

    // While set, overlay projections target a secondary game viewport (the
    // telescope view) instead of the main ImGui viewport.
    internal static float2? OverlayOffsetOverride;

    public static bool showIAUConstellations = false;
    public static bool showStarNames = false;
    public static bool filterBySpectral = false;
    public static int spectralTypeMask = 0xFF;
    public static float spectralDistanceLightYears = 100f;
    public static bool showConstellations = true;
    public static bool showConstellationNames = true;
    public static bool showRaDecGrid = false;
    public static int decSpacingDegrees = 10;
    public static bool showRaMinuteBands = false;
    public static float gridLineThickness = 1f;

    public static float iauLineOpacity = 1f;
    public static float3 iauLineColor = new float3(1f, 1f, 1f);

    public static float constellationLineOpacity = 1f;
    public static float3 constellationLineColor = new float3(1f, 1f, 1f);

    // Fine-alignment rotation (degrees) to compensate for any residual offset vs. the game's star field
    public static float alignmentRotationXDegrees = 0f;
    public static float alignmentRotationYDegrees = 0f;
    public static float alignmentRotationZDegrees = 0f;

    // Star pointer appearance: a single line from the nearest window corner, or one line from each
    // of the two nearest corners; line color, and a rainbow override that cycles the color through
    // the spectrum over time.
    public static bool starPointerDualLines = false;
    public static float3 starPointerColor = new float3(1f, 1f, 0f);
    public static bool starPointerRainbow = false;

    // Seconds for the rainbow override to complete one full trip through the visible spectrum.
    private const double RainbowCycleSeconds = 4d;

    private static readonly List<CelestialOccluder> celestialOccluders = new();

    private readonly record struct CelestialOccluder(double3 Center, double Radius);

    public static double3 ApplyAlignment(double3 direction) {
        return StarDirectionConverter.ApplyFineAlignment(
            direction,
            alignmentRotationXDegrees,
            alignmentRotationYDegrees,
            alignmentRotationZDegrees);
    }

    public static float2 EgoToOverlayScreen(Camera camera, double3 position) {
        float2 screen = camera.EgoToScreen(position);
        if(OverlayOffsetOverride is float2 offset)
            return screen + offset;
        ImGuiViewport* viewport = ImGui.GetMainViewport();

        return viewport == null
            ? screen
            : screen + viewport->Pos;
    }

    public static ImColor8 ToLineColor(float3 color, float opacity) {
        byte r = (byte)(System.Math.Clamp(color.X, 0f, 1f) * 255f);
        byte g = (byte)(System.Math.Clamp(color.Y, 0f, 1f) * 255f);
        byte b = (byte)(System.Math.Clamp(color.Z, 0f, 1f) * 255f);
        byte a = (byte)(System.Math.Clamp(opacity, 0f, 1f) * 255f);
        return new ImColor8(r, g, b, a);
    }

    public static void Init() {
        IAUConstellationsRenderer.Init();
        SkyCulturesRenderer.Init();
        SkyMarkingsRenderer.Init();
    }

    public static void Draw() {
        if(StarsEditWindow.VanillaMode)
            return;

        Camera camera = Program.GetMainCamera();
        ImGuiViewport* viewport = ImGui.GetMainViewport();

        if(camera == null || viewport == null)
            return;

        ImDrawListPtr? draw_list = CreateWindow(viewport);
        if(draw_list == null)
            return;

        // CreateWindow has already called ImGui.Begin, so End must run even if the overlay throws;
        // otherwise ImGui reports "Missing End()" every frame.
        try {
            DrawOverlaySet(draw_list.Value, camera, viewport->Pos, viewport->Size, interactive: true);
        } catch(Exception ex) {
            ReportOverlayFailure(ex);
        } finally {
            ImGui.End();
        }

        StarPicker.DrawWindows();
    }

    private static bool _overlayFailureLogged;

    // Logged once so a persistent failure does not flood the log every frame.
    private static void ReportOverlayFailure(Exception ex) {
        if(_overlayFailureLogged)
            return;
        _overlayFailureLogged = true;
        DefaultCategory.Log.Warning($"[OhMyStars] Sky overlay draw failed: {ex}");
    }

    // The shared sky-overlay pass, drawn over the main view every frame and
    // reused by the telescope viewport (TelescopeView) with its own camera
    // and screen offset. Interactive extras (star pointer, navball marker,
    // mouse picking) only run on the main view.
    internal static void DrawOverlaySet(ImDrawListPtr drawList, Camera camera, float2 labelOrigin,
        float2 labelSize, bool interactive) {
        IParentBody? occluderRoot = GetOccluderRoot(camera.Following);
        if(occluderRoot is null) {
            celestialOccluders.Clear();
        } else {
            CollectCelestialOccluders(camera, occluderRoot);
        }

        // StarsEdit places stars at this fixed distance from the camera, so the overlays must use
        // the same camera-centered sphere to avoid a camera-offset parallax error.
        double3 center = double3.Zero;
        double radius = StarDistance;

        SkyLabelRenderer.Begin(labelOrigin, labelSize);
        SkyMarkingsRenderer.Draw(drawList, camera, center, radius);
        SkyCulturesRenderer.Draw(drawList, camera, center, radius, showConstellations, showConstellationNames, showStarNames);
        if(filterBySpectral)
            SkyCulturesRenderer.DrawSpectralTypes(drawList, camera, center, radius, spectralTypeMask, spectralDistanceLightYears);
        SkyCulturesRenderer.DrawSelectionMarker(drawList, camera, center, radius);

        if(showIAUConstellations)
            IAUConstellationsRenderer.Draw(drawList, camera, center, radius);

        if(interactive) {
            DrawStarPointer(drawList, camera, radius);
            NavballMarkerRenderer.Draw();
        }

        MultipleStarView.DrawOverlay(drawList, camera, center, radius);
        DeepSkyView.DrawOverlay(drawList, camera, center, radius);
        if(interactive)
            StarPicker.UpdateOverlay(drawList, camera, center, radius);
        SkyLabelRenderer.Draw(drawList);
    }

    private static void DrawStarPointer(ImDrawListPtr drawList, Camera camera, double radius) {
        if(!OhMyStarsWindow.TryGetStarPointer(out int hip, out double3? catalogDirection,
            out float2 windowPosition, out float2 windowSize))
            return;

        double3 position;
        // Stars that exist as real game bodies (Sol, Alpha Centauri, Barnard's Star, Tau Ceti, ...) are
        // targeted at their actual in-game position rather than the catalog sky direction.
        if(catalogDirection is double3 skyDirection) {
            position = ApplyAlignment(skyDirection) * radius;
        } else if(SkyCulturesRenderer.TryGetGameBodyEgo(hip, camera, out double3 bodyEgo)) {
            position = bodyEgo;
        } else if(SkyCulturesRenderer.IsCentralStar(hip) && !GameStarSpace.IsObserverOutsideSolarSystem(camera)) {
            return;
        } else {
            if(!SkyCulturesRenderer.TryGetStarDirection(hip, out double3 direction))
                return;

            position = ApplyAlignment(direction) * radius;
        }

        if(!TryGetStarPointerTarget(camera, position, out float2 target))
            return;

        ImColor8 lineColor = ToLineColor(starPointerRainbow ? GetRainbowPointerColor() : starPointerColor, 1f);

        if(starPointerDualLines) {
            GetTwoNearestWindowCorners(windowPosition, windowSize, target, out float2 firstCorner, out float2 secondCorner);
            ImDrawListExtensions.AddLine(drawList, firstCorner, target, lineColor, 1.5f);
            ImDrawListExtensions.AddLine(drawList, secondCorner, target, lineColor, 1.5f);
            return;
        }

        float2 anchor = GetNearestWindowCorner(windowPosition, windowSize, target);
        ImDrawListExtensions.AddLine(drawList, anchor, target, lineColor, 1.5f);
    }

    private static bool TryGetStarPointerTarget(Camera camera, double3 position, out float2 target) {
        if(camera.IsPointWithinFov(position)) {
            target = EgoToOverlayScreen(camera, position);
            return true;
        }

        float4 clip = camera.EgoToClip(position);
        if(System.MathF.Abs(clip.W) < float.Epsilon) {
            target = default;
            return false;
        }

        float x = clip.X / clip.W;
        float y = clip.Y / clip.W;
        if(clip.W < 0f) {
            x = -x;
            y = -y;
        }

        if(System.MathF.Abs(x) < float.Epsilon && System.MathF.Abs(y) < float.Epsilon) {
            y = -1f;
        }

        float maximum = System.MathF.Max(System.MathF.Abs(x), System.MathF.Abs(y));
        ImGuiViewport* viewport = ImGui.GetMainViewport();
        if(viewport == null || maximum < float.Epsilon) {
            target = default;
            return false;
        }

        float2 center = viewport->Pos + viewport->Size * 0.5f;
        target = center + new float2(
            x / maximum * viewport->Size.X * 0.5f,
            y / maximum * viewport->Size.Y * 0.5f);
        return true;
    }

    private static float2 GetNearestWindowCorner(float2 windowPosition, float2 windowSize, float2 target) {
        float2 topLeft = windowPosition;
        float2 topRight = new float2(windowPosition.X + windowSize.X, windowPosition.Y);
        float2 bottomLeft = new float2(windowPosition.X, windowPosition.Y + windowSize.Y);
        float2 bottomRight = windowPosition + windowSize;

        float2 nearest = topLeft;
        float nearestDistanceSquared = DistanceSquared(topLeft, target);
        foreach(float2 corner in new[] { topRight, bottomLeft, bottomRight }) {
            float distanceSquared = DistanceSquared(corner, target);
            if(distanceSquared < nearestDistanceSquared) {
                nearest = corner;
                nearestDistanceSquared = distanceSquared;
            }
        }

        return nearest;
    }

    // The two window corners closest to the pointer target, for the two-lines pointer mode.
    private static void GetTwoNearestWindowCorners(float2 windowPosition, float2 windowSize, float2 target, out float2 nearest, out float2 secondNearest) {
        float2 topLeft = windowPosition;
        float2 topRight = new float2(windowPosition.X + windowSize.X, windowPosition.Y);
        float2 bottomLeft = new float2(windowPosition.X, windowPosition.Y + windowSize.Y);
        float2 bottomRight = windowPosition + windowSize;

        nearest = topLeft;
        secondNearest = topRight;
        float nearestDistanceSquared = DistanceSquared(topLeft, target);
        float secondDistanceSquared = DistanceSquared(topRight, target);
        if(secondDistanceSquared < nearestDistanceSquared) {
            (nearest, secondNearest) = (secondNearest, nearest);
            (nearestDistanceSquared, secondDistanceSquared) = (secondDistanceSquared, nearestDistanceSquared);
        }

        foreach(float2 corner in new[] { bottomLeft, bottomRight }) {
            float distanceSquared = DistanceSquared(corner, target);
            if(distanceSquared < nearestDistanceSquared) {
                secondNearest = nearest;
                secondDistanceSquared = nearestDistanceSquared;
                nearest = corner;
                nearestDistanceSquared = distanceSquared;
            } else if(distanceSquared < secondDistanceSquared) {
                secondNearest = corner;
                secondDistanceSquared = distanceSquared;
            }
        }
    }

    // Cycles the pointer color through the rainbow spectrum (roygbiv) once per RainbowCycleSeconds;
    // a hue sweep at full saturation and value passes red, orange, yellow, green, blue, indigo, violet.
    private static float3 GetRainbowPointerColor() {
        double cycle = ImGui.GetTime() / RainbowCycleSeconds;
        float hue = (float)(cycle - System.Math.Floor(cycle));

        float sector = hue * 6f;
        int wedge = (int)sector;
        float fraction = sector - wedge;

        return wedge switch {
            0 => new float3(1f, fraction, 0f),
            1 => new float3(1f - fraction, 1f, 0f),
            2 => new float3(0f, 1f, fraction),
            3 => new float3(0f, 1f - fraction, 1f),
            4 => new float3(fraction, 0f, 1f),
            _ => new float3(1f, 0f, 1f - fraction),
        };
    }

    private static float DistanceSquared(float2 a, float2 b) {
        float x = a.X - b.X;
        float y = a.Y - b.Y;
        return x * x + y * y;
    }

    private static IParentBody? GetOccluderRoot(IFollowable? following) {
        return following switch {
            IParentBody parentBody => parentBody,
            IOrbiter orbiter => orbiter.Parent,
            _ => null
        };
    }

    // Walks a parent-body chain up to its root, which is the star at the center of the current
    // system (StellarBody.GetPositionEcl() is always zero - it defines the coordinate origin).
    private static IParentBody GetRootBody(IParentBody parentBody) {
        IParentBody root = parentBody;
        while(root is IOrbiter orbiter && !ReferenceEquals(orbiter.Parent, root)) {
            root = orbiter.Parent;
        }

        return root;
    }

    // The star at the center of the camera's current system - today this is always Sol, but should
    // the game ever support other systems, this follows whatever body the camera is actually orbiting.
    public static IParentBody? GetCentralStarBody(Camera camera) {
        IParentBody? occluderRoot = GetOccluderRoot(camera.Following);
        return occluderRoot == null ? null : GetRootBody(occluderRoot);
    }

    public static bool IsVisibleFromCamera(double3 position) {
        double distance = VectorMath.Length(position);
        if(distance <= 0d)
            return false;

        double3 direction = position / distance;
        foreach(CelestialOccluder occluder in celestialOccluders) {
            double projection =
                direction.X * occluder.Center.X +
                direction.Y * occluder.Center.Y +
                direction.Z * occluder.Center.Z;

            // The rendered star sphere is camera-relative, but it represents an infinitely distant
            // background. Any occluder in front of the camera along this direction hides it.
            if(projection <= 0d)
                continue;

            double centerDistanceSquared =
                occluder.Center.X * occluder.Center.X +
                occluder.Center.Y * occluder.Center.Y +
                occluder.Center.Z * occluder.Center.Z;
            double closestDistanceSquared = centerDistanceSquared - projection * projection;

            if(closestDistanceSquared < occluder.Radius * occluder.Radius)
                return false;
        }

        return true;
    }

    private static void CollectCelestialOccluders(Camera camera, IParentBody parentBody) {
        celestialOccluders.Clear();
        CollectCelestialOccludersRecursive(camera, GetRootBody(parentBody));
    }

    private static void CollectCelestialOccludersRecursive(Camera camera, IParentBody body) {
        AddOccluder(camera, body, body.MeanRadius);

        foreach(IOrbiter child in body.Children) {
            if(child is IParentBody childBody) {
                CollectCelestialOccludersRecursive(camera, childBody);
            }
            else if(child is Vehicle vehicle) {
                AddOccluder(camera, vehicle, vehicle.BoundingSphereRadiusBody);
            }
        }
    }

    private static void AddOccluder(Camera camera, IPosition objectPosition, double radius) {
        double3 center = camera.GetPositionEgo(objectPosition);
        double centerDistance = VectorMath.Length(center);

        // A camera inside its current body or vehicle must not treat that enclosing sphere as an occluder.
        if(radius > 0d && centerDistance > radius) {
            celestialOccluders.Add(new CelestialOccluder(center, radius));
        }
    }

    public static ImDrawListPtr? CreateWindow(ImGuiViewport* viewport) {

        float2 window_size = viewport->Size;
        ImGui.SetNextWindowPos(viewport->Pos);
        ImGui.SetNextWindowSize(window_size);
        ImGui.SetNextWindowViewport(viewport->ID);
        ImGuiWindowFlags flags =
            ImGuiWindowFlags.NoTitleBar |
            ImGuiWindowFlags.NoResize |
            ImGuiWindowFlags.NoMove |
            ImGuiWindowFlags.NoCollapse |
            ImGuiWindowFlags.NoBringToFrontOnFocus |
            ImGuiWindowFlags.NoBackground |
            ImGuiWindowFlags.NoFocusOnAppearing |
            ImGuiWindowFlags.NoInputs |
            ImGuiWindowFlags.NoNavFocus;
        if(!ImGui.Begin("HUDFullscreenWindow", flags)) {
            ImGui.End();
            return null;
        }
        return ImGui.GetWindowDrawList();
    }

}
