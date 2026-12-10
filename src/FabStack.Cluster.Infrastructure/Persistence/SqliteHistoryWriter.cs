using System;
using System.Collections.Generic;
using System.Threading.Channels;
using System.Threading.Tasks;
using Dapper;
using FabStack.Core;
using Microsoft.Data.Sqlite;

namespace FabStack.Cluster.Infrastructure
{
    // 알람, 웨이퍼 처리 이력, 랏 이력을 DB에 쓴다. 스캔 스레드는 큐에 넣기만 하고, 쓰기는 별도 작업이 한다.
    // 쌓인 만큼 모아 트랜잭션 하나로 쓴다.
    public sealed class SqliteHistoryWriter : IAlarmLog, IProcessHistoryLog, IAsyncDisposable
    {
        #region Fields
        private readonly SqliteDatabase database;
        private readonly Channel<Action<SqliteConnection, SqliteTransaction>> queue =
            Channel.CreateUnbounded<Action<SqliteConnection, SqliteTransaction>>(new UnboundedChannelOptions { SingleReader = true });
        private Task? loop;
        #endregion

        #region Properties
        public Exception? LastError { get; private set; }      // 마지막 쓰기 실패. 실패해도 다음 기록은 계속 쓴다
        #endregion

        #region Constructor
        public SqliteHistoryWriter(SqliteDatabase database)
        {
            this.database = database;
        }
        #endregion

        #region Methods
        public void Start()
        {
            if (loop is not null) throw new InvalidOperationException("이미 시작했습니다.");
            loop = Task.Run(RunAsync);
        }

        // 남은 기록을 다 쓰고 끝낸다
        public async Task StopAsync()
        {
            queue.Writer.TryComplete();
            if (loop is not null) await loop;
        }

        public async ValueTask DisposeAsync() => await StopAsync();

        public void Raised(Alarm alarm) => Enqueue((connection, transaction) => connection.Execute("""
            INSERT INTO Alarm (Id, Code, Source, Severity, Message, RaisedAt)
            VALUES (@Id, @Code, @Source, @Severity, @Message, @RaisedAt);
            """,
            new
            {
                Id = alarm.Id.ToString("N"),
                alarm.Code,
                alarm.Source,
                Severity = alarm.Severity.ToString(),
                alarm.Message,
                RaisedAt = SqliteDatabase.ToMs(alarm.RaisedAt)
            },
            transaction));

        public void Cleared(Alarm alarm) => Enqueue((connection, transaction) => connection.Execute(
            "UPDATE Alarm SET ClearedAt = @ClearedAt WHERE Id = @Id;",
            new { Id = alarm.Id.ToString("N"), ClearedAt = SqliteDatabase.ToMs(alarm.ClearedAt ?? alarm.RaisedAt) },
            transaction));

        // 레시피는 이름과 버전으로 찾아 버전 행을 참조한다. 저장되지 않은 레시피면 참조는 NULL
        public void Record(WaferProcessRecord record) => Enqueue((connection, transaction) => connection.Execute("""
            INSERT INTO WaferHistory (LotId, WaferId, RecipeVersionId, Chamber, StartedAt, EndedAt, Result)
            VALUES (@LotId, @WaferId,
                    (SELECT rv.Id FROM RecipeVersion rv JOIN Recipe r ON r.Id = rv.RecipeId
                     WHERE r.Name = @RecipeName AND rv.Version = @RecipeVersion),
                    @Chamber, @StartedAt, @EndedAt, @Result);
            """,
            new
            {
                record.LotId,
                record.WaferId,
                record.RecipeName,
                record.RecipeVersion,
                record.Chamber,
                StartedAt = SqliteDatabase.ToMs(record.StartedAt),
                EndedAt = SqliteDatabase.ToMs(record.EndedAt),
                Result = record.Result.ToString()
            },
            transaction));

        public void Record(LotRecord record) => Enqueue((connection, transaction) => connection.Execute("""
            INSERT INTO LotHistory (LotId, LotRecipeVersionId, WaferCount, ProcessedCount, StartedAt, EndedAt, Result)
            VALUES (@LotId,
                    (SELECT lv.Id FROM LotRecipeVersion lv JOIN LotRecipe l ON l.Id = lv.LotRecipeId
                     WHERE l.Name = @RecipeName AND lv.Version = @RecipeVersion),
                    @WaferCount, @ProcessedCount, @StartedAt, @EndedAt, @Result);
            """,
            new
            {
                record.LotId,
                record.RecipeName,
                record.RecipeVersion,
                record.WaferCount,
                record.ProcessedCount,
                StartedAt = SqliteDatabase.ToMs(record.StartedAt),
                EndedAt = SqliteDatabase.ToMs(record.EndedAt),
                Result = record.Result.ToString()
            },
            transaction));

        private void Enqueue(Action<SqliteConnection, SqliteTransaction> write) => queue.Writer.TryWrite(write);

        private async Task RunAsync()
        {
            List<Action<SqliteConnection, SqliteTransaction>> batch = new();

            while (await queue.Reader.WaitToReadAsync())
            {
                batch.Clear();
                while (queue.Reader.TryRead(out Action<SqliteConnection, SqliteTransaction>? write))
                    batch.Add(write);

                try
                {
                    using SqliteConnection connection = database.Open();
                    using SqliteTransaction transaction = connection.BeginTransaction();
                    foreach (Action<SqliteConnection, SqliteTransaction> write in batch)
                        write(connection, transaction);
                    transaction.Commit();
                }
                catch (Exception exception)
                {
                    LastError = exception;
                }
            }
        }
        #endregion
    }
}
