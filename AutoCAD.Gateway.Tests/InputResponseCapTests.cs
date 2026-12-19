using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AutoCAD.Gateway.Contracts;
using AutoCAD.McpServer.Server;
using AutoCAD.McpServer.Services;
using AutoCAD.McpServer.Tools;
using static AutoCAD.Gateway.Tests.TestAssert;

namespace AutoCAD.Gateway.Tests;

internal static class InputResponseCapTests
{
    public static async Task RunAllAsync(Action<string, Action> run, Func<string, Func<Task>, Task> runAsync)
    {
        run("BatchElementNormalizer enforces MaxGeometryVertices on JSON polyline arrays", TestBatchPolylineVertexCap);
        await runAsync("All 8 C# JSON parse sites reject UTF-8 payloads exceeding GatewayProtocol.MaxBodyBytes", TestJsonByteCapsAsync);
        await runAsync("DraftingTools.CreateTable validates cellsJson and headersJson matrix bounds", TestCreateTableMatrixBoundsAsync);
        await runAsync("AutoCADGatewayClient enforces 16 MiB cap on Content-Length and streaming responses", TestGatewayClientResponseCapsAsync);
    }

    private static void TestBatchPolylineVertexCap()
    {
        var sbExact = new StringBuilder("{\"type\":\"polyline\",\"points\":[");
        for (int i = 0; i < SecurityPolicy.MaxGeometryVertices; i++)
        {
            if (i > 0) sbExact.Append(',');
            sbExact.Append('[').Append(i).Append(",0]");
        }
        sbExact.Append("]}");

        using (var docExact = JsonDocument.Parse(sbExact.ToString()))
        {
            bool ok = BatchElementNormalizer.TryNormalizeElement(
                docExact.RootElement,
                "0",
                out Dictionary<string, object?>? op,
                out string err);
            AssertTrue(ok, $"Expected 10,000-vertex polyline to succeed, got error: {err}");
            AssertTrue(op is not null, "Normalized op should not be null");
        }

        sbExact.Length -= 2; // remove ]}
        sbExact.Append(",[10000,0]]}");

        using (var docOver = JsonDocument.Parse(sbExact.ToString()))
        {
            bool ok = BatchElementNormalizer.TryNormalizeElement(
                docOver.RootElement,
                "0",
                out Dictionary<string, object?>? op,
                out string err);
            AssertTrue(!ok, "Expected 10,001-vertex polyline to be rejected");
            AssertTrue(op is null, "Rejected op should be null");
            AssertTrue(err.Contains("10000", StringComparison.Ordinal), $"Expected vertex cap in error, got: {err}");
        }
    }

    private static async Task TestJsonByteCapsAsync()
    {
        // Multi-byte UTF-8 ('é' = 2 bytes in UTF-8): 8,400,000 chars < 16 MiB chars, but 16,800,000 bytes > 16 MiB!
        string multiBytePayload = new string('\u00e9', (GatewayProtocol.MaxBodyBytes / 2) + 100);
        AssertTrue(multiBytePayload.Length < GatewayProtocol.MaxBodyBytes, "Char count should be < MaxBodyBytes");
        AssertTrue(Encoding.UTF8.GetByteCount(multiBytePayload) > GatewayProtocol.MaxBodyBytes, "UTF-8 byte count should exceed MaxBodyBytes");

        string oversizedArray = "[\"" + multiBytePayload + "\"]";
        string oversizedObject = "{\"k\":\"" + multiBytePayload + "\"}";

        // 1. CadFormat.TryParseStringList
        bool okList = CadFormat.TryParseStringList(oversizedArray, out _, out string? listErr);
        AssertTrue(!okList, "CadFormat.TryParseStringList must reject oversized JSON array");
        AssertTrue(listErr is not null && listErr.Contains("byte length", StringComparison.OrdinalIgnoreCase), $"Unexpected error: {listErr}");

        // 2. CadFormat.TryParseJsonArrayElement
        bool okArr = CadFormat.TryParseJsonArrayElement(oversizedArray, out _, out string? arrErr);
        AssertTrue(!okArr, "CadFormat.TryParseJsonArrayElement must reject oversized JSON array");
        AssertTrue(arrErr is not null && arrErr.Contains("byte length", StringComparison.OrdinalIgnoreCase), $"Unexpected error: {arrErr}");

        // 3. CompoundDispatcher.TryParseParamsObject (via DispatchAsync)
        var gateway = new RecordingGatewayClient();
        var catalog = new AutoCADToolCatalog();
        var dispatcher = new CompoundDispatcher(catalog, serviceType =>
        {
            if (serviceType == typeof(ExecutionTools)) return new ExecutionTools(gateway);
            if (serviceType == typeof(DrawingTools)) return new DrawingTools(gateway);
            if (serviceType == typeof(EntityTools)) return new EntityTools(gateway);
            if (serviceType == typeof(DraftingTools)) return new DraftingTools(gateway);
            throw new InvalidOperationException($"Unexpected service type: {serviceType}");
        });
        using (var paramsDoc = JsonDocument.Parse(JsonSerializer.Serialize(oversizedObject)))
        {
            string dispatchRes = await dispatcher.DispatchAsync("execution", "ping_gateway", paramsDoc.RootElement);
            AssertBadArgumentError(dispatchRes, "byte length");
        }

        // 4. ExecutionTools.ExecuteBatchCommands
        var execTools = new ExecutionTools(gateway);
        string execRes = await execTools.ExecuteBatchCommands(oversizedArray);
        AssertBadArgumentError(execRes, "byte length");

        // 5. DrawingTools.DrawBatchGeometry
        var drawingTools = new DrawingTools(gateway);
        string drawRes = await drawingTools.DrawBatchGeometry(oversizedArray);
        AssertBadArgumentError(drawRes, "byte length");

        // 6. EntityTools.ExecuteNativeBatch
        var entityTools = new EntityTools(gateway);
        string entityRes = await entityTools.ExecuteNativeBatch(oversizedArray);
        AssertBadArgumentError(entityRes, "byte length");

        // 7. DraftingTools.SetBlockAttributes
        var draftingTools = new DraftingTools(gateway);
        string attrRes = await draftingTools.SetBlockAttributes("1A", oversizedObject);
        AssertBadArgumentError(attrRes, "byte length");

        // 8. PlottingPolicy.TryParseViewDirectionInput
        bool okView = PlottingPolicy.TryParseViewDirectionInput(oversizedArray, out _, out string? viewErr);
        AssertTrue(!okView, "PlottingPolicy.TryParseViewDirectionInput must reject oversized JSON array");
        AssertTrue(viewErr is not null && viewErr.Contains("byte length", StringComparison.OrdinalIgnoreCase), $"Unexpected error: {viewErr}");

        AssertEqual(0, gateway.Calls.Count, "No Gateway HTTP call should be made for rejected oversized JSON inputs");
    }

    private static async Task TestCreateTableMatrixBoundsAsync()
    {
        var gateway = new RecordingGatewayClient();
        var draftingTools = new DraftingTools(gateway);

        // Valid 2x2 table with 2 headers
        string validRes = await draftingTools.CreateTable(
            0, 0, rows: 2, cols: 2,
            cellsJson: "[[\"A1\",\"B1\"],[\"A2\",\"B2\"]]",
            headersJson: "[\"H1\",\"H2\"]");
        using (var doc = JsonDocument.Parse(validRes))
        {
            AssertTrue(doc.RootElement.GetProperty("ok").GetBoolean(), "Valid table should succeed");
        }
        AssertEqual(1, gateway.Calls.Count, "Valid table should post once");

        // Too many rows (3 > 2)
        string tooManyRows = await draftingTools.CreateTable(
            0, 0, rows: 2, cols: 2,
            cellsJson: "[[\"A1\"],[\"A2\"],[\"A3\"]]");
        AssertBadArgumentError(tooManyRows, "rows=2");

        // Non-array row
        string nonArrayRow = await draftingTools.CreateTable(
            0, 0, rows: 2, cols: 2,
            cellsJson: "[\"not-a-row\"]");
        AssertBadArgumentError(nonArrayRow, "rows=2");

        // Row exceeding cols (3 > 2)
        string tooManyCols = await draftingTools.CreateTable(
            0, 0, rows: 2, cols: 2,
            cellsJson: "[[\"A1\",\"B1\",\"C1\"]]");
        AssertBadArgumentError(tooManyCols, "cols=2");

        // Headers exceeding cols (3 > 2)
        string tooManyHeaders = await draftingTools.CreateTable(
            0, 0, rows: 2, cols: 2,
            cellsJson: "[[\"A1\",\"B1\"]]",
            headersJson: "[\"H1\",\"H2\",\"H3\"]");
        AssertBadArgumentError(tooManyHeaders, "headersJson");

        AssertEqual(1, gateway.Calls.Count, "Rejected table calls must not hit Gateway");
    }

    private static async Task TestGatewayClientResponseCapsAsync()
    {
        string? prevUrl = Environment.GetEnvironmentVariable("AUTOCAD_GATEWAY_URL");
        string? prevToken = Environment.GetEnvironmentVariable("AUTOCAD_GATEWAY_TOKEN");
        try
        {
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_URL", "http://127.0.0.1:5055/");
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_TOKEN", "test-token");

            // 1. Oversized Content-Length header rejected without draining stream
            var oversizedStream1 = new CountingChunkStream(1024, 100);
            var handler1 = new StubHttpMessageHandler(_ =>
            {
                var content = new StreamContent(oversizedStream1);
                content.Headers.ContentLength = GatewayProtocol.MaxBodyBytes + 1L;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            });
            using (var httpClient1 = new HttpClient(handler1) { MaxResponseContentBufferSize = GatewayProtocol.MaxBodyBytes })
            {
                var client1 = new AutoCADGatewayClient(httpClient1);
                string res1 = await client1.GetContextAsync("_ping");
                AssertErrorCode(res1, "response_too_large");
                AssertEqual(0, oversizedStream1.ReadCalls, "Oversized Content-Length should be rejected before reading stream");
            }

            // 2. Oversized streaming response without Content-Length stops reading once cap exceeded
            var oversizedStream2 = new CountingChunkStream(1024 * 1024, 100); // 100 MiB if unbounded
            var handler2 = new StubHttpMessageHandler(_ =>
            {
                var content = new StreamContent(oversizedStream2);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            });
            using (var httpClient2 = new HttpClient(handler2) { MaxResponseContentBufferSize = GatewayProtocol.MaxBodyBytes })
            {
                var client2 = new AutoCADGatewayClient(httpClient2);
                string res2 = await client2.GetContextAsync("context/layers");
                AssertErrorCode(res2, "response_too_large");
                AssertTrue(oversizedStream2.TotalBytesReturned <= GatewayProtocol.MaxBodyBytes + 81920L,
                    $"Stream should abort shortly after 16 MiB, returned {oversizedStream2.TotalBytesReturned} bytes");
            }

            // 3. Valid response within cap succeeds
            var handler3 = new StubHttpMessageHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"status\":\"success\",\"ok\":true}", Encoding.UTF8, "application/json"),
                });
            using (var httpClient3 = new HttpClient(handler3) { MaxResponseContentBufferSize = GatewayProtocol.MaxBodyBytes })
            {
                var client3 = new AutoCADGatewayClient(httpClient3);
                string res3 = await client3.GetContextAsync("_ping");
                using var doc = JsonDocument.Parse(res3);
                AssertTrue(doc.RootElement.GetProperty("ok").GetBoolean(), "Valid response should succeed");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_URL", prevUrl);
            Environment.SetEnvironmentVariable("AUTOCAD_GATEWAY_TOKEN", prevToken);
        }
    }

    private static void AssertBadArgumentError(string json, string expectedSubstring)
    {
        AssertErrorCode(json, "bad_argument");
        AssertTrue(json.Contains(expectedSubstring, StringComparison.OrdinalIgnoreCase),
            $"Expected '{expectedSubstring}' in error JSON: {json}");
    }

    private static void AssertErrorCode(string json, string expectedCode)
    {
        using var doc = JsonDocument.Parse(json);
        AssertEqual("error", doc.RootElement.GetProperty("status").GetString(), $"Expected error status: {json}");
        AssertTrue(!doc.RootElement.GetProperty("ok").GetBoolean(), $"Expected ok=false: {json}");
        AssertEqual(expectedCode, doc.RootElement.GetProperty("error").GetProperty("code").GetString(), $"Expected code '{expectedCode}': {json}");
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class CountingChunkStream(int chunkSize, int totalChunks) : Stream
    {
        private readonly long _totalBytes = (long)chunkSize * totalChunks;
        private long _position;

        public int ReadCalls { get; private set; }
        public long TotalBytesReturned { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ReadCalls++;
            long remaining = _totalBytes - _position;
            if (remaining <= 0) return 0;
            int toCopy = (int)Math.Min(count, Math.Min(chunkSize, remaining));
            Array.Fill(buffer, (byte)'a', offset, toCopy);
            _position += toCopy;
            TotalBytesReturned += toCopy;
            return toCopy;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadCalls++;
            long remaining = _totalBytes - _position;
            if (remaining <= 0) return ValueTask.FromResult(0);
            int toCopy = (int)Math.Min(buffer.Length, Math.Min(chunkSize, remaining));
            buffer.Span[..toCopy].Fill((byte)'a');
            _position += toCopy;
            TotalBytesReturned += toCopy;
            return ValueTask.FromResult(toCopy);
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
