using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.UI;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Brand_25
{
    [Transaction(TransactionMode.Manual)]
    [Regeneration(RegenerationOption.Manual)]
    public class Room_CreateIntElev : IExternalCommand
    {
        // Name of the option set a design option belongs to, for messages. The set id comes
        // from Room_Recentre.GetOptionSetId, which looks the built-in parameter up by name.
        private static string GetOptionSetName(Document doc, DesignOption option)
        {
            return doc.GetElement(Room_Recentre.GetOptionSetId(option))?.Name ?? "Option Set";
        }

        // Ids of the rooms this view actually shows. A view-scoped collector only returns what
        // the view displays, and that includes its design option settings (which the API cannot
        // read directly), so a room in an option the view does not show is simply absent.
        // Returns null when the result can't be relied on: nothing came back at all (for
        // example the Rooms category is hidden) or the view can't be scoped. The caller then
        // falls back to the option-level detection.
        private static HashSet<ElementId> GetRoomIdsShownInView(Document doc, View view)
        {
            try
            {
                HashSet<ElementId> ids = new HashSet<ElementId>(
                    new FilteredElementCollector(doc, view.Id)
                        .OfCategory(BuiltInCategory.OST_Rooms)
                        .WhereElementIsNotElementType()
                        .ToElementIds());
                return ids.Count > 0 ? ids : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        // Lists rooms that sit in design options, grouped by option, e.g.
        // "'Option 2' of set 'Layout' (4 rooms), 'Option 1' of set 'Finish' (1 room)".
        // Main Model rooms are ignored. Returns null when there is nothing to list.
        private static string FormatRoomsByOption(Document doc, IEnumerable<Room> rooms)
        {
            List<string> entries = rooms
                .Where(r => r.DesignOption != null)
                .GroupBy(r => r.DesignOption.Id)
                .Select(g => (Option: g.First().DesignOption, Count: g.Count()))
                .OrderBy(e => GetOptionSetName(doc, e.Option))
                .ThenBy(e => e.Option.Name)
                .Select(e => $"'{e.Option.Name}' of set '{GetOptionSetName(doc, e.Option)}' " +
                             $"({e.Count} {(e.Count == 1 ? "room" : "rooms")})")
                .ToList();

            return entries.Count == 0 ? null : string.Join(", ", entries);
        }

        // What the view appears to show, for each option set that holds rooms, e.g.
        // "set 'Layout': 'Option 1 (primary)'; set 'Finish': 'Option 2'". Option sets with no
        // rooms are left out: what the view shows for them makes no difference to this command.
        // Returns null when no option set holds rooms.
        private static string DescribeShownOptions(Document doc, IEnumerable<Room> allRooms, HashSet<ElementId> shownOptionIds)
        {
            List<ElementId> setIdsWithRooms = allRooms
                .Where(r => r.DesignOption != null)
                .Select(r => Room_Recentre.GetOptionSetId(r.DesignOption))
                .Distinct()
                .ToList();
            if (setIdsWithRooms.Count == 0) return null;

            List<DesignOption> shown = shownOptionIds
                .Select(id => doc.GetElement(id) as DesignOption)
                .Where(o => o != null)
                .ToList();

            List<string> parts = new List<string>();
            foreach (ElementId setId in setIdsWithRooms)
            {
                string setName = doc.GetElement(setId)?.Name ?? "Option Set";
                List<string> shownInSet = shown
                    .Where(o => Room_Recentre.GetOptionSetId(o) == setId)
                    .Select(o => $"'{o.Name}'")
                    .ToList();
                parts.Add($"set '{setName}': " + (shownInSet.Count == 0 ? "none" : string.Join(", ", shownInSet)));
            }
            return string.Join("; ", parts);
        }

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIApplication uiApp = commandData.Application;
            UIDocument uiDoc = uiApp.ActiveUIDocument;
            Document doc = uiDoc.Document;
            string credit = "Last Modified by Lok on 2026-12-16. Beta 0.84";

            // Create a StringBuilder to log details
            StringBuilder log = new StringBuilder();

            try
            {
                // Step 0: the command only works from a floor plan. That plan is also the one
                // the new elevations are created from, and its level decides which rooms can
                // be selected.
                View activeView = doc.ActiveView;
                if (!Room_Recentre.TryGetFloorPlanLevel(activeView, out ViewPlan planView, out Level planLevel))
                {
                    new WarningLarge("Open a Floor Plan",
                        "This command can only be started from a floor plan (not a sheet, ceiling plan or elevation).\n\n" +
                        "Open a floor plan and run it again.", credit).ShowDialog();
                    return Result.Cancelled;
                }

                // Step 0a: what the project contains, and the active view's phase.
                int phaseCount = doc.Phases.Size;
                bool hasDesignOptions = new FilteredElementCollector(doc)
                    .OfClass(typeof(DesignOption))
                    .GetElementCount() > 0;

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

                // Step 0b: the active design option, and which of the two cases applies.
                //  Case 1: Main Model or a primary option is active.
                //          -> rooms of the Main Model and of ALL primary options are in scope.
                //  Case 2: a secondary option is active.
                //          -> only rooms of that secondary option are in scope.
                // (A room in scope is only offered when the plan actually shows it - Step 0e.)
                ElementId activeOptionId = DesignOption.GetActiveDesignOptionId(doc);   // InvalidElementId = Main Model
                DesignOption activeOption = activeOptionId == ElementId.InvalidElementId
                    ? null
                    : doc.GetElement(activeOptionId) as DesignOption;
                bool isCase2 = activeOption != null && !activeOption.IsPrimary;

                // Step 0c: what the view appears to show. The API cannot read a view's Design
                // Options setting, so it is detected from the view's contents (see
                // Room_Recentre.GetVisibleDesignOptionIds). Nothing here stops the command:
                // which rooms are offered is decided by probing the rooms themselves (Step 0e),
                // so a room the plan cannot show is never offered.
                HashSet<ElementId> visibleDesignOptionIds = Room_Recentre.GetVisibleDesignOptionIds(doc, activeView);

                // Step 0d: collect the rooms. Every level is listed, but rooms not on this
                // plan's level are greyed out in the room window and cannot be selected.
                List<Room> allRooms = new FilteredElementCollector(doc)
                    .OfCategory(BuiltInCategory.OST_Rooms)
                    .WhereElementIsNotElementType()
                    .Cast<Room>()
                    .ToList();

                if (allRooms.Count == 0)
                {
                    new Warning("Oops...", "No rooms found in the project.", credit).ShowDialog();
                    return Result.Cancelled;
                }

                // The phase is matched on the room's own phase (ROOM_PHASE, not CreatedPhaseId)
                // by element id.
                bool InPhase(Room r) =>
                    activePhase == null ||
                    r.get_Parameter(BuiltInParameter.ROOM_PHASE)?.AsElementId() == activePhase.Id;

                // Case 1: Main Model rooms and rooms of every primary option.
                // Case 2: rooms of the active secondary option only.
                bool InScope(Room r) => isCase2
                    ? r.DesignOption != null && r.DesignOption.Id == activeOptionId
                    : r.DesignOption == null || r.DesignOption.IsPrimary;

                // Step 0e: which rooms the plan really shows. Rooms of this level are probed one
                // by one (null = can't tell). That evidence also corrects the detected options:
                // an option with a room of this level in the view is shown, one whose rooms of
                // this level are all missing from the view is not.
                HashSet<ElementId> shownRoomIds = hasDesignOptions ? GetRoomIdsShownInView(doc, activeView) : null;

                HashSet<ElementId> shownOptionIds = new HashSet<ElementId>(visibleDesignOptionIds);
                if (shownRoomIds != null)
                {
                    foreach (IGrouping<ElementId, Room> optionRooms in allRooms
                        .Where(r => r.DesignOption != null && r.LevelId == planLevel.Id && InPhase(r))
                        .GroupBy(r => r.DesignOption.Id))
                    {
                        if (optionRooms.Any(r => shownRoomIds.Contains(r.Id))) shownOptionIds.Add(optionRooms.Key);
                        else shownOptionIds.Remove(optionRooms.Key);
                    }
                }

                // Main Model rooms are always shown. A room of this level in a design option is
                // shown when the probe found it; rooms of other levels (greyed out anyway) go by
                // the option-level detection.
                bool IsShownByView(Room r) =>
                    r.DesignOption == null ||
                    ((r.LevelId == planLevel.Id && shownRoomIds != null)
                        ? shownRoomIds.Contains(r.Id)
                        : shownOptionIds.Contains(r.DesignOption.Id));

                List<Room> phaseRooms = allRooms.Where(InPhase).ToList();
                List<Room> inScope = phaseRooms.Where(InScope).ToList();

                // Offered: in scope AND shown by the plan.
                List<Room> rooms = inScope.Where(IsShownByView).ToList();
                // In scope on this level, but the plan does not show them: not offered.
                List<Room> notShownRooms = inScope
                    .Where(r => r.LevelId == planLevel.Id && !IsShownByView(r)).ToList();

                string levelAndPhase = phaseCount > 1 && activePhase != null
                    ? $"on level '{planLevel.Name}' in phase '{activePhase.Name}'"
                    : $"on level '{planLevel.Name}'";

                string scopeOfOptions = !hasDesignOptions
                    ? ""
                    : isCase2
                        ? $"in '{activeOption.Name}' (option set '{GetOptionSetName(doc, activeOption)}') only"
                        : "in the Main Model and all primary design options";

                string detectedOptions = hasDesignOptions ? DescribeShownOptions(doc, allRooms, shownOptionIds) : null;
                string notShownList = FormatRoomsByOption(doc, notShownRooms);

                if (!rooms.Any(r => r.LevelId == planLevel.Id && r.Area > 0))
                {
                    string emptyMessage = $"No rooms found {levelAndPhase}" + (scopeOfOptions == "" ? "." : $" {scopeOfOptions}.");
                    if (notShownList != null)
                    {
                        emptyMessage += $"\n\nThese rooms are in scope, but this view does not show them: {notShownList}.";
                    }
                    if (detectedOptions != null)
                    {
                        emptyMessage += $"\n\nThis view appears to show: {detectedOptions}.";
                    }
                    if (notShownList != null)
                    {
                        emptyMessage += "\n\nChange the active design option, or this view's Visibility/Graphics > Design Options " +
                                        "setting, then run this command again.";
                    }
                    new WarningLarge("Oops...", emptyMessage, credit).ShowDialog();
                    return Result.Cancelled;
                }

                // Step 0f: tell the user which rooms will be considered. ONE dialog, every run.
                // OK carries on, closing it cancels. The ** pairs are bold (WarningLarge boldMarkup);
                // the non-breaking spaces indent the three attribute lines.
                const string indent = "\u00A0\u00A0\u00A0\u00A0\u00A0\u00A0";

                List<string> lines = new List<string>
                {
                    "Only rooms visible in the active view with the following attributes will be considered:",
                    "",
                    $"{indent}**Level:** {planLevel.Name}",
                    $"{indent}**Phase:** {activePhase?.Name ?? "-"}"
                };
                if (hasDesignOptions)
                {
                    lines.Add($"{indent}**Design Option(s):** " + (isCase2
                        ? $"'{activeOption.Name}' (option set '{GetOptionSetName(doc, activeOption)}') only"
                        : "Main Model and primary design options"));
                }

                lines.Add("");
                lines.Add("Rooms on other levels are greyed out. Re-run the script on plans of other levels if needed.");

                if (hasDesignOptions)
                {
                    lines.Add("");
                    lines.Add("Reminder: Revit fits each new elevation's outline automatically, using the walls of all design options, " +
                              "so check the outlines where options overlap.");
                }

                lines.Add("");
                lines.Add("Click OK to carry on, or close this window to cancel.");

                bool? acknowledged = new WarningLarge("Create Internal Elevations", string.Join("\n", lines), credit,
                    boldMarkup: true).ShowDialog();
                if (acknowledged != true) return Result.Cancelled;

                // Step 1: Collect all elevation view family types
                List<ViewFamilyType> elevViewTypes = new FilteredElementCollector(doc)
                    .OfClass(typeof(ViewFamilyType))
                    .Cast<ViewFamilyType>()
                    .Where(vft => vft.ViewFamily == ViewFamily.Elevation)
                    .ToList();

                if (elevViewTypes.Count == 0)
                {
                    TaskDialog.Show("Error", "No elevation view types found in the document.");
                    return Result.Cancelled;
                }

                // Step 2: Show elevation type selection window
                Selection_ElevType elevTypeWindow = new Selection_ElevType(elevViewTypes, credit,
                    preSelectedTypeName: "160 Internal Elevation");
                if (elevTypeWindow.ShowDialog() != true || elevTypeWindow.SelectedElevType == null)
                {
                    return Result.Cancelled;
                }
                ViewFamilyType selectedElevType = elevTypeWindow.SelectedElevType;

                // `rooms` holds the rooms in scope (Step 0d); the window greys out the ones that
                // are not on this plan's level.

                // Show the room selection window
                Selection_Room roomWindow = new Selection_Room(rooms, activePhase, planLevel.Id, credit);
                if (roomWindow.ShowDialog() != true || roomWindow.SelectedRooms == null || !roomWindow.SelectedRooms.Any())
                {
                    return Result.Cancelled;
                }

                // Step 6: Create internal elevations for selected rooms.
                // Rooms are processed in batches, each in its own Transaction, instead of
                // one giant Transaction for the whole selection. A single long-running
                // transaction accumulates pending-change bookkeeping that made each later
                // room noticeably slower than the first (confirmed by profiling). Committing
                // periodically resets that cost. The TransactionGroup + Assimilate() keeps
                // all of it as a single "LW_Create Internal Elevations" entry in Revit's
                // Undo list, so the batching is invisible to the user.
                const int roomsPerBatch = 5;

                int totalElevationsCreated = 0;
                List<string> issues = new List<string>();

                // Views queued for crop-shape adjustment, done as a SEPARATE pass after
                // all elevations exist and their creating transactions have committed.
                // A control test confirmed GetCropShape -> modify -> SetCropShape works
                // fine on an already-existing, already-regenerated view — the repeated
                // failures earlier were from doing this immediately inside the same
                // transaction as the view's own creation, not from the geometry itself.
                List<(ViewSection view, double topZ, double floorZ)> cropAdjustQueue =
                    new List<(ViewSection, double, double)>();

                using (TransactionGroup transGroup = new TransactionGroup(doc, "LW_Create Internal Elevations"))
                {
                    transGroup.Start();

                    // Room bounding boxes only reflect a room's real 3D extent (capped by
                    // whatever ceiling/roof/floor bounds it above) when Volume Computations
                    // is turned on. Snapshot the current setting, force it on for this
                    // command's duration, and restore it afterward so we don't leave a
                    // side effect on the project.
                    AreaVolumeSettings areaVolumeSettings = AreaVolumeSettings.GetAreaVolumeSettings(doc);
                    bool originalComputeVolumes = areaVolumeSettings.ComputeVolumes;
                    log.AppendLine($"Volume Computations was originally: {(originalComputeVolumes ? "ON" : "OFF")}");

                    if (!originalComputeVolumes)
                    {
                        using (Transaction volTrans = new Transaction(doc, "LW_Enable Volume Computations"))
                        {
                            volTrans.Start();
                            areaVolumeSettings.ComputeVolumes = true;
                            volTrans.Commit();
                        }
                        // Belt-and-suspenders: Transaction.Commit() already forces a full
                        // regeneration, but this guarantees room bounding boxes are current
                        // before we start reading them below.
                        doc.Regenerate();
                        log.AppendLine("Volume Computations temporarily enabled.");
                    }

                    List<Room> selectedRooms = roomWindow.SelectedRooms.ToList();
                    for (int batchStart = 0; batchStart < selectedRooms.Count; batchStart += roomsPerBatch)
                    {
                        List<Room> batch = selectedRooms.Skip(batchStart).Take(roomsPerBatch).ToList();

                        using (Transaction trans = new Transaction(doc, "LW_Create Internal Elevations"))
                        {
                            trans.Start();

                            foreach (Room room in batch)
                            {
                                log.AppendLine($"Processing Room: {room.Name} (ID: {room.Id})");

                                int elevationsCreated = CreateElevationsForRoom(doc, room, selectedElevType, planView, log, issues, cropAdjustQueue);
                                totalElevationsCreated += elevationsCreated;

                                log.AppendLine($"Created {elevationsCreated} elevations for Room: {room.Name} (ID: {room.Id})");
                                log.AppendLine();
                            }

                            trans.Commit();
                        }
                    }

                    // Restore Volume Computations to whatever it was before this command ran.
                    if (!originalComputeVolumes)
                    {
                        using (Transaction volRevertTrans = new Transaction(doc, "LW_Restore Volume Computations"))
                        {
                            volRevertTrans.Start();
                            areaVolumeSettings.ComputeVolumes = originalComputeVolumes;
                            volRevertTrans.Commit();
                        }
                        doc.Regenerate();
                        log.AppendLine($"Volume Computations restored to: {(originalComputeVolumes ? "ON" : "OFF")}");
                    }

                    // Second pass: adjust crop shapes now that every elevation view in the
                    // queue already exists and its creating transaction has committed.
                    // Batched the same way as room processing, for the same reason (avoid
                    // one giant transaction's cumulative slowdown).
                    const int viewsPerBatch = 20; // lighter-weight than element creation, so a larger batch is fine
                    log.AppendLine();
                    log.AppendLine($"=== Adjusting crop shapes for {cropAdjustQueue.Count} view(s) ===");
                    for (int batchStart = 0; batchStart < cropAdjustQueue.Count; batchStart += viewsPerBatch)
                    {
                        var batch = cropAdjustQueue.Skip(batchStart).Take(viewsPerBatch).ToList();

                        using (Transaction trans = new Transaction(doc, "LW_Adjust Elevation Crop"))
                        {
                            trans.Start();
                            foreach (var (view, topZ, floorZ) in batch)
                            {
                                SetElevationCropShape(view, topZ, floorZ, log);
                            }
                            trans.Commit();
                        }
                    }

                    transGroup.Assimilate();
                }

                // Step 7: single summary dialog covering success, issues, and log-write
                // status — replaces the old pattern of a Warning followed by a second,
                // separate TaskDialog.Show that printed the raw log path directly.
                bool hasIssues = issues.Count > 0;

                log.AppendLine($"{totalElevationsCreated} internal elevations created.");
                if (hasIssues)
                {
                    log.AppendLine();
                    log.AppendLine($"=== {issues.Count} Issue(s) ===");
                    foreach (string issue in issues) log.AppendLine(issue);
                }

                string logFilePath = Path.Combine(Path.GetTempPath(), "RoomElevationLog.txt");
                string logWriteError = null;
                try { File.WriteAllText(logFilePath, log.ToString()); }
                catch (Exception ex) { logWriteError = ex.Message; }

                string summary = $"{totalElevationsCreated} internal elevations created.";
                if (hasIssues)
                {
                    summary += $"\n\n{issues.Count} issues founded - see log";
                }
                if (logWriteError != null)
                {
                    summary += $"\n\nLog FAILED to write: {logWriteError}";
                }

                new Warning("Success", summary, credit,
                    revealPath: (logWriteError == null && hasIssues) ? logFilePath : null).ShowDialog();

                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                TaskDialog.Show("Error", $"An error occurred: {ex.Message}\n\nDebug Log:\n{log}");
                return Result.Failed;
            }
        }

        private int CreateElevationsForRoom(Document doc, Room room, ViewFamilyType elevationType,
            ViewPlan planView, StringBuilder log, List<string> issues,
            List<(ViewSection view, double topZ, double floorZ)> cropAdjustQueue)
        {
            int createdElevations = 0;

            // Step 1: The elevations are created from the active floor plan. The room window
            // only lets rooms on that plan's level be selected, so this is just a safeguard.
            if (room.LevelId != planView.GenLevel?.Id)
            {
                string issue = $"Room {room.Name} (ID: {room.Id}): The room is not on the level of the active floor plan.";
                log.AppendLine($"Error: {issue}");
                issues.Add(issue);
                return 0;
            }

            // Step 2: Get room boundary segments and filter out arcs
            IList<IList<BoundarySegment>> boundarySegments = room.GetBoundarySegments(new SpatialElementBoundaryOptions());
            if (boundarySegments == null || boundarySegments.Count == 0)
            {
                string issue = $"Room {room.Name} (ID: {room.Id}): No boundary segments found for the room.";
                log.AppendLine($"Error: {issue}");
                issues.Add(issue);
                return 0;
            }

            // Filter out arcs (curved walls)
            List<List<BoundarySegment>> filteredBoundarySegments = boundarySegments
                .Select(segmentList => segmentList
                    .Where(segment => !(segment.GetCurve() is Arc)) // Remove arcs
                    .ToList())
                .Where(segmentList => segmentList.Any()) // Remove empty segment lists
                .ToList();

            if (filteredBoundarySegments.Count == 0)
            {
                string issue = $"Room {room.Name} (ID: {room.Id}): No valid boundary segments (non-arc) found for the room.";
                log.AppendLine($"Error: {issue}");
                issues.Add(issue);
                return 0;
            }

            // Step 3: Get room insertion point and level elevation
            LocationPoint location = room.Location as LocationPoint;
            if (location == null)
            {
                string issue = $"Room {room.Name} (ID: {room.Id}): Room does not have a valid location point.";
                log.AppendLine($"Error: {issue}");
                issues.Add(issue);
                return 0;
            }

            Level roomLevel = doc.GetElement(room.LevelId) as Level;
            if (roomLevel == null)
            {
                string issue = $"Room {room.Name} (ID: {room.Id}): Room does not have a valid level.";
                log.AppendLine($"Error: {issue}");
                issues.Add(issue);
                return 0;
            }

            XYZ roomCenter = new XYZ(location.Point.X, location.Point.Y, roomLevel.Elevation);

            // With Volume Computations on, the room's bounding box top reflects its real
            // 3D extent — capped by whatever ceiling/roof/floor actually bounds it above —
            // rather than just the room's Upper Limit + Offset parameters. This is what
            // we align each elevation's crop top to.
            //
            // The floor (bottom) target is derived from this SAME bounding box (Min.Z),
            // not from roomLevel.Elevation — testing showed those two are in different
            // coordinate frames in this project (Level.Elevation reflects a survey/site
            // datum offset, ~183 ft, while the room bounding box and the crop shape's own
            // points both use a different, smaller-scale frame). Deriving both top and
            // bottom from the same BoundingBoxXYZ guarantees they're consistent with each
            // other and with what the crop shape itself expects.
            BoundingBoxXYZ roomBoundingBox = room.get_BoundingBox(null);
            double roomTopElevation = roomBoundingBox != null
                ? roomBoundingBox.Max.Z
                : roomLevel.Elevation + 10.0; // Fallback if the room has no bounding box for some reason
            double roomFloorElevation = roomBoundingBox != null
                ? roomBoundingBox.Min.Z
                : roomLevel.Elevation - 1.0; // Fallback if the room has no bounding box for some reason

            // Step 4: Group walls by orthogonal directions
            List<List<XYZ>> wallGroups = GroupWallsByOrthogonalDirections(filteredBoundarySegments.Cast<IList<BoundarySegment>>().ToList(), roomCenter, log, issues);

            // Step 5: Create elevation markers for each group
            double markerOffsetDistance = 3.0; // Offset distance in meters
            int markerCount = 0;

            // Counter for naming elevations (shared across all groups for the same room)
            int elevationNumber = 1;

            foreach (List<XYZ> group in wallGroups)
            {
                // Ensure the group has at most 4 directions
                if (group.Count > 4)
                {
                    string issue = $"Room {room.Name} (ID: {room.Id}): A wall group has more than 4 directions, which is not supported.";
                    log.AppendLine($"Error: {issue}");
                    issues.Add(issue);
                    continue;
                }

                // Create elevation marker at room center
                ElevationMarker marker = ElevationMarker.CreateElevationMarker(doc, elevationType.Id, roomCenter, 50);
                if (marker == null)
                {
                    string issue = $"Room {room.Name} (ID: {room.Id}): Failed to create elevation marker.";
                    log.AppendLine($"Error: {issue}");
                    issues.Add(issue);
                    continue;
                }

                // Views are never assigned to a design option here. Markers are not supposed to
                // belong to one, but if this one does the API cannot move it to the Main Model,
                // so say so rather than leave it unnoticed.
                if (marker.DesignOption != null)
                {
                    string issue = $"Room {room.Name} (ID: {room.Id}): The elevation marker belongs to design option " +
                                   $"'{marker.DesignOption.Name}' and the API cannot move it to the Main Model.";
                    log.AppendLine($"Warning: {issue}");
                    issues.Add(issue);
                }

                // Step 6: Create a placeholder elevation at index 2 BEFORE rotating.
                // A brand-new ElevationMarker apparently needs to already host at least
                // one view for a subsequent rotation to actually take effect on views
                // created afterward — rotating an empty marker doesn't stick. This view
                // gets replaced with a correctly-oriented one once we've rotated.
                ViewSection dummyElevation = marker.CreateElevation(doc, planView.Id, 2);
                if (dummyElevation == null)
                {
                    string issue = $"Room {room.Name} (ID: {room.Id}): Failed to create dummy elevation.";
                    log.AppendLine($"Error: {issue}");
                    issues.Add(issue);
                    continue;
                }

                // Step 7: Rotate the marker to align with the first wall direction
                XYZ firstWallDirection = group[0];
                RotateMarker(doc, marker, firstWallDirection, roomCenter, log);

                // With RegenerationOption.Manual, the rotation above isn't reflected in the
                // model's geometry until we regenerate explicitly. Every CreateElevation call
                // below depends on the marker's rotated orientation.
                doc.Regenerate();

                // Step 8: Create elevations for every OTHER wall direction in the group first
                // (firstWallDirection/index 2 is still occupied by the pre-rotation dummy for now).
                // Creating these first means that, when it's time to delete the stale dummy,
                // the marker already has at least one correctly-oriented view hosted — so the
                // marker is never left with zero views mid-transaction, and we only need a
                // second temporary dummy for the one edge case where the group has no "other"
                // directions at all.
                int createdElevationsInGroup = 0;
                foreach (XYZ wallDirection in group.Skip(1))
                {
                    int elevationIndex = GetElevationIndex(wallDirection, firstWallDirection, log);

                    try
                    {
                        ViewSection elevationView = marker.CreateElevation(doc, planView.Id, elevationIndex);
                        if (elevationView != null)
                        {
                            createdElevationsInGroup++;
                            createdElevations++; // Increment the total counter

                            RenameElevation(elevationView, room, elevationNumber, issues);
                            ClearVisibleInOption(elevationView, room, log, issues);
                            cropAdjustQueue.Add((elevationView, roomTopElevation, roomFloorElevation));
                        }
                    }
                    catch (Exception ex)
                    {
                        string issue = $"Room {room.Name} (ID: {room.Id}): Failed to create elevation for index {elevationIndex}: {ex.Message}";
                        log.AppendLine($"Error: {issue}");
                        issues.Add(issue);
                    }
                    finally
                    {
                        elevationNumber++;
                    }
                }

                // Step 9: Replace the pre-rotation dummy at index 2 with the real,
                // correctly-oriented view for firstWallDirection.
                if (createdElevationsInGroup > 0)
                {
                    // At least one other view already exists on the marker, so it's safe
                    // to delete the dummy and recreate index 2 directly.
                    doc.Delete(dummyElevation.Id);

                    ViewSection realElevation = marker.CreateElevation(doc, planView.Id, 2);
                    if (realElevation != null)
                    {
                        createdElevations++; // Increment the total counter
                        RenameElevation(realElevation, room, elevationNumber, issues);
                        ClearVisibleInOption(realElevation, room, log, issues);
                        cropAdjustQueue.Add((realElevation, roomTopElevation, roomFloorElevation));
                        elevationNumber++;
                    }
                }
                else
                {
                    // No other directions in this group — deleting the dummy right now
                    // would leave the marker with zero hosted views. Create a second,
                    // temporary dummy at a different index first to keep the marker
                    // "alive" through the swap, then clean it up afterward.
                    ViewSection dummyElevation2 = marker.CreateElevation(doc, planView.Id, 1);
                    if (dummyElevation2 == null)
                    {
                        string issue = $"Room {room.Name} (ID: {room.Id}): Failed to create second dummy elevation.";
                        log.AppendLine($"Error: {issue}");
                        issues.Add(issue);
                        continue;
                    }

                    doc.Delete(dummyElevation.Id);

                    ViewSection realElevation = marker.CreateElevation(doc, planView.Id, 2);
                    if (realElevation != null)
                    {
                        createdElevations++; // Increment the total counter
                        RenameElevation(realElevation, room, elevationNumber, issues);
                        ClearVisibleInOption(realElevation, room, log, issues);
                        cropAdjustQueue.Add((realElevation, roomTopElevation, roomFloorElevation));
                        elevationNumber++;
                    }

                    doc.Delete(dummyElevation2.Id);
                }

                // Step 10: Move secondary markers by 1 meter in the index 0 direction
                if (markerCount > 0)
                {
                    XYZ offsetDirection = GetMarkerDirection(0); // Marker's index 0 direction (east)
                    XYZ offset = offsetDirection * markerOffsetDistance;
                    ElementTransformUtils.MoveElement(doc, marker.Id, offset);
                }

                markerCount++;
            }

            return createdElevations;
        }

        private void RotateMarker(Document doc, ElevationMarker marker, XYZ wallDirection, XYZ roomCenter, StringBuilder log)
        {
            // Calculate the rotation angle using Atan2
            double angle = Math.Atan2(wallDirection.Y, wallDirection.X);

            // Rotate around the Z-axis (vertical), through the room's center point
            XYZ rotationAxisDirection = XYZ.BasisZ;
            Line rotationAxis = Line.CreateBound(roomCenter, roomCenter + rotationAxisDirection);

            ElementTransformUtils.RotateElement(doc, marker.Id, rotationAxis, angle);
        }

        private int GetElevationIndex(XYZ wallDirection, XYZ firstWallDirection, StringBuilder log)
        {
            // Map the angle between the first wall direction and this one to the
            // closest predefined marker direction (0=West, 1=North, 2=East, 3=South).
            double signedAngle = GetSignedAngle(firstWallDirection, wallDirection);

            if (signedAngle >= -Math.PI / 4 && signedAngle < Math.PI / 4) // -45° to 45°
            {
                return 2; // East
            }
            else if (signedAngle >= Math.PI / 4 && signedAngle < 3 * Math.PI / 4) // 45° to 135°
            {
                return 1; // North
            }
            else if (signedAngle >= 3 * Math.PI / 4 || signedAngle < -3 * Math.PI / 4) // 135° to 180° or -180° to -135°
            {
                return 0; // West
            }
            else // -135° to -45°
            {
                return 3; // South
            }
        }

        private double GetSignedAngle(XYZ firstWallDirection, XYZ wallDirection)
        {
            // Calculate the dot product to get the cosine of the angle
            double dotProduct = firstWallDirection.DotProduct(wallDirection);

            // Calculate the cross product to get the sine of the angle
            XYZ crossProduct = firstWallDirection.CrossProduct(wallDirection);

            // Calculate the magnitude of the angle using Atan2
            double angle = Math.Atan2(crossProduct.Z, dotProduct);

            return angle;
        }

        private XYZ GetMarkerDirection(int elevationIndex)
        {
            // Return the direction corresponding to the elevation index
            switch (elevationIndex)
            {
                case 0: return XYZ.BasisX; // East
                case 1: return XYZ.BasisY; // North
                case 2: return -XYZ.BasisX; // West
                case 3: return -XYZ.BasisY; // South
                default: return XYZ.BasisX; // Default to East
            }
        }

        private List<List<XYZ>> GroupWallsByOrthogonalDirections(IList<IList<BoundarySegment>> boundarySegments, XYZ roomCenter, StringBuilder log, List<string> issues)
        {
            List<XYZ> wallDirections = new List<XYZ>();
            foreach (IList<BoundarySegment> segmentList in boundarySegments)
            {
                foreach (BoundarySegment segment in segmentList)
                {
                    Curve curve = segment.GetCurve();

                    // Convert the curve to an unbounded line for projection (ignore Z-coordinate)
                    XYZ startPoint = new XYZ(curve.GetEndPoint(0).X, curve.GetEndPoint(0).Y, 0); // Flatten to Z=0
                    XYZ endPoint = new XYZ(curve.GetEndPoint(1).X, curve.GetEndPoint(1).Y, 0);   // Flatten to Z=0
                    Line unboundedLine = Line.CreateUnbound(startPoint, (endPoint - startPoint).Normalize());

                    // Project room center onto the unbounded line (ignore Z-coordinate)
                    XYZ flattenedRoomCenter = new XYZ(roomCenter.X, roomCenter.Y, 0); // Flatten to Z=0
                    XYZ projectionPoint = unboundedLine.Project(flattenedRoomCenter).XYZPoint;

                    // Calculate the projection vector (ignore Z-coordinate)
                    XYZ projectionVector = (projectionPoint - flattenedRoomCenter).Normalize();

                    // Check if the direction already exists in the list
                    if (!wallDirections.Any(dir => dir.IsAlmostEqualTo(projectionVector)))
                    {
                        wallDirections.Add(projectionVector);
                    }
                }
            }

            // Group walls by orthogonal directions
            List<List<XYZ>> groups = new List<List<XYZ>>();
            while (wallDirections.Count > 0)
            {
                List<XYZ> group = new List<XYZ> { wallDirections[0] };
                wallDirections.RemoveAt(0);

                for (int i = wallDirections.Count - 1; i >= 0; i--)
                {
                    if (IsOrthogonal(group[0], wallDirections[i]))
                    {
                        group.Add(wallDirections[i]);
                        wallDirections.RemoveAt(i);
                    }
                }

                // Ensure the group has at most 4 directions
                if (group.Count > 4)
                {
                    string issue = "A wall group has more than 4 directions, which is not supported.";
                    log.AppendLine($"Error: {issue}");
                    issues.Add(issue);
                    continue;
                }

                groups.Add(group);
            }

            return groups;
        }

        private bool IsOrthogonal(XYZ dir1, XYZ dir2)
        {
            double dotProduct = dir1.DotProduct(dir2);
            return Math.Abs(dotProduct) < 1e-6 || Math.Abs(dotProduct + 1) < 1e-6; // Check if vectors are orthogonal or 180°
        }

        private void RenameElevation(ViewSection elevationView, Room room, int elevationNumber, List<string> issues)
        {
            Parameter nameParam = room.get_Parameter(BuiltInParameter.ROOM_NAME);
            string roomName = nameParam != null && nameParam.HasValue ? nameParam.AsString() : "No Room Name";
            string newName = $"{room.Number} {roomName} - {elevationNumber}";
            try
            {
                elevationView.Name = newName;
            }
            catch (Exception ex)
            {
                // Handle naming conflicts (e.g., duplicate names)
                issues.Add($"Failed to rename elevation view to \"{newName}\": {ex.Message}");
            }
        }

        // An elevation created while a design option is being edited can come out with that option
        // in its "Visible in Option" parameter, which ties it (and its marker) to the option so it
        // is greyed out or unselectable from the Main Model. Reset the parameter to "All" so the
        // elevation is not assigned to any option. The API can neither switch the active design
        // option nor set a view's own Design Options visibility, so this parameter is the one
        // link that can be changed from here.
        private static void ClearVisibleInOption(ViewSection view, Room room, StringBuilder log, List<string> issues)
        {
            try
            {
                Parameter param = view.get_Parameter(BuiltInParameter.VIEWER_OPTION_VISIBILITY);
                if (param == null || param.StorageType != StorageType.ElementId) return;   // nothing to reset

                ElementId current = param.AsElementId();
                if (current == null || current == ElementId.InvalidElementId) return;      // already "All"

                string optionName = view.Document.GetElement(current)?.Name ?? "a design option";

                if (param.IsReadOnly || !param.Set(ElementId.InvalidElementId))
                {
                    string issue = $"Room {room.Name} (ID: {room.Id}): View '{view.Name}' is set to be visible only in " +
                                   $"'{optionName}' and the setting could not be reset to All.";
                    log.AppendLine($"Warning: {issue}");
                    issues.Add(issue);
                    return;
                }

                log.AppendLine($"  View '{view.Name}': Visible in Option reset from '{optionName}' to All.");
            }
            catch (Exception ex)
            {
                string issue = $"Room {room.Name} (ID: {room.Id}): Could not reset Visible in Option on view '{view.Name}': {ex.Message}";
                log.AppendLine($"Warning: {issue}");
                issues.Add(issue);
            }
        }

        // Raises the crop shape's top to the room's ceiling elevation and lowers its
        // bottom to the room's floor elevation, while preserving the room-fitted outline
        // Revit auto-generates when an ElevationMarker is created inside a room.
        //
        // This is called from a SEPARATE pass, after every elevation in the batch has
        // already been created and its creating transaction committed — a standalone
        // control test confirmed GetCropShape -> modify -> SetCropShape works fine on an
        // already-existing, already-regenerated view. The repeated "plane parallel to
        // view plane" / "self-intersection" rejections seen earlier came from attempting
        // this immediately inside the same transaction as the view's own creation — a
        // timing issue, not a problem with the geometry or coordinate space. In fact,
        // GetCropShape()/SetCropShape() both use WORLD coordinates directly — no
        // transform to local space needed at all, confirmed by that same test.
        private void SetElevationCropShape(ViewSection elevationView, double topElevationWorldZ, double floorElevationWorldZ, StringBuilder log)
        {
            try
            {
                ViewCropRegionShapeManager cropShapeManager = elevationView.GetCropRegionShapeManager();
                IList<CurveLoop> cropShapes = cropShapeManager.GetCropShape();

                if (cropShapes == null || cropShapes.Count == 0)
                {
                    log.AppendLine($"  View '{elevationView.Name}': GetCropShape() returned nothing; skipping.");
                    return;
                }

                // Edit the first (outer) loop's curves in place — the common case for a
                // room-fitted crop. Multiple crop loops (split regions) aren't handled here.
                CurveLoop originalLoop = cropShapes[0];

                double oldTopZ = double.MinValue;
                double oldBottomZ = double.MaxValue;
                foreach (Curve curve in originalLoop)
                {
                    foreach (XYZ p in new[] { curve.GetEndPoint(0), curve.GetEndPoint(1) })
                    {
                        oldTopZ = Math.Max(oldTopZ, p.Z);
                        oldBottomZ = Math.Min(oldBottomZ, p.Z);
                    }
                }

                const double tolerance = 0.01; // feet (~1/8")
                CurveLoop newLoop = new CurveLoop();
                foreach (Curve curve in originalLoop)
                {
                    XYZ p0 = curve.GetEndPoint(0);
                    XYZ p1 = curve.GetEndPoint(1);

                    XYZ newP0 = p0;
                    if (Math.Abs(p0.Z - oldTopZ) < tolerance) newP0 = new XYZ(p0.X, p0.Y, topElevationWorldZ);
                    else if (Math.Abs(p0.Z - oldBottomZ) < tolerance) newP0 = new XYZ(p0.X, p0.Y, floorElevationWorldZ);

                    XYZ newP1 = p1;
                    if (Math.Abs(p1.Z - oldTopZ) < tolerance) newP1 = new XYZ(p1.X, p1.Y, topElevationWorldZ);
                    else if (Math.Abs(p1.Z - oldBottomZ) < tolerance) newP1 = new XYZ(p1.X, p1.Y, floorElevationWorldZ);

                    newLoop.Append(Line.CreateBound(newP0, newP1));
                }

                cropShapeManager.SetCropShape(newLoop);
                elevationView.CropBoxActive = true;

                log.AppendLine($"  View '{elevationView.Name}': crop top {oldTopZ:F3} -> {topElevationWorldZ:F3}, " +
                    $"bottom {oldBottomZ:F3} -> {floorElevationWorldZ:F3} (room-fitted outline preserved).");
            }
            catch (Exception ex)
            {
                log.AppendLine($"  Warning: Failed to adjust crop shape for view '{elevationView.Name}': {ex.Message}");
            }
        }
    }
}
