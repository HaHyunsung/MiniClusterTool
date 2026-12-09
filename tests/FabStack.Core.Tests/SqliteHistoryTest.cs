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
        private readonly SqliteHistoryQueries queries;
        #endregion

        #region Constructor
        public SqliteHistoryTest()
        {
            database = new SqliteDatabase(path);
            database.Initialize(clock.Now, Retention);
            recipes = new SqliteRecipeRepository(database, clock);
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
            new ProcessRecipe("Ox", temperature, new[] { true, false, true },
                              HoldTime: TimeSpan.FromSeconds(30), RampTimeout: TimeSpan.FromSeconds(60));

        private WaferProcessRecord WaferRecord(int waferId, ProcessRecipe recipe, DateTimeOffset startedAt) =>
            new WaferProcessRecord("CST-1", waferId, recipe.Name, recipe.Version, "PM1",
                                   startedAt, startedAt + TimeSpan.FromSeconds(40), WaferResult.Processed);

        [Fact]
        public void SaveNewVersion_AddsVersion_OldVersionUnchanged()
        {
            ProcessRecipe v1 = recipes.SaveNewVersion(Recipe(200));
            clock.Advance(TimeSpan.FromMinutes(1));
            ProcessRecipe v2 = recipes.SaveNewVersion(Recipe(250) with { GasOpen = new[] { false, true, false } });

            Assert.Equal(1, v1.Version);
            Assert.Equal(2, v2.Version);

            ProcessRecipe? stored1 = recipes.Get("Ox", 1);
            Assert.NotNull(stored1);
            Assert.Equal(200, stored1.Temperature);
            Assert.Equal(new[] { true, false, true }, stored1.GasOpen);
            Assert.Equal(TimeSpan.FromSeconds(30), stored1.HoldTime);

            ProcessRecipe? latest = recipes.GetLatest("Ox");
            Assert.NotNull(latest);
            Assert.Equal(2, latest.Version);
            Assert.Equal(250, latest.Temperature);
            Assert.Equal(new[] { false, true, false }, latest.GasOpen);

            Assert.Equal(new[] { 1, 2 }, recipes.GetVersions("Ox").Select(r => r.Version));
            Assert.Null(recipes.GetLatest("없는 레시피"));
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
