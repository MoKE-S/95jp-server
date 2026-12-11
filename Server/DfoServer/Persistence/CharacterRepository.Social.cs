using System.Data.Common;
using DfoServer.Game.Social;
using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : ISocialStore
{
    public AccountFriendGroup[] AccountGroups(SocialActor actor) => actor.Execute(() =>
    {
        using var db = database.Open();

        var result = AccountGroupsInTransaction(db, null, actor);
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal AccountFriendGroup[] AccountGroupsInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction? tx, SocialActor actor)
    {
        using var query = db.CreateCommand(); query.Transaction = tx;
        query.CommandText = "SELECT slot,icon,name FROM account_social_groups WHERE account=@account ORDER BY slot";
        GuildBind(query, "@account", actor.Owner.Account);
        var groups = new List<AccountFriendGroup>(4);
        using var row = query.ExecuteReader();
        while (row.Read())
        {
            if (row.GetInt32(0) != groups.Count) throw new InvalidDataException("冒险团分组槽位不连续");
            groups.Add(new(checked((byte)row.GetInt32(1)), DirectoryName(row, 2)));
        }
        if (groups.Count == 0) return AccountFriendGroup.Defaults();
        var result = groups.ToArray();
        if (!AccountFriendGroup.Valid(result)) throw new InvalidDataException("冒险团分组存档非法或不完整");
        return result;
    }
    public void SaveAccountGroups(SocialActor actor, AccountFriendGroup[] groups)
    {
        // 防止调用方在校验与事务之间替换数组元素；记录本身不可变。
        groups = groups.ToArray();
        if (!AccountFriendGroup.Valid(groups)) throw new InvalidDataException("冒险团分组存档输入非法");
        actor.Execute(() =>
        {
            using var db = database.Open();
            using var write = database.BeginWrite(db, "CharacterRepository.SaveAccountGroups");
            using var tx = write.Transaction;

        var result = SaveAccountGroupsInTransaction(db, tx, out bool commit, actor, groups);
        if (commit) tx.Commit();
        return result;
    });
    }

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal bool SaveAccountGroupsInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, SocialActor actor, AccountFriendGroup[] groups)
    {
        commit = false;
        groups = groups.ToArray();
        if (!AccountFriendGroup.Valid(groups)) throw new InvalidDataException("冒险团分组存档输入非法");
            using var command = db.CreateCommand(); command.Transaction = tx;
            GuildBind(command, "@account", actor.Owner.Account);
            command.CommandText = "DELETE FROM account_social_groups WHERE account=@account";
            command.ExecuteNonQuery();
            var slot = IntegerParameter(command, "@slot");
            var icon = IntegerParameter(command, "@icon");
            var name = TextParameter(command, "@name");
            command.CommandText = "INSERT INTO account_social_groups(account,slot,icon,name) VALUES(@account,@slot,@icon,@name)";
            for (int i = 0; i < groups.Length; i++)
            {
                slot.Value = i; icon.Value = groups[i].Icon; name.Value = groups[i].Name;
                if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("冒险团分组提交失败");
            }
            commit = true;
            return true;
    }
    const string SocialPersonColumns = "c.account,c.id,c.name,c.level,c.job,c.grow_type,CASE WHEN a.name_initialized=1 THEN a.name ELSE '' END,COALESCE(a.level,1)";
    const string AccountPersonColumns = "x.account_id,COALESCE(c.id,0),COALESCE(c.name,''),COALESCE(c.level,1),COALESCE(c.job,0),COALESCE(c.grow_type,0),CASE WHEN a.name_initialized=1 THEN a.name ELSE '' END,COALESCE(a.level,1)";
    static SocialPerson ReadSocialPerson(DbDataReader row) => new(DirectoryName(row, 0), checked((ushort)row.GetInt32(1)),
        DirectoryName(row, 2), checked((byte)row.GetInt32(3)), checked((byte)row.GetInt32(4)), checked((byte)row.GetInt32(5)),
        DirectoryName(row, 6), row.GetInt32(7));
    static SocialPerson? FindSocialPerson(DbConnection db, DbTransaction? tx, string name, bool adventure)
    {
        using var query = db.CreateCommand();
        query.Transaction = tx;
        query.CommandText = adventure
            ? $"SELECT {AccountPersonColumns} FROM accounts x JOIN account_adventures a ON a.account=x.account_id " +
                "LEFT JOIN characters c ON c.id=(SELECT c2.id FROM characters c2 WHERE c2.account=x.account_id ORDER BY c2.slot,c2.id LIMIT 1) WHERE a.name_initialized=1 AND a.name=@name"
            : $"SELECT {SocialPersonColumns} FROM characters c LEFT JOIN account_adventures a ON a.account=c.account WHERE " + (db is SqliteConnection ? "c.name=@name" : "c.__r95_name_key=" + CharacterDirectorySchema.NameKey("@name"));
        GuildBind(query, "@name", name);
        using var row = query.ExecuteReader();
        return row.Read() ? ReadSocialPerson(row) : null;
    }
    public SocialPerson? FindSocialPerson(string name, bool adventure = false)
    {
        using var db = database.Open();

        var result = FindSocialPersonInTransaction(db, null, name, adventure);
        return result;
    }

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal SocialPerson? FindSocialPersonInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction? tx, string name, bool adventure = false)
    {
        return FindSocialPerson(db, tx, name, adventure);
    }
    public SocialLink[] CharacterLinks(ushort owner, bool blocked)
    {
        using var db = database.Open();

        var result = CharacterLinksInTransaction(db, null, owner, blocked);
        return result;
    }

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal SocialLink[] CharacterLinksInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction? tx, ushort owner, bool blocked)
    {
        using var query = db.CreateCommand(); query.Transaction = tx;
        query.CommandText = $"SELECT {SocialPersonColumns},l.created,l.memo FROM character_social_links l JOIN characters c ON c.id=l.target_id " +
            "LEFT JOIN account_adventures a ON a.account=c.account WHERE l.owner_id=@owner AND l.kind=@kind ORDER BY l.created,c.id";
        GuildBind(query, "@owner", owner);
        GuildBind(query, "@kind", blocked ? 1 : 0);
        var rows = new List<SocialLink>();
        using var row = query.ExecuteReader();
        while (row.Read()) rows.Add(new(ReadSocialPerson(row), DateTimeOffset.FromUnixTimeSeconds(row.GetInt64(8)), DirectoryName(row, 9)));
        return rows.ToArray();
    }
    // 在查询观察者前固定水位。删除提交后只使受影响账号的旧端点和 Actor 发布失效。
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> friendRemovals = new(StringComparer.Ordinal);
    long friendRemovalRevision;

    public Func<string, bool> CaptureFriendPublications()
    {
        long revision = Volatile.Read(ref friendRemovalRevision);
        return account => friendRemovals.GetValueOrDefault(account) <= revision;
    }

    void AdvanceFriendRemoval(string account)
    {
        long revision = Interlocked.Increment(ref friendRemovalRevision);
        friendRemovals.AddOrUpdate(account, revision, (_, previous) => Math.Max(previous, revision));
    }

    public SocialResult ChangeCharacterLink(SocialActor actor, string name, bool blocked, bool remove, string memo, DateTimeOffset now) => actor.Execute(() =>
    {
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.ChangeCharacterLink");
        using var tx = write.Transaction;

        var result = ChangeCharacterLinkInTransaction(db, tx, out bool commit, actor, name, blocked, remove, memo, now);
        if (commit)
        {
            tx.Commit();
            if (remove && !blocked) AdvanceFriendRemoval(actor.Owner.Account);
        }
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal SocialResult ChangeCharacterLinkInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, SocialActor actor, string name, bool blocked, bool remove, string memo, DateTimeOffset now)
    {
        commit = false;
        var target = FindSocialPerson(db, tx, name, false);
        if (target is null) return new SocialResult(blocked ? (ushort)76 : (ushort)21);
        if (target.Id == actor.Character.Id) return new SocialResult(3);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        GuildBind(command, "@owner", actor.Character.Id);
        GuildBind(command, "@target", target.Id);
        GuildBind(command, "@kind", blocked ? 1 : 0);
        command.CommandText = "SELECT count(*) FROM character_social_links WHERE owner_id=@owner AND target_id=@target AND kind=@kind";
        bool exists = Convert.ToInt64(command.ExecuteScalar()) != 0;
        if (remove)
        {
            if (!exists) return new SocialResult(blocked ? (ushort)75 : (ushort)5);
            command.CommandText = "DELETE FROM character_social_links WHERE owner_id=@owner AND target_id=@target AND kind=@kind";
        }
        else
        {
            if (exists) return new SocialResult(blocked ? (ushort)74 : (ushort)0, target);
            command.CommandText = "SELECT count(*) FROM character_social_links WHERE owner_id=@owner AND kind=@kind";
            if (Convert.ToInt64(command.ExecuteScalar()) >= (blocked ? 100 : 64)) return new SocialResult(blocked ? (ushort)78 : (ushort)4);
            GuildBind(command, "@created", now.ToUnixTimeSeconds());
            GuildBind(command, "@memo", memo);
            command.CommandText = "INSERT INTO character_social_links(owner_id,target_id,kind,created,memo) VALUES(@owner,@target,@kind,@created,@memo)";
        }
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("社交关系提交失败");
        if (blocked)
        {
            command.CommandText = remove
                ? (db is SqliteConnection ? "UPDATE characters SET blacklist_count=max(blacklist_count-1,0) WHERE id=@target" : "UPDATE characters SET blacklist_count=GREATEST(blacklist_count-1,0) WHERE id=@target")
                : (db is SqliteConnection ? "UPDATE characters SET blacklist_count=min(blacklist_count+1,2147483647) WHERE id=@target" : "UPDATE characters SET blacklist_count=LEAST(blacklist_count+1,2147483647) WHERE id=@target");
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("被拉黑计分同步失败");
        }
        commit = true;
        return new SocialResult(0, target);
    }

    public SocialLink[] AccountFriends(string account)
    {
        using var db = database.Open();

        var result = AccountFriendsInTransaction(db, null, account);
        return result;
    }

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal SocialLink[] AccountFriendsInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction? tx, string account)
    {
        using var query = db.CreateCommand(); query.Transaction = tx;
        query.CommandText = $"SELECT {AccountPersonColumns},l.created,l.memo,l.group_id FROM account_social_links l " +
            "JOIN accounts x ON x.account_id=l.target_account " +
            "LEFT JOIN characters c ON c.id=(SELECT c2.id FROM characters c2 WHERE c2.account=x.account_id ORDER BY c2.slot,c2.id LIMIT 1) " +
            "LEFT JOIN account_adventures a ON a.account=x.account_id WHERE l.owner_account=@account ORDER BY l.created,l.target_account";
        GuildBind(query, "@account", account);
        var rows = new List<SocialLink>();
        using var row = query.ExecuteReader();
        while (row.Read()) rows.Add(new(ReadSocialPerson(row), DateTimeOffset.FromUnixTimeSeconds(row.GetInt64(8)), DirectoryName(row, 9), checked((byte)row.GetInt32(10))));
        return rows.ToArray();
    }

    public IReadOnlyDictionary<string, long> AccountLastSeenUnix(IEnumerable<string> accounts)
    {
        string[] distinct = accounts.Where(account => !string.IsNullOrEmpty(account))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (distinct.Length == 0) return new Dictionary<string, long>(StringComparer.Ordinal);
        using var db = database.Open();

        var result = AccountLastSeenUnixInTransaction(db, null, accounts);
        return result;
    }

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal IReadOnlyDictionary<string, long> AccountLastSeenUnixInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction? tx, IEnumerable<string> accounts)
    {
        string[] distinct = accounts.Where(account => !string.IsNullOrEmpty(account))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (distinct.Length == 0) return new Dictionary<string, long>(StringComparer.Ordinal);
        using var query = db.CreateCommand(); query.Transaction = tx;
        var placeholders = new string[distinct.Length];
        for (int i = 0; i < distinct.Length; i++)
        {
            placeholders[i] = "@account" + i;
            GuildBind(query, placeholders[i], distinct[i]);
        }
        query.CommandText = $"SELECT account,last_seen_unix FROM account_social_presence WHERE account IN ({string.Join(',', placeholders)})";
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        using var row = query.ExecuteReader();
        while (row.Read()) result[DirectoryName(row, 0)] = row.GetInt64(1);
        return result;
    }
    public AccountFriendRequest[] AccountRequests(string account)
    {
        using var db = database.Open();

        var result = AccountRequestsInTransaction(db, null, account);
        return result;
    }

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal AccountFriendRequest[] AccountRequestsInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction? tx, string account)
    {
        using var query = db.CreateCommand(); query.Transaction = tx;
        query.CommandText = $"SELECT {AccountPersonColumns},r.source_account,r.message,r.created FROM account_social_requests r " +
            "JOIN accounts x ON x.account_id=CASE WHEN r.source_account=@account THEN r.target_account ELSE r.source_account END " +
            "LEFT JOIN characters c ON c.id=(SELECT c2.id FROM characters c2 WHERE c2.account=x.account_id ORDER BY c2.slot,c2.id LIMIT 1) " +
            "LEFT JOIN account_adventures a ON a.account=x.account_id WHERE r.source_account=@account OR r.target_account=@account ORDER BY r.created";
        GuildBind(query, "@account", account);
        var rows = new List<AccountFriendRequest>();
        using var row = query.ExecuteReader();
        while (row.Read()) rows.Add(new(ReadSocialPerson(row), DirectoryName(row, 8) == account, DirectoryName(row, 9), row.GetInt64(10)));
        return rows.ToArray();
    }

    public SocialResult RequestAccountFriend(SocialActor actor, string adventure, string message, byte group, string memo, DateTimeOffset now) => actor.Execute(() =>
    {
        if (group > 4) return new SocialResult(3);
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.RequestAccountFriend");
        using var tx = write.Transaction;

        var result = RequestAccountFriendInTransaction(db, tx, out bool commit, actor, adventure, message, group, memo, now);
        if (commit) tx.Commit();
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal SocialResult RequestAccountFriendInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, SocialActor actor, string adventure, string message, byte group, string memo, DateTimeOffset now)
    {
        commit = false;
        if (group > 4) return new SocialResult(3);
        var target = FindSocialPerson(db, tx, adventure, true);
        if (target is null) return new SocialResult(3);
        if (target.Account == actor.Owner.Account) return new SocialResult(3);
        LockSocialAccounts(db, tx, actor.Owner.Account, target.Account);
        if (FindSocialPerson(db, tx, adventure, true)?.Account != target.Account) return new SocialResult(3);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        GuildBind(command, "@owner", actor.Owner.Account);
        GuildBind(command, "@target", target.Account);
        GuildBind(command, "@sender", actor.Character.Id);
        command.CommandText = "SELECT 1 FROM character_social_links l JOIN characters c ON c.id=l.owner_id WHERE c.account=@target AND l.target_id=@sender AND l.kind=1";
        if (command.ExecuteScalar() is not null) return new SocialResult(3);
        command.CommandText = "SELECT count(*) FROM account_social_links WHERE owner_account=@owner AND target_account=@target";
        if (Convert.ToInt64(command.ExecuteScalar()) != 0) return new SocialResult(4);
        command.CommandText = "SELECT count(*) FROM account_social_requests WHERE source_account=@owner OR target_account=@owner";
        if (Convert.ToInt64(command.ExecuteScalar()) >= 100) return new SocialResult(4);
        command.CommandText = "SELECT count(*) FROM account_social_requests WHERE source_account=@target OR target_account=@target";
        if (Convert.ToInt64(command.ExecuteScalar()) >= 100) return new SocialResult(4);
        command.CommandText = "SELECT count(*) FROM account_social_requests WHERE source_account=@owner AND target_account=@target OR source_account=@target AND target_account=@owner";
        if (Convert.ToInt64(command.ExecuteScalar()) != 0) return new SocialResult(4);
        command.CommandText = "INSERT INTO account_social_requests(source_account,target_account,message,created,memo,group_id) VALUES(@owner,@target,@message,@created,@memo,@group)";
        GuildBind(command, "@message", message);
        GuildBind(command, "@memo", memo);
        GuildBind(command, "@group", group);
        GuildBind(command, "@created", now.ToUnixTimeSeconds());
        command.ExecuteNonQuery();
        commit = true;
        return new SocialResult(0, target);
    }

    public SocialResult ResolveAccountFriend(SocialActor actor, string adventure, bool accept, bool remove, bool cancel, string memo = "", byte group = 0) => actor.Execute(() =>
    {
        if (group > 4) return new SocialResult(3);
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.ResolveAccountFriend");
        using var tx = write.Transaction;

        var result = ResolveAccountFriendInTransaction(db, tx, out bool commit, actor, adventure, accept, remove, cancel, memo, group);
        if (commit)
        {
            tx.Commit();
            if (remove)
            {
                AdvanceFriendRemoval(actor.Owner.Account);
                AdvanceFriendRemoval(result.Person!.Account);
            }
        }
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal SocialResult ResolveAccountFriendInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, SocialActor actor, string adventure, bool accept, bool remove, bool cancel, string memo = "", byte group = 0)
    {
        commit = false;
        if (group > 4) return new SocialResult(3);
        var target = FindSocialPerson(db, tx, adventure, true);
        if (target is null || target.Account == actor.Owner.Account) return new SocialResult(3);
        LockSocialAccounts(db, tx, actor.Owner.Account, target.Account);
        if (FindSocialPerson(db, tx, adventure, true)?.Account != target.Account) return new SocialResult(3);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        GuildBind(command, "@owner", actor.Owner.Account);
        GuildBind(command, "@target", target.Account);
        if (remove)
            command.CommandText = "DELETE FROM account_social_links WHERE owner_account=@owner AND target_account=@target OR owner_account=@target AND target_account=@owner";
        else
        {
            command.CommandText = cancel
                ? "SELECT created,memo,group_id FROM account_social_requests WHERE source_account=@owner AND target_account=@target"
                : "SELECT created,memo,group_id FROM account_social_requests WHERE source_account=@target AND target_account=@owner";
            long created; string senderMemo; byte senderGroup;
            using (var pending = command.ExecuteReader())
            {
                if (!pending.Read()) return new SocialResult(3);
                created = pending.GetInt64(0); senderMemo = DirectoryName(pending, 1); senderGroup = checked((byte)pending.GetInt32(2));
            }
            if (accept)
            {
                command.CommandText = "SELECT count(*) FROM account_social_links WHERE owner_account=@owner OR owner_account=@target GROUP BY owner_account";
                using (var counts = command.ExecuteReader())
                    while (counts.Read()) if (counts.GetInt64(0) >= 100) return new SocialResult(4);
                command.CommandText = "INSERT INTO account_social_links(owner_account,target_account,created,memo,group_id) VALUES(@owner,@target,@created,@memo,@group),(@target,@owner,@created,@senderMemo,@senderGroup)";
                GuildBind(command, "@created", created);
                GuildBind(command, "@memo", memo);
                GuildBind(command, "@group", group);
                GuildBind(command, "@senderMemo", senderMemo);
                GuildBind(command, "@senderGroup", senderGroup);
                command.ExecuteNonQuery();
            }
            command.CommandText = cancel
                ? "DELETE FROM account_social_requests WHERE source_account=@owner AND target_account=@target"
                : "DELETE FROM account_social_requests WHERE source_account=@target AND target_account=@owner";
        }
        if (command.ExecuteNonQuery() == 0) return new SocialResult(3);
        commit = true;
        return new SocialResult(0, target);
    }

    public SocialResult UpdateSocialMemo(SocialActor actor, string name, string memo, bool blocked, byte group = 0) => actor.Execute(() =>
    {
        if (!blocked && group > 4) return new SocialResult(3);
        using var db = database.Open();
        using var write = database.BeginWrite(db, "CharacterRepository.UpdateSocialMemo");
        using var tx = write.Transaction;

        var result = UpdateSocialMemoInTransaction(db, tx, out bool commit, actor, name, memo, blocked, group);
        if (commit) tx.Commit();
        return result;
    });

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal SocialResult UpdateSocialMemoInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction tx, out bool commit, SocialActor actor, string name, string memo, bool blocked, byte group = 0)
    {
        commit = false;
        if (!blocked && group > 4) return new SocialResult(3);
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = blocked
            ? (db is SqliteConnection ? "UPDATE character_social_links SET memo=@memo WHERE owner_id=@owner AND kind=1 AND target_id=(SELECT id FROM characters WHERE name=@name)" : "UPDATE character_social_links SET memo=@memo WHERE owner_id=@owner AND kind=1 AND target_id=(SELECT id FROM characters WHERE __r95_name_key=" + CharacterDirectorySchema.NameKey("@name") + ")")
            : "UPDATE account_social_links SET memo=@memo,group_id=@group WHERE owner_account=@owner AND target_account=(SELECT account FROM account_adventures WHERE name_initialized=1 AND name=@name)";
        GuildBind(command, "@memo", memo);
        GuildBind(command, "@name", name);
        GuildBind(command, "@owner", blocked ? (object)actor.Character.Id : actor.Owner.Account);
        GuildBind(command, "@group", group);
        if (command.ExecuteNonQuery() != 1) return new SocialResult(blocked ? (ushort)75 : (ushort)3);
        commit = true;
        return new SocialResult(0);
    }
    public HashSet<ushort> BlockingCharacters(ushort sender)
    {
        using var db = database.Open();

        var result = BlockingCharactersInTransaction(db, null, sender);
        return result;
    }

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal HashSet<ushort> BlockingCharactersInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction? tx, ushort sender)
    {
        using var query = db.CreateCommand(); query.Transaction = tx;
        query.CommandText = "SELECT owner_id FROM character_social_links WHERE target_id=@target AND kind=1";
        GuildBind(query, "@target", sender);
        var rows = new HashSet<ushort>();
        using var row = query.ExecuteReader();
        while (row.Read()) rows.Add(checked((ushort)row.GetInt32(0)));
        return rows;
    }
    public bool IsBlocked(ushort recipient, ushort sender)
    {
        using var db = database.Open();

        var result = IsBlockedInTransaction(db, null, recipient, sender);
        return result;
    }

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal bool IsBlockedInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction? tx, ushort recipient, ushort sender)
    {
        using var query = db.CreateCommand(); query.Transaction = tx;
        query.CommandText = "SELECT 1 FROM character_social_links WHERE owner_id=@owner AND target_id=@target AND kind=1";
        GuildBind(query, "@owner", recipient);
        GuildBind(query, "@target", sender);
        return query.ExecuteScalar() is not null;
    }
    public SocialObserver[] SocialObservers(ushort character, string account)
    {
        using var db = database.Open();

        var result = SocialObserversInTransaction(db, null, character, account);
        return result;
    }

    // 保留原入口的提交判据；拒绝/回放不会由外层盲目提交部分写入。
    internal SocialObserver[] SocialObserversInTransaction(System.Data.Common.DbConnection db, System.Data.Common.DbTransaction? tx, ushort character, string account)
    {
        using var query = db.CreateCommand(); query.Transaction = tx;
        query.CommandText = "SELECT c.account, l.owner_id FROM character_social_links l JOIN characters c ON c.id=l.owner_id WHERE l.target_id=@id AND l.kind=0 " +
            "UNION SELECT owner_account, NULL FROM account_social_links WHERE target_account=@account";
        GuildBind(query, "@id", character);
        GuildBind(query, "@account", account);
        var rows = new List<SocialObserver>();
        using var row = query.ExecuteReader();
        while (row.Read()) rows.Add(new(DirectoryName(row, 0), row.IsDBNull(1) ? null : checked((ushort)row.GetInt32(1))));
        return rows.ToArray();
    }
}
