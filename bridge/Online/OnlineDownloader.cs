using System;
using System.IO;
using System.Net;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace LxMusic.Bridge.Online
{
    /// <summary>在线音乐下载（支持进度与取消）。</summary>
    public static class OnlineDownloader
    {
        public static string BuildFileName(OnlineTrack track, ResolvedOnlineMedia resolved,
            string namingTemplate = null, int number = 1, int total = 1)
        {
            if (namingTemplate != null) return DownloadFileNaming.BuildFileName(namingTemplate, track, resolved, number, total);
            var qualityLabel = string.IsNullOrWhiteSpace(resolved?.SourceQuality) ? resolved?.Quality?.Label : resolved.SourceQuality;
            var stem = TextUtil.SanitizeFileName(string.Join(" - ", new[]
            {
                track.Artist ?? string.Empty,
                track.Title ?? string.Empty,
                qualityLabel ?? string.Empty
            }.WherePart()));
            var extension = FileExtension(resolved?.Url, resolved?.MimeType);
            return stem + "-" + DateTime.Now.ToString("HHmmss") + "." + extension;
        }

        private static System.Collections.Generic.IEnumerable<string> WherePart(this string[] values)
        {
            foreach (var value in values)
            {
                if (!string.IsNullOrWhiteSpace(value)) yield return value;
            }
        }

        public static string FileExtension(string url, string mimeType)
        {
            string fromUrl = null;
            if (!string.IsNullOrWhiteSpace(url))
            {
                var path = url.Split('?')[0].Split('#')[0];
                var slash = path.LastIndexOf('/');
                var name = slash >= 0 ? path.Substring(slash + 1) : path;
                var dot = name.LastIndexOf('.');
                if (dot >= 0)
                {
                    var candidate = name.Substring(dot + 1).ToLowerInvariant();
                    if (candidate == "mp3" || candidate == "flac" || candidate == "m4a" || candidate == "aac" ||
                        candidate == "ogg" || candidate == "opus" || candidate == "wav") fromUrl = candidate;
                }
            }
            if (fromUrl != null) return fromUrl;
            switch ((mimeType ?? string.Empty).ToLowerInvariant())
            {
                case "audio/flac": return "flac";
                case "audio/mp4":
                    return "m4a";
                case "audio/aac": return "aac";
                case "audio/ogg": return "ogg";
                default: return "mp3";
            }
        }

        public static string Download(string url, string directory, string fileName,
            Action<long, long> progress, CancellationToken cancellationToken) =>
            Download(url, directory, fileName, progress, cancellationToken, null, null);

        internal static string Download(string url, string directory, string fileName,
            Action<long, long> progress, CancellationToken cancellationToken, OnlineTrack track, Action<Exception> tagWarning)
        {
            if (string.IsNullOrWhiteSpace(url)) throw new ArgumentException("下载地址为空", nameof(url));
            Directory.CreateDirectory(directory);
            var target = Path.Combine(directory, fileName);
            var temporary = target + "." + Guid.NewGuid().ToString("N") + ".part";

            var localMedia = Path.IsPathRooted(url) && File.Exists(url);
            Uri fileUri = null;
            if (!localMedia && Uri.TryCreate(url, UriKind.Absolute, out fileUri) && fileUri.IsFile)
                localMedia = true;
            if (localMedia)
            {
                var sourcePath = Path.GetFullPath(fileUri?.LocalPath ?? url);
                var cacheRoot = Path.GetFullPath(AppPaths.File("apple-audio"))
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                    Path.DirectorySeparatorChar;
                if (!sourcePath.StartsWith(cacheRoot, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("本地播放缓存路径无效");
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using (var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read,
                        FileShare.Read, 128 * 1024, FileOptions.SequentialScan))
                    using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                        FileShare.None, 128 * 1024, FileOptions.SequentialScan))
                    {
                        var total = input.Length;
                        var buffer = new byte[128 * 1024];
                        long received = 0;
                        int read;
                        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            output.Write(buffer, 0, read);
                            received += read;
                            progress?.Invoke(received, total);
                        }
                        if (received == 0) throw new IOException("播放缓存为空");
                        if (received != total) throw new IOException("播放缓存读取不完整");
                    }
                    return Publish(temporary, target, track, tagWarning, cancellationToken);
                }
                finally
                {
                    try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                CopyRemoteMedia(url, temporary, progress, cancellationToken);
                return Publish(temporary, target, track, tagWarning, cancellationToken);
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
            }
        }

        private static void CopyRemoteMedia(string url, string temporary, Action<long, long> progress,
            CancellationToken cancellationToken)
        {
            var current = new Uri(url);
            var limited = OnlineHttp.BatchRequestsLimited;
            for (var redirects = 0; ; redirects++)
            {
                var request = (HttpWebRequest)WebRequest.Create(current);
                // Preserve the chosen concurrency even on Framework's two-connection default.
                request.ServicePoint.ConnectionLimit = Math.Max(16, request.ServicePoint.ConnectionLimit);
                request.AllowAutoRedirect = !limited;
                request.UserAgent = OnlineHttp.BrowserUserAgent;
                request.Timeout = 30000;
                request.ReadWriteTimeout = 60000;
                request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                OnlineHttp.BeforeBatchRequest();
                using (cancellationToken.Register(request.Abort))
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    var status = (int)response.StatusCode;
                    if (limited && status >= 300 && status < 400)
                    {
                        if (redirects >= request.MaximumAutomaticRedirections ||
                            !Uri.TryCreate(current, response.Headers["Location"], out var redirected) ||
                            (redirected.Scheme != Uri.UriSchemeHttp && redirected.Scheme != Uri.UriSchemeHttps))
                            throw new IOException("下载地址跳转无效或跳转次数过多");
                        current = redirected;
                        continue;
                    }
                    using (var input = response.GetResponseStream())
                    using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024))
                    {
                        var total = response.ContentLength;
                        var buffer = new byte[128 * 1024];
                        long received = 0;
                        int read;
                        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            output.Write(buffer, 0, read);
                            received += read;
                            progress?.Invoke(received, total);
                        }
                        if (received == 0) throw new IOException("音源返回了空文件");
                        if (total >= 0 && received != total) throw new IOException("音频文件下载不完整");
                    }
                    return;
                }
            }
        }

        private static string Publish(string temporary, string target, OnlineTrack track,
            Action<Exception> tagWarning, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var extension = Path.GetExtension(target).ToLowerInvariant();
            var tagged = Path.ChangeExtension(temporary, "tag.part");
            try
            {
                var source = temporary;
                if (track != null && (extension == ".mp3" || extension == ".flac") &&
                    (!string.IsNullOrWhiteSpace(track.Title) || !string.IsNullOrWhiteSpace(track.Artist) ||
                     !string.IsNullOrWhiteSpace(track.Album)))
                {
                    try
                    {
                        File.Copy(temporary, tagged);
                        using (var audio = TagLib.File.Create(tagged, "taglib/" + extension.Substring(1), TagLib.ReadStyle.Average))
                        {
                            if (audio.Properties == null || audio.Properties.AudioSampleRate <= 0)
                                throw new InvalidDataException("未识别到有效音轨");
                            var tag = audio.GetTag(extension == ".mp3" ? TagLib.TagTypes.Id3v2 : TagLib.TagTypes.Xiph, true);
                            if (!string.IsNullOrWhiteSpace(track.Title)) tag.Title = track.Title;
                            if (!string.IsNullOrWhiteSpace(track.Artist)) tag.Performers = new[] { track.Artist };
                            if (!string.IsNullOrWhiteSpace(track.Album)) tag.Album = track.Album;
                            audio.Save();
                        }
                        source = tagged;
                    }
                    catch (Exception ex)
                    {
                        tagWarning?.Invoke(ex);
                    }
                }
                cancellationToken.ThrowIfCancellationRequested();
                // A concurrent download may have created the target since naming.
                File.Move(source, target);
                return target;
            }
            finally
            {
                try { if (File.Exists(tagged)) File.Delete(tagged); } catch { }
            }
        }
    }
}
