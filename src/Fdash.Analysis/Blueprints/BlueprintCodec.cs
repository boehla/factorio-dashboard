using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Fdash.Analysis.Blueprints;

/// <summary>Blueprint-Strings: eine Versionsziffer, dahinter Base64 von zlib-gepacktem JSON.</summary>
public static class BlueprintCodec {
    private static readonly JsonSerializerOptions options = new JsonSerializerOptions {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string Encode(JsonObject blueprint) {
        byte[] json = Encoding.UTF8.GetBytes(blueprint.ToJsonString(options));
        using(MemoryStream packed = new MemoryStream()) {
            using(ZLibStream zlib = new ZLibStream(packed, CompressionLevel.SmallestSize, true)) {
                zlib.Write(json);
            }
            return "0" + Convert.ToBase64String(packed.ToArray());
        }
    }

    public static JsonObject Decode(string text) {
        text = text.Trim();
        if(text.Length < 2 || text[0] != '0') throw new FormatException("Unknown blueprint string version");
        using(MemoryStream packed = new MemoryStream(Convert.FromBase64String(text[1..])))
        using(ZLibStream zlib = new ZLibStream(packed, CompressionMode.Decompress)) {
            return JsonNode.Parse(zlib) as JsonObject ?? throw new FormatException("Blueprint string holds no object");
        }
    }
}
