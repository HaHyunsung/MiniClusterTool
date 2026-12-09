using System;
using System.Collections.Generic;
using System.Linq;
using FabStack.Core;

namespace FabStack.Cluster
{
    // 장비 계층. 모듈(LL, TM, PM들)에 요청을 내려 카세트의 웨이퍼를 전부 공정하고 되돌린다.
    // 모듈은 서로를 모른다. 어느 웨이퍼를 어느 PM에 넣을지, 누가 언제 게이트를 열지는 여기서만 정한다.
    //
    // 흐름 규칙
    // - 공정이 끝난 웨이퍼 반출이 먼저다.
    // - 새 웨이퍼는 빈 PM이 있을 때만 LL에 넣는다(LL이 한 자리라 교착 방지).
    // - 이송은 로봇이 하나라 한 번에 하나씩, 공정은 PM마다 병렬로 돈다.
    // - 모듈 Fault: 고장 난 모듈은 스스로 Abort한다. 장비는 새 이송을 멈추고,
    //   공정 중인 PM이 공정을 마치면 전체를 Abort한다. 공정 중인 PM이 없으면(Homing 중 등) 바로 Abort한다.
    public sealed class ClusterTool : ModuleBase
    {
        #region Fields
        private readonly LoadLock loadLock;
        private readonly TransferModule transferModule;
        private readonly IReadOnlyList<ProcessChamber> processChambers;
        private readonly List<ModuleBase> modules = new();
        private readonly RobotStation loadLockStation;
        private readonly Dictionary<ProcessChamber, RobotStation> chamberStations = new();
        private readonly Dictionary<ProcessChamber, int> processBaselines = new();   // 공정 요청 시점의 ProcessCount
        private readonly Dictionary<ProcessChamber, DateTimeOffset> processStarts = new();   // 공정 시작 시각 (처리 이력용)
        private readonly IWaferHistoryLog? history;
        private readonly IClock clock;                  // 처리 이력 시각용 (상태머신의 이력 시각과 같은 예외)
        #endregion

        #region Properties
        public LoadLock LoadLock => loadLock;
        public TransferModule TransferModule => transferModule;
        public IReadOnlyList<ProcessChamber> ProcessChambers => processChambers;
        public Cassette Cassette { get; }
        public ProcessRecipe Recipe { get; }

        private bool Halted => Fault is not null;
        private bool InFlight => loadLock.Wafer is not null || processChambers.Any(pm => pm.Wafer is not null);
        private bool AnyProcessDone => processChambers.Any(IsProcessDone);
        #endregion

        #region Constructor
        public ClusterTool(string name, LoadLock loadLock, TransferModule transferModule, IReadOnlyList<ProcessChamber> processChambers,
                           Cassette cassette, ProcessRecipe recipe,
                           ModeSelector mode, TransitionTimeouts timeouts, IClock clock, IScanCycle scanCycle,
                           IWaferHistoryLog? history = null)
            : base(name, mode, timeouts, clock, scanCycle)
        {
            this.loadLock = loadLock;
            this.transferModule = transferModule;
            this.processChambers = processChambers;
            Cassette = cassette;
            Recipe = recipe;
            this.history = history;
            this.clock = clock;

            modules.Add(loadLock);
            modules.Add(transferModule);
            modules.AddRange(processChambers);
            foreach (ModuleBase module in modules)
                AddComponent(module);

            // 모듈 간 인터락: TM과 이웃 챔버 사이 게이트마다 연결
            loadLockStation = new RobotStation(loadLock.Name);
            ClusterInterlocks.ConnectGate(transferModule, loadLockStation, loadLock.VacGate);
            foreach (ProcessChamber pm in processChambers)
            {
                RobotStation station = new RobotStation(pm.Name);
                chamberStations.Add(pm, station);
                ClusterInterlocks.ConnectGate(transferModule, station, pm.Gate);
            }

            // 처리할 웨이퍼가 남아 있으면 Running, 다 끝났으면 Idle
            StateMachine.RunningCondition.AddCondition(() => !Cassette.IsComplete, "처리할 웨이퍼 없음");

            scanCycle.Register(ToolScan);
        }
        #endregion

        #region Methods
        // 모듈 Fault가 나도 바로 전체를 Abort하지 않는다. 공정 중인 PM이 끝난 뒤 ToolScan이 Abort한다
        protected override bool AbortOnFault(Fault fault) => false;

        private void ToolScan()
        {
            if (Fault is null) return;
            if (State is not (OperationState.Homing or OperationState.Idle or OperationState.Running
                              or OperationState.Pausing or OperationState.Stopping or OperationState.SemiAuto)) return;
            if (processChambers.Any(pm => pm.ProcessRequested)) return;

            Abort();
        }

        private bool IsProcessDone(ProcessChamber pm) =>
            pm.Wafer is not null && pm.Wafer.State == WaferState.Processing && pm.ProcessCount > processBaselines[pm];

        // 대기 스텝. 장비가 Fault 상태가 되면 기다리던 것을 놓는다(그 뒤 처리는 Running이 한다)
        // then: 조건이 충족된 그 스캔에 할 일(웨이퍼 장부 옮겨 적기). Fault로 놓은 경우에는 하지 않는다
        private Step WaitFor(string name, Func<bool> condition, Action? then = null) =>
            new Step(name, Until: () => condition() || Halted,
                     Then: then is null ? null : () => { if (!Halted) then(); });

        private void MarkProcessed()
        {
            foreach (ProcessChamber pm in processChambers)
            {
                if (!IsProcessDone(pm)) continue;
                pm.Wafer!.State = WaferState.Processed;
                pm.Wafer.ProcessedBy = pm.Name;
                Record(pm, WaferResult.Processed);
            }
        }

        // 카세트 → LL → PM, 그리고 공정 시작까지
        private IEnumerable<Step> MoveToChamber(ProcessChamber pm)
        {
            RobotStation station = chamberStations[pm];

            // 대기측: 카세트에서 LL로 (웨이퍼를 넣는 동작 자체는 시뮬레이션)
            yield return new Step($"{loadLock.Name} 대기측 열기 요청", Action: loadLock.RequestOpenAtmGate);
            yield return WaitFor($"{loadLock.Name} 대기측 열림 대기", () => loadLock.AtmGate.State == ValveState.Opened && !loadLock.Busy);
            loadLock.Wafer = Cassette.TakeNextUnprocessed();

            // 진공측: LL과 PM 게이트를 열고 이송
            yield return new Step($"{loadLock.Name} 진공측 열기 요청", Action: loadLock.RequestOpenVacGate);
            yield return new Step($"{pm.Name} 게이트 열기 요청", Action: pm.RequestOpenGate);
            yield return WaitFor("게이트 열림 대기", () => loadLock.VacGate.State == ValveState.Opened && !loadLock.Busy
                                                         && pm.Gate.State == ValveState.Opened && !pm.Busy);

            yield return new Step($"{loadLock.Name} → {pm.Name} 이송 요청", Action: () => transferModule.RequestTransfer(loadLockStation, station));
            // 장부는 이송이 끝난 그 스캔에 옮겨 적는다. 다음 스캔으로 미루면 웨이퍼가 잠깐 출발지에 있는 것으로 보인다
            yield return WaitFor("이송 완료 대기", () => !transferModule.Busy, then: () =>
            {
                pm.Wafer = loadLock.Wafer;
                loadLock.Wafer = null;
            });

            // 게이트를 닫고 공정 시작. 공정이 끝나기를 여기서 기다리지 않는다
            yield return new Step($"{pm.Name} 게이트 닫기 요청", Action: pm.RequestCloseGate);
            yield return new Step($"{loadLock.Name} 게이트 닫기 요청", Action: loadLock.RequestCloseGates);
            yield return WaitFor("게이트 닫힘 대기", () => pm.Gate.State == ValveState.Closed && !pm.Busy
                                                         && loadLock.VacGate.State == ValveState.Closed && !loadLock.Busy);

            processBaselines[pm] = pm.ProcessCount;
            yield return new Step($"{pm.Name} 공정 요청", Action: () => pm.RequestProcess(Recipe));
            if (pm.Wafer is not null) pm.Wafer.State = WaferState.Processing;
            processStarts[pm] = clock.Now;
        }

        // PM → LL → 카세트
        private IEnumerable<Step> MoveToCassette(ProcessChamber pm)
        {
            RobotStation station = chamberStations[pm];

            yield return new Step($"{loadLock.Name} 진공측 열기 요청", Action: loadLock.RequestOpenVacGate);
            yield return new Step($"{pm.Name} 게이트 열기 요청", Action: pm.RequestOpenGate);
            yield return WaitFor("게이트 열림 대기", () => loadLock.VacGate.State == ValveState.Opened && !loadLock.Busy
                                                         && pm.Gate.State == ValveState.Opened && !pm.Busy);

            yield return new Step($"{pm.Name} → {loadLock.Name} 이송 요청", Action: () => transferModule.RequestTransfer(station, loadLockStation));
            yield return WaitFor("이송 완료 대기", () => !transferModule.Busy, then: () =>
            {
                loadLock.Wafer = pm.Wafer;
                pm.Wafer = null;
            });

            // 대기측: LL에서 카세트로. RequestOpenAtmGate가 진공측 닫기 → 벤트 → 대기측 열기를 한다
            yield return new Step($"{pm.Name} 게이트 닫기 요청", Action: pm.RequestCloseGate);
            yield return new Step($"{loadLock.Name} 대기측 열기 요청", Action: loadLock.RequestOpenAtmGate);
            yield return WaitFor("대기측 열림 대기", () => pm.Gate.State == ValveState.Closed && !pm.Busy
                                                         && loadLock.AtmGate.State == ValveState.Opened && !loadLock.Busy);
            if (loadLock.Wafer is not null) Cassette.Return(loadLock.Wafer);
            loadLock.Wafer = null;
        }

        // 처리 이력 한 건. 공정을 시작한 PM에만 남는다
        private void Record(ProcessChamber pm, WaferResult result)
        {
            if (pm.Wafer is null || !processStarts.Remove(pm, out DateTimeOffset startedAt)) return;

            history?.Record(new WaferProcessRecord(Cassette.Id, pm.Wafer.Id, Recipe.Name, Recipe.Version, pm.Name,
                                                   startedAt, clock.Now, result));
        }

        // 모듈은 전파된 Abort로 각자 정지한다. 장비는 처리 이력만 정리한다:
        // 공정을 마친 웨이퍼는 완료로, 공정 중에 멈춘 웨이퍼는 중단으로 남긴다
        protected override IEnumerable<Step> Aborting()
        {
            MarkProcessed();
            foreach (ProcessChamber pm in processChambers)
                if (pm.Wafer is not null && pm.Wafer.State == WaferState.Processing)
                    Record(pm, WaferResult.Aborted);
            yield break;
        }

        protected override IEnumerable<Step> Homing()
        {
            foreach (ModuleBase module in modules)
                yield return new Step($"{module.Name} 홈", Action: module.Home, Until: () => module.State == OperationState.Homed);
        }

        protected override IEnumerable<Step> Running()
        {
            // 모듈을 Auto 운전에 올린다. TM·PM은 Run 직후 스스로 진공까지 펌핑한다
            foreach (ModuleBase module in modules)
                yield return new Step($"{module.Name} Run", Action: module.Run,
                                      Until: () => module.State is OperationState.Idle or OperationState.Running);
            yield return WaitFor("TM·PM 진공 대기", () => transferModule.Chamber.IsAtVacuum && !transferModule.Busy
                                                          && processChambers.All(pm => pm.Chamber.IsAtVacuum && !pm.Busy));

            while (true)
            {
                // Fault: 더 진행하지 않고 선다. ToolScan이 공정 중인 PM을 기다렸다가 Abort한다
                if (Halted)
                {
                    yield return new Step("Fault 정지 대기", Until: () => false);
                    yield break;
                }

                MarkProcessed();

                // 1) 공정이 끝난 웨이퍼 반출
                ProcessChamber? done = processChambers.FirstOrDefault(pm => pm.Wafer is not null && pm.Wafer.State == WaferState.Processed);
                if (done is not null)
                {
                    foreach (Step step in MoveToCassette(done))
                    {
                        yield return step;
                        if (Halted) break;
                    }
                    continue;
                }

                // 2) Stop 요청: 밖에 나와 있는 웨이퍼가 없으면 끝낸다
                if (StopRequested && !InFlight) break;

                // 3) 빈 PM이 있으면 새 웨이퍼 투입 (Stop 요청 중에는 넣지 않는다)
                ProcessChamber? free = processChambers.FirstOrDefault(pm => pm.Wafer is null);
                if (!StopRequested && free is not null && Cassette.HasUnprocessed)
                {
                    foreach (Step step in MoveToChamber(free))
                    {
                        yield return step;
                        if (Halted) break;
                    }
                    continue;
                }

                // 4) 할 일이 없으면 기다린다
                if (Cassette.IsComplete)
                    yield return WaitFor("작업 대기", () => StopRequested);
                else
                    yield return WaitFor("공정 완료 대기", () => AnyProcessDone || (StopRequested && !InFlight));
            }

            // 사이클 스톱: 모듈도 세운다
            foreach (ModuleBase module in modules)
                yield return new Step($"{module.Name} Stop", Action: () => module.State == OperationState.Stopped || module.Stop(),
                                      Until: () => module.State == OperationState.Stopped);
        }
        #endregion
    }
}
