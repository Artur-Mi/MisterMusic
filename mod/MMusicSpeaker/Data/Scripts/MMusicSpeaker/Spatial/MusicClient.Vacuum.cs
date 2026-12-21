using System.Collections.Generic;
using System.Diagnostics;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRage.Utils;
using VRageMath;

namespace MMusicSpeaker
{
    // MusicClient: realistic sound in vacuum: only through the hull (docs/SPATIAL-SOUND.md, "Vacuum").
    public partial class MusicClient
    {
        // Vacuum rule (world's Realistic sound setting): in vacuum you only hear the jukebox through its ship.
        private const float AirFadePerTick = 1f / 30f;         // getting louder: half a second
        private const float AirDropPerTick = 1f / 90f;         // getting quieter: a second and a half
        private const int BendHoldTicks = 60;                  // keep a lost bend this long
        private const float HullLoudness = 0.8f;                // no boost on the samples (it clipped); louder speakers instead
        private const int LowpassStages = 4;                    // 4 one-pole stages: 24 dB/octave, highs gone
        private const float LowpassAlpha = 0.113f;              // 460 Hz per stage at 24 kHz -> about 200 Hz overall
                private int m_envTick = -1;
        private bool m_envVoid;                                 // listener is in vacuum and realistic sound is on
        private IMyCharacter m_envCharacter;
        private IMyCubeGrid m_envSeatGrid;                      // grid of the seat the listener is in, if any
        private readonly List<IMyCubeGrid> m_gridGroup = new List<IMyCubeGrid>();

        private void UpdateEnvironment()
        {
            if (m_envTick == m_tick)
                return;
            m_envTick = m_tick;
            m_envVoid = false;
            m_envSeatGrid = null;
            m_envCharacter = MyAPIGateway.Session.Player != null ? MyAPIGateway.Session.Player.Character : null;
            if (!MyAPIGateway.Session.SessionSettings.RealisticSound || m_envCharacter == null)
                return;
            Vector3D pos = m_envCharacter.PositionComp.GetPosition();
            // Same tests as the game's MyAtmosphereDetectorComponent: planet air, then room oxygen.
            MyPlanet planet = MyGamePruningStructure.GetClosestPlanet(pos);
            if (planet != null && planet.HasAtmosphere && planet.GetAirDensity(pos) > 0.5f)
                return;
            if (m_envCharacter.EnvironmentOxygenLevel > 0.1f)
                return;
            var seat = m_envCharacter.Parent as IMyCockpit;
            if (seat != null)
            {
                m_envSeatGrid = seat.CubeGrid;
                // The game treats a pressurized large-grid cockpit as air.
                if (seat.CubeGrid.GridSizeEnum == MyCubeSize.Large && seat.OxygenCapacity > 0)
                    return;
            }
            m_envVoid = true;
        }

        /// <summary>In vacuum: is the listener sitting in, or standing on, the jukebox's ship (or a subgrid of it)?</summary>
        private bool TouchesGridOf(MyEntity source)
        {
            var block = source as IMyCubeBlock;
            if (block == null)
                return true;   // not a block (the test tone on the character): always heard
            m_gridGroup.Clear();
            MyAPIGateway.GridGroups.GetGroup(block.CubeGrid, GridLinkTypeEnum.Mechanical, m_gridGroup);
            if (m_envSeatGrid != null)
                return m_gridGroup.Contains(m_envSeatGrid);
            MatrixD wm = m_envCharacter.WorldMatrix;
            foreach (IMyCubeGrid g in m_gridGroup)
                for (double t = 0.2; t <= 1.6; t += 0.35)
                    if (g.CubeExists(g.WorldToGridInteger(wm.Translation + wm.Down * t)))
                        return true;
            return false;
        }
    }
}
