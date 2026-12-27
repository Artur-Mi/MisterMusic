using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Sandbox.Engine.Multiplayer;
using Sandbox.Engine.Networking;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using VRage.FileSystem;
using VRage.Game;
using VRage.GameServices;
using ModItem = VRage.Game.MyObjectBuilder_Checkpoint.ModItem;

namespace MMusic.Client
{
    /// <summary>
    /// Adds the AudioSpeaker Workshop mod, with its required items, to every world this player hosts or plays alone
    /// (Config.AddModToWorld), unless the world has it. The mod goes into the session's own list just before the game loads
    /// its mods, so it is a mod of the world like any other: joining players see it and download it.
    ///
    /// It is left out of the save: without this plugin the world is as it was.
    /// </summary>
    public sealed class WorldMod : IDisposable
    {
        private const ulong AudioSpeakerId = 3858541167;
        private const string ServiceName = "Steam";
        private const int MaxWaitMs = 15000;      // a world that loads before the download is done waits this long for it

        private readonly bool m_enabled;
        private Task<List<ModItem>> m_download;   // null result: failed
        private bool m_wasInWorld;
        private bool m_tellLobby;

        public WorldMod(Config config)
        {
            m_enabled = config.AddModToWorld;
            // Raised in MySession.Load, Start and LoadMultiplayer; STEP2 comes right before the session loads its mods
            if (m_enabled) MySession.LoadingStep += OnLoadingStep;
        }

        /// <summary>
        /// Every tick: downloads or updates the mod in the menu, at the start and after each world. In a world: tells its
        /// lobby about the mod.
        /// </summary>
        public void Update()
        {
            if (!m_enabled) return;
            bool inWorld = MySession.Static != null;
            if (!inWorld && (m_download == null || m_wasInWorld) && MyGameService.IsOnline)
                StartDownload();
            m_wasInWorld = inWorld && m_download != null;
            if (m_tellLobby && inWorld && MySession.Static.Ready)
            {
                m_tellLobby = false;
                try { TellLobby(MySession.Static.Mods); }
                catch (Exception ex) { Log.Error("Could not list the AudioSpeaker mod in the lobby", ex); }
            }
        }

        /// <summary>
        /// A lobby that starts while WaitForDownload waits lists its mods before ours is added. Joining works all the same.
        /// </summary>
        private static void TellLobby(List<ModItem> mods)
        {
            MyMultiplayerBase lobby = MyMultiplayer.Static;
            if (lobby != null && lobby.IsServer && lobby.ModCount != mods.Count) lobby.Mods = mods;
        }

        private void StartDownload()
        {
            if (m_download != null && !m_download.IsCompleted) return;
            m_download = Task.Run(() =>
            {
                try
                {
                    // The game's own way: adds the required items to the list, downloads what is missing or old
                    var mods = new List<ModItem> { new ModItem(AudioSpeakerId, ServiceName) };
                    MyWorkshop.ResultData result = MyWorkshop.DownloadWorldModsBlockingInternal(mods, null);
                    if (result.Result == MyGameServiceCallResult.OK && mods.All(m => m.IsModData())) return mods;
                    Log.Error("Could not get the AudioSpeaker mod from the Workshop: " + result.Result);
                }
                catch (Exception ex) { Log.Error("Could not get the AudioSpeaker mod from the Workshop", ex); }
                return null;
            });
        }

        private void OnLoadingStep(LoadingProgress step)
        {
            if (step != LoadingProgress.PROGRESS_STEP2) return;
            try { AddTo(MySession.Static); }
            catch (Exception ex) { Log.Error("Could not add the AudioSpeaker mod to the world", ex); }   // the world still loads
        }

        private void AddTo(MySession session)
        {
            // Not on someone else's server: its mods are its own. The session uses this same list object to load from.
            if (session?.Mods == null || !Sync.IsServer || session.Mods.Any(IsAudioSpeaker)) return;

            List<ModItem> ours = WaitForDownload();
            if (ours == null)
            {
                Log.Error("This world runs without the AudioSpeaker mod: it could not be downloaded");
                return;
            }
            AddMissing(session.Mods, ours);
            session.OnSavingCheckpoint += checkpoint => OnCheckpoint(checkpoint, ours, session.IsSaveInProgress);
            m_tellLobby = true;
            Log.Info("Added to this world, not to its save: " + string.Join(", ", ours.Select(m => m.FriendlyName)));
        }

        private List<ModItem> WaitForDownload()
        {
            if (MyGameService.IsOnline && (m_download == null || m_download.IsCompleted && m_download.Result == null))
                StartDownload();
            if (m_download == null) return null;
            // This is the main thread, and Steam only answers while someone calls Update
            for (var clock = Stopwatch.StartNew(); !m_download.IsCompleted && clock.ElapsedMilliseconds < MaxWaitMs; Thread.Sleep(10))
                MyGameService.Update();
            return m_download.IsCompleted ? m_download.Result : null;
        }

        /// <summary>
        /// The game made a checkpoint of the session, to save or for a joining player. In doubt it is for a player: a save
        /// with the mod does no harm, a player without it hears nothing.
        /// </summary>
        private static void OnCheckpoint(MyObjectBuilder_Checkpoint checkpoint, List<ModItem> ours, bool saving)
        {
            // A copy: the checkpoint holds the session's own list
            var mods = new List<ModItem>(checkpoint.Mods ?? new List<ModItem>());
            // Clients is only there for a joining player, who can come while a save is still being written
            if (saving && checkpoint.Clients == null)
                mods.RemoveAll(m => IsOneOf(m, ours));
            else
                AddMissing(mods, ours);   // the world settings screen replaces the session's list with the saved one
            checkpoint.Mods = mods;
        }

        private static void AddMissing(List<ModItem> mods, List<ModItem> ours)
        {
            foreach (ModItem mod in ours)
                if (mods.All(m => m.PublishedFileId != mod.PublishedFileId))
                    mods.Add(mod);
        }

        /// <summary>By the item's object, not its id: the same mod added to the world by hand stays in the save.</summary>
        private static bool IsOneOf(ModItem mod, List<ModItem> ours) =>
            mod.IsModData() && ours.Any(o => ReferenceEquals(o.GetModData(), mod.GetModData()));

        /// <summary>The Workshop mod, or a local copy of it (development): two would both play.</summary>
        private static bool IsAudioSpeaker(ModItem mod) =>
            mod.PublishedFileId == AudioSpeakerId ||
            mod.PublishedFileId == 0 && !string.IsNullOrEmpty(mod.Name) &&
            Directory.Exists(Path.Combine(MyFileSystem.ModsPath, mod.Name, "Data", "Scripts", "AudioSpeaker"));

        public void Dispose() => MySession.LoadingStep -= OnLoadingStep;
    }
}
