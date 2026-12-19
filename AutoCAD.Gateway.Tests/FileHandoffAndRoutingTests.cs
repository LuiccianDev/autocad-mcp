using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AutoCAD.Gateway.Contracts;
using AutoCAD.McpServer.Services;
using AutoCAD.McpServer.Tools;
using static AutoCAD.Gateway.Tests.TestAssert;

namespace AutoCAD.Gateway.Tests;

internal static class FileHandoffAndRoutingTests
{
    public static async Task RunAllAsync(Action<string, Action> run, Func<string, Func<Task>, Task> runAsync)
    {
        run("CoordinateFileParser streams .csv, .xyz, and .json and enforces bounds and finite checks", TestCoordinateFileParserFormats);
        run("SecurityPolicy and CoordinateFileParser reject UNC, traversal, ADS, reserved names, POSIX/WSL paths, and symlinks", TestPathAndReparsePointSecurity);
        run("GatewayProtocol.TryDeserializeJsonObject deserializes typed DTOs in a single pass and rejects invalid bodies", TestSinglePassJsonDeserialization);
        run("GatewayProtocol.StampDurationAndNormalizeJson uses zero-DOM fast path on standard envelopes and falls back on non-standard JSON", TestFastPathDurationStamping);
        run("ContextResponseFormatter handles unpaginated inline, bounded pagination, explicit spill, auto-spill, and reparse-point checks", TestContextPaginationAndSpill);
        await runAsync("McpServer Civil3D, Drawing, and Context tools support file_path handoff and context pagination/spill", TestDotNetMcpPassByReferenceAndContextToolsAsync);
    }

    private static void TestCoordinateFileParserFormats()
    {
        // 1. CSV 2D with header, comments, and polyline bulge
        const string csv2d = "# survey polyline\nx,y,bulge\n0,0,0\n10.5,20.25,0.5\n30,0\n";
        using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(csv2d)))
        {
            var pts = CoordinateFileParser.Parse2DStream(ms, ".csv", minPoints: 2, allowBulge: true);
            AssertEqual(3, pts.Count, "CSV 2D parsed 3 vertices");
            AssertEqual(10.5, pts[1].X, "CSV X parsed");
            AssertEqual(20.25, pts[1].Y, "CSV Y parsed");
            AssertEqual(0.5, pts[1].Bulge, "CSV bulge parsed");
            AssertEqual(0.0, pts[2].Bulge, "CSV default bulge is 0");
        }

        // 2. XYZ 3D whitespace-delimited with header
        const string xyz3d = "Easting Northing Elevation\n100.0 200.0 15.25\n110.0 200.0 16.0\n105.0 210.0 17.5\n";
        using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(xyz3d)))
        {
            var pts = CoordinateFileParser.Parse3DStream(ms, ".xyz", minPoints: 3);
            AssertEqual(3, pts.Count, "XYZ 3D parsed 3 points");
            AssertEqual(15.25, pts[0].Z, "XYZ Z parsed");
            AssertEqual(17.5, pts[2].Z, "XYZ third Z parsed");
        }

        // 3. JSON 3D array of objects
        const string json3dObj = """[{"x":0,"y":0,"z":10},{"x":10,"y":0,"z":11},{"x":5,"y":10,"z":12.5}]""";
        using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json3dObj)))
        {
            var pts = CoordinateFileParser.Parse3DStream(ms, ".json", minPoints: 3);
            AssertEqual(3, pts.Count, "JSON object array parsed 3 points");
            AssertEqual(12.5, pts[2].Z, "JSON object Z parsed");
        }

        // 4. JSON 2D wrapper with array-of-arrays and bulge
        const string json2dArr = """{"points":[[0,0],[10,5,0.25],[20,0]]}""";
        using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(json2dArr)))
        {
            var pts = CoordinateFileParser.Parse2DStream(ms, ".json", minPoints: 2, allowBulge: true);
            AssertEqual(3, pts.Count, "JSON wrapper array parsed 3 vertices");
            AssertEqual(0.25, pts[1].Bulge, "JSON array bulge parsed");
        }

        // 5. Reject non-finite coordinate
        const string nanCsv = "0,0\nNaN,10\n";
        AssertThrowsCode(() =>
        {
            using var ms = new MemoryStream(Encoding.UTF8.GetBytes(nanCsv));
            CoordinateFileParser.Parse2DStream(ms, ".csv");
        }, "bad_argument", "NaN coordinate rejected");

        // 6. Enforce vertex cap while streaming
        const string tooMany = "0,0\n1,1\n2,2\n3,3\n";
        AssertThrowsCode(() =>
        {
            using var ms = new MemoryStream(Encoding.UTF8.GetBytes(tooMany));
            CoordinateFileParser.Parse2DStream(ms, ".csv", minPoints: 2, maxVertices: 3);
        }, "bad_argument", "Vertex cap enforced early");

        // 7. Enforce byte cap while streaming
        AssertThrowsCode(() =>
        {
            using var ms = new MemoryStream(Encoding.UTF8.GetBytes(tooMany));
            CoordinateFileParser.Parse2DStream(ms, ".csv", minPoints: 2, maxFileBytes: 8);
        }, "bad_argument", "File size byte cap enforced while streaming");

        // 8. Enforce minimum point count
        AssertThrowsCode(() =>
        {
            using var ms = new MemoryStream(Encoding.UTF8.GetBytes("0,0,1\n1,1,2\n"));
            CoordinateFileParser.Parse3DStream(ms, ".csv", minPoints: 3);
        }, "bad_argument", "Surface requires at least 3 points");
    }

    private static void TestPathAndReparsePointSecurity()
    {
        AssertTrue(
            SecurityPolicy.ValidateLocalFilePath(@"C:\survey\points.csv", out string normCsv, out _, SecurityPolicy.CoordinateFileExtensions),
            "Valid Windows .csv accepted");
        AssertTrue(normCsv.EndsWith("points.csv", StringComparison.OrdinalIgnoreCase), "Normalized path preserves filename");

        AssertTrue(
            SecurityPolicy.ValidateLocalFilePath(@"D:\terrain\surface.xyz", out _, out _, SecurityPolicy.CoordinateFileExtensions),
            "Valid Windows .xyz accepted");
        AssertTrue(
            SecurityPolicy.ValidateLocalFilePath(@"E:/cad/pline.json", out _, out _, SecurityPolicy.CoordinateFileExtensions),
            "Valid Windows .json accepted");

        // Reject POSIX and WSL paths with explicit hints
        AssertTrue(
            !SecurityPolicy.ValidateLocalFilePath("/tmp/pts.csv", out _, out string? posixErr, SecurityPolicy.CoordinateFileExtensions),
            "POSIX /tmp path rejected");
        AssertTrue(
            posixErr is not null && posixErr.Contains("Windows drive path", StringComparison.OrdinalIgnoreCase),
            "POSIX rejection explains Windows drive path requirement");

        AssertTrue(
            !SecurityPolicy.ValidateLocalFilePath("/mnt/c/survey/pts.csv", out _, out string? wslErr, SecurityPolicy.CoordinateFileExtensions),
            "WSL /mnt/c path rejected");
        AssertTrue(
            wslErr is not null && wslErr.Contains(@"C:\survey\pts.csv", StringComparison.OrdinalIgnoreCase),
            "WSL rejection suggests Windows drive equivalent");

        // Reject UNC, traversal, ADS, reserved names, disallowed extensions
        AssertThrowsCode(() => CoordinateFileParser.Parse2DFile(@"\\server\share\pts.csv"), "invalid_path", "UNC rejected");
        AssertThrowsCode(() => CoordinateFileParser.Parse2DFile(@"C:\survey\..\pts.csv"), "invalid_path", "Traversal rejected");
        AssertThrowsCode(() => CoordinateFileParser.Parse2DFile(@"C:\survey\pts.csv:ads"), "invalid_path", "ADS rejected");
        AssertThrowsCode(() => CoordinateFileParser.Parse2DFile(@"C:\survey\CON.csv"), "invalid_path", "Reserved device name rejected");
        AssertThrowsCode(() => CoordinateFileParser.Parse2DFile(@"C:\survey\pts.txt"), "invalid_path", "Disallowed extension rejected");
        AssertThrowsCode(() => CoordinateFileParser.Parse3DFile("/tmp/pts.csv"), "invalid_path", "POSIX path rejected by parser");

        // Verify EnsureNoReparsePoints rejects real symbolic links
        string tempRoot = Path.Combine(Path.GetTempPath(), $"autocad_reparse_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            string realFile = Path.Combine(tempRoot, "real.csv");
            File.WriteAllText(realFile, "0,0\n1,1\n");
            AssertTrue(SecurityPolicy.EnsureNoReparsePoints(realFile, out _), "Normal file passes reparse-point check");

            string linkFile = Path.Combine(tempRoot, "link.csv");
            bool symlinkCreated = false;
            try
            {
                File.CreateSymbolicLink(linkFile, realFile);
                symlinkCreated = true;
            }
            catch (UnauthorizedAccessException)
            {
                // On Windows without Developer Mode / elevated privilege, symlink creation may fail.
            }
            catch (IOException)
            {
            }

            if (symlinkCreated)
            {
                AssertTrue(!SecurityPolicy.EnsureNoReparsePoints(linkFile, out string? symErr), "File symlink rejected by EnsureNoReparsePoints");
                AssertTrue(symErr is not null && symErr.Contains("Symbolic links", StringComparison.OrdinalIgnoreCase), "Symlink error message is descriptive");
            }
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private sealed class SampleCivilRequest
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("nombre")]
        public string? LegacyNombre { set => Name ??= value; }

        [JsonPropertyName("file_path")]
        public string? FilePath { get; set; }
    }

    private static void TestSinglePassJsonDeserialization()
    {
        const string validJson = """{"name":"HWY-1","file_path":"C:\\survey\\axis.csv"}""";
        AssertTrue(
            GatewayProtocol.TryDeserializeJsonObject<SampleCivilRequest>(validJson, out var req, out _, out _),
            "Valid JSON object deserializes in a single pass");
        AssertEqual("HWY-1", req!.Name, "Name deserialized");
        AssertEqual(@"C:\survey\axis.csv", req.FilePath, "file_path deserialized");

        const string legacyJson = """{"nombre":"EJE-1"}""";
        AssertTrue(
            GatewayProtocol.TryDeserializeJsonObject<SampleCivilRequest>(legacyJson, out var legacyReq, out _, out _),
            "Legacy Spanish alias deserializes in a single pass");
        AssertEqual("EJE-1", legacyReq!.Name, "Legacy nombre mapped to Name");

        AssertTrue(
            !GatewayProtocol.TryDeserializeJsonObject<SampleCivilRequest>("", out _, out string? emptyCode, out _),
            "Empty body rejected");
        AssertEqual("bad_request", emptyCode, "Empty body yields bad_request");

        AssertTrue(
            !GatewayProtocol.TryDeserializeJsonObject<SampleCivilRequest>("[1,2,3]", out _, out string? arrCode, out _),
            "JSON array body rejected");
        AssertEqual("bad_request", arrCode, "Array body yields bad_request");

        AssertTrue(
            !GatewayProtocol.TryDeserializeJsonObject<SampleCivilRequest>("""{"name":123}""", out _, out string? badTypeCode, out _),
            "Invalid field type rejected");
        AssertEqual("bad_json", badTypeCode, "Invalid field type yields bad_json");
    }

    private static void TestFastPathDurationStamping()
    {
        const string standardOk = """{"status":"success","ok":true,"data":[1,2,3]}""";
        string stamped = GatewayProtocol.StampDurationAndNormalizeJson(standardOk, 12.346, out bool fastPath1);
        AssertTrue(fastPath1, "Standard Gateway success response uses zero-DOM fast path");
        using (var doc = JsonDocument.Parse(stamped))
        {
            AssertTrue(doc.RootElement.GetProperty("ok").GetBoolean(), "ok preserved");
            AssertEqual(12.35, doc.RootElement.GetProperty("duration_ms").GetDouble(), "duration_ms stamped and rounded");
        }

        const string alreadyStamped = """{"status":"success","ok":true,"duration_ms":4.5}""";
        string unchanged = GatewayProtocol.StampDurationAndNormalizeJson(alreadyStamped, 99.9, out bool fastPath2);
        AssertTrue(fastPath2, "Already-stamped standard response uses fast path");
        AssertEqual(alreadyStamped, unchanged, "Existing duration_ms preserved untouched");

        const string standardErr = """{"status":"error","ok":false,"message":"boom"}""";
        string stampedErr = GatewayProtocol.StampDurationAndNormalizeJson(standardErr, 1.2, out bool fastPath3);
        AssertTrue(fastPath3, "Standard error envelope uses fast path");
        AssertTrue(stampedErr.EndsWith(",\"duration_ms\":1.2}", StringComparison.Ordinal), "Error envelope stamped via fast path");

        // Non-standard payload (missing "ok") falls back to JsonDocument.Parse
        const string legacyNoOk = """{"status":"success","count":5}""";
        string normalized = GatewayProtocol.StampDurationAndNormalizeJson(legacyNoOk, 3.5, out bool fastPath4);
        AssertTrue(!fastPath4, "Legacy payload without ok falls back to parser");
        using (var doc = JsonDocument.Parse(normalized))
        {
            AssertTrue(doc.RootElement.GetProperty("ok").GetBoolean(), "Fallback adds ok=true");
            AssertEqual(3.5, doc.RootElement.GetProperty("duration_ms").GetDouble(), "Fallback adds duration_ms");
        }
    }

    private static void TestContextPaginationAndSpill()
    {
        var items = new[]
        {
            new { name = "L0" },
            new { name = "L1" },
            new { name = "L2" },
            new { name = "L3" },
            new { name = "L4" },
        };

        // 1. Unpaginated backward-compatible inline response
        string inlineAll = ContextResponseFormatter.FormatListResponse(items, "layers");
        using (var doc = JsonDocument.Parse(inlineAll))
        {
            AssertTrue(doc.RootElement.GetProperty("ok").GetBoolean(), "Unpaginated inline ok=true");
            AssertEqual(5, doc.RootElement.GetProperty("data").GetArrayLength(), "All 5 items returned inline");
            AssertTrue(!doc.RootElement.TryGetProperty("spilled", out _), "Unspilled response omits spilled");
        }

        // 2. Paginated middle page
        string page1 = ContextResponseFormatter.FormatListResponse(items, "layers", limit: 2, offset: 1);
        using (var doc = JsonDocument.Parse(page1))
        {
            AssertEqual(2, doc.RootElement.GetProperty("data").GetArrayLength(), "Page returns 2 items");
            AssertEqual("L1", doc.RootElement.GetProperty("data")[0].GetProperty("name").GetString(), "Offset=1 starts at L1");
            AssertEqual(5, doc.RootElement.GetProperty("total_count").GetInt32(), "total_count=5");
            AssertEqual(1, doc.RootElement.GetProperty("offset").GetInt32(), "offset=1");
            AssertEqual(2, doc.RootElement.GetProperty("limit").GetInt32(), "limit=2");
            AssertTrue(doc.RootElement.GetProperty("has_more").GetBoolean(), "has_more=true");
        }

        // 3. Paginated final page
        string pageLast = ContextResponseFormatter.FormatListResponse(items, "layers", limit: 2, offset: 4);
        using (var doc = JsonDocument.Parse(pageLast))
        {
            AssertEqual(1, doc.RootElement.GetProperty("data").GetArrayLength(), "Final page returns 1 item");
            AssertTrue(!doc.RootElement.GetProperty("has_more").GetBoolean(), "has_more=false on final page");
        }

        // 4. Explicit spill_to_file=true and automatic spill above MaxContextInlineBytes
        string spillDir = Path.Combine(Path.GetTempPath(), $"autocad_context_spill_{Guid.NewGuid():N}");
        try
        {
            string explicitSpill = ContextResponseFormatter.FormatListResponse(
                items,
                "texts",
                spillToFile: true,
                outputDirectory: spillDir);
            using (var doc = JsonDocument.Parse(explicitSpill))
            {
                AssertTrue(doc.RootElement.GetProperty("spilled").GetBoolean(), "Explicit spill sets spilled=true");
                AssertEqual(5, doc.RootElement.GetProperty("total_count").GetInt32(), "Spill reports total_count");
                string filePath = doc.RootElement.GetProperty("file_path").GetString()!;
                AssertTrue(File.Exists(filePath), "Spilled JSON file exists on disk");
                using var fileDoc = JsonDocument.Parse(File.ReadAllText(filePath));
                AssertEqual(5, fileDoc.RootElement.GetArrayLength(), "Spilled JSON file contains all 5 items");
            }

            string autoSpill = ContextResponseFormatter.FormatListResponse(
                items,
                "layers",
                spillToFile: false,
                maxInlineBytes: 32,
                outputDirectory: spillDir);
            using (var doc = JsonDocument.Parse(autoSpill))
            {
                AssertTrue(doc.RootElement.GetProperty("spilled").GetBoolean(), "Oversized inline payload auto-spills");
                string filePath = doc.RootElement.GetProperty("file_path").GetString()!;
                AssertTrue(File.Exists(filePath), "Auto-spilled JSON file exists on disk");
            }
        }
        finally
        {
            try { Directory.Delete(spillDir, recursive: true); } catch { }
        }
    }

    private sealed class RecordingGatewayClient : IAutoCADGatewayClient
    {
        public List<(string Method, string Route, string Body)> Calls { get; } = new();

        public Task<string> GetContextAsync(string endpoint, CancellationToken ct = default)
        {
            Calls.Add(("GET", endpoint, string.Empty));
            return Task.FromResult("""{"status":"success","ok":true}""");
        }

        public Task<string> PostJsonAsync(string endpoint, string jsonBody, int? timeoutMs = null, CancellationToken ct = default)
        {
            Calls.Add(("POST", endpoint, jsonBody));
            return Task.FromResult("""{"status":"success","ok":true}""");
        }

        public Task<string> ExecuteCommandAsync(string command, CancellationToken ct = default) =>
            PostJsonAsync("execute", command, ct: ct);

        public Task<string> PingGatewayAsync(CancellationToken ct = default) =>
            GetContextAsync("_ping", ct);
    }

    private static async Task TestDotNetMcpPassByReferenceAndContextToolsAsync()
    {
        var mock = new RecordingGatewayClient();
        var civil = new Civil3DTools(mock);
        var drawing = new DrawingTools(mock);
        var context = new ContextTools(mock);

        // File-based alignment creation
        await civil.CreateCivil3DAlignment("EJE-1", filePath: @"C:\survey\axis.csv", radius: 25.0, layer: "ROAD");
        AssertEqual("civil/alignment/create", mock.Calls[^1].Route, "Alignment file_path posts to civil/alignment/create");
        AssertTrue(mock.Calls[^1].Body.Contains("\"file_path\":\"C:\\\\survey\\\\axis.csv\"", StringComparison.Ordinal), "Alignment body sends normalized file_path");

        // Reject both points and filePath
        string bothErr = await civil.CreateCivil3DAlignment("EJE-1", points: "0,0;10,0", filePath: @"C:\survey\axis.csv");
        AssertTrue(bothErr.Contains("\"ok\":false", StringComparison.Ordinal), "Alignment rejects both points and filePath");

        // File-based surface creation
        await civil.CreateCivil3DSurface("EG", filePath: @"C:\survey\terrain.xyz");
        AssertEqual("civil/surface/create", mock.Calls[^1].Route, "Surface file_path posts to civil/surface/create");
        AssertTrue(mock.Calls[^1].Body.Contains("\"file_path\":\"C:\\\\survey\\\\terrain.xyz\"", StringComparison.Ordinal), "Surface body sends file_path");

        // Reject POSIX path on surface
        string posixSurfaceErr = await civil.CreateCivil3DSurface("EG", filePath: "/tmp/terrain.xyz");
        AssertTrue(posixSurfaceErr.Contains("\"code\":\"invalid_path\"", StringComparison.Ordinal), "Surface rejects POSIX path with invalid_path");

        // File-based polyline creation
        await drawing.DrawPolyline(closed: true, layer: "CONTOURS", filePath: @"C:\survey\contour.json");
        AssertEqual("entities/create", mock.Calls[^1].Route, "Polyline file_path posts to entities/create");
        AssertTrue(mock.Calls[^1].Body.Contains("\"file_path\":\"C:\\\\survey\\\\contour.json\"", StringComparison.Ordinal), "Polyline body sends file_path");

        // Context default, paginated, and spill routes
        await context.GetLayers();
        AssertEqual("context/layers", mock.Calls[^1].Route, "GetLayers default omits query string");

        await context.GetLayers(limit: 50, offset: 100);
        AssertEqual("context/layers?limit=50&offset=100", mock.Calls[^1].Route, "GetLayers forwards limit and offset");

        await context.GetTexts(spillToFile: true);
        AssertEqual("context/texts?spill_to_file=true", mock.Calls[^1].Route, "GetTexts forwards spill_to_file=true");

        string badLimit = await context.GetTexts(limit: 0);
        AssertTrue(badLimit.Contains("\"ok\":false", StringComparison.Ordinal), "GetTexts rejects limit=0");
    }

    private static void AssertThrowsCode(Action action, string expectedCode, string message)
    {
        try
        {
            action();
        }
        catch (CoordinateFileException ex)
        {
            AssertEqual(expectedCode, ex.Code, message);
            return;
        }

        throw new InvalidOperationException($"{message}: expected CoordinateFileException({expectedCode}), but no exception was thrown.");
    }
}
