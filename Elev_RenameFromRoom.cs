using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.UI;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Brand_25
{
    // Re-names internal elevation views from the room they sit in.
    //
    // Room_CreateIntElev names each elevation "{room number} {room name} - {n}". As the design
    // progresses the room number / name change, so the elevation names go stale. This command
    // finds, for every elevation, the room at the elevation marker's location and rebuilds the
    // name as "{room number} {room name} - {n}", keeping the existing " - {n}" suffix.
    //
    // The view's "Title on Sheet" is set from the same room, as "{room number} {room name}"
    // (no " - {n}"), the same text Elev_PlaceOnSheets writes when it puts the views on sheets.
    //
    // Only elevations whose current name ends in " - {digits}" are touched, so elevations
    // made some other way (window elevations, exterior elevations, ...) are left alone.
    [Transaction(TransactionMode.Manual)]
    public class Elev_RenameFromRoom : IExternalCommand
    {
        // A room with the data needed for the point test, read once.
        private class RoomInfo
        {
            public Room Room;
            public BoundingBoxXYZ Box;
            public ElementId PhaseId;
        }

        // One elevation marker, the elevations on it, and the room its position falls in.
        private class MarkerEntry
        {
            public ElevationMarker Marker;
            public List<ViewSection> Views;
            public Room Room;           // null = the marker's position is not in any room
            public string Source;       // which position found it
        }

        private class RenamePlan
        {
            public ViewSection View;
            public string OldName;
            public string NewName;
            public bool NameChanged;
            public string Change;       // which part of the room data changed (for the log)
            public string OldTitle;     // "Title on Sheet" before
            public string NewTitle;
            public bool TitleChanged;
            public bool Blocked;    // rename refused or failed: the title is left alone too
            public string Source;   // which position located the room (for the log)
        }

        // Matches the trailing " - 3" of "101 Office - 3".
        private static readonly Regex SuffixPattern = new Regex(@"\s-\s(\d+)\s*$", RegexOptions.Compiled);

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIApplication uiApp = commandData.Application;
            UIDocument uiDoc = uiApp.ActiveUIDocument;
            Document doc = uiDoc.Document;
            string credit = "Last Modified by Lok on 2026-12-16. Beta 0.6";

            List<string> log = new List<string>
            {
                $"Elev_RenameFromRoom log - {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
                ""
            };
            int issueCount = 0;
            int renamed = 0;
            int titlesUpdated = 0;
            int unchanged = 0;
            int considered = 0;
            string fatalError = null;

            try
            {
                // Placed, bounded rooms only (Area 0 = not placed or not enclosed).
                List<RoomInfo> rooms = new FilteredElementCollector(doc)
                    .OfCategory(BuiltInCategory.OST_Rooms)
                    .WhereElementIsNotElementType()
                    .OfType<Room>()
                    .Where(r => r.Area > 0)
                    .Select(r => new RoomInfo
                    {
                        Room = r,
                        Box = r.get_BoundingBox(null),
                        PhaseId = r.get_Parameter(BuiltInParameter.ROOM_PHASE)?.AsElementId() ?? ElementId.InvalidElementId
                    })
                    .Where(ri => ri.Box != null)
                    .ToList();
                log.Add($"[Info] Rooms considered (placed, with a bounding box): {rooms.Count}");

                int levelUnknown = 0;          // elevations matched on position alone
                bool markerInfoLogged = false;

                List<RenamePlan> plans = new List<RenamePlan>();

                // marker id -> the plan views it appears in. Built only if some marker turns out
                // not to know its owner plan (Room_CreateIntElev creates markers without one).
                Lazy<Dictionary<ElementId, List<ViewPlan>>> plansByMarker =
                    new Lazy<Dictionary<ElementId, List<ViewPlan>>>(() => BuildPlansByMarker(doc));

                List<ElevationMarker> markers = new FilteredElementCollector(doc)
                    .OfClass(typeof(ElevationMarker))
                    .Cast<ElevationMarker>()
                    .Where(m => !m.IsReference)
                    .ToList();
                log.Add($"[Info] Elevation markers found: {markers.Count}");

                // Step 1: for every marker, the room its position falls in (one answer per marker,
                // shared by all the elevations on it).
                List<MarkerEntry> entries = new List<MarkerEntry>();
                foreach (ElevationMarker marker in markers)
                {
                    // The views this marker hosts (up to 4, one per index).
                    List<ViewSection> hosted = new List<ViewSection>();
                    for (int index = 0; index < marker.MaximumViewCount; index++)
                    {
                        try
                        {
                            if (marker.IsAvailableIndex(index)) continue;   // no view at this index
                            ViewSection v = doc.GetElement(marker.GetViewId(index)) as ViewSection;
                            if (v != null) hosted.Add(v);
                        }
                        catch (Exception)
                        {
                            // index with nothing usable on it - ignore
                        }
                    }

                    // Only elevations that carry the " - n" suffix are ours to rename.
                    List<ViewSection> candidates = hosted.Where(v => SuffixPattern.IsMatch(v.Name)).ToList();
                    if (candidates.Count == 0) continue;
                    considered += candidates.Count;

                    ViewSection first = candidates[0];

                    // Phase the rooms are matched on: the elevation's own, falling back to the plan's.
                    ElementId phaseId = first.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId()
                                        ?? ElementId.InvalidElementId;

                    // The plan the elevation was made from gives the level (and a fallback phase).
                    ViewPlan hostPlan = FindHostPlan(doc, marker, phaseId, plansByMarker);
                    if (phaseId == ElementId.InvalidElementId && hostPlan != null)
                        phaseId = hostPlan.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId()
                                  ?? ElementId.InvalidElementId;

                    // Level: from the host plan, else from the elevation's "Associated Level".
                    // If neither works the room is matched on position alone (see FindRoomAtPoint).
                    Level level = hostPlan?.GenLevel ?? FindLevelFromAssociatedLevel(doc, first);

                    if (!markerInfoLogged)
                    {
                        // What the API actually gives for a marker in this model, for the first one only.
                        markerInfoLogged = true;
                        log.Add($"[Info] First marker (Id {marker.Id.Value}): Location is " +
                                $"{(marker.Location == null ? "null" : marker.Location.GetType().Name)}, " +
                                $"owner view {(marker.OwnerViewId == ElementId.InvalidElementId ? "none" : "set")}, " +
                                $"host plan {(hostPlan != null ? "'" + hostPlan.Name + "'" : "not found")}, " +
                                $"level {(level != null ? "'" + level.Name + "'" : "not found")}");
                    }

                    if (level == null) levelUnknown++;

                    MarkerEntry entry = new MarkerEntry { Marker = marker, Views = candidates };
                    List<string> attempts = new List<string>();
                    foreach ((string source, XYZ point) in GetMarkerPoints(marker, hostPlan))
                    {
                        Room hit = FindRoomAtPoint(doc, rooms, point, level, phaseId, first,
                                                   out string problem, out string diag);
                        if (hit != null)
                        {
                            entry.Room = hit;
                            entry.Source = source;
                            break;
                        }
                        attempts.Add($"{source} ({point.X:0.0}, {point.Y:0.0}) ft: {problem} [{diag}]");
                    }
                    entries.Add(entry);

                    string viewList = string.Join(", ", candidates.Select(v => $"'{v.Name}'"));
                    log.Add(entry.Room != null
                        ? $"[Marker] Id {marker.Id.Value} ({viewList}): position is in room '{BuildTitle(entry.Room)}' (via {entry.Source})"
                        : $"[Marker] Id {marker.Id.Value} ({viewList}): position is not in any usable room - " +
                          (attempts.Count > 0 ? string.Join(" | ", attempts) : "no position available"));
                }

                // Step 2: the room for each elevation. All elevations of a room share one answer
                // (looked up once per old "{number} {name}"), see ResolveRoom.
                Dictionary<string, (Room room, string source, string problem)> resolved =
                    new Dictionary<string, (Room, string, string)>();

                foreach (MarkerEntry entry in entries)
                {
                    foreach (ViewSection view in entry.Views)
                    {
                        string baseName = SuffixPattern.Replace(view.Name, "");
                        if (!resolved.TryGetValue(baseName, out var answer))
                        {
                            Room r = ResolveRoom(baseName, entries, rooms, out string src, out string prob);
                            answer = (r, src, prob);
                            resolved[baseName] = answer;
                            if (r != null && src != null && src.StartsWith("note:"))
                                log.Add($"[Note] '{baseName}': {src.Substring(5).Trim()}");
                        }

                        Room room = answer.room;
                        if (room == null)
                        {
                            issueCount++;
                            log.Add($"[Issue] '{view.Name}' (Id {view.Id.Value}): {answer.problem} - not renamed, title not changed");
                            continue;
                        }
                        string usedSource = answer.source != null && answer.source.StartsWith("note:") ? "existing name" : answer.source;

                        string suffix = SuffixPattern.Match(view.Name).Groups[1].Value;
                        string newName = BuildName(room, suffix);

                        // "Title on Sheet" follows the room too, whether or not the name changes
                        // (names renamed by an earlier version may still have a stale title).
                        string newTitle = BuildTitle(room);
                        Parameter titleParam = view.get_Parameter(BuiltInParameter.VIEW_DESCRIPTION);
                        string oldTitle = titleParam?.AsString() ?? "";

                        bool nameChanged = newName != view.Name;
                        bool titleChanged = titleParam != null && !titleParam.IsReadOnly && newTitle != oldTitle;

                        if (titleParam == null)
                        {
                            issueCount++;
                            log.Add($"[Issue] '{view.Name}' (Id {view.Id.Value}): has no 'Title on Sheet' parameter - title not updated");
                        }
                        else if (titleParam.IsReadOnly)
                        {
                            issueCount++;
                            log.Add($"[Issue] '{view.Name}' (Id {view.Id.Value}): 'Title on Sheet' is read-only (view template?) - title not updated");
                        }

                        if (!nameChanged && !titleChanged)
                        {
                            unchanged++;
                            continue;
                        }

                        plans.Add(new RenamePlan
                        {
                            View = view,
                            OldName = view.Name,
                            NewName = newName,
                            NameChanged = nameChanged,
                            Change = DescribeChange(view.Name, room),
                            OldTitle = oldTitle,
                            NewTitle = newTitle,
                            TitleChanged = titleChanged,
                            Source = usedSource
                        });
                    }
                }

                if (levelUnknown > 0)
                {
                    log.Add($"[Note] The level could not be determined for {levelUnknown} elevations; " +
                            "their rooms were matched on position alone.");
                }

                // View names must be unique (within a view type). Work out up front which new names
                // would clash, so those views are left as they are and reported, instead of
                // Revit throwing "Name must be unique" in the middle of the rename.
                List<RenamePlan> toRename = plans.Where(p => p.NameChanged).ToList();
                if (toRename.Count > 0)
                {
                    // Names held by views that are NOT being renamed (those being renamed are
                    // parked on a temporary name first, so their old names are free).
                    HashSet<ElementId> renamingIds = new HashSet<ElementId>(toRename.Select(p => p.View.Id));
                    Dictionary<(ViewType, string), View> taken = new Dictionary<(ViewType, string), View>();
                    foreach (View other in new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>())
                    {
                        if (other.IsTemplate || renamingIds.Contains(other.Id)) continue;
                        taken[(other.ViewType, other.Name)] = other;
                    }

                    // Two views that would get the same new name (same room, same number after the dash).
                    foreach (IGrouping<(ViewType, string), RenamePlan> clashing in
                             toRename.GroupBy(x => (x.View.ViewType, x.NewName)).Where(g => g.Count() > 1))
                    {
                        foreach (RenamePlan member in clashing) { member.NameChanged = false; member.Blocked = true; }
                        issueCount++;
                        log.Add($"[Issue] {string.Join(", ", clashing.Select(m => $"'{m.OldName}'"))} would all be renamed to " +
                                $"'{clashing.Key.Item2}' (same room, same number after the dash) - none of them renamed");
                    }

                    // A new name already used by another view.
                    foreach (RenamePlan candidate in toRename.Where(x => x.NameChanged))
                    {
                        if (taken.TryGetValue((candidate.View.ViewType, candidate.NewName), out View holder))
                        {
                            candidate.NameChanged = false;
                            candidate.Blocked = true;
                            issueCount++;
                            log.Add($"[Issue] '{candidate.OldName}': cannot be renamed to '{candidate.NewName}' - that name is already used by " +
                                    $"another view (Id {holder.Id.Value})");
                        }
                    }
                }

                if (plans.Count > 0)
                {
                    using (Transaction tx = new Transaction(doc, "LW_Rename Elevations"))
                    {
                        tx.Start();

                        // Only the views whose name actually changes go through the name passes.
                        List<RenamePlan> renamePlans = plans.Where(p => p.NameChanged).ToList();

                        // Pass 1: park every view on a temporary unique name. View names must be
                        // unique, so without this, two rooms swapping numbers (101 <-> 102) would
                        // collide halfway through.
                        foreach (RenamePlan plan in renamePlans)
                        {
                            try
                            {
                                plan.View.Name = $"__LW_tmp_{plan.View.Id.Value}";
                            }
                            catch (Exception ex)
                            {
                                issueCount++;
                                log.Add($"[Issue] '{plan.OldName}': could not be renamed ({ex.Message})");
                                plan.NewName = null;
                                plan.Blocked = true;
                            }
                        }

                        // Pass 2: the real names.
                        foreach (RenamePlan plan in renamePlans.Where(p => p.NewName != null))
                        {
                            try
                            {
                                plan.View.Name = plan.NewName;
                                renamed++;
                                log.Add($"[Renamed] '{plan.OldName}' -> '{plan.NewName}' ({plan.Change}; room found via {plan.Source})");
                            }
                            catch (Exception ex)
                            {
                                // Typically a name clash with an unrelated view, or a character
                                // Revit does not allow in view names.
                                issueCount++;
                                log.Add($"[Issue] '{plan.OldName}': could not be renamed to '{plan.NewName}' ({ex.Message})");
                                plan.NewName = null;
                                plan.Blocked = true;
                            }
                        }

                        // Put back the original name on anything that failed pass 2.
                        foreach (RenamePlan plan in renamePlans.Where(p => p.NewName == null))
                        {
                            try
                            {
                                if (plan.View.Name != plan.OldName) plan.View.Name = plan.OldName;
                            }
                            catch (Exception ex)
                            {
                                issueCount++;
                                log.Add($"[Issue] '{plan.OldName}': original name could not be restored; left as '{plan.View.Name}' ({ex.Message})");
                            }
                        }

                        // Pass 3: "Title on Sheet", from the same room as the name. Skipped for any view
                        // whose rename was refused or failed, so a title is never written from a
                        // room the name could not follow.
                        foreach (RenamePlan plan in plans.Where(p => p.TitleChanged && !p.Blocked))
                        {
                            try
                            {
                                Parameter titleParam = plan.View.get_Parameter(BuiltInParameter.VIEW_DESCRIPTION);
                                if (titleParam != null && titleParam.Set(plan.NewTitle))
                                {
                                    titlesUpdated++;
                                    log.Add($"[Title] '{plan.OldName}': '{plan.OldTitle}' -> '{plan.NewTitle}'");
                                }
                                else
                                {
                                    issueCount++;
                                    log.Add($"[Issue] '{plan.OldName}': 'Title on Sheet' could not be set to '{plan.NewTitle}'");
                                }
                            }
                            catch (Exception ex)
                            {
                                issueCount++;
                                log.Add($"[Issue] '{plan.OldName}': 'Title on Sheet' could not be set to '{plan.NewTitle}' ({ex.Message})");
                            }
                        }

                        TransactionStatus status = tx.Commit();
                        if (status != TransactionStatus.Committed)
                        {
                            issueCount++;
                            renamed = 0;
                            titlesUpdated = 0;
                            log.Add($"[Issue] Transaction did not commit (status: {status}) - nothing was changed");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                fatalError = ex.Message;
                issueCount++;
                log.Add($"[Fatal] {ex.GetType().Name}: {ex.Message}");
                log.Add("[Fatal] The transaction was rolled back - nothing was changed.");
            }

            log.Add("");
            log.Add($"[Summary] Elevations checked: {considered}, renamed: {renamed}, titles updated: {titlesUpdated}, already up to date: {unchanged}, issues: {issueCount}");

            string logPath = Path.Combine(Path.GetTempPath(), $"Elev_RenameFromRoom_Log_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
            string logWriteError = null;
            try
            {
                File.WriteAllLines(logPath, log);
            }
            catch (Exception ex)
            {
                logWriteError = ex.Message;
            }

            bool hasIssues = issueCount > 0;
            bool showLogButton = logWriteError == null && hasIssues;

            string summary;
            if (fatalError != null)
                summary = "The run failed and was rolled back. Nothing was changed.\n";
            else if (considered == 0)
                summary = "No internal elevation views found.\n(Names must end in \" - 1\", \" - 2\", ...)\n";
            else
                summary = $"{renamed} elevations renamed\n{titlesUpdated} titles on sheet updated\n{unchanged} already up to date\n";

            summary += (hasIssues ? $"{issueCount} issues founded - see log\n" : "") +
                       (logWriteError != null ? $"Log FAILED to write: {logWriteError}" : "");

            new Warning(fatalError != null ? "Error" : "Rename Elevations", summary, credit,
                revealPath: showLogButton ? logPath : null).ShowDialog();

            if (fatalError != null)
            {
                message = fatalError;
                return Result.Failed;
            }
            return Result.Succeeded;
        }

        // "{room number} {room name}", the text Elev_PlaceOnSheets writes into "Title on Sheet".
        private static string BuildTitle(Room room)
        {
            Parameter nameParam = room.get_Parameter(BuiltInParameter.ROOM_NAME);
            string roomName = nameParam != null && nameParam.HasValue ? nameParam.AsString() : "No Room Name";
            return $"{room.Number} {roomName}";
        }

        // Which part of the room's data differs from the elevation's current name, for the log.
        // The name is rebuilt from BOTH the room's number and its name every run, so a change to
        // either one (or both) is picked up.
        private static string DescribeChange(string currentName, Room room)
        {
            Parameter nameParam = room.get_Parameter(BuiltInParameter.ROOM_NAME);
            string roomName = nameParam != null && nameParam.HasValue ? nameParam.AsString() : "No Room Name";

            string currentBase = SuffixPattern.Replace(currentName, "");
            bool numberSame = currentBase.StartsWith(room.Number + " ");
            bool nameSame = currentBase.EndsWith(" " + roomName);

            if (numberSame && nameSame) return "name tidied";
            if (numberSame) return "room name changed";
            if (nameSame) return "room number changed";
            return "room number and name changed";
        }

        // "{room number} {room name} - {n}", the same pattern Room_CreateIntElev uses.
        private static string BuildName(Room room, string suffix)
        {
            return $"{BuildTitle(room)} - {suffix}";
        }

        // marker id -> the plan views it shows up in, found by asking each plan which elevation
        // markers it contains. Room_CreateIntElev creates its markers without an owner plan, so
        // marker.OwnerViewId is empty and this is the way back to the plan (and so the level).
        private static Dictionary<ElementId, List<ViewPlan>> BuildPlansByMarker(Document doc)
        {
            Dictionary<ElementId, List<ViewPlan>> map = new Dictionary<ElementId, List<ViewPlan>>();

            IEnumerable<ViewPlan> plans = new FilteredElementCollector(doc)
                .OfClass(typeof(ViewPlan))
                .Cast<ViewPlan>()
                .Where(p => !p.IsTemplate && p.GenLevel != null);

            foreach (ViewPlan plan in plans)
            {
                try
                {
                    foreach (ElementId markerId in new FilteredElementCollector(doc, plan.Id)
                                 .OfClass(typeof(ElevationMarker))
                                 .ToElementIds())
                    {
                        if (!map.TryGetValue(markerId, out List<ViewPlan> list))
                        {
                            list = new List<ViewPlan>();
                            map[markerId] = list;
                        }
                        list.Add(plan);
                    }
                }
                catch (Exception)
                {
                    // a plan that cannot be scoped by a collector - skip it
                }
            }

            return map;
        }

        // The plan the elevations were made from: the marker's owner view when it has one,
        // otherwise a plan that shows the marker (preferring one in the same phase).
        private static ViewPlan FindHostPlan(Document doc, ElevationMarker marker, ElementId phaseId,
                                             Lazy<Dictionary<ElementId, List<ViewPlan>>> plansByMarker)
        {
            ViewPlan owner = doc.GetElement(marker.OwnerViewId) as ViewPlan;
            if (owner != null) return owner;

            if (!plansByMarker.Value.TryGetValue(marker.Id, out List<ViewPlan> plans) || plans.Count == 0)
                return null;

            ViewPlan samePhase = plans.FirstOrDefault(p =>
                p.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId() == phaseId);
            return samePhase ?? plans[0];
        }

        // Fallback when no host plan is found: the elevation's own "Associated Level" parameter,
        // matched to a level by name.
        private static Level FindLevelFromAssociatedLevel(Document doc, View view)
        {
            Parameter p = view.get_Parameter(BuiltInParameter.PLAN_VIEW_LEVEL);
            string levelName = p?.AsString() ?? p?.AsValueString();
            if (string.IsNullOrEmpty(levelName)) return null;

            return new FilteredElementCollector(doc)
                .OfClass(typeof(Level))
                .Cast<Level>()
                .FirstOrDefault(l => l.Name == levelName);
        }

        // Decides the room for the elevations whose old name is "{baseName} - n".
        //  - Geometry: the rooms the markers of those elevations sit in; the room most markers
        //    agree on wins, and a tie is not guessed.
        //  - Name: a room whose current "{number} {name}" equals the old name. The elevation is
        //    then already right; it is kept with that room even if the marker sits in a
        //    neighbouring (small) room, because only a renamed room leaves a name that matches
        //    no room.
        // source starts with "note:" when the log should mention how the choice was made.
        private static Room ResolveRoom(string baseName, List<MarkerEntry> entries, List<RoomInfo> rooms,
                                        out string source, out string problem)
        {
            source = null;
            problem = null;

            List<MarkerEntry> voters = entries
                .Where(e => e.Views.Any(v => SuffixPattern.Replace(v.Name, "") == baseName))
                .ToList();
            List<IGrouping<ElementId, MarkerEntry>> votes = voters
                .Where(e => e.Room != null)
                .GroupBy(e => e.Room.Id)
                .OrderByDescending(g => g.Count())
                .ToList();

            Room geometry = null;
            string geometryProblem = null;
            string geometrySource = null;
            if (votes.Count == 0)
            {
                geometryProblem = "the elevation marker's position is not in any room";
            }
            else if (votes.Count > 1 && votes[0].Count() == votes[1].Count())
            {
                geometryProblem = "the markers of this room's elevations sit in different rooms (" +
                                  string.Join(", ", votes.Select(g => $"'{BuildTitle(g.First().Room)}'")) +
                                  ") and cannot be told apart";
            }
            else
            {
                geometry = votes[0].First().Room;
                geometrySource = votes[0].First().Source;
            }

            List<Room> byName = rooms.Select(r => r.Room).Where(r => BuildTitle(r) == baseName).ToList();

            if (byName.Count == 1)
            {
                Room named = byName[0];
                if (geometry == null || geometry.Id == named.Id)
                {
                    // Name and position agree, or the position gave nothing: nothing to report.
                    source = geometrySource ?? "existing name";
                    return named;
                }
                source = $"note:the old name matches room '{BuildTitle(named)}' but the marker sits in '{BuildTitle(geometry)}' - kept with '{BuildTitle(named)}'";
                return named;
            }

            if (byName.Count > 1)
            {
                if (geometry != null && byName.Any(r => r.Id == geometry.Id))
                {
                    source = geometrySource;
                    return geometry;
                }
                problem = "more than one room is called '" + baseName + "' and the marker position does not tell which";
                return null;
            }

            // No room has the old name any more (number or name changed): go by position.
            if (geometry != null)
            {
                source = geometrySource;
                return geometry;
            }
            problem = geometryProblem;
            return null;
        }

        // Candidate positions for the marker, most trustworthy first (only X/Y are used later):
        //  1. the marker's own location point;
        //  2. the centre of the marker's bounding box in its host plan.
        // Positions taken from the elevation view (crop box centre, view origin) are NOT used:
        // they look into the room from a wall, not at where the marker is, and can land in a
        // neighbouring room. A position only counts when it lands in a room.
        private static List<(string source, XYZ point)> GetMarkerPoints(ElevationMarker marker, ViewPlan hostPlan)
        {
            List<(string source, XYZ point)> points = new List<(string source, XYZ point)>();

            if (marker.Location is LocationPoint lp)
                points.Add(("marker location", lp.Point));

            try
            {
                BoundingBoxXYZ box = hostPlan != null ? marker.get_BoundingBox(hostPlan) : null;
                if (box != null)
                    points.Add(("marker bounding box", (box.Min + box.Max) * 0.5));
            }
            catch (Exception)
            {
                // not available for this marker
            }

            return points;
        }

        // The room that contains the point, on the given level and phase. When the same spot
        // holds rooms from more than one design option, the ones in options the elevation does
        // not show are dropped, and an option room wins over a main-model room.
        // 'diag' counts how many rooms survive each test (XY box, phase, level, point inside), so a
        // failure in the log shows which test removed them.
        private static Room FindRoomAtPoint(Document doc, List<RoomInfo> rooms, XYZ point, Level level,
                                            ElementId phaseId, View elevationView,
                                            out string problem, out string diag)
        {
            problem = null;
            const double tolerance = 0.01;   // feet

            int xyHits = 0, phaseHits = 0, levelHits = 0;
            List<Room> found = new List<Room>();
            foreach (RoomInfo info in rooms)
            {
                BoundingBoxXYZ b = info.Box;
                if (point.X < b.Min.X - tolerance || point.X > b.Max.X + tolerance ||
                    point.Y < b.Min.Y - tolerance || point.Y > b.Max.Y + tolerance) continue;
                xyHits++;

                if (phaseId != ElementId.InvalidElementId && info.PhaseId != phaseId) continue;
                phaseHits++;

                if (level != null && info.Room.LevelId != level.Id) continue;   // level unknown: position only
                levelHits++;

                // Tested near the room's own floor, middle and ceiling, so the level/room datum
                // difference in this project cannot put the point outside the room.
                double[] zs = { b.Min.Z + 0.05, (b.Min.Z + b.Max.Z) * 0.5, b.Max.Z - 0.05 };
                if (zs.Any(z => info.Room.IsPointInRoom(new XYZ(point.X, point.Y, z))))
                    found.Add(info.Room);
            }

            diag = $"rooms: in XY box {xyHits}, in phase {phaseHits}, on level {levelHits}, containing point {found.Count}, of {rooms.Count}";

            if (found.Count == 0)
            {
                problem = "no room at this position";
                return null;
            }

            // Design options only come into play if one of the rooms sits in an option.
            if (found.Any(r => r.DesignOption != null))
            {
                HashSet<ElementId> visibleOptions = Room_Recentre.GetVisibleDesignOptionIds(doc, elevationView);

                found = found
                    .Where(r => r.DesignOption == null || visibleOptions.Contains(r.DesignOption.Id))
                    .ToList();

                if (found.Count == 0)
                {
                    problem = "the room at the marker's location is in a design option this elevation does not show";
                    return null;
                }

                if (found.Count > 1 && found.Any(r => r.DesignOption != null))
                    found = found.Where(r => r.DesignOption != null).ToList();
            }

            if (found.Count > 1)
            {
                problem = "more than one room found at the elevation marker's location (" +
                          string.Join(", ", found.Select(r => r.Number)) + ")" +
                          (level == null ? "; the level could not be determined" : "");
                return null;
            }

            return found[0];
        }
    }
}
