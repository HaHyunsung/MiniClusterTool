using System;
using System.Collections.Generic;
using FabStack.Core;

namespace FabStack.Cluster
{
    public enum LoadLockRequest
    {
        None = 0,
        PumpDown = 1,       // 진공까지 펌핑
        Vent = 2,           // 대기압까지 벤트
        OpenAtmGate = 3,    // 진공측 닫기 → 벤트 → 대기측 게이트 열기
        OpenVacGate = 4,    // 대기측 닫기 → 펌핑 → 진공측 게이트 열기
        CloseGates = 5,     // 게이트 2개 닫기
        IndexSlot = 6       // Z축으로 카세트를 움직여 지정 슬롯을 로봇 높이에 맞춘다
    }

    // 로드락 모듈. 게이트 2개 + 진공 챔버 + 카세트 엘리베이터(Z축). 카세트를 통째로 넣는다(랏 단위):
    // 랏을 시작할 때 한 번 펌핑하고, 랏이 끝날 때 한 번 벤트한다. 그 사이에는 계속 진공이다.
    // 로봇은 상하 축이 없어서, 웨이퍼를 넣고 뺄 슬롯은 LL이 Z축으로 로봇 높이에 맞춘다(IndexSlot).
    // 카세트는 Z축이 로드 위치에 있을 때만 대기측 문으로 드나든다.
    // Running은 외부 요청을 기다렸다가 한 번에 하나씩 처리한다. 요청은 장비 계층(ClusterTool)이 낸다.
    public sealed class LoadLock : ModuleBase
    {
        #region Fields
        private readonly IValve atmGate;
        private readonly IValve vacGate;
        private readonly VacuumChamber chamber;
        private readonly IServoAxis elevator;
        private readonly ElevatorSetpoints positions;
        private readonly int slotCount;
        private LoadLockRequest request;
        private int indexSlot = 1;
        #endregion

        #region Properties
        public IValve AtmGate => atmGate;
        public IValve VacGate => vacGate;
        public VacuumChamber Chamber => chamber;
        public IServoAxis Elevator => elevator;
        public ElevatorSetpoints Positions => positions;
        public int SlotCount => slotCount;
        public LoadLockRequest Request => request;             // 처리 중인 요청
        public bool Busy => request != LoadLockRequest.None;
        public bool PumpDownRequested => request == LoadLockRequest.PumpDown;
        public bool VentRequested => request == LoadLockRequest.Vent;
        public Cassette? Cassette { get; set; }                // 안에 놓인 카세트. 장비 계층이 랏 투입·배출 때 넣고 뺀다

        // 지금 로봇 높이에 맞춰져 있는 슬롯 번호. Z축이 움직이는 중이거나 슬롯 위치가 아니면 null
        public int? SlotAtTransferLevel =>
            elevator.State == AxisState.Ready ? positions.SlotAt(elevator.Position, slotCount) : null;

        public bool AtLoadPosition => IsAt(positions.LoadPosition);
        #endregion

        #region Constructor
        public LoadLock(string name, IValve atmGate, IValve vacGate, VacuumChamber chamber,
                        IServoAxis elevator, ElevatorSetpoints positions, int slotCount,
                        ModeSelector mode, TransitionTimeouts timeouts, IClock clock, IScanCycle scanCycle)
            : base(name, mode, timeouts, clock, scanCycle)
        {
            this.atmGate = atmGate;
            this.vacGate = vacGate;
            this.chamber = chamber;
            this.elevator = elevator;
            this.positions = positions;
            this.slotCount = slotCount;

            AddComponent(atmGate);
            AddComponent(vacGate);
            foreach (IFaultSource component in chamber.Components)
                AddComponent(component);
            AddComponent(elevator);

            // 게이트 인터락 (챔버 내부 인터락은 챔버 생성자가 등록)
            atmGate.OpenPermissive.AddCondition(() => chamber.IsAtAtmosphere, "대기압 아님");
            atmGate.OpenPermissive.AddCondition(() => chamber.IsIsolated, "챔버 미격리");
            atmGate.OpenPermissive.AddCondition(() => vacGate.State == ValveState.Closed, $"{vacGate.Name} 열림");
            vacGate.OpenPermissive.AddCondition(() => chamber.IsAtVacuum, "진공 아님");
            vacGate.OpenPermissive.AddCondition(() => chamber.VentValve.State == ValveState.Closed, $"{chamber.VentValve.Name} 열림");
            vacGate.OpenPermissive.AddCondition(() => atmGate.State == ValveState.Closed, $"{atmGate.Name} 열림");
            chamber.VentValve.OpenPermissive.AddCondition(() => GatesClosed, "게이트 열림");
            chamber.PumpValve.OpenPermissive.AddCondition(() => GatesClosed, "게이트 열림");

            // Z축 인터락: 문이 열려 있으면(운전자가 카세트를 만지는 중) 움직이지 않고, 로드 위치가 아니면 문을 열지 않는다.
            // 로봇이 들어와 있을 때 움직이지 않는 조건은 TM을 아는 조립 코드가 건다(ClusterInterlocks.ConnectElevator)
            elevator.MovePermissive.AddCondition(() => atmGate.State == ValveState.Closed, $"{atmGate.Name} 열림");
            atmGate.OpenPermissive.AddCondition(() => AtLoadPosition, $"{elevator.Name} 로드 위치 아님");

            // 요청이 있을 때만 Running, 없으면 Idle
            StateMachine.RunningCondition.AddCondition(() => Busy, "요청 없음");
        }
        #endregion

        #region Methods
        private bool GatesClosed => atmGate.State == ValveState.Closed && vacGate.State == ValveState.Closed;

        // 요청은 전부 즉시 bool. 한 번에 하나만 받는다. 완료는 Busy가 false로 돌아오는 것으로 확인
        public bool RequestPumpDown() => Accept(LoadLockRequest.PumpDown);
        public bool RequestVent() => Accept(LoadLockRequest.Vent);
        public bool RequestOpenAtmGate() => Accept(LoadLockRequest.OpenAtmGate);
        public bool RequestOpenVacGate() => Accept(LoadLockRequest.OpenVacGate);
        public bool RequestCloseGates() => Accept(LoadLockRequest.CloseGates);

        // 지정 슬롯을 로봇 높이에 맞춘다. 끝나면 SlotAtTransferLevel이 그 슬롯 번호가 된다
        public bool RequestIndex(int slot)
        {
            if (slot < 1 || slot > slotCount) return false;
            if (!Accept(LoadLockRequest.IndexSlot)) return false;

            indexSlot = slot;
            return true;
        }

        private bool Accept(LoadLockRequest requested)
        {
            if (State is not (OperationState.Idle or OperationState.Running)) return false;
            if (Busy) return false;

            request = requested;
            return true;
        }

        // Z축이 정지해 있고 그 위치에 있다
        private bool IsAt(double position) => elevator.State == AxisState.Ready && positions.IsAt(elevator.Position, position);

        // 이미 그 자리면 명령하지 않고 지나간다
        private Step MoveStep(string label, double position) =>
            new Step($"{elevator.Name} {label}", Action: () => IsAt(position) || elevator.MoveTo(position), Until: () => IsAt(position));

        private bool ClearRequests()
        {
            request = LoadLockRequest.None;
            return true;
        }

        private Step CloseStep(IValve valve) =>
            new Step($"{valve.Name} 닫기", Action: valve.Close, Until: () => valve.State == ValveState.Closed);

        private Step OpenStep(IValve valve) =>
            new Step($"{valve.Name} 열기", Action: valve.Open, Until: () => valve.State == ValveState.Opened);

        // 이미 열려 있으면 아무것도 하지 않는다
        private IEnumerable<Step> OpenAtmGate()
        {
            if (atmGate.State == ValveState.Opened) yield break;

            yield return CloseStep(vacGate);
            yield return MoveStep("로드 위치로", positions.LoadPosition);
            foreach (Step step in chamber.Vent()) yield return step;
            yield return OpenStep(atmGate);
        }

        private IEnumerable<Step> OpenVacGate()
        {
            if (vacGate.State == ValveState.Opened) yield break;

            yield return CloseStep(atmGate);
            foreach (Step step in chamber.PumpDown()) yield return step;
            yield return OpenStep(vacGate);
        }

        private IEnumerable<Step> StepsFor(LoadLockRequest requested)
        {
            switch (requested)
            {
                case LoadLockRequest.PumpDown: return chamber.PumpDown();
                case LoadLockRequest.Vent: return chamber.Vent();
                case LoadLockRequest.OpenAtmGate: return OpenAtmGate();
                case LoadLockRequest.OpenVacGate: return OpenVacGate();
                case LoadLockRequest.CloseGates: return new[] { CloseStep(atmGate), CloseStep(vacGate) };
                case LoadLockRequest.IndexSlot: return new[] { MoveStep($"슬롯 {indexSlot} 위치로", positions.SlotPosition(indexSlot)) };
                default: return Array.Empty<Step>();
            }
        }

        protected override IEnumerable<Step> Aborting()
        {
            yield return new Step("요청 해제", Action: ClearRequests);
            // 고장 난 축에는 명령하지 않는다(거부되어 Fault가 하나 더 생긴다)
            yield return new Step($"{elevator.Name} 정지", Action: () => elevator.Fault is not null || elevator.Stop(), Until: () => elevator.StandStill);
            foreach (Step step in chamber.Isolate()) yield return step;
        }

        // 게이트 닫기 → 격리 → 펌프 기동 → Z축 원점 복귀(끝나면 로드 위치)
        protected override IEnumerable<Step> Homing()
        {
            yield return CloseStep(atmGate);
            yield return CloseStep(vacGate);
            foreach (Step step in chamber.Isolate()) yield return step;
            foreach (Step step in chamber.StartPump()) yield return step;
            yield return new Step($"{elevator.Name} 원점 복귀", Action: elevator.Home, Until: () => elevator.State == AxisState.Ready);
        }

        protected override IEnumerable<Step> Running()
        {
            while (!StopRequested)
            {
                yield return new Step("요청 대기", Until: () => Busy || StopRequested);
                if (!Busy) yield break;

                // 받은 요청은 Stop이 와도 끝까지 처리한다
                foreach (Step step in StepsFor(request)) yield return step;
                request = LoadLockRequest.None;
            }
        }
        #endregion
    }
}
