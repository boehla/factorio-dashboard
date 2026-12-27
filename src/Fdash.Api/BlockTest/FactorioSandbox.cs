using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Fdash.Api.BlockTest;

/// <summary>
/// Eine Factorio-Instanz in ihrem eigenen Ordner. Spielstand, Mods und Einstellungen des richtigen Spiels fasst sie
/// nicht an. Mit <see cref="Dispose"/> verschwinden Prozess und Ordner wieder; was ein abgestuerztes Dashboard
/// zurueckgelassen hat, raeumt <see cref="Sweep"/> weg.
/// </summary>
internal sealed class FactorioSandbox : IDisposable {
    private const string ownerFile = "owner.json";
    private const string helperMod = "fdash-lab";
    private const string scenario = "block";

    private readonly string factorio;
    private readonly Queue<string> output = new Queue<string>();
    private readonly object gate = new object();
    private KillOnCloseJob? job;
    private Process? process;
    private bool disposed;

    /// <summary>Alle Testordner liegen hier, damit sie auch ein anderes Dashboard wiederfindet.</summary>
    internal static string Root { get; set; } = Path.Combine(Path.GetTempPath(), "fdash-block-test");

    public string Folder { get; }
    /// <summary>Hierhin gehoert das Szenario.</summary>
    public string ScenarioFolder => Path.Combine(modsFolder, helperMod, "scenarios", scenario);
    public string ScriptOutput => Path.Combine(Folder, "write", "script-output");
    /// <summary>Nach <see cref="Dispose"/>: Prozess beendet und Ordner geloescht.</summary>
    public bool Clean { get; private set; }

    private string modsFolder => Path.Combine(Folder, "mods");
    private string configFile => Path.Combine(Folder, "config.ini");

    /// <param name="mods">Ordner mit den Mods des Spielstands; er wird nur gelesen.</param>
    public FactorioSandbox(string factorio, string mods) {
        this.factorio = factorio;
        Folder = Path.Combine(Root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Folder);
        try {
            writeOwner();
            prepareMods(mods);
            string data = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(factorio)!, "..", "..", "data"));
            File.WriteAllText(configFile, string.Join('\n', "[path]", $"read-data={forConfig(data)}", $"write-data={forConfig(Path.Combine(Folder, "write"))}",
                "[general]", "locale=en", "[other]", "check-updates=false", "enable-steam-networking=false", ""));
        } catch {
            Dispose();
            throw;
        }
    }

    public bool Exited => process?.HasExited ?? true;

    /// <summary>Die letzten Zeilen, die Factorio ausgegeben hat.</summary>
    public string[] Output {
        get {
            lock(output) return output.ToArray();
        }
    }

    /// <param name="maxTicks">Nach so vielen Ticks beendet sich Factorio auch von selbst.</param>
    public void Start(int maxTicks) {
        ProcessStartInfo info = new ProcessStartInfo(factorio) {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Folder
        };
        foreach(string arg in new[] { "--config", configFile, "--mod-directory", modsFolder, "--test-scenario", $"{helperMod}/{scenario}", "--test-ticks", maxTicks.ToString() }) {
            info.ArgumentList.Add(arg);
        }
        // Dispose kann aus einem anderen Thread kommen, wenn das Fenster des Dashboards geschlossen wird.
        lock(gate) {
            if(disposed) throw new OperationCanceledException();
            if(OperatingSystem.IsWindows()) job = new KillOnCloseJob();
            process = Process.Start(info) ?? throw new InvalidOperationException("Factorio did not start");
            if(OperatingSystem.IsWindows()) job!.Add(process);
        }
        writeOwner();
        // Der Test darf das laufende Spiel nicht ausbremsen.
        try { process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
        process.OutputDataReceived += (_, e) => remember(e.Data);
        process.ErrorDataReceived += (_, e) => remember(e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
    }

    public void Dispose() {
        lock(gate) {
            if(disposed) return;
            disposed = true;
            if(process != null) kill(process);
            if(OperatingSystem.IsWindows()) job?.Dispose();
            process?.Dispose();
            Clean = delete(Folder);
            deleteEmptyRoot();
        }
    }

    /// <summary>
    /// Beendet Testinstanzen und loescht Testordner, deren Dashboard es nicht mehr gibt. Laeuft beim Start und vor jedem Test.
    /// </summary>
    /// <returns>Anzahl der entfernten Ordner.</returns>
    public static int Sweep(ILogger log) {
        if(!Directory.Exists(Root)) return 0;
        int removed = 0;
        foreach(string folder in Directory.GetDirectories(Root)) {
            try {
                Owner? owner = readOwner(folder);
                // Ohne Vermerk: entweder gerade im Entstehen oder beim Loeschen haengen geblieben.
                if(owner == null && DateTime.UtcNow - Directory.GetCreationTimeUtc(folder) < TimeSpan.FromMinutes(1)) continue;
                using(Process? dashboard = find(owner?.Dashboard)) {
                    if(dashboard != null && dashboard.Id != Environment.ProcessId) continue;
                }
                using(Process? left = find(owner?.Factorio)) {
                    if(left != null) {
                        log.LogWarning("Stopping a leftover test instance of Factorio (process {Pid})", left.Id);
                        kill(left);
                    }
                }
                if(delete(folder)) removed++;
                else log.LogWarning("Could not delete the test folder {Folder}, trying again next time", folder);
            } catch(Exception ex) {
                log.LogWarning(ex, "Could not clean up the test folder {Folder}", folder);
            }
        }
        deleteEmptyRoot();
        if(removed > 0) log.LogInformation("Removed {Count} leftover block test folder(s)", removed);
        return removed;
    }

    private void remember(string? line) {
        if(line == null) return;
        lock(output) {
            output.Enqueue(line);
            if(output.Count > 40) output.Dequeue();
        }
    }

    // ------------------------------------------------------------------ Mods

    private void prepareMods(string source) {
        Directory.CreateDirectory(ScenarioFolder);
        File.WriteAllText(Path.Combine(modsFolder, helperMod, "info.json"), JsonSerializer.Serialize(new {
            name = helperMod, version = "0.0.1", title = helperMod, author = "fdash", factorio_version = gameVersion(source), dependencies = new[] { "base" }
        }));
        foreach(string file in Directory.GetFiles(source, "*.zip")) link(file, Path.Combine(modsFolder, Path.GetFileName(file)));
        foreach(string folder in Directory.GetDirectories(source)) {
            if(!File.Exists(Path.Combine(folder, "info.json"))) continue;
            foreach(string file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories)) {
                string target = Path.Combine(modsFolder, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                link(file, target);
            }
        }
        string settings = Path.Combine(source, "mod-settings.dat"), list = Path.Combine(source, "mod-list.json");
        if(File.Exists(settings)) copy(settings, Path.Combine(modsFolder, "mod-settings.dat"));

        JsonObject mods = File.Exists(list) ? JsonNode.Parse(File.ReadAllText(list))!.AsObject() : new JsonObject { ["mods"] = new JsonArray() };
        JsonArray entries = mods["mods"]!.AsArray();
        foreach(JsonNode? entry in entries) {
            // Im Test gibt es nichts zu melden.
            if((string?)entry?["name"] == "fdash-exporter") entry!["enabled"] = false;
        }
        entries.Add(new JsonObject { ["name"] = helperMod, ["enabled"] = true });
        File.WriteAllText(Path.Combine(modsFolder, "mod-list.json"), mods.ToJsonString());
    }

    /// <summary>Ein Mod laedt nur, wenn seine factorio_version zum Spiel passt; die steht im base-Mod.</summary>
    private string gameVersion(string mods) {
        string info = Path.Combine(Path.GetDirectoryName(factorio)!, "..", "..", "data", "base", "info.json");
        string? version = File.Exists(info) ? (string?)JsonNode.Parse(File.ReadAllText(info))?["version"] : null;
        return version == null ? "2.1" : string.Join('.', version.Split('.').Take(2));
    }

    /// <summary>
    /// Verweis statt Kopie, ein grosses Modpack hat ueber ein Gigabyte. Beim Loeschen verschwindet nur der Verweis.
    /// </summary>
    private static void link(string source, string target) {
        // Einen Verweis auf eine schreibgeschuetzte Datei bekaeme man nicht mehr weg, ohne das Original zu aendern.
        bool locked = (File.GetAttributes(source) & FileAttributes.ReadOnly) != 0;
        if(!locked && OperatingSystem.IsWindows() && CreateHardLink(target, source, IntPtr.Zero)) return;
        copy(source, target);
    }

    private static void copy(string source, string target) {
        File.Copy(source, target);
        File.SetAttributes(target, FileAttributes.Normal);
    }

    private static string forConfig(string path) => Path.GetFullPath(path).Replace('\\', '/');

    // --------------------------------------------------------- Wem gehoert was

    private sealed record ProcessMark(int Pid, long Started);

    private sealed record Owner(ProcessMark Dashboard, ProcessMark? Factorio);

    private void writeOwner() {
        using(Process self = Process.GetCurrentProcess()) {
            File.WriteAllText(Path.Combine(Folder, ownerFile), JsonSerializer.Serialize(new Owner(mark(self)!, process == null ? null : mark(process))));
        }
    }

    private static Owner? readOwner(string folder) {
        try { return JsonSerializer.Deserialize<Owner>(File.ReadAllText(Path.Combine(folder, ownerFile))); } catch { return null; }
    }

    private static ProcessMark? mark(Process p) {
        try { return new ProcessMark(p.Id, p.StartTime.ToUniversalTime().Ticks); } catch { return null; }
    }

    /// <summary>Der Prozess, falls es ihn noch gibt. Windows vergibt Nummern neu, deshalb muss auch der Startzeitpunkt stimmen.</summary>
    private static Process? find(ProcessMark? wanted) {
        if(wanted == null) return null;
        Process? found = null;
        try {
            found = Process.GetProcessById(wanted.Pid);
            if(!found.HasExited && Math.Abs(mark(found)!.Started - wanted.Started) < TimeSpan.TicksPerSecond) return found;
        } catch { }
        found?.Dispose();
        return null;
    }

    private static void kill(Process p) {
        try {
            if(!p.HasExited) p.Kill(true);
            p.WaitForExit(5000);
        } catch { }
    }

    /// <summary>Direkt nach dem Ende eines Prozesses haelt Windows oder ein Virenscanner Dateien manchmal noch kurz fest.</summary>
    private static bool delete(string folder) {
        for(int attempt = 0; attempt < 20; attempt++) {
            try {
                if(Directory.Exists(folder)) Directory.Delete(folder, true);
                return true;
            } catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {
                Thread.Sleep(100);
            }
        }
        return !Directory.Exists(folder);
    }

    private static void deleteEmptyRoot() {
        // Ohne recursive: Liegt noch ein Test darin, auch der eines anderen Dashboards, bleibt der Ordner stehen.
        try { Directory.Delete(Root); } catch { }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string link, string existing, IntPtr attributes);
}
