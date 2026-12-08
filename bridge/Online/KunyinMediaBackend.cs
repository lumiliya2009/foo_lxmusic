using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace LxMusic.Bridge.Online
{
    /// <summary>
    /// ikun/Kunyin's private app media endpoint. The web/plugin endpoint
    /// (/music/url) was retired in favour of /app/getUrl with the subscription
    /// key in the JSON "authst" field.
    /// </summary>
    internal static class KunyinMediaBackend
    {
        private const int MaxRateLimitAttempts = 4;
        private static readonly SemaphoreSlim ApiGate = new SemaphoreSlim(1, 1);
        private static readonly object ApiClockSync = new object();
        private static DateTime _lastApiStartedUtc = DateTime.MinValue;
        private static readonly Regex ApiUrlPattern = new Regex(
            @"(?im)^\s*(?:const|let|var)\s+API_URL\s*=\s*[""']([^""']+)[""']",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex ApiKeyPattern = new Regex(
            @"(?im)^\s*(?:const|let|var)\s+API_KEY\s*=\s*[""']([^""']+)[""']",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        internal sealed class Endpoints
        {
            internal string Origin;
            internal string Key;
        }

        internal static Endpoints EndpointsFor(StoredOnlineSource source)
        {
            var script = source?.Script ?? string.Empty;
            var url = ApiUrlPattern.Match(script).Groups[1].Value.Trim();
            var key = ApiKeyPattern.Match(script).Groups[1].Value.Trim();
            if (url.Length == 0 || key.Length == 0 || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps)
                return null;
            return new Endpoints
            {
                Origin = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/'),
                Key = key
            };
        }

        internal static bool CanResolve(OnlineSourceState source, StoredOnlineSource stored) =>
            EndpointsFor(stored) != null && IsKunyinSource(source, stored);

        internal static bool SupportsQishui(OnlineSourceState state, StoredOnlineSource stored)
        {
            var endpoints = EndpointsFor(stored);
            return endpoints != null && new Uri(endpoints.Origin).Host.Equals("c.wwwweb.top", StringComparison.OrdinalIgnoreCase)
                && IsKunyinSource(state, stored);
        }

        internal static void IncludeQishui(OnlineSourceState state, StoredOnlineSource stored)
        {
            var descriptor = state.Descriptor;
            if (descriptor.Supports(OnlinePlatform.Qishui) || !SupportsQishui(state, stored)) return;
            descriptor.Sources["qs"] = new List<string> { "128k", "320k", "flac" };
            descriptor.Actions["qs"] = new List<string> { "musicUrl" };
            descriptor.Names["qs"] = OnlinePlatform.Qishui.Label;
        }

        internal static bool Handles(OnlineTrack track) =>
            ReferenceEquals(track?.Platform, OnlinePlatform.Qq) ||
            ReferenceEquals(track?.Platform, OnlinePlatform.Kugou) ||
            ReferenceEquals(track?.Platform, OnlinePlatform.Netease) ||
            ReferenceEquals(track?.Platform, OnlinePlatform.Kuwo) ||
            ReferenceEquals(track?.Platform, OnlinePlatform.Apple);

        internal static ResolvedOnlineMedia Resolve(
            OnlineTrack track, OnlineQuality quality, Endpoints endpoints)
        {
            if (track == null) throw new ArgumentNullException(nameof(track));
            if (endpoints == null) throw new ArgumentNullException(nameof(endpoints));
            var response = RequestMedia(track.Platform, track.Id, track.MusicInfoJson,
                QualityId(quality), endpoints);
            var url = response.Value<string>("url") ?? string.Empty;
            if (url.Length == 0) throw new InvalidOperationException("ikun 播放接口没有返回地址");
            if (ReferenceEquals(track.Platform, OnlinePlatform.Qishui))
            {
                var actual = OnlineQuality.FromId(response.Value<string>("quality")) ?? quality ?? OnlineQuality.High;
                var local = QishuiPlayback.Prepare(track.Id, actual, url, response.Value<string>("ekey"));
                return new ResolvedOnlineMedia { Url = local, Quality = actual, SourceQuality = actual.Id,
                    MimeType = OnlineMusicRepository.MimeTypeFromUrl(local) };
            }
            if (IsEncryptedContainer(url))
            {
                var ekey = response.Value<string>("ekey");
                if (string.IsNullOrWhiteSpace(ekey))
                    throw new InvalidOperationException("QQ Music 加密媒体缺少 ekey");
                var local = PrepareEncrypted(track, quality, url, ekey);
                return new ResolvedOnlineMedia
                {
                    Url = local,
                    Quality = quality ?? OnlineQuality.High,
                    SourceQuality = (quality ?? OnlineQuality.High).Id,
                    MimeType = OnlineMusicRepository.MimeTypeFromUrl(local)
                };
            }
            url = OnlineHttp.ValidatePublicHttpUrl(url);
            return new ResolvedOnlineMedia
            {
                Url = url,
                Quality = OnlineQuality.FromId(response.Value<string>("quality")) ?? quality,
                SourceQuality = response.Value<string>("quality") ?? quality?.Id,
                MimeType = OnlineMusicRepository.MimeTypeFromUrl(url)
            };
        }

        internal static JObject RequestMedia(OnlinePlatform platform, string musicId,
            string musicInfoJson, string quality, Endpoints endpoints)
        {
            var mappedId = MusicId(platform, musicId, musicInfoJson);
            if (mappedId.Length == 0)
                throw new InvalidOperationException("歌曲缺少 ikun 播放标识");
            var body = new JObject
            {
                ["platform"] = PlatformId(platform),
                ["musicId"] = mappedId,
                ["quality"] = QualityId(quality),
                ["authst"] = endpoints.Key
            };
            var bytes = Encoding.UTF8.GetBytes(body.ToString(Newtonsoft.Json.Formatting.None));
            return RequestMediaWithSender(body, () => OnlineHttp.Execute(
                endpoints.Origin + "/app/getUrl",
                method: "POST",
                headers: new Dictionary<string, string>
                {
                    ["Content-Type"] = "application/json",
                    ["Accept"] = "",
                    ["Accept-Encoding"] = "gzip",
                    ["User-Agent"] = "okhttp/5.5.1"
                },
                body: bytes,
                timeoutMs: 45000,
                maxBytes: 1024 * 1024,
                followMax: ReferenceEquals(platform, OnlinePlatform.Qishui) ? 0 : 5,
                useSystemProxy: true));
        }

        internal static JObject RequestMediaWithSender(JObject body, Func<OnlineHttpResponse> send)
        {
            ApiGate.Wait();
            try
            {
                OnlineHttpResponse response = null;
                JObject root = null;
                for (var attempt = 0; attempt < MaxRateLimitAttempts; attempt++)
                {
                    WaitForApiInterval();
                    response = send();
                    root = null;
                    if (response.Ok)
                    {
                        try { root = JObject.Parse(response.Body.TrimStart('\uFEFF')); }
                        catch (Exception ex) { throw new InvalidOperationException("ikun 播放接口响应无效", ex); }
                    }

                    if (!IsRateLimited(response, root))
                        break;
                    if (attempt + 1 >= MaxRateLimitAttempts)
                        throw new InvalidOperationException("ikun 播放接口请求过于频繁，已自动等待并重试");
                    Thread.Sleep(RetryDelay(response, attempt));
                }

                if (!response.Ok)
                    throw new InvalidOperationException("ikun 播放接口 HTTP " + response.StatusCode);
                var code = root.Value<int?> ("code") ?? 0;
                if (code == 401 || code == 403)
                    throw new InvalidOperationException("ikun 卡密无效或已过期");
                if (code != 200)
                    throw new InvalidOperationException("ikun 播放接口未能获取地址");
                return root;
            }
            finally
            {
                ApiGate.Release();
            }
        }

        private static void WaitForApiInterval()
        {
            lock (ApiClockSync)
            {
                var next = _lastApiStartedUtc + TimeSpan.FromMilliseconds(150);
                var wait = next - DateTime.UtcNow;
                if (wait > TimeSpan.Zero) Thread.Sleep(wait);
                _lastApiStartedUtc = DateTime.UtcNow;
            }
        }

        private static bool IsRateLimited(OnlineHttpResponse response, JObject root)
        {
            if (response.StatusCode == 429) return true;
            var message = root?.Value<string>("message") ?? response.Body ?? string.Empty;
            return message.IndexOf("频繁", StringComparison.Ordinal) >= 0 ||
                message.IndexOf("Too Many", StringComparison.OrdinalIgnoreCase) >= 0 ||
                message.IndexOf("rate limit", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static TimeSpan RetryDelay(OnlineHttpResponse response, int attempt)
        {
            string retryAfter;
            if (response.Headers.TryGetValue("Retry-After", out retryAfter) &&
                int.TryParse(retryAfter, out var seconds) && seconds > 0)
                return TimeSpan.FromSeconds(Math.Min(20, seconds));
            var milliseconds = Math.Min(8000, 500 * (1 << Math.Min(attempt, 4)));
            return TimeSpan.FromMilliseconds(milliseconds);
        }

        private static bool IsKunyinSource(OnlineSourceState source, StoredOnlineSource stored)
        {
            var text = string.Join(" ", source?.Name ?? string.Empty,
                source?.Descriptor?.Author ?? string.Empty, stored?.Url ?? string.Empty).ToLowerInvariant();
            return text.Contains("ikun") || text.Contains("iqon") || text.Contains("kunyin") ||
                text.Contains("c.wwwweb.top");
        }

        private static string PlatformId(OnlinePlatform platform) =>
            ReferenceEquals(platform, OnlinePlatform.Qq) ? "qq" :
            ReferenceEquals(platform, OnlinePlatform.Kugou) ? "kugou" :
            ReferenceEquals(platform, OnlinePlatform.Netease) ? "wyy" :
            ReferenceEquals(platform, OnlinePlatform.Kuwo) ? "kuwo" :
            ReferenceEquals(platform, OnlinePlatform.Qishui) ? "qs" :
            ReferenceEquals(platform, OnlinePlatform.Apple) ? "apple" : string.Empty;

        private static string QualityId(string quality) => OnlineQuality.FromId(quality)?.Id ?? "320k";

        private static string QualityId(OnlineQuality quality)
        {
            quality = quality ?? OnlineQuality.High;
            if (ReferenceEquals(quality, OnlineQuality.Standard)) return "128k";
            if (ReferenceEquals(quality, OnlineQuality.High)) return "320k";
            if (ReferenceEquals(quality, OnlineQuality.Lossless)) return "flac";
            if (ReferenceEquals(quality, OnlineQuality.HiRes)) return "hires";
            if (ReferenceEquals(quality, OnlineQuality.Premium)) return "atmos";
            if (ReferenceEquals(quality, OnlineQuality.Master)) return "master";
            return "320k";
        }

        private static string MusicId(OnlinePlatform platform, string fallback, string musicInfoJson)
        {
            JObject info;
            try { info = OnlineMusicRepository.SafeParse(musicInfoJson); }
            catch { info = new JObject(); }
            string value;
            if (ReferenceEquals(platform, OnlinePlatform.Kugou))
                value = info.Value<string>("hash") ?? info.Value<string>("filehash") ??
                    info.Value<string>("FileHash") ?? fallback;
            else if (ReferenceEquals(platform, OnlinePlatform.Qq))
                value = info.Value<string>("songmid") ?? info.Value<string>("songId") ?? fallback;
            else
                value = info.Value<string>("songId") ?? info.Value<string>("id") ?? fallback;
            value = (value ?? string.Empty).Trim();
            if (ReferenceEquals(platform, OnlinePlatform.Kuwo) &&
                value.StartsWith("MUSIC_", StringComparison.OrdinalIgnoreCase))
                value = value.Substring(6);
            return value;
        }

        private static string PrepareEncrypted(OnlineTrack track, OnlineQuality quality,
            string url, string ekey)
        {
            var directory = AppPaths.File("qq-audio");
            Directory.CreateDirectory(directory);
            var safeId = Regex.Replace(track.Id ?? string.Empty, "[^0-9A-Za-z_-]", "_");
            if (safeId.Length == 0) safeId = TextUtil.Md5Hex(url);
            var qualityId = (quality ?? OnlineQuality.High).Id;
            var existing = Directory.GetFiles(directory, safeId + "-" + qualityId + ".*")
                .FirstOrDefault();
            if (existing != null && new FileInfo(existing).Length > 1024) return existing;

            OnlineHttpResponse response = null;
            for (var attempt = 0; attempt < MaxRateLimitAttempts; attempt++)
            {
                response = OnlineHttp.Execute(
                    OnlineHttp.ValidatePublicHttpUrl(url),
                    headers: new Dictionary<string, string>
                    {
                        ["Accept"] = "*/*",
                        ["User-Agent"] = "okhttp/5.5.1"
                    },
                    timeoutMs: 60000,
                    maxBytes: 32 * 1024 * 1024,
                    useSystemProxy: true);
                if (!IsRateLimited(response, null)) break;
                if (attempt + 1 >= MaxRateLimitAttempts)
                    throw new InvalidOperationException("QQ Music 加密音频请求过于频繁，已自动等待并重试");
                Thread.Sleep(RetryDelay(response, attempt));
            }
            if (!response.Ok) throw new InvalidOperationException("QQ Music 加密音频下载失败 HTTP " + response.StatusCode);
            if (response.BodyBytes.Length < 16) throw new InvalidOperationException("QQ Music 加密音频为空");
            var decrypted = new MflacCrypto(ekey).Decrypt(response.BodyBytes);
            var extension = MflacCrypto.DetectExtension(decrypted);
            if (extension == ".audio") throw new InvalidOperationException("QQ Music 解密后无法识别音频格式");
            var finalPath = Path.Combine(directory, safeId + "-" + qualityId + extension);
            var temporary = finalPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, decrypted);
                if (File.Exists(finalPath)) File.Delete(finalPath);
                File.Move(temporary, finalPath);
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
            }
            try
            {
                foreach (var old in new DirectoryInfo(directory).GetFiles()
                    .Where(item => DateTime.UtcNow - item.LastWriteTimeUtc > TimeSpan.FromDays(30)))
                    old.Delete();
            }
            catch { }
            return finalPath;
        }

        private static bool IsEncryptedContainer(string url)
        {
            var path = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsolutePath : url;
            return new[] { ".mflac", ".mgg", ".mgg0", ".mgg1", ".qmc0", ".qmc2", ".qmc3", ".qmcflac" }
                .Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase));
        }
    }
}
