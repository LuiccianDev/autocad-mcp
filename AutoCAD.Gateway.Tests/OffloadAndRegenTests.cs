using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using AutoCAD.Gateway.Contracts;
using static AutoCAD.Gateway.Tests.TestAssert;

namespace AutoCAD.Gateway.Tests;

internal static class OffloadAndRegenTests
{
    public static Task RunAllAsync(Action<string, Action> run, Func<string, Func<Task>, Task> runAsync)
    {
        run("GatewayIoHelpers encodes PNG once to MemoryStream and enforces inline cap", TestScreenshotSinglePassAndInlineCap);
        run("PlottingPolicy.TryParseViewportRegen parses optional regen boolean and rejects non-booleans", TestViewportRegenParsing);
        run("GatewayIoHelpers.PrepareSaveTarget preserves error codes and defers directory creation", TestSaveTargetProbes);
        run("GatewayIoHelpers.PreparePlotTarget creates parent directory and reports busy on locked PDF", TestPlotTargetProbes);
        return Task.CompletedTask;
    }

    private static void TestScreenshotSinglePassAndInlineCap()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"acad_gw_screenshot_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            byte[] samplePng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4, 5, 6, 7, 8];

            // 1. inline = false: single-pass encode, file written, base64 omitted.
            int encodeCalls = 0;
            string pathNoInline = Path.Combine(tempDir, "capture_no_inline.png");
            string jsonNoInline = GatewayIoHelpers.WriteAndSerializeScreenshot(
                s =>
                {
                    encodeCalls++;
                    s.Write(samplePng);
                },
                pathNoInline,
                1920,
                1080,
                inline: false,
                maxInlineBytes: 64);

            AssertEqual(1, encodeCalls, "PNG encoder invoked exactly once when inline=false");
            AssertTrue(File.Exists(pathNoInline), "PNG file created on disk when inline=false");
            AssertTrue(File.ReadAllBytes(pathNoInline).AsSpan().SequenceEqual(samplePng), "Disk bytes match MemoryStream bytes");

            using (var doc = JsonDocument.Parse(jsonNoInline))
            {
                JsonElement root = doc.RootElement;
                AssertEqual("success", root.GetProperty("status").GetString(), "status is success");
                AssertTrue(root.GetProperty("ok").GetBoolean(), "ok is true");
                AssertEqual(1920, root.GetProperty("width").GetInt32(), "width preserved");
                AssertEqual(1080, root.GetProperty("height").GetInt32(), "height preserved");
                AssertEqual(pathNoInline.Replace('\\', '/'), root.GetProperty("file_path").GetString(), "file_path normalized");
                AssertTrue(!root.TryGetProperty("image_base64", out _) || root.GetProperty("image_base64").ValueKind == JsonValueKind.Null, "image_base64 omitted when inline=false");
                AssertTrue(!root.TryGetProperty("mime_type", out _) || root.GetProperty("mime_type").ValueKind == JsonValueKind.Null, "mime_type omitted when inline=false");
            }

            // 2. inline = true at exact cap: base64 encoded directly from MemoryStream.
            encodeCalls = 0;
            string pathAtCap = Path.Combine(tempDir, "capture_at_cap.png");
            string jsonAtCap = GatewayIoHelpers.WriteAndSerializeScreenshot(
                s =>
                {
                    encodeCalls++;
                    s.Write(samplePng);
                },
                pathAtCap,
                800,
                600,
                inline: true,
                maxInlineBytes: samplePng.Length);

            AssertEqual(1, encodeCalls, "PNG encoder invoked exactly once when inline=true");
            using (var doc = JsonDocument.Parse(jsonAtCap))
            {
                JsonElement root = doc.RootElement;
                AssertEqual("image/png", root.GetProperty("mime_type").GetString(), "mime_type set when within cap");
                AssertEqual(Convert.ToBase64String(samplePng), root.GetProperty("image_base64").GetString(), "image_base64 matches encoded PNG");
                AssertTrue(!root.TryGetProperty("inline_omitted_reason", out _) || root.GetProperty("inline_omitted_reason").ValueKind == JsonValueKind.Null, "inline_omitted_reason null within cap");
            }

            // 3. inline = true over cap: file written, base64 omitted with reason.
            encodeCalls = 0;
            string pathOverCap = Path.Combine(tempDir, "capture_over_cap.png");
            string jsonOverCap = GatewayIoHelpers.WriteAndSerializeScreenshot(
                s =>
                {
                    encodeCalls++;
                    s.Write(samplePng);
                },
                pathOverCap,
                800,
                600,
                inline: true,
                maxInlineBytes: samplePng.Length - 1);

            AssertEqual(1, encodeCalls, "PNG encoder invoked exactly once when over cap");
            AssertTrue(File.Exists(pathOverCap), "PNG file still written when over inline cap");
            using (var doc = JsonDocument.Parse(jsonOverCap))
            {
                JsonElement root = doc.RootElement;
                AssertTrue(!root.TryGetProperty("image_base64", out _) || root.GetProperty("image_base64").ValueKind == JsonValueKind.Null, "image_base64 omitted when over cap");
                AssertTrue(!root.TryGetProperty("mime_type", out _) || root.GetProperty("mime_type").ValueKind == JsonValueKind.Null, "mime_type omitted when over cap");
                string? reason = root.GetProperty("inline_omitted_reason").GetString();
                AssertTrue(reason is not null && reason.Contains("exceeds inline cap", StringComparison.Ordinal), "inline_omitted_reason explains cap");
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static void TestViewportRegenParsing()
    {
        using (var omitted = JsonDocument.Parse("""{"width":200,"height":150}"""))
        {
            AssertTrue(PlottingPolicy.TryParseViewportRegen(omitted.RootElement, out bool regen, out string? err), "Omitted regen parses");
            AssertTrue(!regen, "Omitted regen defaults to false");
            AssertEqual<string?>(null, err, "Omitted regen has no error");
        }

        using (var nullVal = JsonDocument.Parse("""{"regen":null}"""))
        {
            AssertTrue(PlottingPolicy.TryParseViewportRegen(nullVal.RootElement, out bool regen, out string? err), "Null regen parses");
            AssertTrue(!regen, "Null regen defaults to false");
            AssertEqual<string?>(null, err, "Null regen has no error");
        }

        using (var falseVal = JsonDocument.Parse("""{"regen":false}"""))
        {
            AssertTrue(PlottingPolicy.TryParseViewportRegen(falseVal.RootElement, out bool regen, out _), "Explicit false parses");
            AssertTrue(!regen, "Explicit false yields false");
        }

        using (var trueVal = JsonDocument.Parse("""{"regen":true}"""))
        {
            AssertTrue(PlottingPolicy.TryParseViewportRegen(trueVal.RootElement, out bool regen, out _), "Explicit true parses");
            AssertTrue(regen, "Explicit true yields true");
        }

        using (var stringVal = JsonDocument.Parse("""{"regen":"true"}"""))
        {
            AssertTrue(!PlottingPolicy.TryParseViewportRegen(stringVal.RootElement, out _, out string? err), "String regen rejected");
            AssertTrue(err is not null && err.Contains("JSON boolean", StringComparison.Ordinal), "String regen error mentions JSON boolean");
        }

        using (var numberVal = JsonDocument.Parse("""{"regen":1}"""))
        {
            AssertTrue(!PlottingPolicy.TryParseViewportRegen(numberVal.RootElement, out _, out string? err), "Numeric regen rejected");
            AssertTrue(err is not null && err.Contains("JSON boolean", StringComparison.Ordinal), "Numeric regen error mentions JSON boolean");
        }
    }

    private static void TestSaveTargetProbes()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"acad_gw_save_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string existingFile = Path.Combine(tempDir, "existing.dwg");
            File.WriteAllText(existingFile, "stub");

            // 1. Existing file with overwrite=false (not in-place) -> already_exists.
            SaveTargetProbeResult alreadyExists = GatewayIoHelpers.PrepareSaveTarget(
                existingFile,
                isInPlace: false,
                overwrite: false,
                editGuardBlocked: false,
                createDirectories: false);
            AssertTrue(!alreadyExists.Succeeded, "Existing file without overwrite fails");
            AssertEqual("already_exists", alreadyExists.ErrorCode, "Preserves already_exists error code");
            AssertTrue(alreadyExists.Existed, "Reports existed=true");

            // 2. Existing file with overwrite=true and Edit Guard blocked -> edit_guard.
            SaveTargetProbeResult editGuard = GatewayIoHelpers.PrepareSaveTarget(
                existingFile,
                isInPlace: false,
                overwrite: true,
                editGuardBlocked: true,
                createDirectories: false);
            AssertTrue(!editGuard.Succeeded, "Overwrite with edit guard fails");
            AssertEqual("edit_guard", editGuard.ErrorCode, "Preserves edit_guard error code");
            AssertTrue(
                editGuard.ErrorMessage is not null && editGuard.ErrorMessage.Contains("AI_ALLOW_EDIT", StringComparison.Ordinal),
                "Save edit_guard message points to AI_ALLOW_EDIT");

            // 3. Existing file with overwrite=true and managed -> succeeds.
            SaveTargetProbeResult overwriteOk = GatewayIoHelpers.PrepareSaveTarget(
                existingFile,
                isInPlace: false,
                overwrite: true,
                editGuardBlocked: false,
                createDirectories: false);
            AssertTrue(overwriteOk.Succeeded, "Overwrite when managed succeeds");
            AssertTrue(overwriteOk.Existed, "Overwrite reports existed=true");

            // 4. In-place save on existing file with overwrite=false -> succeeds.
            SaveTargetProbeResult inPlaceOk = GatewayIoHelpers.PrepareSaveTarget(
                existingFile,
                isInPlace: true,
                overwrite: false,
                editGuardBlocked: false,
                createDirectories: false);
            AssertTrue(inPlaceOk.Succeeded, "In-place save succeeds without overwrite flag");

            // 5. Missing parent directory with createDirectories=false -> not_found and directory not created.
            string missingDir = Path.Combine(tempDir, "nested", "dir");
            string missingTarget = Path.Combine(missingDir, "plan.dwg");
            SaveTargetProbeResult notFound = GatewayIoHelpers.PrepareSaveTarget(
                missingTarget,
                isInPlace: false,
                overwrite: false,
                editGuardBlocked: false,
                createDirectories: false);
            AssertTrue(!notFound.Succeeded, "Missing parent fails when createDirectories=false");
            AssertEqual("not_found", notFound.ErrorCode, "Preserves not_found error code");
            AssertTrue(!Directory.Exists(missingDir), "Does not create missing directory when createDirectories=false");

            // 6. Missing parent directory with createDirectories=true -> creates directory and invokes reparse validator before and after.
            int reparseChecks = 0;
            SaveTargetProbeResult created = GatewayIoHelpers.PrepareSaveTarget(
                missingTarget,
                isInPlace: false,
                overwrite: false,
                editGuardBlocked: false,
                createDirectories: true,
                validateReparsePoints: _ => reparseChecks++);
            AssertTrue(created.Succeeded, "Missing parent succeeds when createDirectories=true");
            AssertTrue(!created.Existed, "New file reports existed=false");
            AssertTrue(Directory.Exists(missingDir), "Creates missing parent directory");
            AssertEqual(2, reparseChecks, "Invokes reparse-point check both before and after creating directory");

            // 7. Failing pre-check aborts before creating missing parent directory.
            string blockedDir = Path.Combine(tempDir, "blocked_nested");
            string blockedTarget = Path.Combine(blockedDir, "plan.dwg");
            AssertThrows<InvalidOperationException>(
                () => GatewayIoHelpers.PrepareSaveTarget(
                    blockedTarget,
                    isInPlace: false,
                    overwrite: false,
                    editGuardBlocked: false,
                    createDirectories: true,
                    validateReparsePoints: _ => throw new InvalidOperationException("reparse blocked")),
                "Pre-create reparse check aborts PrepareSaveTarget");
            AssertTrue(!Directory.Exists(blockedDir), "Does not create directory when pre-check fails");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static void TestPlotTargetProbes()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"acad_gw_plot_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // 1. Missing parent directory with createDirectories=false returns not_found and does not create directory.
            string missingDir = Path.Combine(tempDir, "plots_missing");
            string nestedPdf = Path.Combine(missingDir, "sheet.pdf");
            PlotTargetProbeResult missing = GatewayIoHelpers.PreparePlotTarget(
                nestedPdf,
                overwrite: false,
                createDirectories: false);
            AssertTrue(!missing.Succeeded, "Plot probe fails when directory is missing and createDirectories=false");
            AssertEqual("not_found", missing.ErrorCode, "Preserves not_found error code");
            AssertTrue(!Directory.Exists(missingDir), "Does not create missing directory when createDirectories=false");

            // 2. Creates missing parent directory and runs reparse validation when createDirectories=true.
            bool reparseChecked = false;
            PlotTargetProbeResult created = GatewayIoHelpers.PreparePlotTarget(
                nestedPdf,
                overwrite: false,
                createDirectories: true,
                validateReparsePoints: _ => reparseChecked = true);
            AssertTrue(created.Succeeded, "Plot probe succeeds for new file in missing directory when createDirectories=true");
            AssertTrue(Directory.Exists(missingDir), "Plot probe creates parent directory when opted in");
            AssertTrue(reparseChecked, "Plot probe validates reparse points after creating directory");

            // 3. Existing PDF with overwrite=false returns already_exists.
            File.WriteAllText(nestedPdf, "%PDF-1.4");
            PlotTargetProbeResult exists = GatewayIoHelpers.PreparePlotTarget(
                nestedPdf,
                overwrite: false,
                createDirectories: false);
            AssertTrue(!exists.Succeeded, "Plot probe rejects existing PDF without overwrite=true");
            AssertEqual("already_exists", exists.ErrorCode, "Preserves already_exists error code");
            AssertTrue(exists.ErrorMessage is not null && exists.ErrorMessage.Contains("overwrite=true", StringComparison.Ordinal), "Mentions overwrite=true");

            // 4. Existing unlocked PDF with overwrite=true succeeds.
            PlotTargetProbeResult unlocked = GatewayIoHelpers.PreparePlotTarget(
                nestedPdf,
                overwrite: true,
                createDirectories: false);
            AssertTrue(unlocked.Succeeded, "Plot probe succeeds for unlocked existing PDF with overwrite=true");

            // 5. Existing exclusively locked PDF with overwrite=true returns busy.
            using (var holder = new FileStream(nestedPdf, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                PlotTargetProbeResult locked = GatewayIoHelpers.PreparePlotTarget(
                    nestedPdf,
                    overwrite: true,
                    createDirectories: false);
                AssertTrue(!locked.Succeeded, "Plot probe fails when PDF is locked");
                AssertEqual("busy", locked.ErrorCode, "Preserves busy error code on locked PDF");
                AssertTrue(locked.ErrorMessage is not null && locked.ErrorMessage.Contains("open in another application", StringComparison.Ordinal), "Preserves busy error message");
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
