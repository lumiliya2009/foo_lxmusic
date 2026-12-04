using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace LxMusic.Bridge.Online
{
    internal static class Program
    {
        private const int DefaultLimit = 30;

        internal static int Run(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            Console.InputEncoding = new UTF8Encoding(false);
            if (args.Length == 1 && args[0] == "apply-update") return UpdateInstaller.RunHelper();
            try
            {
                if (args.Length < 2) throw new InvalidOperationException("缺少命令或数据目录");
                var command = args[0].Trim().ToLowerInvariant();
                var requestsPerMinute = command == "download-batch" || command == "download-search"
                    ? BatchRequestLimit(ref args) : 0;
                AppPaths.Initialize(PayloadCodec.DecodeText(args[1]));
                UpdateInstaller.CleanupStages(AppPaths.File("updates"));

                if (command == "download-name-preview")
                {
                    if (args.Length != 4 && args.Length != 5) throw new InvalidOperationException("命名预览参数不完整");
                    var name = DownloadFileNaming.Preview(ArgText(args, 2), OnlineQuality.FromId(args[3]));
                    var directory = args.Length == 5 ? DownloadFileNaming.Subdirectory(ArgText(args, 4), "示例专辑艺术家", "示例专辑", "示例平台") : "";
                    Emit("NAME", PayloadCodec.EncodeText(Path.Combine(directory, name)));
                    return 0;
                }

                var store = new OnlineSourceStore();
                var accounts = new OnlineAccountStore();
                using (var repository = new RepositoryScope(new OnlineMusicRepository(store, accounts)))
                {
                    switch (command)
                    {
                        case "status": Status(store); break;
                        case "source-options": SourceOptions(store); break;
                        case "source-script":
                            if (args.Length != 3) throw new InvalidOperationException("缺少音源标识");
                            var editable = store.Find(args[2]);
                            Emit("SCRIPT", PayloadCodec.EncodeText(editable.Script), OnlineSourceStore.Revision(editable));
                            break;
                        case "source-url":
                            if (args.Length != 3) throw new InvalidOperationException("缺少音源标识");
                            var address = store.Find(args[2]).Url;
                            if (string.IsNullOrWhiteSpace(address)) throw new InvalidOperationException("这个音源不是网址导入");
                            Emit("URL", PayloadCodec.EncodeText(address));
                            break;
                        case "edit-source":
                            if (args.Length != 4) throw new InvalidOperationException("编辑参数不完整");
                            repository.Value.EditSource(args[2], args[3], Console.In.ReadToEnd());
                            Ok("已保存音源");
                            break;
                        case "update-source":
                            if (args.Length != 4) throw new InvalidOperationException("更新参数不完整");
                            var updateResult = repository.Value.UpdateSource(args[2], args[3], text =>
                                Emit("STATUS", PayloadCodec.EncodeText(text)));
                            if (updateResult.Notice == null) Ok(DescriptorText(updateResult.Descriptor));
                            else Emit("UPDATE_NOTICE", PayloadCodec.EncodeText(updateResult.Notice.Message),
                                PayloadCodec.EncodeText(updateResult.Notice.Url));
                            break;
                        case "select-source": store.Select(args.Length > 2 ? args[2] : string.Empty); Status(store); break;
                        case "check-update": CheckUpdate(args); break;
                        case "prepare-update": PrepareUpdate(args); break;
                        case "import-file": ImportFile(repository.Value, ArgText(args, 2)); break;
                        case "import-url": ImportUrl(repository.Value, ArgText(args, 2)); break;
                        case "remove-source": repository.Value.ResetSource(args.Length > 2 ? args[2] : null); Ok("已删除音源"); break;
                        case "search": Search(repository.Value, args); break;
                        case "playlist-lookup": PlaylistLookup(repository.Value, args); break;
                        case "kugou-account-playlists":
                            EmitPlaylists(repository.Value, new OnlinePlaylistService(repository.Value).AccountPlaylists(OnlinePlatform.Kugou));
                            break;
                        case "kugou-login":
                            if (args.Length != 3 || !long.TryParse(args[2], out var owner))
                                throw new InvalidOperationException("酷狗登录窗口参数无效");
                            System.Windows.Forms.Application.EnableVisualStyles();
                            System.Windows.Forms.Application.SetCompatibleTextRenderingDefault(false);
                            using (var login = new KugouLoginDialog(accounts))
                            {
                                if (login.ShowDialog(new KugouLoginDialog.WindowOwner(new IntPtr(owner))) != System.Windows.Forms.DialogResult.OK)
                                { Ok("已取消酷狗登录"); break; }
                            }
                            EmitPlaylists(repository.Value, new OnlinePlaylistService(repository.Value).AccountPlaylists(OnlinePlatform.Kugou));
                            break;
                        case "kugou-logout": accounts.Remove(OnlinePlatform.Kugou); Ok("已退出酷狗账号，本地登录凭据已清除"); break;
                        case "expand": Expand(repository.Value, args); break;
                        case "resolve-playback": Resolve(repository.Value, args, preferDownloaded: true); break;
                        case "resolve": Resolve(repository.Value, args); break;
                        case "lyrics": Lyrics(args); break;
                        case "download-batch": DownloadBatch(repository.Value, args, requestsPerMinute); break;
                        case "download-single": DownloadSingle(repository.Value, args); break;
                        case "download-after-playback": DownloadSingle(repository.Value, args, automatic: true); break;
                        case "download-search": DownloadSearch(repository.Value, args, requestsPerMinute); break;
                        default: throw new InvalidOperationException("未知命令：" + command);
                    }
                }
                return 0;
            }
            catch (Exception ex)
            {
                Emit("ERROR", PayloadCodec.EncodeText(UserMessage(ex)));
                return 1;
            }
        }

        private static void Status(OnlineSourceStore store)
        {
            var state = store.State;
            if (!state.Imported)
            {
                Ok("尚未导入 LX 音源");
                return;
            }
            var sites = string.Join("、", state.Descriptor.Sources.Keys.Select(PlatformLabel));
            Ok(state.Name + (string.IsNullOrWhiteSpace(state.Version) ? "" : " " + state.Version) +
               (sites.Length == 0 ? "" : "（" + sites + "）"));
        }

        private static void SourceOptions(OnlineSourceStore store)
        {
            var active = store.State.Id;
            foreach (var source in store.List())
            {
                var stored = store.Find(source.Id);
                Emit("SOURCE", source.Id, PayloadCodec.EncodeText(source.Name), source.Id == active ? "1" : "0",
                    PayloadCodec.EncodeText(SourceMetadata.Details(source)), source.UrlAvailable ? "1" : "0",
                    OnlineSourceStore.Revision(stored), PayloadCodec.EncodeText(stored.Url ?? string.Empty));
                var seen = new HashSet<string>();
                foreach (var key in source.Descriptor.Sources.Keys)
                {
                    var platform = OnlinePlatform.FromId(key);
                    if (ReferenceEquals(platform, OnlinePlatform.Apple) &&
                        !AppleHlsPlayback.ShouldExposeSite(source, stored)) continue;
                    if (!seen.Add(platform.Id)) continue;
                    var label = platform.Label;
                    if (label == platform.Id && source.Descriptor.Names.TryGetValue(key, out var sourceName) && !string.IsNullOrWhiteSpace(sourceName)) label = sourceName;
                    var searchable = platform.HasBuiltInSearch || source.Descriptor.ActionsFor(platform).Any(action =>
                        string.Equals(action, "search", StringComparison.OrdinalIgnoreCase) || string.Equals(action, "musicSearch", StringComparison.OrdinalIgnoreCase));
                    if (!searchable) continue;
                    Emit("SITE", source.Id, platform.Id, PayloadCodec.EncodeText(label),
                        OnlineCatalogBrowser.Capabilities(platform));
                }
                if (AppleHlsPlayback.ShouldExposeSite(source, stored) &&
                    seen.Add(OnlinePlatform.Apple.Id))
                {
                    Emit("SITE", source.Id, OnlinePlatform.Apple.Id,
                        PayloadCodec.EncodeText(OnlinePlatform.Apple.Label),
                        OnlineCatalogBrowser.Capabilities(OnlinePlatform.Apple));
                }
            }
        }

        private static void CheckUpdate(string[] args)
        {
            if (args.Length < 3) throw new InvalidOperationException("缺少当前版本号");
            var update = UpdateChecker.Check(args[2], args.Length > 3 ? args[3] : null);
            if (update == null) Ok("当前已是最新版本（" + args[2] + "）");
            else
            {
                Emit("CHANGELOG", PayloadCodec.EncodeText(update.Changelog ?? string.Empty));
                Emit("UPDATE", PayloadCodec.EncodeText(update.Url), update.Version,
                    PayloadCodec.EncodeText(JsonConvert.SerializeObject(update)));
            }
        }

        private static void PrepareUpdate(string[] args)
        {
            if (args.Length != 6 || !int.TryParse(args[5], out var parent)) throw new InvalidOperationException("更新参数无效");
            var update = JsonConvert.DeserializeObject<ComponentUpdate>(ArgText(args, 2));
            var stage = UpdateInstaller.Prepare(update, AppPaths.File("updates"), ArgText(args, 3), ArgText(args, 4), parent,
                text => Emit("STATUS", PayloadCodec.EncodeText(text)),
                (received, total) => Emit("PROGRESS",
                    received.ToString(CultureInfo.InvariantCulture),
                    total.ToString(CultureInfo.InvariantCulture)));
            Emit("READY", PayloadCodec.EncodeText(stage));
        }

        private static void ImportFile(OnlineMusicRepository repository, string path)
        {
            var descriptor = repository.ImportLocalFile(path, Path.GetFileNameWithoutExtension(path));
            Ok(DescriptorText(descriptor));
        }

        private static void ImportUrl(OnlineMusicRepository repository, string url)
        {
            var descriptor = repository.ImportSource(url, string.Empty);
            Ok(DescriptorText(descriptor));
        }

        private static string DescriptorText(LxSourceDescriptor descriptor)
        {
            var sites = string.Join("、", descriptor.Sources.Keys.Select(PlatformLabel));
            return "音源已导入：" + descriptor.Name +
                   (string.IsNullOrWhiteSpace(descriptor.Version) ? "" : " " + descriptor.Version) +
                   (sites.Length == 0 ? "" : "；支持 " + sites);
        }

        private static void Search(OnlineMusicRepository repository, string[] args)
        {
            if (args.Length < 8) throw new InvalidOperationException("搜索参数不完整");
            var platform = OnlinePlatform.FromId(args[2]);
            var type = args[3].ToLowerInvariant();
            var query = PayloadCodec.DecodeText(args[4]).Trim();
            var page = PositiveInt(args[5], 1);
            var limit = Math.Min(50, PositiveInt(args[6], DefaultLimit));
            if ((long)(page - 1) * limit > int.MaxValue - limit) throw new InvalidOperationException("页码过大");
            var quality = args[7];
            if (args.Length > 8 && !string.IsNullOrEmpty(args[8]))
            {
                repository.Sources.Select(args[8]);
                repository.Sources.Use(args[8]);
            }
            if (repository.Sources.State.Imported && !repository.Sources.State.Descriptor.Supports(platform) &&
                !ReferenceEquals(platform, OnlinePlatform.Apple))
                throw new InvalidOperationException("当前音源不支持" + platform.Label);
            if (type == "album" && !platform.SupportsAlbums)
                throw new InvalidOperationException(platform.Label + "目前不支持专辑搜索");
            if (type == "artist" && !platform.SupportsArtists)
                throw new InvalidOperationException(platform.Label + "目前不支持歌手搜索");
            if (type == "playlist" && query.Length > 0 && !platform.SupportsPlaylists)
                throw new InvalidOperationException(platform.Label + "目前不支持歌单搜索");
            if (type == "rankings" && !OnlineCatalogBrowser.SupportsRankings(platform))
                throw new InvalidOperationException(platform.Label + "目前不支持浏览榜单");
            if (type == "categories" && !OnlineCatalogBrowser.SupportsCategories(platform))
                throw new InvalidOperationException(platform.Label + "目前不支持浏览歌单分类");
            if (type == "featured" && !OnlineCatalogBrowser.SupportsFeaturedPlaylists(platform))
                throw new InvalidOperationException(platform.Label + "目前不支持浏览精选歌单");
            if (type != "track" && type != "album" && type != "artist" &&
                type != "playlist" && type != "featured" && type != "rankings" &&
                type != "categories" && type != "discover" && type != "artist_tracks" && type != "artist_albums")
                throw new InvalidOperationException("不支持的搜索类型：" + type);

            if (type == "artist_tracks" || type == "artist_albums")
            {
                var payload = PayloadCodec.Parse(query);
                if (payload.Kind != "artist" && payload.Kind != "track")
                    throw new InvalidOperationException("请选择一首歌曲或一个歌手");
                var artist = payload.Kind == "artist" ? payload.ToCollection() : ArtistCatalog.FromTrack(payload.ToTrack());
                if (artist.Platform != platform) throw new InvalidOperationException("歌手站点不一致");
                Emit("ARTIST", PayloadCodec.FromCollection(artist, "artist", quality));
                if (type == "artist_albums")
                {
                    var results = ArtistCatalog.Albums(artist, page, limit);
                    foreach (var album in results.Collections) Emit("ITEM", PayloadCodec.FromCollection(album, "album", quality));
                    EmitPage(results, limit);
                }
                else
                {
                    var results = ArtistCatalog.Tracks(artist, page, limit);
                    foreach (var track in results.Tracks) Emit("ITEM", PayloadCodec.FromTrack(track, SearchQualityForTrack(track, quality)));
                    EmitPage(results, limit);
                }
            }
            else if (type == "track")
            {
                if (query.Length == 0) throw new InvalidOperationException("请输入歌曲名或歌手");
                var results = repository.Search(platform, query, page, limit);
                foreach (var track in results.Tracks)
                    Emit("ITEM", PayloadCodec.FromTrack(track, SearchQualityForTrack(track, quality)));
                EmitPage(results, limit);
            }
            else if (type == "album" || type == "playlist")
            {
                OnlineCollectionPage results;
                if (type == "playlist" && query.Length == 0)
                    results = OnlineCatalogBrowser.FeaturedPlaylists(platform, page, limit);
                else
                {
                    if (query.Length == 0) throw new InvalidOperationException("请输入搜索内容");
                    var searchType = type == "album" ? OnlineSearchType.Albums : OnlineSearchType.Playlists;
                    results = OnlineCollectionSearch.Search(platform, searchType, query, page, limit);
                }
                foreach (var collection in results.Collections)
                    Emit("ITEM", PayloadCodec.FromCollection(collection, type, quality));
                EmitPage(results, limit);
            }
            else if (type == "artist")
            {
                var results = ArtistCatalog.Search(platform, query, page, limit);
                foreach (var collection in results.Collections)
                    Emit("ITEM", PayloadCodec.FromCollection(collection, "artist", quality));
                EmitPage(results, limit);
            }
            else if (type == "featured")
            {
                var results = OnlineCatalogBrowser.FeaturedPlaylists(platform, page, limit);
                foreach (var collection in results.Collections)
                    Emit("ITEM", PayloadCodec.FromCollection(collection, "playlist", quality));
                EmitPage(results, limit);
            }
            else if (type == "rankings" || type == "categories")
            {
                var results = type == "rankings"
                    ? OnlineCatalogBrowser.Rankings(platform, page, limit)
                    : OnlineCatalogBrowser.Categories(platform, page, limit);
                foreach (var collection in results.Collections)
                    Emit("ITEM", PayloadCodec.FromCollection(collection, "playlist", quality));
                EmitPage(results, limit);
            }
            else if (ReferenceEquals(platform, OnlinePlatform.Qishui))
            {
                var tracks = OnlineCatalogBrowser.DiscoverTracks(platform, page, limit);
                foreach (var track in tracks.Tracks)
                    Emit("ITEM", PayloadCodec.FromTrack(track, SearchQualityForTrack(track, quality)));
                EmitPage(tracks, limit);
            }
            else
            {
                var results = OnlineCatalogBrowser.Rankings(platform, page, limit);
                foreach (var collection in results.Collections)
                    Emit("ITEM", PayloadCodec.FromCollection(collection, "playlist", quality));
                EmitPage(results, limit);
            }
            Ok("搜索完成");
        }

        private static void PlaylistLookup(OnlineMusicRepository repository, string[] args)
        {
            if (args.Length != 3 && args.Length != 4) throw new InvalidOperationException("歌单查询参数不完整");
            if (args.Length == 4 && args[3] != "kugou") throw new InvalidOperationException("歌单平台参数无效");
            var input = ArgText(args, 2).Trim();
            var playlists = new OnlinePlaylistService(repository).LookupInput(input, args.Length == 4 ? OnlinePlatform.Kugou : null);
            EmitPlaylists(repository, playlists);
        }

        internal static void EmitPlaylists(OnlineMusicRepository repository, List<OnlineCollection> playlists)
        {
            var state = repository.Sources.State;
            foreach (var platform in playlists.Select(item => item.Platform).Distinct())
                if (state.Imported && !state.Descriptor.Supports(platform))
                    throw new InvalidOperationException("当前音源不支持" + platform.Label + "，请切换音源后重试");
            var distinct = playlists.GroupBy(item => item.Platform.Id + ":" + item.Id).Select(group => group.First()).ToList();
            foreach (var collection in distinct)
                Emit("ITEM", PayloadCodec.FromCollection(collection, "playlist", "flac"));
            Ok("找到 " + distinct.Count + " 个歌单");
        }

        private static void EmitPage(OnlinePage result, int limit) => Emit("PAGE",
            result.Page.ToString(CultureInfo.InvariantCulture), limit.ToString(CultureInfo.InvariantCulture),
            (result.TotalPages ?? -1).ToString(CultureInfo.InvariantCulture),
            (result.TotalKnown ? result.Total : -1).ToString(CultureInfo.InvariantCulture), result.HasNext ? "1" : "0");

        private static void Expand(OnlineMusicRepository repository, string[] args)
        {
            if (args.Length < 4) throw new InvalidOperationException("展开参数不完整");
            var payload = PayloadCodec.Parse(args[2]);
            var quality = args[3];
            OnlineSearchPage page;
            var collection = payload.ToCollection();
            if (payload.Kind == "playlist" && collection.Kind == OnlineCollectionKind.Category)
            {
                var groups = OnlineCatalogBrowser.CategoryPlaylists(collection, 1, 50);
                foreach (var item in groups.Collections)
                    Emit("ITEM", PayloadCodec.FromCollection(item, "playlist", quality));
                Ok("已打开分类“" + collection.Title + "”");
                return;
            }
            if (payload.Kind == "album")
                page = OnlineCollectionSearch.AlbumTracks(collection, 1);
            else if (payload.Kind == "playlist")
                page = new OnlinePlaylistService(repository).AllTracks(collection);
            else if (payload.Kind == "artist")
                page = ArtistCatalog.Tracks(collection, 1, 100);
            else throw new InvalidOperationException("所选项目不是专辑、歌手或歌单");

            var context = payload.Kind == "playlist" ? "playlist:" + PayloadCodec.PlaylistContext(collection) :
                payload.Kind == "album" ? "album:" + PayloadCodec.EncodeText(collection.Id) + "\n" +
                    PayloadCodec.EncodeText(collection.Subtitle) + "\n" + collection.Title : "";
            foreach (var track in page.Tracks)
                Emit("ITEM", PayloadCodec.FromTrack(track, SearchQualityForTrack(track, quality), context));
            Ok("已展开 " + page.Tracks.Count + " 首歌曲");
        }

        internal static string SearchQualityForTrack(OnlineTrack track, string requested)
        {
            if (!ReferenceEquals(track?.Platform, OnlinePlatform.Apple))
                return string.IsNullOrWhiteSpace(requested) ? "flac" : requested;
            var available = track.AvailableQualities ?? new List<OnlineQuality>();
            // AAC is the safest default across IQON subscriptions. Users can
            // still switch to any catalog-supported quality from the context menu.
            if (available.Contains(OnlineQuality.High)) return OnlineQuality.High.Id;
            var wanted = OnlineQuality.FromId(requested);
            if (wanted != null && available.Contains(wanted)) return wanted.Id;
            return available.OrderByDescending(OnlineQuality.RankOf).FirstOrDefault()?.Id ??
                (string.IsNullOrWhiteSpace(requested) ? OnlineQuality.High.Id : requested);
        }

        private static void Resolve(OnlineMusicRepository repository, string[] args, bool preferDownloaded = false)
        {
            if (args.Length < 4) throw new InvalidOperationException("解析参数不完整");
            var payload = PayloadCodec.Parse(args[2]);
            if (payload.Kind != "track") throw new InvalidOperationException("请先按回车打开专辑、歌手或歌单，再选择歌曲播放");
            var wanted = OnlineQuality.FromId(args[3]) ?? OnlineQuality.FromId(payload.PreferredQuality) ?? OnlineQuality.High;
            var track = payload.ToTrack();
            if (preferDownloaded)
            {
                var downloaded = DownloadedTracks.Find(track, wanted);
                if (downloaded != null)
                {
                    Emit("LOCAL");
                    Emit("URL", PayloadCodec.EncodeText(downloaded.Url), downloaded.Quality.Id, "-");
                    Emit("REMAINING", "0");
                    return;
                }
            }
            if (args.Length > 5 && !string.IsNullOrEmpty(args[5])) repository.Sources.Use(args[5]);
            Emit("SOURCEID", repository.Sources.State.Id);
            var tried = new List<string>(args.Length > 4 ? args[4].Split(',') : Array.Empty<string>());
            var media = repository.Resolve(track, wanted, tried, quality =>
            {
                tried.Add(quality);
                Emit("TRIED", quality);
            }, allowEquivalentPlaybackFallback: true);
            Emit("URL", PayloadCodec.EncodeText(media.Url), media.Quality?.Id ?? wanted.Id,
                PayloadCodec.EncodeText(media.MimeType ?? string.Empty));
            var remaining = string.Equals(media.SourceQuality, "preview", StringComparison.OrdinalIgnoreCase) ||
                ReferenceEquals(track.Platform, OnlinePlatform.Apple) &&
                AppleHlsPlayback.CanResolve(repository.Sources.Current) ? 0 :
                repository.RemainingQualityTokens(track, wanted, tried).Count;
            Emit("REMAINING", remaining.ToString(CultureInfo.InvariantCulture));
        }

        private static void Lyrics(string[] args)
        {
            if (args.Length < 3) throw new InvalidOperationException("歌词参数不完整");
            var track = PayloadCodec.Parse(args[2]).ToTrack();
            var cacheDirectory = AppPaths.File("lyrics-cache");
            Directory.CreateDirectory(cacheDirectory);
            var cacheKey = TextUtil.Md5Hex((track.Title ?? "") + "\n" + (track.Artist ?? "") + "\n" +
                (track.DurationMs / 1000).ToString(CultureInfo.InvariantCulture));
            var cachePath = Path.Combine(cacheDirectory, cacheKey + ".lrc");
            if (File.Exists(cachePath))
            {
                var cached = File.ReadAllText(cachePath, Encoding.UTF8);
                if (LyricsProviderClient.IsTimed(cached))
                {
                    Emit("LYRICS", PayloadCodec.EncodeText(cached));
                    return;
                }
            }
            var lyric = new LyricsProviderClient(CancellationToken.None).Fetch(track);
            if (string.IsNullOrWhiteSpace(lyric)) throw new InvalidOperationException("没有找到匹配的同步歌词");
            File.WriteAllText(cachePath, lyric, new UTF8Encoding(false));
            Emit("LYRICS", PayloadCodec.EncodeText(lyric));
        }

        private static bool DownloadFlag(string[] args, int index, bool fallback)
        {
            if (args.Length <= index) return fallback;
            if (args[index] != "0" && args[index] != "1") throw new InvalidOperationException("下载选项无效");
            return args[index] == "1";
        }

        private static int DownloadWorkers(string[] args, int index)
        {
            if (args.Length <= index) return 1;
            if (!int.TryParse(args[index], out var value) || value < 1 || value > 16)
                throw new InvalidOperationException("同时下载任务数必须为 1～16");
            return value;
        }

        private static int BatchRequestLimit(ref string[] args)
        {
            const string prefix = "rpm=";
            var option = args[args.Length - 1];
            if (!option.StartsWith(prefix, StringComparison.Ordinal)) return 0;
            if (!int.TryParse(option.Substring(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var limit))
                throw new InvalidOperationException("每分钟最多请求数必须为非负整数");
            Array.Resize(ref args, args.Length - 1);
            return limit;
        }

        private static void DownloadBatch(OnlineMusicRepository repository, string[] args, int requestsPerMinute)
        {
            if (args.Length < 5) throw new InvalidOperationException("下载参数不完整");
            var template = args.Length > 5 ? ArgText(args, 5) : null;
            if (template != null) DownloadFileNaming.ValidateTemplate(template);
            var payloads = File.ReadAllLines(ArgText(args, 2), Encoding.UTF8).Where(line => !string.IsNullOrWhiteSpace(line)).ToList();
            if (payloads.Count == 0) throw new InvalidOperationException("没有可下载的歌曲或专辑");
            if (repository.Sources.State.Imported) repository.Sources.Use(repository.Sources.State.Id);
            var session = new DownloadSession(repository, ArgText(args, 3), args[4], template,
                DownloadFlag(args, 6, true), DownloadFlag(args, 7, false), Emit, UserMessage, DownloadWorkers(args, 8),
                args.Length > 9 ? ArgText(args, 9) : null, requestsPerMinute);
            session.Process(payloads);
            session.Finish();
        }

        private static void DownloadSingle(OnlineMusicRepository repository, string[] args, bool automatic = false)
        {
            var diagnose = automatic && args[args.Length - 1] == "trace-auto";
            if (diagnose) Array.Resize(ref args, args.Length - 1);
            if (automatic ? args.Length != 9 && args.Length != 10 : args.Length != 8)
                throw new InvalidOperationException("单曲下载参数不完整");
            var template = ArgText(args, 5);
            DownloadFileNaming.ValidateTemplate(template);
            var subdirectory = automatic && args.Length == 10 ? ArgText(args, 9) : null;
            void Trace(string stage)
            {
                if (diagnose) Emit("AUTO_TRACE", stage, "", "0");
            }
            void Download()
            {
                var session = new DownloadSession(repository, ArgText(args, 3), args[4], template,
                    DownloadFlag(args, 6, false), DownloadFlag(args, 7, false), Emit, UserMessage,
                    subdirectoryTemplate: subdirectory, traceAutomatic: diagnose);
                session.Process(new List<string> { args[2] });
                session.Finish();
            }
            if (!automatic)
            {
                if (repository.Sources.State.Imported) repository.Sources.Use(repository.Sources.State.Id);
                Download();
                return;
            }

            var payload = PayloadCodec.Parse(args[2]);
            if (payload.Kind != "track") throw new InvalidOperationException("自动下载仅支持歌曲");
            var track = payload.ToTrack();
            var wanted = OnlineQuality.FromId(args[4]) ?? throw new InvalidOperationException("自动下载音质无效");
            var key = AppPaths.File("downloaded-tracks").ToUpperInvariant() + "\n" + track.Platform.Id + "\n" + track.Id;
            using (var pending = new Mutex(false, "Local\\FooLxMusicAutoDownload-" + TextUtil.Md5Hex(key)))
            {
                try
                {
                    if (!pending.WaitOne(0))
                    {
                        Trace("already_running");
                        return;
                    }
                }
                catch (AbandonedMutexException) { }
                try
                {
                    if (DownloadedTracks.Find(track, wanted) != null)
                    {
                        Trace("existing_local");
                        return;
                    }
                    Trace("selecting_source");
                    repository.Sources.Use(args[8]);
                    Download();
                }
                finally { pending.ReleaseMutex(); }
            }
        }

        private static void DownloadSearch(OnlineMusicRepository repository, string[] args, int requestsPerMinute)
        {
            // folder, quality, template, skip failures, cleanup, source, site, type, keyword, pages, limit
            if (args.Length < 13 || args.Length > 15) throw new InvalidOperationException("全页下载参数不完整");
            var type = args[9];
            if (type != "track" && type != "album") throw new InvalidOperationException("全页下载支持单曲和专辑搜索结果");
            var query = ArgText(args, 10).Trim();
            if (query.Length == 0) throw new InvalidOperationException("搜索关键词为空");
            var knownPages = int.TryParse(args[11], out var hint) && hint > 0 ? hint : -1;
            var limit = PositiveInt(args[12], DefaultLimit);
            if (limit > 50) throw new InvalidOperationException("每页数量无效");
            repository.Sources.Use(args[7]);
            var platform = OnlinePlatform.FromId(args[8]);
            if (!repository.Sources.State.Descriptor.Supports(platform)) throw new InvalidOperationException("所选音源不支持该站点");
            if (type == "album" && !platform.SupportsCollections) throw new InvalidOperationException("该站点不支持专辑搜索");
            var session = new DownloadSession(repository, ArgText(args, 2), args[3], ArgText(args, 4),
                DownloadFlag(args, 5, true), DownloadFlag(args, 6, false), Emit, UserMessage, DownloadWorkers(args, 13),
                args.Length > 14 ? ArgText(args, 14) : null, requestsPerMinute);
            var seenPages = new HashSet<string>(StringComparer.Ordinal);
            var consecutiveFailures = 0;
            const int maxPages = 10000;
            for (var number = 1; number <= maxPages && !session.Stopped; number++)
            {
                var label = "第 " + number + " 页" + (knownPages > 0 ? " / 共 " + knownPages + " 页" : "（总页数未知）");
                session.Status("正在读取" + label);
                List<string> payloads;
                OnlinePage page;
                try
                {
                    if (type == "track")
                    {
                        var result = repository.Search(platform, query, number, limit);
                        page = result;
                        payloads = result.Tracks.Select(track => PayloadCodec.FromTrack(track, args[3])).ToList();
                    }
                    else
                    {
                        var result = OnlineCollectionSearch.Search(platform, OnlineSearchType.Albums, query, number, limit);
                        page = result;
                        payloads = result.Collections.Select(album => PayloadCodec.FromCollection(album, "album", args[3])).ToList();
                    }
                    if (page == null || page.Page != number) throw new InvalidOperationException("站点返回了错误的页码");
                }
                catch (Exception ex)
                {
                    session.PageFailed(number, ex);
                    if (++consecutiveFailures >= 3 && knownPages < 1)
                        session.Stop("总页数未知且连续 3 页读取失败，已停止继续翻页");
                    if (knownPages > 0 && number >= knownPages) break;
                    if (number == maxPages) session.Stop("已达到 10000 页处理上限");
                    continue;
                }
                consecutiveFailures = 0;
                session.PagesRead++;
                if (page.TotalPages.HasValue && page.TotalPages.Value > 0) knownPages = page.TotalPages.Value;
                if (payloads.Count == 0) break; // Public catalogs can advertise inaccessible extra pages.
                var fingerprint = string.Join("\n", payloads.Select(item => {
                    var parsed = PayloadCodec.Parse(item); return parsed.PlatformId + ":" + parsed.Kind + ":" + parsed.Id;
                }).OrderBy(id => id, StringComparer.Ordinal));
                if (!seenPages.Add(fingerprint)) { session.Stop("站点重复返回同一页，已停止继续翻页"); break; }
                var totalHint = page.TotalKnown ? page.Total : knownPages > 0 ? (int)Math.Min(int.MaxValue, (long)knownPages * limit) : maxPages * limit;
                session.Process(payloads, (number - 1) * limit, totalHint,
                    "第 " + number + " 页" + (knownPages > 0 ? " / 共 " + knownPages + " 页" : ""));
                if (!page.HasNext) break;
                if (number == maxPages) session.Stop("已达到 10000 页处理上限");
            }
            session.Finish();
        }

        private static string ArgText(string[] args, int index)
        {
            if (args.Length <= index) throw new InvalidOperationException("参数不完整");
            return PayloadCodec.DecodeText(args[index]);
        }

        private static int PositiveInt(string value, int fallback)
        {
            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
                ? parsed : fallback;
        }

        private static string PlatformLabel(string id)
        {
            switch ((id ?? string.Empty).ToLowerInvariant())
            {
                case "tx": case "qq": return "QQ音乐";
                case "kg": case "kugou": return "酷狗音乐";
                case "wy": case "netease": return "网易云音乐";
                case "kw": case "kuwo": return "酷我音乐";
                case "mg": case "migu": return "咪咕音乐";
                case "qs": case "qishui": return "汽水音乐";
                case "am": case "apple": case "applemusic": return "Apple Music";
                default: return id ?? string.Empty;
            }
        }

        private static string UserMessage(Exception error)
        {
            while (error is AggregateException aggregate && aggregate.InnerExceptions.Count == 1) error = aggregate.InnerExceptions[0];
            // Repository errors already contain a readable summary. Appending
            // their inner exception repeats it and can expose source URL tokens.
            var text = System.Text.RegularExpressions.Regex.Replace(error.Message ?? string.Empty, "https?://\\S+", "远程请求").Trim();
            return string.IsNullOrWhiteSpace(text) ? "未知错误" : text;
        }

        private static void Ok(string message) => Emit("OK", PayloadCodec.EncodeText(message));

        private static void Emit(params string[] fields)
        {
            Console.WriteLine(string.Join("\t", fields ?? Array.Empty<string>()));
            Console.Out.Flush();
        }

        private sealed class RepositoryScope : IDisposable
        {
            internal RepositoryScope(OnlineMusicRepository value) { Value = value; }
            internal OnlineMusicRepository Value { get; }
            public void Dispose() { Value.ResetRuntimeOnly(); }
        }
    }

    internal sealed class BridgePayload
    {
        internal string Kind, PlatformId, LxSourceId, PlatformLabel, Id, Title, Artist, Album;
        internal long DurationMs;
        internal string ArtworkUrl, Qualities, MusicInfoJson, PreferredQuality, CollectionKind;

        // The last field carries the collection kind on collection rows and the originating folder context on tracks.
        internal string TrackContext(string prefix) =>
            Kind == "track" && CollectionKind.StartsWith(prefix, StringComparison.Ordinal)
                ? CollectionKind.Substring(prefix.Length) : string.Empty;

        internal OnlineTrack ToTrack()
        {
            var platform = OnlinePlatform.FromId(PlatformId.Length == 0 ? LxSourceId : PlatformId);
            var qualities = (Qualities ?? string.Empty).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(OnlineQuality.FromId).Where(item => item != null).Distinct().ToList();
            return new OnlineTrack
            {
                Platform = platform,
                Id = Id,
                Title = Title,
                Artist = Artist,
                Album = Album,
                DurationMs = DurationMs,
                ArtworkUrl = ArtworkUrl,
                AvailableQualities = qualities,
                MusicInfoJson = string.IsNullOrWhiteSpace(MusicInfoJson) ? MinimalMusicInfo(platform) : MusicInfoJson
            };
        }

        private string MinimalMusicInfo(OnlinePlatform platform)
        {
            return new JObject
            {
                ["source"] = platform.LxSourceId, ["id"] = Id, ["songId"] = Id, ["songmid"] = Id,
                ["name"] = Title, ["title"] = Title, ["singer"] = Artist, ["artist"] = Artist,
                ["albumName"] = Album, ["interval"] = DurationMs <= 0 ? 0 : DurationMs / 1000
            }.ToString(Formatting.None);
        }

        internal OnlineCollection ToCollection()
        {
            OnlineCollectionKind kind;
            if (!Enum.TryParse(CollectionKind, true, out kind)) kind = OnlineCollectionKind.Playlist;
            return new OnlineCollection
            {
                Platform = OnlinePlatform.FromId(PlatformId.Length == 0 ? LxSourceId : PlatformId),
                Id = Id, Title = Title, Subtitle = Artist, ArtworkUrl = ArtworkUrl, Kind = kind
            };
        }
    }

    internal static class PayloadCodec
    {
        private const int FieldCount = 15;

        internal static string PlaylistContext(OnlineCollection collection) =>
            collection.Platform.Id + ":" + collection.Id + "\n" + collection.Title;

        internal static string FromTrack(OnlineTrack track, string preferredQuality, string context = "")
        {
            return EncodeFields(new[]
            {
                "1", "track", track.Platform.Id, track.Platform.LxSourceId, track.Platform.Label,
                track.Id ?? "", track.Title ?? "", track.Artist ?? "", track.Album ?? "",
                track.DurationMs.ToString(CultureInfo.InvariantCulture), track.ArtworkUrl ?? "",
                string.Join(",", track.AvailableQualities.Select(q => q.Id)), track.MusicInfoJson ?? "",
                preferredQuality ?? "320k", context
            });
        }

        internal static string FromCollection(OnlineCollection collection, string kind, string preferredQuality)
        {
            return EncodeFields(new[]
            {
                "1", kind, collection.Platform.Id, collection.Platform.LxSourceId, collection.Platform.Label,
                collection.Id ?? "", collection.Title ?? "", collection.Subtitle ?? "", "",
                "0", collection.ArtworkUrl ?? "", "", "", preferredQuality ?? "320k",
                collection.Kind.ToString()
            });
        }

        internal static BridgePayload Parse(string encoded)
        {
            var fields = DecodeFields(encoded);
            if (fields.Count != FieldCount || fields[0] != "1") throw new InvalidOperationException("在线项目数据格式不受支持");
            long.TryParse(fields[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out var duration);
            return new BridgePayload
            {
                Kind = fields[1], PlatformId = fields[2], LxSourceId = fields[3], PlatformLabel = fields[4],
                Id = fields[5], Title = fields[6], Artist = fields[7], Album = fields[8], DurationMs = duration,
                ArtworkUrl = fields[10], Qualities = fields[11], MusicInfoJson = fields[12],
                PreferredQuality = fields[13], CollectionKind = fields[14]
            };
        }

        internal static string EncodeText(string value) => Base64Url(Encoding.UTF8.GetBytes(value ?? string.Empty));
        internal static string DecodeText(string value) =>
            value == "-" ? string.Empty : Encoding.UTF8.GetString(FromBase64Url(value ?? string.Empty));

        private static string EncodeFields(IEnumerable<string> values)
        {
            using (var stream = new MemoryStream())
            {
                foreach (var value in values)
                {
                    var bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
                    var prefix = Encoding.ASCII.GetBytes(bytes.Length.ToString(CultureInfo.InvariantCulture) + ":");
                    stream.Write(prefix, 0, prefix.Length);
                    stream.Write(bytes, 0, bytes.Length);
                }
                return Base64Url(stream.ToArray());
            }
        }

        private static List<string> DecodeFields(string encoded)
        {
            var data = FromBase64Url(encoded);
            var fields = new List<string>();
            var offset = 0;
            while (offset < data.Length)
            {
                var colon = Array.IndexOf(data, (byte)':', offset);
                if (colon < 0) throw new InvalidOperationException("在线项目数据损坏");
                var countText = Encoding.ASCII.GetString(data, offset, colon - offset);
                if (!int.TryParse(countText, NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count < 0 || colon + 1 + count > data.Length)
                    throw new InvalidOperationException("在线项目数据损坏");
                offset = colon + 1;
                fields.Add(Encoding.UTF8.GetString(data, offset, count));
                offset += count;
            }
            return fields;
        }

        private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        private static byte[] FromBase64Url(string text)
        {
            var base64 = text.Replace('-', '+').Replace('_', '/');
            base64 = base64.PadRight((base64.Length + 3) / 4 * 4, '=');
            return Convert.FromBase64String(base64);
        }
    }
}
