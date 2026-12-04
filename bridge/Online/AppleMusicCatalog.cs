using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace LxMusic.Bridge.Online
{
    /// <summary>
    /// Public Apple Music catalog adapter. The request and response shapes are
    /// compatible with the MIT-licensed Kunyin Apple provider. Playback URLs
    /// remain the responsibility of the imported LX source. Preview metadata
    /// is retained for compatibility but is never substituted for full playback.
    /// </summary>
    public static class AppleMusicCatalog
    {
        private const string MusicOrigin = "https://music.apple.com";
        private const string CatalogOrigin = "https://amp-api.music.apple.com";
        private const string ApiOrigin = "https://c.wwwweb.top";
        private const string Storefront = "cn";
        private const string Language = "zh-Hans-CN";
        private static readonly object TokenSync = new object();
        private static string _catalogToken;
        private static DateTime _catalogTokenExpiresUtc;

        public static OnlineSearchPage SearchTracks(string query, int page, int limit)
        {
            var resources = SearchResources("songs", query, page, limit);
            return new OnlineSearchPage
            {
                Tracks = resources.Resources.Select(item => ParseTrack(NormalizeTrack(item)))
                    .Where(item => item != null).ToList()
            }.WithPagination(page, limit, null, resources.Resources.Count, resources.HasNext);
        }

        public static OnlineCollectionPage SearchAlbums(string query, int page, int limit)
        {
            var resources = SearchResources("albums", query, page, limit);
            return new OnlineCollectionPage
            {
                Collections = resources.Resources.Select(item => ParseAlbum(NormalizeAlbum(item)))
                    .Where(item => item != null).ToList()
            }.WithPagination(page, limit, null, resources.Resources.Count, resources.HasNext);
        }

        public static OnlineCollectionPage SearchArtists(string query, int page, int limit)
        {
            var resources = SearchResources("artists", query, page, limit);
            return new OnlineCollectionPage
            {
                Collections = resources.Resources.Select(item => ParseArtist(NormalizeArtist(item)))
                    .Where(item => item != null).ToList()
            }.WithPagination(page, limit, null, resources.Resources.Count, resources.HasNext);
        }

        public static OnlineSearchPage AlbumTracks(OnlineCollection album, int page, int limit)
        {
            if (album == null || string.IsNullOrWhiteSpace(album.Id))
                throw new InvalidOperationException("Apple Music 专辑标识无效");
            var resources = ListResources("/albums/" + Uri.EscapeDataString(album.Id) + "/tracks",
                page, limit);
            return new OnlineSearchPage
            {
                Tracks = resources.Resources.Select(item => ParseTrack(NormalizeTrack(item)))
                    .Where(item => item != null).ToList()
            }.WithPagination(page, limit, null, resources.Resources.Count, resources.HasNext);
        }

        public static OnlineSearchPage ArtistTracks(OnlineCollection artist, int page, int limit)
        {
            if (artist == null || string.IsNullOrWhiteSpace(artist.Id))
                throw new InvalidOperationException("Apple Music 歌手标识无效");
            var resources = ListResources("/artists/" + Uri.EscapeDataString(artist.Id) + "/songs",
                page, limit);
            return new OnlineSearchPage
            {
                Tracks = resources.Resources.Select(item => ParseTrack(NormalizeTrack(item)))
                    .Where(item => item != null).ToList()
            }.WithPagination(page, limit, null, resources.Resources.Count, resources.HasNext);
        }

        public static string Lyric(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return null;
            var root = CatalogGet("/songs/" + Uri.EscapeDataString(id),
                new Dictionary<string, object> { ["include"] = "lyrics" });
            var song = (root["data"] as JArray)?.OfType<JObject>().FirstOrDefault();
            var lyrics = song?.SelectToken("relationships.lyrics.data[0].attributes.ttml");
            var text = lyrics?.ToString();
            if (string.IsNullOrWhiteSpace(text)) return null;
            // TTML from Apple is useful to the mobile client but not to the
            // current foobar lyric dialog. Only return timed LRC here.
            return text.IndexOf('[') >= 0 ? text : null;
        }

        public static OnlineCollectionPage ArtistAlbums(OnlineCollection artist, int page, int limit)
        {
            if (artist == null || string.IsNullOrWhiteSpace(artist.Id))
                throw new InvalidOperationException("Apple Music 歌手标识无效");
            var resources = ListResources("/artists/" + Uri.EscapeDataString(artist.Id) + "/albums",
                page, limit);
            return new OnlineCollectionPage
            {
                Collections = resources.Resources.Select(item => ParseAlbum(NormalizeAlbum(item)))
                    .Where(item => item != null).ToList()
            }.WithPagination(page, limit, null, resources.Resources.Count, resources.HasNext);
        }

        private sealed class ResourcePage
        {
            internal List<JObject> Resources = new List<JObject>();
            internal bool HasNext;
        }

        private static ResourcePage SearchResources(string type, string query, int page, int limit)
        {
            var clean = (query ?? string.Empty).Trim();
            if (clean.Length == 0) throw new InvalidOperationException("请输入搜索内容");
            var wanted = Math.Max(1, Math.Min(100, limit));
            var offset = Math.Max(0, (Math.Max(1, page) - 1) * wanted);
            var result = new ResourcePage();
            while (result.Resources.Count < wanted)
            {
                var take = Math.Min(20, wanted - result.Resources.Count);
                var root = CatalogGet("/search", new Dictionary<string, object>
                {
                    ["types"] = type, ["term"] = clean, ["offset"] = offset, ["limit"] = take
                });
                var group = root.SelectToken("results." + type) as JObject;
                var rows = (group?["data"] as JArray ?? new JArray()).OfType<JObject>().ToList();
                result.Resources.AddRange(rows);
                result.HasNext = !string.IsNullOrWhiteSpace(group?.Value<string>("next"));
                offset += rows.Count;
                if (!result.HasNext || rows.Count == 0) break;
            }
            return result;
        }

        private static ResourcePage ListResources(string path, int page, int limit)
        {
            var wanted = Math.Max(1, Math.Min(100, limit));
            var offset = Math.Max(0, (Math.Max(1, page) - 1) * wanted);
            var result = new ResourcePage();
            while (result.Resources.Count < wanted)
            {
                var take = Math.Min(20, wanted - result.Resources.Count);
                var root = CatalogGet(path, new Dictionary<string, object>
                {
                    ["offset"] = offset, ["limit"] = take
                });
                var rows = (root["data"] as JArray ?? new JArray()).OfType<JObject>().ToList();
                result.Resources.AddRange(rows);
                result.HasNext = !string.IsNullOrWhiteSpace(root.Value<string>("next"));
                offset += rows.Count;
                if (!result.HasNext || rows.Count == 0) break;
            }
            return result;
        }

        private static JObject CatalogGet(string path, Dictionary<string, object> query)
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var parameters = new Dictionary<string, object>(query ?? new Dictionary<string, object>())
                {
                    ["l"] = Language
                };
                var url = CatalogOrigin + "/v1/catalog/" + Storefront + path + "?" +
                    OnlineHttp.Query(string.Empty, parameters).TrimStart('?');
                var response = OnlineHttp.Execute(url, headers: new Dictionary<string, string>
                {
                    ["Authorization"] = "Bearer " + GetCatalogToken(),
                    ["Origin"] = MusicOrigin,
                    ["Referer"] = MusicOrigin + "/",
                    ["User-Agent"] = OnlineHttp.BrowserUserAgent
                }, timeoutMs: 30000, maxBytes: 8 * 1024 * 1024, useSystemProxy: true);
                if (response.StatusCode == 401 || response.StatusCode == 403)
                {
                    lock (TokenSync)
                    {
                        _catalogToken = null;
                        _catalogTokenExpiresUtc = DateTime.MinValue;
                    }
                    if (attempt == 0) continue;
                }
                if (!response.Ok) throw new InvalidOperationException("Apple Music 目录返回 HTTP " + response.StatusCode);
                try { return JObject.Parse(response.Body.TrimStart('\uFEFF')); }
                catch (Exception ex) { throw new InvalidOperationException("Apple Music 目录响应无效", ex); }
            }
            throw new InvalidOperationException("Apple Music 目录鉴权失败");
        }

        private static string GetCatalogToken()
        {
            lock (TokenSync)
            {
                if (!string.IsNullOrWhiteSpace(_catalogToken) &&
                    _catalogTokenExpiresUtc > DateTime.UtcNow) return _catalogToken;
                var page = OnlineHttp.Execute(MusicOrigin + "/" + Storefront + "/new", headers:
                    new Dictionary<string, string> { ["User-Agent"] = OnlineHttp.BrowserUserAgent },
                    timeoutMs: 30000, maxBytes: 8 * 1024 * 1024, useSystemProxy: true);
                if (!page.Ok) throw new InvalidOperationException("无法读取 Apple Music 网页");
                var script = Regex.Match(page.Body,
                    @"<script[^>]+src=""([^""]*/assets/index[^""]+\.js)""",
                    RegexOptions.CultureInvariant | RegexOptions.IgnoreCase).Groups[1].Value;
                if (script.Length == 0) throw new InvalidOperationException("Apple Music 网页资源地址缺失");
                var resource = OnlineHttp.Execute(new Uri(new Uri(MusicOrigin), script).AbsoluteUri,
                    headers: new Dictionary<string, string> { ["User-Agent"] = OnlineHttp.BrowserUserAgent },
                    timeoutMs: 45000, maxBytes: 8 * 1024 * 1024, useSystemProxy: true);
                if (!resource.Ok) throw new InvalidOperationException("无法读取 Apple Music 目录资源");
                var token = Regex.Match(resource.Body,
                    "\\$a=\\\"(eyJ[A-Za-z0-9_-]+\\.[A-Za-z0-9_-]+\\.[A-Za-z0-9_-]+)\\\"",
                    RegexOptions.CultureInvariant).Groups[1].Value;
                if (token.Length == 0)
                {
                    foreach (Match match in Regex.Matches(resource.Body,
                        "eyJ[A-Za-z0-9_-]+\\.[A-Za-z0-9_-]+\\.[A-Za-z0-9_-]+"))
                    {
                        try
                        {
                            var payload = DecodeBase64Url(match.Value.Split('.')[1]);
                            if (payload.IndexOf("\"iss\":\"AMpWebPlay\"", StringComparison.Ordinal) >= 0)
                            {
                                token = match.Value;
                                break;
                            }
                        }
                        catch { }
                    }
                }
                if (token.Length == 0) throw new InvalidOperationException("Apple Music 目录令牌缺失");
                _catalogToken = token;
                _catalogTokenExpiresUtc = DateTime.UtcNow.AddMinutes(30);
                return token;
            }
        }

        private static string DecodeBase64Url(string value)
        {
            value = value.Replace('-', '+').Replace('_', '/');
            return Encoding.UTF8.GetString(Convert.FromBase64String(
                value.PadRight((value.Length + 3) / 4 * 4, '=')));
        }

        private static JObject NormalizeTrack(JObject resource)
        {
            var attributes = resource?["attributes"] as JObject;
            if (attributes == null) return null;
            var id = resource.Value<string>("id") ?? string.Empty;
            var title = Text(attributes, "name");
            if (id.Length == 0 || title.Length == 0) return null;
            var traits = attributes["audioTraits"] as JArray ?? new JArray();
            var quality = new JObject
            {
                ["320k"] = new JObject { ["id"] = id, ["quality"] = "320k" },
                ["flac"] = new JObject { ["id"] = id, ["quality"] = "flac" }
            };
            if (traits.Values<string>().Any(item =>
                item.Equals("hi-res-lossless", StringComparison.OrdinalIgnoreCase)))
                quality["hires"] = new JObject { ["id"] = id, ["quality"] = "hires" };
            var url = Text(attributes, "url");
            var albumMatch = Regex.Match(url, @"/album/[^/]+/(\d+)");
            return new JObject
            {
                ["songId"] = id,
                ["songName"] = title,
                ["artistName"] = Text(attributes, "artistName", "albumArtistName"),
                ["albumName"] = Text(attributes, "albumName"),
                ["coverUrl"] = Artwork(attributes),
                ["durationInMillis"] = attributes.Value<long?>("durationInMillis") ??
                    attributes.Value<long?>("duration") ?? 0,
                ["albumId"] = albumMatch.Success ? albumMatch.Groups[1].Value : string.Empty,
                ["trackNumber"] = attributes.Value<int?>("trackNumber") ?? 0,
                ["discNumber"] = attributes.Value<int?>("discNumber") ?? 0,
                ["isrc"] = Text(attributes, "isrc"),
                ["previewUrl"] = (attributes["previews"] as JArray)?.OfType<JObject>()
                    .Select(item => item.Value<string>("url")).FirstOrDefault(item => !string.IsNullOrWhiteSpace(item)) ??
                    string.Empty,
                ["audioTraits"] = traits,
                ["quality"] = quality,
                ["artists"] = new JArray(new JObject
                {
                    ["name"] = Text(attributes, "artistName", "albumArtistName")
                })
            };
        }

        private static JObject NormalizeAlbum(JObject resource)
        {
            var attributes = resource?["attributes"] as JObject;
            if (resource == null || attributes == null) return null;
            return new JObject
            {
                ["id"] = resource.Value<string>("id"),
                ["name"] = Text(attributes, "name"),
                ["artistName"] = Text(attributes, "artistName"),
                ["coverUrl"] = Artwork(attributes),
                ["trackCount"] = attributes.Value<int?>("trackCount") ?? 0,
                ["audioTraits"] = attributes["audioTraits"]?.DeepClone() ?? new JArray()
            };
        }

        private static JObject NormalizeArtist(JObject resource)
        {
            var attributes = resource?["attributes"] as JObject;
            if (resource == null || attributes == null) return null;
            return new JObject
            {
                ["id"] = resource.Value<string>("id"),
                ["name"] = Text(attributes, "name"),
                ["coverUrl"] = Artwork(attributes),
                ["description"] = Text(attributes.SelectToken("editorialNotes") as JObject, "standard")
            };
        }

        private static string Artwork(JObject attributes)
        {
            var artwork = attributes?["artwork"] as JObject;
            var url = artwork?.Value<string>("url") ?? string.Empty;
            return url.Replace("{w}", "600").Replace("{h}", "600");
        }

        public static OnlineTrack ParseTrack(JObject item)
        {
            if (item == null) return null;
            var id = Text(item, "songId", "songMid", "id");
            var title = Text(item, "songName", "name", "title");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title)) return null;

            var artist = Text(item, "artistName", "artist");
            if (string.IsNullOrWhiteSpace(artist))
            {
                artist = string.Join("、", (item["artists"] as JArray ?? new JArray())
                    .OfType<JObject>().Select(value => Text(value, "name"))
                    .Where(value => !string.IsNullOrWhiteSpace(value)));
            }
            var album = Text(item, "albumName", "album");
            var cover = Text(item, "coverUrl", "cover");
            var preview = Text(item, "previewUrl");
            var durationText = Text(item, "duration", "durationInMillis");

            var qualityObject = item["quality"] as JObject;
            var qualities = new List<OnlineQuality>();
            if (qualityObject != null)
            {
                foreach (var property in qualityObject.Properties())
                {
                    var quality = OnlineQuality.FromId(property.Name);
                    if (quality != null && !qualities.Contains(quality)) qualities.Add(quality);
                }
            }
            foreach (var trait in (item["audioTraits"] as JArray ?? new JArray()).Values<string>())
            {
                var quality = trait == "lossless" ? OnlineQuality.Lossless :
                    trait == "atmos" || trait == "spatial" ? OnlineQuality.Premium :
                    trait == "lossy-stereo" ? OnlineQuality.High : null;
                if (quality != null && !qualities.Contains(quality)) qualities.Add(quality);
            }
            if (qualities.Count == 0) qualities.Add(OnlineQuality.High);

            var types = new JObject();
            foreach (var quality in qualities)
                types[quality.Id] = new JObject { ["id"] = id, ["quality"] = quality.Id };

            long numericId;
            var idToken = long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out numericId)
                ? new JValue(numericId) : new JValue(id);
            var musicInfo = new JObject
            {
                ["source"] = "am",
                ["id"] = idToken.DeepClone(),
                ["songId"] = idToken.DeepClone(),
                ["songmid"] = id,
                ["adamId"] = idToken.DeepClone(),
                ["name"] = title,
                ["title"] = title,
                ["singer"] = artist,
                ["artist"] = artist,
                ["artistId"] = item["artistId"]?.DeepClone() ?? JValue.CreateNull(),
                ["artists"] = item["artists"]?.DeepClone() ?? new JArray(),
                ["albumName"] = album,
                ["albumId"] = item["albumId"]?.DeepClone() ?? JValue.CreateNull(),
                ["albumArtist"] = OnlineCollectionSearch.AlbumArtistFromInfo(item),
                ["interval"] = Math.Max(0, DurationSeconds(durationText)),
                ["trackNumber"] = item["trackNumber"]?.DeepClone() ?? JValue.CreateNull(),
                ["discNumber"] = item["discNumber"]?.DeepClone() ?? JValue.CreateNull(),
                ["isrc"] = Text(item, "isrc"),
                ["previewUrl"] = preview,
                ["audioTraits"] = item["audioTraits"]?.DeepClone() ?? new JArray(),
                ["quality"] = qualityObject?.DeepClone() ?? new JObject(),
                ["_types"] = types
            };

            return new OnlineTrack
            {
                Platform = OnlinePlatform.Apple,
                Id = id,
                Title = title,
                Artist = artist,
                Album = album,
                DurationMs = (long)Math.Round(Math.Max(0, DurationSeconds(durationText)) * 1000.0,
                    MidpointRounding.AwayFromZero),
                ArtworkUrl = cover,
                AvailableQualities = qualities,
                MusicInfoJson = musicInfo.ToString(Formatting.None)
            };
        }

        public static OnlineCollection ParseAlbum(JObject item)
        {
            if (item == null) return null;
            var id = Text(item, "id", "albumId");
            var title = Text(item, "name", "title", "albumName");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title)) return null;
            return new OnlineCollection
            {
                Platform = OnlinePlatform.Apple,
                Id = id,
                Title = title,
                Subtitle = Text(item, "artist", "artistName"),
                ArtworkUrl = Text(item, "cover", "coverUrl"),
                Kind = OnlineCollectionKind.Album,
                TrackCount = Number(item, "total", "trackCount")
            };
        }

        public static OnlineCollection ParseArtist(JObject item)
        {
            if (item == null) return null;
            var id = Text(item, "id", "artistId");
            var title = Text(item, "name", "artistName", "title");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title)) return null;
            return new OnlineCollection
            {
                Platform = OnlinePlatform.Apple,
                Id = id,
                Title = title,
                Subtitle = "Apple Music",
                ArtworkUrl = Text(item, "cover", "coverUrl", "avatar"),
                Kind = OnlineCollectionKind.Category,
                TrackCount = Number(item, "songCount", "musicCount")
            };
        }

        private static JObject Search(string query, string type, int page, int limit)
        {
            var clean = (query ?? string.Empty).Trim();
            if (clean.Length == 0) throw new InvalidOperationException("请输入搜索内容");
            return Post("/music/search", new JObject
            {
                ["source"] = "am",
                ["keyword"] = clean,
                ["type"] = type,
                ["page"] = Math.Max(1, page),
                ["limit"] = Math.Max(1, Math.Min(50, limit))
            });
        }

        private static JObject Post(string path, JObject body)
        {
            var response = OnlineHttp.Execute(ApiOrigin + path, "POST",
                new Dictionary<string, string>
                {
                    ["Content-Type"] = "application/json",
                    ["Accept"] = "application/json"
                }, Encoding.UTF8.GetBytes(body.ToString(Formatting.None)),
                timeoutMs: 20000, maxBytes: 8 * 1024 * 1024, useSystemProxy: true);
            if (!response.Ok) throw new InvalidOperationException("Apple Music 服务返回 HTTP " + response.StatusCode);
            var root = OnlineMusicRepository.SafeParse(response.Body);
            if (!string.Equals(root.Value<string>("code"), "200", StringComparison.Ordinal) &&
                root.Value<int?>("code") != 200)
                throw new InvalidOperationException(root.Value<string>("message") ?? "Apple Music 服务请求失败");
            return root;
        }

        private static List<JObject> Rows(JObject root) =>
            (root["data"] as JArray ?? new JArray()).OfType<JObject>().ToList();

        private static OnlineSearchPage Page(JObject root, int page, int limit, List<OnlineTrack> tracks)
        {
            var result = new OnlineSearchPage { Tracks = tracks };
            var count = Rows(root).Count;
            return result.WithPagination(page, Math.Max(1, Math.Min(100, limit)),
                root.Value<int?>("total"), count, root.Value<bool?>("hasNext"));
        }

        private static OnlineCollectionPage CollectionPage(JObject root, int page, int limit,
            List<OnlineCollection> collections)
        {
            var result = new OnlineCollectionPage { Collections = collections };
            var count = Rows(root).Count;
            return result.WithPagination(page, Math.Max(1, Math.Min(50, limit)),
                root.Value<int?>("total"), count, root.Value<bool?>("hasNext"));
        }

        private static string Text(JObject item, params string[] keys)
        {
            if (item == null) return string.Empty;
            foreach (var key in keys)
            {
                var value = item[key];
                if (value == null || value.Type == JTokenType.Null) continue;
                var text = value.ToString().Trim();
                if (text.Length > 0) return text;
            }
            return string.Empty;
        }

        private static int Number(JObject item, params string[] keys)
        {
            foreach (var key in keys)
            {
                var value = item?[key];
                if (value == null || value.Type == JTokenType.Null) continue;
                int parsed;
                if (int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
                    return Math.Max(0, parsed);
            }
            return 0;
        }

        private static double DurationSeconds(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return 0;
            if (value.IndexOf(':') >= 0)
            {
                double total = 0;
                foreach (var part in value.Split(':'))
                {
                    double number;
                    if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out number))
                        return 0;
                    total = total * 60 + number;
                }
                return total;
            }
            double numberValue;
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out numberValue)) return 0;
            return numberValue > 1000 ? numberValue / 1000.0 : numberValue;
        }
    }
}
