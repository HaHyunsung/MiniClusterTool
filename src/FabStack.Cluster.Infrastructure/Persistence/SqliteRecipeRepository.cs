using System;
using System.Collections.Generic;
using System.Linq;
using Dapper;
using FabStack.Core;
using Microsoft.Data.Sqlite;

namespace FabStack.Cluster.Infrastructure
{
    // Process 레시피 저장소. 새 버전은 INSERT만 하고 기존 버전 행은 건드리지 않는다
    public sealed class SqliteRecipeRepository : IRecipeRepository
    {
        #region Fields
        private const string SelectVersion = """
            SELECT rv.Id, r.Name, rv.Version, rv.Temperature, rv.HoldTimeMs, rv.RampTimeoutMs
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
            return connection.Query<string>("SELECT Name FROM Recipe ORDER BY Name;").ToList();
        }

        public ProcessRecipe? GetLatest(string name)
        {
            using SqliteConnection connection = database.Open();
            VersionRow? row = connection.QuerySingleOrDefault<VersionRow>(
                SelectVersion + " WHERE r.Name = @name ORDER BY rv.Version DESC LIMIT 1;", new { name });
            return row is null ? null : ToRecipe(connection, row);
        }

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
            return connection.Query<VersionRow>(SelectVersion + " WHERE r.Name = @name ORDER BY rv.Version;", new { name })
                             .Select(row => ToRecipe(connection, row))
                             .ToList();
        }

        public ProcessRecipe SaveNewVersion(ProcessRecipe recipe)
        {
            using SqliteConnection connection = database.Open();
            using SqliteTransaction transaction = connection.BeginTransaction();

            connection.Execute("INSERT OR IGNORE INTO Recipe (Name) VALUES (@Name);", new { recipe.Name }, transaction);
            long recipeId = connection.ExecuteScalar<long>("SELECT Id FROM Recipe WHERE Name = @Name;", new { recipe.Name }, transaction);
            int version = connection.ExecuteScalar<int>(
                "SELECT COALESCE(MAX(Version), 0) + 1 FROM RecipeVersion WHERE RecipeId = @recipeId;", new { recipeId }, transaction);

            long versionId = connection.ExecuteScalar<long>("""
                INSERT INTO RecipeVersion (RecipeId, Version, Temperature, HoldTimeMs, RampTimeoutMs, CreatedAt)
                VALUES (@recipeId, @version, @Temperature, @HoldTimeMs, @RampTimeoutMs, @CreatedAt);
                SELECT last_insert_rowid();
                """,
                new
                {
                    recipeId,
                    version,
                    recipe.Temperature,
                    HoldTimeMs = (long)recipe.HoldTime.TotalMilliseconds,
                    RampTimeoutMs = (long)recipe.RampTimeout.TotalMilliseconds,
                    CreatedAt = SqliteDatabase.ToMs(clock.Now)
                },
                transaction);

            for (int i = 0; i < recipe.GasOpen.Count; i++)
                connection.Execute("INSERT INTO RecipeGas (RecipeVersionId, GasIndex, IsOpen) VALUES (@versionId, @i, @isOpen);",
                                   new { versionId, i, isOpen = recipe.GasOpen[i] ? 1 : 0 }, transaction);

            transaction.Commit();
            return recipe with { Version = version };
        }

        private static ProcessRecipe ToRecipe(SqliteConnection connection, VersionRow row)
        {
            List<bool> gasOpen = connection.Query<long>(
                    "SELECT IsOpen FROM RecipeGas WHERE RecipeVersionId = @Id ORDER BY GasIndex;", new { row.Id })
                .Select(isOpen => isOpen != 0)
                .ToList();

            return new ProcessRecipe(row.Name, row.Temperature, gasOpen,
                                     TimeSpan.FromMilliseconds(row.HoldTimeMs), TimeSpan.FromMilliseconds(row.RampTimeoutMs),
                                     (int)row.Version);
        }

        // Dapper가 열 이름으로 채우는 행
        private sealed class VersionRow
        {
            public long Id { get; set; }
            public string Name { get; set; } = "";
            public long Version { get; set; }
            public double Temperature { get; set; }
            public long HoldTimeMs { get; set; }
            public long RampTimeoutMs { get; set; }
        }
        #endregion
    }
}
