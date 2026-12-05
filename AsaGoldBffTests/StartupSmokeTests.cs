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

        private static string Arc14Header(Algorand.Algod.Model.Account account, string realm, string genesisHash)
        {
            var tx = new Algorand.Algod.Model.Transactions.PaymentTransaction()
            {
                Sender = account.Address,
                Receiver = account.Address,
                Amount = 0,
                Fee = 0,
                FirstValid = 1,
                LastValid = 1001,
                GenesisId = "mainnet-v1.0",
                GenesisHash = new Algorand.Digest(Convert.FromBase64String(genesisHash)),
                Note = System.Text.Encoding.ASCII.GetBytes(realm)
            };
            return "SigTx " + Convert.ToBase64String(Algorand.Utils.Encoder.EncodeToMsgPackOrdered(tx.Sign(account)));
        }

        private async Task<Microsoft.AspNetCore.Authentication.AuthenticateResult> Authenticate(string header)
        {
            using var scope = factory.Services.CreateScope();
            var context = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = scope.ServiceProvider };
            context.Request.Headers["Authorization"] = header;
            return await Microsoft.AspNetCore.Authentication.AuthenticationHttpContextExtensions.AuthenticateAsync(context);
        }

        /// <summary>
        /// Regression: with the Algorand2 package next to AlgorandAuthentication 2.x (built against Algorand4) the handler
        /// failed with MissingMethodException on every header, so each login ended with 401.
        /// </summary>
        [Test]
        public async Task Arc14Header_ShouldAuthenticateTheSigner()
        {
            _ = factory.CreateClient(); // boots the app
            var options = factory.Services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<AlgorandAuthentication.AlgorandAuthenticationOptions>>()
                .Get(AlgorandAuthentication.AlgorandAuthenticationHandler.ID);
            Assert.That(options.CheckExpiration, Is.False, "the test is offline: it must not need algod");
            var account = new Algorand.Algod.Model.Account();

            var valid = await Authenticate(Arc14Header(account, options.Realm, options.NetworkGenesisHash));
            Assert.That(valid.Succeeded, Is.True, valid.Failure?.ToString());
            Assert.That(valid.Principal!.Identity!.Name, Is.EqualTo(account.Address.EncodeAsString()));

            var wrongRealm = await Authenticate(Arc14Header(account, "Other#ARC14", options.NetworkGenesisHash));
            Assert.That(wrongRealm.Succeeded, Is.False);
            Assert.That(wrongRealm.Failure!.Message, Does.Contain("Wrong realm"));

            var wrongNetwork = await Authenticate(Arc14Header(account, options.Realm, "SGO1GKSzyE7IEPItTxCByw9x8FmnrCDexi9/cOUJOiI="));
            Assert.That(wrongNetwork.Succeeded, Is.False);
            Assert.That(wrongNetwork.Failure!.Message, Does.Contain("Invalid Network"));

            var forged = Arc14Header(account, options.Realm, options.NetworkGenesisHash);
            var other = Arc14Header(new Algorand.Algod.Model.Account(), options.Realm, options.NetworkGenesisHash);
            // signature of another account over the same kind of transaction
            var bytes = Convert.FromBase64String(forged.Substring(6));
            var otherBytes = Convert.FromBase64String(other.Substring(6));
            Array.Copy(otherBytes, 6, bytes, 6, 64);
            var tampered = await Authenticate("SigTx " + Convert.ToBase64String(bytes));
            Assert.That(tampered.Succeeded, Is.False);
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
