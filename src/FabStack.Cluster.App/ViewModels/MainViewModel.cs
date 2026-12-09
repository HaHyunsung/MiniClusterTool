using System;
using System.Collections.ObjectModel;
using System.Linq;
using FabStack.Core;

namespace FabStack.Cluster.App.ViewModels
{
    // 알람 목록 한 줄
    public sealed record AlarmItemViewModel(Guid Id, AlarmSeverity Severity, string Time, string Source, string Code, string Message);

    // 메인 창: 상단 상태 줄 + 운전 버튼 + 알람 목록 + 두 화면(Overview, Manual).
    //
    // 갱신 방식: 화면 쪽 타이머가 100ms마다 Refresh()를 부른다. Refresh는 스냅샷 하나를 받아 전체에 뿌리고,
    // 각 속성은 값이 바뀐 경우에만 화면에 알린다. 스캔(10ms)이나 상태 보고가 아무리 잦아도 화면은 초당 10번만 읽는다
    public sealed class MainViewModel : ObservableObject
    {
        #region Fields
        private const int MessageLimit = 100;

        private readonly IClusterSession session;
        private readonly Func<DateTimeOffset> now;
        private bool isConnected;
        private OperationMode mode;
        private OperationState toolState;
        private string toolStep = "";
        private bool hasFault;
        private string faultText = "";
        private string recipeText = "";
        private string cassetteId = "";
        private int processedCount;
        private int waferCount;
        private bool canHome;
        private bool canRun;
        private bool canStop;
        private string lastMessage = "";
        #endregion

        #region Properties
        public OverviewViewModel Overview { get; } = new();
        public ManualViewModel Manual { get; }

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
        public string RecipeText { get => recipeText; private set => SetProperty(ref recipeText, value); }
        public string CassetteId { get => cassetteId; private set => SetProperty(ref cassetteId, value); }

        public int WaferCount
        {
            get => waferCount;
            private set
            {
                if (SetProperty(ref waferCount, value)) OnPropertyChanged(nameof(ProgressText));
            }
        }

        public int ProcessedCount
        {
            get => processedCount;
            private set
            {
                if (SetProperty(ref processedCount, value)) OnPropertyChanged(nameof(ProgressText));
            }
        }

        public string ProgressText => $"{ProcessedCount} / {WaferCount}";                // 카세트로 돌아온 완료 웨이퍼 / 전체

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
        #endregion

        #region Constructor
        // now: 메시지에 찍을 시각. 테스트에서 고정하려고 받는다
        public MainViewModel(IClusterSession session, Func<DateTimeOffset>? now = null)
        {
            this.session = session;
            this.now = now ?? (() => DateTimeOffset.Now);

            Manual = new ManualViewModel(session, Report);

            ClearFaultCommand = new RelayCommand(() => Report(session.Execute(ToolCommand.ClearFault)));
            AbortCommand = new RelayCommand(() => Report(session.Execute(ToolCommand.Abort)));
            HomeCommand = new RelayCommand(() => Report(session.Execute(ToolCommand.Home)), () => canHome);
            RunCommand = new RelayCommand(() => Report(session.Execute(ToolCommand.Run)), () => canRun);
            StopCommand = new RelayCommand(() => Report(session.Execute(ToolCommand.Stop)), () => canStop);
            ToAutoCommand = new RelayCommand(() => Report(session.ChangeMode(OperationMode.Auto)), () => !IsAuto);
            ToManualCommand = new RelayCommand(() => Report(session.ChangeMode(OperationMode.Manual)), () => !IsManual);
        }
        #endregion

        #region Methods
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
            RecipeText = $"{snapshot.RecipeName} v{snapshot.RecipeVersion}";
            CassetteId = snapshot.CassetteId;
            WaferCount = snapshot.Slots.Count;
            ProcessedCount = snapshot.Slots.Count(slot => slot.Present && slot.State == WaferState.Processed);

            SetCan(ref canHome, snapshot.Tool.CanHome, HomeCommand);
            SetCan(ref canRun, snapshot.Tool.CanRun, RunCommand);
            SetCan(ref canStop, snapshot.Tool.CanStop, StopCommand);

            ApplyAlarms(snapshot);
            Overview.Apply(snapshot);
            Manual.Apply(snapshot);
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
