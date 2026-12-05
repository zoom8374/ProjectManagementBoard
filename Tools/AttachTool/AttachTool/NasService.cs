using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AttachTool
{
    /// <summary>
    /// WebDAV access to the NAS (upload / delete / open), ported from the NASDataFile sample. The ipTIME NAS uses Digest
    /// authentication and answers an unauthenticated PUT with 409 instead of 401, so PUT and DELETE send the Digest header
    /// from the start (a PROPFIND first yields the nonce).
    /// </summary>
    public sealed class NasService : IDisposable
    {
        private HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(5) };
        private string _user = "", _password = "";

        private static readonly string CacheRoot = Path.Combine(Path.GetTempPath(), "PmbAttachCache");

        public void SetCredential(string user, string password)
        {
            _user = user;
            _password = password;
        }

        /// <summary>Registers the Digest login for the server of <paramref name="rootUrl"/> (used by GET / PROPFIND).</summary>
        public void Configure(string rootUrl)
        {
            var cache = new CredentialCache();
            if (Uri.TryCreate(rootUrl, UriKind.Absolute, out var root) && _user.Length > 0)
                cache.Add(new Uri(root.GetLeftPart(UriPartial.Authority)), "Digest", new NetworkCredential(_user, _password));

            var old = _http;
            _http = new HttpClient(new HttpClientHandler { Credentials = cache }) { Timeout = TimeSpan.FromMinutes(5) };
            old.Dispose();
        }

        /// <summary>Checks that the folder can be reached with the login (PROPFIND Depth 0); throws with a readable reason otherwise.</summary>
        public async Task TestFolderAsync(string folderUrl)
        {
            using var req = new HttpRequestMessage(new HttpMethod("PROPFIND"), folderUrl);
            req.Headers.Add("Depth", "0");
            using var res = await _http.SendAsync(req);
            if (res.StatusCode == HttpStatusCode.Unauthorized) throw new UnauthorizedAccessException("인증 실패(401). ID/PW를 확인하세요.");
            if (res.StatusCode == HttpStatusCode.NotFound) throw new HttpRequestException("폴더를 찾을 수 없어요(404). 업로드 폴더 주소를 확인하세요.");
            if ((int)res.StatusCode != 207 && !res.IsSuccessStatusCode)
                throw new HttpRequestException($"연결 실패: {(int)res.StatusCode} {res.ReasonPhrase}");
        }

        public async Task<bool> ExistsAsync(string url)
        {
            using var req = new HttpRequestMessage(new HttpMethod("PROPFIND"), url);
            req.Headers.Add("Depth", "0");
            using var res = await _http.SendAsync(req);
            return (int)res.StatusCode == 207 || res.StatusCode == HttpStatusCode.OK;
        }

        /// <summary>The first name in <paramref name="folderUrl"/> that is not taken: "a.pdf", "a (2).pdf", ... (never overwrites).</summary>
        public async Task<string> UniqueNameAsync(string folderUrl, string name)
        {
            string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
            string candidate = name;
            for (int i = 2; i < 100 && await ExistsAsync(folderUrl + Uri.EscapeDataString(candidate)); i++)
                candidate = $"{stem} ({i}){ext}";
            return candidate;
        }

        public async Task UploadAsync(string remoteUrl, string localPath)
        {
            byte[] data = await File.ReadAllBytesAsync(localPath);
            using var res = await SendDigestAsync(HttpMethod.Put, new Uri(remoteUrl), () => new ByteArrayContent(data));
            if (res.StatusCode == HttpStatusCode.Forbidden)
                throw new UnauthorizedAccessException("쓰기 권한이 없습니다(403). 읽기 전용 계정일 수 있습니다.");
            await EnsureOkAsync(res, "업로드", remoteUrl);
        }

        /// <summary>Deletes the file on the NAS; a file that is already gone (404) counts as deleted.</summary>
        public async Task DeleteAsync(string remoteUrl)
        {
            using var res = await SendDigestAsync(HttpMethod.Delete, new Uri(remoteUrl), null);
            if (res.StatusCode == HttpStatusCode.NotFound) return;
            if (res.StatusCode == HttpStatusCode.Forbidden)
                throw new UnauthorizedAccessException("삭제 권한이 없습니다(403). 읽기 전용 계정일 수 있습니다.");
            await EnsureOkAsync(res, "삭제", remoteUrl);
        }

        /// <summary>Downloads the file into a temp folder and opens it with its default program.</summary>
        public async Task OpenAsync(string url)
        {
            var uri = new Uri(url);
            string fileName = Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath));
            string hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(url)))[..12];   // one folder per address: no name clashes
            string dir = Path.Combine(CacheRoot, hash);
            Directory.CreateDirectory(dir);
            string localPath = Path.Combine(dir, fileName);

            using var res = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);
            if (res.StatusCode == HttpStatusCode.Unauthorized) throw new UnauthorizedAccessException("인증 실패(401). NAS 설정의 ID/PW를 확인하세요.");
            if (res.StatusCode == HttpStatusCode.NotFound) throw new FileNotFoundException("NAS에서 파일을 찾을 수 없어요(삭제되었거나 이동됨).");
            res.EnsureSuccessStatusCode();

            string tmp = localPath + ".part";
            await using (var fs = File.Create(tmp))
                await res.Content.CopyToAsync(fs);

            try { File.Move(tmp, localPath, true); }
            catch (IOException) { File.Delete(tmp); }   // already open somewhere: open the existing copy

            Process.Start(new ProcessStartInfo(localPath) { UseShellExecute = true });
        }

        /// <summary>Removes downloaded copies older than three days (called once per run).</summary>
        public static void CleanOldCache()
        {
            try
            {
                if (!Directory.Exists(CacheRoot)) return;
                foreach (var d in Directory.GetDirectories(CacheRoot))
                    if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(d) > TimeSpan.FromDays(3))
                        try { Directory.Delete(d, true); } catch { /* open files stay */ }
            }
            catch { /* the cache is only a convenience */ }
        }

        public void Dispose() => _http.Dispose();

        // ───── Digest (sent up front) ─────

        private async Task<HttpResponseMessage> SendDigestAsync(HttpMethod method, Uri remote, Func<HttpContent>? content)
        {
            var folder = new Uri(remote, ".");
            using var plain = new HttpClient(new HttpClientHandler()) { Timeout = TimeSpan.FromMinutes(5) };

            HttpResponseMessage? res = null;
            for (int attempt = 0; attempt < 2; attempt++)   // once more when the nonce went stale
            {
                var challenge = await GetChallengeAsync(plain, folder);
                using var req = new HttpRequestMessage(method, remote) { Content = content?.Invoke() };
                req.Headers.TryAddWithoutValidation("Authorization", BuildHeader(challenge, method.Method, remote.PathAndQuery));
                res?.Dispose();
                res = await plain.SendAsync(req);
                if (res.StatusCode != HttpStatusCode.Unauthorized) return res;
            }
            using (res) throw new UnauthorizedAccessException("인증 실패(401). NAS 설정의 ID/PW를 확인하세요.");
        }

        private static async Task EnsureOkAsync(HttpResponseMessage res, string what, string url)
        {
            if (res.IsSuccessStatusCode) return;
            string body = "";
            try { body = await res.Content.ReadAsStringAsync(); } catch { }
            if (body.Length > 300) body = body[..300];
            throw new HttpRequestException($"{what} 실패 {(int)res.StatusCode} {res.ReasonPhrase}\n주소: {Uri.UnescapeDataString(url)}\n서버 응답: {body}");
        }

        private record Challenge(string Realm, string Nonce, string? Qop, string? Opaque);

        private static async Task<Challenge> GetChallengeAsync(HttpClient plain, Uri folder)
        {
            using var req = new HttpRequestMessage(new HttpMethod("PROPFIND"), folder);
            req.Headers.Add("Depth", "0");
            using var res = await plain.SendAsync(req);

            var header = res.Headers.WwwAuthenticate.FirstOrDefault(h => h.Scheme.Equals("Digest", StringComparison.OrdinalIgnoreCase));
            if (header?.Parameter is null) throw new InvalidOperationException("서버가 Digest 인증 정보를 주지 않았습니다.");

            var p = Regex.Matches(header.Parameter, "(\\w+)=(?:\"([^\"]*)\"|([^,\\s]+))")
                         .ToDictionary(m => m.Groups[1].Value.ToLowerInvariant(), m => m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value);

            string? qop = null;
            if (p.TryGetValue("qop", out var q)) qop = q.Split(',').Select(s => s.Trim()).Contains("auth") ? "auth" : null;
            return new Challenge(p.GetValueOrDefault("realm", ""), p.GetValueOrDefault("nonce", ""), qop, p.GetValueOrDefault("opaque"));
        }

        private string BuildHeader(Challenge c, string method, string uri)
        {
            static string Md5(string s) => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

            string ha1 = Md5($"{_user}:{c.Realm}:{_password}");
            string ha2 = Md5($"{method}:{uri}");

            var sb = new StringBuilder($"Digest username=\"{_user}\", realm=\"{c.Realm}\", nonce=\"{c.Nonce}\", uri=\"{uri}\"");
            if (c.Qop == "auth")
            {
                string nc = "00000001";
                string cnonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
                string response = Md5($"{ha1}:{c.Nonce}:{nc}:{cnonce}:auth:{ha2}");
                sb.Append($", algorithm=MD5, response=\"{response}\", qop=auth, nc={nc}, cnonce=\"{cnonce}\"");
            }
            else
            {
                sb.Append($", algorithm=MD5, response=\"{Md5($"{ha1}:{c.Nonce}:{ha2}")}\"");
            }
            if (!string.IsNullOrEmpty(c.Opaque)) sb.Append($", opaque=\"{c.Opaque}\"");
            return sb.ToString();
        }
    }
}
