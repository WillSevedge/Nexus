using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;

namespace Nexus.Agent.Revit.Mep;

/// <summary>
/// Fix system type: everything connected to the picked element (or the selection) gets one piping or duct system
/// type, which clears "Undefined" systems left by broken or disconnected networks.
/// </summary>
[Transaction(TransactionMode.Manual)]
public sealed class FixSystemCommand : MepCommand
{
    protected override string Name => "Fix system type";

    protected override Result Run(UIDocument uidoc)
    {
        var doc = uidoc.Document;
        var start = uidoc.Selection.GetElementIds().Select(doc.GetElement).ToList();
        if (start.Count == 0)
            start.Add(doc.GetElement(uidoc.Selection.PickObject(ObjectType.Element, new CurveOrFitting(), "Pick a pipe or duct of the network to fix")));
        var network = Network(start);
        var pipes = network.OfType<Pipe>().ToList();
        var ducts = network.OfType<Duct>().ToList();
        if (pipes.Count + ducts.Count == 0) throw new InvalidOperationException("No pipes or ducts there.");
        bool isPipe = pipes.Count >= ducts.Count;
        var curves = isPipe ? pipes.Cast<MEPCurve>().ToList() : ducts.Cast<MEPCurve>().ToList();
        var types = new FilteredElementCollector(doc).OfClass(isPipe ? typeof(PipingSystemType) : typeof(MechanicalSystemType)).Cast<Element>().OrderBy(e => e.Name).ToList();
        var param = isPipe ? BuiltInParameter.RBS_PIPING_SYSTEM_TYPE_PARAM : BuiltInParameter.RBS_DUCT_SYSTEM_TYPE_PARAM;
        // Suggest the type most of the network already has.
        var common = curves.Select(c => c.get_Parameter(param)?.AsElementId()).Where(id => id is not null && id != ElementId.InvalidElementId)
            .GroupBy(id => id!.ToString()).OrderByDescending(g => g.Count()).Select(g => g.First()).FirstOrDefault();
        int undefined = curves.Count(c => c.MEPSystem is null);

        var form = new MepForm(doc, "Fix system type",
            $"{curves.Count} {(isPipe ? "pipe" : "duct")}(s) connected here, {undefined} without a system. Fittings follow the pipes and ducts.");
        var type = form.Pick("System type", types, e => e.Name, types.FirstOrDefault(t => t.Id == common));
        if (!form.Show()) return Result.Cancelled;

        return Change(doc, problems =>
        {
            int set = 0;
            foreach (var c in curves)
            {
                try
                {
                    if (c is Pipe p) p.SetSystemType(type().Id);
                    else if (c is Duct d) d.SetSystemType(type().Id);
                    set++;
                }
                catch (Exception ex) { problems.Add($"{c.Id}: {ex.Message}"); }
            }
            return $"{set} {(isPipe ? "pipe" : "duct")}(s) set to {type().Name}.";
        });
    }

    private sealed class CurveOrFitting : ISelectionFilter
    {
        public bool AllowElement(Element elem) => elem is MEPCurve || (elem is FamilyInstance fi && fi.MEPModel?.ConnectorManager is not null);
        public bool AllowReference(Reference reference, XYZ position) => true;
    }

    /// <summary>Everything connected to <paramref name="start"/>, through pipes, ducts, fittings and accessories.</summary>
    internal static List<Element> Network(IEnumerable<Element> start)
    {
        var seen = new Dictionary<ElementId, Element>();
        var queue = new Queue<Element>(start);
        while (queue.Count > 0 && seen.Count < 20000)
        {
            var e = queue.Dequeue();
            if (seen.ContainsKey(e.Id)) continue;
            seen[e.Id] = e;
            foreach (var c in MepGeometry.Connectors(e))
                foreach (var p in MepGeometry.Partners(c))
                    // Stop at equipment and fixtures: their other connectors belong to other systems.
                    if (!seen.ContainsKey(p.Owner.Id) && (p.Owner is MEPCurve || p.Owner is FamilyInstance { Category: { } cat } && IsInline(cat)))
                        queue.Enqueue(p.Owner);
        }
        return seen.Values.ToList();
    }

    private static bool IsInline(Category cat)
    {
        var id = (BuiltInCategory)cat.Id.Value;
        return id is BuiltInCategory.OST_PipeFitting or BuiltInCategory.OST_PipeAccessory or BuiltInCategory.OST_DuctFitting
            or BuiltInCategory.OST_DuctAccessory or BuiltInCategory.OST_ConduitFitting or BuiltInCategory.OST_CableTrayFitting;
    }
}

/// <summary>Find undefined: selects the pipes and ducts in the active view that belong to no system.</summary>
[Transaction(TransactionMode.ReadOnly)]
public sealed class FindUndefinedCommand : MepCommand
{
    protected override string Name => "Find undefined systems";

    protected override Result Run(UIDocument uidoc)
    {
        var doc = uidoc.Document;
        var found = new FilteredElementCollector(doc, doc.ActiveView.Id).WhereElementIsNotElementType()
            .Where(e => (e is Pipe || e is Duct) && ((MEPCurve)e).MEPSystem is null).Select(e => e.Id).ToList();
        uidoc.Selection.SetElementIds(found);
        TaskDialog.Show("Nexus - " + Name, found.Count == 0
            ? "Every pipe and duct in this view belongs to a system."
            : $"{found.Count} pipe(s) and duct(s) in this view belong to no system. They are selected: use Fix system type on them.");
        return Result.Succeeded;
    }
}

/// <summary>Cap open ends: caps on every open end of the selected pipes and pipe fittings (or of all of them in the view).</summary>
[Transaction(TransactionMode.Manual)]
public sealed class CapOpenEndsCommand : MepCommand
{
    protected override string Name => "Cap open ends";

    protected override Result Run(UIDocument uidoc)
    {
        var doc = uidoc.Document;
        var chosen = uidoc.Selection.GetElementIds().Select(doc.GetElement).ToList();
        string scope = "the selection";
        if (chosen.Count == 0)
        {
            chosen = new FilteredElementCollector(doc, doc.ActiveView.Id).WhereElementIsNotElementType()
                .Where(e => e is Pipe || e is FamilyInstance { Category: { } c } && (BuiltInCategory)c.Id.Value is BuiltInCategory.OST_PipeFitting or BuiltInCategory.OST_PipeAccessory)
                .ToList();
            scope = "this view";
        }
        var open = chosen.Where(e => (e is Pipe || e is FamilyInstance) && e is not Duct && MepGeometry.OpenEnds(e).Count > 0).ToList();
        int ends = open.Sum(e => MepGeometry.OpenEnds(e).Count);
        if (ends == 0)
        {
            TaskDialog.Show("Nexus - " + Name, $"No open pipe ends in {scope}." + (chosen.Any(e => e is Duct) ? " Ducts are not capped: Revit's API has no duct cap." : ""));
            return Result.Cancelled;
        }
        if (TaskDialog.Show("Nexus - " + Name, $"Cap {ends} open end(s) in {scope}? Caps come from each pipe type's routing preferences.",
                TaskDialogCommonButtons.Ok | TaskDialogCommonButtons.Cancel) != TaskDialogResult.Ok) return Result.Cancelled;

        return Change(doc, problems =>
        {
            int capped = 0;
            foreach (var e in open)
            {
                try
                {
                    int before = MepGeometry.OpenEnds(e).Count;
                    PlumbingUtils.PlaceCapOnOpenEnds(doc, e.Id, ElementId.InvalidElementId);
                    capped += before;
                }
                catch (Exception ex) { problems.Add($"{e.Id}: {ex.Message}"); }
            }
            return $"{capped} end(s) capped.";
        });
    }
}

/// <summary>Elbow: trims or extends two runs to where they meet and joins them with an elbow.</summary>
[Transaction(TransactionMode.Manual)]
public sealed class ElbowCommand : MepCommand
{
    protected override string Name => "Elbow";

    protected override Result Run(UIDocument uidoc)
    {
        var (first, p1) = PickOne(uidoc, "Pick the first run, on the part to keep");
        var (second, p2) = PickOne(uidoc, "Pick the second run, on the part to keep");
        if (first.Id == second.Id) return Result.Cancelled;
        return Change(uidoc.Document, problems =>
        {
            var l1 = MepGeometry.LineOf(first);
            var l2 = MepGeometry.LineOf(second);
            var x = MepGeometry.Crossing(l1.GetEndPoint(0), l1.GetEndPoint(1), l2.GetEndPoint(0), l2.GetEndPoint(1))
                    ?? throw new InvalidOperationException("The two runs do not meet (they are parallel, or at different heights). Align their elevations first.");
            Trim(first, p1, x);
            Trim(second, p2, x);
            return MepGeometry.Elbow(first, second, x, problems) is null && problems.Count > 0 ? "No elbow was placed." : "Joined with an elbow.";
        });
    }

    /// <summary>Moves the end of <paramref name="c"/> on the far side from <paramref name="keep"/> to <paramref name="x"/>.</summary>
    internal static void Trim(MEPCurve c, XYZ keep, XYZ x)
    {
        var line = MepGeometry.LineOf(c);
        XYZ a = line.GetEndPoint(0), b = line.GetEndPoint(1), u = (b - a).Normalize();
        double tx = (x - a).DotProduct(u), tk = (keep - a).DotProduct(u);
        // Keep the end on the picked side of the meeting point.
        bool keepStart = tk < tx;
        var moving = MepGeometry.EndAt(c, keepStart ? b : a);
        foreach (var p in MepGeometry.Partners(moving)) moving.DisconnectFrom(p);
        if (keepStart) MepGeometry.SetLine(c, a, x);
        else MepGeometry.SetLine(c, x, b);
    }
}

/// <summary>Extend: lengthens (or shortens) a run so its end reaches another run or a picked element.</summary>
[Transaction(TransactionMode.Manual)]
public sealed class ExtendCommand : MepCommand
{
    protected override string Name => "Extend";

    protected override Result Run(UIDocument uidoc)
    {
        var doc = uidoc.Document;
        var (run, near) = PickOne(uidoc, "Pick the run, near the end to extend");
        var r = uidoc.Selection.PickObject(ObjectType.PointOnElement, "Pick where it should reach: another run, a wall, a face…");
        var target = doc.GetElement(r);
        return Change(doc, problems =>
        {
            var line = MepGeometry.LineOf(run);
            XYZ a = line.GetEndPoint(0), b = line.GetEndPoint(1), u = (b - a).Normalize();
            XYZ to;
            if (MepGeometry.IsStraight(target) && target is MEPCurve other)
            {
                var ol = MepGeometry.LineOf(other);
                // The point on this run's line closest to the other run's line.
                XYZ d2 = ol.Direction, w = a - ol.GetEndPoint(0);
                double bb = u.DotProduct(d2), dd = u.DotProduct(w), ee = d2.DotProduct(w), denom = 1 - bb * bb;
                if (Math.Abs(denom) < 1e-9) throw new InvalidOperationException("The two runs are parallel.");
                to = a + u * ((bb * ee - dd) / denom);
            }
            else to = a + u * (r.GlobalPoint - a).DotProduct(u);
            bool endIsB = near.DistanceTo(b) < near.DistanceTo(a);
            var end = MepGeometry.EndAt(run, endIsB ? b : a);
            if (end.IsConnected) throw new InvalidOperationException("That end is connected. Pick near an open end.");
            if (endIsB) MepGeometry.SetLine(run, a, to);
            else MepGeometry.SetLine(run, to, b);
            return "Extended.";
        });
    }
}

/// <summary>Rotate about a run: turns the selected elements about the axis of a picked run (rolls a branch round its main).</summary>
[Transaction(TransactionMode.Manual)]
public sealed class RotateAboutRunCommand : MepCommand
{
    protected override string Name => "Rotate about a run";

    protected override Result Run(UIDocument uidoc)
    {
        var doc = uidoc.Document;
        var ids = uidoc.Selection.GetElementIds().ToList();
        if (ids.Count == 0)
            ids = uidoc.Selection.PickObjects(ObjectType.Element, "Select what to rotate, then Finish").Select(r => r.ElementId).ToList();
        var (axisRun, _) = PickOne(uidoc, "Pick the run to rotate about");
        var form = new MepForm(doc, "Rotate about a run", $"{ids.Count} element(s) turn about the {MepGeometry.KindOf(axisRun)}'s axis.");
        var angle = form.Choice("Angle", "90°", "45°", "30°", "15°", "180°", "-15°", "-30°", "-45°", "-90°");
        if (!form.Show()) return Result.Cancelled;
        double degrees = new[] { 90, 45, 30, 15, 180, -15, -30, -45, -90 }[angle()];
        return Change(doc, _ =>
        {
            var line = MepGeometry.LineOf(axisRun);
            var axis = Line.CreateUnbound(line.GetEndPoint(0), line.Direction);
            ElementTransformUtils.RotateElements(doc, ids.Where(id => id != axisRun.Id).ToList(), axis, degrees * Math.PI / 180);
            return "Rotated.";
        });
    }
}

/// <summary>Disconnect: breaks every connection of the selected elements, so they can be moved on their own.</summary>
[Transaction(TransactionMode.Manual)]
public sealed class DisconnectCommand : MepCommand
{
    protected override string Name => "Disconnect";

    protected override Result Run(UIDocument uidoc)
    {
        var doc = uidoc.Document;
        var elements = uidoc.Selection.GetElementIds().Select(doc.GetElement).ToList();
        if (elements.Count == 0)
            elements = uidoc.Selection.PickObjects(ObjectType.Element, "Select what to disconnect, then Finish").Select(r => doc.GetElement(r)).ToList();
        return Change(doc, problems =>
        {
            int count = 0;
            foreach (var e in elements)
                foreach (var c in MepGeometry.Connectors(e))
                    foreach (var p in MepGeometry.Partners(c))
                    {
                        try { c.DisconnectFrom(p); count++; }
                        catch (Exception ex) { problems.Add($"{e.Id}: {ex.Message}"); }
                    }
            return $"{count} connection(s) broken.";
        });
    }
}
