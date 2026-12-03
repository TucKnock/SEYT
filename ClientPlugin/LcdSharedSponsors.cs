using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace ELD.LcdYouTube
{
    internal static class LcdSharedSponsors
    {
        const int MaxResponseBytes = 2 * 1024 * 1024;
        const int MaxRanges = 64;

        [DataContract]
        sealed class Video
        {
            [DataMember(Name = "videoID")] public string Id { get; set; }
            [DataMember(Name = "segments")] public Segment[] Segments { get; set; }
        }

        [DataContract]
        sealed class Segment
        {
            [DataMember(Name = "segment")] public double[] Range { get; set; }
        }

        internal static Task<string> LookupAsync(string videoId, long duration)
        {
            return Task.Run(() =>
            {
                try { return Lookup(videoId, duration); }
                catch (WebException error) when ((error.Response as HttpWebResponse)?.StatusCode == HttpStatusCode.NotFound)
                {
                    error.Response?.Dispose();
                    return string.Empty;
                }
                catch (Exception error) when (error is WebException || error is IOException ||
                    error is SerializationException || error is System.Xml.XmlException)
                {
                    return null;
                }
            });
        }

        static string Lookup(string videoId, long duration)
        {
            byte[] hash;
            using (var sha = SHA256.Create()) hash = sha.ComputeHash(Encoding.ASCII.GetBytes(videoId));
            string prefix = hash[0].ToString("x2", CultureInfo.InvariantCulture) +
                hash[1].ToString("x2", CultureInfo.InvariantCulture);
            var request = WebRequest.CreateHttp("https://sponsor.ajay.app/api/skipSegments/" + prefix +
                "?categories=%5B%22sponsor%22%5D&actionTypes=%5B%22skip%22%5D");
            request.Timeout = 3000;
            request.ReadWriteTimeout = 3000;
            request.AllowAutoRedirect = false;
            using (var response = (HttpWebResponse)request.GetResponse())
            using (var input = response.GetResponseStream())
            using (var json = new MemoryStream())
            {
                if (response.StatusCode != HttpStatusCode.OK || response.ContentLength > MaxResponseBytes)
                    return string.Empty;
                byte[] buffer = new byte[8192];
                long deadline = System.Diagnostics.Stopwatch.GetTimestamp() + 3 * System.Diagnostics.Stopwatch.Frequency;
                int count;
                while ((count = input.Read(buffer, 0, buffer.Length)) != 0)
                {
                    if (json.Length + count > MaxResponseBytes || System.Diagnostics.Stopwatch.GetTimestamp() >= deadline)
                        return string.Empty;
                    json.Write(buffer, 0, count);
                }
                json.Position = 0;
                var serializer = new DataContractJsonSerializer(typeof(Video[]));
                var videos = (Video[])serializer.ReadObject(json);
                if (videos != null)
                    foreach (var video in videos)
                        if (video?.Id == videoId) return Format(video.Segments, duration);
                return string.Empty;
            }
        }

        static string Format(Segment[] segments, long duration)
        {
            if (segments == null) return string.Empty;
            var ranges = new List<Tuple<long, long>>();
            foreach (var segment in segments)
            {
                var range = segment?.Range;
                if (range == null || range.Length != 2 || !(range[0] >= 0 && range[1] > range[0]) ||
                    double.IsInfinity(range[1]) || range[0] * 1000 >= duration) continue;
                long start = (long)Math.Round(range[0] * 1000);
                long end = (long)Math.Round(Math.Min(range[1] * 1000, duration));
                if (end > start) ranges.Add(Tuple.Create(start, end));
            }
            ranges.Sort((a, b) => a.Item1.CompareTo(b.Item1));
            var merged = new List<Tuple<long, long>>();
            foreach (var range in ranges)
            {
                int last = merged.Count - 1;
                if (last >= 0 && range.Item1 <= merged[last].Item2)
                {
                    merged[last] = Tuple.Create(merged[last].Item1, Math.Max(merged[last].Item2, range.Item2));
                }
                else if (merged.Count < MaxRanges) merged.Add(range);
            }
            return string.Join(",", merged.ConvertAll(range => range.Item1.ToString(CultureInfo.InvariantCulture) + ":" +
                range.Item2.ToString(CultureInfo.InvariantCulture)));
        }
    }
}
