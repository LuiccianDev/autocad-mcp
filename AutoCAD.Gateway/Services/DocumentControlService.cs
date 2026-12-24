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

    /// <summary>
    /// Cancels any active command on the active document via <c>Ctrl+C</c> and reports updated command-line state.
    /// Returns in a single main-thread hop without sending escape characters when the editor is already idle.
    /// </summary>
    public static async Task<string> CancelCommandAsync(string? body = null)
    {
        if (DocumentSessionManager.RestrictedExecutionEnabled)
        {
            GuardDecision restrictedDecision = SecurityPolicy.EvaluateCancelCommandGuard(
                DocumentSessionManager.EditGuardEnabled,
                restrictedModeEnabled: true,
                isManaged: false,
                isReadOnly: false);
            if (!restrictedDecision.Allowed)
            {
                throw new AcadGatewayException(restrictedDecision.ErrorCode!, restrictedDecision.ErrorMessage!);
            }
        }

        string? documentName = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            JsonElement root = DatabaseHelpers.ParseJsonObject(body);
            documentName = DatabaseHelpers.GetStringOpt(root, "document");
        }

        var (docName, active, names, wasIdle) = await MainThread.InvokeAsync(() =>
        {
            Document doc = Acad.ActiveDocument;
            Acad.EnsureActiveDocument(doc, documentName, "cancel_command");
            DocumentSession session = DocumentSessionManager.GetOrCreate(doc);
            Acad.ValidateWritable(doc, session, requireIdle: false);

            var (cmdActive, cmdNames) = Acad.ReadCommandState();
            if (cmdActive == 0 && doc.Editor.IsQuiescent)
            {
                return (doc.Name, cmdActive, cmdNames, true);
            }
            doc.SendStringToExecute("\x03\x03", true, false, false);
            return (doc.Name, cmdActive, cmdNames, false);
        }).ConfigureAwait(false);

        if (!wasIdle)
        {
            // Allow AutoCAD one command-loop pass to process the queued ^C^C before sampling CMDACTIVE.
            await Task.Delay(50).ConfigureAwait(false);
            (active, names) = await MainThread.InvokeAsync(Acad.ReadCommandState).ConfigureAwait(false);
        }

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

    /// <summary>
    /// Revokes Edit Guard management on an open document over HTTP (<c>allow=false</c>).
    /// Unlocking a drawing (<c>allow=true</c>) is restricted to the local AutoCAD console command <c>AI_ALLOW_EDIT</c>.
    /// </summary>
    public static Task<string> AllowEditDocumentAsync(string body)
    {
        JsonElement root = string.IsNullOrWhiteSpace(body) ? default : DatabaseHelpers.ParseJsonObject(body);
        string? documentName = root.ValueKind == JsonValueKind.Object ? DatabaseHelpers.GetStringOpt(root, "document") : null;
        bool allow = root.ValueKind == JsonValueKind.Object ? (DatabaseHelpers.GetBoolOpt(root, "allow") ?? true) : true;

        if (allow)
        {
            throw new AcadGatewayException(
                "edit_guard_console_only",
                "Enabling Edit Guard write access over HTTP is disabled. Run AI_ALLOW_EDIT in AutoCAD or create a new drawing with new_drawing.");
        }

        return MainThread.InvokeAsync(() =>
        {
            Document doc = Acad.ResolveDocument(documentName);
            DocumentSession session = DocumentSessionManager.GetOrCreate(doc, markManaged: false);
            session.IsManaged = false;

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
            Document? currentActive = AcApp.DocumentManager.MdiActiveDocument;
            if (currentActive is not null)
            {
                Acad.EnsureQuiescent(currentActive);
            }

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
        bool? requestedReadOnly = DatabaseHelpers.GetBoolOpt(root, "read_only");
        bool readOnly = SecurityPolicy.ResolveOpenReadOnly(
            requestedReadOnly,
            DocumentSessionManager.EditGuardEnabled,
            DocumentSessionManager.RestrictedExecutionEnabled);

        if (DocumentSessionManager.RestrictedExecutionEnabled && !readOnly)
        {
            GuardDecision restrictedModeDecision = SecurityPolicy.EvaluateOpenDrawingGuard(
                DocumentSessionManager.EditGuardEnabled,
                restrictedModeEnabled: true,
                effectiveReadOnly: false,
                hasActiveDocument: false,
                activeIsManaged: true,
                alreadyOpen: false,
                targetIsManaged: false,
                isSameDocument: false);
            if (!restrictedModeDecision.Allowed)
            {
                throw new AcadGatewayException(restrictedModeDecision.ErrorCode!, restrictedModeDecision.ErrorMessage!);
            }
        }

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
            Document? currentActive = AcApp.DocumentManager.MdiActiveDocument;
            Document? alreadyOpen = DocumentSessionManager.FindOpenDocument(normalized);
            bool hasActive = currentActive is not null;
            bool activeIsManaged = currentActive is null || DocumentSessionManager.GetOrCreate(currentActive).IsManaged;
            bool targetIsManaged = alreadyOpen is not null && DocumentSessionManager.GetOrCreate(alreadyOpen).IsManaged;
            bool isSameDocument = alreadyOpen is not null && ReferenceEquals(currentActive, alreadyOpen);

            GuardDecision openDecision = SecurityPolicy.EvaluateOpenDrawingGuard(
                DocumentSessionManager.EditGuardEnabled,
                DocumentSessionManager.RestrictedExecutionEnabled,
                readOnly,
                hasActive,
                activeIsManaged,
                alreadyOpen is not null,
                targetIsManaged,
                isSameDocument);
            if (!openDecision.Allowed)
            {
                throw new AcadGatewayException(openDecision.ErrorCode!, openDecision.ErrorMessage!);
            }

            if (currentActive is not null)
            {
                Acad.EnsureQuiescent(currentActive);
            }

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
            Document? currentActive = AcApp.DocumentManager.MdiActiveDocument;
            Document doc = Acad.ResolveDocument(targetName);
            DocumentSession session = DocumentSessionManager.GetOrCreate(doc);
            bool hasActive = currentActive is not null;
            bool activeIsManaged = currentActive is null || DocumentSessionManager.GetOrCreate(currentActive).IsManaged;
            bool isSameDocument = ReferenceEquals(currentActive, doc);

            GuardDecision focusDecision = SecurityPolicy.EvaluateDocumentFocusGuard(
                DocumentSessionManager.EditGuardEnabled,
                DocumentSessionManager.RestrictedExecutionEnabled,
                hasActive,
                activeIsManaged,
                session.IsManaged,
                isSameDocument);
            if (!focusDecision.Allowed)
            {
                throw new AcadGatewayException(focusDecision.ErrorCode!, focusDecision.ErrorMessage!);
            }

            if (currentActive is not null)
            {
                Acad.EnsureQuiescent(currentActive);
            }

            AcApp.DocumentManager.MdiActiveDocument = doc;
            DocumentSessionManager.ObserveActiveDocument(doc.Name);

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
        bool overwrite = root.ValueKind == JsonValueKind.Object && (DatabaseHelpers.GetBoolOpt(root, "overwrite") ?? false);

        if (!string.IsNullOrWhiteSpace(saveAsPath))
        {
            if (!SecurityPolicy.ValidateLocalFilePath(saveAsPath, out string validatedSavePath, out string? pathErr, ".dwg"))
            {
                throw new AcadGatewayException("invalid_path", pathErr ?? "Invalid 'save_as' drawing path.");
            }

            DatabaseHelpers.EnsureNoReparsePoints(validatedSavePath);
            DatabaseHelpers.EnsureNoReparsePoints(Path.ChangeExtension(validatedSavePath, ".bak"));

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
            GuardDecision closeDecision = SecurityPolicy.EvaluateCloseDocumentGuard(
                DocumentSessionManager.EditGuardEnabled,
                DocumentSessionManager.RestrictedExecutionEnabled,
                session.IsManaged);
            if (!closeDecision.Allowed)
            {
                throw new AcadGatewayException(closeDecision.ErrorCode!, closeDecision.ErrorMessage!);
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

                Document? conflict = DocumentSessionManager.FindOpenDocument(destination);
                if (conflict is not null && !ReferenceEquals(conflict, doc))
                {
                    throw new AcadGatewayException(
                        "busy",
                        $"Target path '{destination}' is already open in another AutoCAD document window.");
                }

                DatabaseHelpers.EnsureNoReparsePoints(destination);
                DatabaseHelpers.EnsureNoReparsePoints(Path.ChangeExtension(destination, ".bak"));

                if (File.Exists(destination) && !overwrite)
                {
                    throw new AcadGatewayException(
                        "already_exists",
                        $"File '{destination}' already exists. Pass overwrite=true to replace it.");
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

    /// <summary>
    /// Sets an AutoCAD system variable on the active MDI document while blocking security-sensitive variables
    /// and enforcing Edit Guard protection.
    /// </summary>
    public static Task<string> SetSystemVariableAsync(string body)
    {
        JsonElement root = DatabaseHelpers.ParseJsonObject(body);
        string name = DatabaseHelpers.GetRequiredString(root, "name");
        if (!SecurityPolicy.IsValidSymbolName(name))
        {
            throw new AcadGatewayException("bad_argument", $"Invalid system variable name '{name}'.");
        }

        GuardDecision sysvarPreGuard = SecurityPolicy.EvaluateSetSystemVariableGuard(
            name,
            DocumentSessionManager.RestrictedExecutionEnabled);
        if (!sysvarPreGuard.Allowed)
        {
            throw new AcadGatewayException(sysvarPreGuard.ErrorCode!, sysvarPreGuard.ErrorMessage!);
        }

        if (!root.TryGetProperty("value", out JsonElement valEl) || valEl.ValueKind == JsonValueKind.Null)
        {
            throw new AcadGatewayException("bad_argument", "Parameter 'value' is required.");
        }

        string? documentName = DatabaseHelpers.GetStringOpt(root, "document");

        return Acad.RunOnDocumentAsync((doc, _) =>
        {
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
                GuardDecision sysvarPostGuard = SecurityPolicy.EvaluateSetSystemVariableGuard(
                    name,
                    DocumentSessionManager.RestrictedExecutionEnabled,
                    coerced as string);
                if (!sysvarPostGuard.Allowed)
                {
                    throw new AcadGatewayException(sysvarPostGuard.ErrorCode!, sysvarPostGuard.ErrorMessage!);
                }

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

            return JsonSerializer.Serialize(new
            {
                status = "success",
                ok = true,
                name = name.ToUpperInvariant(),
                value = ConvertSysVarForJson(AcApp.GetSystemVariable(name)),
                document = doc.Name,
            }, GatewayProtocol.WireJsonOptions);
        }, write: true, requireIdle: true, documentName: documentName);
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

    private sealed record SavePreflight(
        string SessionId,
        string PrevDocName,
        string TargetPath,
        bool IsInPlace,
        bool EditGuardBlocked);

    /// <summary>
    /// Saves the active or target drawing in place or to a validated local <c>.dwg</c> path via <c>Database.SaveAs</c>.
    /// </summary>
    public static async Task<string> SaveDrawingAsync(string body)
    {
        JsonElement root = string.IsNullOrWhiteSpace(body) ? default : DatabaseHelpers.ParseJsonObject(body);
        string? rawFilePath = root.ValueKind == JsonValueKind.Object
            ? (DatabaseHelpers.GetStringOpt(root, "file_path") ?? DatabaseHelpers.GetStringOpt(root, "save_as"))
            : null;
        bool overwrite = root.ValueKind == JsonValueKind.Object && (DatabaseHelpers.GetBoolOpt(root, "overwrite") ?? false);
        string? rawVersion = root.ValueKind == JsonValueKind.Object ? DatabaseHelpers.GetStringOpt(root, "dwg_version") : null;
        bool? requestedBakAndRename = root.ValueKind == JsonValueKind.Object ? DatabaseHelpers.GetBoolOpt(root, "bak_and_rename") : null;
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
            DatabaseHelpers.EnsureNoReparsePoints(Path.ChangeExtension(normPath, ".bak"));
            validatedPath = normPath;
        }

        DwgVersion dwgVersion = MapDwgVersion(canonicalVersion);

        // Phase 1 (UI thread): validate document state, revision, Edit Guard, read-only, and open-document conflicts.
        SavePreflight preflight = await Acad.RunOnDocumentAsync((doc, session) =>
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
            bool effectiveBakAndRename = SecurityPolicy.ResolveSaveBakAndRename(requestedBakAndRename, isInPlace);
            bool existed = File.Exists(targetPath);

            GuardDecision saveDecision = SecurityPolicy.EvaluateSaveDocumentGuard(
                DocumentSessionManager.EditGuardEnabled,
                DocumentSessionManager.RestrictedExecutionEnabled,
                session.IsManaged,
                doc.IsReadOnly,
                isInPlace,
                effectiveBakAndRename,
                existed,
                overwrite,
                createDirectories);
            if (!saveDecision.Allowed)
            {
                throw new AcadGatewayException(saveDecision.ErrorCode!, saveDecision.ErrorMessage!);
            }

            if (!isInPlace)
            {
                Document? conflict = DocumentSessionManager.FindOpenDocument(targetPath);
                if (conflict is not null && !ReferenceEquals(conflict, doc))
                {
                    throw new AcadGatewayException(
                        "busy",
                        $"Target path '{targetPath}' is already open in another AutoCAD document window.");
                }
            }

            return new SavePreflight(
                session.Id,
                prevDocName,
                targetPath,
                isInPlace,
                DocumentSessionManager.EditGuardEnabled && !session.IsManaged);
        }, write: false, requireIdle: false, expectedRevision: null, documentName: documentName).ConfigureAwait(false);

        // Phase 2 (background thread): run synchronous filesystem probes and deferred directory creation off the UI thread.
        SaveTargetProbeResult probe = await Task.Run(() => GatewayIoHelpers.PrepareSaveTarget(
            preflight.TargetPath,
            preflight.IsInPlace,
            overwrite,
            preflight.EditGuardBlocked,
            createDirectories,
            path =>
            {
                DatabaseHelpers.EnsureNoReparsePoints(path);
                DatabaseHelpers.EnsureNoReparsePoints(Path.ChangeExtension(path, ".bak"));
            })).ConfigureAwait(false);

        if (!probe.Succeeded)
        {
            throw new AcadGatewayException(probe.ErrorCode!, probe.ErrorMessage!);
        }

        // Phase 3 (UI thread): re-verify quiescence, revision, and guards, then execute Database.SaveAs.
        (string savedDocName, long savedRevision) = await Acad.RunOnDocumentAsync((doc, session) =>
        {
            Acad.EnsureQuiescent(doc);
            Acad.CheckRevision(session, expectedRevision);

            if (preflight.IsInPlace)
            {
                if (DocumentSessionManager.EditGuardEnabled && !session.IsManaged)
                {
                    throw new AcadGatewayException(
                        "edit_guard",
                        $"Drawing '{preflight.PrevDocName}' is protected by Edit Guard. Run AI_ALLOW_EDIT in AutoCAD or save a copy to a new 'file_path'.");
                }

                if (doc.IsReadOnly)
                {
                    throw new AcadGatewayException(
                        "read_only",
                        $"Drawing '{preflight.PrevDocName}' is open read-only. Provide a new 'file_path' to save a copy.");
                }
            }
            else
            {
                Document? conflict = DocumentSessionManager.FindOpenDocument(preflight.TargetPath);
                if (conflict is not null && !ReferenceEquals(conflict, doc))
                {
                    throw new AcadGatewayException(
                        "busy",
                        $"Target path '{preflight.TargetPath}' is already open in another AutoCAD document window.");
                }

                if (probe.Existed && overwrite && DocumentSessionManager.EditGuardEnabled && !session.IsManaged)
                {
                    throw new AcadGatewayException(
                        "edit_guard",
                        $"Overwriting '{preflight.TargetPath}' from an unmanaged drawing requires running AI_ALLOW_EDIT in AutoCAD.");
                }
            }

            if (probe.Existed && !overwrite)
            {
                throw new AcadGatewayException(
                    "already_exists",
                    $"File '{preflight.TargetPath}' already exists. Pass overwrite=true to replace it.");
            }

            DatabaseHelpers.EnsureNoReparsePoints(preflight.TargetPath);
            DatabaseHelpers.EnsureNoReparsePoints(Path.ChangeExtension(preflight.TargetPath, ".bak"));

            bool effectiveBakAndRename = SecurityPolicy.ResolveSaveBakAndRename(requestedBakAndRename, preflight.IsInPlace);

            using DocumentLock docLock = doc.LockDocument();
            try
            {
                doc.Database.SaveAs(preflight.TargetPath, effectiveBakAndRename, dwgVersion, doc.Database.SecurityParameters);
            }
            catch (Autodesk.AutoCAD.Runtime.Exception ex)
            {
                throw new AcadGatewayException("autocad_error", $"Failed to save drawing to '{preflight.TargetPath}': {ex.Message} ({ex.ErrorStatus})");
            }
            catch (IOException ex)
            {
                throw new AcadGatewayException("invalid_path", $"I/O error saving '{preflight.TargetPath}': {ex.Message}");
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new AcadGatewayException("invalid_path", $"Access denied saving '{preflight.TargetPath}': {ex.Message}");
            }

            DocumentSessionManager.ObserveActiveDocument(AcApp.DocumentManager.MdiActiveDocument?.Name);
            return (doc.Name, session.Revision);
        }, write: false, requireIdle: false, expectedRevision: null, documentName: documentName ?? preflight.SessionId).ConfigureAwait(false);

        // Phase 4 (background thread): inspect final file size and serialize JSON payload off the UI thread.
        return await Task.Run(() =>
        {
            long sizeBytes = File.Exists(preflight.TargetPath) ? new FileInfo(preflight.TargetPath).Length : 0L;

            return JsonSerializer.Serialize(new
            {
                status = "success",
                ok = true,
                file_path = preflight.TargetPath,
                previous_document = preflight.PrevDocName,
                document = savedDocName,
                in_place = preflight.IsInPlace,
                overwritten = probe.Existed,
                dwg_version = canonicalVersion,
                file_size_bytes = sizeBytes,
                revision = savedRevision,
            }, GatewayProtocol.WireJsonOptions);
        }).ConfigureAwait(false);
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
