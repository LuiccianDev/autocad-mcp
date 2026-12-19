using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using AutoCAD.Gateway.Contracts;
using static AutoCAD.Gateway.Tests.TestAssert;

namespace AutoCAD.Gateway.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    private static async Task<int> Main()
    {
        Run("HttpRequestGuard.Authorize allows valid loopback GET and POST", TestAuthorizeValid);
        Run("HttpRequestGuard.Authorize rejects bad/empty tokens, DNS rebinding hosts, Origin/Referer, and non-JSON POST", TestAuthorizeRejections);
        Run("HttpRequestGuard.Admit checks auth before body limits, maps 405/415 codes, and enforces framing rules", TestAdmitFraming);
        Run("HttpRequestGuard.TryParseHead rejects bare LF, pre-colon whitespace, duplicate critical headers, and invalid HTTP versions", TestParseHeadHardening);
        Run("HttpRequestGuard.ShouldKeepAlive evaluates HTTP/1.1, HTTP/1.0, and Connection header tokens per RFC 9112", TestShouldKeepAlive);
        Run("HttpRequestGuard.TrySplitTarget separates path, decodes query parameters, and rejects bad % escapes", TestSplitTarget);
        Run("GatewayProtocol resolves ports and normalizes HTTP URLs safely", TestGatewayProtocolHelpers);
        Run("QueryCursor validates signature, document, fingerprint, bounds, TTL, and revision", TestQueryCursor);
        Run("InstanceDiscovery publishes atomically, prunes dead PIDs, and matches port", TestInstanceDiscovery);
        Run("CommandLineState classifies idle, active prompt, dialog bit, and timeout", TestCommandLineState);
        Run("LispSyntax and GatewayProtocol validate delimiters, NUL bytes, timeouts, and error status mapping", TestLispSyntaxAndProtocol);
        Run("SecurityPolicy validates blocked sysvars, handles, bounding boxes, and local file paths", TestSecurityPolicy);
        Run("GatewayToolCatalog exposes unique endpoints, valid undo kinds, and agent guide", TestGatewayToolCatalog);
        Run("Security audit regressions: Fetch Metadata, loopback URLs, device names, sysvar prefixes, oversized discovery files", TestSecurityAuditRegressions);
        await RunAsync("HttpWireCodec reads buffered heads, catches truncated/invalid UTF-8, detects 431, and drains refusals", TestHttpWireCodecAsync);
        await RunAsync("HttpWireCodec.WriteResponseAsync emits keep-alive/close headers and coalesces into one WriteAsync call", TestWriteResponseCoalescingAndKeepAliveAsync);
        await RunAsync("Loopback keep-alive integration reuses one TCP socket, closes on Connection: close / HTTP/1.0 / 4xx refusal / pipelining / cap", TestKeepAliveLoopIntegrationAsync);
        await ToolModeTests.RunAllAsync(Run, RunAsync);
        await OutputProtocolTests.RunAllAsync(Run, RunAsync);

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
            AssertEqual(300, newest!.Pid, "Newest PID");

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

        AssertEqual(GatewayProtocol.MinLispTimeoutMs, GatewayProtocol.ClampLispTimeoutMs(10), "Timeout floor clamped");
        AssertEqual(GatewayProtocol.MaxLispTimeoutMs, GatewayProtocol.ClampLispTimeoutMs(9_999_999_999L), "Large long timeout clamped");
        AssertEqual(422, GatewayProtocol.MapErrorCodeToHttpStatus("lisp_error"), "lisp_error maps to 422");
        AssertEqual(400, GatewayProtocol.MapErrorCodeToHttpStatus("bad_query"), "bad_query maps to 400");
        AssertEqual(409, GatewayProtocol.MapErrorCodeToHttpStatus("layer_in_use"), "layer_in_use maps to 409");
        AssertEqual(409, GatewayProtocol.MapErrorCodeToHttpStatus("unsaved_changes"), "unsaved_changes maps to 409");
        AssertEqual(409, GatewayProtocol.MapErrorCodeToHttpStatus("ambiguous_document"), "ambiguous_document maps to 409");
        AssertEqual(409, GatewayProtocol.MapErrorCodeToHttpStatus("already_exists"), "already_exists maps to 409");
        AssertEqual(503, GatewayProtocol.MapErrorCodeToHttpStatus("gateway_stopped"), "gateway_stopped maps to 503");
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

        AssertTrue(SecurityPolicy.ValidateLocalFilePath(@"C:\drawings\plan.dwg", out _, out _, ".dwg"), "Valid local .dwg accepted");
        AssertTrue(SecurityPolicy.IsValidSymbolName("ARCH-WALLS"), "Valid layer name accepted");
        AssertTrue(!SecurityPolicy.IsValidSymbolName("BAD\nLAYER"), "Control char in symbol name rejected");
        AssertTrue(!SecurityPolicy.ValidateLocalFilePath(@"C:\drawings\..\secret.dwg", out _, out _, ".dwg"), "Parent traversal rejected");
        AssertTrue(!SecurityPolicy.ValidateLocalFilePath(@"\\server\share\plan.dwg", out _, out _, ".dwg"), "UNC share rejected");
        AssertTrue(!SecurityPolicy.ValidateLocalFilePath(@"C:\drawings\plan.dwg:stream", out _, out _, ".dwg"), "Alternate data stream rejected");
        AssertTrue(!SecurityPolicy.ValidateLocalFilePath(@"C:\drawings\script.exe", out _, out _, ".dwg"), "Disallowed extension rejected");
        AssertTrue(!SecurityPolicy.ValidateLocalFilePath("relative\\plan.dwg", out _, out _, ".dwg"), "Relative path rejected");

        AssertEqual(200, SecurityPolicy.MaxTableRows, "Table row cap enforced at 200");
        AssertEqual(50, SecurityPolicy.MaxTableCols, "Table column cap enforced at 50");
        AssertEqual(500, SecurityPolicy.MaxProfileSamples, "Profile sample cap enforced at 500");
        AssertEqual(200, SecurityPolicy.MaxCrossSectionSamples, "Cross-section sample cap enforced at 200");
        AssertEqual(8 * 1024 * 1024, SecurityPolicy.MaxScreenshotInlineBytes, "Inline screenshot cap enforced at 8 MiB");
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
        AssertTrue(GatewayProtocol.TryNormalizeHttpUrl("http://127.0.0.1:5055", out _), "127.0.0.1 loopback accepted");
        AssertTrue(GatewayProtocol.TryNormalizeHttpUrl("http://localhost:5077", out _), "localhost loopback accepted");

        AssertTrue(!SecurityPolicy.ValidateLocalFilePath(@"C:\out\CON.pdf", out _, out _, ".pdf"), "Reserved CON device rejected");
        AssertTrue(!SecurityPolicy.ValidateLocalFilePath(@"C:\out\nul", out _, out _), "Reserved NUL device rejected");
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
