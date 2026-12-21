using System;
using System.IO;
using VRage.FileSystem;
using VRage.Plugins;
#if !LOCAL_BUILD
using System.Reflection;

// Magnetar compiles the plugin from source with Roslyn, without the csproj, so the version lives here.
[assembly: AssemblyVersion("0.1.0.0")]
[assembly: AssemblyFileVersion("0.1.0.0")]
#endif

namespace MMusic.Server
{
    /// <summary>Entry point for Magnetar (dedicated server).</summary>
    // ReSharper disable once UnusedType.Global
    public class Plugin : IPlugin
    {
        private MusicHost m_host;
        private bool m_failed;

        public void Init(object gameInstance)
        {
            // <instance or game data>/Storage/MMusic.cfg, written with defaults on first run
            string configPath = Path.Combine(MyFileSystem.UserDataPath, "Storage", ConfigFile.FileName);
            m_host = new MusicHost(ConfigFile.Load(configPath));
            Log.Info("Loaded (Server, spike build)");
        }

        public void Update()
        {
            if (m_failed) return;
            try
            {
                m_host.Update();
            }
            catch (Exception ex)
            {
                // Never take the game down: stop the plugin instead.
                Log.Error("Update failed, MMusic disabled until restart", ex);
                m_failed = true;
                try { m_host.Dispose(); } catch { }
            }
        }

        public void Dispose()
        {
            m_host?.Dispose();
            m_host = null;
        }
    }
}
