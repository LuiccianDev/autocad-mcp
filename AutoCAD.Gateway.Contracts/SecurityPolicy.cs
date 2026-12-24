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

    /// <summary>Maximum number of items permitted in <c>types</c> or <c>layers</c> query filter arrays.</summary>
    public const int MaxQueryFilterItems = 256;

    /// <summary>Maximum nesting depth allowed when defining blocks referencing other blocks.</summary>
    public const int MaxBlockNestingDepth = 8;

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

    /// <summary>Maximum pending delegates permitted in <c>MainThread.Queue</c> before rejecting with <c>queue_full</c>.</summary>
    public const int MaxMainThreadQueueDepth = 256;

    /// <summary>Maximum pending CLI commands permitted in <c>AutoCADCommandDispatcher</c> before rejecting with <c>queue_full</c>.</summary>
    public const int MaxCommandQueueDepth = 64;

    /// <summary>Maximum character length permitted for a single <c>POST /execute</c> command string (64 KiB).</summary>
    public const int MaxExecuteCommandLength = 64 * 1024;

    /// <summary>Maximum attribute definitions permitted in a single <c>POST /blocks/define</c> request.</summary>
    public const int MaxBlockAttributes = 256;

    /// <summary>Maximum cumulative entities permitted to be produced by a single <c>POST /entities/explode</c> request.</summary>
    public const int MaxExplodedEntities = 5_000;

    /// <summary>Minimum safe hatch pattern scale permitted for non-<c>SOLID</c> hatch patterns.</summary>
    public const double MinHatchScale = 1e-4;

    /// <summary>Maximum permitted ratio of hatch boundary span to pattern scale for non-<c>SOLID</c> patterns.</summary>
    public const double MaxHatchExtentToScaleRatio = 10_000.0;

    /// <summary>Maximum entities scanned per synchronous context inspection call.</summary>
    public const int MaxContextEntitiesScan = 50_000;

    /// <summary>Maximum layers returned by <c>GET /context/layers</c>.</summary>
    public const int MaxContextLayers = 2_000;

    /// <summary>Maximum text entities returned by <c>GET /context/texts</c>.</summary>
    public const int MaxContextTexts = 2_000;

    /// <summary>Maximum block names returned by <c>GET /context/blocks</c>.</summary>
    public const int MaxContextBlocks = 2_000;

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
        "SECUREREMOTEACCESS",
        "LEGACYCODESEARCH",
        "SAFEMODE",
        "ACAD",
        "ACADPREFIX",
        "APPAUTOLOAD",
        "DEMANDLOAD",
        "LOGFILENAME",
        "LOGFILEMODE",
        "LOGFILEPATH",
        "SAVEFILEPATH",
        "ACADLSPASDOC",
        "LISPINIT",
        "LISPSYS",
        "FILEDIA",
        "CMDDIA",
        "SCRIPTCALL",
        "EXPERT",
        "QAFLAGS",
        "MTEXTED",
        "ACTPATH",
        "ACTRECPATH",
        "XLOADPATH",
        "FONTALT",
        "FONTMAP",
        "DCTCUST",
        "DCTMAIN",
        "TOOLPALETTEPATH",
        "INETLOCATION",
        "SYSMON",
        "HPMAXLINES",
        "PROXYNOTICE",
        "DWGCHECK",
        "SDI",
        "STARTUP",
        "NOMUTT",
        "XLOADCTL",
        "REMEMBERFOLDERS",
        "HYPERLINKBASE",
    ];

    private static readonly HashSet<string> RestrictedModeAllowedSystemVariables = new(StringComparer.OrdinalIgnoreCase)
    {
        "INSUNITS",
        "MEASUREMENT",
        "LUNITS",
        "LUPREC",
        "AUNITS",
        "AUPREC",
        "ANGBASE",
        "ANGDIR",
        "LTSCALE",
        "PSLTSCALE",
        "MSLTSCALE",
        "CELTSCALE",
        "TEXTSIZE",
        "CLAYER",
        "CECOLOR",
        "CELTYPE",
        "CELWEIGHT",
        "IMAGEFRAME",
        "MAXACTVP",
        "OSMODE",
        "ORTHOMODE",
        "GRIDMODE",
        "SNAPMODE",
        "PDMODE",
        "PDSIZE",
        "TILEMODE",
        "LWDISPLAY",
        "PLINEWID",
        "PLINEGEN",
        "FILLETRAD",
        "CHAMFERA",
        "CHAMFERB",
        "MIRRTEXT",
        "ATTMODE",
        "ATTDIA",
        "ATTREQ",
        "ELEVATION",
        "THICKNESS",
        "VIEWMODE",
        "CANNOSCALE",
        "ANNOALLVISIBLE",
        "FILLMODE",
        "DRAGMODE",
        "PICKBOX",
        "APERTURE",
        "LIMMIN",
        "LIMMAX",
        "UNITMODE",
    };

    private static readonly string[] BlockedExecuteLispForms =
    [
        "command",
        "command-s",
        "vl-cmdf",
        "eval",
        "apply",
        "load",
        "arxload",
        "startapp",
    ];

    private static readonly char[] ExecuteTokenDelimiters =
    [
        ';', '(', ')', '"', '\'', '\x03', '\x1b',
    ];

    private static readonly char[] ExecuteTokenTrimChars =
    [
        '_', '.', '-', '\'', '+', '~', '\x03', '\x1b',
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

    /// <summary>
    /// Evaluates a safe-by-default Gateway environment flag that remains enabled unless
    /// explicitly opted out with <c>"0"</c>.
    /// </summary>
    public static bool IsEnabledByDefault(string? rawValue) =>
        !string.Equals(rawValue?.Trim(), "0", StringComparison.Ordinal);

    /// <summary>
    /// Evaluates an opt-in Gateway environment flag that is disabled unless
    /// explicitly enabled with <c>"1"</c>.
    /// </summary>
    public static bool IsOptInEnabled(string? rawValue) =>
        string.Equals(rawValue?.Trim(), "1", StringComparison.Ordinal);

    /// <summary>
    /// Returns true when a raw <c>/execute</c> command script contains any token targeting a Gateway
    /// control command (<c>AI_*</c>) or inline AutoLISP command/evaluation invocation syntax.
    /// </summary>
    public static bool IsBlockedExecuteCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        // Check for inline AutoLISP command/eval invocations such as `(command "AI_EDIT_GUARD")`.
        for (int i = 0; i < command.Length; i++)
        {
            if (command[i] != '(')
            {
                continue;
            }

            int j = i + 1;
            while (j < command.Length && (char.IsWhiteSpace(command[j]) || command[j] < 0x20 || (command[j] >= 0x7F && command[j] <= 0x9F)))
            {
                j++;
            }

            int start = j;
            while (j < command.Length && !char.IsWhiteSpace(command[j]) && Array.IndexOf(ExecuteTokenDelimiters, command[j]) < 0)
            {
                j++;
            }

            if (j > start)
            {
                ReadOnlySpan<char> form = command.AsSpan(start, j - start).TrimStart(ExecuteTokenTrimChars);
                if (form.StartsWith("c:ai_", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                foreach (string blockedForm in BlockedExecuteLispForms)
                {
                    if (form.Equals(blockedForm, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }

        // Scan every token across all whitespace, control-character, and AutoCAD delimiter boundaries.
        int idx = 0;
        while (idx < command.Length)
        {
            while (idx < command.Length && IsExecuteSeparator(command[idx]))
            {
                idx++;
            }

            int tokenStart = idx;
            while (idx < command.Length && !IsExecuteSeparator(command[idx]))
            {
                idx++;
            }

            if (idx <= tokenStart)
            {
                continue;
            }

            ReadOnlySpan<char> token = command.AsSpan(tokenStart, idx - tokenStart).TrimStart(ExecuteTokenTrimChars);
            if (token.StartsWith("AI_", StringComparison.OrdinalIgnoreCase) ||
                token.StartsWith("c:ai_", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsExecuteSeparator(char c) =>
        char.IsWhiteSpace(c) || c < 0x20 || (c >= 0x7F && c <= 0x9F) || Array.IndexOf(ExecuteTokenDelimiters, c) >= 0;

    /// <summary>
    /// Returns true only when a Gateway console command (<c>AI_*</c>) is invoked interactively
    /// from the AutoCAD command line (not from scripts, AutoLISP, or an in-flight <c>/execute</c> dispatch).
    /// </summary>
    public static bool IsInteractiveConsoleCommandAllowed(int cmdActive, bool lispEvaluating, bool executeInFlight) =>
        (cmdActive & (CommandLineState.ScriptActiveBit | CommandLineState.LispActiveBit)) == 0 &&
        !lispEvaluating &&
        !executeInFlight;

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

    /// <summary>
    /// Returns true when <paramref name="name"/> is allowlisted for drawing-scoped mutation while
    /// Restricted Mode is active.
    /// </summary>
    public static bool IsAllowedRestrictedModeSystemVariable(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || IsBlockedSystemVariable(name))
        {
            return false;
        }

        string trimmed = name.Trim().TrimStart('_', '.');
        return RestrictedModeAllowedSystemVariables.Contains(trimmed) ||
            trimmed.StartsWith("DIM", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Evaluates denylist, UNC/control-character string filtering, and Restricted Mode allowlisting
    /// for <c>POST /sysvar</c>.
    /// </summary>
    public static GuardDecision EvaluateSetSystemVariableGuard(
        string? name,
        bool restrictedModeEnabled,
        string? stringValue = null)
    {
        if (IsBlockedSystemVariable(name))
        {
            return GuardDecision.Deny(
                "forbidden",
                $"Modifying security-sensitive system variable '{name}' is blocked.");
        }

        if (stringValue is not null)
        {
            if (HasControlChars(stringValue))
            {
                return GuardDecision.Deny(
                    "forbidden",
                    $"System variable '{name}' value cannot contain control characters.");
            }

            string trimmedValue = stringValue.TrimStart();
            if (trimmedValue.StartsWith(@"\\", StringComparison.Ordinal) ||
                trimmedValue.StartsWith("//", StringComparison.Ordinal) ||
                trimmedValue.StartsWith(@"\/", StringComparison.Ordinal) ||
                trimmedValue.StartsWith(@"/\", StringComparison.Ordinal))
            {
                return GuardDecision.Deny(
                    "forbidden",
                    $"UNC or device-prefixed path values are blocked for system variable '{name}'.");
            }
        }

        if (restrictedModeEnabled && !IsAllowedRestrictedModeSystemVariable(name))
        {
            return GuardDecision.Deny(
                "restricted_mode",
                $"Modifying system variable '{name}' is disabled while Restricted Mode is active. Only drawing-scoped drafting variables are permitted.");
        }

        return GuardDecision.Allow;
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
        if (string.IsNullOrWhiteSpace(plotStyle) || HasControlChars(plotStyle))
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
            if (c is '~' or '?' or '\\' or '/' or ':' or '"' or '<' or '>' or '|' or '*' or ';' or ',' or '=' or '`')
            {
                return false;
            }

            if (!allowSpaces && char.IsWhiteSpace(c))
            {
                return false;
            }
        }

        int dotIdx = trimmed.IndexOf('.');
        string stem = (dotIdx >= 0 ? trimmed[..dotIdx] : trimmed).TrimEnd(' ');
        if (ReservedDeviceNames.Contains(stem))
        {
            return false;
        }

        string ext = GetWindowsExtension(trimmed);
        return string.Equals(ext, ".ctb", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(ext, ".stb", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns true when <paramref name="plotDevice"/> is a safe local plotter configuration (<c>.pc3</c>)
    /// or local printer name without UNC prefixes, path separators, drive specifiers, traversal, wildcards,
    /// control characters, or reserved Windows device names.
    /// </summary>
    /// <param name="plotDevice">Plotter configuration or local printer name.</param>
    public static bool IsSafePlotDeviceName(string? plotDevice)
    {
        if (string.IsNullOrWhiteSpace(plotDevice))
        {
            return false;
        }

        string trimmed = plotDevice.Trim();
        if (trimmed.Length > 255 || trimmed == "." || trimmed.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (char c in trimmed)
        {
            if (c < 0x20 ||
                (c >= 0x7F && c <= 0x9F) ||
                c is '~' or '?' or '\\' or '/' or ':' or '"' or '<' or '>' or '|' or '*' or ';' or ',' or '=' or '`')
            {
                return false;
            }
        }

        int dotIdx = trimmed.IndexOf('.');
        string stem = (dotIdx >= 0 ? trimmed[..dotIdx] : trimmed).Trim();
        if (ReservedDeviceNames.Contains(stem))
        {
            return false;
        }

        return true;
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
    /// Validates that a hatch <paramref name="scale"/> is safe for <paramref name="pattern"/> and the
    /// boundary dimensions (<paramref name="extentWidth"/> by <paramref name="extentHeight"/>),
    /// preventing ultra-dense pattern evaluations from freezing AutoCAD's single-threaded UI loop.
    /// </summary>
    /// <param name="pattern">Hatch pattern name (for example <c>SOLID</c> or <c>ANSI31</c>).</param>
    /// <param name="scale">Requested pattern scale factor.</param>
    /// <param name="extentWidth">Non-negative horizontal span of the hatch boundary.</param>
    /// <param name="extentHeight">Non-negative vertical span of the hatch boundary.</param>
    /// <param name="error">Human-readable rejection reason when returning <see langword="false"/>.</param>
    public static bool IsSafeHatchScale(
        string? pattern,
        double scale,
        double extentWidth,
        double extentHeight,
        out string? error)
    {
        if (!double.IsFinite(scale) || scale <= 0)
        {
            error = "Hatch scale must be a finite number greater than zero.";
            return false;
        }

        if (string.Equals(pattern?.Trim(), "SOLID", StringComparison.OrdinalIgnoreCase))
        {
            error = null;
            return true;
        }

        if (scale < MinHatchScale)
        {
            error = $"Hatch scale {scale.ToString("G", CultureInfo.InvariantCulture)} is below the minimum safe scale ({MinHatchScale.ToString("G", CultureInfo.InvariantCulture)}) for non-SOLID patterns.";
            return false;
        }

        if (!double.IsFinite(extentWidth) || !double.IsFinite(extentHeight) || extentWidth < 0 || extentHeight < 0)
        {
            error = "Hatch boundary extents must be finite non-negative dimensions.";
            return false;
        }

        double maxExtent = Math.Max(extentWidth, extentHeight);
        if (maxExtent > 0)
        {
            double ratio = maxExtent / scale;
            if (!double.IsFinite(ratio) || ratio > MaxHatchExtentToScaleRatio)
            {
                error = $"Hatch pattern density (extent {maxExtent.ToString("G4", CultureInfo.InvariantCulture)} / scale {scale.ToString("G4", CultureInfo.InvariantCulture)}) exceeds the safe maximum ratio ({MaxHatchExtentToScaleRatio.ToString("G", CultureInfo.InvariantCulture)}).";
                return false;
            }
        }

        error = null;
        return true;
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

        if (HasControlChars(path))
        {
            error = "File path contains invalid or control characters.";
            return false;
        }

        string trimmed = path.Trim();
        foreach (char c in trimmed)
        {
            if (c is '"' or '<' or '>' or '|' or '*' or '?')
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
            if (seg == ".")
            {
                continue;
            }

            if (seg == ".." || seg.EndsWith('.') || seg.EndsWith(' '))
            {
                error = "Path traversal ('..') or trailing-dot/space segments are not permitted.";
                return false;
            }

            int dotIdx = seg.IndexOf('.');
            string stem = (dotIdx >= 0 ? seg[..dotIdx] : seg).TrimEnd(' ');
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
        if (!isWinDriveAbs)
        {
            error = "File path must be an absolute local Windows path (for example C:\\folder\\file).";
            return false;
        }

        string drivePrefix = $"{trimmed[0]}:\\";
        string[] rawSegments = trimmed[3..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        List<string> normalizedSegments = new(rawSegments.Length);
        foreach (string seg in rawSegments)
        {
            if (seg == ".")
            {
                continue;
            }

            normalizedSegments.Add(seg);
        }

        normalized = normalizedSegments.Count == 0
            ? drivePrefix
            : drivePrefix + string.Join('\\', normalizedSegments);

        if (allowedExtensions is { Length: > 0 })
        {
            string fileName = normalizedSegments.Count > 0 ? normalizedSegments[^1] : string.Empty;
            string ext = GetWindowsExtension(fileName);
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

    private static string GetWindowsExtension(string fileName)
    {
        int dotIdx = fileName.LastIndexOf('.');
        if (dotIdx <= 0)
        {
            return string.Empty;
        }

        for (int i = 0; i < dotIdx; i++)
        {
            if (fileName[i] != '.')
            {
                return fileName[dotIdx..];
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// Walks every ancestor directory and leaf component of <paramref name="fullPath"/> and rejects
    /// symbolic links, NTFS junctions (<see cref="FileAttributes.ReparsePoint"/>), or mapped network drives.
    /// </summary>
    /// <param name="fullPath">Absolute local path to inspect.</param>
    /// <param name="error">Human-readable rejection reason on failure.</param>
    /// <param name="driveTypeResolver">Optional drive-type resolver override for deterministic unit testing.</param>
    public static bool TryEnsureNoReparsePoints(
        string? fullPath,
        out string? error,
        Func<string, DriveType>? driveTypeResolver = null)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return true;
        }

        string trimmed = fullPath.Trim();
        string? root = Path.GetPathRoot(trimmed);
        if (string.IsNullOrEmpty(root) &&
            trimmed.Length >= 3 &&
            char.IsAsciiLetter(trimmed[0]) &&
            trimmed[1] == ':' &&
            trimmed[2] is '\\' or '/')
        {
            root = $"{trimmed[0]}:\\";
        }

        if (!string.IsNullOrEmpty(root) && (driveTypeResolver is not null || OperatingSystem.IsWindows()))
        {
            try
            {
                DriveType driveType = driveTypeResolver is not null
                    ? driveTypeResolver(root)
                    : new DriveInfo(root).DriveType;
                if (driveType == DriveType.Network)
                {
                    error = $"Mapped network drives are not permitted for path '{fullPath}'.";
                    return false;
                }
            }
            catch (ArgumentException)
            {
                // Ignore non-drive roots when probing drive type.
            }
            catch (IOException)
            {
                // Drive root unavailable; continue inspecting path components.
            }
            catch (UnauthorizedAccessException)
            {
                error = $"Access denied inspecting drive root for path '{fullPath}'.";
                return false;
            }
        }

        // Collect path components lexically from leaf to root, then probe top-down so a
        // descendant beneath an ancestor symlink/junction is never dereferenced.
        var components = new List<string>();
        string current = trimmed;
        if (string.IsNullOrEmpty(root) || !string.Equals(current, root, StringComparison.OrdinalIgnoreCase))
        {
            current = current.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        while (!string.IsNullOrEmpty(current))
        {
            components.Add(current);
            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            current = parent;
        }

        for (int i = components.Count - 1; i >= 0; i--)
        {
            string component = components[i];
            if (IsReparsePointOrSymlink(component, out bool accessDenied))
            {
                error = $"Symbolic links and NTFS junctions are not permitted along path '{fullPath}'.";
                return false;
            }

            if (accessDenied)
            {
                error = $"Access denied inspecting path component '{component}' along '{fullPath}'.";
                return false;
            }
        }

        return true;
    }

    private static bool IsReparsePointOrSymlink(string path, out bool accessDenied)
    {
        accessDenied = false;

        try
        {
            FileAttributes attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }
        }
        catch (FileNotFoundException)
        {
            // Component does not exist, or on POSIX may be a dangling symbolic link.
        }
        catch (DirectoryNotFoundException)
        {
            // Ancestor directory does not exist yet.
        }
        catch (UnauthorizedAccessException)
        {
            accessDenied = true;
            return false;
        }
        catch (IOException)
        {
            // Fall through to LinkTarget probe for broken junctions or special reparse points.
        }

        try
        {
            if (new FileInfo(path).LinkTarget is not null)
            {
                return true;
            }
        }
        catch (FileNotFoundException)
        {
        }
        catch (DirectoryNotFoundException)
        {
        }
        catch (UnauthorizedAccessException)
        {
            accessDenied = true;
            return false;
        }
        catch (IOException)
        {
        }

        return false;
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
                    "Directory creation (create_directories=true) on save is disabled while Restricted Mode is active. Run AI_RESTRICTED_MODE in AutoCAD or set AUTOCAD_GATEWAY_RESTRICTED_MODE=0 to enable.");
            }
        }

        if (editGuardEnabled && !isManaged)
        {
            if (isInPlace)
            {
                return GuardDecision.Deny(
                    "edit_guard",
                    "Drawing is protected by Edit Guard. Run AI_ALLOW_EDIT in AutoCAD or save a copy to a new 'file_path'.");
            }

            if (bakAndRename)
            {
                return GuardDecision.Deny(
                    "edit_guard",
                    "Rebinding an unmanaged drawing via bak_and_rename=true is protected by Edit Guard. Run AI_ALLOW_EDIT in AutoCAD or pass bak_and_rename=false.");
            }

            if (existed && overwrite)
            {
                return GuardDecision.Deny(
                    "edit_guard",
                    "Overwriting an existing file from an unmanaged drawing requires running AI_ALLOW_EDIT in AutoCAD.");
            }

            if (createDirectories)
            {
                return GuardDecision.Deny(
                    "edit_guard",
                    "Creating directories (create_directories=true) from an unmanaged drawing requires running AI_ALLOW_EDIT in AutoCAD.");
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
                "Command cancellation (/session/cancel) is disabled while Restricted Mode is active. Run AI_RESTRICTED_MODE in AutoCAD or set AUTOCAD_GATEWAY_RESTRICTED_MODE=0 to enable.");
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
                "Drawing is protected by Edit Guard. Run AI_ALLOW_EDIT in AutoCAD before cancelling commands on it.");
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
                    "Opening drawings writable (read_only=false) is disabled while Restricted Mode is active. Run AI_RESTRICTED_MODE in AutoCAD or set AUTOCAD_GATEWAY_RESTRICTED_MODE=0 to enable.");
            }

            if (hasActiveDocument && !isSameDocument && !activeIsManaged)
            {
                return GuardDecision.Deny(
                    "restricted_mode",
                    "Switching MDI focus away from an unmanaged drawing is disabled while Restricted Mode is active. Run AI_RESTRICTED_MODE in AutoCAD or set AUTOCAD_GATEWAY_RESTRICTED_MODE=0 to enable.");
            }

            if (alreadyOpen && !targetIsManaged)
            {
                return GuardDecision.Deny(
                    "restricted_mode",
                    "Activating an unmanaged drawing is disabled while Restricted Mode is active. Run AI_RESTRICTED_MODE in AutoCAD or set AUTOCAD_GATEWAY_RESTRICTED_MODE=0 to enable.");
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
                    "Current active drawing is protected by Edit Guard. Run AI_ALLOW_EDIT in AutoCAD before switching MDI focus away from it.");
            }

            if (alreadyOpen && !targetIsManaged)
            {
                return GuardDecision.Deny(
                    "edit_guard",
                    "Target drawing is protected by Edit Guard. Run AI_ALLOW_EDIT in AutoCAD before activating it via automation.");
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
                    "Switching MDI focus away from an unmanaged drawing is disabled while Restricted Mode is active. Run AI_RESTRICTED_MODE in AutoCAD or set AUTOCAD_GATEWAY_RESTRICTED_MODE=0 to enable.");
            }

            if (!targetIsManaged)
            {
                return GuardDecision.Deny(
                    "restricted_mode",
                    "Activating an unmanaged drawing is disabled while Restricted Mode is active. Run AI_RESTRICTED_MODE in AutoCAD or set AUTOCAD_GATEWAY_RESTRICTED_MODE=0 to enable.");
            }
        }

        if (editGuardEnabled)
        {
            if (hasActiveDocument && !isSameDocument && !activeIsManaged)
            {
                return GuardDecision.Deny(
                    "edit_guard",
                    "Current active drawing is protected by Edit Guard. Run AI_ALLOW_EDIT in AutoCAD before switching MDI focus away from it.");
            }

            if (!targetIsManaged)
            {
                return GuardDecision.Deny(
                    "edit_guard",
                    "Target drawing is protected by Edit Guard. Run AI_ALLOW_EDIT in AutoCAD before activating it via automation.");
            }
        }

        return GuardDecision.Allow;
    }

    /// <summary>
    /// Evaluates Edit Guard and restricted mode rules for <c>POST /documents/close</c>.
    /// </summary>
    public static GuardDecision EvaluateCloseDocumentGuard(
        bool editGuardEnabled,
        bool restrictedModeEnabled,
        bool isManaged)
    {
        if (restrictedModeEnabled && !isManaged)
        {
            return GuardDecision.Deny(
                "restricted_mode",
                "Closing an unmanaged drawing is disabled while Restricted Mode is active. Run AI_RESTRICTED_MODE in AutoCAD or set AUTOCAD_GATEWAY_RESTRICTED_MODE=0 to enable.");
        }

        if (editGuardEnabled && !isManaged)
        {
            return GuardDecision.Deny(
                "edit_guard",
                "Drawing is protected by Edit Guard. Run AI_ALLOW_EDIT in AutoCAD before closing via automation, or create a new drawing with new_drawing.");
        }

        return GuardDecision.Allow;
    }

    /// <summary>
    /// Evaluates restricted mode rules for <c>POST /plotting/pdf</c>.
    /// </summary>
    public static GuardDecision EvaluatePlotPdfGuard(
        bool restrictedModeEnabled,
        bool createDirectories)
    {
        if (restrictedModeEnabled && createDirectories)
        {
            return GuardDecision.Deny(
                "restricted_mode",
                "Directory creation (create_directories=true) on PDF export is disabled while Restricted Mode is active. Run AI_RESTRICTED_MODE in AutoCAD or set AUTOCAD_GATEWAY_RESTRICTED_MODE=0 to enable.");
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
