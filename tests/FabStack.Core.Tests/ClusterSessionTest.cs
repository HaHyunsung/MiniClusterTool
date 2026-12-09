using System;
using System.Collections.Generic;
using System.Linq;
using FabStack.Cluster;
using FabStack.Cluster.App;
using FabStack.Core;

namespace FabStack.Core.Tests
{
    // 화면이 쓰는 창구(ClusterSession)를 모의 장치로 조립한 장비에 붙여 검증한다.
    // 스냅샷 내용, 운전 명령, 수동 조작의 허용 여부와 막힌 이유
    public class ClusterSessionTest
    {
        #region Fields
        private static readonly TimeSpan Scan = TimeSpan.FromMilliseconds(10);

        private readonly FakeClock clock = new();
        private readonly FakeScanCycle scanCycle;
        private readonly SimCluster sim;
        private readonly ModeSelector mode = new(OperationMode.Auto);
        private readonly ClusterTool tool;
        private readonly MemoryRecipes recipes = new();
        private readonly MemoryLotRecipes lotRecipes = new();
        private readonly ClusterSession session;
        #endregion

        #region Constructor
        public ClusterSessionTest()
        {
            scanCycle = new FakeScanCycle(clock, Scan);
            sim = new SimCluster(SimTimings.Demo, chamberCount: 2, clock, scanCycle);
            ClusterSettings settings = new ClusterSettings(
                Setpoints: new VacuumSetpoints(VacuumLimit: 0.1, AtmosphereLimit: 750,
                                               PumpDownTimeout: TimeSpan.FromSeconds(10), VentTimeout: TimeSpan.FromSeconds(10)),
                ModuleTimeouts: new TransitionTimeouts(Aborting: TimeSpan.FromSeconds(5)),
                ToolTimeouts: new TransitionTimeouts(Aborting: TimeSpan.FromSeconds(10)),
                SlotCount: 3);
            tool = ClusterBuilder.Build(sim.Devices, settings, mode, clock, scanCycle);
            AlarmManager alarms = new AlarmManager(new IFaultSource[] { tool }, _ => AlarmSeverity.Alarm, null, clock, scanCycle);

            recipes.SaveNewVersion(TestLots.Process("Test", holdSeconds: 1));
            lotRecipes.SaveNewVersion(new LotRecipe("Full", new[] { new LotSlot(1, "Test"), new LotSlot(2, "Test", "PM2"), new LotSlot(3, "Test") }));
            session = new ClusterSession(tool, mode, alarms, connected: () => true, new DirectInvoker(), lotRecipes, recipes,
                                         now: () => new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));
        }
        #endregion

        #region Methods
        private void RunUntil(Func<bool> condition, TimeSpan max)
        {
            TimeSpan elapsed = TimeSpan.Zero;
            while (!condition() && elapsed < max)
            {
                scanCycle.RunScans(Scan);
                elapsed += Scan;
            }
            Assert.True(condition(), $"조건 미충족. Tool={tool.State}/{tool.CurrentStep?.Name}, Fault={tool.Fault}");
        }

        private void AbortAndWait()
        {
            Assert.True(session.Execute(ToolCommand.Abort).Accepted);
            RunUntil(() => tool.State == OperationState.Aborted, TimeSpan.FromSeconds(10));
        }

        // 기동 → LL 문이 열리면 투입 → "Full" 레시피로 시작
        private void StartLot()
        {
            AbortAndWait();
            Assert.True(session.Execute(ToolCommand.Home).Accepted);
            RunUntil(() => tool.State == OperationState.Homed, TimeSpan.FromSeconds(30));
            Assert.True(session.Execute(ToolCommand.Run).Accepted);
            RunUntil(() => session.Read().Lot.CanLoad, TimeSpan.FromSeconds(60));
            Assert.True(session.LoadLot().Accepted);
            Assert.True(session.StartLot("Full").Accepted);
        }

        private DeviceActionSnapshot ActionOf(string module, string device, DeviceAction action, string? station = null)
        {
            ClusterSnapshot snapshot = session.Read();
            ModuleSnapshot found = new[] { snapshot.LoadLock.Module, snapshot.Transfer.Module }
                .Concat(snapshot.Chambers.Select(chamber => chamber.Module))
                .Single(m => m.Name == module);
            return found.Devices.Single(d => d.Name == device).Actions
                        .Single(a => a.Command.Action == action && a.Command.Station == station);
        }

        [Fact]
        public void Read_ListsModulesDevicesAndCassette()
        {
            ClusterSnapshot snapshot = session.Read();

            Assert.True(snapshot.Connected);
            Assert.Equal(OperationMode.Auto, snapshot.Mode);
            Assert.Equal(LotState.None, snapshot.Lot.State);            // 카세트가 없어도 슬롯 수만큼 빈 칸이 나온다
            Assert.Equal("", snapshot.Lot.LotId);
            Assert.Equal(new[] { 1, 2, 3 }, snapshot.Lot.Slots.Select(slot => slot.Number));
            Assert.All(snapshot.Lot.Slots, slot => Assert.False(slot.HasWafer));
            Assert.False(snapshot.Lot.CanLoad);
            Assert.Equal("LL 대기측 문 닫힘", snapshot.Lot.LoadBlocked);
            Assert.Equal(new ToolLayout(3, new[] { new ChamberLayout("PM1", 3), new ChamberLayout("PM2", 3) }).Chambers, session.Layout.Chambers);

            Assert.Equal(new[] { "LL.AtmGate", "LL.VacGate", "LL.Elevator", "LL.Pump", "LL.PumpValve", "LL.Vent", "LL.Pressure" },
                         snapshot.LoadLock.Module.Devices.Select(device => device.Name));
            Assert.Equal("TM.Robot", snapshot.Transfer.Module.Devices[0].Name);
            Assert.Equal(new[] { "PM1", "PM2" }, snapshot.Chambers.Select(chamber => chamber.Module.Name));
            Assert.Contains(snapshot.Chambers[0].Module.Devices, device => device.Name == "PM1.Heater");
            Assert.Equal(760, snapshot.LoadLock.Module.Pressure);
            Assert.Equal(VacuumLevel.Atmosphere, snapshot.LoadLock.Module.Vacuum);
            Assert.Equal(3, snapshot.Chambers[0].GasValves.Count);
        }

        [Fact]
        public void ToolCommands_CanFlagsFollowStateMachine()
        {
            Assert.False(session.Read().Tool.CanHome);                  // 전원 직후(None)에는 Abort만 받는다
            Assert.False(session.Execute(ToolCommand.Home).Accepted);

            AbortAndWait();
            Assert.True(session.Read().Tool.CanHome);
            Assert.False(session.Read().Tool.CanRun);

            Assert.True(session.Execute(ToolCommand.Home).Accepted);
            Assert.False(session.Read().Tool.CanHome);                  // Homing 중
            RunUntil(() => tool.State == OperationState.Homed, TimeSpan.FromSeconds(30));
            Assert.True(session.Read().Tool.CanRun);

            Assert.True(session.Execute(ToolCommand.Run).Accepted);
            scanCycle.RunScans(Scan * 5);
            Assert.True(session.Read().Tool.CanStop);
        }

        [Fact]
        public void DeviceAction_InAutoMode_BlockedWithReason()
        {
            AbortAndWait();

            DeviceActionSnapshot open = ActionOf("LL", "LL.Vent", DeviceAction.Open);
            Assert.False(open.Allowed);
            Assert.Contains("Manual 모드 아님", open.BlockedReason);

            CommandResult result = session.Execute(open.Command);
            Assert.False(result.Accepted);
            Assert.Contains("Manual 모드 아님", result.Message);
            scanCycle.RunScans(TimeSpan.FromSeconds(1));
            Assert.Equal(ValveState.Closed, sim.Valves["LL.Vent"].State);
        }

        [Fact]
        public void ChangeMode_ToManual_OnlyWhenAborted()
        {
            Assert.False(session.ChangeMode(OperationMode.Manual).Accepted);    // 아직 None

            AbortAndWait();
            Assert.True(session.ChangeMode(OperationMode.Manual).Accepted);
            Assert.Equal(OperationMode.Manual, session.Read().Mode);
            Assert.False(session.Read().Tool.CanHome);                          // Manual에서는 Home을 받지 않는다

            Assert.True(session.ChangeMode(OperationMode.Auto).Accepted);
            Assert.True(session.Read().Tool.CanHome);
        }

        [Fact]
        public void ManualMode_AllowedActionRuns_InterlockedActionShowsReason()
        {
            AbortAndWait();
            Assert.True(session.ChangeMode(OperationMode.Manual).Accepted);

            // 인터락 없는 조작: 펌프 기동
            DeviceActionSnapshot run = ActionOf("LL", "LL.Pump", DeviceAction.Run);
            Assert.True(run.Allowed);
            Assert.True(session.Execute(run.Command).Accepted);
            RunUntil(() => sim.Pumps["LL.Pump"].State == PumpState.Running, TimeSpan.FromSeconds(5));
            Assert.Equal("Running", session.Read().LoadLock.Module.Devices.Single(device => device.Name == "LL.Pump").State);

            // 인터락에 걸리는 조작: TM이 대기압이라 LL 진공측 게이트는 열 수 없다. 장치 Permissive의 사유가 그대로 나온다
            DeviceActionSnapshot openGate = ActionOf("LL", "LL.VacGate", DeviceAction.Open);
            Assert.False(openGate.Allowed);
            Assert.Contains("TM 진공 아님", openGate.BlockedReason);
            Assert.DoesNotContain("Manual 모드 아님", openGate.BlockedReason);
            Assert.False(session.Execute(openGate.Command).Accepted);

            // 게이트가 닫혀 있으면 로봇은 그 자리에 들어갈 수 없다
            DeviceActionSnapshot pick = ActionOf("TM", "TM.Robot", DeviceAction.Pick, "LL");
            Assert.False(pick.Allowed);
            Assert.Contains("LL.VacGate 닫힘", pick.BlockedReason);
        }

        // Z축 수동 조작: 원점 복귀 뒤에 정해진 자리(슬롯, 로드 위치)로만 보낸다
        [Fact]
        public void ManualElevator_HomeThenMoveToSlot_SnapshotShowsSlotAtRobotLevel()
        {
            AbortAndWait();
            Assert.True(session.ChangeMode(OperationMode.Manual).Accepted);

            DeviceCommand toSlot = new DeviceCommand("LL.Elevator", DeviceAction.MoveToSlot);
            DeviceActionSnapshot blocked = ActionOf("LL", "LL.Elevator", DeviceAction.MoveToSlot);
            Assert.False(blocked.Allowed);
            Assert.Contains("원점 복귀 전", blocked.BlockedReason);
            Assert.False(session.Execute(toSlot with { Target = 3 }).Accepted);

            Assert.True(session.Execute(new DeviceCommand("LL.Elevator", DeviceAction.Home)).Accepted);
            RunUntil(() => sim.Elevator.State == AxisState.Ready, TimeSpan.FromSeconds(5));
            Assert.True(session.Read().LoadLock.Elevator.AtLoadPosition);
            Assert.Null(session.Read().LoadLock.Elevator.Slot);

            Assert.False(session.Execute(toSlot).Accepted);                     // 슬롯 번호 없음
            Assert.False(session.Execute(toSlot with { Target = 99 }).Accepted);// 없는 슬롯
            CommandResult moved = session.Execute(toSlot with { Target = 3 });
            Assert.True(moved.Accepted);
            Assert.Contains("슬롯 3", moved.Message);
            RunUntil(() => session.Read().LoadLock.Elevator.Slot == 3, TimeSpan.FromSeconds(5));

            ElevatorSnapshot z = session.Read().LoadLock.Elevator;
            Assert.Equal(40, z.Position);
            Assert.Equal(AxisState.Ready, z.State);
            Assert.Contains("슬롯 3", session.Read().LoadLock.Module.Devices.Single(device => device.Name == "LL.Elevator").State);

            // 슬롯 위치에서는 대기측 문을 열 수 없다(로드 위치 아님)
            DeviceActionSnapshot openDoor = ActionOf("LL", "LL.AtmGate", DeviceAction.Open);
            Assert.False(openDoor.Allowed);
            Assert.Contains("LL.Elevator 로드 위치 아님", openDoor.BlockedReason);

            Assert.True(session.Execute(new DeviceCommand("LL.Elevator", DeviceAction.MoveToLoad)).Accepted);
            RunUntil(() => session.Read().LoadLock.Elevator.AtLoadPosition, TimeSpan.FromSeconds(5));
        }

        [Fact]
        public void HeaterOn_UsesTargetFromCommand()
        {
            AbortAndWait();
            Assert.True(session.ChangeMode(OperationMode.Manual).Accepted);

            DeviceCommand on = new DeviceCommand("PM1.Heater", DeviceAction.On);
            Assert.False(session.Execute(on).Accepted);                         // 목표 온도 없음
            Assert.True(session.Execute(on with { Target = 150 }).Accepted);
            scanCycle.RunScans(Scan * 2);
            Assert.Equal(150, sim.Heaters["PM1"].Target);
        }

        // 랏 조작: 거부되면 이유가 메시지에 나오고, 시작하면 그때의 레시피 버전이 랏에 고정된다
        [Fact]
        public void LotCommands_RejectWithReason_AndFreezeRecipeVersionsAtStart()
        {
            AbortAndWait();
            CommandResult early = session.LoadLot();
            Assert.False(early.Accepted);
            Assert.Equal("랏 투입 거부: LL 대기측 문 닫힘", early.Message);

            Assert.True(session.Execute(ToolCommand.Home).Accepted);
            RunUntil(() => tool.State == OperationState.Homed, TimeSpan.FromSeconds(30));
            Assert.True(session.Execute(ToolCommand.Run).Accepted);
            RunUntil(() => session.Read().Lot.CanLoad, TimeSpan.FromSeconds(60));

            Assert.Equal("랏 시작 거부: 투입된 카세트 없음", session.StartLot("Full").Message);
            Assert.Equal("랏 투입: LOT-20260102-030405", session.LoadLot().Message.Replace(
                $"{new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero).ToLocalTime():yyyyMMdd-HHmmss}", "20260102-030405"));

            ClusterSnapshot loaded = session.Read();
            Assert.Equal(LotState.Loaded, loaded.Lot.State);
            Assert.True(loaded.Lot.CanStart);
            Assert.All(loaded.Lot.Slots, slot => Assert.False(slot.HasWafer));      // 시작 전에는 안에 든 웨이퍼를 모른다

            Assert.Equal("랏 시작 거부: Lot 레시피를 고르지 않음", session.StartLot("").Message);
            Assert.Equal("랏 시작 거부: Lot 레시피 'Nope' 없음", session.StartLot("Nope").Message);

            // Process 레시피가 지워진 것처럼 없는 이름을 가리키는 Lot 레시피
            lotRecipes.SaveNewVersion(new LotRecipe("Broken", new[] { new LotSlot(1, "Missing"), new LotSlot(9, "Test") }));
            CommandResult broken = session.StartLot("Broken");
            Assert.False(broken.Accepted);
            Assert.Contains("슬롯 1: Process 레시피 'Missing' 없음", broken.Message);
            Assert.Contains("슬롯 9: 카세트는 3칸", broken.Message);
            Assert.Equal(LotState.Loaded, session.Read().Lot.State);

            CommandResult started = session.StartLot("Full");
            Assert.True(started.Accepted);
            Assert.Equal("랏 시작: Full v1, 웨이퍼 3매", started.Message);

            // 시작한 뒤 레시피를 고쳐도 이 랏은 시작할 때의 버전으로 돈다
            recipes.SaveNewVersion(TestLots.Process("Test", holdSeconds: 9));
            ClusterSnapshot running = session.Read();
            Assert.Equal(("Full", 1), (running.Lot.RecipeName, running.Lot.RecipeVersion));
            Assert.Equal(new[] { "Test v1", "Test v1", "Test v1" }, running.Lot.Slots.Select(slot => slot.Recipe));
            Assert.Equal(new[] { "자동", "PM2", "자동" }, running.Lot.Slots.Select(slot => slot.Chamber));
            Assert.False(running.Lot.CanUnload);

            RunUntil(() => session.Read().Lot.State == LotState.Completed, TimeSpan.FromSeconds(300));
            Assert.All(tool.Cassette!.Wafers, wafer => Assert.Equal(1, wafer.Recipe.Version));
            Assert.Equal("PM2", tool.Cassette.Wafers[1].ProcessedBy);

            Assert.StartsWith("랏 배출: LOT-", session.UnloadLot().Message);
            Assert.Equal(LotState.None, session.Read().Lot.State);
        }

        [Fact]
        public void WaferInTransfer_ShownOnRobot_NotAtSource()
        {
            StartLot();

            // 시작 직후: 웨이퍼는 전부 LL 안 카세트 슬롯에 있다
            ClusterSnapshot atStart = session.Read();
            Assert.All(atStart.Lot.Slots, slot => Assert.True(slot.HasWafer && slot.Present));
            Assert.Null(atStart.LoadLock.Module.WaferId);

            // 로봇이 집은 시점: 장부는 아직 슬롯이지만 화면에는 로봇 위에 그린다
            RunUntil(() => sim.Robot.HasWafer, TimeSpan.FromSeconds(60));
            ClusterSnapshot onRobot = session.Read();
            Assert.True(onRobot.Transfer.RobotHasWafer);
            Assert.Equal(1, onRobot.Transfer.Module.WaferId);
            Assert.False(onRobot.Lot.Slots[0].Present);
            Assert.True(onRobot.Lot.Slots[0].HasWafer);
            Assert.True(onRobot.Lot.Slots[1].Present);

            // PM에 내려놓고 공정 시작
            RunUntil(() => tool.ProcessChambers[0].Wafer?.State == WaferState.Processing, TimeSpan.FromSeconds(60));
            ClusterSnapshot inChamber = session.Read();
            Assert.Equal(1, inChamber.Chambers[0].Module.WaferId);
            Assert.Equal(WaferState.Processing, inChamber.Chambers[0].Module.WaferState);
            Assert.Null(inChamber.Transfer.Module.WaferId);
            Assert.False(inChamber.Lot.Slots[0].Present);
        }

        // 랏 하나를 스캔 하나씩 돌리면서 매 스캔 스냅샷을 읽는다.
        // 화면은 스캔 사이 아무 때나 읽으므로, 어느 스캔에서 읽어도 웨이퍼는 한 군데에만 보여야 하고
        // 지나온 자리로 되돌아가 보이면 안 된다(카세트 슬롯 → 로봇 → PM → 로봇 → 카세트 슬롯)
        [Fact]
        public void EveryScan_WaferShownInOnePlace_AndNeverJumpsBack()
        {
            StartLot();

            Dictionary<int, List<string>> paths = new() { [1] = new(), [2] = new(), [3] = new() };
            for (int scan = 0; scan < 60000 && tool.LotState != LotState.Completed; scan++)
            {
                scanCycle.RunScans(Scan);
                ClusterSnapshot snapshot = session.Read();

                List<(int Wafer, string Place)> shown = new();
                shown.AddRange(snapshot.Lot.Slots.Where(slot => slot.Present).Select(slot => (slot.Number, "CST")));
                if (snapshot.Transfer.Module.WaferId is int onRobot) shown.Add((onRobot, "Robot"));
                foreach (ProcessChamberSnapshot chamber in snapshot.Chambers)
                    if (chamber.Module.WaferId is int inChamber) shown.Add((inChamber, "PM"));

                Assert.Equal(new[] { 1, 2, 3 }, shown.Select(item => item.Wafer).OrderBy(id => id));   // 한 군데에만
                Assert.Equal(snapshot.Transfer.RobotHasWafer, snapshot.Transfer.Module.WaferId is not null);

                foreach ((int wafer, string place) in shown)
                    if (paths[wafer].LastOrDefault() != place) paths[wafer].Add(place);
            }

            Assert.Equal(LotState.Completed, tool.LotState);
            Assert.All(paths.Values, path =>
                Assert.Equal(new[] { "CST", "Robot", "PM", "Robot", "CST" }, path));
        }
        #endregion

        #region Test types
        // 테스트는 단일 스레드라 끼워 넣을 것 없이 바로 실행한다
        private sealed class DirectInvoker : IScanInvoker
        {
            public void Invoke(Action action) => action();
            public T Invoke<T>(Func<T> function) => function();
        }
        #endregion
    }
}
