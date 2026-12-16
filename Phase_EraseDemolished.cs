using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace Brand_25
{
    // Permanently deletes every element whose "Phase Demolished" is one of the
    // phases picked by the user.
    //
    // Flow: pick phases -> collect candidates -> skip grouped / unavailable ones ->
    // dry run (delete, record, roll back) -> confirm -> delete -> log.
    //
    // The dry run and the real run share DeleteOneByOne(), so what the user
    // confirms is produced by the same code that does the deleting.
    [Transaction(TransactionMode.Manual)]
    public class Phase_EraseDemolished : IExternalCommand
    {
        private const string Credit = "Last Modified by Lok on 2026-12-14. Beta 0.3";
        private const string Title = "Erase Demolished Elements";

        // Snapshot taken before deletion - a deleted element can't be read.
        private class ElementInfo
        {
            public long Id;
            public string Category;
            public string Class;
            public string Name;
            public string Level;
            public string CreatedPhase;
            public string DemolishedPhase;
            public string DesignOption;
            public bool Pinned;

            public override string ToString() =>
                $"{Id}\t{Category}\t{Class}\t{Name}\t{Level}\t{CreatedPhase}\t{DemolishedPhase}\t{DesignOption}\t{(Pinned ? "PINNED" : "")}";

            public const string Header =
                "Id\tCategory\tClass\tName\tLevel\tCreated\tDemolished\tDesignOption\tPinned";
        }

        private class DeleteResult
        {
            public HashSet<ElementId> Removed = new HashSet<ElementId>();
            public Dictionary<ElementId, string> NotDeleted = new Dictionary<ElementId, string>();
        }

        // Writes straight to disk, line by line, so the trail survives a crash (even
        // one that takes Revit down).
        private sealed class RunLog : IDisposable
        {
            private StreamWriter _writer;
            public string Path { get; private set; } // null until opened, or if it can't be

            public void Open()
            {
                try
                {
                    string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                        $"Phase_EraseDemolished_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
                    _writer = new StreamWriter(path) { AutoFlush = true };
                    Path = path;
                }
                catch { _writer = null; }
            }

            public void AppendLine(string line = "")
            {
                try { _writer?.WriteLine(line); }
                catch { /* logging must never break the command */ }
            }

            public void Dispose() => _writer?.Dispose();
        }

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            Document doc = commandData.Application.ActiveUIDocument.Document;

            RunLog log = new RunLog();
            List<string> issues = new List<string>();
            string stage = "Startup";
            bool committed = false;

            void Stage(string name)
            {
                stage = name;
                log.AppendLine();
                log.AppendLine($"[{DateTime.Now:HH:mm:ss.fff}] STAGE: {name}");
            }

            try
            {
                if (doc.IsFamilyDocument || doc.IsReadOnly)
                {
                    new Warning("Oops...", "This command needs an editable project document.", Credit).ShowDialog();
                    return Result.Cancelled;
                }

                // Revit won't edit Main Model elements while a design option is being edited.
                if (DesignOption.GetActiveDesignOptionId(doc) != ElementId.InvalidElementId)
                {
                    new Warning("Oops...", "Switch the active design option to Main Model, then run this again.", Credit).ShowDialog();
                    return Result.Cancelled;
                }

                // ---------------- Pick phases ----------------
                List<Phase> phases = doc.Phases.Cast<Phase>().ToList(); // project sequence order

                // A single "_" in CheckBox content is swallowed as an access key, so
                // double it for display and map the label back to its phase.
                Dictionary<string, Phase> phaseByLabel = phases.ToDictionary(p => p.Name.Replace("_", "__"), p => p);

                List<Phase> selectedPhases;
                while (true)
                {
                    BulletPointSelector selector = new BulletPointSelector(
                        Title,
                        "Delete the elements demolished in which phase(s)?",
                        phaseByLabel.Keys.ToList(),
                        Credit);

                    if (selector.ShowDialog() != true)
                        return Result.Cancelled;

                    selectedPhases = selector.SelectedItems.Select(label => phaseByLabel[label]).ToList();
                    if (selectedPhases.Count > 0) break;

                    new Warning("No Selection", "Please tick at least one phase.", Credit).ShowDialog();
                }

                log.Open();
                log.AppendLine($"{Title} - Log");
                log.AppendLine($"Run: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                log.AppendLine($"Project: {doc.Title}");
                log.AppendLine($"Command: {Credit}");
                log.AppendLine($"Revit: {doc.Application.VersionName} ({doc.Application.VersionBuild})");
                log.AppendLine($"Workshared: {doc.IsWorkshared}");
                log.AppendLine($"Phases: {string.Join(", ", selectedPhases.Select(p => p.Name))}");
                log.AppendLine(new string('-', 70));

                // ---------------- Collect candidates ----------------
                Stage("Collect candidates");
                HashSet<ElementId> phaseIds = new HashSet<ElementId>(selectedPhases.Select(p => p.Id));

                List<Element> demolished = new FilteredElementCollector(doc)
                    .WhereElementIsNotElementType()
                    .Where(e => phaseIds.Contains(e.DemolishedPhaseId))
                    .ToList();

                // Take the ids now. Element objects become invalid once a deletion is
                // rolled back or committed, so only ids are used from here on.
                List<ElementId> demolishedIds = demolished.Select(e => e.Id).ToList();

                log.AppendLine($"Demolished elements found: {demolishedIds.Count}");

                if (demolished.Count == 0)
                {
                    ShowResult("Nothing to Delete", "No elements are demolished in the selected phase(s).", log);
                    return Result.Succeeded;
                }

                // Every group member in the model. None of these may be removed, whether
                // directly or by Revit's cascade from deleting something else.
                HashSet<ElementId> grouped = new HashSet<ElementId>(
                    new FilteredElementCollector(doc)
                        .WhereElementIsNotElementType()
                        .Where(e => e.GroupId != ElementId.InvalidElementId)
                        .Select(e => e.Id));

                Dictionary<ElementId, ElementInfo> infos = demolished.ToDictionary(e => e.Id, e => Describe(doc, e));
                Dictionary<ElementId, string> preSkipped = new Dictionary<ElementId, string>();
                List<ElementId> candidates = new List<ElementId>();

                foreach (Element e in demolished)
                {
                    string reason = GetSkipReason(doc, e);
                    if (reason == null) candidates.Add(e.Id);
                    else preSkipped[e.Id] = reason;
                }

                log.AppendLine($"Group members in model: {grouped.Count}");
                log.AppendLine(ElementInfo.Header + "\tPre-check");
                foreach (ElementId id in demolishedIds)
                    log.AppendLine($"{infos[id]}\t{(preSkipped.TryGetValue(id, out string why) ? "SKIP: " + why : "candidate")}");

                // ---------------- Dry run ----------------
                Stage("Dry run");
                DeleteResult preview;
                using (Transaction t = new Transaction(doc, "LW_Preview Erase Demolished"))
                {
                    t.Start();
                    preview = DeleteOneByOne(doc, candidates, grouped, log);
                    log.AppendLine($"Rolling back dry run: {t.RollBack()}");
                }

                Stage("Read dry run results");

                List<ElementId> previewDeleted = demolishedIds.Where(preview.Removed.Contains).ToList();

                // Collateral = removed by Revit but not itself demolished in these phases.
                // Described now, while the rollback has brought the elements back.
                Dictionary<ElementId, ElementInfo> collateralInfos = preview.Removed
                    .Where(id => !infos.ContainsKey(id))
                    .Select(id => doc.GetElement(id))
                    .Where(e => e != null)
                    .ToDictionary(e => e.Id, e => Describe(doc, e));

                if (previewDeleted.Count == 0)
                {
                    AppendNotDeleted(log, issues, infos, preSkipped, preview.NotDeleted);
                    ShowResult("Nothing Deleted",
                        $"None of the {demolished.Count} demolished element(s) can be deleted.\n\n{issues.Count} issues founded - see log",
                        log);
                    return Result.Succeeded;
                }

                // ---------------- Confirm ----------------
                Stage("Confirm");
                if (!Confirm(selectedPhases, previewDeleted.Select(id => infos[id]).ToList(),
                        collateralInfos.Values.ToList(), demolished.Count - previewDeleted.Count))
                {
                    log.AppendLine("Cancelled by user at confirmation. Nothing was deleted.");
                    AppendNotDeleted(log, issues, infos, preSkipped, preview.NotDeleted);
                    return Result.Cancelled;
                }

                // ---------------- Delete ----------------
                Stage("Delete");
                DeleteResult result;
                FailureLogger failureLogger = new FailureLogger();

                using (Transaction t = new Transaction(doc, "LW_Erase Demolished Elements"))
                {
                    t.Start();

                    FailureHandlingOptions options = t.GetFailureHandlingOptions();
                    options.SetFailuresPreprocessor(failureLogger);
                    options.SetClearAfterRollback(true);
                    t.SetFailureHandlingOptions(options);

                    result = DeleteOneByOne(doc, candidates, grouped, log);

                    Stage("Commit");
                    TransactionStatus status = t.Commit();
                    log.AppendLine($"Commit status: {status}");
                    committed = status == TransactionStatus.Committed;
                }

                if (failureLogger.Messages.Count > 0)
                {
                    log.AppendLine();
                    log.AppendLine("=== Revit warnings / errors at commit ===");
                    foreach (string m in failureLogger.Messages)
                    {
                        log.AppendLine(m);
                        issues.Add(m);
                    }
                }

                if (!committed)
                {
                    log.AppendLine("Revit rejected the transaction and rolled it back. Nothing was deleted.");
                    issues.Add("Transaction rolled back.");
                    ShowResult("Nothing Deleted",
                        $"Revit rejected the deletion, so the model is unchanged.\n\n{issues.Count} issues founded - see log",
                        log);
                    return Result.Failed;
                }

                // ---------------- Report ----------------
                Stage("Report");
                List<ElementId> deleted = demolishedIds.Where(result.Removed.Contains).ToList();
                List<ElementId> collateral = result.Removed.Where(id => !infos.ContainsKey(id)).ToList();
                int pinnedDeleted = deleted.Count(id => infos[id].Pinned);

                log.AppendLine();
                log.AppendLine($"=== Deleted demolished elements ({deleted.Count}) ===");
                log.AppendLine(ElementInfo.Header);
                foreach (ElementId id in deleted) log.AppendLine(infos[id].ToString());

                log.AppendLine();
                log.AppendLine($"=== Collateral deletions ({collateral.Count}) ===");
                log.AppendLine(ElementInfo.Header);
                foreach (ElementId id in collateral)
                    log.AppendLine(collateralInfos.TryGetValue(id, out ElementInfo info) ? info.ToString() : id.Value.ToString());

                AppendNotDeleted(log, issues, infos, preSkipped, result.NotDeleted);

                string summary =
                    $"{deleted.Count} demolished element(s) deleted.\n" +
                    $"{collateral.Count} dependent item(s) removed with them.\n" +
                    (pinnedDeleted > 0 ? $"{pinnedDeleted} of the deleted were pinned.\n" : "") +
                    (demolished.Count > deleted.Count ? $"{demolished.Count - deleted.Count} not deleted.\n" : "") +
                    (issues.Count > 0 ? $"\n{issues.Count} issues founded - see log" : "");

                if (log.Path == null) summary += "\nThe log file could not be written.";

                ShowResult(issues.Count > 0 ? "Completed with issues" : "Success", summary, log);

                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                log.AppendLine();
                log.AppendLine($"UNEXPECTED ERROR at stage '{stage}': {ex}");

                // An error after the commit does not undo the deletion - say so.
                string state = committed
                    ? "The elements HAD ALREADY been deleted. Use Undo if you need them back."
                    : "Nothing was deleted.";
                log.AppendLine(state);

                ShowResult("Unexpected Error", $"Failed at: {stage}\n{state}\n\n{ex.Message}", log);
                return Result.Failed;
            }
            finally
            {
                log.Dispose();
            }
        }

        // ---------------- Result ----------------

        // Every outcome, success included, offers the Log Folder button and then
        // opens the log itself.
        private static void ShowResult(string title, string summary, RunLog log)
        {
            log.Dispose(); // the log is complete - release it before anything opens it

            new Warning(title, summary, Credit, revealPath: log.Path).ShowDialog();

            if (log.Path == null) return;

            try
            {
                // .NET 8 needs UseShellExecute to open a file in its default app.
                Process.Start(new ProcessStartInfo(log.Path) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                new Warning("Could Not Open Log", ex.Message, Credit).ShowDialog();
            }
        }

        // ---------------- Deletion ----------------

        // One SubTransaction per element, so a failure (or a cascade that would take
        // a group member with it) is undone on its own without stopping the rest.
        // Must be called inside an open Transaction.
        private static DeleteResult DeleteOneByOne(Document doc, List<ElementId> candidates,
            HashSet<ElementId> grouped, RunLog log)
        {
            DeleteResult result = new DeleteResult();

            foreach (ElementId id in candidates)
            {
                if (doc.GetElement(id) == null)
                {
                    log.AppendLine($"Id {id.Value}: already removed by an earlier deletion.");
                    continue;
                }

                // Written before the call, so a hard crash shows which element caused it.
                log.AppendLine($"Id {id.Value}: deleting...");

                using (SubTransaction st = new SubTransaction(doc))
                {
                    st.Start();
                    try
                    {
                        ICollection<ElementId> removed = doc.Delete(id);
                        log.AppendLine($"    Revit removed {removed.Count}: {string.Join(", ", removed.Select(r => r.Value))}");

                        if (removed.Any(grouped.Contains))
                        {
                            st.RollBack();
                            log.AppendLine($"    Rolled back - group member(s): {string.Join(", ", removed.Where(grouped.Contains).Select(r => r.Value))}");
                            result.NotDeleted[id] = "Deleting it would also remove element(s) inside a group.";
                            continue;
                        }

                        st.Commit();
                        result.Removed.UnionWith(removed);
                    }
                    catch (Exception ex)
                    {
                        if (st.HasStarted() && !st.HasEnded()) st.RollBack();
                        result.NotDeleted[id] = $"Revit refused: {ex.Message}";
                        log.AppendLine($"    FAILED: {ex}");
                    }
                }
            }

            // An element can fail on its own (e.g. a curtain panel) yet still go when
            // its host is deleted later - that isn't a failure.
            foreach (ElementId id in result.Removed)
                result.NotDeleted.Remove(id);

            // Delete() can also return quietly without removing the element.
            foreach (ElementId id in candidates)
                if (!result.Removed.Contains(id) && !result.NotDeleted.ContainsKey(id))
                    result.NotDeleted[id] = "Revit did not remove it (no error given).";

            return result;
        }

        private static string GetSkipReason(Document doc, Element e)
        {
            if (e is Group) return "Is a group instance.";
            if (e.GroupId != ElementId.InvalidElementId) return $"Inside a group (Group Id {e.GroupId.Value}).";

            if (!doc.IsWorkshared) return null;

            if (WorksharingUtils.GetCheckoutStatus(doc, e.Id, out string owner) == CheckoutStatus.OwnedByOtherUser)
                return $"Owned by {owner}.";

            ModelUpdatesStatus update = WorksharingUtils.GetModelUpdatesStatus(doc, e.Id);
            if (update == ModelUpdatesStatus.DeletedInCentral || update == ModelUpdatesStatus.UpdatedInCentral)
                return "Out of date with central - reload latest first.";

            return null;
        }

        // ---------------- Confirmation ----------------

        private static bool Confirm(List<Phase> phases, List<ElementInfo> toDelete, List<ElementInfo> collateral, int notDeleted)
        {
            StringBuilder sb = new StringBuilder();

            sb.AppendLine($"{toDelete.Count} demolished element(s) will be permanently deleted.");
            sb.AppendLine();
            sb.AppendLine("By phase:");
            foreach (Phase p in phases)
                sb.AppendLine($"    {p.Name}: {toDelete.Count(i => i.DemolishedPhase == p.Name)}");

            sb.AppendLine();
            sb.AppendLine("By category:");
            AppendCategoryCounts(sb, toDelete);

            if (collateral.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"Revit will ALSO remove {collateral.Count} dependent item(s), including internal ones such as sketches:");
                AppendCategoryCounts(sb, collateral);
            }

            if (notDeleted > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"{notDeleted} element(s) will not be deleted (reasons go to the log).");
            }

            sb.AppendLine();
            sb.AppendLine("These elements will disappear from EARLIER phases too, including existing and demolition drawings. " +
                          "Save or detach a copy first if you need them.");
            sb.AppendLine();
            sb.Append("Click OK to delete. Close this window (X) to abort.");

            return new WarningLarge("Confirm Deletion", sb.ToString(), Credit, messageFontSize: 16).ShowDialog() == true;
        }

        private static void AppendCategoryCounts(StringBuilder sb, List<ElementInfo> items)
        {
            foreach (var g in items.GroupBy(i => i.Category).OrderByDescending(g => g.Count()))
                sb.AppendLine($"    {g.Key}: {g.Count()}");
        }

        // ---------------- Logging ----------------

        private static void AppendNotDeleted(RunLog log, List<string> issues,
            Dictionary<ElementId, ElementInfo> infos,
            Dictionary<ElementId, string> preSkipped, Dictionary<ElementId, string> notDeleted)
        {
            List<KeyValuePair<ElementId, string>> all = preSkipped.Concat(notDeleted).ToList();
            if (all.Count == 0) return;

            log.AppendLine();
            log.AppendLine($"=== Not deleted ({all.Count}) ===");
            log.AppendLine(ElementInfo.Header + "\tReason");
            foreach (var kvp in all)
            {
                string line = $"{infos[kvp.Key]}\t{kvp.Value}";
                log.AppendLine(line);
                issues.Add(line);
            }
        }

        private static ElementInfo Describe(Document doc, Element e)
        {
            return new ElementInfo
            {
                Id = e.Id.Value,
                Category = Safe(() => e.Category?.Name) ?? "(no category)",
                Class = e.GetType().Name,
                Name = Safe(() => e.Name) ?? "",
                Level = Safe(() => doc.GetElement(e.LevelId)?.Name) ?? "",
                CreatedPhase = Safe(() => doc.GetElement(e.CreatedPhaseId)?.Name) ?? "",
                DemolishedPhase = Safe(() => doc.GetElement(e.DemolishedPhaseId)?.Name) ?? "",
                DesignOption = Safe(() => e.DesignOption?.Name) ?? "Main Model",
                Pinned = e.Pinned
            };
        }

        // Some Revit properties throw instead of returning null for certain elements.
        private static string Safe(Func<string> read)
        {
            try { return read(); }
            catch { return null; }
        }

        // Records everything Revit raises at commit. Warnings are dismissed; any
        // error rolls the whole deletion back rather than letting Revit "resolve"
        // it by deleting or detaching more.
        private class FailureLogger : IFailuresPreprocessor
        {
            public List<string> Messages { get; } = new List<string>();

            public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
            {
                bool hasError = false;

                foreach (FailureMessageAccessor failure in accessor.GetFailureMessages())
                {
                    FailureSeverity severity = failure.GetSeverity();
                    string ids = string.Join(", ", failure.GetFailingElementIds().Select(id => id.Value));
                    Messages.Add($"{severity}: {failure.GetDescriptionText()} (Ids: {ids})");

                    if (severity == FailureSeverity.Warning) accessor.DeleteWarning(failure);
                    else hasError = true;
                }

                return hasError ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
            }
        }
    }
}
