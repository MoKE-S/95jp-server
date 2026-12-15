using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Quests;
using DfoServer.GameWorld.Characters;

namespace DfoServer.Game.Dungeons;

internal sealed record GrowthWaveStep(DungeonExperienceReward Reward, FrozenDungeonGroundDeath? Loot,
    QuestDropPlan? Quest = null, DungeonDirectPickupPlan? Pickup = null);

internal interface IDungeonGrowthWaveStore
{
    DungeonGrowthCommit[] CommitDungeonGrowthWave(AccountOwners.Lease owner, Character baseline,
        SinglePlayerDungeonRun run, PreparedDungeonGrowthWave wave,
        CharacterGrowthCatalog catalog, Func<Character, PreparedDungeonDeath, int, GrowthWaveStep> plan);
}
