using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;

namespace Nexus.Agent.Revit.Mep;

/// <summary>
/// Geometry and connection helpers shared by the MEP tools. They work on straight pipe, duct, conduit and cable
/// tray alike: new segments are copies of an existing one (same type, system, size and parameters) moved onto a new
/// line, so nothing has to be chosen twice. Lengths are in Revit's internal unit (feet).
/// </summary>
internal static class MepGeometry
{
    public const double Tolerance = 1e-6;
    /// <summary>Two points closer than this (about 1/32") are the same point.</summary>
    public const double Same = 0.0026;

    /// <summary>A straight pipe, duct, conduit or cable tray (not flex, not a placeholder): what the tools edit.</summary>
    public static bool IsStraight(Element? e) =>
        e is MEPCurve c && c is not FlexPipe && c is not FlexDuct && c.Location is LocationCurve { Curve: Line }
        && !(c is Pipe p && p.IsPlaceholder) && !(c is Duct d && d.IsPlaceholder);

    public static Line LineOf(MEPCurve c) => (Line)((LocationCurve)c.Location).Curve;

    public static string KindOf(MEPCurve c) => c switch
    {
        Pipe => "pipe",
        Duct => "duct",
        Conduit => "conduit",
        CableTray => "cable tray",
        _ => "MEP element",
    };

    public static IEnumerable<Connector> Connectors(Element e)
    {
        var set = e switch
        {
            MEPCurve c => c.ConnectorManager?.Connectors,
            FamilyInstance fi => fi.MEPModel?.ConnectorManager?.Connectors,
            _ => null,
        };
        if (set is null) yield break;
        foreach (Connector c in set)
            if (c.ConnectorType is ConnectorType.End or ConnectorType.Curve) yield return c;
    }

    /// <summary>The end connector of <paramref name="c"/> at (or nearest) <paramref name="point"/>.</summary>
    public static Connector EndAt(MEPCurve c, XYZ point) =>
        Connectors(c).Where(x => x.ConnectorType == ConnectorType.End).OrderBy(x => x.Origin.DistanceTo(point)).First();

    /// <summary>The other end's connections of a connector: elements (and their connectors) it is joined to.</summary>
    public static List<Connector> Partners(Connector c)
    {
        var list = new List<Connector>();
        if (!c.IsConnected) return list;
        foreach (Connector other in c.AllRefs)
            if (other.Owner.Id != c.Owner.Id && other.ConnectorType is ConnectorType.End or ConnectorType.Curve) list.Add(other);
        return list;
    }

    /// <summary>Outside size across the run: outer diameter for round, width for rectangular (feet).</summary>
    public static double Width(MEPCurve c)
    {
        double Get(BuiltInParameter p) => c.get_Parameter(p) is { HasValue: true } x ? x.AsDouble() : 0;
        return c switch
        {
            Pipe => Math.Max(Get(BuiltInParameter.RBS_PIPE_OUTER_DIAMETER), Get(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM)),
            Conduit => Math.Max(Get(BuiltInParameter.RBS_CONDUIT_OUTER_DIAM_PARAM), Get(BuiltInParameter.RBS_CONDUIT_DIAMETER_PARAM)),
            CableTray => Get(BuiltInParameter.RBS_CABLETRAY_WIDTH_PARAM),
            Duct => Math.Max(Get(BuiltInParameter.RBS_CURVE_DIAMETER_PARAM), Get(BuiltInParameter.RBS_CURVE_WIDTH_PARAM)),
            _ => 0,
        };
    }

    /// <summary>Outside size up and down (feet): what top and bottom alignment use.</summary>
    public static double Height(MEPCurve c)
    {
        double Get(BuiltInParameter p) => c.get_Parameter(p) is { HasValue: true } x ? x.AsDouble() : 0;
        return c switch
        {
            CableTray => Get(BuiltInParameter.RBS_CABLETRAY_HEIGHT_PARAM),
            Duct when Get(BuiltInParameter.RBS_CURVE_HEIGHT_PARAM) > 0 => Get(BuiltInParameter.RBS_CURVE_HEIGHT_PARAM),
            _ => Width(c),
        };
    }

    /// <summary>A copy of <paramref name="source"/> (type, system, size, parameters) on the line <paramref name="a"/>–<paramref name="b"/>, not connected.</summary>
    public static MEPCurve Clone(MEPCurve source, XYZ a, XYZ b)
    {
        var doc = source.Document;
        var id = ElementTransformUtils.CopyElement(doc, source.Id, XYZ.Zero).First();
        var copy = (MEPCurve)doc.GetElement(id);
        foreach (var c in Connectors(copy)) foreach (var p in Partners(c)) c.DisconnectFrom(p);
        ((LocationCurve)copy.Location).Curve = Line.CreateBound(a, b);
        return copy;
    }

    /// <summary>Puts <paramref name="c"/> on the line <paramref name="a"/>–<paramref name="b"/> (keeps its direction when it can).</summary>
    public static void SetLine(MEPCurve c, XYZ a, XYZ b) => ((LocationCurve)c.Location).Curve = Line.CreateBound(a, b);

    /// <summary>
    /// Cuts a straight run in two at <paramref name="point"/> (projected onto it). The original keeps the part from its
    /// start; the returned copy is the part to its end and takes over whatever that end was connected to.
    /// </summary>
    public static MEPCurve Split(MEPCurve c, XYZ point)
    {
        var line = LineOf(c);
        XYZ a = line.GetEndPoint(0), b = line.GetEndPoint(1);
        var p = line.Project(point).XYZPoint;
        if (p.DistanceTo(a) < Same * 4 || p.DistanceTo(b) < Same * 4)
            throw new InvalidOperationException("The point is too close to the end of the " + KindOf(c) + ".");
        // What the far end is joined to moves to the copy.
        var far = EndAt(c, b);
        var partners = Partners(far);
        foreach (var x in partners) far.DisconnectFrom(x);
        SetLine(c, a, p);
        var copy = Clone(c, p, b);
        var copyEnd = EndAt(copy, b);
        foreach (var x in partners)
        {
            try { copyEnd.ConnectTo(x); } catch { /* reported by the caller as an open end */ }
        }
        return copy;
    }

    /// <summary>An elbow between the ends of two runs that meet at one point. Null (and a reason) when Revit refuses.</summary>
    public static FamilyInstance? Elbow(MEPCurve first, MEPCurve second, XYZ at, List<string> problems)
    {
        try
        {
            var a = EndAt(first, at);
            var b = EndAt(second, at);
            if (a.Origin.DistanceTo(b.Origin) > 0.01)
            {
                problems.Add("Two ends did not meet, so no elbow was placed.");
                return null;
            }
            // Straight on: a plain connection, no fitting.
            if (Math.Abs(Math.Abs(a.CoordinateSystem.BasisZ.DotProduct(b.CoordinateSystem.BasisZ)) - 1) < 1e-6)
            {
                a.ConnectTo(b);
                return null;
            }
            return first.Document.Create.NewElbowFitting(a, b);
        }
        catch (Exception ex)
        {
            problems.Add($"An elbow could not be placed ({ex.Message.TrimEnd('.')}). Check the routing preferences for an elbow of this size and angle.");
            return null;
        }
    }

    /// <summary>
    /// A tee where <paramref name="branch"/>'s end meets <paramref name="main"/>: the main is split there. Falls back to a
    /// takeoff (tap) when no tee fits. Returns what was placed, or null.
    /// </summary>
    public static FamilyInstance? Tee(MEPCurve main, MEPCurve branch, XYZ at, List<string> problems)
    {
        var doc = main.Document;
        var branchEnd = EndAt(branch, at);
        try
        {
            var second = Split(main, at);
            var c1 = EndAt(main, at);
            var c2 = EndAt(second, at);
            return doc.Create.NewTeeFitting(c1, c2, branchEnd);
        }
        catch (Exception teeError)
        {
            try
            {
                return doc.Create.NewTakeoffFitting(branchEnd, main);
            }
            catch
            {
                problems.Add($"No tee or tap could be placed ({teeError.Message.TrimEnd('.')}). Check the routing preferences for a tee or tap of these sizes.");
                return null;
            }
        }
    }

    /// <summary>Connectors of <paramref name="e"/> joined to nothing.</summary>
    public static List<Connector> OpenEnds(Element e) =>
        Connectors(e).Where(c => c.ConnectorType == ConnectorType.End && !c.IsConnected).ToList();

    /// <summary>
    /// Ordered runs: selected straight elements joined end to end (directly or through two-way fittings such as elbows)
    /// become one chain, so tools like Parallel follow the bends. Each chain is ordered from one free end to the other.
    /// </summary>
    public static List<List<MEPCurve>> Chains(IReadOnlyCollection<MEPCurve> curves)
    {
        var ids = curves.Select(c => c.Id).ToHashSet();
        var neighbours = curves.ToDictionary(c => c.Id, _ => new List<MEPCurve>());
        foreach (var c in curves)
            foreach (var con in Connectors(c).Where(x => x.ConnectorType == ConnectorType.End))
                foreach (var next in Reach(con))
                    if (ids.Contains(next.Id) && next.Id != c.Id && !neighbours[c.Id].Any(n => n.Id == next.Id)) neighbours[c.Id].Add(next);

        var chains = new List<List<MEPCurve>>();
        var seen = new HashSet<ElementId>();
        // Start from ends (one neighbour or none), then whatever is left (loops).
        foreach (var start in curves.OrderBy(c => neighbours[c.Id].Count))
        {
            if (seen.Contains(start.Id)) continue;
            var chain = new List<MEPCurve>();
            var current = start;
            while (current is not null && seen.Add(current.Id))
            {
                chain.Add(current);
                current = neighbours[current.Id].FirstOrDefault(n => !seen.Contains(n.Id));
            }
            chains.Add(chain);
        }
        return chains;
    }

    /// <summary>The straight elements reached from a connector, directly or through a fitting with two connectors.</summary>
    private static IEnumerable<MEPCurve> Reach(Connector from)
    {
        foreach (var p in Partners(from))
        {
            if (p.Owner is MEPCurve c) { yield return c; continue; }
            if (p.Owner is FamilyInstance fi)
            {
                var others = Connectors(fi).Where(x => x.ConnectorType == ConnectorType.End).ToList();
                if (others.Count != 2) continue;
                foreach (var o in others.Where(o => o.Origin.DistanceTo(p.Origin) > Same))
                    foreach (var q in Partners(o))
                        if (q.Owner is MEPCurve qc) yield return qc;
            }
        }
    }

    /// <summary>The corner points of a chain: start, each bend, end.</summary>
    public static List<XYZ> Polyline(List<MEPCurve> chain)
    {
        var lines = chain.Select(LineOf).ToList();
        if (lines.Count == 1) return new List<XYZ> { lines[0].GetEndPoint(0), lines[0].GetEndPoint(1) };
        var points = new List<XYZ>();
        // Orient the first segment away from the second.
        var (a0, b0) = Oriented(lines[0], lines[1]);
        points.Add(a0);
        var previousEnd = b0;
        for (int i = 1; i < lines.Count; i++)
        {
            var line = lines[i];
            XYZ s = line.GetEndPoint(0), e = line.GetEndPoint(1);
            if (s.DistanceTo(previousEnd) > e.DistanceTo(previousEnd)) (s, e) = (e, s);
            // The bend is where the two centre lines cross (the elbow sits between the two ends).
            points.Add(Crossing(points[points.Count - 1], previousEnd, s, e) ?? (previousEnd + s) / 2);
            previousEnd = e;
        }
        points.Add(previousEnd);
        return points;
    }

    private static (XYZ A, XYZ B) Oriented(Line first, Line next)
    {
        XYZ a = first.GetEndPoint(0), b = first.GetEndPoint(1);
        double toNext = Math.Min(b.DistanceTo(next.GetEndPoint(0)), b.DistanceTo(next.GetEndPoint(1)));
        double fromStart = Math.Min(a.DistanceTo(next.GetEndPoint(0)), a.DistanceTo(next.GetEndPoint(1)));
        return fromStart < toNext ? (b, a) : (a, b);
    }

    /// <summary>Where the infinite lines p1–p2 and q1–q2 meet (closest point when they are skew but nearly touch); null when parallel.</summary>
    public static XYZ? Crossing(XYZ p1, XYZ p2, XYZ q1, XYZ q2)
    {
        XYZ d1 = p2 - p1, d2 = q2 - q1, r = p1 - q1;
        double a = d1.DotProduct(d1), e = d2.DotProduct(d2), f = d2.DotProduct(r), b = d1.DotProduct(d2), c = d1.DotProduct(r);
        double denom = a * e - b * b;
        if (Math.Abs(denom) < 1e-9) return null;
        double s = (b * f - c * e) / denom, t = (a * f - b * c) / denom;
        XYZ onP = p1 + d1 * s, onQ = q1 + d2 * t;
        return onP.DistanceTo(onQ) < 0.05 ? (onP + onQ) / 2 : null;
    }

    /// <summary>The horizontal direction square to <paramref name="direction"/> (to its left in plan); null for a vertical run.</summary>
    public static XYZ? PlanNormal(XYZ direction)
    {
        var flat = new XYZ(direction.X, direction.Y, 0);
        if (flat.GetLength() < 1e-6) return null;
        flat = flat.Normalize();
        return new XYZ(-flat.Y, flat.X, 0);
    }

    /// <summary>The middle elevation of a run (feet, internal).</summary>
    public static double MidZ(MEPCurve c) => LineOf(c).Evaluate(0.5, true).Z;
}
