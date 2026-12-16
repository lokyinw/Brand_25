using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.UI;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Brand_25
{
    [Transaction(TransactionMode.Manual)]
    public class Room_Recentre : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIDocument uidoc = commandData.Application.ActiveUIDocument;
            Document doc = uidoc.Document;
            string credit = "Last Modified by Lok on 2026-12-16. Nightly 0.94";

            try
            {
                // The command works on the rooms of the active view's level and phase, so the
                // active view has to be a floor plan.
                View activeView = doc.ActiveView;
                if (!TryGetFloorPlanLevel(activeView, out _, out Level planLevel))
                {
                    new WarningLarge("Open a Floor Plan",
                        "This command can only be started from a floor plan (not a sheet, ceiling plan or elevation).\n\n" +
                        "Open a floor plan and run it again.", credit).ShowDialog();
                    return Result.Cancelled;
                }

                // Collect all rooms in the project
                FilteredElementCollector collector = new FilteredElementCollector(doc)
                    .OfCategory(BuiltInCategory.OST_Rooms)
                    .WhereElementIsNotElementType();

                List<Room> rooms = collector.Cast<Room>().ToList();

                if (rooms.Count == 0)
                {
                    new Warning("Oops...", "No rooms found in the project.", credit).ShowDialog();
                    return Result.Cancelled;
                }

                // Get the current phase
                Phase activePhase = null;

                Parameter phaseParam = activeView.get_Parameter(BuiltInParameter.VIEW_PHASE);
                if (phaseParam != null && phaseParam.HasValue)
                {
                    ElementId phaseId = phaseParam.AsElementId();
                    activePhase = doc.GetElement(phaseId) as Phase;
                }

                if (activePhase == null)
                {
                    // Assuming the latest phase is the one with the highest sequence number
                    activePhase = new FilteredElementCollector(doc)
                        .OfClass(typeof(Phase))
                        .Cast<Phase>()
                        .OrderByDescending(p => p.get_Parameter(BuiltInParameter.PHASE_SEQUENCE_NUMBER).AsInteger())
                        .FirstOrDefault();
                }

                // Design options the current view shows (across all option sets). Main-model
                // rooms are always included in addition to these.
                HashSet<ElementId> visibleDesignOptionIds = GetVisibleDesignOptionIds(doc, activeView);

                // Only rooms of the active phase AND of the main model / a design option the view
                // shows are offered in the dialog, so nothing else can be selected. The phase is
                // matched on the room's own phase (ROOM_PHASE, not CreatedPhaseId) by element id.
                rooms = rooms
                    .Where(r =>
                        (activePhase == null ||
                         r.get_Parameter(BuiltInParameter.ROOM_PHASE)?.AsElementId() == activePhase.Id) &&
                        (r.DesignOption == null || visibleDesignOptionIds.Contains(r.DesignOption.Id)))
                    .ToList();

                // Rooms on other levels are still listed (greyed out, not selectable), but at
                // least one usable room has to sit on this plan's level.
                if (!rooms.Any(r => r.LevelId == planLevel.Id && r.Area > 0))
                {
                    string scope = activePhase != null
                        ? $"in phase '{activePhase.Name}' and the design options shown in this view"
                        : "in the design options shown in this view";
                    new Warning("Oops...", $"No rooms found on level '{planLevel.Name}' {scope}.", credit).ShowDialog();
                    return Result.Cancelled;
                }

                // Show the room selection window
                Selection_Room roomSelectionWindow = new Selection_Room(rooms, activePhase, visibleDesignOptionIds, credit, planLevel.Id);
                bool? result = roomSelectionWindow.ShowDialog();

                if (result != true || roomSelectionWindow.SelectedRooms == null || roomSelectionWindow.SelectedRooms.Count == 0)
                {
                    return Result.Cancelled; // User canceled or didn't select any rooms
                }

                int movedRooms = 0;
                int skippedNoBoundingBox = 0;
                int skippedAlreadyCentered = 0;

                using (Transaction trans = new Transaction(doc, "LW_Move Rooms to Center"))
                {
                    trans.Start();

                    foreach (Room room in roomSelectionWindow.SelectedRooms)
                    {
                        // Skip rooms without a valid location point
                        if (!(room.Location is LocationPoint locPoint))
                        {
                            skippedNoBoundingBox++;
                            continue;
                        }

                        // Find the best insertion point: the center of the room's largest
                        // inscribed circle, i.e. the point farthest from every wall.
                        // For a simple rectangular room this converges to the same result
                        // as a plain bounding-box center, but it also handles L-shaped,
                        // U-shaped, or notched rooms correctly in the same pass.
                        XYZ centerXY = FindBestRoomCenter(room);
                        if (centerXY == null)
                        {
                            skippedNoBoundingBox++;
                            continue;
                        }

                        XYZ center = new XYZ(centerXY.X, centerXY.Y, locPoint.Point.Z);

                        // Compare only the X and Y coordinates of the points
                        if (!IsAlmostEqualTo2D(locPoint.Point, center))
                        {
                            // Move the room's insertion point to the computed center (X and Y only)
                            locPoint.Point = center;
                            movedRooms++;
                        }
                        else
                        {
                            skippedAlreadyCentered++;
                        }
                    }

                    trans.Commit();
                }

                // Compose the message for the Warning window
                //string messageText =
                //    $"{movedRooms} rooms were moved to their geometric centers.\n\n" +
                //    $"Skipped Rooms:\n" +
                //    $"- {skippedNoBoundingBox} rooms had no valid boundary or location point.\n" +
                //    $"- {skippedAlreadyCentered} rooms were already centered.";

                string messageText = $"{movedRooms} rooms were re-centered";

                // Show the Warning window with the composed message
                new Warning("Re-center Room Tags", messageText, credit).ShowDialog();

                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                // Show the TaskDialog for errors
                TaskDialog.Show("Error", $"An error occurred: {ex.Message}");
                return Result.Failed;
            }
        }

        // True when the view is a floor plan with a level (not a sheet, ceiling plan, structural
        // plan, area plan or elevation). internal because Room_CreateIntElev uses it too.
        internal static bool TryGetFloorPlanLevel(View view, out ViewPlan plan, out Level level)
        {
            plan = view as ViewPlan;
            level = null;
            if (plan == null || plan.ViewType != ViewType.FloorPlan) return false;

            level = plan.GenLevel;
            return level != null;
        }

        // Works out which design options the given view shows, across every option set.
        // The main model is not included: it is always visible, and rooms without a design
        // option are treated as main-model rooms by the caller.
        //
        // The Revit API cannot read a view's Visibility/Graphics > Design Options setting
        // (neither "Automatic" nor an explicit per-set choice), so two steps are used:
        //
        // 1. Probe: an option counts as visible when the view-scoped collector returns at
        //    least one element belonging to it. This reflects whatever the view is really
        //    set to (Automatic or an explicit override). Limit: an option whose elements
        //    are all outside this view (e.g. on another level) leaves no evidence.
        //
        // 2. Automatic fallback, per option set that showed no evidence in step 1:
        //    - if the active option belongs to the set, that option is visible;
        //    - otherwise (no active option in the set), the set's primary option is visible.
        // internal (not private) because Room_CreateIntElev uses the same pre-selection logic.
        internal static HashSet<ElementId> GetVisibleDesignOptionIds(Document doc, View view)
        {
            HashSet<ElementId> visible = new HashSet<ElementId>();

            List<DesignOption> options = new FilteredElementCollector(doc)
                .OfClass(typeof(DesignOption))
                .Cast<DesignOption>()
                .ToList();
            if (options.Count == 0) return visible;   // no design options in the project

            // Step 1: probe the view
            foreach (DesignOption option in options)
            {
                try
                {
                    int count = new FilteredElementCollector(doc, view.Id)
                        .WhereElementIsNotElementType()
                        .WherePasses(new ElementDesignOptionFilter(option.Id))
                        .GetElementCount();
                    if (count > 0) visible.Add(option.Id);
                }
                catch (Exception)
                {
                    // Views that cannot be scoped by a collector (e.g. schedules) throw:
                    // leave the option unproven and let the Automatic fallback decide.
                }
            }

            // Step 2: Automatic fallback for every option set with no evidence
            ElementId activeId = DesignOption.GetActiveDesignOptionId(doc);   // InvalidElementId = main model

            foreach (IGrouping<ElementId, DesignOption> optionSet in options.GroupBy(GetOptionSetId))
            {
                if (optionSet.Any(o => visible.Contains(o.Id))) continue;

                DesignOption activeInSet = optionSet.FirstOrDefault(o => o.Id == activeId);
                if (activeInSet != null)
                {
                    visible.Add(activeInSet.Id);
                }
                else
                {
                    foreach (DesignOption primary in optionSet.Where(o => o.IsPrimary))
                        visible.Add(primary.Id);
                }
            }

            return visible;
        }

        // The option set an option belongs to, read through the "Option Set Id" built-in
        // parameter. The enum member is looked up by name so a Revit version without it
        // still compiles; in that case every option falls into one group (InvalidElementId)
        // and the Automatic fallback treats all options as a single set.
        internal static ElementId GetOptionSetId(DesignOption option)
        {
            if (Enum.TryParse<BuiltInParameter>("OPTION_SET_ID", out BuiltInParameter bip))
            {
                Parameter p = option.get_Parameter(bip);
                if (p != null && p.StorageType == StorageType.ElementId)
                    return p.AsElementId();
            }
            return ElementId.InvalidElementId;
        }

        // Helper method to compare only the X and Y coordinates of two points
        private bool IsAlmostEqualTo2D(XYZ point1, XYZ point2)
        {
            double tolerance = 1e-9; // Tolerance for floating-point comparison
            return Math.Abs(point1.X - point2.X) < tolerance && Math.Abs(point1.Y - point2.Y) < tolerance;
        }

        // Finds the point in the room that is farthest from every boundary wall —
        // i.e. the center of the room's "largest inscribed circle" (LIC).
        //
        // This uses an adaptive search (the same strategy as Mapbox's "polylabel"
        // algorithm): instead of testing every point on a uniform grid, it starts
        // with a coarse set of candidate cells, always expands the most promising
        // one first, and discards branches that can't possibly beat the best
        // point found so far. This finds the same answer as a brute-force grid
        // scan while evaluating far fewer candidate points, and it naturally
        // handles simple rectangular rooms just as well as L-shaped or notched
        // ones — no separate "is the geometric center good enough" check needed.
        private XYZ FindBestRoomCenter(Room room, double precision = 0.05)
        {
            // Get the room's boundary curves
            SpatialElementBoundaryOptions options = new SpatialElementBoundaryOptions();
            IList<IList<BoundarySegment>> boundaries = room.GetBoundarySegments(options);
            if (boundaries == null || boundaries.Count == 0) return null;

            List<Curve> curves = new List<Curve>();
            foreach (IList<BoundarySegment> boundary in boundaries)
            {
                foreach (BoundarySegment segment in boundary)
                {
                    curves.Add(segment.GetCurve());
                }
            }
            if (curves.Count == 0) return null;

            BoundingBoxXYZ bbox = room.get_BoundingBox(null);
            if (bbox == null) return null;

            double z = bbox.Min.Z;
            double minX = bbox.Min.X, minY = bbox.Min.Y;
            double width = bbox.Max.X - minX;
            double height = bbox.Max.Y - minY;
            if (width <= 0 || height <= 0) return null;

            // Signed distance to the boundary: positive inside the room, negative outside.
            // (Distance-to-boundary alone doesn't say which side of the wall you're on,
            // so IsPointInRoom supplies the sign.)
            double SignedDistance(double x, double y)
            {
                XYZ pt = new XYZ(x, y, z);
                double dist = curves.Min(c => c.Distance(pt));
                return room.IsPointInRoom(pt) ? dist : -dist;
            }

            double cellSize = Math.Min(width, height);
            double h = cellSize / 2.0;

            // Best point found so far, seeded with the bounding-box center. For a
            // simple rectangular room this is already the optimal answer, so the
            // search below will confirm it and stop almost immediately.
            double bestX = minX + width / 2.0;
            double bestY = minY + height / 2.0;
            double bestD = SignedDistance(bestX, bestY);

            // Max-heap of candidate cells, ordered by the best distance any point
            // inside that cell could possibly achieve (cell.Distance + cell.HalfSize * sqrt(2)).
            var queue = new PriorityQueue<(double x, double y, double half, double d), double>();

            void Enqueue(double x, double y, double half)
            {
                double d = SignedDistance(x, y);
                double potential = d + half * Math.Sqrt(2);
                queue.Enqueue((x, y, half, d), -potential); // negate: PriorityQueue is min-heap by default
                if (d > bestD)
                {
                    bestX = x;
                    bestY = y;
                    bestD = d;
                }
            }

            // Seed an initial coarse grid of cells covering the whole bounding box
            for (double x = minX; x < minX + width; x += cellSize)
            {
                for (double y = minY; y < minY + height; y += cellSize)
                {
                    Enqueue(x + h, y + h, h);
                }
            }

            while (queue.Count > 0)
            {
                queue.TryDequeue(out var cell, out double negPotential);
                double potential = -negPotential;

                // No remaining cell (this one included) can beat the current best
                // by more than the requested precision — nothing left worth exploring.
                if (potential - bestD <= precision) break;

                // Split into 4 quadrant cells and keep searching
                double half = cell.half / 2.0;
                Enqueue(cell.x - half, cell.y - half, half);
                Enqueue(cell.x + half, cell.y - half, half);
                Enqueue(cell.x - half, cell.y + half, half);
                Enqueue(cell.x + half, cell.y + half, half);
            }

            // bestD > 0 confirms the point actually lands inside the room, not just
            // "closest among a bad set" for a degenerate/self-intersecting boundary.
            return bestD > 0 ? new XYZ(bestX, bestY, z) : null;
        }
    }
}