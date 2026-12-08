// Atomic persistence for <data>\local-models.json (global llama-server settings + configured GGUF model profiles).
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PiSharp.Desktop.Host.LocalLlama;

internal sealed class LocalLlamaStore
{
    public const string FileName = "local-models.json";

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly Lock gate = new();
    private LocalLlamaDocument current;

    public LocalLlamaStore(string dataDirectory)
    {
        FilePath = Path.Join(dataDirectory, FileName);
        current = ReadFromDisk();
    }

    public string FilePath { get; }

    public LocalLlamaDocument Current { get { lock (gate) return current; } }

    public LocalLlamaDocument Update(Func<LocalLlamaDocument, LocalLlamaDocument> mutate)
    {
        lock (gate)
        {
            var next = mutate(current);
            WriteToDisk(next);
            current = next;
            return next;
        }
    }

    private LocalLlamaDocument ReadFromDisk()
    {
        if (!File.Exists(FilePath)) return new LocalLlamaDocument();
        try
        {
            var text = File.ReadAllText(FilePath, Utf8);
            return JsonSerializer.Deserialize<LocalLlamaDocument>(text, JsonOptions) ?? new LocalLlamaDocument();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new LocalLlamaDocument();
        }
    }

    private void WriteToDisk(LocalLlamaDocument doc)
    {
        var dir = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var temp = FilePath + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(temp, JsonSerializer.Serialize(doc, JsonOptions), Utf8);
        try
        {
            File.Move(temp, FilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) try { File.Delete(temp); } catch (IOException) { }
        }
    }
}
