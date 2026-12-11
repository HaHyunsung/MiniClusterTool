using System;
using System.Collections.Generic;
using System.Linq;
using FabStack.Core;

namespace FabStack.Cluster
{
    // 장비 계층. 모듈(LL, TM, PM들)에 요청을 내려 랏(카세트 한 개)의 웨이퍼를 전부 공정하고 되돌린다.
    // 모듈은 서로를 모른다. 어느 웨이퍼를 어느 PM에 넣을지, 누가 언제 게이트를 열지는 여기서만 정한다.
    //
    // 랏 흐름 (카세트는 LL 안에 통째로 들어간다)
    //   Run(자동 운전) → LL 대기측 문 열림 → 투입(LoadLot) → 시작(StartLot, Lot 레시피 검증)
    //   → 문 닫고 LL 펌핑(한 번) → 웨이퍼를 한 장씩 LL 슬롯 ↔ PM 이송·공정 (LL은 계속 진공)
    //     Run 직후의 TM·PM 펌핑은 투입·시작을 막지 않는다(LL 진공측 게이트가 닫혀 있어 서로 무관하다). 첫 이송 직전에만 진공을 기다린다
    //     이송마다 LL이 Z축으로 그 슬롯을 로봇 높이에 맞춘 뒤 게이트를 연다
    //   → 전부 돌아오면 LL 벤트(한 번)·문 열림 → 배출(UnloadLot) → 다음 랏 투입 대기
    //
    // 웨이퍼 흐름 규칙
    // - 공정이 끝난 웨이퍼 반출이 먼저다.
    // - 새 웨이퍼는 그 웨이퍼가 들어갈 수 있는 PM이 비었을 때만 꺼낸다.
    // - 이송은 로봇이 하나라 한 번에 하나씩, 공정은 PM마다 병렬로 돈다.
    // - 모듈 Fault: 고장 난 모듈은 스스로 Abort한다. 장비는 새 이송을 멈추고,
    //   공정 중인 PM이 공정을 마치면 전체를 Abort한다. 공정 중인 PM이 없으면(Homing 중 등) 바로 Abort한다.
    // - Stop(사이클 스톱) 뒤에 다시 Run하면 하던 랏을 이어서 한다.
    // - Abort(운전자 Abort, Fault)로 멈춘 랏은 이어서 하지 않는다. 다시 Run하면 장비 안의 웨이퍼를 전부 카세트로 회수하고
    //   랏을 끝내 배출 대기로 간다(자동 회수). 공정 중에 멈춘 웨이퍼는 중단으로 남는다.
    // - 그래도 풀리지 않으면 데이터 리셋: 운전자가 웨이퍼와 카세트를 손으로 꺼냈다고 보고 장부를 비운다(Aborted 상태에서만).
    public sealed class ClusterTool : ModuleBase
    {
        #region Fields
        // 진행 중인 이송 한 건과 그 진행 단계. 장부(웨이퍼가 어느 자리에 있는가)는 단계가 바뀌는 그 스캔에 옮겨 적는다:
        // 로봇이 집으면 출발지에서 빼서 "로봇 위"로, 내려놓으면 도착지로
        private enum MoveStage
        {
            Requested,      // 요청만 했다. 웨이퍼는 출발지에 있다
            PickCommanded,  // 로봇이 집으러 움직였다. 여기서 끊기면 집었는지는 로봇의 HasWafer로 확인한다
            OnArm           // 로봇이 들고 있다
        }

        private sealed class Move
        {
            public Move(Wafer wafer, ProcessChamber chamber, bool toChamber, int baseline, MoveStage stage = MoveStage.Requested)
            {
                Wafer = wafer;
                Chamber = chamber;
                ToChamber = toChamber;
                Baseline = baseline;
                Stage = stage;
            }

            public Wafer Wafer { get; }
            public ProcessChamber Chamber { get; }      // 상대 PM (출발지 또는 도착지)
            public bool ToChamber { get; }              // true: 카세트 → PM, false: PM(또는 로봇) → 카세트
            public int Baseline { get; }                // 요청 시점의 TransferCount
            public MoveStage Stage { get; set; }
        }

        private readonly LoadLock loadLock;
        private readonly TransferModule transferModule;
        private readonly IReadOnlyList<ProcessChamber> processChambers;
        private readonly List<ModuleBase> modules = new();
        private readonly RobotStation loadLockStation;
        private readonly Dictionary<ProcessChamber, RobotStation> chamberStations = new();
        private readonly Dictionary<ProcessChamber, int> processBaselines = new();   // 공정 요청 시점의 ProcessCount
        private readonly Dictionary<ProcessChamber, DateTimeOffset> processStarts = new();   // 공정 시작 시각 (처리 이력용)
        private readonly IProcessHistoryLog? history;
        private readonly IClock clock;                  // 처리 이력 시각용 (상태머신의 이력 시각과 같은 예외)
        private Move? move;
        private DateTimeOffset lotStartedAt;
        private DateTimeOffset lotEndedAt;
        private bool recovering;                        // Abort로 멈춘 랏: 다음 Run에서 웨이퍼를 회수하고 랏을 끝낸다
        #endregion

        #region Properties
        public LoadLock LoadLock => loadLock;
        public TransferModule TransferModule => transferModule;
        public IReadOnlyList<ProcessChamber> ProcessChambers => processChambers;
        public ToolLayout Layout { get; }                           // 레시피 검증에 쓰는 장비 구성

        public LotState LotState { get; private set; }
        public Cassette? Cassette => loadLock.Cassette;             // LL 안의 카세트. 없으면 null
        public LotJob? Job { get; private set; }                    // 시작한 랏의 레시피 묶음. 배출하면 null
        public bool Recovering => recovering && LotState == LotState.Running;   // 중단된 랏. 다시 Run하면 웨이퍼를 회수하고 끝낸다
        public Wafer? CarriedWafer => move is { Stage: MoveStage.OnArm } ? move.Wafer : null;   // 로봇이 들고 있는 웨이퍼

        // 랏 조작 조건. 막힌 이유를 화면이 그대로 보여 준다
        // 랏을 시작한 시각과 그때부터 흐른 시간(끝난 랏은 걸린 시간). 시작 전이면 null
        public DateTimeOffset? LotStartedAt => LotState is LotState.Running or LotState.Completed ? lotStartedAt : null;
        public TimeSpan? LotElapsed => LotState switch
        {
            LotState.Running => clock.Now - lotStartedAt,
            LotState.Completed => lotEndedAt - lotStartedAt,
            _ => null
        };

        public Permissive LoadPermissive { get; } = new();
        public Permissive StartPermissive { get; } = new();
        public Permissive UnloadPermissive { get; } = new();
        public Permissive ResetPermissive { get; } = new();         // 데이터 리셋
        public IReadOnlyList<string> RunBlockedReasons => StateMachine.RunPermissive.BlockedReasons;     // Run이 막힌 이유 (화면 표시용)

        private bool Halted => Fault is not null;
        private bool InFlight => move is not null || processChambers.Any(pm => pm.Wafer is not null);
        private bool AnyProcessDone => processChambers.Any(IsProcessDone);
        private bool DoorOpen => loadLock.AtmGate.State == ValveState.Opened;
        #endregion

        #region Constructor
        public ClusterTool(string name, LoadLock loadLock, TransferModule transferModule, IReadOnlyList<ProcessChamber> processChambers,
                           int slotCount,
                           ModeSelector mode, TransitionTimeouts timeouts, IClock clock, IScanCycle scanCycle,
                           IProcessHistoryLog? history = null)
            : base(name, mode, timeouts, clock, scanCycle)
        {
            this.loadLock = loadLock;
            this.transferModule = transferModule;
            this.processChambers = processChambers;
            this.history = history;
            this.clock = clock;
            Layout = new ToolLayout(slotCount, processChambers.Select(pm => new ChamberLayout(pm.Name, pm.GasValves.Count)).ToList());

            modules.Add(loadLock);
            modules.Add(transferModule);
            modules.AddRange(processChambers);
            foreach (ModuleBase module in modules)
                AddComponent(module);

            // 모듈 간 인터락: TM과 이웃 챔버 사이 게이트마다 연결
            loadLockStation = new RobotStation(loadLock.Name);
            ClusterInterlocks.ConnectGate(transferModule, loadLockStation, loadLock.VacGate);
            ClusterInterlocks.ConnectLift(transferModule, loadLockStation, loadLock);
            foreach (ProcessChamber pm in processChambers)
            {
                RobotStation station = new RobotStation(pm.Name);
                chamberStations.Add(pm, station);
                ClusterInterlocks.ConnectGate(transferModule, station, pm.Gate);
            }

            // 카세트는 열린 대기측 문으로만 드나든다
            LoadPermissive.AddCondition(() => LotState == LotState.None, "카세트가 이미 있음");
            LoadPermissive.AddCondition(() => DoorOpen, $"{loadLock.Name} 대기측 문 닫힘");

            StartPermissive.AddCondition(() => LotState != LotState.None, "투입된 카세트 없음");
            StartPermissive.AddCondition(() => LotState != LotState.Running, "랏 진행 중");
            StartPermissive.AddCondition(() => LotState != LotState.Completed, "끝난 랏 (배출 먼저)");
            StartPermissive.AddCondition(() => State is OperationState.Idle or OperationState.Running, "자동 운전 중 아님 (Run 먼저)");
            StartPermissive.AddCondition(() => Fault is null, "장비 Fault 상태");

            // 진행 중인 랏은 자동 운전 중에는 꺼낼 수 없다. 장비를 세운 뒤(Aborted) Manual로 문을 열면 꺼낼 수 있다(그 랏은 중단으로 남는다)
            UnloadPermissive.AddCondition(() => LotState != LotState.None, "카세트 없음");
            UnloadPermissive.AddCondition(() => LotState != LotState.Running || State is OperationState.Aborted, "랏 진행 중");
            UnloadPermissive.AddCondition(() => DoorOpen, $"{loadLock.Name} 대기측 문 닫힘");
            UnloadPermissive.AddCondition(() => !InFlight && (Cassette?.IsFull ?? true), "웨이퍼가 장비 안에 있음");

            // 데이터 리셋은 장비가 완전히 선 상태에서만. 운전 중에 장부를 지우면 실제 웨이퍼와 어긋난다
            ResetPermissive.AddCondition(() => State is OperationState.Aborted, "장비가 Aborted 상태가 아님 (Abort 먼저)");
            ResetPermissive.AddCondition(() => LotState != LotState.None || InFlight, "지울 랏·웨이퍼 데이터 없음");

            // 이송 중에 멈춰 로봇이 든 웨이퍼는 장비가 알고 있으므로 Run에서 회수한다.
            // 장부에 없는 웨이퍼(Manual로 집은 것 등)를 들고 있으면 어디 것인지 몰라 운전하지 않는다
            StateMachine.RunPermissive.AddCondition(() => !transferModule.Robot.HasWafer || move is not null,
                                                    $"{transferModule.Robot.Name} 암에 장부에 없는 웨이퍼 있음 (Manual로 내려놓기)");

            // 진행 중인 랏이 있으면 Running, 없으면 Idle
            StateMachine.RunningCondition.AddCondition(() => LotState == LotState.Running, "진행 중인 랏 없음");

            scanCycle.Register(ToolScan);
        }
        #endregion

        #region Lot
        // 랏 투입: 운전자가 열린 문으로 카세트를 넣었다.
        // 어느 슬롯에 웨이퍼가 있는지는 아직 모른다. 시작할 때 Lot 레시피의 슬롯 정보를 실제로 본다(매핑 생략)
        public bool LoadLot(string lotId)
        {
            if (!LoadPermissive.IsAllowed) return false;

            loadLock.Cassette = new Cassette(Layout.SlotCount, lotId);
            Job = null;
            LotState = LotState.Loaded;
            return true;
        }

        // 지금 이 레시피로 시작하지 못하는 이유. 비어 있으면 시작할 수 있다
        public IReadOnlyList<string> StartBlockedReasons(LotJob job)
        {
            List<string> reasons = new(StartPermissive.BlockedReasons);
            reasons.AddRange(RecipeRules.Validate(job.Recipe, name => job.ProcessRecipes.GetValueOrDefault(name), Layout));
            return reasons;
        }

        // 랏 시작: 레시피를 검증하고, 통과하면 슬롯 정보대로 웨이퍼를 만들어 진행 상태로 바꾼다.
        // 실제 동작(문 닫기, 펌핑, 이송)은 Running 시퀀스가 다음 스캔부터 한다
        public bool StartLot(LotJob job)
        {
            if (StartBlockedReasons(job).Count > 0) return false;

            Cassette!.Fill(job.Recipe.Slots.Select(slot => new Wafer(slot.Slot, job.ProcessRecipes[slot.ProcessRecipe], slot.Chamber)));
            Job = job;
            lotStartedAt = clock.Now;
            LotState = LotState.Running;
            return true;
        }

        // 랏 배출: 운전자가 열린 문으로 카세트를 꺼냈다. 끝나기 전에 꺼내면 그 랏은 중단으로 기록한다
        public bool UnloadLot()
        {
            if (!UnloadPermissive.IsAllowed) return false;

            if (LotState == LotState.Running) RecordLot(LotResult.Aborted);
            loadLock.Cassette = null;
            Job = null;
            LotState = LotState.None;
            recovering = false;
            return true;
        }

        // 데이터 리셋(마지막 수단): 운전자가 장비 안의 웨이퍼와 카세트를 손으로 전부 꺼냈다고 보고 장부를 비운다.
        // 진행 중이던 랏은 중단으로 기록한다. 실제 웨이퍼는 움직이지 않으므로 로봇이 든 웨이퍼가 남아 있으면 Run이 막힌다
        public bool ResetLotData()
        {
            if (!ResetPermissive.IsAllowed) return false;

            if (LotState == LotState.Running) RecordLot(LotResult.Aborted);
            loadLock.Cassette = null;
            foreach (ProcessChamber pm in processChambers)
                pm.Wafer = null;
            move = null;
            processBaselines.Clear();
            processStarts.Clear();
            Job = null;
            LotState = LotState.None;
            recovering = false;
            return true;
        }

        private bool CompleteLot()
        {
            Cassette cassette = Cassette!;
            RecordLot(cassette.Wafers.All(wafer => wafer.State == WaferState.Processed) ? LotResult.Completed : LotResult.Aborted);
            lotEndedAt = clock.Now;
            LotState = LotState.Completed;
            recovering = false;
            return true;
        }

        private void RecordLot(LotResult result)
        {
            if (Cassette is null || Job is null) return;

            history?.Record(new LotRecord(Cassette.Id, Job.Recipe.Name, Job.Recipe.Version,
                                          Cassette.Wafers.Count, Cassette.Wafers.Count(wafer => wafer.State == WaferState.Processed),
                                          lotStartedAt, clock.Now, result));
        }
        #endregion

        #region Methods
        // 모듈 Fault가 나도 바로 전체를 Abort하지 않는다. 공정 중인 PM이 끝난 뒤 ToolScan이 Abort한다
        protected override bool AbortOnFault(Fault fault) => false;

        private void ToolScan()
        {
            TrackMove();

            if (Fault is null) return;
            if (State is not (OperationState.Homing or OperationState.Idle or OperationState.Running
                              or OperationState.Pausing or OperationState.Stopping or OperationState.SemiAuto)) return;
            if (processChambers.Any(pm => pm.ProcessRequested)) return;

            Abort();
        }

        // 이송이 진행되는 대로 장부를 옮겨 적는다. 시퀀스가 아니라 스캔에서 하는 이유:
        // 장비가 Fault로 시퀀스를 멈춘 뒤에도 TM은 하던 이송을 끝까지 하므로, 그 결과를 놓치지 않기 위해서다
        private void TrackMove()
        {
            if (move is null) return;

            // 끝까지 마쳤다
            if (transferModule.TransferCount > move.Baseline)
            {
                if (move.Stage != MoveStage.OnArm) TakeFromSource(move);
                PutAtDestination(move);
                move = null;
                return;
            }

            // 진행 중: 로봇이 움직이기 시작했는지, 집었는지 본다
            if (transferModule.TransferRequested)
            {
                IRobot robot = transferModule.Robot;
                if (move.Stage == MoveStage.Requested && robot.State == RobotState.Moving) move.Stage = MoveStage.PickCommanded;
                if (move.Stage != MoveStage.OnArm && robot.HasWafer && robot.Fault is null)
                {
                    TakeFromSource(move);
                    move.Stage = MoveStage.OnArm;
                }
                return;
            }

            // 마치지 못하고 요청이 사라졌다(Abort, Stop). 로봇이 움직이기 전이면 없던 일이다.
            // 움직인 뒤라면 웨이퍼가 어디 있는지 지금은 단정할 수 없다. 남겨 두었다가 다음 Run에서 확인한다(ResolveInterruptedMove)
            if (move.Stage == MoveStage.Requested) move = null;
        }

        private void TakeFromSource(Move target)
        {
            if (target.ToChamber) Cassette?.Take(target.Wafer.Id);
            else if (ReferenceEquals(target.Chamber.Wafer, target.Wafer)) target.Chamber.Wafer = null;
        }

        private void PutAtDestination(Move target)
        {
            if (target.ToChamber) target.Chamber.Wafer = target.Wafer;
            else Cassette?.Return(target.Wafer);
        }

        // 중단된 이송의 웨이퍼가 지금 어디 있는지 로봇의 HasWafer로 가린다. 다시 운전을 시작해 로봇 상태가 확실할 때 부른다.
        // 로봇이 들고 있으면 OnArm으로 남고(이어서 카세트로 회수), 아니면 장부를 맞추고 끝낸다
        private void ResolveInterruptedMove()
        {
            if (move is null || transferModule.TransferRequested) return;

            bool onArm = transferModule.Robot.HasWafer;
            if (move.Stage == MoveStage.PickCommanded)
            {
                if (onArm)
                {
                    TakeFromSource(move);           // 집는 동작은 끝났다
                    move.Stage = MoveStage.OnArm;
                }
                else move = null;                   // 집지 못했다. 웨이퍼는 출발지에 그대로 있다
            }
            else if (move.Stage == MoveStage.OnArm && !onArm)
            {
                PutAtDestination(move);             // 못 본 사이에(통신 단절 등) 내려놓기까지 끝났다
                move = null;
            }
        }

        private bool IsProcessDone(ProcessChamber pm) =>
            pm.Wafer is not null && pm.Wafer.State == WaferState.Processing && pm.ProcessCount > processBaselines[pm];

        // 대기 스텝. 장비가 Fault 상태가 되면 기다리던 것을 놓는다(그 뒤 처리는 Running이 한다)
        private Step WaitFor(string name, Func<bool> condition, Func<bool>? then = null) =>
            new Step(name, Until: () => condition() || Halted,
                     Then: then is null ? null : () => { if (!Halted) then(); });

        private void MarkProcessed()
        {
            foreach (ProcessChamber pm in processChambers)
            {
                if (!IsProcessDone(pm)) continue;
                Record(pm, WaferResult.Processed);
                pm.Wafer!.State = WaferState.Processed;
                pm.Wafer.ProcessedBy = pm.Name;
            }
        }

        // 처리 이력 한 건. 공정을 시작한 PM에만 남는다
        private void Record(ProcessChamber pm, WaferResult result)
        {
            if (pm.Wafer is null || !processStarts.Remove(pm, out DateTimeOffset startedAt)) return;

            history?.Record(new WaferProcessRecord(Cassette?.Id ?? "", pm.Wafer.Id, pm.Wafer.Recipe.Name, pm.Wafer.Recipe.Version, pm.Name,
                                                   startedAt, clock.Now, result));
        }

        // 운전자가 카세트를 넣고 뺄 수 있게 LL을 벤트하고 대기측 문을 연다. LL이 알아서 진공측 닫기 → 벤트 → 열기를 한다
        private IEnumerable<Step> OpenDoor()
        {
            yield return WaitFor($"{loadLock.Name} 대기", () => !loadLock.Busy);
            yield return new Step($"{loadLock.Name} 대기측 문 열기 요청", Action: loadLock.RequestOpenAtmGate);
            yield return WaitFor($"{loadLock.Name} 벤트·문 열림 대기", () => !loadLock.Busy);
        }

        // 랏 시작(또는 재개): 문을 닫고 LL을 진공으로 만든다. 이미 그 상태면 바로 지나간다
        private IEnumerable<Step> SealLoadLock()
        {
            yield return WaitFor($"{loadLock.Name} 대기", () => !loadLock.Busy);
            yield return new Step($"{loadLock.Name} 문 닫기 요청", Action: loadLock.RequestCloseGates);
            yield return WaitFor($"{loadLock.Name} 문 닫힘 대기", () => !loadLock.Busy);
            yield return new Step($"{loadLock.Name} 펌핑 요청", Action: loadLock.RequestPumpDown);
            yield return WaitFor($"{loadLock.Name} 진공 대기", () => !loadLock.Busy);
        }

        // 랏 끝: LL을 벤트하고 문을 연 뒤 배출 대기로 바꾼다
        private IEnumerable<Step> EndLot()
        {
            foreach (Step step in OpenDoor()) yield return step;
            yield return new Step("랏 완료", Action: () => !DoorOpen || CompleteLot());
        }

        private IEnumerable<Step> OpenGates(ProcessChamber pm)
        {
            yield return new Step($"{loadLock.Name} 진공측 열기 요청", Action: loadLock.RequestOpenVacGate);
            yield return new Step($"{pm.Name} 게이트 열기 요청", Action: pm.RequestOpenGate);
            yield return WaitFor("게이트 열림 대기", () => loadLock.VacGate.State == ValveState.Opened && !loadLock.Busy
                                                         && pm.Gate.State == ValveState.Opened && !pm.Busy);
        }

        private IEnumerable<Step> CloseGates(ProcessChamber pm)
        {
            yield return new Step($"{pm.Name} 게이트 닫기 요청", Action: pm.RequestCloseGate);
            yield return new Step($"{loadLock.Name} 게이트 닫기 요청", Action: loadLock.RequestCloseGates);
            yield return WaitFor("게이트 닫힘 대기", () => pm.Gate.State == ValveState.Closed && !pm.Busy
                                                         && loadLock.VacGate.State == ValveState.Closed && !loadLock.Busy);
        }

        private bool RequestMove(Wafer wafer, ProcessChamber pm, bool toChamber)
        {
            if (loadLock.SlotAtTransferLevel != wafer.Id) return false;     // 다른 슬롯이 로봇 높이에 있으면 다른 웨이퍼를 건드린다

            RobotStation station = chamberStations[pm];
            int baseline = transferModule.TransferCount;
            bool accepted = toChamber
                ? transferModule.RequestTransfer(loadLockStation, station)
                : transferModule.RequestTransfer(station, loadLockStation);
            if (accepted) move = new Move(wafer, pm, toChamber, baseline);
            return accepted;
        }

        private bool RequestReturn(Move interrupted)
        {
            if (loadLock.SlotAtTransferLevel != interrupted.Wafer.Id) return false;

            int baseline = transferModule.TransferCount;
            if (!transferModule.RequestPlace(loadLockStation)) return false;

            move = new Move(interrupted.Wafer, interrupted.Chamber, toChamber: false, baseline, MoveStage.OnArm);
            return true;
        }

        // LL이 Z축으로 그 슬롯을 로봇 높이에 맞춘다. 로봇은 높이가 하나라 슬롯을 고르지 못한다.
        // 게이트를 열기 전에(= 로봇이 들어올 수 없을 때) 먼저 맞춰 둔다. 이미 그 슬롯이면 바로 지나간다
        private IEnumerable<Step> IndexSlot(int slot)
        {
            yield return WaitFor($"{loadLock.Name} 대기", () => !loadLock.Busy);
            yield return new Step($"{loadLock.Name} 슬롯 {slot} 위치 요청", Action: () => loadLock.RequestIndex(slot));
            yield return WaitFor($"{loadLock.Name} 슬롯 {slot} 위치 대기", () => !loadLock.Busy);
        }

        // LL 슬롯 → PM. 공정 요청은 여기서 하지 않는다(Running이 "PM 안의 공정 전 웨이퍼"를 보고 한다)
        private IEnumerable<Step> MoveToChamber(ProcessChamber pm, Wafer wafer)
        {
            foreach (Step step in IndexSlot(wafer.Id)) yield return step;
            foreach (Step step in OpenGates(pm)) yield return step;
            yield return new Step($"{loadLock.Name} 슬롯 {wafer.Id} → {pm.Name} 이송 요청", Action: () => RequestMove(wafer, pm, toChamber: true));
            yield return WaitFor("이송 완료 대기", () => !transferModule.Busy);
            foreach (Step step in CloseGates(pm)) yield return step;
        }

        // PM → LL의 원래 슬롯
        private IEnumerable<Step> MoveToCassette(ProcessChamber pm)
        {
            Wafer wafer = pm.Wafer!;

            foreach (Step step in IndexSlot(wafer.Id)) yield return step;
            foreach (Step step in OpenGates(pm)) yield return step;
            yield return new Step($"{pm.Name} → {loadLock.Name} 슬롯 {wafer.Id} 이송 요청", Action: () => RequestMove(wafer, pm, toChamber: false));
            yield return WaitFor("이송 완료 대기", () => !transferModule.Busy);
            foreach (Step step in CloseGates(pm)) yield return step;
        }

        // 중단된 이송으로 로봇이 들고 있는 웨이퍼를 LL의 원래 슬롯에 내려놓는다
        private IEnumerable<Step> ReturnFromArm(Move interrupted)
        {
            foreach (Step step in IndexSlot(interrupted.Wafer.Id)) yield return step;
            yield return new Step($"{loadLock.Name} 진공측 열기 요청", Action: loadLock.RequestOpenVacGate);
            yield return WaitFor("게이트 열림 대기", () => loadLock.VacGate.State == ValveState.Opened && !loadLock.Busy);
            yield return new Step($"로봇 → {loadLock.Name} 슬롯 {interrupted.Wafer.Id} 회수 요청", Action: () => RequestReturn(interrupted));
            yield return WaitFor("이송 완료 대기", () => !transferModule.Busy);
            yield return new Step($"{loadLock.Name} 게이트 닫기 요청", Action: loadLock.RequestCloseGates);
            yield return WaitFor("게이트 닫힘 대기", () => loadLock.VacGate.State == ValveState.Closed && !loadLock.Busy);
        }

        // 공정 요청과 장부 기록을 한 번에 한다(요청만 되고 기록이 빠지는 순간이 없도록)
        private bool BeginProcess(ProcessChamber pm)
        {
            Wafer wafer = pm.Wafer!;
            int baseline = pm.ProcessCount;
            if (!pm.RequestProcess(wafer.Recipe)) return false;

            processBaselines[pm] = baseline;
            processStarts[pm] = clock.Now;
            wafer.State = WaferState.Processing;
            return true;
        }

        // 공정 전 웨이퍼가 들어가 있고 요청을 받을 수 있는 PM
        private ProcessChamber? ReadyChamber() =>
            processChambers.FirstOrDefault(pm => pm.Wafer is not null && pm.Wafer.State == WaferState.Unprocessed && !pm.Busy);

        // 빈 PM과 거기 넣을 웨이퍼를 고른다. 아래 슬롯부터, 지정 챔버가 있으면 그 챔버로만
        private (ProcessChamber Chamber, Wafer Wafer)? NextInsert()
        {
            if (Cassette is null) return null;

            foreach (ProcessChamber pm in processChambers)
            {
                if (pm.Wafer is not null) continue;
                if (Cassette.NextUnprocessed(pm.Name) is Wafer wafer) return (pm, wafer);
            }
            return null;
        }

        // 모듈은 전파된 Abort로 각자 정지한다. 장비는 처리 이력만 정리한다:
        // 공정을 마친 웨이퍼는 완료로, 공정 중에 멈춘 웨이퍼는 중단으로 남긴다
        protected override IEnumerable<Step> Aborting()
        {
            if (LotState == LotState.Running) recovering = true;

            MarkProcessed();
            foreach (ProcessChamber pm in processChambers)
            {
                if (pm.Wafer is null || pm.Wafer.State != WaferState.Processing) continue;
                Record(pm, WaferResult.Aborted);
                pm.Wafer.State = WaferState.Aborted;
            }
            yield break;
        }

        protected override IEnumerable<Step> Homing()
        {
            foreach (ModuleBase module in modules)
                yield return new Step($"{module.Name} 홈", Action: module.Home, Until: () => module.State == OperationState.Homed);
        }

        protected override IEnumerable<Step> Running()
        {
            // 모듈을 Auto 운전에 올린다. TM·PM은 Run 직후 스스로 진공까지 펌핑한다.
            // 그 펌핑을 여기서 기다리지 않는다: LL 문을 열고 랏을 투입·시작하는 일은 TM·PM 진공과 무관하다(LL 진공측 게이트는 닫혀 있다).
            // 진공은 웨이퍼를 처음 옮기기 직전에 한 번 확인한다(아래 3)
            foreach (ModuleBase module in modules)
                yield return new Step($"{module.Name} Run", Action: module.Run,
                                      Until: () => module.State is OperationState.Idle or OperationState.Running);
            bool pumped = false;

            while (true)
            {
                // Fault: 더 진행하지 않고 선다. ToolScan이 공정 중인 PM을 기다렸다가 Abort한다
                if (Halted)
                {
                    yield return new Step("Fault 정지 대기", Until: () => false);
                    yield break;
                }

                // A. 진행 중인 랏이 없다: 문을 열어 두고 운전자의 투입·시작·배출을 기다린다
                if (LotState != LotState.Running)
                {
                    if (StopRequested) break;

                    if (!DoorOpen)
                    {
                        foreach (Step step in OpenDoor())
                        {
                            yield return step;
                            if (Halted) break;
                        }
                        continue;
                    }

                    LotState waiting = LotState;
                    string waitingFor = waiting switch
                    {
                        LotState.None => "랏 투입 대기",
                        LotState.Loaded => "랏 시작 대기",
                        _ => "랏 배출 대기"
                    };
                    yield return WaitFor(waitingFor, () => LotState != waiting || StopRequested || !DoorOpen);
                    continue;
                }

                // B. 랏 진행 (recovering이면 회수만 한다: 새로 넣지도, 공정하지도 않는다)
                TrackMove();
                ResolveInterruptedMove();
                MarkProcessed();

                // 1) 장비 안에 웨이퍼가 없고 더 할 것이 없으면 랏을 끝낸다: LL 벤트(랏에 한 번) → 문 열림 → 배출 대기
                if (!InFlight && (recovering || Cassette!.IsComplete))
                {
                    foreach (Step step in EndLot())
                    {
                        yield return step;
                        if (Halted) break;
                    }
                    continue;
                }

                // 2) LL이 닫혀 있고 진공이어야 웨이퍼를 옮길 수 있다: 문 닫기 → 펌핑(랏에 한 번).
                //    랏 시작 직후에 한 번 하고, 멈췄다가 이어서 할 때는 이미 진공이라 바로 지나간다
                if (loadLock.AtmGate.State != ValveState.Closed || !loadLock.Chamber.IsAtVacuum)
                {
                    foreach (Step step in SealLoadLock())
                    {
                        yield return step;
                        if (Halted) break;
                    }
                    continue;
                }

                // 3) 이번 Run에서 처음 웨이퍼를 옮기기 전: TM·PM이 Run 직후에 시작한 펌핑이 끝나기를 기다린다.
                //    LL 문 닫기·펌핑(2)과 같은 시간에 진행됐으므로 보통은 바로 지나간다
                if (!pumped)
                {
                    yield return WaitFor("TM·PM 진공 대기", () => transferModule.Chamber.IsAtVacuum && !transferModule.Busy
                                                                  && processChambers.All(pm => pm.Chamber.IsAtVacuum && !pm.Busy));
                    pumped = !Halted;
                    continue;
                }

                // 4) 중단된 이송으로 로봇이 들고 있는 웨이퍼: 원래 슬롯으로 회수
                if (move is { Stage: MoveStage.OnArm } interrupted && !transferModule.TransferRequested)
                {
                    foreach (Step step in ReturnFromArm(interrupted))
                    {
                        yield return step;
                        if (Halted) break;
                    }
                    continue;
                }

                // 5) PM에 들어가 있는 공정 전 웨이퍼: 공정 시작. 끝나기를 여기서 기다리지 않는다
                ProcessChamber? ready = recovering ? null : ReadyChamber();
                if (ready is not null)
                {
                    yield return new Step($"{ready.Name} 공정 요청", Action: () => BeginProcess(ready));
                    continue;
                }

                // 6) 공정이 끝난(또는 중단된) 웨이퍼 반출. 회수 중에는 PM에 있는 웨이퍼를 상태와 상관없이 전부 꺼낸다
                ProcessChamber? done = processChambers.FirstOrDefault(pm => pm.Wafer is not null
                                                                            && (recovering || pm.Wafer.State is WaferState.Processed or WaferState.Aborted));
                if (done is not null)
                {
                    foreach (Step step in MoveToCassette(done))
                    {
                        yield return step;
                        if (Halted) break;
                    }
                    continue;
                }

                // 7) Stop 요청: 밖에 나와 있는 웨이퍼가 없으면 끝낸다. 랏은 진행 상태로 남아 다음 Run에서 이어진다
                if (StopRequested && !InFlight) break;

                // 8) 빈 PM이 있으면 새 웨이퍼 투입 (Stop 요청 중에는 넣지 않는다)
                if (!recovering && !StopRequested && NextInsert() is (ProcessChamber free, Wafer next))
                {
                    foreach (Step step in MoveToChamber(free, next))
                    {
                        yield return step;
                        if (Halted) break;
                    }
                    continue;
                }

                // 9) 할 일이 없으면 공정이 끝나기를 기다린다
                yield return WaitFor("공정 완료 대기", () => AnyProcessDone || ReadyChamber() is not null || (StopRequested && !InFlight));
            }

            // 사이클 스톱: 모듈도 세운다
            foreach (ModuleBase module in modules)
                yield return new Step($"{module.Name} Stop", Action: () => module.State == OperationState.Stopped || module.Stop(),
                                      Until: () => module.State == OperationState.Stopped);
        }
        #endregion
    }
}
