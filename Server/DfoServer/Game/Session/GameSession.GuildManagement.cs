using DfoServer.Game.Characters;
using DfoServer.Game.Guild;

namespace DfoServer.Game.Session;

internal sealed record GuildManagementReceipt(Character Character, GuildManagementState? State, bool Joined,
    Func<bool> IsCurrent, Func<bool> IsProgressCurrent)
{
    public bool EvacuatedHall { get; init; }
    public bool GradeChanged { get; init; }
    public bool ActorChanged { get; init; }
    public bool AuraChanged { get; init; }
}

internal sealed partial class GameSession
{
    long guildManagementVersion;
    long guildProgressVersion;

    public GuildPanelQuery? CaptureGuildProgress(uint guildId) => owner.Execute(() =>
    {
        if (!Ready || Selected is not { } character || character.Guild?.Id != guildId) return null;
        long epoch = SelectionEpoch, version = ++guildProgressVersion;
        return new GuildPanelQuery(character.Id, () => owner.IsCurrent && Ready && SelectionEpoch == epoch &&
            Selected?.Id == character.Id && Selected.Guild?.Id == guildId && guildProgressVersion == version);
    });
    public Action<GuildManagementNotice>? GuildManagementNoticeArrived { private get; set; }

    public GuildManagementIdentity? CaptureGuildManagement(bool requireTown = true)
    {
        try
        {
            return owner.Execute(() =>
            {
                if (!Ready || Selected is not { } character || requireTown && Phase != SessionPhase.Town) return null;
                long epoch = SelectionEpoch;
                bool Current() => owner.IsCurrent && Ready && SelectionEpoch == epoch && Selected?.Id == character.Id &&
                    (!requireTown || Phase == SessionPhase.Town);
                return new GuildManagementIdentity(this, owner, character.Id, character.Name, epoch,
                    ChannelEntry?.Identity ?? default, Current) { Delivery = GuildManagementNoticeArrived };
            });
        }
        catch (InvalidOperationException) when (!owner.IsCurrent) { return null; }
    }

    public bool TryDeliverGuildManagement(ushort characterId, GuildManagementNotice notice)
    {
        try
        {
            long epoch = SelectionEpoch;
            var delivery = owner.Execute(() => Ready && SelectionEpoch == epoch && Selected?.Id == characterId &&
                (notice.Kind != GuildManagementNoticeKind.Invite || Phase == SessionPhase.Town)
                    ? GuildManagementNoticeArrived : null);
            if (delivery is null) return false;
            delivery(notice with { Recipient = (characterId, epoch) });
            return true;
        }
        catch (InvalidOperationException) when (!owner.IsCurrent) { return false; }
    }

    public GuildManagementReceipt? RefreshGuildManagement(IGuildManagementStore store, uint expectedGuild,
        (ushort Id, long Epoch)? recipient = null)
    {
        try
        {
            return owner.Execute(() =>
            {
                if (!Ready || Selected is not { } character || recipient is { } target &&
                    (target.Id != character.Id || target.Epoch != SelectionEpoch)) return null;
                var state = store.ReadGuildManagement(owner, character.Id);
                // 旧退会或编辑通知不能覆盖后来加入的另一个公会。
                if (state is not null && state.Guild.Id != expectedGuild) return null;
                bool joined = state is not null && character.Guild?.Id != state.Guild.Id;
                bool gradeChanged = character.Guild?.Grade != state?.Grade;
                bool actorChanged = character.Guild?.Id != state?.Guild.Id || character.Guild?.Name != state?.Guild.Name ||
                    character.Guild?.Appearance != state?.Guild.Appearance;
                bool auraChanged = (character.Guild?.Appearance.AuraMark ?? uint.MaxValue) != (state?.Guild.Appearance.AuraMark ?? uint.MaxValue) ||
                    (character.Guild?.Appearance.AuraFrame ?? uint.MaxValue) != (state?.Guild.Appearance.AuraFrame ?? uint.MaxValue);
                Selected = character with { Guild = state?.Guild };
                bool evacuated = state is null && Phase == SessionPhase.Town && towns.IsGuildHall(character.Position, completed);
                if (evacuated)
                {
                    var back = character.Return is { } saved && !towns.IsGuildHall(saved, completed)
                        ? saved : towns.InitialReturn;
                    Selected = repository.Save(owner, Selected, back, back);
                }
                var installed = Selected;
                long epoch = SelectionEpoch;
                long version = ++guildManagementVersion;
                long progress = ++guildProgressVersion;
                bool Current() => owner.IsCurrent && Ready && SelectionEpoch == epoch &&
                    guildManagementVersion == version && Selected?.Id == installed.Id && Selected.Guild == installed.Guild &&
                    (!evacuated || ReferenceEquals(Selected, installed));
                return new GuildManagementReceipt(installed, state, joined, Current, () => Current() && guildProgressVersion == progress)
                    { EvacuatedHall = evacuated, GradeChanged = gradeChanged, ActorChanged = actorChanged, AuraChanged = auraChanged };
            });
        }
        catch (InvalidOperationException) when (!owner.IsCurrent) { return null; }
    }
}
