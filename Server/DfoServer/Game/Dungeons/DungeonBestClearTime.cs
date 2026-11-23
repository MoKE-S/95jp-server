namespace DfoServer.Game.Dungeons;

internal readonly record struct DungeonBestClearTime(uint Milliseconds, bool IsNewRecord)
{
    internal static bool Applies(DungeonEntryPlan entry) =>
        entry.IsOrdinary && !entry.IsPractice && !entry.IsTutorial && !entry.IsQuestReplay &&
        !entry.IsTrainingRoom && !entry.IsClassExperience && entry.RaidEntry is null &&
        !entry.IsAltar && !entry.IsDespair && !entry.IsTagSystem && !entry.IsRevisedBeast &&
        entry.LostLand is null && !entry.IsTournament && !entry.IsCosmo && !entry.Maze.IsGriefTower &&
        !entry.IsBossRush && entry.DazzlementCatalog is null && !entry.SuppressOrdinaryResultBoard && entry.EvildomWarMode is null &&
        !entry.IsEvildomWarHidden && entry.Strongway2019TimeLimitSeconds is null;
}
