using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using Te1000Daemon;

// Pure filesystem fixtures, never an XAE project. COM effects are explicitly simulated.
namespace Te1000Daemon
{
    internal static class OfflinePolicy
    {
        public static string SolutionPath;
        public static bool LibraryLayout { get { return Path.GetFileName(SolutionPath) == "NexPlcLibraries.sln"; } }
        public static string PlcDirectory { get { return LibraryLayout ? "NexPlcLibraries" : "MainPLC"; } }
        public static string PlcRoot = "TIPC^MainPLC^MainPLCProject";
    }
    public sealed class BridgeException : Exception { public BridgeException(string text) : base(text) { } }
}

internal static class ProjectSaveAuditTests
{
    private const string Project = "<Project TargetNetId='1.2.3.4.5.6' ProjectGUID='project-guid' TcVersion='3.1.4026.20'><Plc GUID='plc-guid' TmcHash='old'/><Task Runtime='851'/><EtherCAT AmsNetId='target'/></Project>";
    private const string Pou = "<TcPlcObject><POU Name='FB_Test' Id='{01234567-0123-0123-0123-012345678901}'><Declaration>FUNCTION_BLOCK FB_Test</Declaration><Implementation><ST>value := 1;</ST></Implementation></POU></TcPlcObject>";
    private static string _dir;
    private static int _checks;
    private static void Check(bool pass, string message) { _checks++; if (!pass) throw new Exception(message); }
    private static void Git(string args)
    {
        var start = new ProcessStartInfo("git", args) { WorkingDirectory = _dir, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using (var p = Process.Start(start)) { p.StandardOutput.ReadToEnd(); string error = p.StandardError.ReadToEnd(); p.WaitForExit(); if (p.ExitCode != 0) throw new Exception(error); }
    }
    private static void Write(string file, string text) { File.WriteAllText(Path.Combine(_dir, file), text, new UTF8Encoding(false)); }
    private static void Reject(Action action, string reason)
    {
        bool rejected = false; try { action(); } catch (BridgeException) { rejected = true; } Check(rejected, reason);
    }
    private static ProjectSaveAudit Fixture()
    {
        _dir = Path.Combine(Path.GetTempPath(), "nexplc-save-audit-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_dir, "MainPLC", "03_POUs"));
        OfflinePolicy.SolutionPath = Path.Combine(_dir, "fixture.sln");
        Write("fixture.sln", "save audit test fixture; never opened by XAE");
        Write("fixture.tsproj", Project);
        Write("MainPLC/MainPLC.plcproj", "<Project><PropertyGroup><ProjectGuid>plc-guid</ProjectGuid></PropertyGroup><ItemGroup><Compile Include='03_POUs\\FB_Test.TcPOU'/></ItemGroup></Project>");
        Write("MainPLC/03_POUs/FB_Test.TcPOU", Pou);
        Git("init -q"); Git("add .");
        // Only a disposable fixture repository receives this setup commit.
        Git("-c user.name=Fixture -c user.email=fixture@invalid -c core.hooksPath=NUL commit -q -m fixture");
        return new ProjectSaveAudit(OfflinePolicy.SolutionPath);
    }
    private static void Cleanup()
    {
        // Delete only this test's verified absolute temporary directory.
        string root = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (_dir != null && Path.GetFullPath(_dir).StartsWith(root, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(_dir).StartsWith("nexplc-save-audit-test-", StringComparison.Ordinal))
        {
            foreach (string file in Directory.GetFiles(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_dir, true);
        }
    }
    private static void Run(Action<ProjectSaveAudit> test) { var audit = Fixture(); try { test(audit); } finally { Cleanup(); } }
    private static void Begin(ProjectSaveAudit audit) { audit.BeforeObjectWrite(OfflinePolicy.PlcRoot + "^03_POUs^FB_Test", false); }

    public static int Main(string[] args)
    {
        try
        {
            if (args.Length == 1 && args[0] == "generated")
            {
                Environment.SetEnvironmentVariable("TE1000_ROOT_MANIFEST",
                    "{\"version\":2,\"roots\":[{\"rootId\":\"NexPlc_Core\",\"manager\":\"NexPlcLibraries\"," +
                    "\"tree\":\"TIPC^NexPlc_Core^CoreProject\",\"project\":\"NexPlc_Core/NexPlc_Core.plcproj\"," +
                    "\"configuration\":\"Debug\",\"platform\":\"x64\",\"actions\":[\"read\",\"create\",\"generated\"]}]}");
                foreach (var scenario in new[] { "copy", "extra", "shared", "tmc" }) LibraryCreation(scenario);
                Console.WriteLine("generated metadata checks passed: " + _checks);
                return 0;
            }
            return Tests();
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
    // Only disposable, deliberately minimal parser fixtures, never opened by XAE.
    private static void LibraryCreation(string scenario)
    {
        _dir = Path.Combine(Path.GetTempPath(), "nexplc-save-audit-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            const string old = "NexPlcLibraries", name = "NexPlc_Core";
            const string oldId = "10000000-0000-0000-0000-000000000001";
            const string newId = "10000000-0000-0000-0000-000000000002";
            string id = scenario == "reuse" ? oldId : newId;
            Func<string, string, string> entry = (n, g) => "<Project Name='" + n + "' GUID='" + g +
                "' PrjFilePath='" + n + "\\" + n + ".plcproj'/>";
            Func<string, string, string> file = (n, g) => "<Project><PropertyGroup><Name>" + n +
                "</Name><ProjectGuid>" + g + "</ProjectGuid></PropertyGroup></Project>";
            string manager = "<TcSmProject><Project ProjectGUID='10000000-0000-0000-0000-000000000003'><Plc>" +
                (scenario == "tmc" ? entry(old, oldId).Replace("/>", "><Instance/></Project>") : entry(old, oldId)) + "</Plc></Project></TcSmProject>";
            Directory.CreateDirectory(Path.Combine(_dir, old));
            OfflinePolicy.SolutionPath = Path.Combine(_dir, old + ".sln");
            const string source = "{81F5B621-B136-4E8B-92B1-FE268ED7C8BC}";
            const string row = "\t\t" + source + ".Debug|x64.ActiveCfg = Debug|x64\r\n";
            const string header = "\tGlobalSection(ProjectConfigurationPlatforms) = postSolution\r\n";
            const string end = "\tEndGlobalSection\r\n";
            Write(old + ".sln", scenario == "copy" || scenario == "extra" ? header + row + end : "offline fixture");
            Write(old + ".tsproj", manager);
            Write(old + "/" + old + ".plcproj", file(old, oldId));
            Git("init -q"); Git("add .");
            Git("-c user.name=Fixture -c user.email=fixture@invalid -c core.hooksPath=NUL commit -q -m fixture");
            var audit = new ProjectSaveAudit(OfflinePolicy.SolutionPath);
            var scope = EngineeringRoot.Require(name, "create");
            audit.Bind(scope, "project_create_library", "fixture");
            var names = new System.Collections.Generic.List<string> { old };
            Reject(() => audit.PreviewLibrary(new System.Collections.Generic.List<string>()), "missing original root");
            var preview = audit.PreviewLibrary(names);
            Check(preview.Has("initialBuildWarning") == (scenario == "tmc") && preview.Has("warning"), "warn before creation");
            string hash = preview.Str("previewHash");
            Reject(() => audit.BeginLibrary(names, "wrong"), "wrong ticket");
            Reject(() => audit.BeginLibrary(names, hash), "replayed ticket");
            hash = audit.PreviewLibrary(names).Str("previewHash");
            audit.BeginLibrary(names, hash);
            Check(File.Exists(audit.Report().Str("journal")), "durable before CreateChild");
            Action write = () => {
                Directory.CreateDirectory(Path.Combine(_dir, name));
                string body = file(name, id);
                if (scenario == "compile") body = body.Replace("</Project>", "<Compile Include='MAIN'/></Project>");
                Write(name + "/" + name + ".plcproj", body);
                string updated = manager.Replace("</Plc>", entry(name, id) + "</Plc>");
                if (scenario == "tmc") updated = updated.Replace("<Instance/>", "<Instance TmcHash='new'/>");
                if (scenario == "shared") updated = updated.Replace("<Plc>", "<Task/><Plc>");
                Write(old + ".tsproj", updated);
                if (scenario == "copy" || scenario == "extra")
                    Write(old + ".sln", header + row + row.Replace(source, "{" + id + "}") + end +
                        (scenario == "extra" ? "unrelated" : ""));
            };
            if (scenario == "early") write();
            audit.AfterObjectWrite();
            Reject(() => audit.Save(() => {}), "no save without new preview");
            audit.Preview();
            if (scenario == "copy" && scope.GeneratedMetadata)
            {
                Check(preview.Arr("expectedFiles").Count == 3, "preview solution scope");
                var saved = audit.Save(write);
                Check(saved.Bool("safe") && saved.Str("solutionDelta") == "new_root_configuration_copy", "approved copy");
            }
            else if (scenario == "normal" || scenario == "early")
            {
                var result = audit.Save(() => { if (scenario == "normal") write(); });
                Check(result.Bool("safe") && result.Str("projectGuid") == newId, "verified create");
                Reject(() => audit.PreviewLibrary(names), "existing directory");
            }
            else
            {
                Reject(() => audit.Save(write), "invalid create " + scenario);
                Check(audit.Report().Bool("blocked"), "locked after " + scenario);
                var report = audit.Report();
                Check(report.Obj("afterHashes").Str(old + ".tsproj") != report.Obj("beforeHashes").Str(old + ".tsproj"),
                    "blocked save must report post-save manager hash " + scenario);
                Check(report.Obj("afterHashes").Str(Path.Combine(name, name + ".plcproj")) != null,
                    "blocked save must include new project " + scenario);
            }
        }
        finally { Cleanup(); }
    }

    private static int Tests()
    {
        foreach (var name in new[] { "Core", "Components", "Process", "Simulation" })
        {
            var target = ProjectSaveAudit.TargetInfo("NexPlc_" + name);
            Check(target.Str("Title") == "NexPlc " + name && target.Str("Company") == "autokraft" &&
                target.Str("Author") == "autokraft" && target.Str("Version") == "0.1.0.0", "fixed library information");
            const string fields = "<Company/><Title/><Version/><DefaultNamespace/><Author/><Description/>";
            const string source = "<TreeItem><IECProjectDef><ProjectInfo>" + fields +
                "<Released>false</Released></ProjectInfo><OnlineSettings><LoginCmd/></OnlineSettings></IECProjectDef></TreeItem>";
            var request = ProjectSaveAudit.InfoRequest(ProjectSaveAudit.ParseSurface(source), target);
            Check(!request.Contains("Released") && !request.Contains("LoginCmd") && request.Contains(target.Str("DefaultNamespace")),
                "only selected metadata leaves");
            Reject(() => ProjectSaveAudit.InfoRequest(ProjectSaveAudit.ParseSurface(source.Replace("<Company/>",
                "<Company>different</Company>")), target), "never overwrite foreign identity");
            var baseline = "<Project><PropertyGroup><Name>fixture</Name></PropertyGroup></Project>";
            string values = "";
            foreach (var pair in target)
                values += new System.Xml.Linq.XElement(pair.Key == "Version" ? "ProjectVersion" : pair.Key, pair.Value).ToString();
            var candidate = baseline.Replace("</PropertyGroup>", values + "</PropertyGroup>");
            Check(ProjectSaveAudit.MatchInfoDelta(ProjectSaveAudit.ParseSurface(baseline),
                ProjectSaveAudit.ParseSurface(candidate), target), "exact metadata");
            foreach (var drift in new[] { candidate.Replace("fixture", "other"), candidate.Replace("0.1.0.0", "0.2.0.0"),
                candidate.Replace("<Name>", "<Company>extra</Company><Name>") })
                Check(!ProjectSaveAudit.MatchInfoDelta(ProjectSaveAudit.ParseSurface(baseline),
                    ProjectSaveAudit.ParseSurface(drift), target), "unexpected field change");
        }
        Reject(() => ProjectSaveAudit.TargetInfo("MainPLC"), "protected application");
        var rootGuid = Guid.Parse("10000000-0000-0000-0000-000000000002");
        const string row = "\t\t{81F5B621-B136-4E8B-92B1-FE268ED7C8BC}.Debug|x64.ActiveCfg = Debug|x64\r\n";
        const string header = "\tGlobalSection(ProjectConfigurationPlatforms) = postSolution\r\n";
        const string end = "\tEndGlobalSection\r\n";
        var bytes = System.Text.Encoding.UTF8;
        var before = bytes.GetBytes(header + row + end);
        var added = row.Replace("{81F5B621-B136-4E8B-92B1-FE268ED7C8BC}", rootGuid.ToString("B"));
        Check(ProjectSaveAudit.SolutionDelta(before, bytes.GetBytes(header + row + added + end), rootGuid)
            == "new_root_configuration_copy", "exact copied configuration");
        foreach (var other in new[] { added + added, added.Replace("Debug", "Release"), row })
            Check(ProjectSaveAudit.SolutionDelta(before, bytes.GetBytes(header + row + other + end), rootGuid)
                == "other", "reject extra or changed configuration");
        Func<string, System.Xml.Linq.XDocument> doc = body => System.Xml.Linq.XDocument.Parse(
            "<M><Project><Plc><Project Name='NexPlcLibraries'><Instance " + body + "</Instance></Project></Plc></Project></M>");
        var original = doc("><Contexts/>");
        Check(ProjectSaveAudit.ManagerDelta(original, doc("TmcHash='new'><Contexts/>")) == "tmc_attributes_only", "TMC delta");
        Check(ProjectSaveAudit.ManagerDelta(original, doc("TmcPath='p'><Contexts><Context/></Contexts><TaskPouOids/>"))
            == "task_binding_or_context", "task delta");
        Check(ProjectSaveAudit.ManagerDelta(original, doc("Id='changed'><Contexts/>")) == "other", "protected identity");

        Environment.SetEnvironmentVariable("TE1000_ROOT_MANIFEST",
            "{\"version\":2,\"roots\":[{\"rootId\":\"NexPlc_Core\",\"manager\":\"NexPlcLibraries\"," +
            "\"tree\":\"TIPC^NexPlc_Core^CoreProject\",\"project\":\"NexPlc_Core/NexPlc_Core.plcproj\"," +
            "\"configuration\":\"Debug\",\"platform\":\"x64\",\"actions\":[\"read\",\"create\"]}]}");
        foreach (string scenario in new[] { "normal", "early", "reuse", "shared", "compile", "tmc", "copy" })
            LibraryCreation(scenario);
        Run(audit => {
            Environment.SetEnvironmentVariable("TE1000_GIT_WORKFLOW", "single-checkout");
            Environment.SetEnvironmentVariable("TE1000_GIT_BRANCH", "fix/first");
            try
            {
                var first = new ProjectSaveAudit(OfflinePolicy.SolutionPath);
                Begin(first);
                Check(first.Save(() => {}).Bool("safe"), "First branch save must pass");
                Environment.SetEnvironmentVariable("TE1000_GIT_BRANCH", "fix/second");
                var second = new ProjectSaveAudit(OfflinePolicy.SolutionPath);
                second.AssertCanCloseOrCreate();
                Check(!second.Recovered, "A new branch must not recover the old branch baseline");
                Begin(second);
                Environment.SetEnvironmentVariable("TE1000_GIT_BRANCH", "fix/third");
                Reject(() => new ProjectSaveAudit(OfflinePolicy.SolutionPath).AssertUnblocked(), "Pending journal in an earlier branch must block new scope");
            }
            finally
            {
                Environment.SetEnvironmentVariable("TE1000_GIT_WORKFLOW", null);
                Environment.SetEnvironmentVariable("TE1000_GIT_BRANCH", null);
            }
        });
        foreach (string folder in new[] { "", "I_Test\\", "I_Test\\Inner\\" })
        {
            foreach (string fault in new[] { "none", "guid", "invalid-guid", "folder", "parent", "reference" })
                Run(audit => {
                    string id = fault == "invalid-guid" ? "invalid" : "{11111111-0123-0123-0123-012345678901}";
                    string method = "<Method Name='M_Test' Id='" + id + "' FolderPath='" + folder + "'><Declaration>METHOD M_Test : DINT</Declaration><Implementation><ST>M_Test := 1;</ST></Implementation></Method>";
                    string source = Pou.Replace("</POU>", method + "</POU>");
                    Write("MainPLC/03_POUs/FB_Test.TcPOU", source); Git("add .");
                    Git("-c user.name=Fixture -c user.email=fixture@invalid -c core.hooksPath=NUL commit -q -m method");
                    string owner = OfflinePolicy.PlcRoot + "^03_POUs^FB_Test";
                    string target = owner + "^" + folder.Replace('\\', '^') + "M_Test";
                    audit.BeforeObjectWrite(target, false, 609, owner);
                    Action save = () => {
                        string changed = source.Replace("M_Test := 1", "M_Test := 2");
                        if (fault == "guid") changed = changed.Replace("11111111", "22222222");
                        if (fault == "folder") changed = changed.Replace("FolderPath='" + folder + "'", "FolderPath='Other\\'");
                        if (fault == "parent") changed = changed.Replace("value := 1", "value := 9");
                        if (fault == "reference") Write("MainPLC/MainPLC.plcproj", "<Project><ItemGroup><Compile Include='M_Test.TcPOU'/></ItemGroup></Project>");
                        Write("MainPLC/03_POUs/FB_Test.TcPOU", changed);
                    };
                    if (fault == "none") Check(audit.Save(save).Bool("safe"), "Method code in exact folder must pass");
                    else Reject(() => audit.Save(save), "Method identity/owner/reference fault must lock: " + fault);
                });
        }
        Run(audit => {
            Begin(audit);
            var report = audit.Save(() => { Write("MainPLC/03_POUs/FB_Test.TcPOU", Pou.Replace("value := 1", "value := 2")); Write("fixture.tsproj", Project.Replace("TmcHash='old'", "TmcHash='new'")); });
            Check(report.Bool("safe"), "POU + TmcHash change must pass");
            Check(report.Arr("changes").Count == 2, "all changed files must be reported");
            Check(((Json.JObj)report.Arr("changes")[0]).Has("beforeText"), "complete before/after content must be retained");
            Check(!audit.Changes().Bool("blocked"), "safe save must not lock session");
        });
        foreach (string field in new[] { "TargetNetId='1.2.3.4.5.6'", "ProjectGUID='project-guid'", "TcVersion='3.1.4026.20'", "GUID='plc-guid'", "Runtime='851'", "AmsNetId='target'" })
            Run(audit => {
                Begin(audit); Reject(() => audit.Save(() => Write("fixture.tsproj", Project.Replace(field, field.Replace("='", "='changed-")))), field + " must fail save");
                Check(!audit.Report().Bool("safe", true), "unsafe save must never return normal success");
                Reject(() => Begin(audit), "unsafe save must block later writes");
                Reject(() => new ProjectSaveAudit(OfflinePolicy.SolutionPath).AssertUnblocked(), "daemon restart must retain lock");
            });
        Run(audit => {
            Write("MainPLC/03_POUs/FB_Test.TcPOU", Pou + "user edit");
            Reject(() => Begin(audit), "pre-existing user changes must be refused");
            Check(File.ReadAllText(Path.Combine(_dir, "MainPLC/03_POUs/FB_Test.TcPOU")).EndsWith("user edit"), "user changes must be untouched");
        });
        Run(audit => {
            Begin(audit); Write("fixture.tsproj", Project.Replace("project-guid", "user-guid"));
            int saves = 0; Reject(() => audit.Save(() => saves++), "external concurrent change must block save before COM");
            Check(saves == 0, "preflight must prevent COM save on changed files");
            Check(File.ReadAllText(Path.Combine(_dir, "fixture.tsproj")).Contains("user-guid"), "concurrent user change must remain");
        });
        Run(audit => { Begin(audit); Reject(() => new ProjectSaveAudit(OfflinePolicy.SolutionPath).AssertUnblocked(), "unfinished edit must block restart"); });
        Run(audit => {
            Begin(audit);
            Write("MainPLC/03_POUs/FB_Test.TcPOU", Pou.Replace("value := 1", "value := 2"));
            audit.AfterObjectWrite(); // Some XAE operations write to disk before SaveAll.
            Begin(audit);
            Check(audit.Save(() => { }).Bool("safe"), "immediate known object writes must not look like external edits");
        });
        Run(audit => {
            audit.BeforeObjectWrite(OfflinePolicy.PlcRoot + "^03_POUs^FB_New", true);
            Write("MainPLC/03_POUs/FB_New.TcPOU", Pou.Replace("FB_Test", "FB_New"));
            audit.AfterObjectWrite();
            var report = audit.Save(() => {
                Write("MainPLC/MainPLC.plcproj", "<Project>\n  <PropertyGroup><ProjectGuid>plc-guid</ProjectGuid></PropertyGroup>\n  <ItemGroup>\n    <Compile Include='03_POUs\\FB_Test.TcPOU'/>\n    <Compile Include='03_POUs\\FB_New.TcPOU'><SubType>Code</SubType></Compile>\n  </ItemGroup>\n</Project>");
            });
            Check(report.Bool("safe"), "whitespace around an XAE-created Compile reference must not be critical metadata");
        });
        Run(audit => {
            Begin(audit);
            try { audit.Save(() => { throw new Exception("simulated COM failure"); }); } catch (Exception ex) { Check(ex.Message == "simulated COM failure", "COM failure must propagate"); }
            Reject(() => audit.AssertUnblocked(), "COM failure must lock later work");
        });
        Run(audit => {
            string method = "<Method Name='M_Test' Id='{11111111-0123-0123-0123-012345678901}'><Declaration>METHOD PUBLIC M_Test : DINT</Declaration><Implementation><ST>M_Test := 1;</ST></Implementation></Method>";
            string withMethod = Pou.Replace("</POU>", method + "</POU>");
            audit.BeforeObjectWrite(OfflinePolicy.PlcRoot + "^03_POUs^FB_Test^M_Test", true, 609);
            Write("MainPLC/03_POUs/FB_Test.TcPOU", withMethod); audit.AfterObjectWrite();
            Check(audit.Save(() => { }).Bool("safe"), "known nested Method creation must pass without a project reference");
            audit.BeforeObjectWrite(OfflinePolicy.PlcRoot + "^03_POUs^FB_Test^M_Test", false, 609);
            Reject(() => audit.Save(() => Write("MainPLC/03_POUs/FB_Test.TcPOU", withMethod.Replace("value := 1", "value := 999"))), "Method authorization must not allow parent FB code edits");
        });
        Run(audit => { Begin(audit); Reject(() => audit.Save(() => Write("MainPLC/03_POUs/FB_Test.TcPOU", Pou.Replace("01234567", "ffffffff"))), "GUID mutation must fail"); });
        Run(audit => {
            audit.BeforeObjectWrite(OfflinePolicy.PlcRoot + "^01_DUTs^ST_New", true, 606);
            Directory.CreateDirectory(Path.Combine(_dir, "MainPLC/01_DUTs"));
            Write("MainPLC/01_DUTs/ST_New.TcDUT", "<TcPlcObject><DUT Name='ST_New' Id='{22222222-0123-0123-0123-012345678901}'><Declaration>TYPE ST_New : STRUCT n : DINT; END_STRUCT END_TYPE</Declaration></DUT></TcPlcObject>");
            audit.AfterObjectWrite();
            Check(audit.Save(() => Write("MainPLC/MainPLC.plcproj", "<Project><PropertyGroup><ProjectGuid>plc-guid</ProjectGuid></PropertyGroup><ItemGroup><Compile Include='03_POUs\\FB_Test.TcPOU'/><Compile Include='01_DUTs\\ST_New.TcDUT'/></ItemGroup></Project>")).Bool("safe"), "known DUT and its unique project reference must pass");
        });
        Run(audit => { Begin(audit); Reject(() => audit.Save(() => Write("MainPLC/MainPLC.plcproj", "<Project><PropertyGroup><ProjectGuid>changed</ProjectGuid></PropertyGroup></Project>")), "PLC project metadata must fail"); });
        Run(audit => {
            audit.BeforeObjectWrite(OfflinePolicy.PlcRoot + "^04_GVLs^GVL_New", true, 615);
            Directory.CreateDirectory(Path.Combine(_dir, "MainPLC/04_GVLs"));
            string gvl = "<TcPlcObject><GVL Name='GVL_New' Id='{33333333-0123-0123-0123-012345678901}'><Declaration>VAR_GLOBAL n : DINT; END_VAR</Declaration></GVL></TcPlcObject>";
            Write("MainPLC/04_GVLs/GVL_New.TcGVL", gvl); audit.AfterObjectWrite();
            Check(audit.Save(() => Write("MainPLC/MainPLC.plcproj", "<Project><PropertyGroup><ProjectGuid>plc-guid</ProjectGuid></PropertyGroup><ItemGroup><Compile Include='03_POUs\\FB_Test.TcPOU'/><Compile Include='04_GVLs\\GVL_New.TcGVL'><LinkAlways>true</LinkAlways></Compile></ItemGroup></Project>")).Bool("safe"), "GVL GUID and unique reference with LinkAlways must pass");
            audit.BeforeObjectWrite(OfflinePolicy.PlcRoot + "^04_GVLs^GVL_New", false, 615);
            Reject(() => audit.Save(() => Write("MainPLC/04_GVLs/GVL_New.TcGVL", gvl.Replace("33333333", "44444444"))), "GVL GUID change must lock");
        });
        Run(audit => {
            Begin(audit);
            audit.Save(() => Write("MainPLC/03_POUs/FB_Test.TcPOU", Pou.Replace("value := 1", "value := 2")));
            var recovered = new ProjectSaveAudit(OfflinePolicy.SolutionPath);
            Check(recovered.Recovered, "completed audited save must recover with exact disk and Git state");
            Check(recovered.Report().Bool("recovered"), "recovered report must identify recovery");
            Begin(recovered);
            Check(recovered.Save(() => Write("MainPLC/03_POUs/FB_Test.TcPOU", Pou.Replace("value := 1", "value := 3"))).Bool("safe"), "recovered uncommitted worktree must support audited editing");
        });
        Run(audit => {
            Begin(audit); audit.Save(() => Write("MainPLC/03_POUs/FB_Test.TcPOU", Pou.Replace("value := 1", "value := 2")));
            Write("fixture.tsproj", Project.Replace("project-guid", "external-guid"));
            Reject(() => new ProjectSaveAudit(OfflinePolicy.SolutionPath).AssertUnblocked(), "disk divergence must lock recovery");
        });
        Run(audit => {
            Begin(audit); audit.Save(() => { });
            Environment.SetEnvironmentVariable("TE1000_WRITE_ROOTS", "changed-policy");
            try { Reject(() => new ProjectSaveAudit(OfflinePolicy.SolutionPath).AssertUnblocked(), "startup scope divergence must lock recovery"); }
            finally { Environment.SetEnvironmentVariable("TE1000_WRITE_ROOTS", null); }
        });
        Run(audit => {
            Begin(audit); audit.Save(() => { }); Begin(audit);
            Reject(() => new ProjectSaveAudit(OfflinePolicy.SolutionPath).AssertUnblocked(), "pending journal must dominate older completed baseline");
            Reject(() => audit.AssertCanCloseOrCreate(), "unsaved edits must block lifecycle stop/create");
        });
        Run(audit => {
            Begin(audit); var saved = audit.Save(() => { });
            File.AppendAllText(saved.Str("archive"), "corruption");
            Reject(() => new ProjectSaveAudit(OfflinePolicy.SolutionPath).AssertUnblocked(), "altered immutable archive must lock recovery");
        });
        Run(audit => {
            Begin(audit); var saved = audit.Save(() => Write("MainPLC/03_POUs/FB_Test.TcPOU", Pou.Replace("value := 1", "value := 2")));
            string baseline = Path.Combine(Path.GetDirectoryName(saved.Str("archive")), "baseline.json");
            File.Move(baseline, baseline + ".fixture-missing");
            var restarted = new ProjectSaveAudit(OfflinePolicy.SolutionPath);
            Check(!restarted.Recovered, "saved without baseline is not recovered");
            Reject(() => Begin(restarted), "saved dirty files without baseline must not be adopted");
            Reject(() => restarted.AssertCanCloseOrCreate(), "no baseline must block lifecycle creation on dirty files");
        });
        Run(audit => {
            Begin(audit); audit.Save(() => Write("MainPLC/03_POUs/FB_Test.TcPOU", Pou.Replace("value := 1", "value := 2")));
            audit.Build(() => { });
            var restarted = new ProjectSaveAudit(OfflinePolicy.SolutionPath);
            Check(!restarted.Recovered, "build does not establish a saved recovery baseline");
            Reject(() => Begin(restarted), "build requires subsequent audited SaveAll before restart editing");
        });
        Run(audit => {
            Reject(() => audit.Export(() => {}), "Export requires an audited save");
            Begin(audit);
            audit.Save(() => {});
            Check(audit.Export(() => {}).Bool("safe"), "Clean export must be audited");
            Reject(audit.AssertCanCloseOrCreate, "Save again after library export");
        });
        Run(audit => {
            Begin(audit);
            audit.Save(() => {});
            Reject(() => audit.Export(() => Write("fixture.tsproj", Project.Replace("851", "852"))),
                "Export must not change task metadata");
        });
        Run(audit => {
            string owner = OfflinePolicy.PlcRoot + "^03_POUs^FB_Test";
            audit.BeforeObjectWrite(owner + "^Value", true, 611, owner);
            string property = "<Property Name='Value' Id='{11111111-2222-3333-4444-555555555555}'/>";
            string saved = Pou.Replace("</POU>", property + "</POU>");
            Check(audit.Save(() => Write("MainPLC/03_POUs/FB_Test.TcPOU", saved)).Bool("safe"), "Direct property creation");
            audit.BeforeObjectWrite(owner + "^Value^Get", true, 613, owner);
            string withGetter = saved.Replace(property, property.Replace("/>", "><Get Id='{22222222-2222-3333-4444-555555555555}'/></Property>"));
            Check(audit.Save(() => Write("MainPLC/03_POUs/FB_Test.TcPOU", withGetter)).Bool("safe"), "Getter creation");
            audit.BeforeObjectWrite(owner + "^Value^Get", false, 613, owner);
            Reject(() => audit.Save(() => Write("MainPLC/03_POUs/FB_Test.TcPOU", withGetter.Replace("value := 1", "value := 5"))),
                "Getter scope cannot change the FB body");
        });
        Console.WriteLine("save audit fixture tests passed (" + _checks + " checks; no COM or PLC files accessed)");
        return 0;
    }
}
