using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;

namespace MMusic.Media
{
    /// <summary>
    /// Blocking HTTP GET and POST for the lyrics lookups; call from a Task. HttpWebRequest because it is in the base
    /// framework on both net48 and net10: Pulsar and Magnetar compile the plugin without MSBuild, so no extra
    /// assembly references.
    /// </summary>
    internal static class Web
    {
        private const int TimeoutMs = 10_000;
        private const int MaxBytes = 4 * 1024 * 1024;

        public static string Get(string url, IDictionary<string, string> headers = null) => Send("GET", url, null, null, headers);

        public static string PostJson(string url, string json, IDictionary<string, string> headers = null) =>
            Send("POST", url, json, "application/json", headers);

#pragma warning disable SYSLIB0014   // WebRequest is obsolete on .NET 6+, but it is what net48 and net10 both have
        private static string Send(string method, string url, string body, string contentType, IDictionary<string, string> headers)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = method;
            request.Timeout = TimeoutMs;
            request.ReadWriteTimeout = TimeoutMs;
            request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            request.UserAgent = "MMusic (Space Engineers jukebox plugin)";
            if (headers != null)
                foreach (var kv in headers)
                {
                    if (kv.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) request.UserAgent = kv.Value;
                    else request.Headers[kv.Key] = kv.Value;
                }
            if (body != null)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(body);
                request.ContentType = contentType;
                request.ContentLength = bytes.Length;
                using (Stream s = request.GetRequestStream()) s.Write(bytes, 0, bytes.Length);
            }
            try
            {
                using (var response = (HttpWebResponse)request.GetResponse())
                    return Read(response);
            }
            catch (WebException ex) when (ex.Response is HttpWebResponse r && r.StatusCode == HttpStatusCode.NotFound)
            {
                return null;   // "not found" is an answer, not a failure
            }
        }
#pragma warning restore SYSLIB0014

        private static string Read(HttpWebResponse response)
        {
            using (Stream s = response.GetResponseStream())
            using (var ms = new MemoryStream())
            {
                var buffer = new byte[16384];
                int n;
                while ((n = s.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ms.Write(buffer, 0, n);
                    if (ms.Length > MaxBytes) throw new IOException("Response too large");
                }
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        public static string Escape(string s) => Uri.EscapeDataString(s ?? "");
    }
}
