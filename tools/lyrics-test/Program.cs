using System;
using System.Linq;
using MMusic.Media;
using MMusic.Screens;

namespace MMusic
{
    // The plugin's Log writes to the game log; here it goes to the console.
    internal static class Log
    {
        public static void Info(string msg) => Console.WriteLine("[info] " + msg);
        public static void Error(string msg, Exception ex = null) => Console.WriteLine("[error] " + msg + (ex != null ? ": " + ex.Message : ""));
    }
}

namespace LyricsTest
{
    /// <summary>
    /// Looks up lyrics for YouTube videos the way the plugin does, and prints which source won, the line count and
    /// the first timings (not the words: lyrics are copyrighted). Usage: dotnet run -- [--text] videoId [duration_s] ...
    /// </summary>
    internal static class Program
    {
        private static int Main(string[] args)
        {
            if (args.Length >= 2 && (args[0] == "search" || args[0] == "browse"))
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                MMusic.Screens.SearchPage page = args[0] == "search"
                    ? MMusic.Screens.MusicSearch.Search(string.Join(" ", args.Skip(1)))
                    : MMusic.Screens.MusicSearch.Browse(args[1]);
                Console.WriteLine($"{page.Kind}: {page.Title} | {page.Subtitle} | thumb {(page.ThumbUrl != null)} | {page.Items.Count} items ({sw.Elapsed.TotalSeconds:0.0} s)");
                foreach (var i in page.Items)
                    Console.WriteLine($"  {i.Kind,-8} {i.Id,-36} {(i.Section ?? ""),-14} {i.Title} | {i.Subtitle} | artist {i.Artist} | {i.DurationS}s | thumb {i.ThumbUrl}");
                return 0;
            }
            bool text = args.Contains("--text");
            var ids = args.Where(a => a != "--text").ToList();
            if (ids.Count == 0) { Console.WriteLine("usage: LyricsTest [--text] <videoId>[:durationSeconds] ..."); return 1; }
            var finder = new LyricsFinder(new MMusic.Config());
            foreach (string arg in ids)
            {
                string[] parts = arg.Split(':');
                var track = new Track { Id = parts[0], Title = "", Uploader = "", DurationSeconds = parts.Length > 1 ? int.Parse(parts[1]) : 0 };
                var t0 = DateTime.UtcNow;
                LyricsDoc doc = finder.Find(track);
                double s = (DateTime.UtcNow - t0).TotalSeconds;
                if (doc == null) { Console.WriteLine($"{track.Id}: no lyrics ({s:0.0} s)"); continue; }
                Console.WriteLine($"{track.Id}: {doc.Lines.Count} lines, {(doc.Synced ? "synced" : "plain")}, from {doc.Source} ({s:0.0} s)");
                Console.WriteLine("  first starts (ms): " + string.Join(", ", doc.Lines.Take(5).Select(l => l.Ms)) +
                                  "  | last: " + doc.Lines.Last().Ms + " | longest line: " + doc.Lines.Max(l => l.Text.Length) + " chars");
                int timedLines = doc.Lines.Count(l => l.Words != null);
                if (timedLines > 0)
                {
                    var first = doc.Lines.First(l => l.Words != null);
                    Console.WriteLine($"  word-timed lines: {timedLines}/{doc.Lines.Count}, words: {doc.Lines.Sum(l => l.Words?.Count ?? 0)}; " +
                                      "first line's word starts (ms): " + string.Join(", ", first.Words.Select(w => w.Ms)));
                }
                if (text) foreach (var l in doc.Lines.Take(3)) Console.WriteLine($"  {l.Ms,7} {l.Text}");
            }
            return 0;
        }
    }
}
