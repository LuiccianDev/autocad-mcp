using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace AutoCAD.Gateway.Contracts;

/// <summary>
/// Exception thrown by <see cref="CoordinateFileParser"/> with a structured Gateway error code.
/// </summary>
public sealed class CoordinateFileException : Exception
{
    /// <summary>Machine-readable Gateway error code (for example <c>invalid_path</c>, <c>not_found</c>, <c>bad_argument</c>).</summary>
    public string Code { get; }

    /// <summary>Initializes a new instance of the <see cref="CoordinateFileException"/> class.</summary>
    public CoordinateFileException(string code, string message) : base(message)
    {
        Code = code;
    }
}

/// <summary>
/// Streaming parser for local <c>.csv</c>, <c>.xyz</c>, and <c>.json</c> coordinate files used by
/// pass-by-reference Civil 3D alignment/surface creation and polyline drafting routes.
/// </summary>
public static class CoordinateFileParser
{
    /// <summary>Parsed 2D vertex with optional polyline bulge.</summary>
    public readonly record struct PolylineVertex(double X, double Y, double Bulge = 0.0);

    /// <summary>Parsed 3D survey coordinate.</summary>
    public readonly record struct Point3(double X, double Y, double Z);

    /// <summary>
    /// Validates <paramref name="filePath"/> against <see cref="SecurityPolicy"/> and reparse points,
    /// then streams and parses 2D polyline/alignment vertices (<c>x, y[, bulge]</c>).
    /// </summary>
    public static List<PolylineVertex> Parse2DFile(
        string? filePath,
        int minPoints = 2,
        bool allowBulge = true,
        int maxVertices = SecurityPolicy.MaxGeometryVertices,
        long maxFileBytes = GatewayProtocol.MaxBodyBytes)
    {
        string normalized = ValidateAndCheckFile(filePath, maxFileBytes, out string extension);
        using var fs = new FileStream(normalized, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Parse2DStream(fs, extension, minPoints, allowBulge, maxVertices, maxFileBytes);
    }

    /// <summary>
    /// Validates <paramref name="filePath"/> against <see cref="SecurityPolicy"/> and reparse points,
    /// then streams and parses 3D survey coordinates (<c>x, y, z</c>).
    /// </summary>
    public static List<Point3> Parse3DFile(
        string? filePath,
        int minPoints = 3,
        int maxVertices = SecurityPolicy.MaxGeometryVertices,
        long maxFileBytes = GatewayProtocol.MaxBodyBytes)
    {
        string normalized = ValidateAndCheckFile(filePath, maxFileBytes, out string extension);
        using var fs = new FileStream(normalized, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Parse3DStream(fs, extension, minPoints, maxVertices, maxFileBytes);
    }

    /// <summary>
    /// Streams and parses 2D vertices from an already-opened stream, enforcing byte and vertex caps early.
    /// </summary>
    public static List<PolylineVertex> Parse2DStream(
        Stream stream,
        string extension,
        int minPoints = 2,
        bool allowBulge = true,
        int maxVertices = SecurityPolicy.MaxGeometryVertices,
        long maxFileBytes = GatewayProtocol.MaxBodyBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        string ext = NormalizeExtension(extension);

        List<PolylineVertex> points = ext switch
        {
            ".csv" or ".xyz" => Parse2DDelimitedStream(stream, ext, allowBulge, maxVertices, maxFileBytes),
            ".json" => Parse2DJsonStream(stream, allowBulge, maxVertices, maxFileBytes),
            _ => throw new CoordinateFileException(
                "invalid_path",
                $"File extension '{ext}' is not allowed. Expected: {string.Join(", ", SecurityPolicy.CoordinateFileExtensions)}."),
        };

        if (points.Count < minPoints)
        {
            throw new CoordinateFileException(
                "bad_argument",
                $"Coordinate file must contain at least {minPoints} valid points (found {points.Count}).");
        }

        return points;
    }

    /// <summary>
    /// Streams and parses 3D points from an already-opened stream, enforcing byte and vertex caps early.
    /// </summary>
    public static List<Point3> Parse3DStream(
        Stream stream,
        string extension,
        int minPoints = 3,
        int maxVertices = SecurityPolicy.MaxGeometryVertices,
        long maxFileBytes = GatewayProtocol.MaxBodyBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        string ext = NormalizeExtension(extension);

        List<Point3> points = ext switch
        {
            ".csv" or ".xyz" => Parse3DDelimitedStream(stream, ext, maxVertices, maxFileBytes),
            ".json" => Parse3DJsonStream(stream, maxVertices, maxFileBytes),
            _ => throw new CoordinateFileException(
                "invalid_path",
                $"File extension '{ext}' is not allowed. Expected: {string.Join(", ", SecurityPolicy.CoordinateFileExtensions)}."),
        };

        if (points.Count < minPoints)
        {
            throw new CoordinateFileException(
                "bad_argument",
                $"Coordinate file must contain at least {minPoints} valid 3D points (found {points.Count}).");
        }

        return points;
    }

    private static string ValidateAndCheckFile(string? filePath, long maxFileBytes, out string extension)
    {
        if (!SecurityPolicy.ValidateLocalFilePath(
                filePath,
                out string normalized,
                out string? pathErr,
                SecurityPolicy.CoordinateFileExtensions))
        {
            throw new CoordinateFileException("invalid_path", pathErr ?? "Invalid coordinate file path.");
        }

        if (!SecurityPolicy.EnsureNoReparsePoints(normalized, out string? reparseErr))
        {
            throw new CoordinateFileException("invalid_path", reparseErr ?? "Reparse points are not permitted.");
        }

        if (!File.Exists(normalized))
        {
            throw new CoordinateFileException("not_found", $"Coordinate file not found: '{normalized}'.");
        }

        var info = new FileInfo(normalized);
        if (info.Length > maxFileBytes)
        {
            throw new CoordinateFileException(
                "bad_argument",
                $"Coordinate file size ({info.Length} bytes) exceeds maximum allowed limit ({maxFileBytes} bytes).");
        }

        extension = Path.GetExtension(normalized);
        return normalized;
    }

    private static string NormalizeExtension(string extension)
    {
        string trimmed = (extension ?? string.Empty).Trim().ToLowerInvariant();
        return trimmed.StartsWith('.') ? trimmed : "." + trimmed;
    }

    private static List<PolylineVertex> Parse2DDelimitedStream(
        Stream stream,
        string ext,
        bool allowBulge,
        int maxVertices,
        long maxFileBytes)
    {
        var results = new List<PolylineVertex>();
        using var bounded = new BoundedReadStream(stream, maxFileBytes);
        using var reader = new StreamReader(bounded, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 16384, leaveOpen: true);

        bool seenDataOrHeader = false;
        int lineNumber = 0;
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            lineNumber++;
            string trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            string[] tokens = SplitDelimitedRow(trimmed, ext);
            if (!seenDataOrHeader)
            {
                seenDataOrHeader = true;
                if (LooksLikeHeaderRow(tokens))
                {
                    continue;
                }
            }

            if (tokens.Length < 2)
            {
                throw new CoordinateFileException("bad_argument", $"Line {lineNumber}: expected at least 2 numeric coordinates (x, y).");
            }

            if (!TryParseFiniteDouble(tokens[0], out double x) ||
                !TryParseFiniteDouble(tokens[1], out double y))
            {
                throw new CoordinateFileException("bad_argument", $"Line {lineNumber}: coordinates must be finite numbers.");
            }

            double bulge = 0.0;
            if (allowBulge && tokens.Length >= 3)
            {
                if (!TryParseFiniteDouble(tokens[2], out bulge))
                {
                    throw new CoordinateFileException("bad_argument", $"Line {lineNumber}: polyline bulge must be a finite number.");
                }
            }

            if (results.Count >= maxVertices)
            {
                throw new CoordinateFileException(
                    "bad_argument",
                    $"Coordinate file exceeds maximum allowed {maxVertices} vertices.");
            }

            results.Add(new PolylineVertex(x, y, bulge));
        }

        return results;
    }

    private static List<Point3> Parse3DDelimitedStream(
        Stream stream,
        string ext,
        int maxVertices,
        long maxFileBytes)
    {
        var results = new List<Point3>();
        using var bounded = new BoundedReadStream(stream, maxFileBytes);
        using var reader = new StreamReader(bounded, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 16384, leaveOpen: true);

        bool seenDataOrHeader = false;
        int lineNumber = 0;
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            lineNumber++;
            string trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            string[] tokens = SplitDelimitedRow(trimmed, ext);
            if (!seenDataOrHeader)
            {
                seenDataOrHeader = true;
                if (LooksLikeHeaderRow(tokens))
                {
                    continue;
                }
            }

            if (tokens.Length < 3)
            {
                throw new CoordinateFileException("bad_argument", $"Line {lineNumber}: expected at least 3 numeric coordinates (x, y, z).");
            }

            if (!TryParseFiniteDouble(tokens[0], out double x) ||
                !TryParseFiniteDouble(tokens[1], out double y) ||
                !TryParseFiniteDouble(tokens[2], out double z))
            {
                throw new CoordinateFileException("bad_argument", $"Line {lineNumber}: coordinates must be finite numbers.");
            }

            if (results.Count >= maxVertices)
            {
                throw new CoordinateFileException(
                    "bad_argument",
                    $"Coordinate file exceeds maximum allowed {maxVertices} vertices.");
            }

            results.Add(new Point3(x, y, z));
        }

        return results;
    }

    private static List<PolylineVertex> Parse2DJsonStream(
        Stream stream,
        bool allowBulge,
        int maxVertices,
        long maxFileBytes)
    {
        using JsonDocument doc = ParseBoundedJsonDocument(stream, maxFileBytes);
        JsonElement arrayEl = ResolveJsonPointsArray(doc.RootElement);
        int count = arrayEl.GetArrayLength();
        if (count > maxVertices)
        {
            throw new CoordinateFileException(
                "bad_argument",
                $"Coordinate file exceeds maximum allowed {maxVertices} vertices.");
        }

        var results = new List<PolylineVertex>(count);
        int idx = 0;
        foreach (JsonElement item in arrayEl.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Array)
            {
                int len = item.GetArrayLength();
                if (len < 2)
                {
                    throw new CoordinateFileException("bad_argument", $"Point #{idx}: expected [x, y] or [x, y, bulge].");
                }

                double x = ReadFiniteJsonNumber(item[0], idx, "x");
                double y = ReadFiniteJsonNumber(item[1], idx, "y");
                double bulge = allowBulge && len >= 3 ? ReadFiniteJsonNumber(item[2], idx, "bulge") : 0.0;
                results.Add(new PolylineVertex(x, y, bulge));
            }
            else if (item.ValueKind == JsonValueKind.Object)
            {
                double x = ReadFiniteJsonProperty(item, "x", idx);
                double y = ReadFiniteJsonProperty(item, "y", idx);
                double bulge = allowBulge ? ReadOptionalFiniteJsonProperty(item, "bulge", idx) : 0.0;
                results.Add(new PolylineVertex(x, y, bulge));
            }
            else
            {
                throw new CoordinateFileException("bad_argument", $"Point #{idx}: expected JSON object {{x, y}} or array [x, y].");
            }

            idx++;
        }

        return results;
    }

    private static List<Point3> Parse3DJsonStream(
        Stream stream,
        int maxVertices,
        long maxFileBytes)
    {
        using JsonDocument doc = ParseBoundedJsonDocument(stream, maxFileBytes);
        JsonElement arrayEl = ResolveJsonPointsArray(doc.RootElement);
        int count = arrayEl.GetArrayLength();
        if (count > maxVertices)
        {
            throw new CoordinateFileException(
                "bad_argument",
                $"Coordinate file exceeds maximum allowed {maxVertices} vertices.");
        }

        var results = new List<Point3>(count);
        int idx = 0;
        foreach (JsonElement item in arrayEl.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Array)
            {
                if (item.GetArrayLength() < 3)
                {
                    throw new CoordinateFileException("bad_argument", $"Point #{idx}: expected [x, y, z].");
                }

                double x = ReadFiniteJsonNumber(item[0], idx, "x");
                double y = ReadFiniteJsonNumber(item[1], idx, "y");
                double z = ReadFiniteJsonNumber(item[2], idx, "z");
                results.Add(new Point3(x, y, z));
            }
            else if (item.ValueKind == JsonValueKind.Object)
            {
                double x = ReadFiniteJsonProperty(item, "x", idx);
                double y = ReadFiniteJsonProperty(item, "y", idx);
                double z = ReadFiniteJsonProperty(item, "z", idx);
                results.Add(new Point3(x, y, z));
            }
            else
            {
                throw new CoordinateFileException("bad_argument", $"Point #{idx}: expected JSON object {{x, y, z}} or array [x, y, z].");
            }

            idx++;
        }

        return results;
    }

    private static JsonDocument ParseBoundedJsonDocument(Stream stream, long maxFileBytes)
    {
        using var bounded = new BoundedReadStream(stream, maxFileBytes);
        try
        {
            return JsonDocument.Parse(bounded);
        }
        catch (CoordinateFileException)
        {
            throw;
        }
        catch (JsonException ex)
        {
            throw new CoordinateFileException("bad_json", $"Invalid JSON coordinate file: {ex.Message}");
        }
    }

    private static JsonElement ResolveJsonPointsArray(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            return root;
        }

        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("points", out JsonElement ptsEl) &&
            ptsEl.ValueKind == JsonValueKind.Array)
        {
            return ptsEl;
        }

        throw new CoordinateFileException("bad_argument", "JSON coordinate file must be an array of points or an object with a 'points' array.");
    }

    private static double ReadFiniteJsonNumber(JsonElement el, int idx, string field)
    {
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetDouble(out double val) || !double.IsFinite(val))
        {
            throw new CoordinateFileException("bad_argument", $"Point #{idx}: '{field}' must be a finite number.");
        }

        return val;
    }

    private static double ReadFiniteJsonProperty(JsonElement obj, string name, int idx)
    {
        if (!obj.TryGetProperty(name, out JsonElement prop))
        {
            // Case-insensitive fallback (e.g. X, Y, Z)
            foreach (JsonProperty p in obj.EnumerateObject())
            {
                if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return ReadFiniteJsonNumber(p.Value, idx, name);
                }
            }

            throw new CoordinateFileException("bad_argument", $"Point #{idx}: missing required coordinate '{name}'.");
        }

        return ReadFiniteJsonNumber(prop, idx, name);
    }

    private static double ReadOptionalFiniteJsonProperty(JsonElement obj, string name, int idx)
    {
        if (obj.TryGetProperty(name, out JsonElement prop) && prop.ValueKind != JsonValueKind.Null)
        {
            return ReadFiniteJsonNumber(prop, idx, name);
        }

        return 0.0;
    }

    private static string[] SplitDelimitedRow(string line, string ext)
    {
        if (ext == ".csv")
        {
            char delimiter = line.Contains(',') ? ',' : (line.Contains(';') ? ';' : ' ');
            return delimiter == ' '
                ? line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : line.Split(delimiter, StringSplitOptions.TrimEntries);
        }

        // .xyz allows whitespace or comma delimiters
        if (line.Contains(','))
        {
            return line.Split(',', StringSplitOptions.TrimEntries);
        }

        return line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static bool LooksLikeHeaderRow(string[] tokens)
    {
        if (tokens.Length == 0)
        {
            return false;
        }

        // Treat as header only when the first token is alphabetic/non-numeric (e.g. "x", "Easting", "PointID").
        return !double.TryParse(tokens[0], NumberStyles.Float, CultureInfo.InvariantCulture, out _);
    }

    private static bool TryParseFiniteDouble(string token, out double value) =>
        double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
        double.IsFinite(value);

    private sealed class BoundedReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _maxBytes;
        private long _bytesRead;

        public BoundedReadStream(Stream inner, long maxBytes)
        {
            _inner = inner;
            _maxBytes = maxBytes;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _bytesRead; set => throw new NotSupportedException(); }
        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = _inner.Read(buffer, offset, count);
            _bytesRead += n;
            if (_bytesRead > _maxBytes)
            {
                throw new CoordinateFileException(
                    "bad_argument",
                    $"Coordinate file exceeds maximum allowed size ({_maxBytes} bytes).");
            }

            return n;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
