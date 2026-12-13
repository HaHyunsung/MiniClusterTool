using System;
using System.Collections.Generic;
using System.Linq;
using Dapper;
using FabStack.Core;
using Microsoft.Data.Sqlite;

namespace FabStack.Cluster.Infrastructure
{
    // Process 레시피 저장소. 새 버전은 INSERT만 하고 기존 버전 행은 건드리지 않는다.
    // 삭제는 Recipe.DeletedAt을 적는 숨김이고, 이력이 참조하지 않으면 행까지 지운다(SqliteDatabase.PurgeDeletedRecipes)
    public sealed class SqliteRecipeRepository : IRecipeRepository
    {
        #region Fields
        private const string SelectVersion = """
            SELECT rv.Id, r.Name, rv.Version, rv.Temperature, rv.RampTimeoutMs
            FROM RecipeVersion rv
            JOIN Recipe r ON r.Id = rv.RecipeId
            """;

        private readonly SqliteDatabase database;
        private readonly IClock clock;
        #endregion

        #region Constructor
        public SqliteRecipeRepository(SqliteDatabase database, IClock clock)
        {
            this.database = database;
            this.clock = clock;
        }
        #endregion

        #region Methods
        public IReadOnlyList<string> GetNames()
        {
            using SqliteConnection connection = database.Open();
            return connection.Query<string>("SELECT Name FROM Recipe WHERE DeletedAt IS NULL ORDER BY Name;").ToList();
        }

        public ProcessRecipe? GetLatest(string name)
        {
            using SqliteConnection connection = database.Open();
            VersionRow? row = connection.QuerySingleOrDefault<VersionRow>(
                SelectVersion + " WHERE r.Name = @name AND r.DeletedAt IS NULL ORDER BY rv.Version DESC LIMIT 1;", new { name });
            return row is null ? null : ToRecipe(connection, row);
        }

        // 이력이 가리키는 조건을 읽는 데 쓰이므로 삭제(숨김)한 레시피의 버전도 돌려준다
        public ProcessRecipe? Get(string name, int version)
        {
            using SqliteConnection connection = database.Open();
            VersionRow? row = connection.QuerySingleOrDefault<VersionRow>(
                SelectVersion + " WHERE r.Name = @name AND rv.Version = @version;", new { name, version });
            return row is null ? null : ToRecipe(connection, row);
        }

        public IReadOnlyList<ProcessRecipe> GetVersions(string name)
        {
            using SqliteConnection connection = database.Open();
            return connection.Query<VersionRow>(SelectVersion + " WHERE r.Name = @name AND r.DeletedAt IS NULL ORDER BY rv.Version;", new { name })
                             .Select(row => ToRecipe(connection, row))
                             .ToList();
        }

        public ProcessRecipe SaveNewVersion(ProcessRecipe recipe)
        {
            using SqliteConnection connection = database.Open();
            using SqliteTransaction transaction = connection.BeginTransaction();

            connection.Execute("INSERT OR IGNORE INTO Recipe (Name) VALUES (@Name);", new { recipe.Name }, transaction);
            long recipeId = connection.ExecuteScalar<long>("SELECT Id FROM Recipe WHERE Name = @Name;", new { recipe.Name }, transaction);
            connection.Execute("UPDATE Recipe SET DeletedAt = NULL WHERE Id = @recipeId;", new { recipeId }, transaction);     // 삭제했던 이름이면 되살린다
            int version = connection.ExecuteScalar<int>(
                "SELECT COALESCE(MAX(Version), 0) + 1 FROM RecipeVersion WHERE RecipeId = @recipeId;", new { recipeId }, transaction);

            long versionId = connection.ExecuteScalar<long>("""
                INSERT INTO RecipeVersion (RecipeId, Version, Temperature, RampTimeoutMs, CreatedAt)
                VALUES (@recipeId, @version, @Temperature, @RampTimeoutMs, @CreatedAt);
                SELECT last_insert_rowid();
                """,
                new
                {
                    recipeId,
                    version,
                    recipe.Temperature,
                    RampTimeoutMs = (long)recipe.RampTimeout.TotalMilliseconds,
                    CreatedAt = SqliteDatabase.ToMs(clock.Now)
                },
                transaction);

            for (int n = 0; n < recipe.Steps.Count; n++)
            {
                ProcessStep step = recipe.Steps[n];
                long stepId = connection.ExecuteScalar<long>("""
                    INSERT INTO RecipeStep (RecipeVersionId, StepNo, DurationMs) VALUES (@versionId, @stepNo, @durationMs);
                    SELECT last_insert_rowid();
                    """,
                    new { versionId, stepNo = n + 1, durationMs = (long)step.Duration.TotalMilliseconds }, transaction);

                for (int i = 0; i < step.GasOpen.Count; i++)
                    connection.Execute("INSERT INTO RecipeStepGas (RecipeStepId, GasIndex, IsOpen) VALUES (@stepId, @i, @isOpen);",
                                       new { stepId, i, isOpen = step.GasOpen[i] ? 1 : 0 }, transaction);
            }

            transaction.Commit();
            return recipe with { Version = version };
        }

        public RecipeDeleteResult Delete(string name)
        {
            using SqliteConnection connection = database.Open();
            using SqliteTransaction transaction = connection.BeginTransaction();

            int hidden = connection.Execute("UPDATE Recipe SET DeletedAt = @now WHERE Name = @name AND DeletedAt IS NULL;",
                                            new { name, now = SqliteDatabase.ToMs(clock.Now) }, transaction);
            if (hidden == 0) return RecipeDeleteResult.NotFound;

            SqliteDatabase.PurgeDeletedRecipes(connection, transaction);
            bool remains = connection.ExecuteScalar<long>("SELECT COUNT(*) FROM Recipe WHERE Name = @name;", new { name }, transaction) > 0;

            transaction.Commit();
            return remains ? RecipeDeleteResult.Hidden : RecipeDeleteResult.Removed;
        }

        // 버전 한 행에 스텝과 스텝별 가스를 붙여 레시피 한 벌로 만든다
        private static ProcessRecipe ToRecipe(SqliteConnection connection, VersionRow row)
        {
            List<ProcessStep> steps = connection.Query<StepRow>(
                    "SELECT Id, DurationMs FROM RecipeStep WHERE RecipeVersionId = @Id ORDER BY StepNo;", new { row.Id })
                .Select(step => new ProcessStep(
                    connection.Query<long>("SELECT IsOpen FROM RecipeStepGas WHERE RecipeStepId = @Id ORDER BY GasIndex;", new { step.Id })
                              .Select(isOpen => isOpen != 0)
                              .ToList(),
                    TimeSpan.FromMilliseconds(step.DurationMs)))
                .ToList();

            return new ProcessRecipe(row.Name, row.Temperature, steps, TimeSpan.FromMilliseconds(row.RampTimeoutMs), (int)row.Version);
        }

        // Dapper가 열 이름으로 채우는 행
        private sealed class VersionRow
        {
            public long Id { get; set; }
            public string Name { get; set; } = "";
            public long Version { get; set; }
            public double Temperature { get; set; }
            public long RampTimeoutMs { get; set; }
        }

        private sealed class StepRow
        {
            public long Id { get; set; }
            public long DurationMs { get; set; }
        }
        #endregion
    }
}
