// Designcenter NX Open C# journal. Play from inside the Modeling application.
// All inputs in the dialog are in mm, regardless of the work part's units.

using System;
using System.Collections.Generic;
using System.Globalization;
using NXOpen;
using NXOpen.Features;
using NXOpen.GeometricUtilities;
using NXOpen.UF;

public static class HoneycombRibJournal
{
    private const string Title = "蜂窝加强筋";

    public static void Main(string[] args)
    {
        Session session = Session.GetSession();
        UI ui = UI.GetUI();
        UFSession uf = UFSession.GetUFSession();
        Part part = session.Parts.Work;
        if (part == null)
        {
            ui.NXMessageBox.Show(Title, NXMessageBox.DialogType.Error, "请先打开并激活要加工的零件。");
            return;
        }

        string stage = "选择加筋面";
        Session.UndoMarkId runMark = default(Session.UndoMarkId);
        bool hasRunMark = false;
        try
        {
            Point3d picked;
            Face skin = PickFace(ui, "点选加筋区底面内部。只做局部区域时，请先分割面。", out picked);
            if (skin == null)
                return;
            Body source = skin.GetBody();

            stage = "读取尺寸";
            double[] values = ReadInputs(uf, source.IsSolidBody);
            if (values == null)
                return;
            double unit = part.PartUnits == BasePart.Units.Inches ? 1.0 / 25.4 : 1.0;
            double pitch = values[0] * unit;
            double thickness = values[1] * unit;
            double height = values[2] * unit;
            double tolerance = 0.001 * unit;
            bool flip = values[3] == 1;
            bool useCap = values[4] == 1;
            bool join = values[5] == 1;
            if (thickness <= 2 * tolerance || pitch - thickness <= 2 * tolerance || height <= 2 * tolerance)
                throw new InvalidOperationException("壁厚、筋高和蜂窝净对边尺寸均需大于 0.002 mm。");

            Face cap = null;
            double[] skinPoint = null;
            if (useCap)
            {
                stage = "选择筋顶限制面";
                Point3d capPick;
                cap = PickFace(ui, "选择完整覆盖加筋区的筋顶限制面。", out capPick);
                if (cap == null)
                    return;
                if (cap.Tag == skin.Tag)
                    throw new InvalidOperationException("筋顶限制面与加筋底面必须是不同的面。");
                skinPoint = new double[3];
                uf.Modl.AskFaceParm(skin.Tag, new[] { picked.X, picked.Y, picked.Z }, new double[2], skinPoint);
            }

            runMark = session.SetUndoMark(Session.MarkVisibility.Visible, Title);
            hasRunMark = true;
            stage = "按底面法向生成曲面包络";
            Body envelope = Thicken(part, skin, height, flip, tolerance);
            if (cap != null)
            {
                stage = "按筋顶限制面修剪包络";
                envelope = TrimToCap(session, uf, part, envelope, cap, skinPoint, tolerance);
            }

            stage = "生成蜂窝孔刀具";
            List<Curve> profiles = new List<Curve>();
            Body[] cutters = MakeCutters(uf, part, envelope, pitch, thickness, tolerance, profiles);

            stage = "识别与包络相交的蜂窝孔";
            Tag[] tags = Array.ConvertAll(cutters, body => body.Tag);
            int[] interference = new int[cutters.Length];
            uf.Modl.CheckInterference(envelope.Tag, tags.Length, tags, interference);
            uf.Modl.Update();
            List<Body> active = new List<Body>();
            List<Body> unused = new List<Body>();
            for (int i = 0; i < cutters.Length; ++i)
            {
                if (interference[i] == 1)
                    active.Add(cutters[i]);
                else
                    unused.Add(cutters[i]);
            }
            if (active.Count == 0)
                throw new InvalidOperationException("包络内没有相交的蜂窝孔。请检查 WCS 方向或缩小蜂窝节距。");

            stage = "扣出蜂窝孔";
            Feature ribs = Boolean(part, envelope, active.ToArray(), Feature.BooleanType.Subtract, tolerance);
            ribs.SetName("Honeycomb ribs");
            Body[] ribBodies = SolidResults(ribs);
            if (ribBodies.Length == 0)
                throw new InvalidOperationException("布尔扣除后没有剩余筋体。请调整节距、壁厚或 WCS 原点。");

            stage = "清理辅助几何";
            if (unused.Count > 0)
                DeleteUnusedCutters(part, unused.ToArray());
            foreach (Curve profile in profiles)
                profile.Blank();

            if (join)
            {
                stage = "合并筋体与原零件";
                Feature united = Boolean(part, source, ribBodies, Feature.BooleanType.Unite, tolerance);
                united.SetName("Unite honeycomb ribs");
            }

            session.ListingWindow.Open();
            session.ListingWindow.WriteLine(string.Format(
                CultureInfo.InvariantCulture,
                "蜂窝筋已生成。相交孔数 {0}，节距 {1:G} mm，壁厚 {2:G} mm，包络高度 {3:G} mm。",
                active.Count, values[0], values[1], values[2]));
        }
        catch (Exception error)
        {
            string detail = stage + "失败。\n" + error.Message;
            if (hasRunMark)
            {
                try
                {
                    session.UndoToMark(runMark, null);
                    session.DeleteUndoMark(runMark, null);
                    detail += "\n本次建模已撤销。";
                }
                catch (Exception undoError)
                {
                    detail += "\n自动撤销失败。请检查当前模型。\n" + undoError.Message;
                }
            }
            ui.NXMessageBox.Show(Title, NXMessageBox.DialogType.Error, detail);
        }
    }

    public static int GetUnloadOption(string unused)
    {
        return (int)Session.LibraryUnloadOption.Immediately;
    }

    private static Face PickFace(UI ui, string prompt, out Point3d pick)
    {
        Selection.MaskTriple mask = new Selection.MaskTriple();
        mask.Type = UFConstants.UF_solid_type;
        mask.SolidBodySubtype = UFConstants.UF_UI_SEL_FEATURE_ANY_FACE;
        TaggedObject selected;
        Selection.Response response = ui.SelectionManager.SelectTaggedObject(
            prompt, Title, Selection.SelectionScope.WorkPart,
            Selection.SelectionAction.ClearAndEnableSpecific, false, false,
            new[] { mask }, out selected, out pick);
        if (response == Selection.Response.Cancel || response == Selection.Response.Back)
            return null;
        return selected as Face;
    }

    private static double[] ReadInputs(UFSession uf, bool isSolid)
    {
        string[] labels = {
            "蜂窝节距 mm（中心距）", "蜂窝壁厚 mm", "包络高度 mm",
            "反向加厚 0/1", "选筋顶限制面 0/1", "合并到原零件 0/1"
        };
        double[] values = { 15, 1.5, 5, 0, 0, isSolid ? 1 : 0 };
        int modified = 0;
        int response;
        uf.Ui.LockUgAccess(UFConstants.UF_UI_FROM_CUSTOM);
        try
        {
            response = uf.Ui.GetInputDoubles(Title, labels, labels.Length, values, ref modified);
        }
        finally
        {
            uf.Ui.UnlockUgAccess(UFConstants.UF_UI_FROM_CUSTOM);
        }
        // The numeric entry menu reports 3 for unchanged input and 4 for edited input.
        if (response == 1 || response == 2)
            return null;
        if (response != 3 && response != 4)
            throw new InvalidOperationException("NX 参数对话框返回状态 " + response + "。");
        foreach (double value in values)
            if (double.IsInfinity(value) || double.IsNaN(value))
                throw new InvalidOperationException("请填写有限数值。");
        for (int i = 3; i < values.Length; ++i)
            if (values[i] != 0 && values[i] != 1)
                throw new InvalidOperationException("最后三个开关请填写 0 或 1。");
        if (!isSolid && values[5] == 1)
            throw new InvalidOperationException("所选底面属于片体。请把「合并到原零件」设为 0。");
        return values;
    }

    private static Body Thicken(Part part, Face skin, double height, bool flip, double tolerance)
    {
        ThickenBuilder builder = part.Features.CreateThickenBuilder(null);
        try
        {
            builder.FaceCollector.ReplaceRules(
                new SelectionIntentRule[] { part.ScRuleFactory.CreateRuleFaceDumb(new[] { skin }) }, false);
            builder.BooleanOperation.Type = BooleanOperation.BooleanType.Create;
            builder.FirstOffset.RightHandSide = FormatLength(height);
            builder.SecondOffset.RightHandSide = "0";
            builder.ReverseDirection = flip;
            builder.Tolerance = tolerance;
            Feature feature = builder.CommitFeature();
            feature.SetName("Honeycomb envelope");
            return SingleSolid(feature);
        }
        finally
        {
            builder.Destroy();
        }
    }

    private static Body TrimToCap(Session session, UFSession uf, Part part, Body envelope,
        Face cap, double[] skinPoint, double tolerance)
    {
        string reason = "修剪结果未保留所点选的底面位置。";
        for (int side = 0; side < 2; ++side)
        {
            Session.UndoMarkId trial = session.SetUndoMark(Session.MarkVisibility.Invisible, "Trim rib cap");
            bool keep = false;
            try
            {
                TrimBody2Builder builder = part.Features.CreateTrimBody2Builder(null);
                Feature trimmed;
                try
                {
                    builder.TargetBodyCollector = BodyCollector(part, new[] { envelope });
                    builder.Tolerance = tolerance;
                    builder.BooleanTool.ToolOption = BooleanToolBuilder.BooleanToolType.FaceOrPlane;
                    builder.BooleanTool.ReverseDirection = side == 1;
                    builder.BooleanTool.FacePlaneTool.ToolFaces.FaceCollector.ReplaceRules(
                        new SelectionIntentRule[] { part.ScRuleFactory.CreateRuleFaceDumb(new[] { cap }) }, false);
                    trimmed = builder.CommitFeature();
                }
                finally
                {
                    builder.Destroy();
                }

                Body body = SingleSolid(trimmed);
                int status;
                uf.Modl.AskPointContainment(skinPoint, body.Tag, out status);
                if (status == 1 || status == 3)
                {
                    trimmed.SetName("Trim honeycomb envelope to cap");
                    keep = true;
                    return body;
                }
            }
            catch (NXException error)
            {
                reason = error.Message;
            }
            finally
            {
                if (!keep)
                    session.UndoToMark(trial, null);
                session.DeleteUndoMark(trial, null);
            }
        }
        throw new InvalidOperationException("限制面应穿过包络并完整跨过加筋区，点选位置应在底面内部。\n" + reason);
    }

    private static Body[] MakeCutters(UFSession uf, Part part, Body envelope, double pitch,
        double thickness, double tolerance, List<Curve> profiles)
    {
        CartesianCoordinateSystem csys = part.WCS.CoordinateSystem;
        Point3d origin = csys.Origin;
        Matrix3x3 axes = csys.Orientation.Element;
        double[] minCorner = new double[3];
        double[] size = new double[3];
        uf.Modl.AskBoundingBoxExact(envelope.Tag, csys.Tag, minCorner, new double[3, 3], size);
        double dx = minCorner[0] - origin.X;
        double dy = minCorner[1] - origin.Y;
        double dz = minCorner[2] - origin.Z;
        double minX = dx * axes.Xx + dy * axes.Xy + dz * axes.Xz;
        double minY = dx * axes.Yx + dy * axes.Yy + dz * axes.Yz;
        double minZ = dx * axes.Zx + dy * axes.Zy + dz * axes.Zz;
        double margin = Math.Max(pitch, 10.0 * tolerance);
        double z = minZ - margin;
        double radius = (pitch - thickness) / Math.Sqrt(3.0);
        double advanceX = pitch * Math.Sqrt(3.0) / 2.0;
        double halfOpenY = (pitch - thickness) / 2.0;
        long firstColumn = checked((long)Math.Ceiling((minX - radius - tolerance) / advanceX));
        long lastColumn = checked((long)Math.Floor((minX + size[0] + radius + tolerance) / advanceX));

        ExtrudeBuilder builder = part.Features.CreateExtrudeBuilder(null);
        try
        {
            Section section = part.Sections.CreateSection(tolerance / 2, tolerance, 0.5);
            section.SetAllowedEntityTypes(Section.AllowTypes.OnlyCurves);
            builder.Section = section;
            int loops = 0;
            for (long column = firstColumn; column <= lastColumn; ++column)
            {
                double centerX = column * advanceX;
                double shiftY = (column & 1L) == 0 ? 0.0 : pitch / 2.0;
                long firstRow = checked((long)Math.Ceiling((minY - halfOpenY - tolerance - shiftY) / pitch));
                long lastRow = checked((long)Math.Floor((minY + size[1] + halfOpenY + tolerance - shiftY) / pitch));
                for (long row = firstRow; row <= lastRow; ++row)
                {
                    double centerY = row * pitch + shiftY;
                    Point3d[] vertices = new Point3d[6];
                    Curve[] edges = new Curve[6];
                    for (int k = 0; k < vertices.Length; ++k)
                    {
                        double angle = k * Math.PI / 3.0;
                        vertices[k] = WorldPoint(origin, axes,
                            centerX + radius * Math.Cos(angle), centerY + radius * Math.Sin(angle), z);
                    }
                    for (int k = 0; k < edges.Length; ++k)
                        edges[k] = part.Curves.CreateLine(vertices[k], vertices[(k + 1) % 6]);
                    profiles.AddRange(edges);
                    Point3d a = vertices[0];
                    Point3d b = vertices[1];
                    Point3d midpoint = new Point3d((a.X + b.X) / 2, (a.Y + b.Y) / 2, (a.Z + b.Z) / 2);
                    section.AddToSection(
                        new SelectionIntentRule[] { part.ScRuleFactory.CreateRuleCurveDumb(edges) },
                        edges[0], null, null, midpoint, Section.Mode.Create, false);
                    ++loops;
                }
            }
            if (loops == 0)
                throw new InvalidOperationException("加筋区的包络没有覆盖蜂窝孔。请调整 WCS 原点或节距。");

            builder.BooleanOperation.Type = BooleanOperation.BooleanType.Create;
            builder.DistanceTolerance = tolerance;
            builder.Direction = part.Directions.CreateDirection(WorldPoint(origin, axes, minX, minY, z),
                new Vector3d(axes.Zx, axes.Zy, axes.Zz), SmartObject.UpdateOption.WithinModeling);
            builder.Limits.StartExtend.Value.RightHandSide = "0";
            builder.Limits.EndExtend.Value.RightHandSide = FormatLength(size[2] + 2 * margin);
            Feature feature = builder.CommitFeature();
            feature.SetName("Honeycomb cell cutters");
            Body[] cutters = SolidResults(feature);
            if (cutters.Length != loops)
                throw new InvalidOperationException("NX 未为全部封闭蜂窝轮廓创建独立刀具体。");
            return cutters;
        }
        finally
        {
            builder.Destroy();
        }
    }

    private static Point3d WorldPoint(Point3d origin, Matrix3x3 m, double x, double y, double z)
    {
        return new Point3d(
            origin.X + x * m.Xx + y * m.Yx + z * m.Zx,
            origin.Y + x * m.Xy + y * m.Yy + z * m.Zy,
            origin.Z + x * m.Xz + y * m.Yz + z * m.Zz);
    }

    private static Feature Boolean(Part part, Body target, Body[] tools, Feature.BooleanType operation,
        double tolerance)
    {
        BooleanBuilder builder = part.Features.CreateBooleanBuilderUsingCollector(null);
        try
        {
            builder.Operation = operation;
            builder.Tolerance = tolerance;
            builder.TargetBodyCollector = BodyCollector(part, new[] { target });
            builder.ToolBodyCollector = BodyCollector(part, tools);
            builder.RetainTarget = false;
            builder.RetainTool = false;
            return builder.CommitFeature();
        }
        finally
        {
            builder.Destroy();
        }
    }

    private static void DeleteUnusedCutters(Part part, Body[] unused)
    {
        DeleteBodyBuilder builder = part.Features.CreateDeleteBodyBuilder(null);
        try
        {
            builder.BodyToDelete = BodyCollector(part, unused);
            builder.CommitFeature().SetName("Remove unused honeycomb cutters");
        }
        finally
        {
            builder.Destroy();
        }
    }

    private static ScCollector BodyCollector(Part part, Body[] bodies)
    {
        ScCollector collector = part.ScCollectors.CreateCollector();
        collector.ReplaceRules(
            new SelectionIntentRule[] { part.ScRuleFactory.CreateRuleBodyDumb(bodies) }, false);
        return collector;
    }

    private static Body SingleSolid(Feature feature)
    {
        Body[] bodies = SolidResults(feature);
        if (bodies.Length != 1)
            throw new InvalidOperationException("该步骤应当生成一个连续实体。请检查所选区域及包络高度。");
        return bodies[0];
    }

    private static Body[] SolidResults(Feature feature)
    {
        if (feature == null)
            return new Body[0];
        return Array.FindAll(feature.GetBodies(), body => body.IsSolidBody);
    }

    private static string FormatLength(double value)
    {
        return value.ToString("0.################", CultureInfo.InvariantCulture);
    }
}
