using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AutoCAD.Gateway.Contracts;
using AutoCAD.McpServer.Services;
using static AutoCAD.Gateway.Tests.TestAssert;

namespace AutoCAD.Gateway.Tests;

internal sealed record CapturedHttpRequest(
    HttpMethod Method,
    Uri? RequestUri,
    string? GatewayToken,
    string? ContentType,
    string? Body);

internal sealed class StubHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> _responder;

    public StubHttpMessageHandler(
        Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> responder)
    {
        _responder = responder ?? throw new ArgumentNullException(nameof(responder));
    }

    public List<CapturedHttpRequest> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        int attemptIndex = Requests.Count;
        string? token = request.Headers.TryGetValues(GatewayProtocol.TokenHeader, out IEnumerable<string>? values)
            ? values.FirstOrDefault()
            : null;
        string? contentType = request.Content?.Headers.ContentType?.MediaType;
        string? body = request.Content is not null
            ? await request.Content.ReadAsStringAsync(cancellationToken)
            : null;

        Requests.Add(new CapturedHttpRequest(
            request.Method,
            request.RequestUri,
            token,
            contentType,
            body));

        return await _responder(request, attemptIndex, cancellationToken);
    }
}

internal static class GatewayClientHttpTests
{
    public static async Task RunAllAsync(
        Action<string, Action> run,
        Func<string, Func<Task>, Task> runAsync)
    {
        await runAsync(
            "AutoCADGatewayClient.SendAsync injects X-Gateway-Token header and serializes JSON POST payloads",
            TestHeadersAndJsonRequestAsync);
        await runAsync(
            "AutoCADGatewayClient.SendAsync retries GET after HttpRequestException and does not retry POST",
            TestGetRetryAndPostSingleAttemptOnNetworkErrorAsync);
        await runAsync(
            "AutoCADGatewayClient.SendAsync refreshes discovery cache on HTTP 401/403 for GET retry and POST invalidation",
            TestAuthFailureCacheInvalidationAndRefreshAsync);
        await runAsync(
            "AutoCADGatewayClient.SendAsync emits timeout envelope on request timeout and propagates caller cancellation",
            TestTimeoutEnvelopeAndCallerCancellationAsync);
        await runAsync(
            "AutoCADGatewayClient.SendAsync wraps non-JSON and empty HTTP error responses in http_error envelopes",
            TestNonJsonAndEmptyHttpErrorEnvelopesAsync);
    }

    private static async Task WithIsolatedGatewayEnvAsync(
        string? url,
        string? port,
        string? token,
        string? instanceDir,
        Func<Task> action)
    {
        string? origUrl = Environment.GetEnvironmentVariable("AUTOCAD_GATEWAY_URL");
        string? origPort = Environment.GetEnvironmentVariable("AUTOCAD_GATEWAY_PORT");
        string? origToken = Environment.GetEnvironmentVariable("AUTOCAD_GATEWAY_TOKEN");
        string? origDir = Environment.GetEnvironmentVariable("AUTOCAD_GATEWAY_INSTANCE_DIR");

        try
        {
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_URL", url);
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_PORT", port);
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_TOKEN", token);
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_INSTANCE_DIR", instanceDir);
            await action();
        }
        finally
        {
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_URL", origUrl);
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_PORT", origPort);
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_TOKEN", origToken);
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_INSTANCE_DIR", origDir);
        }
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private static async Task TestHeadersAndJsonRequestAsync()
    {
        await WithIsolatedGatewayEnvAsync("http://127.0.0.1:5077/", null, "secret-token-abc", null, async () =>
        {
            using var handler = new StubHttpMessageHandler((_, _, _) =>
                Task.FromResult(JsonResponse(HttpStatusCode.OK, "{\"status\":\"success\",\"ok\":true,\"layers\":[]}")));
            using var httpClient = new HttpClient(handler);
            var client = new AutoCADGatewayClient(httpClient);
            client.InvalidateDiscoveryCache();

            try
            {
                string getRaw = await client.GetContextAsync("/context/layers");
                AssertTrue(getRaw.Contains("\"ok\":true", StringComparison.Ordinal), "GET returns Gateway JSON body");

                string postRaw = await client.PostJsonAsync("entities/create", "{\"type\":\"line\"}", timeoutMs: 25_000);
                AssertTrue(postRaw.Contains("\"ok\":true", StringComparison.Ordinal), "POST returns Gateway JSON body");

                AssertEqual(2, handler.Requests.Count, "Two HTTP requests were sent");

                CapturedHttpRequest getReq = handler.Requests[0];
                AssertEqual(HttpMethod.Get, getReq.Method, "First request uses GET");
                AssertEqual("http://127.0.0.1:5077/context/layers", getReq.RequestUri?.ToString(), "GET trims leading slash cleanly");
                AssertEqual("secret-token-abc", getReq.GatewayToken, "GET injects X-Gateway-Token header");
                AssertEqual<string?>(null, getReq.ContentType, "GET has no request body Content-Type");

                CapturedHttpRequest postReq = handler.Requests[1];
                AssertEqual(HttpMethod.Post, postReq.Method, "Second request uses POST");
                AssertEqual("http://127.0.0.1:5077/entities/create", postReq.RequestUri?.ToString(), "POST targets resolved route");
                AssertEqual("secret-token-abc", postReq.GatewayToken, "POST injects X-Gateway-Token header");
                AssertEqual("application/json", postReq.ContentType, "POST sets application/json Content-Type");
                AssertEqual("{\"type\":\"line\"}", postReq.Body, "POST forwards JSON payload verbatim");
            }
            finally
            {
                client.InvalidateDiscoveryCache();
            }
        });
    }

    private static async Task TestGetRetryAndPostSingleAttemptOnNetworkErrorAsync()
    {
        await WithIsolatedGatewayEnvAsync("http://127.0.0.1:5078/", null, "tok-retry", null, async () =>
        {
            // 1. GET retries once after HttpRequestException and succeeds on the second attempt.
            using (var handler = new StubHttpMessageHandler((_, attempt, _) =>
            {
                if (attempt == 0)
                {
                    throw new HttpRequestException("Transient socket disconnect");
                }

                return Task.FromResult(JsonResponse(HttpStatusCode.OK, "{\"status\":\"success\",\"ok\":true,\"alive\":true}"));
            }))
            using (var httpClient = new HttpClient(handler))
            {
                var client = new AutoCADGatewayClient(httpClient);
                client.InvalidateDiscoveryCache();
                try
                {
                    string raw = await client.PingGatewayAsync();
                    using var doc = JsonDocument.Parse(raw);
                    AssertTrue(doc.RootElement.GetProperty("ok").GetBoolean(), "GET succeeds after single transient HttpRequestException");
                    AssertEqual(2, handler.Requests.Count, "GET performs exactly 2 attempts on initial HttpRequestException");
                }
                finally
                {
                    client.InvalidateDiscoveryCache();
                }
            }

            // 2. GET fails with gateway_unreachable after exhausting both attempts.
            using (var handler = new StubHttpMessageHandler((_, _, _) =>
                throw new HttpRequestException("Connection refused")))
            using (var httpClient = new HttpClient(handler))
            {
                var client = new AutoCADGatewayClient(httpClient);
                client.InvalidateDiscoveryCache();
                try
                {
                    string raw = await client.GetContextAsync("context/info");
                    using var doc = JsonDocument.Parse(raw);
                    AssertEqual("error", doc.RootElement.GetProperty("status").GetString(), "Failed GET returns error status");
                    AssertTrue(!doc.RootElement.GetProperty("ok").GetBoolean(), "Failed GET sets ok=false");
                    AssertEqual("gateway_unreachable", doc.RootElement.GetProperty("error").GetProperty("code").GetString(), "Failed GET emits gateway_unreachable");
                    AssertEqual(2, handler.Requests.Count, "GET stops after 2 attempts");
                }
                finally
                {
                    client.InvalidateDiscoveryCache();
                }
            }

            // 3. POST must never retry on HttpRequestException (single attempt only).
            using (var handler = new StubHttpMessageHandler((_, _, _) =>
                throw new HttpRequestException("Reset during write")))
            using (var httpClient = new HttpClient(handler))
            {
                var client = new AutoCADGatewayClient(httpClient);
                client.InvalidateDiscoveryCache();
                try
                {
                    string raw = await client.PostJsonAsync("entities/create", "{\"type\":\"circle\"}");
                    using var doc = JsonDocument.Parse(raw);
                    AssertEqual("error", doc.RootElement.GetProperty("status").GetString(), "Failed POST returns error status");
                    AssertEqual("gateway_unreachable", doc.RootElement.GetProperty("error").GetProperty("code").GetString(), "Failed POST emits gateway_unreachable");
                    AssertEqual(1, handler.Requests.Count, "POST must never retry on HttpRequestException");
                }
                finally
                {
                    client.InvalidateDiscoveryCache();
                }
            }
        });
    }

    private static async Task TestAuthFailureCacheInvalidationAndRefreshAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"acad-gw-http-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            int pid = Environment.ProcessId;
            InstanceDiscovery.Publish(
                new InstanceDescriptor
                {
                    Pid = pid,
                    Port = 5081,
                    Token = "stale-token-1",
                    StartedUtc = DateTime.UtcNow.ToString("O"),
                },
                directory: tempDir);

            await WithIsolatedGatewayEnvAsync(null, null, null, tempDir, async () =>
            {
                // 1. GET receives 401 with stale token, invalidates discovery cache, re-discovers fresh token, and succeeds.
                using (var handler = new StubHttpMessageHandler((_, attempt, _) =>
                {
                    if (attempt == 0)
                    {
                        InstanceDiscovery.Publish(
                            new InstanceDescriptor
                            {
                                Pid = pid,
                                Port = 5082,
                                Token = "fresh-token-2",
                                StartedUtc = DateTime.UtcNow.AddSeconds(1).ToString("O"),
                            },
                            directory: tempDir);
                        return Task.FromResult(JsonResponse(
                            HttpStatusCode.Unauthorized,
                            "{\"status\":\"error\",\"ok\":false,\"error\":{\"code\":\"unauthorized\",\"message\":\"Invalid token\"}}"));
                    }

                    return Task.FromResult(JsonResponse(HttpStatusCode.OK, "{\"status\":\"success\",\"ok\":true}"));
                }))
                using (var httpClient = new HttpClient(handler))
                {
                    var client = new AutoCADGatewayClient(httpClient);
                    client.InvalidateDiscoveryCache();
                    try
                    {
                        string raw = await client.GetContextAsync("context/info");
                        using var doc = JsonDocument.Parse(raw);
                        AssertTrue(doc.RootElement.GetProperty("ok").GetBoolean(), "GET succeeds after 401 discovery cache refresh");
                        AssertEqual(2, handler.Requests.Count, "GET retries once after HTTP 401");
                        AssertEqual("stale-token-1", handler.Requests[0].GatewayToken, "First GET attempt uses initial discovered token");
                        AssertEqual("http://127.0.0.1:5081/context/info", handler.Requests[0].RequestUri?.ToString(), "First GET attempt uses initial discovered port");
                        AssertEqual("fresh-token-2", handler.Requests[1].GatewayToken, "Second GET attempt uses refreshed token after cache invalidation");
                        AssertEqual("http://127.0.0.1:5082/context/info", handler.Requests[1].RequestUri?.ToString(), "Second GET attempt uses refreshed port after cache invalidation");
                    }
                    finally
                    {
                        client.InvalidateDiscoveryCache();
                    }
                }

                // 2. GET also retries once after HTTP 403 Forbidden.
                using (var handler = new StubHttpMessageHandler((_, attempt, _) =>
                {
                    if (attempt == 0)
                    {
                        return Task.FromResult(JsonResponse(
                            HttpStatusCode.Forbidden,
                            "{\"status\":\"error\",\"ok\":false,\"error\":{\"code\":\"forbidden\",\"message\":\"Forbidden\"}}"));
                    }

                    return Task.FromResult(JsonResponse(HttpStatusCode.OK, "{\"status\":\"success\",\"ok\":true}"));
                }))
                using (var httpClient = new HttpClient(handler))
                {
                    var client = new AutoCADGatewayClient(httpClient);
                    client.InvalidateDiscoveryCache();
                    try
                    {
                        string raw = await client.GetContextAsync("context/layers");
                        using var doc = JsonDocument.Parse(raw);
                        AssertTrue(doc.RootElement.GetProperty("ok").GetBoolean(), "GET succeeds after HTTP 403 retry");
                        AssertEqual(2, handler.Requests.Count, "GET retries once after HTTP 403");
                    }
                    finally
                    {
                        client.InvalidateDiscoveryCache();
                    }
                }

                // 3. POST receiving HTTP 401 must NOT retry, but must invalidate discovery cache for the next request.
                using (var handler = new StubHttpMessageHandler((_, attempt, _) =>
                {
                    if (attempt == 0)
                    {
                        InstanceDiscovery.Publish(
                            new InstanceDescriptor
                            {
                                Pid = pid,
                                Port = 5083,
                                Token = "rotated-token-3",
                                StartedUtc = DateTime.UtcNow.AddSeconds(2).ToString("O"),
                            },
                            directory: tempDir);
                        return Task.FromResult(JsonResponse(
                            HttpStatusCode.Unauthorized,
                            "{\"status\":\"error\",\"ok\":false,\"error\":{\"code\":\"unauthorized\",\"message\":\"Token rotated\"}}"));
                    }

                    return Task.FromResult(JsonResponse(HttpStatusCode.OK, "{\"status\":\"success\",\"ok\":true}"));
                }))
                using (var httpClient = new HttpClient(handler))
                {
                    var client = new AutoCADGatewayClient(httpClient);
                    client.InvalidateDiscoveryCache();
                    try
                    {
                        string postErr = await client.PostJsonAsync("entities/create", "{\"type\":\"line\"}");
                        using (var doc = JsonDocument.Parse(postErr))
                        {
                            AssertEqual("error", doc.RootElement.GetProperty("status").GetString(), "POST returns 401 JSON error envelope");
                        }

                        AssertEqual(1, handler.Requests.Count, "POST does not retry on HTTP 401");
                        AssertEqual("fresh-token-2", handler.Requests[0].GatewayToken, "POST initially sent cached token");

                        // Next request should immediately see the rotated token because POST invalidated the cache.
                        string nextOk = await client.GetContextAsync("context/info");
                        using (var doc = JsonDocument.Parse(nextOk))
                        {
                            AssertTrue(doc.RootElement.GetProperty("ok").GetBoolean(), "Subsequent request succeeds with rotated token");
                        }

                        AssertEqual(2, handler.Requests.Count, "Subsequent GET sends one request");
                        AssertEqual("rotated-token-3", handler.Requests[1].GatewayToken, "Discovery cache was invalidated by POST 401");
                        AssertEqual("http://127.0.0.1:5083/context/info", handler.Requests[1].RequestUri?.ToString(), "Subsequent GET uses rotated port");
                    }
                    finally
                    {
                        client.InvalidateDiscoveryCache();
                    }
                }
            });
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch
            {
                // Best-effort temp directory cleanup
            }
        }
    }

    private static async Task TestTimeoutEnvelopeAndCallerCancellationAsync()
    {
        await WithIsolatedGatewayEnvAsync("http://127.0.0.1:5084/", null, "tok-timeout", null, async () =>
        {
            // 1. Internal timeout (OperationCanceledException while caller token is not cancelled) emits timeout envelope.
            using (var handler = new StubHttpMessageHandler((_, _, _) =>
                throw new TaskCanceledException("Simulated HTTP client timeout")))
            using (var httpClient = new HttpClient(handler))
            {
                var client = new AutoCADGatewayClient(httpClient);
                client.InvalidateDiscoveryCache();
                try
                {
                    string raw = await client.PostJsonAsync("lisp/load", "{\"file_path\":\"C:\\\\a.lsp\"}", timeoutMs: 45_000);
                    using var doc = JsonDocument.Parse(raw);
                    AssertEqual("error", doc.RootElement.GetProperty("status").GetString(), "Timeout produces error status");
                    AssertTrue(!doc.RootElement.GetProperty("ok").GetBoolean(), "Timeout sets ok=false");
                    AssertEqual("timeout", doc.RootElement.GetProperty("error").GetProperty("code").GetString(), "Timeout produces timeout error code");
                    string msg = doc.RootElement.GetProperty("message").GetString() ?? string.Empty;
                    AssertTrue(msg.Contains("55000 ms", StringComparison.Ordinal), "Timeout message reflects computed wait budget (45000 + 10000 ms)");
                    AssertEqual(1, handler.Requests.Count, "Timed-out POST is not retried");
                }
                finally
                {
                    client.InvalidateDiscoveryCache();
                }
            }

            // 2. Caller-initiated cancellation propagates OperationCanceledException rather than returning timeout envelope.
            using (var handler = new StubHttpMessageHandler((_, _, ct) =>
                Task.FromCanceled<HttpResponseMessage>(ct)))
            using (var httpClient = new HttpClient(handler))
            using (var callerCts = new CancellationTokenSource())
            {
                callerCts.Cancel();
                var client = new AutoCADGatewayClient(httpClient);
                client.InvalidateDiscoveryCache();
                bool threwCanceled = false;
                try
                {
                    await client.GetContextAsync("context/info", callerCts.Token);
                }
                catch (OperationCanceledException)
                {
                    threwCanceled = true;
                }
                finally
                {
                    client.InvalidateDiscoveryCache();
                }

                AssertTrue(threwCanceled, "Caller-initiated cancellation propagates OperationCanceledException");
            }
        });
    }

    private static async Task TestNonJsonAndEmptyHttpErrorEnvelopesAsync()
    {
        await WithIsolatedGatewayEnvAsync("http://127.0.0.1:5085/", null, "tok-err", null, async () =>
        {
            // 1. Non-JSON 502 response body is wrapped in an http_error envelope with detail.
            using (var handler = new StubHttpMessageHandler((_, _, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
                {
                    Content = new StringContent("<html><body>Bad Gateway</body></html>", Encoding.UTF8, "text/html"),
                })))
            using (var httpClient = new HttpClient(handler))
            {
                var client = new AutoCADGatewayClient(httpClient);
                client.InvalidateDiscoveryCache();
                try
                {
                    string raw = await client.PostJsonAsync("entities/create", "{\"type\":\"line\"}");
                    using var doc = JsonDocument.Parse(raw);
                    AssertEqual("error", doc.RootElement.GetProperty("status").GetString(), "Non-JSON 502 emits error status");
                    AssertTrue(!doc.RootElement.GetProperty("ok").GetBoolean(), "Non-JSON 502 sets ok=false");
                    JsonElement err = doc.RootElement.GetProperty("error");
                    AssertEqual("http_error", err.GetProperty("code").GetString(), "Non-JSON 502 emits http_error code");
                    AssertTrue(
                        (err.GetProperty("detail").GetString() ?? string.Empty).Contains("Bad Gateway", StringComparison.Ordinal),
                        "Non-JSON 502 detail captures response text");
                }
                finally
                {
                    client.InvalidateDiscoveryCache();
                }
            }

            // 2. Empty 500 response body emits http_error with status detail.
            using (var handler = new StubHttpMessageHandler((_, _, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent(string.Empty, Encoding.UTF8, "text/plain"),
                })))
            using (var httpClient = new HttpClient(handler))
            {
                var client = new AutoCADGatewayClient(httpClient);
                client.InvalidateDiscoveryCache();
                try
                {
                    string raw = await client.PostJsonAsync("entities/create", "{\"type\":\"line\"}");
                    using var doc = JsonDocument.Parse(raw);
                    JsonElement err = doc.RootElement.GetProperty("error");
                    AssertEqual("http_error", err.GetProperty("code").GetString(), "Empty 500 emits http_error code");
                    AssertEqual("status=500", err.GetProperty("detail").GetString(), "Empty 500 detail records status=500");
                }
                finally
                {
                    client.InvalidateDiscoveryCache();
                }
            }

            // 3. Valid JSON object error from Gateway passes through unchanged.
            const string gatewayJsonErr = "{\"status\":\"error\",\"ok\":false,\"error\":{\"code\":\"edit_guard\",\"message\":\"Protected drawing\"}}";
            using (var handler = new StubHttpMessageHandler((_, _, _) =>
                Task.FromResult(JsonResponse(HttpStatusCode.Forbidden, gatewayJsonErr))))
            using (var httpClient = new HttpClient(handler))
            {
                var client = new AutoCADGatewayClient(httpClient);
                client.InvalidateDiscoveryCache();
                try
                {
                    string raw = await client.PostJsonAsync("entities/create", "{\"type\":\"line\"}");
                    AssertEqual(gatewayJsonErr, raw, "Valid JSON object error passes through verbatim");
                }
                finally
                {
                    client.InvalidateDiscoveryCache();
                }
            }
        });
    }
}
