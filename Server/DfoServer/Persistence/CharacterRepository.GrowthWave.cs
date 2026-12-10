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
        IReadOnlyList<(DungeonExperienceReward Reward, FrozenDungeonGroundDeath? Loot)> inputs,
        CharacterGrowthCatalog catalog, Func<Character, PreparedDungeonDeath, int, DfoServer.Game.Quests.QuestDropPlan?>? questDrop = null) => owner.Execute(() =>
    {
        if (!run.IsPendingGrowthWave(wave) || wave.Deaths.Length != inputs.Count)
            throw new InvalidOperationException("成长波次与冻结输入不一致");
        var (committed, finalInventory, itemRead) = database.RunReplayableWrite("CharacterRepository.CommitDungeonGrowthWave", (db, tx) =>
        {
            var rows = new DungeonGrowthCommit[inputs.Count];
            var expected = baseline;
            for (int index = 0; index < inputs.Count; index++)
            {
                var (reward, loot) = inputs[index];
                var death = wave.Deaths[index];
                expected = (rows[index] = CommitDungeonGrowthInTransaction(db, tx, owner, expected, run, death,
                    reward, catalog, loot, questDrop?.Invoke(expected, death, index), null, null, null, null, wave)).Character;
            }
            var read = PrepareInventoryItemRead(db, tx, owner.Account, expected.Id, baseline.Inventory, expected.Inventory);
            return (rows, expected.Inventory, read);
        }, deferred: true);
        RememberInventoryItems(finalInventory, itemRead);
        for (int index = 0; index < inputs.Count; index++)
            CacheDungeonLoot(owner, baseline, wave.Deaths[index], inputs[index].Loot);
        return committed;
    });
}
