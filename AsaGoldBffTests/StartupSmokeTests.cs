using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using System.Net;

namespace AsaGoldBffTests
{
    /// <summary>
    /// Boots the real app in-process (no external services) to catch DI, configuration and Swagger regressions.
    /// </summary>
    public class StartupSmokeTests
    {
        private WebApplicationFactory<AsaGoldBff.Program> factory = null!;

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            factory = new WebApplicationFactory<AsaGoldBff.Program>();
        }

        [OneTimeTearDown]
        public void OneTimeTearDown()
        {
            factory.Dispose();
        }

        [Test]
        public async Task Swagger_ShouldBeGenerated()
        {
            var client = factory.CreateClient();
            var response = await client.GetAsync("/swagger/v1/swagger.json");
            var body = await response.Content.ReadAsStringAsync();
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
            Assert.That(body, Does.Contain("/api/v1/account"));
            Assert.That(body, Does.Contain("/ipfs/{hash}"));
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            var scheme = doc.RootElement.GetProperty("components").GetProperty("securitySchemes").GetProperty("oauth2");
            Assert.That(scheme.GetProperty("name").GetString(), Is.EqualTo("Authorization"));
            var account = doc.RootElement.GetProperty("paths").GetProperty("/api/v1/account").GetProperty("get");
            Assert.That(account.GetProperty("security").GetRawText(), Does.Contain("oauth2"));
        }

        private class StubHandler : HttpMessageHandler
        {
            public int Calls;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref Calls);
                var content = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes("{\"name\":\"Gold\"}"));
                content.Headers.TryAddWithoutValidation("Content-Type", "text/plain; charset=utf-8");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }
        }
        private class StubFactory : IHttpClientFactory
        {
            private readonly HttpMessageHandler handler;
            public StubFactory(HttpMessageHandler handler) { this.handler = handler; }
            public HttpClient CreateClient(string name) => new HttpClient(handler, false);
        }

        /// <summary>
        /// Regression: the response cache used to replay a response stored for a request without Origin, so browsers got no CORS header.
        /// </summary>
        [Test]
        public async Task Ipfs_ShouldSendCorsHeader_AlsoWhenServedFromResponseCache()
        {
            var handler = new StubHandler();
            using var stubbed = factory.WithWebHostBuilder(b => b.ConfigureServices(s =>
                s.AddSingleton<IHttpClientFactory>(new StubFactory(handler))));
            var client = stubbed.CreateClient();
            var hash = "Qm" + Guid.NewGuid().ToString("N");
            try
            {
                var first = await client.GetAsync($"/ipfs/{hash}");
                Assert.That(first.StatusCode, Is.EqualTo(HttpStatusCode.OK), await first.Content.ReadAsStringAsync());
                Assert.That(first.Content.Headers.ContentType!.MediaType, Is.EqualTo("application/json"));
                Assert.That(first.Headers.GetValues("Access-Control-Allow-Origin"), Is.EqualTo(new[] { "*" }));

                foreach (var origin in new[] { "https://testnet.asa.gold", "https://www.asa.gold", "https://unknown.example" })
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, $"/ipfs/{hash}");
                    request.Headers.Add("Origin", origin);
                    var response = await client.SendAsync(request);
                    Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                    Assert.That(response.Headers.GetValues("Access-Control-Allow-Origin"), Is.EqualTo(new[] { "*" }), origin);
                    Assert.That(response.Headers.Contains("Access-Control-Allow-Credentials"), Is.False);
                }

                var invalid = await client.GetAsync("/ipfs/Qm.not-a-hash");
                Assert.That(invalid.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
                Assert.That(invalid.Headers.CacheControl?.NoStore, Is.True);
            }
            finally
            {
                foreach (var file in Directory.Exists("ipfs") ? Directory.GetFiles("ipfs", hash + ".*") : Array.Empty<string>()) File.Delete(file);
            }
        }

        [Test]
        public async Task OtherEndpoints_ShouldKeepTheConfiguredCorsPolicy()
        {
            var client = factory.CreateClient();
            var allowed = new HttpRequestMessage(HttpMethod.Get, "/api/v1/account");
            allowed.Headers.Add("Origin", "https://www.asa.gold");
            Assert.That((await client.SendAsync(allowed)).Headers.GetValues("Access-Control-Allow-Origin"), Is.EqualTo(new[] { "https://www.asa.gold" }));

            var denied = new HttpRequestMessage(HttpMethod.Get, "/api/v1/account");
            denied.Headers.Add("Origin", "https://unknown.example");
            Assert.That((await client.SendAsync(denied)).Headers.Contains("Access-Control-Allow-Origin"), Is.False);
        }

        [Test]
        public async Task ProtectedEndpoint_ShouldRejectAnonymous()
        {
            var client = factory.CreateClient();
            var response = await client.GetAsync("/api/v1/account");
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        }
    }
}
