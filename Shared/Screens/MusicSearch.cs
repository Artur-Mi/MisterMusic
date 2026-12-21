using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using MMusic.Media;

namespace MMusic.Screens
{
    public enum ResultKind : byte { Song = 1, Video = 2, Album = 3, Artist = 4, Playlist = 5 }

    public enum PageKind : byte { Search = 1, Album = 2, Playlist = 3, Artist = 4 }

    /// <summary>One row of a search or a page: a song or video to play, or an album, artist or playlist to open.</summary>
    public sealed class SearchItem
    {
        public ResultKind Kind;
        public string Id;          // video id (Song, Video) or browse id (Album, Artist, Playlist)
        public string Title;
        public string Subtitle;    // artist, album, year, plays...: what the app shows under the title
        public string Artist;      // songs and videos: who, for the queue's "uploader"
        public int DurationS;      // songs and videos; 0 when unknown
        public string ThumbUrl;
        public string Section;     // the shelf it came from on an artist page ("Albums", "Singles & EPs"); null in a search
    }

    public sealed class SearchPage
    {
        public PageKind Kind;
        public string Id;          // the browse id, or the query
        public string Title;
        public string Subtitle;
        public string ThumbUrl;
        public List<SearchItem> Items = new List<SearchItem>();

        /// <summary>The songs and videos on it, in order: what "play all" queues.</summary>
        public IEnumerable<SearchItem> Playable => Items.Where(i => i.Kind == ResultKind.Song || i.Kind == ResultKind.Video);
    }

    /// <summary>
    /// YouTube Music search and pages (album, playlist, artist) through its web app's API (WEB_REMIX), as the lyrics
    /// lookup uses. Unofficial: it may change. Every method blocks; call them from a Task.
    /// </summary>
    public static class MusicSearch
    {
        private const string Api = "https://music.youtube.com/youtubei/v1/";
        private const string Context = "{\"client\":{\"clientName\":\"WEB_REMIX\",\"clientVersion\":\"1.20241211.01.00\",\"hl\":\"en\"}}";
        public const int MaxItems = 60;

        public static SearchPage Search(string query)
        {
            object root = MiniJson.Parse(Web.PostJson(Api + "search?prettyPrint=false",
                "{\"context\":" + Context + ",\"query\":" + MiniJson.Quote(query) + "}"));
            var page = new SearchPage { Kind = PageKind.Search, Id = query, Title = query };
            var seen = new HashSet<string>();
            foreach (var d in Ordered(root))
            {
                SearchItem item = null;
                if (d.TryGetValue("musicCardShelfRenderer", out object card)) item = FromCard(card);
                else if (d.TryGetValue("musicResponsiveListItemRenderer", out object row)) item = FromRow(row, null);
                if (item != null && seen.Add(item.Id)) page.Items.Add(item);
                if (page.Items.Count >= MaxItems) break;
            }
            return page;
        }

        /// <summary>An album (MPREb...), playlist (VL...) or artist (UC...) page.</summary>
        public static SearchPage Browse(string browseId)
        {
            object root = MiniJson.Parse(Web.PostJson(Api + "browse?prettyPrint=false",
                "{\"context\":" + Context + ",\"browseId\":" + MiniJson.Quote(browseId) + "}"));
            var page = new SearchPage
            {
                Id = browseId,
                Kind = browseId.StartsWith("UC", StringComparison.Ordinal) ? PageKind.Artist
                     : browseId.StartsWith("MPRE", StringComparison.Ordinal) ? PageKind.Album : PageKind.Playlist,
            };
            ReadHeader(root, page);
            string albumArtist = page.Kind == PageKind.Album ? page.Subtitle : null;
            var seen = new HashSet<string>();
            foreach (var d in Ordered(root))
            {
                if (page.Items.Count >= MaxItems) break;
                if (d.TryGetValue("musicResponsiveListItemRenderer", out object row))
                {
                    SearchItem item = FromRow(row, page.Kind == PageKind.Artist ? "Top songs" : null, page.Kind == PageKind.Album);
                    if (item == null || !seen.Add(item.Id)) continue;
                    if (page.Kind == PageKind.Album)
                    {
                        if (item.Artist == null) item.Artist = FirstArtist(albumArtist);
                        item.Subtitle = item.Artist ?? item.Subtitle;
                        item.ThumbUrl = item.ThumbUrl ?? page.ThumbUrl;
                    }
                    page.Items.Add(item);
                }
                else if (d.TryGetValue("musicCarouselShelfRenderer", out object shelf))
                {
                    string section = MiniJson.Runs(MiniJson.Path(shelf, "header", "musicCarouselShelfBasicHeaderRenderer", "title"));
                    if (page.Kind != PageKind.Artist || section == null) continue;   // album pages: "Other versions", "Releases for you"
                    if (MiniJson.Path(shelf, "contents") is List<object> cards)
                        foreach (object c in cards)
                        {
                            SearchItem item = FromTwoRow(MiniJson.Path(c, "musicTwoRowItemRenderer"), section)
                                              ?? FromRow(MiniJson.Path(c, "musicResponsiveListItemRenderer"), section);
                            if (item != null && seen.Add(item.Id)) page.Items.Add(item);
                        }
                }
            }
            return page;
        }

        // ---- Parsing ----

        /// <summary>Every object holding one of the renderers we read, in document order, without looking inside them.</summary>
        private static IEnumerable<Dictionary<string, object>> Ordered(object node)
        {
            if (node is Dictionary<string, object> d)
            {
                if (d.ContainsKey("musicResponsiveListItemRenderer") || d.ContainsKey("musicCardShelfRenderer") ||
                    d.ContainsKey("musicCarouselShelfRenderer") || d.ContainsKey("musicTwoRowItemRenderer"))
                {
                    yield return d;
                    // The top result card lists a few songs under itself.
                    if (d.TryGetValue("musicCardShelfRenderer", out object card))
                        foreach (var x in Ordered(MiniJson.Path(card, "contents"))) yield return x;
                    yield break;
                }
                foreach (object v in d.Values)
                    foreach (var x in Ordered(v)) yield return x;
            }
            else if (node is List<object> l)
                foreach (object v in l)
                    foreach (var x in Ordered(v)) yield return x;
        }

        private static readonly Regex Clock = new Regex(@"^(\d{1,2}:)?\d{1,2}:\d{2}$", RegexOptions.Compiled);

        /// <summary>A list row: columns of text, a video id (to play) or a browse id (to open).</summary>
        private static SearchItem FromRow(object r, string section, bool albumTrack = false)
        {
            if (r == null) return null;
            var cols = new List<string>();
            if (MiniJson.Path(r, "flexColumns") is List<object> flex)
                foreach (object c in flex) cols.Add(MiniJson.Runs(MiniJson.Path(c, "musicResponsiveListItemFlexColumnRenderer", "text")) ?? "");
            if (cols.Count == 0 || string.IsNullOrWhiteSpace(cols[0])) return null;
            var item = new SearchItem { Title = cols[0].Trim(), Section = section, ThumbUrl = Thumb(r) };

            string videoId = MiniJson.Str(r, "playlistItemData", "videoId")
                             ?? MiniJson.Str(r, "overlay", "musicItemThumbnailOverlayRenderer", "content", "musicPlayButtonRenderer",
                                             "playNavigationEndpoint", "watchEndpoint", "videoId");
            string browseId = MiniJson.Str(r, "navigationEndpoint", "browseEndpoint", "browseId");

            // The rest of the columns: "Song • Radiohead • OK Computer • 4:24" in a search, "Radiohead | OK Computer" in a playlist.
            var parts = new List<string>();
            foreach (string col in cols.Skip(1))
                foreach (string p in col.Split('•'))
                    if (p.Trim().Length > 0) parts.Add(p.Trim());
            if (MiniJson.Path(r, "fixedColumns") is List<object> fixedCols)
                foreach (object c in fixedCols)
                {
                    string t = MiniJson.Runs(MiniJson.Path(c, "musicResponsiveListItemFixedColumnRenderer", "text"));
                    if (!string.IsNullOrWhiteSpace(t)) parts.Add(t.Trim());
                }

            string kindWord = parts.Count > 0 ? parts[0] : "";
            if (NotMusic(kindWord)) return null;
            ResultKind? kind = KindOf(kindWord);
            if (kind != null) parts.RemoveAt(0);
            if (videoId != null) kind = kind == ResultKind.Video ? ResultKind.Video : kind == null || kind == ResultKind.Song ? ResultKind.Song : kind;
            if (kind == null && browseId != null) kind = KindOfBrowse(browseId);
            if (kind == null) return null;
            if ((kind == ResultKind.Song || kind == ResultKind.Video) && videoId == null) return null;
            if (kind != ResultKind.Song && kind != ResultKind.Video && browseId == null) return null;
            item.Kind = kind.Value;
            item.Id = videoId != null && (kind == ResultKind.Song || kind == ResultKind.Video) ? videoId : browseId;

            foreach (string p in parts.ToList())
                if (Clock.IsMatch(p)) { item.DurationS = ParseClock(p); parts.Remove(p); }
            parts.RemoveAll(p => p.EndsWith(" plays", StringComparison.Ordinal) && item.Kind == ResultKind.Song && !albumTrack);
            if (item.Kind == ResultKind.Song || item.Kind == ResultKind.Video)
                item.Artist = parts.FirstOrDefault(p => !p.EndsWith(" views", StringComparison.Ordinal) && !p.EndsWith(" plays", StringComparison.Ordinal));
            item.Subtitle = string.Join(" · ", parts);
            return item;
        }

        /// <summary>The top result card of a search: an artist, album or song.</summary>
        private static SearchItem FromCard(object card)
        {
            object run = MiniJson.Path(card, "title", "runs", 0);
            string title = MiniJson.Str(run, "text");
            if (string.IsNullOrWhiteSpace(title)) return null;
            string[] sub = (MiniJson.Runs(MiniJson.Path(card, "subtitle")) ?? "").Split('•').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
            if (sub.Length > 0 && NotMusic(sub[0])) return null;
            ResultKind? kind = sub.Length > 0 ? KindOf(sub[0]) : null;
            string videoId = MiniJson.Str(run, "navigationEndpoint", "watchEndpoint", "videoId");
            string browseId = MiniJson.Str(run, "navigationEndpoint", "browseEndpoint", "browseId");
            if (kind == null) kind = videoId != null ? ResultKind.Song : browseId != null ? KindOfBrowse(browseId) : null;
            if (kind == null) return null;
            bool playable = kind == ResultKind.Song || kind == ResultKind.Video;
            string id = playable ? videoId : browseId;
            if (id == null) return null;
            var rest = sub.Skip(1).ToList();
            var item = new SearchItem { Kind = kind.Value, Id = id, Title = title.Trim(), ThumbUrl = Thumb(card) };
            foreach (string p in rest.ToList())
                if (Clock.IsMatch(p)) { item.DurationS = ParseClock(p); rest.Remove(p); }
            if (playable) item.Artist = rest.FirstOrDefault();
            item.Subtitle = string.Join(" · ", rest);
            return item;
        }

        /// <summary>A card on a carousel (an artist page's albums, singles, videos, playlists, similar artists).</summary>
        private static SearchItem FromTwoRow(object r, string section)
        {
            if (r == null) return null;
            string title = MiniJson.Runs(MiniJson.Path(r, "title"));
            if (string.IsNullOrWhiteSpace(title)) return null;
            string videoId = MiniJson.Str(r, "navigationEndpoint", "watchEndpoint", "videoId");
            string browseId = MiniJson.Str(r, "navigationEndpoint", "browseEndpoint", "browseId");
            ResultKind? kind = videoId != null ? ResultKind.Video : browseId != null ? KindOfBrowse(browseId) : null;
            if (kind == null) return null;
            string subtitle = (MiniJson.Runs(MiniJson.Path(r, "subtitle")) ?? "").Replace(" • ", " · ").Trim();
            return new SearchItem
            {
                Kind = kind.Value,
                Id = videoId ?? browseId,
                Title = title.Trim(),
                Subtitle = subtitle,
                Artist = videoId != null ? subtitle.Split('·')[0].Trim() : null,
                ThumbUrl = Thumb(MiniJson.Path(r, "thumbnailRenderer")),
                Section = section,
            };
        }

        private static void ReadHeader(object root, SearchPage page)
        {
            foreach (string key in new[] { "musicResponsiveHeaderRenderer", "musicImmersiveHeaderRenderer", "musicVisualHeaderRenderer",
                                           "musicDetailHeaderRenderer", "musicEditablePlaylistDetailHeaderRenderer" })
            {
                var h = MiniJson.FindAll(root, key).FirstOrDefault();
                if (h == null) continue;
                object r = h[key];
                if (key == "musicEditablePlaylistDetailHeaderRenderer")
                    r = MiniJson.Path(r, "header", "musicResponsiveHeaderRenderer") ?? MiniJson.Path(r, "header", "musicDetailHeaderRenderer") ?? r;
                page.Title = page.Title ?? MiniJson.Runs(MiniJson.Path(r, "title"));
                string strap = MiniJson.Runs(MiniJson.Path(r, "straplineTextOne"));
                string sub = MiniJson.Runs(MiniJson.Path(r, "subtitle"));
                page.Subtitle = page.Subtitle ?? (!string.IsNullOrWhiteSpace(strap) ? strap : sub)?.Replace(" • ", " · ").Trim();
                page.ThumbUrl = page.ThumbUrl ?? Thumb(r);
            }
            if (string.IsNullOrWhiteSpace(page.Title)) page.Title = page.Kind.ToString();
        }

        private static ResultKind? KindOf(string word)
        {
            switch (word)
            {
                case "Song": return ResultKind.Song;
                case "Video": return ResultKind.Video;
                case "Album": case "Single": case "EP": return ResultKind.Album;
                case "Artist": return ResultKind.Artist;
                case "Playlist": case "Chart": return ResultKind.Playlist;
                default: return null;   // episodes, podcasts, profiles: not music we can queue
            }
        }

        private static bool NotMusic(string word) =>
            word == "Episode" || word == "Podcast" || word == "Profile" || word == "Audiobook";

        private static ResultKind? KindOfBrowse(string id)
        {
            if (id.StartsWith("MPRE", StringComparison.Ordinal)) return ResultKind.Album;
            if (id.StartsWith("VL", StringComparison.Ordinal)) return ResultKind.Playlist;
            if (id.StartsWith("UC", StringComparison.Ordinal)) return ResultKind.Artist;
            return null;   // MPSP (podcasts) and the rest
        }

        /// <summary>The smallest thumbnail that's still at least 60 px, else the largest.</summary>
        private static string Thumb(object node)
        {
            var thumbs = MiniJson.FindAll(node, "thumbnails").FirstOrDefault()?["thumbnails"] as List<object>;
            if (thumbs == null || thumbs.Count == 0) return null;
            object best = null;
            double bestW = double.MaxValue;
            foreach (object t in thumbs)
            {
                double w = MiniJson.Path(t, "width") is double x ? x : 0;
                if (w >= 60 && w < bestW) { best = t; bestW = w; }
            }
            string url = MiniJson.Str(best ?? thumbs[thumbs.Count - 1], "url");
            return url != null && url.StartsWith("//", StringComparison.Ordinal) ? "https:" + url : url;
        }

        private static string FirstArtist(string subtitle) =>
            subtitle?.Split('·').Select(s => s.Trim()).FirstOrDefault(s => s.Length > 0 && KindOf(s) == null && !Regex.IsMatch(s, @"^\d{4}$"));

        private static int ParseClock(string s)
        {
            int total = 0;
            foreach (string part in s.Split(':'))
                total = total * 60 + int.Parse(part, CultureInfo.InvariantCulture);
            return total;
        }
    }
}
