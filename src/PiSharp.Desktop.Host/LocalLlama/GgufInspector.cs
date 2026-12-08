// Pure-C# GGUF v2/v3 binary header inspector. Reads only header key-value metadata (never loads model weights),
// sums multi-shard file sizes (*-00001-of-0000N.gguf), detects companion mmproj*.gguf files, and detects reasoning templates.
using System.Text;
using System.Text.RegularExpressions;

namespace PiSharp.Desktop.Host.LocalLlama;

internal static partial class GgufInspector
{
    private const uint GgufMagic = 0x46554747; // "GGUF" little-endian
    private const int MaxKeyLength = 1024;
    private const int MaxStringRead = 256 * 1024;

    private enum GgufValueType : uint
    {
        UInt8 = 0,
        Int8 = 1,
        UInt16 = 2,
        Int16 = 3,
        UInt32 = 4,
        Int32 = 5,
        Float32 = 6,
        Bool = 7,
        String = 8,
        Array = 9,
        UInt64 = 10,
        Int64 = 11,
        Float64 = 12,
    }

    [GeneratedRegex(@"^(?<stem>.+)-(?<idx>\d{5})-of-(?<total>\d{5})\.gguf$", RegexOptions.IgnoreCase)]
    private static partial Regex ShardPattern();

    [GeneratedRegex(@"(?:^|[._-])((?:I?Q[1-8]_[0-9A-Za-z_]+)|(?:[BF]?F(?:16|32))|(?:MXFP4)|(?:TQ[12]_0))(?:[._-]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex FilenameQuantPattern();

    /// <summary>Inspects the GGUF header of <paramref name="modelPath"/> and discovers shards &amp; companion mmproj files.</summary>
    public static GgufMetadata Inspect(string modelPath)
    {
        if (string.IsNullOrWhiteSpace(modelPath))
            throw new ArgumentException("Choose a .gguf model file.");
        var fullPath = Path.GetFullPath(modelPath.Trim());
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"GGUF file not found: {fullPath}", fullPath);

        var (shardCount, totalBytes) = MeasureShards(fullPath);
        var values = new Dictionary<string, object>(StringComparer.Ordinal);

        using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 65536))
        using (var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true))
        {
            if (stream.Length < 24)
                throw new InvalidDataException("File is too small to be a valid GGUF model.");

            var magic = reader.ReadUInt32();
            if (magic != GgufMagic)
                throw new InvalidDataException("Selected file is not a valid GGUF model (missing GGUF magic header).");

            var version = reader.ReadUInt32();
            if (version is < 2 or > 3)
                throw new InvalidDataException($"Unsupported GGUF version {version} (expected version 2 or 3).");

            _ = reader.ReadUInt64(); // tensor_count
            var kvCount = reader.ReadUInt64();
            if (kvCount > 100_000)
                throw new InvalidDataException($"GGUF metadata entry count ({kvCount}) exceeds safety limit.");

            for (ulong i = 0; i < kvCount; i++)
            {
                var key = ReadString(reader, MaxKeyLength);
                var type = (GgufValueType)reader.ReadUInt32();
                var keep = ShouldCapture(key);
                var parsed = ReadOrSkipValue(reader, type, keep);
                if (keep && parsed is not null) values[key] = parsed;
            }
        }

        var arch = GetString(values, "general.architecture") ?? "llama";
        var name = GetString(values, "general.name");
        if (string.IsNullOrWhiteSpace(name))
            name = Path.GetFileNameWithoutExtension(fullPath);

        var fileType = GetInt(values, "general.file_type");
        var quant = FileTypeName(fileType) ?? DetectQuantFromFilename(fullPath) ?? "unknown";
        var blockCount = GetInt(values, arch + ".block_count") ?? GetInt(values, "llama.block_count") ?? 0;
        var ctxLen = GetInt(values, arch + ".context_length") ?? GetInt(values, "llama.context_length") ?? 0;
        var embLen = GetInt(values, arch + ".embedding_length") ?? GetInt(values, "llama.embedding_length") ?? 0;
        var headCount = GetInt(values, arch + ".attention.head_count") ?? GetInt(values, "llama.attention.head_count") ?? 0;
        var headCountKv = GetInt(values, arch + ".attention.head_count_kv") ?? GetInt(values, "llama.attention.head_count_kv") ?? headCount;
        var keyLen = GetInt(values, arch + ".attention.key_length") ?? 0;
        var valLen = GetInt(values, arch + ".attention.value_length") ?? 0;
        var chatTemplate = GetString(values, "tokenizer.chat_template");
        var detectedReasoning = DetectReasoning(chatTemplate, name, fullPath);
        var mmproj = FindCompanionMmproj(fullPath);

        return new GgufMetadata
        {
            ModelPath = fullPath,
            Name = name.Trim(),
            Architecture = arch,
            Quantization = quant,
            FileType = fileType,
            ShardCount = shardCount,
            TotalFileBytes = totalBytes,
            BlockCount = blockCount,
            ContextLength = ctxLen,
            EmbeddingLength = embLen,
            HeadCount = headCount,
            HeadCountKv = headCountKv,
            KeyLength = keyLen,
            ValueLength = valLen,
            HasChatTemplate = !string.IsNullOrWhiteSpace(chatTemplate),
            DetectedReasoning = detectedReasoning,
            SuggestedMmprojPath = mmproj,
        };
    }

    /// <summary>Creates a clean lower-case model id slug from a display name or filename.</summary>
    public static string SuggestId(string nameOrFile)
    {
        var raw = Path.GetFileNameWithoutExtension(nameOrFile);
        var match = ShardPattern().Match(nameOrFile);
        if (match.Success) raw = Path.GetFileName(match.Groups["stem"].Value);
        var sb = new StringBuilder(raw.Length);
        var prevDash = false;
        foreach (var ch in raw.ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                sb.Append(ch);
                prevDash = false;
            }
            else if (!prevDash && sb.Length > 0)
            {
                sb.Append('-');
                prevDash = true;
            }
            if (sb.Length >= 60) break;
        }
        var slug = sb.ToString().Trim('-');
        return slug.Length == 0 ? "local-model" : slug;
    }

    private static bool ShouldCapture(string key) =>
        key is "general.name" or "general.architecture" or "general.file_type" or "tokenizer.chat_template" ||
        key.EndsWith(".block_count", StringComparison.Ordinal) ||
        key.EndsWith(".context_length", StringComparison.Ordinal) ||
        key.EndsWith(".embedding_length", StringComparison.Ordinal) ||
        key.EndsWith(".attention.head_count", StringComparison.Ordinal) ||
        key.EndsWith(".attention.head_count_kv", StringComparison.Ordinal) ||
        key.EndsWith(".attention.key_length", StringComparison.Ordinal) ||
        key.EndsWith(".attention.value_length", StringComparison.Ordinal);

    private static object? ReadOrSkipValue(BinaryReader reader, GgufValueType type, bool keep)
    {
        switch (type)
        {
            case GgufValueType.UInt8: return reader.ReadByte();
            case GgufValueType.Int8: return reader.ReadSByte();
            case GgufValueType.UInt16: return reader.ReadUInt16();
            case GgufValueType.Int16: return reader.ReadInt16();
            case GgufValueType.UInt32: return reader.ReadUInt32();
            case GgufValueType.Int32: return reader.ReadInt32();
            case GgufValueType.Float32: return reader.ReadSingle();
            case GgufValueType.Bool: return reader.ReadByte() != 0;
            case GgufValueType.UInt64: return reader.ReadUInt64();
            case GgufValueType.Int64: return reader.ReadInt64();
            case GgufValueType.Float64: return reader.ReadDouble();
            case GgufValueType.String:
                return keep ? ReadString(reader, MaxStringRead) : SkipString(reader);
            case GgufValueType.Array:
                SkipArray(reader);
                return null;
            default:
                throw new InvalidDataException($"Unknown GGUF metadata value type {(uint)type}.");
        }
    }

    private static string ReadString(BinaryReader reader, int limit)
    {
        var len = reader.ReadUInt64();
        if (len == 0) return "";
        if (len > (ulong)limit)
        {
            SkipBytes(reader.BaseStream, len);
            return "";
        }
        var bytes = reader.ReadBytes((int)len);
        if (bytes.Length != (int)len) throw new EndOfStreamException("Unexpected end of GGUF header.");
        return Encoding.UTF8.GetString(bytes);
    }

    private static object? SkipString(BinaryReader reader)
    {
        var len = reader.ReadUInt64();
        SkipBytes(reader.BaseStream, len);
        return null;
    }

    private static void SkipArray(BinaryReader reader)
    {
        var elementType = (GgufValueType)reader.ReadUInt32();
        var count = reader.ReadUInt64();
        var fixedSize = FixedSize(elementType);
        if (fixedSize > 0)
        {
            SkipBytes(reader.BaseStream, checked(count * (ulong)fixedSize));
            return;
        }
        for (ulong i = 0; i < count; i++)
        {
            if (elementType == GgufValueType.String) SkipString(reader);
            else if (elementType == GgufValueType.Array) SkipArray(reader);
            else throw new InvalidDataException($"Unsupported nested GGUF array element type {(uint)elementType}.");
        }
    }

    private static int FixedSize(GgufValueType type) => type switch
    {
        GgufValueType.UInt8 or GgufValueType.Int8 or GgufValueType.Bool => 1,
        GgufValueType.UInt16 or GgufValueType.Int16 => 2,
        GgufValueType.UInt32 or GgufValueType.Int32 or GgufValueType.Float32 => 4,
        GgufValueType.UInt64 or GgufValueType.Int64 or GgufValueType.Float64 => 8,
        _ => 0,
    };

    private static void SkipBytes(Stream stream, ulong count)
    {
        if (count == 0) return;
        if (count > (ulong)(stream.Length - stream.Position))
            throw new EndOfStreamException("GGUF metadata field extends past end of file.");
        stream.Seek((long)count, SeekOrigin.Current);
    }

    private static (int Shards, long TotalBytes) MeasureShards(string fullPath)
    {
        var match = ShardPattern().Match(Path.GetFileName(fullPath));
        if (!match.Success) return (1, new FileInfo(fullPath).Length);
        var dir = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(dir)) return (1, new FileInfo(fullPath).Length);
        var stem = match.Groups["stem"].Value;
        var total = int.Parse(match.Groups["total"].Value, System.Globalization.CultureInfo.InvariantCulture);
        long bytes = 0;
        var found = 0;
        for (var i = 1; i <= total; i++)
        {
            var candidate = Path.Combine(dir, $"{stem}-{i:00000}-of-{total:00000}.gguf");
            if (File.Exists(candidate))
            {
                bytes += new FileInfo(candidate).Length;
                found++;
            }
        }
        return found > 0 ? (found, bytes) : (1, new FileInfo(fullPath).Length);
    }

    private static string? FindCompanionMmproj(string fullPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
            var fileName = Path.GetFileName(fullPath);
            if (fileName.Contains("mmproj", StringComparison.OrdinalIgnoreCase)) return null;
            var candidates = Directory.EnumerateFiles(dir, "*.gguf", SearchOption.TopDirectoryOnly)
                .Where(f => Path.GetFileName(f).Contains("mmproj", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (candidates.Count == 1) return candidates[0];
            if (candidates.Count > 1)
            {
                // Prefer mmproj sharing the longest common prefix with the model filename.
                var stem = Path.GetFileNameWithoutExtension(fullPath).ToLowerInvariant();
                return candidates.OrderByDescending(c => CommonPrefix(stem, Path.GetFileNameWithoutExtension(c).ToLowerInvariant())).First();
            }
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static int CommonPrefix(string a, string b)
    {
        var n = Math.Min(a.Length, b.Length);
        var i = 0;
        while (i < n && a[i] == b[i]) i++;
        return i;
    }

    private static bool DetectReasoning(string? template, string name, string path)
    {
        if (!string.IsNullOrWhiteSpace(template) &&
            (template.Contains("<think>", StringComparison.OrdinalIgnoreCase) ||
             template.Contains("</think>", StringComparison.OrdinalIgnoreCase) ||
             template.Contains("enable_thinking", StringComparison.OrdinalIgnoreCase) ||
             template.Contains("reasoning_content", StringComparison.OrdinalIgnoreCase) ||
             template.Contains("<|thought|>", StringComparison.OrdinalIgnoreCase)))
            return true;
        var label = (name + " " + Path.GetFileName(path)).ToLowerInvariant();
        return label.Contains("r1", StringComparison.Ordinal) && label.Contains("deepseek", StringComparison.Ordinal) ||
               label.Contains("qwq", StringComparison.Ordinal) ||
               label.Contains("thinking", StringComparison.Ordinal);
    }

    private static string? DetectQuantFromFilename(string path)
    {
        var match = FilenameQuantPattern().Match(Path.GetFileNameWithoutExtension(path));
        return match.Success ? match.Groups[1].Value.ToUpperInvariant() : null;
    }

    private static string? GetString(Dictionary<string, object> map, string key) =>
        map.TryGetValue(key, out var val) && val is string s ? s : null;

    private static int? GetInt(Dictionary<string, object> map, string key)
    {
        if (!map.TryGetValue(key, out var val)) return null;
        return val switch
        {
            int i => i,
            uint u => u <= int.MaxValue ? (int)u : int.MaxValue,
            long l => l is >= int.MinValue and <= int.MaxValue ? (int)l : int.MaxValue,
            ulong ul => ul <= int.MaxValue ? (int)ul : int.MaxValue,
            short s => s,
            ushort us => us,
            byte b => b,
            sbyte sb => sb,
            _ => null,
        };
    }

    private static string? FileTypeName(int? fileType) => fileType switch
    {
        0 => "F32", 1 => "F16", 2 => "Q4_0", 3 => "Q4_1", 7 => "Q8_0", 8 => "Q5_0", 9 => "Q5_1",
        10 => "Q2_K", 11 => "Q3_K_S", 12 => "Q3_K_M", 13 => "Q3_K_L", 14 => "Q4_K_S", 15 => "Q4_K_M",
        16 => "Q5_K_S", 17 => "Q5_K_M", 18 => "Q6_K", 19 => "IQ2_XXS", 20 => "IQ2_XS", 21 => "Q2_K_S",
        22 => "IQ3_XS", 23 => "IQ3_XXS", 24 => "IQ1_S", 25 => "IQ4_NL", 26 => "IQ3_S", 27 => "IQ3_M",
        28 => "IQ2_S", 29 => "IQ2_M", 30 => "IQ4_XS", 31 => "IQ1_M", 32 => "BF16", 36 => "TQ1_0",
        37 => "TQ2_0", 38 => "MXFP4",
        _ => null,
    };
}
