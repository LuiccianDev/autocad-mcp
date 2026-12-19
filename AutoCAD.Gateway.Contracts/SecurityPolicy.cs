using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace AutoCAD.Gateway.Contracts;

/// <summary>
/// Pure validation and bounds policies enforced across Gateway endpoints and MCP tools.
/// </summary>
public static class SecurityPolicy
{
    /// <summary>Maximum number of operations allowed inside one atomic batch call.</summary>
    public const int MaxBatchOperations = 500;

    /// <summary>Default page size for filtered entity queries.</summary>
    public const int DefaultQueryLimit = 100;

    /// <summary>Maximum page size allowed per paginated entity query.</summary>
    public const int MaxQueryLimit = 500;

    /// <summary>Maximum table rows permitted by <c>/drafting/table</c>.</summary>
    public const int MaxTableRows = 200;

    /// <summary>Maximum table columns permitted by <c>/drafting/table</c>.</summary>
    public const int MaxTableCols = 50;

    /// <summary>Maximum longitudinal samples permitted by <c>/civil/profile</c>.</summary>
    public const int MaxProfileSamples = 500;

    /// <summary>Maximum transverse samples permitted by <c>/civil/cross-section</c>.</summary>
    public const int MaxCrossSectionSamples = 200;

    /// <summary>Maximum inline PNG payload size in bytes returned by <c>/context/screenshot?inline=true</c> (8 MiB).</summary>
    public const int MaxScreenshotInlineBytes = 8 * 1024 * 1024;

    /// <summary>Maximum geometry vertices or cumulative handle operations permitted per transaction.</summary>
    public const int MaxGeometryVertices = 10_000;

    /// <summary>Supported raster image file extensions for PaperSpace/ModelSpace attachment.</summary>
    public static readonly string[] RasterImageExtensions =
    [
        ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".gif",
    ];

    /// <summary>Returns true when <paramref name="value"/> contains C0 or C1 control characters.</summary>
    public static bool HasControlChars(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        foreach (char c in value)
        {
            if (c < 0x20 || (c >= 0x7F && c <= 0x9F))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Validates that a layer linetype name is a legal symbol name and not 'ByLayer'/'ByBlock'.</summary>
    public static bool IsValidLayerLinetypeName(string? linetype, out string? error)
    {
        if (!IsValidSymbolName(linetype))
        {
            error = $"Invalid linetype name: '{linetype}'.";
            return false;
        }

        string trimmed = linetype!.Trim();
        if (string.Equals(trimmed, "ByLayer", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "ByBlock", StringComparison.OrdinalIgnoreCase))
        {
            error = $"Layer linetype cannot be '{trimmed}'; specify 'Continuous' or an explicit linetype such as 'DASHED'.";
            return false;
        }

        error = null;
        return true;
    }

    /// <summary>Normalizes space tokens (<c>model</c>, <c>modelspace</c>, <c>paper</c>, <c>paperspace</c>).</summary>
    public static bool TryNormalizeSpace(
        string? rawSpace,
        string? layoutName,
        out string canonicalSpace,
        out string? error)
    {
        string token = string.IsNullOrWhiteSpace(rawSpace)
            ? (!string.IsNullOrWhiteSpace(layoutName) ? "paper" : "model")
            : rawSpace.Trim().ToLowerInvariant();

        switch (token)
        {
            case "model":
            case "modelspace":
                canonicalSpace = "model";
                error = null;
                return true;
            case "paper":
            case "paperspace":
                canonicalSpace = "paper";
                error = null;
                return true;
            default:
                canonicalSpace = "model";
                error = "'space' must be 'model' or 'paper'.";
                return false;
        }
    }

    private static readonly string[] BlockedSystemVariables =
    [
        "TRUSTEDPATHS",
        "TRUSTEDDOMAINS",
        "SECURELOAD",
        "LEGACYCODESEARCH",
        "SAFEMODE",
        "ACAD",
        "ACADPREFIX",
        "APPAUTOLOAD",
        "DEMANDLOAD",
        "LOGFILENAME",
        "LOGFILEMODE",
        "SAVEFILEPATH",
    ];

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static readonly char[] InvalidSymbolChars =
    [
        '\\', '/', '<', '>', '?', '"', ':', ';', '*', '|', ',', '=', '`'
    ];

    /// <summary>Returns true when <paramref name="name"/> is a security-sensitive AutoCAD system variable.</summary>
    /// <param name="name">System variable name.</param>
    public static bool IsBlockedSystemVariable(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        string trimmed = name.Trim().TrimStart('_', '.');
        return BlockedSystemVariables.Any(blocked =>
            string.Equals(blocked, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Validates that an AutoCAD symbol name (layer, block, style) is non-empty and free of illegal characters.</summary>
    /// <param name="name">Candidate symbol table record name.</param>
    public static bool IsValidSymbolName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        string trimmed = name.Trim();
        if (trimmed.Length > 255)
        {
            return false;
        }

        foreach (char c in trimmed)
        {
            if (c < 0x20 || Array.IndexOf(InvalidSymbolChars, c) >= 0)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Returns true when <paramref name="plotStyle"/> is a plain <c>.ctb</c>/<c>.stb</c> table filename without path traversal or prompt tokens.</summary>
    /// <param name="plotStyle">Plot style filename.</param>
    /// <param name="allowSpaces">True when passed through typed ObjectARX parameters instead of space-delimited CLI scripts.</param>
    public static bool IsSafePlotStyleName(string? plotStyle, bool allowSpaces = false)
    {
        if (string.IsNullOrWhiteSpace(plotStyle))
        {
            return false;
        }

        string trimmed = plotStyle.Trim();
        if (trimmed.Length > 255 || trimmed.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (char c in trimmed)
        {
            if (c < 0x20 ||
                c is '~' or '?' or '\\' or '/' or ':' or '"' or '<' or '>' or '|' or '*' or ';' or ',' or '=' or '`')
            {
                return false;
            }

            if (!allowSpaces && char.IsWhiteSpace(c))
            {
                return false;
            }
        }

        int dotIdx = trimmed.IndexOf('.');
        string stem = dotIdx >= 0 ? trimmed[..dotIdx] : trimmed;
        if (ReservedDeviceNames.Contains(stem))
        {
            return false;
        }

        string ext = Path.GetExtension(trimmed);
        return string.Equals(ext, ".ctb", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(ext, ".stb", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns true when <paramref name="layoutName"/> is a valid AutoCAD layout symbol free of prompt tokens.</summary>
    /// <param name="layoutName">Candidate layout name.</param>
    /// <param name="allowSpaces">True when passed via ObjectARX API; false for CLI command scripts.</param>
    public static bool IsSafeLayoutName(string? layoutName, bool allowSpaces = false)
    {
        if (!IsValidSymbolName(layoutName))
        {
            return false;
        }

        string trimmed = layoutName!.Trim();
        if (trimmed.Contains('~') || trimmed.Contains('?'))
        {
            return false;
        }

        return allowSpaces || !trimmed.Any(char.IsWhiteSpace);
    }

    /// <summary>Validates that <paramref name="handle"/> is a non-empty 1..16 digit hexadecimal DXF handle.</summary>
    /// <param name="handle">Hexadecimal entity handle string.</param>
    public static bool IsValidEntityHandle(string? handle) =>
        TryParseHandleValue(handle, out _);

    /// <summary>Validates and parses a hexadecimal DXF entity handle into a non-zero 64-bit integer value.</summary>
    /// <param name="handle">Hexadecimal handle string.</param>
    /// <param name="value">Parsed non-zero 64-bit handle value.</param>
    public static bool TryParseHandleValue(string? handle, out long value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(handle))
        {
            return false;
        }

        string trimmed = handle.Trim();
        if (trimmed.Length == 0 || trimmed.Length > 16)
        {
            return false;
        }

        foreach (char c in trimmed)
        {
            if (!Uri.IsHexDigit(c))
            {
                return false;
            }
        }

        if (!ulong.TryParse(trimmed, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong unsignedValue) ||
            unsignedValue == 0)
        {
            return false;
        }

        value = unchecked((long)unsignedValue);
        return true;
    }

    /// <summary>Returns true when two axis-aligned 2D bounding boxes overlap or touch.</summary>
    public static bool IntersectsBbox(
        double minX,
        double minY,
        double maxX,
        double maxY,
        double bMinX,
        double bMinY,
        double bMaxX,
        double bMaxY)
    {
        double a0x = Math.Min(minX, maxX);
        double a1x = Math.Max(minX, maxX);
        double a0y = Math.Min(minY, maxY);
        double a1y = Math.Max(minY, maxY);

        double b0x = Math.Min(bMinX, bMaxX);
        double b1x = Math.Max(bMinX, bMaxX);
        double b0y = Math.Min(bMinY, bMaxY);
        double b1y = Math.Max(bMinY, bMaxY);

        return a0x <= b1x && a1x >= b0x && a0y <= b1y && a1y >= b0y;
    }

    /// <summary>
    /// Validates and canonicalizes a local filesystem path, blocking control characters,
    /// parent directory traversal (<c>..</c>), UNC/device prefixes, alternate data streams,
    /// and disallowed file extensions.
    /// </summary>
    /// <param name="path">Input path supplied by caller.</param>
    /// <param name="normalized">Normalized full path on success.</param>
    /// <param name="error">Human-readable rejection reason on failure.</param>
    /// <param name="allowedExtensions">Optional extension allowlist (for example <c>.dwg</c>, <c>.lsp</c>).</param>
    public static bool ValidateLocalFilePath(
        string? path,
        out string normalized,
        out string? error,
        params string[] allowedExtensions)
    {
        normalized = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(path))
        {
            error = "File path cannot be empty.";
            return false;
        }

        string trimmed = path.Trim();
        foreach (char c in trimmed)
        {
            if (c == '\0' || c < 0x20 || c is '"' or '<' or '>' or '|' or '*' or '?')
            {
                error = "File path contains invalid or control characters.";
                return false;
            }
        }

        if (trimmed.Length >= 2 && trimmed[0] is '\\' or '/' && trimmed[1] is '\\' or '/')
        {
            error = "UNC or device network paths are not permitted.";
            return false;
        }

        // Reject NTFS alternate data streams (any colon outside a Windows drive prefix like C:).
        int colonIdx = trimmed.IndexOf(':');
        if (colonIdx >= 0 && (colonIdx != 1 || !char.IsAsciiLetter(trimmed[0]) || trimmed.IndexOf(':', 2) >= 0))
        {
            error = "Path contains an unexpected colon specifier.";
            return false;
        }

        string[] segments = trimmed.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        foreach (string seg in segments)
        {
            if (seg == ".." || seg.EndsWith('.'))
            {
                error = "Path traversal ('..') or trailing-dot segments are not permitted.";
                return false;
            }

            int dotIdx = seg.IndexOf('.');
            string stem = dotIdx >= 0 ? seg[..dotIdx] : seg;
            if (ReservedDeviceNames.Contains(stem))
            {
                error = $"Reserved Windows device name '{stem}' is not permitted in paths.";
                return false;
            }
        }

        bool isWinDriveAbs = trimmed.Length >= 3 &&
            char.IsAsciiLetter(trimmed[0]) &&
            trimmed[1] == ':' &&
            trimmed[2] is '\\' or '/';
        if (!isWinDriveAbs || !Path.IsPathFullyQualified(trimmed))
        {
            error = "File path must be an absolute local Windows path (for example C:\\folder\\file).";
            return false;
        }

        try
        {
            normalized = Path.GetFullPath(trimmed);
        }
        catch (Exception ex)
        {
            error = $"Invalid file path: {ex.Message}";
            return false;
        }

        if (allowedExtensions is { Length: > 0 })
        {
            string ext = Path.GetExtension(normalized);
            bool allowed = allowedExtensions.Any(e =>
                string.Equals(e, ext, StringComparison.OrdinalIgnoreCase));
            if (!allowed)
            {
                error = $"File extension '{ext}' is not allowed. Expected: {string.Join(", ", allowedExtensions)}.";
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Resolves the effective <c>bBakAndRename</c> flag for <c>POST /documents/save</c>.
    /// Defaults to <paramref name="isInPlace"/> when omitted so new-path saves write a copy
    /// without rebinding the open document's path.
    /// </summary>
    public static bool ResolveSaveBakAndRename(bool? requestedBakAndRename, bool isInPlace) =>
        isInPlace || (requestedBakAndRename ?? isInPlace);

    /// <summary>
    /// Evaluates Edit Guard, restricted mode, and read-only rules for <c>POST /documents/save</c>.
    /// </summary>
    public static GuardDecision EvaluateSaveDocumentGuard(
        bool editGuardEnabled,
        bool restrictedModeEnabled,
        bool isManaged,
        bool isReadOnly,
        bool isInPlace,
        bool bakAndRename,
        bool existed,
        bool overwrite,
        bool createDirectories)
    {
        if (restrictedModeEnabled)
        {
            if (!isManaged)
            {
                return GuardDecision.Deny(
                    "restricted_mode",
                    "Saving an unmanaged drawing is disabled while AUTOCAD_GATEWAY_RESTRICTED_MODE=1 is active.");
            }

            if (createDirectories)
            {
                return GuardDecision.Deny(
                    "restricted_mode",
                    "Directory creation (create_directories=true) on save is disabled while AUTOCAD_GATEWAY_RESTRICTED_MODE=1 is active.");
            }
        }

        if (editGuardEnabled && !isManaged)
        {
            if (isInPlace)
            {
                return GuardDecision.Deny(
                    "edit_guard",
                    "Drawing is protected by Edit Guard. Call allow_edit_document or save a copy to a new 'file_path'.");
            }

            if (bakAndRename)
            {
                return GuardDecision.Deny(
                    "edit_guard",
                    "Rebinding an unmanaged drawing via bak_and_rename=true is protected by Edit Guard. Call allow_edit_document or pass bak_and_rename=false.");
            }

            if (existed && overwrite)
            {
                return GuardDecision.Deny(
                    "edit_guard",
                    "Overwriting an existing file from an unmanaged drawing requires allow_edit_document.");
            }

            if (createDirectories)
            {
                return GuardDecision.Deny(
                    "edit_guard",
                    "Creating directories (create_directories=true) from an unmanaged drawing requires allow_edit_document.");
            }
        }

        if (isReadOnly && (isInPlace || bakAndRename))
        {
            return GuardDecision.Deny(
                "read_only",
                "Drawing is open read-only. Provide a new 'file_path' with bak_and_rename=false to save a copy.");
        }

        return GuardDecision.Allow;
    }

    /// <summary>
    /// Evaluates Edit Guard, restricted mode, and read-only rules for <c>POST /session/cancel</c>.
    /// </summary>
    public static GuardDecision EvaluateCancelCommandGuard(
        bool editGuardEnabled,
        bool restrictedModeEnabled,
        bool isManaged,
        bool isReadOnly)
    {
        if (restrictedModeEnabled)
        {
            return GuardDecision.Deny(
                "restricted_mode",
                "Command cancellation (/session/cancel) is disabled while AUTOCAD_GATEWAY_RESTRICTED_MODE=1 is active.");
        }

        if (isReadOnly)
        {
            return GuardDecision.Deny(
                "read_only",
                "Cannot cancel commands on a read-only drawing.");
        }

        if (editGuardEnabled && !isManaged)
        {
            return GuardDecision.Deny(
                "edit_guard",
                "Drawing is protected by Edit Guard. Call allow_edit_document before cancelling commands on it.");
        }

        return GuardDecision.Allow;
    }

    /// <summary>
    /// Resolves the effective <c>read_only</c> flag for <c>POST /documents/open</c>,
    /// defaulting to <see langword="true"/> whenever Edit Guard or restricted mode is active.
    /// </summary>
    public static bool ResolveOpenReadOnly(
        bool? requestedReadOnly,
        bool editGuardEnabled,
        bool restrictedModeEnabled) =>
        requestedReadOnly ?? (editGuardEnabled || restrictedModeEnabled);

    /// <summary>
    /// Evaluates Edit Guard and restricted mode rules for <c>POST /documents/open</c>,
    /// including writable-open restrictions and MDI focus switching.
    /// </summary>
    public static GuardDecision EvaluateOpenDrawingGuard(
        bool editGuardEnabled,
        bool restrictedModeEnabled,
        bool effectiveReadOnly,
        bool hasActiveDocument,
        bool activeIsManaged,
        bool alreadyOpen,
        bool targetIsManaged,
        bool isSameDocument)
    {
        if (restrictedModeEnabled)
        {
            if (!effectiveReadOnly)
            {
                return GuardDecision.Deny(
                    "restricted_mode",
                    "Opening drawings writable (read_only=false) is disabled while AUTOCAD_GATEWAY_RESTRICTED_MODE=1 is active.");
            }

            if (hasActiveDocument && !isSameDocument && !activeIsManaged)
            {
                return GuardDecision.Deny(
                    "restricted_mode",
                    "Switching MDI focus away from an unmanaged drawing is disabled while AUTOCAD_GATEWAY_RESTRICTED_MODE=1 is active.");
            }

            if (alreadyOpen && !targetIsManaged)
            {
                return GuardDecision.Deny(
                    "restricted_mode",
                    "Activating an unmanaged drawing is disabled while AUTOCAD_GATEWAY_RESTRICTED_MODE=1 is active.");
            }
        }

        if (editGuardEnabled)
        {
            if (!alreadyOpen && !effectiveReadOnly)
            {
                return GuardDecision.Deny(
                    "edit_guard",
                    "Opening a drawing writable (read_only=false) is blocked while Edit Guard is active. Open with read_only=true.");
            }

            if (hasActiveDocument && !isSameDocument && !activeIsManaged)
            {
                return GuardDecision.Deny(
                    "edit_guard",
                    "Current active drawing is protected by Edit Guard. Call allow_edit_document before switching MDI focus away from it.");
            }

            if (alreadyOpen && !targetIsManaged)
            {
                return GuardDecision.Deny(
                    "edit_guard",
                    "Target drawing is protected by Edit Guard. Call allow_edit_document before activating it via automation.");
            }
        }

        return GuardDecision.Allow;
    }

    /// <summary>
    /// Evaluates Edit Guard and restricted mode rules for MDI focus switching in <c>POST /documents/activate</c>.
    /// </summary>
    public static GuardDecision EvaluateDocumentFocusGuard(
        bool editGuardEnabled,
        bool restrictedModeEnabled,
        bool hasActiveDocument,
        bool activeIsManaged,
        bool targetIsManaged,
        bool isSameDocument)
    {
        if (restrictedModeEnabled)
        {
            if (hasActiveDocument && !isSameDocument && !activeIsManaged)
            {
                return GuardDecision.Deny(
                    "restricted_mode",
                    "Switching MDI focus away from an unmanaged drawing is disabled while AUTOCAD_GATEWAY_RESTRICTED_MODE=1 is active.");
            }

            if (!targetIsManaged)
            {
                return GuardDecision.Deny(
                    "restricted_mode",
                    "Activating an unmanaged drawing is disabled while AUTOCAD_GATEWAY_RESTRICTED_MODE=1 is active.");
            }
        }

        if (editGuardEnabled)
        {
            if (hasActiveDocument && !isSameDocument && !activeIsManaged)
            {
                return GuardDecision.Deny(
                    "edit_guard",
                    "Current active drawing is protected by Edit Guard. Call allow_edit_document before switching MDI focus away from it.");
            }

            if (!targetIsManaged)
            {
                return GuardDecision.Deny(
                    "edit_guard",
                    "Target drawing is protected by Edit Guard. Call allow_edit_document before activating it via automation.");
            }
        }

        return GuardDecision.Allow;
    }
}

/// <summary>
/// Pure policy evaluation outcome returned by <see cref="SecurityPolicy"/> guard helpers.
/// </summary>
/// <param name="Allowed">True when the requested operation is permitted.</param>
/// <param name="ErrorCode">Stable machine-readable Gateway error code when denied.</param>
/// <param name="ErrorMessage">Human-readable rejection reason when denied.</param>
public readonly record struct GuardDecision(
    bool Allowed,
    string? ErrorCode = null,
    string? ErrorMessage = null)
{
    /// <summary>Represents an allowed operation.</summary>
    public static GuardDecision Allow => new(true);

    /// <summary>Creates a denied decision with a stable error code and message.</summary>
    public static GuardDecision Deny(string errorCode, string errorMessage) =>
        new(false, errorCode, errorMessage);
}
