using System;
using System.Collections.Generic;
using System.Linq;
using Dapper;
using FabStack.Core;
using Microsoft.Data.Sqlite;

namespace FabStack.Cluster.Infrastructure
{
    // Lot 레시피 저장소. 새 버전은 INSERT만 하고 기존 버전 행은 건드리지 않는다. 삭제 규칙은 Process 레시피와 같다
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
            return connection.Query<string>("SELECT Name FROM LotRecipe WHERE DeletedAt IS NULL ORDER BY Name;").ToList();
        }

        public LotRecipe? GetLatest(string name)
        {
            using SqliteConnection connection = database.Open();
            VersionRow? row = connection.QuerySingleOrDefault<VersionRow>(
                SelectVersion + " WHERE l.Name = @name AND l.DeletedAt IS NULL ORDER BY lv.Version DESC LIMIT 1;", new { name });
            return row is null ? null : ToRecipe(connection, row);
        }

        // 진행 중인 랏이나 이력이 가리키는 버전을 읽는 데 쓰이므로 삭제(숨김)한 레시피의 버전도 돌려준다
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
            return connection.Query<VersionRow>(SelectVersion + " WHERE l.Name = @name AND l.DeletedAt IS NULL ORDER BY lv.Version;", new { name })
                             .Select(row => ToRecipe(connection, row))
                             .ToList();
        }

        // 슬롯이 가리키는 Process 레시피가 저장되어 있지 않으면(삭제한 것 포함) 예외(트랜잭션 취소). 저장 전에 RecipeRules로 검증한다
        public LotRecipe SaveNewVersion(LotRecipe recipe)
        {
            using SqliteConnection connection = database.Open();
            using SqliteTransaction transaction = connection.BeginTransaction();

            connection.Execute("INSERT OR IGNORE INTO LotRecipe (Name) VALUES (@Name);", new { recipe.Name }, transaction);
            long recipeId = connection.ExecuteScalar<long>("SELECT Id FROM LotRecipe WHERE Name = @Name;", new { recipe.Name }, transaction);
            connection.Execute("UPDATE LotRecipe SET DeletedAt = NULL WHERE Id = @recipeId;", new { recipeId }, transaction);  // 삭제했던 이름이면 되살린다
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
                    VALUES (@versionId, @Slot, (SELECT Id FROM Recipe WHERE Name = @ProcessRecipe AND DeletedAt IS NULL), @Chamber);
                    """,
                    new { versionId, slot.Slot, slot.ProcessRecipe, slot.Chamber }, transaction);

            transaction.Commit();
            return recipe with { Version = version };
        }

        public RecipeDeleteResult Delete(string name)
        {
            using SqliteConnection connection = database.Open();
            using SqliteTransaction transaction = connection.BeginTransaction();

            int hidden = connection.Execute("UPDATE LotRecipe SET DeletedAt = @now WHERE Name = @name AND DeletedAt IS NULL;",
                                            new { name, now = SqliteDatabase.ToMs(clock.Now) }, transaction);
            if (hidden == 0) return RecipeDeleteResult.NotFound;

            SqliteDatabase.PurgeDeletedRecipes(connection, transaction);
            bool remains = connection.ExecuteScalar<long>("SELECT COUNT(*) FROM LotRecipe WHERE Name = @name;", new { name }, transaction) > 0;

            transaction.Commit();
            return remains ? RecipeDeleteResult.Hidden : RecipeDeleteResult.Removed;
        }

        // 최신 버전의 슬롯이 그 Process 레시피를 가리키는 Lot 레시피. 옛 버전에서만 쓰던 것은 세지 않는다
        public IReadOnlyList<string> GetNamesUsing(string processRecipe)
        {
            using SqliteConnection connection = database.Open();
            return connection.Query<string>("""
                SELECT l.Name
                FROM LotRecipe l
                JOIN LotRecipeVersion lv ON lv.LotRecipeId = l.Id
                WHERE l.DeletedAt IS NULL
                  AND lv.Version = (SELECT MAX(Version) FROM LotRecipeVersion WHERE LotRecipeId = l.Id)
                  AND EXISTS (SELECT 1 FROM LotRecipeSlot s
                              JOIN Recipe r ON r.Id = s.RecipeId
                              WHERE s.LotRecipeVersionId = lv.Id AND r.Name = @processRecipe)
                ORDER BY l.Name;
                """, new { processRecipe }).ToList();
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
