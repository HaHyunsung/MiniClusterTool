using System;
using System.Collections.Generic;
using FabStack.Core;

namespace FabStack.Cluster
{
    public enum ProcessChamberRequest
    {
        None = 0,
        Process = 1,        // 레시피대로 공정
        OpenGate = 2,       // 슬롯 게이트 열기 (웨이퍼 반입·반출용)
        CloseGate = 3       // 슬롯 게이트 닫기
    }

    // 공정 요청 하나가 지금 어느 단계인가 (화면 표시용)
    public enum ProcessPhase
    {
        Preparing = 0,      // 게이트 닫기
        Ramping = 1,        // 승온
        GasSwitching = 2,   // 스텝의 가스 밸브 맞추기
        Holding = 3,        // 스텝 유지 (StepElapsed가 흐른다)
        Finishing = 4,      // 가스 닫기
        Done = 5            // 정상 완료. 다음 공정이 시작되거나 Abort될 때까지 남는다
    }

    // 공정 진행 상황. StepNumber는 진행 중인 스텝(1부터)이고 승온까지는 0, 스텝이 끝난 뒤에는 마지막 스텝 번호다.
    // StepElapsed는 그 스텝의 유지 시간이 흐른 만큼(유지 전이면 0), Elapsed는 공정 요청을 처리하기 시작한 때부터(Done이면 걸린 시간)
    public sealed record ProcessProgress(ProcessRecipe Recipe, int? WaferId, ProcessPhase Phase, int StepNumber,
                                         TimeSpan StepElapsed, TimeSpan Elapsed);

    // 공정 모듈. 슬롯 게이트 1개 + 진공 챔버 + 히터 + 가스 밸브 N개.
    // Running은 먼저 진공까지 펌핑한 뒤, 외부 요청을 기다렸다가 한 번에 하나씩 처리한다. 요청은 장비 계층(ClusterTool)이 낸다.
    public sealed class ProcessChamber : ModuleBase
    {
        #region Fields
        private readonly IValve gate;
        private readonly VacuumChamber chamber;
        private readonly IHeater heater;
        private readonly IReadOnlyList<IValve> gasValves;
        private readonly OnDelayTimer holdTimer;
        private readonly OnDelayTimer processTimer;         // 공정 요청 처리 시작부터의 시간 (진행 표시용)
        private ProcessChamberRequest request;
        private ProcessRecipe? recipe;
        private bool pumping;
        private ProcessRecipe? progressRecipe;              // 진행 표시: 처리 중이거나 방금 끝낸 레시피. 없으면 null
        private int? progressWaferId;
        private ProcessPhase phase;
        private int stepNumber;
        private TimeSpan finishedElapsed;                   // 끝난 공정이 걸린 시간
        #endregion

        #region Properties
        public IValve Gate => gate;
        public VacuumChamber Chamber => chamber;
        public IHeater Heater => heater;
        public IReadOnlyList<IValve> GasValves => gasValves;
        public ProcessChamberRequest Request => request;        // 처리 중인 요청
        public ProcessRecipe? Recipe => recipe;                 // 처리 중인 레시피. 없으면 null
        public bool ProcessRequested => request == ProcessChamberRequest.Process;
        public bool Busy => pumping || request != ProcessChamberRequest.None;
        public int ProcessCount { get; private set; }           // 정상 완료한 공정 횟수

        // 처리 중이거나 방금 끝낸 공정의 진행 상황. 공정한 적이 없거나 Abort된 뒤에는 null
        public ProcessProgress? Progress => progressRecipe is null ? null
            : new ProcessProgress(progressRecipe, progressWaferId, phase, stepNumber,
                                  phase == ProcessPhase.Holding ? holdTimer.ElapsedTime() : TimeSpan.Zero,
                                  phase == ProcessPhase.Done ? finishedElapsed : processTimer.ElapsedTime());
        public Wafer? Wafer { get; set; }                       // 안에 있는 웨이퍼. 장비 계층이 이송 완료 시 옮겨 적는다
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
            processTimer = new OnDelayTimer(clock);

            AddComponent(gate);
            foreach (IFaultSource component in chamber.Components)
                AddComponent(component);
            AddComponent(heater);
            foreach (IValve gas in gasValves)
                AddComponent(gas);

            // 게이트 인터락 (TM 쪽 조건은 ClusterInterlocks.ConnectGate가 추가)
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

            // 펌핑 중이거나 요청이 있을 때만 Running, 없으면 Idle
            StateMachine.RunningCondition.AddCondition(() => Busy, "요청 없음");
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

        // 요청은 전부 즉시 bool. 한 번에 하나만 받는다.
        // 공정 완료는 ProcessRequested가 false로 돌아오고 ProcessCount가 늘어난 것으로 확인
        public bool RequestProcess(ProcessRecipe requested)
        {
            if (requested.Steps.Count == 0) return false;
            foreach (ProcessStep step in requested.Steps)
                if (step.GasOpen.Count != gasValves.Count) return false;
            if (!Accept(ProcessChamberRequest.Process)) return false;

            recipe = requested;
            return true;
        }

        public bool RequestOpenGate() => Accept(ProcessChamberRequest.OpenGate);
        public bool RequestCloseGate() => Accept(ProcessChamberRequest.CloseGate);

        private bool Accept(ProcessChamberRequest requested)
        {
            if (State is not (OperationState.Idle or OperationState.Running)) return false;
            if (request != ProcessChamberRequest.None) return false;

            request = requested;
            return true;
        }

        private bool ClearAll()
        {
            request = ProcessChamberRequest.None;
            recipe = null;
            pumping = false;
            holdTimer.Stop();
            processTimer.Stop();
            progressRecipe = null;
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
            phase = ProcessPhase.Holding;
            return true;
        }

        private IEnumerable<Step> CloseGases()
        {
            foreach (IValve gas in gasValves)
                yield return new Step($"{gas.Name} 닫기", Action: gas.Close, Until: () => gas.State == ValveState.Closed);
        }

        // 게이트 닫기 → 승온 → 스텝마다(가스 밸브 맞추기 → 유지) → 가스 닫기. 히터는 다음 웨이퍼를 위해 켠 채로 둔다
        // 진행 표시(phase, stepNumber)는 스텝을 내놓기 직전에 고친다: 앞 스텝이 끝난 바로 그 스캔에 다음 단계로 넘어간다
        private IEnumerable<Step> Process(ProcessRecipe current)
        {
            progressRecipe = current;
            progressWaferId = Wafer?.Id;
            stepNumber = 0;
            processTimer.Tick();

            phase = ProcessPhase.Preparing;
            yield return new Step($"{gate.Name} 닫기", Action: gate.Close, Until: () => gate.State == ValveState.Closed);
            phase = ProcessPhase.Ramping;
            yield return new Step($"{heater.Name} 승온", Action: () => heater.On(current.Temperature),
                                  Until: () => heater.State == HeaterState.AtTarget, Timeout: current.RampTimeout);

            for (int n = 0; n < current.Steps.Count; n++)
            {
                ProcessStep recipeStep = current.Steps[n];
                string label = $"스텝 {n + 1}/{current.Steps.Count}";
                stepNumber = n + 1;
                phase = ProcessPhase.GasSwitching;

                // 이번 스텝에 닫혀 있어야 할 밸브를 먼저 닫고, 열려 있어야 할 밸브를 연다. 이미 그 상태인 밸브는 건너뛴다
                for (int i = 0; i < gasValves.Count; i++)
                {
                    IValve gas = gasValves[i];
                    if (!recipeStep.GasOpen[i] && gas.State != ValveState.Closed)
                        yield return new Step($"{label} {gas.Name} 닫기", Action: gas.Close, Until: () => gas.State == ValveState.Closed);
                }
                for (int i = 0; i < gasValves.Count; i++)
                {
                    IValve gas = gasValves[i];
                    if (recipeStep.GasOpen[i] && gas.State != ValveState.Opened)
                        yield return new Step($"{label} {gas.Name} 열기", Action: gas.Open, Until: () => gas.State == ValveState.Opened);
                }

                yield return new Step($"{label} 유지 {recipeStep.Duration.TotalSeconds:0.#}초", Action: BeginHold,
                                      Until: () => holdTimer.ElapsedTime() >= recipeStep.Duration);
                holdTimer.Stop();
            }

            phase = ProcessPhase.Finishing;
            foreach (Step step in CloseGases()) yield return step;

            finishedElapsed = processTimer.ElapsedTime();
            processTimer.Stop();
            phase = ProcessPhase.Done;
            ProcessCount++;
            recipe = null;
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
                yield return new Step("요청 대기", Until: () => request != ProcessChamberRequest.None || StopRequested);
                if (request == ProcessChamberRequest.None) yield break;

                // 받은 요청은 Stop이 와도 끝까지 처리한다
                switch (request)
                {
                    case ProcessChamberRequest.Process:
                        foreach (Step step in Process(recipe!)) yield return step;
                        break;
                    case ProcessChamberRequest.OpenGate:
                        yield return new Step($"{gate.Name} 열기", Action: gate.Open, Until: () => gate.State == ValveState.Opened);
                        break;
                    case ProcessChamberRequest.CloseGate:
                        yield return new Step($"{gate.Name} 닫기", Action: gate.Close, Until: () => gate.State == ValveState.Closed);
                        break;
                }
                request = ProcessChamberRequest.None;
            }
        }
        #endregion
    }
}
