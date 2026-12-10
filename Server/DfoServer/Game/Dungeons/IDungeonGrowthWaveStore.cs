using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Quests;
using DfoServer.GameWorld.Characters;

namespace DfoServer.Game.Dungeons;

internal interface IDungeonGrowthWaveStore
{
    DungeonGrowthCommit[] CommitDungeonGrowthWave(AccountOwners.Lease owner, Character baseline,
        SinglePlayerDungeonRun run, PreparedDungeonGrowthWave wave,
        IReadOnlyList<(DungeonExperienceReward Reward, FrozenDungeonGroundDeath? Loot)> inputs,
        CharacterGrowthCatalog catalog, Func<Character, PreparedDungeonDeath, int, QuestDropPlan?>? questDrop = null);
}
