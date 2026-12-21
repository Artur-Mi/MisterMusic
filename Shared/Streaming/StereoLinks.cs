using System.Collections.Generic;

namespace MMusic.Streaming
{
    /// <summary>
    /// Linked jukebox pairs. A pair shares one session (one queue), keyed by its primary jukebox.
    /// The other one is the secondary. PrimaryIsLeft decides which plays the left channel.
    /// Game thread only. In memory for the spike (TODO: persist across saves, e.g. in the block's Storage).
    /// </summary>
    public sealed class StereoLinks
    {
        public sealed class Pair
        {
            public long Primary;
            public long Secondary;
            public bool PrimaryIsLeft = true;
            public float Volume = -1f;   // the pair's shared slider value, last synced (-1: not yet, take the primary's)

            public long Left => PrimaryIsLeft ? Primary : Secondary;
            public long Right => PrimaryIsLeft ? Secondary : Primary;
        }

        private readonly Dictionary<long, Pair> m_byEntity = new Dictionary<long, Pair>();

        public bool TryGet(long entityId, out Pair pair) => m_byEntity.TryGetValue(entityId, out pair);

        /// <summary>The session key for a jukebox: its pair's primary, or itself.</summary>
        public long SessionIdFor(long entityId) => m_byEntity.TryGetValue(entityId, out var p) ? p.Primary : entityId;

        public Pair Link(long primary, long secondary, bool primaryIsLeft)
        {
            var pair = new Pair { Primary = primary, Secondary = secondary, PrimaryIsLeft = primaryIsLeft };
            m_byEntity[primary] = pair;
            m_byEntity[secondary] = pair;
            return pair;
        }

        public Pair Unlink(long entityId)
        {
            if (!m_byEntity.TryGetValue(entityId, out var pair)) return null;
            m_byEntity.Remove(pair.Primary);
            m_byEntity.Remove(pair.Secondary);
            return pair;
        }

        public void Clear() => m_byEntity.Clear();
    }
}
