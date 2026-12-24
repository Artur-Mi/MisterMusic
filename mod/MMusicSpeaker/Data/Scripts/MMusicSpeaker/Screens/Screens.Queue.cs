using System;
using System.Collections.Generic;
using Sandbox.ModAPI;

namespace MMusicSpeaker
{
    // Screens: the queue. A screen asks for the rows it has in view, and for the thumbs it lacks (ModProtocol QueueLook, ThumbsWanted).
    public static partial class Screens
    {
        public const byte QueueLookMsg = 14, QueueRowsMsg = 15, ThumbsWantedMsg = 16;
        private const int AskAgainTicks = 180;
        private static int s_nextLook;
        private static readonly Dictionary<uint, int> s_thumbsAsked = new Dictionary<uint, int>();   // id -> when

        /// <summary>
        /// A new id for a look. Apart from sending it: on a host the plugin is in the same game, and its answer comes back
        /// before SendQueueLook returns.
        /// </summary>
        public static int NextLook() { return s_nextLook = s_nextLook % 65535 + 1; }

        /// <summary>Asks for <paramref name="count"/> rows from <paramref name="first"/> on, counted as in QueueWindow.First.</summary>
        public static void SendQueueLook(int look, long sessionId, int first, int count)
        {
            if (SendToServer == null) return;
            var b = new List<byte>(15) { QueueLookMsg, 1 };
            PutInt64(b, sessionId);
            b.Add((byte)look);
            b.Add((byte)(look >> 8));
            b.Add((byte)first);
            b.Add((byte)(first >> 8));
            b.Add((byte)Math.Min(255, count));
            SendToServer(b.ToArray());
        }

        public static void OnQueueRows(byte[] p)
        {
            if (p.Length < 19 || p[1] != 1) return;
            var w = new QueueWindow();
            int request;
            try
            {
                int o = 2;
                w.SessionId = ReadInt64(p, ref o);
                request = ReadUInt16(p, ref o);
                w.Version = (uint)ReadUInt32(p, ref o);
                w.First = ReadUInt16(p, ref o);
                w.Rows = new QueueRow[p[o++]];
                for (int i = 0; i < w.Rows.Length; i++)
                {
                    var row = new QueueRow { Id = (int)ReadUInt32(p, ref o), DurationS = ReadUInt16(p, ref o), Thumb = (uint)ReadUInt32(p, ref o) };
                    row.Title = ReadString(p, ref o);
                    row.Uploader = ReadString(p, ref o);
                    w.Rows[i] = row;
                }
            }
            catch (Exception) { return; }   // cut short: the screen asks again
            foreach (NowPlayingScript screen in Live)
                if (screen.TakeRows(request, w)) return;
        }

        /// <summary>
        /// Asks for the thumbs in <paramref name="ids"/> that aren't here. The server forgets the screen's last list, so all
        /// of them each time; and nothing is sent while all were asked for a moment ago.
        /// </summary>
        public static void WantThumbs(long sessionId, long screenId, List<uint> ids)
        {
            if (SendToServer == null) return;
            for (int i = ids.Count - 1; i >= 0; i--)
                if (ids[i] == 0 || CoverTexture(ids[i]) != null) ids.RemoveAt(i);
            int count = Math.Min(ids.Count, 60);
            bool news = false;
            for (int i = 0; i < count; i++)
            {
                int asked;
                if (!s_thumbsAsked.TryGetValue(ids[i], out asked) || Tick - asked >= AskAgainTicks) news = true;
            }
            if (!news) return;
            if (s_thumbsAsked.Count > 1000) s_thumbsAsked.Clear();
            var b = new List<byte>(19 + 4 * count) { ThumbsWantedMsg, 1 };
            PutInt64(b, sessionId);
            PutInt64(b, screenId);
            b.Add((byte)count);
            for (int i = 0; i < count; i++)
            {
                for (int k = 0; k < 4; k++) b.Add((byte)(ids[i] >> (8 * k)));
                s_thumbsAsked[ids[i]] = Tick;
            }
            SendToServer(b.ToArray());
        }
    }
}
