namespace Fdash.Api.BlockTest;

/// <summary>
/// Testlauf fuer erzeugte Bloecke. Ohne Angaben findet er Factorio und die Mods ueber den Abschnitt Icons, dort
/// stehen beide Pfade schon.
/// </summary>
public sealed class BlockTestOptions {
    public bool Enabled { get; set; } = true;

    /// <summary>factorio.exe; leer = bin/x64 neben Icons:FactorioDataPath.</summary>
    public string? FactorioPath { get; set; }

    /// <summary>Mods des Spielstands; leer = Icons:ModsPath.</summary>
    public string? ModsPath { get; set; }

    /// <summary>
    /// Danach ist auf jeden Fall Schluss, Laden der Mods eingerechnet. Hat die Messung schon begonnen, zaehlt der Zwischenstand.
    /// </summary>
    public int TimeLimitSeconds { get; set; } = 300;
}
