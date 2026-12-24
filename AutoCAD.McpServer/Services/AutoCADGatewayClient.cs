using System;
using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AutoCAD.Gateway.Contracts;
using AutoCAD.McpServer.Models;

namespace AutoCAD.McpServer.Services;

/// <summary>
/// Typed HTTP client communicating with AutoCAD AI Gateway.
/// Resolves endpoint URL and session token with short-lived caching, tiered timeouts, and GET-only retry.
/// </summary>
public sealed class AutoCADGatewayClient : IAutoCADGatewayClient
{
    /// <summary>Default timeout in milliseconds for fast read-only GET endpoints.</summary>
    public const long FastReadTimeoutMs = 10_000L;

    /// <summary>Default timeout in milliseconds for standard mutating endpoints.</summary>
    public const long DefaultWriteTimeoutMs = 30_000L;

    /// <summary>Timeout in milliseconds for heavy batch, document lifecycle, and PDF plotting operations.</summary>
    public const long HeavyOperationTimeoutMs = 60_000L;

    /// <summary>Extra client-side wait headroom in milliseconds above Gateway deadlines so structured timeout responses arrive before clients abort.</summary>
    public const long ClientHeadroomMs = 10_000L;

    private static readonly long DiscoveryCacheTtlTicks = Stopwatch.Frequency * 2L;
    private static readonly object CacheGate = new();
    private static string _cachedEnvKey = string.Empty;
    private static Uri? _cachedUri;
    private static string _cachedToken = string.Empty;
    private static long _cachedAtTicks;

    private readonly HttpClient _httpClient;

    /// <summary>Initializes a new instance of the <see cref="AutoCADGatewayClient"/> class.</summary>
    /// <param name="httpClient">Configured <see cref="HttpClient"/> instance.</param>
    public AutoCADGatewayClient(HttpClient httpClient)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    }

    /// <summary>Clears cached Gateway endpoint and token so the next request re-discovers.</summary>
    public void InvalidateDiscoveryCache()
    {
        lock (CacheGate)
        {
            _cachedEnvKey = string.Empty;
            _cachedUri = null;
            _cachedToken = string.Empty;
            _cachedAtTicks = 0L;
        }
    }

    /// <summary>Normalized Gateway routes that receive <see cref="HeavyOperationTimeoutMs"/> by default.</summary>
    public static IReadOnlySet<string> HeavyEndpoints { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "batch",
        "plotting/layout",
        "plotting/page-setup",
        "plotting/title-block",
        "plotting/pdf",
        "documents/open",
        "documents/new",
        "documents/save",
        "lisp/load",
    };

    /// <summary>Computes the effective timeout in milliseconds for an HTTP method and Gateway route.</summary>
    public static long ResolveTimeoutMs(HttpMethod method, string endpoint, int? explicitTimeoutMs = null)
    {
        if (explicitTimeoutMs.HasValue)
        {
            return Math.Max(DefaultWriteTimeoutMs + ClientHeadroomMs, (long)explicitTimeoutMs.Value + ClientHeadroomMs);
        }

        string ep = (endpoint ?? string.Empty).Trim('/').Split('?', 2)[0].ToLowerInvariant();
        if (HeavyEndpoints.Contains(ep))
        {
            return HeavyOperationTimeoutMs + ClientHeadroomMs;
        }

        return method == HttpMethod.Get ? FastReadTimeoutMs : DefaultWriteTimeoutMs + ClientHeadroomMs;
    }

    /// <summary>
    /// Resolves the active Gateway base URL and authentication token.
    /// Explicit environment variables take precedence over %LOCALAPPDATA%\AutoCAD.Gateway\instances discovery,
    /// matching by port when an explicit port or URL is provided without a token.
    /// Throws <see cref="InvalidOperationException"/> when explicit settings are invalid or conflicting.
    /// </summary>
    public static (Uri BaseUri, string Token) ResolveEndpoint(string? instanceDirectory = null)
    {
        if (!TryResolveEndpoint(out Uri? baseUri, out string token, instanceDirectory) || baseUri is null)
        {
            throw new InvalidOperationException(
                "No live AutoCAD Gateway instance discovered. Start AutoCAD and run AI_START_SERVER, or set AUTOCAD_GATEWAY_URL / AUTOCAD_GATEWAY_PORT explicitly.");
        }

        return (baseUri, token);
    }

    /// <summary>
    /// Attempts to resolve the loopback Gateway endpoint and token without falling back to an unverified default port.
    /// Returns <see langword="false"/> when no explicit URL/port is configured and no live instance descriptor exists.
    /// </summary>
    public static bool TryResolveEndpoint(out Uri? baseUri, out string token, string? instanceDirectory = null)
    {
        (Uri? resolvedUri, string resolvedToken) = ResolveEndpointCore(instanceDirectory);
        baseUri = resolvedUri;
        token = resolvedToken;
        return baseUri is not null;
    }

    private static (Uri? BaseUri, string Token) ResolveEndpointCore(string? instanceDirectory = null)
    {
        string? envUrl = Environment.GetEnvironmentVariable("AUTOCAD_GATEWAY_URL");
        string? envPort = Environment.GetEnvironmentVariable("AUTOCAD_GATEWAY_PORT");
        string? envToken = Environment.GetEnvironmentVariable("AUTOCAD_GATEWAY_TOKEN");

        int? parsedEnvPort = null;
        if (!string.IsNullOrWhiteSpace(envPort))
        {
            string trimmedPort = envPort.Trim();
            if (!int.TryParse(trimmedPort, NumberStyles.None, CultureInfo.InvariantCulture, out int candidatePort) ||
                candidatePort is <= 0 or > 65535)
            {
                throw new InvalidOperationException(
                    $"Invalid AUTOCAD_GATEWAY_PORT value '{trimmedPort}'. Expected an integer between 1 and 65535.");
            }

            parsedEnvPort = candidatePort;
        }

        Uri? normalizedEnvUrl = null;
        if (!string.IsNullOrWhiteSpace(envUrl))
        {
            if (!GatewayProtocol.TryNormalizeHttpUrl(envUrl, out Uri? candidateUrl) || candidateUrl is null)
            {
                throw new InvalidOperationException(
                    $"Invalid AUTOCAD_GATEWAY_URL value '{envUrl.Trim()}'. Expected an absolute loopback http:// or https:// URL.");
            }

            normalizedEnvUrl = candidateUrl;
        }

        Uri? explicitUri = null;
        int? explicitPort = null;

        if (parsedEnvPort.HasValue && normalizedEnvUrl is not null)
        {
            if (normalizedEnvUrl.Port != parsedEnvPort.Value)
            {
                throw new InvalidOperationException(
                    $"Conflicting Gateway configuration: AUTOCAD_GATEWAY_PORT ({parsedEnvPort.Value}) does not match AUTOCAD_GATEWAY_URL port ({normalizedEnvUrl.Port}).");
            }

            explicitUri = normalizedEnvUrl;
            explicitPort = parsedEnvPort.Value;
        }
        else if (normalizedEnvUrl is not null)
        {
            explicitUri = normalizedEnvUrl;
            explicitPort = normalizedEnvUrl.Port;
        }
        else if (parsedEnvPort.HasValue)
        {
            explicitPort = parsedEnvPort.Value;
            explicitUri = new Uri($"http://127.0.0.1:{parsedEnvPort.Value}/", UriKind.Absolute);
        }

        string? explicitToken = null;
        if (!string.IsNullOrWhiteSpace(envToken))
        {
            if (!GatewayProtocol.IsValidToken(envToken))
            {
                throw new InvalidOperationException(
                    "Invalid AUTOCAD_GATEWAY_TOKEN value. Token must contain only printable ASCII characters (0x21-0x7E) without whitespace or control characters.");
            }

            explicitToken = envToken;
        }

        InstanceDescriptor? live = null;
        if (explicitUri is null || explicitToken is null)
        {
            live = explicitPort.HasValue
                ? InstanceDiscovery.FindLiveByPort(explicitPort.Value, instanceDirectory)
                : InstanceDiscovery.FindNewestLive(instanceDirectory);
        }

        if (explicitUri is null && live is null)
        {
            return (null, string.Empty);
        }

        Uri finalUri = explicitUri ?? new Uri($"http://127.0.0.1:{live!.Port}/", UriKind.Absolute);
        string token = explicitToken ?? (live?.Token ?? string.Empty);

        return (finalUri, token);
    }

    /// <inheritdoc/>
    public Task<string> GetContextAsync(string endpoint, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Get, endpoint, jsonPayload: null, timeoutMs: null, cancellationToken);

    /// <inheritdoc/>
    public async Task<string> ExecuteCommandAsync(string command, CancellationToken cancellationToken = default)
    {
        var payload = new CommandPayload { Command = command };
        string json = JsonSerializer.Serialize(payload);
        string raw = await PostJsonAsync("execute", json, timeoutMs: null, cancellationToken);

        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(raw) is System.Text.Json.Nodes.JsonObject node)
            {
                bool isExplicitError =
                    (node["ok"] is System.Text.Json.Nodes.JsonValue okVal &&
                     okVal.TryGetValue(out bool okBool) &&
                     !okBool) ||
                    string.Equals(node["status"]?.ToString(), "error", StringComparison.OrdinalIgnoreCase);
                if (isExplicitError)
                {
                    return raw;
                }

                if (string.Equals(node["status"]?.ToString(), "success", StringComparison.OrdinalIgnoreCase))
                {
                    node["status"] = "success";
                    node["ok"] = true;
                    node["message"] = "Success: Command enqueued in AutoCAD.";
                    return node.ToJsonString();
                }

                return raw;
            }
        }
        catch (JsonException)
        {
        }

        return ErrorEnvelope("gateway_error", raw);
    }

    /// <inheritdoc/>
    public Task<string> PingGatewayAsync(CancellationToken cancellationToken = default) =>
        GetContextAsync(GatewayProtocol.PingRoute, cancellationToken);

    /// <inheritdoc/>
    public Task<string> PostJsonAsync(
        string endpoint,
        string json,
        int? timeoutMs = null,
        CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Post, endpoint, json, timeoutMs, cancellationToken);

    private static string BuildEnvCacheKey() =>
        string.Concat(
            Environment.GetEnvironmentVariable("AUTOCAD_GATEWAY_URL") ?? string.Empty,
            "|",
            Environment.GetEnvironmentVariable("AUTOCAD_GATEWAY_PORT") ?? string.Empty,
            "|",
            Environment.GetEnvironmentVariable("AUTOCAD_GATEWAY_TOKEN") ?? string.Empty,
            "|",
            Environment.GetEnvironmentVariable("AUTOCAD_GATEWAY_INSTANCE_DIR") ?? string.Empty);

    private (Uri? BaseUri, string Token) GetCachedOrResolveEndpoint(bool forceRefresh)
    {
        string envKey = BuildEnvCacheKey();
        lock (CacheGate)
        {
            long now = Stopwatch.GetTimestamp();
            if (!forceRefresh &&
                _cachedUri is not null &&
                string.Equals(_cachedEnvKey, envKey, StringComparison.Ordinal) &&
                (now - _cachedAtTicks) < DiscoveryCacheTtlTicks)
            {
                return (_cachedUri, _cachedToken);
            }

            if (!TryResolveEndpoint(out Uri? baseUri, out string token) || baseUri is null)
            {
                _cachedUri = null;
                _cachedToken = string.Empty;
                _cachedEnvKey = string.Empty;
                _cachedAtTicks = 0;
                return (null, string.Empty);
            }

            _cachedEnvKey = envKey;
            _cachedUri = baseUri;
            _cachedToken = token;
            _cachedAtTicks = Stopwatch.GetTimestamp();
            return (baseUri, token);
        }
    }

    private static HttpRequestMessage CreateRequest(
        HttpMethod method,
        Uri baseUri,
        string endpoint,
        string token,
        string? jsonPayload)
    {
        var request = new HttpRequestMessage(method, new Uri(baseUri, endpoint.TrimStart('/')));
        if (jsonPayload is not null)
        {
            request.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
        }

        if (!string.IsNullOrEmpty(token))
        {
            if (!GatewayProtocol.IsValidToken(token))
            {
                throw new InvalidOperationException(
                    "Invalid Gateway authentication token. Token must contain only printable ASCII characters (0x21-0x7E) without whitespace or control characters.");
            }

            request.Headers.Add(GatewayProtocol.TokenHeader, token);
        }

        return request;
    }

    private async Task<string> SendAsync(
        HttpMethod method,
        string endpoint,
        string? jsonPayload,
        int? timeoutMs,
        CancellationToken cancellationToken)
    {
        long waitMs = ResolveTimeoutMs(method, endpoint, timeoutMs);
        bool allowGetRetry = method == HttpMethod.Get;
        int maxAttempts = allowGetRetry ? 2 : 1;
        Uri lastUri = new($"http://127.0.0.1:{GatewayProtocol.DefaultPort}/", UriKind.Absolute);

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            Uri? baseUri;
            string token;
            try
            {
                (baseUri, token) = GetCachedOrResolveEndpoint(forceRefresh: attempt > 0);
            }
            catch (InvalidOperationException ex)
            {
                InvalidateDiscoveryCache();
                return ErrorEnvelope("config_error", ex.Message);
            }

            if (baseUri is null)
            {
                return ErrorEnvelope(
                    "gateway_unreachable",
                    "No live AutoCAD Gateway instance discovered. Start AutoCAD and run AI_START_SERVER, or set AUTOCAD_GATEWAY_URL / AUTOCAD_GATEWAY_PORT explicitly.",
                    hint: "Start AutoCAD and run AI_START_SERVER, then retry ping_gateway.");
            }

            lastUri = baseUri;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(waitMs));

            try
            {
                using HttpRequestMessage request = CreateRequest(method, baseUri, endpoint, token, jsonPayload);
                using HttpResponseMessage response = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    timeoutCts.Token);

                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    InvalidateDiscoveryCache();
                    if (allowGetRetry && attempt + 1 < maxAttempts)
                    {
                        continue;
                    }
                }

                long? contentLength = response.Content.Headers.ContentLength;
                if (contentLength.HasValue && contentLength.Value > GatewayProtocol.MaxBodyBytes)
                {
                    return ErrorEnvelope(
                        "response_too_large",
                        $"Gateway response exceeded maximum allowed size of {GatewayProtocol.MaxBodyBytes} bytes.");
                }

                string? body = await ReadBoundedResponseBodyAsync(
                    response.Content,
                    GatewayProtocol.MaxBodyBytes,
                    timeoutCts.Token);
                if (body is null)
                {
                    return ErrorEnvelope(
                        "response_too_large",
                        $"Gateway response exceeded maximum allowed size of {GatewayProtocol.MaxBodyBytes} bytes.");
                }

                if (!string.IsNullOrWhiteSpace(body))
                {
                    if (!response.IsSuccessStatusCode && !IsErrorEnvelopeJson(body))
                    {
                        string detail = body.Length <= 4096 ? body : body[..4096];
                        return ErrorEnvelope(
                            "http_error",
                            $"Gateway returned HTTP {(int)response.StatusCode}.",
                            detail: detail);
                    }

                    return body;
                }

                return ErrorEnvelope(
                    "http_error",
                    $"Gateway returned HTTP {(int)response.StatusCode}.",
                    detail: $"status={(int)response.StatusCode}");
            }
            catch (InvalidOperationException ex)
            {
                InvalidateDiscoveryCache();
                return ErrorEnvelope("config_error", ex.Message);
            }
            catch (FormatException ex)
            {
                InvalidateDiscoveryCache();
                return ErrorEnvelope("config_error", ex.Message);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (allowGetRetry)
                {
                    InvalidateDiscoveryCache();
                }

                return ErrorEnvelope("timeout", $"Request to AutoCAD Gateway timed out after {waitMs} ms.");
            }
            catch (HttpRequestException ex)
            {
                InvalidateDiscoveryCache();
                if (allowGetRetry && attempt + 1 < maxAttempts)
                {
                    continue;
                }

                return ErrorEnvelope(
                    "gateway_unreachable",
                    $"Failed to connect to AutoCAD Gateway at {baseUri}: {ex.Message}",
                    hint: "Ensure AutoCAD is open and AI_START_SERVER has been started.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return ErrorEnvelope("gateway_error", $"Failed to connect to AutoCAD Gateway at {lastUri}: {ex.Message}");
            }
        }

        return ErrorEnvelope("gateway_unreachable", $"Failed to connect to AutoCAD Gateway at {lastUri}.");
    }

    private static async Task<string?> ReadBoundedResponseBodyAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        await using Stream stream = await content.ReadAsStreamAsync(cancellationToken);
        int initialCapacity = content.Headers.ContentLength is > 0 and <= int.MaxValue
            ? (int)Math.Min(content.Headers.ContentLength.Value, maxBytes)
            : 4096;

        using var bufferStream = new MemoryStream(initialCapacity);
        byte[] chunk = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            int totalRead = 0;
            while (true)
            {
                int toRead = Math.Min(81920, (maxBytes - totalRead) + 1);
                int read = await stream.ReadAsync(chunk.AsMemory(0, toRead), cancellationToken);
                if (read == 0)
                {
                    break;
                }

                if (read > maxBytes - totalRead)
                {
                    return null;
                }

                bufferStream.Write(chunk, 0, read);
                totalRead += read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }

        if (bufferStream.Length == 0)
        {
            return string.Empty;
        }

        Encoding encoding = ResolveResponseEncoding(content.Headers.ContentType?.CharSet);
        bufferStream.Position = 0;
        using var reader = new StreamReader(bufferStream, encoding, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static Encoding ResolveResponseEncoding(string? charSet)
    {
        if (string.IsNullOrWhiteSpace(charSet))
        {
            return Encoding.UTF8;
        }

        try
        {
            return Encoding.GetEncoding(charSet.Trim().Trim('"'));
        }
        catch (ArgumentException)
        {
            return Encoding.UTF8;
        }
    }

    private static bool IsErrorEnvelopeJson(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            JsonElement root = doc.RootElement;
            if (root.TryGetProperty("ok", out JsonElement okEl) && okEl.ValueKind == JsonValueKind.False)
            {
                return true;
            }

            return root.TryGetProperty("status", out JsonElement statusEl) &&
                   statusEl.ValueKind == JsonValueKind.String &&
                   (string.Equals(statusEl.GetString(), "error", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(statusEl.GetString(), "partial_error", StringComparison.OrdinalIgnoreCase));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string ErrorEnvelope(string code, string message, string? detail = null, string? hint = null) =>
        JsonSerializer.Serialize(new
        {
            status = "error",
            ok = false,
            message,
            error = new ToolError(code, message, detail, hint),
        }, GatewayProtocol.WireJsonOptions);
}
