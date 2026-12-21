using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using Sandbox.Game.GameSystems.TextSurfaceScripts;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Game.GUI.TextPanel;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRage.Utils;
using VRageMath;
using IngameCubeBlock = VRage.Game.ModAPI.Ingame.IMyCubeBlock;
using IngameTextSurface = Sandbox.ModAPI.Ingame.IMyTextSurface;

namespace MMusicSpeaker
{
    // Screens: the Acrux UI Toolkit pointer API handshake (gaze and clicks on LCDs).
    public static partial class Screens
    {
        // ---- Acrux UI pointer API (LcdEyeTracking, version 1): one tracker for every mod's screens ----

        private const long AcruxRegistrationChannel = 5495311034963263489L;
        private const long AcruxReplyChannel = (3858541167L << 8) | 3L;   // our Workshop id, so no other mod replies here
        public const int AcruxRequiresHeartbeat = 2;
        public static Func<IMyCubeBlock, IMyTextSurface, Action<Vector2>, Action, Action<int, bool>, Action<int>, Action, long, long> AcruxRegister;
        public static Action<long> AcruxUnregister;
        public static Action<long> AcruxHeartbeat;
        public static Action<long, int> AcruxSetFlags;
        public static bool AcruxGaveUp;   // asked long enough: Acrux UI isn't loaded
        private static int s_acruxTries;

        public static bool HasAcrux { get { return AcruxRegister != null; } }

        /// <summary>
        /// Asks Acrux UI for its pointer API. It answers in the same call if it's loaded, so this is retried now and then
        /// until it does (mods load in any order), then left alone.
        /// </summary>
        public static void ResolveAcrux()
        {
            if (HasAcrux || AcruxGaveUp) return;
            if (++s_acruxTries > 60) { AcruxGaveUp = true; MyLog.Default.WriteLine("[MMusicSpeaker] Acrux UI not found: screens show, but take no clicks"); return; }
            try
            {
                MyAPIGateway.Utilities.RegisterMessageHandler(AcruxReplyChannel, OnAcruxReply);
                MyAPIGateway.Utilities.SendModMessage(AcruxRegistrationChannel, AcruxReplyChannel);
            }
            catch (Exception ex) { MyLog.Default.WriteLine("[MMusicSpeaker] Acrux request failed: " + ex.Message); }
            finally
            {
                try { MyAPIGateway.Utilities.UnregisterMessageHandler(AcruxReplyChannel, OnAcruxReply); } catch { }
            }
        }

        private static void OnAcruxReply(object payload)
        {
            var api = payload as Dictionary<string, Delegate>;
            if (api == null) return;
            Delegate d;
            var register = api.TryGetValue("Register", out d) ? d as Func<IMyCubeBlock, IMyTextSurface, Action<Vector2>, Action, Action<int, bool>, Action<int>, Action, long, long> : null;
            var unregister = api.TryGetValue("Unregister", out d) ? d as Action<long> : null;
            var heartbeat = api.TryGetValue("Heartbeat", out d) ? d as Action<long> : null;
            var setFlags = api.TryGetValue("SetFlags", out d) ? d as Action<long, int> : null;
            if (register == null || unregister == null || heartbeat == null || setFlags == null)
            {
                AcruxGaveUp = true;
                MyLog.Default.WriteLine("[MMusicSpeaker] Acrux UI answered with an API this mod doesn't know: screens take no clicks");
                return;
            }
            AcruxRegister = register;
            AcruxUnregister = unregister;
            AcruxHeartbeat = heartbeat;
            AcruxSetFlags = setFlags;
            MyLog.Default.WriteLine("[MMusicSpeaker] Acrux UI pointer API found: now-playing screens take clicks");
        }
    }
}
