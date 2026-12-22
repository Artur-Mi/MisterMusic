using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

namespace MMusic
{
    /// <summary>
    /// Plain "key = value" file for every public field of Config, written with defaults on first run.
    /// Host-agnostic on purpose (no PluginSdk yet). Unknown keys and bad values are logged and ignored.
    /// </summary>
    public static class ConfigFile
    {
        public const string FileName = "MMusic.cfg";

        // Settings of removed features. Old files still have them.
        private static readonly string[] Retired = { "OpusBitrate", "FullVolumeFraction", "LocalPlayback", "BlockAdpcm", "AdpcmTrellis", "ModCodec" };

        public static Config Load(string path)
        {
            var config = new Config();
            try
            {
                if (!File.Exists(path))
                {
                    Save(path, config);
                    Log.Info("Wrote default config: " + path);
                    return config;
                }

                int lineNo = 0;
                foreach (string raw in File.ReadAllLines(path))
                {
                    lineNo++;
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;

                    int eq = line.IndexOf('=');
                    if (eq <= 0) { Log.Error($"{FileName}:{lineNo}: expected key = value"); continue; }

                    string key = line.Substring(0, eq).Trim();
                    string value = line.Substring(eq + 1).Trim();
                    FieldInfo field = Fields().FirstOrDefault(f => f.Name.Equals(key, StringComparison.OrdinalIgnoreCase));
                    if (field == null && Retired.Contains(key, StringComparer.OrdinalIgnoreCase)) continue;
                    if (field == null) { Log.Error($"{FileName}:{lineNo}: unknown setting '{key}'"); continue; }

                    try { field.SetValue(config, Parse(value, field.FieldType)); }
                    catch (Exception ex) { Log.Error($"{FileName}:{lineNo}: bad value for {key}: {ex.Message}"); }
                }
                Log.Info("Loaded config: " + path);
            }
            catch (Exception ex)
            {
                Log.Error("Could not read config " + path + ", using defaults", ex);
            }
            return config;
        }

        public static void Save(string path, Config config)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var sb = new StringBuilder();
            sb.AppendLine("# MMusic settings. One 'key = value' per line; delete a line to get its default back.");
            foreach (FieldInfo f in Fields())
                sb.AppendLine($"{f.Name} = {Format(f.GetValue(config))}");
            File.WriteAllText(path, sb.ToString());
        }

        private static FieldInfo[] Fields() =>
            typeof(Config).GetFields(BindingFlags.Public | BindingFlags.Instance).Where(f => !f.IsInitOnly).ToArray();

        private static object Parse(string value, Type type)
        {
            if (type == typeof(string)) return value;
            if (type.IsEnum) return Enum.Parse(type, value, ignoreCase: true);
            return Convert.ChangeType(value, type, CultureInfo.InvariantCulture);
        }

        private static string Format(object value) =>
            value is IFormattable f ? f.ToString(null, CultureInfo.InvariantCulture) : value?.ToString() ?? "";
    }
}
