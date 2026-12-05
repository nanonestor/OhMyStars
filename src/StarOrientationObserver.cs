using Brutal.Logging;
using HarmonyLib;
using KSA;
using Brutal.Numerics;

namespace OhMyStars;

// Star hold for the flight computer. All writes happen in one Vehicle.PrepareWorker prefix, which is
// the only window where flight computer state survives the game's per-tick pass (writes from frame or
// draw hooks get erased). The mod never patches the game's mode setters: it reads back the fields it
// wrote and releases the hold when the live state differs, so any player or game attitude change wins.
// Kittens go through Vehicle.PrepareWorker too, since KittenEva.PrepareWorker calls base.
internal static class StarOrientationObserver {
    public static void ApplyPatches(Harmony harmony) {
        harmony.CreateClassProcessor(typeof(PrepareWorkerPatch)).Patch();
    }

    [HarmonyPatch(typeof(Vehicle), nameof(Vehicle.PrepareWorker))]
    private static class PrepareWorkerPatch {
        static void Prefix(Vehicle __instance) {
            // This is the only window where flight computer state survives the game's per-tick pass.
            // First, if the player has changed the live attitude state, release the star hold.
            try {
                OhMyStarsWindow.TickStarOrientation(__instance);
            } catch(Exception ex) {
                DefaultCategory.Log.Warning($"[OhMyStars] PrepareWorker Prefix: {ex}");
            }

            // Next, zero rotation rates if a zeroing request is pending for this vehicle.
            if (TelescopeView.shouldStabilize && __instance == Program.ControlledVehicle) {
                StabilizeRotation(__instance);
            }
        }

        // The single-vehicle freefall step re-derives angular velocity from the cached Vehicle.BodyRates
        // (CurrentBodyRates) whenever the rotation step is skipped, so the cache must be zeroed with the kinematics.
        private static void ZeroRotationRates(Vehicle vehicle) {
            PhysicsStates states = vehicle.GetPhysicsStatesMutable();
            states.SetBodyRates(double3.Zero);
            BodyRatesSetter.Invoke(vehicle, new object[] { states.GetBodyRates() });
        }

        // Stabilize corrects only residual drift: a spin above StabilizeMaxRate is deliberate, and a rate that
        // is still changing faster than StabilizeSettleDelta per tick is player input or a manoeuvre.
        private static void StabilizeRotation(Vehicle vehicle) {
            double rate = vehicle.BodyRates.Length();
            bool settled = vehicle == _stabilizeVehicle && Math.Abs(rate - _lastStabilizeRate) < StabilizeSettleDelta;
            _stabilizeVehicle = vehicle;
            _lastStabilizeRate = rate;
            if (settled && rate > 0 && rate <= StabilizeMaxRate)
                ZeroRotationRates(vehicle);
        }

        private const double StabilizeMaxRate = 0.01;      // rad/s
        private const double StabilizeSettleDelta = 1e-4;  // rad/s change per tick
        private static Vehicle? _stabilizeVehicle;
        private static double _lastStabilizeRate;

        private static readonly System.Reflection.MethodInfo BodyRatesSetter =
            typeof(Vehicle).GetProperty(nameof(Vehicle.BodyRates))!.GetSetMethod(true)!;
    }
}
