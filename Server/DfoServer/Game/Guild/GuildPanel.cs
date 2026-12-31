using DfoServer.Game.Accounts;
using DfoServer.Game.Session;

namespace DfoServer.Game.Guild;

internal sealed record GuildPanelMember(ushort Id, string Account, string Name, ushort Level, byte Job,
    byte GrowType, byte Grade, string Memo, uint Contribution, long LastLoginUnix)
{
    public byte Channel { get; init; } = byte.MaxValue;
    public byte Region { get; init; }
    public uint WeeklyContribution { get; init; }
}

internal sealed record GuildPanel(GuildMembership Guild, ushort MasterId, GuildPanelMember[] Members)
{
    public GuildManagementState? Management { get; init; }
    public GuildEconomyState? Economy { get; init; }
    public GuildDungeonProgress? DungeonProgress { get; init; }
    public uint HongbaoSpentCera { get; init; }
    public ushort OnlineCount => checked((ushort)Members.Count(member => member.Channel != byte.MaxValue));
}

internal sealed record GuildPanelQuery(ushort CharacterId, Func<bool> IsCurrent);

internal sealed class GuildPanelService(IGuildDirectoryStore store, OnlineSessionDirectory online)
{
    public GuildPanel? Read(AccountOwners.Lease owner, ushort characterId, byte region)
    {
        var panel = store.ReadGuildPanel(owner, characterId);
        if (panel is null) return null;
        // 名册只需轻量在线字段，不能在请求者命令门内遍历、锁定其他账号或装载完整资产。
        return panel with { Members = panel.Members.Select(member =>
        {
            var session = online.Find(member.Account);
            if (session?.IsOnlineMember(member.Id) == true && session.ChannelEntry is { } channel &&
                ReferenceEquals(online.Find(member.Account), session))
                return member with { Channel = channel.Identity.Number, Region = channel.Identity.ServerIndex };
            return member with { Region = region };
        }).ToArray() };
    }
}
