using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace Te1000Daemon
{
    // STA-owned, fail-closed save journal. It never restores or rewrites engineering XML.
    internal sealed class ProjectSaveAudit
    {
        private readonly string _root;
        private readonly string _journal;
        private readonly string _baseline;
        internal bool Recovered { get; private set; }
        private Dictionary<string, byte[]> _before;
        private Dictionary<string, byte[]> _last;
        private Dictionary<string, byte[]> _checkpoint;
        private readonly HashSet<string> _expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _created = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _newIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HashSet<string>> _methods = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _newMethods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _memberTypes = new Dictionary<string, int>();
        private string _blocked;
        private Json.JObj _report;

        internal Func<bool> Indeterminate { get; set; }
        private string _infoTicket;
        private Json.JObj _infoTarget;
        internal bool EditingInfo { get { return _infoTarget != null; } }
        private string _creationTicket;
        internal bool CreatingLibrary { get; private set; }
        internal const string EmptyTemplate = "Empty PLC Template";
        private const string SolutionFile = "NexPlcLibraries.sln";
        private const string ManagerFile = "NexPlcLibraries.tsproj";
        private string LibraryFile { get { return Path.Combine(_scope.Id, _scope.Id + ".plcproj"); } }

        internal Json.JArr LibraryFiles()
        {
            if (_scope.GeneratedMetadata) return new Json.JArr(new object[] { ManagerFile, LibraryFile, SolutionFile });
            return new Json.JArr(new object[] { ManagerFile, LibraryFile });
        }

        private static readonly string[] Order = {
            "NexPlcLibraries", "NexPlc_Core", "NexPlc_Components", "NexPlc_Process", "NexPlc_Simulation"
        };

        private string CreationDigest(List<string> names, Dictionary<string, byte[]> snapshot)
        {
            int index = Array.IndexOf(Order, _scope.Id);
            var expected = new HashSet<string>(Order.Take(index), StringComparer.Ordinal);
            if (index < 1 || names.Count != index || !expected.SetEquals(names) ||
                Directory.EnumerateFileSystemEntries(_root).Any(p =>
                    String.Equals(Path.GetFileName(p), _scope.Id, StringComparison.OrdinalIgnoreCase)))
                throw new BridgeException("Expected absent library directory and exact predecessor roots.");
            var manager = Xml(snapshot[ManagerFile]).Root.Elements("Project").Single();
            var entries = manager.Elements("Plc").Single().Elements("Project").ToList();
            if (entries.Count != index || !expected.SetEquals(entries.Select(e => (string)e.Attribute("Name"))))
                throw new BridgeException("Disk and XAE PLC roots differ.");
            var ids = new HashSet<Guid> { Guid.Parse((string)manager.Attribute("ProjectGUID")) };
            foreach (var entry in entries)
            {
                string name = (string)entry.Attribute("Name");
                string path = Path.Combine(name, name + ".plcproj");
                Guid id = Guid.Parse((string)entry.Attribute("GUID"));
                if (id == Guid.Empty || !ids.Add(id) || (string)entry.Attribute("PrjFilePath") != path ||
                    Guid.Parse(ProjectField(Xml(snapshot[path]), "ProjectGuid")) != id)
                    throw new BridgeException("Existing PLC identity mismatch.");
            }
            return Hash(Encoding.UTF8.GetBytes(_session + "|" + _scope.Id + "|" + Json.Write(Hashes(snapshot))));
        }

        private static string ProjectField(XDocument project, string key)
        {
            return project.Root.Elements().Where(e => e.Name.LocalName == "PropertyGroup")
                .Elements().Single(e => e.Name.LocalName == key).Value;
        }

        internal Json.JObj PreviewLibrary(List<string> names)
        {
            AssertCanCloseOrCreate();
            var snapshot = Snapshot();
            _creationTicket = CreationDigest(names, snapshot);
            var preview = new Json.JObj().Set("previewHash", _creationTicket).Set("template", EmptyTemplate)
                .Set("existingRoots", new Json.JArr(names.Cast<object>())).Set("expectedFiles", LibraryFiles())
                .Set("tree", _scope.Tree);
            WarnCreation(preview, snapshot);
            return preview;
        }

        private void WarnCreation(Json.JObj preview, Dictionary<string, byte[]> snapshot)
        {
            preview["warning"] = _scope.GeneratedMetadata
                ? "Only exact new GUID configuration copies and the reviewed Core baseline transition are permitted."
                : "SaveAll may add solution configurations outside the creation scope. Review the solution baseline first.";
            var projects = Xml(snapshot[ManagerFile]).Root.Element("Project").Element("Plc").Elements("Project");
            if (projects.Where(p => (string)p.Attribute("Name") == "NexPlcLibraries")
                .Elements("Instance").Any(i => String.IsNullOrWhiteSpace((string)i.Attribute("TmcHash"))))
                preview["initialBuildWarning"] = "Original PLC instance has no TmcHash. SaveAll may rewrite protected task contexts. Review the original baseline before creating a library.";
        }

        internal void BeginLibrary(List<string> names, string hash)
        {
            string ticket = _creationTicket;
            _creationTicket = null;
            AssertCanCloseOrCreate();
            if (ticket == null || hash != ticket || hash != CreationDigest(names, Snapshot()))
                throw new BridgeException("Missing or stale library preview.");
            Begin();
            try
            {
                if (hash != CreationDigest(names, _before)) throw new BridgeException("Creation baseline changed.");
                CreatingLibrary = true;
                _report.Set("expectedFiles", LibraryFiles()).Set("template", EmptyTemplate)
                    .Set("operation", "CreateChild").Set("previewHash", hash);
                Persist();
            }
            catch { Block("Library preflight changed. Inspect journal."); throw; }
        }

        // Validate registration independently of optional generated metadata.
        private void CheckLibrary(Dictionary<string, byte[]> after, bool final)
        {
            Guid id = Guid.Empty;
            if (after.ContainsKey(LibraryFile))
            {
                var plc = Xml(after[LibraryFile]);
                id = Guid.Parse(ProjectField(plc, "ProjectGuid"));
                if (id == Guid.Empty || plc.Root.Name.LocalName != "Project" ||
                    ProjectField(plc, "Name") != _scope.Id ||
                    plc.Descendants().Any(e => new[] { "Compile", "ProjectReference", "Reference", "Import", "Target" }
                        .Contains(e.Name.LocalName, StringComparer.OrdinalIgnoreCase)))
                    throw new BridgeException("Unexpected empty PLC project contents.");
                var references = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var reference in plc.Descendants().Where(e => e.Name.LocalName == "PlaceholderReference"))
                    if (!references.Add((string)reference.Attribute("Include")) ||
                        !new[] { "Tc2_Standard", "Tc2_System", "Tc3_Module" }.Contains((string)reference.Attribute("Include")))
                        throw new BridgeException("Unexpected template reference.");
                foreach (var file in _before.Where(e => e.Key.EndsWith(".plcproj", StringComparison.OrdinalIgnoreCase)))
                    if (Guid.Parse(ProjectField(Xml(file.Value), "ProjectGuid")) == id)
                        throw new BridgeException("Reused PLC identity.");
                if (_report.Has("projectGuid") && _report.Str("projectGuid") != id.ToString())
                    throw new BridgeException("PLC identity changed during save.");
                _report["projectGuid"] = id.ToString();
            }
            else if (final || _report.Has("projectGuid")) throw new BridgeException("Missing new PLC file.");
            if (_scope.GeneratedMetadata)
            {
                string delta = SolutionDelta(_before[SolutionFile], after[SolutionFile], id);
                _report["solutionDelta"] = delta;
                if (delta != "unchanged" && delta != "new_root_configuration_copy")
                    throw new BridgeException("Unexpected solution changes.");
            }
            if (!final && EqualManager(after)) return;
            var manager = Xml(after[ManagerFile]);
            var entries = manager.Root.Elements("Project").Single().Elements("Plc").Single().Elements("Project").ToList();
            var added = entries.Single(e => (string)e.Attribute("Name") == _scope.Id);
            if (id == Guid.Empty || Guid.Parse((string)manager.Root.Element("Project").Attribute("ProjectGUID")) == id ||
                Guid.Parse((string)added.Attribute("GUID")) != id ||
                (string)added.Attribute("PrjFilePath") != LibraryFile ||
                added.Descendants().Any(e => e.Name.LocalName == "TaskPouOid" || e.Name.LocalName == "Mapping"))
                throw new BridgeException("Invalid new PLC registration.");
            added.Remove();
            var baseline = Xml(_before[ManagerFile]);
            const string solution = "NexPlcLibraries.sln";
            if (_before.ContainsKey(solution) && after.ContainsKey(solution))
                _report["solutionDelta"] = SolutionDelta(_before[solution], after[solution], id);
            _report["managerDelta"] = ManagerDelta(baseline, manager);
            if (_scope.GeneratedMetadata && _scope.Id == "NexPlc_Core" && ApprovedCoreTransition(_before, manager))
                _report["managerDelta"] = "approved_core_task_baseline";
            else if (!XNode.DeepEquals(manager, baseline))
                throw new BridgeException("Protected System Manager change: " + _report.Str("managerDelta"));
        }

        // Exact reviewed first-save transition for NexPlcLibraries 3a54a96, Build 4026.20.
        // The candidate excludes only the verified new PLC registration. Never wildcard task fields.
        internal static bool ApprovedCoreTransition(Dictionary<string, byte[]> before, XDocument candidate)
        {
            return Hash(before[ManagerFile]) == "ee643855ce06efeb967edf67995e39bdacc912cfcd449868039303456b15bfc8" &&
                Hash(before[SolutionFile]) == "0509a3ed2821e4da1e82918ee7676efa9344f3ff7baea6f5ab291e83da2bb44a" &&
                Hash(before[@"NexPlcLibraries\PlcTask.TcTTO"]) == "1c5c6a35a76563d61f2839d44a16444108bd28ca61c851b50649ea7185638638" &&
                Hash(before[@"NexPlcLibraries\NexPlcLibraries.plcproj"]) == "146c21e2200e71333eadaf44d3be29a69cee94a19f3a074025dce41370764c00" &&
                Hash(before[@"NexPlcLibraries\POUs\MAIN.TcPOU"]) == "3d530f95fde656889d6e207303f37f82be51e1d1d21001a650bb028072bc3172" &&
                Hash(Encoding.UTF8.GetBytes(candidate.ToString(SaveOptions.DisableFormatting))) ==
                    "2af1eb4843a13272f80e84a8f440ba8d6dfeb7090986e23389c2807c3dbbf67f";
        }

        internal static string SolutionDelta(byte[] before, byte[] after, Guid id)
        {
            if (before.SequenceEqual(after)) return "unchanged";
            var utf8 = new UTF8Encoding(false, true);
            string original = utf8.GetString(before);
            string target = id.ToString("B").ToUpperInvariant();
            const string header = "\tGlobalSection(ProjectConfigurationPlatforms) = postSolution";
            string newline = original.Contains("\r\n") ? "\r\n" : "\n";
            var lines = original.Split(new[] { newline }, StringSplitOptions.None).ToList();
            int start = lines.IndexOf(header);
            int end = start < 0 ? -1 : lines.IndexOf("\tEndGlobalSection", start + 1);
            if (end < 0 || lines.LastIndexOf(header) != start || id == Guid.Empty ||
                original.IndexOf(target, StringComparison.OrdinalIgnoreCase) >= 0) return "other";
            const string prefix = "\t\t{81F5B621-B136-4E8B-92B1-FE268ED7C8BC}.";
            var rows = lines.GetRange(start + 1, end - start - 1)
                .Where(x => x.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            if (rows.Length == 0 || rows.Distinct().Count() != rows.Length ||
                rows.Any(x => !x.Contains(".ActiveCfg = ") && !x.Contains(".Build.0 = "))) return "other";
            lines.InsertRange(end, rows.Select(x => "\t\t" + target + "." + x.Substring(prefix.Length)));
            return utf8.GetBytes(String.Join(newline, lines)).SequenceEqual(after)
                ? "new_root_configuration_copy" : "other";
        }

        internal static string ManagerDelta(XDocument baseline, XDocument candidate)
        {
            if (XNode.DeepEquals(baseline, candidate)) return "unchanged";
            var copy = new XDocument(candidate);
            Func<XDocument, XElement[]> instances = doc => doc.Root.Elements("Project").Elements("Plc")
                .Elements("Project").Where(p => (string)p.Attribute("Name") == Order[0]).Elements("Instance").ToArray();
            var oldItems = instances(baseline);
            var newItems = instances(copy);
            if (oldItems.Length != 1 || newItems.Length != 1) return "other";
            var prior = oldItems[0];
            var current = newItems[0];
            foreach (string key in new[] { "TmcHash", "TmcPath" })
                current.SetAttributeValue(key, (string)prior.Attribute(key));
            if (XNode.DeepEquals(baseline, copy)) return "tmc_attributes_only";
            foreach (string key in new[] { "Contexts", "TaskPouOids" })
            {
                if (current.Elements(key).Count() > 1 || prior.Elements(key).Count() > 1) return "other";
                current.Elements(key).Remove();
                current.Add(prior.Elements(key).Select(e => new XElement(e)));
            }
            return XNode.DeepEquals(baseline, copy) ? "task_binding_or_context" : "other";
        }

        private bool EqualManager(Dictionary<string, byte[]> after)
        {
            return Hash(after[ManagerFile]) == Hash(_before[ManagerFile]);
        }

        private string _session;
        private EngineeringRoot _scope;
        private Dictionary<string, byte[]> _preview;
        private string _previewHead, _previewPolicy;
        private string PlcDirectory { get { return _scope == null ? OfflinePolicy.PlcDirectory : _scope.Id; } }
        private string PlcTree { get { return _scope == null ? OfflinePolicy.PlcRoot : _scope.Tree; } }

        internal void InvalidatePreview() { _preview = null; }

        internal void Bind(EngineeringRoot root, string action, string session)
        {
            if (_session != session)
            {
                _preview = null;
                if (_before != null) throw new BridgeException("Pending batch belongs to another session.");
                _creationTicket = null;
                _session = session;
            }
            if (_before != null && root != _scope)
                throw new BridgeException("Another root owns the pending batch.");
            if (action == "project_save_audit" && _report != null && _report.Str("rootId") != root.Id)
                throw new BridgeException("Audit belongs to another root.");
            if (root != _scope || action != "project_library_info") _infoTicket = null;
            if (root != _scope || action != "project_create_library") _creationTicket = null;
            if (root != _scope || action != "project_save") _preview = null;
            _scope = root;
        }

        public ProjectSaveAudit(string solution)
        {
            _root = Path.GetDirectoryName(Path.GetFullPath(solution));
            string dir = LifecycleIdentity.AuditDirectory(_root);
            Directory.CreateDirectory(dir);
            _journal = Path.Combine(dir, "pending.json");
            _baseline = Path.Combine(dir, "baseline.json");
            if (Environment.GetEnvironmentVariable("TE1000_GIT_WORKFLOW") == "single-checkout")
            {
                string parent = Directory.GetParent(Directory.GetParent(dir).FullName).FullName;
                if (Directory.GetFiles(parent, "pending.json", SearchOption.AllDirectories).Length != 0)
                    _blocked = "An unfinished or unsafe save journal exists in this solution's session history; preserve and diagnose.";
            }
            if (File.Exists(_journal)) _blocked = "An unfinished or unsafe save journal exists: " + _journal + ". Inspect it; do not replay writes.";
            else if (_blocked == null && (File.Exists(_baseline) || !String.IsNullOrEmpty(Environment.GetEnvironmentVariable("TE1000_RESUME_AUDIT"))))
            {
                try
                {
                    string sourceFile = _baseline, sourcePolicy = LifecycleIdentity.PolicyHash;
                    if (!File.Exists(_baseline))
                    {
                        string resume = Environment.GetEnvironmentVariable("TE1000_RESUME_AUDIT");
                        if (Environment.GetEnvironmentVariable("TE1000_GIT_WORKFLOW") != "single-checkout" ||
                            !OfflinePolicy.LibraryLayout || !EngineeringRoot.Valid || EngineeringRoot.All.Single().CreationOnly ||
                            !System.Text.RegularExpressions.Regex.IsMatch(resume, @"^[0-9a-f]{64}:[0-9a-f]{64}\z"))
                            throw new BridgeException("Invalid audit handoff.");
                        sourcePolicy = resume.Split(':')[0];
                        dir = Path.Combine(Directory.GetParent(dir).FullName, sourcePolicy);
                        sourceFile = Path.Combine(dir, "baseline.json");
                        if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0 ||
                            (File.GetAttributes(sourceFile) & FileAttributes.ReparsePoint) != 0 ||
                            Hash(File.ReadAllBytes(sourceFile)) != resume.Split(':')[1])
                            throw new BridgeException("Predecessor baseline mismatch.");
                    }
                    var baseline = Json.ParseObject(File.ReadAllText(sourceFile));
                    string archive = baseline.Str("archive");
                    if (Path.GetDirectoryName(Path.GetFullPath(archive)) != dir || Hash(File.ReadAllBytes(archive)) != baseline.Str("archiveHash"))
                        throw new BridgeException("Recovery archive identity/hash mismatch.");
                    var report = Json.ParseObject(File.ReadAllText(archive));
                    if (sourceFile != _baseline)
                    {
                        var target = EngineeringRoot.All.Single();
                        string branch = Environment.GetEnvironmentVariable("TE1000_GIT_BRANCH");
                        var session = report.Str("session").Split('|');
                        if (session.Length != 7 || session[3] != target.Manager || session[4] != branch ||
                            session[5] != baseline.Str("gitHead").Trim() || session[6] != sourcePolicy ||
                            report.Str("rootId") != target.Id || report.Str("project") != target.Project ||
                            report.Str("tree") != target.Tree || report.Str("policyHash") != sourcePolicy ||
                            report.Str("operation") != "File.SaveAll" || (File.GetAttributes(archive) & FileAttributes.ReparsePoint) != 0)
                            throw new BridgeException("Predecessor root or branch mismatch.");
                    }
                    var snapshot = Snapshot();
                    if (baseline.Str("policyHash") != sourcePolicy || baseline.Str("solution") != Path.GetFullPath(solution) ||
                        baseline.Str("gitHead") != Git("rev-parse", "HEAD") || baseline.Str("gitStatus") != Git("status", "--porcelain=v1", "--untracked-files=all") ||
                        baseline.Str("gitDiffHash") != Hash(Encoding.UTF8.GetBytes(Git("diff", "--no-ext-diff", "--no-textconv", "--binary", "HEAD", "--", "."))) ||
                        report.Str("solution") != Path.GetFullPath(solution) || report.Str("state") != "completed_and_audited" || !report.Bool("safe") || !report.Bool("saved") ||
                        Json.Write(Hashes(snapshot)) != Json.Write(report.Obj("afterHashes")))
                        throw new BridgeException("Saved recovery baseline does not match policy, Git or engineering files.");
                    _last = snapshot; _report = report; Recovered = true;
                }
                catch (Exception ex) { _blocked = "Recovery locked: " + ex.Message; }
            }
        }

        public static string Hash(byte[] bytes)
        {
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        private string Git(params string[] args)
        {
            // All arguments are fixed by this class; caller strings never enter a command line.
            var start = new ProcessStartInfo("git", string.Join(" ", args));
            start.WorkingDirectory = _root;
            start.UseShellExecute = false; start.CreateNoWindow = true;
            start.RedirectStandardOutput = true; start.RedirectStandardError = true;
            start.StandardOutputEncoding = Encoding.UTF8;
            using (var process = Process.Start(start))
            {
                var error = process.StandardError.ReadToEndAsync();
                var output = process.StandardOutput.ReadToEndAsync();
                if (!process.WaitForExit(15000)) throw new BridgeException("Git inspection timed out; no save permitted.");
                if (process.ExitCode != 0) throw new BridgeException("Git inspection failed: " + error.Result);
                return output.Result;
            }
        }

        private static bool EngineeringFile(string file)
        {
            string ext = Path.GetExtension(file).ToLowerInvariant();
            return ext.StartsWith(".tc") || new[] { ".sln", ".tsproj", ".plcproj", ".xti", ".tsm", ".xml" }.Contains(ext);
        }

        private Dictionary<string, byte[]> Snapshot()
        {
            var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            Scan(_root, files);
            foreach (string relative in Git("ls-files", "-z", "--cached", "--", ".").Split('\0'))
            {
                if (relative.Length == 0) continue;
                string file = Path.GetFullPath(Path.Combine(_root, relative));
                if (!file.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new BridgeException("Tracked path escapes solution directory.");
                if (File.Exists(file)) files[relative.Replace('/', Path.DirectorySeparatorChar)] = File.ReadAllBytes(file);
            }
            return files;
        }

        private void Scan(string dir, Dictionary<string, byte[]> files)
        {
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) throw new BridgeException("Linked engineering directory is not supported: " + dir);
            foreach (string file in Directory.GetFiles(dir))
            {
                if (!EngineeringFile(file)) continue;
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) throw new BridgeException("Linked engineering file is not supported: " + file);
                files.Add(file.Substring(_root.Length + 1), File.ReadAllBytes(file));
            }
            foreach (string sub in Directory.GetDirectories(dir))
                if (!new[] { ".git", ".vs", "_boot", "_compileinfo", "_libraries", "_generated", "bin", "obj" }.Contains(Path.GetFileName(sub).ToLowerInvariant())) Scan(sub, files);
        }

        private static bool Equal(Dictionary<string, byte[]> a, Dictionary<string, byte[]> b)
        {
            return a.Count == b.Count && a.All(x => b.ContainsKey(x.Key) && Hash(x.Value) == Hash(b[x.Key]));
        }

        public void AssertUnblocked()
        {
            if (Indeterminate != null && Indeterminate()) throw new BridgeException("Unknown worker outcome. Preserve journal.");
            if (_blocked != null) throw new BridgeException("Save safety lock: " + _blocked);
        }

        internal void AssertCanCloseOrCreate()
        {
            AssertUnchanged();
            if (_before != null) throw new BridgeException("Pending edit batch; save and audit before lifecycle operation.");
            if (_report != null && !_report.Bool("saved")) throw new BridgeException("Audited SaveAll is required after build before lifecycle operation.");
            if (_last == null && !string.IsNullOrWhiteSpace(Git("status", "--porcelain=v1", "--untracked-files=all")))
                throw new BridgeException("No recoverable audited baseline for dirty worktree; lifecycle operation refused.");
        }

        private void AssertUnchanged()
        {
            AssertUnblocked();
            var expected = _checkpoint ?? _last;
            if (expected != null && !Equal(expected, Snapshot()))
            {
                Block("Engineering files changed outside this edit batch; preserve user changes and inspect before proceeding.");
                throw new BridgeException(_blocked);
            }
        }

        private void Begin()
        {
            AssertUnchanged();
            if (_before != null) return;
            string status = Git("status", "--porcelain=v1", "--untracked-files=all");
            if (_last == null && !string.IsNullOrWhiteSpace(status))
                throw new BridgeException("First write requires a clean isolated Git worktree; existing user changes will not be overwritten. " + status);
            _before = Snapshot();
            _checkpoint = _before;
            _report = new Json.JObj().Set("state", "pending").Set("gitStatusBefore", status).Set("solution", OfflinePolicy.SolutionPath).Set("beforeHashes", Hashes(_before));
            if (_scope != null) _report.Set("rootId", _scope.Id).Set("policyHash", LifecycleIdentity.PolicyHash)
                .Set("session", _session).Set("project", _scope.Project).Set("tree", _scope.Tree)
                .Set("gitHead", Git("rev-parse", "HEAD"));
            Persist(); // Durable indeterminate-state marker BEFORE invoking a COM write.
        }

        private static Json.JObj Hashes(Dictionary<string, byte[]> files)
        {
            var hashes = new Json.JObj(); foreach (var file in files.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)) hashes[file.Key] = Hash(file.Value); return hashes;
        }

        public void BeforeObjectWrite(string path, bool create, int type = 604, string methodOwner = null)
        {
            if (EditingInfo) throw new BridgeException("Save ProjectInfo before editing members.");
            string prefix = PlcTree + "^";
            if (!path.StartsWith(prefix, StringComparison.Ordinal)) throw new BridgeException("Invalid audited object path.");
            string objectPath = path.Substring(prefix.Length);
            string method = null;
            if (type == 609 || methodOwner != null)
            {
                string owner = methodOwner ?? path.Substring(0, path.LastIndexOf('^'));
                if (!owner.StartsWith(prefix, StringComparison.Ordinal) || !path.StartsWith(owner + "^", StringComparison.Ordinal))
                    throw new BridgeException("Invalid audited Method owner.");
                method = path.Substring(owner.Length + 1);
                objectPath = owner.Substring(prefix.Length);
            }
            bool isInterface = type == 618 || type == 610 || type == 612 || type == 654 || type == 655;
            string extension = isInterface ? ".TcIO" : type == 615 ? ".TcGVL" :
                type == 605 || type == 606 || type == 623 ? ".TcDUT" : ".TcPOU";
            string relative = Path.Combine(PlcDirectory, objectPath.Replace('^', Path.DirectorySeparatorChar) + extension);
            if (type == 601)
            {
                Begin();
                _folders.Add(objectPath.Replace('^', '\\'));
                _report["expectedFolders"] = new Json.JArr(_folders.Cast<object>());
                Persist();
                return;
            }
            if (OfflinePolicy.LibraryLayout && method != null && _created.Contains(relative))
                throw new BridgeException("Save and audit a new owner before editing its members.");
            if (OfflinePolicy.LibraryLayout && method != null && method.Contains("^") &&
                _newMethods.Contains(relative + "^" + method.Split('^')[0]))
                throw new BridgeException("Save and audit a property before adding its accessors.");
            Begin();
            _expected.Add(relative);
            if (method != null)
            {
                HashSet<string> methods;
                if (!_methods.TryGetValue(relative, out methods)) _methods[relative] = methods = new HashSet<string>(StringComparer.Ordinal);
                methods.Add(method);
                _memberTypes[relative + "^" + method] = type;
                if (create) _newMethods.Add(relative + "^" + method);
            }
            else if (create) _created.Add(relative);
            _report["expectedObjects"] = new Json.JArr(_expected.Cast<object>());
            Persist();
        }

        public void AfterObjectWrite()
        {
            var after = Snapshot(); bool unsafeChange;
            AssertUnblocked();
            _report["changes"] = Compare(after, out unsafeChange);
            _report["afterHashes"] = Hashes(after);
            if (CreatingLibrary) CheckLibrary(after, false);
            if (unsafeChange)
            {
                Block("Unexpected engineering change during PLC object operation; inspect project_save_audit before any further writes.");
                throw new BridgeException(_blocked);
            }
            _checkpoint = after;
            Persist();
        }

        public void Block(string reason)
        {
            _blocked = reason;
            if (_report == null) _report = new Json.JObj();
            _report["state"] = "blocked"; _report["reason"] = reason;
            Persist();
        }

        private void Persist()
        {
            _report["journal"] = _journal;
            WriteDurable(_journal, _report);
        }

        private static void WriteDurable(string path, Json.JObj value, bool createNew = false)
        {
            // A pending journal is persisted before every engineering mutation.
            // Torn records cannot validate; pending dominates any older baseline.
            byte[] bytes = new UTF8Encoding(false).GetBytes(Json.Write(value));
            using (var stream = new FileStream(path, createNew ? FileMode.CreateNew : FileMode.Create, FileAccess.Write, FileShare.None))
            { stream.Write(bytes, 0, bytes.Length); stream.Flush(true); }
        }

        public Json.JObj Changes()
        {
            var result = new Json.JObj().Set("gitStatus", Git("status", "--porcelain=v1", "--untracked-files=all"))
                .Set("gitDiff", Git("diff", "--no-ext-diff", "--no-textconv", "--binary", "HEAD", "--", "."))
                .Set("hashes", Hashes(Snapshot())).Set("blocked", _blocked != null).Set("reason", _blocked);
            return result;
        }

        public Json.JObj Preview()
        {
            AssertUnchanged();
            var snapshot = _scope == null ? null : Snapshot();
            var preview = Changes().Set("expectedObjects", new Json.JArr(_expected.Cast<object>()))
                .Set("expectedFolders", new Json.JArr(_folders.Cast<object>()))
                .Set("hasEditBatch", _before != null).Set("warning", "File.SaveAll may change project metadata. Preview cannot predict COM save effects or guarantee transactional rollback.");
            if (CreatingLibrary)
            {
                preview["expectedFiles"] = LibraryFiles();
                WarnCreation(preview, snapshot);
            }
            else if (OfflinePolicy.LibraryLayout)
            {
                var xml = Xml(File.ReadAllBytes(Path.Combine(_root, PlcDirectory, PlcDirectory + ".plcproj")));
                if (!xml.Descendants().Any(e => e.Name.LocalName == "None" &&
                    (string)e.Attribute("Include") == PlcDirectory + ".tmc"))
                    preview["initialBuildWarning"] = "Missing TMC reference. First build can change PLC task and project metadata on SaveAll. Review the initial project baseline before building.";
            }
            if (_scope != null)
            {
                if (!Equal(snapshot, Snapshot())) throw new BridgeException("Preview drift.");
                _previewHead = Git("rev-parse", "HEAD");
                _previewPolicy = LifecycleIdentity.PolicyHash;
                _preview = snapshot;
                preview.Set("rootId", _scope.Id).Set("head", _previewHead.Trim());
            }
            return preview;
        }

        public Json.JObj Report()
        {
            if (_report != null)
            {
                var result = new Json.JObj(); foreach (var field in _report) result[field.Key] = field.Value;
                return result.Set("blocked", _blocked != null).Set("reason", _blocked).Set("recovered", Recovered);
            }
            if (File.Exists(_journal)) return new Json.JObj().Set("blocked", true).Set("journal", _journal).Set("reportText", File.ReadAllText(_journal));
            return new Json.JObj().Set("state", "no_save_in_this_session").Set("blocked", _blocked != null).Set("reason", _blocked);
        }

        private static XDocument Xml(byte[] bytes)
        {
            using (var stream = new MemoryStream(bytes))
            using (var reader = System.Xml.XmlReader.Create(stream, new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null, IgnoreWhitespace = true }))
                return XDocument.Load(reader);
        }

        private static void RemoveTmcHash(XDocument xml)
        {
            foreach (var attr in xml.Descendants().Attributes().Where(a => a.Name.LocalName == "TmcHash").ToList()) attr.Remove();
        }

        private static void Fields(XElement node, string path, Dictionary<string, string> fields)
        {
            foreach (var attr in node.Attributes()) fields[path + "/@" + attr.Name] = attr.Value;
            if (!node.HasElements) fields[path] = node.Value;
            int index = 0;
            foreach (var child in node.Elements()) Fields(child, path + "/" + child.Name + "[" + (++index) + "]", fields);
        }

        private static Json.JArr MetadataChanges(byte[] before, byte[] after)
        {
            var a = new Dictionary<string, string>(); var b = new Dictionary<string, string>();
            if (before != null) Fields(Xml(before).Root, "", a);
            if (after != null) Fields(Xml(after).Root, "", b);
            var changes = new Json.JArr();
            foreach (string key in a.Keys.Union(b.Keys).OrderBy(x => x))
            {
                string oldValue, newValue; a.TryGetValue(key, out oldValue); b.TryGetValue(key, out newValue);
                if (oldValue != newValue) changes.Add(new Json.JObj().Set("field", key).Set("before", oldValue).Set("after", newValue));
            }
            return changes;
        }

        private string Classify(string file, byte[] before, byte[] after)
        {
            if (after == null) return "unexpected_deletion";
            string ext = Path.GetExtension(file).ToLowerInvariant();
            if (ext == ".tsproj" && before != null)
            {
                var a = Xml(before); var b = Xml(after); RemoveTmcHash(a); RemoveTmcHash(b);
                return XNode.DeepEquals(a, b) ? "build_metadata_tmc_hash_or_formatting" : "critical_project_metadata";
            }
            if (ext == ".plcproj" && before != null)
            {
                var a = Xml(before); var b = Xml(after);
                if (EditingInfo)
                {
                    if (file != LibraryFile || !MatchInfoDelta(a, b, _infoTarget))
                        return "critical_library_information";
                }
                var touched = new HashSet<XElement>();
                foreach (string folder in _folders)
                {
                    var entries = b.Descendants().Where(e => e.Name.LocalName == "Folder" &&
                        (string)e.Attribute("Include") == folder).ToList();
                    if (entries.Count != 1 || entries[0].HasElements || entries[0].Attributes().Count() != 1)
                        return "unexpected_folder_metadata";
                    touched.Add(entries[0].Parent);
                    entries[0].Remove();
                }
                foreach (string created in _created)
                {
                    string include = created.Substring(PlcDirectory.Length + 1);
                    var matches = b.Descendants().Where(e => e.Name.LocalName == "Compile" && string.Equals((string)e.Attribute("Include"), include, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (matches.Count != 1) return "unexpected_project_references";
                    touched.Add(matches[0].Parent);
                    matches[0].Remove();
                }
                if (!XNode.DeepEquals(a, b) && _scope != null)
                    foreach (var group in touched)
                        if (group.Parent == b.Root && group.Name == b.Root.Name.Namespace + "ItemGroup" &&
                            !group.HasAttributes && !group.Nodes().Any()) group.Remove();
                return XNode.DeepEquals(a, b) ? "expected_project_references_or_formatting" : "critical_plc_project_metadata";
            }
            if ((ext == ".tcio" || ext == ".tcpou" || ext == ".tcdut" || ext == ".tcgvl") && _expected.Contains(file))
            {
                if (before == null)
                {
                    if (!_created.Contains(file)) return "unexpected_new_pou";
                    string element = ext == ".tcio" ? "Itf" : ext == ".tcgvl" ? "GVL" : ext == ".tcdut" ? "DUT" : "POU";
                    var pous = Xml(after).Descendants().Where(e => String.Equals(e.Name.LocalName, element, StringComparison.OrdinalIgnoreCase)).ToList();
                    Guid id;
                    if (pous.Count != 1 || (string)pous[0].Attribute("Name") != Path.GetFileNameWithoutExtension(file) || !Guid.TryParse((string)pous[0].Attribute("Id"), out id)) return "critical_new_pou_identity";
                    string previous;
                    if (_newIds.TryGetValue(file, out previous) && previous != id.ToString()) return "critical_new_pou_identity";
                    _newIds[file] = id.ToString();
                    return ext == ".tcgvl" ? "expected_new_gvl" : ext == ".tcdut" ? "expected_new_dut" : "expected_new_pou";
                }
                var a = Xml(before); var b = Xml(after);
                HashSet<string> methods;
                if (_methods.TryGetValue(file, out methods))
                {
                    foreach (string methodPath in methods)
                    {
                        string[] parts = methodPath.Split('^');
                        string name = parts[parts.Length - 1];
                        string folder = parts.Length == 1 ? "" : string.Join("\\", parts.Take(parts.Length - 1)) + "\\";
                        int memberType = _memberTypes[file + "^" + methodPath];
                        if (memberType == 613 || memberType == 614 || memberType == 654 || memberType == 655)
                        {
                            if (parts.Length != 2 || name != (memberType == 613 || memberType == 654 ? "Get" : "Set")) return "critical_accessor_path";
                            foreach (var doc in new[] { a, b })
                            {
                                var accessors = doc.Descendants().Where(e => e.Name.LocalName == "Property" &&
                                    (string)e.Attribute("Name") == parts[0] && String.IsNullOrEmpty((string)e.Attribute("FolderPath")))
                                    .Elements().Where(e => e.Name.LocalName == name).ToList();
                                string key = file + "^" + methodPath;
                                if (_newMethods.Contains(key))
                                {
                                    if (doc == a && accessors.Count == 0) continue;
                                    Guid accessorId; string previous;
                                    if (doc == a || accessors.Count != 1 || !Guid.TryParse((string)accessors[0].Attribute("Id"), out accessorId) ||
                                        (_newIds.TryGetValue(key, out previous) && previous != accessorId.ToString()))
                                        return "critical_accessor_identity";
                                    _newIds[key] = accessorId.ToString();
                                    accessors[0].Remove();
                                    continue;
                                }
                                if (accessors.Count != 1) return "critical_accessor_identity";
                                accessors[0].Elements().Where(e => e.Name.LocalName == "Implementation").Remove();
                            }
                            continue;
                        }
                        string member = memberType == 611 || memberType == 612 ? "Property" : "Method";
                        var oldMethods = a.Descendants().Where(e => e.Name.LocalName == member && (string)e.Attribute("Name") == name && ((string)e.Attribute("FolderPath") ?? "") == folder).ToList();
                        var newMethods = b.Descendants().Where(e => e.Name.LocalName == member && (string)e.Attribute("Name") == name && ((string)e.Attribute("FolderPath") ?? "") == folder).ToList();
                        if (newMethods.Count != 1) return "critical_method_identity";
                        if (_newMethods.Contains(file + "^" + name))
                        {
                            Guid id; string previous; string key = file + "^" + name;
                            if (oldMethods.Count != 0 || !Guid.TryParse((string)newMethods[0].Attribute("Id"), out id)) return "critical_method_identity";
                            if (_newIds.TryGetValue(key, out previous) && previous != id.ToString()) return "critical_method_identity";
                            _newIds[key] = id.ToString(); newMethods[0].Remove();
                        }
                        else
                        {
                            Guid oldId, newId;
                            if (oldMethods.Count != 1 || !Guid.TryParse((string)oldMethods[0].Attribute("Id"), out oldId) ||
                                !Guid.TryParse((string)newMethods[0].Attribute("Id"), out newId) || oldId != newId) return "critical_method_identity";
                            foreach (var node in oldMethods[0].Elements().Where(e => e.Name.LocalName == "Declaration" || e.Name.LocalName == "Implementation").ToList()) node.Remove();
                            foreach (var node in newMethods[0].Elements().Where(e => e.Name.LocalName == "Declaration" || e.Name.LocalName == "Implementation").ToList()) node.Remove();
                        }
                    }
                    return XNode.DeepEquals(a, b) ? "expected_method_code_or_creation" : "critical_pou_identity_or_structure";
                }
                // Names, IDs, child objects and all other metadata must remain identical.
                foreach (var node in a.Descendants().Where(e => e.Name.LocalName == "Itf" || e.Name.LocalName == "POU" || e.Name.LocalName == "DUT" || e.Name.LocalName == "GVL").Elements().Where(e => e.Name.LocalName == "Declaration" || e.Name.LocalName == "Implementation").ToList()) node.Remove();
                foreach (var node in b.Descendants().Where(e => e.Name.LocalName == "Itf" || e.Name.LocalName == "POU" || e.Name.LocalName == "DUT" || e.Name.LocalName == "GVL").Elements().Where(e => e.Name.LocalName == "Declaration" || e.Name.LocalName == "Implementation").ToList()) node.Remove();
                return XNode.DeepEquals(a, b) ? "expected_pou_code" : "critical_pou_identity_or_structure";
            }
            return "unexpected_engineering_file";
        }

        private Json.JArr Compare(Dictionary<string, byte[]> after, out bool unsafeChange)
        {
            var changes = new Json.JArr(); unsafeChange = false;
            foreach (string file in _before.Keys.Union(after.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(x => x))
            {
                byte[] oldBytes, newBytes; _before.TryGetValue(file, out oldBytes); after.TryGetValue(file, out newBytes);
                if (oldBytes != null && newBytes != null && Hash(oldBytes) == Hash(newBytes)) continue;
                string category = CreatingLibrary
                    ? (file == ManagerFile || file == LibraryFile || (_scope.GeneratedMetadata && file == SolutionFile) ? "expected_creation_candidate" : "unexpected_creation_change")
                    : _scope != null && !file.StartsWith(PlcDirectory + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                    ? "unexpected_cross_root_change" : Classify(file, oldBytes, newBytes);
                if (!category.StartsWith("expected_", StringComparison.Ordinal) && !category.StartsWith("build_metadata_", StringComparison.Ordinal)) unsafeChange = true;
                var change = new Json.JObj().Set("file", file).Set("category", category)
                    .Set("beforeHash", oldBytes == null ? null : Hash(oldBytes)).Set("afterHash", newBytes == null ? null : Hash(newBytes))
                    .Set("beforeText", oldBytes == null ? null : Encoding.UTF8.GetString(oldBytes))
                    .Set("afterText", newBytes == null ? null : Encoding.UTF8.GetString(newBytes));
                if (Path.GetExtension(file).Equals(".tsproj", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(file).Equals(".plcproj", StringComparison.OrdinalIgnoreCase))
                    change["metadataChanges"] = MetadataChanges(oldBytes, newBytes);
                changes.Add(change);
            }
            return changes;
        }

        public Json.JObj Save(Action save)
        {
            if (_scope != null)
            {
                if (_scope.CreationOnly && !CreatingLibrary) throw new BridgeException("No pending creation.");
                var snapshot = _preview;
                _preview = null;
                if (snapshot == null || _previewHead != Git("rev-parse", "HEAD") ||
                    _previewPolicy != LifecycleIdentity.PolicyHash || !Equal(snapshot, Snapshot()))
                    throw new BridgeException("Matching save preview required.");
                Begin();
                if (!Equal(snapshot, _checkpoint)) throw new BridgeException("Save snapshot changed.");
            }
            return Execute(save, "File.SaveAll");
        }

        internal static Json.JObj TargetInfo(string id)
        {
            string ns, description;
            switch (id)
            {
                case "NexPlc_Core":
                    ns = "NexCore"; description = "Common types, interfaces, interlocks and diagnostic services for the autokraft NexPlc framework."; break;
                case "NexPlc_Components":
                    ns = "NexComp"; description = "Reusable sensors, actuators and industrial automation components for the autokraft NexPlc framework."; break;
                case "NexPlc_Process":
                    ns = "NexProc"; description = "Reusable process control functions and equipment control components for the autokraft NexPlc framework."; break;
                case "NexPlc_Simulation":
                    ns = "NexSim"; description = "Simulation models for testing and validating NexPlc automation components and process control applications."; break;
                default: throw new BridgeException("Not a library root.");
            }
            return new Json.JObj().Set("Company", "autokraft").Set("Title", id.Replace('_', ' '))
                .Set("Version", "0.1.0.0").Set("DefaultNamespace", ns).Set("Author", "autokraft").Set("Description", description);
        }

        // Only scalar leaves returned by the current XAE instance, never caller-supplied XML.
        internal static string InfoRequest(XDocument doc, Json.JObj target)
        {
            var info = doc.Elements("TreeItem").Elements("IECProjectDef").Elements("ProjectInfo").Single();
            var result = new XElement(info.Name);
            foreach (var pair in target)
            {
                var item = info.Elements(pair.Key).Single();
                if (item.HasAttributes || item.HasElements ||
                    (item.Value.Length != 0 && item.Value != (string)pair.Value))
                    throw new BridgeException("Conflicting or unsupported ProjectInfo field: " + pair.Key);
                result.Add(new XElement(item.Name, (string)pair.Value));
            }
            return new XElement(doc.Root.Name, new XElement(info.Parent.Name, result)).ToString(SaveOptions.DisableFormatting);
        }

        internal static bool MatchInfoDelta(XDocument before, XDocument after, Json.JObj target)
        {
            var first = before.Root.Elements().First(e => e.Name.LocalName == "PropertyGroup" && !e.HasAttributes);
            var second = after.Root.Elements(first.Name).First(e => !e.HasAttributes);
            foreach (var pair in target)
            {
                var key = first.Name.Namespace + (pair.Key == "Version" ? "ProjectVersion" : pair.Key);
                var left = first.Elements(key).ToArray();
                var right = second.Elements(key).ToArray();
                if (left.Length > 1 || right.Length != 1 || right[0].HasAttributes || right[0].HasElements ||
                    right[0].Value != (string)pair.Value || left.Any(e => e.HasAttributes || e.HasElements ||
                    (e.Value.Length != 0 && e.Value != (string)pair.Value))) return false;
                left.Remove();
                right.Remove();
            }
            return XNode.DeepEquals(before, after);
        }

        internal void AuthorizeInfo(string liveHash, Json.JObj target, bool preview)
        {
            AssertCanCloseOrCreate();
            string ticket = Hash(Encoding.UTF8.GetBytes(_session + "|" + _scope.Id + "|" + liveHash + "|" + Json.Write(Hashes(Snapshot()))));
            if (preview) { _infoTicket = ticket; return; }
            var expected = _infoTicket;
            _infoTicket = null;
            if (ticket != expected) throw new BridgeException("Fresh matching ProjectInfo preview required.");
            Begin();
            _infoTarget = target;
            _report.Set("operation", "ProjectInfo").Set("projectInfo", target).Set("projectInfoHash", liveHash);
            Persist();
        }

        internal static XDocument ParseSurface(string text)
        {
            using (var reader = System.Xml.XmlReader.Create(new StringReader(text),
                new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null }))
                return XDocument.Load(reader);
        }

        internal static Json.JObj ProjectInfo(XDocument doc)
        {
            var def = doc.Elements("TreeItem").Elements("IECProjectDef").Single();
            var info = def.Elements("ProjectInfo").Single();
            var fields = new Json.JObj();
            foreach (var item in info.Elements())
                if (!item.HasElements && item.Value.Length <= 1024) fields[item.Name.LocalName] = item.Value;
            var names = new Json.JArr();
            foreach (var item in def.Descendants("VSProperty"))
                names.Add((string)item.Attribute("Name") ?? (string)item.Element("Name") ?? "unknown");
            return new Json.JObj().Set("fields", fields).Set("vsProperties", names)
                .Set("hash", Hash(Encoding.UTF8.GetBytes(info.ToString(SaveOptions.DisableFormatting))));
        }

        internal static Json.JObj ReadLibraryFields(string path)
        {
            var bytes = File.ReadAllBytes(path);
            var project = Xml(bytes);
            var fields = new Json.JObj();
            foreach (string key in new[] { "Name", "ProjectGuid", "ProgramVersion", "Title", "Description",
                "Company", "Author", "ProjectVersion", "DefaultNamespace", "Namespace", "Placeholder",
                "LibraryCategory", "ForceQualifiedOnly", "GenerateLibraryInfo", "Released", "CompilerVersion" })
            {
                var values = project.Root.Elements().Where(e => e.Name.LocalName == "PropertyGroup" && !e.HasAttributes)
                    .Elements().Where(e => e.Name.LocalName == key && !e.HasAttributes && !e.HasElements).ToArray();
                fields[key] = values.Length == 1 ? values[0].Value : null;
            }
            return new Json.JObj().Set("sha256", Hash(bytes)).Set("fields", fields)
                .Set("compileCount", project.Descendants().Count(e => e.Name.LocalName == "Compile"));
        }

        internal Json.JObj LibraryMetadata()
        {
            var project = Xml(File.ReadAllBytes(Path.Combine(_root, PlcDirectory, PlcDirectory + ".plcproj")));
            var metadata = new Json.JObj();
            foreach (var node in project.Root.Elements().Where(n => n.Name.LocalName == "PropertyGroup").Elements())
                if (new[] { "Title", "Company", "ProjectVersion", "DefaultNamespace", "Namespace", "Author" }.Contains(node.Name.LocalName))
                    metadata[node.Name.LocalName] = node.Value;
            return metadata;
        }

        internal Json.JObj Export(Action export)
        {
            AssertCanCloseOrCreate();
            if (_scope != null && (_report == null || _report.Str("rootId") != _scope.Id ||
                !_report.Bool("safe") || !_report.Bool("saved") || _report.Str("policyHash") != LifecycleIdentity.PolicyHash ||
                _report.Str("gitHead") != Git("rev-parse", "HEAD")))
                throw new BridgeException("Matching audited root required for export.");
            if (_last == null) throw new BridgeException("Save and audit before exporting a library.");
            return Execute(export, "library_export");
        }

        public Json.JObj Build(Action build)
        {
            AssertUnblocked();
            if (_before != null) throw new BridgeException("Save and audit pending edits before offline build.");
            return Execute(build, "offline_build");
        }

        private Json.JObj Execute(Action operation, string operationName)
        {
            Begin();
            AssertUnchanged();
            // A failed operation must never inherit the pre-save observation.
            _report["afterHashes"] = null;
            _report["state"] = "executing"; _report["operation"] = operationName; Persist();
            try
            {
                operation(); // Fixed save/build callbacks only; never caller-provided commands.
                var after = Snapshot();
                _report["afterHashes"] = Hashes(after);
                bool unsafeChange;
                var changes = Compare(after, out unsafeChange);
                _report["changes"] = changes;
                if (CreatingLibrary) CheckLibrary(after, true);
                else if (OfflinePolicy.LibraryLayout && operationName == "File.SaveAll")
                {
                    string project = Path.Combine(PlcDirectory, PlcDirectory + ".plcproj");
                    byte[] xml;
                    if (EditingInfo && (!after.ContainsKey(project) || _before[project].SequenceEqual(after[project]))) unsafeChange = true;
                    if (!after.TryGetValue(project, out xml) || Classify(project, _before[project], xml) != "expected_project_references_or_formatting" ||
                        _expected.Any(file => !after.ContainsKey(file)) ||
                        _newMethods.Any(key => !_newIds.ContainsKey(key))) unsafeChange = true;
                }
                if (_scope != null && _newIds.Count != 0)
                {
                    var ids = new HashSet<string>(_newIds.Values, StringComparer.OrdinalIgnoreCase);
                    if (ids.Count != _newIds.Count || ids.Contains(Guid.Empty.ToString())) unsafeChange = true;
                    foreach (var entry in after)
                    {
                        if (!new[] { ".tcpou", ".tcdut", ".tcgvl", ".tcio" }.Contains(Path.GetExtension(entry.Key).ToLowerInvariant())) continue;
                        foreach (var attribute in Xml(entry.Value).Descendants().Attributes("Id"))
                        {
                            Guid id;
                            if (Guid.TryParse(attribute.Value, out id) && _newIds.ContainsValue(id.ToString()) && !ids.Remove(id.ToString()))
                                unsafeChange = true;
                        }
                    }
                    if (ids.Count != 0) unsafeChange = true;
                }
                AssertUnblocked();
                _report["gitDiffAfter"] = Git("diff", "--no-ext-diff", "--no-textconv", "--binary", "HEAD", "--", ".");
                _report["saved"] = operationName == "File.SaveAll"; _report["safe"] = !unsafeChange;
                _report["state"] = unsafeChange ? "blocked" : "completed_and_audited";
                Persist();
                string archive = Path.Combine(Path.GetDirectoryName(_journal), DateTime.UtcNow.ToString("yyyyMMddTHHmmssfff") + "-" + Guid.NewGuid().ToString("N") + ".json");
                WriteDurable(archive, _report, true); _report["archive"] = archive;
                if (unsafeChange)
                {
                    _blocked = "Unexpected engineering metadata changed during " + operationName + ". Do not commit, publish, reload or continue writes. Inspect project_save_audit: " + _journal;
                    throw new BridgeException(_blocked);
                }
                if (operationName == "File.SaveAll")
                    WriteDurable(_baseline, new Json.JObj().Set("solution", Path.GetFullPath(OfflinePolicy.SolutionPath))
                        .Set("policyHash", LifecycleIdentity.PolicyHash).Set("gitHead", Git("rev-parse", "HEAD"))
                        .Set("gitStatus", Git("status", "--porcelain=v1", "--untracked-files=all"))
                        .Set("gitDiffHash", Hash(Encoding.UTF8.GetBytes(Git("diff", "--no-ext-diff", "--no-textconv", "--binary", "HEAD", "--", "."))))
                        .Set("archive", archive).Set("archiveHash", Hash(File.ReadAllBytes(archive))));
                else if (File.Exists(_baseline))
                    File.Move(_baseline, _baseline + ".pre-build-" + Guid.NewGuid().ToString("N"));
                AssertUnblocked();
                File.Delete(_journal); // Only the successful audited protocol retires pending.
                _infoTarget = null;
                CreatingLibrary = false;
                _last = after; _before = null; _checkpoint = null; _expected.Clear(); _created.Clear(); _newIds.Clear(); _methods.Clear(); _newMethods.Clear(); _memberTypes.Clear(); _folders.Clear();
                return _report;
            }
            catch (Exception ex)
            {
                if (_blocked == null) Block("Save outcome requires inspection: " + ex.Message);
                throw;
            }
        }
    }
}
