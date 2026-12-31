using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace Te1000Daemon
{
    // Enforced in the daemon, including for clients bypassing the MCP front.
    internal static class OfflinePolicy
    {
        public static readonly string SolutionPath = Environment.GetEnvironmentVariable("TE1000_MCP_SOLUTION_PATH");
        public static readonly string WriteSolutionPath = Environment.GetEnvironmentVariable("TE1000_WRITE_SOLUTION_PATH");
        public static readonly string SessionMode = Environment.GetEnvironmentVariable("TE1000_SESSION_MODE") ?? "active";
        public static readonly string ProgId = Environment.GetEnvironmentVariable("TE1000_PROGID") ?? "TcXaeShell.DTE.17.0";
        public static readonly string XaeVersion = Environment.GetEnvironmentVariable("TE1000_XAE_VERSION") ?? "3.1.4026.20";
        public static readonly string ProjectName = Environment.GetEnvironmentVariable("TE1000_PROJECT_NAME") ?? "MySPT_Machine";
        public static readonly string PlcRoot = Environment.GetEnvironmentVariable("TE1000_PLC_ROOT") ?? "TIPC^MainPLC^MainPLC项目";
        public static bool LibraryLayout { get { return Path.GetFileName(SolutionPath) == "NexPlcLibraries.sln"; } }
        public static string PlcDirectory { get { return LibraryLayout ? "NexPlcLibraries" : "MainPLC"; } }
        public static string PouFolder { get { return LibraryLayout ? "POUs" : "03_POUs"; } }
        private static readonly string[] WriteRoots = (Environment.GetEnvironmentVariable("TE1000_WRITE_ROOTS") ?? "").Split(';');
        private static readonly string[] WriteTypes = (Environment.GetEnvironmentVariable("TE1000_PLC_WRITE_TYPES") ?? "604").Split(';');
        public static void AssertObjectType(int type)
        {
            // Each additional type still requires its own startup-pinned write permission.
            // 623 remains disabled after its single documented-array validation failed on 4026.20.
            bool libraryType = LibraryLayout && (type == 601 || type == 603 || type == 610 ||
                type == 611 || type == 612 || type == 613 || type == 614 || type == 618 || type == 654 || type == 655);
            if ((!libraryType && type != 604 && type != 609 && type != 606 && type != 605 && type != 615) || Array.IndexOf(WriteTypes, type.ToString()) < 0)
                throw new BridgeException("PLC object type is not enabled at daemon startup: " + type);
        }
        public static readonly HashSet<string> Actions = new HashSet<string>(StringComparer.Ordinal)
        {
            "xae_status", "xae_open_solution", "xae_save_all", "xae_get_error_list",
            "xae_solution_build", "twincat_lookup_tree_item", "twincat_list_children",
            "plc_pou_tree", "plc_pou_get_decl", "plc_pou_get_impl", "plc_pou_create",
            "plc_pou_set_decl", "plc_pou_set_impl",
            "project_library_info", "project_create_library", "project_changes", "project_save_preview", "project_save_audit", "project_save", "plc_library_list_references", "plc_project_save_as_library"
        };

        public static bool SamePath(string a, string b)
        {
            return !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) &&
                string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }

        private static bool Under(string path, string root)
        {
            return !string.IsNullOrEmpty(root) && (path == root || path.StartsWith(root + "^", StringComparison.Ordinal));
        }

        public static void AssertWritableSolution()
        {
            if (!SamePath(SolutionPath, WriteSolutionPath))
                throw new BridgeException("Read-only solution: saving, building and PLC writes are disabled. Configure TE1000_WRITE_SOLUTION_PATH at daemon startup.");
            GitCheckout.AssertWritableMode();
        }

        public static void AssertWritePath(string path)
        {
            if (LibraryLayout)
            {
                if (Array.IndexOf(WriteRoots, path) >= 0 &&
                    Regex.IsMatch(path, "^" + Regex.Escape(PlcRoot) + @"\^(POUs|DUTs|GVLs)(\^[A-Za-z_][A-Za-z_0-9]*)+\z")) return;
                throw new BridgeException("Library writes require an exact object path.");
            }
            bool code = Under(path, PlcRoot + "^03_POUs") || Under(path, PlcRoot + "^01_DUTs") || Under(path, PlcRoot + "^04_GVLs");
            if (code)
                foreach (string root in WriteRoots)
                    if (Under(path, root)) return;
            throw new BridgeException("PLC object is outside TE1000_WRITE_ROOTS: " + path);
        }

        public static void AssertMethodWritePath(string path, string owner)
        {
            AssertWritePath(path);
            if (path.Substring(0, path.LastIndexOf('^')) != owner && Array.IndexOf(WriteRoots, path) < 0)
                throw new BridgeException("Folder Methods require an exact startup-authorized object path.");
        }

        internal static EngineeringRoot Select(string action, Json.JObj p)
        {
            if (!EngineeringRoot.Enabled)
            {
                if (action == "project_create_library" || action == "project_library_info") throw new BridgeException("Library operation requires a manifest.");
                if (p.Has("rootId")) throw new BridgeException("Root selection unsupported by this profile.");
                return null;
            }
            if (!EngineeringRoot.Valid) throw new BridgeException("Invalid root manifest.");
            if (action == "xae_save_all" || (action == "xae_open_solution" && p.Bool("closeExisting")))
                throw new BridgeException("Use root-scoped preview and audited save.");
            if (action == "xae_status" || action == "xae_open_solution" || action == "xae_get_error_list") return null;
            if (action.StartsWith("project_", StringComparison.Ordinal))
            {
                var target = EngineeringRoot.Require(p["rootId"] as string, "read");
                if (action == "project_library_info") return EngineeringRoot.Require(target.Id, "write");
                if (target.CreationOnly) return target;
                if (action == "project_create_library") throw new BridgeException("Explicit create right required.");
            }
            string right = action == "xae_solution_build" ? "build" :
                action == "plc_project_save_as_library" ? "export" :
                action.StartsWith("project_", StringComparison.Ordinal) || action == "plc_pou_create" ||
                action == "plc_pou_set_decl" || action == "plc_pou_set_impl" ? "write" : "read";
            return EngineeringRoot.Require(p["rootId"] as string, right);
        }

        public static void Validate(string action, Json.JObj p)
        {
            if (!Actions.Contains(action)) throw new BridgeException("Disabled by offline policy: " + action);
            if (SessionMode != "active" && SessionMode != "createOnce") throw new BridgeException("TE1000_SESSION_MODE must be active or createOnce.");
            if (string.IsNullOrWhiteSpace(SolutionPath) || !Path.IsPathRooted(SolutionPath) || !File.Exists(SolutionPath))
                throw new BridgeException("TE1000_MCP_SOLUTION_PATH must name an existing absolute solution path.");
            GitCheckout.AssertPinned();
            if (p.Truthy("mode") && p.Str("mode") != SessionMode) throw new BridgeException("Session mode is fixed at daemon startup.");
            if (p.Truthy("progId") && p.Str("progId") != ProgId) throw new BridgeException("COM ProgID is fixed at daemon startup.");
            if (p.Truthy("expectedSolutionPath") && !SamePath(p.Str("expectedSolutionPath"), SolutionPath))
                throw new BridgeException("MCP front and daemon are pinned to different solutions; use separate pipe names.");
            var selected = Select(action, p);
            string tree = selected == null ? PlcRoot : selected.Tree;
            if (selected != null)
            {
                if (action.StartsWith("project_", StringComparison.Ordinal)) AssertWritableSolution();
                if (selected.CreationOnly && (!LibraryLayout || !GitCheckout.SingleCheckout ||
                    WriteRoots.Length != 1 || WriteRoots[0] != "TIPC^" + selected.Id))
                    throw new BridgeException("Exact startup project authorization required.");
                if (action == "project_library_info")
                {
                    if (!LibraryLayout || !GitCheckout.SingleCheckout || selected.Manager != "NexPlcLibraries" ||
                        Array.IndexOf(WriteRoots, tree + "^ProjectInfo") < 0 ||
                        !Regex.IsMatch(p["expectedHash"] as string ?? "", @"^[a-f0-9]{64}\z") ||
                        (p.Str("action") != "preview" && p.Str("action") != "apply"))
                        throw new BridgeException("Exact ProjectInfo target, expectedHash and operation required.");
                    if (p.Has("progId") && p["progId"] as string != ProgId)
                        throw new BridgeException("Invalid metadata ProgID.");
                    foreach (string key in p.Keys)
                        if (Array.IndexOf(new[] { "action", "expectedHash", "rootId", "expectedSolutionPath", "progId" }, key) < 0)
                            throw new BridgeException("Unexpected metadata parameter.");
                }
                if (action == "project_create_library")
                {
                    foreach (var field in p.Keys)
                        if (Array.IndexOf(new[] { "rootId", "action", "expectedHash", "previewHash", "expectedSolutionPath", "progId" }, field) < 0)
                            throw new BridgeException("Unexpected create argument.");
                    bool preview = p["action"] as string == "preview";
                    if (p.Has("progId") && p["progId"] as string != ProgId)
                        throw new BridgeException("Invalid creation ProgID.");
                    if (p["expectedHash"] as string != "absent" || (preview ? p.Has("previewHash") :
                        p["action"] as string != "create" || !Regex.IsMatch(p["previewHash"] as string ?? "", @"^[a-f0-9]{64}\z")))
                        throw new BridgeException("Expected absent root and matching create preview.");
                }
                if (p.Has("save") || p.Has("configuration") || p.Has("platform") || p.Has("referencesPath") || p.Has("treePath") || p.Has("file") || p.Has("install"))
                    throw new BridgeException("Root-scoped requests cannot override the target.");
                if ((action.StartsWith("twincat_", StringComparison.Ordinal) || action.StartsWith("plc_pou_get_", StringComparison.Ordinal)) &&
                    string.IsNullOrEmpty(p["path"] as string)) throw new BridgeException("Root-scoped path required.");
                if (action == "plc_pou_tree")
                {
                    if (p.Has("plcPath") && p["plcPath"] as string != "TIPC^" + selected.Id)
                        throw new BridgeException("Invalid PLC root path.");
                    p["plcPath"] = "TIPC^" + selected.Id;
                }
            }
            if (action == "xae_open_solution")
            {
                if (!SamePath(p.Str("solutionPath"), SolutionPath)) throw new BridgeException("Requested solution does not match pinned solution.");
                if (p.Bool("discardChanges")) throw new BridgeException("Discarding changes is disabled.");
                if (p.Bool("closeExisting")) AssertWritableSolution();
            }
            if (action == "plc_project_save_as_library")
            {
                AssertWritableSolution();
                if ((!LibraryLayout && selected == null) || p.Has("file") || p.Has("install") || p.Has("treePath"))
                    throw new BridgeException("Only isolated non-installing library exports are allowed.");
            }
            bool write = action == "plc_pou_create" || action == "plc_pou_set_decl" || action == "plc_pou_set_impl";
            if (write || action == "xae_save_all" || action == "project_save" || action == "xae_solution_build") AssertWritableSolution();
            if (write)
            {
                string path = p.Str("path");
                if (action == "plc_pou_create")
                {
                    if (!Regex.IsMatch(p.Str("name") ?? "", @"^[A-Za-z_][A-Za-z0-9_]*$")) throw new BridgeException("Invalid PLC object name.");
                    if (p["subType"] is string || p.Str("subType") != p.Int("subType").ToString(System.Globalization.CultureInfo.InvariantCulture))
                        throw new BridgeException("subType must be an integer.");
                    // Expand only after validating the corresponding interface locally.
                    AssertObjectType(p.Int("subType"));
                    if (p.Has("language") && (p["language"] is string || p.Str("language") != "1")) throw new BridgeException("Only integer ST language 1 is enabled.");
                    if (Array.IndexOf(new[] { 603, 609, 610, 611, 612 }, p.Int("subType")) >= 0 && (p.Str("expectedHash") != "absent" || !Regex.IsMatch(p.Str("returnType") ?? "", @"^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*\z")))
                        throw new BridgeException("Typed creation requires expectedHash=absent and a PLC return type.");
                    if (p.Int("subType") != 604 && p.Int("subType") != 609 && p.Int("subType") != 623 && (p.Str("expectedHash") != "absent" || p.Has("declText")))
                        throw new BridgeException("Object creation requires expectedHash=absent; set its declaration separately with a content hash.");
                    if (LibraryLayout && (p.Str("expectedHash") != "absent" || p.Has("before") || p.Has("extends") || p.Has("implements")))
                        throw new BridgeException("Library creation requires expectedHash=absent and fixed insertion options.");
                    path = p.Str("parent") + "^" + p.Str("name");
                }
                if (p.Has("implXml") && p["implXml"] != null) throw new BridgeException("XML implementation writes are disabled; use ST text.");
                if (selected == null) AssertWritePath(path ?? "");
                else
                {
                    bool topFolder = action == "plc_pou_create" && p.Int("subType") == 601 &&
                        p.Str("parent") == tree && Array.IndexOf(new[] { "POUs", "DUTs", "GVLs" }, p.Str("name")) >= 0;
                    if (!LibraryLayout || Array.IndexOf(WriteRoots, path) < 0 ||
                        !topFolder && !Regex.IsMatch(path ?? "", "^" + Regex.Escape(tree) + @"\^(POUs|DUTs|GVLs)(\^[A-Za-z_][A-Za-z_0-9]*)+\z"))
                        throw new BridgeException("Exact library object authorization required.");
                }
            }
            if (action == "xae_solution_build" && (p.Str("action") != "build" || !p.Bool("waitForFinish", true)))
                throw new BridgeException("Only synchronous offline PLC build is enabled.");
            foreach (string key in new[] { "path", "treePath", "parent", "plcPath" })
            {
                string path = p.Str(key);
                if (string.IsNullOrEmpty(path)) continue;
                if (selected != null)
                {
                    if (key == "plcPath" ? path != "TIPC^" + selected.Id : !Under(path, tree))
                        throw new BridgeException("Path outside selected root.");
                    if (path.Contains("/") || path.Contains("\\") || path.Contains("^^") || path.EndsWith("^"))
                        throw new BridgeException("Invalid root-relative tree path.");
                }
                else if (path != "TIPC" && path != "TIPC^" + PlcDirectory && !Under(path, PlcRoot))
                    throw new BridgeException("Path is outside the configured PLC project: " + path);
                if (path.Split('^').Length > 64 || path.Contains("_Libraries") || path.Contains(".."))
                    throw new BridgeException("Unsupported PLC path: " + path);
            }
        }
    }
}
