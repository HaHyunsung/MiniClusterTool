using System;
using Dapper;
using Microsoft.Data.Sqlite;

namespace FabStack.Cluster.Infrastructure
{
    // SQLite 파일 하나. 스키마 생성, 연결, 정리 정책을 맡는다.
    //
    // 스키마 결정
    // - 레시피: Recipe(이름) ← RecipeVersion(조건 한 벌) ← RecipeGas(가스별 열림). 버전 행은 추가만 하고 UPDATE하지 않는다.
    //   가스는 개수가 챔버마다 달라질 수 있어 열 3개가 아니라 행으로 둔다.
    // - 처리 이력: WaferHistory가 RecipeVersion.Id를 참조한다. 레시피가 나중에 바뀌어도 당시 조건을 그대로 찾을 수 있다.
    // - 알람: 발생 때 INSERT, 해제 때 ClearedAt만 UPDATE. 활성 알람 = ClearedAt IS NULL.
    // - 시각은 UTC 밀리초 정수. 정렬과 범위 검색이 단순하고 문자열보다 작다.
    // - 인덱스: 이력은 시각 범위로 조회하므로 시각에. 활성 알람은 부분 인덱스(ClearedAt IS NULL)로 따로.
    // - 정리 정책: 기동 시 보존 기간이 지난 처리 이력과 해제된 알람을 지운다. 레시피 버전은 이력이 참조하므로 지우지 않는다.
    public sealed class SqliteDatabase
    {
        #region Fields
        private const string Schema = """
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
            """;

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

        // 기동 시 한 번. 스키마 생성 → 지난 실행에서 해제되지 못한 알람 닫기 → 보존 기간 지난 이력 삭제
        public void Initialize(DateTimeOffset now, TimeSpan retention)
        {
            using SqliteConnection connection = Open();
            connection.Execute("PRAGMA journal_mode = WAL;");       // 쓰는 중에도 다른 연결이 읽을 수 있다
            connection.Execute(Schema);

            using SqliteTransaction transaction = connection.BeginTransaction();
            long nowMs = now.ToUnixTimeMilliseconds();
            long cutoffMs = (now - retention).ToUnixTimeMilliseconds();

            // 프로그램이 꺼질 때 활성이던 알람은 해제 기록이 없다. 기동 시각으로 닫는다
            connection.Execute("UPDATE Alarm SET ClearedAt = @nowMs WHERE ClearedAt IS NULL;", new { nowMs }, transaction);
            connection.Execute("DELETE FROM Alarm WHERE ClearedAt < @cutoffMs;", new { cutoffMs }, transaction);
            connection.Execute("DELETE FROM WaferHistory WHERE StartedAt < @cutoffMs;", new { cutoffMs }, transaction);
            transaction.Commit();
        }

        public static long ToMs(DateTimeOffset time) => time.ToUnixTimeMilliseconds();
        public static DateTimeOffset FromMs(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms);
        #endregion
    }
}
