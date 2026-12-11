using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using FabStack.Cluster;
using FabStack.Cluster.App;
using FabStack.Cluster.App.ViewModels;
using FabStack.Core;

namespace FabStack.Core.Tests
{
    // ViewModel을 화면(WPF)도 장비도 없이 검증한다. 장비 창구는 가짜(FakeSession)로 바꾸고 스냅샷을 손으로 만들어 넣는다
    public class ViewModelTest
    {
        #region Fields
        private static readonly DateTimeOffset Now = new(2026, 1, 1, 9, 30, 0, TimeSpan.Zero);

        private readonly FakeSession session = new();
        private readonly MemoryRecipes recipes = new();
        private readonly MemoryLotRecipes lotRecipes = new();
        private readonly FakeHistoryQueries queries = new();
        private DateTimeOffset time = Now;
        private readonly MainViewModel main;
        #endregion

        #region Constructor
        public ViewModelTest()
        {
            recipes.SaveNewVersion(TestLots.Process("Demo"));
            lotRecipes.SaveNewVersion(new LotRecipe("Demo-Lot", new[] { new LotSlot(1, "Demo"), new LotSlot(2, "Demo") }));
            main = new MainViewModel(session, recipes, lotRecipes, queries, now: () => time);
        }
        #endregion

        #region Methods
        [Fact]
        public void Refresh_MapsSnapshotToHeaderAndOverview()
        {
            session.Snapshot = Sample() with
            {
                Tool = new ToolSnapshot(OperationState.Running, "PM1 공정 요청", null, false, false, true, ""),
                Lot = Lot(LotState.Running,
                          new SlotSnapshot(1, true, true, WaferState.Processed, "Demo v2", "자동"),
                          new SlotSnapshot(2, true, false, WaferState.Processing, "Demo v2", "PM1"),
                          new SlotSnapshot(3, true, true, WaferState.Unprocessed, "Demo v2", "자동"),
                          new SlotSnapshot(4, false, false, WaferState.Unprocessed, "", ""))
            };

            main.Refresh();

            Assert.True(main.IsConnected);
            Assert.Equal(OperationState.Running, main.ToolState);
            Assert.Equal("PM1 공정 요청", main.ToolStep);
            Assert.Equal("LOT-T · Demo-Lot v2", main.LotText);
            Assert.Equal("1 / 3", main.ProgressText);                   // 빈 슬롯은 세지 않는다
            Assert.Equal("랏 진행 중 1 / 3", main.GuideText);
            Assert.False(main.HasFault);

            OverviewViewModel overview = main.Overview;
            Assert.Equal("760 Torr", overview.LoadLock.PressureText);
            Assert.Equal("0.050 Torr", overview.Transfer.PressureText);
            Assert.Equal(PumpState.Running, overview.Transfer.Pump);
            Assert.True(overview.Transfer.IsPumpRunning);
            Assert.Equal(ValveState.Opened, overview.Transfer.PumpValve.State);
            Assert.Equal(VacuumLevel.HighVacuum, overview.Transfer.Vacuum);
            Assert.Equal(VacuumLevel.Atmosphere, overview.LoadLock.Vacuum);
            Assert.Equal(new[] { ValveState.Opened, ValveState.Closed }, overview.Chambers[0].GasValves.Select(valve => valve.State));
            Assert.Equal(new[] { "LL", "TM", "PM1", "PM2" }, overview.Modules.Select(module => module.Name));
            Assert.Equal("완료 1 / 3 · 적재 2매", overview.CassetteSummary);
            Assert.Equal("LOT-T", overview.LotId);
            Assert.Equal("진행 중", overview.LotStateText);
            Assert.True(overview.HasCassette);
            Assert.False(overview.LoadLock.HasWafer);                   // LL에는 낱장 웨이퍼가 아니라 카세트가 있다
            Assert.Equal(new[] { "PM1", "PM2" }, overview.Chambers.Select(chamber => chamber.Name));
            Assert.Equal("W2", overview.Chambers[0].WaferText);
            Assert.Equal("180 ℃", overview.Chambers[0].TemperatureText);
            Assert.Equal("설정 200 ℃", overview.Chambers[0].HeaterText);
            Assert.Equal("고진공", overview.Transfer.VacuumText);
            Assert.Equal("대기", overview.LoadLock.VacuumText);
            Assert.Equal(ValveState.Closed, overview.Chambers[0].VacGate.State);
            Assert.Equal(new[] { 4, 3, 2, 1 }, overview.Slots.Select(slot => slot.Number));    // 위 칸이 높은 번호
            Assert.False(overview.Slots.Single(slot => slot.Number == 2).IsPresent);
            Assert.False(overview.Slots.Single(slot => slot.Number == 4).HasWafer);
            Assert.Equal("슬롯 2 · Demo v2 · PM1 · 공정 중", overview.Slots.Single(slot => slot.Number == 2).Detail);
        }

        [Fact]
        public void Refresh_SameSnapshotAgain_RaisesNoChange()
        {
            session.Snapshot = Sample();
            main.Refresh();

            List<string?> changed = new();
            main.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
            main.Overview.LoadLock.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
            main.Manual.Modules[0].Devices[0].PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            main.Refresh();
            Assert.Empty(changed);                                      // 바뀐 것이 없으면 화면에 알리지 않는다

            session.Snapshot = Sample() with { Connected = false };
            main.Refresh();
            Assert.Equal(new[] { nameof(MainViewModel.IsConnected), nameof(MainViewModel.GuideText) }, changed);   // 바뀐 것만
        }

        [Fact]
        public void HomeCommand_FollowsCanHome_AndReportsResult()
        {
            session.Snapshot = Sample();
            main.Refresh();
            Assert.False(main.HomeCommand.CanExecute(null));

            int raised = 0;
            main.HomeCommand.CanExecuteChanged += (_, _) => raised++;

            session.Snapshot = Sample() with { Tool = new ToolSnapshot(OperationState.Aborted, null, null, true, false, false, "") };
            main.Refresh();
            main.Refresh();
            Assert.True(main.HomeCommand.CanExecute(null));
            Assert.Equal(1, raised);                                    // 바뀐 순간에 한 번만

            session.NextResult = new CommandResult(false, "Home 거부");
            main.HomeCommand.Execute(null);

            Assert.Equal(new[] { ToolCommand.Home }, session.ToolCommands);
            Assert.EndsWith("Home 거부", main.LastMessage);
            Assert.Single(main.Messages);
        }

        [Fact]
        public void Alarms_ListRebuiltOnlyWhenSetChanges()
        {
            Alarm alarm = new Alarm(Guid.NewGuid(), "RemoteFault.LinkDown", "TCP", AlarmSeverity.Fatal, "장비와 통신 단절",
                                    new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            session.Snapshot = Sample() with { Alarms = new[] { alarm } };
            main.Refresh();

            AlarmItemViewModel item = Assert.Single(main.Alarms);
            Assert.Equal("TCP", item.Source);
            Assert.Equal(AlarmSeverity.Fatal, item.Severity);

            int changes = 0;
            main.Alarms.CollectionChanged += (_, _) => changes++;
            main.Refresh();
            Assert.Equal(0, changes);

            session.Snapshot = Sample();
            main.Refresh();
            Assert.Empty(main.Alarms);
        }

        [Fact]
        public void Manual_ButtonDisabledWithReason_EnabledWhenAllowed_AndSendsCommand()
        {
            session.Snapshot = Sample();
            main.Refresh();

            ManualViewModel manual = main.Manual;
            Assert.Equal(new[] { "LL", "TM", "PM1", "PM2" }, manual.Modules.Select(module => module.Name));
            Assert.Equal("LL", manual.SelectedModule?.Name);
            Assert.False(manual.IsManual);

            DeviceViewModel gate = manual.Modules[0].Devices.Single(device => device.Name == "LL.VacGate");
            DeviceActionViewModel open = gate.Actions.Single(action => action.Label == "Open");
            Assert.False(open.Command.CanExecute(null));
            Assert.Equal("Manual 모드 아님", open.BlockedReason);
            Assert.Equal("Manual 모드 아님", gate.BlockedSummary);        // 두 버튼의 이유가 같으면 한 번만

            open.Command.Execute(null);
            Assert.Empty(session.DeviceCommands);                       // 꺼진 버튼은 보내지 않는다

            // Manual 모드: Close는 허용, Open은 인터락
            session.Snapshot = Sample(manual: true);
            main.Refresh();
            Assert.True(manual.IsManual);
            Assert.False(open.Command.CanExecute(null));
            Assert.Equal("Open: TM 진공 아님", gate.BlockedSummary);

            DeviceActionViewModel close = gate.Actions.Single(action => action.Label == "Close");
            Assert.True(close.Command.CanExecute(null));
            close.Command.Execute(null);
            Assert.Equal(new DeviceCommand("LL.VacGate", DeviceAction.Close), Assert.Single(session.DeviceCommands));
        }

        [Fact]
        public void Manual_HeaterOn_SendsEnteredTarget_AndModeButtonsFollowMode()
        {
            session.Snapshot = Sample(manual: true);
            main.Refresh();
            ManualViewModel manual = main.Manual;

            manual.HeaterTarget = 150;
            DeviceViewModel heater = manual.Modules[2].Devices.Single(device => device.Name == "PM1.Heater");
            heater.Actions.Single(action => action.Label == "On").Command.Execute(null);
            Assert.Equal(new DeviceCommand("PM1.Heater", DeviceAction.On, Target: 150), Assert.Single(session.DeviceCommands));

            // Z축 "슬롯으로"는 입력한 슬롯 번호를 실어 보낸다
            session.DeviceCommands.Clear();
            manual.LiftSlot = 7;
            DeviceViewModel lift = manual.Modules[0].Devices.Single(device => device.Name == "LL.Lift");
            lift.Actions.Single(action => action.Label == "MoveToSlot").Command.Execute(null);
            Assert.Equal(new DeviceCommand("LL.Lift", DeviceAction.MoveToSlot, Target: 7), Assert.Single(session.DeviceCommands));

            // 모드 전환은 메인 창 상단바: 지금 모드의 반대쪽만 누를 수 있다
            Assert.True(main.IsManual);
            Assert.False(main.ToManualCommand.CanExecute(null));
            Assert.True(main.ToAutoCommand.CanExecute(null));
            main.ToAutoCommand.Execute(null);
            Assert.Equal(new[] { OperationMode.Auto }, session.ModeChanges);
        }

        // 로봇은 방향과 뻗음만 정한다: 목적지가 있으면 그쪽을 보고, 동작 중에만 뻗고, 목적지가 없어지면 마지막 방향을 유지한다
        [Fact]
        public void Robot_FacesTarget_ExtendsWhileMoving_KeepsFacingWhenReady()
        {
            ClusterSnapshot Robot(RobotState state, string? target, bool hasWafer, int? waferId)
            {
                ClusterSnapshot sample = Sample();
                return sample with
                {
                    Transfer = sample.Transfer with
                    {
                        Module = sample.Transfer.Module with { WaferId = waferId, WaferState = waferId is null ? null : WaferState.Unprocessed },
                        Robot = state, RobotTarget = target, RobotHasWafer = hasWafer
                    }
                };
            }

            RobotViewModel robot = main.Overview.Robot;

            session.Snapshot = Robot(RobotState.Ready, null, false, null);
            main.Refresh();
            Assert.Equal("LL", robot.Facing);                           // 처음에는 홈 방향(LL)
            Assert.False(robot.IsExtended);

            session.Snapshot = Robot(RobotState.Moving, "PM1", false, null);   // PM1에서 Pick 중
            main.Refresh();
            Assert.Equal("PM1", robot.Facing);
            Assert.True(robot.IsExtended);
            Assert.Equal("Moving → PM1", robot.StatusText);

            session.Snapshot = Robot(RobotState.Ready, null, true, 2);  // 집고 나서 접음
            main.Refresh();
            Assert.Equal("PM1", robot.Facing);                          // 방향 유지
            Assert.False(robot.IsExtended);
            Assert.True(robot.HasWafer);
            Assert.Equal("W2", robot.WaferText);
            Assert.False(main.Overview.Transfer.HasWafer);              // 로봇 위 웨이퍼는 로봇이 그린다

            session.Snapshot = Robot(RobotState.Homing, null, false, null);
            main.Refresh();
            Assert.Equal("LL", robot.Facing);                           // 홈 동작은 홈 방향으로
        }

        // 랏 조작: 버튼은 장비가 알려 준 가능 여부를 따르고, 시작은 고른 Lot 레시피 이름을 보낸다
        [Fact]
        public void LotCommands_FollowSnapshot_AndStartSendsSelectedRecipe()
        {
            Assert.Equal(new[] { "Demo-Lot" }, main.LotRecipeNames);
            Assert.Equal("Demo-Lot", main.SelectedLotRecipe);           // 처음에는 첫 번째가 골라져 있다

            ClusterSnapshot idle = Sample() with { Tool = new ToolSnapshot(OperationState.Idle, "랏 투입 대기", null, false, false, true, "") };

            session.Snapshot = idle with { Lot = Lot(LotState.None) with { CanLoad = true } };
            main.Refresh();
            Assert.Equal("없음", main.LotText);
            Assert.Equal("카세트를 넣고 [투입]", main.GuideText);
            Assert.True(main.LoadLotCommand.CanExecute(null));
            Assert.False(main.StartLotCommand.CanExecute(null));
            Assert.False(main.UnloadLotCommand.CanExecute(null));
            main.LoadLotCommand.Execute(null);

            session.Snapshot = idle with { Lot = Lot(LotState.Loaded) with { CanStart = true, LoadBlocked = "카세트가 이미 있음" } };
            main.Refresh();
            Assert.Equal("Lot 레시피를 고르고 [시작]", main.GuideText);
            Assert.Equal("카세트가 이미 있음", main.LoadBlocked);
            Assert.False(main.LoadLotCommand.CanExecute(null));
            Assert.True(main.StartLotCommand.CanExecute(null));

            main.SelectedLotRecipe = null;
            Assert.False(main.StartLotCommand.CanExecute(null));        // 레시피를 고르지 않으면 시작할 수 없다
            main.SelectedLotRecipe = "Demo-Lot";
            main.StartLotCommand.Execute(null);

            session.Snapshot = idle with { Lot = Lot(LotState.Completed) with { CanUnload = true } };
            main.Refresh();
            Assert.Equal("랏 완료. 카세트를 꺼내고 [배출]", main.GuideText);
            main.UnloadLotCommand.Execute(null);

            Assert.Equal(new[] { "Load", "Start Demo-Lot", "Unload" }, session.LotCommands);
        }

        // 중단된 랏: 안내가 회수 절차를 알려 주고, 데이터 리셋은 한 번 더 물은 뒤에만 실행한다
        [Fact]
        public void AbortedLot_GuideExplainsRecovery_ResetAsksBeforeRunning()
        {
            FakePrompt prompt = new();
            MainViewModel vm = new MainViewModel(session, recipes, lotRecipes, queries, now: () => time, prompt: prompt);
            LotSnapshot aborted = Lot(LotState.Running) with { Recovering = true, CanReset = true };

            session.Snapshot = Sample() with
            {
                Tool = new ToolSnapshot(OperationState.Aborted, null, "PM1.Heater: 승온 시간 초과", false, false, false, ""),
                Lot = aborted
            };
            vm.Refresh();
            Assert.Equal("원인을 조치한 뒤 Fault 해제 → Home → Run (웨이퍼를 자동 회수하고 랏을 끝냅니다)", vm.GuideText);

            session.Snapshot = session.Snapshot with { Tool = new ToolSnapshot(OperationState.Homed, null, null, false, true, false, "") };
            vm.Refresh();
            Assert.Equal("Run을 누르면 웨이퍼를 회수하고 랏을 끝냅니다", vm.GuideText);

            session.Snapshot = session.Snapshot with { Tool = new ToolSnapshot(OperationState.Running, "이송 완료 대기", null, false, false, true, "") };
            vm.Refresh();
            Assert.Equal("웨이퍼 회수 중 (끝나면 배출 대기)", vm.GuideText);
            Assert.Equal("회수 중", vm.Overview.LotStateText);

            // 데이터 리셋: 아니오를 누르면 아무 일도 없다
            Assert.True(vm.ResetLotCommand.CanExecute(null));
            prompt.Answer = false;
            vm.ResetLotCommand.Execute(null);
            Assert.Equal(1, prompt.Asked);
            Assert.Empty(session.LotCommands);

            prompt.Answer = true;
            vm.ResetLotCommand.Execute(null);
            Assert.Equal(new[] { "Reset" }, session.LotCommands);

            session.Snapshot = session.Snapshot with { Lot = Lot(LotState.None) with { ResetBlocked = "지울 랏·웨이퍼 데이터 없음" } };
            vm.Refresh();
            Assert.False(vm.ResetLotCommand.CanExecute(null));
            Assert.Equal("지울 랏·웨이퍼 데이터 없음", vm.ResetBlocked);
        }

        [Fact]
        public void Guide_FollowsStartupSequence()
        {
            ClusterSnapshot With(OperationState state, bool canRun = false, string runBlocked = "") =>
                Sample() with { Tool = new ToolSnapshot(state, null, null, false, canRun, false, runBlocked) };

            session.Snapshot = Sample() with { Connected = false };
            main.Refresh();
            Assert.Equal("장비 연결을 기다리는 중", main.GuideText);

            session.Snapshot = With(OperationState.Aborted);
            main.Refresh();
            Assert.Equal("Home을 누르세요", main.GuideText);

            session.Snapshot = With(OperationState.Homed, canRun: true);
            main.Refresh();
            Assert.Equal("Run을 누르면 자동 운전을 시작합니다", main.GuideText);

            session.Snapshot = With(OperationState.Homed, runBlocked: "TM.Robot 암에 웨이퍼 있음");
            main.Refresh();
            Assert.Equal("Run 불가: TM.Robot 암에 웨이퍼 있음", main.GuideText);
            Assert.Equal("TM.Robot 암에 웨이퍼 있음", main.RunBlocked);

            session.Snapshot = Sample(manual: true);
            main.Refresh();
            Assert.StartsWith("Manual 모드", main.GuideText);
        }

        // Process 레시피: 검증에 걸리면 저장하지 않고, 통과하면 새 버전으로 쌓는다
        [Fact]
        public void Recipe_ProcessSave_ValidatesAndAddsVersion()
        {
            RecipeViewModel recipe = main.Recipe;
            main.SelectedTab = 3;                                       // 레시피 탭을 열면 목록을 읽는다
            Assert.Equal(new[] { "Demo" }, recipe.ProcessNames);
            Assert.Equal("Demo", recipe.SelectedProcess);
            Assert.Equal(200, recipe.Temperature);
            ProcessStepRowViewModel step = Assert.Single(recipe.ProcessSteps);
            Assert.Equal(new[] { true, false, true }, step.Gases.Select(gas => gas.IsOpen));
            Assert.Equal("저장된 최신 v1", recipe.ProcessVersionText);

            recipe.SaveProcessCommand.Execute(null);
            Assert.Equal("바뀐 내용이 없습니다 (v1과 같음)", recipe.ProcessMessage);
            Assert.Single(recipes.GetVersions("Demo"));

            recipe.Temperature = 999;
            step.Seconds = 0;
            recipe.SaveProcessCommand.Execute(null);
            Assert.True(recipe.ProcessHasError);
            Assert.Contains("온도는 0 초과 400 ℃ 이하", recipe.ProcessMessage);
            Assert.Contains("스텝 1: 시간은 0초 초과", recipe.ProcessMessage);
            Assert.Single(recipes.GetVersions("Demo"));                 // 저장되지 않았다

            // 스텝을 고치고, 하나 더 넣고, 순서를 바꾼다
            recipe.Temperature = 250;
            step.Seconds = 8;
            step.Gases[1].IsOpen = true;
            recipe.AddStepCommand.Execute(null);
            ProcessStepRowViewModel added = recipe.ProcessSteps[1];
            Assert.Equal((2, 8.0), (added.Number, added.Seconds));     // 시간은 앞 스텝 값을 물려받고 가스는 전부 닫힘
            added.Seconds = 3;
            added.Gases[2].IsOpen = true;
            added.MoveUpCommand.Execute(null);
            Assert.Equal(new[] { 1, 2 }, recipe.ProcessSteps.Select(row => row.Number));
            Assert.Same(added, recipe.ProcessSteps[0]);
            Assert.Equal("2스텝 · 합 11초", recipe.ProcessTotalText);

            recipe.SaveProcessCommand.Execute(null);
            Assert.False(recipe.ProcessHasError);
            Assert.StartsWith("저장: Demo v2", recipe.ProcessMessage);

            ProcessRecipe saved = recipes.GetLatest("Demo")!;
            Assert.Equal((250, "--O 3초 → OOO 8초", 2), (saved.Temperature, saved.StepsText, saved.Version));

            // 스텝을 다 지우면 저장되지 않는다
            recipe.ProcessSteps[0].RemoveCommand.Execute(null);
            recipe.ProcessSteps[0].RemoveCommand.Execute(null);
            recipe.SaveProcessCommand.Execute(null);
            Assert.Contains("스텝이 없음", recipe.ProcessMessage);
            Assert.Equal(2, recipes.GetVersions("Demo").Count);
            recipe.SelectedProcess = null;
            recipe.SelectedProcess = "Demo";
            Assert.Equal(200, recipes.Get("Demo", 1)!.Temperature);     // 지난 버전은 그대로
            Assert.Equal(2, recipe.ProcessVersions.Count);
            Assert.StartsWith("v2", recipe.ProcessVersions[0]);         // 최신부터

            // 다른 이름으로 저장하면 새 레시피가 된다
            recipe.ProcessName = "Hot";
            recipe.SaveProcessCommand.Execute(null);
            Assert.Equal(new[] { "Demo", "Hot" }, recipe.ProcessNames);
            Assert.Equal("Hot", recipe.SelectedProcess);
            Assert.Equal(1, recipes.GetLatest("Hot")!.Version);
        }

        // 공정 진행 화면: 랏의 슬롯별 위치·상태와, 챔버가 돌리는 레시피의 현재 스텝·시간을 보여 준다
        [Fact]
        public void Progress_ShowsLotSlotsAndChamberStepTimes()
        {
            ProcessRecipe ald = new ProcessRecipe("ALD", Temperature: 200,
                Steps: new[]
                {
                    new ProcessStep(new[] { true, false, false }, TimeSpan.FromSeconds(1)),
                    new ProcessStep(new[] { false, false, true }, TimeSpan.FromSeconds(1.5)),
                    new ProcessStep(new[] { true, false, true }, TimeSpan.FromSeconds(2))
                },
                RampTimeout: TimeSpan.FromSeconds(15), Version: 3);

            ClusterSnapshot sample = Sample();
            DateTimeOffset startedAt = new(2026, 1, 1, 9, 29, 0, TimeSpan.Zero);
            session.Snapshot = sample with
            {
                Lot = Lot(LotState.Running,
                          new SlotSnapshot(1, true, true, WaferState.Processed, "ALD v3", "자동", "PM2"),
                          new SlotSnapshot(2, true, false, WaferState.Processing, "ALD v3", "PM1"),
                          new SlotSnapshot(3, false, false, WaferState.Unprocessed, "", "")) with { StartedAt = startedAt, Elapsed = TimeSpan.FromSeconds(65) },
                Chambers = new[]
                {
                    sample.Chambers[0] with
                    {
                        Temperature = 199.5,
                        Progress = new ProcessProgress(ald, 2, ProcessPhase.Holding, 2, TimeSpan.FromSeconds(0.6), TimeSpan.FromSeconds(4.2))
                    },
                    sample.Chambers[1]
                }
            };
            main.Refresh();
            ProgressViewModel progress = main.Progress;

            Assert.Equal(("LOT-T", "진행 중", "Demo-Lot v2", "1분 05초", "완료 1 / 2"),
                         (progress.LotIdText, progress.LotStateText, progress.LotRecipeText, progress.ElapsedText, progress.ProgressText));
            Assert.Equal(startedAt.ToLocalTime().ToString("HH:mm:ss"), progress.StartedText);
            Assert.Equal(new[] { 1, 2, 3 }, progress.Slots.Select(row => row.Number));
            LotRunRowViewModel first = progress.Slots[0];
            Assert.Equal(("완료", "ALD v3", "자동", "PM2", "카세트", false), (first.StateText, first.RecipeText, first.ChamberText, first.ProcessedByText, first.LocationText, first.IsOut));
            LotRunRowViewModel second = progress.Slots[1];
            Assert.Equal(("공정 중", "PM1", "PM1", true), (second.StateText, second.ChamberText, second.LocationText, second.IsOut));      // Sample의 PM1에 2번 웨이퍼가 있다
            Assert.Equal((false, "", ""), (progress.Slots[2].HasWafer, progress.Slots[2].StateText, progress.Slots[2].LocationText));

            ChamberRunViewModel pm1 = progress.Chambers[0];
            Assert.Equal(("PM1", "공정 중", "W2", "ALD v3", "199.5 / 200 ℃"), (pm1.Name, pm1.StatusText, pm1.WaferText, pm1.RecipeText, pm1.TemperatureText));
            Assert.Equal(("스텝 2 / 3 유지", "0.6 / 1.5 초", "4.2초", "2.9초"), (pm1.PhaseText, pm1.StepTimeText, pm1.ElapsedText, pm1.RemainingText));
            Assert.Equal(0.4, pm1.StepFraction, 3);
            Assert.Equal(new[] { "Gas1", "Gas3", "Gas1 + Gas3" }, pm1.Steps.Select(row => row.GasText));
            Assert.Equal(new[] { "1.0", "1.5", "2.0" }, pm1.Steps.Select(row => row.SecondsText));
            Assert.Equal(new[] { "완료", "진행", "" }, pm1.Steps.Select(row => row.StatusText));
            Assert.Equal(new[] { "1.0", "0.6", "" }, pm1.Steps.Select(row => row.ElapsedText));
            Assert.Equal(new[] { false, true, false }, pm1.Steps.Select(row => row.IsCurrent));

            ChamberRunViewModel pm2 = progress.Chambers[1];
            Assert.Equal(("PM2", "공정 없음", "-", "-"), (pm2.Name, pm2.StatusText, pm2.RecipeText, pm2.PhaseText));
            Assert.Empty(pm2.Steps);

            // 끝난 공정은 걸린 시간과 함께 끝난 모습으로 남는다
            session.Snapshot = session.Snapshot with
            {
                Chambers = new[]
                {
                    session.Snapshot.Chambers[0] with { Progress = new ProcessProgress(ald, 2, ProcessPhase.Done, 3, TimeSpan.Zero, TimeSpan.FromSeconds(8.4)) },
                    sample.Chambers[1]
                }
            };
            StepRunRowViewModel kept = pm1.Steps[0];
            main.Refresh();
            Assert.Same(kept, pm1.Steps[0]);                            // 같은 레시피면 줄을 다시 만들지 않는다
            Assert.Equal(("완료", "완료", "-", "8.4초", "-"), (pm1.StatusText, pm1.PhaseText, pm1.StepTimeText, pm1.ElapsedText, pm1.RemainingText));
            Assert.All(pm1.Steps, row => Assert.True(row.IsDone));

            // 랏이 없을 때
            session.Snapshot = Sample();
            main.Refresh();
            Assert.Equal(("-", "투입 대기", "-", "-", "-", "-"),
                         (progress.LotIdText, progress.LotStateText, progress.LotRecipeText, progress.StartedText, progress.ElapsedText, progress.ProgressText));
            Assert.Equal("공정 없음", pm1.StatusText);
        }

        // 레시피 삭제: 쓰이고 있으면 막고, 지우기 전에 한 번 더 묻고, 지우면 목록과 상단 선택에서 사라진다
        [Fact]
        public void Recipe_Delete_BlockedWhileUsed_AsksFirst_ThenRemovesFromLists()
        {
            FakePrompt prompt = new();
            MainViewModel vm = new MainViewModel(session, recipes, lotRecipes, queries, now: () => time, prompt: prompt);
            RecipeViewModel recipe = vm.Recipe;
            session.Snapshot = Sample();
            vm.Refresh();
            vm.SelectedTab = 3;
            Assert.Equal(("Demo", "Demo-Lot"), (recipe.SelectedProcess, recipe.SelectedLot));

            // Lot 레시피가 쓰는 Process 레시피는 지울 수 없다(묻지도 않는다)
            recipe.DeleteProcessCommand.Execute(null);
            Assert.True(recipe.ProcessHasError);
            Assert.Equal("삭제 안 됨: Lot 레시피 Demo-Lot에서 사용 중", recipe.ProcessMessage);
            Assert.Equal(0, prompt.Asked);

            // 시작해서 배출하지 않은 랏이 쓰는 Lot 레시피는 지울 수 없다
            session.Snapshot = Sample() with { Lot = Lot(LotState.Running) with { RecipeVersion = 1 } };
            vm.Refresh();
            recipe.DeleteLotCommand.Execute(null);
            Assert.True(recipe.LotHasError);
            Assert.StartsWith("삭제 안 됨: 진행 중인 랏이 사용 중", recipe.LotMessage);
            Assert.Equal(0, prompt.Asked);

            // 랏을 배출한 뒤: 아니오를 누르면 그대로다
            session.Snapshot = Sample();
            vm.Refresh();
            recipe.DeleteLotCommand.Execute(null);
            Assert.Equal(1, prompt.Asked);
            Assert.Equal(new[] { "Demo-Lot" }, recipe.LotNames);

            // 예를 누르면 지워지고 상단의 Lot 레시피 목록에서도 빠진다. 남은 레시피가 없으면 빈 새 레시피 화면이 된다
            prompt.Answer = true;
            recipe.DeleteLotCommand.Execute(null);
            Assert.False(recipe.LotHasError);
            Assert.StartsWith("삭제: Demo-Lot", recipe.LotMessage);
            Assert.Empty(recipe.LotNames);
            Assert.Null(recipe.SelectedLot);
            Assert.Equal(("", "새 레시피"), (recipe.LotName, recipe.LotVersionText));
            Assert.False(recipe.DeleteLotCommand.CanExecute(null));            // 고른 것이 없으면 버튼이 꺼진다
            Assert.Empty(vm.LotRecipeNames);
            Assert.Null(vm.SelectedLotRecipe);
            Assert.Null(lotRecipes.GetLatest("Demo-Lot"));

            // 이제 쓰는 곳이 없으니 Process 레시피도 지울 수 있다
            recipe.DeleteProcessCommand.Execute(null);
            Assert.False(recipe.ProcessHasError);
            Assert.StartsWith("삭제: Demo", recipe.ProcessMessage);
            Assert.Empty(recipe.ProcessNames);
            Assert.Null(recipe.BulkProcess);
            Assert.False(recipe.DeleteProcessCommand.CanExecute(null));

            // 같은 이름으로 다시 저장하면 되살아난다
            recipe.ProcessName = "Demo";
            recipe.ProcessSteps[0].Gases[0].IsOpen = true;
            recipe.SaveProcessCommand.Execute(null);
            Assert.StartsWith("저장: Demo v2", recipe.ProcessMessage);
            Assert.Equal(new[] { "Demo" }, recipe.ProcessNames);
            Assert.True(recipe.DeleteProcessCommand.CanExecute(null));
        }

        // 진행 중인 랏이 쓰는 Process 레시피는, Lot 레시피의 최신 버전이 더는 쓰지 않아도 지울 수 없다
        [Fact]
        public void Recipe_DeleteProcess_BlockedWhileRunningLotUsesIt()
        {
            recipes.SaveNewVersion(TestLots.Process("Hot"));
            lotRecipes.SaveNewVersion(new LotRecipe("Demo-Lot", new[] { new LotSlot(1, "Hot") }));    // v2는 Hot만 쓴다. 랏은 v1(Demo)로 도는 중
            session.Snapshot = Sample() with { Lot = Lot(LotState.Running) with { RecipeVersion = 1 } };
            main.Refresh();
            main.SelectedTab = 3;

            main.Recipe.SelectedProcess = "Demo";
            main.Recipe.DeleteProcessCommand.Execute(null);
            Assert.StartsWith("삭제 안 됨: 진행 중인 랏이 사용 중", main.Recipe.ProcessMessage);
            Assert.NotNull(recipes.GetLatest("Demo"));

            session.Snapshot = Sample();                                // 랏 배출 뒤
            main.Refresh();
            main.Recipe.DeleteProcessCommand.Execute(null);
            Assert.Equal(new[] { "Hot" }, main.Recipe.ProcessNames);
            Assert.Equal("Hot", main.Recipe.SelectedProcess);           // 남은 첫 번째 레시피를 보여 준다
        }

        // Lot 레시피: 슬롯별 웨이퍼·Process 레시피·챔버를 고쳐 검증하고 저장하면 상단 목록에도 나타난다
        [Fact]
        public void Recipe_LotSave_ValidatesSlots_AndUpdatesTopBarList()
        {
            RecipeViewModel recipe = main.Recipe;
            main.SelectedTab = 3;
            Assert.Equal("Demo-Lot", recipe.SelectedLot);
            Assert.Equal(new[] { 1, 2, 3, 4, 5 }, recipe.LotSlots.Select(row => row.Number));       // 카세트 슬롯 수만큼
            Assert.Equal(new[] { true, true, false, false, false }, recipe.LotSlots.Select(row => row.HasWafer));
            Assert.Equal(new[] { "자동", "PM1", "PM2" }, recipe.ChamberChoices);

            // 새 레시피: 전체 채우기 → 3번은 PM2 지정, 5번은 비움
            recipe.NewLotCommand.Execute(null);
            recipe.LotName = "Half";
            recipe.BulkProcess = "Demo";
            recipe.FillAllCommand.Execute(null);
            recipe.LotSlots[2].Chamber = "PM2";
            recipe.LotSlots[4].HasWafer = false;
            recipe.LotSlots[3].ProcessRecipe = "Nope";

            recipe.SaveLotCommand.Execute(null);
            Assert.True(recipe.LotHasError);
            Assert.Contains("슬롯 4: Process 레시피 'Nope' 없음", recipe.LotMessage);
            Assert.Null(lotRecipes.GetLatest("Half"));

            recipe.LotSlots[3].ProcessRecipe = "Demo";
            recipe.CheckLotCommand.Execute(null);
            Assert.Equal("검증 통과: 웨이퍼 4매", recipe.LotMessage);
            Assert.Null(lotRecipes.GetLatest("Half"));                  // 검증만 하고 저장은 안 한다

            recipe.SaveLotCommand.Execute(null);
            LotRecipe saved = lotRecipes.GetLatest("Half")!;
            Assert.Equal(1, saved.Version);
            Assert.Equal(new[] { new LotSlot(1, "Demo"), new LotSlot(2, "Demo"), new LotSlot(3, "Demo", "PM2"), new LotSlot(4, "Demo") }, saved.Slots);
            Assert.Equal("Half", recipe.SelectedLot);
            Assert.Equal(new[] { "Demo-Lot", "Half" }, main.LotRecipeNames);    // 상단 선택 목록에도 바로 보인다
            Assert.Equal("Demo-Lot", main.SelectedLotRecipe);                   // 고른 것은 바뀌지 않는다

            // 웨이퍼를 뺀 슬롯은 고른 값이 지워져 빈 칸이 되고, 다시 넣으면 첫 번째 레시피와 자동 챔버에서 시작한다
            LotSlotRowViewModel third = recipe.LotSlots[2];
            Assert.Equal(("Demo", "PM2"), (third.ProcessRecipe, third.Chamber));
            third.HasWafer = false;
            Assert.Equal((null, null), (third.ProcessRecipe, third.Chamber));
            third.HasWafer = true;
            Assert.Equal(("Demo", "자동"), (third.ProcessRecipe, third.Chamber));
            Assert.Equal((null, null), (recipe.LotSlots[4].ProcessRecipe, recipe.LotSlots[4].Chamber));     // 처음부터 빈 슬롯

            recipe.ClearAllCommand.Execute(null);
            Assert.All(recipe.LotSlots, row => Assert.Equal((null, null), (row.ProcessRecipe, row.Chamber)));
            recipe.SaveLotCommand.Execute(null);
            Assert.Contains("웨이퍼가 있는 슬롯이 없음", recipe.LotMessage);
            Assert.Equal(1, lotRecipes.GetLatest("Half")!.Version);
        }

        // 알람·이력: 읽어 온 것을 표의 줄로 바꾸고, 심각도는 읽어 온 것을 걸러 보여 주기만 한다
        [Fact]
        public async Task History_LoadsOnOpen_FiltersSeverityWithoutQueryingAgain()
        {
            queries.Alarms.Add(new Alarm(Guid.NewGuid(), "RemoteFault.LinkDown", "TCP", AlarmSeverity.Fatal, "장비와 통신 단절", Now.AddMinutes(-5))
                               { ClearedAt = Now.AddMinutes(-4) });
            queries.Alarms.Add(new Alarm(Guid.NewGuid(), "ValveFault.OpenTimeout", "PM2.Gate", AlarmSeverity.Alarm, "응답 없음", Now.AddMinutes(-2)));
            queries.Lots.Add(new LotRecord("LOT-1", "Demo-Lot", 1, 10, 9, Now.AddMinutes(-30), Now.AddMinutes(-10), LotResult.Aborted));
            queries.Wafers.Add(new WaferHistoryEntry("LOT-1", 3, "PM1", Now.AddMinutes(-20), Now.AddMinutes(-19), WaferResult.Processed,
                                                     TestLots.Process("Demo", holdSeconds: 5, version: 2)));

            HistoryViewModel history = main.History;
            await history.LoadAsync();

            Assert.Equal(1, queries.Calls);
            Assert.Equal(new[] { "TCP", "PM2.Gate" }, history.Alarms.Select(row => row.Source));
            Assert.Equal("활성", history.Alarms[1].Cleared);
            LotHistoryRow lot = Assert.Single(history.Lots);
            Assert.Equal(("LOT-1", "Demo-Lot v1", "9 / 10", "중단"), (lot.LotId, lot.Recipe, lot.Wafers, lot.ResultText));
            WaferHistoryRow wafer = Assert.Single(history.Wafers);
            Assert.Equal(("W3", "PM1", "Demo v2", "200 ℃ · O-O 5초", "완료"),
                         (wafer.Wafer, wafer.Chamber, wafer.Recipe, wafer.Condition, wafer.ResultText));
            Assert.Contains("알람 2건, 랏 1건, 웨이퍼 1건", history.StatusText);
            Assert.False(history.IsLoading);

            history.SelectedSeverity = "Fatal";
            Assert.Equal("TCP", Assert.Single(history.Alarms).Source);
            Assert.Equal(1, queries.Calls);                             // 다시 조회하지 않았다

            history.SelectedSeverity = HistoryViewModel.AllSeverities;
            Assert.Equal(2, history.Alarms.Count);
        }

        // 알람·이력 실시간 갱신: 탭이 열려 있는 동안 1초마다 다시 읽고, 달라진 줄만 고친다
        [Fact]
        public async Task History_RefreshesEverySecondWhileOpen_KeepsUnchangedRows()
        {
            queries.Alarms.Add(new Alarm(Guid.NewGuid(), "ValveFault.OpenTimeout", "PM2.Gate", AlarmSeverity.Alarm, "응답 없음", Now.AddMinutes(-2)));
            HistoryViewModel history = main.History;

            await history.RefreshIfDue();
            Assert.Equal(1, queries.Calls);
            AlarmHistoryRow first = Assert.Single(history.Alarms);

            await history.RefreshIfDue();                               // 1초가 지나지 않았다
            Assert.Equal(1, queries.Calls);

            time = Now.AddSeconds(1);
            queries.Alarms.Insert(0, new Alarm(Guid.NewGuid(), "RemoteFault.LinkDown", "TCP", AlarmSeverity.Fatal, "장비와 통신 단절", Now));
            await history.RefreshIfDue();
            Assert.Equal(2, queries.Calls);
            Assert.Equal(new[] { "TCP", "PM2.Gate" }, history.Alarms.Select(row => row.Source));
            Assert.Same(first, history.Alarms[1]);                      // 그대로인 줄은 새로 만들지 않았다

            time = Now.AddSeconds(10);
            session.Snapshot = Sample();
            main.Refresh();                                             // 다른 탭이 열려 있으면 읽지 않는다
            Assert.Equal(2, queries.Calls);
        }

        private static LotSnapshot Lot(LotState state, params SlotSnapshot[] slots) =>
            new LotSnapshot(state, state == LotState.None ? "" : "LOT-T",
                            state is LotState.Running or LotState.Completed ? "Demo-Lot" : "", state is LotState.Running or LotState.Completed ? 2 : 0,
                            slots.Length > 0 ? slots : new[] { new SlotSnapshot(1, false, false, WaferState.Unprocessed, "", "") },
                            CanLoad: false, LoadBlocked: "", CanStart: false, StartBlocked: "", CanUnload: false, UnloadBlocked: "");

        // 장비 한 벌의 스냅샷. manual이면 Manual 모드이고 인터락에 걸린 조작만 막혀 있다
        private static ClusterSnapshot Sample(bool manual = false)
        {
            string modeReason = manual ? "" : "Manual 모드 아님";

            DeviceActionSnapshot Act(string device, DeviceAction action, string interlock = "")
            {
                string reason = modeReason.Length > 0 ? modeReason : interlock;
                return new DeviceActionSnapshot(new DeviceCommand(device, action), action.ToString(), reason.Length == 0, reason);
            }

            DeviceSnapshot Valve(string name, string openInterlock = "") =>
                new DeviceSnapshot(name, DeviceKind.Valve, "Closed", null,
                                   new[] { Act(name, DeviceAction.Open, openInterlock), Act(name, DeviceAction.Close) });

            ModuleSnapshot Module(string name, double pressure, int? waferId, params DeviceSnapshot[] devices) =>
                new ModuleSnapshot(name, OperationState.Aborted, null, null, pressure,
                                   pressure <= 0.1 ? VacuumLevel.HighVacuum : VacuumLevel.Atmosphere,
                                   PumpState.Running,
                                   new GateSnapshot($"{name}.PumpValve", ValveState.Opened, false),
                                   new GateSnapshot($"{name}.Vent", ValveState.Closed, false),
                                   waferId, waferId is null ? null : WaferState.Processing, devices);

            ProcessChamberSnapshot Chamber(string name, int? waferId) =>
                new ProcessChamberSnapshot(
                    Module(name, 0.05, waferId, Valve($"{name}.Gate"),
                           new DeviceSnapshot($"{name}.Heater", DeviceKind.Heater, "Ramping", null,
                                              new[] { Act($"{name}.Heater", DeviceAction.On), Act($"{name}.Heater", DeviceAction.Off) })),
                    new GateSnapshot($"{name}.Gate", ValveState.Closed, false),
                    new[] { new GateSnapshot($"{name}.Gas1", ValveState.Opened, false), new GateSnapshot($"{name}.Gas2", ValveState.Closed, false) },
                    Temperature: 180, TargetTemperature: 200, HeaterState.Ramping, Processing: waferId is not null, ProcessCount: 0);

            return new ClusterSnapshot(
                Connected: true,
                Mode: manual ? OperationMode.Manual : OperationMode.Auto,
                Tool: new ToolSnapshot(OperationState.Aborted, null, null, false, false, false, ""),
                Lot: Lot(LotState.None),
                LoadLock: new LoadLockSnapshot(
                    Module("LL", 760, null, Valve("LL.AtmGate"), Valve("LL.VacGate", openInterlock: "TM 진공 아님"),
                           new DeviceSnapshot("LL.Lift", DeviceKind.Axis, "Ready 40.0 mm (슬롯 3)", null,
                                              new[] { Act("LL.Lift", DeviceAction.Home), Act("LL.Lift", DeviceAction.MoveToSlot) })),
                    new GateSnapshot("LL.AtmGate", ValveState.Closed, false),
                    new GateSnapshot("LL.VacGate", ValveState.Closed, false),
                    new LiftSnapshot(AxisState.Ready, 40, Slot: 3, AtLoadPosition: false, Faulted: false)),
                Transfer: new TransferSnapshot(
                    Module("TM", 0.05, null, new DeviceSnapshot("TM.Robot", DeviceKind.Robot, "Ready", null, Array.Empty<DeviceActionSnapshot>())),
                    RobotState.Ready, RobotHasWafer: false, RobotFaulted: false, RobotTarget: null),
                Chambers: new[] { Chamber("PM1", 2), Chamber("PM2", null) },
                Alarms: Array.Empty<Alarm>());
        }
        #endregion

        #region Test types
        // 가짜 장비 창구. 넣어 둔 스냅샷을 돌려주고, 받은 명령을 적어 둔다
        private sealed class FakePrompt : IUserPrompt
        {
            public bool Answer { get; set; }
            public int Asked { get; private set; }

            public bool Confirm(string title, string message)
            {
                Asked++;
                return Answer;
            }
        }

        private sealed class FakeSession : IClusterSession
        {
            public ClusterSnapshot Snapshot { get; set; } = null!;
            public CommandResult NextResult { get; set; } = new(true, "수락");
            public List<ToolCommand> ToolCommands { get; } = new();
            public List<DeviceCommand> DeviceCommands { get; } = new();
            public List<OperationMode> ModeChanges { get; } = new();
            public List<string> LotCommands { get; } = new();
            public ToolLayout Layout { get; } = new ToolLayout(5, new[] { new ChamberLayout("PM1", 3), new ChamberLayout("PM2", 3) });

            public ClusterSnapshot Read() => Snapshot;

            public CommandResult Execute(ToolCommand command)
            {
                ToolCommands.Add(command);
                return NextResult;
            }

            public CommandResult Execute(DeviceCommand command)
            {
                DeviceCommands.Add(command);
                return NextResult;
            }

            public CommandResult ChangeMode(OperationMode mode)
            {
                ModeChanges.Add(mode);
                return NextResult;
            }

            public CommandResult ResetLotData()
            {
                LotCommands.Add("Reset");
                return NextResult;
            }

            public CommandResult LoadLot()
            {
                LotCommands.Add("Load");
                return NextResult;
            }

            public CommandResult StartLot(string lotRecipe)
            {
                LotCommands.Add($"Start {lotRecipe}");
                return NextResult;
            }

            public CommandResult UnloadLot()
            {
                LotCommands.Add("Unload");
                return NextResult;
            }
        }
        #endregion
    }
}
