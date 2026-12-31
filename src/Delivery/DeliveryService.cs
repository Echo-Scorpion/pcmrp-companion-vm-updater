using System.Runtime.Versioning;
using System.Security.Principal;
using System.ServiceProcess;
using Companion.Protocol;

namespace Companion.Delivery;

[SupportedOSPlatform("windows")]
internal sealed class DeliveryService : ServiceBase
{
    private const string Name = "PCMRPCompanionDelivery";
    private readonly object gate = new();
    private CancellationTokenSource? cancellation;
    private Task? task;
    private bool stopping;

    internal static int Host()
    {
        using var service = new DeliveryService();
        Run(service);
        return service.ExitCode;
    }

    private DeliveryService()
    {
        ServiceName = Name;
        CanStop = true;
        AutoLog = false;
    }

    protected override void OnStart(string[] args)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var expected = new NTAccount("NT SERVICE", Name).Translate(typeof(SecurityIdentifier));
        Wire.Require(args.Length == 0 && identity.User == (SecurityIdentifier)expected
            && !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator),
            "Use the dedicated service identity.");
        Refresh();
    }

    protected override void OnCustomCommand(int command)
    {
        if (command == 128) Refresh();
    }

    private void Refresh()
    {
        lock (gate)
        {
            if (stopping || task is { IsCompleted: false }) return;
            cancellation?.Dispose();
            cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(15));
            var token = cancellation.Token;
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), Name);
            task = Task.Run(async () =>
            {
                try { await ConnectionWorker.RefreshAsync(root, Program.CheckAsync, token); }
                catch (Exception)
                {
                    // No valid status can be recorded. An old receipt must never appear current.
                    Environment.Exit(1);
                }
            });
        }
    }

    protected override void OnStop()
    {
        Task? pending;
        lock (gate)
        {
            stopping = true;
            cancellation?.Cancel();
            pending = task;
        }
        if (pending != null)
            while (!pending.Wait(1000)) RequestAdditionalTime(10000);
        cancellation?.Dispose();
    }
}
