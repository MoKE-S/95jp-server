using System.Text.Json;
using MySqlConnector;

namespace StorageMigration;

internal static class Program
{
    internal const string Usage = """
        离线存档保全工具（stage_only，不可用作游戏库）
        export --source <冻结SQLite副本> --expected-sha <SHA256> --output <新目录>
        stage --package <数据包目录> --connection-file <私有JSON> --receipt <新JSON>
        import-account-wallet --package <数据包目录> --connection-file <私有JSON> --receipt <新JSON>
        import-character-read --package <数据包目录> --connection-file <私有JSON> --receipt <新JSON>
        import-character-write --package <数据包目录> --connection-file <私有JSON> --receipt <新JSON>
        import-character-growth --package <数据包目录> --connection-file <私有JSON> --receipt <新JSON>
        import-game-schema --package <数据包目录> --connection-file <私有JSON> --receipt <新JSON>
        upgrade-game-schema --connection-file <私有JSON>
        import-guild --package <数据包目录> --connection-file <私有JSON> --receipt <新JSON>
        import-character-transfer --package <数据包目录> --connection-file <私有JSON> --receipt <新JSON>
        import-character-learning --package <数据包目录> --connection-file <私有JSON> --receipt <新JSON>
        import-character-state --package <数据包目录> --connection-file <私有JSON> --receipt <新JSON>
        import-character-progress --package <数据包目录> --connection-file <私有JSON> --receipt <新JSON>
        import-character-directory --package <数据包目录> --connection-file <私有JSON> --receipt <新JSON>
        import-accounts --package <数据包目录> --connection-file <私有JSON> --receipt <新JSON>
        verify-stage --package <数据包目录> --connection-file <私有JSON> --receipt <新JSON>
        restore-stage --package <数据包目录> --connection-file <私有JSON> --output <新目录>
        restore-package --package <数据包目录> --output <新目录>
        restore-game-schema --template <原SQLite导入包> --expected-template-sha <原manifest摘要> --connection-file <隔离连接JSON> --output <新目录>
        selftest --output <新测试目录>
        selftest-maria --connection-file <私有JSON> --output <新测试目录>
        私有连接JSON: {"ConnectionString":"...","Purpose":"isolated-r95-migration"}
        任何命令不会覆盖文件、DROP DATABASE、修改源SQLite或启动游戏。
        """;

    static int Main(string[] args)
    {
        try
        {
            if (args.Length == 0 || args[0] is "--help" or "help") { Console.WriteLine(Usage); return 0; }
            if (args.Length % 2 != 1) throw new ArgumentException("Named key/value arguments required");
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 1; i < args.Length; i += 2)
                if (!options.TryAdd(args[i], args[i + 1])) throw new ArgumentException("Duplicate option");
            string Get(string key) => options.TryGetValue(key, out var value) ? value : throw new ArgumentException("Required option missing");
            switch (args[0])
            {
                case "upgrade-game-schema":
                    MariaGameUpgrade.Run(Get("--connection-file"));
                    break;
                case "import-game-schema":
                {
                    string directory = Get("--package");
                    CharacterProgressMigration.Import(directory, PackageFiles.Load(directory), Get("--connection-file"), Get("--receipt"), includeAll: true);
                    break;
                }
                case "import-guild":
                {
                    string directory = Get("--package");
                    CharacterProgressMigration.Import(directory, PackageFiles.Load(directory), Get("--connection-file"), Get("--receipt"), includeGuild: true);
                    break;
                }
                case "import-character-transfer":
                {
                    string directory = Get("--package");
                    CharacterProgressMigration.Import(directory, PackageFiles.Load(directory), Get("--connection-file"), Get("--receipt"), includeTransfer: true);
                    break;
                }
                case "import-character-growth":
                {
                    string directory = Get("--package");
                    CharacterProgressMigration.Import(directory, PackageFiles.Load(directory), Get("--connection-file"), Get("--receipt"), includeGrowth: true);
                    break;
                }
                case "import-character-write":
                {
                    string directory = Get("--package");
                    CharacterProgressMigration.Import(directory, PackageFiles.Load(directory), Get("--connection-file"), Get("--receipt"), includeWrite: true);
                    break;
                }
                case "import-character-read":
                {
                    string directory = Get("--package");
                    CharacterProgressMigration.Import(directory, PackageFiles.Load(directory), Get("--connection-file"), Get("--receipt"), includeRead: true);
                    break;
                }
                case "import-account-wallet":
                {
                    string directory = Get("--package");
                    CharacterProgressMigration.Import(directory, PackageFiles.Load(directory), Get("--connection-file"), Get("--receipt"), includeWallet: true);
                    break;
                }
                case "import-character-learning":
                {
                    string directory = Get("--package");
                    CharacterProgressMigration.Import(directory, PackageFiles.Load(directory), Get("--connection-file"), Get("--receipt"), includeLearning: true);
                    break;
                }
                case "import-character-state":
                {
                    string directory = Get("--package");
                    CharacterProgressMigration.Import(directory, PackageFiles.Load(directory), Get("--connection-file"), Get("--receipt"), includeState: true);
                    break;
                }
                case "import-character-progress":
                {
                    string directory = Get("--package");
                    CharacterProgressMigration.Import(directory, PackageFiles.Load(directory), Get("--connection-file"), Get("--receipt"));
                    break;
                }
                case "import-character-directory":
                {
                    string directory = Get("--package");
                    CharacterDirectoryMigration.Import(directory, PackageFiles.Load(directory), Get("--connection-file"), Get("--receipt"));
                    break;
                }
                case "import-accounts":
                {
                    string directory = Get("--package");
                    AccountMigration.Import(directory, PackageFiles.Load(directory), Get("--connection-file"), Get("--receipt"));
                    break;
                }
                case "export":
                    var exported = SqliteSnapshot.Export(Get("--source"), Get("--expected-sha"), Get("--output"));
                    Print(new { State = "exported", Tables = exported.Tables.Length, Rows = exported.Tables.Sum(t => t.Rows), exported.StageOnly }); break;
                case "stage":
                case "verify-stage":
                {
                    string directory = Get("--package"), connection = Get("--connection-file"), receipt = Get("--receipt");
                    if (File.Exists(receipt) || Directory.Exists(receipt)) throw new IOException("New receipt required");
                    var package = PackageFiles.Load(directory);
                    var result = args[0] == "stage" ? MariaStage.Import(directory, package, connection) : MariaStage.Verify(directory, package, connection);
                    JsonFiles.Create(receipt, new { State = "transport_verified", Schema = MariaStage.Schema(package), package.SourceSha256, package.SchemaSha256,
                        Tables = result, package.StageOnly, RuntimeCompatible = false, FormalCutover = false });
                    Print(new { State = "transport_verified", Tables = result.Length, Rows = result.Sum(t => t.Rows), package.StageOnly }); break;
                }
                case "restore-package":
                case "restore-stage":
                {
                    string directory = Get("--package"); var package = PackageFiles.Load(directory);
                    if (args[0] == "restore-stage") MariaStage.Restore(directory, package, Get("--connection-file"), Get("--output"));
                    else PackageFiles.Restore(directory, package, Get("--output"), (table, row) => PackageFiles.ReadRows(directory, table, row));
                    Print(new { State = "restored_verified", Tables = package.Tables.Length, RuntimeCompatibleClaim = false }); break;
                }
                case "selftest": Tests.Run(Get("--output")); break;
                case "restore-game-schema":
                    MariaGameRestore.Run(Get("--template"), Get("--expected-template-sha"), Get("--connection-file"), Get("--output"));
                    break;
                case "selftest-maria": MariaTests.Run(Get("--connection-file"), Get("--output")); break;
                default: throw new ArgumentException("Unknown command");
            }
            return 0;
        }
        catch (Exception error)
        {
            // 驱动异常可能携带SQL、值或认证材料，控制台只输出分类与错误码。
            Print(new { State = "failed", Type = error.GetType().Name, ProviderCode = error is MySqlException mysql ? (int?)mysql.Number : null,
                FailureReason = error is InvalidDataException ? error.Message : null,
                Message = "本次未验收；保留私有现场，按输入身份与阶段复核后重试。" });
            return 1;
        }
    }
    internal static void Print(object value) => Console.WriteLine(JsonSerializer.Serialize(value));
}
