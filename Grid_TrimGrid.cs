using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;

namespace Brand_25
{
    // Trim/Extend Multiple, for grid 2D extents. Pick a straight or arc detail line, then
    // box grids until right-click > Cancel or Esc. Each box applies immediately.
    //
    //   - Grid crosses the boundary (trim): the boxed side is KEPT, as in Revit's Trim.
    //   - Grid stops short (extend): the end nearer the boundary moves to it.
    //
    // A straight boundary is treated as infinite; an arc stays exactly as drawn, so a
    // grid whose line misses the arc is left alone. The grid's own line is always
    // extended along its direction. If the grid's line meets an arc twice, the crossing
    // nearest to where it was boxed is used. Only the moved end is switched to 2D.
    [Transaction(TransactionMode.Manual)]
    public class Grid_TrimGrid : IExternalCommand
    {
        private const string credit = "Last Modified by Lok on 2026-12-11. Beta 0.93";

        private const double MmPerFt = 304.8;
        private const double BoxToleranceMm = 3.0;   // paper mm, lets a tiny box still count
        private const double BubbleReachMm = 10.0;   // paper mm, bubble drawn beyond the grid end

        // The boundary in view 2D coordinates: an infinite straight line, or a fixed arc.
        private class Boundary
        {
            public bool IsArc;

            // Straight: any point on the line, and its unit normal.
            public XYZ Origin;
            public XYZ Normal;

            // Arc: centre, radius, and the counter-clockwise sweep that the arc covers.
            public XYZ Centre;
            public double Radius;
            public bool Full;
            public double CcwFrom;
            public double CcwSweep;

            public static Boundary FromLine(View view, Line line)
            {
                XYZ a = ToView(view, line.GetEndPoint(0));
                XYZ b = ToView(view, line.GetEndPoint(1));
                XYZ direction = (b - a).Normalize();
                return new Boundary { Origin = a, Normal = new XYZ(-direction.Y, direction.X, 0) };
            }

            public static Boundary FromArc(View view, Arc arc)
            {
                XYZ start = ToView(view, arc.GetEndPoint(0));
                XYZ end = ToView(view, arc.GetEndPoint(1));
                XYZ middle = ToView(view, arc.Evaluate(0.5, true));
                XYZ centre = ToView(view, arc.Center);

                double angleStart = AngleOf(start, centre);
                double toMiddle = NormAngle(AngleOf(middle, centre) - angleStart);
                double toEnd = NormAngle(AngleOf(end, centre) - angleStart);

                Boundary boundary = new Boundary
                {
                    IsArc = true,
                    Centre = centre,
                    Radius = arc.Radius,
                    Full = arc.IsClosed || start.DistanceTo(end) < 1e-9
                };

                if (toMiddle < toEnd)
                {
                    // Start > middle > end runs counter-clockwise.
                    boundary.CcwFrom = angleStart;
                    boundary.CcwSweep = toEnd;
                }
                else
                {
                    boundary.CcwFrom = AngleOf(end, centre);
                    boundary.CcwSweep = NormAngle(angleStart - boundary.CcwFrom);
                }
                return boundary;
            }

            // Where the infinite line through v0 and v1 meets the boundary, as positions
            // along the grid (0 = v0, 1 = v1; outside 0-1 means beyond an end).
            public List<double> Cuts(XYZ v0, XYZ v1)
            {
                List<double> cuts = new List<double>();
                XYZ d = v1 - v0;

                if (!IsArc)
                {
                    if (Math.Abs(d.Normalize().DotProduct(Normal)) < 1e-6) return cuts; // parallel
                    double s0 = (v0 - Origin).DotProduct(Normal);
                    double s1 = (v1 - Origin).DotProduct(Normal);
                    cuts.Add(s0 / (s0 - s1));
                    return cuts;
                }

                // |v0 + t d - centre|^2 = radius^2
                XYZ f = v0 - Centre;
                double a = d.DotProduct(d);
                double b = 2.0 * f.DotProduct(d);
                double c = f.DotProduct(f) - Radius * Radius;
                double discriminant = b * b - 4.0 * a * c;
                if (a < 1e-18 || discriminant < 0) return cuts;

                double root = Math.Sqrt(discriminant);
                foreach (double t in new[] { (-b - root) / (2.0 * a), (-b + root) / (2.0 * a) })
                {
                    if (cuts.Any(existing => Math.Abs(existing - t) < 1e-9)) continue; // tangent: one point
                    XYZ point = v0 + d * t;
                    if (Full || NormAngle(AngleOf(point, Centre) - CcwFrom) <= CcwSweep + 1e-6)
                        cuts.Add(t);
                }
                return cuts;
            }

            public string Describe() => IsArc
                ? $"arc, centre {Mm(Centre)} mm, radius {Radius * MmPerFt:F0} mm{(Full ? ", full circle" : "")}"
                : "straight line (treated as infinite)";

            private static double AngleOf(XYZ p, XYZ centre) => Math.Atan2(p.Y - centre.Y, p.X - centre.X);

            private static double NormAngle(double angle)
            {
                angle %= 2.0 * Math.PI;
                if (angle < 0) angle += 2.0 * Math.PI;
                return angle > 2.0 * Math.PI - 1e-9 ? 0.0 : angle;
            }
        }

        private struct Rect
        {
            public double MinU, MaxU, MinV, MaxV;
        }

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIDocument uiDoc = commandData.Application.ActiveUIDocument;
            Document doc = uiDoc.Document;
            View view = doc.ActiveView;

            if (view.ViewType != ViewType.FloorPlan &&
                view.ViewType != ViewType.CeilingPlan &&
                view.ViewType != ViewType.AreaPlan)
            {
                new Warning("...um...", "Did you forget to set the Active View to a Plan before we proceed?", credit).ShowDialog();
                return Result.Cancelled;
            }

            StringBuilder log = new StringBuilder();
            List<string> issues = new List<string>();
            string logPath = Path.Combine(Path.GetTempPath(), $"GridTrimExtend_{DateTime.Now:yyyyMMdd_HHmmss}.txt");

            int boxCount = 0;
            int changed = 0;
            int commits = 0;
            int noMeet = 0;
            Exception failure = null;

            try
            {
                log.AppendLine($"Grid Trim/Extend - {credit}");
                log.AppendLine($"Run: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                log.AppendLine($"Project: {doc.Title}");
                log.AppendLine($"View: {view.Name} ({view.ViewType}), scale 1:{view.Scale}");
                log.AppendLine($"RightDirection: {view.RightDirection}   UpDirection: {view.UpDirection}");

                if (!new FilteredElementCollector(doc, view.Id).OfClass(typeof(Grid)).Any())
                {
                    new Warning("Oops...", "No grids are visible in this view.", credit).ShowDialog();
                    return Result.Cancelled;
                }

                DetailCurve boundaryElement = PickBoundary(uiDoc, log, out Curve boundaryCurve);
                if (boundaryElement == null)
                    return Result.Cancelled;

                Boundary boundary = boundaryCurve is Arc arc
                    ? Boundary.FromArc(view, arc)
                    : Boundary.FromLine(view, (Line)boundaryCurve);

                log.AppendLine($"Boundary: detail curve Id {boundaryElement.Id.Value}, {boundary.Describe()}");
                WriteLog(logPath, log);

                // Keeps the boundary highlighted while boxing.
                uiDoc.Selection.SetElementIds(new List<ElementId> { boundaryElement.Id });

                using (TransactionGroup group = new TransactionGroup(doc, "LW_Trim/Extend Grid Lines"))
                {
                    group.Start();

                    try
                    {
                        while (true)
                        {
                            PickedBox box;
                            try
                            {
                                box = uiDoc.Selection.PickBox(PickBoxStyle.Crossing,
                                    "Box the grids on the side to keep (2D extents, this view only). Right-click > Cancel or Esc to finish.");
                            }
                            catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                            {
                                log.AppendLine();
                                log.AppendLine("Selection ended (Esc, right-click Cancel, or view change).");
                                break;
                            }

                            boxCount++;
                            changed += ProcessBox(doc, view, box, boxCount, boundary, log, issues, ref commits, ref noMeet);
                            uiDoc.RefreshActiveView();
                            WriteLog(logPath, log);
                        }
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                        log.AppendLine($"ERROR: {ex}");
                    }

                    // Keep whatever was already changed, as a single Undo entry.
                    if (commits > 0) group.Assimilate();
                    else group.RollBack();
                }

                uiDoc.Selection.SetElementIds(new List<ElementId>());
            }
            catch (Exception ex)
            {
                failure = ex;
                log.AppendLine($"ERROR: {ex}");
            }

            log.AppendLine();
            log.AppendLine($"Boxes: {boxCount}   Grid changes: {changed}   Issues: {issues.Count}");
            foreach (string issue in issues) log.AppendLine(issue);
            bool logWritten = WriteLog(logPath, log);

            if (failure == null && boxCount == 0)
                return Result.Cancelled;

            string summary = failure == null
                ? $"{changed} grid change(s) made with {boxCount} box(es)."
                : $"An error occurred: {failure.Message}";
            if (noMeet > 0) summary += $"\n\n{noMeet} grid(s) did not meet the arc.";
            if (issues.Count > 0) summary += $"\n\n{issues.Count} issues founded - see log";
            if (!logWritten) summary += "\n\nThe log file could not be written.";

            // Test build: the Log Folder button is always offered.
            new Warning("Trim/Extend Grids", summary, credit,
                revealPath: logWritten ? logPath : null).ShowDialog();

            // Returning anything but Succeeded would make Revit undo the committed boxes.
            if (commits > 0 || failure == null) return Result.Succeeded;

            message = failure.Message;
            return Result.Failed;
        }

        // Asks until a straight or arc detail line is picked. Returns null if the user cancels.
        private DetailCurve PickBoundary(UIDocument uiDoc, StringBuilder log, out Curve curve)
        {
            curve = null;
            while (true)
            {
                Reference reference;
                try
                {
                    reference = uiDoc.Selection.PickObject(ObjectType.Element, new DetailCurveSelectionFilter(),
                        "Pick the detail line or arc to trim/extend grids to (2D extents, this view only).");
                }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                {
                    return null;
                }

                DetailCurve picked = uiDoc.Document.GetElement(reference) as DetailCurve;
                Curve geometry = picked?.GeometryCurve;
                if (geometry is Line || geometry is Arc)
                {
                    curve = geometry;
                    return picked;
                }

                log.AppendLine($"Boundary rejected: {geometry?.GetType().Name ?? "unknown"} is not a straight line or an arc.");
                new Warning("...um...", "Please choose a straight or arc detail line.", credit).ShowDialog();
            }
        }

        // Applies one box, in its own transaction. Returns the number of grids changed.
        private int ProcessBox(Document doc, View view, PickedBox box, int boxNumber, Boundary boundary,
            StringBuilder log, List<string> issues, ref int commits, ref int noMeet)
        {
            // PickedBox gives the two corners in the order picked, not a true min/max.
            XYZ a = ToView(view, box.Min);
            XYZ b = ToView(view, box.Max);
            double tolerance = BoxToleranceMm * view.Scale / MmPerFt;
            double reach = BubbleReachMm * view.Scale / MmPerFt;

            Rect rect = new Rect
            {
                MinU = Math.Min(a.X, b.X) - tolerance,
                MaxU = Math.Max(a.X, b.X) + tolerance,
                MinV = Math.Min(a.Y, b.Y) - tolerance,
                MaxV = Math.Max(a.Y, b.Y) + tolerance
            };

            log.AppendLine();
            log.AppendLine($"=== Box {boxNumber} ===");
            log.AppendLine($"  Picked (view mm): {Mm(a)} to {Mm(b)}");

            // Re-read every box, because earlier boxes change the grids.
            List<Grid> grids = new FilteredElementCollector(doc, view.Id)
                .OfClass(typeof(Grid))
                .Cast<Grid>()
                .ToList();

            int hits = 0;
            int count = 0;

            using (Transaction t = new Transaction(doc, "LW_Trim/Extend Grid Lines"))
            {
                t.Start();

                foreach (Grid grid in grids)
                {
                    try
                    {
                        Curve curve = grid.GetCurvesInView(DatumExtentType.ViewSpecific, view).FirstOrDefault();
                        if (curve == null) continue;

                        if (!(curve is Line))
                        {
                            List<XYZ> points = curve.Tessellate().Select(p => ToView(view, p)).ToList();
                            bool touched = Enumerable.Range(0, points.Count - 1)
                                .Any(i => Clip(points[i], points[i + 1], rect, out _, out _));
                            if (!touched) continue;

                            hits++;
                            string issue = $"Box {boxNumber}: Grid '{grid.Name}' is not straight; skipped.";
                            issues.Add(issue);
                            log.AppendLine($"  {issue}");
                            continue;
                        }

                        XYZ p0 = curve.GetEndPoint(0);
                        XYZ p1 = curve.GetEndPoint(1);
                        XYZ v0 = ToView(view, p0);
                        XYZ v1 = ToView(view, p1);
                        XYZ along = (v1 - v0).Normalize();

                        // Where on the grid was it boxed? 0 = End0, 1 = End1.
                        double boxedAt;
                        if (Clip(v0, v1, rect, out double enter, out double leave)) boxedAt = (enter + leave) / 2.0;
                        else if (Clip(v0, v0 - along * reach, rect, out _, out _)) boxedAt = 0.0;
                        else if (Clip(v1, v1 + along * reach, rect, out _, out _)) boxedAt = 1.0;
                        else continue;

                        hits++;
                        string state = $"  Grid '{grid.Name}' (Id {grid.Id.Value}): " +
                            $"End0 {Mm(v0)} {grid.GetDatumExtentTypeInView(DatumEnds.End0, view)}, " +
                            $"End1 {Mm(v1)} {grid.GetDatumExtentTypeInView(DatumEnds.End1, view)}";
                        log.AppendLine(state);

                        // Positions where the grid's line meets the boundary: 0 = End0, 1 = End1.
                        List<double> cuts = boundary.Cuts(v0, v1);
                        if (cuts.Count == 0)
                        {
                            if (boundary.IsArc)
                            {
                                noMeet++;
                                log.AppendLine("    The grid's line does not meet the arc; nothing to do.");
                            }
                            else
                            {
                                log.AppendLine("    Parallel to the boundary; nothing to do.");
                            }
                            continue;
                        }

                        // With two crossings (arc only), the one nearest to where it was boxed.
                        double cut = cuts.OrderBy(c => Math.Abs(c - boxedAt)).First();
                        if (cuts.Count > 1)
                            log.AppendLine($"    Meets the arc at {cuts[0]:F3} and {cuts[1]:F3}; using {cut:F3}.");
                        double shortest = doc.Application.ShortCurveTolerance;
                        double nearZero = shortest / v0.DistanceTo(v1);

                        if (Math.Abs(cut) <= nearZero || Math.Abs(cut - 1.0) <= nearZero)
                        {
                            log.AppendLine("    Already ends on the boundary; nothing to do.");
                            continue;
                        }

                        DatumEnds moved;
                        string action;
                        if (cut > 0.0 && cut < 1.0)
                        {
                            moved = boxedAt < cut ? DatumEnds.End1 : DatumEnds.End0;
                            action = $"trim (boxed at {boxedAt:F3}, boundary at {cut:F3})";
                        }
                        else
                        {
                            moved = cut < 0.0 ? DatumEnds.End0 : DatumEnds.End1;
                            action = $"extend (boundary at {cut:F3})";
                        }

                        // Interpolating the original 3D end points keeps the grid's Z.
                        XYZ target = p0 + (p1 - p0) * cut;
                        XYZ newP0 = moved == DatumEnds.End0 ? target : p0;
                        XYZ newP1 = moved == DatumEnds.End1 ? target : p1;

                        if (newP0.DistanceTo(newP1) <= shortest)
                        {
                            log.AppendLine("    Result would be too short; skipped.");
                            continue;
                        }

                        using (SubTransaction step = new SubTransaction(doc))
                        {
                            step.Start();
                            grid.SetDatumExtentType(moved, view, DatumExtentType.ViewSpecific);
                            grid.SetCurveInView(DatumExtentType.ViewSpecific, view, Line.CreateBound(newP0, newP1));
                            step.Commit();
                        }

                        doc.Regenerate();
                        Curve result = grid.GetCurvesInView(DatumExtentType.ViewSpecific, view).FirstOrDefault();
                        count++;
                        log.AppendLine($"    {action}: moved {moved} to {Mm(ToView(view, target))}");
                        if (result != null)
                            log.AppendLine($"    Read back: End0 {Mm(ToView(view, result.GetEndPoint(0)))}, " +
                                $"End1 {Mm(ToView(view, result.GetEndPoint(1)))}");
                    }
                    catch (Exception ex)
                    {
                        string issue = $"Box {boxNumber}: Grid '{grid.Name}' (Id {grid.Id.Value}) could not be changed ({ex.Message}).";
                        issues.Add(issue);
                        log.AppendLine($"  {issue}");
                    }
                }

                if (hits == 0) log.AppendLine("  No grid inside the box.");

                if (count == 0)
                {
                    t.RollBack();
                    return 0;
                }

                TransactionStatus status = t.Commit();
                if (status != TransactionStatus.Committed)
                {
                    string issue = $"Box {boxNumber}: transaction ended as {status}; nothing changed.";
                    issues.Add(issue);
                    log.AppendLine($"  {issue}");
                    return 0;
                }
            }

            commits++;
            return count;
        }

        private static XYZ ToView(View view, XYZ p) =>
            new XYZ(p.DotProduct(view.RightDirection), p.DotProduct(view.UpDirection), 0);

        // Liang-Barsky clip. True if segment p-q enters the rectangle; enter/leave are
        // the 0-1 positions along p-q of the part inside it.
        private static bool Clip(XYZ p, XYZ q, Rect r, out double enter, out double leave)
        {
            double du = q.X - p.X, dv = q.Y - p.Y;
            double[] direction = { -du, du, -dv, dv };
            double[] room = { p.X - r.MinU, r.MaxU - p.X, p.Y - r.MinV, r.MaxV - p.Y };
            enter = 0.0;
            leave = 1.0;

            for (int i = 0; i < 4; i++)
            {
                if (Math.Abs(direction[i]) < 1e-12)
                {
                    if (room[i] < 0) return false;
                    continue;
                }

                double s = room[i] / direction[i];
                if (direction[i] < 0) enter = Math.Max(enter, s);
                else leave = Math.Min(leave, s);
                if (enter > leave) return false;
            }
            return true;
        }

        private static string Mm(XYZ p) => $"({p.X * MmPerFt:F0}, {p.Y * MmPerFt:F0})";

        private static bool WriteLog(string path, StringBuilder log)
        {
            try
            {
                File.WriteAllText(path, log.ToString());
                return true;
            }
            catch
            {
                return false;
            }
        }

        // All detail curves can be clicked, so that picking an arc gets an explanation.
        private class DetailCurveSelectionFilter : ISelectionFilter
        {
            public bool AllowElement(Element elem) => elem is DetailCurve;
            public bool AllowReference(Reference reference, XYZ position) => false;
        }
    }
}
