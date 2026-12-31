using System.ServiceProcess;
using Companion.Protocol;
using Companion.Updater;

if (args is ["--check", string folder] && Path.IsPathFullyQualified(folder))
{
    try
    {
        var result = ReceiverHost.Refresh(folder);
        Console.WriteLine(System.Text.Encoding.UTF8.GetString(Wire.Write(result)));
        return result.Observation.Status == "Held" ? 3 : 0;
    }
    catch (Exception)
    {
        Console.Error.WriteLine("Could not record the check.");
        return 1;
    }
}

if (args is not ["--service"])
{
    Console.Error.WriteLine("Usage: Companion.VmReceiver --service | --check ABSOLUTE_FOLDER");
    return 2;
}

using var receiver = new ReceiverService();
ServiceBase.Run(receiver);
return receiver.ExitCode;

internal sealed class ReceiverService : ServiceBase
{
    private readonly string root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PCMRPCompanionVmUpdater");
    private readonly object gate = new();
    private Task? check;
    private bool stopping;

    internal ReceiverService()
    {
        ServiceName = "PCMRPCompanionVmUpdater";
        AutoLog = false;
        CanStop = true;
    }

    protected override void OnStart(string[] args)
    {
        if (args.Length != 0) throw new ArgumentException("Service arguments are not accepted.");
        StartCheck();
    }

    // A local service control requests a fresh comparison. No timers, listeners or job execution.
    protected override void OnCustomCommand(int command)
    {
        if (command == 128) StartCheck();
    }

    private void StartCheck()
    {
        lock (gate)
        {
            if (stopping || check is { IsCompleted: false }) return;
            check = Task.Run(() =>
            {
                try { ReceiverHost.Refresh(root); }
                catch (Exception)
                {
                    // Never leave a running service advertising an old result after a write failure.
                    Environment.Exit(1);
                }
            });
        }
    }

    protected override void OnStop()
    {
        Task? running;
        lock (gate)
        {
            stopping = true;
            running = check;
        }
        if (running is null) return;
        while (!running.Wait(1000)) RequestAdditionalTime(10000);
    }
}
