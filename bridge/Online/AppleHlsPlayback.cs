using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace LxMusic.Bridge.Online
{
    internal sealed class AppleBackendEndpoints
    {
        internal string Origin;
        internal string ApiKey;
    }

    internal sealed class AppleHlsSegment
    {
        internal string FileUrl;
        internal long Start;
        internal long End;
        internal string KeyUri;
    }

    internal sealed class AppleHlsPlaylist
    {
        internal string FileUrl;
        internal long InitStart;
        internal long InitEnd;
        internal List<AppleHlsSegment> Segments = new List<AppleHlsSegment>();
    }

    internal sealed class AppleTrackMetadata
    {
        internal long Timescale;
        internal long MovieTimescale;
        internal int SampleRate;
        internal int BitDepth;
        internal long FrameLength;
        internal string Codec = string.Empty;
        internal byte[] AlacCookie;
    }

    internal sealed class AppleInitData
    {
        internal byte[] Ftyp;
        internal byte[] Moov;
        internal Dictionary<long, AppleTrexInfo> Trex;
        internal int IvSize;
        internal AppleTrackMetadata Metadata;
    }

    internal sealed class AppleSegmentIndex
    {
        internal long RemoteStart;
        internal List<long> SampleSizes = new List<long>();
        internal List<long> SampleDurations = new List<long>();
    }

    internal sealed class AppleFragmentSlot
    {
        internal long RemoteStart;
        internal long RemoteEnd;
        internal long SampleStart;
        internal long Bytes;
    }

    internal sealed class AppleTrackIndex
    {
        internal List<long> SampleSizes = new List<long>();
        internal List<long> SampleDurations = new List<long>();
        internal List<AppleFragmentSlot> Fragments = new List<AppleFragmentSlot>();
        internal long SampleBytes;
        internal long TrackDuration;
    }

    internal sealed class AppleTrackHeader
    {
        internal byte[] Bytes;
        internal long TotalSize;
        internal List<long> SampleSizes;
        internal List<long> SampleDurations;
        internal List<long> SampleOffsets;
        internal List<AppleFragmentSlot> Fragments;
    }

    /// <summary>
    /// Converts IQON's full-length FairPlay HLS stream into a local M4A.
    /// The HLS/MP4 layout and Temari integration are ported from the
    /// MIT-licensed Kunyin client.
    /// </summary>
    internal static class AppleHlsPlayback
    {
        private const string PublicSegmentKeyUri = "skd://itunes.apple.com/P000000000/s1/e1";
        private const int InitHeadWindow = 128 * 1024;
        private const int SegmentHeadWindow = 64 * 1024;
        private const int MaxMediaBytes = 31 * 1024 * 1024;

        private static readonly Regex ApiUrlPattern = new Regex(
            @"(?im)^\s*(?:const|let|var)\s+API_URL\s*=\s*[""']([^""']+)[""']",
            RegexOptions.CultureInvariant);
        private static readonly Regex ApiKeyPattern = new Regex(
            @"(?im)^\s*(?:const|let|var)\s+API_KEY\s*=\s*[""']([^""']+)[""']",
            RegexOptions.CultureInvariant);
        private static readonly Regex UriAttributePattern = new Regex(
            @"(?:^|,)URI=""([^""]+)""", RegexOptions.CultureInvariant);
        private static readonly Regex RangeAttributePattern = new Regex(
            @"(?:^|,)BYTERANGE=""([^""]+)""", RegexOptions.CultureInvariant);

        internal static bool CanResolve(StoredOnlineSource source)
        {
            var endpoints = Endpoints(source);
            return endpoints != null;
        }

        internal static bool ShouldExposeSite(OnlineSourceState source, StoredOnlineSource stored)
        {
            if (!CanResolve(stored)) return false;
            var name = (source?.Name ?? string.Empty).ToLowerInvariant();
            var author = (source?.Descriptor?.Author ?? string.Empty).ToLowerInvariant();
            return name.Contains("ikun") || name.Contains("iqon") ||
                author.Contains("ikun") || author.Contains("iqon");
        }

        internal static ResolvedOnlineMedia Resolve(
            OnlineMusicRepository repository, OnlineTrack track, OnlineQuality requested,
            IEnumerable<string> excluded, StoredOnlineSource source, Action<string> onAttempt)
        {
            if (track == null || !ReferenceEquals(track.Platform, OnlinePlatform.Apple))
                throw new ArgumentException("不是 Apple Music 曲目", nameof(track));
            var endpoints = Endpoints(source);
            if (endpoints == null)
                throw new InvalidOperationException("当前音源没有可用的 Apple Music 播放接口");

            var excludedTokens = new HashSet<string>(
                (excluded ?? Enumerable.Empty<string>())
                    .Select(OnlineQuality.FromId)
                    .Where(item => item != null)
                    .Select(item => item.Id),
                StringComparer.OrdinalIgnoreCase);
            var candidates = QualityCandidates(repository, track, requested)
                .Where(item => !excludedTokens.Contains(item.Id))
                .ToList();
            if (candidates.Count == 0) throw new InvalidOperationException("当前歌曲的可用音质均已尝试");

            Exception lastError = null;
            foreach (var quality in candidates)
            {
                try
                {
                    onAttempt?.Invoke(quality.Id);
                    var response = RequestMedia(endpoints, track.Id, quality.Id);
                    ApplePlaybackQuality.CheckResponse(quality, response.Value<string>("quality"));
                    var returnedQuality = quality;
                    var url = response.Value<string>("url") ?? string.Empty;
                    if (url.Length == 0) throw new InvalidOperationException("Apple Music 后端没有返回播放地址");
                    var kind = response.Value<string>("kind") ?? string.Empty;
                    if (!IsHls(url, kind))
                    {
                        var init = ParseInit(FetchRange(url, 0, InitHeadWindow - 1, InitHeadWindow));
                        ApplePlaybackQuality.CheckCodec(quality, init.Metadata.Codec,
                            init.Metadata.SampleRate, init.Metadata.BitDepth);
                        return new ResolvedOnlineMedia
                        {
                            Url = url,
                            Quality = returnedQuality,
                            SourceQuality = returnedQuality.Id,
                            MimeType = MimeTypeFromUrl(url)
                        };
                    }

                    var adamId = response.Value<string>("adamId");
                    if (string.IsNullOrWhiteSpace(adamId)) adamId = track.Id;
                    var keyEndpoint = response.Value<string>("keyEndpoint");
                    var cached = Prepare(
                        url, adamId, keyEndpoint, endpoints, returnedQuality.Id);
                    return new ResolvedOnlineMedia
                    {
                        // foobar2000 strips file:// but does not URL-decode
                        // percent escapes. A profile under Program Files would
                        // otherwise become the nonexistent "Program%20Files".
                        Url = Path.GetFullPath(cached),
                        Quality = returnedQuality,
                        SourceQuality = returnedQuality.Id,
                        MimeType = "audio/mp4"
                    };
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    if (IsAuthenticationFailure(ex)) break;
                }
            }

            throw new InvalidOperationException(
                "Apple Music 完整播放准备失败：" + FriendlyError(lastError), lastError);
        }

        private static AppleBackendEndpoints Endpoints(StoredOnlineSource source)
        {
            var script = source?.Script ?? string.Empty;
            var url = ApiUrlPattern.Match(script).Groups[1].Value.Trim();
            var key = ApiKeyPattern.Match(script).Groups[1].Value.Trim();
            if (!Uri.TryCreate(url, UriKind.Absolute, out var origin) ||
                (origin.Scheme != Uri.UriSchemeHttp && origin.Scheme != Uri.UriSchemeHttps) ||
                key.Length == 0)
                return null;
            return new AppleBackendEndpoints
            {
                Origin = origin.GetLeftPart(UriPartial.Authority).TrimEnd('/'),
                ApiKey = key
            };
        }

        private static List<OnlineQuality> QualityCandidates(
            OnlineMusicRepository repository, OnlineTrack track, OnlineQuality requested)
        {
            var supported = new HashSet<OnlineQuality>(
                repository.QualitiesFor(track).Where(item => item != null));
            if (supported.Count == 0)
                supported = new HashSet<OnlineQuality>(track.AvailableQualities ?? new List<OnlineQuality>());
            var result = new List<OnlineQuality>();
            Action<OnlineQuality> add = item =>
            {
                if (item != null && supported.Contains(item) && !result.Contains(item)) result.Add(item);
            };
            add(requested ?? OnlineQuality.High);
            if (result.Count == 0)
                throw new InvalidOperationException("当前 Apple Music 曲目不支持所选格式，请选择其他格式");
            return result;
        }

        private static JObject RequestMedia(AppleBackendEndpoints endpoints, string adamId, string quality)
        {
            return KunyinMediaBackend.RequestMedia(OnlinePlatform.Apple, adamId, string.Empty,
                quality, new KunyinMediaBackend.Endpoints
                {
                    Origin = endpoints.Origin,
                    Key = endpoints.ApiKey
                });
        }

        private static string Prepare(
            string playlistUrl, string adamId, string keyEndpoint,
            AppleBackendEndpoints endpoints, string quality)
        {
            var safeId = Regex.Replace(adamId ?? string.Empty, @"[^0-9A-Za-z_-]", "_");
            if (safeId.Length == 0) safeId = TextUtil.Md5Hex(playlistUrl);
            var cacheDirectory = AppPaths.File("apple-audio");
            Directory.CreateDirectory(cacheDirectory);
            CleanupCache(cacheDirectory);
            var wanted = OnlineQuality.FromId(quality) ?? OnlineQuality.High;
            // Old caches could contain a different codec under the requested tier.
            var cachePath = Path.Combine(cacheDirectory, safeId + "-v2-" + quality + ".m4a");
            if (IsUsableCache(cachePath, wanted)) return cachePath;

            var temp = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                AppleHlsPlaylist playlist;
                try { playlist = FetchPlaylist(playlistUrl, 0, wanted); }
                catch (Exception ex) { throw new InvalidOperationException("读取 HLS 清单失败：" + ex.Message, ex); }
                if (!string.Equals(playlist.FileUrl, playlistUrl, StringComparison.OrdinalIgnoreCase) &&
                    playlist.Segments.Count == 0)
                    throw new InvalidOperationException("Apple Music HLS 清单没有分片");

                var initRangeEnd = playlist.InitEnd;
                if (initRangeEnd < playlist.InitStart)
                    initRangeEnd = playlist.Segments[0].Start - 1;
                if (initRangeEnd < 0) throw new InvalidOperationException("Apple Music HLS 缺少初始化段");
                byte[] initBytes;
                try
                {
                    initBytes = FetchRange(
                        playlist.FileUrl, playlist.InitStart, initRangeEnd, InitHeadWindow);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException("读取初始化段失败：" + ex.Message, ex);
                }
                var init = ParseInit(initBytes);
                ApplePlaybackQuality.CheckCodec(wanted, init.Metadata.Codec,
                    init.Metadata.SampleRate, init.Metadata.BitDepth);
                AppleTrackIndex index;
                try { index = BuildIndex(playlist, init); }
                catch (Exception ex) { throw new InvalidOperationException("索引音频分片失败：" + ex.Message, ex); }
                var header = BuildTrackHeader(init, index);
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 128 * 1024, FileOptions.SequentialScan))
                {
                    output.Write(header.Bytes, 0, header.Bytes.Length);
                    AssembleSamples(output, playlist, header, init, keyEndpoint, endpoints, adamId);
                    if (output.Length != header.TotalSize)
                        throw new InvalidOperationException("Apple Music 合成文件长度不符");
                }
                if (File.Exists(cachePath)) File.Delete(cachePath);
                File.Move(temp, cachePath);
                return cachePath;
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }

        private static AppleHlsPlaylist FetchPlaylist(string url, int depth, OnlineQuality quality)
        {
            if (depth > 2) throw new InvalidOperationException("Apple Music HLS 清单嵌套过深");
            var response = OnlineHttp.Execute(
                url, headers: new Dictionary<string, string>
                {
                    ["Accept"] = "application/vnd.apple.mpegurl, application/x-mpegURL, */*"
                },
                timeoutMs: 45000, maxBytes: 2 * 1024 * 1024);
            if (!response.Ok) throw new InvalidOperationException("Apple Music HLS 清单 HTTP " + response.StatusCode);
            var text = Encoding.UTF8.GetString(response.BodyBytes).TrimStart('\uFEFF');
            var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

            var variant = ApplePlaybackQuality.SelectVariant(url, lines, quality);
            if (variant != null) return FetchPlaylist(variant, depth + 1, quality);

            var playlist = new AppleHlsPlaylist();
            string keyUri = string.Empty;
            long? mapStart = null;
            long? mapLength = null;
            long? pendingLength = null;
            long? pendingOffset = null;
            long nextOffset = 0;
            foreach (var raw in lines)
            {
                var line = raw.Trim();
                if (line.StartsWith("#EXT-X-MAP:", StringComparison.OrdinalIgnoreCase))
                {
                    var uri = UriAttributePattern.Match(line).Groups[1].Value;
                    var range = RangeAttributePattern.Match(line).Groups[1].Value;
                    if (uri.Length > 0) playlist.FileUrl = new Uri(new Uri(url), uri).AbsoluteUri;
                    if (range.Length > 0)
                    {
                        ParseRange(range, 0, out var parsedLength, out var parsedOffset);
                        mapLength = parsedLength;
                        mapStart = parsedOffset;
                    }
                    continue;
                }
                if (line.StartsWith("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase))
                {
                    var uri = UriAttributePattern.Match(line).Groups[1].Value;
                    if (uri.Length > 0 && line.IndexOf("com.apple.streamingkeydelivery",
                        StringComparison.OrdinalIgnoreCase) >= 0)
                        keyUri = uri;
                    continue;
                }
                if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.OrdinalIgnoreCase))
                {
                    ParseRange(line.Substring(line.IndexOf(':') + 1), nextOffset,
                        out var segmentLength, out var segmentOffset);
                    pendingLength = segmentLength;
                    pendingOffset = segmentOffset;
                    continue;
                }
                if (line.Length == 0 || line[0] == '#' || !pendingLength.HasValue) continue;

                var fileUrl = new Uri(new Uri(url), line).AbsoluteUri;
                var start = pendingOffset ?? nextOffset;
                var length = pendingLength.Value;
                if (length <= 0 || start < 0 || start > long.MaxValue - (length - 1))
                    throw new InvalidOperationException("Apple Music HLS 分片范围无效");
                var end = start + length - 1;
                playlist.Segments.Add(new AppleHlsSegment
                {
                    FileUrl = fileUrl, Start = start, End = end, KeyUri = keyUri
                });
                nextOffset = end + 1;
                pendingLength = null;
                pendingOffset = null;
            }

            if (playlist.Segments.Count == 0)
                throw new InvalidOperationException("Apple Music HLS 没有可用的字节分片");
            if (string.IsNullOrWhiteSpace(playlist.FileUrl)) playlist.FileUrl = playlist.Segments[0].FileUrl;
            if (playlist.Segments.Any(item => !string.Equals(
                    item.FileUrl, playlist.FileUrl, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("暂不支持由多个独立文件组成的 Apple Music HLS");
            playlist.InitStart = mapStart ?? 0;
            playlist.InitEnd = mapStart.HasValue && mapLength.HasValue
                ? checked(mapStart.Value + mapLength.Value - 1)
                : playlist.Segments[0].Start - 1;
            return playlist;
        }

        private static void ParseRange(string value, long defaultOffset, out long length, out long offset)
        {
            offset = defaultOffset;
            var parts = (value ?? string.Empty).Trim().Split('@');
            if (!long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out length) ||
                length <= 0 ||
                (parts.Length > 1 && !long.TryParse(parts[1], NumberStyles.None,
                    CultureInfo.InvariantCulture, out offset)))
                throw new InvalidOperationException("Apple Music HLS 字节范围无效");
            if (parts.Length == 1) offset = defaultOffset;
            if (offset < 0 || length > long.MaxValue - offset)
                throw new InvalidOperationException("Apple Music HLS 字节范围溢出");
        }

        private static byte[] FetchRange(string url, long start, long end, int maxBytes)
        {
            if (start < 0 || end < start) throw new InvalidOperationException("Apple Music 字节范围无效");
            var wanted = checked(end - start + 1);
            if (wanted > maxBytes) wanted = maxBytes;
            var currentUrl = OnlineHttp.ValidatePublicHttpUrl(url);
            for (var redirect = 0; redirect <= 5; redirect++)
            {
                var request = (HttpWebRequest)WebRequest.Create(currentUrl);
                request.Method = "GET";
                request.AllowAutoRedirect = false;
                request.AutomaticDecompression = DecompressionMethods.None;
                request.Timeout = 60000;
                request.ReadWriteTimeout = 60000;
                request.UserAgent = OnlineHttp.BrowserUserAgent;
                request.Accept = "audio/mp4, application/octet-stream, */*";
                request.AddRange(start, end);
                request.Headers["Accept-Encoding"] = "identity";
                OnlineHttp.BeforeBatchRequest();
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    var status = (int)response.StatusCode;
                    if (status >= 300 && status < 400)
                    {
                        var location = response.Headers["Location"];
                        if (string.IsNullOrWhiteSpace(location))
                            throw new InvalidOperationException("Apple Music 分片返回无效跳转");
                        currentUrl = OnlineHttp.ValidatePublicHttpUrl(
                            new Uri(new Uri(currentUrl), location).AbsoluteUri);
                        continue;
                    }
                    if (status != 200 && status != 206)
                        throw new InvalidOperationException("Apple Music 分片 HTTP " + status);
                    using (var input = response.GetResponseStream())
                    {
                        if (input == null) return Array.Empty<byte>();
                        var remaining = status == 200 ? start : 0L;
                        var discard = new byte[16 * 1024];
                        while (remaining > 0)
                        {
                            var read = input.Read(discard, 0,
                                (int)Math.Min(discard.Length, remaining));
                            if (read <= 0)
                                throw new InvalidOperationException("Apple Music 分片字节范围不完整");
                            remaining -= read;
                        }

                        var output = new byte[checked((int)wanted)];
                        var offset = 0;
                        while (offset < output.Length)
                        {
                            var read = input.Read(output, offset, output.Length - offset);
                            if (read <= 0) break;
                            offset += read;
                        }
                        if (offset == output.Length) return output;
                        if (offset == 0) return Array.Empty<byte>();
                        Array.Resize(ref output, offset);
                        return output;
                    }
                }
            }
            throw new InvalidOperationException("Apple Music 分片跳转次数过多");
        }

        private static AppleInitData ParseInit(byte[] data)
        {
            var ftyp = AppleMp4.ReadBox(data, 0);
            if (ftyp.Type != "ftyp") throw new InvalidOperationException("Apple Music 初始化段开头不是 ftyp");
            var moov = AppleMp4.ReadBox(data, ftyp.EndInt, data.Length);
            if (moov.Type != "moov") throw new InvalidOperationException("Apple Music 初始化段缺少 moov");
            var transformed = AppleMp4.TransformInit(data, moov);
            var metadata = ReadMetadata(transformed);
            if (metadata.Timescale <= 0) throw new InvalidOperationException("Apple Music moov 缺少有效 timescale");
            var ftypBytes = new byte[ftyp.EndInt - ftyp.Start];
            Buffer.BlockCopy(data, ftyp.Start, ftypBytes, 0, ftypBytes.Length);
            return new AppleInitData
            {
                Ftyp = ftypBytes,
                Moov = transformed,
                Trex = AppleMp4.ReadTrex(data, moov),
                IvSize = AppleMp4.ReadIvSize(data, moov),
                Metadata = metadata
            };
        }

        private static AppleTrackMetadata ReadMetadata(byte[] moov)
        {
            var root = AppleMp4.ReadBox(moov, 0);
            var stsd = FindFirst(moov, root, "stsd");
            AppleMp4.RequireBytes(moov, stsd.Body, 8, stsd.EndInt);
            var entries = AppleMp4.Children(moov, stsd, stsd.Body + 8);
            if (entries.Count == 0) throw new InvalidOperationException("Apple Music stsd 没有样本描述");
            var entry = entries[0];
            AppleMp4.RequireBytes(moov, entry.Start + 32, 4, entry.EndInt);
            var sampleRate = (int)(AppleMp4.U32(moov, entry.Start + 32, entry.EndInt) >> 16);
            var alac = FindAlacConfig(moov, entry);
            var cookie = alac == null ? null : moov.Skip(alac.Body).Take(alac.EndInt - alac.Body).ToArray();
            var bitDepth = (int)AppleMp4.U16(moov, entry.Start + 26, entry.EndInt);
            if (cookie != null)
                foreach (var offset in new[] { 0, 4, 8, 12 })
                    if (offset + 24 <= cookie.Length && AppleMp4.U32(cookie, offset) == ReadAlacFrameLength(cookie) &&
                        cookie[offset + 5] >= 16 && cookie[offset + 5] <= 32)
                    {
                        bitDepth = cookie[offset + 5];
                        sampleRate = checked((int)AppleMp4.U32(cookie, offset + 20));
                        break;
                    }
            return new AppleTrackMetadata
            {
                Timescale = AppleMp4.ReadTimescale(moov, root, "mdhd"),
                MovieTimescale = AppleMp4.ReadTimescale(moov, root, "mvhd"),
                SampleRate = sampleRate,
                BitDepth = bitDepth,
                FrameLength = cookie == null ? 0 : ReadAlacFrameLength(cookie),
                Codec = entry.Type,
                AlacCookie = cookie
            };
        }

        private static AppleMp4Box FindFirst(byte[] data, AppleMp4Box parent, string type) =>
            AppleMp4.FindBoxes(data, parent, type).FirstOrDefault() ??
            throw new InvalidOperationException("Apple Music moov 缺少 " + type);

        private static AppleMp4Box FindAlacConfig(byte[] data, AppleMp4Box entry)
        {
            foreach (var child in AppleMp4.Children(data, entry, entry.Body + 28))
            {
                if (child.Type == "alac") return child;
                if (child.Type != "wave") continue;
                var nested = AppleMp4.Children(data, child).FirstOrDefault(item => item.Type == "alac");
                if (nested != null) return nested;
            }
            return null;
        }

        private static long ReadAlacFrameLength(byte[] body)
        {
            foreach (var offset in new[] { 0, 4, 8, 12 })
            {
                if (offset + 24 > body.Length) continue;
                var frameLength = AppleMp4.U32(body, offset);
                var bitDepth = body[offset + 5];
                var channels = body[offset + 9];
                var sampleRate = AppleMp4.U32(body, offset + 20);
                if (frameLength > 0 && frameLength <= 16384 && channels >= 1 && channels <= 8 &&
                    bitDepth >= 16 && bitDepth <= 32 && sampleRate > 0)
                    return frameLength;
            }
            return 0;
        }

        private static AppleTrackIndex BuildIndex(AppleHlsPlaylist playlist, AppleInitData init)
        {
            var indexes = new List<AppleSegmentIndex>();
            foreach (var segment in playlist.Segments)
                indexes.Add(ReadSegmentIndex(playlist.FileUrl, segment, init.Trex, init.IvSize));

            var index = new AppleTrackIndex();
            for (var i = 0; i < indexes.Count; i++)
            {
                var segment = indexes[i];
                var bytes = checked(segment.SampleSizes.Sum());
                index.Fragments.Add(new AppleFragmentSlot
                {
                    RemoteStart = segment.RemoteStart,
                    RemoteEnd = playlist.Segments[i].End,
                    SampleStart = index.SampleBytes,
                    Bytes = bytes
                });
                index.SampleSizes.AddRange(segment.SampleSizes);
                index.SampleDurations.AddRange(segment.SampleDurations);
                index.SampleBytes = checked(index.SampleBytes + bytes);
                index.TrackDuration = checked(index.TrackDuration + segment.SampleDurations.Sum());
            }
            return index;
        }

        private static AppleSegmentIndex ReadSegmentIndex(
            string fileUrl, AppleHlsSegment segment,
            Dictionary<long, AppleTrexInfo> trex, int ivSize)
        {
            var length = checked(segment.End - segment.Start + 1);
            var window = (long)SegmentHeadWindow;
            for (var attempt = 0; attempt < 4; attempt++)
            {
                var end = checked(segment.Start + Math.Min(window, length) - 1);
                var data = FetchRange(fileUrl, segment.Start, end,
                    (int)Math.Min(MaxMediaBytes, Math.Max(window, 64 * 1024)));
                var info = LocateFragment(data, trex, ivSize, segment.Start);
                if (info != null)
                {
                    if (info.Samples.Count == 0) throw new InvalidOperationException("Apple Music HLS 分片没有样本");
                    return new AppleSegmentIndex
                    {
                        RemoteStart = checked(segment.Start + info.MoofStart),
                        SampleSizes = info.Samples.Select(item => item.Size).ToList(),
                        SampleDurations = info.Samples.Select(item => item.Duration).ToList()
                    };
                }
                if (data.Length >= length) break;
                window = Math.Min(length, checked(window * 4));
            }
            throw new InvalidOperationException("Apple Music HLS 分片头解析失败");
        }

        private static AppleFragmentInfo LocateFragment(
            byte[] data, Dictionary<long, AppleTrexInfo> trex, int ivSize, long remoteBase)
        {
            var position = 0;
            while (position <= data.Length - 8)
            {
                AppleMp4Box current;
                try { current = AppleMp4.ReadBox(data, position, data.Length); }
                catch (InvalidOperationException) { return null; }
                if (current.Type == "moof")
                    return AppleMp4.ParseFragment(data, current, trex, ivSize, remoteBase);
                if (current.EndInt <= position) return null;
                position = current.EndInt;
            }
            return null;
        }

        private static AppleTrackHeader BuildTrackHeader(AppleInitData init, AppleTrackIndex index)
        {
            if (index.SampleSizes.Count == 0 || index.SampleSizes.Count != index.SampleDurations.Count)
                throw new InvalidOperationException("Apple Music 样本表数量不一致");
            var durations = new List<long>(index.SampleDurations);
            if (durations.All(item => item == 0))
            {
                if (init.Metadata.FrameLength <= 0)
                    throw new InvalidOperationException("Apple Music 分片缺少样本时长");
                durations = Enumerable.Repeat(init.Metadata.FrameLength, durations.Count).ToList();
            }
            if (durations.Any(item => item <= 0 || item > uint.MaxValue) ||
                index.SampleSizes.Any(item => item <= 0 || item > uint.MaxValue))
                throw new InvalidOperationException("Apple Music 样本大小或时长无效");

            var trackDuration = checked(durations.Sum());
            var movieDuration = ScaleDuration(
                trackDuration, init.Metadata.MovieTimescale, init.Metadata.Timescale);
            var root = AppleMp4.ReadBox(init.Moov, 0);
            var parts = CollectStbl(init.Moov, root);

            Func<List<long>, byte[]> build = offsets => BuildFlatMoov(
                init.Moov, root, parts, index.SampleSizes, durations, offsets,
                trackDuration, movieDuration);
            var probe = build(Enumerable.Repeat(0L, index.SampleSizes.Count).ToList());
            var baseOffset = checked((long)init.Ftyp.Length + probe.Length);
            var offsets = new List<long>(index.SampleSizes.Count);
            var cursor = baseOffset;
            foreach (var size in index.SampleSizes)
            {
                offsets.Add(cursor);
                cursor = checked(cursor + size);
            }
            var moov = build(offsets);
            if (moov.Length != probe.Length) throw new InvalidOperationException("Apple Music moov 长度不稳定");
            var total = checked(baseOffset + index.SampleBytes);
            if (total > uint.MaxValue) throw new InvalidOperationException("Apple Music 曲目超出 32 位文件偏移范围");
            var header = new byte[checked(init.Ftyp.Length + moov.Length)];
            Buffer.BlockCopy(init.Ftyp, 0, header, 0, init.Ftyp.Length);
            Buffer.BlockCopy(moov, 0, header, init.Ftyp.Length, moov.Length);
            return new AppleTrackHeader
            {
                Bytes = header,
                TotalSize = total,
                SampleSizes = index.SampleSizes,
                SampleDurations = durations,
                SampleOffsets = offsets,
                Fragments = index.Fragments
            };
        }

        private sealed class StblParts
        {
            internal byte[] Stsd;
            internal List<byte[]> Mdia = new List<byte[]>();
            internal List<byte[]> Minf = new List<byte[]>();
        }

        private static StblParts CollectStbl(byte[] moov, AppleMp4Box root)
        {
            var trak = Child(moov, root, "trak");
            var mdia = Child(moov, trak, "mdia");
            var minf = Child(moov, mdia, "minf");
            var stbl = Child(moov, minf, "stbl");
            var stsd = Child(moov, stbl, "stsd");
            Func<AppleMp4Box, HashSet<string>, List<byte[]>> copyWithout = (parent, skip) =>
                AppleMp4.Children(moov, parent)
                    .Where(item => !skip.Contains(item.Type))
                    .Select(item => Slice(moov, item))
                    .ToList();
            return new StblParts
            {
                Stsd = Slice(moov, stsd),
                Mdia = copyWithout(mdia, new HashSet<string> { "mdhd", "minf" }),
                Minf = copyWithout(minf, new HashSet<string> { "stbl" })
            };
        }

        private static byte[] BuildFlatMoov(
            byte[] moov, AppleMp4Box root, StblParts parts,
            List<long> sampleSizes, List<long> sampleDurations, List<long> offsets,
            long trackDuration, long movieDuration)
        {
            var mvhd = Child(moov, root, "mvhd");
            var trak = Child(moov, root, "trak");
            var tkhd = Child(moov, trak, "tkhd");
            var mdia = Child(moov, trak, "mdia");
            var mdhd = Child(moov, mdia, "mdhd");

            var runs = new List<KeyValuePair<long, long>>();
            foreach (var duration in sampleDurations)
            {
                var last = runs.Count == 0 ? (KeyValuePair<long, long>?)null : runs[runs.Count - 1];
                if (last.HasValue && last.Value.Value == duration)
                    runs[runs.Count - 1] = new KeyValuePair<long, long>(last.Value.Key + 1, duration);
                else runs.Add(new KeyValuePair<long, long>(1, duration));
            }
            var sttsParts = new List<byte[]> { U32Bytes(runs.Count) };
            foreach (var run in runs)
            {
                sttsParts.Add(U32Bytes(run.Key));
                sttsParts.Add(U32Bytes(run.Value));
            }
            var stts = AppleMp4.FullBox("stts", sttsParts.ToArray());
            var stszParts = new List<byte[]> { U32Bytes(0), U32Bytes(sampleSizes.Count) };
            stszParts.AddRange(sampleSizes.Select(U32Bytes));
            var stsz = AppleMp4.FullBox("stsz", stszParts.ToArray());
            var stsc = AppleMp4.FullBox("stsc", U32Bytes(1), U32Bytes(1), U32Bytes(1), U32Bytes(1));
            var stcoParts = new List<byte[]> { U32Bytes(offsets.Count) };
            stcoParts.AddRange(offsets.Select(U32Bytes));
            var stco = AppleMp4.FullBox("stco", stcoParts.ToArray());
            var stbl = AppleMp4.MakeBox("stbl", new[] { parts.Stsd, stts, stsz, stsc, stco });
            var minfParts = parts.Minf.Concat(new[] { stbl }).ToArray();
            var minf = AppleMp4.MakeBox("minf", minfParts);
            var mdiaParts = new[] { WithDuration(moov, mdhd, trackDuration) }
                .Concat(parts.Mdia).Concat(new[] { minf }).ToArray();
            var mdiaBox = AppleMp4.MakeBox("mdia", mdiaParts);
            var trakBox = AppleMp4.MakeBox("trak",
                WithDuration(moov, tkhd, movieDuration), mdiaBox);
            return AppleMp4.MakeBox("moov",
                WithDuration(moov, mvhd, movieDuration), trakBox);
        }

        private static AppleMp4Box Child(byte[] data, AppleMp4Box parent, string type) =>
            AppleMp4.Children(data, parent).FirstOrDefault(item => item.Type == type) ??
            throw new InvalidOperationException(parent.Type + " 里没有 " + type);

        private static byte[] Slice(byte[] data, AppleMp4Box box)
        {
            var output = new byte[box.EndInt - box.Start];
            Buffer.BlockCopy(data, box.Start, output, 0, output.Length);
            return output;
        }

        private static byte[] WithDuration(byte[] source, AppleMp4Box box, long duration)
        {
            var output = Slice(source, box);
            var version = source[box.Body];
            var absolute = box.Body + (version == 1
                ? (box.Type == "tkhd" ? 28 : 24)
                : (box.Type == "tkhd" ? 20 : 16));
            var at = absolute - box.Start;
            if (version == 1) AppleMp4.PutU64(output, at, duration);
            else AppleMp4.PutU32(output, at, duration);
            return output;
        }

        private static long ScaleDuration(long duration, long movieTimescale, long timescale)
        {
            if (movieTimescale <= 0) return duration;
            var numerator = (decimal)duration * movieTimescale;
            return decimal.ToInt64(decimal.Round(numerator / timescale, 0, MidpointRounding.AwayFromZero));
        }

        private static byte[] U32Bytes(long value)
        {
            var output = new byte[4];
            AppleMp4.PutU32(output, 0, value);
            return output;
        }

        private static void AssembleSamples(
            Stream output, AppleHlsPlaylist playlist, AppleTrackHeader header,
            AppleInitData init, string keyEndpoint,
            AppleBackendEndpoints endpoints, string adamId)
        {
            if (header.Fragments.Count != playlist.Segments.Count)
                throw new InvalidOperationException("Apple Music HLS 分片数量与索引不一致");
            var templates = new Dictionary<string, TemariTemplate>(StringComparer.Ordinal);
            try
            {
                foreach (var keyUri in playlist.Segments.Select(item => item.KeyUri).Distinct())
                {
                    if (string.IsNullOrWhiteSpace(keyUri))
                        throw new InvalidOperationException("Apple Music HLS 分片缺少密钥 URI");
                    templates[keyUri] = LoadTemplate(keyEndpoint, endpoints, adamId, keyUri);
                }

                for (var i = 0; i < header.Fragments.Count; i++)
                {
                    var slot = header.Fragments[i];
                    var expected = checked(slot.RemoteEnd - slot.RemoteStart + 1);
                    if (expected > MaxMediaBytes)
                        throw new InvalidOperationException("Apple Music 单个分片过大");
                    var data = FetchRange(playlist.FileUrl, slot.RemoteStart, slot.RemoteEnd, MaxMediaBytes);
                    var moof = AppleMp4.ReadBox(data, 0, data.Length);
                    if (moof.Type != "moof")
                        throw new InvalidOperationException("Apple Music 分片起点不是 moof");
                    var info = AppleMp4.ParseFragment(
                        data, moof, init.Trex, init.IvSize, slot.RemoteStart);
                    var template = templates[playlist.Segments[i].KeyUri];
                    var written = 0L;
                    for (var n = 0; n < info.Samples.Count; n++)
                    {
                        var sample = info.Samples[n];
                        var start = checked((int)sample.Offset);
                        var size = checked((int)sample.Size);
                        if (start < 0 || size <= 0 || start > data.Length - size)
                            throw new InvalidOperationException("Apple Music 加密样本越界");
                        var cipher = new byte[size];
                        Buffer.BlockCopy(data, start, cipher, 0, size);
                        var plain = DecryptSample(template, cipher, info.Subsamples[n]);
                        output.Write(plain, 0, plain.Length);
                        written += plain.Length;
                    }
                    if (written != slot.Bytes)
                        throw new InvalidOperationException("Apple Music 分片解密后长度不符");
                }
            }
            finally
            {
                foreach (var template in templates.Values.Distinct()) template.Dispose();
            }
        }

        private static TemariTemplate LoadTemplate(
            string keyEndpoint, AppleBackendEndpoints endpoints, string adamId, string keyUri)
        {
            var target = string.IsNullOrWhiteSpace(keyEndpoint)
                ? endpoints.Origin + "/music/key"
                : Uri.TryCreate(keyEndpoint, UriKind.Absolute, out var absolute)
                    ? absolute.AbsoluteUri
                    : new Uri(new Uri(endpoints.Origin + "/"), keyEndpoint.TrimStart('/')).AbsoluteUri;
            var response = PostJson(
                target,
                new Dictionary<string, string> { ["X-Api-Key"] = endpoints.ApiKey },
                new JObject
                {
                    ["source"] = "am",
                    ["musicId"] = keyUri == PublicSegmentKeyUri ? "0" : adamId,
                    ["uri"] = keyUri
                });
            if ((response.Value<int?>("code") ?? 0) != 200)
                throw new InvalidOperationException(response.Value<string>("message") ?? "Apple Music 密钥请求失败");
            var data = response["data"] as JObject ??
                throw new InvalidOperationException("Apple Music 后端没有返回 Temari 密钥模板");
            return new TemariTemplate(data.ToString(Formatting.None));
        }

        private static byte[] DecryptSample(
            TemariTemplate template, byte[] cipher, List<AppleSubsample> patterns)
        {
            if (patterns == null || patterns.Count == 0) return template.Decrypt(cipher);
            var output = new byte[cipher.Length];
            var cursor = 0;
            foreach (var pattern in patterns)
            {
                var clearEnd = checked(cursor + pattern.ClearBytes);
                var protectedEnd = checked(clearEnd + (int)pattern.ProtectedBytes);
                if (cursor < 0 || clearEnd < cursor || protectedEnd < clearEnd ||
                    protectedEnd > cipher.Length)
                    throw new InvalidOperationException("Apple Music 子样本范围越界");
                if (clearEnd > cursor)
                    Buffer.BlockCopy(cipher, cursor, output, cursor, clearEnd - cursor);
                var encrypted = new byte[protectedEnd - clearEnd];
                Buffer.BlockCopy(cipher, clearEnd, encrypted, 0, encrypted.Length);
                var plain = template.Decrypt(encrypted);
                Buffer.BlockCopy(plain, 0, output, clearEnd, plain.Length);
                cursor = protectedEnd;
            }
            if (cursor < cipher.Length)
                Buffer.BlockCopy(cipher, cursor, output, cursor, cipher.Length - cursor);
            return output;
        }

        private static JObject PostJson(
            string url, IDictionary<string, string> headers, JObject body)
        {
            var allHeaders = new Dictionary<string, string>(headers ?? new Dictionary<string, string>(),
                StringComparer.OrdinalIgnoreCase)
            {
                ["Content-Type"] = "application/json; charset=utf-8"
            };
            var bytes = Encoding.UTF8.GetBytes(body.ToString(Formatting.None));
            var response = OnlineHttp.Execute(
                url, "POST", allHeaders, bytes, timeoutMs: 45000,
                maxBytes: 4 * 1024 * 1024);
            if (!response.Ok)
                throw new InvalidOperationException("Apple Music 后端 HTTP " + response.StatusCode);
            try
            {
                return JObject.Parse(response.Body.TrimStart('\uFEFF'));
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException("Apple Music 后端返回了无效响应", ex);
            }
        }

        private static bool IsHls(string url, string kind)
        {
            if ((kind ?? string.Empty).IndexOf("hls", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            return Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
        }

        private static string MimeTypeFromUrl(string url)
        {
            return Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                uri.AbsolutePath.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase)
                ? "audio/mp4"
                : OnlineHttp.DetectMediaMimeType(string.Empty, null, url);
        }

        private static bool IsAuthenticationFailure(Exception error)
        {
            for (var current = error; current != null; current = current.InnerException)
            {
                var text = current.Message ?? string.Empty;
                if (text.IndexOf("HTTP 401", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    text.IndexOf("HTTP 403", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    text.IndexOf("鉴权", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        private static string FriendlyError(Exception error)
        {
            var text = error?.Message ?? "未知错误";
            text = Regex.Replace(text, @"\s*\([^)]*https?://[^)]*\)", string.Empty);
            return text.Length <= 240 ? text : text.Substring(0, 240);
        }

        internal static bool IsUsableCache(string path, OnlineQuality quality)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length < 16 * 1024) return false;
                using (var stream = info.OpenRead())
                {
                    var header = new byte[8];
                    if (stream.Read(header, 0, 8) != 8 || Encoding.ASCII.GetString(header, 4, 4) != "ftyp") return false;
                    var ftypSize = AppleMp4.U32(header, 0);
                    if (ftypSize < 8 || ftypSize > info.Length - 8) return false;
                    stream.Position = ftypSize;
                    if (stream.Read(header, 0, 8) != 8 || Encoding.ASCII.GetString(header, 4, 4) != "moov") return false;
                    var size = AppleMp4.U32(header, 0);
                    if (size < 8 || size > 8 * 1024 * 1024 || ftypSize + size > info.Length) return false;
                    var moov = new byte[checked((int)size)];
                    Buffer.BlockCopy(header, 0, moov, 0, 8);
                    var offset = 8;
                    while (offset < moov.Length)
                    {
                        var read = stream.Read(moov, offset, moov.Length - offset);
                        if (read == 0) return false;
                        offset += read;
                    }
                    var metadata = ReadMetadata(moov);
                    ApplePlaybackQuality.CheckCodec(quality, metadata.Codec, metadata.SampleRate, metadata.BitDepth);
                    return true;
                }
            }
            catch { return false; }
        }

        private static void CleanupCache(string directory)
        {
            try
            {
                var now = DateTime.UtcNow;
                var files = new DirectoryInfo(directory).GetFiles("*.m4a")
                    .OrderByDescending(item => item.LastWriteTimeUtc).ToList();
                var total = 0L;
                for (var i = 0; i < files.Count; i++)
                {
                    total += files[i].Length;
                    if (i < 80 && now - files[i].LastWriteTimeUtc < TimeSpan.FromDays(30) &&
                        total <= 512L * 1024 * 1024)
                        continue;
                    try { files[i].Delete(); } catch { }
                }
                foreach (var temp in Directory.GetFiles(directory, "*.tmp"))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(temp) < now.AddDays(-1)) File.Delete(temp);
                    }
                    catch { }
                }
            }
            catch { }
        }
    }
}
