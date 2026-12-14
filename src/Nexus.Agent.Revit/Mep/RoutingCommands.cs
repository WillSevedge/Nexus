using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;

namespace Nexus.Agent.Revit.Mep;

/// <summary>
/// Parallel: copies of the selected runs side by side (or stacked) at a spacing. Runs joined by elbows are followed
/// round their bends, and each copy gets its own elbows.
/// </summary>
[Transaction(TransactionMode.Manual)]
public sealed class ParallelCommand : MepCommand
{
    protected override string Name => "Parallel runs";

    protected override Result Run(UIDocument uidoc)
    {
        var doc = uidoc.Document;
        var curves = SelectedOrPick(uidoc, "Select the pipes, ducts, conduits or cable trays to run in parallel, then Finish");
        if (curves.Count == 0) return Result.Cancelled;

        var form = new MepForm(doc, "Parallel runs", $"{curves.Count} run(s) selected. Copies follow the bends; each copy gets its own elbows.");
        var count = form.Count("How many copies", 1, 1, 30);
        var side = form.Choice("Where", "Left (in plan)", "Right (in plan)", "Both sides", "Above", "Below");
        var spacing = form.Length("Spacing", 1.0);
        var clear = form.Check("Spacing is the clear gap between outsides (not centre to centre)", false);
        if (!form.Show()) return Result.Cancelled;

        return Change(doc, problems =>
        {
            int made = 0;
            foreach (var chain in MepGeometry.Chains(curves))
            {
                var points = MepGeometry.Polyline(chain);
                double step = spacing() + (clear() ? MepGeometry.Width(chain[0]) : 0);
                if (side() >= 3 && clear()) step = spacing() + MepGeometry.Height(chain[0]);
                var signs = side() switch { 0 => new[] { 1 }, 1 => new[] { -1 }, 2 => new[] { 1, -1 }, 3 => new[] { 1 }, _ => new[] { -1 } };
                foreach (int sign in signs)
                    for (int k = 1; k <= count(); k++)
                    {
                        var shifted = side() >= 3
                            ? points.Select(p => p + XYZ.BasisZ * (sign * k * step)).ToList()
                            : Offset(points, sign * k * step);
                        if (shifted is null)
                        {
                            problems.Add("A vertical run on its own has no left or right: use Above/Below, or include a horizontal part.");
                            break;
                        }
                        var made1 = new List<MEPCurve>();
                        for (int i = 0; i < chain.Count; i++)
                        {
                            if (shifted[i].DistanceTo(shifted[i + 1]) < MepGeometry.Same * 10)
                            {
                                problems.Add("A segment became too short to draw at this spacing; it was left out.");
                                made1.Add(null!);
                                continue;
                            }
                            made1.Add(MepGeometry.Clone(chain[i], shifted[i], shifted[i + 1]));
                            made++;
                        }
                        for (int i = 0; i + 1 < made1.Count; i++)
                            if (made1[i] is not null && made1[i + 1] is not null) MepGeometry.Elbow(made1[i], made1[i + 1], shifted[i + 1], problems);
                    }
            }
            return $"{made} segment(s) drawn.";
        });
    }

    /// <summary>The polyline moved sideways in plan by <paramref name="distance"/> (left is positive), mitred at the bends.</summary>
    private static List<XYZ>? Offset(List<XYZ> points, double distance)
    {
        int n = points.Count - 1;
        var normals = new XYZ?[n];
        for (int i = 0; i < n; i++) normals[i] = MepGeometry.PlanNormal(points[i + 1] - points[i]);
        // Vertical segments take the side of the nearest horizontal one.
        for (int i = 0; i < n; i++)
            if (normals[i] is null)
                normals[i] = Enumerable.Range(1, n).Select(d => i - d >= 0 ? normals[i - d] : null).FirstOrDefault(x => x is not null)
                             ?? Enumerable.Range(1, n).Select(d => i + d < n ? normals[i + d] : null).FirstOrDefault(x => x is not null);
        if (normals.Any(x => x is null)) return null;
        var result = new List<XYZ>();
        for (int j = 0; j <= n; j++)
        {
            XYZ move;
            if (j == 0) move = normals[0]! * distance;
            else if (j == n) move = normals[n - 1]! * distance;
            else
            {
                var a = normals[j - 1]!;
                var b = normals[j]!;
                var mid = a + b;
                if (mid.GetLength() < 1e-6) move = b * distance; // a U-turn: no mitre
                else
                {
                    mid = mid.Normalize();
                    double cos = mid.DotProduct(b);
                    move = mid * (distance / Math.Max(cos, 0.2));
                }
            }
            result.Add(points[j] + move);
        }
        return result;
    }
}

/// <summary>
/// CAD to MEP: lines in a linked or imported DWG (every line on a layer, or the ones picked), or model and detail
/// lines, become pipe, duct, conduit or cable tray at an elevation, with elbows, tees and crosses where they meet.
/// </summary>
[Transaction(TransactionMode.Manual)]
public sealed class CadToMepCommand : MepCommand
{
    protected override string Name => "CAD to MEP";

    private sealed class ImportFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem) => elem is ImportInstance;
        public bool AllowReference(Reference reference, XYZ position) => true;
    }

    private static readonly string[] Kinds = { "Pipe", "Duct", "Conduit", "Cable tray" };

    protected override Result Run(UIDocument uidoc)
    {
        var doc = uidoc.Document;
        var lines = SelectedLines(uidoc);
        string source = "the selected lines";
        if (lines.Count == 0)
        {
            var how = new MepForm(doc, "CAD to MEP", "Turn lines of a linked or imported DWG into MEP. You can also select model or detail lines before starting.");
            var mode = how.Choice("Which lines", "Every line on the layer I pick", "Only the lines I pick (Esc to finish)");
            if (!how.Show()) return Result.Cancelled;
            (lines, source) = PickCadLines(uidoc, mode() == 0);
        }
        if (lines.Count == 0)
        {
            TaskDialog.Show("Nexus - " + Name, "No straight lines were found. Arcs and splines are not converted.");
            return Result.Cancelled;
        }

        var kindForm = new MepForm(doc, "CAD to MEP", $"{lines.Count} line(s) from {source}.");
        var kind = kindForm.Choice("Make", Kinds);
        if (!kindForm.Show()) return Result.Cancelled;

        var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.ProjectElevation).ToList();
        var form = new MepForm(doc, "CAD to MEP", $"{lines.Count} line(s) become {Kinds[kind()].ToLowerInvariant()}.");
        Func<Element>? type = null, system = null;
        Func<double> size, height = () => 0;
        switch (kind())
        {
            case 0:
                type = form.Pick<Element>("Pipe type", Collect<PipeType>(doc), e => e.Name);
                system = form.Pick<Element>("System type", Collect<PipingSystemType>(doc), e => e.Name);
                size = form.Length("Diameter", 4.0 / 12);
                break;
            case 1:
                type = form.Pick<Element>("Duct type", Collect<DuctType>(doc), e => e.Name);
                system = form.Pick<Element>("System type", Collect<MechanicalSystemType>(doc), e => e.Name);
                size = form.Length("Width (or diameter for round)", 12.0 / 12);
                height = form.Length("Height (rectangular and oval)", 8.0 / 12);
                break;
            case 2:
                type = form.Pick<Element>("Conduit type", Collect<ConduitType>(doc), e => e.Name);
                size = form.Length("Diameter", 1.0 / 12);
                break;
            default:
                type = form.Pick<Element>("Cable tray type", Collect<CableTrayType>(doc), e => e.Name);
                size = form.Length("Width", 12.0 / 12);
                height = form.Length("Height", 4.0 / 12);
                break;
        }
        var level = form.Pick("Level", levels, l => l.Name, doc.ActiveView.GenLevel is { } active ? levels.FirstOrDefault(l => l.Id == active.Id) : null);
        var offset = form.Length("Middle elevation above the level", 9.0, allowZero: true);
        var gap = form.Length("Join ends closer than", 1.0 / 12, hint: "Line ends this close count as one point, so drafting gaps still get fittings.");
        if (!form.Show()) return Result.Cancelled;

        return Change(doc, problems =>
        {
            double z = level().ProjectElevation + offset();
            var flat = lines.Select(l => (A: new XYZ(l.A.X, l.A.Y, z), B: new XYZ(l.B.X, l.B.Y, z))).ToList();
            // Ends close together become one point.
            var points = new List<XYZ>();
            int Vertex(XYZ p)
            {
                for (int i = 0; i < points.Count; i++) if (points[i].DistanceTo(p) <= gap()) return i;
                points.Add(p);
                return points.Count - 1;
            }
            var segments = flat.Select(l => (A: Vertex(l.A), B: Vertex(l.B))).Where(s => s.A != s.B).Distinct().ToList();
            var at = points.Select(_ => new List<MEPCurve>()).ToList();
            int made = 0;
            foreach (var (a, b) in segments)
            {
                MEPCurve curve;
                try
                {
                    curve = Create(doc, kind(), type!().Id, system?.Invoke().Id ?? ElementId.InvalidElementId, level().Id, points[a], points[b]);
                    SetSize(curve, size(), height());
                }
                catch (Exception ex)
                {
                    problems.Add($"A line could not be drawn: {ex.Message}");
                    continue;
                }
                at[a].Add(curve);
                at[b].Add(curve);
                made++;
            }
            for (int i = 0; i < points.Count; i++) Join(doc, at[i], points[i], problems);
            return $"{made} {Kinds[kind()].ToLowerInvariant()} segment(s) drawn.";
        });
    }

    private static List<Element> Collect<T>(Document doc) where T : Element =>
        new FilteredElementCollector(doc).OfClass(typeof(T)).Cast<Element>().OrderBy(e => e.Name).ToList();

    private static MEPCurve Create(Document doc, int kind, ElementId type, ElementId system, ElementId level, XYZ a, XYZ b) => kind switch
    {
        0 => Pipe.Create(doc, system, type, level, a, b),
        1 => Duct.Create(doc, system, type, level, a, b),
        2 => Conduit.Create(doc, type, a, b, level),
        _ => CableTray.Create(doc, type, a, b, level),
    };

    private static void SetSize(MEPCurve c, double size, double height)
    {
        void Set(BuiltInParameter p, double v)
        {
            if (v > 0 && c.get_Parameter(p) is { IsReadOnly: false } x) x.Set(v);
        }
        switch (c)
        {
            case Pipe: Set(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM, size); break;
            case Conduit: Set(BuiltInParameter.RBS_CONDUIT_DIAMETER_PARAM, size); break;
            case CableTray:
                Set(BuiltInParameter.RBS_CABLETRAY_WIDTH_PARAM, size);
                Set(BuiltInParameter.RBS_CABLETRAY_HEIGHT_PARAM, height);
                break;
            case Duct:
                if (c.get_Parameter(BuiltInParameter.RBS_CURVE_DIAMETER_PARAM) is { IsReadOnly: false }) Set(BuiltInParameter.RBS_CURVE_DIAMETER_PARAM, size);
                else
                {
                    Set(BuiltInParameter.RBS_CURVE_WIDTH_PARAM, size);
                    Set(BuiltInParameter.RBS_CURVE_HEIGHT_PARAM, height);
                }
                break;
        }
    }

    /// <summary>Elbow for two, tee for three (two in line), cross for four (two pairs in line).</summary>
    private static void Join(Document doc, List<MEPCurve> curves, XYZ at, List<string> problems)
    {
        if (curves.Count < 2) return;
        if (curves.Count == 2)
        {
            MepGeometry.Elbow(curves[0], curves[1], at, problems);
            return;
        }
        var ends = curves.Select(c => MepGeometry.EndAt(c, at)).ToList();
        XYZ Dir(Connector c) => c.CoordinateSystem.BasisZ;
        bool InLine(int i, int j) => Dir(ends[i]).DotProduct(Dir(ends[j])) < -0.999;
        try
        {
            if (curves.Count == 3)
            {
                var pair = new[] { (0, 1, 2), (0, 2, 1), (1, 2, 0) }.FirstOrDefault(p => InLine(p.Item1, p.Item2));
                if (pair == default && !InLine(0, 1)) { problems.Add("Three lines meet without two in line: no tee was placed there."); return; }
                doc.Create.NewTeeFitting(ends[pair.Item1], ends[pair.Item2], ends[pair.Item3]);
            }
            else if (curves.Count == 4)
            {
                int partner = new[] { 1, 2, 3 }.FirstOrDefault(j => InLine(0, j));
                if (partner == 0) { problems.Add("Four lines meet without two pairs in line: no cross was placed there."); return; }
                var rest = new[] { 1, 2, 3 }.Where(j => j != partner).ToArray();
                doc.Create.NewCrossFitting(ends[0], ends[partner], ends[rest[0]], ends[rest[1]]);
            }
            else problems.Add($"{curves.Count} lines meet at one point: join them by hand.");
        }
        catch (Exception ex)
        {
            problems.Add($"A {(curves.Count == 3 ? "tee" : "cross")} could not be placed ({ex.Message.TrimEnd('.')}). Check the routing preferences.");
        }
    }

    // ------------------------------------------------------------------ lines

    private static List<(XYZ A, XYZ B)> SelectedLines(UIDocument uidoc)
    {
        var doc = uidoc.Document;
        return uidoc.Selection.GetElementIds().Select(doc.GetElement).OfType<CurveElement>()
            .Select(c => c.GeometryCurve).OfType<Line>().Select(l => (l.GetEndPoint(0), l.GetEndPoint(1))).ToList();
    }

    /// <summary>Lines of a DWG: the whole layer of the first pick, or each line picked.</summary>
    private static (List<(XYZ A, XYZ B)> Lines, string Source) PickCadLines(UIDocument uidoc, bool wholeLayer)
    {
        var doc = uidoc.Document;
        var first = uidoc.Selection.PickObject(ObjectType.PointOnElement, new ImportFilter(), "Pick a line in the DWG");
        var import = (ImportInstance)doc.GetElement(first);
        var styleId = import.GetGeometryObjectFromReference(first)?.GraphicsStyleId ?? ElementId.InvalidElementId;
        var all = CadLines(import, styleId);
        string layer = doc.GetElement(styleId) is GraphicsStyle gs ? gs.GraphicsStyleCategory?.Name ?? gs.Name : "the picked layer";
        if (wholeLayer) return (all, $"layer {layer}");

        var picked = new List<(XYZ A, XYZ B)>();
        void Take(Reference r)
        {
            var near = all.OrderBy(l => Line.CreateBound(l.A, l.B).Distance(r.GlobalPoint)).FirstOrDefault();
            if (near != default && !picked.Contains(near)) picked.Add(near);
        }
        Take(first);
        while (true)
        {
            Reference next;
            try { next = uidoc.Selection.PickObject(ObjectType.PointOnElement, new ImportFilter(), $"{picked.Count} line(s) picked. Pick the next line on {layer}, or Esc to finish"); }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException) { break; }
            Take(next);
        }
        return (picked, $"{picked.Count} picked line(s) on {layer}");
    }

    /// <summary>Straight lines (and the sides of polylines) on one layer of a DWG, in model coordinates, blocks included.</summary>
    private static List<(XYZ A, XYZ B)> CadLines(ImportInstance import, ElementId styleId)
    {
        var lines = new List<(XYZ A, XYZ B)>();
        void Walk(GeometryElement geometry)
        {
            foreach (var g in geometry)
            {
                switch (g)
                {
                    case GeometryInstance gi:
                        Walk(gi.GetInstanceGeometry());
                        break;
                    case Line l when l.GraphicsStyleId == styleId && l.IsBound && l.Length > MepGeometry.Same:
                        lines.Add((l.GetEndPoint(0), l.GetEndPoint(1)));
                        break;
                    case PolyLine p when p.GraphicsStyleId == styleId:
                        var c = p.GetCoordinates();
                        for (int i = 0; i + 1 < c.Count; i++)
                            if (c[i].DistanceTo(c[i + 1]) > MepGeometry.Same) lines.Add((c[i], c[i + 1]));
                        break;
                }
            }
        }
        Walk(import.get_Geometry(new Options { IncludeNonVisibleObjects = false }));
        return lines;
    }
}

/// <summary>
/// Bypass: lifts (or drops, or moves sideways) the part of a run between two points, with risers at 90° or at an
/// angle, to get round an obstacle. Several parallel runs can be done at once with the same two points.
/// </summary>
[Transaction(TransactionMode.Manual)]
public sealed class BypassCommand : MepCommand
{
    protected override string Name => "Bypass";

    private static readonly double[] Angles = { 90, 60, 45, 30 };

    protected override Result Run(UIDocument uidoc)
    {
        var doc = uidoc.Document;
        var curves = uidoc.Selection.GetElementIds().Select(doc.GetElement).Where(MepGeometry.IsStraight).Cast<MEPCurve>().ToList();
        XYZ p1, p2;
        if (curves.Count == 0)
        {
            var (curve, first) = PickOne(uidoc, "Click the run on one side of the obstacle");
            curves.Add(curve);
            p1 = first;
            p2 = PickPointOn(uidoc, "Click the run on the other side of the obstacle");
        }
        else
        {
            p1 = PickPointOn(uidoc, $"{curves.Count} run(s) selected. Click one side of the obstacle on any of them");
            p2 = PickPointOn(uidoc, "Click the other side of the obstacle");
        }

        var form = new MepForm(doc, "Bypass", $"{curves.Count} run(s). The part between the two points moves round the obstacle.");
        var way = form.Choice("Go", "Over (up)", "Under (down)", "Left (in plan)", "Right (in plan)");
        var distance = form.Length("By", 1.0);
        var angle = form.Choice("Riser angle", "90°", "60°", "45°", "30°");
        if (!form.Show()) return Result.Cancelled;

        return Change(doc, problems =>
        {
            int done = 0;
            foreach (var c in curves)
            {
                try
                {
                    Bypass(c, p1, p2, way(), distance(), Angles[angle()], problems);
                    done++;
                }
                catch (Exception ex)
                {
                    problems.Add($"{MepGeometry.KindOf(c)} {c.Id}: {ex.Message}");
                }
            }
            return $"{done} of {curves.Count} run(s) bypassed.";
        });
    }

    private static void Bypass(MEPCurve c, XYZ pick1, XYZ pick2, int way, double distance, double angle, List<string> problems)
    {
        var line = MepGeometry.LineOf(c);
        XYZ a = line.GetEndPoint(0), b = line.GetEndPoint(1), u = (b - a).Normalize();
        double t1 = (pick1 - a).DotProduct(u), t2 = (pick2 - a).DotProduct(u);
        if (t1 > t2) (t1, t2) = (t2, t1);
        double length = a.DistanceTo(b);
        XYZ offset;
        if (way < 2) offset = XYZ.BasisZ * (way == 0 ? distance : -distance);
        else
        {
            var n = MepGeometry.PlanNormal(u) ?? throw new InvalidOperationException("a vertical run has no left or right; use over or under");
            offset = n * (way == 2 ? distance : -distance);
        }
        if (Math.Abs(offset.Normalize().DotProduct(u)) > 0.01) throw new InvalidOperationException("the run goes in the bypass direction already");
        double jog = angle >= 89.9 ? 0 : distance / Math.Tan(angle * Math.PI / 180);
        double margin = 0.25;
        if (t1 < margin || t2 > length - margin) throw new InvalidOperationException("both points must be on the run, away from its ends");
        if (t2 - t1 < 2 * jog + margin) throw new InvalidOperationException($"the two points are too close for a {angle:0}° bypass of this height; pick them further apart or use a steeper angle");

        XYZ p1 = a + u * t1, p2 = a + u * t2;
        XYZ q1 = p1 + offset + u * jog, q2 = p2 + offset - u * jog;
        var last = MepGeometry.Split(c, p2);   // c: a–p2, last: p2–b
        MepGeometry.SetLine(c, a, p1);         // c: a–p1
        var up = MepGeometry.Clone(c, p1, q1);
        var over = MepGeometry.Clone(c, q1, q2);
        var down = MepGeometry.Clone(c, q2, p2);
        MepGeometry.Elbow(c, up, p1, problems);
        MepGeometry.Elbow(up, over, q1, problems);
        MepGeometry.Elbow(over, down, q2, problems);
        MepGeometry.Elbow(down, last, p2, problems);
    }
}
