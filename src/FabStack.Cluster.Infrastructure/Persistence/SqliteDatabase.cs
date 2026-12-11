using System;
using System.Collections.Generic;
using System.Linq;
using Dapper;
using Microsoft.Data.Sqlite;

namespace FabStack.Cluster.Infrastructure
{
    // SQLite 파일 하나. 스키마 생성, 연결, 정리 정책을 맡는다.
    //
    // 스키마 결정
    // - Process 레시피: Recipe(이름) ← RecipeVersion(온도, 승온 제한) ← RecipeStep(스텝 순번, 유지 시간) ← RecipeStepGas(가스별 열림).
    //   버전 행은 추가만 하고 UPDATE하지 않는다. 스텝 수와 가스 수는 정해져 있지 않아 열이 아니라 행으로 둔다.
    // - Lot 레시피: LotRecipe(이름) ← LotRecipeVersion ← LotRecipeSlot(웨이퍼가 든 슬롯마다 한 행: Process 레시피, 지정 챔버).
    //   슬롯은 Process 레시피의 이름(Recipe.Id)을 가리킨다. 버전은 랏을 시작할 때 최신으로 정해져 처리 이력에 남는다.
    // - 처리 이력: WaferHistory가 RecipeVersion.Id를, LotHistory가 LotRecipeVersion.Id를 참조한다.
    //   레시피가 나중에 바뀌어도 당시 조건을 그대로 찾을 수 있다.
    // - 레시피 삭제: Recipe/LotRecipe의 DeletedAt에 시각을 적어 숨긴다(NULL = 사용 중). 이력이 버전 행을 가리키고 있으면
    //   행은 남기고, 가리키는 이력이 없으면 버전·스텝·슬롯 행까지 실제로 지운다(PurgeDeletedRecipes).
    //   같은 이름으로 다시 저장하면 DeletedAt을 비워 되살리고 버전 번호를 이어 간다.
    // - 기본 레시피: 한 번 넣은 기본 레시피의 이름을 SeededRecipe에 적어 둔다. 운전자가 지운 기본 레시피를 다음 기동 때 다시 만들지 않기 위해서다.
    // - 알람: 발생 때 INSERT, 해제 때 ClearedAt만 UPDATE. 활성 알람 = ClearedAt IS NULL.
    // - 시각은 UTC 밀리초 정수. 정렬과 범위 검색이 단순하고 문자열보다 작다.
    // - 인덱스: 이력은 시각 범위로 조회하므로 시각에. 활성 알람은 부분 인덱스(ClearedAt IS NULL)로 따로.
    // - 정리 정책: 기동 시 보존 기간이 지난 처리 이력·랏 이력과 해제된 알람을 지운다.
    //   사용 중인 레시피의 버전은 지우지 않는다. 삭제(숨김)한 레시피는 가리키던 이력이 다 지워지면 이때 함께 지운다.
    public sealed class SqliteDatabase
    {
        #region Fields
        // 스키마는 판(版) 단위로 쌓는다. DB 파일에 적힌 판 번호(PRAGMA user_version) 다음 것부터 차례로 실행한다.
        // 이미 배포된 판은 고치지 않고, 바꿀 것이 생기면 새 판을 뒤에 붙인다
        private static readonly string[] Migrations =
        {
            // 1판: Process 레시피, 처리 이력, 알람.
            // (판 번호를 적기 전에 만들어진 파일에도 다시 실행될 수 있어 IF NOT EXISTS를 붙였다)
            """
            CREATE TABLE IF NOT EXISTS Recipe (
                Id          INTEGER PRIMARY KEY,
                Name        TEXT    NOT NULL UNIQUE
            );

            CREATE TABLE IF NOT EXISTS RecipeVersion (
                Id              INTEGER PRIMARY KEY,
                RecipeId        INTEGER NOT NULL REFERENCES Recipe(Id),
                Version         INTEGER NOT NULL,
                Temperature     REAL    NOT NULL,
                HoldTimeMs      INTEGER NOT NULL,
                RampTimeoutMs   INTEGER NOT NULL,
                CreatedAt       INTEGER NOT NULL,
                UNIQUE (RecipeId, Version)
            );

            CREATE TABLE IF NOT EXISTS RecipeGas (
                RecipeVersionId INTEGER NOT NULL REFERENCES RecipeVersion(Id),
                GasIndex        INTEGER NOT NULL,
                IsOpen          INTEGER NOT NULL,
                PRIMARY KEY (RecipeVersionId, GasIndex)
            );

            CREATE TABLE IF NOT EXISTS WaferHistory (
                Id              INTEGER PRIMARY KEY,
                CassetteId      TEXT    NOT NULL,
                WaferId         INTEGER NOT NULL,
                RecipeVersionId INTEGER REFERENCES RecipeVersion(Id),
                Chamber         TEXT    NOT NULL,
                StartedAt       INTEGER NOT NULL,
                EndedAt         INTEGER NOT NULL,
                Result          TEXT    NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_WaferHistory_StartedAt ON WaferHistory (StartedAt);
            CREATE INDEX IF NOT EXISTS IX_WaferHistory_Wafer ON WaferHistory (CassetteId, WaferId);

            CREATE TABLE IF NOT EXISTS Alarm (
                Id          TEXT    PRIMARY KEY,
                Code        TEXT    NOT NULL,
                Source      TEXT    NOT NULL,
                Severity    TEXT    NOT NULL,
                Message     TEXT    NOT NULL,
                RaisedAt    INTEGER NOT NULL,
                ClearedAt   INTEGER
            );
            CREATE INDEX IF NOT EXISTS IX_Alarm_RaisedAt ON Alarm (RaisedAt);
            CREATE INDEX IF NOT EXISTS IX_Alarm_Active ON Alarm (RaisedAt) WHERE ClearedAt IS NULL;
            """,

            // 2판: 랏 단위 운전. Lot 레시피와 랏 이력을 추가하고, 처리 이력의 카세트 번호를 랏 번호로 부른다
            """
            ALTER TABLE WaferHistory RENAME COLUMN CassetteId TO LotId;

            CREATE TABLE LotRecipe (
                Id          INTEGER PRIMARY KEY,
                Name        TEXT    NOT NULL UNIQUE
            );

            CREATE TABLE LotRecipeVersion (
                Id              INTEGER PRIMARY KEY,
                LotRecipeId     INTEGER NOT NULL REFERENCES LotRecipe(Id),
                Version         INTEGER NOT NULL,
                CreatedAt       INTEGER NOT NULL,
                UNIQUE (LotRecipeId, Version)
            );

            CREATE TABLE LotRecipeSlot (
                LotRecipeVersionId  INTEGER NOT NULL REFERENCES LotRecipeVersion(Id),
                Slot                INTEGER NOT NULL,
                RecipeId            INTEGER NOT NULL REFERENCES Recipe(Id),
                Chamber             TEXT,
                PRIMARY KEY (LotRecipeVersionId, Slot)
            );

            CREATE TABLE LotHistory (
                Id                  INTEGER PRIMARY KEY,
                LotId               TEXT    NOT NULL,
                LotRecipeVersionId  INTEGER REFERENCES LotRecipeVersion(Id),
                WaferCount          INTEGER NOT NULL,
                ProcessedCount      INTEGER NOT NULL,
                StartedAt           INTEGER NOT NULL,
                EndedAt             INTEGER NOT NULL,
                Result              TEXT    NOT NULL
            );
            CREATE INDEX IX_LotHistory_StartedAt ON LotHistory (StartedAt);
            """,

            // 3판: Process 레시피를 여러 스텝으로. 온도는 레시피에 하나, 가스 밸브 조합과 유지 시간은 스텝마다.
            // 그동안의 레시피(가스 조합 하나 + 유지 시간 하나)는 스텝 1개짜리로 옮긴다
            """
            CREATE TABLE RecipeStep (
                Id              INTEGER PRIMARY KEY,
                RecipeVersionId INTEGER NOT NULL REFERENCES RecipeVersion(Id),
                StepNo          INTEGER NOT NULL,
                DurationMs      INTEGER NOT NULL,
                UNIQUE (RecipeVersionId, StepNo)
            );

            CREATE TABLE RecipeStepGas (
                RecipeStepId    INTEGER NOT NULL REFERENCES RecipeStep(Id),
                GasIndex        INTEGER NOT NULL,
                IsOpen          INTEGER NOT NULL,
                PRIMARY KEY (RecipeStepId, GasIndex)
            );

            INSERT INTO RecipeStep (RecipeVersionId, StepNo, DurationMs)
            SELECT Id, 1, HoldTimeMs FROM RecipeVersion;

            INSERT INTO RecipeStepGas (RecipeStepId, GasIndex, IsOpen)
            SELECT s.Id, g.GasIndex, g.IsOpen
            FROM RecipeGas g
            JOIN RecipeStep s ON s.RecipeVersionId = g.RecipeVersionId;

            DROP TABLE RecipeGas;
            ALTER TABLE RecipeVersion DROP COLUMN HoldTimeMs;
            """,

            // 4판: 레시피 삭제(숨김)와, 이미 넣은 기본 레시피 기억
            """
            ALTER TABLE Recipe ADD COLUMN DeletedAt INTEGER;
            ALTER TABLE LotRecipe ADD COLUMN DeletedAt INTEGER;

            CREATE TABLE SeededRecipe (
                Kind        TEXT    NOT NULL,
                Name        TEXT    NOT NULL,
                PRIMARY KEY (Kind, Name)
            );
            """
        };

        private readonly string connectionString;
        #endregion

        #region Properties
        public string Path { get; }
        #endregion

        #region Constructor
        public SqliteDatabase(string path)
        {
            Path = path;
            connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Pooling = false,            // 연결을 닫으면 파일도 놓는다(테스트에서 지울 수 있도록)
                DefaultTimeout = 5          // 다른 연결이 쓰는 중이면 최대 5초 기다린다
            }.ToString();
        }
        #endregion

        #region Methods
        public SqliteConnection Open()
        {
            SqliteConnection connection = new SqliteConnection(connectionString);
            connection.Open();
            connection.Execute("PRAGMA foreign_keys = ON;");
            return connection;
        }

        // 기동 시 한 번. 스키마 생성·갱신 → 지난 실행에서 해제되지 못한 알람 닫기 → 보존 기간 지난 이력 삭제
        public void Initialize(DateTimeOffset now, TimeSpan retention)
        {
            using SqliteConnection connection = Open();
            connection.Execute("PRAGMA journal_mode = WAL;");       // 쓰는 중에도 다른 연결이 읽을 수 있다
            Migrate(connection);

            using SqliteTransaction transaction = connection.BeginTransaction();
            long nowMs = now.ToUnixTimeMilliseconds();
            long cutoffMs = (now - retention).ToUnixTimeMilliseconds();

            // 프로그램이 꺼질 때 활성이던 알람은 해제 기록이 없다. 기동 시각으로 닫는다
            connection.Execute("UPDATE Alarm SET ClearedAt = @nowMs WHERE ClearedAt IS NULL;", new { nowMs }, transaction);
            connection.Execute("DELETE FROM Alarm WHERE ClearedAt < @cutoffMs;", new { cutoffMs }, transaction);
            connection.Execute("DELETE FROM WaferHistory WHERE StartedAt < @cutoffMs;", new { cutoffMs }, transaction);
            connection.Execute("DELETE FROM LotHistory WHERE StartedAt < @cutoffMs;", new { cutoffMs }, transaction);
            PurgeDeletedRecipes(connection, transaction);          // 이력이 지워져 더는 참조되지 않는 삭제 레시피
            transaction.Commit();
        }

        // 기본 레시피를 넣어도 되는지 묻는다. 그 이름을 처음 묻는 것이면 적어 두고 true, 전에 물은 적이 있으면 false.
        // kind: "Process" 또는 "Lot"
        public bool ClaimSeed(string kind, string name)
        {
            using SqliteConnection connection = Open();
            return connection.Execute("INSERT OR IGNORE INTO SeededRecipe (Kind, Name) VALUES (@kind, @name);", new { kind, name }) == 1;
        }

        // 삭제(숨김)한 레시피 가운데 이력이 더는 참조하지 않는 것을 버전·스텝·슬롯 행까지 지운다.
        // Lot 레시피를 먼저 지운다: 지워진 Lot 레시피의 슬롯이 붙잡고 있던 Process 레시피도 이어서 지울 수 있게 된다.
        // 사용 중인 Lot 레시피의 옛 버전이 가리키는 Process 레시피는 숨긴 채로 남는다(옛 버전 내용을 보여 줘야 하므로)
        internal static void PurgeDeletedRecipes(SqliteConnection connection, SqliteTransaction transaction)
        {
            List<long> lots = connection.Query<long>("""
                SELECT l.Id FROM LotRecipe l
                WHERE l.DeletedAt IS NOT NULL
                  AND NOT EXISTS (SELECT 1 FROM LotHistory h
                                  JOIN LotRecipeVersion lv ON lv.Id = h.LotRecipeVersionId
                                  WHERE lv.LotRecipeId = l.Id);
                """, transaction: transaction).ToList();
            if (lots.Count > 0)
            {
                connection.Execute("""
                    DELETE FROM LotRecipeSlot WHERE LotRecipeVersionId IN (SELECT Id FROM LotRecipeVersion WHERE LotRecipeId IN @lots);
                    DELETE FROM LotRecipeVersion WHERE LotRecipeId IN @lots;
                    DELETE FROM LotRecipe WHERE Id IN @lots;
                    """, new { lots }, transaction);
            }

            List<long> recipes = connection.Query<long>("""
                SELECT r.Id FROM Recipe r
                WHERE r.DeletedAt IS NOT NULL
                  AND NOT EXISTS (SELECT 1 FROM WaferHistory w
                                  JOIN RecipeVersion rv ON rv.Id = w.RecipeVersionId
                                  WHERE rv.RecipeId = r.Id)
                  AND NOT EXISTS (SELECT 1 FROM LotRecipeSlot s WHERE s.RecipeId = r.Id);
                """, transaction: transaction).ToList();
            if (recipes.Count > 0)
            {
                connection.Execute("""
                    DELETE FROM RecipeStepGas WHERE RecipeStepId IN (
                        SELECT s.Id FROM RecipeStep s JOIN RecipeVersion rv ON rv.Id = s.RecipeVersionId WHERE rv.RecipeId IN @recipes);
                    DELETE FROM RecipeStep WHERE RecipeVersionId IN (SELECT Id FROM RecipeVersion WHERE RecipeId IN @recipes);
                    DELETE FROM RecipeVersion WHERE RecipeId IN @recipes;
                    DELETE FROM Recipe WHERE Id IN @recipes;
                    """, new { recipes }, transaction);
            }
        }

        // 아직 적용하지 않은 판을 차례로 실행한다. 판 하나는 트랜잭션 하나라서 중간에 실패하면 그 판은 통째로 취소된다
        private static void Migrate(SqliteConnection connection)
        {
            int version = connection.ExecuteScalar<int>("PRAGMA user_version;");
            if (version > Migrations.Length)
                throw new InvalidOperationException($"DB 스키마({version}판)가 이 프로그램({Migrations.Length}판)보다 새것입니다.");

            for (int i = version; i < Migrations.Length; i++)
            {
                using SqliteTransaction transaction = connection.BeginTransaction();
                connection.Execute(Migrations[i], transaction: transaction);
                connection.Execute($"PRAGMA user_version = {i + 1};", transaction: transaction);
                transaction.Commit();
            }
        }

        public static long ToMs(DateTimeOffset time) => time.ToUnixTimeMilliseconds();
        public static DateTimeOffset FromMs(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms);
        #endregion
    }
}
