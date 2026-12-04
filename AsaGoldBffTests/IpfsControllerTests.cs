using AsaGoldBff.Controllers;
using AsaGoldBff.Model.Cache;
using AsaGoldBff.Model.Config;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using NUnit.Framework;
using System.Collections.Concurrent;
using System.Net;
using System.Text;

namespace AsaGoldBffTests
{
    /// <summary>
    /// No test here touches the network: all outbound requests go to <see cref="FakeHandler"/>.
    /// </summary>
    [TestFixture]
    [NonParallelizable] // the disk cache is relative to the current directory
    public class IpfsControllerTests
    {
        private const string GitHub = "https://mirror.test/ipfs-branch";
        private static readonly byte[] Png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3 };
        private static readonly byte[] Json = Encoding.UTF8.GetBytes("{\"name\":\"Gold coin\"}");

        private MemoryCache _cache = null!;
        private IpfsOptions _ipfsOptions = null!;
        private FakeHandler _handler = null!;
        private string _dir = null!;
        private string _previousDir = null!;

        private class FakeHandler : HttpMessageHandler
        {
            public ConcurrentQueue<HttpRequestMessage> Requests { get; } = new();
            public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Responder { get; set; } =
                (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Requests.Enqueue(request);
                return Responder(request, cancellationToken);
            }
        }
        private class FakeFactory : IHttpClientFactory
        {
            private readonly HttpMessageHandler handler;
            public FakeFactory(HttpMessageHandler handler) { this.handler = handler; }
            public HttpClient CreateClient(string name) => new HttpClient(handler, false) { Timeout = Timeout.InfiniteTimeSpan };
        }

        private static HttpResponseMessage Ok(byte[] body, string contentType)
        {
            var content = new ByteArrayContent(body);
            content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }

        private static string Meta(string file, string contentType, byte[] content, string? sha256 = null)
        {
            sha256 ??= Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(content));
            return System.Text.Json.JsonSerializer.Serialize(new { file, contentType, size = content.Length, sha256 });
        }

        /// <summary>The git mirror answers with the descriptor and the file it names, everything else is not found</summary>
        private void MirrorHas(string hash, string meta, string file, byte[] content)
        {
            _handler.Responder = (request, _) =>
            {
                var url = request.RequestUri!.ToString();
                if (url == $"{GitHub}/{hash}.meta.json") return Task.FromResult(Ok(Encoding.UTF8.GetBytes(meta), "text/plain; charset=utf-8"));
                if (url == $"{GitHub}/{file}") return Task.FromResult(Ok(content, "text/plain; charset=utf-8"));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            };
        }

        private static string NewHash() => "Qm" + Guid.NewGuid().ToString("N");

        [SetUp]
        public void Setup()
        {
            _previousDir = Directory.GetCurrentDirectory();
            _dir = Path.Combine(Path.GetTempPath(), "ipfs-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            Directory.SetCurrentDirectory(_dir);

            _cache = new MemoryCache(new MemoryCacheOptions());
            _handler = new FakeHandler();
            _ipfsOptions = new IpfsOptions
            {
                IpfsUrl = "https://private.test",
                ApiUrl = "https://private-api.test",
                User = "ipfsuser",
                Password = "",
                GitHubUrl = GitHub,
                Gateways = new[] { "gateway1.test", "gateway2.test" },
                TimeoutSeconds = 5
            };
        }

        [TearDown]
        public void TearDown()
        {
            _cache.Dispose();
            _handler.Dispose();
            Directory.SetCurrentDirectory(_previousDir);
            try { Directory.Delete(_dir, true); } catch (IOException) { }
        }

        private IpfsController CreateController(bool withHttpContext = false)
        {
            var controller = new IpfsController(_cache, Mock.Of<ILogger<IpfsController>>(), Options.Create(_ipfsOptions), new FakeFactory(_handler));
            if (withHttpContext)
            {
                controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
            }
            return controller;
        }

        [Test]
        public async Task Get_ShouldReturnFileFromCache_WhenAvailable()
        {
            var hash = NewHash();
            _cache.Set(hash, new Ipfs { ContentType = "application/json", Data = new byte[] { 1, 2, 3 } });

            var result = await CreateController().Get(hash);

            Assert.That(result, Is.InstanceOf<FileStreamResult>());
            Assert.That(((FileStreamResult)result).ContentType, Is.EqualTo("application/json"));
            Assert.That(_handler.Requests, Is.Empty);
        }

        [Test]
        public async Task Get_ShouldReturnFileFromDisk_AndPopulateCache()
        {
            var hash = NewHash();
            Directory.CreateDirectory("ipfs");
            File.WriteAllBytes($"ipfs/{hash}.data", Png);
            File.WriteAllText($"ipfs/{hash}.content-type", "image/png");

            var result = await CreateController().Get(hash);

            Assert.That(result, Is.InstanceOf<FileStreamResult>());
            Assert.That(((FileStreamResult)result).ContentType, Is.EqualTo("image/png"));
            Assert.That(_cache.TryGetValue(hash, out Ipfs? cached), Is.True);
            Assert.That(cached!.Data, Is.EqualTo(Png));
            Assert.That(_handler.Requests, Is.Empty);
        }

        [Test]
        public async Task Get_ShouldRepairDiskEntryWithoutContentType()
        {
            // older versions wrote an empty content type when the gateway did not send one
            var hash = NewHash();
            Directory.CreateDirectory("ipfs");
            File.WriteAllBytes($"ipfs/{hash}.data", Png);
            File.WriteAllText($"ipfs/{hash}.content-type", "");

            var result = await CreateController().Get(hash);

            Assert.That(((FileStreamResult)result).ContentType, Is.EqualTo("image/png"));
        }

        [Test]
        public async Task Get_ShouldLoadFromGitMirror_DetectContentType_AndCache()
        {
            var hash = NewHash();
            MirrorHas(hash, Meta($"{hash}.png", "image/png", Png), $"{hash}.png", Png);

            var result = await CreateController().Get(hash);

            // two steps: the descriptor, then the file it names
            Assert.That(_handler.Requests.Where(r => r.RequestUri!.Host == "mirror.test").Select(r => r.RequestUri!.ToString()),
                Is.EqualTo(new[] { $"{GitHub}/{hash}.meta.json", $"{GitHub}/{hash}.png" }));

            Assert.That(result, Is.InstanceOf<FileStreamResult>());
            Assert.That(((FileStreamResult)result).ContentType, Is.EqualTo("image/png"));
            Assert.That(_cache.TryGetValue(hash, out Ipfs? cached), Is.True);
            Assert.That(cached!.Data, Is.EqualTo(Png));
            Assert.That(File.ReadAllBytes($"ipfs/{hash}.data"), Is.EqualTo(Png));
            Assert.That(File.ReadAllText($"ipfs/{hash}.content-type"), Is.EqualTo("image/png"));
        }

        [Test]
        public async Task Get_ShouldUseContentTypeOfMirrorDescriptor()
        {
            var hash = NewHash();
            var text = Encoding.UTF8.GetBytes("# readme");
            MirrorHas(hash, Meta($"{hash}.md", "text/markdown", text), $"{hash}.md", text);

            var result = await CreateController().Get(hash);

            Assert.That(((FileStreamResult)result).ContentType, Is.EqualTo("text/markdown"));
        }

        [Test]
        public async Task Get_ShouldRejectMirrorFileWhichDoesNotMatchItsDescriptor()
        {
            var hash = NewHash();
            MirrorHas(hash, Meta($"{hash}.png", "image/png", Png, Convert.ToBase64String(new byte[32])), $"{hash}.png", Png);

            var result = await CreateController().Get(hash);

            Assert.That(((ObjectResult)result).StatusCode, Is.EqualTo(404));
            Assert.That(_cache.TryGetValue(hash, out _), Is.False);
        }

        [TestCase("../../other-repo/main/file.png")]
        [TestCase("otherhash.png")]
        [TestCase("{0}.png/../x")]
        [TestCase("{0}.")]
        [TestCase("{0}")]
        public async Task Get_ShouldNotFollowInvalidFileNameOfMirrorDescriptor(string file)
        {
            var hash = NewHash();
            file = file.Replace("{0}", hash);
            _handler.Responder = (request, _) => Task.FromResult(
                request.RequestUri!.Host == "mirror.test" ? Ok(Encoding.UTF8.GetBytes(Meta(file, "image/png", Png)), "text/plain") : new HttpResponseMessage(HttpStatusCode.NotFound));

            var result = await CreateController().Get(hash);

            Assert.That(((ObjectResult)result).StatusCode, Is.EqualTo(404));
            Assert.That(_handler.Requests.Count(r => r.RequestUri!.Host == "mirror.test"), Is.EqualTo(1));
        }

        [Test]
        public async Task Get_ShouldReturnFastestSuccessfulSource()
        {
            var hash = NewHash();
            var slowCancelled = new TaskCompletionSource<bool>();
            _handler.Responder = async (request, ct) =>
            {
                var host = request.RequestUri!.Host;
                if (host == "gateway2.test") return Ok(Json, "application/json");
                if (host == "gateway1.test") return new HttpResponseMessage(HttpStatusCode.NotFound); // a fast failure must not win
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                }
                catch (OperationCanceledException)
                {
                    slowCancelled.TrySetResult(true);
                    throw;
                }
                return Ok(Png, "image/png");
            };

            var watch = System.Diagnostics.Stopwatch.StartNew();
            var result = await CreateController().Get(hash);

            Assert.That(((FileStreamResult)result).ContentType, Is.EqualTo("application/json"));
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(4)));
            // the slower source is not left running
            Assert.That(await Task.WhenAny(slowCancelled.Task, Task.Delay(2000)), Is.SameAs(slowCancelled.Task));
        }

        [Test]
        public async Task Get_ShouldQueryPrivateNodeOnlyWithCredentials()
        {
            var hash = NewHash();
            await CreateController().Get(hash);
            Assert.That(_handler.Requests.Select(r => r.RequestUri!.Host), Is.EquivalentTo(new[] { "mirror.test", "gateway1.test", "gateway2.test" }));

            _ipfsOptions.Password = "secret";
            _handler.Requests.Clear();
            _handler.Responder = (request, _) => Task.FromResult(
                request.RequestUri!.Host == "private.test" ? Ok(Json, "application/json") : new HttpResponseMessage(HttpStatusCode.NotFound));

            var result = await CreateController().Get(hash);

            Assert.That(result, Is.InstanceOf<FileStreamResult>());
            var privateRequest = _handler.Requests.Single(r => r.RequestUri!.Host == "private.test");
            Assert.That(privateRequest.Headers.Authorization!.Scheme, Is.EqualTo("Basic"));
            // content which came from the private node is not pinned back to it
            await Task.Delay(100);
            Assert.That(_handler.Requests.Any(r => r.RequestUri!.Host == "private-api.test"), Is.False);
        }

        [Test]
        public async Task Get_ShouldReturn404WithoutCaching_WhenNoSourceHasTheFile()
        {
            var hash = NewHash();

            var result = await CreateController(true).Get(hash);

            Assert.That(result, Is.InstanceOf<ObjectResult>());
            Assert.That(((ObjectResult)result).StatusCode, Is.EqualTo(404));
            Assert.That(_cache.TryGetValue(hash, out _), Is.False);
            Assert.That(File.Exists($"ipfs/{hash}.data"), Is.False);
        }

        [Test]
        public async Task Get_ShouldIgnoreHtmlErrorPages()
        {
            var hash = NewHash();
            _handler.Responder = (_, _) => Task.FromResult(Ok(Encoding.UTF8.GetBytes("<!DOCTYPE html><html><body>504</body></html>"), "text/html"));

            var result = await CreateController().Get(hash);

            Assert.That(((ObjectResult)result).StatusCode, Is.EqualTo(404));
            Assert.That(_cache.TryGetValue(hash, out _), Is.False);
        }

        [TestCase("..%2F..%2Fappsettings")]
        [TestCase("../appsettings")]
        [TestCase("Qm.abc")]
        [TestCase("Qm abc")]
        [TestCase("")]
        public async Task Get_ShouldRejectInvalidHash(string hash)
        {
            var result = await CreateController(true).Get(hash);

            Assert.That(((ObjectResult)result).StatusCode, Is.EqualTo(400));
            Assert.That(_handler.Requests, Is.Empty);
            Assert.That(Directory.Exists("ipfs"), Is.False);
        }

        [Test]
        public async Task Get_ShouldAllowAnyOrigin_AndNotCacheErrors()
        {
            var hash = NewHash();
            _cache.Set(hash, new Ipfs { ContentType = "application/json", Data = Json });

            var controller = CreateController(true);
            await controller.Get(hash);
            Assert.That(controller.Response.Headers["Access-Control-Allow-Origin"].ToString(), Is.EqualTo("*"));

            controller = CreateController(true);
            await controller.Get(NewHash());
            Assert.That(controller.Response.Headers["Access-Control-Allow-Origin"].ToString(), Is.EqualTo("*"));
            Assert.That(controller.Response.Headers["Cache-Control"].ToString(), Is.EqualTo("no-store"));
        }

        [Test]
        public void ResolveContentType_ShouldDetectKnownFormats()
        {
            Assert.Multiple(() =>
            {
                Assert.That(IpfsController.ResolveContentType(Png, "text/plain"), Is.EqualTo("image/png"));
                Assert.That(IpfsController.ResolveContentType(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, null), Is.EqualTo("image/jpeg"));
                Assert.That(IpfsController.ResolveContentType(Json, "text/plain; charset=utf-8"), Is.EqualTo("application/json"));
                Assert.That(IpfsController.ResolveContentType(Encoding.UTF8.GetBytes("hello"), "text/plain; charset=utf-8"), Is.EqualTo("text/plain"));
                Assert.That(IpfsController.ResolveContentType(new byte[] { 1, 2, 3 }, null), Is.EqualTo("application/octet-stream"));
                Assert.That(IpfsController.ResolveContentType(new byte[] { 1, 2, 3 }, ""), Is.EqualTo("application/octet-stream"));
                Assert.That(IpfsController.ResolveContentType(Array.Empty<byte>(), "image/png"), Is.Null);
                Assert.That(IpfsController.ResolveContentType(Encoding.UTF8.GetBytes("<html></html>"), "text/plain"), Is.Null);
                Assert.That(IpfsController.ResolveContentType(Encoding.UTF8.GetBytes("oops"), "text/html; charset=utf-8"), Is.Null);
            });
        }
    }
}
