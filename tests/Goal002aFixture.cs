// Offline only. Reference an independent Te1000Daemon build, never an XAE installation.
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.Remoting.Messaging;
using System.Runtime.Remoting.Proxies;
using Te1000Daemon;

// Dynamic receiver for cached managed objects. No ROT, DTE acquisition or XAE project.
public sealed class FixtureHost
{
    private string _name;
    public bool DriftOnRead;
    public string FullName
    {
        get
        {
            string value = _name;
            if (DriftOnRead) { _name += ".other"; DriftOnRead = false; }
            return value;
        }
        set { _name = value; }
    }
    public string Name { get; set; }
    public string Version { get { return "17.4"; } }
    public FixtureHost Solution { get { return this; } }
    public FixtureHost ConfigurationManager { get { return this; } }
    public FixtureHost SolutionBuild { get { return this; } }
    public object[] Documents { get { return new object[0]; } }
    public object ProjectItem;
    public object[] Projects { get { return new object[] { this }; } }
    public bool Saved { get; set; }
    public bool IsOpen { get { return true; } }
    public string ActiveTargetPlatform
    {
        get { return "FixturePlatform"; }
        set { Events.Add("platform:" + value); }
    }
    public readonly Json.JArr Events = new Json.JArr();
    public string GetTargetNetId() { return "fixture"; }
    public object LookupTreeItem(string path)
    {
        Events.Add("lookup:" + path);
        if (ProjectItem != null) return ProjectItem;
        return new { PathName = path, Name = path.Substring(path.LastIndexOf('^') + 1), ItemType = 604 };
    }
    public void ExecuteCommand(string command) { Events.Add(command); }
    public void BuildProject(string config, string project, bool wait)
    {
        Events.Add("build:" + config + ":" + Path.GetFileName(project));
    }
    public int BuildState { get { return 1; } }
    public int LastBuildInfo { get { return 0; } }
}

// The typed reference collection and export sink are simulated. The shipping reader performs
// all casts, selection of effective/current values and extraction of provenance.
public sealed class ReferenceReceiver : RealProxy
{
    private readonly Dictionary<string, object> _properties;
    public ReferenceReceiver(Type type, Dictionary<string, object> properties) : base(type)
    {
        _properties = properties;
        _properties["GetType"] = type;
    }
    public override IMessage Invoke(IMessage message)
    {
        var call = (IMethodCallMessage)message;
        object result;
        if (!_properties.TryGetValue(call.MethodName, out result))
            throw new NotSupportedException(call.MethodName);
        var receiver = result as Action<object[]>;
        if (receiver != null) { receiver(call.Args); result = null; }
        return new ReturnMessage(result, null, 0, call.LogicalCallContext, call);
    }
}

internal static class Goal002aFixture
{
    static readonly Assembly Product = typeof(Dispatcher).Assembly;
    const BindingFlags Static = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    static void Set(ComSession session, string key, object value)
    {
        typeof(ComSession).GetField(key, BindingFlags.NonPublic | BindingFlags.Instance).SetValue(session, value);
    }

    // Run policy separately from dispatch, so even a policy regression cannot send a write to COM.
    static Json.JObj Policy(Json.JObj request)
    {
        var policy = Product.GetType("Te1000Daemon.OfflinePolicy", true);
        var identity = Product.GetType("Te1000Daemon.LifecycleIdentity", true);
        var output = new Json.JObj();
        try
        {
            output["hash"] = identity.GetProperty("PolicyHash", Static).GetValue(null, null);
            policy.GetMethod("Validate", Static).Invoke(null,
                new object[] { request.Str("action"), request.Obj("payload") });
            output["allowed"] = true;
        }
        catch (TargetInvocationException error)
        {
            if (!(error.InnerException is BridgeException)) throw;
            output["allowed"] = false;
            output["reason"] = error.InnerException.Message;
        }
        return output;
    }

    // Exercise the actual audit and build callbacks against an isolated marker repository.
    // There is no XML, XAE or active project here. Inputs never choose a file path.
    static Json.JObj Audit(Json.JObj input, string solution, ComSession session, FixtureHost host)
    {
        var root = Path.GetDirectoryName(solution);
        if (!File.Exists(Path.Combine(root, "offline.marker")) ||
            !root.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Expected a temporary audit fixture");
        var scenario = input.Str("scenario");
        var type = Product.GetType("Te1000Daemon.ProjectSaveAudit", true);
        object audit = typeof(ComSession).GetProperty("SaveAudit", BindingFlags.Instance | BindingFlags.NonPublic)
            .GetValue(session, null);
        Func<string, object[], object> call = (name, args) =>
        {
            try
            {
                return type.GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    .Invoke(audit, args);
            }
            catch (TargetInvocationException e) { throw e.InnerException; }
        };
        var output = new Json.JObj().Set("events", host.Events);
        var other = Path.Combine(root, "NexPlc_Components", "identity.marker");
        var target = Path.Combine(root, "NexPlc_Core", "identity.marker");
        var shared = Path.Combine(root, "offline.marker");
        var marker = scenario == "target" ? target : scenario == "shared" ? shared : other;
        Action save = delegate {
            host.ExecuteCommand("File.SaveAll");
            if (scenario == "timeout") throw new TimeoutException("synthetic timeout");
            if (scenario == "extra") File.AppendAllText(other, "unexpected");
        };
        try
        {
            if (scenario == "build")
            {
                var response = new ActionContext("xae_solution_build", input.Obj("payload"), session, null, null);
                try
                {
                    output["build"] = Product.GetType("Te1000Daemon.XaeActions", true)
                        .GetMethod("XaeSolutionBuild", Static).Invoke(null, new object[] { response });
                }
                catch (TargetInvocationException e) { throw e.InnerException; }
                return output;
            }
            if (scenario == "unreviewed")
            {
                call("Export", new object[] { (Action)(() => host.Events.Add("export")) });
                return output;
            }
            call("BeforeObjectWrite", new object[] { "TIPC^MainPLC^MainPLCProject^03_POUs^FB_Test", false, 604, null });
            var pending = (Json.JObj)call("Report", null);
            var journal = pending.Str("journal");
            output["durable"] = File.Exists(journal) &&
                Json.ParseObject(File.ReadAllText(journal)).Str("state") == "pending";
            if (scenario == "early")
            {
                File.AppendAllText(other, "early");
                call("AfterObjectWrite", null);
            }
            call("Preview", null);
            if (scenario == "target" || scenario == "shared" || scenario == "sibling")
                File.AppendAllText(marker, "outside");
            if (scenario == "dirty")
            {
                host.Saved = false;
                try
                {
                    typeof(ComSession).GetMethod("SaveAudited", BindingFlags.Instance | BindingFlags.NonPublic)
                        .Invoke(session, null);
                }
                catch (TargetInvocationException e) { throw e.InnerException; }
                return output;
            }
            call("Save", new object[] { save });
            if (scenario.StartsWith("export-"))
            {
                Action<object[]> receive = args => {
                    string file = Path.GetFullPath((string)args[0]);
                    string scratch = Path.GetFullPath(Path.GetTempPath());
                    if (!file.StartsWith(scratch, StringComparison.OrdinalIgnoreCase) || File.Exists(file))
                        throw new InvalidOperationException("Unsafe export destination");
                    host.Events.Add("export:" + Path.GetFileName(file) + ":" + args[1]);
                    if (scenario == "export-timeout") throw new TimeoutException("synthetic timeout");
                    File.WriteAllText(file, scenario == "export-empty" ? "" : "fixture library");
                };
                host.ProjectItem = Proxy("ITcPlcIECProject", new Dictionary<string, object> { { "SaveAsLibrary", receive } });
                var context = new ActionContext("plc_project_save_as_library", input.Obj("payload"), session, null, null);
                try
                {
                    output["export"] = Product.GetType("Te1000Daemon.PlcProjectActions", true)
                        .GetMethod("SaveAsLibrary", Static).Invoke(null, new object[] { context });
                }
                catch (TargetInvocationException e) { throw e.InnerException; }
                return output;
            }
            output["first"] = call("Report", null);
            output["second"] = call("Report", null);
        }
        catch (BridgeException e) { output["refused"] = e.Message; }
        catch (TimeoutException e) { output["timeout"] = e.Message; }
        if (scenario == "timeout") File.AppendAllText(other, "late");
        if (scenario != "unreviewed" && scenario != "normal")
        {
            // Assert the guard only. Never replay an uncertain operation.
            try { call("AssertUnblocked", null); output["locked"] = false; }
            catch (BridgeException) { output["locked"] = true; }
            var reopened = Activator.CreateInstance(type, new object[] { solution });
            output["restartBlocked"] = ((Json.JObj)type.GetMethod("Report").Invoke(reopened, null)).Bool("blocked");
        }
        return output;
    }

    static object Proxy(string type, Dictionary<string, object> properties)
    {
        return new ReferenceReceiver(Product.GetType("TCatSysManagerLib." + type, true), properties)
            .GetTransparentProxy();
    }

    static object Library(string vendor, string version)
    {
        return Proxy("ITcPlcLibrary", new Dictionary<string, object> {
            { "get_Name", "Fixture" }, { "get_DisplayName", "Fixture" },
            { "get_Distributor", vendor }, { "get_Version", version }
        });
    }

    static Json.JObj References()
    {
        var active = Library("CompanyA", "1.2.3.4");
        var other = Library("CompanyB", "2.0.0.0");
        var entries = new ArrayList { active, other, Library("CompanyA", "*") };
        foreach (var name in new[] { "effective", "fallback", "unresolved" })
            entries.Add(Proxy("ITcPlcPlaceholderRef", new Dictionary<string, object> {
                { "get_Name", name }, { "get_EffectiveResolution", name == "effective" ? active : null },
                { "get_CurrentLibrary", name == "unresolved" ? null : other }
            }));
        var references = Proxy("ITcPlcReferences", new Dictionary<string, object> {
            { "GetEnumerator", entries.GetEnumerator() }
        });
        var manager = Proxy("ITcPlcLibraryManager", new Dictionary<string, object> { { "get_References", references } });
        var rows = (object[])Product.GetType("Te1000Daemon.PlcLibraryHelper", true)
            .GetMethod("ListReferences", Static).Invoke(null, new object[] { manager });
        var result = new Json.JArr();
        foreach (object[] row in rows) result.Add(new Json.JArr(row));
        return new Json.JObj().Set("rows", result);
    }

    static Json.JObj Run(Json.JObj input)
    {
        if (input.Str("kind") == "policy") return Policy(input);
        if (input.Str("kind") == "references") return References();
        if (input.Str("kind") == "hash")
        {
            try
            {
                Product.GetType("Te1000Daemon.PlcPouActions", true).GetMethod("AssertContentHash", Static)
                    .Invoke(null, new object[] { input.Obj("payload"), "current declaration", 609 });
                return new Json.JObj().Set("accepted", true);
            }
            catch (TargetInvocationException e)
            {
                if (!(e.InnerException is BridgeException)) throw;
                return new Json.JObj().Set("accepted", false).Set("reason", e.InnerException.Message);
            }
        }
        string solution = Environment.GetEnvironmentVariable("TE1000_MCP_SOLUTION_PATH");
        var host = new FixtureHost { FullName = solution, Name = "FixtureSM", Saved = true };
        using (var worker = new ComWorker(null, 2000, 100))
        {
            var dispatcher = new Dispatcher(worker);
            var session = worker.Session;
            var process = Process.GetCurrentProcess();
            if (input.Bool("connected"))
            {
                Set(session, "_dte", host);
                Set(session, "_sysManager", host);
                Set(session, "_progId", Environment.GetEnvironmentVariable("TE1000_PROGID"));
                Set(session, "_mode", "active");
                Set(session, "_xaePid", process.Id);
                Set(session, "_xaeStartTicks", process.StartTime.ToUniversalTime().Ticks);
            }
            if (input.Str("kind") == "audit" && input.Bool("connected"))
                return Audit(input, solution, session, host);
            var replies = new Json.JArr();
            foreach (Json.JObj step in (Json.JArr)input["steps"])
            {
                switch (step.Str("change"))
                {
                    case "pid": Set(session, "_xaeStartTicks", 1L); break;
                    case "solution": host.FullName = solution + ".other"; break;
                    case "manager": host.Name = "OtherSM"; break;
                    case "closed": Set(session, "_dte", null); break;
                    case "during": host.DriftOnRead = true; break;
                    case "branch": Environment.SetEnvironmentVariable("TE1000_GIT_BRANCH", "other"); break;
                    case "head": Environment.SetEnvironmentVariable("TE1000_GIT_HEAD", new string('f', 40)); break;
                }
                string action = step.Str("action");
                if (action != "xae_probe" && action != "xae_inspect" && action != "ping")
                    throw new InvalidOperationException("Only offline discovery is allowed.");
                if (step.Bool("reuse") && replies.Count > 0)
                {
                    var result = ((Json.JObj)replies[0]).Obj("result");
                    if (result == null || !result.Truthy("sessionRef")) break;
                    step.Obj("payload")["sessionRef"] = result.Str("sessionRef");
                }
                Json.JObj response;
                if (step.Str("change") == "busy")
                {
                    // Occupy the production STA without calling COM. Release it even if probing fails.
                    var entered = new ManualResetEventSlim();
                    var release = new ManualResetEventSlim();
                    var busy = new Thread(delegate()
                    {
                        Func<Json.JObj> job = delegate { entered.Set(); release.Wait(1500); return new Json.JObj(); };
                        typeof(ComWorker).GetMethod("Run", BindingFlags.Instance | BindingFlags.NonPublic)
                            .Invoke(worker, new object[] { job, 3000 });
                    });
                    busy.Start();
                    try
                    {
                        if (!entered.Wait(1000)) throw new Exception("STA fixture never entered");
                        response = dispatcher.Handle(step);
                    }
                    finally { release.Set(); busy.Join(); }
                }
                else response = dispatcher.Handle(step);
                replies.Add(response);
                if (!response.Bool("ok")) break;
            }
            return new Json.JObj().Set("replies", replies).Set("events", host.Events)
                .Set("opens", session.Info()["solutionOpenCount"])
                .Set("sameSession", Object.ReferenceEquals(session, worker.Session));
        }
    }

    static int Main()
    {
        Console.InputEncoding = new UTF8Encoding(false);
        Console.OutputEncoding = new UTF8Encoding(false);
        if (Environment.GetEnvironmentVariable("TE1000_PROGID") != "Goal002a.Fixture.NoCOM") return 2;
        try { Console.WriteLine(Json.Write(Run(Json.ParseObject(Console.In.ReadToEnd())))); return 0; }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
