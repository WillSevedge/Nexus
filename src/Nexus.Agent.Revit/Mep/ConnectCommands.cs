using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;

namespace Nexus.Agent.Revit.Mep;

/// <summary>
/// Align: puts the selected runs at the reference run's elevation (middle, top or bottom), in line with it in plan,
/// on its axis in 3D, or at an even spacing beside it.
/// </summary>
[Transaction(TransactionMode.Manual)]
public sealed class AlignCommand : MepCommand
{
    protected override string Name => "Align";

    protected override Result Run(UIDocument uidoc)
    {
        var doc = uidoc.Document;
        var targets = uidoc.Selection.GetElementIds().Select(doc.GetElement).Where(MepGeometry.IsStraight).Cast<MEPCurve>().ToList();
        var form = new MepForm(doc, "Align", "Then pick the run to align to" + (targets.Count == 0 ? ", and the runs to move." : $"; {targets.Count} selected run(s) move."));
        var mode = form.Choice("Align", "Elevation: middles", "Elevation: tops", "Elevation: bottoms", "In line in plan", "On the same axis (3D)", "Even spacing beside it (plan)", "Even spacing above it");
        var spacing = form.Length("Spacing (even spacing only)", 1.0);
        var clear = form.Check("Spacing is the clear gap between outsides", false);
        if (!form.Show()) return Result.Cancelled;

        var (reference, _) = PickOne(uidoc, "Pick the run to align to");
        if (targets.Count == 0)
            targets = uidoc.Selection.PickObjects(ObjectType.Element, new StraightFilter(), "Select the runs to move, then Finish")
                .Select(r => (MEPCurve)doc.GetElement(r)).ToList();
        targets = targets.Where(t => t.Id != reference.Id).ToList();
        if (targets.Count == 0) return Result.Cancelled;

        return Change(doc, problems =>
        {
            var refLine = MepGeometry.LineOf(reference);
            XYZ r0 = refLine.GetEndPoint(0), u = refLine.Direction;
            double refZ = MepGeometry.MidZ(reference), refH = MepGeometry.Height(reference), refW = MepGeometry.Width(reference);
            var normal = MepGeometry.PlanNormal(u);
            int moved = 0;
            void Move(MEPCurve t, XYZ by)
            {
                if (by.GetLength() < 1e-6) return;
                ElementTransformUtils.MoveElement(doc, t.Id, by);
                moved++;
            }
            bool Parallel(MEPCurve t) => Math.Abs(Math.Abs(MepGeometry.LineOf(t).Direction.DotProduct(u)) - 1) < 0.0005;
            double Side(MEPCurve t) => normal is null ? 0 : (MepGeometry.LineOf(t).Evaluate(0.5, true) - r0).DotProduct(normal);

            switch (mode())
            {
                case 0: case 1: case 2:
                    foreach (var t in targets)
                    {
                        if (Math.Abs(MepGeometry.LineOf(t).Direction.Z) > 0.001) { problems.Add($"{MepGeometry.KindOf(t)} {t.Id} slopes or is vertical: left as it is."); continue; }
                        double h = MepGeometry.Height(t);
                        double dz = mode() switch
                        {
                            1 => refZ + refH / 2 - (MepGeometry.MidZ(t) + h / 2),
                            2 => refZ - refH / 2 - (MepGeometry.MidZ(t) - h / 2),
                            _ => refZ - MepGeometry.MidZ(t),
                        };
                        Move(t, XYZ.BasisZ * dz);
                    }
                    break;
                case 3: case 4:
                    if (normal is null) throw new InvalidOperationException("The reference is vertical: pick a horizontal run.");
                    foreach (var t in targets)
                    {
                        if (!Parallel(t)) { problems.Add($"{MepGeometry.KindOf(t)} {t.Id} is not parallel to the reference: left as it is."); continue; }
                        var by = -normal * Side(t);
                        if (mode() == 4) by += XYZ.BasisZ * (refZ - MepGeometry.MidZ(t));
                        Move(t, by);
                    }
                    break;
                case 5:
                    if (normal is null) throw new InvalidOperationException("The reference is vertical: pick a horizontal run.");
                    foreach (int sign in new[] { 1, -1 })
                    {
                        double at = 0, previous = refW;
                        foreach (var t in targets.Where(Parallel).Where(t => Math.Sign(Side(t)) == sign || (sign == 1 && Side(t) == 0)).OrderBy(t => Math.Abs(Side(t))))
                        {
                            double w = MepGeometry.Width(t);
                            at += clear() ? previous / 2 + spacing() + w / 2 : spacing();
                            previous = w;
                            Move(t, normal * (sign * at - Side(t)));
                        }
                    }
                    foreach (var t in targets.Where(t => !Parallel(t))) problems.Add($"{MepGeometry.KindOf(t)} {t.Id} is not parallel to the reference: left as it is.");
                    break;
                default:
                    {
                        double at = 0, previous = refH;
                        foreach (var t in targets.OrderBy(t => MepGeometry.MidZ(t)))
                        {
                            double h = MepGeometry.Height(t);
                            at += clear() ? previous / 2 + spacing() + h / 2 : spacing();
                            previous = h;
                            Move(t, XYZ.BasisZ * (refZ + at - MepGeometry.MidZ(t)));
                        }
                    }
                    break;
            }
            return $"{moved} run(s) moved.";
        });
    }
}

/// <summary>
/// Connect branch: joins the open end of a branch to a main with a tee (or tap) at 90° or 45°, drawing the missing
/// piece and its elbow. Works in plan and 3D views.
/// </summary>
[Transaction(TransactionMode.Manual)]
public sealed class ConnectBranchCommand : MepCommand
{
    protected override string Name => "Connect branch";

    protected override Result Run(UIDocument uidoc)
    {
        var doc = uidoc.Document;
        var (branch, near) = PickOne(uidoc, "Pick the branch, near the end to connect");
        var (main, _) = PickOne(uidoc, "Pick the main to connect it to");
        if (branch.Id == main.Id) return Result.Cancelled;
        var form = new MepForm(doc, "Connect branch", $"{MepGeometry.KindOf(branch)} into {MepGeometry.KindOf(main)}.");
        var angle = form.Choice("Branch angle", "90°", "45°");
        if (!form.Show()) return Result.Cancelled;

        return Change(doc, problems =>
        {
            var end = MepGeometry.EndAt(branch, near);
            if (end.IsConnected) throw new InvalidOperationException("That end of the branch is already connected. Pick near its open end.");
            var e = end.Origin;
            var bl = MepGeometry.LineOf(branch);
            var other = bl.GetEndPoint(0).DistanceTo(e) < bl.GetEndPoint(1).DistanceTo(e) ? bl.GetEndPoint(1) : bl.GetEndPoint(0);
            var ml = MepGeometry.LineOf(main);
            XYZ m0 = ml.GetEndPoint(0), u = ml.Direction;
            var foot = m0 + u * (e - m0).DotProduct(u);
            double reach = foot.DistanceTo(e);
            if (reach < MepGeometry.Same) throw new InvalidOperationException("The branch end is on the main already.");
            var target = foot;
            if (angle() == 1)
            {
                double sign = (e - other).DotProduct(u) < 0 ? -1 : 1;
                target = foot + u * (sign * reach);
            }
            double along = (target - m0).DotProduct(u);
            if (along < 0.25 || along > ml.Length - 0.25) throw new InvalidOperationException("The branch would meet the main beyond its ends.");

            var toward = (target - e).Normalize();
            var axis = (e - other).Normalize();
            MEPCurve piece;
            if (axis.DotProduct(toward) > 0.9999)
            {
                MepGeometry.SetLine(branch, other, target); // already aimed at the main: just lengthen it
                piece = branch;
            }
            else
            {
                piece = MepGeometry.Clone(branch, e, target);
                MepGeometry.Elbow(branch, piece, e, problems);
            }
            var fitting = MepGeometry.Tee(main, piece, target, problems);
            return fitting is null ? "The branch was drawn but not joined to the main." : "The branch is connected.";
        });
    }
}

/// <summary>Flex connection: a flexible duct or pipe from the open end of a run to equipment or a terminal.</summary>
[Transaction(TransactionMode.Manual)]
public sealed class FlexConnectCommand : MepCommand
{
    protected override string Name => "Flex connection";

    private sealed class OpenEndFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem) => MepGeometry.OpenEnds(elem).Count > 0;
        public bool AllowReference(Reference reference, XYZ position) => true;
    }

    protected override Result Run(UIDocument uidoc)
    {
        var doc = uidoc.Document;
        var (run, near) = PickOne(uidoc, "Pick the duct or pipe, near its open end");
        if (run is not Duct && run is not Pipe) throw new InvalidOperationException("Flex connections are for ducts and pipes.");
        var r = uidoc.Selection.PickObject(ObjectType.Element, new OpenEndFilter(), "Pick the terminal or equipment to connect to");
        var target = doc.GetElement(r);
        bool duct = run is Duct;
        var types = new FilteredElementCollector(doc).OfClass(duct ? typeof(FlexDuctType) : typeof(FlexPipeType)).Cast<Element>().OrderBy(e => e.Name).ToList();
        if (types.Count == 0) throw new InvalidOperationException($"This model has no flex {(duct ? "duct" : "pipe")} type.");
        var form = new MepForm(doc, "Flex connection", $"From the {MepGeometry.KindOf(run)} to {target.Name}.");
        var type = form.Pick("Flex type", types, e => e.Name);
        if (!form.Show()) return Result.Cancelled;

        return Change(doc, problems =>
        {
            var from = MepGeometry.EndAt(run, near);
            if (from.IsConnected) throw new InvalidOperationException("That end is already connected. Pick near the open end.");
            var to = MepGeometry.OpenEnds(target).OrderBy(c => c.Origin.DistanceTo(from.Origin)).First();
            XYZ a = from.Origin, b = to.Origin;
            double lead = Math.Min(1.0, a.DistanceTo(b) / 3);
            var points = new List<XYZ> { a, a + from.CoordinateSystem.BasisZ * lead, b + to.CoordinateSystem.BasisZ * lead, b };
            var systemParam = run.get_Parameter(duct ? BuiltInParameter.RBS_DUCT_SYSTEM_TYPE_PARAM : BuiltInParameter.RBS_PIPING_SYSTEM_TYPE_PARAM);
            var systemType = systemParam?.AsElementId() ?? ElementId.InvalidElementId;
            var level = run.ReferenceLevel?.Id ?? ElementId.InvalidElementId;
            MEPCurve flex = duct
                ? FlexDuct.Create(doc, systemType, type().Id, level, points)
                : FlexPipe.Create(doc, systemType, type().Id, level, points);
            // Same size as the end it leaves.
            if (from.Shape == ConnectorProfileType.Round)
            {
                var size = flex.get_Parameter(duct ? BuiltInParameter.RBS_CURVE_DIAMETER_PARAM : BuiltInParameter.RBS_PIPE_DIAMETER_PARAM);
                if (size is { IsReadOnly: false }) size.Set(from.Radius * 2);
            }
            var ends = MepGeometry.Connectors(flex).Where(c => c.ConnectorType == ConnectorType.End).ToList();
            try
            {
                ends.OrderBy(c => c.Origin.DistanceTo(a)).First().ConnectTo(from);
                ends.OrderBy(c => c.Origin.DistanceTo(b)).First().ConnectTo(to);
            }
            catch (Exception ex)
            {
                problems.Add("The flex was drawn but not connected at both ends: " + ex.Message);
            }
            return "Flex connection drawn.";
        });
    }
}
