using System;
using System.IO;
using System.Text.Json;

namespace AutoCAD.Gateway.Contracts;

/// <summary>
/// Result of preparing a drawing save target path off the AutoCAD UI thread.
/// </summary>
/// <param name="Existed">True when the target file already existed on disk before saving.</param>
/// <param name="ErrorCode">Gateway error code when preparation fails; otherwise <c>null</c>.</param>
/// <param name="ErrorMessage">Human-readable error message when preparation fails; otherwise <c>null</c>.</param>
public readonly record struct SaveTargetProbeResult(
    bool Existed,
    string? ErrorCode,
    string? ErrorMessage)
{
    /// <summary>True when all pre-save filesystem checks succeeded.</summary>
    public bool Succeeded => ErrorCode is null;
}

/// <summary>
/// Result of preparing a PDF plot output target path off the AutoCAD UI thread.
/// </summary>
/// <param name="ErrorCode">Gateway error code when preparation fails; otherwise <c>null</c>.</param>
/// <param name="ErrorMessage">Human-readable error message when preparation fails; otherwise <c>null</c>.</param>
public readonly record struct PlotTargetProbeResult(
    string? ErrorCode,
    string? ErrorMessage)
{
    /// <summary>True when all pre-plot filesystem checks succeeded.</summary>
    public bool Succeeded => ErrorCode is null;
}

/// <summary>
/// Off-UI-thread screenshot encoding and filesystem pre-check helpers shared between
/// <c>AutoCAD.Gateway</c> services and offline contract tests.
/// </summary>
public static class GatewayIoHelpers
{
    /// <summary>
    /// Encodes a screenshot once into a <see cref="MemoryStream"/>, writes those PNG bytes to
    /// <paramref name="fullPath"/>, optionally base64-encodes directly from memory when within
    /// <paramref name="maxInlineBytes"/>, and serializes the wire JSON response.
    /// </summary>
    public static string WriteAndSerializeScreenshot(
        Action<Stream> encodePng,
        string fullPath,
        int width,
        int height,
        bool inline,
        int maxInlineBytes = SecurityPolicy.MaxScreenshotInlineBytes)
    {
        ArgumentNullException.ThrowIfNull(encodePng);
        ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);

        using var pngStream = new MemoryStream();
        encodePng(pngStream);

        long byteLength = pngStream.Length;
        using (var fs = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        {
            if (pngStream.TryGetBuffer(out ArraySegment<byte> buffer))
            {
                fs.Write(buffer.Array!, buffer.Offset, buffer.Count);
            }
            else
            {
                pngStream.Position = 0;
                pngStream.CopyTo(fs);
            }
        }

        string? imageBase64 = null;
        string? mimeType = null;
        string? inlineOmittedReason = null;
        if (inline)
        {
            if (byteLength <= maxInlineBytes)
            {
                imageBase64 = pngStream.TryGetBuffer(out ArraySegment<byte> buffer)
                    ? Convert.ToBase64String(buffer.AsSpan())
                    : Convert.ToBase64String(pngStream.ToArray());
                mimeType = "image/png";
            }
            else
            {
                inlineOmittedReason = $"Screenshot size ({byteLength} bytes) exceeds inline cap ({maxInlineBytes} bytes).";
            }
        }

        return JsonSerializer.Serialize(new
        {
            status = "success",
            ok = true,
            file_path = fullPath.Replace('\\', '/'),
            width,
            height,
            mime_type = mimeType,
            image_base64 = imageBase64,
            inline_omitted_reason = inlineOmittedReason,
            timestamp = DateTime.UtcNow.ToString("o"),
        }, GatewayProtocol.WireJsonOptions);
    }

    /// <summary>
    /// Performs off-UI-thread pre-save filesystem checks (existence, overwrite/Edit Guard enforcement,
    /// parent directory check/creation, and reparse-point validation).
    /// </summary>
    public static SaveTargetProbeResult PrepareSaveTarget(
        string targetPath,
        bool isInPlace,
        bool overwrite,
        bool editGuardBlocked,
        bool createDirectories,
        Action<string>? validateReparsePoints = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        validateReparsePoints?.Invoke(targetPath);

        bool existed = File.Exists(targetPath);
        if (!isInPlace && existed && !overwrite)
        {
            return new SaveTargetProbeResult(
                existed,
                "already_exists",
                $"File '{targetPath}' already exists. Pass overwrite=true to replace it.");
        }

        if (existed && overwrite && editGuardBlocked)
        {
            return new SaveTargetProbeResult(
                existed,
                "edit_guard",
                $"Overwriting '{targetPath}' from an unmanaged drawing requires running AI_ALLOW_EDIT in AutoCAD.");
        }

        // Defer directory creation until every document, Edit Guard, revision, and overwrite check succeeds.
        string? parent = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
        {
            if (!createDirectories)
            {
                return new SaveTargetProbeResult(
                    existed,
                    "not_found",
                    $"Target directory '{parent}' does not exist. Pass create_directories=true to create it.");
            }

            Directory.CreateDirectory(parent);
            validateReparsePoints?.Invoke(targetPath);
        }

        return new SaveTargetProbeResult(existed, null, null);
    }

    /// <summary>
    /// Performs off-UI-thread pre-plot filesystem preparation (reparse-point validation,
    /// overwrite opt-in, conditional parent directory creation, and exclusive lock probe on an existing PDF).
    /// </summary>
    public static PlotTargetProbeResult PreparePlotTarget(
        string pdfPath,
        bool overwrite = false,
        bool createDirectories = false,
        Action<string>? validateReparsePoints = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pdfPath);

        validateReparsePoints?.Invoke(pdfPath);

        if (File.Exists(pdfPath))
        {
            if (!overwrite)
            {
                return new PlotTargetProbeResult(
                    "already_exists",
                    $"PDF file '{pdfPath}' already exists. Pass overwrite=true to replace it.");
            }

            try
            {
                using var lockProbe = new FileStream(pdfPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex)
            {
                return new PlotTargetProbeResult(
                    "busy",
                    $"Cannot overwrite PDF '{pdfPath}' because it is open in another application: {ex.Message}");
            }
        }

        string? parentDir = Path.GetDirectoryName(pdfPath);
        if (!string.IsNullOrEmpty(parentDir) && !Directory.Exists(parentDir))
        {
            if (!createDirectories)
            {
                return new PlotTargetProbeResult(
                    "not_found",
                    $"Target directory '{parentDir}' does not exist. Pass create_directories=true to create it.");
            }

            Directory.CreateDirectory(parentDir);
            validateReparsePoints?.Invoke(pdfPath);
        }

        return new PlotTargetProbeResult(null, null);
    }
}
