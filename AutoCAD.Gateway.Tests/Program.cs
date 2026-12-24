using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AutoCAD.Gateway.Contracts;
using AutoCAD.McpServer.Services;
using static AutoCAD.Gateway.Tests.TestAssert;

namespace AutoCAD.Gateway.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 1 && string.Equals(args[0], "--export-metadata", StringComparison.Ordinal))
        {
            Console.WriteLine(CrossRuntimeParityTests.ExportDotNetMetadataJson());
            return 0;
        }

        Run("HttpRequestGuard.Authorize allows valid loopback GET and POST", TestAuthorizeValid);
        Run("HttpRequestGuard.Authorize rejects bad/empty tokens, DNS rebinding hosts, Origin/Referer, and non-JSON POST", TestAuthorizeRejections);
        Run("HttpRequestGuard.Admit checks auth before body limits, maps 405/415 codes, and enforces framing rules", TestAdmitFraming);
        Run("HttpRequestGuard.TryParseHead rejects bare LF, pre-colon whitespace, duplicate critical headers, and invalid HTTP versions", TestParseHeadHardening);
        Run("HttpRequestGuard.TrySplitTarget separates path, decodes query parameters, and rejects bad % escapes", TestSplitTarget);
        Run("GatewayProtocol resolves ports and normalizes HTTP URLs safely", TestGatewayProtocolHelpers);
        Run("QueryCursor validates signature, document, fingerprint, bounds, TTL, and revision", TestQueryCursor);
        Run("InstanceDiscovery publishes atomically, prunes dead PIDs, and matches port", TestInstanceDiscovery);
        Run("InstanceDiscovery enforces owner-only permissions, reparse-point checks, safe removal, and bounded reads", TestInstanceDiscoverySecurityHardening);
        Run("CommandLineState classifies idle, active prompt, dialog bit, and timeout", TestCommandLineState);
        Run("CommandLineState.FromLispCallback masks LispActiveBit while preserving active commands and dialogs", TestCommandLineStateLispCallback);
        Run("WakeCoalescer coalesces concurrent signals and resets on drain, failure, or exception", TestWakeCoalescer);
        Run("LispSyntax and GatewayProtocol validate delimiters, NUL bytes, timeouts, and error status mapping", TestLispSyntaxAndProtocol);
        Run("SecurityPolicy validates blocked sysvars, handles, bounding boxes, and local file paths", TestSecurityPolicy);
        Run("SecurityPolicy.TryEnsureNoReparsePoints rejects dangling symlinks, ancestor symlinks, and network drives", TestReparsePointValidation);
        Run("SecurityPolicy and PlottingPolicy validate plot_device names and allowlist installed plotters", TestPlotDeviceValidationAndAllowlist);
        Run("SecurityPolicy enforces queue, payload, geometry, hatch, and context scan budgets", TestGatewayBudgets);
        Run("GatewayToolCatalog exposes unique endpoints, valid undo kinds, and agent guide", TestGatewayToolCatalog);
        Run("Security audit regressions: Fetch Metadata, loopback URLs, device names, sysvar prefixes, oversized discovery files", TestSecurityAuditRegressions);
        Run("Safe defaults, console-only Edit Guard unlock, AI_* command filter, and opt-in vl-load-com", TestSafeDefaultsAndConsoleGuard);
        Run("SecurityPolicy enforces Edit Guard, read-only, and restricted mode on document lifecycle endpoints", TestDocumentLifecycleGuards);
        await RunAsync("GatewayProtocol.IsValidToken, InstanceDiscovery token filtering, and AutoCADGatewayClient fail-closed config", TestFailClosedEndpointAndTokenConfigAsync);
        Run("HTTP header/target hardening, constant-time token comparison, and strict loopback URL normalization", TestHttpHeaderAndTargetHardening);
        await RunAsync("HttpWireCodec reads buffered heads, catches truncated/invalid UTF-8, detects 431, and drains refusals", TestHttpWireCodecAsync);
        await RunAsync("Gateway wire hardening: non-ASCII head 400 rejection and 503 concurrency saturation", TestWireHeadAsciiAndConcurrencyCapAsync);
        Run("HttpRequestGuard.ShouldKeepAlive evaluates HTTP/1.1, HTTP/1.0, and Connection header tokens per RFC 9112", TestShouldKeepAlive);
        await RunAsync("HttpWireCodec.WriteResponseAsync emits keep-alive/close headers and coalesces into one WriteAsync call", TestWriteResponseCoalescingAndKeepAliveAsync);
        await RunAsync("Loopback keep-alive integration reuses one TCP socket, closes on Connection: close / HTTP/1.0 / 4xx refusal / pipelining / cap", TestKeepAliveLoopIntegrationAsync);
        await ToolModeTests.RunAllAsync(Run, RunAsync);
        await OutputProtocolTests.RunAllAsync(Run, RunAsync);
        await InputResponseCapTests.RunAllAsync(Run, RunAsync);
        await OffloadAndRegenTests.RunAllAsync(Run, RunAsync);
        await GatewayClientHttpTests.RunAllAsync(Run, RunAsync);
        await CrossRuntimeParityTests.RunAllAsync(Run, RunAsync);

        Console.WriteLine($"Summary: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.Error.WriteLine($"[FAIL] {name}: {ex}");
        }
    }

    private static async Task RunAsync(string name, Func<Task> test)
    {
        try
        {
            await test();
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.Error.WriteLine($"[FAIL] {name}: {ex}");
        }
    }

    private static void TestAuthorizeValid()
    {
        const string token = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
        var getHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [GatewayProtocol.TokenHeader] = token,
            ["Host"] = "127.0.0.1:5055",
        };
        AssertEqual<int?>(null, HttpRequestGuard.Authorize("GET", getHeaders, token, 5055), "127.0.0.1 GET");

        var postHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [GatewayProtocol.TokenHeader] = token,
            ["Host"] = "localhost:5055",
            ["Content-Type"] = "application/json; charset=utf-8",
        };
        AssertEqual<int?>(null, HttpRequestGuard.Authorize("POST", postHeaders, token, 5055), "localhost POST");
    }

    private static void TestAuthorizeRejections()
    {
        const string token = "secret-session-token-1234567890";
        Dictionary<string, string> BaseHeaders() => new(StringComparer.OrdinalIgnoreCase)
        {
            [GatewayProtocol.TokenHeader] = token,
            ["Host"] = "127.0.0.1:5055",
            ["Content-Type"] = "application/json",
        };

        var missingToken = BaseHeaders();
        missingToken.Remove(GatewayProtocol.TokenHeader);
        AssertEqual<int?>(403, HttpRequestGuard.Authorize("POST", missingToken, token, 5055), "Missing token");

        var wrongToken = BaseHeaders();
        wrongToken[GatewayProtocol.TokenHeader] = "wrong-token";
        AssertEqual<int?>(403, HttpRequestGuard.Authorize("POST", wrongToken, token, 5055), "Wrong token");
        AssertEqual<int?>(403, HttpRequestGuard.Authorize("POST", BaseHeaders(), string.Empty, 5055), "Empty server token");

        var rebindHost = BaseHeaders();
        rebindHost["Host"] = "attacker.example.com:5055";
        AssertEqual<int?>(403, HttpRequestGuard.Authorize("POST", rebindHost, token, 5055), "DNS rebinding host");

        var wrongPort = BaseHeaders();
        wrongPort["Host"] = "127.0.0.1:9999";
        AssertEqual<int?>(403, HttpRequestGuard.Authorize("POST", wrongPort, token, 5055), "Wrong port");

        var withOrigin = BaseHeaders();
        withOrigin["Origin"] = "http://localhost:3000";
        AssertEqual<int?>(403, HttpRequestGuard.Authorize("POST", withOrigin, token, 5055), "Origin header");

        var withReferer = BaseHeaders();
        withReferer["Referer"] = "http://evil.local/";
        AssertEqual<int?>(403, HttpRequestGuard.Authorize("POST", withReferer, token, 5055), "Referer header");

        var textPlain = BaseHeaders();
        textPlain["Content-Type"] = "text/plain";
        AssertEqual<int?>(415, HttpRequestGuard.Authorize("POST", textPlain, token, 5055), "text/plain POST");

        var options = BaseHeaders();
        AssertEqual<int?>(405, HttpRequestGuard.Authorize("OPTIONS", options, token, 5055), "OPTIONS disallowed");
    }

    private static void TestAdmitFraming()
    {
        const string token = "valid-token-value";
        var unauthHuge = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [GatewayProtocol.TokenHeader] = "invalid",
            ["Host"] = "127.0.0.1:5055",
            ["Content-Type"] = "application/json",
            ["Content-Length"] = "999999999",
        };
        var denied = HttpRequestGuard.Admit("POST", unauthHuge, token, 5055, 1024);
        AssertTrue(!denied.Admitted, "Unauthorized huge request must be refused");
        AssertEqual(403, denied.Status, "Auth refusal must precede size error");
        AssertEqual("forbidden", denied.Refusal!.Error!.Code, "403 error code");

        var badMethod = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [GatewayProtocol.TokenHeader] = token,
            ["Host"] = "127.0.0.1:5055",
        };
        var methodRefusal = HttpRequestGuard.Admit("DELETE", badMethod, token, 5055, 1024);
        AssertEqual(405, methodRefusal.Status, "Disallowed method");
        AssertEqual("method_not_allowed", methodRefusal.Refusal!.Error!.Code, "405 error code");

        var badMedia = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [GatewayProtocol.TokenHeader] = token,
            ["Host"] = "127.0.0.1:5055",
            ["Content-Type"] = "text/plain",
        };
        var mediaRefusal = HttpRequestGuard.Admit("POST", badMedia, token, 5055, 1024);
        AssertEqual(415, mediaRefusal.Status, "Unsupported media type");
        AssertEqual("unsupported_media_type", mediaRefusal.Refusal!.Error!.Code, "415 error code");

        var badLen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [GatewayProtocol.TokenHeader] = token,
            ["Host"] = "127.0.0.1:5055",
            ["Content-Type"] = "application/json",
            ["Content-Length"] = "-5",
        };
        AssertEqual(400, HttpRequestGuard.Admit("POST", badLen, token, 5055, 1024).Status, "Negative Content-Length");

        var chunked = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [GatewayProtocol.TokenHeader] = token,
            ["Host"] = "127.0.0.1:5055",
            ["Content-Type"] = "application/json",
            ["Transfer-Encoding"] = "chunked",
        };
        AssertEqual(400, HttpRequestGuard.Admit("POST", chunked, token, 5055, 1024).Status, "Chunked rejected");

        var getWithBody = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [GatewayProtocol.TokenHeader] = token,
            ["Host"] = "127.0.0.1:5055",
            ["Content-Length"] = "10",
        };
        AssertEqual(400, HttpRequestGuard.Admit("GET", getWithBody, token, 5055, 1024).Status, "GET body rejected");

        var tooBig = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [GatewayProtocol.TokenHeader] = token,
            ["Host"] = "127.0.0.1:5055",
            ["Content-Type"] = "application/json",
            ["Content-Length"] = "2048",
        };
        AssertEqual(413, HttpRequestGuard.Admit("POST", tooBig, token, 5055, 1024).Status, "Oversized body");

        AssertThrows<ArgumentOutOfRangeException>(
            () => HttpRequestGuard.Admit("GET", badMethod, token, 5055, -1),
            "Negative maxBodyBytes throws");

        var valid = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [GatewayProtocol.TokenHeader] = token,
            ["Host"] = "127.0.0.1:5055",
            ["Content-Type"] = "application/json",
            ["Content-Length"] = "42",
        };
        var ok = HttpRequestGuard.Admit("POST", valid, token, 5055, 1024);
        AssertTrue(ok.Admitted, "Valid request must be admitted");
        AssertEqual(42, ok.ContentLength, "Admitted ContentLength");
    }

    private static void TestParseHeadHardening()
    {
        string validHead = "POST /execute HTTP/1.1\r\nHost: 127.0.0.1:5055\r\nX-Gateway-Token: abc\r\nContent-Length: 2\r\n\r\n";
        AssertTrue(HttpRequestGuard.TryParseHead(validHead, out string method, out string target, out var headers), "Valid head");
        AssertEqual("POST", method, "Parsed method");
        AssertEqual("/execute", target, "Parsed target");
        AssertEqual("2", headers["content-length"], "Case-insensitive header lookup");

        string dupHost = "GET /_ping HTTP/1.1\r\nHost: 127.0.0.1:5055\r\nHost: evil.com:5055\r\n\r\n";
        AssertTrue(!HttpRequestGuard.TryParseHead(dupHost, out _, out _, out _), "Duplicate Host rejected");

        string dupContentType = "POST /execute HTTP/1.1\r\nHost: 127.0.0.1:5055\r\nContent-Type: application/json\r\nContent-Type: text/plain\r\n\r\n";
        AssertTrue(!HttpRequestGuard.TryParseHead(dupContentType, out _, out _, out _), "Duplicate Content-Type rejected");

        string dupToken = "GET /_ping HTTP/1.1\r\nHost: 127.0.0.1:5055\r\nX-Gateway-Token: a\r\nX-Gateway-Token: b\r\n\r\n";
        AssertTrue(!HttpRequestGuard.TryParseHead(dupToken, out _, out _, out _), "Duplicate Token rejected");

        string preColonSpace = "GET /_ping HTTP/1.1\r\nHost : 127.0.0.1:5055\r\n\r\n";
        AssertTrue(!HttpRequestGuard.TryParseHead(preColonSpace, out _, out _, out _), "Space before colon rejected");

        string bareLf = "GET /_ping HTTP/1.1\r\nHost: 127.0.0.1:5055\nSmuggled: 1\r\n\r\n";
        AssertTrue(!HttpRequestGuard.TryParseHead(bareLf, out _, out _, out _), "Bare LF smuggling rejected");

        string badVersion = "GET /_ping HTTP/1.99\r\nHost: 127.0.0.1:5055\r\n\r\n";
        AssertTrue(!HttpRequestGuard.TryParseHead(badVersion, out _, out _, out _), "Bogus HTTP version rejected");

        string extraSpace = "GET  /_ping HTTP/1.1\r\nHost: 127.0.0.1:5055\r\n\r\n";
        AssertTrue(!HttpRequestGuard.TryParseHead(extraSpace, out _, out _, out _), "Double-spaced request line rejected");
    }

    private static void TestSplitTarget()
    {
        AssertTrue(
            HttpRequestGuard.TrySplitTarget("/civil/surface/elevation?x=12.5&y=34.5&surface=EG%20Topo%262", out string path, out var q),
            "Split target");
        AssertEqual("/civil/surface/elevation", path, "Unescaped path");
        AssertEqual("12.5", q["x"], "Query x");
        AssertEqual("EG Topo&2", q["surface"], "Query unescaped safely without breaking &");

        AssertTrue(!HttpRequestGuard.TrySplitTarget("/bad%ZZpath", out _, out _), "Malformed percent escape rejected");
    }

    private static void TestGatewayProtocolHelpers()
    {
        AssertEqual(5055, GatewayProtocol.ResolveConfiguredPort("", ""), "Default port");
        AssertEqual(5123, GatewayProtocol.ResolveConfiguredPort("5123", ""), "Explicit env port");
        AssertEqual(6000, GatewayProtocol.ResolveConfiguredPort("invalid", "http://127.0.0.1:6000"), "Fallback URL port");
        AssertEqual(5055, GatewayProtocol.ResolveConfiguredPort("99999", "ftp://127.0.0.1:9999"), "Rejects invalid port and non-HTTP URL");

        AssertTrue(GatewayProtocol.TryNormalizeHttpUrl("http://localhost:5077", out Uri? normalized), "Valid HTTP URL");
        AssertEqual("http://127.0.0.1:5077/", normalized!.AbsoluteUri, "Canonicalized localhost to 127.0.0.1 with trailing slash");
        AssertTrue(GatewayProtocol.TryNormalizeHttpUrl("http://LOCALHOST", out Uri? defaultPortLocalhost), "Default port localhost accepted");
        AssertEqual("http://127.0.0.1/", defaultPortLocalhost!.AbsoluteUri, "Default port localhost canonicalized to 127.0.0.1");
        AssertTrue(!GatewayProtocol.TryNormalizeHttpUrl("file:///C:/temp", out _), "Non-HTTP URL rejected");
        AssertTrue(!GatewayProtocol.TryNormalizeHttpUrl("http://user:pass@127.0.0.1:5055", out _), "URL with UserInfo rejected");
        AssertTrue(!GatewayProtocol.TryNormalizeHttpUrl("http://127.0.0.1:5055?foo=1", out _), "URL with Query rejected");
        AssertTrue(!GatewayProtocol.TryNormalizeHttpUrl("http://127.0.0.1:5055#frag", out _), "URL with Fragment rejected");
        AssertTrue(!GatewayProtocol.TryNormalizeHttpUrl("http://[::1]:5055", out _), "IPv6 [::1] loopback URL rejected");
        AssertTrue(!GatewayProtocol.TryNormalizeHttpUrl("http://127.0.0.2:5055", out _), "Non-127.0.0.1 loopback IP rejected");
    }

    private static void TestQueryCursor()
    {
        long now = 1_700_000_000;
        var cursor = new QueryCursor(ttlSeconds: 60, nowUnixSeconds: () => now);
        string tok = cursor.Create("doc-1", revision: 7, offset: 500, fingerprint: "LINE|WALLS");

        AssertEqual(500, cursor.Read(tok, "doc-1", revision: 7, fingerprint: "LINE|WALLS"), "Valid cursor offset");

        AssertThrows<ArgumentException>(
            () => cursor.Create("doc-1", revision: 7, offset: 0, fingerprint: new string('A', 2000)),
            "Oversized fingerprint rejected in Create");

        var stale = AssertThrows<CursorValidationException>(
            () => cursor.Read(tok, "doc-1", revision: 8, fingerprint: "LINE|WALLS"),
            "Changed revision");
        AssertEqual("CURSOR_STALE", stale.Code, "Stale error code");

        var wrongDoc = AssertThrows<CursorValidationException>(
            () => cursor.Read(tok, "doc-2", revision: 7, fingerprint: "LINE|WALLS"),
            "Wrong doc");
        AssertEqual("CURSOR_INVALID", wrongDoc.Code, "Wrong doc code");

        var wrongFp = AssertThrows<CursorValidationException>(
            () => cursor.Read(tok, "doc-1", revision: 7, fingerprint: "CIRCLE|WALLS"),
            "Wrong fingerprint");
        AssertEqual("CURSOR_INVALID", wrongFp.Code, "Wrong fingerprint code");

        now += 61;
        var expired = AssertThrows<CursorValidationException>(
            () => cursor.Read(tok, "doc-1", revision: 7, fingerprint: "LINE|WALLS"),
            "Expired cursor");
        AssertEqual("CURSOR_EXPIRED", expired.Code, "Expired error code");
    }

    private static void TestInstanceDiscovery()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "acad-gw-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            File.WriteAllText(Path.Combine(tempDir, "99999.json"), "{\"pid\":99999,\"port\":5055,\"token\":\"old\"}");
            File.WriteAllText(Path.Combine(tempDir, "100.json"), "not-json");
            string[] nonStrictPidFiles =
            [
                Path.Combine(tempDir, "+200.json"),
                Path.Combine(tempDir, "-1.json"),
                Path.Combine(tempDir, "  200 .json"),
                Path.Combine(tempDir, "0.json"),
            ];
            File.WriteAllText(nonStrictPidFiles[0], "{\"pid\":200,\"port\":5190,\"token\":\"tok-plus\",\"started_utc\":\"2099-01-01T00:00:00Z\"}");
            File.WriteAllText(nonStrictPidFiles[1], "{\"pid\":-1,\"port\":5191,\"token\":\"tok-neg\",\"started_utc\":\"2099-01-01T00:00:00Z\"}");
            File.WriteAllText(nonStrictPidFiles[2], "{\"pid\":200,\"port\":5192,\"token\":\"tok-space\",\"started_utc\":\"2099-01-01T00:00:00Z\"}");
            File.WriteAllText(nonStrictPidFiles[3], "{\"pid\":0,\"port\":5193,\"token\":\"tok-zero\",\"started_utc\":\"2099-01-01T00:00:00Z\"}");

            Func<int, bool> alive = pid => pid is 100 or 200 or 300;
            InstanceDiscovery.Publish(new InstanceDescriptor
            {
                Pid = 200,
                Port = 5100,
                Token = "tok-200",
                StartedUtc = "2026-11-21T10:00:00Z",
                Product = "AutoCAD 2027",
            }, tempDir, alive);

            AssertTrue(!File.Exists(Path.Combine(tempDir, "99999.json")), "Dead PID pruned");
            foreach (string ignoredFile in nonStrictPidFiles)
            {
                AssertTrue(File.Exists(ignoredFile), $"Non-ASCII-digit or non-positive PID stem left untouched by prune: {Path.GetFileName(ignoredFile)}");
            }

            InstanceDiscovery.Publish(new InstanceDescriptor
            {
                Pid = 300,
                Port = 5200,
                Token = "tok-300",
                StartedUtc = "2026-11-21T11:00:00Z",
                Product = "Civil 3D 2027",
            }, tempDir, alive);

            var newest = InstanceDiscovery.FindNewestLive(tempDir, alive);
            AssertTrue(newest is not null, "Newest live instance found");
            AssertEqual(300, newest!.Pid, "Newest PID ignores non-strict PID stems");
            AssertTrue(InstanceDiscovery.FindLiveByPort(5190, tempDir, _ => true) is null, "+200.json ignored by discovery");
            AssertTrue(InstanceDiscovery.FindLiveByPort(5191, tempDir, _ => true) is null, "-1.json ignored by discovery");
            AssertTrue(InstanceDiscovery.FindLiveByPort(5192, tempDir, _ => true) is null, "space-padded PID stem ignored by discovery");
            AssertTrue(InstanceDiscovery.FindLiveByPort(5193, tempDir, _ => true) is null, "0.json ignored by discovery");

            var byPort = InstanceDiscovery.FindLiveByPort(5100, tempDir, alive);
            AssertTrue(byPort is not null, "Port-matched instance found");
            AssertEqual(200, byPort!.Pid, "Matched port PID");
            AssertEqual("tok-200", byPort.Token, "Matched port token");

            InstanceDiscovery.Remove(300, tempDir);
            var fallback = InstanceDiscovery.FindNewestLive(tempDir, alive);
            AssertEqual(200, fallback!.Pid, "Fallback to remaining live PID");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static void TestInstanceDiscoverySecurityHardening()
    {
        string root = Path.Combine(Path.GetTempPath(), "acad-gw-sec-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string instancesDir = Path.Combine(root, "instances");
            Func<int, bool> alive = pid => pid is 201 or 202;

            // 1. Publish creates directory and file with owner-only permissions
            string published = InstanceDiscovery.Publish(new InstanceDescriptor
            {
                Pid = 201,
                Port = 5151,
                Token = "secret-token-201",
                StartedUtc = "2026-12-18T12:00:00Z",
                Product = "AutoCAD 2027",
            }, instancesDir, alive);

            if (OperatingSystem.IsWindows())
            {
                SecurityIdentifier? currentUser = WindowsIdentity.GetCurrent().User;
                AssertTrue(currentUser is not null, "Current Windows user SID resolved");

                DirectorySecurity dirSec = new DirectoryInfo(instancesDir).GetAccessControl();
                AssertTrue(dirSec.AreAccessRulesProtected, "Windows directory ACL must be protected from inheritance");
                AuthorizationRuleCollection dirRules = dirSec.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
                AssertTrue(dirRules.Count > 0, "Windows directory ACL has explicit rule");
                foreach (AuthorizationRule rule in dirRules)
                {
                    AssertEqual(currentUser, rule.IdentityReference, "Windows directory ACL restricted to owner");
                }

                FileSecurity fileSec = new FileInfo(published).GetAccessControl();
                AssertTrue(fileSec.AreAccessRulesProtected, "Windows file ACL must be protected from inheritance");
                AuthorizationRuleCollection fileRules = fileSec.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
                AssertTrue(fileRules.Count > 0, "Windows file ACL has explicit rule");
                foreach (AuthorizationRule rule in fileRules)
                {
                    AssertEqual(currentUser, rule.IdentityReference, "Windows file ACL restricted to owner");
                }
            }
            else
            {
                const UnixFileMode expectedDirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                const UnixFileMode expectedFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                AssertEqual(expectedDirMode, File.GetUnixFileMode(instancesDir), "POSIX directory created with 0700");
                AssertEqual(expectedFileMode, File.GetUnixFileMode(published), "POSIX descriptor created with 0600");

                // Pre-existing permissive directory must be tightened to 0700 on Publish
                File.SetUnixFileMode(instancesDir, expectedDirMode | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                InstanceDiscovery.Publish(new InstanceDescriptor
                {
                    Pid = 202,
                    Port = 5152,
                    Token = "secret-token-202",
                    StartedUtc = "2026-12-18T12:01:00Z",
                }, instancesDir, alive);
                AssertEqual(expectedDirMode, File.GetUnixFileMode(instancesDir), "Pre-existing POSIX directory tightened to 0700");
            }

            // 2. Bounded streaming read rejects streams exceeding MaxDescriptorBytes and strips UTF-8 BOM
            MethodInfo? readBounded = typeof(InstanceDiscovery).GetMethod(
                "TryReadBoundedUtf8",
                BindingFlags.NonPublic | BindingFlags.Static,
                [typeof(Stream), typeof(int), typeof(string).MakeByRefType()]);
            AssertTrue(readBounded is not null, "TryReadBoundedUtf8 helper exists");

            using (var exactStream = new MemoryStream(Encoding.UTF8.GetBytes("{\"ok\":true}")))
            {
                object?[] args = [exactStream, 11, null];
                bool ok = (bool)readBounded!.Invoke(null, args)!;
                AssertTrue(ok, "Stream exactly at maxBytes accepted");
                AssertEqual("{\"ok\":true}", (string)args[2]!, "Exact stream content preserved");
            }

            using (var bomStream = new MemoryStream([0xEF, 0xBB, 0xBF, (byte)'{', (byte)'}']))
            {
                object?[] args = [bomStream, 16, null];
                bool ok = (bool)readBounded!.Invoke(null, args)!;
                AssertTrue(ok, "UTF-8 BOM stream accepted");
                AssertEqual("{}", (string)args[2]!, "UTF-8 BOM stripped");
            }

            using (var overStream = new MemoryStream(new byte[InstanceDiscovery.MaxDescriptorBytes + 1]))
            {
                object?[] args = [overStream, (int)InstanceDiscovery.MaxDescriptorBytes, null];
                bool ok = (bool)readBounded!.Invoke(null, args)!;
                AssertTrue(!ok, "Stream exceeding MaxDescriptorBytes rejected");
            }

            // 3. Symlink / reparse-point protections for Publish, Remove, and FindNewestLive
            string realSub = Path.Combine(root, "real-sub");
            Directory.CreateDirectory(realSub);
            string nestedReal = Path.Combine(realSub, "nested");
            Directory.CreateDirectory(nestedReal);
            string linkDir = Path.Combine(root, "link-dir");
            bool symlinksSupported = true;
            try
            {
                Directory.CreateSymbolicLink(linkDir, realSub);
            }
            catch (UnauthorizedAccessException)
            {
                symlinksSupported = false;
            }
            catch (IOException)
            {
                symlinksSupported = false;
            }

            if (symlinksSupported)
            {
                AssertThrows<IOException>(
                    () => InstanceDiscovery.Publish(new InstanceDescriptor { Pid = 201, Port = 5151, Token = "tok" }, linkDir, alive),
                    "Publish rejects symlinked leaf directory");

                AssertThrows<IOException>(
                    () => InstanceDiscovery.Publish(new InstanceDescriptor { Pid = 201, Port = 5151, Token = "tok" }, Path.Combine(linkDir, "nested"), alive),
                    "Publish rejects symlinked ancestor directory");

                string decoy = Path.Combine(root, "decoy.txt");
                File.WriteAllText(decoy, "do-not-overwrite", Encoding.UTF8);
                string targetLink = Path.Combine(instancesDir, "203.json");
                File.CreateSymbolicLink(targetLink, decoy);

                AssertThrows<IOException>(
                    () => InstanceDiscovery.Publish(new InstanceDescriptor { Pid = 203, Port = 5153, Token = "tok-203" }, instancesDir, _ => true),
                    "Publish rejects symlinked target descriptor");
                AssertEqual("do-not-overwrite", File.ReadAllText(decoy, Encoding.UTF8), "Decoy file untouched by rejected Publish");

                InstanceDiscovery.Remove(203, instancesDir);
                AssertTrue(File.Exists(decoy), "Remove does not delete symlink target");
                AssertTrue(File.ResolveLinkTarget(targetLink, returnFinalTarget: false) is not null, "Remove skips symlinked descriptor file");

                string realDesc = Path.Combine(nestedReal, "204.json");
                File.WriteAllText(realDesc, "{\"pid\":204,\"port\":5154,\"token\":\"tok-204\",\"started_utc\":\"2026-12-18T12:00:00Z\"}", Encoding.UTF8);
                AssertTrue(InstanceDiscovery.FindNewestLive(linkDir, _ => true) is null, "FindNewestLive rejects symlinked directory");
                AssertTrue(InstanceDiscovery.FindNewestLive(Path.Combine(linkDir, "nested"), _ => true) is null, "FindNewestLive rejects symlinked ancestor directory");

                InstanceDiscovery.Remove(204, Path.Combine(linkDir, "nested"));
                AssertTrue(File.Exists(realDesc), "Remove skips deletion through symlinked ancestor directory");
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static void TestCommandLineState()
    {
        AssertTrue(CommandLineState.FromSystemVariables(0, "") is null, "Idle CMDACTIVE 0 returns null");

        var prompt = CommandLineState.FromSystemVariables(1, "-INSERT");
        AssertTrue(prompt is not null, "Active prompt produces state");
        AssertEqual(CommandLineState.Pending, prompt!.State, "Pending state");
        AssertEqual("-INSERT", prompt.PendingCommand, "Command name preserved");
        AssertEqual(1, prompt.CmdActive, "CmdActive preserved");
        AssertTrue(prompt.Hint.Contains("cancel_command", StringComparison.Ordinal), "Prompt hint mentions cancel_command");

        var dialog = CommandLineState.FromSystemVariables(CommandLineState.DialogBit | 1, "PLOT");
        AssertTrue(dialog is not null && dialog.Hint.Contains("dialog", StringComparison.OrdinalIgnoreCase), "Dialog bit classified");

        var unknown = CommandLineState.NotRead(1000);
        AssertEqual(CommandLineState.Unknown, unknown.State, "NotRead uses Unknown state");
    }

    private static void TestCommandLineStateLispCallback()
    {
        AssertTrue(CommandLineState.FromLispCallback(0, "") is null, "Idle CMDACTIVE 0 returns null");
        AssertTrue(
            CommandLineState.FromLispCallback(CommandLineState.LispActiveBit, "") is null,
            "LispActiveBit alone inside [LispFunction] callback reports idle");

        var activeCmd = CommandLineState.FromLispCallback(CommandLineState.LispActiveBit | 1, "LINE");
        AssertTrue(activeCmd is not null, "Active command alongside LispActiveBit still reports pending");
        AssertEqual(CommandLineState.Pending, activeCmd!.State, "Pending state");
        AssertEqual("LINE", activeCmd.PendingCommand, "Command name preserved");
        AssertEqual(1, activeCmd.CmdActive, "LispActiveBit masked from CmdActive");

        var dialog = CommandLineState.FromLispCallback(CommandLineState.LispActiveBit | CommandLineState.DialogBit | 1, "PLOT");
        AssertTrue(dialog is not null && dialog.Hint.Contains("dialog", StringComparison.OrdinalIgnoreCase), "Dialog bit preserved after masking LispActiveBit");
        AssertEqual(CommandLineState.DialogBit | 1, dialog!.CmdActive, "Dialog and command bits preserved");
    }

    private static void TestWakeCoalescer()
    {
        var gate = new WakeCoalescer();
        int invocations = 0;

        AssertTrue(!gate.IsPending, "Initially not pending");
        AssertTrue(gate.TrySignal(() => { invocations++; return true; }), "First signal fires");
        AssertTrue(gate.IsPending, "Marked pending after successful signal");
        AssertEqual(1, invocations, "Signal delegate invoked once");

        AssertTrue(!gate.TrySignal(() => { invocations++; return true; }), "Second signal coalesced while pending");
        AssertEqual(1, invocations, "Coalesced signal does not invoke delegate");

        gate.Reset();
        AssertTrue(!gate.IsPending, "Not pending after Reset");

        AssertTrue(!gate.TrySignal(() => { invocations++; return false; }), "Failed signal returns false");
        AssertTrue(!gate.IsPending, "Failed signal clears pending flag for retry");
        AssertEqual(2, invocations, "Failed signal invoked delegate");

        AssertThrows<InvalidOperationException>(
            () => gate.TrySignal(() => { invocations++; throw new InvalidOperationException("boom"); }),
            "Exception propagates from signal");
        AssertTrue(!gate.IsPending, "Exception clears pending flag for retry");
        AssertEqual(3, invocations, "Throwing signal invoked delegate");

        // Concurrent burst should invoke signal exactly once until Reset.
        int burstInvocations = 0;
        var startGate = new System.Threading.ManualResetEventSlim(false);
        var tasks = new Task[8];
        for (int i = 0; i < tasks.Length; i++)
        {
            tasks[i] = Task.Run(() =>
            {
                startGate.Wait();
                gate.TrySignal(() =>
                {
                    System.Threading.Interlocked.Increment(ref burstInvocations);
                    return true;
                });
            });
        }

        startGate.Set();
        Task.WaitAll(tasks);
        AssertEqual(1, burstInvocations, "Concurrent burst coalesces to a single signal");
        AssertTrue(gate.IsPending, "Pending remains set after burst");
    }

    private static void TestLispSyntaxAndProtocol()
    {
        AssertTrue(LispSyntax.Validate("(+ 1 2)") is null, "Simple form valid");
        AssertTrue(LispSyntax.Validate("(defun f () (princ \";)\\\"\") (princ))") is null, "Escaped quote and comment char in string valid");
        AssertTrue(LispSyntax.Validate("; unmatched ) in comment\n(+ 1 2) ; trailing comment") is null, "Line comments valid");
        AssertTrue(LispSyntax.Validate(";| block ) ( comment |; (+ 1 2)") is null, "Block comment valid");

        AssertTrue(LispSyntax.Validate("") is not null, "Empty rejected");
        AssertTrue(LispSyntax.Validate("(+ 1\0 2)") is not null, "NUL rejected");
        AssertTrue(LispSyntax.Validate("(+ 1 2))") is not null, "Extra close paren rejected");
        AssertTrue(LispSyntax.Validate("(+ 1 2") is not null, "Unclosed paren rejected");
        AssertTrue(LispSyntax.Validate("(princ \"abc)") is not null, "Unclosed string rejected");
        AssertTrue(LispSyntax.Validate(";| open comment (+ 1 2)") is not null, "Unclosed block comment rejected");

        string atDepthLimit = new string('(', LispSyntax.MaxNestingDepth) + "1" + new string(')', LispSyntax.MaxNestingDepth);
        AssertTrue(LispSyntax.Validate(atDepthLimit) is null, "Nesting at MaxNestingDepth accepted");
        string overDepthLimit = new string('(', LispSyntax.MaxNestingDepth + 1) + "1" + new string(')', LispSyntax.MaxNestingDepth + 1);
        AssertTrue(LispSyntax.Validate(overDepthLimit) is not null, "Nesting above MaxNestingDepth rejected");
        string parensInString = "(princ \"" + new string('(', LispSyntax.MaxNestingDepth + 10) + "\")";
        AssertTrue(LispSyntax.Validate(parensInString) is null, "Parens inside string literal do not count toward nesting depth");

        AssertEqual("\"A\\\\B\\\"C D E\"", LispSyntax.EscapeString("A\\B\"C\nD\rE"), "EscapeString escapes slash, quote, and CR/LF");
        AssertEqual("\"SAFE\"", LispSyntax.EscapeString("S\0A\u0003F\u001bE\u0007\t\u007f"), "EscapeString strips NUL, Ctrl+C, ESC, C0 controls, and DEL");

        AssertEqual(GatewayProtocol.MinLispTimeoutMs, GatewayProtocol.ClampLispTimeoutMs(10), "Timeout floor clamped");
        AssertEqual(GatewayProtocol.MaxLispTimeoutMs, GatewayProtocol.ClampLispTimeoutMs(9_999_999_999L), "Large long timeout clamped");
        AssertEqual(422, GatewayProtocol.MapErrorCodeToHttpStatus("lisp_error"), "lisp_error maps to 422");
        AssertEqual(400, GatewayProtocol.MapErrorCodeToHttpStatus("bad_query"), "bad_query maps to 400");
        AssertEqual(409, GatewayProtocol.MapErrorCodeToHttpStatus("layer_in_use"), "layer_in_use maps to 409");
        AssertEqual(409, GatewayProtocol.MapErrorCodeToHttpStatus("unsaved_changes"), "unsaved_changes maps to 409");
        AssertEqual(409, GatewayProtocol.MapErrorCodeToHttpStatus("ambiguous_document"), "ambiguous_document maps to 409");
        AssertEqual(409, GatewayProtocol.MapErrorCodeToHttpStatus("already_exists"), "already_exists maps to 409");
        AssertEqual(503, GatewayProtocol.MapErrorCodeToHttpStatus("gateway_stopped"), "gateway_stopped maps to 503");
        AssertEqual(503, GatewayProtocol.MapErrorCodeToHttpStatus("queue_full"), "queue_full maps to 503");
        AssertEqual(504, GatewayProtocol.MapErrorCodeToHttpStatus("lisp_timeout"), "lisp_timeout maps to 504");
    }

    private static void TestSecurityPolicy()
    {
        AssertTrue(SecurityPolicy.IsBlockedSystemVariable("TRUSTEDPATHS"), "TRUSTEDPATHS blocked");
        AssertTrue(SecurityPolicy.IsBlockedSystemVariable("secureload"), "secureload blocked case-insensitively");
        AssertTrue(SecurityPolicy.IsBlockedSystemVariable("SAFEMODE"), "SAFEMODE blocked");
        AssertTrue(!SecurityPolicy.IsBlockedSystemVariable("INSUNITS"), "INSUNITS allowed");

        AssertTrue(SecurityPolicy.IsValidEntityHandle("1A3F"), "Valid hex handle accepted");
        AssertTrue(!SecurityPolicy.IsValidEntityHandle("0"), "Zero handle rejected");
        AssertTrue(!SecurityPolicy.IsValidEntityHandle("XYZ1"), "Non-hex handle rejected");
        AssertTrue(!SecurityPolicy.IsValidEntityHandle("1234567890ABCDEF0"), "Overlong handle rejected");

        AssertTrue(SecurityPolicy.IntersectsBbox(0, 0, 10, 10, 5, 5, 15, 15), "Overlapping bboxes intersect");
        AssertTrue(!SecurityPolicy.IntersectsBbox(0, 0, 10, 10, 11, 11, 20, 20), "Disjoint bboxes do not intersect");

        AssertTrue(SecurityPolicy.ValidateLocalFilePath(@"C:\drawings\plan.dwg", out string normDwg, out _, ".dwg"), "Valid local .dwg accepted");
        AssertEqual(@"C:\drawings\plan.dwg", normDwg, "Standard Windows path preserved across OS platforms");
        AssertTrue(SecurityPolicy.ValidateLocalFilePath("C:/drawings//sub/plan.dwg", out string normSlashDwg, out _, ".dwg"), "Forward-slash Windows path accepted");
        AssertEqual(@"C:\drawings\sub\plan.dwg", normSlashDwg, "Forward-slash Windows path normalized to canonical backslashes");
        AssertTrue(SecurityPolicy.ValidateLocalFilePath("C:/dir/./plan.dwg", out string normSlash, out _, ".dwg"), "Forward-slash Windows path with '.' accepted");
        AssertEqual(@"C:\dir\plan.dwg", normSlash, "Forward-slash path normalized with backslashes and '.' removed");
        AssertTrue(SecurityPolicy.ValidateLocalFilePath(@"C:\My Work\plan v2.dwg", out string normSpaces, out _, ".dwg"), "Internal spaces in path accepted");
        AssertEqual(@"C:\My Work\plan v2.dwg", normSpaces, "Internal spaces preserved");
        AssertTrue(SecurityPolicy.ValidateLocalFilePath(@"C:\dir\plan.v1.dwg", out _, out _, ".dwg"), "Multi-dot filename accepted");
        AssertTrue(SecurityPolicy.IsValidSymbolName("ARCH-WALLS"), "Valid layer name accepted");
        AssertTrue(!SecurityPolicy.IsValidSymbolName("BAD\nLAYER"), "Control char in symbol name rejected");
        AssertTrue(!SecurityPolicy.ValidateLocalFilePath(@"C:\drawings\..\secret.dwg", out _, out _, ".dwg"), "Parent traversal rejected");
        AssertTrue(!SecurityPolicy.ValidateLocalFilePath(@"\\server\share\plan.dwg", out _, out _, ".dwg"), "UNC share rejected");
        AssertTrue(!SecurityPolicy.ValidateLocalFilePath(@"C:\drawings\plan.dwg:stream", out _, out _, ".dwg"), "Alternate data stream rejected");
        AssertTrue(!SecurityPolicy.ValidateLocalFilePath(@"C:\drawings\script.exe", out _, out _, ".dwg"), "Disallowed extension rejected");
        AssertTrue(!SecurityPolicy.ValidateLocalFilePath(@"C:\my.folder\plan", out _, out _, ".dwg"), "Extensionless file under dotted directory rejected");
        AssertTrue(!SecurityPolicy.ValidateLocalFilePath("relative\\plan.dwg", out _, out _, ".dwg"), "Relative path rejected");
        AssertTrue(!SecurityPolicy.ValidateLocalFilePath("C:plan.dwg", out _, out _, ".dwg"), "Drive-relative Windows path rejected");
        AssertTrue(!SecurityPolicy.ValidateLocalFilePath("/etc/passwd", out _, out _, ".dwg"), "POSIX absolute path rejected");
        AssertTrue(!SecurityPolicy.ValidateLocalFilePath(@"C:\dir\.dwg", out _, out _, ".dwg"), "Extensionless dotfile .dwg rejected");

        AssertEqual(200, SecurityPolicy.MaxTableRows, "Table row cap enforced at 200");
        AssertEqual(50, SecurityPolicy.MaxTableCols, "Table column cap enforced at 50");
        AssertEqual(500, SecurityPolicy.MaxProfileSamples, "Profile sample cap enforced at 500");
        AssertEqual(200, SecurityPolicy.MaxCrossSectionSamples, "Cross-section sample cap enforced at 200");
        AssertEqual(8 * 1024 * 1024, SecurityPolicy.MaxScreenshotInlineBytes, "Inline screenshot cap enforced at 8 MiB");
    }

    private static void TestPlotDeviceValidationAndAllowlist()
    {
        foreach (string valid in new[]
        {
            "DWG To PDF.pc3",
            "  DWG To PDF.pc3  ",
            "AutoCAD PDF (General Documentation).pc3",
            "Microsoft Print to PDF",
            "HP LaserJet Pro MFP M428fdw",
            "Brother HL-L2350DW series",
        })
        {
            AssertTrue(SecurityPolicy.IsSafePlotDeviceName(valid), $"Valid plot device accepted: {valid}");
        }

        foreach (string? invalid in new string?[]
        {
            null,
            "",
            "   ",
            new string('A', 256),
            ".",
            "..",
            @"..\evil.pc3",
            "../evil.pc3",
            @"dir\printer.pc3",
            "dir/printer.pc3",
            @"\\attacker\share\evil.pc3",
            "//attacker/share/evil.pc3",
            @"\/attacker\share\evil.pc3",
            @"/\attacker\share\evil.pc3",
            @"C:\evil\printer.pc3",
            "C:printer.pc3",
            "DWG To PDF.pc3:stream",
            "DWG*.pc3",
            "DWG?.pc3",
            "~",
            "printer;cmd",
            "CON",
            "con.pc3",
            "CON .pc3",
            "PRN",
            "AUX",
            "NUL",
            "nul.pc3",
            "COM1",
            "COM9.pc3",
            "LPT1",
            "lpt4.pc3",
            "DWG\nTo PDF.pc3",
            "DWG\rTo PDF.pc3",
            "DWG\tTo PDF.pc3",
            "DWG\0To PDF.pc3",
            "DWG\x7fTo PDF.pc3",
            "DWG\x85To PDF.pc3",
        })
        {
            AssertTrue(!SecurityPolicy.IsSafePlotDeviceName(invalid), $"Unsafe plot device rejected: {invalid ?? "<null>"}");
        }

        string?[] installed =
        [
            "None",
            "DWG To PDF.pc3",
            "AutoCAD PDF (General Documentation).pc3",
            "Microsoft Print to PDF",
            @"\\printserver\shared-plotter",
        ];

        AssertTrue(
            PlottingPolicy.TryResolveInstalledPlotDevice("dwg to pdf.pc3", installed, out string matchedPdf, out string? pdfWarn),
            "Case-insensitive installed .pc3 matches");
        AssertEqual("DWG To PDF.pc3", matchedPdf, "Canonical installed .pc3 returned");
        AssertTrue(pdfWarn is null, "Matched .pc3 produces no warning");

        AssertTrue(
            PlottingPolicy.TryResolveInstalledPlotDevice("microsoft print to pdf", installed, out string matchedLocal, out string? localWarn),
            "Installed local printer without .pc3 matches");
        AssertEqual("Microsoft Print to PDF", matchedLocal, "Canonical local printer returned");
        AssertTrue(localWarn is null, "Matched local printer produces no warning");

        AssertTrue(
            !PlottingPolicy.TryResolveInstalledPlotDevice(@"\\printserver\shared-plotter", installed, out string uncFallback, out string? uncWarn),
            "UNC printer listed by Windows is still rejected");
        AssertEqual(PlottingPolicy.DefaultPlotDevice, uncFallback, "UNC printer falls back to DWG To PDF.pc3");
        AssertTrue(!string.IsNullOrWhiteSpace(uncWarn), "UNC fallback emits warning");

        AssertTrue(
            !PlottingPolicy.TryResolveInstalledPlotDevice("Missing Plotter.pc3", installed, out string missingFallback, out string? missingWarn),
            "Uninstalled safe plotter falls back");
        AssertEqual(PlottingPolicy.DefaultPlotDevice, missingFallback, "Uninstalled plotter falls back to DWG To PDF.pc3");
        AssertTrue(!string.IsNullOrWhiteSpace(missingWarn), "Uninstalled plotter fallback emits warning");

        AssertTrue(
            !PlottingPolicy.TryResolveInstalledPlotDevice("None", installed, out string noneFallback, out string? noneWarn),
            "'None' falls back to default PDF plotter");
        AssertEqual(PlottingPolicy.DefaultPlotDevice, noneFallback, "'None' falls back to DWG To PDF.pc3");
        AssertTrue(!string.IsNullOrWhiteSpace(noneWarn), "'None' fallback emits warning");

        // PDF plotter resolution (B2 regression): physical Windows printers must fall back to DWG To PDF.pc3.
        AssertTrue(PlottingPolicy.IsPdfPlotDevice("DWG To PDF.pc3"), "DWG To PDF.pc3 recognized as PDF device");
        AssertTrue(PlottingPolicy.IsPdfPlotDevice("AutoCAD PDF (General Documentation).pc3"), "AutoCAD PDF .pc3 recognized as PDF device");
        AssertTrue(!PlottingPolicy.IsPdfPlotDevice("Microsoft Print to PDF"), "Non-.pc3 Windows printer rejected as PDF .pc3");
        AssertTrue(!PlottingPolicy.IsPdfPlotDevice("HPF14CDC (HP Smart Tank 580-590 series)"), "Physical HP printer rejected as PDF .pc3");
        AssertTrue(!PlottingPolicy.IsPdfPlotDevice("None"), "'None' rejected as PDF .pc3");

        string?[] installedWithPhysical =
        [
            .. installed,
            "HPF14CDC (HP Smart Tank 580-590 series)",
        ];
        AssertTrue(
            PlottingPolicy.TryResolvePdfPlotDevice("autocad pdf (general documentation).pc3", installedWithPhysical, out string matchedPdfPc3, out string? pdfPc3Warn),
            "Installed AutoCAD PDF .pc3 matches");
        AssertEqual("AutoCAD PDF (General Documentation).pc3", matchedPdfPc3, "Canonical PDF .pc3 returned");
        AssertTrue(pdfPc3Warn is null, "Installed PDF .pc3 emits no warning");

        AssertTrue(
            !PlottingPolicy.TryResolvePdfPlotDevice("HPF14CDC (HP Smart Tank 580-590 series)", installedWithPhysical, out string physicalFallback, out string? physicalWarn),
            "Physical printer falls back for PDF export");
        AssertEqual(PlottingPolicy.DefaultPlotDevice, physicalFallback, "Physical printer falls back to DWG To PDF.pc3");
        AssertTrue(physicalWarn is not null && physicalWarn.Contains("not a PDF plotter", StringComparison.OrdinalIgnoreCase), "Physical printer fallback emits clear warning");

        AssertTrue(
            !PlottingPolicy.TryResolvePdfPlotDevice("Microsoft Print to PDF", installedWithPhysical, out string msFallback, out string? msWarn),
            "Microsoft Print to PDF falls back for PDF export");
        AssertEqual(PlottingPolicy.DefaultPlotDevice, msFallback, "Microsoft Print to PDF falls back to DWG To PDF.pc3");
        AssertTrue(!string.IsNullOrWhiteSpace(msWarn), "Microsoft Print to PDF fallback emits warning");
    }

    private static void TestGatewayBudgets()
    {
        AssertEqual(256, SecurityPolicy.MaxMainThreadQueueDepth, "MainThread queue depth cap");
        AssertEqual(64, SecurityPolicy.MaxCommandQueueDepth, "Command dispatcher queue depth cap");
        AssertEqual(64 * 1024, SecurityPolicy.MaxExecuteCommandLength, "Execute command length cap");
        AssertEqual(256, SecurityPolicy.MaxBlockAttributes, "Block attribute definition cap");
        AssertEqual(5_000, SecurityPolicy.MaxExplodedEntities, "Exploded entities cumulative cap");
        AssertEqual(1e-4, SecurityPolicy.MinHatchScale, "Minimum non-SOLID hatch scale");
        AssertEqual(10_000.0, SecurityPolicy.MaxHatchExtentToScaleRatio, "Maximum hatch extent-to-scale ratio");
        AssertEqual(50_000, SecurityPolicy.MaxContextEntitiesScan, "Context entities scan cap");
        AssertEqual(2_000, SecurityPolicy.MaxContextLayers, "Context layers cap");
        AssertEqual(2_000, SecurityPolicy.MaxContextTexts, "Context texts cap");
        AssertEqual(2_000, SecurityPolicy.MaxContextBlocks, "Context blocks cap");

        AssertEqual(503, GatewayProtocol.MapErrorCodeToHttpStatus("queue_full"), "queue_full maps to HTTP 503");

        AssertTrue(SecurityPolicy.IsSafeHatchScale("ANSI31", 1.0, 100.0, 50.0, out string? okErr) && okErr is null, "Normal ANSI31 hatch accepted");
        AssertTrue(SecurityPolicy.IsSafeHatchScale("ANSI31", 0.01, 100.0, 100.0, out _), "Boundary ratio 10000 accepted");
        AssertTrue(!SecurityPolicy.IsSafeHatchScale("ANSI31", 0.005, 100.0, 100.0, out string? denseErr) && denseErr is not null, "Excessive density ratio rejected");
        AssertTrue(!SecurityPolicy.IsSafeHatchScale("ANSI31", 1e-9, 10.0, 10.0, out string? tinyErr) && tinyErr is not null, "Tiny scale below MinHatchScale rejected");
        AssertTrue(!SecurityPolicy.IsSafeHatchScale("ANSI31", 0.0, 10.0, 10.0, out _), "Zero scale rejected");
        AssertTrue(!SecurityPolicy.IsSafeHatchScale("ANSI31", -1.0, 10.0, 10.0, out _), "Negative scale rejected");
        AssertTrue(!SecurityPolicy.IsSafeHatchScale("ANSI31", double.NaN, 10.0, 10.0, out _), "NaN scale rejected");
        AssertTrue(!SecurityPolicy.IsSafeHatchScale("ANSI31", double.PositiveInfinity, 10.0, 10.0, out _), "Infinity scale rejected");

        AssertTrue(SecurityPolicy.IsSafeHatchScale("SOLID", 1e-9, 1_000_000.0, 1_000_000.0, out string? solidErr) && solidErr is null, "SOLID skips minimum scale and density checks");
        AssertTrue(SecurityPolicy.IsSafeHatchScale(" solid ", 1e-9, 1_000_000.0, 1_000_000.0, out _), "Trimmed lowercase SOLID skips density checks");
        AssertTrue(!SecurityPolicy.IsSafeHatchScale("SOLID", 0.0, 10.0, 10.0, out _), "SOLID still rejects non-positive scale");

        AssertTrue(SecurityPolicy.IsSafeHatchScale("ANSI31", 1.0, 0.0, 0.0, out string? zeroExtErr) && zeroExtErr is null, "Zero-extent degenerate boundary guarded safely");
        AssertTrue(!SecurityPolicy.IsSafeHatchScale("ANSI31", 1e-9, 0.0, 0.0, out _), "Zero-extent boundary still enforces MinHatchScale");
        AssertTrue(!SecurityPolicy.IsSafeHatchScale("ANSI31", 1.0, -5.0, 10.0, out _), "Negative extent width rejected");
        AssertTrue(!SecurityPolicy.IsSafeHatchScale("ANSI31", 1.0, double.NaN, 10.0, out _), "NaN extent rejected");
    }

    private static void TestGatewayToolCatalog()
    {
        var all = GatewayToolCatalog.All;
        AssertEqual(62, all.Count, "Catalog contains all 62 Gateway routes");

        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (ToolDescriptor tool in all)
        {
            AssertTrue(!string.IsNullOrWhiteSpace(tool.Name), "Tool name must be non-empty");
            AssertTrue(!string.IsNullOrWhiteSpace(tool.Category), "Tool category must be non-empty");
            AssertTrue(!string.IsNullOrWhiteSpace(tool.Description), "Tool description must be non-empty");
            AssertTrue(tool.Method is "GET" or "POST", $"Tool {tool.Name} has invalid HTTP method {tool.Method}");
            AssertTrue(tool.Route.StartsWith('/'), $"Tool {tool.Name} route must start with '/'");
            AssertTrue(UndoKind.ValidKinds.Contains(tool.Undo), $"Tool {tool.Name} has invalid undo kind '{tool.Undo}'");
            AssertTrue(seenNames.Add(tool.Name), $"Duplicate tool name in catalog: {tool.Name}");
            AssertTrue(seenKeys.Add($"{tool.Method} {tool.Route}"), $"Duplicate route pair in catalog: {tool.Method} {tool.Route}");

            if (tool.Undo == UndoKind.None)
            {
                AssertTrue(!tool.Mutating && !tool.RequiresEditGuard, $"Read-only tool {tool.Name} must not mutate or require Edit Guard");
            }
            else
            {
                AssertTrue(tool.Mutating, $"Mutating/side-effect undo kind '{tool.Undo}' requires Mutating=true on {tool.Name}");
            }
        }

        var byName = new Dictionary<string, ToolDescriptor>(StringComparer.Ordinal);
        foreach (ToolDescriptor tool in all)
        {
            byName[tool.Name] = tool;
        }

        foreach (string guardedDocTool in new[] { "cancel_command", "open_drawing", "save_drawing", "activate_document", "close_document" })
        {
            AssertTrue(byName.TryGetValue(guardedDocTool, out ToolDescriptor? desc) && desc.RequiresEditGuard,
                $"Document lifecycle tool '{guardedDocTool}' must advertise requires_edit_guard=true");
        }

        string sampleJson = System.Text.Json.JsonSerializer.Serialize(all[0], GatewayProtocol.WireJsonOptions);
        AssertTrue(sampleJson.Contains("\"requires_edit_guard\":false", StringComparison.Ordinal), "Descriptor serializes snake_case flags");

        string guide = GatewayToolCatalog.BuildAgentGuideText();
        AssertTrue(guide.Contains("Edit Guard", StringComparison.Ordinal), "Guide covers Edit Guard");
        AssertTrue(guide.Contains("revision_conflict", StringComparison.Ordinal), "Guide cites revision_conflict");
        AssertTrue(!guide.Contains("CURSOR_STALE", StringComparison.Ordinal), "Guide avoids internal-only CURSOR_STALE");
    }

    private static async Task TestHttpWireCodecAsync()
    {
        // 1. Pre-read body leftover + UTF-8 round-trip
        byte[] payload = Encoding.UTF8.GetBytes("{\"command\":\"_.ZOOM\\nE\\n\"}");
        byte[] raw = Encoding.ASCII.GetBytes(
            $"POST /execute HTTP/1.1\r\nHost: 127.0.0.1:5055\r\nContent-Type: application/json\r\nContent-Length: {payload.Length}\r\n\r\n")
            .ConcatBytes(payload);
        using (var ms = new MemoryStream(raw))
        {
            var head = await HttpWireCodec.ReadHeadAsync(ms, 4096);
            AssertTrue(!head.Closed && !head.HeaderTooLarge, "Head read cleanly");
            var body = await HttpWireCodec.ReadBodyAsync(ms, payload.Length, head.LeftoverBytes);
            AssertTrue(body.IsComplete && !body.InvalidUtf8, "Body complete and valid UTF-8");
            AssertEqual("{\"command\":\"_.ZOOM\\nE\\n\"}", body.Body, "Body matches");
        }

        // 2. Truncated invalid UTF-8 MUST fail completeness check (Content-Length 4, only 2 invalid bytes sent)
        using (var ms = new MemoryStream([0xFF, 0xFF]))
        {
            var body = await HttpWireCodec.ReadBodyAsync(ms, 4, null);
            AssertTrue(!body.IsComplete, "Truncated raw bytes must fail IsComplete regardless of UTF-8 replacement length");
        }

        // 3. Complete invalid UTF-8 MUST flag InvalidUtf8
        using (var ms = new MemoryStream([0xFF, 0xFE, 0xFD, 0xFC]))
        {
            var body = await HttpWireCodec.ReadBodyAsync(ms, 4, null);
            AssertTrue(body.IsComplete && body.InvalidUtf8, "Invalid UTF-8 flagged");
        }

        // 4. Oversized header triggers HeaderTooLarge (431)
        byte[] giantHead = Encoding.ASCII.GetBytes("GET /_ping HTTP/1.1\r\nHost: 127.0.0.1:5055\r\nX-Pad: " + new string('x', 500) + "\r\n\r\n");
        using (var ms = new MemoryStream(giantHead))
        {
            var head = await HttpWireCodec.ReadHeadAsync(ms, 256);
            AssertTrue(head.HeaderTooLarge, "Header limit triggers HeaderTooLarge");
        }

        // 5. Real loopback TcpListener refusal drain completes without RST
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var serverTask = Task.Run(async () =>
            {
                using TcpClient serverClient = await listener.AcceptTcpClientAsync();
                await using NetworkStream s = serverClient.GetStream();
                var h = await HttpWireCodec.ReadHeadAsync(s, 4096);
                AssertTrue(!h.Closed, "Server read head");
                byte[] bodyBytes = Encoding.UTF8.GetBytes("{\"status\":\"error\",\"ok\":false}");
                await HttpWireCodec.WriteResponseAsync(s, 403, bodyBytes);
                await HttpWireCodec.FinishRefusalAsync(serverClient.Client, s, 65536, TimeSpan.FromSeconds(2));
            });

            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            await using NetworkStream cs = client.GetStream();
            byte[] req = Encoding.ASCII.GetBytes("POST /execute HTTP/1.1\r\nHost: 127.0.0.1:5055\r\nContent-Length: 10\r\n\r\n{\"a\":\"bc\"}");
            await cs.WriteAsync(req);
            await cs.FlushAsync();
            client.Client.Shutdown(SocketShutdown.Send);

            using var reader = new StreamReader(cs, Encoding.UTF8);
            string resp = await reader.ReadToEndAsync();
            AssertTrue(resp.StartsWith("HTTP/1.1 403 Forbidden", StringComparison.Ordinal), "Client cleanly received 403 response");
            await serverTask;
        }
        finally
        {
            listener.Stop();
        }
    }

    private static void TestSecurityAuditRegressions()
    {
        const string token = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
        foreach (var (hdrName, hdrVal) in new[]
        {
            ("Sec-Fetch-Site", "cross-site"),
            ("Sec-Fetch-Mode", "cors"),
            ("Sec-Fetch-Dest", "empty"),
        })
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [GatewayProtocol.TokenHeader] = token,
                ["Host"] = "127.0.0.1:5055",
                [hdrName] = hdrVal,
            };
            AssertEqual<int?>(403, HttpRequestGuard.Authorize("GET", headers, token, 5055), $"{hdrName} rejected");
        }

        AssertTrue(!GatewayProtocol.TryNormalizeHttpUrl("http://evil.example:5055", out _), "Non-loopback host rejected");
        AssertTrue(!GatewayProtocol.TryNormalizeHttpUrl("http://[::1]:5055", out _), "IPv6 [::1] host rejected");
        AssertTrue(!GatewayProtocol.TryNormalizeHttpUrl("http://127.0.0.2:5055", out _), "127.0.0.2 host rejected");
        AssertTrue(!GatewayProtocol.TryNormalizeHttpUrl("http://user:pass@127.0.0.1:5055", out _), "UserInfo rejected");
        AssertTrue(!GatewayProtocol.TryNormalizeHttpUrl("http://127.0.0.1:5055?x=1", out _), "Query rejected");
        AssertTrue(!GatewayProtocol.TryNormalizeHttpUrl("http://127.0.0.1:5055#top", out _), "Fragment rejected");
        AssertTrue(GatewayProtocol.TryNormalizeHttpUrl("http://127.0.0.1:5055", out _), "127.0.0.1 loopback accepted");
        AssertTrue(GatewayProtocol.TryNormalizeHttpUrl("http://localhost:5077", out _), "localhost loopback accepted");

        AssertTrue(!SecurityPolicy.ValidateLocalFilePath(@"C:\out\CON.pdf", out _, out _, ".pdf"), "Reserved CON device rejected");
        AssertTrue(!SecurityPolicy.ValidateLocalFilePath(@"C:\out\nul", out _, out _), "Reserved NUL device rejected");
        AssertTrue(!SecurityPolicy.ValidateLocalFilePath(@"C:\work\CON .dwg", out _, out _, ".dwg"), "Trailing-space CON device rejected");
        AssertTrue(!SecurityPolicy.ValidateLocalFilePath(@"C:\work\NUL .lsp", out _, out _, ".lsp"), "Trailing-space NUL device rejected");
        AssertTrue(!SecurityPolicy.ValidateLocalFilePath(@"C:\work\folder \plan.dwg", out _, out _, ".dwg"), "Trailing-space directory segment rejected");
        AssertTrue(!SecurityPolicy.ValidateLocalFilePath("C:\\work\\plan\x7f.dwg", out _, out _, ".dwg"), "DEL control char in file path rejected");
        AssertTrue(!SecurityPolicy.ValidateLocalFilePath("C:\\work\\plan\u0085.dwg", out _, out _, ".dwg"), "C1 NEL control char in file path rejected");
        AssertTrue(!SecurityPolicy.ValidateLocalFilePath("C:\\work\\plan.dwg\u0085", out _, out _, ".dwg"), "Trailing C1 NEL control char in file path rejected");
        AssertTrue(!SecurityPolicy.ValidateLocalFilePath(@"C:\out\plan.dwg.", out _, out _, ".dwg"), "Trailing-dot segment rejected");
        AssertTrue(!SecurityPolicy.ValidateLocalFilePath(@"/\evil\share\test.lsp", out _, out _, ".lsp"), "Mixed /\\ UNC prefix rejected");
        AssertTrue(!SecurityPolicy.ValidateLocalFilePath(@"\/evil\share\test.lsp", out _, out _, ".lsp"), "Mixed \\/ UNC prefix rejected");

        AssertEqual(409, GatewayProtocol.MapErrorCodeToHttpStatus("autocad_error"), "autocad_error maps to 409");
        AssertEqual(409, GatewayProtocol.MapErrorCodeToHttpStatus("civil_unavailable"), "civil_unavailable maps to 409");

        AssertTrue(SecurityPolicy.IsBlockedSystemVariable("_.SECURELOAD"), "Prefix-normalized _.SECURELOAD blocked");
        AssertTrue(SecurityPolicy.IsBlockedSystemVariable("LOGFILENAME"), "LOGFILENAME blocked");
        AssertTrue(SecurityPolicy.IsValidEntityHandle("8000000000000001"), "Unsigned 64-bit high-bit handle accepted");
        AssertTrue(!SecurityPolicy.IsValidEntityHandle("0000"), "Zero handle rejected");
        AssertTrue(SecurityPolicy.IsSafePlotStyleName("monochrome.ctb"), "Standard CTB accepted");
        AssertTrue(SecurityPolicy.IsSafePlotStyleName("site.v1.ctb"), "Multi-dot CTB accepted");
        AssertTrue(SecurityPolicy.IsSafePlotStyleName("Screen 100.ctb", allowSpaces: true), "Space-containing ObjectARX plot_style accepted");
        AssertTrue(!SecurityPolicy.IsSafePlotStyleName("CON .ctb", allowSpaces: true), "Trailing-space CON plot_style rejected");
        AssertTrue(!SecurityPolicy.IsSafePlotStyleName(".ctb"), "Extensionless dotfile .ctb rejected");
        AssertTrue(!SecurityPolicy.IsSafePlotStyleName("mono\x7f.ctb"), "DEL control char in plot_style rejected");
        AssertTrue(!SecurityPolicy.IsSafePlotStyleName("mono\u0085.ctb"), "C1 control char in plot_style rejected");
        AssertTrue(!SecurityPolicy.IsSafePlotStyleName(@"\\attacker\share\evil.ctb"), "UNC plot_style rejected");
        AssertTrue(!SecurityPolicy.IsSafePlotStyleName(@"\"), "Backslash pause plot_style rejected");
        AssertTrue(!SecurityPolicy.IsSafePlotStyleName("Screen 100.ctb", allowSpaces: false), "Space-containing CLI plot_style rejected");
        AssertTrue(SecurityPolicy.IsSafeLayoutName("SHEET-01"), "Valid layout symbol accepted");
        AssertTrue(!SecurityPolicy.IsSafeLayoutName("SHEET 01", allowSpaces: false), "Space-containing CLI layout rejected");
        AssertTrue(!SecurityPolicy.IsSafeLayoutName("?"), "Prompt '?' layout rejected");

        AssertTrue(LineWeightPolicy.TryParseLineWeight("default", out int lwDef, out string lwDefDisp, out _), "LineWeight 'default' accepted");
        AssertEqual(LineWeightPolicy.DefaultValue, lwDef, "LineWeight default maps to -3");
        AssertEqual("default", lwDefDisp, "LineWeight default display");
        AssertTrue(LineWeightPolicy.TryParseLineWeight("0.25mm", out int lw25, out string lw25Disp, out _), "LineWeight '0.25mm' accepted");
        AssertEqual(25, lw25, "LineWeight 0.25mm maps to 25");
        AssertEqual("0.25", lw25Disp, "LineWeight 0.25mm display");
        AssertTrue(LineWeightPolicy.TryFromNumeric(0.5, out int lw50, out _, out _), "LineWeight numeric 0.5 accepted");
        AssertEqual(50, lw50, "LineWeight 0.5 maps to 50");
        AssertTrue(!LineWeightPolicy.TryParseLineWeight("ByLayer", out _, out _, out _), "LineWeight ByLayer rejected for layers");
        AssertTrue(!LineWeightPolicy.TryParseLineWeight("ByBlock", out _, out _, out _), "LineWeight ByBlock rejected for layers");
        AssertTrue(!LineWeightPolicy.TryFromNumeric(0.17, out _, out _, out _), "Non-ISO LineWeight 0.17 rejected");

        AssertTrue(DwgVersionPolicy.TryParseDwgVersion("current", out string dvCurName, out _), "DWG current accepted");
        AssertEqual("current", dvCurName, "DWG current canonical");
        AssertTrue(DwgVersionPolicy.TryParseDwgVersion("2018", out string dv18Name, out _), "DWG 2018 accepted");
        AssertEqual("AC1032", dv18Name, "DWG 2018 canonical");
        AssertTrue(!DwgVersionPolicy.TryParseDwgVersion("1995", out _, out _), "Unsupported DWG version rejected");
        AssertTrue(PlottingPolicy.TryParseViewDirectionInput("sw_iso", out _, out _), "PlottingPolicy accepts sw_iso preset");
        AssertTrue(!PlottingPolicy.TryParseViewDirectionInput("diagonal", out _, out _), "PlottingPolicy rejects invalid preset");
        AssertTrue(SecurityPolicy.TryNormalizeSpace(null, "A3_SHEET", out string inferredPaper, out _) && inferredPaper == "paper", "TryNormalizeSpace infers paper when layout_name provided");
        AssertTrue(!SecurityPolicy.IsValidLayerLinetypeName("ByLayer", out _), "ByLayer rejected as layer linetype");

        byte[] boundaryHead = Encoding.ASCII.GetBytes("GET /_ping HTTP/1.1\r\nHost: 127.0.0.1:5055\r\n\r\nBODY_TAIL");
        using (var msBoundary = new MemoryStream(boundaryHead))
        {
            HttpHeadReadResult boundaryRes = HttpWireCodec.ReadHeadAsync(msBoundary, maxHeaderBytes: 45).GetAwaiter().GetResult();
            AssertTrue(!boundaryRes.HeaderTooLarge, "Terminated header within maxHeaderBytes admitted");
            AssertEqual("BODY_TAIL", Encoding.ASCII.GetString(boundaryRes.LeftoverBytes), "Chunk bytes past maxHeaderBytes preserved after header terminator");
        }

        string dir = Path.Combine(Path.GetTempPath(), $"acad_sec_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string oversized = new string(' ', (int)InstanceDiscovery.MaxDescriptorBytes + 256);
            string payload = "{\"pid\":4242,\"port\":5055,\"token\":\"tok\",\"started_utc\":\"2026-11-22T00:00:00Z\",\"pad\":\"" + oversized + "\"}";
            File.WriteAllText(Path.Combine(dir, "4242.json"), payload, Encoding.UTF8);
            AssertTrue(InstanceDiscovery.FindNewestLive(dir, _ => true) is null, "Oversized discovery file ignored");
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    private static void TestReparsePointValidation()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"acad_reparse_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string realDir = Path.Combine(tempDir, "real_dir");
            Directory.CreateDirectory(realDir);
            string existingFile = Path.Combine(realDir, "existing.dwg");
            File.WriteAllText(existingFile, "dwg", Encoding.UTF8);

            // Valid existing file and valid non-existent nested target should pass.
            AssertTrue(
                SecurityPolicy.TryEnsureNoReparsePoints(existingFile, out string? existingErr),
                $"Existing regular file accepted (got error: {existingErr})");
            AssertTrue(existingErr is null, "Existing regular file error is null");

            string validNonExistent = Path.Combine(tempDir, "new_folder", "nested", "plan.dwg");
            AssertTrue(
                SecurityPolicy.TryEnsureNoReparsePoints(validNonExistent, out string? nonExistentErr),
                $"Valid non-existent nested target accepted (got error: {nonExistentErr})");
            AssertTrue(nonExistentErr is null, "Valid non-existent target error is null");

            // Mapped network drive rejection (using deterministic driveTypeResolver).
            AssertTrue(
                !SecurityPolicy.TryEnsureNoReparsePoints(@"Z:\drawings\plan.dwg", out string? netErr, _ => DriveType.Network),
                "Mapped network drive rejected");
            AssertTrue(
                netErr is not null && netErr.Contains("network", StringComparison.OrdinalIgnoreCase),
                "Network drive rejection message mentions network");
            AssertTrue(
                SecurityPolicy.TryEnsureNoReparsePoints(validNonExistent, out string? fixedErr, _ => DriveType.Fixed),
                $"Fixed drive accepted (got error: {fixedErr})");

            // Symlink creation on Windows requires SeCreateSymbolicLinkPrivilege (admin or Developer Mode).
            string danglingFileLink = Path.Combine(tempDir, "dangling_file.dwg");
            try
            {
                File.CreateSymbolicLink(danglingFileLink, Path.Combine(tempDir, "missing_target.dwg"));
            }
            catch (IOException ex) when (OperatingSystem.IsWindows() && ex.HResult == unchecked((int)0x80070522))
            {
                Console.WriteLine("  [NOTE] Symlink assertions skipped on Windows without SeCreateSymbolicLinkPrivilege (enable Developer Mode or run elevated).");
                return;
            }
            catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
            {
                Console.WriteLine("  [NOTE] Symlink assertions skipped on Windows without symlink privilege.");
                return;
            }

            AssertTrue(
                !SecurityPolicy.TryEnsureNoReparsePoints(danglingFileLink, out string? danglingFileErr),
                "Dangling file symlink rejected");
            AssertTrue(!string.IsNullOrWhiteSpace(danglingFileErr), "Dangling file symlink provides error message");

            // Dangling .bak sibling symlink should be rejected.
            string danglingBakLink = Path.Combine(tempDir, "drawing.bak");
            File.CreateSymbolicLink(danglingBakLink, Path.Combine(tempDir, "missing_backup.bak"));
            AssertTrue(
                !SecurityPolicy.TryEnsureNoReparsePoints(
                    Path.ChangeExtension(Path.Combine(tempDir, "drawing.dwg"), ".bak"),
                    out string? danglingBakErr),
                "Dangling .bak sibling symlink rejected");
            AssertTrue(!string.IsNullOrWhiteSpace(danglingBakErr), "Dangling .bak sibling provides error message");

            // Dangling directory symlink (both directly and as an ancestor) should be rejected.
            string danglingDirLink = Path.Combine(tempDir, "dangling_dir");
            Directory.CreateSymbolicLink(danglingDirLink, Path.Combine(tempDir, "missing_dir"));
            AssertTrue(
                !SecurityPolicy.TryEnsureNoReparsePoints(danglingDirLink, out string? danglingDirErr),
                "Dangling directory symlink rejected");
            AssertTrue(!string.IsNullOrWhiteSpace(danglingDirErr), "Dangling directory symlink provides error message");
            AssertTrue(
                !SecurityPolicy.TryEnsureNoReparsePoints(Path.Combine(danglingDirLink, "sub", "plan.dwg"), out _),
                "Target beneath dangling directory symlink rejected");

            // Nested ancestor symlink pointing to an existing directory should be rejected.
            string ancestorLink = Path.Combine(tempDir, "ancestor_link");
            Directory.CreateSymbolicLink(ancestorLink, realDir);
            AssertTrue(
                !SecurityPolicy.TryEnsureNoReparsePoints(Path.Combine(ancestorLink, "existing.dwg"), out _),
                "Existing file through ancestor symlink rejected");
            AssertTrue(
                !SecurityPolicy.TryEnsureNoReparsePoints(Path.Combine(ancestorLink, "sub", "new.dwg"), out _),
                "Non-existent child through nested ancestor symlink rejected");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static async Task TestFailClosedEndpointAndTokenConfigAsync()
    {
        // 1. GatewayProtocol.IsValidToken
        AssertTrue(GatewayProtocol.IsValidToken("valid-token_123!~"), "Visible printable ASCII token accepted");
        AssertTrue(!GatewayProtocol.IsValidToken(null), "Null token rejected");
        AssertTrue(!GatewayProtocol.IsValidToken(""), "Empty token rejected");
        AssertTrue(!GatewayProtocol.IsValidToken(" "), "Space-only token rejected");
        AssertTrue(!GatewayProtocol.IsValidToken("tok with space"), "Embedded space rejected");
        AssertTrue(!GatewayProtocol.IsValidToken("tok\r\nX-Injected: 1"), "CRLF rejected");
        AssertTrue(!GatewayProtocol.IsValidToken("tok\nline"), "LF rejected");
        AssertTrue(!GatewayProtocol.IsValidToken("tok\t1"), "Tab rejected");
        AssertTrue(!GatewayProtocol.IsValidToken("tok\0nul"), "NUL rejected");
        AssertTrue(!GatewayProtocol.IsValidToken("tok\x7f"), "DEL rejected");
        AssertTrue(!GatewayProtocol.IsValidToken("tök"), "Non-ASCII rejected");

        // 2. InstanceDiscovery skips descriptors with malformed tokens
        string tempDir = Path.Combine(Path.GetTempPath(), $"acad-token-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        int currentPid = Environment.ProcessId;
        string? origUrl = Environment.GetEnvironmentVariable("AUTOCAD_GATEWAY_URL");
        string? origPort = Environment.GetEnvironmentVariable("AUTOCAD_GATEWAY_PORT");
        string? origToken = Environment.GetEnvironmentVariable("AUTOCAD_GATEWAY_TOKEN");
        try
        {
            File.WriteAllText(
                Path.Combine(tempDir, "101.json"),
                "{\"pid\":101,\"port\":5101,\"token\":\"bad\\r\\nX-Evil: 1\",\"started_utc\":\"2026-11-22T12:00:00Z\"}",
                Encoding.UTF8);
            File.WriteAllText(
                Path.Combine(tempDir, "102.json"),
                "{\"pid\":102,\"port\":5102,\"token\":\"bad token\",\"started_utc\":\"2026-11-22T11:59:00Z\"}",
                Encoding.UTF8);
            File.WriteAllText(
                Path.Combine(tempDir, "103.json"),
                "{\"pid\":103,\"port\":5103,\"token\":\"t\\u00f6k\",\"started_utc\":\"2026-11-22T11:58:00Z\"}",
                Encoding.UTF8);
            File.WriteAllText(
                Path.Combine(tempDir, $"{currentPid}.json"),
                $"{{\"pid\":{currentPid},\"port\":5140,\"token\":\"valid-live-token\",\"started_utc\":\"2099-01-01T00:00:00Z\"}}",
                Encoding.UTF8);

            Func<int, bool> alive = pid => pid == currentPid || pid is 101 or 102 or 103;
            InstanceDescriptor? discovered = InstanceDiscovery.FindNewestLive(tempDir, alive);
            AssertTrue(discovered is not null, "Valid descriptor still discovered");
            AssertEqual(currentPid, discovered!.Pid, "Malformed token descriptors skipped");
            AssertEqual("valid-live-token", discovered.Token, "Valid token returned");

            // Descriptor missing started_utc is rejected to prevent bypassing PID-reuse checks
            string noStartedDir = Path.Combine(tempDir, "no_started");
            Directory.CreateDirectory(noStartedDir);
            File.WriteAllText(
                Path.Combine(noStartedDir, $"{currentPid}.json"),
                $"{{\"pid\":{currentPid},\"port\":5141,\"token\":\"valid-no-started\"}}",
                Encoding.UTF8);
            AssertTrue(InstanceDiscovery.FindNewestLive(noStartedDir, pid => pid == currentPid) is null,
                "Descriptor without started_utc is rejected");

            // 3. AutoCADGatewayClient.ResolveEndpoint behavior
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_URL", null);
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_PORT", null);
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_TOKEN", null);

            var (autoUri, autoTok) = AutoCADGatewayClient.ResolveEndpoint(tempDir);
            AssertEqual("http://127.0.0.1:5140/", autoUri.AbsoluteUri, "Zero-config discovers live descriptor");
            AssertEqual("valid-live-token", autoTok, "Zero-config adopts live descriptor token");

            // Blank env vars preserve zero-config discovery
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_URL", "   ");
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_PORT", "");
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_TOKEN", "  ");
            var (blankUri, blankTok) = AutoCADGatewayClient.ResolveEndpoint(tempDir);
            AssertEqual("http://127.0.0.1:5140/", blankUri.AbsoluteUri, "Blank env vars preserve discovery");
            AssertEqual("valid-live-token", blankTok, "Blank env vars preserve live token");

            // Explicit valid port without matching descriptor must not fall back to FindNewestLive
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_URL", null);
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_PORT", "5199");
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_TOKEN", null);
            var (portOnlyUri, portOnlyTok) = AutoCADGatewayClient.ResolveEndpoint(tempDir);
            AssertEqual("http://127.0.0.1:5199/", portOnlyUri.AbsoluteUri, "Explicit port honored");
            AssertEqual(string.Empty, portOnlyTok, "Unmatched explicit port does not adopt another instance token");

            // Matching port and URL accepted
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_PORT", "5060");
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_URL", "http://localhost:5060");
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_TOKEN", "explicit-token");
            var (matchUri, matchTok) = AutoCADGatewayClient.ResolveEndpoint(tempDir);
            AssertEqual("http://127.0.0.1:5060/", matchUri.AbsoluteUri, "Matching port and URL accepted");
            AssertEqual("explicit-token", matchTok, "Explicit token returned");

            // Conflicting port and URL fail closed
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_PORT", "5061");
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_URL", "http://127.0.0.1:5060");
            AssertThrows<InvalidOperationException>(
                () => AutoCADGatewayClient.ResolveEndpoint(tempDir),
                "Conflicting port and URL throws InvalidOperationException");

            // Invalid port fails closed
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_URL", null);
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_PORT", "not-a-port");
            AssertThrows<InvalidOperationException>(
                () => AutoCADGatewayClient.ResolveEndpoint(tempDir),
                "Invalid AUTOCAD_GATEWAY_PORT throws InvalidOperationException");

            // Non-loopback or non-HTTP URL fails closed
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_PORT", null);
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_URL", "http://evil.example:5055");
            AssertThrows<InvalidOperationException>(
                () => AutoCADGatewayClient.ResolveEndpoint(tempDir),
                "Non-loopback AUTOCAD_GATEWAY_URL throws InvalidOperationException");

            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_URL", "file:///C:/secret");
            AssertThrows<InvalidOperationException>(
                () => AutoCADGatewayClient.ResolveEndpoint(tempDir),
                "Non-HTTP AUTOCAD_GATEWAY_URL throws InvalidOperationException");

            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_URL", "http://127.0.0.1:0");
            AssertThrows<InvalidOperationException>(
                () => AutoCADGatewayClient.ResolveEndpoint(tempDir),
                "Port 0 AUTOCAD_GATEWAY_URL throws InvalidOperationException");

            // Invalid token fails closed
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_URL", "http://127.0.0.1:5060");
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_TOKEN", "bad\r\nX-Evil: 1");
            AssertThrows<InvalidOperationException>(
                () => AutoCADGatewayClient.ResolveEndpoint(tempDir),
                "CRLF AUTOCAD_GATEWAY_TOKEN throws InvalidOperationException");

            // 4. SendAsync catches config error before retrying and returns config_error envelope
            int handlerCalls = 0;
            using var httpClient = new HttpClient(new CountingStubHandler(() => handlerCalls++));
            var gatewayClient = new AutoCADGatewayClient(httpClient);
            gatewayClient.InvalidateDiscoveryCache();

            string rawResponse = await gatewayClient.PingGatewayAsync();
            AssertEqual(0, handlerCalls, "HTTP handler must not be called on config_error");
            using JsonDocument doc = JsonDocument.Parse(rawResponse);
            AssertEqual("error", doc.RootElement.GetProperty("status").GetString(), "config_error status");
            AssertTrue(!doc.RootElement.GetProperty("ok").GetBoolean(), "config_error ok is false");
            AssertEqual("config_error", doc.RootElement.GetProperty("error").GetProperty("code").GetString(), "config_error code");

            // 5. Empty instance directory with no explicit URL/port fails closed (no 5055 fallback)
            string emptyDir = Path.Combine(tempDir, "empty_instances");
            Directory.CreateDirectory(emptyDir);
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_URL", null);
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_PORT", null);
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_TOKEN", "static-secret-token");
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_INSTANCE_DIR", emptyDir);
            AssertTrue(!AutoCADGatewayClient.TryResolveEndpoint(out Uri? noUri, out string noTok, emptyDir),
                "TryResolveEndpoint returns false with no live descriptor and no explicit endpoint");
            AssertTrue(noUri is null && string.IsNullOrEmpty(noTok),
                "No fallback URI or token returned when discovery fails");
            int unreachCalls = 0;
            using var unreachHttp = new HttpClient(new CountingStubHandler(() => unreachCalls++));
            var unreachClient = new AutoCADGatewayClient(unreachHttp);
            unreachClient.InvalidateDiscoveryCache();
            string unreachRaw = await unreachClient.PingGatewayAsync();
            AssertEqual(0, unreachCalls, "No HTTP request sent to default port 5055 without live descriptor");
            using (JsonDocument unreachDoc = JsonDocument.Parse(unreachRaw))
            {
                AssertEqual("gateway_unreachable",
                    unreachDoc.RootElement.GetProperty("error").GetProperty("code").GetString(),
                    "Returns gateway_unreachable when no live instance is discovered");
            }
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_INSTANCE_DIR", null);
        }
        finally
        {
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_URL", origUrl);
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_PORT", origPort);
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_TOKEN", origToken);
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static void TestSafeDefaultsAndConsoleGuard()
    {
        // 1. Safe-by-default environment flags remain enabled unless explicitly set to "0"
        AssertTrue(SecurityPolicy.IsEnabledByDefault(null), "Null env var defaults to enabled");
        AssertTrue(SecurityPolicy.IsEnabledByDefault(string.Empty), "Empty env var defaults to enabled");
        AssertTrue(SecurityPolicy.IsEnabledByDefault("1"), "Explicit 1 stays enabled");
        AssertTrue(SecurityPolicy.IsEnabledByDefault("false"), "Non-zero string stays enabled");
        AssertTrue(!SecurityPolicy.IsEnabledByDefault("0"), "Explicit 0 opts out");
        AssertTrue(!SecurityPolicy.IsEnabledByDefault(" 0 "), "Trimmed 0 opts out");

        // 2. Opt-in environment flags remain disabled unless explicitly set to "1"
        AssertTrue(!SecurityPolicy.IsOptInEnabled(null), "Null opt-in env var defaults to disabled");
        AssertTrue(!SecurityPolicy.IsOptInEnabled("0"), "0 opt-in env var disabled");
        AssertTrue(!SecurityPolicy.IsOptInEnabled("true"), "Non-1 opt-in env var disabled");
        AssertTrue(SecurityPolicy.IsOptInEnabled("1"), "Explicit 1 opt-in enabled");
        AssertTrue(SecurityPolicy.IsOptInEnabled(" 1 "), "Trimmed 1 opt-in enabled");

        // 3. New 403 error code mappings
        AssertEqual(403, GatewayProtocol.MapErrorCodeToHttpStatus("edit_guard_console_only"), "edit_guard_console_only maps to 403");
        AssertEqual(403, GatewayProtocol.MapErrorCodeToHttpStatus("blocked_command"), "blocked_command maps to 403");

        // 4. Execute command filter blocks AI_* Gateway control commands regardless of prefixes or newlines
        AssertTrue(SecurityPolicy.IsBlockedExecuteCommand("AI_EDIT_GUARD"), "Bare AI_EDIT_GUARD blocked");
        AssertTrue(SecurityPolicy.IsBlockedExecuteCommand("_AI_EDIT_GUARD"), "Underscore-prefixed _AI_EDIT_GUARD blocked");
        AssertTrue(SecurityPolicy.IsBlockedExecuteCommand("\nAI_RESTRICTED_MODE\n"), "Newline-prefixed AI_RESTRICTED_MODE blocked");
        AssertTrue(SecurityPolicy.IsBlockedExecuteCommand("  \x03\x03_.-ai_allow_edit\n"), "Mixed prefix/case/cancel ai_allow_edit blocked");
        AssertTrue(SecurityPolicy.IsBlockedExecuteCommand("_.ZOOM\nE\nAI_EDIT_GUARD\n"), "Chained AI_EDIT_GUARD after ZOOM blocked");
        AssertTrue(SecurityPolicy.IsBlockedExecuteCommand("_.REGEN;AI_START_SERVER"), "Semicolon-chained AI_START_SERVER blocked");
        AssertTrue(SecurityPolicy.IsBlockedExecuteCommand("_.REGEN AI_EDIT_GUARD\n"), "Space-chained AI_EDIT_GUARD blocked");
        AssertTrue(SecurityPolicy.IsBlockedExecuteCommand("_.ZOOM _E\tAI_ALLOW_EDIT\n"), "Tab-chained AI_ALLOW_EDIT blocked");
        AssertTrue(SecurityPolicy.IsBlockedExecuteCommand("\u001bAI_EDIT_GUARD\n"), "ESC-prefixed AI_EDIT_GUARD blocked");
        AssertTrue(SecurityPolicy.IsBlockedExecuteCommand("(command \"AI_EDIT_GUARD\")\n"), "Inline LISP command AI_EDIT_GUARD blocked");
        AssertTrue(SecurityPolicy.IsBlockedExecuteCommand("(command (strcat \"AI_\" \"EDIT_GUARD\"))\n"), "Inline LISP dynamic command blocked");
        AssertTrue(SecurityPolicy.IsBlockedExecuteCommand("(command-s \"AI_ALLOW_EDIT\")\n"), "Inline LISP command-s blocked");
        AssertTrue(SecurityPolicy.IsBlockedExecuteCommand("(vl-cmdf \"AI_STOP_SERVER\")\n"), "Inline LISP vl-cmdf blocked");
        AssertTrue(!SecurityPolicy.IsBlockedExecuteCommand("_.ZOOM\nE\n"), "Normal ZOOM command allowed");
        AssertTrue(!SecurityPolicy.IsBlockedExecuteCommand("_.-LAYER\n_M\nWALLS\n\n"), "Normal LAYER command allowed");
        AssertTrue(!SecurityPolicy.IsBlockedExecuteCommand("_.LINE 0,0 10,10 \n"), "Normal LINE command allowed");
        AssertTrue(!SecurityPolicy.IsBlockedExecuteCommand("_.TEXT 0,0 2.5 0 Plan (1:100)\n"), "Normal TEXT with parentheses allowed");

        // 5b. Console-only sink guard policy
        AssertTrue(SecurityPolicy.IsInteractiveConsoleCommandAllowed(0, lispEvaluating: false, executeInFlight: false),
            "Interactive console command allowed when idle");
        AssertTrue(!SecurityPolicy.IsInteractiveConsoleCommandAllowed(CommandLineState.ScriptActiveBit, lispEvaluating: false, executeInFlight: false),
            "Console command blocked while script active");
        AssertTrue(!SecurityPolicy.IsInteractiveConsoleCommandAllowed(CommandLineState.LispActiveBit, lispEvaluating: false, executeInFlight: false),
            "Console command blocked while AutoLISP active");
        AssertTrue(!SecurityPolicy.IsInteractiveConsoleCommandAllowed(0, lispEvaluating: true, executeInFlight: false),
            "Console command blocked while LispBridge evaluating");
        AssertTrue(!SecurityPolicy.IsInteractiveConsoleCommandAllowed(0, lispEvaluating: false, executeInFlight: true),
            "Console command blocked while /execute dispatch in flight");

        // 5c. Expanded sysvar denylist, Restricted Mode allowlist, and UNC/control filtering
        foreach (string blocked in new[]
        {
            "MTEXTED", "SECUREREMOTEACCESS", "LOGFILEPATH", "ACTPATH", "ACTRECPATH",
            "XLOADPATH", "FONTALT", "FONTMAP", "DCTCUST", "DCTMAIN", "TOOLPALETTEPATH",
            "INETLOCATION", "SYSMON", "HPMAXLINES", "PROXYNOTICE", "DWGCHECK", "SDI",
            "STARTUP", "NOMUTT", "XLOADCTL", "LISPSYS", "REMEMBERFOLDERS", "HYPERLINKBASE",
        })
        {
            AssertTrue(SecurityPolicy.IsBlockedSystemVariable(blocked), $"Blocked sysvar rejected: {blocked}");
            AssertTrue(SecurityPolicy.IsBlockedSystemVariable($"_.{blocked}"), $"Prefixed blocked sysvar rejected: _.{blocked}");
            GuardDecision sysvarDenied = SecurityPolicy.EvaluateSetSystemVariableGuard(blocked, restrictedModeEnabled: true);
            AssertTrue(!sysvarDenied.Allowed && sysvarDenied.ErrorCode == "forbidden", $"EvaluateSetSystemVariableGuard blocks {blocked}");
        }

        AssertTrue(SecurityPolicy.EvaluateSetSystemVariableGuard("INSUNITS", restrictedModeEnabled: true).Allowed,
            "Drawing-scoped INSUNITS allowed in Restricted Mode");
        AssertTrue(SecurityPolicy.EvaluateSetSystemVariableGuard("DIMSCALE", restrictedModeEnabled: true).Allowed,
            "Drawing-scoped DIMSCALE allowed in Restricted Mode");
        GuardDecision nonAllowlistedRestricted = SecurityPolicy.EvaluateSetSystemVariableGuard("UNKNOWN_PROFILE_VAR", restrictedModeEnabled: true);
        AssertTrue(!nonAllowlistedRestricted.Allowed && nonAllowlistedRestricted.ErrorCode == "restricted_mode",
            "Non-allowlisted sysvar denied in Restricted Mode");
        GuardDecision uncSysvar = SecurityPolicy.EvaluateSetSystemVariableGuard("CLAYER", restrictedModeEnabled: true, stringValue: @"\\attacker\share\layer");
        AssertTrue(!uncSysvar.Allowed && uncSysvar.ErrorCode == "forbidden",
            "UNC string sysvar value rejected");
        GuardDecision ctrlSysvar = SecurityPolicy.EvaluateSetSystemVariableGuard("CLAYER", restrictedModeEnabled: true, stringValue: "A\nB");
        AssertTrue(!ctrlSysvar.Allowed && ctrlSysvar.ErrorCode == "forbidden",
            "Control char string sysvar value rejected");

        // 5. LispBridge dispatch expression omits (vl-load-com) by default and passes syntax validation
        string defaultDispatch = LispSyntax.BuildDispatchExpression("amcp1234", allowLispCom: false);
        AssertTrue(!defaultDispatch.Contains("vl-load-com", StringComparison.OrdinalIgnoreCase), "Default LISP dispatch omits vl-load-com");
        AssertTrue(LispSyntax.Validate(defaultDispatch) is null, "Default LISP dispatch is syntactically balanced");

        string comDispatch = LispSyntax.BuildDispatchExpression("amcp1234", allowLispCom: true);
        AssertTrue(comDispatch.Contains("(vl-load-com)", StringComparison.Ordinal), "Opt-in LISP dispatch includes (vl-load-com)");
        AssertTrue(LispSyntax.Validate(comDispatch) is null, "Opt-in LISP dispatch is syntactically balanced");

        // 6. Agent guide directs callers to AI_ALLOW_EDIT rather than allow_edit_document
        string guide = GatewayToolCatalog.BuildAgentGuideText();
        AssertTrue(guide.Contains("AI_ALLOW_EDIT", StringComparison.Ordinal), "Agent guide mentions AI_ALLOW_EDIT");
        AssertTrue(!guide.Contains("Call allow_edit_document", StringComparison.Ordinal), "Agent guide does not coach allow_edit_document");
    }

    private static void TestDocumentLifecycleGuards()
    {
        // 1. Save bak_and_rename resolution
        AssertTrue(SecurityPolicy.ResolveSaveBakAndRename(null, isInPlace: true), "Omitted bak_and_rename defaults true for in-place saves");
        AssertTrue(!SecurityPolicy.ResolveSaveBakAndRename(null, isInPlace: false), "Omitted bak_and_rename defaults false for new-path saves");
        AssertTrue(SecurityPolicy.ResolveSaveBakAndRename(false, isInPlace: true), "In-place save always enables bak_and_rename");
        AssertTrue(SecurityPolicy.ResolveSaveBakAndRename(true, isInPlace: false), "Explicit bak_and_rename=true preserved for new-path saves");
        AssertTrue(!SecurityPolicy.ResolveSaveBakAndRename(false, isInPlace: false), "Explicit bak_and_rename=false preserved for new-path saves");

        // 2. SaveDrawing guard matrix
        GuardDecision saveCopyUnmanagedEditGuard = SecurityPolicy.EvaluateSaveDocumentGuard(
            editGuardEnabled: true, restrictedModeEnabled: false,
            isManaged: false, isReadOnly: false,
            isInPlace: false, bakAndRename: false,
            existed: false, overwrite: false, createDirectories: false);
        AssertTrue(saveCopyUnmanagedEditGuard.Allowed, "Read-only copy export on unmanaged drawing allowed under Edit Guard");

        GuardDecision saveCopyReadOnlyEditGuard = SecurityPolicy.EvaluateSaveDocumentGuard(
            editGuardEnabled: true, restrictedModeEnabled: false,
            isManaged: false, isReadOnly: true,
            isInPlace: false, bakAndRename: false,
            existed: false, overwrite: false, createDirectories: false);
        AssertTrue(saveCopyReadOnlyEditGuard.Allowed, "Copy export without rebinding allowed on read-only unmanaged drawing under Edit Guard");

        GuardDecision saveInPlaceUnmanaged = SecurityPolicy.EvaluateSaveDocumentGuard(
            editGuardEnabled: true, restrictedModeEnabled: false,
            isManaged: false, isReadOnly: false,
            isInPlace: true, bakAndRename: true,
            existed: true, overwrite: false, createDirectories: false);
        AssertTrue(!saveInPlaceUnmanaged.Allowed && saveInPlaceUnmanaged.ErrorCode == "edit_guard",
            "In-place save on unmanaged drawing blocked by Edit Guard");

        GuardDecision saveRebindUnmanaged = SecurityPolicy.EvaluateSaveDocumentGuard(
            editGuardEnabled: true, restrictedModeEnabled: false,
            isManaged: false, isReadOnly: false,
            isInPlace: false, bakAndRename: true,
            existed: false, overwrite: false, createDirectories: false);
        AssertTrue(!saveRebindUnmanaged.Allowed && saveRebindUnmanaged.ErrorCode == "edit_guard",
            "New-path bak_and_rename=true on unmanaged drawing blocked by Edit Guard");

        GuardDecision saveOverwriteUnmanaged = SecurityPolicy.EvaluateSaveDocumentGuard(
            editGuardEnabled: true, restrictedModeEnabled: false,
            isManaged: false, isReadOnly: false,
            isInPlace: false, bakAndRename: false,
            existed: true, overwrite: true, createDirectories: false);
        AssertTrue(!saveOverwriteUnmanaged.Allowed && saveOverwriteUnmanaged.ErrorCode == "edit_guard",
            "Overwriting existing file from unmanaged drawing blocked by Edit Guard");

        GuardDecision saveMkdirUnmanaged = SecurityPolicy.EvaluateSaveDocumentGuard(
            editGuardEnabled: true, restrictedModeEnabled: false,
            isManaged: false, isReadOnly: false,
            isInPlace: false, bakAndRename: false,
            existed: false, overwrite: false, createDirectories: true);
        AssertTrue(!saveMkdirUnmanaged.Allowed && saveMkdirUnmanaged.ErrorCode == "edit_guard",
            "Directory creation on unmanaged drawing blocked by Edit Guard");

        GuardDecision saveReadOnlyRebind = SecurityPolicy.EvaluateSaveDocumentGuard(
            editGuardEnabled: false, restrictedModeEnabled: false,
            isManaged: true, isReadOnly: true,
            isInPlace: false, bakAndRename: true,
            existed: false, overwrite: false, createDirectories: false);
        AssertTrue(!saveReadOnlyRebind.Allowed && saveReadOnlyRebind.ErrorCode == "read_only",
            "Rebinding read-only drawing via bak_and_rename=true blocked with read_only");

        GuardDecision saveReadOnlyInPlace = SecurityPolicy.EvaluateSaveDocumentGuard(
            editGuardEnabled: false, restrictedModeEnabled: false,
            isManaged: true, isReadOnly: true,
            isInPlace: true, bakAndRename: true,
            existed: true, overwrite: false, createDirectories: false);
        AssertTrue(!saveReadOnlyInPlace.Allowed && saveReadOnlyInPlace.ErrorCode == "read_only",
            "In-place save on read-only drawing blocked with read_only");

        GuardDecision saveUnmanagedRestricted = SecurityPolicy.EvaluateSaveDocumentGuard(
            editGuardEnabled: false, restrictedModeEnabled: true,
            isManaged: false, isReadOnly: false,
            isInPlace: false, bakAndRename: false,
            existed: false, overwrite: false, createDirectories: false);
        AssertTrue(!saveUnmanagedRestricted.Allowed && saveUnmanagedRestricted.ErrorCode == "restricted_mode",
            "Unmanaged save blocked under restricted mode");

        GuardDecision saveMkdirRestricted = SecurityPolicy.EvaluateSaveDocumentGuard(
            editGuardEnabled: true, restrictedModeEnabled: true,
            isManaged: true, isReadOnly: false,
            isInPlace: false, bakAndRename: false,
            existed: false, overwrite: false, createDirectories: true);
        AssertTrue(!saveMkdirRestricted.Allowed && saveMkdirRestricted.ErrorCode == "restricted_mode",
            "create_directories=true blocked under restricted mode even on managed drawing");

        GuardDecision saveManagedRestricted = SecurityPolicy.EvaluateSaveDocumentGuard(
            editGuardEnabled: true, restrictedModeEnabled: true,
            isManaged: true, isReadOnly: false,
            isInPlace: true, bakAndRename: true,
            existed: true, overwrite: false, createDirectories: false);
        AssertTrue(saveManagedRestricted.Allowed,
            "Managed writable save without directory creation allowed under restricted mode");

        // 3. CancelCommand guard matrix
        GuardDecision cancelRestricted = SecurityPolicy.EvaluateCancelCommandGuard(
            editGuardEnabled: false, restrictedModeEnabled: true, isManaged: true, isReadOnly: false);
        AssertTrue(!cancelRestricted.Allowed && cancelRestricted.ErrorCode == "restricted_mode",
            "cancel_command blocked under restricted mode");

        GuardDecision cancelUnmanagedEditGuard = SecurityPolicy.EvaluateCancelCommandGuard(
            editGuardEnabled: true, restrictedModeEnabled: false, isManaged: false, isReadOnly: false);
        AssertTrue(!cancelUnmanagedEditGuard.Allowed && cancelUnmanagedEditGuard.ErrorCode == "edit_guard",
            "cancel_command blocked on unmanaged drawing under Edit Guard");

        GuardDecision cancelReadOnly = SecurityPolicy.EvaluateCancelCommandGuard(
            editGuardEnabled: false, restrictedModeEnabled: false, isManaged: true, isReadOnly: true);
        AssertTrue(!cancelReadOnly.Allowed && cancelReadOnly.ErrorCode == "read_only",
            "cancel_command blocked on read-only drawing");

        GuardDecision cancelManaged = SecurityPolicy.EvaluateCancelCommandGuard(
            editGuardEnabled: true, restrictedModeEnabled: false, isManaged: true, isReadOnly: false);
        AssertTrue(cancelManaged.Allowed,
            "cancel_command allowed on managed writable drawing under Edit Guard");

        // 4. OpenDrawing read_only default and guard matrix
        AssertTrue(!SecurityPolicy.ResolveOpenReadOnly(null, editGuardEnabled: false, restrictedModeEnabled: false),
            "open_drawing defaults read_only=false when Edit Guard and restricted mode are off");
        AssertTrue(SecurityPolicy.ResolveOpenReadOnly(null, editGuardEnabled: true, restrictedModeEnabled: false),
            "open_drawing defaults read_only=true when Edit Guard is active");
        AssertTrue(SecurityPolicy.ResolveOpenReadOnly(null, editGuardEnabled: false, restrictedModeEnabled: true),
            "open_drawing defaults read_only=true when restricted mode is active");
        AssertTrue(!SecurityPolicy.ResolveOpenReadOnly(false, editGuardEnabled: true, restrictedModeEnabled: true),
            "Explicit read_only=false preserved for guard evaluation");

        GuardDecision openWritableRestricted = SecurityPolicy.EvaluateOpenDrawingGuard(
            editGuardEnabled: false, restrictedModeEnabled: true,
            effectiveReadOnly: false, hasActiveDocument: false, activeIsManaged: true,
            alreadyOpen: false, targetIsManaged: false, isSameDocument: false);
        AssertTrue(!openWritableRestricted.Allowed && openWritableRestricted.ErrorCode == "restricted_mode",
            "open_drawing read_only=false rejected with restricted_mode");

        GuardDecision openWritableEditGuard = SecurityPolicy.EvaluateOpenDrawingGuard(
            editGuardEnabled: true, restrictedModeEnabled: false,
            effectiveReadOnly: false, hasActiveDocument: false, activeIsManaged: true,
            alreadyOpen: false, targetIsManaged: false, isSameDocument: false);
        AssertTrue(!openWritableEditGuard.Allowed && openWritableEditGuard.ErrorCode == "edit_guard",
            "open_drawing read_only=false for new file rejected under Edit Guard");

        GuardDecision openZeroDocReadOnly = SecurityPolicy.EvaluateOpenDrawingGuard(
            editGuardEnabled: true, restrictedModeEnabled: true,
            effectiveReadOnly: true, hasActiveDocument: false, activeIsManaged: true,
            alreadyOpen: false, targetIsManaged: false, isSameDocument: false);
        AssertTrue(openZeroDocReadOnly.Allowed,
            "open_drawing read_only=true in zero-document state allowed under Edit Guard and restricted mode");

        GuardDecision openAwayFromUnmanagedEditGuard = SecurityPolicy.EvaluateOpenDrawingGuard(
            editGuardEnabled: true, restrictedModeEnabled: false,
            effectiveReadOnly: true, hasActiveDocument: true, activeIsManaged: false,
            alreadyOpen: false, targetIsManaged: false, isSameDocument: false);
        AssertTrue(!openAwayFromUnmanagedEditGuard.Allowed && openAwayFromUnmanagedEditGuard.ErrorCode == "edit_guard",
            "open_drawing rejects switching focus away from unmanaged active drawing under Edit Guard");

        GuardDecision openAwayFromUnmanagedRestricted = SecurityPolicy.EvaluateOpenDrawingGuard(
            editGuardEnabled: false, restrictedModeEnabled: true,
            effectiveReadOnly: true, hasActiveDocument: true, activeIsManaged: false,
            alreadyOpen: false, targetIsManaged: false, isSameDocument: false);
        AssertTrue(!openAwayFromUnmanagedRestricted.Allowed && openAwayFromUnmanagedRestricted.ErrorCode == "restricted_mode",
            "open_drawing rejects switching focus away from unmanaged active drawing under restricted mode");

        GuardDecision openAlreadyOpenUnmanaged = SecurityPolicy.EvaluateOpenDrawingGuard(
            editGuardEnabled: true, restrictedModeEnabled: false,
            effectiveReadOnly: true, hasActiveDocument: true, activeIsManaged: true,
            alreadyOpen: true, targetIsManaged: false, isSameDocument: false);
        AssertTrue(!openAlreadyOpenUnmanaged.Allowed && openAlreadyOpenUnmanaged.ErrorCode == "edit_guard",
            "open_drawing rejects activating an already-open unmanaged drawing under Edit Guard");

        GuardDecision openAlreadyOpenManaged = SecurityPolicy.EvaluateOpenDrawingGuard(
            editGuardEnabled: true, restrictedModeEnabled: true,
            effectiveReadOnly: true, hasActiveDocument: true, activeIsManaged: true,
            alreadyOpen: true, targetIsManaged: true, isSameDocument: false);
        AssertTrue(openAlreadyOpenManaged.Allowed,
            "open_drawing allows focusing an already-open managed drawing from a managed active drawing");

        // 5. ActivateDocument focus guard matrix
        GuardDecision activateUnmanagedEditGuard = SecurityPolicy.EvaluateDocumentFocusGuard(
            editGuardEnabled: true, restrictedModeEnabled: false,
            hasActiveDocument: true, activeIsManaged: true, targetIsManaged: false, isSameDocument: false);
        AssertTrue(!activateUnmanagedEditGuard.Allowed && activateUnmanagedEditGuard.ErrorCode == "edit_guard",
            "activate_document rejects activating unmanaged drawing under Edit Guard");

        GuardDecision activateAwayFromUnmanagedEditGuard = SecurityPolicy.EvaluateDocumentFocusGuard(
            editGuardEnabled: true, restrictedModeEnabled: false,
            hasActiveDocument: true, activeIsManaged: false, targetIsManaged: true, isSameDocument: false);
        AssertTrue(!activateAwayFromUnmanagedEditGuard.Allowed && activateAwayFromUnmanagedEditGuard.ErrorCode == "edit_guard",
            "activate_document rejects switching away from unmanaged active drawing under Edit Guard");

        GuardDecision activateUnmanagedRestricted = SecurityPolicy.EvaluateDocumentFocusGuard(
            editGuardEnabled: false, restrictedModeEnabled: true,
            hasActiveDocument: true, activeIsManaged: true, targetIsManaged: false, isSameDocument: false);
        AssertTrue(!activateUnmanagedRestricted.Allowed && activateUnmanagedRestricted.ErrorCode == "restricted_mode",
            "activate_document rejects activating unmanaged drawing under restricted mode");

        GuardDecision activateAwayFromUnmanagedRestricted = SecurityPolicy.EvaluateDocumentFocusGuard(
            editGuardEnabled: false, restrictedModeEnabled: true,
            hasActiveDocument: true, activeIsManaged: false, targetIsManaged: true, isSameDocument: false);
        AssertTrue(!activateAwayFromUnmanagedRestricted.Allowed && activateAwayFromUnmanagedRestricted.ErrorCode == "restricted_mode",
            "activate_document rejects switching away from unmanaged active drawing under restricted mode");

        GuardDecision activateManagedToManaged = SecurityPolicy.EvaluateDocumentFocusGuard(
            editGuardEnabled: true, restrictedModeEnabled: true,
            hasActiveDocument: true, activeIsManaged: true, targetIsManaged: true, isSameDocument: false);
        AssertTrue(activateManagedToManaged.Allowed,
            "activate_document allows switching between managed drawings under Edit Guard and restricted mode");

        GuardDecision activateUnguarded = SecurityPolicy.EvaluateDocumentFocusGuard(
            editGuardEnabled: false, restrictedModeEnabled: false,
            hasActiveDocument: true, activeIsManaged: false, targetIsManaged: false, isSameDocument: false);
        AssertTrue(activateUnguarded.Allowed,
            "activate_document preserves default behavior when Edit Guard and restricted mode are off");

        AssertEqual(403, GatewayProtocol.MapErrorCodeToHttpStatus("edit_guard"), "edit_guard maps to 403");
        AssertEqual(403, GatewayProtocol.MapErrorCodeToHttpStatus("restricted_mode"), "restricted_mode maps to 403");
        AssertEqual(409, GatewayProtocol.MapErrorCodeToHttpStatus("read_only"), "read_only maps to 409");
        AssertEqual(409, GatewayProtocol.MapErrorCodeToHttpStatus("busy"), "busy maps to 409");

        // 6. CloseDocument and PlotPdf guard matrices
        GuardDecision closeRestrictedUnmanaged = SecurityPolicy.EvaluateCloseDocumentGuard(
            editGuardEnabled: false, restrictedModeEnabled: true, isManaged: false);
        AssertTrue(!closeRestrictedUnmanaged.Allowed && closeRestrictedUnmanaged.ErrorCode == "restricted_mode",
            "close_document blocked on unmanaged drawing under Restricted Mode even when Edit Guard is off");

        GuardDecision closeEditGuardUnmanaged = SecurityPolicy.EvaluateCloseDocumentGuard(
            editGuardEnabled: true, restrictedModeEnabled: false, isManaged: false);
        AssertTrue(!closeEditGuardUnmanaged.Allowed && closeEditGuardUnmanaged.ErrorCode == "edit_guard",
            "close_document blocked on unmanaged drawing under Edit Guard");

        GuardDecision closeManaged = SecurityPolicy.EvaluateCloseDocumentGuard(
            editGuardEnabled: true, restrictedModeEnabled: true, isManaged: true);
        AssertTrue(closeManaged.Allowed,
            "close_document allowed on managed drawing");

        GuardDecision plotMkdirRestricted = SecurityPolicy.EvaluatePlotPdfGuard(
            restrictedModeEnabled: true, createDirectories: true);
        AssertTrue(!plotMkdirRestricted.Allowed && plotMkdirRestricted.ErrorCode == "restricted_mode",
            "export_pdf create_directories=true blocked under Restricted Mode");

        GuardDecision plotNoMkdirRestricted = SecurityPolicy.EvaluatePlotPdfGuard(
            restrictedModeEnabled: true, createDirectories: false);
        AssertTrue(plotNoMkdirRestricted.Allowed,
            "export_pdf create_directories=false allowed under Restricted Mode");
    }

    private sealed class CountingStubHandler(Action onSend) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onSend();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"status\":\"success\",\"ok\":true}", Encoding.UTF8, "application/json"),
            });
        }
    }

    private static void TestHttpHeaderAndTargetHardening()
    {
        // 1. Header value allows HTAB (0x09), rejects other C0 control bytes and DEL (0x7F)
        string htabHeaderVal = "GET /_ping HTTP/1.1\r\nHost: 127.0.0.1:5055\r\nX-Custom: left\tright\r\n\r\n";
        AssertTrue(HttpRequestGuard.TryParseHead(htabHeaderVal, out _, out _, out var htabHeaders), "HTAB in header value allowed");
        AssertEqual("left\tright", htabHeaders["X-Custom"], "HTAB preserved inside header value");

        string htabInRequestLine = "GET /\t_ping HTTP/1.1\r\nHost: 127.0.0.1:5055\r\n\r\n";
        AssertTrue(!HttpRequestGuard.TryParseHead(htabInRequestLine, out _, out _, out _), "HTAB in request line rejected");

        string htabInHeaderName = "GET /_ping HTTP/1.1\r\nHost: 127.0.0.1:5055\r\nX-\tBad: 1\r\n\r\n";
        AssertTrue(!HttpRequestGuard.TryParseHead(htabInHeaderName, out _, out _, out _), "HTAB in header name rejected");

        foreach (char badCtrl in new[] { '\x00', '\x01', '\x07', '\x08', '\x0B', '\x0C', '\x1B', '\x1F', '\x7F' })
        {
            string badHeaderHead = $"GET /_ping HTTP/1.1\r\nHost: 127.0.0.1:5055\r\nX-Test: a{badCtrl}b\r\n\r\n";
            AssertTrue(!HttpRequestGuard.TryParseHead(badHeaderHead, out _, out _, out _), $"Control byte 0x{(int)badCtrl:X2} in header value rejected");

            string badReqLine = $"GET /_ping{badCtrl} HTTP/1.1\r\nHost: 127.0.0.1:5055\r\n\r\n";
            AssertTrue(!HttpRequestGuard.TryParseHead(badReqLine, out _, out _, out _), $"Control byte 0x{(int)badCtrl:X2} in request line rejected");
        }

        // 2. TrySplitTarget rejects percent-encoded control bytes (%00, %0d, %0a, %09, %7f) in path and query
        foreach (string badTarget in new[]
        {
            "/_ping%00",
            "/_ping%0d%0aInjected",
            "/_ping%0a",
            "/_ping%09",
            "/_ping%1f",
            "/_ping%7f",
            "/search?q=ok%00bad",
            "/search?q=line1%0d%0aline2",
            "/search?q=tab%09val",
            "/search?k%0a=v",
            "/search?q=del%7f",
            "/search?q=raw\x01ctrl",
        })
        {
            AssertTrue(!HttpRequestGuard.TrySplitTarget(badTarget, out _, out _), $"Control target '{badTarget}' rejected");
        }

        // 3. FixedTimeEquals handles equal, unequal same-length, and unequal different-length tokens
        AssertTrue(HttpRequestGuard.FixedTimeEquals("abc123", "abc123"), "Equal tokens match");
        AssertTrue(HttpRequestGuard.FixedTimeEquals(string.Empty, string.Empty), "Empty tokens match");
        AssertTrue(!HttpRequestGuard.FixedTimeEquals("abc123", "abc124"), "Same-length different tokens rejected");
        AssertTrue(!HttpRequestGuard.FixedTimeEquals("short", "much-longer-secret-token-value-123456"), "Different-length tokens rejected");
        AssertTrue(!HttpRequestGuard.FixedTimeEquals("prefix", "prefix-extra"), "Prefix token rejected");
        AssertTrue(!HttpRequestGuard.FixedTimeEquals(string.Empty, "non-empty"), "Empty vs non-empty token rejected");

        // 4. Strict loopback URL normalization in GatewayProtocol.TryNormalizeHttpUrl
        AssertTrue(GatewayProtocol.TryNormalizeHttpUrl("http://127.0.0.1:5055", out Uri? ipv4Http), "127.0.0.1 HTTP accepted");
        AssertEqual("http://127.0.0.1:5055/", ipv4Http!.AbsoluteUri, "127.0.0.1 HTTP normalized");

        AssertTrue(GatewayProtocol.TryNormalizeHttpUrl("https://127.0.0.1:5055/", out Uri? ipv4Https), "127.0.0.1 HTTPS accepted");
        AssertEqual("https://127.0.0.1:5055/", ipv4Https!.AbsoluteUri, "127.0.0.1 HTTPS normalized");

        AssertTrue(GatewayProtocol.TryNormalizeHttpUrl("https://LOCALHOST:5077", out Uri? localHttps), "localhost HTTPS accepted");
        AssertEqual("https://127.0.0.1:5077/", localHttps!.AbsoluteUri, "localhost HTTPS canonicalized to 127.0.0.1");

        foreach (string rejectedUrl in new[]
        {
            "http://[::1]:5055/",
            "https://[::1]:5055",
            "http://127.0.0.2:5055/",
            "http://user:pass@127.0.0.1:5055/",
            "http://user@localhost:5055/",
            "http://@127.0.0.1:5055/",
            "http://127.0.0.1:5055/?foo=bar",
            "http://localhost:5055/?",
            "http://127.0.0.1:5055/#fragment",
            "http://localhost:5055/#",
        })
        {
            AssertTrue(!GatewayProtocol.TryNormalizeHttpUrl(rejectedUrl, out _), $"URL '{rejectedUrl}' rejected");
        }

        AssertEqual(32, GatewayProtocol.MaxConcurrentConnections, "Default gateway concurrency cap is 32");
        AssertEqual(503, GatewayProtocol.MapErrorCodeToHttpStatus("service_unavailable"), "service_unavailable maps to 503");
    }

    private static async Task TestWireHeadAsciiAndConcurrencyCapAsync()
    {
        // 1. Non-ASCII head byte (>= 0x80) rejected before ASCII decoding (normal path)
        byte[] nonAsciiHead = Encoding.ASCII.GetBytes("GET /_ping HTTP/1.1\r\nHost: 127.0.0.1:5055\r\nX-Bad: ")
            .ConcatBytes([0x80, 0xFF])
            .ConcatBytes(Encoding.ASCII.GetBytes("\r\n\r\n"));
        using (var ms = new MemoryStream(nonAsciiHead))
        {
            var head = await HttpWireCodec.ReadHeadAsync(ms, 4096);
            AssertTrue(!head.Closed && !head.HeaderTooLarge && head.InvalidHead, "Non-ASCII head flagged as InvalidHead");
        }

        // 2. Non-ASCII head byte rejected in boundary-overflow path as well
        byte[] nonAsciiBoundary = Encoding.ASCII.GetBytes("GET /_ping HTTP/1.1\r\nHost: 127.0.0.1:5055\r\nX-B: ")
            .ConcatBytes([0xC3, 0xA9])
            .ConcatBytes(Encoding.ASCII.GetBytes("\r\n\r\nTRAILING_BODY_BYTES"));
        using (var ms = new MemoryStream(nonAsciiBoundary))
        {
            var head = await HttpWireCodec.ReadHeadAsync(ms, maxHeaderBytes: 56);
            AssertTrue(!head.HeaderTooLarge && head.InvalidHead, "Non-ASCII head at maxHeaderBytes boundary flagged as InvalidHead");
        }

        // 3. Valid ASCII head followed by UTF-8 non-ASCII JSON body succeeds cleanly
        byte[] utf8Body = Encoding.UTF8.GetBytes("{\"label\":\"café\"}");
        byte[] validAsciiHeadUtf8Body = Encoding.ASCII.GetBytes(
            $"POST /execute HTTP/1.1\r\nHost: 127.0.0.1:5055\r\nContent-Length: {utf8Body.Length}\r\n\r\n")
            .ConcatBytes(utf8Body);
        using (var ms = new MemoryStream(validAsciiHeadUtf8Body))
        {
            var head = await HttpWireCodec.ReadHeadAsync(ms, 4096);
            AssertTrue(!head.Closed && !head.HeaderTooLarge && !head.InvalidHead, "ASCII head with UTF-8 body admitted");
            var body = await HttpWireCodec.ReadBodyAsync(ms, utf8Body.Length, head.LeftoverBytes);
            AssertTrue(body.IsComplete && !body.InvalidUtf8, "UTF-8 body decoded cleanly");
            AssertEqual("{\"label\":\"café\"}", body.Body, "UTF-8 body round-tripped");
        }

        // 4. Loopback concurrency cap returns immediate 503 when saturated and recovers after slot release
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var gate = new SemaphoreSlim(2, 2);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var releaseHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int activeHandlers = 0;
        var twoActive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task acceptLoop = Task.Run(async () =>
            {
                while (!cts.Token.IsCancellationRequested)
                {
                    TcpClient accepted;
                    try
                    {
                        accepted = await listener.AcceptTcpClientAsync(cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (ObjectDisposedException)
                    {
                        return;
                    }

                    if (!gate.Wait(0))
                    {
                        _ = Task.Run(async () =>
                        {
                            using (accepted)
                            {
                                await using NetworkStream s = accepted.GetStream();
                                byte[] refusal = JsonSerializer.SerializeToUtf8Bytes(
                                    ToolEnvelope.Failure("service_unavailable", "Gateway connection limit reached."),
                                    GatewayProtocol.WireJsonOptions);
                                await HttpWireCodec.WriteResponseAsync(s, 503, refusal, cts.Token);
                                await HttpWireCodec.FinishRefusalAsync(accepted.Client, s, 65536, TimeSpan.FromSeconds(1), cts.Token);
                            }
                        });
                        continue;
                    }

                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using (accepted)
                            {
                                await using NetworkStream s = accepted.GetStream();
                                var h = await HttpWireCodec.ReadHeadAsync(s, 4096, cts.Token);
                                if (h.InvalidHead)
                                {
                                    byte[] bad = JsonSerializer.SerializeToUtf8Bytes(
                                        ToolEnvelope.Failure("bad_request", "HTTP request head contains invalid non-ASCII bytes."),
                                        GatewayProtocol.WireJsonOptions);
                                    await HttpWireCodec.WriteResponseAsync(s, 400, bad, cts.Token);
                                    await HttpWireCodec.FinishRefusalAsync(accepted.Client, s, 65536, TimeSpan.FromSeconds(1), cts.Token);
                                    return;
                                }

                                if (h.HeaderText.Contains("/hold", StringComparison.Ordinal))
                                {
                                    if (Interlocked.Increment(ref activeHandlers) == 2)
                                    {
                                        twoActive.TrySetResult();
                                    }

                                    await releaseHeld.Task.WaitAsync(cts.Token);
                                }

                                byte[] ok = JsonSerializer.SerializeToUtf8Bytes(ToolEnvelope.Success(), GatewayProtocol.WireJsonOptions);
                                await HttpWireCodec.WriteResponseAsync(s, 200, ok, cts.Token);
                            }
                        }
                        finally
                        {
                            gate.Release();
                        }
                    });
                }
            });

            static async Task<string> SendRawAsync(int targetPort, byte[] requestBytes)
            {
                using var c = new TcpClient();
                await c.ConnectAsync(IPAddress.Loopback, targetPort);
                await using NetworkStream cs = c.GetStream();
                await cs.WriteAsync(requestBytes);
                await cs.FlushAsync();
                c.Client.Shutdown(SocketShutdown.Send);
                using var reader = new StreamReader(cs, Encoding.UTF8);
                return await reader.ReadToEndAsync();
            }

            byte[] holdReq = Encoding.ASCII.GetBytes($"GET /hold HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n\r\n");
            Task<string> held1 = SendRawAsync(port, holdReq);
            Task<string> held2 = SendRawAsync(port, holdReq);
            await twoActive.Task.WaitAsync(cts.Token);

            // 3rd connection must be rejected immediately with 503 while 2 slots are held
            byte[] probeReq = Encoding.ASCII.GetBytes($"GET /_ping HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n\r\n");
            string overloadResp = await SendRawAsync(port, probeReq);
            AssertTrue(overloadResp.StartsWith("HTTP/1.1 503 Service Unavailable", StringComparison.Ordinal), "Saturated server returns HTTP 503");
            AssertTrue(overloadResp.Contains("\"code\":\"service_unavailable\"", StringComparison.Ordinal), "503 envelope carries service_unavailable code");

            // Release held slots and verify recovery
            releaseHeld.TrySetResult();
            string held1Resp = await held1;
            string held2Resp = await held2;
            AssertTrue(held1Resp.StartsWith("HTTP/1.1 200 OK", StringComparison.Ordinal), "Held request 1 completes with 200");
            AssertTrue(held2Resp.StartsWith("HTTP/1.1 200 OK", StringComparison.Ordinal), "Held request 2 completes with 200");

            string recoveredResp = await SendRawAsync(port, probeReq);
            AssertTrue(recoveredResp.StartsWith("HTTP/1.1 200 OK", StringComparison.Ordinal), "Slot release allows subsequent 200 OK");

            string badHeadResp = await SendRawAsync(port, nonAsciiHead);
            AssertTrue(badHeadResp.StartsWith("HTTP/1.1 400 Bad Request", StringComparison.Ordinal), "Non-ASCII head returns HTTP 400");
            AssertTrue(badHeadResp.Contains("\"code\":\"bad_request\"", StringComparison.Ordinal), "400 envelope carries bad_request code");

            cts.Cancel();
            listener.Stop();
            await acceptLoop;
        }
        finally
        {
            releaseHeld.TrySetResult();
            listener.Stop();
        }
    }

    private static void TestShouldKeepAlive()
    {
        string http11Default = "GET /_ping HTTP/1.1\r\nHost: 127.0.0.1:5055\r\n\r\n";
        AssertTrue(HttpRequestGuard.TryParseHead(http11Default, out _, out _, out string v11, out var h11), "Parse HTTP/1.1 head");
        AssertEqual("HTTP/1.1", v11, "Parsed HTTP/1.1 version");
        AssertTrue(HttpRequestGuard.ShouldKeepAlive(v11, h11), "HTTP/1.1 defaults to keep-alive");

        string http11Close = "GET /_ping HTTP/1.1\r\nHost: 127.0.0.1:5055\r\nConnection: keep-alive, close\r\n\r\n";
        AssertTrue(HttpRequestGuard.TryParseHead(http11Close, out _, out _, out string v11c, out var h11c), "Parse HTTP/1.1 close head");
        AssertTrue(!HttpRequestGuard.ShouldKeepAlive(v11c, h11c), "Connection: close overrides keep-alive on HTTP/1.1");

        string dupConn = "GET /_ping HTTP/1.1\r\nHost: 127.0.0.1:5055\r\nConnection: close\r\nConnection: keep-alive\r\n\r\n";
        AssertTrue(HttpRequestGuard.TryParseHead(dupConn, out _, out _, out string vDup, out var hDup), "Parse duplicate Connection lines");
        AssertTrue(!HttpRequestGuard.ShouldKeepAlive(vDup, hDup), "Duplicate Connection headers preserve close token");

        string http10Default = "GET /_ping HTTP/1.0\r\nHost: 127.0.0.1:5055\r\n\r\n";
        AssertTrue(HttpRequestGuard.TryParseHead(http10Default, out _, out _, out string v10, out var h10), "Parse HTTP/1.0 head");
        AssertEqual("HTTP/1.0", v10, "Parsed HTTP/1.0 version");
        AssertTrue(!HttpRequestGuard.ShouldKeepAlive(v10, h10), "HTTP/1.0 defaults to close");

        string http10KeepAlive = "GET /_ping HTTP/1.0\r\nHost: 127.0.0.1:5055\r\nConnection: Keep-Alive\r\n\r\n";
        AssertTrue(HttpRequestGuard.TryParseHead(http10KeepAlive, out _, out _, out string v10k, out var h10k), "Parse HTTP/1.0 keep-alive head");
        AssertTrue(HttpRequestGuard.ShouldKeepAlive(v10k, h10k), "HTTP/1.0 with Connection: keep-alive stays open");

        AssertTrue(!HttpRequestGuard.ShouldKeepAlive("HTTP/0.9", h11), "Unsupported version closes");
    }

    private sealed class CountingWriteStream : MemoryStream
    {
        public int WriteCalls { get; private set; }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, System.Threading.CancellationToken cancellationToken = default)
        {
            WriteCalls++;
            return base.WriteAsync(buffer, cancellationToken);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, System.Threading.CancellationToken cancellationToken)
        {
            WriteCalls++;
            return base.WriteAsync(buffer, offset, count, cancellationToken);
        }
    }

    private static async Task TestWriteResponseCoalescingAndKeepAliveAsync()
    {
        byte[] payload = Encoding.UTF8.GetBytes("{\"ok\":true,\"status\":\"success\"}");

        using (var defaultStream = new CountingWriteStream())
        {
            await HttpWireCodec.WriteResponseAsync(defaultStream, 200, payload);
            AssertEqual(1, defaultStream.WriteCalls, "Default WriteResponseAsync performs exactly one WriteAsync call");
            string text = Encoding.UTF8.GetString(defaultStream.ToArray());
            AssertTrue(text.Contains("\r\nConnection: close\r\n\r\n", StringComparison.Ordinal), "Default emits Connection: close");
            AssertTrue(!text.Contains("Keep-Alive:", StringComparison.Ordinal), "Default omits Keep-Alive header");
            AssertTrue(text.EndsWith("{\"ok\":true,\"status\":\"success\"}", StringComparison.Ordinal), "Payload appended cleanly");
        }

        using (var keepAliveStream = new CountingWriteStream())
        {
            await HttpWireCodec.WriteResponseAsync(keepAliveStream, 200, payload, keepAlive: true);
            AssertEqual(1, keepAliveStream.WriteCalls, "Keep-alive WriteResponseAsync performs exactly one WriteAsync call");
            string text = Encoding.UTF8.GetString(keepAliveStream.ToArray());
            AssertTrue(text.Contains("\r\nConnection: keep-alive\r\n", StringComparison.Ordinal), "Keep-alive emits Connection: keep-alive");
            AssertTrue(
                text.Contains($"\r\nKeep-Alive: timeout={HttpWireCodec.DefaultKeepAliveTimeoutSeconds}\r\n\r\n", StringComparison.Ordinal),
                "Keep-alive emits Keep-Alive: timeout=45");
            AssertTrue(text.EndsWith("{\"ok\":true,\"status\":\"success\"}", StringComparison.Ordinal), "Keep-alive payload appended cleanly");
        }
    }

    private static async Task<(string Head, string Body)> ReadHttpResponseAsync(NetworkStream stream)
    {
        var headRes = await HttpWireCodec.ReadHeadAsync(stream, 8192);
        AssertTrue(!headRes.Closed && !headRes.HeaderTooLarge, "Response head read cleanly");

        int contentLength = 0;
        foreach (string line in headRes.HeaderText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                contentLength = int.Parse(line["Content-Length:".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        var bodyRes = await HttpWireCodec.ReadBodyAsync(stream, contentLength, headRes.LeftoverBytes);
        AssertTrue(bodyRes.IsComplete && !bodyRes.InvalidUtf8, "Response body complete");
        return (headRes.HeaderText, bodyRes.Body);
    }

    private static async Task RunKeepAliveHarnessAsync(
        TcpClient serverClient,
        int port,
        string token,
        int maxRequestsPerConnection = 1000)
    {
        using (serverClient)
        {
            serverClient.NoDelay = true;
            await using NetworkStream s = serverClient.GetStream();
            int served = 0;
            while (true)
            {
                var head = await HttpWireCodec.ReadHeadAsync(s, GatewayProtocol.MaxHeaderBytes);
                if (head.Closed)
                {
                    return;
                }

                if (!HttpRequestGuard.TryParseHead(
                    head.HeaderText, out string method, out string target, out string version, out var headers))
                {
                    byte[] bad = Encoding.UTF8.GetBytes("{\"status\":\"error\",\"ok\":false}");
                    await HttpWireCodec.WriteResponseAsync(s, 400, bad, keepAlive: false);
                    await HttpWireCodec.FinishRefusalAsync(serverClient.Client, s, 65536, TimeSpan.FromSeconds(2));
                    return;
                }

                Admission admission = HttpRequestGuard.Admit(method, headers, token, port);
                if (!admission.Admitted)
                {
                    byte[] refusal = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(admission.Refusal, GatewayProtocol.WireJsonOptions);
                    await HttpWireCodec.WriteResponseAsync(s, admission.Status, refusal, keepAlive: false);
                    await HttpWireCodec.FinishRefusalAsync(serverClient.Client, s, 65536, TimeSpan.FromSeconds(2));
                    return;
                }

                bool hasPipelined = head.LeftoverBytes.Length > admission.ContentLength;
                var body = await HttpWireCodec.ReadBodyAsync(s, admission.ContentLength, head.LeftoverBytes);
                if (!body.IsComplete || body.InvalidUtf8)
                {
                    byte[] badBody = Encoding.UTF8.GetBytes("{\"status\":\"error\",\"ok\":false}");
                    await HttpWireCodec.WriteResponseAsync(s, 400, badBody, keepAlive: false);
                    await HttpWireCodec.FinishRefusalAsync(serverClient.Client, s, 65536, TimeSpan.FromSeconds(2));
                    return;
                }

                served++;
                bool keepAlive = served < maxRequestsPerConnection &&
                    !hasPipelined &&
                    HttpRequestGuard.ShouldKeepAlive(version, headers);

                byte[] resp = Encoding.UTF8.GetBytes($"{{\"status\":\"success\",\"ok\":true,\"seq\":{served},\"method\":\"{method}\",\"target\":\"{target}\"}}");
                await HttpWireCodec.WriteResponseAsync(s, 200, resp, keepAlive: keepAlive);
                if (!keepAlive)
                {
                    return;
                }
            }
        }
    }

    private static async Task TestKeepAliveLoopIntegrationAsync()
    {
        const string token = "keepalive-test-token-123456";
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            // 1. Multiple sequential GET and POST requests over one TcpClient connection
            var seqServer = Task.Run(async () =>
            {
                TcpClient sc = await listener.AcceptTcpClientAsync();
                await RunKeepAliveHarnessAsync(sc, port, token);
            });
            using (var client = new TcpClient())
            {
                await client.ConnectAsync(IPAddress.Loopback, port);
                await using NetworkStream cs = client.GetStream();

                byte[] req1 = Encoding.ASCII.GetBytes(
                    $"GET /_ping HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n{GatewayProtocol.TokenHeader}: {token}\r\n\r\n");
                await cs.WriteAsync(req1);
                await cs.FlushAsync();
                var (h1, b1) = await ReadHttpResponseAsync(cs);
                AssertTrue(h1.Contains("Connection: keep-alive", StringComparison.OrdinalIgnoreCase), "First GET keeps alive");
                AssertTrue(b1.Contains("\"seq\":1", StringComparison.Ordinal), "First GET seq=1");

                byte[] postBody = Encoding.UTF8.GetBytes("{\"command\":\"_.REGEN\\n\"}");
                byte[] req2 = Encoding.ASCII.GetBytes(
                    $"POST /execute HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n{GatewayProtocol.TokenHeader}: {token}\r\nContent-Type: application/json\r\nContent-Length: {postBody.Length}\r\n\r\n")
                    .ConcatBytes(postBody);
                await cs.WriteAsync(req2);
                await cs.FlushAsync();
                var (h2, b2) = await ReadHttpResponseAsync(cs);
                AssertTrue(h2.Contains("Connection: keep-alive", StringComparison.OrdinalIgnoreCase), "Second POST keeps alive");
                AssertTrue(b2.Contains("\"seq\":2", StringComparison.Ordinal), "Second POST seq=2");

                byte[] req3 = Encoding.ASCII.GetBytes(
                    $"GET /_tools HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n{GatewayProtocol.TokenHeader}: {token}\r\nConnection: close\r\n\r\n");
                await cs.WriteAsync(req3);
                await cs.FlushAsync();
                var (h3, b3) = await ReadHttpResponseAsync(cs);
                AssertTrue(h3.Contains("Connection: close", StringComparison.OrdinalIgnoreCase), "Connection: close honored");
                AssertTrue(b3.Contains("\"seq\":3", StringComparison.Ordinal), "Third GET seq=3");

                byte[] eofBuf = new byte[1];
                AssertEqual(0, await cs.ReadAsync(eofBuf), "Socket closed by server after Connection: close");
            }
            await seqServer;

            // 2. HTTP/1.0 without Connection: keep-alive closes after one response
            var http10Server = Task.Run(async () =>
            {
                TcpClient sc = await listener.AcceptTcpClientAsync();
                await RunKeepAliveHarnessAsync(sc, port, token);
            });
            using (var client = new TcpClient())
            {
                await client.ConnectAsync(IPAddress.Loopback, port);
                await using NetworkStream cs = client.GetStream();

                byte[] req = Encoding.ASCII.GetBytes(
                    $"GET /_ping HTTP/1.0\r\nHost: 127.0.0.1:{port}\r\n{GatewayProtocol.TokenHeader}: {token}\r\n\r\n");
                await cs.WriteAsync(req);
                await cs.FlushAsync();
                var (h, _) = await ReadHttpResponseAsync(cs);
                AssertTrue(h.Contains("Connection: close", StringComparison.OrdinalIgnoreCase), "HTTP/1.0 closes by default");
                byte[] eofBuf = new byte[1];
                AssertEqual(0, await cs.ReadAsync(eofBuf), "Socket closed after HTTP/1.0 response");
            }
            await http10Server;

            // 3. 4xx refusal closes and drains unread request bytes
            var refusalServer = Task.Run(async () =>
            {
                TcpClient sc = await listener.AcceptTcpClientAsync();
                await RunKeepAliveHarnessAsync(sc, port, token);
            });
            using (var client = new TcpClient())
            {
                await client.ConnectAsync(IPAddress.Loopback, port);
                await using NetworkStream cs = client.GetStream();

                byte[] req = Encoding.ASCII.GetBytes(
                    $"POST /execute HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n{GatewayProtocol.TokenHeader}: wrong\r\nContent-Type: application/json\r\nContent-Length: 16\r\n\r\n{{\"cmd\":\"ignored\"}}");
                await cs.WriteAsync(req);
                await cs.FlushAsync();
                client.Client.Shutdown(SocketShutdown.Send);
                var (h, _) = await ReadHttpResponseAsync(cs);
                AssertTrue(h.StartsWith("HTTP/1.1 403 Forbidden", StringComparison.Ordinal), "Unauthorized refused with 403");
                AssertTrue(h.Contains("Connection: close", StringComparison.OrdinalIgnoreCase), "403 refusal emits Connection: close");
                byte[] eofBuf = new byte[1];
                AssertEqual(0, await cs.ReadAsync(eofBuf), "Socket closed after 403 refusal");
            }
            await refusalServer;

            // 4. Per-connection request cap closes cleanly with Connection: close on final response
            var capServer = Task.Run(async () =>
            {
                TcpClient sc = await listener.AcceptTcpClientAsync();
                await RunKeepAliveHarnessAsync(sc, port, token, maxRequestsPerConnection: 2);
            });
            using (var client = new TcpClient())
            {
                await client.ConnectAsync(IPAddress.Loopback, port);
                await using NetworkStream cs = client.GetStream();
                byte[] req = Encoding.ASCII.GetBytes(
                    $"GET /_ping HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n{GatewayProtocol.TokenHeader}: {token}\r\n\r\n");

                await cs.WriteAsync(req);
                await cs.FlushAsync();
                var (h1, _) = await ReadHttpResponseAsync(cs);
                AssertTrue(h1.Contains("Connection: keep-alive", StringComparison.OrdinalIgnoreCase), "Request 1 of 2 keeps alive");

                await cs.WriteAsync(req);
                await cs.FlushAsync();
                var (h2, _) = await ReadHttpResponseAsync(cs);
                AssertTrue(h2.Contains("Connection: close", StringComparison.OrdinalIgnoreCase), "Request 2 of 2 closes on cap");
                byte[] eofBuf = new byte[1];
                AssertEqual(0, await cs.ReadAsync(eofBuf), "Socket closed after hitting request cap");
            }
            await capServer;

            // 5. Unconsumed pipelined bytes beyond Content-Length send Connection: close and close the socket
            var pipelineServer = Task.Run(async () =>
            {
                TcpClient sc = await listener.AcceptTcpClientAsync();
                await RunKeepAliveHarnessAsync(sc, port, token);
            });
            using (var client = new TcpClient())
            {
                await client.ConnectAsync(IPAddress.Loopback, port);
                await using NetworkStream cs = client.GetStream();
                byte[] pipelined = Encoding.ASCII.GetBytes(
                    $"GET /_ping HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n{GatewayProtocol.TokenHeader}: {token}\r\n\r\n" +
                    $"GET /_tools HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n{GatewayProtocol.TokenHeader}: {token}\r\n\r\n");
                await cs.WriteAsync(pipelined);
                await cs.FlushAsync();

                var (hPipe, _) = await ReadHttpResponseAsync(cs);
                AssertTrue(hPipe.Contains("Connection: close", StringComparison.OrdinalIgnoreCase), "Pipelined extra bytes force Connection: close");
                byte[] eofBuf = new byte[1];
                AssertEqual(0, await cs.ReadAsync(eofBuf), "Socket closed after pipelined request");
            }
            await pipelineServer;

            // 6. .NET SocketsHttpHandler reuses a single TCP connection across sequential requests
            int acceptedCount = 0;
            using var poolCts = new System.Threading.CancellationTokenSource();
            var poolServer = Task.Run(async () =>
            {
                while (!poolCts.IsCancellationRequested)
                {
                    TcpClient sc;
                    try
                    {
                        sc = await listener.AcceptTcpClientAsync(poolCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    System.Threading.Interlocked.Increment(ref acceptedCount);
                    _ = RunKeepAliveHarnessAsync(sc, port, token);
                }
            });

            using (var handler = new System.Net.Http.SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            })
            using (var http = new System.Net.Http.HttpClient(handler))
            {
                for (int i = 0; i < 5; i++)
                {
                    using var req = new System.Net.Http.HttpRequestMessage(
                        System.Net.Http.HttpMethod.Get,
                        $"http://127.0.0.1:{port}/_ping");
                    req.Headers.TryAddWithoutValidation(GatewayProtocol.TokenHeader, token);
                    using var resp = await http.SendAsync(req);
                    AssertEqual(HttpStatusCode.OK, resp.StatusCode, $"Pooled GET #{i + 1} succeeds");
                    _ = await resp.Content.ReadAsStringAsync();
                }
            }

            poolCts.Cancel();
            await poolServer;
            AssertEqual(1, acceptedCount, "SocketsHttpHandler reused a single TCP connection across 5 sequential requests");
        }
        finally
        {
            listener.Stop();
        }
    }

    private static byte[] ConcatBytes(this byte[] first, byte[] second)
    {
        byte[] result = new byte[first.Length + second.Length];
        Buffer.BlockCopy(first, 0, result, 0, first.Length);
        Buffer.BlockCopy(second, 0, result, first.Length, second.Length);
        return result;
    }
}
