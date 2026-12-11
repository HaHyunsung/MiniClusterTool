using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using FabStack.Core;

namespace FabStack.Cluster.App.ViewModels
{
    // 알람 목록 한 줄
    public sealed record AlarmItemViewModel(Guid Id, AlarmSeverity Severity, string Time, string Source, string Code, string Message);

    // 메인 창: 상단 상태 줄 + 운전 버튼 + 랏 조작 + 알람 목록 + 화면 네 개(Overview, Manual, 레시피, 알람·이력).
    //
    // 갱신 방식: 화면 쪽 타이머가 100ms마다 Refresh()를 부른다. Refresh는 스냅샷 하나를 받아 전체에 뿌리고,
    // 각 속성은 값이 바뀐 경우에만 화면에 알린다. 스캔(10ms)이나 상태 보고가 아무리 잦아도 화면은 초당 10번만 읽는다
    public sealed class MainViewModel : ObservableObject
    {
        #region Fields
        private const int MessageLimit = 100;
        private const int RecipeTab = 3;        // 탭 순서: Overview, 공정 진행, Manual, 레시피, 알람·이력
        private const int HistoryTab = 4;

        private readonly IClusterSession session;
        private readonly ILotRecipeRepository lotRecipes;
        private readonly Func<DateTimeOffset> now;
        private LotSnapshot? currentLot;        // 마지막으로 읽은 랏 상태. 레시피 화면이 "진행 중인 랏이 쓰는 레시피"를 가릴 때 본다
        private bool isConnected;
        private OperationMode mode;
        private OperationState toolState;
        private string toolStep = "";
        private bool hasFault;
        private string faultText = "";
        private bool canHome;
        private bool canRun;
        private bool canStop;
        private string runBlocked = "";
        private LotState lotState;
        private string lotText = "";
        private string progressText = "";
        private string guideText = "";
        private string? selectedLotRecipe;
        private bool canLoad;
        private bool canStart;
        private bool canUnload;
        private bool canReset;
        private string loadBlocked = "";
        private string startBlocked = "";
        private string unloadBlocked = "";
        private string resetBlocked = "";
        private int selectedTab;
        private string lastMessage = "";
        #endregion

        #region Properties
        public OverviewViewModel Overview { get; } = new();
        public ManualViewModel Manual { get; }
        public ProgressViewModel Progress { get; } = new();
        public RecipeViewModel Recipe { get; }
        public HistoryViewModel History { get; }

        public bool IsConnected { get => isConnected; private set => SetProperty(ref isConnected, value); }

        public OperationMode Mode
        {
            get => mode;
            private set
            {
                if (!SetProperty(ref mode, value)) return;
                OnPropertyChanged(nameof(IsAuto));
                OnPropertyChanged(nameof(IsManual));
                ToAutoCommand.RaiseCanExecuteChanged();
                ToManualCommand.RaiseCanExecuteChanged();
            }
        }

        public bool IsAuto => Mode == OperationMode.Auto;
        public bool IsManual => Mode == OperationMode.Manual;

        public OperationState ToolState { get => toolState; private set => SetProperty(ref toolState, value); }
        public string ToolStep { get => toolStep; private set => SetProperty(ref toolStep, value); }
        public bool HasFault { get => hasFault; private set => SetProperty(ref hasFault, value); }
        public string FaultText { get => faultText; private set => SetProperty(ref faultText, value); }
        public string RunBlocked { get => runBlocked; private set => SetProperty(ref runBlocked, value); }         // Run이 막힌 이유 (버튼 설명)

        // 랏
        public LotState LotState { get => lotState; private set => SetProperty(ref lotState, value); }
        public string LotText { get => lotText; private set => SetProperty(ref lotText, value); }                 // "LOT-... · Demo-Lot v1" 또는 "없음"
        public string ProgressText { get => progressText; private set => SetProperty(ref progressText, value); }  // 카세트로 돌아온 완료 웨이퍼 / 랏 전체
        public string GuideText { get => guideText; private set => SetProperty(ref guideText, value); }           // 지금 운전자가 할 일
        public ObservableCollection<string> LotRecipeNames { get; } = new();

        public string? SelectedLotRecipe
        {
            get => selectedLotRecipe;
            set
            {
                if (SetProperty(ref selectedLotRecipe, value)) StartLotCommand.RaiseCanExecuteChanged();
            }
        }

        public string LoadBlocked { get => loadBlocked; private set => SetProperty(ref loadBlocked, value); }
        public string StartBlocked { get => startBlocked; private set => SetProperty(ref startBlocked, value); }
        public string UnloadBlocked { get => unloadBlocked; private set => SetProperty(ref unloadBlocked, value); }
        public string ResetBlocked { get => resetBlocked; private set => SetProperty(ref resetBlocked, value); }

        // 탭: 0 Overview, 1 Manual, 2 레시피, 3 알람·이력. 레시피는 열 때 한 번 읽고, 알람·이력은 열려 있는 동안 1초마다 다시 읽는다
        public int SelectedTab
        {
            get => selectedTab;
            set
            {
                if (!SetProperty(ref selectedTab, value)) return;
                if (value == RecipeTab) Recipe.Reload();
                if (value == HistoryTab) _ = History.LoadAsync();
            }
        }

        public ObservableCollection<AlarmItemViewModel> Alarms { get; } = new();       // 활성 알람 (심각한 것부터)
        public ObservableCollection<string> Messages { get; } = new();                 // 명령 결과 (최근 것부터)
        public string LastMessage { get => lastMessage; private set => SetProperty(ref lastMessage, value); }

        public RelayCommand ClearFaultCommand { get; }
        public RelayCommand AbortCommand { get; }
        public RelayCommand HomeCommand { get; }
        public RelayCommand RunCommand { get; }
        public RelayCommand StopCommand { get; }
        public RelayCommand ToAutoCommand { get; }          // 모드 전환. 받아들일지는 장비(ModeSelector)가 정한다
        public RelayCommand ToManualCommand { get; }
        public RelayCommand LoadLotCommand { get; }         // 랏 투입 → 시작 → 배출. 받아들일지는 장비가 정한다
        public RelayCommand StartLotCommand { get; }
        public RelayCommand UnloadLotCommand { get; }
        public RelayCommand ResetLotCommand { get; }        // 데이터 리셋. 누르면 한 번 더 묻는다
        #endregion

        #region Constructor
        // now: 메시지에 찍을 시각. 테스트에서 고정하려고 받는다
        // prompt: 데이터 리셋과 레시피 삭제 전에 묻는 창구. 없으면 묻지 않고 실행한다
        public MainViewModel(IClusterSession session, IRecipeRepository recipes, ILotRecipeRepository lotRecipes, IHistoryQueries queries,
                             Func<DateTimeOffset>? now = null, IUserPrompt? prompt = null)
        {
            this.session = session;
            this.lotRecipes = lotRecipes;
            this.now = now ?? (() => DateTimeOffset.Now);

            Manual = new ManualViewModel(session, Report);
            Recipe = new RecipeViewModel(recipes, lotRecipes, session.Layout, onSaved: ReloadLotRecipes,
                                         prompt: prompt, currentLot: () => currentLot);
            History = new HistoryViewModel(queries, this.now);

            ClearFaultCommand = new RelayCommand(() => Report(session.Execute(ToolCommand.ClearFault)));
            AbortCommand = new RelayCommand(() => Report(session.Execute(ToolCommand.Abort)));
            HomeCommand = new RelayCommand(() => Report(session.Execute(ToolCommand.Home)), () => canHome);
            RunCommand = new RelayCommand(() => Report(session.Execute(ToolCommand.Run)), () => canRun);
            StopCommand = new RelayCommand(() => Report(session.Execute(ToolCommand.Stop)), () => canStop);
            ToAutoCommand = new RelayCommand(() => Report(session.ChangeMode(OperationMode.Auto)), () => !IsAuto);
            ToManualCommand = new RelayCommand(() => Report(session.ChangeMode(OperationMode.Manual)), () => !IsManual);
            LoadLotCommand = new RelayCommand(() => Report(session.LoadLot()), () => canLoad);
            StartLotCommand = new RelayCommand(() => Report(session.StartLot(SelectedLotRecipe ?? "")),
                                               () => canStart && !string.IsNullOrEmpty(SelectedLotRecipe));
            UnloadLotCommand = new RelayCommand(() => Report(session.UnloadLot()), () => canUnload);
            ResetLotCommand = new RelayCommand(() =>
            {
                if (prompt is not null && !prompt.Confirm("데이터 리셋", ResetQuestion)) return;
                Report(session.ResetLotData());
            }, () => canReset);

            ReloadLotRecipes();
        }
        #endregion

        #region Methods
        private const string ResetQuestion =
            "랏과 웨이퍼 데이터를 모두 지웁니다.\n장비 안의 웨이퍼와 카세트를 손으로 전부 꺼낸 뒤에만 하세요.\n진행 중이던 랏은 중단으로 기록됩니다. 계속할까요?";

        // 화면 타이머가 UI 스레드에서 부른다
        public void Refresh()
        {
            ClusterSnapshot snapshot = session.Read();

            IsConnected = snapshot.Connected;
            Mode = snapshot.Mode;
            ToolState = snapshot.Tool.State;
            ToolStep = snapshot.Tool.Step ?? "";
            HasFault = snapshot.Tool.Fault is not null;
            FaultText = snapshot.Tool.Fault ?? "";
            RunBlocked = snapshot.Tool.RunBlocked;

            LotSnapshot lot = snapshot.Lot;
            currentLot = lot;
            int wafers = lot.Slots.Count(slot => slot.HasWafer);
            int done = lot.Slots.Count(slot => slot.HasWafer && slot.Present && slot.State == WaferState.Processed);
            LotState = lot.State;
            LotText = lot.State == LotState.None ? "없음"
                    : lot.RecipeName.Length == 0 ? lot.LotId
                    : $"{lot.LotId} · {lot.RecipeName} v{lot.RecipeVersion}";
            ProgressText = wafers == 0 ? "-" : $"{done} / {wafers}";
            LoadBlocked = lot.LoadBlocked;
            StartBlocked = lot.StartBlocked;
            UnloadBlocked = lot.UnloadBlocked;
            ResetBlocked = lot.ResetBlocked;
            GuideText = Guide(snapshot, done, wafers);

            SetCan(ref canHome, snapshot.Tool.CanHome, HomeCommand);
            SetCan(ref canRun, snapshot.Tool.CanRun, RunCommand);
            SetCan(ref canStop, snapshot.Tool.CanStop, StopCommand);
            SetCan(ref canLoad, lot.CanLoad, LoadLotCommand);
            SetCan(ref canStart, lot.CanStart, StartLotCommand);
            SetCan(ref canUnload, lot.CanUnload, UnloadLotCommand);
            SetCan(ref canReset, lot.CanReset, ResetLotCommand);

            ApplyAlarms(snapshot);
            Overview.Apply(snapshot);
            Progress.Apply(snapshot);
            Manual.Apply(snapshot);

            if (SelectedTab == HistoryTab) _ = History.RefreshIfDue();
        }

        // 지금 운전자가 할 일 한 줄. 기동부터 배출까지의 순서를 화면에서 따라갈 수 있게 한다
        private static string Guide(ClusterSnapshot snapshot, int done, int wafers)
        {
            if (!snapshot.Connected) return "장비 연결을 기다리는 중";
            bool recovering = snapshot.Lot.Recovering;
            if (snapshot.Tool.Fault is not null)
                return recovering ? "원인을 조치한 뒤 Fault 해제 → Home → Run (웨이퍼를 자동 회수하고 랏을 끝냅니다)" : "원인을 조치한 뒤 Fault 해제 → Home";
            if (snapshot.Mode != OperationMode.Auto) return $"{snapshot.Mode} 모드 (자동 운전은 Auto로 전환 후)";

            LotSnapshot lot = snapshot.Lot;
            switch (snapshot.Tool.State)
            {
                case OperationState.None: return "장비 상태 확인 중";
                case OperationState.Aborted:
                    return recovering ? "Home → Run을 누르면 웨이퍼를 회수하고 랏을 끝냅니다" : "Home을 누르세요";
                case OperationState.Homing: return "홈 동작 중";
                case OperationState.Homed:
                case OperationState.Stopped:
                    return !snapshot.Tool.CanRun ? $"Run 불가: {snapshot.Tool.RunBlocked}"
                        : recovering ? "Run을 누르면 웨이퍼를 회수하고 랏을 끝냅니다"
                        : "Run을 누르면 자동 운전을 시작합니다";
                case OperationState.Stopping: return "사이클 스톱 중 (나와 있는 웨이퍼 회수)";
                case OperationState.Running: return recovering ? "웨이퍼 회수 중 (끝나면 배출 대기)" : $"랏 진행 중 {done} / {wafers}";
                case OperationState.Idle:
                    return lot.State switch
                    {
                        LotState.None => lot.CanLoad ? "카세트를 넣고 [투입]" : "LL 문을 여는 중",
                        LotState.Loaded => "Lot 레시피를 고르고 [시작]",
                        LotState.Completed => lot.CanUnload ? "랏 완료. 카세트를 꺼내고 [배출]" : "LL 벤트 중",
                        _ => "랏 준비 중"
                    };
                default: return "";
            }
        }

        // Lot 레시피 이름 목록을 DB에서 다시 읽는다. 고른 것이 사라졌으면 첫 번째로 바꾼다
        private void ReloadLotRecipes()
        {
            IReadOnlyList<string> names = lotRecipes.GetNames();
            RecipeViewModel.Replace(LotRecipeNames, names);

            if (SelectedLotRecipe is null || !names.Contains(SelectedLotRecipe)) SelectedLotRecipe = names.FirstOrDefault();
        }

        private static void SetCan(ref bool field, bool value, RelayCommand command)
        {
            if (field == value) return;

            field = value;
            command.RaiseCanExecuteChanged();
        }

        // 알람 구성이 바뀐 경우에만 목록을 다시 채운다
        private void ApplyAlarms(ClusterSnapshot snapshot)
        {
            if (Alarms.Select(alarm => alarm.Id).SequenceEqual(snapshot.Alarms.Select(alarm => alarm.Id))) return;

            Alarms.Clear();
            foreach (Alarm alarm in snapshot.Alarms)
                Alarms.Add(new AlarmItemViewModel(alarm.Id, alarm.Severity, alarm.RaisedAt.ToLocalTime().ToString("HH:mm:ss"),
                                                  alarm.Source, alarm.Code, alarm.Message));
        }

        private void Report(CommandResult result)
        {
            LastMessage = $"{now().ToLocalTime():HH:mm:ss}  {result.Message}";
            Messages.Insert(0, LastMessage);
            if (Messages.Count > MessageLimit) Messages.RemoveAt(Messages.Count - 1);
        }
        #endregion
    }
}
