using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Te1000Daemon
{
    // XAE / DTE shell actions:
    //   xae_status, xae_open_solution, xae_list_commands,
    //   xae_execute_command, xae_get_active_document,
    //   xae_get_selected_items, xae_focus_tree_item,
    //   xae_get_error_list, xae_clear_error_list,
    //   xae_save_all, xae_solution_build.
    internal static class XaeActions
    {
        public static void Register(Dictionary<string, ActionHandler> h)
        {
            h["xae_status"] = XaeStatus;
            h["xae_open_solution"] = XaeOpenSolution;
            h["xae_list_commands"] = XaeListCommands;
            h["xae_execute_command"] = XaeExecuteCommand;
            h["xae_get_active_document"] = XaeGetActiveDocument;
            h["xae_get_selected_items"] = XaeGetSelectedItems;
            h["xae_focus_tree_item"] = XaeFocusTreeItem;
            h["xae_get_error_list"] = XaeGetErrorList;
            h["xae_clear_error_list"] = XaeClearErrorList;
            h["xae_save_all"] = XaeSaveAll;
            h["xae_solution_build"] = XaeSolutionBuild;
            h["project_changes"] = ctx => ctx.Session.SaveAudit.Changes();
            h["project_save_preview"] = ctx => ctx.Session.SaveAudit.Preview();
            h["project_save_audit"] = ctx => ctx.Session.SaveAudit.Report();
            h["project_save"] = ctx => ctx.Session.SaveAudited();
        }

        // ---- shared helpers (port of bridge helper functions) ----------------

        // Get-SolutionInfo (bridge L581-601): {isOpen, fullName}.
        private static Json.JObj GetSolutionInfo(dynamic dte)
        {
            dynamic solution = dte.Solution;
            string fullName = null;
            bool isOpen = false;
            bool isOpenResolved = false;

            try { fullName = (string)solution.FullName; }
            catch { }

            try { isOpen = (bool)solution.IsOpen; isOpenResolved = true; }
            catch { isOpenResolved = false; }

            if (!isOpenResolved)
            {
                isOpen = !string.IsNullOrWhiteSpace(fullName);
            }

            var o = new Json.JObj();
            o["isOpen"] = isOpen;
            o["fullName"] = fullName;
            return o;
        }

        // Get-AutomationSettings (bridge L695-703). Retries TcAutomationSettings.
        private static dynamic GetAutomationSettings(dynamic dte)
        {
            return ComHelpers.WithRetry<dynamic>(delegate()
            {
                dynamic settings = dte.GetObject("TcAutomationSettings");
                if (settings == null) throw new BridgeException("TcAutomationSettings is null");
                return settings;
            }, 20, 250);
        }

        // Wait-ForSolutionOpen (bridge L610-621).
        private static Json.JObj WaitForSolutionOpen(dynamic dte, string expectedPath)
        {
            return ComHelpers.WithRetry<Json.JObj>(delegate()
            {
                Json.JObj info = GetSolutionInfo(dte);
                bool isOpen = info.Bool("isOpen");
                if (!isOpen) throw new BridgeException("Solution is not open yet");
                string fullName = info.Str("fullName");
                if (!string.IsNullOrWhiteSpace(expectedPath) &&
                    !string.Equals(fullName, expectedPath, StringComparison.Ordinal))
                {
                    throw new BridgeException("Different solution is active: " + fullName);
                }
                return info;
            }, 60, 500);
        }

        // Wait-ForBuildFinish (bridge L678-693): poll until BuildState != 2.
        private static Json.JObj WaitForBuildFinish(dynamic solutionBuild, int timeoutMs)
        {
            DateTime deadline = DateTime.Now.AddMilliseconds(timeoutMs);
            while (DateTime.Now < deadline)
            {
                int state = (int)solutionBuild.BuildState;
                if (state != 2)
                {
                    var done = new Json.JObj();
                    done["buildState"] = state;
                    done["lastBuildInfo"] = (int)solutionBuild.LastBuildInfo;
                    return done;
                }
                System.Threading.Thread.Sleep(500);
            }
            throw new BridgeException("Timed out waiting for build completion after " + timeoutMs + " ms");
        }

        // Invoke-DteCommand (bridge L705-750): {commandName, isAvailable, executed}.
        private static Json.JObj InvokeDteCommand(dynamic dte, string commandName)
        {
            if (string.IsNullOrWhiteSpace(commandName)) throw new BridgeException("CommandName is required");

            GetAutomationSettings(dte);
            dynamic cmd;
            try { cmd = dte.Commands.Item(commandName, 0); }
            catch (Exception ex) { throw new BridgeException("Command lookup failed for '" + commandName + "': " + ex.Message); }

            if (cmd == null) throw new BridgeException("Command not found: " + commandName);

            bool isAvailable = true;
            try { isAvailable = (bool)cmd.IsAvailable; }
            catch { }

            if (!isAvailable) throw new BridgeException("Command is not available in the current XAE context: " + commandName);

            try { dte.ExecuteCommand(commandName); }
            catch (Exception ex) { throw new BridgeException("ExecuteCommand failed for '" + commandName + "': " + ex.Message); }

            var o = new Json.JObj();
            o["commandName"] = commandName;
            o["isAvailable"] = isAvailable;
            o["executed"] = true;
            return o;
        }

        // Convert-SelectedItem (bridge L3002-3021).
        private static Json.JObj ConvertSelectedItem(dynamic selectedItem)
        {
            dynamic projectItem = ComHelpers.Safe<dynamic>(delegate() { return selectedItem.ProjectItem; });
            dynamic projectItemObject = null;
            if (projectItem != null)
            {
                projectItemObject = ComHelpers.Safe<dynamic>(delegate() { return projectItem.Object; });
            }

            dynamic pi = projectItem;
            dynamic pio = projectItemObject;

            var o = new Json.JObj();
            o["name"] = ComHelpers.SafeStr(delegate() { return selectedItem.Name; });
            o["projectName"] = ComHelpers.SafeStr(delegate() { return selectedItem.Project.Name; });
            o["projectItemName"] = ComHelpers.SafeStr(delegate() { return pi.Name; });
            o["projectItemKind"] = ComHelpers.SafeStr(delegate() { return pi.Kind; });
            o["treePath"] = ComHelpers.SafeStr(delegate() { return pio.PathName; });
            return o;
        }

        // ---- actions ---------------------------------------------------------

        // xae_status (L3689-3718).
        private static Json.JObj XaeStatus(ActionContext ctx)
        {
            dynamic dte = ctx.Dte(true);
            Json.JObj solution = GetSolutionInfo(dte);

            bool automationAvailable = false;
            try { dynamic s = GetAutomationSettings(dte); automationAvailable = (s != null); }
            catch { automationAvailable = false; }

            bool sysManagerAvailable = false;
            try { ctx.SysManager(); sysManagerAvailable = true; }
            catch { sysManagerAvailable = false; }

            var data = new Json.JObj();
            data["progId"] = ctx.ProgId;
            data["mode"] = ctx.Mode;
            data["solution"] = solution;
            data["automationSettingsAvailable"] = automationAvailable;
            data["sysManagerAvailable"] = sysManagerAvailable;
            // The lifecycle lease check needs these two fields even in manifest mode.
            // Do not expose the private daemon identity returned by legacy Info().
            if (EngineeringRoot.Enabled) data["session"] = ctx.Session.LeaseInfo();
            return data;
        }

        // xae_open_solution (L3720-3767).
        private static Json.JObj XaeOpenSolution(ActionContext ctx)
        {
            ctx.Session.OpenPinnedSolution(ctx.Payload.Bool("closeExisting"));
            ctx.Cache.Clear();
            return GetSolutionInfo(ctx.Dte());
        }
        // xae_list_commands (L3769-3803).
        private static Json.JObj XaeListCommands(ActionContext ctx)
        {
            string filter = ctx.Payload.Truthy("filter") ? ctx.Payload.Str("filter") : null;
            int limit = 250;
            if (ctx.Payload.Has("limit")) limit = ctx.Payload.Int("limit", 250);

            dynamic dte = ctx.Dte(true);
            var names = new List<string>();

            System.Text.RegularExpressions.Regex rx = null;
            if (!string.IsNullOrEmpty(filter))
            {
                rx = new System.Text.RegularExpressions.Regex(filter, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            }

            foreach (dynamic cmd in dte.Commands)
            {
                try
                {
                    string name = (string)cmd.Name;
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    if (rx != null && !rx.IsMatch(name)) continue;
                    names.Add(name);
                }
                catch { }
            }

            // Sort -Unique then Select -First $limit.
            var seen = new HashSet<string>(StringComparer.Ordinal);
            names.Sort(StringComparer.Ordinal);
            var commands = new Json.JArr();
            foreach (string n in names)
            {
                if (commands.Count >= limit) break;
                if (seen.Add(n)) commands.Add(n);
            }

            var data = new Json.JObj();
            data["filter"] = filter;
            data["count"] = commands.Count;
            data["commands"] = commands;
            return data;
        }

        // xae_execute_command (L3805-3843).
        private static Json.JObj XaeExecuteCommand(ActionContext ctx)
        {
            string commandName = ctx.Payload.Str("commandName");
            if (string.IsNullOrWhiteSpace(commandName)) throw new BridgeException("commandName is required");

            string args = ctx.Payload.Has("args") ? ctx.Payload.Str("args") : "";
            if (args == null) args = "";

            dynamic dte = ctx.Dte(true);
            GetAutomationSettings(dte);
            dynamic cmd = dte.Commands.Item(commandName, 0);
            if (cmd == null) throw new BridgeException("Command not found: " + commandName);

            bool isAvailable = true;
            try { isAvailable = (bool)cmd.IsAvailable; }
            catch { }

            if (!isAvailable) throw new BridgeException("Command is not available in the current XAE context: " + commandName);

            if (string.IsNullOrWhiteSpace(args)) dte.ExecuteCommand(commandName);
            else dte.ExecuteCommand(commandName, args);

            var data = new Json.JObj();
            data["commandName"] = commandName;
            data["args"] = args;
            data["isAvailable"] = isAvailable;
            data["executed"] = true;
            return data;
        }

        // xae_get_active_document (L3845-3860).
        private static Json.JObj XaeGetActiveDocument(ActionContext ctx)
        {
            dynamic dte = ctx.Dte(true);
            dynamic doc = ComHelpers.Safe<dynamic>(delegate() { return dte.ActiveDocument; });
            dynamic d = doc;

            var data = new Json.JObj();
            data["hasActiveDocument"] = (doc != null);
            data["name"] = ComHelpers.SafeStr(delegate() { return d.Name; });
            data["fullName"] = ComHelpers.SafeStr(delegate() { return d.FullName; });
            data["kind"] = ComHelpers.SafeStr(delegate() { return d.Kind; });
            data["projectItemName"] = ComHelpers.SafeStr(delegate() { return d.ProjectItem.Name; });
            return data;
        }

        // xae_get_selected_items (L3862-3883).
        private static Json.JObj XaeGetSelectedItems(ActionContext ctx)
        {
            dynamic dte = ctx.Dte(true);
            var items = new Json.JArr();
            int count = 0;

            try { count = (int)dte.SelectedItems.Count; }
            catch { }

            for (int i = 1; i <= count; i++)
            {
                items.Add(ConvertSelectedItem(dte.SelectedItems.Item(i)));
            }

            var data = new Json.JObj();
            data["count"] = count;
            data["items"] = items;
            return data;
        }

        // xae_focus_tree_item (L3886-3911).
        private static Json.JObj XaeFocusTreeItem(ActionContext ctx)
        {
            string treePath = ctx.Payload.Str("treePath");
            if (string.IsNullOrWhiteSpace(treePath)) throw new BridgeException("treePath is required");

            dynamic dte = ctx.Dte(true);
            dynamic sysManager = ctx.SysManager();
            dynamic item = ComHelpers.GetTreeItem(sysManager, treePath);
            dynamic vsProjectItem = ComHelpers.Safe<dynamic>(delegate() { return item.VSProjectItem; });
            if (vsProjectItem == null) throw new BridgeException("No VSProjectItem is available for tree item: " + treePath);

            dynamic vp = vsProjectItem;
            ComHelpers.Safe<object>(delegate() { dte.ExecuteCommand("View.SolutionExplorer"); return null; });
            ComHelpers.Safe<object>(delegate() { vp.ExpandView(); return null; });

            var data = new Json.JObj();
            data["treePath"] = treePath;
            data["expanded"] = true;
            data["note"] = "Best effort only. XAE did not expose a reliable programmatic selection method in this environment.";
            return data;
        }

        // xae_get_error_list (L3914-3954) + XaeErrorListProbe (L205-260).
        private static Json.JObj XaeGetErrorList(ActionContext ctx)
        {
            // R6: error_list-specific default lowered 200 -> 50 (build-error floods
            // collapse; count still reports the true total). severityFilter trims to
            // errors/warnings BEFORE the cap so an errors-only query is never starved
            // by a leading warning flood.
            int limit = 50;
            if (ctx.Payload.Has("limit")) limit = ctx.Payload.Int("limit", 50);
            string severityFilter = ctx.Payload.Has("severityFilter") ? ctx.Payload.Str("severityFilter") : "all";

            string error;
            ErrorListResult result = ReadErrorList(ctx, limit, severityFilter, out error);
            if (result == null)
            {
                var unavailable = new Json.JObj();
                unavailable["available"] = false;
                unavailable["count"] = 0;
                unavailable["items"] = new Json.JArr();
                if (!string.IsNullOrEmpty(error)) unavailable["error"] = error;
                return unavailable;
            }

            var data = new Json.JObj();
            data["available"] = true;
            data["count"] = result.TotalCount;
            data["returned"] = result.Items.Count;
            data["items"] = result.Items;
            return data;
        }

        // xae_clear_error_list (L3957-3970).
        private static Json.JObj XaeClearErrorList(ActionContext ctx)
        {
            dynamic dte = ctx.Dte(true);
            Json.JObj showResult = InvokeDteCommand(dte, "View.ErrorList");
            Json.JObj clearResult = InvokeDteCommand(dte, "OtherContextMenus.ErrorList.Clear");

            var data = new Json.JObj();
            data["cleared"] = true;
            data["showCommand"] = showResult;
            data["clearCommand"] = clearResult;
            return data;
        }

        // xae_save_all (L5306-5317): Save-Solution (File.SaveAll) then SolutionInfo.
        private static Json.JObj XaeSaveAll(ActionContext ctx)
        {
            return ctx.Session.SaveAudited();
        }

        // xae_solution_build (L5436-5502).
        // Observe dependencies actually scheduled by DTE; BuildProject alone cannot prove isolation.
        private static void BuildObserved(object raw, string configuration, string project, EngineeringRoot root, Json.JObj result)
        {
            VsInterop.EnsureResolver();
            var dte = (EnvDTE.DTE)raw;
            var events = dte.Events.BuildEvents;
            var starts = new Json.JArr();
            var ends = new Json.JArr();
            bool completed = false;
            bool targetOnly = true;
            Func<string, string, string, bool> matches = delegate(string name, string cfg, string platform)
            {
                if (string.IsNullOrEmpty(name) || cfg != root.Configuration || platform != root.Platform) return false;
                return String.Equals(name, project, StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(name.Replace('\\', '/'), root.Project, StringComparison.OrdinalIgnoreCase);
            };
            EnvDTE._dispBuildEvents_OnBuildProjConfigBeginEventHandler begin =
                delegate(string name, string cfg, string platform, string solution)
                {
                    targetOnly &= matches(name, cfg, platform);
                    starts.Add(new Json.JObj().Set("project", name).Set("configuration", cfg).Set("platform", platform));
                };
            EnvDTE._dispBuildEvents_OnBuildProjConfigDoneEventHandler end =
                delegate(string name, string cfg, string platform, string solution, bool success)
                {
                    targetOnly &= success && matches(name, cfg, platform);
                    ends.Add(new Json.JObj().Set("project", name).Set("configuration", cfg).Set("platform", platform).Set("success", success));
                };
            EnvDTE._dispBuildEvents_OnBuildDoneEventHandler done =
                delegate(EnvDTE.vsBuildScope scope, EnvDTE.vsBuildAction action)
                {
                    completed = scope == EnvDTE.vsBuildScope.vsBuildScopeProject &&
                        action == EnvDTE.vsBuildAction.vsBuildActionBuild;
                };
            events.OnBuildProjConfigBegin += begin;
            try
            {
                events.OnBuildProjConfigDone += end;
                try
                {
                    events.OnBuildDone += done;
                    try { dte.Solution.SolutionBuild.BuildProject(configuration, project, true); }
                    finally { events.OnBuildDone -= done; }
                }
                finally { events.OnBuildProjConfigDone -= end; }
            }
            finally { events.OnBuildProjConfigBegin -= begin; }
            var build = dte.Solution.SolutionBuild;
            bool isolated = completed && targetOnly && starts.Count == 1 && ends.Count == 1 &&
                build.BuildState == EnvDTE.vsBuildState.vsBuildStateDone && build.LastBuildInfo == 0;
            result.Set("buildStarted", starts).Set("buildFinished", ends).Set("projectBuildDone", completed)
                .Set("onlyTargetObserved", isolated);
        }

        private static Json.JObj XaeSolutionBuild(ActionContext ctx)
        {
            var result = new Json.JObj();
            var audit = ctx.Session.SaveAudit.Build(delegate
            {
                dynamic dte = ctx.Dte();
                dynamic sm = ctx.SysManager();
                string configuration = "Debug|TwinCAT RT (x64)";
                if (ctx.Root == null) sm.ConfigurationManager.ActiveTargetPlatform = "TwinCAT RT (x64)";
                else
                {
                    if ((string)sm.ConfigurationManager.ActiveTargetPlatform != ctx.Root.Platform)
                        throw new BridgeException("Active platform does not match the approved root.");
                    configuration = ctx.Root.Configuration + "|" + ctx.Root.Platform;
                }
                string plcProject = ctx.Root != null ? ctx.Root.ProjectPath(OfflinePolicy.SolutionPath) : System.IO.Path.Combine(System.IO.Path.GetDirectoryName(OfflinePolicy.SolutionPath), OfflinePolicy.PlcDirectory, OfflinePolicy.PlcDirectory + ".plcproj");
                if (!System.IO.File.Exists(plcProject)) throw new BridgeException("PLC project not found: " + plcProject);
                dynamic build = dte.Solution.SolutionBuild;
                if (ctx.Root != null && Marshal.IsComObject((object)dte))
                    BuildObserved((object)dte, configuration, plcProject, ctx.Root, result);
                else build.BuildProject(configuration, plcProject, true);
                GitCheckout.AssertPinned();
                result["buildState"] = (int)build.BuildState;
                result["lastBuildInfo"] = (int)build.LastBuildInfo;
                result["project"] = plcProject;
                result["configuration"] = configuration;
                if (ctx.Root != null)
                {
                    result["rootId"] = ctx.Root.Id;
                    result["implicitProjects"] = null;
                    result["independentBuildVerified"] = false;
                    result["diagnostics"] = null;
                    if (System.Runtime.InteropServices.Marshal.IsComObject((object)dte))
                    {
                        string error;
                        var list = ReadErrorList(ctx, 200, "all", out error);
                        if (list != null && list.TotalCount == 0 && result.Bool("onlyTargetObserved"))
                        {
                            result["independentBuildVerified"] = true;
                            result["implicitProjects"] = new Json.JArr();
                        }
                        if (list != null) result["diagnostics"] = new Json.JObj().Set("source", "DTE.ErrorList")
                            .Set("items", list.Items).Set("total", list.TotalCount).Set("truncated", list.TotalCount > list.Items.Count);
                    }
                }
                result["offline"] = true;
            });
            result["auditArchive"] = audit["archive"];
            return result;
        }
        // ---- error-list reading (port of XaeErrorListProbe, bridge L205-260) -
        // Reads the DTE ToolWindows ErrorList through the STRONGLY-TYPED DTE2 cast,
        // exactly like the PS bridge's XaeErrorListProbe. Raw IDispatch late
        // binding (`dynamic dte.ToolWindows.ErrorList`) returns NULL on TcXaeShell
        // — EnvDTE80.ToolWindows.get_ErrorList is not reachable that way — so the
        // earlier dynamic port always reported the list "unavailable". The typed
        // cast (GetTypedObjectForIUnknown → DTE2) returns a live ErrorList. The
        // EnvDTE PIAs are loaded at runtime by VsInterop. Returns null + an error
        // string on failure (matches the PS {available:false} path). Item key order
        // matches the PS handler at L3935-3942: description, fileName, line, column,
        // project, errorLevel.
        private sealed class ErrorListResult
        {
            public int TotalCount;
            public Json.JArr Items;
        }

        // R6: ErrorLevel serializes as the strings "vsBuildErrorLevelHigh"/"Medium"/
        // "Low" (High = error, Medium = warning, Low = message) — NOT "Error". Match
        // on the substring so each filter maps to exactly one documented severity:
        // errors -> High, warnings -> Medium. Low (message) rows show only under 'all'
        // (folding them into 'warnings' would inflate the warning count).
        private static bool SeverityMatches(string level, string filter)
        {
            if (string.IsNullOrEmpty(filter) || filter == "all") return true;
            if (level == null) return false;
            if (filter == "errors") return level.IndexOf("High", StringComparison.OrdinalIgnoreCase) >= 0;
            if (filter == "warnings") return level.IndexOf("Medium", StringComparison.OrdinalIgnoreCase) >= 0;
            return true;
        }

        private static ErrorListResult ReadErrorList(ActionContext ctx, int limit, string severityFilter, out string error)
        {
            error = null;
            IntPtr pUnk = IntPtr.Zero;
            try
            {
                // Acquire the DTE inside the try so a dead/absent XAE (ctx.Dte
                // throws) takes the graceful {available:false, error:...} path
                // instead of escaping as a hard com_error.
                object rawDte = ctx.Dte(true);
                pUnk = Marshal.GetIUnknownForObject(rawDte);
                EnvDTE80.DTE2 dte = (EnvDTE80.DTE2)Marshal.GetTypedObjectForIUnknown(pUnk, typeof(EnvDTE80.DTE2));

                try { dte.ExecuteCommand("View.ErrorList", " "); }
                catch { }
                System.Threading.Thread.Sleep(1000);

                EnvDTE80.ErrorList errorList = dte.ToolWindows.ErrorList;
                if (errorList == null) { error = "ToolWindows.ErrorList returned null"; return null; }

                try { errorList.ShowErrors = true; } catch { }
                try { errorList.ShowWarnings = true; } catch { }
                try { errorList.ShowMessages = true; } catch { }

                EnvDTE80.ErrorItems errorItems = errorList.ErrorItems;
                int rawCount = errorItems.Count;

                // R6: with a severity filter active, walk ALL items so `count` reflects
                // the true matching total (one COM ErrorLevel read per item). Without a
                // filter the total IS rawCount, so stop collecting at `limit` and skip
                // the full walk — keeps the common build-flood path bounded (R7).
                bool filtering = !(string.IsNullOrEmpty(severityFilter) || severityFilter == "all");
                int matchedTotal = 0;
                var items = new Json.JArr();
                for (int i = 1; i <= rawCount; i++)
                {
                    if (!filtering && items.Count >= limit) break; // total is rawCount; no need to walk on
                    EnvDTE80.ErrorItem item = errorItems.Item(i);
                    string level = ComHelpers.SafeStr(delegate() { return item.ErrorLevel; });
                    if (!SeverityMatches(level, severityFilter)) continue;
                    matchedTotal++;
                    if (items.Count >= limit) continue; // keep counting, stop collecting
                    var o = new Json.JObj();
                    o["description"] = ComHelpers.SafeStr(delegate() { return item.Description; });
                    o["fileName"] = ComHelpers.SafeStr(delegate() { return item.FileName; });
                    o["line"] = NullableInt(delegate() { return item.Line; });
                    o["column"] = NullableInt(delegate() { return item.Column; });
                    o["project"] = ComHelpers.SafeStr(delegate() { return item.Project; });
                    o["errorLevel"] = level;
                    items.Add(o);
                }

                ErrorListResult result = new ErrorListResult();
                result.TotalCount = filtering ? matchedTotal : rawCount;
                result.Items = items;
                return result;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                Log.Error("ReadErrorList failed", ex);
                return null;
            }
            finally
            {
                if (pUnk != IntPtr.Zero) Marshal.Release(pUnk);
            }
        }

        // Get-SafeValue { [int]$x } / Normalize-ScalarValue: a value that fails to
        // read becomes null (not 0), matching the PS shape.
        private static object NullableInt(Func<object> f)
        {
            try
            {
                object v = f();
                if (v == null) return null;
                return (object)ComHelpers.ToInt(v);
            }
            catch { return null; }
        }
    }
}
