using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Autodesk.AutoCAD.DatabaseServices;
using AutoCAD.Gateway.Contracts;
using AutoCAD.Gateway.Core;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Core.Application;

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
    /// the entire batch atomically; when false, each failed item is rolled back via an isolated sub-transaction.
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

        bool rollbackOnError = DatabaseHelpers.GetBoolOpt(root, "rollback_on_error") ?? true;
        string? documentName = DatabaseHelpers.GetStringOpt(root, "document");
        long? expectedRevision = DatabaseHelpers.GetLongOpt(root, "expected_revision");
        string defaultLayer = DatabaseHelpers.GetStringOpt(root, "default_layer") ?? "0";
        if (!SecurityPolicy.IsValidSymbolName(defaultLayer))
        {
            throw new AcadGatewayException("bad_argument", $"Invalid default layer name '{defaultLayer}'.");
        }

        Dictionary<int, (RasterImageService.ValidatedRasterRequest? Req, AcadGatewayException? Err)>? preValidatedRasters = null;
        int preIndex = 0;
        foreach (JsonElement opSpec in opsEl.EnumerateArray())
        {
            if (opSpec.ValueKind == JsonValueKind.Object)
            {
                string preOp = ResolveBatchOpName(opSpec);
                if (preOp == "insert_raster_image")
                {
                    preValidatedRasters ??= new Dictionary<int, (RasterImageService.ValidatedRasterRequest?, AcadGatewayException?)>();
                    try
                    {
                        RasterImageService.ValidatedRasterRequest req = RasterImageService.ValidateRasterImageRequest(opSpec);
                        preValidatedRasters[preIndex] = (req, null);
                    }
                    catch (AcadGatewayException ex)
                    {
                        if (rollbackOnError)
                        {
                            throw;
                        }

                        preValidatedRasters[preIndex] = (null, ex);
                    }
                }
            }

            preIndex++;
        }

        return Acad.Write(ctx =>
        {
            var results = new List<object>(count);
            var handles = new List<string>();
            var sysVarSnapshots = rollbackOnError ? new List<DocumentControlService.SysVarSnapshot>() : null;
            bool anyViewportCreated = false;
            int succeeded = 0;
            int failed = 0;
            int index = 0;

            try
            {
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

                    if (rollbackOnError)
                    {
                        object opResult = ExecuteBatchItem(
                            ctx.Doc,
                            ctx.Db,
                            ctx.Tr,
                            opSpec,
                            index,
                            defaultLayer,
                            handles,
                            preValidatedRasters,
                            sysVarSnapshots,
                            ref anyViewportCreated);
                        succeeded++;
                        results.Add(new { index, ok = true, result = opResult });
                    }
                    else
                    {
                        using Transaction subTr = ctx.Db.TransactionManager.StartTransaction();
                        try
                        {
                            object opResult = ExecuteBatchItem(
                                ctx.Doc,
                                ctx.Db,
                                subTr,
                                opSpec,
                                index,
                                defaultLayer,
                                handles,
                                preValidatedRasters,
                                null,
                                ref anyViewportCreated);
                            subTr.Commit();
                            succeeded++;
                            results.Add(new { index, ok = true, result = opResult });
                        }
                        catch (Exception ex)
                        {
                            subTr.Abort();
                            failed++;
                            string errCode = ex is AcadGatewayException age ? age.Code : "autocad_error";
                            results.Add(new { index, ok = false, error_code = errCode, error = ex.Message });
                        }
                    }

                    if (handles.Count > SecurityPolicy.MaxGeometryVertices)
                    {
                        throw new AcadGatewayException(
                            "bad_argument",
                            $"Batch operations exceeded cumulative limit of {SecurityPolicy.MaxGeometryVertices} handles.");
                    }

                    index++;
                }
            }
            catch
            {
                if (sysVarSnapshots is { Count: > 0 })
                {
                    DocumentControlService.RestoreSystemVariables(sysVarSnapshots);
                }

                throw;
            }

            if (anyViewportCreated && ReferenceEquals(ctx.Doc, AcApp.DocumentManager.MdiActiveDocument))
            {
                ctx.Doc.Editor.Regen();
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
        BlockTableRecord? targetSpace = null) =>
        EntityBuilder.CreateEntityInTransaction(db, tr, spec, explicitType, fallbackLayer, targetSpace);

    private static string ResolveBatchOpName(JsonElement opSpec) =>
        (DatabaseHelpers.GetStringOpt(opSpec, "op")
            ?? DatabaseHelpers.GetStringOpt(opSpec, "operation")
            ?? DatabaseHelpers.GetStringOpt(opSpec, "type")
            ?? string.Empty).Trim().ToLowerInvariant();

    private static object ExecuteBatchItem(
        Autodesk.AutoCAD.ApplicationServices.Document doc,
        Database db,
        Transaction tr,
        JsonElement opSpec,
        int itemIndex,
        string defaultLayer,
        List<string> createdOrAffectedHandles,
        Dictionary<int, (RasterImageService.ValidatedRasterRequest? Req, AcadGatewayException? Err)>? preValidatedRasters,
        List<DocumentControlService.SysVarSnapshot>? sysVarSnapshots,
        ref bool anyViewportCreated)
    {
        string rawOp = ResolveBatchOpName(opSpec);

        switch (rawOp)
        {
            case "create_layer":
            case "layer_create":
            {
                string layerName = DatabaseHelpers.GetRequiredString(opSpec, "name");
                LayerService.ApplyLayerUpsert(db, tr, opSpec, layerName);
                return new { op = "create_layer", layer = layerName };
            }

            case "set_layer_state":
            case "layer_state":
            {
                string layerName = DatabaseHelpers.GetRequiredString(opSpec, "name");
                LayerService.ApplyLayerState(db, tr, opSpec, layerName);
                return new { op = "set_layer_state", layer = layerName };
            }

            case "modify":
            {
                string h = EntityModifier.ModifyEntityInTransaction(db, tr, opSpec);
                createdOrAffectedHandles.Add(h);
                return new { op = "modify", handle = h };
            }

            case "transform":
            {
                var transformed = EntityTransformer.TransformEntitiesInTransaction(db, tr, opSpec);
                createdOrAffectedHandles.AddRange(transformed);
                return new { op = "transform", handles = transformed };
            }

            case "delete":
            case "erase":
            {
                var deleted = EntityTransformer.DeleteEntitiesInTransaction(db, tr, opSpec);
                createdOrAffectedHandles.AddRange(deleted);
                return new { op = "delete", handles = deleted };
            }

            case "create_dimension":
            {
                DraftingService.DimensionCreationResult dimRes = DraftingService.CreateDimensionInTransaction(db, tr, opSpec, defaultLayer);
                createdOrAffectedHandles.Add(dimRes.Handle);
                return new
                {
                    op = "create_dimension",
                    handle = dimRes.Handle,
                    type = dimRes.DimType,
                    space = dimRes.Space,
                    dim_style = dimRes.DimStyle,
                };
            }

            case "create_mleader":
            {
                string mlHandle = DraftingService.CreateMLeaderInTransaction(db, tr, opSpec, defaultLayer);
                createdOrAffectedHandles.Add(mlHandle);
                return new { op = "create_mleader", handle = mlHandle };
            }

            case "create_hatch":
            {
                DraftingService.HatchCreationResult hatchRes = DraftingService.CreateHatchInTransaction(db, tr, opSpec, defaultLayer);
                createdOrAffectedHandles.Add(hatchRes.Handle);
                return new
                {
                    op = "create_hatch",
                    handle = hatchRes.Handle,
                    pattern = hatchRes.Pattern,
                    associative = hatchRes.Associative,
                };
            }

            case "create_table":
            {
                DraftingService.TableCreationResult tableRes = DraftingService.CreateTableInTransaction(db, tr, opSpec, defaultLayer);
                createdOrAffectedHandles.Add(tableRes.Handle);
                return new
                {
                    op = "create_table",
                    handle = tableRes.Handle,
                    rows = tableRes.TotalRows,
                    cols = tableRes.Cols,
                };
            }

            case "insert_raster_image":
            {
                if (preValidatedRasters is null || !preValidatedRasters.TryGetValue(itemIndex, out var pre))
                {
                    throw new AcadGatewayException("internal_error", $"Missing pre-validated raster image request at index {itemIndex}.");
                }

                if (pre.Err is not null)
                {
                    throw pre.Err;
                }

                RasterImageService.RasterInsertionResult rasterRes = RasterImageService.InsertRasterImageInTransaction(
                    doc,
                    db,
                    tr,
                    pre.Req!.Value,
                    opSpec,
                    defaultLayer);
                createdOrAffectedHandles.Add(rasterRes.Handle);
                return new
                {
                    op = "insert_raster_image",
                    handle = rasterRes.Handle,
                    image_def_handle = rasterRes.ImageDefHandle,
                    file_path = rasterRes.FilePath,
                    width = rasterRes.Width,
                    height = rasterRes.Height,
                    layer = rasterRes.Layer,
                    space = rasterRes.Space,
                    layout = rasterRes.Layout,
                };
            }

            case "set_block_attributes":
            {
                BlockService.BlockAttributesWriteResult attrRes = BlockService.SetBlockAttributesInTransaction(db, tr, opSpec);
                createdOrAffectedHandles.Add(attrRes.Handle);
                return new
                {
                    op = "set_block_attributes",
                    handle = attrRes.Handle,
                    updated_tags = attrRes.UpdatedTags,
                };
            }

            case "create_viewport":
            {
                ViewportService.ViewportCreationResult vpRes = ViewportService.CreateViewportInTransaction(
                    doc,
                    db,
                    tr,
                    opSpec,
                    defaultLayer,
                    deferRegen: true);
                anyViewportCreated = true;
                createdOrAffectedHandles.Add(vpRes.Handle);
                return new
                {
                    op = "create_viewport",
                    handle = vpRes.Handle,
                    layout = vpRes.Layout,
                    scale = vpRes.Scale,
                    custom_scale = vpRes.CustomScale,
                    locked = vpRes.Locked,
                };
            }

            case "set_sysvar":
            case "set_system_variable":
            {
                string svName = DatabaseHelpers.GetRequiredString(opSpec, "name");
                if (!opSpec.TryGetProperty("value", out JsonElement svValEl))
                {
                    throw new AcadGatewayException("bad_argument", "Parameter 'value' is required for 'set_sysvar'.");
                }

                DocumentControlService.SysVarWriteResult svRes = DocumentControlService.SetSystemVariableOnActiveDoc(doc, svName, svValEl);
                sysVarSnapshots?.Add(new DocumentControlService.SysVarSnapshot(svRes.Name, svRes.PreviousValue));
                return new
                {
                    op = "set_sysvar",
                    name = svRes.Name,
                    value = svRes.NewValue,
                };
            }

            case "create":
            {
                string entityType = DatabaseHelpers.GetRequiredString(opSpec, "type");
                string h = CreateEntityInTransaction(db, tr, opSpec, entityType, defaultLayer);
                createdOrAffectedHandles.Add(h);
                return new { op = "create", handle = h };
            }

            default:
            {
                string h = CreateEntityInTransaction(db, tr, opSpec, rawOp, defaultLayer);
                createdOrAffectedHandles.Add(h);
                return new { op = "create", type = rawOp, handle = h };
            }
        }
    }
}
