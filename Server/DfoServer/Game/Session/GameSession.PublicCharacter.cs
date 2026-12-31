using DfoServer.Game.Characters;
using DfoServer.Game.Raids;
using DfoServer.GameWorld.Towns;
using DfoServer.GameWorld.Channels;
using DfoServer.Game.Adventure;
using DfoServer.GameWorld.Adventure;

namespace DfoServer.Game.Session;

// 只比较外部 Actor 直接使用的公会字段与身份标志，不把公告、会员数或位置当成外观变化。
internal readonly record struct SocialAppearance(uint Guild, string? Name, uint Mark, ushort Returning, bool PcRoom)
{
    public static SocialAppearance Of(Character c, ushort returning, bool pcRoom) =>
        new(c.Guild?.Id ?? 0, c.Guild?.Name, c.Guild?.Appearance.Mark ?? 0, returning, pcRoom);
}

internal sealed record PublicCharacterSnapshot(Character Character, ChannelIdentity Channel, SessionPhase Phase,
    int AdventureLevel, string AdventureName, bool PremiumPcRoom, Func<bool> IsCurrent, Func<bool> IsUnchanged)
{
    public DfoServer.Game.Pvp.PvpDisplayGrade PvpGrade { get; init; }
    internal Func<bool> Online { get; init; } = IsCurrent;
    internal SocialAppearance Appearance => SocialAppearance.Of(Character, ReturningAdventurerType, PremiumPcRoom);
    public bool ArenaSkills { get; init; }
    public ushort ReturningAdventurerType { get; init; }
    public System.Collections.Immutable.ImmutableArray<Guild.GuildBenefit> GuildBenefits { get; init; } = [];
    public uint PcRoomBuffId { get; init; }
    internal Func<bool>? ProfileCurrent { get; init; }
    public CharacterLearningState? ArenaLearning { get; init; }
    public Character SkillCharacter => ArenaSkills ? Character with {Learning=ArenaLearning ?? DfoServer.Game.Pvp.PvpTrainingSkills.ArenaSource(Character)} : Character;
}

internal readonly record struct DirectoryPlace(ChannelIdentity Channel, TownScene Scene, RaidTownScene Raid, string? Room);
internal sealed record DirectoryIdentity(ushort CharacterId, string Name, DirectoryPlace Place,
    SessionPhase Phase, long OwnerGeneration, long Epoch, Func<bool> IsCurrent)
{
    internal bool VisibleTo(DirectoryIdentity viewer, bool panel) => Phase == SessionPhase.Town &&
        Place.Channel == viewer.Place.Channel && Place.Raid == viewer.Place.Raid &&
        (panel || !Place.Scene.IsRoom && Place == viewer.Place);
}

internal sealed partial class GameSession
{
    // completed 是选角已安装的任务集合。身份在 owner 下捕获；发送守卫不再获取对方 owner。
    internal DirectoryIdentity? CaptureDirectoryIdentity(bool townOnly = false)
    {
        try
        {
            return owner.Execute(() =>
            {
                if (!Ready || Selected is not { } c || townOnly && Phase != SessionPhase.Town) return null;
                var channel = ChannelEntry?.Identity ?? default;
                var currentPhase = Phase;
                long epoch = SelectionEpoch;
                var scope = ChatTownScope(c);
                // 魔界 67/2 等待区的聊天/实体按队隔离，但普通、困难模式开战前必须能跨队招募。
                // 只归一目录键；保留原 scope 生命周期校验，开战后仍按实例隔离。
                bool recruiting = channel != default && ChannelEntry?.Type == 54 && c.Position is { Town: 67, Area: 2 } &&
                    CurrentParty?.Invoke()?.EvildomWarBattleId is null && CurrentEvildomWar(c) is null;
                var admission = evildomWar;
                var town = towns.Scene(c.Position, completed);
                var place = new DirectoryPlace(channel, town, recruiting ? default : scope.Scene, town.OwnerKey(owner.Account, c.Id,
                    c.Guild?.Id ?? 0, c.Marriage is { State: 4 } marriage && marriage.IsMember(c.Id) ? marriage.Id : null,
                    c.WeddingHall?.CeremonyId));
                bool Current() => owner.IsCurrent && Ready && SelectionEpoch == epoch && Phase == currentPhase &&
                    Selected is { } now && now.Id == c.Id && now.Position.Town == c.Position.Town &&
                    now.Position.Area == c.Position.Area && scope.IsCurrent && (ChannelEntry?.Identity ?? default) == channel &&
                    (!recruiting || ReferenceEquals(admission, evildomWar));
                return new DirectoryIdentity(c.Id, c.Name, place, currentPhase, owner.Generation, epoch, Current);
            });
        }
        catch (InvalidOperationException) when (!owner.IsCurrent) { return null; }
    }

    internal (AdventureSnapshot Snapshot, ChannelIdentity Channel, Func<bool> IsCurrent)? PublicAdventure(ushort id, AdventureCatalog catalog)
    {
        try
        {
            return owner.Execute<(AdventureSnapshot, ChannelIdentity, Func<bool>)?>(() =>
            {
                if (!Ready || Selected?.Id != id || ChannelEntry is not { } entry) return null;
                long epoch = SelectionEpoch;
                var channel = entry.Identity;
                var snapshot = ReadAdventure(catalog, DateTimeOffset.UtcNow);
                return (snapshot, channel, () => owner.IsCurrent && Ready && SelectionEpoch == epoch && Selected?.Id == id &&
                    ChannelEntry?.Identity == channel);
            });
        }
        catch (InvalidOperationException) when (!owner.IsCurrent) { return null; }
    }

    internal PublicCharacterSnapshot? PublicCharacter(ushort characterId)
    {
        try
        {
            return owner.Execute(() =>
            {
                if (!Ready || Selected is not { } character || character.Id != characterId) return null;
                long epoch = SelectionEpoch;
                var phase = Phase;
                bool pcRoom = PremiumPcRoom;
                long displayVersion = owner.Display.Version;
                long guildVersion = guildBuffProjectionVersion;
                ushort returningType = ReturningAdventurerType;
                // 发布在请求者账号锁内检查：只读目标的失效标记，不再获取目标账号锁。
                bool Online() => owner.IsCurrent && Ready && SelectionEpoch == epoch && Selected?.Id == characterId;
                bool Current() => Online() && ReturningAdventurerType == returningType;
                bool Unchanged() => Current() && displayVersion == owner.Display.Version && Phase == phase && ReferenceEquals(Selected, character);
                return new PublicCharacterSnapshot(character, ChannelEntry?.Identity ?? default, Phase,
                    DisplayAdventureLevel(), DisplayAdventureName(), pcRoom, Current, Unchanged)
                    {Online = Online, PvpGrade=ReadPvpGrade(character), ReturningAdventurerType=returningType,
                        GuildBenefits = projectedGuildCharacter == characterId && projectedGuildEpoch == epoch ? [.. projectedGuildBenefits] : [],
                        PcRoomBuffId = pcRoom ? PcRoomBuffId : 0,
                        ProfileCurrent = () => displayVersion == owner.Display.Version && guildVersion == Volatile.Read(ref guildBuffProjectionVersion) && PremiumPcRoom == pcRoom,
                        ArenaSkills=UsesArenaSkills,ArenaLearning=UsesArenaSkills ? ReadSkillLearning(character) : null};
            });
        }
        catch (InvalidOperationException error) when (error.Message == "Stale account generation")
        {
            return null;
        }
    }
}
