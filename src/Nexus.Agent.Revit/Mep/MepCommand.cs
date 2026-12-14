using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;

namespace Nexus.Agent.Revit.Mep;

/// <summary>
/// Base of the MEP tool commands: checks there is a project, records the use, turns Esc during a pick into a quiet
/// cancel, and shows what could not be done. Each tool changes the model in one transaction (one Undo).
/// </summary>
public abstract class MepCommand : IExternalCommand
{
    protected abstract string Name { get; }

    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        RevitUsage.Command(Name);
        var uidoc = commandData.Application.ActiveUIDocument;
        if (uidoc is null || uidoc.Document.IsFamilyDocument)
        {
            TaskDialog.Show("Nexus", "Open a project first.");
            return Result.Cancelled;
        }
        try
        {
            return Run(uidoc);
        }
        catch (Autodesk.Revit.Exceptions.OperationCanceledException)
        {
            return Result.Cancelled;
        }
        catch (Exception ex)
        {
            AgentApplication.Instance?.Log.Warn($"{Name} failed.", ex);
            TaskDialog.Show("Nexus - " + Name, ex.Message);
            return Result.Failed;
        }
    }

    protected abstract Result Run(UIDocument uidoc);

    /// <summary>Runs <paramref name="work"/> in one transaction; shows what went wrong (if anything) afterwards.</summary>
    protected Result Change(Document doc, Func<List<string>, string> work)
    {
        var problems = new List<string>();
        string summary;
        using (var t = new Transaction(doc, "Nexus: " + Name))
        {
            t.Start();
            try
            {
                summary = work(problems);
            }
            catch
            {
                t.RollBack();
                throw;
            }
            if (t.Commit() != TransactionStatus.Committed)
            {
                TaskDialog.Show("Nexus - " + Name, "Revit did not accept the change, so nothing was changed.");
                return Result.Failed;
            }
        }
        if (problems.Count > 0)
            TaskDialog.Show("Nexus - " + Name, summary + "\n\n" + string.Join("\n", problems.Distinct().Take(12)) + (problems.Distinct().Count() > 12 ? "\n…" : ""));
        return Result.Succeeded;
    }

    // ------------------------------------------------------------------ picking

    /// <summary>Straight pipe, duct, conduit and cable tray only.</summary>
    protected sealed class StraightFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem) => MepGeometry.IsStraight(elem);
        public bool AllowReference(Reference reference, XYZ position) => true;
    }

    /// <summary>The selected straight runs, or asks for them.</summary>
    protected static List<MEPCurve> SelectedOrPick(UIDocument uidoc, string prompt)
    {
        var doc = uidoc.Document;
        var selected = uidoc.Selection.GetElementIds().Select(doc.GetElement).Where(MepGeometry.IsStraight).Cast<MEPCurve>().ToList();
        if (selected.Count > 0) return selected;
        return uidoc.Selection.PickObjects(ObjectType.Element, new StraightFilter(), prompt)
            .Select(r => doc.GetElement(r)).Cast<MEPCurve>().ToList();
    }

    /// <summary>One straight run and where on it it was clicked.</summary>
    protected static (MEPCurve Curve, XYZ Point) PickOne(UIDocument uidoc, string prompt)
    {
        var r = uidoc.Selection.PickObject(ObjectType.Element, new StraightFilter(), prompt);
        var c = (MEPCurve)uidoc.Document.GetElement(r);
        var at = r.GlobalPoint ?? MepGeometry.LineOf(c).Evaluate(0.5, true);
        return (c, at);
    }

    /// <summary>A point on a straight run (works in plans, sections and 3D views alike).</summary>
    protected static XYZ PickPointOn(UIDocument uidoc, string prompt)
    {
        var r = uidoc.Selection.PickObject(ObjectType.PointOnElement, new StraightFilter(), prompt);
        return r.GlobalPoint;
    }

    protected static string Format(Document doc, double feet) => UnitFormatUtils.Format(doc.GetUnits(), SpecTypeId.Length, feet, false);
}
