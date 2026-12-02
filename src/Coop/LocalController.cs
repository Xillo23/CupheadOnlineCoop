using System;
using System.Diagnostics;
using Rewired;

namespace CupheadLanCoop
{
    // Both PCs sample their own Rewired player 0, regardless of their network slot.
    internal static class LocalController
    {
        const int RetryIntervalMs = 250;
        static readonly Stopwatch clock = Stopwatch.StartNew();
        static Joystick previous;
        static bool disconnected, ambiguous;
        static Joystick retrying;
        static long retryAt;

        public static void Reset()
        {
            previous = null;
            disconnected = false;
            ambiguous = false;
            retrying = null;
            retryAt = 0;
        }

        public static void Tick()
        {
            if (!Lockstep.Active || !ReInput.isReady) return;
            Player localPlayer = ReInput.players.GetPlayer(0);
            if (localPlayer != null) Update(localPlayer, clock.ElapsedMilliseconds);
        }

        internal static void Update(Player player, long now)
        {
            if (player.controllers.joystickCount > 0)
            {
                Joystick assigned = player.controllers.Joysticks[0];
                if (disconnected || (previous != null && !ReferenceEquals(previous, assigned)))
                    Log("Rewired assigned", assigned);
                else if (previous == null)
                    Log("Local input", assigned);
                previous = assigned;
                disconnected = false;
                ambiguous = false;
                retrying = null;
                retryAt = 0;
                return;
            }
            if (previous == null) return; // Keyboard-only session.
            if (!disconnected)
            {
                disconnected = true;
                Log("Disconnected, waiting for reconnect", previous);
            }

            Joystick replacement = null;
            int matches = 0;
            foreach (Joystick joystick in ReInput.controllers.Joysticks)
            {
                if (previous.deviceInstanceGuid != Guid.Empty && previous.deviceInstanceGuid == joystick.deviceInstanceGuid)
                {
                    replacement = joystick;
                    matches = 1;
                    break;
                }
                if (previous.hardwareTypeGuid != Guid.Empty
                    ? previous.hardwareTypeGuid != joystick.hardwareTypeGuid
                    : previous.name != joystick.name) continue;
                replacement = joystick;
                matches++;
            }
            if (matches > 1 && !ambiguous)
                Log("Reconnect matches multiple devices, waiting for an exact match", previous);
            ambiguous = matches > 1;
            if (matches != 1) { retrying = null; retryAt = 0; return; }
            if (!ReferenceEquals(replacement, retrying))
            {
                retrying = replacement;
                retryAt = 0;
            }
            if (now < retryAt) return;
            bool firstAttempt = retryAt == 0;
            retryAt = now + RetryIntervalMs;

            try
            {
                player.controllers.AddController(replacement, false);
            }
            catch (Exception ex)
            {
                if (firstAttempt) Log("Reassignment failed, will retry: " + ex.Message, replacement);
                return;
            }
            if (!player.controllers.ContainsController(ControllerType.Joystick, replacement.id))
            {
                if (firstAttempt) Log("Reassignment was rejected, will retry", replacement);
                return;
            }

            Log("Reassigned to local player 1", replacement);
            previous = replacement;
            disconnected = false;
            try
            {
                if (ReInput.userDataStore != null)
                    ReInput.userDataStore.LoadControllerData(player.id, ControllerType.Joystick, replacement.id);
            }
            catch (Exception ex) { Log("Assigned, but loading saved bindings failed: " + ex.Message, replacement); }
        }

        static void Log(string message, Joystick joystick)
        {
            CoopPlugin.Log("Controller: " + message + " (" + joystick.name + ", id=" + joystick.id +
                ", epoch=" + Lockstep.Epoch + ", frame=" + Lockstep.Frame + ")");
        }
    }
}
