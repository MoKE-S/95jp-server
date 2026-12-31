using DfoServer.Game.Social;

namespace DfoServer.Game.Session;

internal sealed partial class GameSession
{
    // 选角期间好友列表先于同屏入城。只读对方上次发布的选角身份，不在本连接门内捕获对方 owner。
    internal volatile PublicCharacterSnapshot? SocialIdentity;
    internal Action<GameSession>? SocialDisplayChanged { get; set; }
    internal bool OwnsTownActor(long generation, long epoch, long? departureEpoch) =>
        owner.Generation == generation && (departureEpoch ?? SelectionEpoch) == epoch;
    internal bool DisplayMatches(PublicCharacterSnapshot identity) => identity.Online() && Selected is { } character &&
        identity.Appearance == SocialAppearance.Of(character, ReturningAdventurerType, PremiumPcRoom);

    internal PublicCharacterSnapshot? PublishSocialIdentity(ushort id)
    {
        try
        {
            return owner.Execute(() =>
            {
                if (PublicCharacter(id) is not { } snapshot) return null;
                SocialIdentity = snapshot;
                return snapshot;
            });
        }
        catch (InvalidOperationException) when (!owner.IsCurrent) { return null; }
    }

    internal bool IsOnlineMember(ushort id) => owner.IsCurrent && Ready && Selected?.Id == id;
    public Action<SocialView>? SocialNoticeArrived { get; set; }
    public Action<SocialPeer[], Func<bool>, bool>? SocialEndpointsArrived { get; set; }
    public Action<string, Func<bool>>? SocialAccountDeleted { get; set; }

    // 在源账号锁内固定身份；接收者发送泵只读失效标记，不能再取源账号锁。
    internal Func<bool> CaptureSocialPresenceGuard()
    {
        try
        {
            return owner.Execute(() =>
            {
                long epoch = SelectionEpoch;
                bool ready = Ready;
                ushort? character = Selected?.Id;
                return new Func<bool>(() => owner.IsCurrent && SelectionEpoch == epoch &&
                    Ready == ready && Selected?.Id == character);
            });
        }
        // 目录尚未清理的旧会话已离线；调用方仍须复核目录未被新会话替换。
        catch (InvalidOperationException) when (!owner.IsCurrent) { return () => !owner.IsCurrent; }
    }

    public SocialActor? CaptureSocialActor()
    {
        try
        {
            return owner.Execute(() => Ready && Selected is { } character
                ? new SocialActor(owner, this, character, SelectionEpoch) : null);
        }
        catch (InvalidOperationException) when (!owner.IsCurrent) { return null; }
    }
}
