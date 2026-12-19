using System;
using System.Text.Json;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using AutoCAD.Gateway.Contracts;
using AutoCAD.Gateway.Core;

namespace AutoCAD.Gateway.Services;

/// <summary>
/// Internal modifier updating properties and geometry of existing entities inside write transactions.
/// </summary>
internal static class EntityModifier
{
    internal static string ModifyEntityInTransaction(
        Database db,
        Transaction tr,
        JsonElement spec,
        TransactionTableCache? cache = null)
    {
        string handle = DatabaseHelpers.GetRequiredString(spec, "handle");
        if (!SecurityPolicy.IsValidEntityHandle(handle))
        {
            throw new AcadGatewayException("bad_handle", $"'{handle}' is not a valid hexadecimal entity handle.");
        }

        ObjectId id = Acad.ToObjectId(db, handle);
        if (tr.GetObject(id, OpenMode.ForRead, false) is not Entity ent)
        {
            throw new AcadGatewayException("not_found", $"Object '{handle}' is not a mutable drawing entity.");
        }

        EntityPropertyPatch propPatch = DatabaseHelpers.ValidateEntityProperties(db, tr, spec, cache);

        switch (ent)
        {
            case Line line:
            {
                Point3d nextStart = DatabaseHelpers.ReadUpdatedPoint3d(line.StartPoint, spec, "start", "start_x", "start_y", "start_z");
                Point3d nextEnd = DatabaseHelpers.ReadUpdatedPoint3d(line.EndPoint, spec, "end", "end_x", "end_y", "end_z");
                if (nextStart.DistanceTo(nextEnd) < 1e-12)
                {
                    throw new AcadGatewayException("bad_argument", "Line start and end points cannot be identical.");
                }

                line.UpgradeOpen();
                DatabaseHelpers.ApplyEntityProperties(line, db, tr, propPatch, cache);
                line.StartPoint = nextStart;
                line.EndPoint = nextEnd;
                break;
            }

            case Circle circle:
            {
                double? nextRadius = DatabaseHelpers.GetFiniteDoubleOpt(spec, "radius");
                if (nextRadius is <= 0)
                {
                    throw new AcadGatewayException("bad_argument", "Circle radius must be > 0.");
                }

                Point3d nextCenter = DatabaseHelpers.ReadUpdatedPoint3d(circle.Center, spec, "center", "x", "y", "z");

                circle.UpgradeOpen();
                DatabaseHelpers.ApplyEntityProperties(circle, db, tr, propPatch, cache);
                if (nextRadius.HasValue) circle.Radius = nextRadius.Value;
                circle.Center = nextCenter;
                break;
            }

            case Arc arc:
            {
                double? nextRadius = DatabaseHelpers.GetFiniteDoubleOpt(spec, "radius");
                if (nextRadius is <= 0)
                {
                    throw new AcadGatewayException("bad_argument", "Arc radius must be > 0.");
                }

                double nextStartRad = DatabaseHelpers.GetFiniteDoubleOpt(spec, "start_angle") is double sa
                    ? DatabaseHelpers.ToRadians(sa)
                    : arc.StartAngle;
                double nextEndRad = DatabaseHelpers.GetFiniteDoubleOpt(spec, "end_angle") is double ea
                    ? DatabaseHelpers.ToRadians(ea)
                    : arc.EndAngle;
                double sweepDiff = Math.Abs(nextEndRad - nextStartRad) % (2.0 * Math.PI);
                if (Math.Abs(nextEndRad - nextStartRad) < 1e-9 || sweepDiff < 1e-9)
                {
                    throw new AcadGatewayException("bad_argument", "Arc start_angle and end_angle must differ.");
                }

                Point3d nextCenter = DatabaseHelpers.ReadUpdatedPoint3d(arc.Center, spec, "center", "x", "y", "z");

                arc.UpgradeOpen();
                DatabaseHelpers.ApplyEntityProperties(arc, db, tr, propPatch, cache);
                if (nextRadius.HasValue) arc.Radius = nextRadius.Value;
                arc.Center = nextCenter;
                arc.StartAngle = nextStartRad;
                arc.EndAngle = nextEndRad;
                break;
            }

            case Polyline pl:
            {
                bool? closed = DatabaseHelpers.GetBoolOpt(spec, "closed");
                double? elev = DatabaseHelpers.GetFiniteDoubleOpt(spec, "elevation");

                pl.UpgradeOpen();
                DatabaseHelpers.ApplyEntityProperties(pl, db, tr, propPatch, cache);
                if (closed.HasValue) pl.Closed = closed.Value;
                if (elev.HasValue) pl.Elevation = elev.Value;
                break;
            }

            case DBText dbText:
            {
                double? nextHeight = DatabaseHelpers.GetFiniteDoubleOpt(spec, "height");
                if (nextHeight is <= 0)
                {
                    throw new AcadGatewayException("bad_argument", "Text height must be > 0.");
                }

                string? nextText = DatabaseHelpers.GetStringOpt(spec, "text");
                Point3d nextPosition = DatabaseHelpers.ReadUpdatedPoint3d(dbText.Position, spec, "position", "x", "y", "z");
                double? nextRotationDeg = DatabaseHelpers.GetFiniteDoubleOpt(spec, "rotation");

                dbText.UpgradeOpen();
                DatabaseHelpers.ApplyEntityProperties(dbText, db, tr, propPatch, cache);
                if (nextHeight.HasValue) dbText.Height = nextHeight.Value;
                if (nextText is not null) dbText.TextString = nextText;
                dbText.Position = nextPosition;
                if (nextRotationDeg.HasValue) dbText.Rotation = DatabaseHelpers.ToRadians(nextRotationDeg.Value);
                break;
            }

            case MText mText:
            {
                double? nextHeight = DatabaseHelpers.GetFiniteDoubleOpt(spec, "height");
                if (nextHeight is <= 0)
                {
                    throw new AcadGatewayException("bad_argument", "MText height must be > 0.");
                }

                double? nextWidth = DatabaseHelpers.GetFiniteDoubleOpt(spec, "width");
                if (nextWidth is < 0)
                {
                    throw new AcadGatewayException("bad_argument", "MText width must be >= 0.");
                }

                string? nextText = DatabaseHelpers.GetStringOpt(spec, "text");
                Point3d nextLocation = DatabaseHelpers.ReadUpdatedPoint3d(mText.Location, spec, "position", "x", "y", "z");
                double? nextRotationDeg = DatabaseHelpers.GetFiniteDoubleOpt(spec, "rotation");

                mText.UpgradeOpen();
                DatabaseHelpers.ApplyEntityProperties(mText, db, tr, propPatch, cache);
                if (nextHeight.HasValue) mText.TextHeight = nextHeight.Value;
                if (nextWidth.HasValue) mText.Width = nextWidth.Value;
                if (nextText is not null) mText.Contents = nextText;
                mText.Location = nextLocation;
                if (nextRotationDeg.HasValue) mText.Rotation = DatabaseHelpers.ToRadians(nextRotationDeg.Value);
                break;
            }

            case BlockReference br:
            {
                double? nextScale = DatabaseHelpers.GetFiniteDoubleOpt(spec, "scale");
                if (nextScale is <= 0)
                {
                    throw new AcadGatewayException("bad_argument", "Block scale must be greater than zero.");
                }

                Point3d nextPosition = DatabaseHelpers.ReadUpdatedPoint3d(br.Position, spec, "position", "x", "y", "z");
                double? nextRotationDeg = DatabaseHelpers.GetFiniteDoubleOpt(spec, "rotation");

                br.UpgradeOpen();
                DatabaseHelpers.ApplyEntityProperties(br, db, tr, propPatch, cache);
                if (nextScale.HasValue) br.ScaleFactors = new Scale3d(nextScale.Value);
                br.Position = nextPosition;
                if (nextRotationDeg.HasValue) br.Rotation = DatabaseHelpers.ToRadians(nextRotationDeg.Value);
                break;
            }

            default:
            {
                if (HasGeometryFields(spec))
                {
                    throw new AcadGatewayException(
                        "bad_argument",
                        $"Geometry edits are not supported for entity type '{ent.GetRXClass().DxfName}'; only layer, color_index, and linetype can be modified.");
                }

                ent.UpgradeOpen();
                DatabaseHelpers.ApplyEntityProperties(ent, db, tr, propPatch, cache);
                break;
            }
        }

        return ent.Handle.ToString();
    }

    private static bool HasNonNull(JsonElement spec, string name) =>
        spec.TryGetProperty(name, out JsonElement el) && el.ValueKind != JsonValueKind.Null;

    private static bool HasGeometryFields(JsonElement spec) =>
        HasNonNull(spec, "start") || HasNonNull(spec, "end") ||
        HasNonNull(spec, "start_x") || HasNonNull(spec, "start_y") || HasNonNull(spec, "start_z") ||
        HasNonNull(spec, "end_x") || HasNonNull(spec, "end_y") || HasNonNull(spec, "end_z") ||
        HasNonNull(spec, "center") || HasNonNull(spec, "position") ||
        HasNonNull(spec, "radius") || HasNonNull(spec, "start_angle") ||
        HasNonNull(spec, "end_angle") || HasNonNull(spec, "closed") ||
        HasNonNull(spec, "elevation") || HasNonNull(spec, "height") ||
        HasNonNull(spec, "width") || HasNonNull(spec, "text") ||
        HasNonNull(spec, "rotation") || HasNonNull(spec, "scale") ||
        HasNonNull(spec, "x") || HasNonNull(spec, "y") || HasNonNull(spec, "z");
}
