using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using LxMusic.Bridge.Online;

internal static class QishuiPlaybackRegression
{
    // Published AES-CTR test vector (NIST SP 800-38A, F.5.1). No service credentials or music.
    private static byte[] Hex(string hex) => Enumerable.Range(0, hex.Length / 2)
        .Select(i => Convert.ToByte(hex.Substring(i * 2, 2), 16)).ToArray();
    private static byte[] Word(int value) => new[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value };
    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);
    private static byte[] Box(string type, params byte[][] parts) => AppleMp4.MakeBox(type, parts);
    private static byte[] Full(string type, params byte[][] parts) => AppleMp4.FullBox(type, parts);

    internal static int Run()
    {
        int checks = 0;
        void Check(bool ok, string reason) { if (!ok) throw new Exception("Qishui: " + reason); checks++; }
        var key = Hex("2b7e151628aed2a6abf7158809cf4f3c");
        var iv = Hex("f0f1f2f3f4f5f6f7f8f9fafbfcfdfeff");
        var encrypted = Hex("874d6191b620e3261bef6864990db6ce9806f66b7970fdff8617187bb9fffdff");
        var plain = Hex("6bc1bee22e409f96e93d7e117393172aae2d8a571e03ac9c9eb76fac45af8e51");
        byte[] Fixture(bool subsamples, bool badOffset, bool badCount, string scheme)
        {
            // Place mdat first to exercise non-faststart files. Subsample keystream must
            // continue across a clear gap even when the first encrypted region is unaligned.
            var sample = subsamples ? encrypted.Take(7).Concat(new byte[] { 42 }).Concat(encrypted.Skip(7)).ToArray() : encrypted;
            var mdat = Box("mdat", sample);
            var senc = subsamples ? Box("senc", Word(2), Word(1), iv, Hex("0002000000000007000100000019"))
                : Full("senc", Word(badCount ? 2 : 1), iv);
            var sinf = Box("sinf", Box("frma", Ascii("mp4a")), Full("schm", Ascii(scheme), Word(65536)),
                Box("schi", Full("tenc", new byte[] { 0, 0, 1, 16 }, new byte[16])));
            var table = Box("stbl", Full("stsd", Word(1), Box("enca", new byte[28], sinf)),
                Full("stsz", Word(sample.Length), Word(1)), Full("stsc", Word(1), Word(1), Word(1), Word(1)),
                Full("co64", Word(1), Word(0), Word(badOffset ? 0 : 8)), senc);
            return mdat.Concat(Box("moov", Box("trak", Box("mdia", Box("minf", table))))).ToArray();
        }
        foreach (var subsamples in new[] { false, true })
        {
            var data = Fixture(subsamples, false, false, "cenc");
            using (var result = new MemoryStream())
            {
                Check(QishuiPlayback.Render(data, key, result) == ".m4a", "AAC extension");
                var expected = subsamples ? plain.Take(7).Concat(new byte[] { 42 }).Concat(plain.Skip(7)).ToArray() : plain;
                var bytes = result.ToArray();
                Check(bytes.Skip(8).Take(expected.Length).SequenceEqual(expected), "known-answer sample");
                Check(bytes.Length == data.Length && Encoding.ASCII.GetString(bytes).Contains("mp4a"), "stable sample offsets/configuration");
            }
        }
        foreach (var data in new[] { Fixture(false,true,false,"cenc"), Fixture(false,false,true,"cenc"), Fixture(false,false,false,"cbcs") })
        {
            bool rejected = false;
            try { QishuiPlayback.Render(data, key, Stream.Null); } catch (InvalidDataException) { rejected = true; }
            Check(rejected, "invalid sample metadata accepted");
        }
        var issuer = new StoredOnlineSource { Script = "const API_URL = 'https://c.wwwweb.top';\nconst API_KEY = 'fixture';" };
        var state = new OnlineSourceState { Name = "ikun", Descriptor = new LxSourceDescriptor() };
        KunyinMediaBackend.IncludeQishui(state, issuer);
        Check(state.Descriptor.QualitiesFor(OnlinePlatform.Qishui).SequenceEqual(new[] { "128k", "320k", "flac" }), "existing source did not gain supported qualities");
        state.Descriptor.Sources["qs"] = new List<string> { "320k" };
        KunyinMediaBackend.IncludeQishui(state, issuer);
        Check(state.Descriptor.Sources["qs"].Count == 1, "explicit source capabilities overwritten");
        state.Descriptor = new LxSourceDescriptor();
        issuer.Script = issuer.Script.Replace("c.wwwweb.top", "example.org");
        KunyinMediaBackend.IncludeQishui(state, issuer);
        Check(!state.Descriptor.Supports(OnlinePlatform.Qishui), "unrelated endpoint gained Qishui");
        return checks;
    }
}
