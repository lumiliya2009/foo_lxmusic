using System;
using System.Globalization;
using System.IO;
using System.Linq;

namespace LxMusic.Bridge.Online
{
    internal static class DownloadedTracks
    {
        private static string TrackDirectory(string platform, string id) =>
            Path.Combine(AppPaths.File("downloaded-tracks"), TextUtil.Md5Hex(platform + "\n" + id));

        internal static void Remember(string platform, string id, OnlineQuality quality, string path)
        {
            if (string.IsNullOrWhiteSpace(id) || quality == null) return;
            try
            {
                var file = new FileInfo(path);
                var name = quality.Id + "-" + TextUtil.Md5Hex(file.FullName.ToUpperInvariant()) + ".ref";
                var record = string.Join("\n", file.Length.ToString(CultureInfo.InvariantCulture),
                    file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture), file.FullName);
                ProtectedFile.WriteAllText(Path.Combine(TrackDirectory(platform, id), name), record);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        internal static ResolvedOnlineMedia Find(OnlineTrack track, OnlineQuality wanted)
        {
            if (string.IsNullOrWhiteSpace(track.Id)) return null;
            string[] records;
            try { records = Directory.GetFiles(TrackDirectory(track.Platform.Id, track.Id), "*.ref"); }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }

            var candidates = records.Select(path => new
            {
                Path = path,
                Quality = OnlineQuality.FromId(Path.GetFileName(path).Split('-')[0])
            }).Where(item => item.Quality != null &&
                (track.Platform != OnlinePlatform.Apple || item.Quality == wanted))
                .OrderByDescending(item => item.Quality == wanted)
                .ThenByDescending(item => OnlineQuality.RankOf(item.Quality));

            foreach (var candidate in candidates)
            {
                var fields = ProtectedFile.ReadAllText(candidate.Path)?.Split(new[] { '\n' }, 3);
                if (fields == null || fields.Length != 3 ||
                    !long.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var length) ||
                    !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var modified) ||
                    length <= 0) continue;
                try
                {
                    var file = new FileInfo(fields[2]);
                    if (file.Exists && file.Length == length && file.LastWriteTimeUtc.Ticks == modified)
                        return new ResolvedOnlineMedia { Url = file.FullName, Quality = candidate.Quality };
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (ArgumentException) { }
                catch (NotSupportedException) { }
            }
            return null;
        }
    }
}
