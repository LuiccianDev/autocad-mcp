using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Autodesk.AutoCAD.DatabaseServices;
using AutoCAD.Gateway.Contracts;
using AutoCAD.Gateway.Core;

namespace AutoCAD.Gateway.Services;

/// <summary>
/// Native ObjectARX entity creation, modification, transformation, deletion,
/// and single-transaction batch execution service.
/// </summary>
public static class EntityService
{
    /// <summary>Creates a single native entity inside one <c>Acad.Write</c> transaction.</summary>
    /// <param name="body">JSON specification with entity <c>type</c>, geometry coordinates, and layer/color metadata.</param>
    /// <returns>Serialized JSON confirmation including created handle and document revision.</returns>
    /// <exception cref="AcadGatewayException">Thrown when geometry parameters, symbol names, or Edit Guard state are invalid.</exception>
    public static Task<string> CreateAsync(string body) =>
        DatabaseHelpers.WriteEnvelopeAsync(body, (ctx, root) => new
        {
            status = "success",
            ok = true,
            handle = CreateEntityInTransaction(ctx.Db, ctx.Tr, root, DatabaseHelpers.GetStringOpt(root, "type")),
            document = ctx.Doc.Name,
            revision = ctx.Session.Revision,
        });

    /// <summary>Modifies properties or coordinates of an existing entity identified by hexadecimal handle.</summary>
    /// <param name="body">JSON payload containing <c>handle</c> and updated entity fields.</param>
    /// <returns>Serialized JSON confirmation including handle and document revision.</returns>
    /// <exception cref="AcadGatewayException">Thrown when the handle is missing/invalid or property values are out of range.</exception>
    public static Task<string> ModifyAsync(string body) =>
        DatabaseHelpers.WriteEnvelopeAsync(body, (ctx, root) => new
        {
            status = "success",
            ok = true,
            handle = EntityModifier.ModifyEntityInTransaction(ctx.Db, ctx.Tr, root),
            document = ctx.Doc.Name,
            revision = ctx.Session.Revision,
        });

    /// <summary>Applies a geometric transform (move, rotate, scale, copy, mirror) to one or more handles atomically.</summary>
    /// <param name="body">JSON payload containing handles, <c>operation</c>, and transform parameters.</param>
    /// <returns>Serialized JSON summary with affected handles and document revision.</returns>
    /// <exception cref="AcadGatewayException">Thrown when operation parameters or handles are invalid.</exception>
    public static Task<string> TransformAsync(string body) =>
        DatabaseHelpers.WriteEnvelopeAsync(body, (ctx, root) =>
        {
            List<string> handles = EntityTransformer.TransformEntitiesInTransaction(ctx.Db, ctx.Tr, root);
            return new
            {
                status = "success",
                ok = true,
                count = handles.Count,
                handles,
                document = ctx.Doc.Name,
                revision = ctx.Session.Revision,
            };
        });

    /// <summary>Erases one or more entities identified by hexadecimal handle in one transaction.</summary>
    /// <param name="body">JSON payload containing hexadecimal <c>handles</c> to erase.</param>
    /// <returns>Serialized JSON summary with deleted handle count, handles, and revision.</returns>
    /// <exception cref="AcadGatewayException">Thrown when any handle is invalid or non-erasable.</exception>
    public static Task<string> DeleteAsync(string body) =>
        DatabaseHelpers.WriteEnvelopeAsync(body, (ctx, root) =>
        {
            List<string> deleted = EntityTransformer.DeleteEntitiesInTransaction(ctx.Db, ctx.Tr, root);
            return new
            {
                status = "success",
                ok = true,
                deleted_count = deleted.Count,
                handles = deleted,
                document = ctx.Doc.Name,
                revision = ctx.Session.Revision,
            };
        });

    /// <summary>
    /// Executes up to <see cref="SecurityPolicy.MaxBatchOperations"/> layer and entity mutations inside one
    /// <c>Acad.Write</c> transaction. When <c>rollback_on_error</c> is true (default), any error rolls back
    /// the entire batch atomically; when false, inputs are validated before database writes and failed items
    /// are recorded individually without aborting succeeded items.
    /// </summary>
    /// <param name="body">JSON batch payload with <c>operations</c> array and optional <c>rollback_on_error</c>/<c>default_layer</c>.</param>
    /// <returns>Serialized JSON batch report including per-item results and optional partial failure detail.</returns>
    /// <exception cref="AcadGatewayException">Thrown when batch limits fail or an item fails under strict atomic rollback.</exception>
    public static Task<string> BatchAsync(string body)
    {
        JsonElement root = DatabaseHelpers.ParseJsonObject(body);
        if (!root.TryGetProperty("operations", out JsonElement opsEl) || opsEl.ValueKind != JsonValueKind.Array)
        {
            throw new AcadGatewayException("bad_argument", "'operations' must be an array of batch operation objects.");
        }

        int count = opsEl.GetArrayLength();
        if (count == 0 || count > SecurityPolicy.MaxBatchOperations)
        {
            throw new AcadGatewayException(
                "bad_argument",
                $"'operations' must contain between 1 and {SecurityPolicy.MaxBatchOperations} items (got {count}).");
        }

        long cumulativeVertices = 0;
        foreach (JsonElement opSpec in opsEl.EnumerateArray())
        {
            cumulativeVertices += CountOperationVertices(opSpec);
            if (cumulativeVertices > SecurityPolicy.MaxGeometryVertices)
            {
                throw new AcadGatewayException(
                    "bad_argument",
                    $"Batch operations exceeded cumulative vertex budget of {SecurityPolicy.MaxGeometryVertices} vertices.");
            }
        }

        bool rollbackOnError = DatabaseHelpers.GetBoolOpt(root, "rollback_on_error") ?? true;
        string? documentName = DatabaseHelpers.GetStringOpt(root, "document");
        long? expectedRevision = DatabaseHelpers.GetLongOpt(root, "expected_revision");
        string defaultLayer = DatabaseHelpers.GetStringOpt(root, "default_layer") ?? "0";
        if (!SecurityPolicy.IsValidSymbolName(defaultLayer))
        {
            throw new AcadGatewayException("bad_argument", $"Invalid default layer name '{defaultLayer}'.");
        }

        HashSet<string>? batchLayerLinetypes = CollectBatchLayerLinetypes(opsEl);

        return Acad.Write(ctx =>
        {
            if (batchLayerLinetypes is not null && batchLayerLinetypes.Count > 0)
            {
                LayerService.PreloadLinetypes(ctx.Db, batchLayerLinetypes);
            }

            var tableCache = new TransactionTableCache(ctx.Db, ctx.Tr);
            var results = new List<object>(count);
            var handles = new List<string>();
            int succeeded = 0;
            int failed = 0;
            int index = 0;

            foreach (JsonElement opSpec in opsEl.EnumerateArray())
            {
                if (opSpec.ValueKind != JsonValueKind.Object)
                {
                    if (rollbackOnError)
                    {
                        throw new AcadGatewayException("bad_argument", $"Operation at index {index} must be a JSON object.");
                    }

                    failed++;
                    results.Add(new { index, ok = false, error_code = "bad_argument", error = "Operation must be a JSON object." });
                    index++;
                    continue;
                }

                int remainingHandleBudget = SecurityPolicy.MaxGeometryVertices - handles.Count;

                if (rollbackOnError)
                {
                    (object opResult, List<string>? itemHandles) = ExecuteBatchItem(
                        ctx.Db,
                        ctx.Tr,
                        opSpec,
                        defaultLayer,
                        tableCache,
                        remainingHandleBudget);
                    if (itemHandles is not null)
                    {
                        if (handles.Count + itemHandles.Count > SecurityPolicy.MaxGeometryVertices)
                        {
                            throw new AcadGatewayException(
                                "bad_argument",
                                $"Batch operations exceeded cumulative limit of {SecurityPolicy.MaxGeometryVertices} handles.");
                        }

                        handles.AddRange(itemHandles);
                    }

                    succeeded++;
                    results.Add(new { index, ok = true, result = opResult });
                }
                else
                {
                    try
                    {
                        (object opResult, List<string>? itemHandles) = ExecuteBatchItem(
                            ctx.Db,
                            ctx.Tr,
                            opSpec,
                            defaultLayer,
                            tableCache,
                            remainingHandleBudget);
                        if (itemHandles is not null)
                        {
                            if (handles.Count + itemHandles.Count > SecurityPolicy.MaxGeometryVertices)
                            {
                                throw new AcadGatewayException(
                                    "bad_argument",
                                    $"Batch operations exceeded cumulative limit of {SecurityPolicy.MaxGeometryVertices} handles.");
                            }

                            handles.AddRange(itemHandles);
                        }

                        succeeded++;
                        results.Add(new { index, ok = true, result = opResult });
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        string errCode = ex is AcadGatewayException age ? age.Code : "autocad_error";
                        results.Add(new { index, ok = false, error_code = errCode, error = ex.Message });
                    }
                }

                index++;
            }

            string status = failed == 0 ? "success" : (succeeded == 0 ? "error" : "partial_error");
            string batchErrCode = succeeded == 0 ? "batch_failed" : "batch_partial_error";
            ToolError? errObj = failed > 0
                ? new ToolError(batchErrCode, $"{failed} of {count} batch operations failed.")
                : null;
            return JsonSerializer.Serialize(new
            {
                status,
                ok = failed == 0,
                rolled_back = false,
                succeeded,
                failed,
                handles,
                results,
                error = errObj,
                document = ctx.Doc.Name,
                revision = ctx.Session.Revision,
            }, GatewayProtocol.WireJsonOptions);
        }, documentName: documentName, expectedRevision: expectedRevision);
    }

    internal static string CreateEntityInTransaction(
        Database db,
        Transaction tr,
        JsonElement spec,
        string? explicitType,
        string fallbackLayer = "0",
        BlockTableRecord? targetSpace = null,
        TransactionTableCache? cache = null) =>
        EntityBuilder.CreateEntityInTransaction(db, tr, spec, explicitType, fallbackLayer, targetSpace, cache);

    private static HashSet<string>? CollectBatchLayerLinetypes(JsonElement opsEl)
    {
        HashSet<string>? linetypes = null;
        foreach (JsonElement opSpec in opsEl.EnumerateArray())
        {
            if (opSpec.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string rawOp = GetBatchOpName(opSpec);
            if (rawOp is not ("create_layer" or "layer_create" or "set_layer_state" or "layer_state"))
            {
                continue;
            }

            if (opSpec.TryGetProperty("linetype", out JsonElement ltEl) && ltEl.ValueKind == JsonValueKind.String)
            {
                string? lt = ltEl.GetString();
                if (!string.IsNullOrWhiteSpace(lt))
                {
                    linetypes ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    linetypes.Add(lt.Trim());
                }
            }
        }

        return linetypes;
    }

    private static string GetBatchOpName(JsonElement opSpec)
    {
        if (opSpec.TryGetProperty("op", out JsonElement el) && el.ValueKind == JsonValueKind.String)
        {
            return (el.GetString() ?? string.Empty).Trim().ToLowerInvariant();
        }

        if (opSpec.TryGetProperty("operation", out el) && el.ValueKind == JsonValueKind.String)
        {
            return (el.GetString() ?? string.Empty).Trim().ToLowerInvariant();
        }

        if (opSpec.TryGetProperty("type", out el) && el.ValueKind == JsonValueKind.String)
        {
            return (el.GetString() ?? string.Empty).Trim().ToLowerInvariant();
        }

        return string.Empty;
    }

    private static void EnsureHandleBudget(int remainingHandleBudget, int needed)
    {
        if (needed > remainingHandleBudget)
        {
            throw new AcadGatewayException(
                "bad_argument",
                $"Batch operations exceeded cumulative limit of {SecurityPolicy.MaxGeometryVertices} handles.");
        }
    }

    private static (object Result, List<string>? Handles) ExecuteBatchItem(
        Database db,
        Transaction tr,
        JsonElement opSpec,
        string defaultLayer,
        TransactionTableCache tableCache,
        int remainingHandleBudget)
    {
        string rawOp = (DatabaseHelpers.GetStringOpt(opSpec, "op")
            ?? DatabaseHelpers.GetStringOpt(opSpec, "operation")
            ?? DatabaseHelpers.GetStringOpt(opSpec, "type")
            ?? string.Empty).Trim().ToLowerInvariant();

        switch (rawOp)
        {
            case "create_layer":
            case "layer_create":
            {
                string layerName = DatabaseHelpers.GetRequiredString(opSpec, "name");
                LayerService.ApplyLayerUpsert(db, tr, opSpec, layerName, tableCache);
                return (new { op = "create_layer", layer = layerName }, null);
            }

            case "set_layer_state":
            case "layer_state":
            {
                string layerName = DatabaseHelpers.GetRequiredString(opSpec, "name");
                LayerService.ApplyLayerState(db, tr, opSpec, layerName, tableCache);
                return (new { op = "set_layer_state", layer = layerName }, null);
            }

            case "modify":
            {
                EnsureHandleBudget(remainingHandleBudget, 1);
                string h = EntityModifier.ModifyEntityInTransaction(db, tr, opSpec, tableCache);
                return (new { op = "modify", handle = h }, [h]);
            }

            case "transform":
            {
                List<string> transformed = EntityTransformer.TransformEntitiesInTransaction(db, tr, opSpec, tableCache, remainingHandleBudget);
                return (new { op = "transform", handles = transformed }, transformed);
            }

            case "delete":
            case "erase":
            {
                List<string> deleted = EntityTransformer.DeleteEntitiesInTransaction(db, tr, opSpec, remainingHandleBudget);
                return (new { op = "delete", handles = deleted }, deleted);
            }

            case "create":
            {
                EnsureHandleBudget(remainingHandleBudget, 1);
                string entityType = DatabaseHelpers.GetRequiredString(opSpec, "type");
                string h = CreateEntityInTransaction(db, tr, opSpec, entityType, defaultLayer, cache: tableCache);
                return (new { op = "create", handle = h }, [h]);
            }

            default:
            {
                EnsureHandleBudget(remainingHandleBudget, 1);
                string h = CreateEntityInTransaction(db, tr, opSpec, rawOp, defaultLayer, cache: tableCache);
                return (new { op = "create", type = rawOp, handle = h }, [h]);
            }
        }
    }

    internal static int CountOperationVertices(JsonElement opSpec)
    {
        if (opSpec.ValueKind != JsonValueKind.Object)
        {
            return 0;
        }

        if (opSpec.TryGetProperty("points", out JsonElement ptsEl) && ptsEl.ValueKind == JsonValueKind.Array)
        {
            return ptsEl.GetArrayLength();
        }

        string rawType = (DatabaseHelpers.GetStringOpt(opSpec, "type")
            ?? DatabaseHelpers.GetStringOpt(opSpec, "op")
            ?? DatabaseHelpers.GetStringOpt(opSpec, "operation")
            ?? string.Empty).Trim().ToLowerInvariant();

        return rawType switch
        {
            "rectangle" or "rect" => 4,
            "line" => 2,
            _ => 0,
        };
    }
}
