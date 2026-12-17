using MySqlConnector;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Dungeons;
using DfoServer.GameWorld.Characters;

namespace DfoServer.Persistence;

internal sealed partial class CharacterRepository : IDungeonGrowthWaveStore
{
    // 一份输入对应一个原角色、房间与有界死亡波次。保留逐怪回执，外层只提交一次。
    public DungeonGrowthCommit[] CommitDungeonGrowthWave(AccountOwners.Lease owner, Character baseline,
        SinglePlayerDungeonRun run, PreparedDungeonGrowthWave wave,
        CharacterGrowthCatalog catalog, Func<Character, PreparedDungeonDeath, int, GrowthWaveStep> plan) => owner.Execute(() =>
    {
        if (!run.IsPendingGrowthWave(wave))
            throw new InvalidOperationException("成长波次与冻结输入不一致");
        var steps = new GrowthWaveStep[wave.Deaths.Length];
        var (committed, finalInventory, itemRead) = database.RunReplayableWrite("CharacterRepository.CommitDungeonGrowthWave", (db, tx) =>
        {
            using var candidate = db is MySqlConnection maria && !run.Entry.IsAltar
                ? new MariaWave(maria, (MySqlTransaction)tx, baseline) : null;
            var batch = candidate?.Begin(owner, wave) == true ? candidate : null;
            var rows = new DungeonGrowthCommit[steps.Length];
            var expected = baseline;
            for (int index = 0; index < steps.Length; index++)
            {
                var death = wave.Deaths[index];
                var step = steps[index] = plan(expected, death, index);
                expected = (rows[index] = CommitDungeonGrowthInTransaction(db, tx, owner, expected, run, death,
                    step.Reward, catalog, step.Loot, step.Quest, null, null, step.Pickup, null, wave, batch)).Character;
            }
            batch?.Flush(owner, expected);
            var read = PrepareInventoryItemRead(db, tx, owner.Account, expected.Id, baseline.Inventory, expected.Inventory);
            return (rows, expected.Inventory, read);
        }, deferred: true);
        if (committed.Any(row => row.Adventure is not null)) owner.Display.GrowthCommitted();
        RememberInventoryItems(finalInventory, itemRead);
        for (int index = 0; index < steps.Length; index++)
            CacheDungeonLoot(owner, baseline, wave.Deaths[index], steps[index].Loot);
        return committed;
    });
}
