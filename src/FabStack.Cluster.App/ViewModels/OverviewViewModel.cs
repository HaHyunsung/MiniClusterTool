using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using FabStack.Core;

namespace FabStack.Cluster.App.ViewModels
{
    // 밸브 하나 (게이트, 펌핑, 벤트, 가스). 모식도에서 기호의 색으로 그린다
    public sealed class GateViewModel : ObservableObject
    {
        #region Fields
        private string name = "";
        private ValveState state;
        private bool isFaulted;
        #endregion

        #region Properties
        public string Name { get => name; private set => SetProperty(ref name, value); }
        public ValveState State { get => state; private set => SetProperty(ref state, value); }
        public bool IsFaulted { get => isFaulted; private set => SetProperty(ref isFaulted, value); }
        #endregion

        #region Methods
        public void Apply(GateSnapshot snapshot)
        {
            Name = snapshot.Name;
            State = snapshot.State;
            IsFaulted = snapshot.Faulted;
        }
        #endregion
    }

    // 모듈 하나(LL, TM, PM)의 표시 내용. 종류마다 쓰는 항목만 채운다
    public sealed class ChamberViewModel : ObservableObject
    {
        #region Fields
        private string name = "";
        private OperationState state;
        private string step = "";
        private bool hasFault;
        private string faultText = "";
        private string pressureText = "";
        private VacuumLevel vacuum;
        private PumpState pump;
        private bool hasWafer;
        private string waferText = "";
        private WaferState waferState;
        private string vacuumText = "";
        private string temperatureText = "";
        private string heaterText = "";
        private HeaterState heater;
        private bool isProcessing;
        private int processCount;
        private string liftText = "";
        private string liftPlaceText = "";
        #endregion

        #region Properties
        public string Name { get => name; private set => SetProperty(ref name, value); }
        public OperationState State { get => state; private set => SetProperty(ref state, value); }
        public string Step { get => step; private set => SetProperty(ref step, value); }
        public bool HasFault { get => hasFault; private set => SetProperty(ref hasFault, value); }
        public string FaultText { get => faultText; private set => SetProperty(ref faultText, value); }

        // 챔버: 압력과 진공 단계, 배기·벤트 계통
        public string PressureText { get => pressureText; private set => SetProperty(ref pressureText, value); }
        public VacuumLevel Vacuum { get => vacuum; private set => SetProperty(ref vacuum, value); }
        public PumpState Pump
        {
            get => pump;
            private set { if (SetProperty(ref pump, value)) OnPropertyChanged(nameof(IsPumpRunning)); }
        }
        public bool IsPumpRunning => pump == PumpState.Running;     // 화면에서 펌프 날개를 돌릴지
        public GateViewModel PumpValve { get; } = new();
        public GateViewModel VentValve { get; } = new();

        // 안에 놓인 웨이퍼 (PM). 로봇이 들고 있는 웨이퍼는 RobotViewModel이 갖는다
        public bool HasWafer { get => hasWafer; private set => SetProperty(ref hasWafer, value); }
        public string WaferText { get => waferText; private set => SetProperty(ref waferText, value); }
        public WaferState WaferState { get => waferState; private set => SetProperty(ref waferState, value); }

        // LL: 대기측·진공측, PM: 진공측만
        public GateViewModel AtmGate { get; } = new();
        public GateViewModel VacGate { get; } = new();

        // LL: 카세트 리프트(Z축)
        public string LiftText { get => liftText; private set => SetProperty(ref liftText, value); }                   // 현재 위치 "40.0 mm"
        public string LiftPlaceText { get => liftPlaceText; private set => SetProperty(ref liftPlaceText, value); }    // "슬롯 3", "로드 위치", "이동 중" 등

        // PM
        public ObservableCollection<GateViewModel> GasValves { get; } = new();
        public string VacuumText { get => vacuumText; private set => SetProperty(ref vacuumText, value); }           // "대기", "저진공", "고진공"
        public string TemperatureText { get => temperatureText; private set => SetProperty(ref temperatureText, value); }  // 현재 온도 "180 ℃"
        public string HeaterText { get => heaterText; private set => SetProperty(ref heaterText, value); }           // "설정 200 ℃" 또는 "Off"
        public HeaterState Heater { get => heater; private set => SetProperty(ref heater, value); }
        public bool IsProcessing { get => isProcessing; private set => SetProperty(ref isProcessing, value); }
        public int ProcessCount { get => processCount; private set => SetProperty(ref processCount, value); }
        #endregion

        #region Methods
        public void Apply(LoadLockSnapshot snapshot)
        {
            Apply(snapshot.Module, showWafer: false);       // LL에는 낱장이 아니라 카세트가 들어간다(OverviewViewModel.Slots)
            AtmGate.Apply(snapshot.AtmGate);
            VacGate.Apply(snapshot.VacGate);

            LiftSnapshot z = snapshot.Lift;
            LiftText = double.IsNaN(z.Position) ? "- mm" : $"{z.Position:F1} mm";
            LiftPlaceText = z.Faulted ? "Fault"
                : z.State switch
                {
                    AxisState.Homing => "원점 복귀 중",
                    AxisState.Moving => "이동 중",
                    AxisState.Ready => z.Slot is int slot ? $"슬롯 {slot}" : z.AtLoadPosition ? "로드 위치" : "정지",
                    _ => double.IsNaN(z.Position) ? "-" : "원점 복귀 전"
                };
        }

        public void Apply(TransferSnapshot snapshot) => Apply(snapshot.Module, showWafer: false);

        public void Apply(ProcessChamberSnapshot snapshot)
        {
            Apply(snapshot.Module, showWafer: true);
            VacGate.Apply(snapshot.Gate);

            while (GasValves.Count < snapshot.GasValves.Count) GasValves.Add(new GateViewModel());
            for (int i = 0; i < snapshot.GasValves.Count; i++)
                GasValves[i].Apply(snapshot.GasValves[i]);

            TemperatureText = double.IsNaN(snapshot.Temperature) ? "- ℃" : $"{snapshot.Temperature:F0} ℃";
            HeaterText = snapshot.Heater switch
            {
                HeaterState.Off => "Off",
                HeaterState.Ramping or HeaterState.AtTarget => $"설정 {snapshot.TargetTemperature:F0} ℃",
                _ => "-"
            };
            Heater = snapshot.Heater;
            IsProcessing = snapshot.Processing;
            ProcessCount = snapshot.ProcessCount;
        }

        private void Apply(ModuleSnapshot module, bool showWafer)
        {
            Name = module.Name;
            State = module.State;
            Step = module.Step ?? "";
            HasFault = module.Fault is not null;
            FaultText = module.Fault ?? "";
            PressureText = FormatPressure(module.Pressure);
            Vacuum = module.Vacuum;
            VacuumText = module.Vacuum switch
            {
                VacuumLevel.HighVacuum => "고진공",
                VacuumLevel.LowVacuum => "저진공",
                VacuumLevel.Atmosphere => "대기",
                _ => "-"
            };
            Pump = module.Pump;
            PumpValve.Apply(module.PumpValve);
            VentValve.Apply(module.VentValve);

            HasWafer = showWafer && module.WaferId is not null;
            WaferText = showWafer && module.WaferId is int id ? $"W{id}" : "";
            WaferState = module.WaferState ?? WaferState.Unprocessed;
        }

        // 대기압(수백 Torr)부터 진공(0.0x Torr)까지 자릿수가 크게 달라 구간마다 소수 자리를 바꾼다.
        // 장비와 연결되기 전에는 값이 없다(NaN)
        public static string FormatPressure(double torr) =>
            double.IsNaN(torr) ? "- Torr" : torr >= 100 ? $"{torr:F0} Torr" : torr >= 1 ? $"{torr:F1} Torr" : $"{torr:F3} Torr";
        #endregion
    }

    // 반송 로봇. 장비는 팔의 각도나 길이를 보고하지 않는다. 상태·목적지·웨이퍼 유무만 알려 주므로
    // "어느 자리를 향하는가"와 "팔을 뻗었는가"를 여기서 정하고, 그 사이를 부드럽게 움직이는 것은 화면이 한다
    public sealed class RobotViewModel : ObservableObject
    {
        #region Fields
        private RobotState state;
        private bool isFaulted;
        private string facing = "";
        private bool isExtended;
        private bool hasWafer;
        private string waferText = "";
        private WaferState waferState;
        private string statusText = "";
        #endregion

        #region Properties
        public RobotState State { get => state; private set => SetProperty(ref state, value); }
        public bool IsFaulted { get => isFaulted; private set => SetProperty(ref isFaulted, value); }
        public string Facing { get => facing; private set => SetProperty(ref facing, value); }             // 팔이 향한 자리 이름 (LL, PM1 등)
        public bool IsExtended { get => isExtended; private set => SetProperty(ref isExtended, value); }   // 그 자리 안으로 팔을 뻗었는가
        public bool HasWafer { get => hasWafer; private set => SetProperty(ref hasWafer, value); }
        public string WaferText { get => waferText; private set => SetProperty(ref waferText, value); }
        public WaferState WaferState { get => waferState; private set => SetProperty(ref waferState, value); }
        public string StatusText { get => statusText; private set => SetProperty(ref statusText, value); } // "Moving → PM1"
        #endregion

        #region Methods
        // home: 홈 위치에서 향하는 자리 (LL)
        public void Apply(TransferSnapshot snapshot, string home)
        {
            State = snapshot.Robot;
            IsFaulted = snapshot.RobotFaulted;

            // 방향: 목적지가 있으면 그쪽, 홈 동작이면 홈 방향, 그 밖에는 마지막 방향을 유지한다
            if (snapshot.RobotTarget is string target) Facing = target;
            else if (snapshot.Robot == RobotState.Homing || Facing.Length == 0) Facing = home;

            // Pick/Place 한 동작 = 뻗기 → 집거나 놓기 → 접기. 동작 중에는 뻗고, 끝나면(Ready) 접는다
            IsExtended = snapshot.Robot == RobotState.Moving && snapshot.RobotTarget is not null;

            HasWafer = snapshot.RobotHasWafer;                      // 수동으로 집은 웨이퍼는 번호를 모른다
            WaferText = snapshot.Module.WaferId is int id ? $"W{id}" : (snapshot.RobotHasWafer ? "W?" : "");
            WaferState = snapshot.Module.WaferState ?? WaferState.Unprocessed;
            StatusText = snapshot.RobotTarget is null ? snapshot.Robot.ToString() : $"{snapshot.Robot} → {snapshot.RobotTarget}";
        }
        #endregion
    }

    // 카세트 슬롯 한 칸
    public sealed class SlotViewModel : ObservableObject
    {
        #region Fields
        private bool hasWafer;
        private bool isPresent;
        private WaferState state;
        private string detail = "";
        private bool isAtRobotLevel;
        #endregion

        #region Properties
        public int Number { get; }
        public bool IsAtRobotLevel { get => isAtRobotLevel; set => SetProperty(ref isAtRobotLevel, value); }   // Z축이 이 슬롯을 로봇 높이에 맞춰 놓았다
        public bool HasWafer { get => hasWafer; private set => SetProperty(ref hasWafer, value); }         // false면 빈 슬롯
        public bool IsPresent { get => isPresent; private set => SetProperty(ref isPresent, value); }      // false면 장비 안에 나가 있다
        public WaferState State { get => state; private set => SetProperty(ref state, value); }
        public string Detail { get => detail; private set => SetProperty(ref detail, value); }             // 마우스를 올리면 보이는 설명
        #endregion

        #region Constructor
        public SlotViewModel(int number)
        {
            Number = number;
        }
        #endregion

        #region Methods
        public void Apply(SlotSnapshot snapshot)
        {
            HasWafer = snapshot.HasWafer;
            IsPresent = snapshot.HasWafer && snapshot.Present;
            State = snapshot.State;
            Detail = snapshot.HasWafer
                ? $"슬롯 {snapshot.Number} · {snapshot.Recipe} · {snapshot.Chamber} · {StateText(snapshot.State)}"
                : $"슬롯 {snapshot.Number} · 비어 있음";
        }

        public static string StateText(WaferState state) => state switch
        {
            WaferState.Unprocessed => "공정 전",
            WaferState.Processing => "공정 중",
            WaferState.Processed => "완료",
            WaferState.Aborted => "중단",
            _ => state.ToString()
        };
        #endregion
    }

    // Overview 화면: 위에서 내려다본 클러스터 모식도 + 모듈 상태 목록
    public sealed class OverviewViewModel : ObservableObject
    {
        #region Fields
        private bool hasCassette;
        private string lotId = "";
        private string lotStateText = "";
        private string cassetteSummary = "";
        private string cassetteCountText = "";
        #endregion

        #region Properties
        public ChamberViewModel LoadLock { get; } = new();
        public ChamberViewModel Transfer { get; } = new();
        public RobotViewModel Robot { get; } = new();
        public ObservableCollection<ChamberViewModel> Chambers { get; } = new();        // PM들
        public ObservableCollection<ChamberViewModel> Modules { get; } = new();         // 상태 목록용: LL, TM, PM들
        public ProgressViewModel Progress { get; } = new();                             // 진행 현황: Lot 한 줄 + PM마다 한 줄

        // LL 안의 카세트
        public ObservableCollection<SlotViewModel> Slots { get; } = new();              // 위 칸이 높은 번호
        public bool HasCassette { get => hasCassette; private set => SetProperty(ref hasCassette, value); }
        public string LotId { get => lotId; private set => SetProperty(ref lotId, value); }                           // 카세트가 없으면 "카세트 없음"
        public string LotStateText { get => lotStateText; private set => SetProperty(ref lotStateText, value); }      // "시작 대기", "진행 중" 등
        public string CassetteSummary { get => cassetteSummary; private set => SetProperty(ref cassetteSummary, value); }
        public string CassetteCountText { get => cassetteCountText; private set => SetProperty(ref cassetteCountText, value); }   // 모식도의 카세트 위 글자 "7매"
        #endregion

        #region Methods
        public void Apply(ClusterSnapshot snapshot)
        {
            LoadLock.Apply(snapshot.LoadLock);
            Transfer.Apply(snapshot.Transfer);
            Robot.Apply(snapshot.Transfer, home: snapshot.LoadLock.Module.Name);

            // 개수는 조립할 때 정해지고 바뀌지 않는다. 처음 한 번만 채운다
            while (Chambers.Count < snapshot.Chambers.Count) Chambers.Add(new ChamberViewModel());
            for (int i = 0; i < snapshot.Chambers.Count; i++)
                Chambers[i].Apply(snapshot.Chambers[i]);

            if (Modules.Count == 0)
            {
                Modules.Add(LoadLock);
                Modules.Add(Transfer);
                foreach (ChamberViewModel chamber in Chambers) Modules.Add(chamber);
            }

            Progress.Apply(snapshot);

            LotSnapshot lot = snapshot.Lot;
            IReadOnlyList<SlotSnapshot> slots = lot.Slots;
            if (Slots.Count != slots.Count)
            {
                Slots.Clear();
                for (int i = slots.Count - 1; i >= 0; i--)
                    Slots.Add(new SlotViewModel(slots[i].Number));
            }
            foreach (SlotViewModel slot in Slots)
            {
                slot.Apply(slots[slot.Number - 1]);
                slot.IsAtRobotLevel = snapshot.LoadLock.Lift.Slot == slot.Number;
            }

            int wafers = slots.Count(slot => slot.HasWafer);
            int inCassette = slots.Count(slot => slot.HasWafer && slot.Present);
            int done = slots.Count(slot => slot.HasWafer && slot.Present && slot.State == WaferState.Processed);

            HasCassette = lot.State != LotState.None;
            LotId = HasCassette ? lot.LotId : "카세트 없음";
            LotStateText = lot.State switch
            {
                LotState.Loaded => "시작 대기",
                LotState.Running => lot.Recovering ? "회수 중" : "진행 중",
                LotState.Completed => "배출 대기",
                _ => "투입 대기"
            };
            CassetteSummary = lot.State switch
            {
                LotState.None => "-",
                LotState.Loaded => "레시피 선택 후 시작",
                _ => $"완료 {done} / {wafers} · 적재 {inCassette}매"
            };
            CassetteCountText = lot.State is LotState.Running or LotState.Completed ? $"{inCassette}매" : "";
        }
        #endregion
    }
}
