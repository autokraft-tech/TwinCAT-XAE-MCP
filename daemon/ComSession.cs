using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace Te1000Daemon
{
    // Acquires and CACHES the DTE + ITcSysManager once, with a cheap health-check
    // and transparent reconnect. Ports Get-PreferredDteFromRot (bridge L387-419),
    // Get-Dte (L533-579), and Get-SysManager (L623-676). All members are called
    // on the owning STA thread (ComWorker.Pump).
    public sealed class ComSession
    {
        private dynamic _dte;
        private dynamic _sysManager;
        private string _progId;
        private string _mode;
        private bool _owned;
        private int _xaePid;
        private long _xaeStartTicks;
        private int _openCount;
        private System.Threading.Mutex _ownerMutex;
        private string _initializationError;
        private string _initializationStage = "DTE acquisition";
        private string _lease;
        private bool _recoveredStateChecked;
        public Action<int> ProcessIdentified;

        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

        public int XaePid { get { return _xaePid; } }
        private volatile bool _indeterminate;
        internal void MarkIndeterminate() { _indeterminate = true; }
        private ProjectSaveAudit _saveAudit;
        internal ProjectSaveAudit SaveAudit { get { return _saveAudit ?? (_saveAudit = new ProjectSaveAudit(OfflinePolicy.SolutionPath) { Indeterminate = () => _indeterminate }); } }
        internal void BeforeObjectWrite(string path, bool create, int type = 604, string methodOwner = null)
        {
            GitCheckout.AssertPinned();
            AssertRecoveredSaved();
            foreach (dynamic document in _dte.Documents)
                if (!(bool)document.Saved) throw new BridgeException("Unsaved editor document detected; preserve user edits before MCP writes.");
            SaveAudit.BeforeObjectWrite(path, create, type, methodOwner);
        }
        internal void AfterObjectWrite()
        {
            GitCheckout.AssertPinned();
            SaveAudit.AfterObjectWrite();
        }
        internal Json.JObj SaveAudited()
        {
            GitCheckout.AssertPinned();
            AssertSolution();
            AssertRecoveredSaved();
            string root = Path.GetDirectoryName(Path.GetFullPath(OfflinePolicy.SolutionPath)) + Path.DirectorySeparatorChar;
            foreach (dynamic project in _dte.Solution.Projects)
                if (!Path.GetFullPath((string)project.FullName).StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    throw new BridgeException("SaveAll scope contains a project outside the pinned solution directory.");
            if (!SaveAudit.CreatingLibrary && !SaveAudit.EditingInfo) AssertSaved();
            else
            {
                foreach (dynamic document in _dte.Documents)
                    if (!(bool)document.Saved) throw new BridgeException("Unsaved editor during library creation.");
                foreach (dynamic project in _dte.Solution.Projects)
                    if (!OfflinePolicy.SamePath((string)project.FullName, Path.Combine(root, "NexPlcLibraries.tsproj")))
                        throw new BridgeException("Unexpected project in creation save scope.");
            }
            return SaveAudit.Save(delegate
            {
                GitCheckout.AssertPinned();
                _dte.ExecuteCommand("File.SaveAll");
                GitCheckout.AssertPinned();
                if (SaveAudit.CreatingLibrary || SaveAudit.EditingInfo) AssertSaved();
            });
        }
        internal void AssertRecoveredSaved()
        {
            SaveAudit.AssertUnblocked();
            if (!SaveAudit.Recovered || _recoveredStateChecked) return;
            try { AssertSaved(); }
            catch (Exception ex) { SaveAudit.Block("Recovered XAE has unproven unsaved state: " + ex.Message); throw; }
            _recoveredStateChecked = true;
        }
        public bool CloseOwned()
        {
            if (OfflinePolicy.SamePath(OfflinePolicy.SolutionPath, OfflinePolicy.WriteSolutionPath)) SaveAudit.AssertCanCloseOrCreate();
            if (!_owned || !ProcessAlive() || (object)_dte == null) return false;
            // Git drift forbids engineering operations, but must not prevent a
            // saved, unchanged owned instance from closing without saving.
            AssertSolutionPath();
            AssertSaved();
            _dte.Solution.Close(false);
            _dte.Quit();
            try
            {
                using (var process = Process.GetProcessById(_xaePid))
                    if (!process.WaitForExit(10000)) throw new BridgeException("Owned XAE exit not yet confirmed; preserve lease and diagnose.");
            }
            catch (ArgumentException) { } // The identified process has already exited.
            File.WriteAllLines(_lease, LeaseFields("closed"));
            _owned = false;
            return true;
        }
        internal void AssertSaved()
        {
            if (!(bool)_dte.Solution.Saved) throw new BridgeException("Owned solution has unsaved changes; refusing shutdown.");
            foreach (dynamic project in _dte.Solution.Projects)
                if (!(bool)project.Saved) throw new BridgeException("Owned project has unsaved changes; refusing shutdown.");
            foreach (dynamic document in _dte.Documents)
                if (!(bool)document.Saved) throw new BridgeException("Owned document has unsaved changes; refusing shutdown.");
        }
        private string _sessionRef;
        private string _observedIdentity;
        private object _managerProject;

        private string CachedManagerName()
        {
            if (_managerProject == null) return (string)_sysManager.Name;
            dynamic project = _managerProject;
            if (!OfflinePolicy.SamePath((string)project.FullName, Path.Combine(
                Path.GetDirectoryName(OfflinePolicy.SolutionPath), OfflinePolicy.ProjectName + ".tsproj")) ||
                !Object.ReferenceEquals((object)project.Object, (object)_sysManager)) return null;
            return (string)project.Name;
        }

        internal string AuditSession()
        {
            string identity = CachedIdentity();
            if (identity == null) throw new BridgeException("Stale engineering session.");
            return identity;
        }

        internal void AssertCreationManager(EngineeringRoot root)
        {
            if (!_owned || _managerProject == null || CachedManagerName() != root.Manager ||
                root.Manager != OfflinePolicy.ProjectName)
                throw new BridgeException("Creation requires the exact owned manager.");
        }

        internal void AssertRoot(EngineeringRoot root)
        {
            if (CachedManagerName() != root.Manager || root.Manager != OfflinePolicy.ProjectName)
                throw new BridgeException("Root manager identity mismatch.");
            if (!root.CreationOnly) root.ProjectPath(OfflinePolicy.SolutionPath);
            var project = PlcProjectHelper.Resolve((object)_sysManager, "TIPC^" + root.Id);
            if (project.PlcName != root.Id || project.ProjectPath != root.Tree ||
                ((TCatSysManagerLib.ITcSmTreeItem)project.NestedProject).PathName != root.Tree)
                throw new BridgeException("PLC project identity mismatch.");
        }

        private string CachedIdentity()
        {
            if (!ProcessAlive() || !(bool)_dte.Solution.IsOpen ||
                !OfflinePolicy.SamePath((string)_dte.Solution.FullName, OfflinePolicy.SolutionPath)) return null;
            string manager = CachedManagerName();
            foreach (var root in EngineeringRoot.All) if (root.Manager != manager) return null;
            string branch = Environment.GetEnvironmentVariable("TE1000_GIT_BRANCH");
            string head = Environment.GetEnvironmentVariable("TE1000_GIT_HEAD");
            // Do not launch git from a cached read. A missing loose ref is unverified.
            if (GitCheckout.SingleCheckout)
            {
                string checkout = Environment.GetEnvironmentVariable("TE1000_GIT_CHECKOUT");
                string git = Path.Combine(checkout, ".git");
                string reference = "refs/heads/" + branch;
                if (string.IsNullOrEmpty(branch) || branch.Contains("..") ||
                    File.ReadAllText(Path.Combine(git, "HEAD")).Trim() != "ref: " + reference ||
                    File.ReadAllText(Path.Combine(git, reference)).Trim() != head) return null;
            }
            return string.Join("|", _xaePid, _xaeStartTicks, _openCount, manager, branch, head, LifecycleIdentity.PolicyHash);
        }

        // Only the already-open pinned project is eligible. Never invoke a property setter during inspection.
        internal Json.JObj LibrarySurface(EngineeringRoot root)
        {
            var result = new Json.JObj();
            string project = root.ProjectPath(OfflinePolicy.SolutionPath);
            result["disk"] = ProjectSaveAudit.ReadLibraryFields(project);
            foreach (string path in new[] { "TIPC^" + root.Id, root.Tree })
            {
                var item = (TCatSysManagerLib.ITcSmTreeItem)_sysManager.LookupTreeItem(path);
                if (item.PathName != path) throw new BridgeException("PLC metadata path mismatch.");
                var doc = ProjectSaveAudit.ParseSurface(item.ProduceXml(false));
                if (path == root.Tree) result["live"] = ProjectSaveAudit.ProjectInfo(doc);
                else result["liveProjectGuid"] = (string)doc.Root.Element("PlcProjectDef").Element("ProjectGUID");
            }
            Guid live, disk;
            var diskFields = result.Obj("disk").Obj("fields");
            result["identityMatched"] = Guid.TryParse(result.Str("liveProjectGuid"), out live) &&
                Guid.TryParse(diskFields.Str("ProjectGuid"), out disk) && live != Guid.Empty && live == disk &&
                diskFields.Str("Name") == root.Id;
            result["target"] = ProjectSaveAudit.TargetInfo(root.Id);
            return result;
        }

        internal static string CompanyEdge(string owner, string target)
        {
            if (target == null || !target.StartsWith("NexPlc_", StringComparison.OrdinalIgnoreCase)) return "unknown";
            if (owner == target) return "cycle";
            if (owner == "NexPlc_Components" && target == "NexPlc_Core" ||
                (owner == "NexPlc_Process" || owner == "NexPlc_Simulation") &&
                (target == "NexPlc_Core" || target == "NexPlc_Components")) return "allowed";
            if (owner == "NexPlc_Simulation" && target == "NexPlc_Process") return "requiresReview";
            return "outOfScope";
        }

        private static Json.JObj Observation(object value, string source, string time)
        {
            return new Json.JObj().Set("value", value).Set("source", source).Set("observedAt", time)
                .Set("reason", value == null ? "No authoritative cached value" : null);
        }

        private void VersionEvidence(Json.JObj fields, string time)
        {
            object manager = _sysManager;
            var flag = Evidence.Read(time, "ITcSysManager12.TcVersionFixed", delegate {
                return ((TCatSysManagerLib.ITcSysManager12)manager).TcVersionFixed;
            });
            var pin = Evidence.Read(time, "ITcSysManager14.PinnedTcVersion", delegate {
                return ((TCatSysManagerLib.ITcSysManager14)manager).PinnedTcVersion;
            });
            if (object.Equals(flag["value"], false))
            {
                if (pin["value"] != null) pin.Set("value", null).Set("reason", "CONFLICT");
                else if (pin.Str("reason") == "EMPTY") pin["reason"] = "NOT_APPLICABLE";
            }
            fields.Set("versionFixed", flag).Set("pinnedVersion", pin);
        }

        private bool VerifyNestedProject(EngineeringRoot root)
        {
            string path = "TIPC^" + root.Id;
            var parent = (TCatSysManagerLib.ITcSmTreeItem)(object)_sysManager.LookupTreeItem(path);
            if (parent.PathName != path) return false;
            var nested = ((TCatSysManagerLib.ITcProjectRoot)parent).NestedProject;
            if (nested == null || nested.PathName != root.Tree) return false;
            var node = (TCatSysManagerLib.ITcSmTreeItem)(object)_sysManager.LookupTreeItem(root.Tree);
            return node.PathName == root.Tree;
        }

        // This path must not call GetDte, GetSysManager, or the lazy SaveAudit accessor.
        internal Json.JObj InspectCached(Json.JObj query, bool inspect)
        {
            var stale = new Json.JObj().Set("status", "STALE_SESSION");
            if (!EngineeringRoot.Valid) return new Json.JObj().Set("status", "UNSUPPORTED");
            if (query.Has("expectedSolutionPath") && !OfflinePolicy.SamePath(query.Str("expectedSolutionPath"), OfflinePolicy.SolutionPath))
                return new Json.JObj().Set("status", "MISMATCH");
            if ((object)_dte == null || (object)_sysManager == null)
            {
                _sessionRef = null;
                return inspect ? stale : new Json.JObj().Set("status", "NO_SESSION");
            }
            try
            {
                string before = CachedIdentity();
                if (before == null || (inspect && (before != _observedIdentity || _sessionRef == null ||
                    query.Str("sessionRef") != _sessionRef))) { _sessionRef = null; return stale; }
                string time = DateTime.UtcNow.ToString("o");
                var result = new Json.JObj().Set("observedAt", time);
                if (!inspect)
                {
                    if (_sessionRef == null || _observedIdentity != before)
                        _sessionRef = Guid.NewGuid().ToString("N");
                    _observedIdentity = before;
                    var ids = new Json.JArr();
                    foreach (var root in EngineeringRoot.All) ids.Add(root.Id);
                    result.Set("status", "READY").Set("sessionRef", _sessionRef).Set("generation", _openCount)
                        .Set("manager", CachedManagerName()).Set("solution", OfflinePolicy.SolutionPath)
                        .Set("mode", OfflinePolicy.SamePath(OfflinePolicy.SolutionPath, OfflinePolicy.WriteSolutionPath) ? "Dev" : "readOnly")
                        .Set("roots", ids);
                }
                else
                {
                    var root = EngineeringRoot.Require(query["rootId"] as string, "read");
                    result.Set("rootId", root.Id).Set("status", "PARTIAL");
                    var fields = new Json.JObj();
                    var block = new Json.JObj().Set("schemaVersion", 1).Set("section", query.Str("section")).Set("fields", fields);
                    result["evidenceB2"] = block;
                    switch (query.Str("section"))
                    {
                        case "environment":
                            result["host"] = Evidence.Read(time, "DTE.Version", () => (string)_dte.Version);
                            foreach (string name in new[] { "xaeBuild", "projectCompiler", "buildCompiler", "runtimeTarget" })
                                result[name] = fields[name] = Evidence.Unknown(time);
                            result["targetPlatform"] = Evidence.Read(time, "System Manager.ActiveTargetPlatform",
                                () => (string)_sysManager.ConfigurationManager.ActiveTargetPlatform);
                            VersionEvidence(fields, time);
                            break;
                        case "projects":
                            if (!VerifyNestedProject(root)) { _sessionRef = null; return stale; }
                            fields["projectGuid"] = Evidence.Unknown(time);
                            if (_owned && root.Manager == "NexPlcLibraries" && GitCheckout.SingleCheckout)
                            {
                                try
                                {
                                    var surface = LibrarySurface(root);
                                    result["librarySurface"] = surface;
                                    if (surface.Bool("identityMatched"))
                                        fields["projectGuid"] = Observation(surface.Str("liveProjectGuid"), "PlcProjectDef.ProjectGUID + plcproj", time);
                                }
                                catch (Exception) { result["librarySurface"] = null; }
                            }
                            result["projects"] = new Json.JArr { Observation(root.Tree, "System Manager.PathName", time) };
                            result["reason"] = fields.Obj("projectGuid")["value"] == null ? "Project GUID and compiler identity unverified" : "Compiler identity unverified";
                            break;
                        case "references":
                        case "dependencies":
                            result.Set("complete", false).Set("transitiveEdges", null).Set("cyclesVerified", false)
                                .Set("references", null).Set("reason", "Direct references only; transitive edges and compiler graph unverified");
                            block["rows"] = null;
                            try
                            {
                                string path = root.Tree + "^References";
                                dynamic refs = _sysManager.LookupTreeItem(path);
                                if ((string)refs.PathName != path) { _sessionRef = null; return stale; }
                                PlcLibraryHelper.InspectReferences((object)refs, root.Id, time, result, block);
                            }
                            catch (Exception) { result["reason"] = "Reference collection unavailable"; }
                            break;
                        default: return new Json.JObj().Set("status", "UNSUPPORTED");
                    }
                }
                if (before == CachedIdentity()) return result;
            }
            catch (Exception) { /* Fail closed without exposing COM or local identity details. */ }
            _sessionRef = null;
            return stale;
        }

        internal Json.JObj LeaseInfo()
        {
            return new Json.JObj().Set("xaePid", _xaePid).Set("owned", _owned);
        }

        public Json.JObj Info()
        {
            var info = new Json.JObj();
            info["xaePid"] = _xaePid;
            info["daemonPid"] = Process.GetCurrentProcess().Id;
            info["owned"] = _owned;
            info["mode"] = _mode;
            info["solutionOpenCount"] = _openCount;
            info["xaeStartTicks"] = _xaeStartTicks.ToString();
            info["identity"] = LifecycleIdentity.Info();
            return info;
        }

        private bool ProcessAlive()
        {
            try { using (var p = Process.GetProcessById(_xaePid)) return !p.HasExited && p.StartTime.ToUniversalTime().Ticks == _xaeStartTicks; }
            catch (ArgumentException) { return false; }
        }

        private void RecordProcess()
        {
            uint pid;
            GetWindowThreadProcessId(new IntPtr((long)_dte.MainWindow.HWnd), out pid);
            if (pid == 0) throw new BridgeException("Cannot identify XAE process; refusing an unowned session.");
            _xaePid = (int)pid;
            using (var p = Process.GetProcessById(_xaePid))
            {
                if (p.SessionId != LifecycleIdentity.SessionId) throw new BridgeException("Cross-session XAE rejected.");
                _xaeStartTicks = p.StartTime.ToUniversalTime().Ticks;
            }
            if (ProcessIdentified != null) ProcessIdentified(_xaePid);
        }

        public void AssertSolution()
        {
            GitCheckout.AssertPinned();
            AssertSolutionPath();
        }

        private void AssertSolutionPath()
        {
            string actual = (string)_dte.Solution.FullName;
            if (!OfflinePolicy.SamePath(actual, OfflinePolicy.SolutionPath))
                throw new BridgeException("Wrong solution; expected '" + OfflinePolicy.SolutionPath + "', actual '" + actual + "'. No operation performed.");
        }

        public void OpenPinnedSolution(bool reload)
        {
            if (reload)
            {
                if (!_owned) throw new BridgeException("Cannot close a user-owned XAE solution.");
                OfflinePolicy.AssertWritableSolution();
                AssertSolution();
                SaveAudited();
                _dte.Solution.Close(false);
                _sysManager = null;
            }
            else
            {
                string current = (string)_dte.Solution.FullName;
                if (!string.IsNullOrEmpty(current)) { AssertSolution(); return; }
                if (!_owned) throw new BridgeException("Will not open a solution in a user-owned XAE instance.");
            }
            _initializationStage = "Solution.Open";
            GitCheckout.AssertPinned();
            Log.Write("Opening pinned solution: " + OfflinePolicy.SolutionPath);
            _dte.Solution.Open(OfflinePolicy.SolutionPath);
            _openCount++;
            var deadline = DateTime.UtcNow.AddSeconds(90);
            do
            {
                try
                {
                    string actual = (string)_dte.Solution.FullName;
                    if (!string.IsNullOrEmpty(actual)) { AssertSolution(); return; }
                }
                catch (Exception ex) { if (!ComHelpers.IsRetryableComError(ex) && !(ex is Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)) throw; }
                System.Threading.Thread.Sleep(250);
            } while (DateTime.UtcNow < deadline);
            throw new BridgeException("Timed out waiting for the pinned solution.");
        }

        // Best-effort release of a COM RCW. Guards against already-released RCWs
        // and non-COM objects (Marshal.ReleaseComObject throws ArgumentException
        // on a non-COM object, InvalidComObjectException on an already-released
        // one). Release our reference once; never over-release a shared RCW.
        private static void SafeRelease(object com)
        {
            if (com == null) return;
            try
            {
                if (!Marshal.IsComObject(com)) return;
                Marshal.ReleaseComObject(com);
            }
            catch { /* already released / not a COM RCW — ignore */ }
        }

        // Return a live, cached DTE for (progId, mode); reconnect if stale/dead.
        public dynamic GetDte(string progId, string mode, bool visible = true)
        {
            GitCheckout.AssertPinned();
            progId = OfflinePolicy.ProgId;
            mode = OfflinePolicy.SessionMode;
            if (_initializationError != null) throw new BridgeException(_initializationError);

            if ((object)_dte != null && _progId == progId)
            {
                if (ProcessAlive())
                {
                    // A busy live XAE must never cause a second instance to start.
                    AssertSolution();
                    return _dte;
                }
                _initializationError = "XAE process lost; no automatic replacement. Inspect audit and lease before operator restart.";
                throw new BridgeException(_initializationError);
            }

            try
            {
                _dte = AcquireDte(progId, mode, visible);
                _progId = progId;
                _mode = mode;
                _sysManager = null;
                RecordProcess();
                if (_owned) OpenPinnedSolution(false);
                AssertSolution();
            }
            catch (Exception ex)
            {
                Log.Error("Session initialization at " + _initializationStage, ex);
                _initializationError = "Session initialization failed at " + _initializationStage + "; restart daemon after resolving: " + ex.Message;
                throw new BridgeException(_initializationError);
            }
            return _dte;
        }

        // The mode is fixed at daemon startup, never by a tool request.
        private dynamic AcquireDte(string progId, string mode, bool visible)
        {
            switch (mode)
            {
                case "active":
                {
                    dynamic d = GetPreferredDteFromRot(progId);
                    if (d != null) return d;
                    return Marshal.GetActiveObject(progId);
                }
                case "createOnce":
                    return CreateOwnedDte(progId, visible);
                default:
                    throw new BridgeException("Unsupported DTE mode: " + mode);
            }
        }

        // One operator-approved lost read-only lease. Never infer a clean close.
        internal static void VerifyLostReadOnly(string lease, string[] fields, int pid, long ticks, string digest)
        {
            if (fields[6] != "owned" || pid <= 0 || ticks <= 0 || ticks > DateTime.UtcNow.Ticks ||
                !String.IsNullOrEmpty(OfflinePolicy.WriteSolutionPath) ||
                !String.IsNullOrEmpty(Environment.GetEnvironmentVariable("TE1000_WRITE_ROOTS")) ||
                !String.IsNullOrEmpty(Environment.GetEnvironmentVariable("TE1000_GIT_WORKFLOW")) ||
                !LifecycleIdentity.PipeName.StartsWith("nexplc-readonly-", StringComparison.Ordinal) ||
                digest != ProjectSaveAudit.Hash(File.ReadAllBytes(lease)))
                throw new BridgeException("Owned XAE was lost without audited shutdown; no replacement will be created. Preserve lease/journal.");
            try
            {
                using (var process = Process.GetProcessById(pid))
                    throw new BridgeException("Recorded PID still exists; refuse recovery even after PID reuse.");
            }
            catch (ArgumentException) { }
            string history = LifecycleIdentity.AuditDirectory(Path.GetDirectoryName(Path.GetFullPath(OfflinePolicy.SolutionPath)));
            if (Directory.Exists(history) && Directory.GetFiles(history, "pending.json", SearchOption.AllDirectories).Length != 0)
                throw new BridgeException("Unfinished journal blocks read-only recovery.");
        }

        private dynamic CreateOwnedDte(string progId, bool visible)
        {
            // A persisted ownership lease prevents duplicate XAE after daemon failure.
            string key;
            using (var sha = System.Security.Cryptography.SHA256.Create())
                key = BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(OfflinePolicy.SolutionPath).ToUpperInvariant()))).Replace("-", "");
            if (_ownerMutex == null)
            {
                _ownerMutex = new System.Threading.Mutex(false, "Global\\NexPlcXae_" + key);
                bool acquired;
                try { acquired = _ownerMutex.WaitOne(0); } catch (System.Threading.AbandonedMutexException) { acquired = true; }
                if (!acquired) throw new BridgeException("Another daemon owns this solution's createOnce session.");
            }
            string leaseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexPlcXaeMcp");
            Directory.CreateDirectory(leaseDir);
            string lease = Path.Combine(leaseDir, key + ".lease");
            _lease = lease;
            string recoveryDigest = null;
            string approval = Environment.GetEnvironmentVariable("TE1000_RECOVER_READONLY_SHA256");
            string[] fields = File.Exists(lease) ? File.ReadAllLines(lease) : null;
            if (!String.IsNullOrEmpty(approval) && (fields == null || fields.Length != 7 || fields[6] != "owned"))
                throw new BridgeException("Recovery requires the reviewed owned lease.");
            if (fields != null)
            {
                int pid; long ticks;
                if (fields.Length != 7 || fields[2] != LifecycleIdentity.SessionId.ToString() || fields[3] != LifecycleIdentity.UserSid ||
                    (fields[6] != "closed" && fields[4] != LifecycleIdentity.PipeName) || !OfflinePolicy.SamePath(fields[5], OfflinePolicy.SolutionPath) ||
                    !int.TryParse(fields[0], out pid) || !long.TryParse(fields[1], out ticks))
                    throw new BridgeException("Invalid XAE ownership lease: " + lease);
                bool alive = false;
                try { using (var p = Process.GetProcessById(pid)) alive = !p.HasExited && p.StartTime.ToUniversalTime().Ticks == ticks; }
                catch (ArgumentException) { }
                if (alive && !String.IsNullOrEmpty(approval))
                    throw new BridgeException("Recovery cannot replace or attach to a live process.");
                if (alive)
                {
                    RotEntry recovered = null;
                    foreach (var entry in ListRunningDte(progId))
                    {
                        uint entryPid;
                        GetWindowThreadProcessId(new IntPtr((long)entry.Dte.MainWindow.HWnd), out entryPid);
                        if (entryPid == pid && fields[6] == "owned" && OfflinePolicy.SamePath(entry.Solution, OfflinePolicy.SolutionPath))
                        { recovered = entry; }
                        else SafeRelease((object)entry.Dte);
                    }
                    if (recovered != null) { _owned = true; return recovered.Dte; }
                    throw new BridgeException("Owned XAE PID " + pid + " is still alive but cannot be reattached. Close that instance manually before restarting; no duplicate was created.");
                }
                if (fields[6] != "closed")
                {
                    recoveryDigest = approval;
                    VerifyLostReadOnly(lease, fields, pid, ticks, recoveryDigest);
                }
            }
            if (OfflinePolicy.SamePath(OfflinePolicy.SolutionPath, OfflinePolicy.WriteSolutionPath)) SaveAudit.AssertCanCloseOrCreate();
            // A hand-opened or legacy read-only instance may not hold our mutex/lease.
            bool alreadyOpen = false;
            foreach (var entry in ListRunningDte(progId))
            {
                if (OfflinePolicy.SamePath(entry.Solution, OfflinePolicy.SolutionPath)) alreadyOpen = true;
                SafeRelease((object)entry.Dte);
            }
            if (alreadyOpen) throw new BridgeException("The solution is already open in another XAE. Normal owned shutdown or user closure is required; no duplicate created.");
            if (recoveryDigest != null)
            {
                // Still holding the per-solution mutex. Preserve the exact evidence
                // before issuing a new lease, even if subsequent activation fails.
                string archive = lease + ".lost-" + recoveryDigest;
                File.Copy(lease, archive, false);
                if (ProjectSaveAudit.Hash(File.ReadAllBytes(archive)) != recoveryDigest ||
                    ProjectSaveAudit.Hash(File.ReadAllBytes(lease)) != recoveryDigest)
                    throw new BridgeException("Lease changed during read-only recovery.");
            }
            // If COM creation crashes before the PID is known, an invalid/pending
            // lease forces operator review instead of starting a duplicate XAE.
            File.WriteAllLines(lease, new[] { "pending", Process.GetCurrentProcess().Id.ToString() });
            dynamic created = CreateDte(progId, visible);
            _dte = created;
            _owned = true;
            RecordProcess();
            File.WriteAllLines(lease, LeaseFields("owned"));
            _initializationStage = "TcRemoteManager lookup";
            Log.Write("Created owned XAE PID " + _xaePid + "; selecting engineering version " + OfflinePolicy.XaeVersion);
            dynamic remote = created.GetObject("TcRemoteManager");
            _initializationStage = "TcRemoteManager.Version";
            remote.Version = OfflinePolicy.XaeVersion;
            return created;
        }

        private string[] LeaseFields(string state)
        {
            return new[] { _xaePid.ToString(), _xaeStartTicks.ToString(), LifecycleIdentity.SessionId.ToString(), LifecycleIdentity.UserSid,
                LifecycleIdentity.PipeName, Path.GetFullPath(OfflinePolicy.SolutionPath), state };
        }

        private dynamic CreateDte(string progId, bool visible)
        {
            Type t = Type.GetTypeFromProgID(progId);
            if (t == null) throw new BridgeException("ProgID not registered: " + progId);
            dynamic dte = Activator.CreateInstance(t);
            try { dte.SuppressUI = true; } catch { }
            try { dte.MainWindow.Visible = visible; } catch { }
            return dte;
        }

        // Get-PreferredDteFromRot (L387-419) + DteRotProbe (L286-371): enumerate
        // the Running Object Table for monikers matching the progId, prefer one
        // with an open solution (or TE1000_MCP_SOLUTION_PATH).
        private dynamic GetPreferredDteFromRot(string progId)
        {
            var entries = ListRunningDte(progId);
            if (entries.Count == 0) return null;

            RotEntry chosen = null;
            string preferred = Environment.GetEnvironmentVariable("TE1000_MCP_SOLUTION_PATH");
            if (!string.IsNullOrWhiteSpace(preferred))
            {
                foreach (var e in entries)
                    if (!string.IsNullOrWhiteSpace(e.Solution) && string.Equals(e.Solution, preferred, StringComparison.OrdinalIgnoreCase))
                    { chosen = e; break; }
            }
            if (chosen == null && string.IsNullOrWhiteSpace(preferred))
            {
                foreach (var e in entries)
                    if (!string.IsNullOrWhiteSpace(e.Solution)) { chosen = e; break; }
            }
            if (chosen == null && string.IsNullOrWhiteSpace(preferred)) chosen = entries[0];

            // Release the DTE RCWs of every ROT entry we did NOT return; only the
            // chosen one survives (the caller takes ownership of it).
            foreach (var e in entries)
                if (!ReferenceEquals(e, chosen)) SafeRelease((object)e.Dte);

            return chosen == null ? null : chosen.Dte;
        }

        private sealed class RotEntry { public string DisplayName; public string Solution; public dynamic Dte; }

        [DllImport("ole32.dll")] private static extern int GetRunningObjectTable(int reserved, out IRunningObjectTable prot);
        [DllImport("ole32.dll")] private static extern int CreateBindCtx(int reserved, out IBindCtx ppbc);

        private List<RotEntry> ListRunningDte(string progId)
        {
            var result = new List<RotEntry>();
            IRunningObjectTable rot = null;
            IBindCtx bindCtx = null;
            IEnumMoniker enumerator = null;
            try
            {
                if (GetRunningObjectTable(0, out rot) != 0 || rot == null) return result;
                if (CreateBindCtx(0, out bindCtx) != 0 || bindCtx == null) return result;
                rot.EnumRunning(out enumerator);
                if (enumerator == null) return result;
                var monikers = new IMoniker[1];
                while (enumerator.Next(1, monikers, IntPtr.Zero) == 0)
                {
                    object raw = null;
                    try
                    {
                        string name;
                        monikers[0].GetDisplayName(bindCtx, null, out name);
                        if (string.IsNullOrWhiteSpace(name) || name.IndexOf(progId, StringComparison.OrdinalIgnoreCase) < 0) continue;
                        rot.GetObject(monikers[0], out raw);
                        if (raw == null) continue;
                        dynamic candidate = raw;
                        string solution = (string)candidate.Solution.FullName;
                        result.Add(new RotEntry { DisplayName = name, Solution = solution, Dte = candidate });
                        raw = null; // Result takes ownership of this reference.
                    }
                    catch (Exception ex) { Log.Error("ROT candidate", ex); }
                    finally { SafeRelease(raw); SafeRelease(monikers[0]); monikers[0] = null; }
                }
                return result;
            }
            finally { SafeRelease(enumerator); SafeRelease(bindCtx); SafeRelease(rot); }
        }
        // Get-SysManager (L623-676): prefer the loaded .tsproj project Object
        // (stays bound to the live config), else DTE.GetObject('TcSysManager').
        // Cached; retries transient RPC busy.
        public dynamic GetSysManager()
        {
            if (_sysManager != null)
            {
                if (IsSysManagerAlive(_sysManager)) return _sysManager;
                _sysManager = null;
            }
            if (_dte == null) throw new BridgeException("DTE not acquired");

            for (int attempt = 1; attempt <= 40; attempt++)
            {
                try
                {
                    dynamic solution = _dte.Solution;
                    if (solution != null && solution.Projects != null)
                    {
                        int count = (int)solution.Projects.Count;
                        for (int i = 1; i <= count; i++)
                        {
                            dynamic project = solution.Projects.Item(i);
                            if (project == null) continue;
                            string fullName = null;
                            try { fullName = (string)project.FullName; } catch { }
                            if ((string)project.Name != OfflinePolicy.ProjectName ||
                                !OfflinePolicy.SamePath(fullName, Path.Combine(Path.GetDirectoryName(OfflinePolicy.SolutionPath), OfflinePolicy.ProjectName + ".tsproj")))
                                continue;
                            dynamic projectObject = null;
                            try { projectObject = project.Object; } catch { }
                            if (projectObject == null) continue;
                            // Probe GetTargetNetId() — proves it's the live config surface.
                            try
                            {
                                var probe = projectObject.GetTargetNetId();
                                if (probe != null) { _managerProject = project; _sysManager = projectObject; return _sysManager; }
                            }
                            catch { }
                        }
                    }
                    throw new BridgeException("Configured System Manager project is not loaded yet.");
                }
                catch (BridgeException) { if (attempt >= 40) throw; System.Threading.Thread.Sleep(500); }
                catch (Exception ex)
                {
                    if (ComHelpers.IsRetryableComError(ex) && attempt < 40)
                    {
                        System.Threading.Thread.Sleep(500);
                        continue;
                    }
                    throw;
                }
            }
            throw new BridgeException("TcSysManager not available");
        }

        private static bool IsSysManagerAlive(dynamic sm)
        {
            try { var _ = sm.GetTargetNetId(); return true; }
            catch
            {
                // Some sysmanagers are the GetObject wrapper without GetTargetNetId;
                // fall back to a cheap call that always exists.
                try { var __ = sm.LookupTreeItem("TIID"); return true; } catch { return false; }
            }
        }

        public void Dispose()
        {
            try { Te1000MessageFilter.Revoke(); } catch { }
            // Release the cached proxies before dropping references so the COM RCWs
            // are torn down rather than leaked until GC.
            object sm = (object)_sysManager;
            object dte = (object)_dte;
            _managerProject = null; _sessionRef = null; _observedIdentity = null;
            if (_saveAudit != null) _saveAudit.InvalidatePreview();
            _sysManager = null; _dte = null;
            SafeRelease(sm);
            // Only release the DTE if WE own it (created via 'create'); an 'active'
            // DTE is the live IDE shared across the ROT, and over-releasing its RCW
            // can disturb the running IDE. We acquired our own RCW ref though, so a
            // single balanced release is correct either way — release it.
            SafeRelease(dte);
            if (_ownerMutex != null) { try { _ownerMutex.ReleaseMutex(); } catch { } _ownerMutex.Dispose(); _ownerMutex = null; }
        }
    }
}
