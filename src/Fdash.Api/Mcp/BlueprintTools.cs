using System.ComponentModel;
using ModelContextProtocol.Server;

namespace Fdash.Api.Mcp;

/// <summary>Zugriff auf die Bloecke, die der Benutzer im Blueprint-Fenster gemeldet hat.</summary>
[McpServerToolType]
public static class BlueprintTools {

    [McpServerTool(Name = "get_blueprint_reports")]
    [Description("Vom Benutzer gemeldete Blueprints, deren Anordnung nicht ueberzeugt. Ohne id die Liste mit Notiz, "
        + "mit id alle Einstellungen, das Ergebnis samt Fehlversuchen und der Blueprint-String. "
        + "Neu rechnen mit denselben Einstellungen: POST /api/supply-chain/blueprint/saved/{id}/replan.")]
    public static async Task<string> GetBlueprintReports(SavedBlueprints saved,
            [Description("Nummer der Meldung, leer = Liste")] int? id = null) {
        if(id == null) return ToolResponse.Ok(new { reports = await saved.ListAsync(SavedBlueprints.Report) });
        SavedBlueprintDetails? report = await saved.GetAsync(id.Value);
        return report?.Kind == SavedBlueprints.Report ? ToolResponse.Ok(report) : ToolResponse.Error($"Keine Meldung mit der Nummer {id}.");
    }
}
