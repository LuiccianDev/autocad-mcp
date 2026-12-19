using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace AutoCAD.Gateway.Contracts;

/// <summary>
/// Formats drawing context list responses (<c>/context/layers</c>, <c>/context/texts</c>) with optional
/// pagination (<c>limit</c>, <c>offset</c>) and automatic or explicit spill-to-disk handoff under
/// <c>%LOCALAPPDATA%\AutoCAD.Gateway\context\</c>.
/// </summary>
public static class ContextResponseFormatter
{
    /// <summary>Default directory for spilled context JSON files.</summary>
    public static string DefaultContextDirectory =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AutoCAD.Gateway",
            "context");

    /// <summary>
    /// Formats <paramref name="items"/> into a Gateway JSON response, applying pagination and
    /// spill-to-disk handoff when requested or when the inline JSON payload exceeds <paramref name="maxInlineBytes"/>.
    /// </summary>
    /// <typeparam name="T">Item DTO type.</typeparam>
    /// <param name="items">Full ordered collection read from the AutoCAD database.</param>
    /// <param name="filePrefix">Filename prefix when spilling to disk (for example <c>layers</c> or <c>texts</c>).</param>
    /// <param name="limit">Optional page size limit.</param>
    /// <param name="offset">Optional zero-based page offset.</param>
    /// <param name="spillToFile">When true, always spill the JSON array to disk and return <c>file_path</c>.</param>
    /// <param name="maxInlineBytes">Inline byte threshold before automatic spill-to-disk.</param>
    /// <param name="outputDirectory">Optional override directory for spilled files (used in tests).</param>
    /// <returns>Serialized JSON Gateway response string.</returns>
    public static string FormatListResponse<T>(
        IReadOnlyList<T> items,
        string filePrefix,
        int? limit = null,
        int? offset = null,
        bool spillToFile = false,
        int maxInlineBytes = SecurityPolicy.MaxContextInlineBytes,
        string? outputDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(items);

        int totalCount = items.Count;
        bool isPaginated = limit.HasValue || offset.HasValue;
        int effectiveOffset = offset ?? 0;
        int effectiveLimit = limit ?? SecurityPolicy.DefaultQueryLimit;

        if (effectiveOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), "'offset' must be >= 0.");
        }

        if (isPaginated && (effectiveLimit < 1 || effectiveLimit > SecurityPolicy.MaxQueryLimit))
        {
            throw new ArgumentOutOfRangeException(
                nameof(limit),
                $"'limit' must be between 1 and {SecurityPolicy.MaxQueryLimit}.");
        }

        IReadOnlyList<T> slice;
        bool hasMore = false;
        if (isPaginated)
        {
            if (effectiveOffset >= totalCount)
            {
                slice = Array.Empty<T>();
                hasMore = false;
            }
            else
            {
                int take = Math.Min(effectiveLimit, totalCount - effectiveOffset);
                var page = new List<T>(take);
                for (int i = 0; i < take; i++)
                {
                    page.Add(items[effectiveOffset + i]);
                }

                slice = page;
                hasMore = effectiveOffset + take < totalCount;
            }
        }
        else
        {
            slice = items;
        }

        if (!spillToFile)
        {
            string inlineJson = isPaginated
                ? JsonSerializer.Serialize(new
                {
                    status = "success",
                    ok = true,
                    data = slice,
                    total_count = totalCount,
                    offset = effectiveOffset,
                    limit = effectiveLimit,
                    has_more = hasMore,
                }, GatewayProtocol.WireJsonOptions)
                : JsonSerializer.Serialize(new
                {
                    status = "success",
                    ok = true,
                    data = slice,
                }, GatewayProtocol.WireJsonOptions);

            if (Encoding.UTF8.GetByteCount(inlineJson) <= maxInlineBytes)
            {
                return inlineJson;
            }
        }

        string targetDir = string.IsNullOrWhiteSpace(outputDirectory)
            ? DefaultContextDirectory
            : outputDirectory;

        if (!SecurityPolicy.EnsureNoReparsePoints(targetDir, out string? reparseErr))
        {
            throw new CoordinateFileException("invalid_path", reparseErr ?? "Reparse points are not permitted.");
        }

        Directory.CreateDirectory(targetDir);

        if (!SecurityPolicy.EnsureNoReparsePoints(targetDir, out string? postCreateErr))
        {
            throw new CoordinateFileException("invalid_path", postCreateErr ?? "Reparse points are not permitted.");
        }

        string suffix = Guid.NewGuid().ToString("N")[..6];
        string safePrefix = string.IsNullOrWhiteSpace(filePrefix) ? "context" : filePrefix.Trim().ToLowerInvariant();
        string fileName = $"autocad_{safePrefix}_{DateTime.UtcNow:yyyyMMdd_HHmmss_fff}_{suffix}.json";
        string fullPath = Path.Combine(targetDir, fileName);

        byte[] payloadBytes = JsonSerializer.SerializeToUtf8Bytes(slice, GatewayProtocol.WireJsonOptions);
        using (var fs = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        {
            fs.Write(payloadBytes, 0, payloadBytes.Length);
        }

        string normalizedPath = fullPath.Replace('\\', '/');
        if (isPaginated)
        {
            return JsonSerializer.Serialize(new
            {
                status = "success",
                ok = true,
                file_path = normalizedPath,
                total_count = totalCount,
                offset = effectiveOffset,
                limit = effectiveLimit,
                has_more = hasMore,
                spilled = true,
            }, GatewayProtocol.WireJsonOptions);
        }

        return JsonSerializer.Serialize(new
        {
            status = "success",
            ok = true,
            file_path = normalizedPath,
            total_count = totalCount,
            spilled = true,
        }, GatewayProtocol.WireJsonOptions);
    }
}
