using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace LxMusic.Bridge.Online
{
    // The issuer supplies one AES-CTR key with the authorized track. Its AAC and FLAC
    // renditions use a progressive, single-audio-track MP4 with per-sample CENC IVs.
    internal static class QishuiPlayback
    {
        private const int MaxMediaBytes = 192 * 1024 * 1024;

        internal static string Prepare(string id, OnlineQuality quality, string url, string playbackKey)
        {
            if (string.IsNullOrEmpty(id) || id.Length > 24 || id.Any(c => c < '0' || c > '9'))
                throw new InvalidDataException("汽水音乐曲目标识无效");
            if (playbackKey == null || playbackKey.Length != 32 || !playbackKey.All(Uri.IsHexDigit))
                throw new InvalidDataException("汽水音乐未返回有效的播放凭据，请检查音源授权或切换音质");
            url = OnlineHttp.ValidatePublicHttpUrl(url);
            string prefix;
            using (var sha = SHA256.Create())
            {
                var fingerprint = sha.ComputeHash(Encoding.UTF8.GetBytes(playbackKey.ToLowerInvariant()));
                prefix = id + "-" + quality.Id + "-" + BitConverter.ToString(fingerprint, 0, 12).Replace("-", "");
            }
            var directory = Directory.CreateDirectory(AppPaths.File("qishui-audio"));
            var stem = Path.Combine(directory.FullName, prefix);
            foreach (var ext in new[] { ".m4a", ".flac" })
                if (File.Exists(stem + ext)) return stem + ext;
            var response = OnlineHttp.Execute(url, headers: new Dictionary<string, string> { ["Accept"] = "*/*" },
                timeoutMs: 60000, maxBytes: MaxMediaBytes, useSystemProxy: true, binaryOnly: true);
            if (!response.Ok) throw new IOException("汽水音乐媒体读取失败（HTTP " + response.StatusCode + "）");
            var key = Enumerable.Range(0, 16).Select(i => Convert.ToByte(playbackKey.Substring(i * 2, 2), 16)).ToArray();
            var temporary = stem + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                string ext;
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    ext = Render(response.BodyBytes, key, file);
                var final = stem + ext;
                try { File.Move(temporary, final); }
                catch (IOException) when (File.Exists(final)) { /* Another bridge finished the same rendition. */ }
                Prune(directory, final);
                return final;
            }
            finally
            {
                Array.Clear(key, 0, key.Length);
                try { File.Delete(temporary); } catch (IOException) { }
            }
        }

        private static void Prune(DirectoryInfo directory, string current)
        {
            try
            {
                long size = 0;
                var now = DateTime.UtcNow;
                foreach (var item in directory.GetFiles().OrderByDescending(f => f.LastWriteTimeUtc))
                {
                    if (item.Extension == ".tmp") { if (now - item.LastWriteTimeUtc > TimeSpan.FromDays(1)) item.Delete(); continue; }
                    if (item.Extension != ".m4a" && item.Extension != ".flac") continue;
                    size += item.Length;
                    if (item.FullName != current && (size > 512L * 1024 * 1024 || now - item.LastWriteTimeUtc > TimeSpan.FromDays(7)))
                        item.Delete();
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static void Check(bool valid, string what)
        {
            if (!valid) throw new InvalidDataException("汽水音乐媒体格式不受支持（" + what + "）");
        }

        private static List<AppleMp4Box> Boxes(byte[] data, int start, int end)
        {
            var result = new List<AppleMp4Box>();
            while (start < end)
            {
                Check(result.Count < 4096, "MP4 子盒数量");
                var box = AppleMp4.ReadBox(data, start, end);
                result.Add(box);
                start = box.EndInt;
            }
            Check(start == end, "MP4 边界");
            return result;
        }

        private static AppleMp4Box One(IEnumerable<AppleMp4Box> boxes, string type)
        {
            var matches = boxes.Where(b => b.Type == type).Take(2).ToArray();
            Check(matches.Length == 1, type);
            return matches[0];
        }

        private static int Word(byte[] data, AppleMp4Box box, int offset) =>
            checked((int)AppleMp4.U32(data, box.Body + offset, box.EndInt));

        private static string Type(byte[] data, AppleMp4Box box, int offset) =>
            AppleMp4.ReadType(data, box, box.Body + offset);

        private static void SetType(byte[] data, AppleMp4Box box, string type) =>
            Encoding.ASCII.GetBytes(type).CopyTo(data, box.Start + 4);

        private static void TableLength(AppleMp4Box box, int header, int rows, int width)
        {
            Check(rows > 0 && rows <= 2000000 && box.End - box.Body == header + (long)rows * width, box.Type);
        }

        internal static string Render(byte[] data, byte[] key, Stream output)
        {
            Check(data != null && data.Length <= MaxMediaBytes && key != null && key.Length == 16, "文件或凭据");
            var roots = Boxes(data, 0, data.Length);
            var mdat = One(roots, "mdat");
            var table = One(roots, "moov");
            foreach (var name in new[] { "trak", "mdia", "minf", "stbl" })
                table = One(Boxes(data, table.Body, table.EndInt), name);
            var boxes = Boxes(data, table.Body, table.EndInt);
            foreach (var group in boxes.Where(b => b.Type == "sgpd" || b.Type == "sbgp"))
                Check(Type(data, group, 4) != "seig", "分组播放凭据");
            var stsd = One(boxes, "stsd");
            Check(Word(data, stsd, 4) == 1, "音轨描述");
            var entry = One(Boxes(data, stsd.Body + 8, stsd.EndInt), "enca");
            Check(AppleMp4.U16(data, entry.Body + 8, entry.EndInt) == 0, "音轨版本");
            var sampleEntry = Boxes(data, entry.Body + 28, entry.EndInt);
            var sinf = One(sampleEntry, "sinf");
            var protection = Boxes(data, sinf.Body, sinf.EndInt);
            var codec = Type(data, One(protection, "frma"), 0);
            Check(codec == "mp4a" || codec == "fLaC", "音频编码");
            Check(Type(data, One(protection, "schm"), 4) == "cenc", "加密方案");
            var schi = One(protection, "schi");
            var tenc = One(Boxes(data, schi.Body, schi.EndInt), "tenc");
            AppleMp4.RequireBytes(data, tenc.Body, 24, tenc.EndInt);
            Check(data[tenc.Body] <= 1 && data[tenc.Body + 5] == 0 && data[tenc.Body + 6] == 1, "tenc");
            var ivSize = data[tenc.Body + 7];
            Check(ivSize == 8 || ivSize == 16, "IV 长度");

            var flac = codec == "fLaC";
            if (flac)
            {
                var dfla = One(sampleEntry, "dfLa");
                var metadata = dfla.Body + 4;
                AppleMp4.RequireBytes(data, metadata, 38, dfla.EndInt);
                Check((data[metadata] & 127) == 0 && data[metadata+1] == 0 && data[metadata+2] == 0 && data[metadata+3] == 34, "FLAC STREAMINFO");
                output.Write(new byte[] { 0x66, 0x4C, 0x61, 0x43 }, 0, 4);
                // Only STREAMINFO is required. MP4 sample-entry metadata may omit the native last-block marker.
                output.WriteByte(0x80);
                output.Write(data, metadata + 1, 37);
            }
            ReadSamples(data, boxes, mdat, key, ivSize, flac ? output : null);
            if (flac) return ".flac";
            // Preserve offsets, timing, seek tables, and all original AAC codec configuration.
            SetType(data, entry, codec);
            SetType(data, sinf, "free");
            foreach (var box in boxes.Where(b => b.Type == "senc" || b.Type == "saio" || b.Type == "saiz"))
                SetType(data, box, "free");
            output.Write(data, 0, data.Length);
            return ".m4a";
        }

        private static void ReadSamples(byte[] data, List<AppleMp4Box> boxes, AppleMp4Box mdat, byte[] key, int ivSize, Stream flac)
        {
            var sizes = One(boxes, "stsz");
            var fixedSize = Word(data, sizes, 4);
            var count = Word(data, sizes, 8);
            TableLength(sizes, 12, count, fixedSize == 0 ? 4 : 0);
            Check(boxes.Count(b => b.Type == "stco" || b.Type == "co64") == 1, "块偏移表");
            var offsets = boxes.First(b => b.Type == "stco" || b.Type == "co64");
            var chunks = Word(data, offsets, 4);
            var wide = offsets.Type == "co64";
            TableLength(offsets, 8, chunks, wide ? 8 : 4);
            var layout = One(boxes, "stsc");
            var runs = Word(data, layout, 4);
            TableLength(layout, 8, runs, 12);
            var senc = One(boxes, "senc");
            var flags = Word(data, senc, 0);
            Check((flags == 0 || flags == 2) && Word(data, senc, 4) == count, "senc");
            var ivAt = senc.Body + 8;
            var lastEnd = mdat.Body;
            var sample = 0;
            using (var ctr = new CounterMode(key))
            {
                for (var run = 0; run < runs; run++)
                {
                    var row = 8 + run * 12;
                    var first = Word(data, layout, row);
                    var end = run + 1 < runs ? Word(data, layout, row + 12) : chunks + 1;
                    var perChunk = Word(data, layout, row + 4);
                    Check(first >= 1 && (run != 0 || first == 1) && first < end && end <= chunks + 1 && perChunk > 0 &&
                        Word(data, layout, row + 8) == 1 && (long)(end-first) * perChunk <= count - sample, "stsc");
                    for (var chunk = first - 1; chunk < end - 1; chunk++)
                    {
                        var at = wide ? checked((int)AppleMp4.U64(data, offsets.Body + 8 + chunk * 8, offsets.EndInt)) : Word(data, offsets, 8 + chunk * 4);
                        Check(at >= lastEnd && at <= mdat.End, "mdat 偏移");
                        for (var i = 0; i < perChunk; i++, sample++)
                        {
                            var size = fixedSize == 0 ? Word(data, sizes, 12 + sample * 4) : fixedSize;
                            Check(size > 0 && size <= mdat.End - at, "音频样本大小");
                            AppleMp4.RequireBytes(data, ivAt, ivSize, senc.EndInt);
                            ctr.Reset(data, ivAt, ivSize);
                            ivAt += ivSize;
                            if (flags == 0) ctr.Apply(data, at, size);
                            else ReadSubsamples(data, at, size, senc, ref ivAt, ctr);
                            if (flac != null)
                            {
                                Check(size >= 2 && data[at] == 255 && (data[at+1] & 254) == 248, "FLAC 帧");
                                flac.Write(data, at, size);
                            }
                            at += size;
                        }
                        lastEnd = at;
                    }
                }
            }
            Check(sample == count && ivAt == senc.End, "样本数量");
        }

        private static void ReadSubsamples(byte[] data, int at, int size, AppleMp4Box senc, ref int position, CounterMode ctr)
        {
            var end = at + size;
            var parts = AppleMp4.U16(data, position, senc.EndInt);
            position += 2;
            // An empty sub-sample list means the entire sample is protected.
            if (parts == 0) { ctr.Apply(data, at, size); return; }
            for (var i = 0; i < parts; i++)
            {
                var clear = (int)AppleMp4.U16(data, position, senc.EndInt);
                var encrypted = checked((int)AppleMp4.U32(data, position + 2, senc.EndInt));
                position += 6;
                Check(clear <= end - at && encrypted <= end - at - clear, "子样本边界");
                at += clear;
                ctr.Apply(data, at, encrypted);
                at += encrypted;
            }
            Check(at == end, "子样本长度");
        }

        private sealed class CounterMode : IDisposable
        {
            private readonly Aes aes = Aes.Create();
            private readonly ICryptoTransform encrypt;
            private readonly byte[] counter = new byte[16], input = new byte[4096], mask = new byte[4096];
            private int used, available;

            internal CounterMode(byte[] key)
            {
                aes.Mode = CipherMode.ECB;
                aes.Padding = PaddingMode.None;
                aes.Key = key;
                encrypt = aes.CreateEncryptor();
            }

            internal void Reset(byte[] data, int offset, int size)
            {
                Array.Clear(counter, 0, counter.Length);
                Buffer.BlockCopy(data, offset, counter, 0, size);
                used = available = 0;
            }

            internal void Apply(byte[] data, int offset, int size)
            {
                while (size > 0)
                {
                    if (used == available)
                    {
                        available = (Math.Min(size, input.Length) + 15) / 16 * 16;
                        for (var i = 0; i < available; i += 16)
                        {
                            Buffer.BlockCopy(counter, 0, input, i, 16);
                            for (var j = counter.Length - 1; j >= 0; j--)
                                if (unchecked(++counter[j]) != 0) break;
                        }
                        encrypt.TransformBlock(input, 0, available, mask, 0);
                        used = 0;
                    }
                    var length = Math.Min(size, available - used);
                    for (var i = 0; i < length; i++) data[offset + i] ^= mask[used + i];
                    used += length;
                    offset += length;
                    size -= length;
                }
            }

            public void Dispose() { encrypt.Dispose(); aes.Dispose(); Array.Clear(mask, 0, mask.Length); }
        }
    }
}
