using System;
using System.IO;
using VRage.FileSystem;
using VRage.Plugins;
#if !LOCAL_BUILD
using System.Reflection;

// Pulsar compiles the plugin from source with Roslyn, without the csproj, so the version lives here.
[assembly: AssemblyVersion("0.1.0.0")]
[assembly: AssemblyFileVersion("0.1.0.0")]
#endif

namespace MMusic.Client
{
    /// <summary>
    /// Entry point for Pulsar (game client). Two parts: the jukebox server (MusicHost), active only while this client is
    /// the server (hosting a lobby, or an offline world), and Opus for this player's own MMusicSpeaker mod
    /// (OpusService), on any server.
    /// </summary>
    // ReSharper disable once UnusedType.Global
    public class Plugin : IPlugin
    {
        private MusicHost m_host;
        private OpusService m_opus;
        private bool m_failed;

        public void Init(object gameInstance)
        {
            // <instance or game data>/Storage/MMusic.cfg, written with defaults on first run
            string configPath = Path.Combine(MyFileSystem.UserDataPath, "Storage", ConfigFile.FileName);
            Config config = ConfigFile.Load(configPath);
            m_host = new MusicHost(config);
            m_opus = new OpusService(config);
            Log.Info("Loaded (Client, spike build)");
        }

        public void Update()
        {
            if (m_failed) return;
            try
            {
                m_opus.Update();
                m_host.Update();
            }
            catch (Exception ex)
            {
                // Never take the game down: stop the plugin instead.
                Log.Error("Update failed, MMusic disabled until restart", ex);
                m_failed = true;
                try { m_host.Dispose(); } catch { }
                try { m_opus.Dispose(); } catch { }
            }
        }

        public void Dispose()
        {
            m_host?.Dispose();
            m_host = null;
            m_opus?.Dispose();
            m_opus = null;
        }
    }
}
