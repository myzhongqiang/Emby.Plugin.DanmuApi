using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.Plugin.DanmuApi.Danmu
{
    public class DanmuApiException : Exception
    {
        public DanmuApiException(string message) : base(message) { }

        public DanmuApiException(string message, int statusCode) : base(message)
        {
            StatusCode = statusCode;
        }

        /// <summary>The source episode exists but serves zero
        /// comments — a genuine "no danmu", as opposed to a network
        /// error / timeout / HTTP failure where retrying later may
        /// well succeed. Only genuine not-founds are recorded in
        /// the not-found skip store.</summary>
        public bool IsNoComments { get; set; }

        public int? StatusCode { get; }

        public bool IsRateLimited => StatusCode.HasValue && StatusCode.Value == 429;

        public bool IsForbidden => StatusCode.HasValue && StatusCode.Value == 403;

        /// <summary>429 (rate limit) or 403 (risk-control block):
        /// automatic downloads must back off, not keep hammering.</summary>
        public bool IsRateLimitedOrForbidden =>
            PacingGate.IsRateLimitStatus(StatusCode);
    }

    /// <summary>
    /// HTTP client for a self-hosted danmu_api (LogVar, dandanplay-compatible).
    /// Port of the Kodi plugin's api.py, verified against huangxd-/danmu_api:
    ///   POST {base}/api/v2/match            {"fileName": "..."}
    ///   GET  {base}/api/v2/search/episodes?anime={title}&amp;episode={n}
    ///   GET  {base}/api/v2/comment/{episodeId}?format=json|xml
    /// {base} includes the TOKEN path segment when the server uses one.
    /// </summary>
    /// <summary>
    /// Proxy wrapper: loopback / private-network destinations (a NAS on
    /// the LAN is the normal danmu_api deployment) always go direct,
    /// everything else follows the host process's default proxy. Some
    /// environments set a global HTTP proxy that cannot reach LAN
    /// addresses at all, which would silently break every request.
    /// </summary>
    internal class BypassLocalProxy : System.Net.IWebProxy
    {
        private readonly System.Net.IWebProxy _inner =
            System.Net.WebRequest.DefaultWebProxy;

        public System.Net.ICredentials Credentials
        {
            get { return _inner != null ? _inner.Credentials : null; }
            set { if (_inner != null) _inner.Credentials = value; }
        }

        public Uri GetProxy(Uri destination)
        {
            if (IsLocal(destination)) return destination; // direct
            return _inner != null ? _inner.GetProxy(destination) : destination;
        }

        public bool IsBypassed(Uri host)
        {
            if (IsLocal(host)) return true;
            return _inner != null && _inner.IsBypassed(host);
        }

        private static bool IsLocal(Uri uri)
        {
            var host = uri.Host.Trim('[', ']');
            if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            System.Net.IPAddress ip;
            if (!System.Net.IPAddress.TryParse(host, out ip)) return false;
            var bytes = ip.GetAddressBytes();
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                return bytes[0] == 127 || bytes[0] == 10 ||
                       (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
                       (bytes[0] == 192 && bytes[1] == 168) ||
                       (bytes[0] == 169 && bytes[1] == 254);
            }
            return System.Net.IPAddress.IsLoopback(ip);
        }
    }

    public class DanmuApiClient
    {
        private static readonly HttpClient SharedHttp = new HttpClient(
            new HttpClientHandler { Proxy = new BypassLocalProxy(), UseProxy = true });

        private readonly HttpClient _http;
        private readonly string _base;
        private readonly Action<string> _log;

        public DanmuApiClient(string baseUrl, Action<string> log = null, HttpClient http = null)
        {
            _base = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
            _log = log ?? (msg => { });
#if DANMU_TEST_DOUBLE
            _http = http ?? new HttpClient(new TestDoubleHandler());
#else
            _http = http ?? SharedHttp;
#endif
        }

        public bool IsConfigured => !string.IsNullOrEmpty(_base);

        /// <summary>
        /// danmu_api rate-limits the comment endpoints per client IP
        /// (RATE_LIMIT_MAX_REQUESTS, default only 3 per minute; cache
        /// hits are free). A 429 there is transient by design, so comment
        /// requests wait and retry instead of failing the download.
        /// Delays are injectable for tests.
        /// </summary>
        public TimeSpan[] RateLimitRetryDelays { get; set; } =
        {
            TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(40)
        };

        /// <summary>Invoked with the HTTP status whenever danmu_api
        /// answers 429/403, even when the caller swallows the
        /// exception (matcher search variants do). The automatic
        /// download pipeline hooks this to its pacing gate so the
        /// next title waits out the configured backoff; manual
        /// provider clients leave it null and are unaffected.</summary>
        public Action<int> OnRateLimitStatus { get; set; }

        private async Task<string> RequestAsync(string method, string path, string jsonBody,
            int timeoutSeconds, CancellationToken cancellationToken, bool isCommentRequest = false)
        {
            var attempt = 0;
            while (true)
            {
                try
                {
                    return await RequestOnceAsync(method, path, jsonBody, timeoutSeconds,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (DanmuApiException ex)
                {
                    var delays = RateLimitRetryDelays ?? new TimeSpan[0];
                    if (!isCommentRequest || !ex.IsRateLimited || attempt >= delays.Length)
                    {
                        throw;
                    }

                    var delay = delays[attempt];
                    attempt++;
                    _log("danmu_api rate limited (429), retry " + attempt + " in " +
                         delay.TotalSeconds + "s");
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        private async Task<string> RequestOnceAsync(string method, string path, string jsonBody,
            int timeoutSeconds, CancellationToken cancellationToken)
        {
            if (!IsConfigured)
            {
                throw new DanmuApiException("API base URL is empty");
            }

            var url = _base + path;
            _log("danmu_api " + method + " " + url);
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
                using (var req = new HttpRequestMessage(new HttpMethod(method), url))
                {
                    req.Headers.TryAddWithoutValidation("User-Agent", "Emby-DanmuApi/0.1.1");
                    if (jsonBody != null)
                    {
                        req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                    }

                    try
                    {
                        using (var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false))
                        {
                            var text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                            if (!resp.IsSuccessStatusCode)
                            {
                                if (PacingGate.IsRateLimitStatus((int)resp.StatusCode) &&
                                    OnRateLimitStatus != null)
                                {
                                    try { OnRateLimitStatus((int)resp.StatusCode); }
                                    catch (Exception) { /* pacing hook must not break requests */ }
                                }
                                throw new DanmuApiException(
                                    "HTTP " + (int)resp.StatusCode + ": " + Truncate(text, 120),
                                    (int)resp.StatusCode);
                            }
                            return text;
                        }
                    }
                    catch (DanmuApiException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        throw new DanmuApiException(ex.Message);
                    }
                }
            }
        }

        private static T ParseJson<T>(string text) where T : class
        {
            try
            {
                var serializer = new DataContractJsonSerializer(typeof(T));
                using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(text ?? string.Empty)))
                {
                    return serializer.ReadObject(ms) as T;
                }
            }
            catch (Exception)
            {
                throw new DanmuApiException("Server did not return JSON: " + Truncate(text, 120));
            }
        }

        private static string Truncate(string text, int max)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            return text.Length <= max ? text : text.Substring(0, max);
        }

        internal static string JsonEscape(string value)
        {
            if (value == null) return string.Empty;
            var sb = new StringBuilder();
            foreach (var c in value)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.AppendFormat("\\u{0:x4}", (int)c);
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        // ---- search / match caches ----------------------------------
        // danmu_api's /search/episodes takes 10-15 s on a self-hosted
        // instance (it fans out to every source platform), and the
        // same title gets searched again and again: the user retries
        // a dialog, the auto-downloader re-checks after a refresh,
        // the provider and the pipeline overlap. Cache results per
        // (anime, episode) for 10 minutes — empty results only 2,
        // because danmu_api's source coverage is flaky and a miss
        // is often transient. /match hits are cached per file name.

        private sealed class SearchCacheEntry
        {
            public List<MatchDto> Results;
            public DateTime StoredUtc;
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SearchCacheEntry>
            SearchCache = new System.Collections.Concurrent.ConcurrentDictionary<string, SearchCacheEntry>();

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SearchCacheEntry>
            MatchCache = new System.Collections.Concurrent.ConcurrentDictionary<string, SearchCacheEntry>();

        private static bool TryGetCached(System.Collections.Concurrent.ConcurrentDictionary<string, SearchCacheEntry> cache,
            string key, TimeSpan positiveTtl, TimeSpan emptyTtl, out List<MatchDto> results)
        {
            results = null;
#if DANMU_TEST_DOUBLE
            return false;
#else
            SearchCacheEntry entry;
            if (!cache.TryGetValue(key, out entry)) return false;
            var ttl = entry.Results != null && entry.Results.Count > 0 ? positiveTtl : emptyTtl;
            if (DateTime.UtcNow - entry.StoredUtc > ttl)
            {
                SearchCacheEntry ignored;
                cache.TryRemove(key, out ignored);
                return false;
            }
            results = entry.Results;
            return true;
#endif
        }

        private static void StoreCached(System.Collections.Concurrent.ConcurrentDictionary<string, SearchCacheEntry> cache,
            string key, List<MatchDto> results)
        {
#if !DANMU_TEST_DOUBLE
            if (cache.Count > 64)
            {
                string oldestKey = null;
                var oldest = DateTime.MaxValue;
                foreach (var pair in cache)
                {
                    if (pair.Value.StoredUtc < oldest)
                    {
                        oldest = pair.Value.StoredUtc;
                        oldestKey = pair.Key;
                    }
                }
                if (oldestKey != null)
                {
                    SearchCacheEntry ignored;
                    cache.TryRemove(oldestKey, out ignored);
                }
            }
            cache[key] = new SearchCacheEntry { Results = results, StoredUtc = DateTime.UtcNow };
#endif
        }

        /// <summary>First /match hit for a file name, or null. The match
        /// endpoint queries many sources sequentially and can take 40+ s
        /// on long-running shows, hence the long timeout and no retry.</summary>
        public async Task<MatchDto> MatchAsync(string fileName, CancellationToken cancellationToken)
        {
            List<MatchDto> cachedMatches;
            if (TryGetCached(MatchCache, _base + "|match|" + fileName,
                    TimeSpan.FromMinutes(10), TimeSpan.Zero, out cachedMatches) &&
                cachedMatches.Count > 0)
            {
                _log("danmu_api match for '" + fileName + "' served from cache");
                return cachedMatches[0];
            }

            var body = "{\"fileName\":\"" + JsonEscape(fileName) + "\"}";
            var text = await RequestAsync("POST", "/api/v2/match", body, 120, cancellationToken)
                .ConfigureAwait(false);
            var data = ParseJson<MatchResponse>(text);
            if (data == null || data.Matches == null || data.Matches.Count == 0)
            {
                return null;
            }
            StoreCached(MatchCache, _base + "|match|" + fileName,
                new List<MatchDto> { data.Matches[0] });
            return data.Matches[0];
        }

        /// <summary>Flat episode list from /search/episodes, anime info merged in.</summary>
        public async Task<List<MatchDto>> SearchEpisodesAsync(string anime, string episode,
            CancellationToken cancellationToken)
        {
            return await SearchEpisodesAsync(anime, episode, cancellationToken, false)
                .ConfigureAwait(false);
        }

        /// <summary>As above; bypassCache forces a fresh call (used
        /// by the one-time retry after an all-empty search, where a
        /// cached empty result would make the retry meaningless).
        /// A fresh result always replaces the cache entry.</summary>
        public async Task<List<MatchDto>> SearchEpisodesAsync(string anime, string episode,
            CancellationToken cancellationToken, bool bypassCache)
        {
            var cacheKey = _base + "|search|" + (anime ?? string.Empty) + "|" + (episode ?? string.Empty);
            List<MatchDto> cachedResults;
            if (!bypassCache && TryGetCached(SearchCache, cacheKey,
                    TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2), out cachedResults))
            {
                _log("danmu_api search for '" + anime + "' served from cache");
                return new List<MatchDto>(cachedResults);
            }

            var path = "/api/v2/search/episodes?anime=" + Uri.EscapeDataString(anime ?? string.Empty);
            if (!string.IsNullOrEmpty(episode))
            {
                path += "&episode=" + Uri.EscapeDataString(episode);
            }

            var text = await RequestAsync("GET", path, null, 60, cancellationToken).ConfigureAwait(false);
            var data = ParseJson<SearchEpisodesResponse>(text);
            var results = new List<MatchDto>();
            if (data == null || data.Animes == null)
            {
                StoreCached(SearchCache, cacheKey, results);
                return results;
            }
            foreach (var item in data.Animes)
            {
                if (item.Episodes == null) continue;
                foreach (var ep in item.Episodes)
                {
                    results.Add(new MatchDto
                    {
                        EpisodeId = ep.EpisodeId,
                        EpisodeTitle = ep.EpisodeTitle ?? string.Empty,
                        AnimeId = item.AnimeId,
                        AnimeTitle = item.AnimeTitle ?? string.Empty,
                        TypeDescription = item.TypeDescription ?? string.Empty
                    });
                }
            }
            StoreCached(SearchCache, cacheKey, results);
            return results;
        }

        // ---- comment payload cache -----------------------------------
        // A /comment fetch is the most expensive call danmu_api has
        // (it assembles the full list from the source platform; tens
        // of seconds on a cold cache). A subtitle search downloads
        // several of them just to COUNT, and the user then downloads
        // the winner again seconds later. Keep the last few payloads
        // in memory for 10 minutes so repeats and the
        // search-then-download flow do not re-hit the server.

        private sealed class CommentCacheEntry
        {
            public object Result;
            public DateTime StoredUtc;
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CommentCacheEntry>
            CommentCache = new System.Collections.Concurrent.ConcurrentDictionary<string, CommentCacheEntry>();

        private static readonly TimeSpan CommentCacheTtl = TimeSpan.FromMinutes(10);

        private bool TryGetCachedComments(long episodeId, out object result)
        {
            result = null;
#if DANMU_TEST_DOUBLE
            return false;
#else
            CommentCacheEntry entry;
            if (!CommentCache.TryGetValue(_base + "|" + episodeId, out entry)) return false;
            if (DateTime.UtcNow - entry.StoredUtc > CommentCacheTtl)
            {
                CommentCacheEntry ignored;
                CommentCache.TryRemove(_base + "|" + episodeId, out ignored);
                return false;
            }
            result = entry.Result;
            return true;
#endif
        }

        private void StoreCachedComments(long episodeId, object result)
        {
#if !DANMU_TEST_DOUBLE
            if (CommentCache.Count > 8)
            {
                // Evict expired first, then the oldest few.
                foreach (var pair in CommentCache)
                {
                    CommentCacheEntry ignored;
                    if (DateTime.UtcNow - pair.Value.StoredUtc > CommentCacheTtl)
                    {
                        CommentCache.TryRemove(pair.Key, out ignored);
                    }
                }
                while (CommentCache.Count > 6)
                {
                    string oldestKey = null;
                    var oldest = DateTime.MaxValue;
                    foreach (var pair in CommentCache)
                    {
                        if (pair.Value.StoredUtc < oldest)
                        {
                            oldest = pair.Value.StoredUtc;
                            oldestKey = pair.Key;
                        }
                    }
                    if (oldestKey == null) break;
                    CommentCacheEntry ignored;
                    CommentCache.TryRemove(oldestKey, out ignored);
                }
            }
            CommentCache[_base + "|" + episodeId] = new CommentCacheEntry
            {
                Result = result,
                StoredUtc = DateTime.UtcNow
            };
#endif
        }

        /// <summary>
        /// Comments for an episode. Returns a List&lt;CommentDto&gt;, or a
        /// string when the server answers ASS text directly.
        /// </summary>
        public async Task<object> GetCommentsAsync(long episodeId, CancellationToken cancellationToken)
        {
            return await GetCommentsAsync(episodeId, cancellationToken, 60, true)
                .ConfigureAwait(false);
        }

        private async Task<object> GetCommentsAsync(long episodeId,
            CancellationToken cancellationToken, int timeoutSeconds, bool retryRateLimit)
        {
            object cached;
            if (TryGetCachedComments(episodeId, out cached))
            {
                _log("danmu_api comment " + episodeId + " served from cache");
                return cached;
            }

            var path = "/api/v2/comment/" + episodeId + "?format=json";
            var text = await RequestAsync("GET", path, null, timeoutSeconds, cancellationToken,
                isCommentRequest: retryRateLimit).ConfigureAwait(false);
            object result;
            if ((text ?? string.Empty).TrimStart().StartsWith("[Script Info]", StringComparison.Ordinal))
            {
                result = text;
            }
            else
            {
                var data = ParseJson<CommentResponse>(text);
                result = (object)(data != null && data.Comments != null
                    ? data.Comments
                    : new List<CommentDto>());
            }
            StoreCachedComments(episodeId, result);
            return result;
        }

        private static int CountComments(object result)
        {
            var ass = result as string;
            if (ass != null)
            {
                var count = 0;
                var idx = 0;
                while ((idx = ass.IndexOf("Dialogue:", idx, StringComparison.Ordinal)) >= 0)
                {
                    count++;
                    idx += "Dialogue:".Length;
                }
                return count;
            }
            var list = result as System.Collections.Generic.List<CommentDto>;
            return list != null ? list.Count : 0;
        }

        /// <summary>How many danmu comments an episode has, without
        /// building anything. Used to show per-platform counts in
        /// Emby's subtitle search and to pick the most-commented
        /// source for automatic downloads.</summary>
        public async Task<int> GetCommentCountAsync(long episodeId, CancellationToken cancellationToken)
        {
            var result = await GetCommentsAsync(episodeId, cancellationToken).ConfigureAwait(false);
            return CountComments(result);
        }

        /// <summary>Count for display inside a subtitle search: one
        /// attempt, shorter timeout, NO 429 wait-and-retry (a count is
        /// decorative; stalling the whole search for it is how
        /// searches used to die). Served from the payload cache when
        /// possible.</summary>
        public async Task<int> GetCommentCountFastAsync(long episodeId,
            CancellationToken cancellationToken)
        {
            var result = await GetCommentsAsync(episodeId, cancellationToken, 40, false)
                .ConfigureAwait(false);
            return CountComments(result);
        }

        /// <summary>Raw Bilibili-format XML danmu for an episode, or null
        /// when the server does not answer XML.</summary>
        public async Task<string> GetCommentXmlAsync(long episodeId, CancellationToken cancellationToken)
        {
            try
            {
                var path = "/api/v2/comment/" + episodeId + "?format=xml";
                var text = await RequestAsync("GET", path, null, 60, cancellationToken,
                    isCommentRequest: true).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(text) && text.Contains("<i>"))
                {
                    return text;
                }
            }
            catch (DanmuApiException)
            {
                // XML is a bonus file; the ASS is the main deliverable.
            }
            return null;
        }
    }
}

#if DANMU_TEST_DOUBLE
    /// <summary>
    /// TEST-ONLY transport double (never compiled into releases):
    /// answers danmu_api requests from canned data so the plugin can
    /// be integration-tested inside a real Emby server in sandboxes
    /// where .NET processes cannot open direct TCP connections.
    /// Scenario: three sources for the same episode — tencent ep
    /// 16416 with 29 danmu, bilibili ep 20001 with 7, iqiyi ep 20002
    /// with 15. /match points at the LOW bilibili entry, so tests can
    /// prove the auto-download pipeline picks the most-commented
    /// source (tencent) instead of the first usable one.
    /// </summary>
    internal class TestDoubleHandler : HttpMessageHandler
    {
        private static string CommentsJson(int n)
        {
            var sb = new System.Text.StringBuilder("{\"count\":" + n + ",\"comments\":[");
            for (var i = 1; i <= n; i++)
            {
                if (i > 1) sb.Append(",");
                sb.Append("{\"cid\":").Append(i)
                  .Append(",\"p\":\"").Append(i * 2).Append(".000,1,16777215,0\"")
                  .Append(",\"m\":\"测试弹幕").Append(i).Append("\"}");
            }
            return sb.Append("]}").ToString();
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
        {
            var path = request.RequestUri.AbsolutePath;
            string json;
            if (path.EndsWith("/api/v2/search/episodes"))
            {
                json = "{\"success\":true,\"animes\":[" +
                       "{\"animeId\":20,\"animeTitle\":\"走马上任 from tencent\",\"typeDescription\":\"TV动画\",\"episodes\":[{\"episodeId\":16416,\"episodeTitle\":\"第8集\"}]}," +
                       "{\"animeId\":21,\"animeTitle\":\"走马上任 from bilibili\",\"typeDescription\":\"TV动画\",\"episodes\":[{\"episodeId\":20001,\"episodeTitle\":\"第8集\"}]}," +
                       "{\"animeId\":22,\"animeTitle\":\"走马上任 from iqiyi\",\"typeDescription\":\"TV动画\",\"episodes\":[{\"episodeId\":20002,\"episodeTitle\":\"第8集\"}]}]}";
            }
            else if (path.Contains("/api/v2/comment/16416"))
            {
                json = CommentsJson(29);
            }
            else if (path.Contains("/api/v2/comment/20001"))
            {
                json = CommentsJson(7);
            }
            else if (path.Contains("/api/v2/comment/20002"))
            {
                json = CommentsJson(15);
            }
            else if (path.Contains("/api/v2/comment/"))
            {
                json = CommentsJson(0);
            }
            else if (path.EndsWith("/api/v2/match"))
            {
                json = "{\"success\":true,\"isMatched\":true,\"matches\":[{\"episodeId\":20001," +
                       "\"animeId\":21,\"animeTitle\":\"走马上任 from bilibili\"," +
                       "\"episodeTitle\":\"第8集\",\"typeDescription\":\"TV动画\"}]}";
            }
            else
            {
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
            }

            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            });
        }
    }
#endif
