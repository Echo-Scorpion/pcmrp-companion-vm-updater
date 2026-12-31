using System.Text.Json;
using Companion.Protocol;
using Companion.Updater;

const string help = """
    Companion VM Updater - offline verification and isolated practice
      inspect PROFILE                      verify retained signed payloads (read-only)
      preflight POLICY INBOX               check baseline, signatures and receipts (read-only)
      cache-check POLICY CACHE CANDIDATE_SHA STABLE_SHA SETUP_SHA   verify inert files only
      distribution POLICY TARGET PROCEDURE INBOX   check linked order and distribution (read-only)
      incident JOURNAL                     read an interrupted claim without retrying
      new-demo NEW_FOLDER [unchanged]      create inert inputs and a disposable target
      run FOLDER [Backup|Service|Login|Setup|Workstation]
      status FOLDER                        show existing receipt without advancing
      reconcile FOLDER                     check recorded effects after interruption
    run and reconcile require a practice folder. No live connector is enabled.
    """;

try
{
    object output;
    switch (args)
    {
        case [] or ["-h"] or ["--help"]:
            Console.WriteLine(help);
            return 0;
        case ["inspect", var profile]:
            output = ReviewInput.InspectProfile(profile);
            break;
        case ["preflight", var policy, var inbox]:
            output = Receiver.Check(policy, inbox);
            break;
        case ["cache-check", var hostPolicy, var cache, var candidateHash, var stableHash, var setupHash]:
            output = CacheCheck.Review(hostPolicy, cache, candidateHash, stableHash, setupHash);
            break;
        case ["incident", var journal]:
            output = Incident.Inspect(journal);
            break;
        case ["distribution", var local, var target, var procedure, var bundle]:
            output = Distribution.Check(local, target, procedure, bundle);
            break;
        case ["new-demo", var path]:
            output = new { PracticeFolder = Practice.Create(path, true) };
            break;
        case ["new-demo", var dir, "unchanged"]:
            output = new { PracticeFolder = Practice.Create(dir, false) };
            break;
        case ["run", var root]:
            output = new Coordinator(root).Run();
            break;
        case ["run", var folder, var fault] when Enum.GetNames<Fault>().Contains(fault):
            output = new Coordinator(folder).Run(Enum.Parse<Fault>(fault));
            break;
        case ["status", var statusFolder]:
            output = new Coordinator(statusFolder).Status();
            break;
        case ["reconcile", var unfinished]:
            output = new Coordinator(unfinished).Run(reconcile: true);
            break;
        default:
            Console.Error.WriteLine(help);
            return 2;
    }
    Console.WriteLine(JsonSerializer.Serialize(output, new JsonSerializerOptions { WriteIndented = true }));
    return output is Receipt { Status: not "Verified" } && args[0] != "status" ? 3 : 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Held: {ex.Message}");
    return 1;
}
