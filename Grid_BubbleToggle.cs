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
    // Box-select bubble toggling. Each box toggles immediately and the command keeps
    // asking for the next one until right-click > Cancel or Esc.
    //
    // What a box toggles, per grid:
    //   - the box touches an end (or its bubble / elbow): that end (both if both touched)
    //   - the box only crosses the grid line: the end nearer the box centre
    //
    // All hit testing is done in the view's own 2D coordinates (RightDirection /
    // UpDirection), so rotated plan views behave the same as unrotated ones.
    [Transaction(TransactionMode.Manual)]
    public class Grid_BubbleToggle : IExternalCommand
    {
        private const string credit = "Last Modified by Lok on 2026-12-11. Beta 0.92";

        private const double MmPerFt = 304.8;
        private const double BoxToleranceMm = 3.0;   // paper mm, lets a tiny box still count
        private const double BubbleReachMm = 10.0;   // paper mm, bubble drawn beyond the grid end

        private static readonly DatumEnds[] BothEnds = { DatumEnds.End0, DatumEnds.End1 };

        // One grid as seen in the active view (view 2D coordinates, model feet).
        private class GridShape
        {
            public Grid Grid;
            public List<XYZ> Line;                                   // tessellated, so arcs work too
            public List<XYZ>[] Reach = new List<XYZ>[2];             // bubble area at End0 / End1
            public XYZ End(int i) => i == 0 ? Line[0] : Line[Line.Count - 1];
        }

        private struct Rect
        {
            public double MinU, MaxU, MinV, MaxV;
            public XYZ Centre => new XYZ((MinU + MaxU) / 2.0, (MinV + MaxV) / 2.0, 0);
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
            string logPath = Path.Combine(Path.GetTempPath(), $"GridBubbleToggle_{DateTime.Now:yyyyMMdd_HHmmss}.txt");

            int boxCount = 0;
            int toggled = 0;
            int commits = 0;
            Exception failure = null;

            try
            {
                XYZ right = view.RightDirection;
                XYZ up = view.UpDirection;

                log.AppendLine($"Grid Bubble Toggle - {credit}");
                log.AppendLine($"Run: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                log.AppendLine($"Project: {doc.Title}");
                log.AppendLine($"View: {view.Name} ({view.ViewType}), scale 1:{view.Scale}");
                log.AppendLine($"RightDirection: {right}   UpDirection: {up}");
                log.AppendLine($"Box tolerance: {BoxToleranceMm} mm, bubble reach: {BubbleReachMm} mm (paper)");

                List<GridShape> shapes = CollectGrids(doc, view, log, issues);
                if (shapes.Count == 0)
                {
                    new Warning("Oops...", "No grids are visible in this view.", credit).ShowDialog();
                    return Result.Cancelled;
                }
                WriteLog(logPath, log);

                using (TransactionGroup group = new TransactionGroup(doc, "LW_Toggle Grid Bubbles"))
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
                                    "Pick two corners of a box across grid ends to toggle bubbles. Right-click > Cancel or Esc to finish.");
                            }
                            catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                            {
                                log.AppendLine();
                                log.AppendLine("Selection ended (Esc, right-click Cancel, or view change).");
                                break;
                            }

                            boxCount++;
                            toggled += ProcessBox(doc, view, box, boxCount, shapes, log, issues, ref commits);
                            uiDoc.RefreshActiveView();

                            // Written after every box, so a crash still leaves a usable log.
                            WriteLog(logPath, log);
                        }
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                        log.AppendLine($"ERROR: {ex}");
                    }

                    // Keep whatever was already toggled, as a single Undo entry.
                    if (commits > 0) group.Assimilate();
                    else group.RollBack();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
                log.AppendLine($"ERROR: {ex}");
            }

            log.AppendLine();
            log.AppendLine($"Boxes: {boxCount}   Bubbles toggled: {toggled}   Issues: {issues.Count}");
            foreach (string issue in issues) log.AppendLine(issue);
            bool logWritten = WriteLog(logPath, log);

            if (failure == null && boxCount == 0)
                return Result.Cancelled;

            string summary = failure == null
                ? $"{toggled} bubble(s) toggled with {boxCount} box(es)."
                : $"An error occurred: {failure.Message}";
            if (issues.Count > 0) summary += $"\n\n{issues.Count} issues founded - see log";
            if (!logWritten) summary += "\n\nThe log file could not be written.";

            // Test build: the Log Folder button is always offered, so the log can be
            // sent back even when nothing was flagged as an issue.
            new Warning("Toggle Grid Bubbles", summary, credit,
                revealPath: logWritten ? logPath : null).ShowDialog();

            // Returning anything but Succeeded would make Revit undo the committed boxes.
            if (commits > 0 || failure == null) return Result.Succeeded;

            message = failure.Message;
            return Result.Failed;
        }

        private List<GridShape> CollectGrids(Document doc, View view, StringBuilder log, List<string> issues)
        {
            List<GridShape> shapes = new List<GridShape>();
            double reach = BubbleReachMm * view.Scale / MmPerFt;

            List<Grid> grids = new FilteredElementCollector(doc, view.Id)
                .OfClass(typeof(Grid))
                .Cast<Grid>()
                .ToList();

            log.AppendLine();
            log.AppendLine($"=== {grids.Count} grid(s) in view (view coordinates, model mm) ===");

            foreach (Grid grid in grids)
            {
                try
                {
                    Curve curve = grid.GetCurvesInView(DatumExtentType.ViewSpecific, view).FirstOrDefault();
                    if (curve == null)
                    {
                        issues.Add($"Grid '{grid.Name}' (Id {grid.Id.Value}): no curve in this view; ignored.");
                        continue;
                    }

                    GridShape shape = new GridShape
                    {
                        Grid = grid,
                        Line = curve.Tessellate().Select(p => ToView(view, p)).ToList()
                    };

                    for (int i = 0; i < 2; i++)
                    {
                        XYZ tangent = curve.ComputeDerivatives(i, true).BasisX.Normalize();
                        XYZ outward = ToView(view, i == 0 ? -tangent : tangent);
                        shape.Reach[i] = new List<XYZ> { shape.End(i), shape.End(i) + outward * reach };

                        // An elbowed bubble sits off the grid line, so test its leader too.
                        try
                        {
                            Leader leader = grid.GetLeader(BothEnds[i], view);
                            if (leader != null)
                            {
                                shape.Reach[i] = new List<XYZ>
                                {
                                    shape.End(i),
                                    ToView(view, leader.Anchor),
                                    ToView(view, leader.Elbow),
                                    ToView(view, leader.End)
                                };
                            }
                        }
                        catch (Exception ex)
                        {
                            log.AppendLine($"  Note: Grid '{grid.Name}' {BothEnds[i]}: leader not read ({ex.Message})");
                        }
                    }

                    shapes.Add(shape);
                    log.AppendLine($"  Grid '{grid.Name}' (Id {grid.Id.Value}) {curve.GetType().Name}: " +
                        $"End0 {Mm(shape.End(0))} bubble={grid.IsBubbleVisibleInView(DatumEnds.End0, view)}, " +
                        $"End1 {Mm(shape.End(1))} bubble={grid.IsBubbleVisibleInView(DatumEnds.End1, view)}");
                }
                catch (Exception ex)
                {
                    issues.Add($"Grid '{grid.Name}' (Id {grid.Id.Value}): could not be read ({ex.Message}); ignored.");
                }
            }

            return shapes;
        }

        // Toggles everything one box hits, in its own transaction. Returns the number of bubbles toggled.
        private int ProcessBox(Document doc, View view, PickedBox box, int boxNumber, List<GridShape> shapes,
            StringBuilder log, List<string> issues, ref int commits)
        {
            // PickedBox gives the two corners in the order picked, not a true min/max.
            XYZ a = ToView(view, box.Min);
            XYZ b = ToView(view, box.Max);
            double tolerance = BoxToleranceMm * view.Scale / MmPerFt;

            Rect rect = new Rect
            {
                MinU = Math.Min(a.X, b.X) - tolerance,
                MaxU = Math.Max(a.X, b.X) + tolerance,
                MinV = Math.Min(a.Y, b.Y) - tolerance,
                MaxV = Math.Max(a.Y, b.Y) + tolerance
            };

            log.AppendLine();
            log.AppendLine($"=== Box {boxNumber} ===");
            log.AppendLine($"  Picked (model mm): {Mm(box.Min)} to {Mm(box.Max)}");
            log.AppendLine($"  Picked (view mm):  {Mm(a)} to {Mm(b)}; tolerance {tolerance * MmPerFt:F0} mm");

            List<(GridShape Shape, int End, string Reason)> hits = new List<(GridShape, int, string)>();

            foreach (GridShape shape in shapes)
            {
                bool hit0 = Crosses(shape.Reach[0], rect);
                bool hit1 = Crosses(shape.Reach[1], rect);

                if (hit0) hits.Add((shape, 0, "end in box"));
                if (hit1) hits.Add((shape, 1, "end in box"));

                if (!hit0 && !hit1 && Crosses(shape.Line, rect))
                {
                    double d0 = rect.Centre.DistanceTo(shape.End(0));
                    double d1 = rect.Centre.DistanceTo(shape.End(1));
                    hits.Add((shape, d0 <= d1 ? 0 : 1,
                        $"line crossed, nearer end (End0 {d0 * MmPerFt:F0} mm, End1 {d1 * MmPerFt:F0} mm)"));
                }
            }

            if (hits.Count == 0)
            {
                var nearest = shapes
                    .SelectMany(s => new[] { 0, 1 }.Select(i => (s.Grid.Name, End: i, Distance: rect.Centre.DistanceTo(s.End(i)))))
                    .OrderBy(x => x.Distance)
                    .First();
                log.AppendLine($"  Nothing hit. Nearest end: Grid '{nearest.Name}' End{nearest.End}, " +
                    $"{nearest.Distance * MmPerFt:F0} mm from box centre.");
                return 0;
            }

            int count = 0;
            using (Transaction t = new Transaction(doc, "LW_Toggle Grid Bubbles"))
            {
                t.Start();

                foreach (var hit in hits)
                {
                    Grid grid = hit.Shape.Grid;
                    DatumEnds end = BothEnds[hit.End];
                    try
                    {
                        bool wasVisible = grid.IsBubbleVisibleInView(end, view);
                        if (wasVisible) grid.HideBubbleInView(end, view);
                        else grid.ShowBubbleInView(end, view);
                        count++;
                        log.AppendLine($"  Grid '{grid.Name}' {end}: {(wasVisible ? "shown -> hidden" : "hidden -> shown")} [{hit.Reason}]");
                    }
                    catch (Exception ex)
                    {
                        string issue = $"Box {boxNumber}: Grid '{grid.Name}' {end} could not be toggled ({ex.Message}).";
                        issues.Add(issue);
                        log.AppendLine($"  {issue}");
                    }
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

        private static bool Crosses(List<XYZ> points, Rect rect)
        {
            for (int i = 0; i < points.Count - 1; i++)
                if (SegmentTouches(points[i], points[i + 1], rect)) return true;
            return false;
        }

        // Liang-Barsky clip: true if any part of segment p-q lies inside the rectangle.
        private static bool SegmentTouches(XYZ p, XYZ q, Rect r)
        {
            double du = q.X - p.X, dv = q.Y - p.Y;
            double[] direction = { -du, du, -dv, dv };
            double[] room = { p.X - r.MinU, r.MaxU - p.X, p.Y - r.MinV, r.MaxV - p.Y };
            double enter = 0.0, leave = 1.0;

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
    }
}
