using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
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
        private readonly FakeSession session = new();
        private readonly MainViewModel main;
        #endregion

        #region Constructor
        public ViewModelTest()
        {
            main = new MainViewModel(session, now: () => new DateTimeOffset(2026, 1, 1, 9, 30, 0, TimeSpan.Zero));
        }
        #endregion

        #region Methods
        [Fact]
        public void Refresh_MapsSnapshotToHeaderAndOverview()
        {
            session.Snapshot = Sample() with
            {
                Tool = new ToolSnapshot(OperationState.Running, "PM1 공정 요청", null, false, false, true),
                Slots = new[]
                {
                    new SlotSnapshot(1, true, WaferState.Processed),
                    new SlotSnapshot(2, false, WaferState.Processing),
                    new SlotSnapshot(3, true, WaferState.Unprocessed)
                }
            };

            main.Refresh();

            Assert.True(main.IsConnected);
            Assert.Equal(OperationState.Running, main.ToolState);
            Assert.Equal("PM1 공정 요청", main.ToolStep);
            Assert.Equal("Demo v2", main.RecipeText);
            Assert.Equal("1 / 3", main.ProgressText);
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
            Assert.Equal("카세트 2매 · 완료 1 / 3", overview.CassetteSummary);
            Assert.Equal(new[] { "PM1", "PM2" }, overview.Chambers.Select(chamber => chamber.Name));
            Assert.Equal("W2", overview.Chambers[0].WaferText);
            Assert.Equal("180 ℃", overview.Chambers[0].TemperatureText);
            Assert.Equal("설정 200 ℃", overview.Chambers[0].HeaterText);
            Assert.Equal("고진공", overview.Transfer.VacuumText);
            Assert.Equal("대기", overview.LoadLock.VacuumText);
            Assert.Equal(ValveState.Closed, overview.Chambers[0].VacGate.State);
            Assert.Equal(new[] { 3, 2, 1 }, overview.Slots.Select(slot => slot.Number));       // 위 칸이 높은 번호
            Assert.False(overview.Slots.Single(slot => slot.Number == 2).IsPresent);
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
            Assert.Equal(new[] { nameof(MainViewModel.IsConnected) }, changed);
        }

        [Fact]
        public void HomeCommand_FollowsCanHome_AndReportsResult()
        {
            session.Snapshot = Sample();
            main.Refresh();
            Assert.False(main.HomeCommand.CanExecute(null));

            int raised = 0;
            main.HomeCommand.CanExecuteChanged += (_, _) => raised++;

            session.Snapshot = Sample() with { Tool = new ToolSnapshot(OperationState.Aborted, null, null, true, false, false) };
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
                Tool: new ToolSnapshot(OperationState.Aborted, null, null, false, false, false),
                RecipeName: "Demo",
                RecipeVersion: 2,
                CassetteId: "CST-T",
                Slots: new[] { new SlotSnapshot(1, true, WaferState.Unprocessed) },
                LoadLock: new LoadLockSnapshot(
                    Module("LL", 760, null, Valve("LL.AtmGate"), Valve("LL.VacGate", openInterlock: "TM 진공 아님")),
                    new GateSnapshot("LL.AtmGate", ValveState.Closed, false),
                    new GateSnapshot("LL.VacGate", ValveState.Closed, false)),
                Transfer: new TransferSnapshot(
                    Module("TM", 0.05, null, new DeviceSnapshot("TM.Robot", DeviceKind.Robot, "Ready", null, Array.Empty<DeviceActionSnapshot>())),
                    RobotState.Ready, RobotHasWafer: false, RobotFaulted: false, RobotTarget: null),
                Chambers: new[] { Chamber("PM1", 2), Chamber("PM2", null) },
                Alarms: Array.Empty<Alarm>());
        }
        #endregion

        #region Test types
        // 가짜 장비 창구. 넣어 둔 스냅샷을 돌려주고, 받은 명령을 적어 둔다
        private sealed class FakeSession : IClusterSession
        {
            public ClusterSnapshot Snapshot { get; set; } = null!;
            public CommandResult NextResult { get; set; } = new(true, "수락");
            public List<ToolCommand> ToolCommands { get; } = new();
            public List<DeviceCommand> DeviceCommands { get; } = new();
            public List<OperationMode> ModeChanges { get; } = new();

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
        }
        #endregion
    }
}
