using System.Net;

namespace RutubeBrowserClient.Tests;

public sealed class BrowserCookieRefreshTests
{
    private const string RefreshPath = "/multipass/api/v3/accounts/token/";

    [Fact]
    public async Task Cookie_rotation_is_persisted_even_when_optional_refresh_body_is_not_json()
    {
        var store = new MemorySessionStore(CookieSession());
        var handler = new RecordingHandler((request, _) =>
        {
            if (request.Uri.AbsolutePath != RefreshPath)
                return Task.FromResult(TestData.Json(TestData.Fixture("identity.json")));
            var response = new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("<html>OK</html>") };
            response.Headers.TryAddWithoutValidation("Set-Cookie", new[]
            {
                "jwt=cookie-access; Domain=.studio.test; Path=/; Max-Age=3600; Secure; HttpOnly",
                "refreshToken=cookie-rotated; Domain=.studio.test; Path=/; Max-Age=31536000; Secure; HttpOnly"
            });
            return Task.FromResult(response);
        });
        await using var client = TestData.Client(handler, store: store);
        await client.Identity.GetAsync();
        Assert.Equal("cookie-access", store.Session!.AccessToken);
        Assert.Equal("cookie-rotated", store.Session.RefreshToken);
        Assert.True(store.SaveCount >= 1);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Caller_cancellation_remains_cancellation_and_never_submits_live_command()
    {
        using var cts = new CancellationTokenSource();
        var handler = new RecordingHandler(async (_, ct) =>
        {
            cts.Cancel();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return TestData.Json("{}");
        });
        await using var client = TestData.Client(handler, store: new MemorySessionStore(CookieSession()));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.Live.FinishAsync("existing-live", cts.Token));
        Assert.Equal(RefreshPath, Assert.Single(handler.Requests).Uri.AbsolutePath);
    }

    [Fact]
    public async Task Refresh_errors_redact_provider_echoed_token_including_inner_exception()
    {
        const string token = "eyJhbGciOiJIUzI1NiJ9.eyJzZWNyZXQiOiJyZWZyZXNoIn0.abcdefghijklmnopqrstuv";
        var handler = new RecordingHandler((_, _) => Task.FromResult(TestData.Json(
            "{\"message\":\"Token mismatch error. Token: " + token + "\"}", HttpStatusCode.BadRequest)));
        await using var client = TestData.Client(handler, store: new MemorySessionStore(CookieSession()));
        var error = await Assert.ThrowsAsync<RutubeApiException>(() => client.Identity.GetAsync());
        Assert.DoesNotContain(token, error.ToString());
        Assert.Contains("[REDACTED]", error.ToString());
        Assert.DoesNotContain(token, SafeText.Sanitize("unlabelled credential " + token));
    }

    [Fact]
    public async Task Legacy_cookie_only_export_refreshes_before_read_and_persists_rotated_cookie_expiry()
    {
        var session = CookieSession();
        // Exercise the same portable format already stored by Hub before this fix.
        session = RutubeSessionSerializer.FromBase64(RutubeSessionSerializer.ToBase64(session));
        Assert.Equal("expired-jwt", session.AccessToken);
        Assert.Equal("cookie-refresh", session.RefreshToken);
        var store = new MemorySessionStore(session);
        var handler = new RecordingHandler((request, _) =>
        {
            if (request.Uri.AbsolutePath == RefreshPath)
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal("https://studio.test" + RefreshPath, request.Uri.AbsoluteUri);
                Assert.Empty(request.Body);
                Assert.False(request.Headers.ContainsKey("Authorization"));
                Assert.Contains("refreshToken=cookie-refresh", request.Headers["Cookie"]);
                Assert.DoesNotContain("jwt=expired-jwt", request.Headers["Cookie"]);
                Assert.Equal("csrf-secret", request.Headers["X-CSRFToken"]);
                // Passport's response-body access token need not be the browser JWT.
                var response = TestData.Json("""{"access_token":"passport-token","refresh_token":"body-refresh","expires_in":31536000}""", HttpStatusCode.Created);
                response.Headers.TryAddWithoutValidation("Set-Cookie", new[]
                {
                    "jwt=fresh-jwt; Domain=.studio.test; Path=/; Max-Age=3600; Secure; HttpOnly",
                    "refreshToken=rotated-refresh; Domain=.studio.test; Path=/; Max-Age=31536000; Secure; HttpOnly"
                });
                return Task.FromResult(response);
            }
            Assert.Contains("jwt=fresh-jwt", request.Headers["Cookie"]);
            Assert.Contains("refreshToken=rotated-refresh", request.Headers["Cookie"]);
            return Task.FromResult(TestData.Json(TestData.Fixture("identity.json")));
        });
        await using (var client = TestData.Client(handler, store: store))
            Assert.Equal("owner-42", (await client.Identity.GetAsync()).AccountId);

        Assert.Equal(2, handler.Requests.Count);
        var restored = RutubeSessionSerializer.FromBase64(RutubeSessionSerializer.ToBase64(store.Session!));
        Assert.Equal("rotated-refresh", restored.RefreshToken);
        Assert.Equal("fresh-jwt", restored.AccessToken);
        Assert.True(restored.AccessTokenExpiresAt < DateTimeOffset.UtcNow.AddHours(2));
        Assert.False(restored.Cookies.Single(x => x.Name == "jwt").IsExpired);
        Assert.True(restored.Cookies.Single(x => x.Name == "refreshToken").ExpiresAtUnix >
                    DateTimeOffset.UtcNow.AddMonths(11).ToUnixTimeSeconds());
        var reloaded = new RecordingHandler((request, _) =>
        {
            Assert.NotEqual(RefreshPath, request.Uri.AbsolutePath);
            Assert.Contains("jwt=fresh-jwt", request.Headers["Cookie"]);
            return Task.FromResult(TestData.Json(TestData.Fixture("identity.json")));
        });
        await using var restarted = TestData.Client(reloaded, store: new MemorySessionStore(restored));
        await restarted.Identity.GetAsync();
        Assert.Single(reloaded.Requests);
    }

    [Fact]
    public async Task Visitor_forbidden_refreshes_once_without_interactive_login()
    {
        var session = CookieSession();
        session.Cookies.Single(x => x.Name == "jwt").ExpiresAtUnix = null;
        var handler = new RecordingHandler((request, _) => Task.FromResult(
            request.Uri.AbsolutePath == RefreshPath ? FreshTokens() :
            request.Headers.GetValueOrDefault("Authorization") == "Bearer fresh-jwt"
                ? TestData.Json(TestData.Fixture("identity.json"))
                : TestData.Json("{}", HttpStatusCode.Forbidden)));
        await using var client = TestData.Client(handler, store: new MemorySessionStore(session));

        await client.EnsureAuthenticatedAsync();

        Assert.Equal(3, handler.Requests.Count);
        Assert.Single(handler.Requests, x => x.Uri.AbsolutePath == RefreshPath);
    }

    [Fact]
    public async Task Forbidden_live_mutation_is_never_refreshed_or_replayed()
    {
        var handler = new RecordingHandler((_, _) => Task.FromResult(TestData.Json("{}", HttpStatusCode.Forbidden)));
        await using var client = TestData.Client(handler);
        var error = await Assert.ThrowsAsync<RutubeApiException>(() => client.Live.FinishAsync("existing-live"));
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    public async Task Rejected_refresh_does_not_loop_or_open_a_browser_for_direct_reads(int refreshStatus)
    {
        var handler = new RecordingHandler((request, _) => Task.FromResult(TestData.Json("{}",
            request.Uri.AbsolutePath == RefreshPath ? (HttpStatusCode)refreshStatus : HttpStatusCode.Unauthorized)));
        await using var client = TestData.Client(handler, store: new MemorySessionStore(CookieSession()));
        var error = await Assert.ThrowsAsync<RutubeApiException>(() => client.Identity.GetAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Single(handler.Requests, x => x.Uri.AbsolutePath == RefreshPath);
    }

    [Fact]
    public async Task Temporary_refresh_failure_is_not_misreported_as_expired_authorization()
    {
        var handler = new RecordingHandler((_, _) => Task.FromResult(TestData.Json("{}", HttpStatusCode.ServiceUnavailable)));
        await using var client = TestData.Client(handler, store: new MemorySessionStore(CookieSession()));
        var error = await Assert.ThrowsAsync<RutubeApiException>(() => client.Identity.GetAsync());
        Assert.Equal("auth.refresh", error.Operation);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
        Assert.True(error.IsTransient);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Refresh_timeout_is_bounded_and_does_not_submit_original_mutation()
    {
        var handler = new RecordingHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return TestData.Json("{}");
        });
        var options = new RutubeClientOptions
        {
            EnablePrivateStudioApi = true,
            RequestTimeout = TimeSpan.FromMilliseconds(30),
            ApiHttpMessageHandlerFactory = () => handler
        };
        await using var client = new RutubeClient(new MemorySessionStore(CookieSession()), options);
        var error = await Assert.ThrowsAsync<RutubeApiException>(() => client.Live.FinishAsync("existing-live"));
        Assert.Equal("auth.refresh", error.Operation);
        Assert.Equal("transport", error.ErrorCode);
        Assert.True(error.IsTransient);
        Assert.Equal(RefreshPath, Assert.Single(handler.Requests).Uri.AbsolutePath);
    }

    [Fact]
    public async Task Concurrent_rejections_share_one_rotating_refresh()
    {
        var bothRejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rejected = 0;
        var handler = new RecordingHandler(async (request, _) =>
        {
            if (request.Uri.AbsolutePath == RefreshPath) return FreshTokens();
            if (request.Headers.GetValueOrDefault("Authorization") == "Bearer fresh-jwt")
                return TestData.Json(TestData.Fixture("identity.json"));
            if (Interlocked.Increment(ref rejected) == 2) bothRejected.SetResult();
            await bothRejected.Task;
            return TestData.Json("{}", HttpStatusCode.Unauthorized);
        });
        await using var client = TestData.Client(handler);
        await Task.WhenAll(client.Identity.GetAsync(), client.Identity.GetAsync()).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(handler.Requests, x => x.Uri.AbsolutePath == RefreshPath);
        Assert.Equal(5, handler.Requests.Count);
    }

    [Fact]
    public async Task Custom_relative_refresh_path_preserves_legacy_json_contract()
    {
        var handler = new RecordingHandler((request, _) =>
        {
            if (request.Uri.AbsolutePath == "/api/custom-refresh/")
            {
                Assert.Contains("refresh-secret", request.Body);
                return Task.FromResult(FreshTokens());
            }
            return Task.FromResult(TestData.Json(TestData.Fixture("identity.json")));
        });
        var session = TestData.Session();
        session.AccessTokenExpiresAtUnix = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds();
        await using var client = new RutubeClient(new MemorySessionStore(session), new RutubeClientOptions
        {
            RefreshTokenPath = "custom-refresh/",
            ApiHttpMessageHandlerFactory = () => handler
        });
        await client.Identity.GetAsync();
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public void Expired_refresh_cookie_is_not_adopted_and_existing_typed_tokens_are_preserved()
    {
        var session = CookieSession();
        session.Cookies.Single(x => x.Name == "refreshToken").ExpiresAtUnix = 1;
        session.AccessToken = "explicit-token";
        session.AccessTokenExpiresAtUnix = 123;
        var restored = RutubeSessionSerializer.Deserialize(RutubeSessionSerializer.Serialize(session));
        Assert.Null(restored.RefreshToken);
        Assert.Equal("explicit-token", restored.AccessToken);
        Assert.Equal(123, restored.AccessTokenExpiresAtUnix);
    }

    private static HttpResponseMessage FreshTokens() => TestData.Json(
        """{"access_token":"fresh-jwt","refresh_token":"rotated-refresh","expires_in":3600}""", HttpStatusCode.Created);

    private static RutubeSession CookieSession() => new()
    {
        AccountId = "owner-42",
        CsrfToken = "csrf-secret",
        Cookies =
        [
            new() { Name = "jwt", Value = "expired-jwt", Domain = ".studio.test", ExpiresAtUnix = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds() },
            new() { Name = "refreshToken", Value = "cookie-refresh", Domain = ".studio.test", ExpiresAtUnix = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds() }
        ]
    };
}
