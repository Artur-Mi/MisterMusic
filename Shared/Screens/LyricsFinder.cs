using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using MMusic.Media;

namespace MMusic.Screens
{
    public sealed class LyricsLine
    {
        public int Ms;        // start, from the start of the track; 0 for every line of unsynced lyrics
        public string Text;
        public List<LyricsWord> Words;   // word-timed sources only: where each word (or syllable) starts
    }

    public struct LyricsWord
    {
        public int Char;      // index into the line's Text where it begins
        public int Ms;        // when it's sung, from the start of the track
    }

    public sealed class LyricsDoc
    {
        public uint Id;
        public bool Synced;   // false: plain text, no timings
        public string Source;
        public List<LyricsLine> Lines = new List<LyricsLine>();
    }

    /// <summary>
    /// Finds lyrics for a track, in the background, once per track. Sources, best first (the idea comes from Metrolist,
    /// the open-source YouTube Music app: try several, keep the best timing; the code is our own):
    ///  1. YouTube Music's timed lyrics for this exact video (asked as the Android app). Same upload, so the timing fits.
    ///  2. LRCLIB synced lyrics, by artist and title, only within 2 s of the track's length: a music video with an intro
    ///     is longer than the song, and the audio release's timings would run early on it.
    ///  3. The uploader's own subtitles on the video (yt-dlp, never automatic captions: those garble songs).
    ///  4. Plain lyrics, no timings: YouTube Music's, else LRCLIB's within 10 s.
    /// Then word timings: BetterLyrics (lyrics-api.boidu.dev, the word-timed source Metrolist uses) by artist, title and
    /// length. It replaces the lines above only when its lines start where theirs do, give or take one steady shift
    /// (a music video's intro), so its timing is known to fit this upload; with no timed lines to check against, never.
    /// The YouTube Music lookup also gives a clean artist and title for LRCLIB ("Get Lucky", not "... (Official Audio)").
    /// Results and misses are kept for the session.
    /// </summary>
    public sealed class LyricsFinder
    {
        private const string YtMusic = "https://music.youtube.com/youtubei/v1/";
        private const string WebClient = "{\"client\":{\"clientName\":\"WEB_REMIX\",\"clientVersion\":\"1.20241211.01.00\",\"hl\":\"en\"}}";
        private const string AndroidClient = "{\"client\":{\"clientName\":\"ANDROID_MUSIC\",\"clientVersion\":\"8.25.52\",\"androidSdkVersion\":34,\"osName\":\"Android\",\"osVersion\":\"14\",\"hl\":\"en\"}}";
        private const string AndroidAgent = "com.google.android.apps.youtube.music/8.25.52 (Linux; U; Android 14) gzip";
        private const int MaxLines = 400;
        private const int MaxLineChars = 200;
        private const int MaxWordsPerLine = 100;

        private readonly Config m_config;
        private readonly ConcurrentDictionary<string, LyricsDoc> m_done = new ConcurrentDictionary<string, LyricsDoc>();
        private readonly ConcurrentDictionary<string, bool> m_pending = new ConcurrentDictionary<string, bool>();

        public LyricsFinder(Config config) => m_config = config;

        public const byte Off = 0, Looking = 1, Found = 2, NotFound = 3;

        /// <summary>
        /// The lyrics when found, else null; <paramref name="status"/> says why (Off, Looking, Found, NotFound).
        /// Starts the lookup the first time a track is asked for.
        /// </summary>
        public LyricsDoc Get(Track track, out byte status)
        {
            status = Off;
            if (track == null || !m_config.Lyrics || !IsVideoId(track.Id) || track.LocalPath != null) return null;
            string key = track.Id;
            if (m_done.TryGetValue(key, out LyricsDoc doc))
            {
                status = doc != null ? Found : NotFound;
                return doc;
            }
            status = Looking;
            if (m_pending.TryAdd(key, true))
                Task.Run(() =>
                {
                    LyricsDoc result = null;
                    try { result = Find(track); }
                    catch (Exception ex) { Log.Error("Lyrics lookup failed for " + track.Url, ex); }
                    if (m_done.Count > 300) m_done.Clear();
                    m_done[key] = result;
                    m_pending.TryRemove(key, out _);
                    Log.Info(result == null ? $"No lyrics for {track.Title} [{track.Id}]"
                        : $"Lyrics for {track.Title} [{track.Id}]: {result.Lines.Count} lines, {(result.Synced ? "synced" : "plain")}, from {result.Source}");
                });
            return null;
        }

        /// <summary>The whole lookup, blocking. Public for tests (tools/lyrics-test).</summary>
        public LyricsDoc Find(Track track)
        {
            string artist = null, title = null;
            int duration = track.DurationSeconds;
            LyricsDoc lines = FindLines(track, ref artist, ref title, ref duration, out List<object> lrclib);
            if (artist == null || title == null) GuessFromTitle(track, ref artist, ref title);
            title = CleanTitle(title);
            if (artist != null && title.StartsWith(artist + " - ", StringComparison.OrdinalIgnoreCase))
                title = title.Substring(artist.Length + 3);   // "Daft Punk - Get Lucky" by Daft Punk

            if (lines != null && lines.Synced)
            {
                try
                {
                    LyricsDoc words = null;
                    foreach (int d in SongLengths(duration, lrclib))
                        if ((words = BetterLyrics(artist, title, d)) != null) break;
                    if (words != null && Fits(words, lines, out int shiftMs))
                    {
                        if (shiftMs != 0)
                        {
                            foreach (LyricsLine l in words.Lines)
                            {
                                l.Ms += shiftMs;
                                if (l.Words != null)
                                    for (int i = 0; i < l.Words.Count; i++)
                                        l.Words[i] = new LyricsWord { Char = l.Words[i].Char, Ms = l.Words[i].Ms + shiftMs };
                            }
                            words.Source += $" (moved {shiftMs / 1000.0:+0.0;-0.0} s to fit)";
                        }
                        return Done(words, track);
                    }
                }
                catch (Exception ex) { Log.Error("BetterLyrics lookup failed for " + artist + " - " + title, ex); }
            }
            return lines == null ? null : Done(lines, track);
        }

        /// <summary>The line-timed (or plain) lyrics, sources 1 to 4.</summary>
        private LyricsDoc FindLines(Track track, ref string artist, ref string title, ref int duration, out List<object> lrclib)
        {
            LyricsDoc plain = null;
            lrclib = null;

            // 1. YouTube Music
            string browseId = null;
            try
            {
                object next = MiniJson.Parse(Web.PostJson(YtMusic + "next?prettyPrint=false",
                    "{\"context\":" + WebClient + ",\"videoId\":" + MiniJson.Quote(track.Id) + "}"));
                browseId = LyricsBrowseId(next);
                ReadMetadata(next, track.Id, ref artist, ref title, ref duration);
                if (browseId != null)
                {
                    object android = MiniJson.Parse(Web.PostJson(YtMusic + "browse?prettyPrint=false",
                        "{\"context\":" + AndroidClient + ",\"browseId\":" + MiniJson.Quote(browseId) + "}",
                        new Dictionary<string, string> { { "User-Agent", AndroidAgent } }));
                    LyricsDoc timed = TimedLyrics(android);
                    if (timed != null && timed.Synced) return timed;
                    plain = timed;
                }
            }
            catch (Exception ex) { Log.Error("YouTube Music lyrics lookup failed for " + track.Id, ex); }

            if (artist == null || title == null) GuessFromTitle(track, ref artist, ref title);
            title = CleanTitle(title);

            // 2. LRCLIB, synced, same length
            try
            {
                lrclib = LrcLibSearch(artist, title);
                LyricsDoc synced = PickLrcLib(lrclib, duration, 2, synced: true);
                if (synced != null) return synced;
            }
            catch (Exception ex) { Log.Error("LRCLIB lookup failed for " + artist + " - " + title, ex); }

            // 3. The uploader's subtitles
            try
            {
                LyricsDoc subs = UploaderSubtitles(track);
                if (subs != null) return subs;
            }
            catch (Exception ex) { Log.Error("Subtitle lookup failed for " + track.Id, ex); }

            // 4. Plain
            if (plain == null && browseId != null)
            {
                try
                {
                    object web = MiniJson.Parse(Web.PostJson(YtMusic + "browse?prettyPrint=false",
                        "{\"context\":" + WebClient + ",\"browseId\":" + MiniJson.Quote(browseId) + "}"));
                    plain = PlainLyrics(web);
                }
                catch (Exception ex) { Log.Error("YouTube Music plain lyrics failed for " + track.Id, ex); }
            }
            if (plain == null && lrclib != null) plain = PickLrcLib(lrclib, duration, 10, synced: false);
            return plain;
        }

        private static LyricsDoc Done(LyricsDoc doc, Track track)
        {
            doc.Lines = doc.Lines.Where(l => !string.IsNullOrWhiteSpace(l.Text)).Take(MaxLines)
                .Select(l =>
                {
                    string text = l.Text.Length > MaxLineChars ? l.Text.Substring(0, MaxLineChars) : l.Text;
                    List<LyricsWord> words = l.Words?.Where(w => w.Char < text.Length).Take(MaxWordsPerLine)
                        .Select(w => new LyricsWord { Char = w.Char, Ms = Math.Max(0, w.Ms) }).ToList();
                    return new LyricsLine { Ms = Math.Max(0, l.Ms), Text = text, Words = words != null && words.Count > 0 ? words : null };
                })
                .ToList();
            if (doc.Lines.Count == 0) return null;
            doc.Id = Hash("lyrics:" + track.Id);
            return doc;
        }

        // ---- YouTube Music ----

        private static string LyricsBrowseId(object next)
        {
            foreach (var d in MiniJson.FindAll(next, "browseId"))
                if (d["browseId"] is string id && id.StartsWith("MPLYt", StringComparison.Ordinal))
                    return id;
            return null;
        }

        private static void ReadMetadata(object next, string videoId, ref string artist, ref string title, ref int duration)
        {
            foreach (var d in MiniJson.FindAll(next, "playlistPanelVideoRenderer"))
            {
                object r = d["playlistPanelVideoRenderer"];
                if (MiniJson.Str(r, "videoId") != videoId) continue;
                title = MiniJson.Runs(MiniJson.Path(r, "title"));
                // "Daft Punk • 889M views • 5.4M likes", or "Daft Punk, Pharrell Williams & Nile Rodgers • Album • 2013"
                string byline = MiniJson.Runs(MiniJson.Path(r, "longBylineText")) ?? "";
                string first = byline.Split('•')[0].Trim();
                if (first.Length > 0) artist = Regex.Split(first, @"\s*(,|&)\s*")[0].Trim();
                int len = ParseClock(MiniJson.Runs(MiniJson.Path(r, "lengthText")));
                if (duration <= 0 && len > 0) duration = len;
                return;
            }
        }

        // timedLyricsData: [{ "lyricLine": "...", "cueRange": { "startTimeMilliseconds": "31650", ... } }, ...]
        private static LyricsDoc TimedLyrics(object browse)
        {
            foreach (var d in MiniJson.FindAll(browse, "timedLyricsData"))
            {
                if (!(d["timedLyricsData"] is List<object> list) || list.Count == 0) continue;
                var doc = new LyricsDoc { Source = "YouTube Music" };
                int timed = 0;
                foreach (object e in list)
                {
                    string text = MiniJson.Str(e, "lyricLine");
                    string start = MiniJson.Str(e, "cueRange", "startTimeMilliseconds");
                    int ms = 0;
                    if (start != null && int.TryParse(start, NumberStyles.Integer, CultureInfo.InvariantCulture, out ms)) timed++;
                    doc.Lines.Add(new LyricsLine { Ms = ms, Text = Clean(text) });
                }
                doc.Synced = timed >= list.Count * 3 / 4;
                if (!doc.Synced) foreach (var l in doc.Lines) l.Ms = 0;
                return doc;
            }
            return null;
        }

        private static LyricsDoc PlainLyrics(object browse)
        {
            foreach (var d in MiniJson.FindAll(browse, "musicDescriptionShelfRenderer"))
            {
                string text = MiniJson.Runs(MiniJson.Path(d["musicDescriptionShelfRenderer"], "description"));
                if (string.IsNullOrWhiteSpace(text)) continue;
                string footer = MiniJson.Runs(MiniJson.Path(d["musicDescriptionShelfRenderer"], "footer"));
                return Plain(text, "YouTube Music" + (string.IsNullOrEmpty(footer) ? "" : " (" + footer.Replace("Source:", "").Trim() + ")"));
            }
            return null;
        }

        // ---- BetterLyrics: word-timed TTML ----

        /// <summary>
        /// The lengths to ask BetterLyrics with: this upload's, then the one LRCLIB lists most for the song if that's
        /// different (a music video runs longer than the song). Without a key BetterLyrics only answers queries it has
        /// cached, and its cache goes by the song's own length.
        /// </summary>
        private static IEnumerable<int> SongLengths(int duration, List<object> lrclib)
        {
            if (duration > 0) yield return duration;
            if (lrclib == null) yield break;
            int other = lrclib.Select(r => MiniJson.Path(r, "duration") is double d ? (int)Math.Round(d) : 0)
                .Where(d => d > 0 && Math.Abs(d - duration) > 2)
                .GroupBy(d => d).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();
            if (other > 0) yield return other;
        }

        private static LyricsDoc BetterLyrics(string artist, string title, int duration)
        {
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist)) return null;
            string url = "https://lyrics-api.boidu.dev/getLyrics?s=" + Web.Escape(title) + "&a=" + Web.Escape(artist) +
                         (duration > 0 ? "&d=" + duration : "");
            string body;
            try { body = Web.Get(url, new Dictionary<string, string> { { "Accept", "application/json" } }); }
            catch (System.Net.WebException ex) when (ex.Response is System.Net.HttpWebResponse r &&
                                                     ((int)r.StatusCode == 401 || (int)r.StatusCode == 429))
            {
                return null;   // 401: not in its cache (fresh lookups need a key); 429: asked too often
            }
            string ttml = body == null ? null : MiniJson.Str(MiniJson.Parse(body), "ttml");
            return string.IsNullOrWhiteSpace(ttml) ? null : ParseTtml(ttml, "BetterLyrics");
        }

        private static readonly Regex TtmlLine = new Regex(@"<p\b([^>]*)>(.*?)</p>", RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex TtmlSpan = new Regex(@"<span\b([^>]*)>([^<]*)</span>", RegexOptions.Compiled);
        private static readonly Regex TtmlBackground = new Regex(@"<span[^>]*ttm:role=""x-[^""]*""[^>]*>(?:[^<]*<span[^>]*>[^<]*</span>)*[^<]*</span>", RegexOptions.Compiled);
        private static readonly Regex TtmlBegin = new Regex(@"\bbegin=""([^""]+)""", RegexOptions.Compiled);

        /// <summary>
        /// Apple-style lyrics TTML: one &lt;p begin&gt; per line, one &lt;span begin&gt; per word or syllable (syllables of a
        /// word touch, words have a space between them). Background vocals and translations (ttm:role="x-...") are left
        /// out. Line-timed TTML (no spans) gives lines without words.
        /// </summary>
        private static LyricsDoc ParseTtml(string ttml, string source)
        {
            int bodyAt = ttml.IndexOf("<body", StringComparison.Ordinal);
            if (bodyAt < 0) return null;
            var doc = new LyricsDoc { Synced = true, Source = source };
            foreach (Match p in TtmlLine.Matches(ttml.Substring(bodyAt)))
            {
                Match lb = TtmlBegin.Match(p.Groups[1].Value);
                if (!lb.Success) continue;
                int lineMs = TtmlTime(lb.Groups[1].Value);
                string inner = TtmlBackground.Replace(p.Groups[2].Value, "");
                var line = new LyricsLine { Ms = lineMs, Words = new List<LyricsWord>() };
                var text = new StringBuilder();
                int last = 0;
                foreach (Match sp in TtmlSpan.Matches(inner))
                {
                    if (sp.Index > last && inner.Substring(last, sp.Index - last).Trim().Length == 0 && sp.Index - last > 0 && text.Length > 0)
                        text.Append(' ');   // a space between spans: the next one is a new word
                    last = sp.Index + sp.Length;
                    Match sb = TtmlBegin.Match(sp.Groups[1].Value);
                    string piece = Entities(sp.Groups[2].Value);
                    if (piece.Length == 0) continue;
                    if (sb.Success) line.Words.Add(new LyricsWord { Char = text.Length, Ms = TtmlTime(sb.Groups[1].Value) });
                    text.Append(piece);
                }
                if (line.Words.Count == 0)   // line-timed: the text sits in the <p>
                {
                    text.Append(Entities(Regex.Replace(inner, "<[^>]+>", "")));
                    line.Words = null;
                }
                line.Text = Clean(Regex.Replace(text.ToString(), @"\s+", " "));
                if (line.Text.Length > 0) doc.Lines.Add(line);
            }
            doc.Lines.Sort((a, b) => a.Ms.CompareTo(b.Ms));
            return doc.Lines.Count >= 4 ? doc : null;
        }

        /// <summary>"22.000", "4:06.399" or "0:04:06.399" → ms.</summary>
        private static int TtmlTime(string t)
        {
            double total = 0;
            foreach (string part in t.Trim().TrimEnd('s').Split(':'))
                total = total * 60 + double.Parse(part, NumberStyles.Float, CultureInfo.InvariantCulture);
            return (int)Math.Round(total * 1000);
        }

        private static string Entities(string s) =>
            s.Replace("&apos;", "'").Replace("&quot;", "\"").Replace("&lt;", "<").Replace("&gt;", ">")
             .Replace("&#39;", "'").Replace("&amp;", "&");

        /// <summary>
        /// Whether word-timed lyrics fit this upload: most of their lines start where the timed lines found for it do,
        /// after one shift that is the same for all of them (0 for the same recording, a few seconds for a video with an
        /// intro). <paramref name="shiftMs"/> is that shift, 0 when it's under 0.3 s.
        /// </summary>
        private static bool Fits(LyricsDoc words, LyricsDoc lines, out int shiftMs)
        {
            shiftMs = 0;
            int withWords = words.Lines.Count(l => l.Words != null);
            if (withWords < words.Lines.Count / 2 || lines.Lines.Count < 4) return false;
            var deltas = new List<int>();
            var starts = lines.Lines.Select(l => l.Ms).OrderBy(x => x).ToList();
            foreach (LyricsLine l in words.Lines)
            {
                int best = int.MaxValue;
                foreach (int st in starts)
                    if (Math.Abs(st - l.Ms) < Math.Abs(best)) best = st - l.Ms;
                if (best != int.MaxValue && Math.Abs(best) < 30000) deltas.Add(best);
            }
            if (deltas.Count < 4) return false;
            deltas.Sort();
            int median = deltas[deltas.Count / 2];
            int close = deltas.Count(d => Math.Abs(d - median) <= 700);
            if (close < words.Lines.Count * 6 / 10) return false;
            shiftMs = Math.Abs(median) >= 300 ? median : 0;
            return true;
        }

        // ---- LRCLIB ----

        private static List<object> LrcLibSearch(string artist, string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return null;
            string url = "https://lrclib.net/api/search?track_name=" + Web.Escape(title) +
                         (string.IsNullOrWhiteSpace(artist) ? "" : "&artist_name=" + Web.Escape(artist));
            var list = MiniJson.Parse(Web.Get(url) ?? "[]") as List<object>;
            if ((list == null || list.Count == 0) && !string.IsNullOrWhiteSpace(artist))
                list = MiniJson.Parse(Web.Get("https://lrclib.net/api/search?q=" + Web.Escape(artist + " " + title)) ?? "[]") as List<object>;
            return list;
        }

        private static LyricsDoc PickLrcLib(List<object> results, int duration, int toleranceS, bool synced)
        {
            if (results == null || duration <= 0) return null;   // without a length there's no telling the versions apart
            object best = null;
            double bestDiff = double.MaxValue;
            foreach (object r in results)
            {
                string text = MiniJson.Str(r, synced ? "syncedLyrics" : "plainLyrics");
                if (string.IsNullOrWhiteSpace(text) || MiniJson.Path(r, "instrumental") is bool inst && inst) continue;
                if (!(MiniJson.Path(r, "duration") is double d)) continue;
                double diff = Math.Abs(d - duration);
                if (diff <= toleranceS && diff < bestDiff) { best = r; bestDiff = diff; }
            }
            if (best == null) return null;
            return synced ? ParseLrc(MiniJson.Str(best, "syncedLyrics"), "LRCLIB")
                          : Plain(MiniJson.Str(best, "plainLyrics"), "LRCLIB");
        }

        private static readonly Regex LrcTime = new Regex(@"^\[(\d{1,3}):(\d{2})(?:[.:](\d{1,3}))?\]", RegexOptions.Compiled);

        /// <summary>"[mm:ss.xx] text" lines; a line may carry several stamps (a repeated chorus).</summary>
        private static LyricsDoc ParseLrc(string lrc, string source)
        {
            var doc = new LyricsDoc { Synced = true, Source = source };
            foreach (string raw in lrc.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                var stamps = new List<int>();
                Match m;
                while ((m = LrcTime.Match(line)).Success)
                {
                    int ms = int.Parse(m.Groups[1].Value) * 60000 + int.Parse(m.Groups[2].Value) * 1000;
                    if (m.Groups[3].Success)
                    {
                        string f = m.Groups[3].Value;
                        ms += int.Parse(f) * (f.Length == 1 ? 100 : f.Length == 2 ? 10 : 1);
                    }
                    stamps.Add(ms);
                    line = line.Substring(m.Length);
                }
                string text = Clean(line);
                foreach (int ms in stamps) doc.Lines.Add(new LyricsLine { Ms = ms, Text = text });
            }
            doc.Lines.Sort((a, b) => a.Ms.CompareTo(b.Ms));
            return doc.Lines.Count > 0 ? doc : null;
        }

        // ---- The uploader's subtitles (yt-dlp) ----

        private LyricsDoc UploaderSubtitles(Track track)
        {
            string dir = Path.Combine(Path.GetTempPath(), "mmusic-subs-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var args = new List<string>
                {
                    "--skip-download", "--no-warnings", "--ignore-config", "--no-cache-dir", "--no-playlist",
                    "--write-subs", "--sub-langs", "all,-live_chat", "--sub-format", "json3",
                    "-o", Path.Combine(dir, "s.%(ext)s"), "--", track.Url,
                };
                var psi = new ProcessStartInfo(m_config.YtDlpPath, ProcessArgs.Join(args))
                {
                    UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
                };
                using (var p = Process.Start(psi))
                {
                    p.OutputDataReceived += (_, __) => { };
                    p.ErrorDataReceived += (_, __) => { };
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    if (!p.WaitForExit(30_000)) { try { p.Kill(); } catch { } return null; }
                }
                // English first, then whatever the uploader gave.
                var files = Directory.GetFiles(dir, "*.json3").OrderBy(f => Path.GetFileName(f).StartsWith("s.en") ? 0 : 1).ToList();
                foreach (string file in files)
                {
                    LyricsDoc doc = ParseJson3(File.ReadAllText(file, Encoding.UTF8));
                    if (doc != null) return doc;
                }
                return null;
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        private static LyricsDoc ParseJson3(string json)
        {
            if (!(MiniJson.Path(MiniJson.Parse(json), "events") is List<object> events)) return null;
            var doc = new LyricsDoc { Synced = true, Source = "YouTube subtitles" };
            foreach (object e in events)
            {
                if (!(MiniJson.Path(e, "segs") is List<object> segs) || !(MiniJson.Path(e, "tStartMs") is double start)) continue;
                var sb = new StringBuilder();
                foreach (object s in segs) sb.Append(MiniJson.Str(s, "utf8"));
                foreach (string part in sb.ToString().Split('\n'))
                {
                    string text = Clean(part);
                    if (text.Length == 0 || text.StartsWith("[") && text.EndsWith("]")) continue;   // [Music], [Applause]
                    doc.Lines.Add(new LyricsLine { Ms = (int)start, Text = text });
                }
            }
            return doc.Lines.Count >= 4 ? doc : null;   // a title card or a credit is not lyrics
        }

        // ---- Text ----

        private static LyricsDoc Plain(string text, string source)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var doc = new LyricsDoc { Synced = false, Source = source };
            foreach (string line in text.Split('\n'))
                doc.Lines.Add(new LyricsLine { Text = Clean(line) });
            return doc;
        }

        private static string Clean(string s) => (s ?? "").Replace("♪", "").Replace("\r", "").Trim();

        /// <summary>"Artist - Title (Official Video)" → artist, title. The channel stands in for the artist otherwise.</summary>
        private static void GuessFromTitle(Track track, ref string artist, ref string title)
        {
            string t = track.Title ?? "";
            int dash = t.IndexOf(" - ", StringComparison.Ordinal);
            if (dash > 0)
            {
                artist = artist ?? t.Substring(0, dash).Trim();
                title = title ?? t.Substring(dash + 3).Trim();
            }
            artist = artist ?? Regex.Replace(track.Uploader ?? "", @"\s*-\s*Topic$|VEVO$", "", RegexOptions.IgnoreCase).Trim();
            title = title ?? t;
        }

        /// <summary>Drops what lyrics databases don't have in titles: (Official Video), [feat. X], "ft. X".</summary>
        public static string CleanTitle(string title)
        {
            string t = Regex.Replace(title ?? "", @"\s*[\(\[][^\)\]]*[\)\]]", "");
            t = Regex.Replace(t, @"\s+(ft\.?|feat\.?|featuring)\s.*$", "", RegexOptions.IgnoreCase);
            t = t.Trim(' ', '-', '|');
            return t.Length > 0 ? t : (title ?? "").Trim();
        }

        private static int ParseClock(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            int total = 0;
            foreach (string part in s.Split(':'))
            {
                if (!int.TryParse(part, out int n)) return 0;
                total = total * 60 + n;
            }
            return total;
        }

        private static bool IsVideoId(string id)
        {
            if (id == null || id.Length != 11) return false;
            foreach (char c in id)
                if (!(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' || c == '-' || c == '_'))
                    return false;
            return true;
        }

        private static uint Hash(string s)
        {
            uint h = 2166136261;
            foreach (char c in s) { h ^= c; h *= 16777619; }
            return h == 0 ? 1 : h;
        }
    }
}
