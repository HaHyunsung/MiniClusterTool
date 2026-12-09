using System;
using System.Collections.Generic;
using System.Linq;
using Dapper;
using FabStack.Core;
using Microsoft.Data.Sqlite;

namespace FabStack.Cluster.Infrastructure
{
    // 이력 조회. 화면과 테스트에서 쓴다(스캔 스레드에서 부르지 않는다)
    public sealed class SqliteHistoryQueries : IHistoryQueries
    {
        #region Fields
        private const string SelectAlarm = "SELECT Id, Code, Source, Severity, Message, RaisedAt, ClearedAt FROM Alarm";

        private readonly SqliteDatabase database;
        private readonly IRecipeRepository recipes;
        #endregion

        #region Constructor
        public SqliteHistoryQueries(SqliteDatabase database, IRecipeRepository recipes)
        {
            this.database = database;
            this.recipes = recipes;
        }
        #endregion

        #region Methods
        public IReadOnlyList<Alarm> GetActiveAlarms()
        {
            using SqliteConnection connection = database.Open();
            return connection.Query<AlarmRow>(SelectAlarm + " WHERE ClearedAt IS NULL ORDER BY RaisedAt;")
                             .Select(ToAlarm).ToList();
        }

        // 최근 것부터
        public IReadOnlyList<Alarm> GetAlarms(DateTimeOffset from, DateTimeOffset to)
        {
            using SqliteConnection connection = database.Open();
            return connection.Query<AlarmRow>(SelectAlarm + " WHERE RaisedAt >= @fromMs AND RaisedAt < @toMs ORDER BY RaisedAt DESC;",
                                              new { fromMs = SqliteDatabase.ToMs(from), toMs = SqliteDatabase.ToMs(to) })
                             .Select(ToAlarm).ToList();
        }

        // 최근 것부터
        public IReadOnlyList<LotRecord> GetLots(DateTimeOffset from, DateTimeOffset to)
        {
            using SqliteConnection connection = database.Open();
            return connection.Query<LotRow>("""
                    SELECT h.LotId, h.WaferCount, h.ProcessedCount, h.StartedAt, h.EndedAt, h.Result,
                           l.Name AS RecipeName, lv.Version AS RecipeVersion
                    FROM LotHistory h
                    LEFT JOIN LotRecipeVersion lv ON lv.Id = h.LotRecipeVersionId
                    LEFT JOIN LotRecipe l ON l.Id = lv.LotRecipeId
                    WHERE h.StartedAt >= @fromMs AND h.StartedAt < @toMs
                    ORDER BY h.StartedAt DESC, h.Id DESC;
                    """, new { fromMs = SqliteDatabase.ToMs(from), toMs = SqliteDatabase.ToMs(to) })
                .Select(row => new LotRecord(row.LotId, row.RecipeName ?? "", (int)(row.RecipeVersion ?? 0),
                                             (int)row.WaferCount, (int)row.ProcessedCount,
                                             SqliteDatabase.FromMs(row.StartedAt), SqliteDatabase.FromMs(row.EndedAt),
                                             Enum.Parse<LotResult>(row.Result)))
                .ToList();
        }

        // 최근 것부터
        public IReadOnlyList<WaferHistoryEntry> GetWafers(DateTimeOffset from, DateTimeOffset to) =>
            QueryWafers("WHERE w.StartedAt >= @fromMs AND w.StartedAt < @toMs", "",
                        new { fromMs = SqliteDatabase.ToMs(from), toMs = SqliteDatabase.ToMs(to) });

        // 최근 것부터 count건
        public IReadOnlyList<WaferHistoryEntry> GetRecentWafers(int count) => QueryWafers("", "LIMIT @count", new { count });

        private IReadOnlyList<WaferHistoryEntry> QueryWafers(string where, string limit, object parameters)
        {
            List<WaferRow> rows;
            using (SqliteConnection connection = database.Open())
            {
                rows = connection.Query<WaferRow>($"""
                    SELECT w.LotId, w.WaferId, w.Chamber, w.StartedAt, w.EndedAt, w.Result,
                           r.Name AS RecipeName, rv.Version AS RecipeVersion
                    FROM WaferHistory w
                    LEFT JOIN RecipeVersion rv ON rv.Id = w.RecipeVersionId
                    LEFT JOIN Recipe r ON r.Id = rv.RecipeId
                    {where}
                    ORDER BY w.StartedAt DESC, w.Id DESC
                    {limit};
                    """, parameters).ToList();
            }

            // 같은 레시피 버전은 한 번만 읽는다
            Dictionary<(string, int), ProcessRecipe?> cache = new();
            ProcessRecipe? Recipe(WaferRow row)
            {
                if (row.RecipeName is null) return null;

                (string, int) key = (row.RecipeName, (int)row.RecipeVersion!.Value);
                if (!cache.TryGetValue(key, out ProcessRecipe? recipe))
                    cache.Add(key, recipe = recipes.Get(key.Item1, key.Item2));
                return recipe;
            }

            return rows.Select(row => new WaferHistoryEntry(
                    row.LotId, (int)row.WaferId, row.Chamber,
                    SqliteDatabase.FromMs(row.StartedAt), SqliteDatabase.FromMs(row.EndedAt),
                    Enum.Parse<WaferResult>(row.Result), Recipe(row)))
                .ToList();
        }

        private static Alarm ToAlarm(AlarmRow row) =>
            new Alarm(Guid.ParseExact(row.Id, "N"), row.Code, row.Source, Enum.Parse<AlarmSeverity>(row.Severity), row.Message,
                      SqliteDatabase.FromMs(row.RaisedAt))
            {
                ClearedAt = row.ClearedAt is long cleared ? SqliteDatabase.FromMs(cleared) : null
            };

        private sealed class AlarmRow
        {
            public string Id { get; set; } = "";
            public string Code { get; set; } = "";
            public string Source { get; set; } = "";
            public string Severity { get; set; } = "";
            public string Message { get; set; } = "";
            public long RaisedAt { get; set; }
            public long? ClearedAt { get; set; }
        }

        private sealed class LotRow
        {
            public string LotId { get; set; } = "";
            public long WaferCount { get; set; }
            public long ProcessedCount { get; set; }
            public long StartedAt { get; set; }
            public long EndedAt { get; set; }
            public string Result { get; set; } = "";
            public string? RecipeName { get; set; }
            public long? RecipeVersion { get; set; }
        }

        private sealed class WaferRow
        {
            public string LotId { get; set; } = "";
            public long WaferId { get; set; }
            public string Chamber { get; set; } = "";
            public long StartedAt { get; set; }
            public long EndedAt { get; set; }
            public string Result { get; set; } = "";
            public string? RecipeName { get; set; }
            public long? RecipeVersion { get; set; }
        }
        #endregion
    }
}
