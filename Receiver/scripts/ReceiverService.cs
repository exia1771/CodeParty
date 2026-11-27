using System;
using System.Diagnostics;
using System.IO;
using System.ServiceProcess;

// The SCM requires a service entry point. Node receives stop/shutdown on stdin
// and the supervisor drains its worker before this host reports Stopped.
sealed class ReceiverService : ServiceBase
{
    readonly string node, manager, root, target;
    Process child;

    ReceiverService(string[] args)
    {
        ServiceName = args[0];
        node = args[1];
        manager = args[2];
        root = args[3];
        target = args[4];
        CanShutdown = true;
        AutoLog = false;
    }

    // All arguments are validated Windows paths or receiver names (no quotes).
    static string Quote(string value)
    {
        return "\"" + value + new string('\\', value.Length - value.TrimEnd('\\').Length) + "\"";
    }

    protected override void OnStart(string[] args)
    {
        var info = new ProcessStartInfo(node, Quote(manager) + " --root " + Quote(root) + " " + target + " run-service");
        info.UseShellExecute = false;
        info.RedirectStandardInput = true;
        info.RedirectStandardOutput = true;
        info.CreateNoWindow = true;
        info.WorkingDirectory = Path.GetDirectoryName(manager);
        child = Process.Start(info);
        var ready = child.StandardOutput.ReadLineAsync();
        if (!ready.Wait(10000) || ready.Result != "ready")
        {
            child.StandardInput.Close();
            if (!child.WaitForExit(2000)) child.Kill();
            throw new IOException("Receiver could not start. Check service account access to Node, the repository and receiver data.");
        }
        child.Exited += delegate { if (!stopping) Stop(); };
        child.EnableRaisingEvents = true;
    }

    volatile bool stopping;

    protected override void OnStop()
    {
        stopping = true;
        if (child == null || child.HasExited) return;
        RequestAdditionalTime(25000);
        // EOF is also delivered if the host unexpectedly exits.
        child.StandardInput.Close();
        if (!child.WaitForExit(20000))
        {
            var kill = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "taskkill.exe"),
                "/PID " + child.Id + " /T /F");
            kill.UseShellExecute = false;
            kill.CreateNoWindow = true;
            using (var cleanup = Process.Start(kill)) cleanup.WaitForExit(4000);
        }
    }

    protected override void OnShutdown() { OnStop(); }
    static void Main(string[] args)
    {
        if (args.Length != 5) throw new ArgumentException("Invalid receiver service arguments");
        ServiceBase.Run(new ReceiverService(args));
    }
}
