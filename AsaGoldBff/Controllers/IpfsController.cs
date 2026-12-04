using AsaGoldBff.Model.Config;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;

namespace AsaGoldBff.Controllers
{
    //[Authorize]
    [Route("ipfs")]
    public class IpfsController : ControllerBase
    {
        public const string HttpClientName = "ipfs";
        private const string PrivateSource = "private IPFS";
        private const int MaxFileBytes = 64 * 1024 * 1024;
        private const string MirrorSource = "git mirror";
        private static readonly Regex HashRegex = new Regex("^[A-Za-z0-9]{1,128}$", RegexOptions.Compiled);
        private static readonly Regex MirrorExtensionRegex = new Regex("^[a-z0-9]{1,10}$", RegexOptions.Compiled);
        private static readonly HttpClient DefaultHttpClient = new HttpClient() { Timeout = Timeout.InfiniteTimeSpan };
        // one download per hash, shared by all concurrent requests for it
        private static readonly ConcurrentDictionary<string, Lazy<Task<Model.Cache.Ipfs?>>> InFlight = new();

        private readonly ILogger<IpfsController> logger;
        private readonly IMemoryCache cache;
        private readonly IpfsOptions ipfsOptions;
        private readonly IHttpClientFactory? httpClientFactory;
        private readonly TimeSpan CacheTime = TimeSpan.FromDays(30);
        public string[] IpfsGateways { get; set; } = new string[] { "gateway.pinata.cloud", "ipfs.filebase.io", "4everland.io" }; // ipfs.io and dweb.link no longer serve plain HTTP clients; gw3.io answers 200 with a html page
        public IpfsController(IMemoryCache cache, ILogger<IpfsController> logger, IOptions<IpfsOptions> ipfsOptions, IHttpClientFactory? httpClientFactory = null)
        {
            this.logger = logger;
            this.cache = cache;
            this.ipfsOptions = ipfsOptions.Value;
            this.httpClientFactory = httpClientFactory;
            if (this.ipfsOptions.Gateways?.Length > 0)
            {
                IpfsGateways = this.ipfsOptions.Gateways;
            }
        }
        /// <summary>
        /// Returns the IPFS file
        /// 
        /// The file is loaded from the memory cache, the disk cache, or from whichever of the git mirror, the private IPFS node and the public IPFS gateways answers first.
        /// </summary>
        /// <returns></returns>
        [DisableCors] // public immutable content: the action always allows any origin, also when the response is replayed from the response cache
        [ResponseCache(Duration = 1000000)]
        [HttpGet("{hash}")]
        public async Task<IActionResult> Get(string hash)
        {
            if (HttpContext != null)
            {
                Response.Headers["Access-Control-Allow-Origin"] = "*";
            }
            if (string.IsNullOrEmpty(hash) || !HashRegex.IsMatch(hash))
            {
                return Error(400, "Invalid IPFS hash");
            }

            if (cache.TryGetValue(hash, out var cached) && cached is Model.Cache.Ipfs typed && typed.Data?.Length > 0)
            {
                return ToFile(typed);
            }

            var fromDisk = ReadFromDisk(hash);
            if (fromDisk != null)
            {
                cache.Set(hash, fromDisk, CacheTime);
                return ToFile(fromDisk);
            }

            var lazy = InFlight.GetOrAdd(hash, h => new Lazy<Task<Model.Cache.Ipfs?>>(() => LoadFromNetworkAsync(h)));
            Model.Cache.Ipfs? file;
            try
            {
                file = await lazy.Value;
            }
            finally
            {
                InFlight.TryRemove(new KeyValuePair<string, Lazy<Task<Model.Cache.Ipfs?>>>(hash, lazy));
            }
            if (file == null)
            {
                return Error(404, "Not found");
            }
            return ToFile(file);
        }

        private static IActionResult ToFile(Model.Cache.Ipfs file)
        {
            return new FileStreamResult(new MemoryStream(file.Data), file.ContentType);
        }

        private IActionResult Error(int status, string message)
        {
            if (HttpContext != null)
            {
                // never let an error be cached for the lifetime of an immutable file
                Response.Headers["Cache-Control"] = "no-store";
            }
            return Problem(detail: message, statusCode: status, title: message);
        }

        private Model.Cache.Ipfs? ReadFromDisk(string hash)
        {
            try
            {
                if (!System.IO.File.Exists($"ipfs/{hash}.data")) return null;
                if (!System.IO.File.Exists($"ipfs/{hash}.content-type")) return null;
                var bytes = System.IO.File.ReadAllBytes($"ipfs/{hash}.data");
                var stored = System.IO.File.ReadAllText($"ipfs/{hash}.content-type");
                // entries written by older versions may be empty, have no content type or hold a gateway error page
                var contentType = ResolveContentType(bytes, stored);
                if (contentType == null) return null;
                return new Model.Cache.Ipfs() { ContentType = contentType, Data = bytes };
            }
            catch (Exception ex)
            {
                logger.LogError(ex.Message);
                return null;
            }
        }

        private async Task WriteToDiskAsync(string hash, Model.Cache.Ipfs file)
        {
            try
            {
                System.IO.Directory.CreateDirectory("ipfs");
                var tmp = $"ipfs/{hash}.{Guid.NewGuid():N}.tmp";
                await System.IO.File.WriteAllTextAsync($"ipfs/{hash}.content-type", file.ContentType);
                await System.IO.File.WriteAllBytesAsync(tmp, file.Data);
                System.IO.File.Move(tmp, $"ipfs/{hash}.data", true);
            }
            catch (Exception ex)
            {
                logger.LogError(ex.Message);
            }
        }

        /// <summary>
        /// Asks all sources at once and returns the first successful answer.
        /// </summary>
        private async Task<Model.Cache.Ipfs?> LoadFromNetworkAsync(string hash)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(ipfsOptions.TimeoutSeconds > 0 ? ipfsOptions.TimeoutSeconds : 30));
            var tasks = new List<Task<(Model.Cache.Ipfs? File, string Source)>>();

            if (!string.IsNullOrEmpty(ipfsOptions.GitHubUrl))
            {
                tasks.Add(FetchFromMirrorAsync(hash, cts.Token));
            }
            var hasCredentials = !string.IsNullOrEmpty(ipfsOptions.User) && !string.IsNullOrEmpty(ipfsOptions.Password);
            AuthenticationHeaderValue? auth = hasCredentials
                ? new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ipfsOptions.User}:{ipfsOptions.Password}")))
                : null;
            if (!string.IsNullOrEmpty(ipfsOptions.IpfsUrl) && auth != null)
            {
                tasks.Add(FetchAsync(PrivateSource, $"{ipfsOptions.IpfsUrl.TrimEnd('/')}/ipfs/{hash}", auth, cts.Token));
            }
            foreach (var gateway in IpfsGateways)
            {
                tasks.Add(FetchAsync(gateway, $"https://{gateway}/ipfs/{hash}", null, cts.Token));
            }

            Model.Cache.Ipfs? file = null;
            var source = "";
            while (tasks.Count > 0)
            {
                var done = await Task.WhenAny(tasks);
                tasks.Remove(done);
                var result = await done;
                if (result.File != null)
                {
                    file = result.File;
                    source = result.Source;
                    break;
                }
            }
            cts.Cancel();
            if (file == null)
            {
                logger.LogWarning($"IPFS file {hash} not found in any source");
                return null;
            }
            logger.LogInformation($"IPFS file {hash} loaded from {source}");

            cache.Set(hash, file, CacheTime);
            await WriteToDiskAsync(hash, file);

            if (source != PrivateSource && !string.IsNullOrEmpty(ipfsOptions.ApiUrl) && auth != null)
            {
                // do not make the caller wait for the pin
                _ = PinAsync(hash, file, auth);
            }
            return file;
        }

        /// <summary>
        /// The git mirror stores each file with the extension of its type, so it is loaded in two steps:
        /// the descriptor {hash}.meta.json (file name, content type, sha256) and then the file it names.
        /// </summary>
        private async Task<(Model.Cache.Ipfs? File, string Source)> FetchFromMirrorAsync(string hash, CancellationToken cancellationToken)
        {
            var baseUrl = ipfsOptions.GitHubUrl.TrimEnd('/');
            var meta = await FetchAsync(MirrorSource, $"{baseUrl}/{hash}.meta.json", null, cancellationToken);
            if (meta.File == null) return (null, MirrorSource);

            string? fileName, contentType, sha256;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(meta.File.Data);
                fileName = GetString(doc.RootElement, "file");
                contentType = GetString(doc.RootElement, "contentType");
                sha256 = GetString(doc.RootElement, "sha256");
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException || ex is InvalidOperationException)
            {
                logger.LogWarning($"{MirrorSource}: descriptor of {hash} is not valid");
                return (null, MirrorSource);
            }
            // the data file is {hash}.{ext}; nothing else from the descriptor may reach the url
            if (fileName == null || !fileName.StartsWith(hash + ".", StringComparison.Ordinal) || !MirrorExtensionRegex.IsMatch(fileName.Substring(hash.Length + 1)))
            {
                logger.LogWarning($"{MirrorSource}: descriptor of {hash} names an invalid file");
                return (null, MirrorSource);
            }

            var data = await FetchAsync(MirrorSource, $"{baseUrl}/{fileName}", null, cancellationToken);
            if (data.File == null) return (null, MirrorSource);
            if (!string.IsNullOrEmpty(sha256) && Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(data.File.Data)) != sha256)
            {
                logger.LogWarning($"{MirrorSource}: content of {fileName} does not match its descriptor");
                return (null, MirrorSource);
            }
            var mediaType = contentType?.Split(';')[0].Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(mediaType) && mediaType != "text/html" && mediaType != "application/xhtml+xml" && MediaTypeHeaderValue.TryParse(mediaType, out _))
            {
                data.File.ContentType = mediaType;
            }
            return data;
        }

        private static string? GetString(System.Text.Json.JsonElement element, string name)
        {
            return element.ValueKind == System.Text.Json.JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String
                ? value.GetString()
                : null;
        }

        private HttpClient GetHttpClient() => httpClientFactory?.CreateClient(HttpClientName) ?? DefaultHttpClient;

        private async Task<(Model.Cache.Ipfs? File, string Source)> FetchAsync(string source, string url, AuthenticationHeaderValue? auth, CancellationToken cancellationToken)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
                if (auth != null) request.Headers.Authorization = auth;
                using var response = await GetHttpClient().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    logger.LogInformation($"{source}: request not successful {(int)response.StatusCode}");
                    return (null, source);
                }
                if (response.Content.Headers.ContentLength > MaxFileBytes)
                {
                    logger.LogWarning($"{source}: file is too large");
                    return (null, source);
                }
                using var buffer = new MemoryStream();
                using (var stream = await response.Content.ReadAsStreamAsync(cancellationToken))
                {
                    var chunk = new byte[81920];
                    int read;
                    while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
                    {
                        if (buffer.Length + read > MaxFileBytes)
                        {
                            logger.LogWarning($"{source}: file is too large");
                            return (null, source);
                        }
                        buffer.Write(chunk, 0, read);
                    }
                }
                var bytes = buffer.ToArray();
                var contentType = ResolveContentType(bytes, response.Content.Headers.ContentType?.MediaType);
                if (contentType == null)
                {
                    logger.LogInformation($"{source}: empty or html response ignored");
                    return (null, source);
                }
                return (new Model.Cache.Ipfs() { ContentType = contentType, Data = bytes }, source);
            }
            catch (OperationCanceledException)
            {
                return (null, source);
            }
            catch (Exception ex)
            {
                logger.LogError($"{source}: {ex.Message}");
                return (null, source);
            }
        }

        private async Task PinAsync(string hash, Model.Cache.Ipfs file, AuthenticationHeaderValue auth)
        {
            try
            {
                logger.LogInformation($"Pinning to private IPFS {ipfsOptions.ApiUrl}/api/v0/add");
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                using var request = new HttpRequestMessage(HttpMethod.Post, $"{ipfsOptions.ApiUrl.TrimEnd('/')}/api/v0/add");
                request.Headers.Authorization = auth;
                using var form = new MultipartFormDataContent();
                var content = new ByteArrayContent(file.Data);
                content.Headers.ContentType = MediaTypeHeaderValue.Parse(file.ContentType);
                form.Add(content, "file", hash);
                request.Content = form;
                using var response = await GetHttpClient().SendAsync(request, cts.Token);
                if (response.IsSuccessStatusCode)
                {
                    logger.LogInformation($"Successfully pinned {hash} to private IPFS");
                }
                else
                {
                    logger.LogWarning($"Failed to pin {hash} to private IPFS: {response.StatusCode}");
                }
            }
            catch (Exception ex)
            {
                logger.LogError($"Error pinning to private IPFS: {ex.Message}");
            }
        }

        /// <summary>
        /// Content type of the file, detected from the content where possible (the git mirror serves everything as text/plain).
        /// Returns null for content which must not be served: an empty body or a html page (a gateway error page).
        /// </summary>
        public static string? ResolveContentType(byte[]? data, string? declared)
        {
            if (data == null || data.Length == 0) return null;
            if (StartsWith(data, 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A)) return "image/png";
            if (StartsWith(data, 0xFF, 0xD8, 0xFF)) return "image/jpeg";
            if (StartsWith(data, 0x47, 0x49, 0x46, 0x38)) return "image/gif";
            if (StartsWith(data, 0x25, 0x50, 0x44, 0x46, 0x2D)) return "application/pdf";
            if (data.Length >= 12 && StartsWith(data, 0x52, 0x49, 0x46, 0x46) && data[8] == 0x57 && data[9] == 0x45 && data[10] == 0x42 && data[11] == 0x50) return "image/webp";

            var start = 0;
            if (StartsWith(data, 0xEF, 0xBB, 0xBF)) start = 3;
            while (start < data.Length && (data[start] == 0x20 || data[start] == 0x09 || data[start] == 0x0A || data[start] == 0x0D)) start++;
            if (start < data.Length && (data[start] == (byte)'{' || data[start] == (byte)'['))
            {
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(data.AsMemory(start));
                    return "application/json";
                }
                catch (System.Text.Json.JsonException)
                {
                }
            }
            if (start < data.Length && data[start] == (byte)'<')
            {
                var head = Encoding.ASCII.GetString(data, start, Math.Min(256, data.Length - start)).ToLowerInvariant();
                if (head.StartsWith("<!doctype html") || head.StartsWith("<html")) return null;
                if (head.Contains("<svg")) return "image/svg+xml";
            }

            var mediaType = declared?.Split(';')[0].Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(mediaType)) return "application/octet-stream";
            if (mediaType == "text/html" || mediaType == "application/xhtml+xml") return null;
            if (!MediaTypeHeaderValue.TryParse(mediaType, out _)) return "application/octet-stream";
            return mediaType;
        }

        private static bool StartsWith(byte[] data, params byte[] prefix)
        {
            if (data.Length < prefix.Length) return false;
            for (var i = 0; i < prefix.Length; i++)
            {
                if (data[i] != prefix[i]) return false;
            }
            return true;
        }
    }
}
