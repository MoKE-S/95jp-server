using System.Security.Cryptography;
using System.Text;

namespace StorageMigration;

// 类型与长度分离：NULL、空串、空BLOB不会混淆，整数不经过浮点转换。
internal enum Kind : byte { Null, Integer, Real, Text, Blob }
internal sealed record Cell(Kind Kind, long Integer = 0, double Real = 0, byte[]? Bytes = null)
{
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    internal object DatabaseValue => Kind switch
    {
        Kind.Null => DBNull.Value,
        Kind.Integer => Integer,
        Kind.Real => Real,
        Kind.Text => Utf8.GetString(Bytes!),
        Kind.Blob => Bytes!,
        _ => throw new InvalidDataException("Unknown cell type")
    };
}

internal static class CanonicalRows
{
    const long Magic = 0x3130574F52353952; // R95ROW01
    const int MaxFieldBytes = 64 * 1024 * 1024;
    internal static string HashFile(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(file));
    }
    internal static string HashText(string text) => Convert.ToHexStringLower(SHA256.HashData(Cell.Utf8.GetBytes(text)));
    internal static void Header(BinaryWriter writer, int columns, long rows)
    {
        writer.Write(Magic); writer.Write(columns); writer.Write(rows);
    }
    internal static void ReadHeader(BinaryReader reader, int columns, long rows)
    {
        if (reader.ReadInt64() != Magic || reader.ReadInt32() != columns || reader.ReadInt64() != rows)
            throw new InvalidDataException("Row file header mismatch");
    }
    internal static void WriteCell(BinaryWriter writer, Cell cell)
    {
        writer.Write((byte)cell.Kind);
        switch (cell.Kind)
        {
            case Kind.Null: return;
            case Kind.Integer: writer.Write(cell.Integer); return;
            case Kind.Real: writer.Write(cell.Real); return;
            case Kind.Text:
            case Kind.Blob:
                byte[] bytes = cell.Bytes ?? throw new InvalidDataException("Missing cell bytes");
                if (bytes.Length > MaxFieldBytes) throw new InvalidDataException("Cell exceeds transport limit");
                writer.Write(bytes.Length); writer.Write(bytes); return;
            default: throw new InvalidDataException("Unknown cell type");
        }
    }
    internal static Cell ReadCell(BinaryReader reader)
    {
        Kind type = (Kind)reader.ReadByte();
        switch (type)
        {
            case Kind.Null: return new(type);
            case Kind.Integer: return new(type, reader.ReadInt64());
            case Kind.Real: return new(type, Real: reader.ReadDouble());
            case Kind.Text:
            case Kind.Blob:
                int length = reader.ReadInt32();
                if (length < 0 || length > MaxFieldBytes) throw new InvalidDataException("Invalid cell length");
                var bytes = reader.ReadBytes(length);
                if (bytes.Length != length) throw new EndOfStreamException("Truncated cell");
                return new(type, Bytes: bytes);
            default: throw new InvalidDataException("Unknown cell type");
        }
    }
    internal static byte[] Encode(Cell cell)
    {
        using var memory = new MemoryStream(); using var writer = new BinaryWriter(memory);
        WriteCell(writer, cell); return memory.ToArray();
    }
    internal static Cell Decode(byte[] bytes)
    {
        using var memory = new MemoryStream(bytes); using var reader = new BinaryReader(memory);
        var cell = ReadCell(reader);
        if (memory.Position != memory.Length) throw new InvalidDataException("Encoded cell has trailing bytes");
        return cell;
    }

    internal static string HashRows(int columns, long rows, Action<BinaryWriter> write)
    {
        using var sha = SHA256.Create();
        using var crypto = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write);
        using (var writer = new BinaryWriter(crypto, Encoding.UTF8, leaveOpen: true))
        {
            Header(writer, columns, rows); write(writer); writer.Flush();
        }
        crypto.FlushFinalBlock();
        return Convert.ToHexStringLower(sha.Hash!);
    }
}
