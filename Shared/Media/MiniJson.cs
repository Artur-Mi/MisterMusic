using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace MMusic.Media
{
    /// <summary>
    /// A small JSON reader for the web lookups (lyrics): objects become Dictionary&lt;string, object&gt;, arrays
    /// List&lt;object&gt;, numbers double, plus string, bool and null. Pulsar and Magnetar compile the plugin from source
    /// with the game's references only, so no JSON library is assumed.
    /// </summary>
    internal static class MiniJson
    {
        public static object Parse(string text)
        {
            int i = 0;
            object value = Value(text, ref i);
            return value;
        }

        /// <summary>Every value under <paramref name="node"/> (depth first) that is an object holding <paramref name="key"/>.</summary>
        public static IEnumerable<Dictionary<string, object>> FindAll(object node, string key)
        {
            var stack = new Stack<object>();
            stack.Push(node);
            while (stack.Count > 0)
            {
                object o = stack.Pop();
                if (o is Dictionary<string, object> d)
                {
                    if (d.ContainsKey(key)) yield return d;
                    foreach (object v in d.Values) stack.Push(v);
                }
                else if (o is List<object> l)
                    for (int j = l.Count - 1; j >= 0; j--) stack.Push(l[j]);
            }
        }

        /// <summary>Follows keys (string) and indexes (int) from <paramref name="node"/>; null where the path breaks.</summary>
        public static object Path(object node, params object[] steps)
        {
            foreach (object step in steps)
            {
                if (step is string k && node is Dictionary<string, object> d && d.TryGetValue(k, out object v)) node = v;
                else if (step is int n && node is List<object> l && n >= 0 && n < l.Count) node = l[n];
                else return null;
            }
            return node;
        }

        public static string Str(object node, params object[] steps) => Path(node, steps) as string;

        /// <summary>The text of a YouTube "runs" object ({"runs":[{"text":..},..]}), joined.</summary>
        public static string Runs(object node)
        {
            if (!(Path(node, "runs") is List<object> runs)) return Str(node, "simpleText");
            var sb = new StringBuilder();
            foreach (object r in runs) sb.Append(Str(r, "text"));
            return sb.ToString();
        }

        private static object Value(string s, ref int i)
        {
            Skip(s, ref i);
            if (i >= s.Length) throw new FormatException("JSON ends early");
            char c = s[i];
            if (c == '{') return Obj(s, ref i);
            if (c == '[') return Arr(s, ref i);
            if (c == '"') return Str(s, ref i);
            if (c == 't' && string.CompareOrdinal(s, i, "true", 0, 4) == 0) { i += 4; return true; }
            if (c == 'f' && string.CompareOrdinal(s, i, "false", 0, 5) == 0) { i += 5; return false; }
            if (c == 'n' && string.CompareOrdinal(s, i, "null", 0, 4) == 0) { i += 4; return null; }
            int start = i;
            while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
            if (i == start) throw new FormatException("Bad JSON at " + i);
            return double.Parse(s.Substring(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        private static Dictionary<string, object> Obj(string s, ref int i)
        {
            var d = new Dictionary<string, object>();
            i++;
            Skip(s, ref i);
            if (i < s.Length && s[i] == '}') { i++; return d; }
            while (true)
            {
                Skip(s, ref i);
                string key = Str(s, ref i);
                Skip(s, ref i);
                if (i >= s.Length || s[i] != ':') throw new FormatException("Expected : at " + i);
                i++;
                d[key] = Value(s, ref i);
                Skip(s, ref i);
                if (i < s.Length && s[i] == ',') { i++; continue; }
                if (i < s.Length && s[i] == '}') { i++; return d; }
                throw new FormatException("Expected , or } at " + i);
            }
        }

        private static List<object> Arr(string s, ref int i)
        {
            var l = new List<object>();
            i++;
            Skip(s, ref i);
            if (i < s.Length && s[i] == ']') { i++; return l; }
            while (true)
            {
                l.Add(Value(s, ref i));
                Skip(s, ref i);
                if (i < s.Length && s[i] == ',') { i++; continue; }
                if (i < s.Length && s[i] == ']') { i++; return l; }
                throw new FormatException("Expected , or ] at " + i);
            }
        }

        private static string Str(string s, ref int i)
        {
            if (s[i] != '"') throw new FormatException("Expected string at " + i);
            i++;
            var sb = new StringBuilder();
            while (i < s.Length)
            {
                char c = s[i++];
                if (c == '"') return sb.ToString();
                if (c != '\\') { sb.Append(c); continue; }
                char e = s[i++];
                switch (e)
                {
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'u': sb.Append((char)int.Parse(s.Substring(i, 4), NumberStyles.HexNumber)); i += 4; break;
                    default: sb.Append(e); break;   // " \ /
                }
            }
            throw new FormatException("Unterminated string");
        }

        private static void Skip(string s, ref int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        }

        /// <summary>A JSON string literal, quotes included.</summary>
        public static string Quote(string s)
        {
            var sb = new StringBuilder("\"");
            foreach (char c in s ?? "")
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            return sb.Append('"').ToString();
        }
    }
}
