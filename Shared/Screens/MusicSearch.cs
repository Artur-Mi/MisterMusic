using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using MMusic.Media;

namespace MMusic.Screens
{
    public enum ResultKind : byte { Song = 1, Video = 2, Album = 3, Artist = 4, Playlist = 5, More = 6 }

    public enum PageKind : byte { Search = 1, Album = 2, Playlist = 3, Artist = 4 }

    /// <summary>One row of a search or a page: a song or video to play, or an album, artist or playlist to open. More: the rest of its section.</summary>
    public sealed class SearchItem
    {
        public ResultKind Kind;
        public string Id;          // video id (Song, Video) or browse id (Album, Artist, Playlist)
        public string Title;
        public string Subtitle;    // artist, album, year, plays...: what the app shows under the title
        public string Artist;      // songs and videos: who, for the queue's "uploader"
        public int DurationS;      // songs and videos; 0 when unknown
        public string ThumbUrl;    // an ArtUrl.Standard address, here and on the page: also the song's picture in the queue
        public string Section;     // the shelf it came from on an artist page ("Albums", "Singles & EPs"); null in a search
        public string BrowseId, BrowseParams;   // More: the page to open
    }

    public sealed class SearchPage
    {
        public PageKind Kind;
        public string Id;          // the browse id, or the query
        public string Title;
        public string Subtitle;
        public string ThumbUrl;
        public string MixId;       // artists: what their Play button plays (MusicSearch.Mix); null if YouTube has none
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
        public const int MaxItems = 100;

        private const int MaxFullSearch = 40;   // two answers of 20

        /// <summary>
        /// A search. Without <paramref name="kind"/>, what YouTube Music finds best, which is only a few of each kind; with
        /// it, its full search for songs, videos, albums, artists or playlists.
        /// </summary>
        public static SearchPage Search(string query, ResultKind? kind = null)
        {
            string filter = kind != null ? ",\"params\":" + MiniJson.Quote(FilterOf(kind.Value)) : "";
            object root = Post("search", "\"query\":" + MiniJson.Quote(query) + filter);
            var page = new SearchPage { Kind = PageKind.Search, Id = kind == null ? query : "all:" + (int)kind + ":" + query, Title = query };
            int max = kind == null ? MaxItems : MaxFullSearch;
            var seen = new HashSet<string>();
            while (true)
            {
                foreach (var d in Ordered(root))
                {
                    SearchItem item = null;
                    if (d.TryGetValue("musicCardShelfRenderer", out object card)) item = FromCard(card);
                    else if (d.TryGetValue("musicResponsiveListItemRenderer", out object row)) item = FromRow(row, null, known: kind);
                    if (item != null && (kind == null || item.Kind == kind) && seen.Add(item.Id)) page.Items.Add(item);
                    if (page.Items.Count >= max) break;
                }
                string next = kind != null && page.Items.Count < max ? Continuation(root) : null;
                if (next == null) break;
                root = Post("search", null, next);
            }
            Tidy(page);
            return page;
        }

        /// <summary>What the web app's own Songs, Videos, Albums... buttons send: a filter, then "don't correct the spelling".</summary>
        private static string FilterOf(ResultKind kind)
        {
            switch (kind)
            {
                case ResultKind.Song: return "EgWKAQIIAWoKEAkQChAFEAMQBA==";
                case ResultKind.Video: return "EgWKAQIQAWoKEAkQChAFEAMQBA==";
                case ResultKind.Album: return "EgWKAQIYAWoKEAkQChAFEAMQBA==";
                case ResultKind.Artist: return "EgWKAQIgAWoKEAkQChAFEAMQBA==";
                default: return "EgeKAQQoAEABagoQAxAEEAkQChAF";   // playlists people made
            }
        }

        /// <summary>One call. <paramref name="continuation"/>: the next part of an earlier answer.</summary>
        private static object Post(string endpoint, string body, string continuation = null)
        {
            string url = Api + endpoint + "?prettyPrint=false";
            if (continuation != null)
            {
                string token = Uri.EscapeDataString(Uri.UnescapeDataString(continuation));
                url += "&ctoken=" + token + "&continuation=" + token + "&type=next";
            }
            return MiniJson.Parse(Web.PostJson(url, "{\"context\":" + Context + (body != null ? "," + body : "") + "}"));
        }

        private static string Continuation(object root) =>
            MiniJson.Str(MiniJson.FindAll(root, "nextContinuationData").FirstOrDefault(), "nextContinuationData", "continuation");

        /// <summary>
        /// The whole of a section of an artist's page, such as all albums, behind its ResultKind.More row. Most sections
        /// show 10 there. YouTube Music gives at most 100, newest first for albums; asked for the next part it says there is none.
        /// </summary>
        public static SearchPage More(SearchItem more, SearchPage artist)
        {
            var page = new SearchPage { Kind = PageKind.Playlist, Id = more.Id, Title = more.Section, Subtitle = artist.Title, ThumbUrl = artist.ThumbUrl };
            ResultKind? known = more.Section == "Videos" ? ResultKind.Video : (ResultKind?)null;
            object root = Post("browse", "\"browseId\":" + MiniJson.Quote(more.BrowseId) +
                                         (more.BrowseParams != null ? ",\"params\":" + MiniJson.Quote(more.BrowseParams) : ""));
            var seen = new HashSet<string>();
            foreach (var d in Ordered(root))
            {
                SearchItem item = d.TryGetValue("musicTwoRowItemRenderer", out object card) ? FromTwoRow(card, null)
                                : d.TryGetValue("musicResponsiveListItemRenderer", out object row) ? FromRow(row, null, known: known) : null;
                if (item != null && page.Items.Count < MaxItems && seen.Add(item.Id)) page.Items.Add(item);
            }
            Tidy(page);
            return page;
        }

        /// <summary>
        /// The songs behind the Play button of an artist's page (SearchPage.MixId): about 50 of their best known, all by
        /// them, in another order each time. The web app's "radio" is another list, mostly of similar artists.
        /// </summary>
        public static List<SearchItem> Mix(string mixId)
        {
            object root = Post("next", "\"isAudioOnly\":true,\"playlistId\":" + MiniJson.Quote(mixId));
            var songs = new List<SearchItem>();
            var panel = MiniJson.FindAll(root, "playlistPanelRenderer").FirstOrDefault();
            if (!(MiniJson.Path(panel, "playlistPanelRenderer", "contents") is List<object> rows)) return songs;
            foreach (object row in rows)
            {
                // Some rows wrap a song and its video: the first is the one the app plays.
                object r = MiniJson.Path(row, "playlistPanelVideoRenderer")
                           ?? MiniJson.Path(row, "playlistPanelVideoWrapperRenderer", "primaryRenderer", "playlistPanelVideoRenderer");
                string id = MiniJson.Str(r, "videoId"), title = MiniJson.Runs(MiniJson.Path(r, "title"));
                if (id == null || string.IsNullOrWhiteSpace(title) || songs.Any(s => s.Id == id)) continue;
                string length = MiniJson.Runs(MiniJson.Path(r, "lengthText")) ?? "";
                songs.Add(new SearchItem
                {
                    Kind = ResultKind.Song,
                    Id = id,
                    Title = title.Trim(),
                    Artist = (MiniJson.Runs(MiniJson.Path(r, "longBylineText")) ?? "").Split('•')[0].Trim(),
                    DurationS = Clock.IsMatch(length) ? ParseClock(length) : 0,
                    ThumbUrl = Thumb(MiniJson.Path(r, "thumbnail")) ?? ArtUrl.OfVideo(id),
                });
            }
            return songs;
        }

        /// <summary>An album (MPREb...), playlist (VL...) or artist (UC...) page.</summary>
        public static SearchPage Browse(string browseId)
        {
            object root = Post("browse", "\"browseId\":" + MiniJson.Quote(browseId));
            var page = new SearchPage
            {
                Id = browseId,
                Kind = browseId.StartsWith("UC", StringComparison.Ordinal) ? PageKind.Artist
                     : browseId.StartsWith("MPRE", StringComparison.Ordinal) ? PageKind.Album : PageKind.Playlist,
            };
            ReadHeader(root, page);
            string albumArtist = page.Kind == PageKind.Album ? page.Subtitle : null;
            if (page.Kind == PageKind.Artist)
                AddMore(page, "Top songs", MiniJson.Path(MiniJson.FindAll(root, "musicShelfRenderer").FirstOrDefault(), "musicShelfRenderer", "bottomEndpoint"));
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
                    AddMore(page, section, MiniJson.Path(shelf, "header", "musicCarouselShelfBasicHeaderRenderer", "moreContentButton", "buttonRenderer", "navigationEndpoint"));
                    if (MiniJson.Path(shelf, "contents") is List<object> cards)
                        foreach (object c in cards)
                        {
                            SearchItem item = FromTwoRow(MiniJson.Path(c, "musicTwoRowItemRenderer"), section)
                                              ?? FromRow(MiniJson.Path(c, "musicResponsiveListItemRenderer"), section);
                            if (item != null && seen.Add(item.Id)) page.Items.Add(item);
                        }
                }
            }
            Tidy(page);
            return page;
        }

        /// <summary>A More row ahead of a section's own, if YouTube has more of it: a discography (MPAD...) or a list of songs (VL...).</summary>
        private static void AddMore(SearchPage page, string section, object endpoint)
        {
            string id = MiniJson.Str(endpoint, "browseEndpoint", "browseId");
            if (id == null || !id.StartsWith("MPAD", StringComparison.Ordinal) && !id.StartsWith("VL", StringComparison.Ordinal)) return;
            page.Items.Add(new SearchItem
            {
                Kind = ResultKind.More, Id = MorePrefix + page.Id + ":" + page.Items.Count, Title = "See all", Section = section,
                BrowseId = id, BrowseParams = MiniJson.Str(endpoint, "browseEndpoint", "params"),
            });
        }

        public const string MorePrefix = "more:";

        /// <summary>
        /// Titles on one line (some have line breaks, which would run into the next row), and for a song or video without a
        /// picture of its own its video's frame, as it would get in the queue.
        /// </summary>
        private static void Tidy(SearchPage page)
        {
            foreach (SearchItem i in page.Items)
            {
                i.Title = OneLine(i.Title);
                i.Subtitle = OneLine(i.Subtitle);
            }
            foreach (SearchItem i in page.Playable)
                i.ThumbUrl = i.ThumbUrl ?? ArtUrl.OfVideo(i.Id);
        }

        private static string OneLine(string s) => s == null ? null : Regex.Replace(s, @"\s+", " ").Trim();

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

        /// <summary>A list row: columns of text, a video id (to play) or a browse id (to open). <paramref name="known"/>: its kind, on a page of one kind, whose rows don't say it.</summary>
        private static SearchItem FromRow(object r, string section, bool albumTrack = false, ResultKind? known = null)
        {
            if (r == null) return null;
            var cols = new List<string>();
            if (MiniJson.Path(r, "flexColumns") is List<object> flex)
                foreach (object c in flex) cols.Add(MiniJson.Runs(MiniJson.Path(c, "musicResponsiveListItemFlexColumnRenderer", "text")) ?? "");
            if (cols.Count == 0 || string.IsNullOrWhiteSpace(cols[0])) return null;
            var item = new SearchItem { Title = cols[0].Trim(), Section = section, ThumbUrl = Thumb(MiniJson.Path(r, "thumbnail")) };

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
            if (known == ResultKind.Video && videoId != null) kind = known;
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
            var item = new SearchItem { Kind = kind.Value, Id = id, Title = title.Trim(), ThumbUrl = Thumb(MiniJson.Path(card, "thumbnail")) };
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
                if (page.Kind == PageKind.Artist) page.MixId = page.MixId ?? MiniJson.Str(r, "playButton", "buttonRenderer", "navigationEndpoint", "watchEndpoint", "playlistId");
                page.ThumbUrl = page.ThumbUrl ?? Thumb(MiniJson.Path(r, "thumbnail"));   // not the artist's photo beside the name (straplineThumbnail)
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

        /// <summary>
        /// The picture a "thumbnail" node names. Pass that node, not the row or header around it: those hold other pictures
        /// too, such as the artist's photo in an album's header, or the songs' covers in a top result card.
        /// </summary>
        private static string Thumb(object thumbnail)
        {
            var sizes = MiniJson.FindAll(thumbnail, "thumbnails").FirstOrDefault()?["thumbnails"];
            return ArtUrl.Standard(MiniJson.Str(sizes, 0, "url"));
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
