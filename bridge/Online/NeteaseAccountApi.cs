using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace LxMusic.Bridge.Online
{
    internal sealed class NeteaseLoginState
    {
        /// <summary>800 二维码过期，801 等待扫码，802 已扫码待确认，803 已授权。</summary>
        public int Code { get; set; }
        public string Message { get; set; } = string.Empty;
        /// <summary>仅 803 时有值：服务端返回的 Set-Cookie 原文（可能含多个 Cookie）。</summary>
        public List<string> SetCookies { get; set; } = new List<string>();
    }

    /// <summary>
    /// 网易云音乐扫码登录与账号歌单。登录请求使用网页端 weapi（AES-128-CBC 双重加密 + RSA 加密随机密钥），
    /// 请求形态与 NeteaseCloudMusicApi 的 login_qr_key / login_qr_check 一致。
    /// </summary>
    internal static class NeteaseAccountApi
    {
        private const string PresetKey = "0CoJUm6Qyw8W8jud";
        private const string Iv = "0102030405060708";
        private const string Modulus =
            "e0b509f6259df8642dbc35662901477df22677ec152b5ff68ace615bb7b725152b3ab17a876aea8a5aa76d2e417629ec" +
            "4ee341f56135fccf695280104e0312ecbda92557c93870114af6c9d05c4f7f0c3685b7a46bee255932575cce10b424d8" +
            "13cfe4875d3e82047b97ddef52741d546b8e289dc6935b3ece0462db0a22b8e7";
        private const string Alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        private const string AnonymousCookie = "os=pc; appver=3.0.18.203152";
        private const string Origin = "https://music.163.com";

        private static readonly HashSet<string> CookieAttributes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "expires", "max-age", "domain", "path", "secure", "httponly", "samesite", "priority", "partitioned" };

        internal static string QrUrl(string key) => Origin + "/login?codekey=" + key;

        // ------------------------------------------------------------------ 扫码登录

        internal static string BeginLogin(OnlineHttpRequestHandle handle = null)
        {
            var response = WeapiPost("/weapi/login/qrcode/unikey", new JObject { ["type"] = 1 }, string.Empty, handle);
            if (!response.Ok) throw new InvalidOperationException("网易云音乐服务返回 HTTP " + response.StatusCode + "，请稍后重试");
            var root = OnlineMusicRepository.SafeParse(response.Body);
            var key = root.Value<string>("unikey");
            if ((root.Value<int?>("code") ?? 0) != 200 || !ValidKey(key))
                throw new InvalidOperationException("网易云音乐没有返回登录二维码，请稍后重试");
            return key;
        }

        internal static NeteaseLoginState PollLogin(string key, OnlineHttpRequestHandle handle = null)
        {
            if (!ValidKey(key)) throw new InvalidOperationException("网易云登录二维码无效，请刷新二维码");
            var response = WeapiPost("/weapi/login/qrcode/client/login", new JObject { ["key"] = key, ["type"] = 1 },
                string.Empty, handle);
            if (!response.Ok) throw new InvalidOperationException("网易云音乐服务返回 HTTP " + response.StatusCode + "，请稍后重试");
            var root = OnlineMusicRepository.SafeParse(response.Body);
            var state = new NeteaseLoginState
            {
                Code = root.Value<int?>("code") ?? -1,
                Message = root.Value<string>("message") ?? string.Empty
            };
            if (state.Code == 803)
            {
                if (response.Headers.TryGetValue("Set-Cookie", out var header) && !string.IsNullOrWhiteSpace(header))
                    state.SetCookies.Add(header);
                var bodyCookie = root.Value<string>("cookie");
                if (!string.IsNullOrWhiteSpace(bodyCookie)) state.SetCookies.Add(bodyCookie);
            }
            return state;
        }

        /// <summary>保存已确认的扫码登录；任何一步失败都不会改动已保存的账号。</summary>
        internal static OnlineAccountSummary SaveLogin(NeteaseLoginState state, OnlineAccountStore accounts,
            Func<string, JObject> fetchAccount = null, OnlineHttpRequestHandle handle = null)
        {
            if (state == null || state.Code != 803) throw new InvalidOperationException("网易云音乐尚未确认登录，请重新扫码");
            var cookies = LoginCookies(state.SetCookies.ToArray());
            if (!cookies.ContainsKey("MUSIC_U"))
                throw new InvalidOperationException("网易云音乐没有返回有效的登录凭据，请重新扫码");
            var cookie = string.Join("; ", cookies.Select(pair => pair.Key + "=" + pair.Value));
            var info = fetchAccount != null ? fetchAccount(cookie) : AccountInfo(cookie, handle);
            var profile = info?["profile"] as JObject;
            var userId = profile?.Value<string>("userId");
            if (!Numeric(userId) || userId == "0")
                throw new InvalidOperationException("无法确认网易云音乐账号信息，请重新扫码登录");
            var name = TextUtil.HtmlDecode(profile.Value<string>("nickname") ?? string.Empty).Trim();
            return accounts.Save(OnlinePlatform.Netease, cookie, userId, name.Length == 0 ? "网易云用户 " + userId : name);
        }

        /// <summary>
        /// 从 Set-Cookie 原文取出 name=value。多个 Set-Cookie 被合并成一行（以逗号分隔）时，
        /// 只在“逗号后紧跟 name=”处切开，避免把 Expires=Mon, 01-Jan-2027 里的逗号当成分隔符。
        /// </summary>
        internal static Dictionary<string, string> LoginCookies(params string[] setCookieValues)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var raw in setCookieValues ?? new string[0])
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                foreach (var cookie in Regex.Split(raw, @",\s*(?=[A-Za-z0-9_.\-]+=)"))
                {
                    foreach (var part in cookie.Split(';'))
                    {
                        var item = part.Trim();
                        var separator = item.IndexOf('=');
                        if (separator <= 0) continue;
                        var name = item.Substring(0, separator).Trim();
                        var value = item.Substring(separator + 1).Trim();
                        if (value.Length == 0 || value.Length > 4096 || CookieAttributes.Contains(name)) continue;
                        if (!Regex.IsMatch(name, "^[A-Za-z0-9_.\\-]{1,64}$")) continue;
                        if (value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == ';' || c == ',')) continue;
                        result[name] = value;
                    }
                }
            }
            return result;
        }

        // ------------------------------------------------------------------ 账号与歌单

        internal static JObject AccountInfo(string cookie, OnlineHttpRequestHandle handle = null)
        {
            var response = OnlineHttp.Execute(Origin + "/api/nuser/account/get", headers: Headers(cookie),
                timeoutMs: 10000, maxBytes: 512 * 1024, handle: handle);
            var root = response.Ok ? OnlineMusicRepository.SafeParse(response.Body) : new JObject();
            if (root["profile"] is JObject) return root;
            var weapi = WeapiPost("/weapi/w/nuser/account/get", new JObject(), cookie, handle);
            return weapi.Ok ? OnlineMusicRepository.SafeParse(weapi.Body) : new JObject();
        }

        internal static List<OnlineCollection> Playlists(StoredOnlineAccount account,
            Func<string, JObject> fetchAccount = null, Func<int, JObject> fetchPage = null)
        {
            if (account == null) throw new InvalidOperationException("请先点击“扫码登录”授权网易云音乐账号");
            var userId = account.Summary.UserId;
            if (!Numeric(userId) || string.IsNullOrWhiteSpace(account.Cookie))
                throw new InvalidOperationException("网易云登录信息不完整，请重新扫码登录");
            // 登录过期后接口仍会按 uid 返回公开歌单；先核对登录态，避免把“只剩公开歌单”误当成完整账号歌单。
            var info = fetchAccount != null ? fetchAccount(account.Cookie) : AccountInfo(account.Cookie);
            var live = (info?["profile"] as JObject)?.Value<string>("userId");
            if (!Numeric(live)) throw new InvalidOperationException("网易云登录已失效，请点击“扫码登录”重新授权");
            if (live != userId) throw new InvalidOperationException("网易云登录凭据与已保存的账号不一致，请重新扫码登录");
            return NeteasePlaylistLoader.UserPlaylists(userId, account.Cookie, fetchPage);
        }

        // ------------------------------------------------------------------ weapi

        /// <summary>weapi 表单：params = AES(AES(json, 固定密钥), 随机密钥)，encSecKey = RSA(reverse(随机密钥))。</summary>
        internal static Dictionary<string, string> WeapiForm(JObject payload, string secretKey = null)
        {
            secretKey = secretKey ?? RandomSecret();
            if (secretKey.Length != 16 || secretKey.Any(c => c > 127))
                throw new ArgumentException("weapi 随机密钥必须是 16 位 ASCII", nameof(secretKey));
            var first = AesBase64(Encoding.UTF8.GetBytes((payload ?? new JObject()).ToString(Formatting.None)), PresetKey);
            return new Dictionary<string, string>
            {
                ["params"] = AesBase64(Encoding.ASCII.GetBytes(first), secretKey),
                ["encSecKey"] = RsaHex(secretKey)
            };
        }

        private static string AesBase64(byte[] data, string key)
        {
            using (var aes = Aes.Create())
            {
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = Encoding.ASCII.GetBytes(key);
                aes.IV = Encoding.ASCII.GetBytes(Iv);
                using (var encryptor = aes.CreateEncryptor())
                    return Convert.ToBase64String(encryptor.TransformFinalBlock(data, 0, data.Length));
            }
        }

        private static string RsaHex(string secretKey)
        {
            // reverse(secret) 的大端数值，等价于把 secret 的字节直接按小端读入（末尾补 0 保证为正数）。
            var message = new BigInteger(Encoding.ASCII.GetBytes(secretKey).Concat(new byte[] { 0 }).ToArray());
            var modulus = BigInteger.Parse("0" + Modulus, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            var encrypted = BigInteger.ModPow(message, 65537, modulus);
            return encrypted.ToString("x", CultureInfo.InvariantCulture).TrimStart('0').PadLeft(256, '0');
        }

        private static string RandomSecret()
        {
            var bytes = new byte[16];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
            return new string(bytes.Select(b => Alphabet[b % Alphabet.Length]).ToArray());
        }

        private static OnlineHttpResponse WeapiPost(string path, JObject payload, string cookie, OnlineHttpRequestHandle handle)
        {
            var form = WeapiForm(payload);
            var body = "params=" + Uri.EscapeDataString(form["params"]) + "&encSecKey=" + form["encSecKey"];
            var headers = Headers(string.IsNullOrWhiteSpace(cookie) ? AnonymousCookie : cookie);
            headers["Content-Type"] = "application/x-www-form-urlencoded";
            return OnlineHttp.Execute(Origin + path, "POST", headers, Encoding.UTF8.GetBytes(body),
                timeoutMs: 10000, maxBytes: 512 * 1024, followMax: 0, handle: handle);
        }

        private static Dictionary<string, string> Headers(string cookie)
        {
            var headers = new Dictionary<string, string>
            {
                ["Referer"] = Origin + "/",
                ["User-Agent"] = OnlineHttp.BrowserUserAgent
            };
            if (!string.IsNullOrWhiteSpace(cookie)) headers["Cookie"] = cookie;
            return headers;
        }

        private static bool ValidKey(string key) => Regex.IsMatch(key ?? string.Empty, "^[A-Za-z0-9_-]{16,64}$");

        private static bool Numeric(string value) => !string.IsNullOrEmpty(value) && value.Length <= 18 &&
            value.All(c => c >= '0' && c <= '9');
    }
}
