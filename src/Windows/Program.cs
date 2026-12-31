using System.ServiceProcess;
using Companion.Updater;

if (args is not [string mode, string folder] || !Path.IsPathFullyQualified(folder)
    || mode is not ("--console" or "--service"))
{
    Console.Error.WriteLine("Usage: Companion.VmWorker (--console|--service) ABSOLUTE_PRACTICE_FOLDER");
    return 2;
}
try
{
    var job = new Coordinator(folder);
    if (mode == "--console")
    {
        var receipt = job.Run();
        Console.WriteLine($"{receipt.OperationId:D} | Practice only | {receipt.Status}");
        return receipt.Status == "Verified" ? 0 : 3;
    }
    using var worker = new PracticeWorker(job);
    ServiceBase.Run(worker);
    return worker.ExitCode;
}
catch (Exception e)
{
    Console.Error.WriteLine("Held: " + e.Message);
    return 1;
}

// A one-job, on-demand Windows host. No listener, arbitrary command, install or restart mechanism.
internal sealed class PracticeWorker : ServiceBase
{
    private readonly Coordinator job;
    internal PracticeWorker(Coordinator job)
    {
        this.job = job;
        ServiceName = "CompanionPracticeWorker";
        AutoLog = false;
        CanStop = false;
    }

    protected override void OnStart(string[] args)
    {
        if (args.Length != 0) throw new ArgumentException("No service control arguments accepted.");
        _ = Task.Run(() =>
        {
            try { ExitCode = job.Run().Status == "Verified" ? 0 : 3; }
            catch (Exception) { ExitCode = 1; }
            finally { Stop(); }
        });
    }
}
