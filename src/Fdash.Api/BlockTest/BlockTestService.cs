using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Fdash.Analysis.Blueprints;
using Fdash.Analysis.Blueprints.Testing;
using Fdash.Collector;
using Microsoft.Extensions.Options;

namespace Fdash.Api.BlockTest;

/// <summary>Stand des laufenden oder letzten Tests, wie ihn die Oberflaeche abfragt.</summary>
public sealed record BlockTestStatus {
    public string BlueprintId { get; init; } = "";
    public string Label { get; init; } = "";
    /// <summary>loading | running | done | cancelled | failed. Ab done ist auch aufgeraeumt.</summary>
    public string State { get; init; } = BlockTestService.Loading;
    /// <summary>Bei failed: timeout | crashed | error.</summary>
    public string? Error { get; init; }
    /// <summary>Letzte Ausgabe von Factorio, wenn es nicht geklappt hat.</summary>
    public string? Output { get; init; }
    public int Seconds { get; init; }
    public int LimitSeconds { get; init; }
    /// <summary>So lange misst der Test nach dem Einlaufen, in Spielminuten.</summary>
    public double MeasureMinutes { get; init; }
    /// <summary>Das Zeitlimit kam dazwischen, der Bericht ist nur ein Zwischenstand.</summary>
    public bool CutShort { get; init; }
    /// <summary>False: Der Testordner liess sich nicht loeschen, beim naechsten Start gibt es einen neuen Versuch.</summary>
    public bool CleanedUp { get; init; } = true;
    public BlockTestReport? Report { get; init; }
}

/// <summary>
/// Baut einen Block des Planners in einer eigenen Factorio-Instanz auf und misst ihn. Es laeuft immer nur ein Test.
///
/// Damit nichts zurueckbleibt, gibt es mehrere Netze: Der Test beendet sich nach dem Messen selbst, spaetestens nach
/// dem Zeitlimit beendet ihn das Dashboard, und stirbt das Dashboard, nimmt Windows die Instanz mit
/// (<see cref="KillOnCloseJob"/>). Einen dann noch liegenden Ordner raeumt der naechste Start weg.
/// </summary>
public sealed class BlockTestService : IHostedService {
    internal const string Loading = "loading", Running = "running", Done = "done", Cancelled = "cancelled", Failed = "failed";

    private readonly BlockTestOptions options;
    private readonly IconOptions paths;
    private readonly ILogger<BlockTestService> log;
    private readonly object gate = new object();
    private BlockTestStatus? status;
    private CancellationTokenSource? cancel;
    private Task work = Task.CompletedTask;
    private FactorioSandbox? sandbox;
    private PosixSignalRegistration? windowClosed;

    public BlockTestService(IOptions<BlockTestOptions> options, IOptions<IconOptions> paths, ILogger<BlockTestService> log) {
        this.options = options.Value;
        this.paths = paths.Value;
        this.log = log;
    }

    public BlockTestStatus? Status {
        get {
            lock(gate) return status;
        }
    }

    /// <summary>Warum es hier keinen Testlauf gibt: disabled | no_factorio | no_mods; null = es gibt ihn.</summary>
    public string? Unavailable => !options.Enabled ? "disabled" : factorio() == null ? "no_factorio" : modsFolder() == null ? "no_mods" : null;

    public Task StartAsync(CancellationToken ct) {
        // Wer das Fenster des Dashboards schliesst, bekommt von .NET kein geordnetes Ende. Die paar Sekunden, die
        // Windows dann noch laesst, reichen aber zum Aufraeumen.
        windowClosed = PosixSignalRegistration.Create(PosixSignal.SIGHUP, _ => sandbox?.Dispose());
        if(options.Enabled) _ = Task.Run(() => FactorioSandbox.Sweep(log), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct) {
        await CancelAsync();
        windowClosed?.Dispose();
    }

    /// <summary>Startet einen Test, wenn gerade keiner laeuft.</summary>
    /// <param name="technologies">Forschungsstand des Saves, null = alles erforscht.</param>
    public bool TryStart(StationBlockPlan plan, IReadOnlySet<string>? technologies) {
        BlockTestJob job = new BlockTestJob(plan, technologies);
        lock(gate) {
            if(!work.IsCompleted) return false;
            cancel?.Dispose();
            cancel = new CancellationTokenSource();
            CancellationToken token = cancel.Token;
            status = new BlockTestStatus {
                BlueprintId = plan.BlueprintId!, Label = plan.Label, LimitSeconds = options.TimeLimitSeconds, MeasureMinutes = job.MeasureMinutes
            };
            work = Task.Run(() => runAsync(plan, job, token), CancellationToken.None);
        }
        return true;
    }

    /// <summary>Bricht den laufenden Test ab und kommt zurueck, wenn aufgeraeumt ist.</summary>
    public async Task CancelAsync() {
        Task running;
        lock(gate) {
            running = work;
            if(!running.IsCompleted) cancel?.Cancel();
        }
        await running;
    }

    private async Task runAsync(StationBlockPlan plan, BlockTestJob job, CancellationToken ct) {
        Stopwatch watch = Stopwatch.StartNew();
        BlockTestStatus last = Status!;
        FactorioSandbox? box = null;
        try {
            FactorioSandbox.Sweep(log);
            box = sandbox = new FactorioSandbox(factorio()!, modsFolder()!);
            job.WriteTo(box.ScenarioFolder);
            ct.ThrowIfCancellationRequested();
            box.Start(job.MaxTicks);
            last = await watchAsync(plan, box, last, watch, ct);
        } catch(OperationCanceledException) {
            last = last with { State = Cancelled };
        } catch(Exception ex) {
            log.LogWarning(ex, "The block test failed");
            last = last with { State = Failed, Error = "error", Output = ex.Message };
        } finally {
            box?.Dispose();
            sandbox = null;
        }
        // Erst jetzt melden: "fertig" heisst auch, dass nichts mehr laeuft.
        bool clean = box?.Clean ?? true;
        if(!clean) log.LogWarning("The test folder {Folder} could not be deleted yet", box!.Folder);
        publish(last with { Seconds = (int)watch.Elapsed.TotalSeconds, CleanedUp = clean });
    }

    private async Task<BlockTestStatus> watchAsync(StationBlockPlan plan, FactorioSandbox box, BlockTestStatus last, Stopwatch watch, CancellationToken ct) {
        TimeSpan limit = TimeSpan.FromSeconds(options.TimeLimitSeconds);
        while(true) {
            await Task.Delay(500, ct);
            // Vor dem Lesen fragen: Was der Prozess vor seinem Ende geschrieben hat, ist dann sicher da.
            bool exited = box.Exited;
            BlockTestReport? result = read(plan, box, "result.json");
            if(result != null) return last with { State = Done, Report = result };
            BlockTestReport? progress = read(plan, box, "progress.json");
            if(progress != null) last = last with { State = Running, Report = progress };
            if(exited) return last with { State = Failed, Error = "crashed", Report = null, Output = string.Join('\n', box.Output.Where(l => l.Contains("rror")).DefaultIfEmpty(box.Output.LastOrDefault() ?? "").TakeLast(5)) };
            if(watch.Elapsed > limit) {
                return last.Report is { Phase: "measure", Minutes: > 0.5 } ? last with { State = Done, CutShort = true } : last with { State = Failed, Error = "timeout" };
            }
            publish(last with { Seconds = (int)watch.Elapsed.TotalSeconds });
        }
    }

    /// <summary>Null, solange es die Datei nicht gibt oder das Spiel sie gerade schreibt.</summary>
    private static BlockTestReport? read(StationBlockPlan plan, FactorioSandbox box, string file) {
        string path = Path.Combine(box.ScriptOutput, file);
        try {
            if(!File.Exists(path)) return null;
            using(FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
                using(JsonDocument doc = JsonDocument.Parse(stream)) {
                    return BlockTestReport.Read(plan, doc.RootElement);
                }
            }
        } catch(Exception ex) when(ex is IOException or JsonException) {
            return null;
        }
    }

    private void publish(BlockTestStatus now) {
        lock(gate) status = now;
    }

    private string? factorio() {
        string? path = expand(options.FactorioPath);
        if(path != null) return File.Exists(path) ? Path.GetFullPath(path) : null;
        string? data = expand(paths.FactorioDataPath);
        if(data == null) return null;
        path = Path.GetFullPath(Path.Combine(data, "..", "bin", "x64", OperatingSystem.IsWindows() ? "factorio.exe" : "factorio"));
        return File.Exists(path) ? path : null;
    }

    private string? modsFolder() {
        string? path = expand(options.ModsPath) ?? expand(paths.ModsPath);
        return path != null && Directory.Exists(path) ? Path.GetFullPath(path) : null;
    }

    private static string? expand(string? path) => string.IsNullOrWhiteSpace(path) ? null : Environment.ExpandEnvironmentVariables(path);
}
