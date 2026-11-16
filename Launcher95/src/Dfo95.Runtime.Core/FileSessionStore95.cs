// Level 1: one directory lock, one authoritative claim, explicit persistence acknowledgement.
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dfo95.Runtime.Core;

public enum StoreWriteStage95 { BeforeWrite, BeforeReplace, AfterReplace }
public sealed class FileSessionStore95 : ISessionStore95
{
    private readonly string _directory;
    private readonly Action<StoreWriteStage95>? _fault;
    public string ClientDirectory { get; }
    public string RecordPath => Path.Combine(_directory, "claim.json");
    public FileSessionStore95(string clientDirectory, Action<StoreWriteStage95>? fault = null)
    {
        ClientDirectory = Path95.Canonical(clientDirectory);
        _directory = Path.Combine(ClientDirectory, ".95jp-launcher", "rebuild95");
        _fault = fault;
    }
    public ISessionScope95 OpenScope()
    {
        if (!Directory.Exists(ClientDirectory)) throw new DirectoryNotFoundException("client_directory_missing");
        Directory.CreateDirectory(_directory);
        return new Scope(this, new FileStream(Path.Combine(_directory, "claim.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
    }
    private sealed class Scope(FileSessionStore95 store, FileStream gate) : ISessionScope95
    {
        private bool _disposed;
        private static readonly JsonSerializerOptions Options = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
        public ClaimRead95 Read()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                using var file = new FileStream(store.RecordPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (file.Length is < 1 or > 16384) return new(ReadKind95.Unreadable);
                var bytes = new byte[(int)file.Length]; file.ReadExactly(bytes);
                using var doc = JsonDocument.Parse(bytes);
                if (!UniqueFields(doc.RootElement)) return new(ReadKind95.Unreadable);
                var record = JsonSerializer.Deserialize<Claim95>(bytes, Options);
                return record is { IsValid: true } && Path95.Same(record.Display.ClientDirectory, store.ClientDirectory)
                    ? new(ReadKind95.Found, record) : new(ReadKind95.Unreadable);
            }
            catch (FileNotFoundException) { return new(ReadKind95.Missing); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            { return new(ReadKind95.Unreadable); }
        }
        private static bool UniqueFields(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var p in element.EnumerateObject()) if (!seen.Add(p.Name) || !UniqueFields(p.Value)) return false;
            }
            else if (element.ValueKind == JsonValueKind.Array)
                foreach (var child in element.EnumerateArray()) if (!UniqueFields(child)) return false;
            return true;
        }
        public bool ReplaceAndConfirm(Claim95? expected, Claim95 next)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!next.IsValid || !Path95.Same(next.Display.ClientDirectory, store.ClientDirectory)) return false;
            var current = Read();
            if (expected is null ? current.Kind != ReadKind95.Missing : current.Kind != ReadKind95.Found || !expected.Same(current.Record!)) return false;
            var temporary = store.RecordPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                store._fault?.Invoke(StoreWriteStage95.BeforeWrite);
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(file, next, Options);
                    file.Flush(flushToDisk: true);
                }
                store._fault?.Invoke(StoreWriteStage95.BeforeReplace);
                if (expected is null) File.Move(temporary, store.RecordPath);
                else File.Replace(temporary, store.RecordPath, null);
                store._fault?.Invoke(StoreWriteStage95.AfterReplace);
                var readback = Read();
                return readback.Kind == ReadKind95.Found && next.Same(readback.Record!);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return false; }
            finally
            {
                try { File.Delete(temporary); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* residue is not a committed claim */ }
            }
        }
        public bool ClearIfSame(Claim95 expected)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var current = Read();
            if (current.Kind == ReadKind95.Missing) return true;
            if (current.Kind != ReadKind95.Found || !expected.Same(current.Record!)) return false;
            try { File.Delete(store.RecordPath); return Read().Kind == ReadKind95.Missing; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }
        public void Dispose() { if (_disposed) return; gate.Dispose(); _disposed = true; }
    }
}
