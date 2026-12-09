using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using FabStack.Core;

namespace FabStack.Cluster.App.ViewModels
{
    // 알람 이력 한 줄
    public sealed record AlarmHistoryRow(AlarmSeverity Severity, string Raised, string Cleared, string Source, string Code, string Message);

    // 랏 이력 한 줄
    public sealed record LotHistoryRow(string LotId, string Recipe, string Started, string Ended, string Wafers, LotResult Result, string ResultText);

    // 웨이퍼 처리 이력 한 줄
    public sealed record WaferHistoryRow(string LotId, string Wafer, string Chamber, string Recipe, string Condition,
                                         string Started, string Ended, WaferResult Result, string ResultText);

    // 조회 기간 선택지
    public sealed record PeriodOption(string Label, TimeSpan Span)
    {
        public override string ToString() => Label;
    }

    // 알람·이력 화면. DB에서 읽는다(지금 떠 있는 알람은 메인 창 아래 목록이 메모리에서 보여 준다).
    //
    // 실시간 갱신: 이 탭이 열려 있는 동안 1초마다 다시 읽는다(RefreshIfDue). 탭이 닫혀 있으면 읽지 않는다.
    // DB 읽기는 다른 스레드(Task.Run)에서 하고, 결과를 목록에 넣는 것만 화면 스레드에서 한다.
    // 그래서 이력이 많아도 화면이 멈추지 않는다. 목록은 달라진 줄만 고친다(고른 줄과 스크롤 위치가 유지된다)
    public sealed class HistoryViewModel : ObservableObject
    {
        #region Fields
        public const string AllSeverities = "전체";
        public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(1);

        private readonly IHistoryQueries queries;
        private readonly Func<DateTimeOffset> now;
        private IReadOnlyList<Alarm> loadedAlarms = Array.Empty<Alarm>();
        private PeriodOption selectedPeriod;
        private string selectedSeverity = AllSeverities;
        private DateTimeOffset lastLoadAt = DateTimeOffset.MinValue;
        private bool isLoading;
        private string statusText = "";
        #endregion

        #region Properties
        public IReadOnlyList<PeriodOption> Periods { get; } = new[]
        {
            new PeriodOption("최근 1시간", TimeSpan.FromHours(1)),
            new PeriodOption("최근 24시간", TimeSpan.FromHours(24)),
            new PeriodOption("최근 7일", TimeSpan.FromDays(7)),
            new PeriodOption("최근 30일", TimeSpan.FromDays(30))
        };

        public PeriodOption SelectedPeriod
        {
            get => selectedPeriod;
            set
            {
                if (value is not null && SetProperty(ref selectedPeriod, value)) _ = LoadAsync();
            }
        }

        public IReadOnlyList<string> Severities { get; } =
            new[] { AllSeverities, nameof(AlarmSeverity.Fatal), nameof(AlarmSeverity.Alarm), nameof(AlarmSeverity.Warning) };

        // 심각도는 읽어 온 목록을 걸러 보여 주기만 한다(다시 조회하지 않는다)
        public string SelectedSeverity
        {
            get => selectedSeverity;
            set
            {
                if (SetProperty(ref selectedSeverity, value ?? AllSeverities)) ShowAlarms();
            }
        }

        public ObservableCollection<AlarmHistoryRow> Alarms { get; } = new();
        public ObservableCollection<LotHistoryRow> Lots { get; } = new();
        public ObservableCollection<WaferHistoryRow> Wafers { get; } = new();

        public bool IsLoading { get => isLoading; private set => SetProperty(ref isLoading, value); }
        public string StatusText { get => statusText; private set => SetProperty(ref statusText, value); }
        #endregion

        #region Constructor
        public HistoryViewModel(IHistoryQueries queries, Func<DateTimeOffset>? now = null)
        {
            this.queries = queries;
            this.now = now ?? (() => DateTimeOffset.Now);
            selectedPeriod = Periods[1];
        }
        #endregion

        #region Methods
        // 화면 갱신 주기(100ms)마다 불린다. 마지막으로 읽은 지 1초가 지났을 때만 다시 읽는다
        public Task RefreshIfDue()
        {
            if (IsLoading || now() - lastLoadAt < RefreshInterval) return Task.CompletedTask;

            return LoadAsync();
        }

        // await 뒤는 부른 스레드(화면 스레드)로 돌아와 이어진다. 그래서 목록을 그대로 고쳐도 된다
        public async Task LoadAsync()
        {
            if (IsLoading) return;

            IsLoading = true;
            lastLoadAt = now();
            try
            {
                DateTimeOffset to = now().AddMinutes(1);
                DateTimeOffset from = to - SelectedPeriod.Span;

                (IReadOnlyList<Alarm> alarms, IReadOnlyList<LotRecord> lots, IReadOnlyList<WaferHistoryEntry> wafers) =
                    await Task.Run(() => (queries.GetAlarms(from, to), queries.GetLots(from, to), queries.GetWafers(from, to)));

                loadedAlarms = alarms;
                ShowAlarms();
                Sync(Lots, lots.Select(ToRow).ToList());
                Sync(Wafers, wafers.Select(ToRow).ToList());

                StatusText = $"실시간 갱신 · {now().ToLocalTime():HH:mm:ss} · 알람 {alarms.Count}건, 랏 {lots.Count}건, 웨이퍼 {wafers.Count}건";
            }
            catch (Exception exception)
            {
                StatusText = $"조회 실패: {exception.Message}";
            }
            finally
            {
                IsLoading = false;
            }
        }

        // 목록을 새 내용에 맞춘다. 같은 줄은 건드리지 않는다. 보통은 맨 위에 새 줄이 하나 끼어들거나 한 줄의 값이 바뀐다
        private static void Sync<T>(ObservableCollection<T> target, IReadOnlyList<T> items)
        {
            for (int i = 0; i < items.Count; i++)
            {
                if (i >= target.Count) target.Add(items[i]);
                else if (!Equals(target[i], items[i]))
                {
                    if (items.Count > target.Count) target.Insert(i, items[i]);
                    else target[i] = items[i];
                }
            }
            while (target.Count > items.Count) target.RemoveAt(target.Count - 1);
        }

        private void ShowAlarms()
        {
            Sync(Alarms, loadedAlarms.Where(alarm => SelectedSeverity == AllSeverities || alarm.Severity.ToString() == SelectedSeverity)
                                     .Select(alarm => new AlarmHistoryRow(alarm.Severity, Stamp(alarm.RaisedAt),
                                                                          alarm.ClearedAt is DateTimeOffset cleared ? Stamp(cleared) : "활성",
                                                                          alarm.Source, alarm.Code, alarm.Message))
                                     .ToList());
        }

        private static LotHistoryRow ToRow(LotRecord lot) =>
            new LotHistoryRow(lot.LotId, lot.RecipeName.Length == 0 ? "-" : $"{lot.RecipeName} v{lot.RecipeVersion}",
                              Stamp(lot.StartedAt), Stamp(lot.EndedAt), $"{lot.ProcessedCount} / {lot.WaferCount}",
                              lot.Result, lot.Result == LotResult.Completed ? "완료" : "중단");

        private static WaferHistoryRow ToRow(WaferHistoryEntry wafer) =>
            new WaferHistoryRow(wafer.LotId, $"W{wafer.WaferId}", wafer.Chamber,
                                wafer.Recipe is null ? "-" : $"{wafer.Recipe.Name} v{wafer.Recipe.Version}",
                                wafer.Recipe is null ? "" : $"{wafer.Recipe.Temperature:0.#} ℃ · 가스 {RecipeViewModel.GasText(wafer.Recipe)} · {wafer.Recipe.HoldTime.TotalSeconds:0.#}초",
                                Stamp(wafer.StartedAt), Stamp(wafer.EndedAt),
                                wafer.Result, wafer.Result == WaferResult.Processed ? "완료" : "중단");

        private static string Stamp(DateTimeOffset time) => time.ToLocalTime().ToString("MM-dd HH:mm:ss");
        #endregion
    }
}
