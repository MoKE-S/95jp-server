// Level 1: the open streams bind one display generation until its last owned child exits.
using System.Security.Cryptography;
using System.Text.Json;

namespace Dfo95.Runtime.Core;

public sealed record DisplayIdentity95(string ClientDirectory, string Mode, string ManifestSha256);

public interface IDisplayLease95 : IDisposable
{
    DisplayIdentity95 Identity { get; }
    bool IsHeld { get; }
}

public static class Path95
{
    public static string Canonical(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("absolute_path_required");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }
    public static bool Same(string a, string b) => string.Equals(Canonical(a), Canonical(b),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    public static bool Hex64(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    public static bool SameDisplay(DisplayIdentity95 a, DisplayIdentity95 b) =>
        Path95.Same(a.ClientDirectory, b.ClientDirectory) && a.Mode == b.Mode &&
        string.Equals(a.ManifestSha256, b.ManifestSha256, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Only the display profile closure. Does not claim binary/plugin/endpoint preparation.</summary>
public sealed class DisplayLease95 : IDisplayLease95
{
    private readonly List<FileStream> _streams;
    private DisplayLease95(DisplayIdentity95 identity, List<FileStream> streams) => (Identity, _streams) = (identity, streams);
    public DisplayIdentity95 Identity { get; }
    public bool IsHeld { get; private set; } = true;
    public static IReadOnlyList<string> Members { get; } = Array.AsReadOnly(new[] {
        "DisplayCompat.models", "DisplayCompat.images", "DisplayCompat.visual", "DisplayCompat.mapimages",
        "DisplayCompat.world.json", "DisplayCompat.visual.json" });

    public static DisplayLease95 Acquire(string clientDirectory, string mode)
    {
        if (mode is not ("native" or "wide")) throw new ArgumentException("display_mode_invalid");
        var root = Path95.Canonical(clientDirectory);
        var profile = Path.Combine(root, "DisplayProfiles", mode);
        var streams = new List<FileStream>();
        FileStream Open(string path)
        {
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            streams.Add(stream);
            return stream;
        }
        try
        {
            var active = Open(Path.Combine(root, "DisplayCompat.active-profile.json"));
            var manifest = Open(Path.Combine(profile, "profile.json"));
            var resources = Members.Select(x => Open(Path.Combine(profile, x))).ToArray();
            var bytes = ReadManifest(manifest);
            if (!bytes.AsSpan().SequenceEqual(ReadManifest(active))) throw new InvalidDataException("active_profile_mismatch");
            using var doc = JsonDocument.Parse(bytes);
            var fields = ExactFields(doc.RootElement, ["schema", "mode", "complete", "files"]);
            if (fields["schema"].GetInt32() != 1 || fields["mode"].GetString() != mode || !fields["complete"].GetBoolean())
                throw new InvalidDataException("display_profile_invalid");
            var hashes = ExactFields(fields["files"], Members);
            for (var i = 0; i < Members.Count; i++)
            {
                var expected = hashes[Members[i]].GetString();
                if (!Path95.Hex64(expected) || !Convert.ToHexString(SHA256.HashData(resources[i])).Equals(expected, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("display_member_mismatch");
            }
            return new DisplayLease95(new(root, mode, Convert.ToHexString(SHA256.HashData(bytes))), streams);
        }
        catch
        {
            foreach (var stream in streams) stream.Dispose();
            throw;
        }
    }

    private static byte[] ReadManifest(FileStream stream)
    {
        if (stream.Length is < 1 or > 16384) throw new InvalidDataException("display_manifest_size");
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return bytes;
    }
    private static Dictionary<string, JsonElement> ExactFields(JsonElement value, IEnumerable<string> required)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("display_object_required");
        var expected = required.ToHashSet(StringComparer.Ordinal);
        var found = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var p in value.EnumerateObject())
            if (!expected.Contains(p.Name) || !found.TryAdd(p.Name, p.Value)) throw new InvalidDataException("display_fields_invalid");
        if (found.Count != expected.Count) throw new InvalidDataException("display_fields_missing");
        return found;
    }
    public void Dispose()
    {
        if (!IsHeld) return;
        foreach (var stream in _streams) stream.Dispose();
        IsHeld = false;
    }
}
