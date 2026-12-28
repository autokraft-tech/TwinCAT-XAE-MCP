using System;
using System.Reflection;
using Te1000Daemon;

// Examines the actual daemon builder without acquiring DTE or opening XAE.
internal static class ObjectCreationTests
{
    public static int Main()
    {
        var type = typeof(ComWorker).Assembly.GetType("Te1000Daemon.PlcPouActions", true);
        var builder = type.GetMethod("BuildVInfo", BindingFlags.Static | BindingFlags.NonPublic);
        foreach (string declaration in new string[] { null, "TYPE T_Disabled : DINT;\nEND_TYPE\n" })
        {
            bool rejected = false;
            try { builder.Invoke(null, new object[] { 623, 1, null, null, null, declaration }); }
            catch (TargetInvocationException ex) { rejected = ex.InnerException is BridgeException; }
            if (!rejected) throw new Exception("ALIAS must be rejected by the internal builder before COM.");
        }
        var read = type.GetMethod("AssertTextReadable", BindingFlags.Static | BindingFlags.NonPublic);
        foreach (int marker in new[] { 654, 655 })
            foreach (bool implementation in new[] { true, false })
            {
                try { read.Invoke(null, new object[] { marker, implementation }); }
                catch (TargetInvocationException ex) { if (ex.InnerException is BridgeException) continue; throw; }
                throw new Exception("Interface accessor marker was readable.");
            }
        read.Invoke(null, new object[] { 612, false });
        read.Invoke(null, new object[] { 613, true });
        var verify = typeof(ComSession).GetMethod("VerifyLostReadOnly", BindingFlags.Static | BindingFlags.NonPublic);
        var identity = typeof(ComWorker).Assembly.GetType("Te1000Daemon.LifecycleIdentity", true);
        var pipe = identity.GetField("PipeName", BindingFlags.Static | BindingFlags.NonPublic);
        string lease = System.IO.Path.GetTempFileName();
        try
        {
            Environment.SetEnvironmentVariable("TE1000_MCP_SOLUTION_PATH", System.IO.Path.Combine(lease + ".fixture", "test.sln"));
            Environment.SetEnvironmentVariable("TE1000_WRITE_SOLUTION_PATH", null);
            Environment.SetEnvironmentVariable("TE1000_GIT_WORKFLOW", null);
            Environment.SetEnvironmentVariable("TE1000_WRITE_ROOTS", null);
            pipe.SetValue(null, "nexplc-readonly-fixture");
            string hash = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
            var fields = new string[] { "", "", "", "", "", "", "owned" };
            object[] args = { lease, fields, Int32.MaxValue, 1L, hash };
            verify.Invoke(null, args);
            foreach (string test in new[] { "digest", "live", "pending", "write", "dev" })
            {
                args[2] = test == "live" ? System.Diagnostics.Process.GetCurrentProcess().Id : Int32.MaxValue;
                args[4] = test == "digest" ? "wrong" : hash;
                fields[6] = test == "pending" ? "pending" : "owned";
                Environment.SetEnvironmentVariable("TE1000_WRITE_ROOTS", test == "write" ? "FB_Test" : null);
                pipe.SetValue(null, test == "dev" ? "nexplc-p4-dev-test" : "nexplc-readonly-fixture");
                try { verify.Invoke(null, args); }
                catch (TargetInvocationException ex) { if (ex.InnerException is BridgeException) continue; throw; }
                throw new Exception("Lost lease should be refused: " + test);
            }
        }
        finally { System.IO.File.Delete(lease); }
        var fb = builder.Invoke(null, new object[] { 604, 1, null, null, null, null }) as object[];
        if (fb == null || fb.Length != 1 || (int)fb[0] != 1) throw new Exception("FB creation language regression.");
        Console.WriteLine("object creation checks passed (ALIAS builder rejected; FB language preserved; no COM)");
        return 0;
    }
}
