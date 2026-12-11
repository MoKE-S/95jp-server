using System.Buffers.Binary;
using DfoServer.Game.Dungeons;
using DfoServer.GameWorld.Dungeons;

namespace DfoServer.Network.Parsers;

internal sealed record NativeGameplayRecord(byte Kind, uint Sequence, byte SourceSlot, ReadOnlyMemory<byte> Wire,
    NpcFavorAppearance? Appearance = null, DungeonPoint? Position = null);

internal static class NativeGameplayRecords
{
    public const int MaximumLength = 8192 - 13;

    // 城镇仅放行已确认的握手与可靠控制批次，保留原序列/确认，不拆包或合成应答。
    public static bool IsPeerConnection(NativeGameplayRecord record, byte sourceSlot, ushort sourceCharacter)
    {
        if (record.SourceSlot != sourceSlot)
            return false;
        var wire = record.Wire.Span;
        if (record.Kind == 0)
            return wire.Length >= 8 && wire[0] == 0 && wire[1] == sourceSlot &&
                wire.Length == (wire[6] >> 3) + 8;
        if (record.Kind is not (1 or 2) || wire.Length < 9 || wire[0] != record.Kind || wire[7] != sourceSlot ||
            BinaryPrimitives.ReadUInt16LittleEndian(wire[5..]) != wire.Length - 9)
            return false;
        var data = wire[9..];
        if (record.Kind == 2)
            return IsTownControl(data, sourceSlot, sourceCharacter, handshakeOnly: true);

        // 03DA8190按可靠序列交付，正文为重复的u16长度+UDP消息；实包最终握手与149同批。
        // 逐个核验整批，拒绝混入战斗消息；不能删子包，否则会破坏客户端可靠序列。
        if (data.IsEmpty)
            return false;
        while (!data.IsEmpty)
        {
            if (data.Length < 2)
                return false;
            int length = BinaryPrimitives.ReadUInt16LittleEndian(data);
            data = data[2..];
            if (length > data.Length || !IsTownControl(data[..length], sourceSlot, sourceCharacter, handshakeOnly: false))
                return false;
            data = data[length..];
        }
        return true;
    }

    static bool IsTownControl(ReadOnlySpan<byte> data, byte sourceSlot, ushort sourceCharacter, bool handshakeOnly)
    {
        if (data.Length < 7 || data[0] > 2)
            return false;
        ushort opcode = BinaryPrimitives.ReadUInt16LittleEndian(data[1..]);
        bool handshake = opcode == (ushort)UdpPacketType.CHECK_CONNECT && data.Length == 12;
        // 城镇和选图会提前交换整批同步。尤其149/150是请求/回应，挡回应会不断重试并留下可靠队首缺口。
        // 下面种类来自进图前实包；列表与技能效果是变长序列，只核外层边界/CRC，不猜角色专属内容。
        bool control = (UdpPacketType)opcode switch
        {
            UdpPacketType.DUMMY_SIGNAL => data.Length == 7,
            UdpPacketType.DUNGEON_LIST or UdpPacketType.CHANGE_SKILL_EFFECT => data.Length > 7,
            UdpPacketType.SELECT_DUNGEON or UdpPacketType.PARTY_USER_LOADING_SYNC => data.Length == 17,
            UdpPacketType.APC_FIRST_LOADING or UdpPacketType.TAU_EVENT_PARTY_USER_COUNT or
                UdpPacketType.HELL_DUNGEON_DIFFCULTY_BUFF_SYNC or UdpPacketType.PARTY_USER_PREMIUM_GABRIEL or
                UdpPacketType.SYNC_BURNING_MODE or UdpPacketType.TEACHING_STATE_SYNC => data.Length == 11,
            UdpPacketType.TOTAL_PING_INFO => data.Length == 13,
            UdpPacketType.REQUEST_OPEN_AWAKENING_MODE => data.Length == 8,
            UdpPacketType.SYNC_OPEN_AWAKENING_MODE or UdpPacketType.ASSAULT_MODE_ENTRANCE => data.Length == 9,
            UdpPacketType.SYNC_DAMAGEFONTSKIN => data.Length == 12,
            UdpPacketType.SCENARIO_PARTY_SYNC => data.Length == 23,
            UdpPacketType.MAZE_MAP_VIEW_EPIC_QUEST_LIST => data.Length == 19,
            _ => false
        };
        if (!handshake && (handshakeOnly || !control))
            return false;
        byte[] plain = data[7..].ToArray();
        Transform(plain, false);
        return GameFrame.Crc(plain) == BinaryPrimitives.ReadUInt32LittleEndian(data[3..]) &&
            (!handshake || plain[0] == sourceSlot && plain[2] <= 2 &&
                BinaryPrimitives.ReadUInt16LittleEndian(plain.AsSpan(3)) == sourceCharacter);
    }

    // 仅使用有完整内层头、CRC 匹配的伤害业务作为失败样本。
    internal static bool IsCombatEvidence(NativeGameplayRecord row)
    {
        if (row.Kind is not (1 or 2) || row.Wire.Length <= 16) return false;
        var body = row.Wire.Span[9..];
        if (row.Kind == 2) return IsDamage(body);
        bool damage = false;
        while (!body.IsEmpty)
        {
            if (body.Length < 2) return false;
            int length = BinaryPrimitives.ReadUInt16LittleEndian(body);
            body = body[2..];
            if (length < 7 || length > body.Length) return false;
            damage |= IsDamage(body[..length]);
            body = body[length..];
        }
        return damage;
    }

    static bool IsDamage(ReadOnlySpan<byte> body)
    {
        if (body.Length <= 7 || body[0] > 2 || (UdpPacketType)BinaryPrimitives.ReadUInt16LittleEndian(body[1..]) is not
            (UdpPacketType.HP_DAMAGE or UdpPacketType.CHANGE_DAMAGE)) return false;
        byte[] plain = body[7..].ToArray();
        Transform(plain, false);
        return GameFrame.Crc(plain) == BinaryPrimitives.ReadUInt32LittleEndian(body[3..]);
    }

    // 03DA1DA0逐条读取：0为位图确认，1/8为可靠数据，2为无序数据；不把整个载荷当单个UDP包。
    public static NativeGameplayRecord[] Read(byte[] body)
    {
        if (body.Length > MaximumLength) throw new InvalidDataException("原生传输记录超过客户端缓冲");
        var rows = new List<NativeGameplayRecord>();
        int at = 0;
        while (at < body.Length)
        {
            if (rows.Count == 256) throw new InvalidDataException("原生传输记录数量越界");
            int start = at;
            byte kind = body[at++];
            if (kind == 8)
            {
                int length = FragmentLength(body.AsSpan(start));
                rows.Add(new(kind, BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(start + 1)),
                    body[start + 7], body.AsMemory(start, length)));
                at = start + length;
                continue;
            }
            if (kind == 0)
            {
                if (body.Length - at < 7) throw new InvalidDataException("原生确认记录截断");
                byte slot = body[at];
                uint sequence = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at + 1));
                int length = (body[at + 5] >> 3) + 7;
                if (slot > 7 || body.Length - at < length) throw new InvalidDataException("原生确认位图无效");
                at += length;
                rows.Add(new(kind, sequence, slot, body.AsMemory(start, at - start)));
                continue;
            }
            if (kind is not (1 or 2) || body.Length - at < 8)
                throw new InvalidDataException("原生数据记录种类或头长无效");
            uint serial = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at));
            int count = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(at + 4));
            byte source = body[at + 6];
            at += 8;
            if (source > 7 || count > body.Length - at)
                throw new InvalidDataException("原生数据记录槽位或长度无效");
            NpcFavorAppearance? appearance = null;
            DungeonPoint? position = null;
            var data = body.AsSpan(at, count);
            if (count >= 3 && BinaryPrimitives.ReadUInt16LittleEndian(data[1..]) == 140)
            {
                if (count is not (19 or 21) || data[0] > 2) throw new InvalidDataException("UDP140头或正文宽度无效");
                byte[] plain = data[7..].ToArray();
                Transform(plain, false);
                if (GameFrame.Crc(plain) != BinaryPrimitives.ReadUInt32LittleEndian(data[3..]))
                    throw new InvalidDataException("UDP140正文校验失败");
                int offset = plain.Length == 14 ? 2 : 0;
                if (offset != 0) position = new(plain[0], plain[1]);
                appearance = new(BinaryPrimitives.ReadInt32LittleEndian(plain.AsSpan(offset)),
                    BinaryPrimitives.ReadInt32LittleEndian(plain.AsSpan(offset + 4)),
                    BinaryPrimitives.ReadUInt32LittleEndian(plain.AsSpan(offset + 8)));
            }
            at += count;
            rows.Add(new(kind, serial, source, body.AsMemory(start, at - start), appearance, position));
        }
        return rows.ToArray();
    }

    // 03DA6070：基础u16是完整消息长度；第13字节u16才是本片长度，不在此重组或制造确认。
    internal static int FragmentLength(ReadOnlySpan<byte> wire)
    {
        if (wire.Length < 15 || wire[0] != 8 || wire[7] > 7)
            throw new InvalidDataException("原生可靠分片头或槽位无效");
        int total = BinaryPrimitives.ReadUInt16LittleEndian(wire[5..]);
        int count = wire[9], index = wire[10];
        int offset = BinaryPrimitives.ReadUInt16LittleEndian(wire[11..]);
        int length = BinaryPrimitives.ReadUInt16LittleEndian(wire[13..]);
        // 原生重组分配total+2，使用u16宽度；每片必须位于该消息范围内。
        if (total is 0 or > ushort.MaxValue - 2 || count == 0 || count > total || index >= count || length == 0 ||
            offset + length > total || length > wire.Length - 15 || index == 0 && offset != 0 ||
            index == count - 1 && offset + length != total)
            throw new InvalidDataException("原生可靠分片范围无效");
        return 15 + length;
    }

    // 036B4110写入固定基值+本构建UDP数量；0369FA30用同一次三步LCG结果解码。
    public static byte[] WithAppearance(NativeGameplayRecord record, NpcFavorAppearance appearance)
    {
        if (record.Appearance is null) throw new InvalidDataException("非UDP140记录不能替换好感NPC");
        var result = record.Wire.ToArray();
        int offset = record.Position is null ? 0 : 2;
        var plain = new byte[12 + offset];
        if (record.Position is { } position) { plain[0] = checked((byte)position.X); plain[1] = checked((byte)position.Y); }
        BinaryPrimitives.WriteInt32LittleEndian(plain.AsSpan(offset), appearance.NpcId);
        BinaryPrimitives.WriteInt32LittleEndian(plain.AsSpan(offset + 4), appearance.NameColor);
        BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(offset + 8), appearance.Colors);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(12), GameFrame.Crc(plain));
        Transform(plain, true);
        plain.CopyTo(result.AsSpan(16));
        return result;
    }

    internal static void Transform(Span<byte> bytes, bool sending)
    {
        uint seed = 3084777u + (uint)UdpPacketType.END;
        uint first = unchecked(seed * 1103515245u + 12345u);
        uint second = unchecked(first * 1103515245u + 12345u);
        uint third = unchecked(second * 1103515245u + 12345u);
        uint key = (((first >> 16 & 0x7FF) << 10) ^ (second >> 16 & 0x3FF)) << 10 ^ (third >> 16 & 0x3FF);
        int shift = (int)(key >> 8 & 7);
        for (int index = 0; index < bytes.Length; index++)
        {
            if (sending)
            {
                byte value = (byte)(bytes[index] ^ key);
                bytes[index] = (byte)((value >> shift) | (value << ((8 - shift) & 7)));
            }
            else bytes[index] = (byte)(((bytes[index] << shift) | (bytes[index] >> ((8 - shift) & 7))) ^ key);
        }
    }
}
