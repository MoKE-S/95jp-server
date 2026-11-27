using System.Text.Json;
using System.Text.Json.Serialization;
using DfoServer.Game.Raids;

namespace DfoServer.Infrastructure;

// CAS版本随配置落盘，重开后旧版本不能重新获得写权；发布永远晚于原子替换成功。
internal sealed class RaidLimitConfiguration(string directory, RaidLimitSettings settings, bool evildomWarDefault = false)
{
    readonly object gate = new();
    static readonly JsonSerializerOptions Json = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    sealed record Document(long Revision, RaidLimitSnapshot Configuration);
    long revision;
    public void Reload()
    {
        lock (gate)
        {
            string path = Path.Combine(directory, "raid-limits.json");
            if (!File.Exists(path)) { revision = 0; settings.Replace(new(EvildomWar: evildomWarDefault)); return; }
            using var stream = File.OpenRead(path);
            if (stream.Length > 65536) throw new InvalidDataException("团本次数配置不能超过64KiB");
            using var raw = JsonDocument.Parse(stream);
            var document = raw.RootElement.Deserialize<Document>(Json) ?? throw new InvalidDataException("团本次数配置不能为空");
            if (document.Revision < 0 || document.Configuration is null) throw new InvalidDataException("团本次数配置版本无效");
            var configured = raw.RootElement.GetProperty("Configuration");
            settings.Replace(configured.TryGetProperty("EvildomWar", out _) ? document.Configuration
                : document.Configuration with { EvildomWar = evildomWarDefault });
            revision = document.Revision;
        }
    }
    public object Read()
    {
        lock (gate) return new { revision, configuration = JsonSerializer.SerializeToElement(settings.Current, Json), effective = "immediate", preservesQuota = true };
    }
    public object Save(long expectedRevision, JsonElement configuration)
    {
        lock (gate)
        {
            if (expectedRevision != revision) throw new InvalidOperationException("团本次数配置已变化，请重新读取后保存");
            string[] fields = ["Anton", "Luke", "Fiendwar", "Prey", "RevisedBeast", "EvildomWar"];
            if (configuration.ValueKind != JsonValueKind.Object || configuration.EnumerateObject().Count() != fields.Length ||
                fields.Any(name => !configuration.TryGetProperty(name, out var value) || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)))
                throw new InvalidDataException("请完整提交六项独立布尔开关");
            var snapshot = configuration.Deserialize<RaidLimitSnapshot>(Json)!;
            long next = checked(revision + 1);
            RuntimeConfigurationFile.Write(directory, "raid-limits.json", JsonSerializer.Serialize(new Document(next, snapshot), Json));
            settings.Replace(snapshot); revision = next;
            return Read();
        }
    }
}
