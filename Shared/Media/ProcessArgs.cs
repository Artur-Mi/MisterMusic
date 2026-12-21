using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace MMusic.Media
{
    /// <summary>
    /// Windows command-line quoting (CommandLineToArgvW rules). net48 has no ProcessStartInfo.ArgumentList,
    /// and player-supplied text must never be able to inject extra arguments.
    /// </summary>
    internal static class ProcessArgs
    {
        public static string Join(IEnumerable<string> args) => string.Join(" ", args.Select(Quote));

        public static string Quote(string arg)
        {
            if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0)
                return arg;

            var sb = new StringBuilder("\"");
            int backslashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\') { backslashes++; continue; }
                if (c == '"') { sb.Append('\\', backslashes * 2 + 1); sb.Append('"'); }
                else { sb.Append('\\', backslashes); sb.Append(c); }
                backslashes = 0;
            }
            sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }
    }
}
