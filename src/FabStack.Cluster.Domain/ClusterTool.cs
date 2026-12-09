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
    //   → 전부 돌아오면 LL 벤트(한 번)·문 열림 → 배출(UnloadLot) → 다음 랏 투입 대기
    //
    // 웨이퍼 흐름 규칙
    // - 공정이 끝난 웨이퍼 반출이 먼저다.
    // - 새 웨이퍼는 그 웨이퍼가 들어갈 수 있는 PM이 비었을 때만 꺼낸다.
    // - 이송은 로봇이 하나라 한 번에 하나씩, 공정은 PM마다 병렬로 돈다.
    // - 모듈 Fault: 고장 난 모듈은 스스로 Abort한다. 장비는 새 이송을 멈추고,
    //   공정 중인 PM이 공정을 마치면 전체를 Abort한다. 공정 중인 PM이 없으면(Homing 중 등) 바로 Abort한다.
    // - Stop(사이클 스톱)이나 Abort 뒤에 다시 Run하면 하던 랏을 이어서 한다. 공정 중에 멈춘 웨이퍼는 중단으로 남기고 되돌린다.
    public sealed class ClusterTool : ModuleBase
    {
        #region Fields
        // 진행 중인 이송 한 건. 장부(웨이퍼가 어느 자리에 있는가)는 TM이 이송을 마친 그 스캔에 옮겨 적는다
        private sealed record Move(Wafer Wafer, ProcessChamber Chamber, bool ToChamber, int Baseline);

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
        #endregion

        #region Properties
        public LoadLock LoadLock => loadLock;
        public TransferModule TransferModule => transferModule;
        public IReadOnlyList<ProcessChamber> ProcessChambers => processChambers;
        public ToolLayout Layout { get; }                           // 레시피 검증에 쓰는 장비 구성

        public LotState LotState { get; private set; }
        public Cassette? Cassette => loadLock.Cassette;             // LL 안의 카세트. 없으면 null
        public LotJob? Job { get; private set; }                    // 시작한 랏의 레시피 묶음. 배출하면 null

        // 랏 조작 조건. 막힌 이유를 화면이 그대로 보여 준다
        public Permissive LoadPermissive { get; } = new();
        public Permissive StartPermissive { get; } = new();
        public Permissive UnloadPermissive { get; } = new();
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

            // 로봇이 웨이퍼를 든 채 멈췄으면 그 웨이퍼가 장부와 어긋나 있다. Manual로 내려놓은 뒤에 운전한다
            StateMachine.RunPermissive.AddCondition(() => !transferModule.Robot.HasWafer, $"{transferModule.Robot.Name} 암에 웨이퍼 있음");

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
            return true;
        }

        private bool CompleteLot()
        {
            Cassette cassette = Cassette!;
            RecordLot(cassette.Wafers.All(wafer => wafer.State == WaferState.Processed) ? LotResult.Completed : LotResult.Aborted);
            LotState = LotState.Completed;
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

        // 이송이 끝난 그 스캔에 장부를 옮겨 적는다. 시퀀스가 아니라 스캔에서 하는 이유:
        // 장비가 Fault로 시퀀스를 멈춘 뒤에도 TM은 하던 이송을 끝까지 하므로, 그 결과를 놓치지 않기 위해서다
        private void TrackMove()
        {
            if (move is null) return;

            if (transferModule.TransferCount > move.Baseline)
            {
                if (move.ToChamber)
                    move.Chamber.Wafer = Cassette?.Take(move.Wafer.Id) ?? move.Wafer;
                else
                {
                    Cassette?.Return(move.Wafer);
                    move.Chamber.Wafer = null;
                }
                move = null;
            }
            else if (!transferModule.TransferRequested)
                move = null;        // 집기 전에 포기했거나 Abort로 지워졌다. 장부는 그대로 둔다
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
            RobotStation station = chamberStations[pm];
            int baseline = transferModule.TransferCount;
            bool accepted = toChamber
                ? transferModule.RequestTransfer(loadLockStation, station, pickSlot: wafer.Id)
                : transferModule.RequestTransfer(station, loadLockStation, placeSlot: wafer.Id);
            if (accepted) move = new Move(wafer, pm, toChamber, baseline);
            return accepted;
        }

        // LL 슬롯 → PM. 공정 요청은 여기서 하지 않는다(Running이 "PM 안의 공정 전 웨이퍼"를 보고 한다)
        private IEnumerable<Step> MoveToChamber(ProcessChamber pm, Wafer wafer)
        {
            foreach (Step step in OpenGates(pm)) yield return step;
            yield return new Step($"{loadLock.Name} 슬롯 {wafer.Id} → {pm.Name} 이송 요청", Action: () => RequestMove(wafer, pm, toChamber: true));
            yield return WaitFor("이송 완료 대기", () => !transferModule.Busy);
            foreach (Step step in CloseGates(pm)) yield return step;
        }

        // PM → LL의 원래 슬롯
        private IEnumerable<Step> MoveToCassette(ProcessChamber pm)
        {
            Wafer wafer = pm.Wafer!;

            foreach (Step step in OpenGates(pm)) yield return step;
            yield return new Step($"{pm.Name} → {loadLock.Name} 슬롯 {wafer.Id} 이송 요청", Action: () => RequestMove(wafer, pm, toChamber: false));
            yield return WaitFor("이송 완료 대기", () => !transferModule.Busy);
            foreach (Step step in CloseGates(pm)) yield return step;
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

                // B. 랏 진행
                MarkProcessed();

                // 1) 전부 돌아왔고 남은 웨이퍼가 없으면 랏을 끝낸다: LL 벤트(랏에 한 번) → 문 열림 → 배출 대기
                if (!InFlight && Cassette!.IsComplete)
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

                // 3) PM에 들어가 있는 공정 전 웨이퍼: 공정 시작. 끝나기를 여기서 기다리지 않는다
                ProcessChamber? ready = ReadyChamber();
                if (ready is not null)
                {
                    yield return new Step($"{ready.Name} 공정 요청", Action: () => BeginProcess(ready));
                    continue;
                }

                // 4) 공정이 끝난(또는 중단된) 웨이퍼 반출
                ProcessChamber? done = processChambers.FirstOrDefault(pm => pm.Wafer is not null
                                                                            && pm.Wafer.State is WaferState.Processed or WaferState.Aborted);
                if (done is not null)
                {
                    foreach (Step step in MoveToCassette(done))
                    {
                        yield return step;
                        if (Halted) break;
                    }
                    continue;
                }

                // 5) Stop 요청: 밖에 나와 있는 웨이퍼가 없으면 끝낸다. 랏은 진행 상태로 남아 다음 Run에서 이어진다
                if (StopRequested && !InFlight) break;

                // 6) 빈 PM이 있으면 새 웨이퍼 투입 (Stop 요청 중에는 넣지 않는다)
                if (!StopRequested && NextInsert() is (ProcessChamber free, Wafer next))
                {
                    foreach (Step step in MoveToChamber(free, next))
                    {
                        yield return step;
                        if (Halted) break;
                    }
                    continue;
                }

                // 7) 할 일이 없으면 공정이 끝나기를 기다린다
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
