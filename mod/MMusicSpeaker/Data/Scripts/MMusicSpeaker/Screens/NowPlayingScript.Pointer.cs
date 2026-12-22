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
    // NowPlayingScript: pointer input: hover, clicks, sliders, scrolling.
    public partial class NowPlayingScript
    {
        // A slider being dragged: its value 0..1 follows the cursor. Released, the value is sent, and shown until the
        // server's state catches up (or PendingTicks pass).
        private float m_drag;
        private byte m_dragAction;        // the slider held (ActSeek, ActVolume, ActScroll), 0 for none
        private Button m_pressedButton;   // what was drawn there when the press began
        private RectangleF m_dragTrack;
        private int m_lastVolumeSend;
        private float m_pendingSeek = -1, m_pendingVolume = -1;
        private int m_pendingSeekUntil, m_pendingVolumeUntil;
        private const int PendingTicks = 120;

        // ---- Pointer (Acrux UI) ----

        private void RegisterPointer()
        {
            if (m_handle != 0 || !Screens.HasAcrux || m_modSurface == null || m_modBlock == null) return;
            m_handle = Screens.AcruxRegister(m_modBlock, m_modSurface, OnMoved, OnLeft, OnButton, OnScroll, OnCaptureLost, 0L);
            if (m_handle != 0) Screens.AcruxSetFlags(m_handle, Screens.AcruxRequiresHeartbeat);
        }

        private void OnMoved(Vector2 position)
        {
            m_cursor = position;
            if (Dragging)
            {
                m_drag = SliderValue(position);
                // The volume follows the drag (the server takes a control at most every 150 ms); a seek waits for the release.
                if (m_dragAction == ActVolume && Screens.Tick - m_lastVolumeSend >= 12) SendSlider();
                if (m_dragAction == ActScroll) ScrollTo(m_drag);
                if (Screens.Tick - m_lastDrawTick >= 2) SafeDraw();
                return;
            }
            int hover = HitTest(position);
            // Redraw for the cursor at most every other frame, and at once when it crosses onto another button.
            int tick = Screens.Tick;
            if (hover != m_lastHover || (tick - m_lastDrawTick >= 2 && Vector2.DistanceSquared(position, m_lastDrawCursor) > 4))
                SafeDraw();
        }

        private void OnLeft()
        {
            m_cursor = new Vector2(float.NaN, float.NaN);
            if (Focused) Screens.SetTyping(null);   // looked away: stop typing into a screen you can't see
            if (Dragging) SendSlider();
            m_dragAction = 0;
            m_pressed = -1;
            SafeDraw();
        }

        // Press on a button, release on the same one: that's a click (sliding off cancels it).
        private void OnButton(int button, bool pressed)
        {
            if (button != 0) return;   // primary only
            int hit = HitTest(m_cursor);
            if (pressed)
            {
                m_pressed = hit;
                if (hit >= 0) m_pressedButton = m_buttons[hit];
                if (hit >= 0 && m_buttons[hit].Track.Width > 0)
                {
                    m_dragAction = m_buttons[hit].Action;
                    m_dragTrack = m_buttons[hit].Track;
                    m_drag = SliderValue(m_cursor);
                    if (m_dragAction == ActScroll) ScrollTo(m_drag);
                }
                SafeDraw();
                return;
            }
            if (Dragging)
            {
                SendSlider();   // let go anywhere: that's the value
                m_dragAction = 0;
            }
            else if (m_pressed >= 0 && m_pressed == hit && m_modBlock != null)
            {
                Button b = m_buttons[hit];
                if (b.Action != m_pressedButton.Action || b.Arg != m_pressedButton.Arg)
                {
                    // The queue moved during the press: another song is under the finger now. Not what was meant.
                    m_pressed = -1;
                    SafeDraw();
                    return;
                }
                if (b.Action >= ActSearchMode) OnSearchButton(b);   // the search view works with no jukebox state yet
                else if (m_state == null) { }
                else if (b.Action >= LocalActions) OnLocalButton(b.Action);
                else Screens.SendControl(b.Action, m_state.SessionId, m_modBlock.EntityId, b.Arg);
                m_flashButton = hit;
                m_flashUntil = Screens.Tick + 20;
            }
            m_pressed = -1;
            SafeDraw();
        }

        private bool Dragging { get { return m_dragAction != 0; } }

        private float SliderValue(Vector2 at)
        {
            if (float.IsNaN(at.X)) return m_drag;
            return m_dragAction == ActScroll ? MathHelper.Clamp((at.Y - m_dragTrack.Y) / m_dragTrack.Height, 0f, 1f)
                                             : MathHelper.Clamp((at.X - m_dragTrack.X) / m_dragTrack.Width, 0f, 1f);
        }

        private void SendSlider()
        {
            if (m_state == null || m_modBlock == null || m_dragAction == 0 || m_dragAction == ActScroll) return;
            int tick = Screens.Tick;
            if (m_dragAction == ActVolume)
            {
                int percent = (int)Math.Round(m_drag * 100);
                Screens.SendControl(ActVolume, m_state.SessionId, m_modBlock.EntityId, percent);
                m_pendingVolume = percent / 100f;
                m_pendingVolumeUntil = tick + PendingTicks;
                m_lastVolumeSend = tick;
            }
            else
            {
                Screens.SendControl(ActSeek, m_state.SessionId, m_modBlock.EntityId, (int)Math.Round(m_drag * 65535));
                m_pendingSeek = m_drag;
                m_pendingSeekUntil = tick + PendingTicks;
            }
        }

        private void OnLocalButton(byte action)
        {
            if (action == ActLyrics) { TogglePanel(Panel.Lyrics); m_lyricsScroll = 0; return; }
            if (action == ActQueue) { TogglePanel(Panel.Queue); m_queueHome = true; return; }
            if (action == ActClearQueue) { OnClearButton(); return; }
            if (action == ActScroll) return;   // a slider: OnMoved
            uint id = m_state.LyricsId;
            if (id == 0) return;
            int offset;
            Screens.LyricsOffsets.TryGetValue(id, out offset);
            offset += action == ActLater ? OffsetStepMs : -OffsetStepMs;
            offset = Math.Max(-10000, Math.Min(10000, offset));
            if (offset == 0) Screens.LyricsOffsets.Remove(id); else Screens.LyricsOffsets[id] = offset;
        }

        // The wheel scrolls the queue, search results and plain (untimed) lyrics.
        private void OnScroll(int delta)
        {
            if (delta == 0) return;
            if (m_searchMode && !LyricsOnly) { m_scroll -= Math.Sign(delta) * 2; SafeDraw(); return; }
            Panel panel = LyricsOnly ? Panel.Lyrics : m_state != null ? ShownPanel(m_state) : Panel.None;
            if (panel == Panel.Queue) { ScrollQueue(m_queueScroll - Math.Sign(delta) * 2); SafeDraw(); return; }
            if (panel != Panel.Lyrics) return;
            m_lyricsScroll -= Math.Sign(delta) * 2;
            SafeDraw();
        }

        private void OnCaptureLost()
        {
            if (Dragging) SendSlider();
            m_dragAction = 0;
            m_pressed = -1;
            SafeDraw();
        }

        private int HitTest(Vector2 p)
        {
            if (float.IsNaN(p.X)) return -1;
            for (int i = m_buttons.Count - 1; i >= 0; i--)   // the last added is on top
                if (m_buttons[i].Rect.Contains(p)) return i;
            return -1;
        }
    }
}
