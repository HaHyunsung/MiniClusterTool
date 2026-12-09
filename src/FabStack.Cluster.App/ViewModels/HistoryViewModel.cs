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
    // 조회는 화면을 열 때와 [조회]를 누를 때만 한다. 100ms 갱신 주기에 DB를 읽지 않는다.
    // DB 읽기는 다른 스레드(Task.Run)에서 하고, 결과를 목록에 넣는 것만 화면 스레드에서 한다.
    // 그래서 이력이 많아도 화면이 멈추지 않는다
    public sealed class HistoryViewModel : ObservableObject
    {
        #region Fields
        public const string AllSeverities = "전체";

        private readonly IHistoryQueries queries;
        private readonly Func<DateTimeOffset> now;
        private IReadOnlyList<Alarm> loadedAlarms = Array.Empty<Alarm>();
        private PeriodOption selectedPeriod;
        private string selectedSeverity = AllSeverities;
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

        public bool IsLoading
        {
            get => isLoading;
            private set
            {
                if (SetProperty(ref isLoading, value)) QueryCommand.RaiseCanExecuteChanged();
            }
        }

        public string StatusText { get => statusText; private set => SetProperty(ref statusText, value); }
        public RelayCommand QueryCommand { get; }
        #endregion

        #region Constructor
        public HistoryViewModel(IHistoryQueries queries, Func<DateTimeOffset>? now = null)
        {
            this.queries = queries;
            this.now = now ?? (() => DateTimeOffset.Now);
            selectedPeriod = Periods[1];

            QueryCommand = new RelayCommand(() => _ = LoadAsync(), () => !IsLoading);
        }
        #endregion

        #region Methods
        // await 뒤는 부른 스레드(화면 스레드)로 돌아와 이어진다. 그래서 목록을 그대로 고쳐도 된다
        public async Task LoadAsync()
        {
            if (IsLoading) return;

            IsLoading = true;
            StatusText = "조회 중";
            try
            {
                DateTimeOffset to = now().AddMinutes(1);
                DateTimeOffset from = to - SelectedPeriod.Span;

                (IReadOnlyList<Alarm> alarms, IReadOnlyList<LotRecord> lots, IReadOnlyList<WaferHistoryEntry> wafers) =
                    await Task.Run(() => (queries.GetAlarms(from, to), queries.GetLots(from, to), queries.GetWafers(from, to)));

                loadedAlarms = alarms;
                ShowAlarms();

                Lots.Clear();
                foreach (LotRecord lot in lots) Lots.Add(ToRow(lot));

                Wafers.Clear();
                foreach (WaferHistoryEntry wafer in wafers) Wafers.Add(ToRow(wafer));

                StatusText = $"{now().ToLocalTime():HH:mm:ss} 조회 · 알람 {alarms.Count}건, 랏 {lots.Count}건, 웨이퍼 {wafers.Count}건";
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

        private void ShowAlarms()
        {
            Alarms.Clear();
            foreach (Alarm alarm in loadedAlarms)
                if (SelectedSeverity == AllSeverities || alarm.Severity.ToString() == SelectedSeverity)
                    Alarms.Add(new AlarmHistoryRow(alarm.Severity, Stamp(alarm.RaisedAt),
                                                   alarm.ClearedAt is DateTimeOffset cleared ? Stamp(cleared) : "활성",
                                                   alarm.Source, alarm.Code, alarm.Message));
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
