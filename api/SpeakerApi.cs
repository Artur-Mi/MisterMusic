using System;
using System.Collections.Generic;
using Sandbox.ModAPI;
using VRage.Game.ModAPI;
using VRageMath;

namespace AudioSpeakerApi
{
    /// <summary>
    /// Plays your mod's or plugin's own sounds in 3D through the AudioSpeaker mod (Workshop 3858541167): the direction
    /// follows the listener's head and the source as they move, and one limiter covers everything that plays.
    /// Copy this file into your project (MIT license). More: docs/SPEAKER-API.md in the MMusic repository.
    ///
    /// Where the world runs (a dedicated server, a host, single player), OpenForAll plays to every player in range: hand
    /// over plain sound once, and the mod compresses and sends it. The players need only the AudioSpeaker mod. Open plays
    /// on this player's game alone, and sends nothing. Without the mod in the world Ready stays false.
    ///
    /// In a mod: make it in BeforeStart, Unload it in UnloadData.
    /// In a plugin (client or server), which outlives the world: make it once, call Update in the plugin's Update, Unload it in
    /// Dispose. Speakers go with their world (Alive): open new ones in the next.
    /// Call everything from the game's thread; from another one, go through MyAPIGateway.Utilities.InvokeOnGameThread.
    /// </summary>
    public sealed class SpeakerApi
    {
        /// <summary>Samples a second of the sound you hand over: 16 bits, little-endian, mono.</summary>
        public const int Rate = 24000;

        private const long OfferId = 4721305, RequestId = 4721306;
        private const int Version = 1;

        private IMyUtilities _hooked;                 // the world's, which comes and goes with it
        private Dictionary<string, object> _offer;    // one per world; null: not ready
        private Func<long> _open, _openForAll;
        private Action<long, Func<ulong, bool>> _listeners;
        private Func<long, int, long, Vector3D, bool> _place;
        private Action<long, float, float> _level;
        private Func<long, byte[], bool> _play;
        private Func<long, float> _left;
        private Action<long> _stop, _close;

        public SpeakerApi()
        {
            Update();
        }

        /// <summary>The mod is there. That can take until the world's first tick.</summary>
        public bool Ready
        {
            get { return _offer != null; }
        }

        /// <summary>For plugins, every tick: finds the mod again in the next world. A mod needs no Update.</summary>
        public void Update()
        {
            IMyUtilities utilities = MyAPIGateway.Utilities;
            if (ReferenceEquals(utilities, _hooked))
                return;
            Unload();
            if (utilities == null)
                return;
            _hooked = utilities;
            _hooked.RegisterMessageHandler(OfferId, OnOffer);
            _hooked.SendModMessage(RequestId, null);   // answered at once if the mod is up, else it offers later
        }

        public void Unload()
        {
            Forget();
            if (_hooked != null)
                _hooked.UnregisterMessageHandler(OfferId, OnOffer);
            _hooked = null;
        }

        private void Forget()
        {
            _offer = null;
            _open = _openForAll = null;
            _listeners = null;
            _place = null;
            _level = null;
            _play = null;
            _left = null;
            _stop = _close = null;
        }

        private void OnOffer(object payload)
        {
            Forget();
            var offer = payload as Dictionary<string, object>;
            object version;
            if (offer == null || !offer.TryGetValue("Version", out version) || !(version is int) || (int)version != Version)
                return;
            _open = Get(offer, "Open") as Func<long>;
            _openForAll = Get(offer, "OpenForAll") as Func<long>;
            _listeners = Get(offer, "Listeners") as Action<long, Func<ulong, bool>>;
            _place = Get(offer, "Place") as Func<long, int, long, Vector3D, bool>;
            _level = Get(offer, "Level") as Action<long, float, float>;
            _play = Get(offer, "Play") as Func<long, byte[], bool>;
            _left = Get(offer, "Left") as Func<long, float>;
            _stop = Get(offer, "Stop") as Action<long>;
            _close = Get(offer, "Close") as Action<long>;
            if (_open != null && _openForAll != null && _listeners != null && _place != null && _level != null && _play != null && _left != null && _stop != null && _close != null)
                _offer = offer;
        }

        private static object Get(Dictionary<string, object> offer, string name)
        {
            object value;
            offer.TryGetValue(name, out value);
            return value;
        }

        /// <summary>
        /// One thing that makes sound: a robot's mouth, an engine. Sounds played on it come one after the other; two that
        /// are to be heard at once need two speakers. It costs nothing while it is silent. Only this player hears it.
        /// Null while not Ready, and on a dedicated server.
        /// </summary>
        public Speaker Open()
        {
            return Make(Ready ? _open() : 0);
        }

        /// <summary>
        /// The same, heard by every player in range, over the network too. Null while not Ready, and on the game of a player
        /// who joined: it works only where the world runs.
        /// </summary>
        public Speaker OpenForAll()
        {
            return Make(Ready ? _openForAll() : 0);
        }

        private Speaker Make(long id)
        {
            return id == 0 ? null : new Speaker(this, _offer, id);
        }

        public sealed class Speaker
        {
            private readonly SpeakerApi _api;
            private readonly Dictionary<string, object> _offer;   // its world's: ids start over in the next
            private readonly long _id;

            internal Speaker(SpeakerApi api, Dictionary<string, object> offer, long id)
            {
                _api = api;
                _offer = offer;
                _id = id;
            }

            /// <summary>False once its world is closed: it does nothing any more, open a new one.</summary>
            public bool Alive
            {
                get { return _api._offer == _offer; }
            }

            /// <summary>
            /// On an entity, which it follows. Of blocks it knows the walls and doors between; anything else (a character)
            /// is heard as in the open. False when the entity isn't in this game, and it stays where it was.
            /// </summary>
            /// <param name="offset">Metres from the entity's middle, along its own right, up and backward.</param>
            public bool PlaceOn(long entityId, Vector3D offset = default(Vector3D))
            {
                return Alive && _api._place(_id, 0, entityId, offset);
            }

            /// <summary>At a point in the world.</summary>
            public bool PlaceAt(Vector3D point)
            {
                return Alive && _api._place(_id, 1, 0, point);
            }

            /// <summary>In the player's head: no direction, distance or vacuum, like a radio. So it is until placed.</summary>
            public bool PlaceInHead()
            {
                return Alive && _api._place(_id, 2, 0, Vector3D.Zero);
            }

            /// <param name="volume">0 to 1, times the player's Game volume.</param>
            /// <param name="range">Metres at which nothing is left of it. 50 until set.</param>
            public void SetLevel(float volume, float range)
            {
                if (Alive) _api._level(_id, volume, range);
            }

            /// <summary>
            /// Of a speaker for all: which of the players in range hear it, by Steam id; null for every one. Asked again and
            /// again while it plays, so keep it quick. For a radio: PlaceInHead, and only its owner.
            /// </summary>
            public void SetListeners(Func<ulong, bool> hears)
            {
                if (Alive) _api._listeners(_id, hears);
            }

            /// <summary>
            /// Plays this after what it still has. Hand over a whole sound, or pieces as they come: then the first with 0.2 s or
            /// more, as it goes silent whenever it runs out. False when it can't be played: the entity isn't here, too many
            /// speakers play already (8, or 32 for all), or two minutes are waiting.
            /// </summary>
            public bool Play(byte[] pcm)
            {
                return Alive && _api._play(_id, pcm);
            }

            /// <summary>Seconds still to be heard; 0 when silent.</summary>
            public float SecondsLeft
            {
                get { return Alive ? _api._left(_id) : 0f; }
            }

            /// <summary>Drops what it still has. It can play again.</summary>
            public void Stop()
            {
                if (Alive) _api._stop(_id);
            }

            /// <summary>Not needed any more. What it still has is played to its end; Stop first to cut that.</summary>
            public void Close()
            {
                if (Alive) _api._close(_id);
            }
        }
    }
}
