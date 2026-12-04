using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace LxMusic.Bridge.Online
{
    internal sealed class DownloadSession
    {
        private readonly OnlineMusicRepository repository;
        private readonly string output, template, subdirectoryTemplate;
        private readonly OnlineQuality quality;
        private readonly bool skipFailures, cleanup, traceAutomatic;
        private readonly int workers;
        private readonly object sync = new object();
        private readonly CancellationTokenSource failureCancellation = new CancellationTokenSource();
        private readonly Action<string[]> emit;
        private readonly Func<Exception, string> message;
        private readonly HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, Lazy<string>> albumArtists = new ConcurrentDictionary<string, Lazy<string>>();
        private readonly Dictionary<(string Name, string Group), string> directories = new Dictionary<(string, string), string>();
        private readonly Dictionary<string, (string Platform, string Id, OnlineQuality Quality)> completed =
            new Dictionary<string, (string, string, OnlineQuality)>(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> errors = new List<string>(), warnings = new List<string>();
        private readonly List<OnlineAlbumDownload> albums = new List<OnlineAlbumDownload>();
        private int ok, failedTracks, failedItems, failedPages, covers, cancelled, rankingItems;
        private volatile bool stopped;
        internal bool Stopped { get => stopped; private set => stopped = value; }
        internal int PagesRead { get; set; }

        internal DownloadSession(OnlineMusicRepository repository, string output, string quality, string template,
            bool skipFailures, bool cleanup, Action<string[]> emit, Func<Exception, string> message, int workers = 1,
            string subdirectoryTemplate = null, int requestsPerMinute = 0, bool traceAutomatic = false)
        {
            this.repository = repository;
            this.output = Path.GetFullPath(output);
            this.quality = OnlineQuality.FromId(quality) ?? OnlineQuality.High;
            this.template = template;
            this.subdirectoryTemplate = subdirectoryTemplate != null && string.IsNullOrWhiteSpace(subdirectoryTemplate)
                ? DownloadFileNaming.DefaultSubdirectory : subdirectoryTemplate;
            if (template != null) DownloadFileNaming.ValidateTemplate(template);
            DownloadFileNaming.Subdirectory(this.subdirectoryTemplate, "示例艺术家", "示例专辑", "示例平台");
            this.skipFailures = skipFailures; this.cleanup = cleanup; this.emit = emit; this.message = message;
            this.traceAutomatic = traceAutomatic;
            if (workers < 1 || workers > 16) throw new InvalidOperationException("同时下载任务数必须为 1～16");
            this.workers = workers;
            OnlineHttp.SetBatchRequestLimit(requestsPerMinute, failureCancellation.Token);
        }

        internal void Status(string text) => emit(new[] { "STATUS", PayloadCodec.EncodeText(text) });
        internal void Stop(string reason) { Stopped = true; errors.Add(reason); }
        internal void PageFailed(int page, Exception ex)
        {
            failedPages++;
            errors.Add("第 " + page + " 页：" + message(ex));
            if (!skipFailures) Stopped = true;
        }

        private sealed class Job
        {
            internal OnlineTrack Track;
            internal string Directory;
            internal string AlbumContext;
            internal OnlineAlbumDownload Album;
            internal int AlbumIndex;
            internal int Number;
        }

        internal void Process(List<string> payloads, int offset = 0, int totalHint = 0, string pageLabel = "")
        {
            var jobs = new List<Job>();
            var pageAlbums = new List<OnlineAlbumDownload>();
            foreach (var encoded in payloads)
            {
                BridgePayload payload = null;
                try
                {
                    payload = PayloadCodec.Parse(encoded);
                    var playlist = subdirectoryTemplate == null ? "" : payload.TrackContext("playlist:");
                    if (!seen.Add(payload.Kind + ":" + payload.PlatformId + ":" + payload.Id + "\n" + playlist)) continue;
                    if (payload.Kind == "track") jobs.Add(new Job
                    {
                        Track = payload.ToTrack(),
                        Directory = playlist.Length == 0 ? null : PlaylistDirectory(playlist),
                        AlbumContext = payload.TrackContext("album:")
                    });
                    else if (payload.Kind == "album")
                    {
                        Status("正在读取整张专辑：" + payload.Title);
                        var collection = payload.ToCollection();
                        var album = OnlineAlbumDownload.Prepare(collection, output, OnlineCollectionSearch.AlbumTracks,
                            subdirectoryTemplate == null ? null : AlbumDirectory(collection.Platform,
                                ResolveAlbumArtist(collection.Platform, collection.Id, collection.Title, collection.Subtitle), collection.Title));
                        albums.Add(album); pageAlbums.Add(album);
                        for (var i = 0; i < album.Tracks.Count; i++)
                            jobs.Add(new Job { Track = album.Tracks[i], Directory = album.DirectoryPath, Album = album, AlbumIndex = i });
                    }
                    else if (payload.Kind == "playlist" && payload.CollectionKind == "Ranking")
                    {
                        Status("正在读取整个榜单：" + payload.Title);
                        var ranking = payload.ToCollection();
                        var tracks = RankingTracks(ranking);
                        if (tracks.Count == 0) throw new InvalidOperationException("榜单没有返回歌曲");
                        rankingItems++;
                        var context = subdirectoryTemplate == null ? "" : PayloadCodec.PlaylistContext(ranking);
                        var directory = context.Length == 0 ? output : PlaylistDirectory(context);
                        foreach (var track in tracks)
                        {
                            if (!seen.Add("track:" + track.Platform.Id + ":" + track.Id + "\n" + context)) continue;
                            jobs.Add(new Job { Track = track, Directory = directory });
                        }
                    }
                    else throw new InvalidOperationException("仅支持下载歌曲、专辑和榜单");
                }
                catch (Exception ex)
                {
                    failedItems++;
                    errors.Add((payload?.Title ?? "下载项目") + "：" + message(ex));
                    if (!skipFailures) { Stopped = true; return; }
                }
            }
            foreach (var album in pageAlbums)
            {
                Status("正在保存专辑封面：" + album.Album.Title);
                try { album.SaveArtwork(); covers++; }
                catch (Exception ex) { warnings.Add("封面未保存：" + album.Album.Title + "：" + message(ex)); }
            }
            var looseTotal = Math.Max(totalHint, offset + jobs.Count(job => job.Album == null));
            var looseNumber = offset;
            foreach (var job in jobs) if (job.Album == null) job.Number = ++looseNumber;
            var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var processed = 0;
            Parallel.For(0, jobs.Count, new ParallelOptions { MaxDegreeOfParallelism = workers }, (index, loop) =>
            {
                if (Stopped) { loop.Stop(); return; }
                var job = jobs[index]; var track = job.Track;
                var label = (pageLabel.Length == 0 ? "" : pageLabel + " · ") + track;
                var stage = "destination";
                try
                {
                    failureCancellation.Token.ThrowIfCancellationRequested();
                    var directory = job.Directory ?? TrackDirectory(track, job.AlbumContext);
                    failureCancellation.Token.ThrowIfCancellationRequested();
                    stage = "resolve";
                    TraceAutomatic(stage);
                    var media = repository.Resolve(track, quality);
                    failureCancellation.Token.ThrowIfCancellationRequested();
                    stage = "filename";
                    var name = job.Album == null ? OnlineDownloader.BuildFileName(track, media, template, job.Number, looseTotal)
                        : job.Album.TrackFileName(job.AlbumIndex, media, template);
                    string fileName;
                    lock (sync)
                    {
                        var path = Path.Combine(directory, name);
                        for (var suffix = 2; reserved.Contains(path) || File.Exists(path) || Directory.Exists(path); suffix++)
                            path = Path.Combine(directory, Path.GetFileNameWithoutExtension(name) + " (" + suffix + ")" + Path.GetExtension(name));
                        reserved.Add(path);
                        fileName = Path.GetFileName(path);
                    }
                    var lastReport = DateTime.MinValue;
                    Status("正在下载 " + (index + 1) + "/" + jobs.Count + "：" + label);
                    stage = "transfer";
                    TraceAutomatic(stage);
                    var saved = OnlineDownloader.Download(media.Url, directory, fileName, (received, total) =>
                    {
                        var now = DateTime.UtcNow;
                        if ((now - lastReport).TotalMilliseconds < 100 && (total <= 0 || received < total)) return;
                        lastReport = now;
                        emit(new[] { "TRANSFER", Number(Volatile.Read(ref processed) + 1), Number(jobs.Count), Number(received), Number(Math.Max(0, total)), PayloadCodec.EncodeText(label) });
                    }, failureCancellation.Token, track, error =>
                    {
                        lock (sync) warnings.Add("标签未写入：" + track + "：" + message(error));
                    });
                    DownloadedTracks.Remember(track.Platform.Id, track.Id, media.Quality, saved);
                    TraceAutomatic("file_saved");
                    lock (sync)
                    {
                        if (cleanup) completed.Add(saved, (track.Platform.Id, track.Id, media.Quality));
                        ok++;
                    }
                }
                catch (Exception ex)
                {
                    TraceAutomatic(stage + "_failed", ex);
                    lock (sync)
                    {
                        if (failureCancellation.IsCancellationRequested) cancelled++;
                        else { failedTracks++; errors.Add(label + "：" + message(ex)); }
                        if (!skipFailures) Stopped = true;
                    }
                    if (!skipFailures) { failureCancellation.Cancel(); loop.Stop(); }
                }
                emit(new[] { "PROGRESS", Number(Interlocked.Increment(ref processed)), Number(jobs.Count), PayloadCodec.EncodeText(label) });
            });
        }

        internal void Finish()
        {
            var removed = 0;
            if (cleanup && completed.Count > 0)
            {
                Status("下载结束，正在按文件内容查重…");
                foreach (var folder in completed.Keys.GroupBy(
                    path => subdirectoryTemplate == null ? output : Path.GetDirectoryName(path), StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        removed += DownloadDuplicateCleaner.Clean(folder.Key, folder, Status, warnings.Add,
                            (discarded, retained) =>
                            {
                                var item = completed[discarded];
                                DownloadedTracks.Remember(item.Platform, item.Id, item.Quality, retained);
                            }, recursive: subdirectoryTemplate == null);
                    }
                    catch (Exception ex) { warnings.Add("查重未完成，文件已保留：" + message(ex)); }
                }
            }
            var summary = (Stopped ? "已停止下载" : "下载完成") + "：成功 " + ok + " 首，歌曲失败 " + failedTracks + " 首";
            if (cancelled > 0) summary += "；中止 " + cancelled + " 个进行中的任务";
            if (failedItems > 0) summary += "；有 " + failedItems + " 个下载项目未能读取";
            if (PagesRead > 0 || failedPages > 0) summary += "\r\n搜索页面：已读取 " + PagesRead + " 页，失败 " + failedPages + " 页";
            if (cleanup) summary += "\r\n查重：删除 " + removed + " 个重复文件，保留 " + (ok - removed) + " 个新文件";
            if (albums.Count > 0) summary += "\r\n专辑封面：已保存 " + covers + " 张";
            if (rankingItems > 0) summary += "\r\n榜单：已读取 " + rankingItems + " 个";
            summary += "\r\n保存到：" + output;
            foreach (var album in albums.Take(10)) summary += "\r\n" + album.DirectoryPath;
            if (errors.Count > 0) summary += "\r\n\r\n" + string.Join("\r\n", errors.Take(10));
            if (warnings.Count > 0) summary += "\r\n\r\n" + string.Join("\r\n", warnings.Take(10));
            emit(new[] { "DONE", Number(ok), Number(failedTracks), PayloadCodec.EncodeText(summary) });
        }

        private void TraceAutomatic(string stage, Exception error = null)
        {
            if (!traceAutomatic) return;
            var status = 0;
            if (error?.GetBaseException() is WebException network && network.Response is HttpWebResponse response)
                status = (int)response.StatusCode;
            emit(new[] { "AUTO_TRACE", stage, error?.GetType().Name ?? "", Number(status) });
        }

        private string PlaylistDirectory(string context)
        {
            var parts = context.Split(new[] { '\n' }, 2);
            if (parts.Length != 2) throw new InvalidOperationException("歌单来源信息无效");
            return GroupDirectory(DownloadFileNaming.SafeComponent(parts[1]), "playlist:" + parts[0]);
        }

        private string TrackDirectory(OnlineTrack track, string context)
        {
            if (subdirectoryTemplate == null) return output;
            var collection = (context ?? "").Split(new[] { '\n' }, 3);
            var albumTitle = collection.Length == 3 ? collection[2] : track.Album;
            if (string.IsNullOrWhiteSpace(albumTitle))
                return GroupDirectory(DownloadFileNaming.SafeComponent(
                    string.IsNullOrWhiteSpace(track.Artist) ? "未知艺术家" : track.Artist), "catalog");
            var albumArtist = collection.Length == 3 ? PayloadCodec.DecodeText(collection[1]) : "";
            if (subdirectoryTemplate.Contains("{艺术家}") && string.IsNullOrWhiteSpace(albumArtist))
            {
                if (collection.Length == 3)
                    albumArtist = ResolveAlbumArtist(track.Platform, PayloadCodec.DecodeText(collection[0]), albumTitle, "");
                else
                {
                    var info = OnlineMusicRepository.SafeParse(track.MusicInfoJson);
                    var album = info["album"] as JObject ?? info["al"] as JObject;
                    var id = OnlineMusicRepository.AccountText(info, "albumMid", "albummid", "albumId", "albumid", "album_id");
                    if (id.Length == 0 && album != null) id = OnlineMusicRepository.AccountText(album, "mid", "id");
                    albumArtist = ResolveAlbumArtist(track.Platform, id, albumTitle, OnlineCollectionSearch.AlbumArtistFromInfo(info));
                }
            }
            return AlbumDirectory(track.Platform, albumArtist, albumTitle);
        }

        private string AlbumDirectory(OnlinePlatform platform, string artist, string title)
        {
            var relative = DownloadFileNaming.Subdirectory(subdirectoryTemplate,
                string.IsNullOrWhiteSpace(artist) ? "未知专辑艺术家" : artist, title, platform.Label);
            var parts = relative.Split(new[] { Path.DirectorySeparatorChar }, 2);
            var root = GroupDirectory(parts[0], "catalog");
            return parts.Length == 1 ? root : Path.Combine(root, parts[1]);
        }

        private string GroupDirectory(string name, string group)
        {
            lock (sync)
            {
                if (directories.TryGetValue((name, group), out var directory)) return directory;
                for (var suffix = 1; ; suffix++)
                {
                    directory = Path.Combine(output, suffix == 1 ? name : name + " (" + suffix + ")");
                    var id = TextUtil.Md5Hex(directory.ToUpperInvariant());
                    var record = Path.Combine(AppPaths.File("download-folders"), id);
                    using (var mutex = new Mutex(false, "Local\\FooLxMusicDownloadFolder-" + id))
                    {
                        try { if (!mutex.WaitOne(TimeSpan.FromSeconds(5))) throw new IOException("下载目录正忙"); }
                        catch (AbandonedMutexException) { }
                        try
                        {
                            if (File.Exists(directory)) continue;
                            var owner = ProtectedFile.ReadAllText(record);
                            if (owner != group && (File.Exists(record) || (group != "catalog" && Directory.Exists(directory)))) continue;
                            Directory.CreateDirectory(directory);
                            if (owner != group) ProtectedFile.WriteAllText(record, group);
                            directories.Add((name, group), directory);
                            return directory;
                        }
                        finally { mutex.ReleaseMutex(); }
                    }
                }
            }
        }

        private string ResolveAlbumArtist(OnlinePlatform platform, string id, string title, string artist)
        {
            if (!string.IsNullOrWhiteSpace(artist) || !subdirectoryTemplate.Contains("{艺术家}") ||
                !platform.SupportsAlbums || string.IsNullOrWhiteSpace(id) || id == "0") return artist;
            return albumArtists.GetOrAdd(platform.Id + ":" + id, _ => new Lazy<string>(() =>
            {
                try { return OnlineCollectionSearch.LookupAlbumArtist(platform, id, title); }
                catch { return string.Empty; }
            })).Value;
        }

        private List<OnlineTrack> RankingTracks(OnlineCollection ranking)
        {
            var tracks = new List<OnlineTrack>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            const int maxPages = 100;
            for (var page = 1; page <= maxPages; page++)
            {
                var result = OnlineCatalogBrowser.RankingTracks(ranking, page);
                foreach (var track in result.Tracks)
                    if (track != null && !string.IsNullOrWhiteSpace(track.Id) && ids.Add(track.Id))
                        tracks.Add(track);
                if (!result.HasNext || result.Tracks.Count == 0) break;
            }
            return tracks;
        }

        private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
    }
}
