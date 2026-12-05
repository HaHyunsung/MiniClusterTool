using System;
using System.Collections.Generic;
using FabStack.Core;

namespace FabStack.Cluster
{
    // 공정 모듈. 슬롯 게이트 1개 + 진공 챔버 + 히터 + 가스 밸브 N개.
    // Running은 먼저 진공까지 펌핑한 뒤, 공정 요청(RequestProcess)을 기다렸다가 레시피대로 공정을 돌린다.
    // 웨이퍼 유무와 게이트 여닫기 요청(TM 핸드셰이크)은 시퀀스 엔진 단계에서 들어온다.
    public sealed class ProcessChamber : ModuleBase
    {
        #region Fields
        private readonly IValve gate;
        private readonly VacuumChamber chamber;
        private readonly IHeater heater;
        private readonly IReadOnlyList<IValve> gasValves;
        private readonly OnDelayTimer holdTimer;
        private ProcessRecipe? recipe;
        private bool pumping;
        #endregion

        #region Properties
        public IValve Gate => gate;
        public VacuumChamber Chamber => chamber;
        public IHeater Heater => heater;
        public IReadOnlyList<IValve> GasValves => gasValves;
        public ProcessRecipe? Recipe => recipe;                 // 처리 중인 레시피. 없으면 null
        public bool ProcessRequested => recipe is not null;
        public int ProcessCount { get; private set; }           // 정상 완료한 공정 횟수
        #endregion

        #region Constructor
        public ProcessChamber(string name, IValve gate, VacuumChamber chamber, IHeater heater, IReadOnlyList<IValve> gasValves,
                              ModeSelector mode, TransitionTimeouts timeouts, IClock clock, IScanCycle scanCycle)
            : base(name, mode, timeouts, clock, scanCycle)
        {
            this.gate = gate;
            this.chamber = chamber;
            this.heater = heater;
            this.gasValves = gasValves;
            holdTimer = new OnDelayTimer(clock);

            AddComponent(gate);
            foreach (IFaultSource component in chamber.Components)
                AddComponent(component);
            AddComponent(heater);
            foreach (IValve gas in gasValves)
                AddComponent(gas);

            // 게이트 인터락 (TM 쪽 조건은 조립 코드의 ClusterInterlocks.ConnectGate가 추가)
            gate.OpenPermissive.AddCondition(() => chamber.IsAtVacuum, "진공 아님");
            gate.OpenPermissive.AddCondition(() => chamber.VentValve.State == ValveState.Closed, $"{chamber.VentValve.Name} 열림");
            gate.OpenPermissive.AddCondition(() => GasClosed, "가스 밸브 열림");

            // 가스·벤트 인터락
            foreach (IValve gas in gasValves)
            {
                gas.OpenPermissive.AddCondition(() => gate.State == ValveState.Closed, $"{gate.Name} 열림");
                gas.OpenPermissive.AddCondition(() => chamber.VentValve.State == ValveState.Closed, $"{chamber.VentValve.Name} 열림");
            }
            chamber.VentValve.OpenPermissive.AddCondition(() => gate.State == ValveState.Closed, $"{gate.Name} 열림");
            chamber.VentValve.OpenPermissive.AddCondition(() => GasClosed, "가스 밸브 열림");

            // 펌핑 중이거나 공정 요청이 있을 때만 Running, 없으면 Idle
            StateMachine.RunningCondition.AddCondition(() => pumping || ProcessRequested, "요청 없음");
        }
        #endregion

        #region Methods
        private bool GasClosed
        {
            get
            {
                foreach (IValve gas in gasValves)
                    if (gas.State != ValveState.Closed) return false;
                return true;
            }
        }

        // 즉시 bool. 완료는 ProcessRequested가 false로 돌아오고 ProcessCount가 늘어난 것으로 확인
        public bool RequestProcess(ProcessRecipe request)
        {
            if (State is not (OperationState.Idle or OperationState.Running)) return false;
            if (ProcessRequested) return false;
            if (request.GasOpen.Count != gasValves.Count) return false;

            recipe = request;
            return true;
        }

        private bool ClearAll()
        {
            recipe = null;
            pumping = false;
            holdTimer.Stop();
            return true;
        }

        private bool BeginPumping()
        {
            pumping = true;
            return true;
        }

        private bool BeginHold()
        {
            holdTimer.Tick();
            return true;
        }

        private IEnumerable<Step> CloseGases()
        {
            foreach (IValve gas in gasValves)
                yield return new Step($"{gas.Name} 닫기", Action: gas.Close, Until: () => gas.State == ValveState.Closed);
        }

        protected override IEnumerable<Step> Aborting()
        {
            yield return new Step("요청 해제", Action: ClearAll);
            foreach (Step step in CloseGases()) yield return step;
            yield return new Step($"{heater.Name} 끄기", Action: heater.Off, Until: () => heater.State == HeaterState.Off);
            foreach (Step step in chamber.Isolate()) yield return step;
        }

        // 게이트·가스 닫기 → 히터 끄기 → 챔버 격리 → 펌프 기동. 펌핑은 Running(Auto)에서 한다
        protected override IEnumerable<Step> Homing()
        {
            yield return new Step($"{gate.Name} 닫기", Action: gate.Close, Until: () => gate.State == ValveState.Closed);
            foreach (Step step in CloseGases()) yield return step;
            yield return new Step($"{heater.Name} 끄기", Action: heater.Off, Until: () => heater.State == HeaterState.Off);
            foreach (Step step in chamber.Isolate()) yield return step;
            foreach (Step step in chamber.StartPump()) yield return step;
        }

        protected override IEnumerable<Step> Running()
        {
            // Auto 진입 시 진공까지 펌핑. 이미 진공이면 밸브만 확인하고 바로 지나간다
            yield return new Step($"{chamber.Name} 펌핑 시작", Action: BeginPumping);
            foreach (Step step in chamber.PumpDown()) yield return step;
            pumping = false;

            while (!StopRequested)
            {
                yield return new Step("공정 요청 대기", Until: () => ProcessRequested || StopRequested);
                if (!ProcessRequested) yield break;

                // 공정을 시작하면 Stop이 와도 끝까지 진행한다
                ProcessRecipe current = recipe!;

                yield return new Step($"{gate.Name} 닫기", Action: gate.Close, Until: () => gate.State == ValveState.Closed);
                yield return new Step($"{heater.Name} 승온", Action: () => heater.On(current.Temperature),
                                      Until: () => heater.State == HeaterState.AtTarget, Timeout: current.RampTimeout);

                for (int i = 0; i < gasValves.Count; i++)
                {
                    if (!current.GasOpen[i]) continue;
                    IValve gas = gasValves[i];
                    yield return new Step($"{gas.Name} 열기", Action: gas.Open, Until: () => gas.State == ValveState.Opened);
                }

                yield return new Step("공정 유지", Action: BeginHold, Until: () => holdTimer.ElapsedTime() >= current.HoldTime);
                holdTimer.Stop();

                foreach (Step step in CloseGases()) yield return step;

                // 히터는 다음 웨이퍼를 위해 켠 채로 둔다. 끄는 것은 Homing/Aborting
                ProcessCount++;
                recipe = null;
            }
        }
        #endregion
    }
}
