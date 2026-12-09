using System;
using System.Collections.Generic;
using System.Linq;
using Dapper;
using FabStack.Core;
using Microsoft.Data.Sqlite;

namespace FabStack.Cluster.Infrastructure
{
    // Lot 레시피 저장소. 새 버전은 INSERT만 하고 기존 버전 행은 건드리지 않는다
    public sealed class SqliteLotRecipeRepository : ILotRecipeRepository
    {
        #region Fields
        private const string SelectVersion = """
            SELECT lv.Id, l.Name, lv.Version
            FROM LotRecipeVersion lv
            JOIN LotRecipe l ON l.Id = lv.LotRecipeId
            """;

        private readonly SqliteDatabase database;
        private readonly IClock clock;
        #endregion

        #region Constructor
        public SqliteLotRecipeRepository(SqliteDatabase database, IClock clock)
        {
            this.database = database;
            this.clock = clock;
        }
        #endregion

        #region Methods
        public IReadOnlyList<string> GetNames()
        {
            using SqliteConnection connection = database.Open();
            return connection.Query<string>("SELECT Name FROM LotRecipe ORDER BY Name;").ToList();
        }

        public LotRecipe? GetLatest(string name)
        {
            using SqliteConnection connection = database.Open();
            VersionRow? row = connection.QuerySingleOrDefault<VersionRow>(
                SelectVersion + " WHERE l.Name = @name ORDER BY lv.Version DESC LIMIT 1;", new { name });
            return row is null ? null : ToRecipe(connection, row);
        }

        public LotRecipe? Get(string name, int version)
        {
            using SqliteConnection connection = database.Open();
            VersionRow? row = connection.QuerySingleOrDefault<VersionRow>(
                SelectVersion + " WHERE l.Name = @name AND lv.Version = @version;", new { name, version });
            return row is null ? null : ToRecipe(connection, row);
        }

        public IReadOnlyList<LotRecipe> GetVersions(string name)
        {
            using SqliteConnection connection = database.Open();
            return connection.Query<VersionRow>(SelectVersion + " WHERE l.Name = @name ORDER BY lv.Version;", new { name })
                             .Select(row => ToRecipe(connection, row))
                             .ToList();
        }

        // 슬롯이 가리키는 Process 레시피가 저장되어 있지 않으면 예외(트랜잭션 취소). 저장 전에 RecipeRules로 검증한다
        public LotRecipe SaveNewVersion(LotRecipe recipe)
        {
            using SqliteConnection connection = database.Open();
            using SqliteTransaction transaction = connection.BeginTransaction();

            connection.Execute("INSERT OR IGNORE INTO LotRecipe (Name) VALUES (@Name);", new { recipe.Name }, transaction);
            long recipeId = connection.ExecuteScalar<long>("SELECT Id FROM LotRecipe WHERE Name = @Name;", new { recipe.Name }, transaction);
            int version = connection.ExecuteScalar<int>(
                "SELECT COALESCE(MAX(Version), 0) + 1 FROM LotRecipeVersion WHERE LotRecipeId = @recipeId;", new { recipeId }, transaction);

            long versionId = connection.ExecuteScalar<long>("""
                INSERT INTO LotRecipeVersion (LotRecipeId, Version, CreatedAt)
                VALUES (@recipeId, @version, @CreatedAt);
                SELECT last_insert_rowid();
                """,
                new { recipeId, version, CreatedAt = SqliteDatabase.ToMs(clock.Now) },
                transaction);

            foreach (LotSlot slot in recipe.Slots)
                connection.Execute("""
                    INSERT INTO LotRecipeSlot (LotRecipeVersionId, Slot, RecipeId, Chamber)
                    VALUES (@versionId, @Slot, (SELECT Id FROM Recipe WHERE Name = @ProcessRecipe), @Chamber);
                    """,
                    new { versionId, slot.Slot, slot.ProcessRecipe, slot.Chamber }, transaction);

            transaction.Commit();
            return recipe with { Version = version };
        }

        private static LotRecipe ToRecipe(SqliteConnection connection, VersionRow row)
        {
            List<LotSlot> slots = connection.Query<SlotRow>("""
                    SELECT s.Slot, r.Name AS ProcessRecipe, s.Chamber
                    FROM LotRecipeSlot s
                    JOIN Recipe r ON r.Id = s.RecipeId
                    WHERE s.LotRecipeVersionId = @Id
                    ORDER BY s.Slot;
                    """, new { row.Id })
                .Select(slot => new LotSlot((int)slot.Slot, slot.ProcessRecipe, slot.Chamber))
                .ToList();

            return new LotRecipe(row.Name, slots, (int)row.Version);
        }

        // Dapper가 열 이름으로 채우는 행
        private sealed class VersionRow
        {
            public long Id { get; set; }
            public string Name { get; set; } = "";
            public long Version { get; set; }
        }

        private sealed class SlotRow
        {
            public long Slot { get; set; }
            public string ProcessRecipe { get; set; } = "";
            public string? Chamber { get; set; }
        }
        #endregion
    }
}
