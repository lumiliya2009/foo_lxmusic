using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using LxMusic.Bridge;
using LxMusic.Bridge.Online;
using Newtonsoft.Json.Linq;

static class NeteasePlaylistRegression
{
    private const string SetCookieHeader =
        "MUSIC_U=0011aabb; Max-Age=15552000; Expires=Fri, 05-Jun-2027 07:00:00 GMT; Path=/; HTTPOnly, " +
        "__csrf=csrf456; Max-Age=1296010; Expires=Sun, 20-Dec-2026 07:00:00 GMT; Path=/, " +
        "NMTID=00OabC; Max-Age=315360000; Path=/; Domain=.music.163.com; Secure; SameSite=None, " +
        "MUSIC_A_T=1700000000000; Max-Age=2147483647; Path=/";

    internal static int Run(string root, bool live = false)
    {
        var checks = 0;
        Action<bool, string> check = (ok, message) => { checks++; if (!ok) throw new Exception(message); };
        Action<Action, string> rejects = (action, message) =>
        {
            var rejected = false;
            try { action(); } catch (InvalidOperationException) { rejected = true; }
            check(rejected, message);
        };
        var directory = Path.Combine(root, "netease");
        AppPaths.Initialize(directory);

        CheckInputParsing(check);
        CheckWeapi(check);
        CheckLoginCookies(check);
        CheckPublicPlaylists(check, rejects);

        // ---- account login, persistence and account playlists
        var store = new OnlineAccountStore();
        var repository = new OnlineMusicRepository(new OnlineSourceStore(), store);
        var service = new OnlinePlaylistService(repository);
        var accountPath = Path.Combine(directory, "online-accounts.json");
        Func<string, JObject> profile = cookie => new JObject
        {
            ["code"] = 200, ["profile"] = new JObject { ["userId"] = 361038766, ["nickname"] = "测试 &amp; 账号" }
        };
        rejects(() => NeteaseAccountApi.Playlists(null), "account playlists accepted logged-out state");
        rejects(() => service.AccountPlaylists(OnlinePlatform.Netease), "Netease account playlists did not require login");

        var pending = new NeteaseLoginState { Code = 802 };
        rejects(() => NeteaseAccountApi.SaveLogin(pending, store, profile), "unconfirmed scan was saved");
        rejects(() => NeteaseAccountApi.SaveLogin(new NeteaseLoginState { Code = 803, SetCookies = { "__csrf=only" } }, store, profile),
            "login without MUSIC_U was saved");
        check(store.Account(OnlinePlatform.Netease) == null && !File.Exists(accountPath), "failed login created an account");

        var confirmed = new NeteaseLoginState { Code = 803, SetCookies = { SetCookieHeader } };
        var summary = NeteaseAccountApi.SaveLogin(confirmed, store, profile);
        check(summary.UserId == "361038766" && summary.DisplayName == "测试 & 账号" && summary.Platform == OnlinePlatform.Netease,
            "login summary lost the account identity");
        var account = store.Account(OnlinePlatform.Netease);
        check(account.Cookie.Contains("MUSIC_U=0011aabb") && account.Cookie.Contains("__csrf=csrf456") &&
            !account.Cookie.Contains("Max-Age") && !account.Cookie.Contains("Expires") && !account.Cookie.Contains("Path"),
            "saved cookie kept Set-Cookie attributes or lost credentials");
        var protectedBytes = File.ReadAllBytes(accountPath);
        check(protectedBytes[0] == 1 && !Encoding.UTF8.GetString(protectedBytes).Contains("0011aabb"),
            "login credential was saved without DPAPI encryption");
        check(new OnlineAccountStore().Account(OnlinePlatform.Netease).Cookie == account.Cookie,
            "saved login could not be read in another bridge process");

        rejects(() => NeteaseAccountApi.SaveLogin(confirmed, store, cookie => new JObject { ["profile"] = null }),
            "login without a confirmed profile was saved");
        rejects(() => NeteaseAccountApi.SaveLogin(confirmed, store, cookie => new JObject { ["profile"] = new JObject { ["userId"] = 0 } }),
            "zero user ID was saved");
        check(File.ReadAllBytes(accountPath).SequenceEqual(protectedBytes), "invalid authorization changed the existing login");
        using (var held = new FileStream(accountPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            rejects(() => NeteaseAccountApi.SaveLogin(confirmed, store, profile), "credential write failure was swallowed");
            rejects(() => store.Remove(OnlinePlatform.Netease), "logout write failure was swallowed");
            check(store.Account(OnlinePlatform.Netease).Cookie == account.Cookie, "failed persistence changed the in-memory login");
        }
        check(File.ReadAllBytes(accountPath).SequenceEqual(protectedBytes) && Directory.GetFiles(directory, "*.tmp").Length == 0,
            "failed credential write damaged the prior login or left a temporary file");

        // ---- account playlists: login state is verified first, private lists are included
        var privateList = Playlist(2, creator: 361038766);
        privateList["privacy"] = 10;
        Func<int, JObject> accountPages = offset => Page(offset == 0 ? new[] { Playlist(1, special: 5), privateList } : new JObject[0], true);
        var mine = NeteaseAccountApi.Playlists(account, profile, accountPages);
        check(mine.Count == 2 && mine.All(item => item.AccountScoped && item.Platform == OnlinePlatform.Netease) &&
            mine.Select(item => item.Id).SequenceEqual(new[] { "account:1", "account:2" }),
            "account playlists lost private lists, order, or the account marker that keeps them out of the public path");
        rejects(() => NeteaseAccountApi.Playlists(account, cookie => new JObject { ["code"] = 200, ["profile"] = null }, accountPages),
            "expired login returned only public playlists as if complete");
        rejects(() => NeteaseAccountApi.Playlists(account, cookie => new JObject { ["profile"] = new JObject { ["userId"] = 99999 } }, accountPages),
            "another account's login was used for the saved account");
        var payload = PayloadCodec.FromCollection(mine[0], "playlist", "flac");
        check(PayloadCodec.Parse(payload).ToCollection().Id == mine[0].Id && !PayloadCodec.DecodeText(payload).Contains("0011aabb"),
            "playlist payload lost its identity or exposed the login cookie");

        // ---- share text / unsupported input (no network is reached)
        rejects(() => service.LookupInput("", OnlinePlatform.Netease), "empty Netease input accepted");
        rejects(() => service.LookupInput("hello world", OnlinePlatform.Netease), "non-ID text accepted");
        rejects(() => service.LookupInput("QQ号：12345678 酷狗", OnlinePlatform.Netease), "prefixed foreign ID accepted");
        rejects(() => service.LookupInput("https://y.qq.com/n/ryqq/playlist/12345", OnlinePlatform.Netease), "Netease import accepted a QQ playlist");
        rejects(() => service.LookupInput("https://m.kugou.com/songlist/gcid_abcdef012345/", OnlinePlatform.Netease), "Netease import accepted a Kugou playlist");
        rejects(() => service.LookupInput("https://music.163.com.evil.invalid/#/user/home?id=361038766", OnlinePlatform.Netease),
            "look-alike host was treated as Netease");

        // ---- QR code: local rendering, square, with the finder pattern in the right place
        using (var image = NeteaseLoginDialog.QrImage(NeteaseAccountApi.QrUrl("942c4e20-f469-4a5d-bc2e-d0a1ad6b4a76")))
        {
            check(image.Width == image.Height && image.Width >= 250, "login QR image is not a usable square");
            check(image.GetPixel(5, 5).ToArgb() == Color.White.ToArgb() && image.GetPixel(45, 45).ToArgb() == Color.Black.ToArgb(),
                "login QR image lost its quiet zone or finder pattern");
        }
        check(NeteaseAccountApi.QrUrl("abc") == "https://music.163.com/login?codekey=abc", "login QR content changed");
        rejects(() => NeteaseAccountApi.PollLogin("../not-a-key"), "invalid QR key reached the network");

        // ---- logout leaves other platforms alone; a corrupt account file is never overwritten
        store.Save(OnlinePlatform.Qq, "uin=12345; skey=fixture", "12345", "QQ fixture");
        store.Remove(OnlinePlatform.Netease);
        check(new OnlineAccountStore().Account(OnlinePlatform.Netease) == null && new OnlineAccountStore().Account(OnlinePlatform.Qq) != null,
            "logout retained Netease credentials or removed another platform");
        rejects(() => service.Tracks(new OnlineCollection { Platform = OnlinePlatform.Netease, Id = "account:1" }, 1),
            "account playlist was opened without a login");
        var corrupt = new byte[] { 0, 123, 63 };
        File.WriteAllBytes(accountPath, corrupt);
        rejects(() => new OnlineAccountStore().Save(OnlinePlatform.Netease, "MUSIC_U=fixture", "123", "fixture"),
            "unreadable account file was overwritten");
        check(File.ReadAllBytes(accountPath).SequenceEqual(corrupt), "corrupt account file was destroyed");

        if (live) RunLive(check, rejects, accountPath, corrupt);
        return checks;
    }

    private static void CheckInputParsing(Action<bool, string> check)
    {
        foreach (var input in new[] { "361038766", " 361038766 ", "网易云号：361038766", "网易云音乐ID: 361038766", "UID:361038766",
            "uid 361038766", "ncm361038766", "0361038766" })
            check(OnlinePlaylistInputParser.NeteaseUserNumber(input) == "361038766", "Netease user ID format was not normalized: " + input);
        foreach (var input in new[] { "", "0", "0000", "QQ号:361038766", "abc", "12 345", "-1", "1e8", "１２３４５６７８",
            "1234567890123456", "https://music.163.com/#/user/home?id=361038766" })
            check(OnlinePlaylistInputParser.NeteaseUserNumber(input) == null, "invalid Netease user ID was accepted: " + input);

        foreach (var url in new[] {
            "https://music.163.com/#/user/home?id=361038766",
            "https://music.163.com/user/home?id=361038766",
            "https://y.music.163.com/m/user?id=361038766&app_version=9.0.0&dlt=0846",
            "https://music.163.com/m/user/home?id=361038766" })
            check(OnlinePlaylistInputParser.NeteaseUserUrlId(url) == "361038766", "profile link not recognized: " + url);
        var shared = "分享网易云音乐用户：https://music.163.com/#/user/home?id=361038766)（来自@网易云音乐）";
        check(OnlinePlaylistInputParser.NeteaseUserUrlId(OnlinePlaylistInputParser.ExtractUrls(shared).Single()) == "361038766",
            "share text punctuation leaked into the profile link");
        foreach (var url in new[] {
            "https://music.163.com/#/playlist?id=123&userid=361038766",
            "https://music.163.com/playlist?id=123",
            "https://music.163.com.evil.invalid/user/home?id=361038766",
            "https://notmusic163.com/user/home?id=361038766",
            "https://user@music.163.com/user/home?id=361038766",
            "https://y.qq.com/user/home?id=361038766",
            "https://music.163.com/user/home?id=0",
            "https://music.163.com/user/home?userid=361038766" })
            check(OnlinePlaylistInputParser.NeteaseUserUrlId(url) == null, "non-profile or look-alike link accepted: " + url);

        var playlist = OnlinePlaylistInputParser.ParseUrl("https://music.163.com/m/playlist?id=2619366284&userid=361038766");
        check(playlist?.Platform == OnlinePlatform.Netease && playlist.Id == "2619366284" && !playlist.IsUser,
            "playlist share link no longer resolves to the playlist ID");
        check(OnlinePlaylistInputParser.ParseUrl("https://music.163.com/#/user/home?id=361038766") == null,
            "profile link was mistaken for a playlist");
    }

    private static void CheckWeapi(Action<bool, string> check)
    {
        // Known answers computed with an independent implementation (pycryptodome + Python big integers) and
        // accepted by music.163.com's /weapi/login/qrcode/unikey endpoint.
        var first = NeteaseAccountApi.WeapiForm(new JObject { ["type"] = 1 }, "abcdefghijklmnop");
        check(first["params"] == "0f2+q4z7Gkb6i+Ic3AtL4n9NgjVpemF15SZny99LVtw=" &&
            first["encSecKey"] == "d15a1683c992095d0c234c19966605c5c5964911268bbeda8cb8d08d834913e59d53b32358903a121b5fca784c1f5ae44951fd02524df58ecc98e52cc7cf8689b42c2e93ddf05b0592512d87f5960467e2f086c018849d76014d323500e30f13ef4cafbb0cf5a66731a3f1776c75ca35d0062dac70a3e33245afabcf47938487",
            "weapi known answer 1 differs from the reference implementation");
        var second = NeteaseAccountApi.WeapiForm(new JObject { ["key"] = "942c4e20-f469-4a5d-bc2e-d0a1ad6b4a76", ["type"] = 1 }, "ZyXwVuTsRqPoNmLk");
        check(second["params"] == "KXLDALrah4X16wzx1QERI8Tw/yXQHqVkwkOIIj7qZ5wuv7mPB/PWryaC+ac/yhi2jX/BWaeO7Lla8BYAYx511/0/g6Xb9j8Kd/mA+fFedrlOHxOfi8Cy/qNqJmxDFacy" &&
            second["encSecKey"] == "46b6e7d33bb539a74b54c1d5cc7f966a4d3e362f7c566c6bd20d2de1b58f0cf956b1ce7c81e2d5e2713ea9ff7394971f0e681e97ed6d2c244e48639edbfab17f49a1f625f66021282684f4f2136c6e7e16ce59df176ffcc71f3a7372ddfa39ecc9dd5e4fcf6a5250e2a16370162ae4fba48857b5f08d691292b1b7ad7ead3cdc",
            "weapi known answer 2 differs from the reference implementation");
        var random1 = NeteaseAccountApi.WeapiForm(new JObject { ["type"] = 1 });
        var random2 = NeteaseAccountApi.WeapiForm(new JObject { ["type"] = 1 });
        check(random1["params"] != random2["params"] && random1["encSecKey"].Length == 256 && Regex.IsMatch(random1["encSecKey"], "^[0-9a-f]{256}$"),
            "random weapi secret was reused or encSecKey was not 256 hex digits");
        var rejected = false;
        try { NeteaseAccountApi.WeapiForm(new JObject(), "short"); } catch (ArgumentException) { rejected = true; }
        check(rejected, "weapi accepted a secret that is not 16 ASCII characters");
    }

    private static void CheckLoginCookies(Action<bool, string> check)
    {
        var parsed = NeteaseAccountApi.LoginCookies(SetCookieHeader);
        check(parsed.Keys.OrderBy(name => name, StringComparer.Ordinal).SequenceEqual(new[] { "MUSIC_A_T", "MUSIC_U", "NMTID", "__csrf" }) &&
            parsed["MUSIC_U"] == "0011aabb" && parsed["__csrf"] == "csrf456",
            "Set-Cookie parsing kept attributes, split on Expires commas, or lost a cookie");
        var joined = NeteaseAccountApi.LoginCookies("MUSIC_U=abc; Max-Age=15552000; Expires=Fri, 05-Jun-2027 07:00:00 GMT; Path=/; HTTPOnly;;__csrf=x; Path=/");
        check(joined.Count == 2 && joined["MUSIC_U"] == "abc" && joined["__csrf"] == "x", "semicolon-joined cookie text was not parsed");
        check(NeteaseAccountApi.LoginCookies("MUSIC_U=; Path=/", "bad name=1", "MUSIC_U=a b").Count == 0,
            "empty values, invalid names or values with spaces were accepted");
        check(NeteaseAccountApi.LoginCookies(null, "").Count == 0, "missing Set-Cookie text produced cookies");
    }

    private static void CheckPublicPlaylists(Action<bool, string> check, Action<Action, string> rejects)
    {
        // Real behaviour (observed 2026-12): offset 0 may return 100+1 rows because "我喜欢" is prepended, and
        // "more" stays true after the last page, so reading must stop at the first empty page.
        var offsets = new List<int>();
        var lists = NeteasePlaylistLoader.PublicUserPlaylists("361038766", offset =>
        {
            offsets.Add(offset);
            var ids = offset == 0 ? Enumerable.Range(1, 101) : offset == 100 ? Enumerable.Range(102, 100)
                : offset == 200 ? Enumerable.Range(202, 40) : Enumerable.Empty<int>();
            return Page(ids.Select(id => Playlist(id)).ToArray(), true);
        });
        check(offsets.SequenceEqual(new[] { 0, 100, 200, 300 }) && lists.Count == 241 &&
            lists.Select(item => item.Id).Distinct().Count() == 241, "public pagination lost, duplicated or over-read playlists");
        check(lists.All(item => !item.AccountScoped && item.Platform == OnlinePlatform.Netease && !item.Id.StartsWith("account:")),
            "public lists were routed as account-scoped");
        var calls = 0;
        check(NeteasePlaylistLoader.PublicUserPlaylists("361038766", _ => { calls++; return Page(new[] { Playlist(1) }, false); }).Count == 1 && calls == 1,
            "more=false did not end paging");
        calls = 0;
        check(NeteasePlaylistLoader.PublicUserPlaylists("361038766", _ => { calls++; return Page(new[] { Playlist(1), Playlist(2) }, true); }).Count == 2 && calls == 2,
            "a repeated page was not recognised as the end");

        var privateList = Playlist(3);
        privateList["privacy"] = 10;
        var liked = Playlist(4, special: 5);
        liked["name"] = "我喜欢的音乐";
        var collected = Playlist(5, creator: 99);
        collected["creator"]["nickname"] = "别人";
        var subscribedFlag = Playlist(6);
        subscribedFlag["subscribed"] = true;
        var mixed = NeteasePlaylistLoader.PublicUserPlaylists("361038766", offset =>
            Page(offset == 0 ? new[] { liked, Playlist(1), collected, privateList, subscribedFlag } : new JObject[0], true));
        check(mixed.Select(item => item.Id).SequenceEqual(new[] { "4", "1", "5", "6" }), "public lists included a private list or lost an entry/order");
        check(mixed[0].Subtitle == "我 · 我喜欢 · 4 首" && mixed[1].Subtitle == "我 · 1 首" && mixed[2].Subtitle == "收藏 · 别人 · 5 首" &&
            mixed[3].Subtitle.StartsWith("收藏"), "liked/created/collected labels are wrong");
        check(mixed[1].ArtworkUrl == "https://p1.music.126.net/c.jpg" && mixed[1].TrackCount == 1, "playlist cover or track count lost");

        rejects(() => NeteasePlaylistLoader.PublicUserPlaylists("0", _ => throw new Exception("invalid ID reached fetch")), "zero user ID accepted");
        rejects(() => NeteasePlaylistLoader.PublicUserPlaylists("abc", _ => throw new Exception("invalid ID reached fetch")), "non-numeric user ID accepted");
        rejects(() => NeteasePlaylistLoader.PublicUserPlaylists("361038766", _ => Page(new JObject[0], false)),
            "empty public library was reported as a successful import");
        rejects(() => NeteasePlaylistLoader.PublicUserPlaylists("361038766", _ => Page(new[] { privateList }, false)), "private-only library imported");
        rejects(() => NeteasePlaylistLoader.PublicUserPlaylists("361038766", _ => new JObject { ["code"] = 400, ["msg"] = "请求参数错误" }),
            "API error was reported as an empty library");
        rejects(() => NeteasePlaylistLoader.PublicUserPlaylists("361038766", _ => new JObject { ["code"] = 200 }), "missing playlist list treated as empty");
        rejects(() => NeteasePlaylistLoader.PublicUserPlaylists("361038766", offset => offset == 0
            ? Page(Enumerable.Range(1, 100).Select(id => Playlist(id)).ToArray(), true) : throw new InvalidOperationException("later page failed")),
            "partial library returned after a later-page failure");
        check(NeteasePlaylistLoader.UserPlaylists("361038766", "MUSIC_U=x", _ => Page(new JObject[0], false)).Count == 0,
            "an empty account was rejected");
    }

    private static void RunLive(Action<bool, string> check, Action<Action, string> rejects, string accountPath, byte[] corrupt)
    {
        var key = NeteaseAccountApi.BeginLogin();
        check(Regex.IsMatch(key, "^[A-Za-z0-9_-]{16,64}$"), "live QR key was not returned");
        var poll = NeteaseAccountApi.PollLogin(key);
        check(poll.Code == 801 && poll.SetCookies.Count == 0, "fresh live QR did not wait for a scan");

        var service = new OnlinePlaylistService(new OnlineMusicRepository(new OnlineSourceStore(), new OnlineAccountStore()));
        var official = service.LookupInput("1", OnlinePlatform.Netease);
        check(official.Count > 100 && official.Select(item => item.Id).Distinct().Count() == official.Count &&
            official.All(item => item.Platform == OnlinePlatform.Netease && !item.AccountScoped), "live public user pagination failed");
        var liked = official.First(item => item.Title.Contains("喜欢的音乐"));
        var likedTracks = service.AllTracks(liked);
        check(likedTracks.Tracks.Count > 0 && likedTracks.Tracks.Count >= liked.TrackCount - 5, "live public liked playlist did not expand");
        var byLink = service.LookupInput("分享主页 https://music.163.com/#/user/home?id=1 (来自@网易云音乐)", OnlinePlatform.Netease);
        check(byLink.Count == official.Count, "profile link lookup differs from the numeric ID lookup");
        var one = official.Skip(1).First();
        var shared = service.LookupInput("https://music.163.com/playlist?id=" + one.Id + "&userid=1", OnlinePlatform.Netease).Single();
        check(shared.Id == one.Id && shared.Title == one.Title, "live playlist share link lookup failed");
        var both = service.LookupInput("https://music.163.com/#/user/home?id=1 https://music.163.com/playlist?id=" + one.Id, OnlinePlatform.Netease);
        check(both.Count == official.Count + 1, "a profile link and a playlist link in one text were not both read");
        rejects(() => service.LookupInput("99999999999", OnlinePlatform.Netease), "nonexistent live user was reported as a successful import");
        check(File.ReadAllBytes(accountPath).SequenceEqual(corrupt), "anonymous lookup accessed or changed account credentials");
        Console.WriteLine("Anonymous Netease user lookup passed: " + official.Count + " public playlists, " + likedTracks.Tracks.Count +
            " tracks in \"" + liked.Title + "\". QR creation and polling passed; authenticated account still requires a real phone scan.");
    }

    private static JObject Playlist(int id, int creator = 361038766, int special = 0) => new JObject
    {
        ["id"] = id, ["name"] = "歌单 " + id, ["trackCount"] = id, ["privacy"] = 0, ["specialType"] = special,
        ["coverImgUrl"] = "http://p1.music.126.net/c.jpg",
        ["creator"] = new JObject { ["userId"] = creator, ["nickname"] = creator == 361038766 ? "我" : "别人" }
    };

    private static JObject Page(JObject[] items, bool more) => new JObject
    {
        ["code"] = 200, ["more"] = more, ["playlist"] = new JArray(items.Cast<object>().ToArray())
    };
}
