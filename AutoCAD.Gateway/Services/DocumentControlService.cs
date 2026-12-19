using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using AutoCAD.Gateway.Contracts;
using AutoCAD.Gateway.Core;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace AutoCAD.Gateway.Services;

/// <summary>
/// Manages AutoCAD multi-document lifecycle, command-line cancellation,
/// Edit Guard authorization, and safe system variable inspection/mutation.
/// </summary>
public static class DocumentControlService
{
    /// <summary>Lists all open AutoCAD documents with session IDs, revisions, and Edit Guard ownership.</summary>
    public static Task<string> ListDocumentsAsync()
    {
        return MainThread.InvokeAsync(() =>
        {
            Document? active = AcApp.DocumentManager.MdiActiveDocument;
            DocumentSessionManager.ObserveActiveDocument(active?.Name);
            var docs = new List<object>();

            foreach (Document doc in AcApp.DocumentManager)
            {
                DocumentSession session = DocumentSessionManager.GetOrCreate(doc);
                docs.Add(new
                {
                    session_id = session.Id,
                    name = doc.Name,
                    filename = Path.GetFileName(doc.Name),
                    is_active = ReferenceEquals(doc, active),
                    is_read_only = doc.IsReadOnly,
                    is_managed = session.IsManaged,
                    revision = session.Revision,
                });
            }

            return JsonSerializer.Serialize(new
            {
                status = "success",
                ok = true,
                edit_guard_enabled = DocumentSessionManager.EditGuardEnabled,
                count = docs.Count,
                documents = docs,
            }, GatewayProtocol.WireJsonOptions);
        });
    }

    /// <summary>Queues <c>Ctrl+C</c> cancellation sequences and reads updated command-line state after one idle yield.</summary>
    public static async Task<string> CancelCommandAsync()
    {
        string docName = await MainThread.InvokeAsync(() =>
        {
            Document doc = Acad.ActiveDocument;
            doc.SendStringToExecute("\x03\x03", true, false, false);
            return doc.Name;
        }).ConfigureAwait(false);

        // Allow AutoCAD one command-loop pass to process the queued ^C^C before sampling CMDACTIVE.
        await Task.Delay(50).ConfigureAwait(false);
        var (active, names) = await MainThread.InvokeAsync(Acad.ReadCommandState).ConfigureAwait(false);
        CommandLineState? cmdState = CommandLineState.FromSystemVariables(active, names);

        return JsonSerializer.Serialize(new
        {
            status = "success",
            ok = true,
            document = docName,
            message = "Cancellation signal processed.",
            command_state = cmdState?.State ?? "idle",
            pending_command = cmdState?.PendingCommand,
            cmd_active = active,
        }, GatewayProtocol.WireJsonOptions);
    }

    /// <summary>Marks an existing open document as managed so mutations succeed when Edit Guard is active.</summary>
    public static Task<string> AllowEditDocumentAsync(string body)
    {
        JsonElement root = string.IsNullOrWhiteSpace(body) ? default : DatabaseHelpers.ParseJsonObject(body);
        string? documentName = root.ValueKind == JsonValueKind.Object ? DatabaseHelpers.GetStringOpt(root, "document") : null;
        bool allow = root.ValueKind == JsonValueKind.Object ? (DatabaseHelpers.GetBoolOpt(root, "allow") ?? true) : true;

        return MainThread.InvokeAsync(() =>
        {
            Document doc = Acad.ResolveDocument(documentName);
            DocumentSession session = DocumentSessionManager.GetOrCreate(doc, markManaged: allow);
            if (!allow)
            {
                session.IsManaged = false;
            }

            return JsonSerializer.Serialize(new
            {
                status = "success",
                ok = true,
                session_id = session.Id,
                document = doc.Name,
                is_managed = session.IsManaged,
                edit_guard_enabled = DocumentSessionManager.EditGuardEnabled,
            }, GatewayProtocol.WireJsonOptions);
        });
    }

    /// <summary>Creates a new drawing document and marks it Gateway-managed so edits proceed under Edit Guard.</summary>
    public static Task<string> NewDrawingAsync(string body)
    {
        string? template = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            JsonElement root = DatabaseHelpers.ParseJsonObject(body);
            template = DatabaseHelpers.GetStringOpt(root, "template");
        }

        string resolvedTemplate = "acadiso.dwt";
        if (!string.IsNullOrWhiteSpace(template))
        {
            if (!SecurityPolicy.ValidateLocalFilePath(template, out string normTemplate, out string? pathErr, ".dwt"))
            {
                throw new AcadGatewayException("invalid_path", pathErr ?? "Invalid template path.");
            }

            DatabaseHelpers.EnsureNoReparsePoints(normTemplate);

            if (!File.Exists(normTemplate))
            {
                throw new AcadGatewayException("not_found", $"Template file not found: '{normTemplate}'.");
            }

            resolvedTemplate = normTemplate;
        }

        return MainThread.InvokeAsync(() =>
        {
            Document newDoc = AcApp.DocumentManager.Add(resolvedTemplate);
            AcApp.DocumentManager.MdiActiveDocument = newDoc;
            DocumentSessionManager.ObserveActiveDocument(newDoc.Name);
            DocumentSession session = DocumentSessionManager.GetOrCreate(newDoc, markManaged: true);

            return JsonSerializer.Serialize(new
            {
                status = "success",
                ok = true,
                session_id = session.Id,
                document = newDoc.Name,
                template = resolvedTemplate,
                is_managed = session.IsManaged,
                revision = session.Revision,
            }, GatewayProtocol.WireJsonOptions);
        });
    }

    /// <summary>Opens an existing <c>.dwg</c> file cleanly without automatically bypassing Edit Guard.</summary>
    public static Task<string> OpenDrawingAsync(string body)
    {
        JsonElement root = DatabaseHelpers.ParseJsonObject(body);
        string rawPath = DatabaseHelpers.GetRequiredString(root, "file_path");
        bool readOnly = DatabaseHelpers.GetBoolOpt(root, "read_only") ?? false;

        if (!SecurityPolicy.ValidateLocalFilePath(rawPath, out string normalized, out string? pathErr, ".dwg"))
        {
            throw new AcadGatewayException("invalid_path", pathErr ?? "Invalid drawing path.");
        }

        DatabaseHelpers.EnsureNoReparsePoints(normalized);

        if (!File.Exists(normalized))
        {
            throw new AcadGatewayException("not_found", $"Drawing file not found: '{normalized}'.");
        }

        return MainThread.InvokeAsync(() =>
        {
            Document? alreadyOpen = DocumentSessionManager.FindOpenDocument(normalized);
            Document target = alreadyOpen ?? AcApp.DocumentManager.Open(normalized, readOnly);
            AcApp.DocumentManager.MdiActiveDocument = target;
            DocumentSessionManager.ObserveActiveDocument(target.Name);
            DocumentSession session = DocumentSessionManager.GetOrCreate(target);

            return JsonSerializer.Serialize(new
            {
                status = "success",
                ok = true,
                already_open = alreadyOpen is not null,
                session_id = session.Id,
                document = target.Name,
                is_read_only = target.IsReadOnly,
                is_managed = session.IsManaged,
                revision = session.Revision,
            }, GatewayProtocol.WireJsonOptions);
        });
    }

    /// <summary>Switches AutoCAD's active MDI document by full path, unique filename, or session ID.</summary>
    public static Task<string> ActivateDocumentAsync(string body)
    {
        JsonElement root = DatabaseHelpers.ParseJsonObject(body);
        string targetName = DatabaseHelpers.GetRequiredString(root, "document");

        return MainThread.InvokeAsync(() =>
        {
            Document doc = Acad.ResolveDocument(targetName);
            AcApp.DocumentManager.MdiActiveDocument = doc;
            DocumentSessionManager.ObserveActiveDocument(doc.Name);
            DocumentSession session = DocumentSessionManager.GetOrCreate(doc);

            return JsonSerializer.Serialize(new
            {
                status = "success",
                ok = true,
                session_id = session.Id,
                document = doc.Name,
                is_read_only = doc.IsReadOnly,
                is_managed = session.IsManaged,
                revision = session.Revision,
            }, GatewayProtocol.WireJsonOptions);
        });
    }

    /// <summary>
    /// Closes an open drawing with Edit Guard, quiescence, and explicit save/discard confirmation.
    /// </summary>
    public static Task<string> CloseDocumentAsync(string body)
    {
        JsonElement root = string.IsNullOrWhiteSpace(body) ? default : DatabaseHelpers.ParseJsonObject(body);
        string? targetName = root.ValueKind == JsonValueKind.Object ? DatabaseHelpers.GetStringOpt(root, "document") : null;
        bool save = root.ValueKind == JsonValueKind.Object && (DatabaseHelpers.GetBoolOpt(root, "save") ?? false);
        bool discardChanges = root.ValueKind == JsonValueKind.Object && (DatabaseHelpers.GetBoolOpt(root, "discard_changes") ?? false);
        string? saveAsPath = root.ValueKind == JsonValueKind.Object ? DatabaseHelpers.GetStringOpt(root, "save_as") : null;

        if (!string.IsNullOrWhiteSpace(saveAsPath))
        {
            if (!SecurityPolicy.ValidateLocalFilePath(saveAsPath, out string validatedSavePath, out string? pathErr, ".dwg"))
            {
                throw new AcadGatewayException("invalid_path", pathErr ?? "Invalid 'save_as' drawing path.");
            }

            DatabaseHelpers.EnsureNoReparsePoints(validatedSavePath);

            saveAsPath = validatedSavePath;
            save = true;
        }

        if (save && discardChanges)
        {
            throw new AcadGatewayException("bad_argument", "Specify either 'save=true' or 'discard_changes=true', not both.");
        }

        return MainThread.InvokeAsync(() =>
        {
            Document doc = Acad.ResolveDocument(targetName);
            DocumentSession session = DocumentSessionManager.GetOrCreate(doc);
            if (DocumentSessionManager.EditGuardEnabled && !session.IsManaged)
            {
                throw new AcadGatewayException(
                    "edit_guard",
                    $"Drawing '{doc.Name}' is protected by Edit Guard. Call allow_edit_document before closing via automation.");
            }

            Acad.EnsureQuiescent(doc);
            string closedName = doc.Name;
            bool isActive = ReferenceEquals(doc, AcApp.DocumentManager.MdiActiveDocument);
            int dbmod = isActive ? Convert.ToInt32(AcApp.GetSystemVariable("DBMOD"), CultureInfo.InvariantCulture) : 1;

            if (!save && !discardChanges && dbmod != 0)
            {
                throw new AcadGatewayException(
                    "unsaved_changes",
                    $"Drawing '{closedName}' may have unsaved modifications. Pass save=true or discard_changes=true.");
            }

            if (save)
            {
                if (doc.IsReadOnly && string.IsNullOrWhiteSpace(saveAsPath))
                {
                    throw new AcadGatewayException("read_only", $"Drawing '{closedName}' is read-only. Supply 'save_as' or 'discard_changes=true'.");
                }

                string destination = !string.IsNullOrWhiteSpace(saveAsPath) ? saveAsPath : doc.Name;
                if (!Path.IsPathFullyQualified(destination))
                {
                    throw new AcadGatewayException(
                        "bad_argument",
                        $"Unsaved drawing '{closedName}' requires an explicit 'save_as' .dwg path to save before closing.");
                }

                doc.CloseAndSave(destination);
            }
            else
            {
                doc.CloseAndDiscard();
            }

            DocumentSessionManager.ObserveActiveDocument(AcApp.DocumentManager.MdiActiveDocument?.Name);

            return JsonSerializer.Serialize(new
            {
                status = "success",
                ok = true,
                closed_document = closedName,
                saved = save,
            }, GatewayProtocol.WireJsonOptions);
        });
    }

    /// <summary>Reads an AutoCAD system variable while blocking security-sensitive variables.</summary>
    public static Task<string> GetSystemVariableAsync(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            throw new AcadGatewayException("bad_query", "Query parameter 'name' is required.");
        }

        string name = rawName.Trim();
        if (!SecurityPolicy.IsValidSymbolName(name))
        {
            throw new AcadGatewayException("bad_query", $"Invalid system variable name '{name}'.");
        }

        if (SecurityPolicy.IsBlockedSystemVariable(name))
        {
            throw new AcadGatewayException("forbidden", $"Access to security-sensitive system variable '{name}' is blocked.");
        }

        return MainThread.InvokeAsync(() =>
        {
            object? value;
            try
            {
                value = AcApp.GetSystemVariable(name);
            }
            catch (Exception ex)
            {
                throw new AcadGatewayException("not_found", $"Unknown AutoCAD system variable '{name}'.", ex.Message);
            }

            return JsonSerializer.Serialize(new
            {
                status = "success",
                ok = true,
                name = name.ToUpperInvariant(),
                value = ConvertSysVarForJson(value),
            }, GatewayProtocol.WireJsonOptions);
        });
    }

    internal readonly record struct SysVarSnapshot(string Name, object? PreviousValue);

    internal readonly record struct SysVarWriteResult(string Name, object? PreviousValue, object? NewValue);

    /// <summary>
    /// Sets an AutoCAD system variable on the active MDI document while blocking security-sensitive variables
    /// and enforcing Edit Guard protection.
    /// </summary>
    public static Task<string> SetSystemVariableAsync(string body)
    {
        JsonElement root = DatabaseHelpers.ParseJsonObject(body);
        string name = DatabaseHelpers.GetRequiredString(root, "name");
        ValidateSystemVariableName(name, isWrite: true);

        if (!root.TryGetProperty("value", out JsonElement valEl) || valEl.ValueKind == JsonValueKind.Null)
        {
            throw new AcadGatewayException("bad_argument", "Parameter 'value' is required.");
        }

        string? documentName = DatabaseHelpers.GetStringOpt(root, "document");

        return Acad.RunOnDocumentAsync((doc, _) =>
        {
            SysVarWriteResult res = SetSystemVariableOnActiveDoc(doc, name, valEl);
            return JsonSerializer.Serialize(new
            {
                status = "success",
                ok = true,
                name = res.Name,
                value = res.NewValue,
                document = doc.Name,
            }, GatewayProtocol.WireJsonOptions);
        }, write: true, requireIdle: true, documentName: documentName);
    }

    /// <summary>
    /// Reads a batch of system variables via <c>MainThread.InvokeAsync</c> (when <c>names</c> is supplied)
    /// or writes a map of system variables (and optional <c>reset_ucs</c> to World UCS) on the active MDI document
    /// via <c>Acad.RunOnDocumentAsync</c> with snapshot-based rollback when <c>rollback_on_error</c> is true.
    /// </summary>
    public static Task<string> BatchSystemVariablesAsync(string body)
    {
        JsonElement root = DatabaseHelpers.ParseJsonObject(body);
        bool hasNames = root.TryGetProperty("names", out JsonElement namesEl) && namesEl.ValueKind != JsonValueKind.Null;
        bool hasValues = root.TryGetProperty("values", out JsonElement valuesEl) && valuesEl.ValueKind != JsonValueKind.Null;
        bool resetUcs = DatabaseHelpers.GetBoolOpt(root, "reset_ucs") ?? false;

        if (hasNames && (hasValues || resetUcs))
        {
            throw new AcadGatewayException("bad_argument", "Provide either 'names' (read mode) or 'values'/'reset_ucs' (write mode), not both.");
        }

        if (!hasNames && !hasValues && !resetUcs)
        {
            throw new AcadGatewayException("bad_argument", "Provide either 'names' (array of variable names to read) or 'values' (object of variable values to write) / 'reset_ucs'.");
        }

        if (hasNames)
        {
            return BatchReadSystemVariablesAsync(namesEl);
        }

        bool rollbackOnError = DatabaseHelpers.GetBoolOpt(root, "rollback_on_error") ?? true;
        string? documentName = DatabaseHelpers.GetStringOpt(root, "document");
        return BatchWriteSystemVariablesAsync(hasValues ? valuesEl : (JsonElement?)null, resetUcs, rollbackOnError, documentName);
    }

    private static Task<string> BatchReadSystemVariablesAsync(JsonElement namesEl)
    {
        if (namesEl.ValueKind != JsonValueKind.Array)
        {
            throw new AcadGatewayException("bad_argument", "'names' must be an array of system variable names.");
        }

        int count = namesEl.GetArrayLength();
        if (count == 0 || count > SecurityPolicy.MaxBatchOperations)
        {
            throw new AcadGatewayException(
                "bad_argument",
                $"'names' must contain between 1 and {SecurityPolicy.MaxBatchOperations} items (got {count}).");
        }

        var names = new List<string>(count);
        foreach (JsonElement item in namesEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                throw new AcadGatewayException("bad_argument", "Every entry in 'names' must be a non-empty string.");
            }

            string rawName = (item.GetString() ?? string.Empty).Trim();
            ValidateSystemVariableName(rawName, isWrite: false);
            names.Add(rawName);
        }

        return MainThread.InvokeAsync(() =>
        {
            var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            var results = new List<object>(count);
            int succeeded = 0;
            int failed = 0;

            foreach (string name in names)
            {
                string upper = name.ToUpperInvariant();
                try
                {
                    object? val = ConvertSysVarForJson(AcApp.GetSystemVariable(name));
                    values[upper] = val;
                    succeeded++;
                    results.Add(new { name = upper, ok = true, value = val });
                }
                catch (Exception ex)
                {
                    failed++;
                    results.Add(new
                    {
                        name = upper,
                        ok = false,
                        error_code = "not_found",
                        error = $"Unknown AutoCAD system variable '{name}': {ex.Message}",
                    });
                }
            }

            string status = failed == 0 ? "success" : (succeeded == 0 ? "error" : "partial_error");
            return JsonSerializer.Serialize(new
            {
                status,
                ok = failed == 0,
                mode = "read",
                count,
                succeeded,
                failed,
                values,
                results,
            }, GatewayProtocol.WireJsonOptions);
        });
    }

    private static Task<string> BatchWriteSystemVariablesAsync(
        JsonElement? valuesEl,
        bool resetUcs,
        bool rollbackOnError,
        string? documentName)
    {
        var entries = new List<(string Name, JsonElement Value)>();
        if (valuesEl.HasValue)
        {
            if (valuesEl.Value.ValueKind != JsonValueKind.Object)
            {
                throw new AcadGatewayException("bad_argument", "'values' must be a JSON object mapping variable names to values.");
            }

            foreach (JsonProperty prop in valuesEl.Value.EnumerateObject())
            {
                string name = prop.Name.Trim();
                ValidateSystemVariableName(name, isWrite: true);
                if (prop.Value.ValueKind == JsonValueKind.Null)
                {
                    throw new AcadGatewayException("bad_argument", $"System variable '{name}' value cannot be null.");
                }

                entries.Add((name, prop.Value.Clone()));
            }

            if (entries.Count > SecurityPolicy.MaxBatchOperations)
            {
                throw new AcadGatewayException(
                    "bad_argument",
                    $"'values' cannot exceed {SecurityPolicy.MaxBatchOperations} system variables (got {entries.Count}).");
            }
        }

        if (entries.Count == 0 && !resetUcs)
        {
            throw new AcadGatewayException("bad_argument", "'values' must contain at least one system variable when 'reset_ucs' is false.");
        }

        return Acad.RunOnDocumentAsync((doc, _) =>
        {
            if (!ReferenceEquals(doc, AcApp.DocumentManager.MdiActiveDocument))
            {
                throw new AcadGatewayException(
                    "bad_argument",
                    $"System variables can only be modified on the active drawing. Activate '{doc.Name}' first.");
            }

            var snapshots = new List<SysVarSnapshot>(entries.Count);
            var updatedValues = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            var results = new List<object>(entries.Count);
            int succeeded = 0;
            int failed = 0;
            bool ucsResetApplied = false;
            Autodesk.AutoCAD.Geometry.Matrix3d? previousUcs = null;

            try
            {
                foreach (var (name, valEl) in entries)
                {
                    if (rollbackOnError)
                    {
                        SysVarWriteResult res = SetSystemVariableOnActiveDoc(doc, name, valEl);
                        snapshots.Add(new SysVarSnapshot(res.Name, res.PreviousValue));
                        updatedValues[res.Name] = res.NewValue;
                        succeeded++;
                        results.Add(new { name = res.Name, ok = true, value = res.NewValue });
                    }
                    else
                    {
                        try
                        {
                            SysVarWriteResult res = SetSystemVariableOnActiveDoc(doc, name, valEl);
                            updatedValues[res.Name] = res.NewValue;
                            succeeded++;
                            results.Add(new { name = res.Name, ok = true, value = res.NewValue });
                        }
                        catch (AcadGatewayException ex)
                        {
                            failed++;
                            results.Add(new { name = name.ToUpperInvariant(), ok = false, error_code = ex.Code, error = ex.Message });
                        }
                        catch (Exception ex)
                        {
                            failed++;
                            results.Add(new { name = name.ToUpperInvariant(), ok = false, error_code = "autocad_error", error = ex.Message });
                        }
                    }
                }

                if (resetUcs)
                {
                    previousUcs = doc.Editor.CurrentUserCoordinateSystem;
                    doc.Editor.CurrentUserCoordinateSystem = Autodesk.AutoCAD.Geometry.Matrix3d.Identity;
                    ucsResetApplied = true;
                }
            }
            catch
            {
                if (rollbackOnError)
                {
                    if (ucsResetApplied && previousUcs.HasValue)
                    {
                        try
                        {
                            doc.Editor.CurrentUserCoordinateSystem = previousUcs.Value;
                        }
                        catch (Exception restoreUcsEx)
                        {
                            System.Diagnostics.Trace.TraceWarning("Best-effort UCS rollback failed: {0}", restoreUcsEx.Message);
                        }
                    }

                    RestoreSystemVariables(snapshots);
                }

                throw;
            }

            string status = failed == 0 ? "success" : (succeeded == 0 ? "error" : "partial_error");
            return JsonSerializer.Serialize(new
            {
                status,
                ok = failed == 0,
                mode = "write",
                rolled_back = false,
                ucs_reset = ucsResetApplied,
                count = entries.Count,
                succeeded,
                failed,
                values = updatedValues,
                results,
                document = doc.Name,
            }, GatewayProtocol.WireJsonOptions);
        }, write: true, requireIdle: true, documentName: documentName);
    }

    internal static void ValidateSystemVariableName(string name, bool isWrite)
    {
        if (!SecurityPolicy.IsValidSymbolName(name))
        {
            throw new AcadGatewayException("bad_argument", $"Invalid system variable name '{name}'.");
        }

        if (SecurityPolicy.IsBlockedSystemVariable(name))
        {
            string verb = isWrite ? "Modifying" : "Access to";
            throw new AcadGatewayException("forbidden", $"{verb} security-sensitive system variable '{name}' is blocked.");
        }
    }

    internal static SysVarWriteResult SetSystemVariableOnActiveDoc(
        Autodesk.AutoCAD.ApplicationServices.Document doc,
        string name,
        JsonElement valEl)
    {
        ValidateSystemVariableName(name, isWrite: true);
        if (valEl.ValueKind == JsonValueKind.Null)
        {
            throw new AcadGatewayException("bad_argument", $"Parameter 'value' for system variable '{name}' cannot be null.");
        }

        if (!ReferenceEquals(doc, AcApp.DocumentManager.MdiActiveDocument))
        {
            throw new AcadGatewayException(
                "bad_argument",
                $"System variable '{name}' can only be modified on the active drawing. Activate '{doc.Name}' first.");
        }

        object? current;
        try
        {
            current = AcApp.GetSystemVariable(name);
        }
        catch (Exception ex)
        {
            throw new AcadGatewayException("not_found", $"Unknown AutoCAD system variable '{name}'.", ex.Message);
        }

        try
        {
            object coerced = CoerceSysVarValue(name, valEl, current);
            AcApp.SetSystemVariable(name, coerced);
        }
        catch (AcadGatewayException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new AcadGatewayException("bad_argument", $"Could not set system variable '{name}': {ex.Message}");
        }

        return new SysVarWriteResult(
            name.ToUpperInvariant(),
            current,
            ConvertSysVarForJson(AcApp.GetSystemVariable(name)));
    }

    internal static void RestoreSystemVariables(IReadOnlyList<SysVarSnapshot> snapshots)
    {
        for (int i = snapshots.Count - 1; i >= 0; i--)
        {
            SysVarSnapshot snap = snapshots[i];
            if (snap.PreviousValue is null)
            {
                continue;
            }

            try
            {
                AcApp.SetSystemVariable(snap.Name, snap.PreviousValue);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning(
                    "Best-effort rollback of system variable '{0}' failed: {1}",
                    snap.Name,
                    ex.Message);
            }
        }
    }

    private static object? ConvertSysVarForJson(object? value) => value switch
    {
        null => null,
        Autodesk.AutoCAD.Geometry.Point2d p2 => new[] { p2.X, p2.Y },
        Autodesk.AutoCAD.Geometry.Point3d p3 => new[] { p3.X, p3.Y, p3.Z },
        double d => double.IsFinite(d) ? d : null,
        _ => value,
    };

    private static object CoerceSysVarValue(string name, JsonElement valEl, object? current)
    {
        if (current is string)
        {
            return valEl.ValueKind switch
            {
                JsonValueKind.String => valEl.GetString() ?? string.Empty,
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => valEl.GetRawText(),
                _ => throw new AcadGatewayException("bad_argument", $"Expected string value for system variable '{name}'."),
            };
        }

        if (valEl.ValueKind == JsonValueKind.String)
        {
            string sVal = (valEl.GetString() ?? string.Empty).Trim();
            if (current is short)
            {
                if (short.TryParse(sVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out short sParsed))
                {
                    return sParsed;
                }

                if (bool.TryParse(sVal, out bool bShort))
                {
                    return bShort ? (short)1 : (short)0;
                }
            }

            if (current is int)
            {
                if (int.TryParse(sVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iParsed))
                {
                    return iParsed;
                }

                if (bool.TryParse(sVal, out bool bInt))
                {
                    return bInt ? 1 : 0;
                }
            }

            if (current is double && double.TryParse(sVal, NumberStyles.Float, CultureInfo.InvariantCulture, out double dParsed) && double.IsFinite(dParsed))
            {
                return dParsed;
            }

            return valEl.GetString() ?? string.Empty;
        }

        if (valEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return valEl.GetBoolean() ? (short)1 : (short)0;
        }

        if (valEl.ValueKind == JsonValueKind.Number)
        {
            if (current is short && valEl.TryGetInt16(out short s))
            {
                return s;
            }

            if (current is int && valEl.TryGetInt32(out int i))
            {
                return i;
            }

            if (valEl.TryGetDouble(out double d) && double.IsFinite(d))
            {
                if (current is short)
                {
                    return Convert.ToInt16(d, CultureInfo.InvariantCulture);
                }

                if (current is int)
                {
                    return Convert.ToInt32(d, CultureInfo.InvariantCulture);
                }

                return d;
            }
        }

        throw new AcadGatewayException("bad_argument", $"Invalid value type for system variable '{name}'.");
    }

    /// <summary>
    /// Saves the active or target drawing in place or to a validated local <c>.dwg</c> path via <c>Database.SaveAs</c>.
    /// </summary>
    public static Task<string> SaveDrawingAsync(string body)
    {
        JsonElement root = string.IsNullOrWhiteSpace(body) ? default : DatabaseHelpers.ParseJsonObject(body);
        string? rawFilePath = root.ValueKind == JsonValueKind.Object
            ? (DatabaseHelpers.GetStringOpt(root, "file_path") ?? DatabaseHelpers.GetStringOpt(root, "save_as"))
            : null;
        bool overwrite = root.ValueKind == JsonValueKind.Object && (DatabaseHelpers.GetBoolOpt(root, "overwrite") ?? false);
        string? rawVersion = root.ValueKind == JsonValueKind.Object ? DatabaseHelpers.GetStringOpt(root, "dwg_version") : null;
        bool bakAndRename = root.ValueKind != JsonValueKind.Object || (DatabaseHelpers.GetBoolOpt(root, "bak_and_rename") ?? true);
        bool createDirectories = root.ValueKind == JsonValueKind.Object && (DatabaseHelpers.GetBoolOpt(root, "create_directories") ?? false);
        string? documentName = root.ValueKind == JsonValueKind.Object ? DatabaseHelpers.GetStringOpt(root, "document") : null;
        long? expectedRevision = root.ValueKind == JsonValueKind.Object ? DatabaseHelpers.GetLongOpt(root, "expected_revision") : null;

        if (!DwgVersionPolicy.TryParseDwgVersion(rawVersion, out string canonicalVersion, out string? versionErr))
        {
            throw new AcadGatewayException("bad_argument", versionErr ?? "Unsupported DWG version.");
        }

        string? validatedPath = null;
        if (!string.IsNullOrWhiteSpace(rawFilePath))
        {
            if (!SecurityPolicy.ValidateLocalFilePath(rawFilePath, out string normPath, out string? pathErr, ".dwg"))
            {
                throw new AcadGatewayException("invalid_path", pathErr ?? "Invalid .dwg output path.");
            }

            DatabaseHelpers.EnsureNoReparsePoints(normPath);
            validatedPath = normPath;
        }

        DwgVersion dwgVersion = MapDwgVersion(canonicalVersion);

        return Acad.RunOnDocumentAsync((doc, session) =>
        {
            Acad.EnsureQuiescent(doc);
            Acad.CheckRevision(session, expectedRevision);

            string prevDocName = doc.Name;
            string targetPath = !string.IsNullOrWhiteSpace(validatedPath) ? validatedPath : doc.Name;
            if (!Path.IsPathFullyQualified(targetPath))
            {
                throw new AcadGatewayException(
                    "bad_argument",
                    $"Drawing '{prevDocName}' has never been saved to disk; provide an explicit 'file_path' (.dwg).");
            }

            bool isInPlace = Path.IsPathFullyQualified(prevDocName) &&
                string.Equals(Path.GetFullPath(prevDocName), Path.GetFullPath(targetPath), StringComparison.OrdinalIgnoreCase);

            if (isInPlace)
            {
                if (DocumentSessionManager.EditGuardEnabled && !session.IsManaged)
                {
                    throw new AcadGatewayException(
                        "edit_guard",
                        $"Drawing '{prevDocName}' is protected by Edit Guard. Call allow_edit_document or save to a new 'file_path'.");
                }

                if (doc.IsReadOnly)
                {
                    throw new AcadGatewayException(
                        "read_only",
                        $"Drawing '{prevDocName}' is open read-only. Provide a new 'file_path' to save a copy.");
                }
            }
            else
            {
                Document? conflict = DocumentSessionManager.FindOpenDocument(targetPath);
                if (conflict is not null && !ReferenceEquals(conflict, doc))
                {
                    throw new AcadGatewayException(
                        "busy",
                        $"Target path '{targetPath}' is already open in another AutoCAD document window.");
                }
            }

            bool existed = File.Exists(targetPath);
            if (!isInPlace && existed && !overwrite)
            {
                throw new AcadGatewayException(
                    "already_exists",
                    $"File '{targetPath}' already exists. Pass overwrite=true to replace it.");
            }

            if (existed && overwrite && DocumentSessionManager.EditGuardEnabled && !session.IsManaged)
            {
                throw new AcadGatewayException(
                    "edit_guard",
                    $"Overwriting '{targetPath}' from an unmanaged drawing requires allow_edit_document.");
            }

            // Defer directory creation until every document, Edit Guard, revision, and overwrite check succeeds.
            string? parent = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
            {
                if (!createDirectories)
                {
                    throw new AcadGatewayException(
                        "not_found",
                        $"Target directory '{parent}' does not exist. Pass create_directories=true to create it.");
                }

                Directory.CreateDirectory(parent);
                DatabaseHelpers.EnsureNoReparsePoints(targetPath);
            }

            using DocumentLock docLock = doc.LockDocument();
            try
            {
                doc.Database.SaveAs(targetPath, isInPlace || bakAndRename, dwgVersion, doc.Database.SecurityParameters);
            }
            catch (Autodesk.AutoCAD.Runtime.Exception ex)
            {
                throw new AcadGatewayException("autocad_error", $"Failed to save drawing to '{targetPath}': {ex.Message} ({ex.ErrorStatus})");
            }
            catch (IOException ex)
            {
                throw new AcadGatewayException("invalid_path", $"I/O error saving '{targetPath}': {ex.Message}");
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new AcadGatewayException("invalid_path", $"Access denied saving '{targetPath}': {ex.Message}");
            }

            DocumentSessionManager.ObserveActiveDocument(AcApp.DocumentManager.MdiActiveDocument?.Name);
            long sizeBytes = File.Exists(targetPath) ? new FileInfo(targetPath).Length : 0L;

            return JsonSerializer.Serialize(new
            {
                status = "success",
                ok = true,
                file_path = targetPath,
                previous_document = prevDocName,
                document = doc.Name,
                in_place = isInPlace,
                overwritten = existed,
                dwg_version = canonicalVersion,
                file_size_bytes = sizeBytes,
                revision = session.Revision,
            }, GatewayProtocol.WireJsonOptions);
        }, write: false, requireIdle: false, expectedRevision: null, documentName: documentName);
    }

    private static DwgVersion MapDwgVersion(string canonicalVersion) => canonicalVersion switch
    {
        "current" => DwgVersion.Current,
        "AC1032" => DwgVersion.AC1032,
        "AC1027" => DwgVersion.AC1027,
        "AC1024" => DwgVersion.AC1024,
        "AC1021" => DwgVersion.AC1021,
        "AC1018" => DwgVersion.AC1800,
        "AC1015" => DwgVersion.AC1015,
        _ => throw new AcadGatewayException("bad_argument", $"Unsupported canonical DWG version '{canonicalVersion}'."),
    };

    /// <summary>
    /// Regenerates all viewports in the active drawing synchronously without requiring <c>Edit Guard</c>
    /// or <c>RESTRICTED_MODE=0</c>.
    /// </summary>
    public static Task<string> RegenAllAsync(string body)
    {
        string? documentName = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            JsonElement root = DatabaseHelpers.ParseJsonObject(body);
            documentName = DatabaseHelpers.GetStringOpt(root, "document");
        }

        return MainThread.InCommandContextAsync(() =>
        {
            Document doc = Acad.ActiveDocument;
            Acad.EnsureActiveDocument(doc, documentName, "regen_all");

            doc.Editor.Command("_.REGENALL");
            doc.Editor.Regen();
            DocumentSession session = DocumentSessionManager.GetOrCreate(doc);

            return JsonSerializer.Serialize(new
            {
                status = "success",
                ok = true,
                action = "regen_all",
                scope = "all_viewports",
                document = doc.Name,
                revision = session.Revision,
            }, GatewayProtocol.WireJsonOptions);
        }, preflight: () => Acad.EnsureQuiescent(Acad.ActiveDocument), timeoutMs: 30_000);
    }
}
