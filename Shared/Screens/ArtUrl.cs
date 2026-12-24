using System;

namespace MMusic.Screens
{
    /// <summary>
    /// One address per picture. YouTube Music names the same picture in many sizes and crops, depending on the page it is
    /// on; here each has one standard address, so a song looks the same in a search, on an album, in the queue and as the
    /// cover, and is fetched once. Two kinds: album art and artist photos (googleusercontent.com), and a video's frame.
    /// </summary>
    public static class ArtUrl
    {
        private const string Frame = "https://i.ytimg.com/vi/";

        /// <summary>The standard address of a picture: small, and what ThumbId is made from. Null for null.</summary>
        public static string Standard(string url)
        {
            if (string.IsNullOrEmpty(url)) return null;
            if (url.StartsWith("//", StringComparison.Ordinal)) url = "https:" + url;
            int vi = url.IndexOf("ytimg.com/vi", StringComparison.Ordinal);   // /vi/<id>/... or /vi_webp/<id>/...
            if (vi >= 0)
            {
                int start = url.IndexOf('/', vi + "ytimg.com/vi".Length) + 1;
                string id = start > 0 && url.Length >= start + 11 ? url.Substring(start, 11) : null;
                return OfVideo(id) ?? url;
            }
            return Sized(url, 60);
        }

        /// <summary>
        /// The frame of a video: the album art, for YouTube Music's art tracks. Null if that isn't a video id. hqdefault is
        /// 480x360, a 16:9 frame between black bars (a 4:3 one fills it). Used for thumbs too, though mqdefault is smaller:
        /// it frames 4:3 videos differently, so a thumb would show another part than the cover.
        /// </summary>
        public static string OfVideo(string id) => IsVideoId(id) ? Frame + id + "/hqdefault.jpg" : null;

        /// <summary>The same picture for a cover of <paramref name="side"/> pixels. A video's frame has one size for both.</summary>
        public static string Large(string url, int side) => Sized(url, side);

        /// <summary>The ffmpeg filter that cuts the square out of the picture at this address, large or small.</summary>
        public static string Crop(string url) => url.StartsWith(Frame, StringComparison.Ordinal) ? "crop=270:270:105:45" : CentreSquare;

        public const string CentreSquare = "crop='min(iw,ih)':'min(iw,ih)'";

        /// <summary>Google's image server cuts and scales by what follows the "=": p is a square cut around the subject, rj a JPEG.</summary>
        private static string Sized(string url, int side)
        {
            int host = url.IndexOf("googleusercontent.com/", StringComparison.Ordinal);
            if (host < 0) host = url.IndexOf("ggpht.com/", StringComparison.Ordinal);
            if (host < 0) return url;
            int options = url.IndexOf('=', host);
            return (options < 0 ? url : url.Substring(0, options)) + "=w" + side + "-h" + side + "-p-l90-rj";
        }

        private static bool IsVideoId(string id)
        {
            if (id == null || id.Length != 11) return false;
            foreach (char c in id)
                if (!(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' || c == '-' || c == '_'))
                    return false;
            return true;
        }
    }
}
