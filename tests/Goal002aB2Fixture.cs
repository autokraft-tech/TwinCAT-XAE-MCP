// No XAE, ROT or real project. Each scenario runs in a fresh process.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Te1000Daemon;

// Implement only metadata embedded in the product under test. Today e.g.
// ITcPlcPlaceholderRef2 is absent. Once embedded it is served by the same data.
public class Receiver
{
    static readonly Assembly Product = typeof(Dispatcher).Assembly;
    static readonly ModuleBuilder Module = AppDomain.CurrentDomain.DefineDynamicAssembly(
        new AssemblyName("OfflineReceivers"), AssemblyBuilderAccess.Run).DefineDynamicModule("B2");
    static int serial;
    public static readonly Json.JArr Calls = new Json.JArr();
    public string Label;
    public Dictionary<string,object> Values = new Dictionary<string,object>();
    public Func<string,object> Lookup;
    public Receiver Put(string key, object value) { Values[key] = value; return this; }

    public object Read(string key)
    {
        Calls.Add(Label + "." + key);
        object value;
        if (!Values.TryGetValue(key, out value)) throw new NotSupportedException(key);
        var get = value as Func<object>;
        return get == null ? value : get();
    }

    public object LookupTreeItem(string path)
    {
        Calls.Add("lookup:" + path);
        return Lookup(path);
    }
    public string PathName { get { return (string)Read("PathName"); } }
    public string Name { get { return (string)Read("Name"); } }
    public string ActiveTargetPlatform { get { return (string)Read("ActiveTargetPlatform"); } }
    public Receiver ConfigurationManager { get { return this; } }
    public bool TcVersionFixed { get { return (bool)Read("TcVersionFixed"); } }
    public string PinnedTcVersion { get { return (string)Read("PinnedTcVersion"); } }
    public object NestedProject { get { return Read("NestedProject"); } }
    public object DefaultResolution { get { return Read("DefaultResolution"); } }
    public string LibraryName { get { return (string)Read("LibraryName"); } }
    public string PlaceholderName { get { return (string)Read("PlaceholderName"); } }

    // Concrete objects support both dynamic PathName and the typed library casts.
    public static Receiver Make(string label, params string[] names)
    {
        var builder = Module.DefineType("Item" + (++serial), TypeAttributes.Public, typeof(Receiver));
        var types = new HashSet<Type>();
        foreach (string name in names)
        {
            var type = Product.GetType("TCatSysManagerLib." + name);
            if (type == null) continue;
            types.Add(type);
            foreach (var parent in type.GetInterfaces()) types.Add(parent);
        }
        int index = 0;
        foreach (var type in types)
        {
            builder.AddInterfaceImplementation(type);
            foreach (var method in type.GetMethods())
            {
                var args = Array.ConvertAll(method.GetParameters(), p => p.ParameterType);
                var m = builder.DefineMethod("Call" + (++index), MethodAttributes.Private |
                    MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.NewSlot,
                    method.ReturnType, args);
                var il = m.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldstr, method.Name.StartsWith("get_") ? method.Name.Substring(4) : method.Name);
                il.Emit(OpCodes.Call, typeof(Receiver).GetMethod("Read"));
                if (method.ReturnType == typeof(void)) il.Emit(OpCodes.Pop);
                else il.Emit(OpCodes.Unbox_Any, method.ReturnType);
                il.Emit(OpCodes.Ret);
                builder.DefineMethodOverride(m, method);
            }
        }
        var value = (Receiver)Activator.CreateInstance(builder.CreateType());
        value.Label = label;
        return value;
    }
}

public class Host
{
    public string FullName { get; set; }
    public bool IsOpen { get { return true; } }
    public Host Solution { get { return this; } }
    public string Version { get { return "17.4"; } }
    public string BuildRecord { get; set; }
    public object GetObject(string name) { Receiver.Calls.Add("GetObject"); throw new Exception(); }
    public void ExecuteCommand(string name) { Receiver.Calls.Add("ExecuteCommand"); throw new Exception(); }
}

static class Goal002aB2Fixture
{
    const string Tree = "TIPC^NexPlc_Core^Fixture";
    const string Private = @"C:\private-host\fixture-private-sid";
    static string scenario;
    static Receiver Library(string label, string version, string vendor)
    {
        return Receiver.Make(label, "ITcPlcLibrary").Put("Name", "Shared").Put("LibraryName", "Shared")
            .Put("Version", version).Put("Distributor", vendor).Put("DisplayName", "Shared, Label, " + version);
    }

    static Receiver References()
    {
        var entries = new ArrayList();
        if (scenario == "hidden")
        {
            var first = Library("first", "1", "A");
            var second = Library("second", "2", "B");
            first.Put("Dependencies", new[] { second });
            second.Put("Dependencies", new[] { first });
            entries.Add(first);
        }
        else if (scenario == "explicit")
        {
            entries.Add(Library("a", "1.0", "A"));
            entries.Add(Library("b", "*", "B"));
            entries.Add(Library("c", "1.0", "A"));
        }
        else if (scenario == "edges")
        {
            entries.Add(Library("self", "1", "A").Put("Name", "NexPlc_Core"));
            entries.Add(Library("foreign", "2", "A").Put("Name", "NexPlc_Process"));
        }
        else if (scenario != "empty" && scenario != "signature")
        {
            var effective = Library("effective", "2.0", "VendorE");
            int count = 0;
            Func<object> read = delegate {
                if (scenario == "current" || scenario == "default" || scenario == "none") return null;
                return ++count == 1 ? effective : Library("changed", "9.0", "Changed");
            };
            var ph = Receiver.Make("ph", "ITcPlcPlaceholderRef",
                scenario == "old" ? "ITcPlcPlaceholderRef" : "ITcPlcPlaceholderRef2");
            ph.Put("Name", "#Alias").Put("PlaceholderName", "Alias").Put("EffectiveResolution", read)
                .Put("CurrentLibrary", scenario == "default" || scenario == "none" ? null : Library("current", "3.0", "VendorC"))
                .Put("DefaultResolution", scenario == "none" ? null : Library("default", "1.0", "VendorD"));
            if (scenario == "throw") ph.Put("DefaultResolution", new Func<object>(() => { throw new Exception(Private); }));
            if (scenario == "old") ph.Values.Remove("DefaultResolution");
            entries.Add(ph);
        }
        var collection = Receiver.Make("collection", "ITcPlcReferences")
            .Put("GetEnumerator", new Func<object>(() => entries.GetEnumerator())).Put("Count", entries.Count);
        var manager = Receiver.Make("manager", "ITcPlcLibraryManager", "ITcSmTreeItem")
            .Put("PathName", Tree + "^References").Put("Repositories", Private)
            .Put("ProduceAllLibrarySignatures", "<signature/>").Put("References", collection);
        if (scenario == "signature") manager.Put("References", null);
        if (scenario == "unreadable") manager.Put("References", new Func<object>(() => { throw new Exception(Private); }));
        return manager;
    }

    static void Set(ComSession s, string name, object value)
    {
        typeof(ComSession).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(s, value);
    }
    static Json.JObj Request(string action, Json.JObj payload)
    {
        return new Json.JObj().Set("action", action).Set("payload", payload);
    }

    static Json.JObj Run(string section)
    {
        var host = new Host { FullName = Environment.GetEnvironmentVariable("TE1000_MCP_SOLUTION_PATH") };
        if (scenario == "record") host.BuildRecord = "Synthetic compiler 8.1";
        var sm = Receiver.Make("sm", "ITcSysManager12", scenario == "unsupported" ? "ITcSysManager12" : "ITcSysManager14")
            .Put("Name", "FixtureSM").Put("ActiveTargetPlatform", "OfflinePlatform")
            .Put("TcVersionFixed", scenario != "free" && scenario != "conflict")
            .Put("PinnedTcVersion", scenario == "free" || scenario == "blank" ? "" : "3.1.4026.12")
            .Put("TypeLibVersion", "3.4").Put("Version", "3.1.4024.1");
        if (scenario == "unsupported") sm.Values.Remove("PinnedTcVersion");
        if (scenario == "fault") sm.Put("PinnedTcVersion", new Func<object>(() => { throw new Exception(Private); }));
        var refs = References();
        var node = Receiver.Make("node", "ITcSmTreeItem").Put("Name", "Fixture")
            .Put("PathName", scenario == "wrong" ? "TIPC^Other^Fixture" : Tree)
            .Put("Guid", Guid.NewGuid()).Put("ItemType", 600);
        var root = Receiver.Make("root", "ITcProjectRoot", "ITcSmTreeItem")
            .Put("Name", "NexPlc_Core").Put("PathName", "TIPC^NexPlc_Core")
            .Put("NestedProject", scenario == "missing" ? null : node);
        if (scenario == "sibling") root.Put("NestedProject", Receiver.Make("other", "ITcSmTreeItem")
            .Put("PathName", "TIPC^Other^Fixture").Put("Name", "Fixture"));
        node.Put("Parent", root);
        Action drift = delegate { };
        sm.Lookup = path => {
            drift();
            if (path == Tree + "^References") return refs;
            if (path == Tree) return node;
            if (path == "TIPC^NexPlc_Core") return root;
            throw new Exception(Private);
        };

        using (var worker = new ComWorker(null, 3000, 100))
        {
            var dispatcher = new Dispatcher(worker);
            var s = worker.Session;
            var p = Process.GetCurrentProcess();
            if (scenario != "cold")
            {
                Set(s, "_dte", host); Set(s, "_sysManager", sm);
                Set(s, "_xaePid", p.Id); Set(s, "_xaeStartTicks", p.StartTime.ToUniversalTime().Ticks);
                Set(s, "_mode", "active"); Set(s, "_progId", "Fixture.NoCOM");
            }
            drift = delegate {
                switch (scenario)
                {
                    case "during": host.FullName += ".other"; break;
                    case "during-pid": Set(s, "_xaeStartTicks", 1L); break;
                    case "during-manager": sm.Put("Name", "Other"); break;
                    case "during-branch": Environment.SetEnvironmentVariable("TE1000_GIT_BRANCH", "changed"); break;
                    case "during-head": Environment.SetEnvironmentVariable("TE1000_GIT_HEAD", "changed"); break;
                }
            };
            var probe = dispatcher.Handle(Request("xae_probe", new Json.JObj())).Obj("result");
            var query = new Json.JObj().Set("sessionRef", probe.Str("sessionRef") ?? "missing")
                .Set("rootId", scenario == "spoof" ? "NexPlc_Process" : "NexPlc_Core").Set("section", section);
            if (scenario == "path") query["path"] = Private;
            if (scenario == "pid") Set(s, "_xaeStartTicks", 1L);
            if (scenario == "solution") host.FullName += ".other";
            if (scenario == "manager") sm.Put("Name", "Other");
            if (scenario == "head" || scenario == "branch")
                Environment.SetEnvironmentVariable("TE1000_GIT_" + scenario.ToUpperInvariant(), "changed");
            var request = Request("xae_inspect", query);
            Json.JObj reply;
            if (scenario == "busy")
            {
                var entered = new ManualResetEventSlim();
                var release = new ManualResetEventSlim();
                Func<Json.JObj> job = () => { entered.Set(); release.Wait(2500); return new Json.JObj(); };
                var thread = new Thread(() => typeof(ComWorker).GetMethod("Run", BindingFlags.Instance |
                    BindingFlags.NonPublic).Invoke(worker, new object[] { job, 3000 }));
                thread.Start();
                try {
                    if (!entered.Wait(1500)) throw new Exception("STA not occupied");
                    reply = dispatcher.Handle(request);
                } finally { release.Set(); thread.Join(); }
            }
            else reply = dispatcher.Handle(request);
            return new Json.JObj().Set("probe", probe.Str("status")).Set("reply", reply)
                .Set("calls", Receiver.Calls).Set("opens", s.Info()["solutionOpenCount"]);
        }
    }

    public static void Main(string[] args)
    {
        if (Environment.GetEnvironmentVariable("TE1000_PROGID") != "Fixture.NoCOM" ||
            !File.Exists("offline.marker")) throw new Exception("Offline fixture required");
        scenario = args[0];
        Console.WriteLine(Json.Write(Run(args[1])));
    }
}
