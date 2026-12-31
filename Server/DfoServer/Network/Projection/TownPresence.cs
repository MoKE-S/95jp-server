using DfoServer.Game.Accounts;
using DfoServer.GameWorld.Towns;
using DfoServer.Game.Characters;
using DfoServer.Network.Builders;
using DfoServer.GameWorld.Channels;
using DfoServer.Game.Town;
using DfoServer.Game.Settings;
using DfoServer.Game.ExpertJob;
using DfoServer.Game.Raids;

namespace DfoServer.Network.Projection;

internal sealed class TownPresence(TownCatalog towns, ChannelIdentity channel = default, TimeProvider? clock = null,
    GameDebugSettings? debugSettings = null, ExpertJobStoreBoard? expertStores = null, MarriageAppearance? marriage = null)
{
    internal MarriageAppearance? MarriageAppearance => marriage;
    sealed record Scene(ChannelIdentity Channel, byte Town, byte Area, string Map, string? RoomAccount, RaidTownScene Raid);
    sealed class Member(AccountOwners.Lease owner, GameConnectionSender sender, Scene scene, Character character, long serial, string adventureName)
    {
        public AccountOwners.Lease Owner { get; } = owner;
        public GameConnectionSender Sender { get; } = sender;
        public Scene Scene { get; set; } = scene;
        public Character Character { get; set; } = character;
        public DfoServer.Game.Pvp.PvpDisplayGrade PvpGrade { get; set; }
        public ushort ScaledSpeed { get; set; } = 100;
        public string AdventureName { get; set; } = adventureName;
        public long Serial { get; set; } = serial;
        public RaidTownScope Scope { get; set; } = RaidTownScope.Public;
        public ChannelIdentity Channel => Scene.Channel;
        public AppearanceBodies? Appearance { get; set; }
        public Character? AppearanceSource { get; set; }
        public long AppearanceSecond { get; set; }
        public bool AppearancePcRoom { get; set; }
        public ushort AppearanceReturning { get; set; }
    }

    readonly object gate = new();
    readonly Dictionary<GameConnectionSender, Member> members = [];
    readonly Dictionary<ushort, Member> characters = [];
    readonly Dictionary<Scene, HashSet<Member>> scenes = [];
    long serial;
    public bool CanInteract(AccountOwners.Lease first, ushort firstId, AccountOwners.Lease second, ushort secondId)
    {
        lock (gate)
            return characters.TryGetValue(firstId, out var a) && characters.TryGetValue(secondId, out var b) &&
                ReferenceEquals(a.Owner, first) && ReferenceEquals(b.Owner, second) && first.IsCurrent && second.IsCurrent &&
                a.Scope.IsCurrent && b.Scope.IsCurrent &&
                a.Scene == b.Scene && (a.Scene.RoomAccount is null || a.Scene.RoomAccount.StartsWith("guild:", StringComparison.Ordinal));
    }

    Scene SceneOf(AccountOwners.Lease owner, Character character, ChannelIdentity identity, RaidTownScope scope)
    {
        // 与聊天共用 TownCatalog.Scene 的场景定位（PVF 地图阶段 + 房间判定），避免两处各算一份；
        // 频道与房间账号在这里补齐。
        var town = towns.Scene(character.Position, character.CompletedQuests.ToHashSet());
        return new(identity, town.Town, town.Area, town.Map, town.OwnerKey(owner.Account,character.Id,
            character.Guild?.Id ?? 0,
            character.Marriage is { State: 4 } marriage && marriage.IsMember(character.Id) ? marriage.Id : null,
            character.WeddingHall?.CeremonyId), scope.Scene);
    }

    Func<bool> CaptureVisibility(Member source, Member target, Func<Character, Character, bool>? recipient = null)
    {
        long sourceSerial = source.Serial, targetSerial = target.Serial;
        return () => Visible(source, target, sourceSerial, targetSerial, recipient);
    }
    bool Visible(Member source, Member target, long sourceSerial, long targetSerial,
        Func<Character, Character, bool>? recipient = null)
    {
        lock (gate)
            return members.TryGetValue(source.Sender, out var current) && ReferenceEquals(current, source) &&
                members.TryGetValue(target.Sender, out var currentTarget) && ReferenceEquals(currentTarget, target) &&
                source.Serial == sourceSerial && target.Serial == targetSerial && source.Scope.IsCurrent && target.Scope.IsCurrent &&
                source.Scene == target.Scene && source.Owner.IsCurrent && target.Owner.IsCurrent &&
                recipient?.Invoke(source.Character, target.Character) != false;
    }
    readonly record struct Bodies(ReadOnlyMemory<byte> Actor, ReadOnlyMemory<byte> State, ReadOnlyMemory<byte> Position,
        ReadOnlyMemory<byte> Area, ReadOnlyMemory<byte> GuildAura, IReadOnlyList<byte[]> EchonSets);
    readonly record struct AppearanceBodies(ReadOnlyMemory<byte> Actor, ReadOnlyMemory<byte> State,
        ReadOnlyMemory<byte> GuildAura, IReadOnlyList<byte[]> EchonSets);

    // 只忽略移动提交改变的位置、返回点和revision；其它Actor输入变化必须重建。
    static bool SameAppearance(Character before, Character after) =>
        before.Id == after.Id && before.Name == after.Name && before.Job == after.Job &&
        before.GrowType == after.GrowType && before.Level == after.Level &&
        before.Emotion == after.Emotion && before.CloneTitleItemId == after.CloneTitleItemId &&
        before.BlacklistCount == after.BlacklistCount && before.VisibilityFlags == after.VisibilityFlags &&
        before.ExpertJobType == after.ExpertJobType && before.ExpertJobExperience == after.ExpertJobExperience &&
        before.IsPvpPrivate == after.IsPvpPrivate && ReferenceEquals(before.Inventory, after.Inventory) &&
        ReferenceEquals(before.Learning, after.Learning) && ReferenceEquals(before.Skills, after.Skills) &&
        ReferenceEquals(before.Guild, after.Guild) && ReferenceEquals(before.Marriage, after.Marriage) &&
        ReferenceEquals(before.Disguise, after.Disguise) && ReferenceEquals(before.DungeonState, after.DungeonState);

    Bodies Capture(Member source, bool clearGuildAura = false)
    {
        var c = source.Character;
        long second = (clock ?? TimeProvider.System).GetUtcNow().ToUnixTimeSeconds();
        bool pcRoom = debugSettings?.PremiumPcRoom == true;
        ushort returning = debugSettings?.AdventurerBenefits?.ReturningUntil(source.Owner.Account, second) > 0 ? (ushort)1 : (ushort)0;
        // Actor的期限消费者均取整数秒；跨秒重建覆盖礼遇、黑钻、皮肤、变身和回归到期。
        // 缓存仅归当前Member，旧包体保持只读，队列仍持有完整补实体快照并按原规则计费。
        if (source.Appearance is not { } appearance || source.AppearanceSecond != second ||
            source.AppearancePcRoom != pcRoom || source.AppearanceReturning != returning ||
            source.AppearanceSource is not { } previous || !SameAppearance(previous, c))
        {
            appearance = new(TownPackets.Actor(c, source.PvpGrade, source.Channel, second, source.AdventureName,
                premiumPcRoom: pcRoom, returningAdventurerType: returning, marriage: marriage), TownPackets.ActorState(c.Id),
                c.Guild?.Appearance.HasAura == true ? TownPackets.GuildAura(c) : default,
                DfoServer.Network.Builders.Inventory.EchonEquipmentPackets.Snapshot(c));
            source.Appearance = appearance;
            source.AppearanceSource = c;
            source.AppearanceSecond = second;
            source.AppearancePcRoom = pcRoom;
            source.AppearanceReturning = returning;
        }
        return new(appearance.Actor, appearance.State, TownPackets.Position(c, false, source.ScaledSpeed),
            TownPackets.Position(c, true), clearGuildAura && appearance.GuildAura.IsEmpty ? TownPackets.GuildAura(c) : appearance.GuildAura,
            appearance.EchonSets);
    }
    RemoteTownActor Projection(Member source, Member target, Bodies bodies) =>
        new(source.Character.Id, source.Serial, bodies.Actor, bodies.State, bodies.Position, CaptureVisibility(source, target))
        {
            Area = bodies.Area, GuildAura = bodies.GuildAura, EchonSets = bodies.EchonSets,
            Stamp = new(source.Owner.Generation, source.Sender.TownActorSelection?.Invoke() ?? -1,
                Game.Session.SocialAppearance.Of(source.Character, source.AppearanceReturning, source.AppearancePcRoom))
        };

    void PublishMarriage(Member source, Member target, bool clear = false)
    {
        if (marriage is null || !clear && source.Character.Marriage?.Active != true) return;
        target.Sender.PostScene(1016, marriage.Body(source.Character), "town_peer_marriage", CaptureVisibility(source, target));
    }

    void RemoveCore(GameConnectionSender sender, byte[]? departureEffect = null, byte[]? prepareEffect = null, byte[]? destinationArea = null,
        IReadOnlySet<ushort>? preserveActors = null)
    {
        if (!members.Remove(sender, out var departed))
            return;
        characters.Remove(departed.Character.Id);
        expertStores?.TryClose(departed.Character.Id, out _);
        var scene = scenes[departed.Scene];
        scene.Remove(departed);
        if (scene.Count == 0)
            scenes.Remove(departed.Scene);
        sender.InvalidateScene();
        // 取消回调在异步执行时也按精确成员身份清理。
        foreach (var target in scene)
            target.Sender.Leave(departed.Character.Id, departed.Serial, departureEffect,
                departureEffect is null ? null : () => departed.Owner.IsCurrent, prepareEffect, destinationArea,
                hideActor: preserveActors?.Contains(target.Character.Id) == true);
    }

    public void Join(AccountOwners.Lease owner, GameConnectionSender sender, Character character, ChannelIdentity? entry = null,
        string adventureName = "", DfoServer.Game.Pvp.PvpDisplayGrade pvpGrade = default, RaidTownScope? scope = null) => owner.Execute(() =>
    {
        lock (gate)
        {
            RemoveCore(sender);
            // 同一角色被新generation选中时，只清理旧连接成员，不允许其稍后删掉新成员。
            if (characters.TryGetValue(character.Id, out var old))
                RemoveCore(old.Sender);
            var capturedScope = scope ?? RaidTownScope.Public;
            var joined = new Member(owner, sender, SceneOf(owner, character, entry ?? channel, capturedScope), character, ++serial, adventureName)
                { PvpGrade = pvpGrade, Scope = capturedScope };
            members.Add(sender, joined);
            characters.Add(character.Id, joined);
            if (!scenes.TryGetValue(joined.Scene, out var scene))
                scenes.Add(joined.Scene, scene = []);
            scene.Add(joined);
            if (scene.Count == 1)
                return true;
            var bodies = Capture(joined);
            foreach (var peer in scene)
            {
                if (ReferenceEquals(peer, joined)) continue;
                sender.Enter(Projection(peer, joined, Capture(peer)));
                peer.Sender.Enter(Projection(joined, peer, bodies));
                PublishMarriage(peer, joined);
                PublishMarriage(joined, peer);
                if (expertStores?.TryGet(peer.Character.Id, out var store) == true)
                {
                    var visible = CaptureVisibility(peer, joined);
                    sender.PostScene((ushort)NotiPacketType.CREATE_EXPERT_JOB_STORE,
                        ExpertJobPackets.CreateStoreNotice(store), "expert_job_existing_store",
                        () => visible() && expertStores.TryGet(store.OwnerId, out var live) && live.Instance == store.Instance);
                }
            }

            return true;
        }
    });
    public void Move(AccountOwners.Lease owner, GameConnectionSender sender, Character character, ushort scaledSpeed = 100,
        RaidTownScope? scope = null) => owner.Execute(() =>
    {
        lock (gate)
        {
            if (!members.TryGetValue(sender, out var source) || !ReferenceEquals(source.Owner, owner) || source.Character.Id != character.Id)
                throw new InvalidOperationException("Town move without current membership");
            bool changed = source.Character.Position != character.Position || source.ScaledSpeed != scaledSpeed;
            if (AlignPhase(source, character, "Town move without current membership", scope ?? source.Scope, scaledSpeed))
                return true;
            source.Character = character;
            // 实时速度只归本次场景成员，不加入角色位置或持久化快照。
            source.ScaledSpeed = scaledSpeed;
            if (!changed) return true;
            var scene = scenes[source.Scene];
            if (scene.Count == 1)
                return true;
            var bodies = Capture(source);
            foreach (var target in scene)
            {
                if (ReferenceEquals(target, source)) continue;
                target.Sender.Move(Projection(source, target, bodies));
            }
            return true;
        }
    });
    // 同一场景换装只更新快照。完成任务换成新的 PVF 阶段时先迁场景，再按入场投递。
    public void Refresh(AccountOwners.Lease owner, GameConnectionSender sender, Character character, string? adventureName = null,
        bool broadcast = true, bool marriageOnly = false, DfoServer.Game.Pvp.PvpDisplayGrade? pvpGrade = null, bool allowMissing = false,
        RaidTownScope? scope = null, bool sameAreaOnly = false) => owner.Execute(() =>
    {
        lock (gate)
        {
            if (!members.TryGetValue(sender, out var source) || !ReferenceEquals(source.Owner, owner) || source.Character.Id != character.Id)
            {
                if (allowMissing) return false;
                throw new InvalidOperationException("外观刷新缺少当前场景成员");
            }
            // 团通知可能落在位置已提交而真实旅行尚未发布的窗口；由原旅行完成跨区清场。
            if (sameAreaOnly && (source.Scene.Town != character.Position.Town || source.Scene.Area != character.Position.Area))
                return false;
            if (adventureName is not null) source.AdventureName = adventureName;
            if (pvpGrade is { } grade) source.PvpGrade = grade;
            if (AlignPhase(source, character, "外观刷新缺少当前场景成员", scope ?? source.Scope))
                return true;
            bool clearMarriage = source.Character.Marriage?.Active == true && character.Marriage?.Active != true;
            bool clearGuildAura = source.Character.Guild?.Appearance.HasAura == true && character.Guild?.Appearance.HasAura != true;
            source.Character = character;
            source.Appearance = null;
            if (!broadcast) return true;
            var scene = scenes[source.Scene];
            if (scene.Count == 1)
                return true;
            if (marriageOnly)
            {
                foreach (var target in scene)
                    if (!ReferenceEquals(target, source)) PublishMarriage(source, target, clearMarriage);
                return true;
            }
            var bodies = Capture(source, clearGuildAura);
            foreach (var target in scene)
            {
                if (ReferenceEquals(target, source)) continue;
                target.Sender.Refresh(Projection(source, target, bodies));
                PublishMarriage(source, target, clearMarriage);
            }
            return true;
        }
    });
    // 完成任务会换掉同一城镇区域的 PVF 阶段。人还在，只是地图路径变了。
    // 旧阶段同屏离场，新阶段入场；城镇或区域变了仍视为没有当前成员。
    bool AlignPhase(Member source, Character character, string mismatch, RaidTownScope scope, ushort? scaledSpeed = null)
    {
        if (source.Scope == scope && source.Character.Position.Town == character.Position.Town &&
            source.Character.Position.Area == character.Position.Area &&
            source.Character.CompletedQuests == character.CompletedQuests &&
            (source.Character.Guild?.Id ?? 0) == (character.Guild?.Id ?? 0) &&
            source.Character.Marriage == character.Marriage &&
            source.Character.WeddingHall == character.WeddingHall)
            return false;
        var next = SceneOf(source.Owner, character, source.Channel, scope);
        if (source.Scene == next && source.Scope == scope)
            return false;
        if (next.Channel != source.Channel || next.Town != source.Scene.Town || next.Area != source.Scene.Area)
            throw new InvalidOperationException(mismatch);
        if (scaledSpeed is { } speed) source.ScaledSpeed = speed;
        var previous = scenes[source.Scene];
        previous.Remove(source);
        if (previous.Count == 0)
            scenes.Remove(source.Scene);
        else
            foreach (var target in previous)
                target.Sender.Leave(source.Character.Id, source.Serial, hideActor: true);
        // 同town/area不能借异区23隐藏实体；阶段隔离只隐藏地图实体，不销毁队伍引用。
        var cleared = source.Sender.ClearScene(SceneActorClear.Hide);
        cleared.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        source.Scene = next;
        source.Scope = scope;
        source.Serial = ++serial;
        source.Character = character;
        source.Appearance = null;
        if (!scenes.TryGetValue(next, out var scene))
            scenes.Add(next, scene = []);
        scene.Add(source);
        if (scene.Count == 1)
            return true;
        var bodies = Capture(source);
        foreach (var peer in scene)
        {
            if (ReferenceEquals(peer, source)) continue;
            source.Sender.Enter(Projection(peer, source, Capture(peer)));
            peer.Sender.Enter(Projection(source, peer, bodies));
            PublishMarriage(peer, source);
            PublishMarriage(source, peer);
            if (expertStores?.TryGet(peer.Character.Id, out var store) == true)
            {
                var visible = CaptureVisibility(peer, source);
                source.Sender.PostScene((ushort)NotiPacketType.CREATE_EXPERT_JOB_STORE,
                    ExpertJobPackets.CreateStoreNotice(store), "expert_job_existing_store",
                    () => visible() && expertStores.TryGet(store.OwnerId, out var live) && live.Instance == store.Instance);
            }
        }
        return true;
    }

    // 精确清理仅持成员锁，不获取任何账号锁。
    public void Remove(GameConnectionSender sender, byte[]? departureEffect = null, byte[]? prepareEffect = null, byte[]? destinationArea = null,
        IReadOnlySet<ushort>? preserveActors = null)
    {
        lock (gate)
            RemoveCore(sender, departureEffect, prepareEffect, destinationArea, preserveActors);
    }
    public int Count { get { lock (gate) return members.Count; } }
    public bool SharesScene(ushort first, ushort second)
    {
        lock (gate)
            return characters.TryGetValue(first, out var a) && characters.TryGetValue(second, out var b) &&
                a.Owner.IsCurrent && b.Owner.IsCurrent && a.Scope.IsCurrent && b.Scope.IsCurrent && a.Scene == b.Scene;
    }

    // 原生宠物通知直接更新既有实体；复用同一场景及发送队列，不为此重发Actor或创建另一套在线目录。
    public void Publish(AccountOwners.Lease owner, GameConnectionSender sender, ushort opcode, byte[] body, string action,
        Func<Character, Character, bool>? recipient = null) => owner.Execute(() =>
    {
        lock (gate)
        {
            if (!members.TryGetValue(sender, out var source) || !ReferenceEquals(source.Owner, owner)) return false;
            // 持成员锁期间仅同步入有界队列；发送器以CancelAsync异步清理，不重入修改scene。
            foreach (var target in scenes[source.Scene])
                if (!ReferenceEquals(target, source) && recipient?.Invoke(source.Character, target.Character) != false)
                    target.Sender.Post(0, opcode, body, action, CaptureVisibility(source, target, recipient));
            return true;
        }
    });

    // 只读取既有成员快照，不取目标账号锁；房间成员不能作为别人传送的落点。
    public TeleportTarget? TeleportTarget(ChannelIdentity channel, string? name = null, int characterId = -1)
    {
        lock (gate)
        {
            var member = characterId > 0 && characterId <= ushort.MaxValue ? characters.GetValueOrDefault((ushort)characterId) :
                members.Values.FirstOrDefault(value => string.Equals(value.Character.Name, name, StringComparison.OrdinalIgnoreCase));
            return member is not null && member.Owner.IsCurrent && member.Channel == channel && member.Scene.RoomAccount is null
                ? new(member.Character.Id, member.Character.Name, member.Character.Position, member.Channel, member.Serial,
                    member.Character.Level, member.Character.Job, member.Character.GrowType) : null;
        }
    }
    public bool CurrentTeleportTarget(TeleportTarget target) => TeleportTarget(target.Channel, characterId: target.CharacterId) == target;
}
