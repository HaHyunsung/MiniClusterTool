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
                Recipe: new ProcessRecipe("Test", Temperature: 200, GasOpen: new[] { true, false, true },
                                          HoldTime: TimeSpan.FromSeconds(1), RampTimeout: TimeSpan.FromSeconds(10), Version: 3),
                WaferCount: 3,
                CassetteId: "CST-T");
            tool = ClusterBuilder.Build(sim.Devices, settings, mode, clock, scanCycle);
            AlarmManager alarms = new AlarmManager(new IFaultSource[] { tool }, _ => AlarmSeverity.Alarm, null, clock, scanCycle);

            session = new ClusterSession(tool, mode, alarms, connected: () => true, new DirectInvoker());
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
            Assert.Equal("Test", snapshot.RecipeName);
            Assert.Equal(3, snapshot.RecipeVersion);
            Assert.Equal("CST-T", snapshot.CassetteId);
            Assert.Equal(new[] { 1, 2, 3 }, snapshot.Slots.Select(slot => slot.Number));
            Assert.All(snapshot.Slots, slot => Assert.True(slot.Present));

            Assert.Equal(new[] { "LL.AtmGate", "LL.VacGate", "LL.Pump", "LL.PumpValve", "LL.Vent", "LL.Pressure" },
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

        [Fact]
        public void WaferInTransfer_ShownOnRobot_NotAtSource()
        {
            AbortAndWait();
            Assert.True(session.Execute(ToolCommand.Home).Accepted);
            RunUntil(() => tool.State == OperationState.Homed, TimeSpan.FromSeconds(30));
            Assert.True(session.Execute(ToolCommand.Run).Accepted);

            // 첫 웨이퍼가 LL에 들어온 시점: LL에 그린다
            RunUntil(() => tool.LoadLock.Wafer is not null, TimeSpan.FromSeconds(60));
            ClusterSnapshot atLoadLock = session.Read();
            Assert.Equal(1, atLoadLock.LoadLock.Module.WaferId);
            Assert.False(atLoadLock.Slots[0].Present);

            // 로봇이 집은 시점: 장부는 아직 LL이지만 화면에는 로봇 위에 그린다
            RunUntil(() => sim.Robot.HasWafer, TimeSpan.FromSeconds(60));
            ClusterSnapshot onRobot = session.Read();
            Assert.True(onRobot.Transfer.RobotHasWafer);
            Assert.Equal(1, onRobot.Transfer.Module.WaferId);
            Assert.Null(onRobot.LoadLock.Module.WaferId);

            // PM에 내려놓고 공정 시작
            RunUntil(() => tool.ProcessChambers[0].Wafer?.State == WaferState.Processing, TimeSpan.FromSeconds(60));
            ClusterSnapshot inChamber = session.Read();
            Assert.Equal(1, inChamber.Chambers[0].Module.WaferId);
            Assert.Equal(WaferState.Processing, inChamber.Chambers[0].Module.WaferState);
            Assert.Null(inChamber.Transfer.Module.WaferId);
        }

        // 전체 사이클을 스캔 하나씩 돌리면서 매 스캔 스냅샷을 읽는다.
        // 화면은 스캔 사이 아무 때나 읽으므로, 어느 스캔에서 읽어도 웨이퍼는 한 군데에만 보여야 하고
        // 지나온 자리로 되돌아가 보이면 안 된다(카세트 → LL → 로봇 → PM → 로봇 → LL → 카세트)
        [Fact]
        public void EveryScan_WaferShownInOnePlace_AndNeverJumpsBack()
        {
            AbortAndWait();
            Assert.True(session.Execute(ToolCommand.Home).Accepted);
            RunUntil(() => tool.State == OperationState.Homed, TimeSpan.FromSeconds(30));
            Assert.True(session.Execute(ToolCommand.Run).Accepted);

            Dictionary<int, List<string>> paths = new() { [1] = new(), [2] = new(), [3] = new() };
            for (int scan = 0; scan < 60000 && !(tool.Cassette.IsComplete && tool.State == OperationState.Idle); scan++)
            {
                scanCycle.RunScans(Scan);
                ClusterSnapshot snapshot = session.Read();

                List<(int Wafer, string Place)> shown = new();
                shown.AddRange(snapshot.Slots.Where(slot => slot.Present).Select(slot => (slot.Number, "CST")));
                if (snapshot.LoadLock.Module.WaferId is int inLoadLock) shown.Add((inLoadLock, "LL"));
                if (snapshot.Transfer.Module.WaferId is int onRobot) shown.Add((onRobot, "Robot"));
                foreach (ProcessChamberSnapshot chamber in snapshot.Chambers)
                    if (chamber.Module.WaferId is int inChamber) shown.Add((inChamber, "PM"));

                Assert.Equal(new[] { 1, 2, 3 }, shown.Select(item => item.Wafer).OrderBy(id => id));   // 한 군데에만
                Assert.Equal(snapshot.Transfer.RobotHasWafer, snapshot.Transfer.Module.WaferId is not null);

                foreach ((int wafer, string place) in shown)
                    if (paths[wafer].LastOrDefault() != place) paths[wafer].Add(place);
            }

            Assert.True(tool.Cassette.IsComplete);
            Assert.All(paths.Values, path =>
                Assert.Equal(new[] { "CST", "LL", "Robot", "PM", "Robot", "LL", "CST" }, path));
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
