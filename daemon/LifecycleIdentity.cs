using System;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Te1000Daemon
{
    // Immutable startup input. The offline policy is also compiled separately by
    // the checkout regression harness, so the manifest contract is assembly-visible.
    public sealed class EngineeringRoot
    {
        public readonly string Id, Manager, Tree, Project, Configuration, Platform;
        private readonly SortedSet<string> rights = new SortedSet<string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, EngineeringRoot> roots =
            new Dictionary<string, EngineeringRoot>(StringComparer.Ordinal);
        public static readonly bool Enabled;
        public static readonly string Fingerprint;
        public static bool Valid { get { return Enabled && roots.Count > 0; } }
        internal static IEnumerable<EngineeringRoot> All { get { return roots.Values; } }

        public bool GeneratedMetadata { get { return rights.Contains("generated"); } }
        public bool CreationOnly { get { return rights.Contains("create"); } }
        private EngineeringRoot(Json.JObj row)
        {
            Id = row["rootId"] as string;
            Manager = row["manager"] as string;
            Tree = row["tree"] as string;
            Project = row["project"] as string;
            Configuration = row["configuration"] as string;
            Platform = row["platform"] as string;
            if (row.Count != 7 || !Regex.IsMatch(Id ?? "", @"^(NexPlc_(Core|Components|Process|Simulation)|MainPLC)\z") ||
                !Regex.IsMatch(Manager ?? "", @"^[A-Za-z_][A-Za-z0-9_]*\z") ||
                !Regex.IsMatch(Tree ?? "", @"^TIPC\^" + Id + @"\^[\p{L}\p{N}_-]+\z") ||
                Project != Id + "/" + Id + ".plcproj" ||
                !Regex.IsMatch(Configuration ?? "", @"^[A-Za-z0-9_(). -]+\z") ||
                !Regex.IsMatch(Platform ?? "", @"^[A-Za-z0-9_(). -]+\z") || row.Arr("actions") == null)
                throw new FormatException();
            foreach (object value in row.Arr("actions"))
            {
                string action = value as string;
                if ((action != "read" && action != "write" && action != "build" && action != "export" && action != "create" && action != "generated") ||
                    !rights.Add(action)) throw new FormatException();
            }
            if ((GeneratedMetadata && !CreationOnly) || !rights.Contains("read") || (Id == "MainPLC" && rights.Count != 1)) throw new FormatException();
        }

        static EngineeringRoot()
        {
            string raw = Environment.GetEnvironmentVariable("TE1000_ROOT_MANIFEST");
            Enabled = !string.IsNullOrEmpty(raw);
            if (!Enabled) return;
            try
            {
                var doc = Json.ParseObject(raw);
                if (doc.Count != 2 || Json.Write(doc["version"]) != "2" || doc.Arr("roots") == null ||
                    doc.Arr("roots").Count == 0 || doc.Arr("roots").Count > 4) throw new FormatException();
                var rows = new List<string>();
                string manager = null;
                foreach (Json.JObj row in doc.Arr("roots"))
                {
                    var root = new EngineeringRoot(row);
                    if (root.CreationOnly && (doc.Arr("roots").Count != 1 || root.Manager != "NexPlcLibraries" ||
                        root.rights.Count != (root.GeneratedMetadata ? 3 : 2))) throw new FormatException();
                    if (manager != null && root.Manager != manager) throw new FormatException();
                    manager = root.Manager;
                    roots.Add(root.Id, root);
                    rows.Add(string.Join("|", root.Id, root.Manager, root.Tree, root.Project,
                        root.Configuration, root.Platform, string.Join(",", root.rights)));
                }
                if (roots.ContainsKey("MainPLC") && roots.Count != 1) throw new FormatException();
                rows.Sort(StringComparer.Ordinal);
                Fingerprint = "TE1000_ROOT_MANIFEST=2\n" + string.Join("\n", rows) + "\n";
            }
            catch (Exception)
            {
                roots.Clear();
                Fingerprint = "TE1000_ROOT_MANIFEST=INVALID\n";
            }
        }

        public static EngineeringRoot Require(string id, string right)
        {
            EngineeringRoot root;
            if (string.IsNullOrEmpty(id) || !roots.TryGetValue(id, out root) || !root.rights.Contains(right))
                throw new BridgeException("Missing, invalid or unauthorized root manifest selection.");
            return root;
        }

        public string ProjectPath(string solution)
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(solution));
            string file = Path.Combine(dir, Project.Replace('/', Path.DirectorySeparatorChar));
            foreach (string item in new[] { dir, Path.GetDirectoryName(file), file })
                if ((File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0)
                    throw new BridgeException("Linked project root rejected.");
            return file;
        }
    }

    internal static class LifecycleIdentity
    {
        internal static string PipeName = null;
        internal static string UserSid { get { return WindowsIdentity.GetCurrent().User.Value; } }
        internal static int SessionId { get { return Process.GetCurrentProcess().SessionId; } }
        internal static string AuditDirectory(string root)
        {
            string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexPlcXaeMcp", "save-audits", ProjectSaveAudit.Hash(Encoding.UTF8.GetBytes(root.ToUpperInvariant())));
            if (Environment.GetEnvironmentVariable("TE1000_GIT_WORKFLOW") == "single-checkout")
                directory = Path.Combine(directory, "sessions", PolicyHash);
            return directory;
        }
        internal static string PolicyHash
        {
            get
            {
                var text = new StringBuilder();
                foreach (string key in new[] { "TE1000_MCP_SOLUTION_PATH", "TE1000_WRITE_SOLUTION_PATH", "TE1000_WRITE_ROOTS", "TE1000_PLC_WRITE_TYPES", "TE1000_SESSION_MODE", "TE1000_PROGID", "TE1000_XAE_VERSION", "TE1000_PROJECT_NAME", "TE1000_PLC_ROOT" })
                    text.Append(key).Append('=').Append(Environment.GetEnvironmentVariable(key)).Append('\n');
                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TE1000_GIT_WORKFLOW")))
                    foreach (string key in new[] { "TE1000_GIT_WORKFLOW", "TE1000_GIT_CHECKOUT", "TE1000_GIT_BRANCH", "TE1000_GIT_HEAD" })
                        text.Append(key).Append('=').Append(Environment.GetEnvironmentVariable(key)).Append('\n');
                string resume = Environment.GetEnvironmentVariable("TE1000_RESUME_AUDIT");
                if (!String.IsNullOrEmpty(resume)) text.Append("TE1000_RESUME_AUDIT=").Append(resume).Append('\n');
                text.Append(EngineeringRoot.Fingerprint);
                return ProjectSaveAudit.Hash(Encoding.UTF8.GetBytes(text.ToString()));
            }
        }
        internal static Json.JObj Info()
        {
            using (var process = Process.GetCurrentProcess())
                return new Json.JObj().Set("protocol", 2).Set("daemonPid", process.Id).Set("daemonStartTicks", process.StartTime.ToUniversalTime().Ticks.ToString())
                    .Set("userSid", UserSid).Set("sessionId", SessionId).Set("pipe", PipeName)
                    .Set("solution", OfflinePolicy.SolutionPath).Set("policyHash", PolicyHash)
                    .Set("executable", process.MainModule.FileName);
        }
        internal static void AssertStartupSession()
        {
            string sid = Environment.GetEnvironmentVariable("TE1000_OWNER_SID");
            string session = Environment.GetEnvironmentVariable("TE1000_OWNER_SESSION_ID");
            if ((sid != null && sid != UserSid) || (session != null && session != SessionId.ToString()) || SessionId == 0)
                throw new BridgeException("Daemon user/session differs from startup profile; no XAE acquisition permitted.");
        }
    }
}
