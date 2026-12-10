using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FabStack.Core;
using FabStack.Cluster;
using FabStack.Cluster.Infrastructure;

namespace FabStack.Core.Tests
{
    // 테스트마다 임시 DB 파일을 만들고 끝나면 지운다
    public sealed class SqliteHistoryTest : IDisposable
    {
        #region Fields
        private static readonly TimeSpan Retention = TimeSpan.FromDays(90);

        private readonly string path = Path.Combine(Path.GetTempPath(), $"fabstack-test-{Guid.NewGuid():N}.db");
        private readonly FakeClock clock = new();
        private readonly SqliteDatabase database;
        private readonly SqliteRecipeRepository recipes;
        private readonly SqliteLotRecipeRepository lotRecipes;
        private readonly SqliteHistoryQueries queries;
        #endregion

        #region Constructor
        public SqliteHistoryTest()
        {
            database = new SqliteDatabase(path);
            database.Initialize(clock.Now, Retention);
            recipes = new SqliteRecipeRepository(database, clock);
            lotRecipes = new SqliteLotRecipeRepository(database, clock);
            queries = new SqliteHistoryQueries(database, recipes);
        }
        #endregion

        #region Methods
        public void Dispose()
        {
            foreach (string file in new[] { path, path + "-wal", path + "-shm" })
                if (File.Exists(file)) File.Delete(file);
        }

        private static ProcessRecipe Recipe(double temperature) =>
            new ProcessRecipe("Ox", temperature,
                              Steps: new[]
                              {
                                  new ProcessStep(new[] { true, false, true }, TimeSpan.FromSeconds(30)),
                                  new ProcessStep(new[] { false, false, true }, TimeSpan.FromSeconds(5))
                              },
                              RampTimeout: TimeSpan.FromSeconds(60));

        private WaferProcessRecord WaferRecord(int waferId, ProcessRecipe recipe, DateTimeOffset startedAt) =>
            new WaferProcessRecord("LOT-1", waferId, recipe.Name, recipe.Version, "PM1",
                                   startedAt, startedAt + TimeSpan.FromSeconds(40), WaferResult.Processed);

        [Fact]
        public void SaveNewVersion_AddsVersion_OldVersionUnchanged()
        {
            ProcessRecipe v1 = recipes.SaveNewVersion(Recipe(200));
            clock.Advance(TimeSpan.FromMinutes(1));
            ProcessRecipe v2 = recipes.SaveNewVersion(Recipe(250) with { Steps = new[] { new ProcessStep(new[] { false, true, false }, TimeSpan.FromSeconds(8)) } });

            Assert.Equal(1, v1.Version);
            Assert.Equal(2, v2.Version);

            ProcessRecipe? stored1 = recipes.Get("Ox", 1);
            Assert.NotNull(stored1);
            Assert.Equal(200, stored1.Temperature);
            Assert.Equal(Recipe(200).Steps, stored1.Steps);            // 스텝 순서, 가스 조합, 시간이 그대로
            Assert.Equal("O-O 30초 → --O 5초", stored1.StepsText);

            ProcessRecipe? latest = recipes.GetLatest("Ox");
            Assert.NotNull(latest);
            Assert.Equal(2, latest.Version);
            Assert.Equal(250, latest.Temperature);
            Assert.Equal("-O- 8초", latest.StepsText);

            Assert.Equal(new[] { 1, 2 }, recipes.GetVersions("Ox").Select(r => r.Version));
            Assert.Null(recipes.GetLatest("없는 레시피"));

            recipes.SaveNewVersion(Recipe(200) with { Name = "Anneal" });
            Assert.Equal(new[] { "Anneal", "Ox" }, recipes.GetNames());         // 이름 순
        }

        // Lot 레시피: 웨이퍼가 든 슬롯만 저장하고, 버전은 추가만 한다
        [Fact]
        public void LotRecipe_SaveNewVersion_KeepsSlots_OldVersionUnchanged()
        {
            recipes.SaveNewVersion(Recipe(200));
            recipes.SaveNewVersion(Recipe(250) with { Name = "Anneal" });

            LotRecipe v1 = lotRecipes.SaveNewVersion(new LotRecipe("Half", new[]
            {
                new LotSlot(1, "Ox"), new LotSlot(2, "Ox", "PM1"), new LotSlot(5, "Anneal", "PM2")
            }));
            LotRecipe v2 = lotRecipes.SaveNewVersion(new LotRecipe("Half", new[] { new LotSlot(3, "Anneal") }));

            Assert.Equal((1, 2), (v1.Version, v2.Version));
            Assert.Equal(new[] { new LotSlot(1, "Ox"), new LotSlot(2, "Ox", "PM1"), new LotSlot(5, "Anneal", "PM2") },
                         lotRecipes.Get("Half", 1)!.Slots);
            Assert.Equal(new[] { new LotSlot(3, "Anneal") }, lotRecipes.GetLatest("Half")!.Slots);
            Assert.Equal(new[] { 1, 2 }, lotRecipes.GetVersions("Half").Select(r => r.Version));
            Assert.Equal(new[] { "Half" }, lotRecipes.GetNames());
            Assert.Null(lotRecipes.GetLatest("없는 레시피"));

            // 저장되지 않은 Process 레시피를 가리키면 저장하지 않는다(버전도 늘지 않는다)
            Assert.ThrowsAny<Exception>(() => lotRecipes.SaveNewVersion(new LotRecipe("Half", new[] { new LotSlot(1, "Nope") })));
            Assert.Equal(2, lotRecipes.GetLatest("Half")!.Version);
        }

        [Fact]
        public async Task LotHistory_KeepsRecipeVersionUsed_AndWafersQueriedByPeriod()
        {
            ProcessRecipe process = recipes.SaveNewVersion(Recipe(200));
            LotRecipe lot = lotRecipes.SaveNewVersion(new LotRecipe("Full", new[] { new LotSlot(1, "Ox"), new LotSlot(2, "Ox") }));
            DateTimeOffset start = clock.Now;

            await using (SqliteHistoryWriter writer = new SqliteHistoryWriter(database))
            {
                writer.Start();
                writer.Record(WaferRecord(1, process, start));
                writer.Record(WaferRecord(2, process, start + TimeSpan.FromMinutes(1)));
                writer.Record(new LotRecord("LOT-1", lot.Name, lot.Version, WaferCount: 2, ProcessedCount: 2,
                                            start, start + TimeSpan.FromMinutes(2), LotResult.Completed));
                writer.Record(new LotRecord("LOT-2", "저장 안 된 레시피", 1, WaferCount: 3, ProcessedCount: 1,
                                            start + TimeSpan.FromMinutes(5), start + TimeSpan.FromMinutes(6), LotResult.Aborted));
                await writer.StopAsync();
                Assert.Null(writer.LastError);
            }

            lotRecipes.SaveNewVersion(new LotRecipe("Full", new[] { new LotSlot(1, "Ox") }));   // 랏 뒤에 레시피 변경

            var lots = queries.GetLots(start - TimeSpan.FromMinutes(1), start + TimeSpan.FromHours(1));
            Assert.Equal(new[] { "LOT-2", "LOT-1" }, lots.Select(record => record.LotId));      // 최근 것부터
            Assert.Equal(("Full", 1, 2, 2, LotResult.Completed),
                         (lots[1].RecipeName, lots[1].RecipeVersion, lots[1].WaferCount, lots[1].ProcessedCount, lots[1].Result));
            Assert.Equal(("", 0, LotResult.Aborted), (lots[0].RecipeName, lots[0].RecipeVersion, lots[0].Result));
            Assert.Empty(queries.GetLots(start + TimeSpan.FromHours(1), start + TimeSpan.FromHours(2)));

            var wafers = queries.GetWafers(start + TimeSpan.FromSeconds(30), start + TimeSpan.FromHours(1));
            WaferHistoryEntry second = Assert.Single(wafers);                                   // 기간에 든 것만
            Assert.Equal(("LOT-1", 2), (second.LotId, second.WaferId));
            Assert.Equal(200, second.Recipe!.Temperature);
        }

        // 예전 판(1판)에 만든 DB 파일을 열어도 이력과 레시피가 그대로 남고 새 표가 생긴다
        [Fact]
        public void Initialize_UpgradesOlderDatabase_KeepingHistory()
        {
            string oldPath = Path.Combine(Path.GetTempPath(), $"fabstack-test-old-{Guid.NewGuid():N}.db");
            try
            {
                SqliteDatabase old = new SqliteDatabase(oldPath);
                using (var connection = old.Open())
                {
                    using var command = connection.CreateCommand();
                    command.CommandText = """
                        CREATE TABLE Recipe (Id INTEGER PRIMARY KEY, Name TEXT NOT NULL UNIQUE);
                        CREATE TABLE RecipeVersion (Id INTEGER PRIMARY KEY, RecipeId INTEGER NOT NULL REFERENCES Recipe(Id), Version INTEGER NOT NULL,
                            Temperature REAL NOT NULL, HoldTimeMs INTEGER NOT NULL, RampTimeoutMs INTEGER NOT NULL, CreatedAt INTEGER NOT NULL,
                            UNIQUE (RecipeId, Version));
                        CREATE TABLE WaferHistory (Id INTEGER PRIMARY KEY, CassetteId TEXT NOT NULL, WaferId INTEGER NOT NULL,
                            RecipeVersionId INTEGER REFERENCES RecipeVersion(Id), Chamber TEXT NOT NULL,
                            StartedAt INTEGER NOT NULL, EndedAt INTEGER NOT NULL, Result TEXT NOT NULL);
                        CREATE INDEX IX_WaferHistory_Wafer ON WaferHistory (CassetteId, WaferId);
                        CREATE TABLE RecipeGas (RecipeVersionId INTEGER NOT NULL REFERENCES RecipeVersion(Id), GasIndex INTEGER NOT NULL,
                            IsOpen INTEGER NOT NULL, PRIMARY KEY (RecipeVersionId, GasIndex));
                        INSERT INTO Recipe (Id, Name) VALUES (1, 'Old');
                        INSERT INTO RecipeVersion (Id, RecipeId, Version, Temperature, HoldTimeMs, RampTimeoutMs, CreatedAt) VALUES (1, 1, 1, 180, 7000, 15000, @at);
                        INSERT INTO RecipeGas (RecipeVersionId, GasIndex, IsOpen) VALUES (1, 0, 1), (1, 1, 0), (1, 2, 1);
                        INSERT INTO WaferHistory (CassetteId, WaferId, RecipeVersionId, Chamber, StartedAt, EndedAt, Result)
                        VALUES ('CST-OLD', 7, 1, 'PM2', @at, @at, 'Processed');
                        """;
                    command.Parameters.AddWithValue("@at", SqliteDatabase.ToMs(clock.Now));
                    command.ExecuteNonQuery();
                }

                old.Initialize(clock.Now, Retention);
                old.Initialize(clock.Now, Retention);                   // 두 번째 기동에는 더 바꿀 것이 없다

                SqliteRecipeRepository oldRecipes = new SqliteRecipeRepository(old, clock);
                WaferHistoryEntry kept = Assert.Single(new SqliteHistoryQueries(old, oldRecipes).GetRecentWafers(10));
                Assert.Equal(("CST-OLD", 7, "PM2"), (kept.LotId, kept.WaferId, kept.Chamber));

                // 예전 레시피(가스 조합 하나 + 유지 시간 하나)는 스텝 1개짜리로 옮겨진다
                ProcessRecipe migrated = oldRecipes.GetLatest("Old")!;
                Assert.Equal((180, "O-O 7초", TimeSpan.FromSeconds(15)), (migrated.Temperature, migrated.StepsText, migrated.RampTimeout));
                Assert.Equal(migrated, kept.Recipe);                    // 이력이 가리키던 조건도 그대로 따라온다

                oldRecipes.SaveNewVersion(Recipe(200));
                SqliteLotRecipeRepository oldLots = new SqliteLotRecipeRepository(old, clock);
                Assert.Equal(1, oldLots.SaveNewVersion(new LotRecipe("Full", new[] { new LotSlot(1, "Ox") })).Version);
            }
            finally
            {
                foreach (string file in new[] { oldPath, oldPath + "-wal", oldPath + "-shm" })
                    if (File.Exists(file)) File.Delete(file);
            }
        }

        [Fact]
        public async Task WaferHistory_KeepsRecipeConditionsUsed_AfterRecipeChanged()
        {
            ProcessRecipe v1 = recipes.SaveNewVersion(Recipe(200));

            await using (SqliteHistoryWriter writer = new SqliteHistoryWriter(database))
            {
                writer.Start();
                writer.Record(WaferRecord(1, v1, clock.Now));
            }

            recipes.SaveNewVersion(Recipe(300));                        // 처리 뒤 레시피 변경

            WaferHistoryEntry entry = Assert.Single(queries.GetRecentWafers(10));
            Assert.Equal(1, entry.WaferId);
            Assert.Equal(WaferResult.Processed, entry.Result);
            Assert.NotNull(entry.Recipe);
            Assert.Equal(1, entry.Recipe.Version);
            Assert.Equal(200, entry.Recipe.Temperature);                // 당시 조건 그대로
            Assert.Equal(clock.Now.ToUnixTimeMilliseconds(), entry.StartedAt.ToUnixTimeMilliseconds());
        }

        [Fact]
        public async Task Alarms_RaisedAndCleared_ActiveAndHistorySeparated()
        {
            Alarm valve = new Alarm(Guid.NewGuid(), "ValveFault.OpenTimeout", "LL.Vent", AlarmSeverity.Alarm, "응답 없음", clock.Now);
            Alarm link = new Alarm(Guid.NewGuid(), "RemoteFault.LinkDown", "TM.Robot", AlarmSeverity.Fatal, "통신 단절", clock.Now);
            DateTimeOffset clearedAt = clock.Now + TimeSpan.FromSeconds(5);

            await using (SqliteHistoryWriter writer = new SqliteHistoryWriter(database))
            {
                writer.Start();
                writer.Raised(valve);
                writer.Raised(link);
                writer.Cleared(valve with { ClearedAt = clearedAt });
                await writer.StopAsync();
                Assert.Null(writer.LastError);
            }

            Alarm active = Assert.Single(queries.GetActiveAlarms());
            Assert.Equal(link.Id, active.Id);
            Assert.Equal(AlarmSeverity.Fatal, active.Severity);

            var all = queries.GetAlarms(clock.Now - TimeSpan.FromMinutes(1), clock.Now + TimeSpan.FromMinutes(1));
            Assert.Equal(2, all.Count);
            Alarm storedValve = all.Single(a => a.Id == valve.Id);
            Assert.Equal(clearedAt.ToUnixTimeMilliseconds(), storedValve.ClearedAt!.Value.ToUnixTimeMilliseconds());
            Assert.Equal("LL.Vent", storedValve.Source);
            Assert.Equal("ValveFault.OpenTimeout", storedValve.Code);
        }

        [Fact]
        public async Task Initialize_ClosesDanglingAlarms_AndPurgesOldHistory()
        {
            ProcessRecipe v1 = recipes.SaveNewVersion(Recipe(200));
            DateTimeOffset start = clock.Now;
            Alarm old = new Alarm(Guid.NewGuid(), "ValveFault.OpenTimeout", "LL.Vent", AlarmSeverity.Alarm, "응답 없음", start);
            Alarm dangling = new Alarm(Guid.NewGuid(), "PumpFault.RunTimeout", "TM.Pump", AlarmSeverity.Alarm, "응답 없음", start);

            await using (SqliteHistoryWriter writer = new SqliteHistoryWriter(database))
            {
                writer.Start();
                writer.Record(WaferRecord(1, v1, start));
                writer.Raised(old);
                writer.Cleared(old with { ClearedAt = start + TimeSpan.FromSeconds(1) });
                writer.Raised(dangling);                                // 해제 기록 없이 프로그램 종료
                writer.Record(WaferRecord(2, v1, start + TimeSpan.FromDays(80)));
            }

            DateTimeOffset restart = start + TimeSpan.FromDays(100);    // 100일 뒤 재기동
            database.Initialize(restart, Retention);

            WaferHistoryEntry remaining = Assert.Single(queries.GetRecentWafers(10));
            Assert.Equal(2, remaining.WaferId);                         // 90일 지난 1번만 삭제

            Assert.Empty(queries.GetActiveAlarms());
            Alarm closed = Assert.Single(queries.GetAlarms(start - TimeSpan.FromDays(1), restart + TimeSpan.FromDays(1)));
            Assert.Equal(dangling.Id, closed.Id);                       // 미해제 알람은 재기동 시각으로 닫히고 남는다
            Assert.Equal(restart.ToUnixTimeMilliseconds(), closed.ClearedAt!.Value.ToUnixTimeMilliseconds());

            Assert.NotNull(recipes.Get("Ox", 1));                       // 레시피 버전은 지우지 않는다
        }
        #endregion
    }
}
