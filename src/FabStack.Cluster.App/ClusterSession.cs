using System;
using System.Collections.Generic;
using System.Linq;
using FabStack.Core;

namespace FabStack.Cluster.App
{
    // 화면(ViewModel)이 장비를 보는 창구. ViewModel은 장비 객체를 직접 만지지 않고 이것만 쓴다.
    // 그래서 ViewModel 테스트는 가짜 창구만 있으면 된다
    public interface IClusterSession
    {
        ClusterSnapshot Read();                             // 지금 상태 한 벌
        CommandResult Execute(ToolCommand command);         // 장비 운전 명령
        CommandResult Execute(DeviceCommand command);       // 장치 수동 조작
        CommandResult ChangeMode(OperationMode mode);

        ToolLayout Layout { get; }                          // 장비 구성 (슬롯 수, 챔버). 레시피 화면이 검증에 쓴다
        CommandResult LoadLot();                            // 랏 투입 (카세트를 LL에 넣었다)
        CommandResult StartLot(string lotRecipe);           // 고른 Lot 레시피로 랏 시작. 검증에 걸리면 거부와 이유
        CommandResult UnloadLot();                          // 랏 배출 (카세트를 꺼냈다)
        CommandResult ResetLotData();                       // 데이터 리셋 (웨이퍼·카세트를 손으로 다 꺼냈다고 보고 장부를 비운다)
    }

    // 실제 창구. 읽기와 명령을 전부 스캔 사이에 끼워 실행한다(IScanInvoker)
    public sealed class ClusterSession : IClusterSession
    {
        #region Fields
        private const string NotManualReason = "Manual 모드 아님";

        private readonly ClusterTool tool;
        private readonly ModeSelector mode;
        private readonly AlarmManager alarms;
        private readonly Func<bool> connected;
        private readonly IScanInvoker invoker;
        private readonly ILotRecipeRepository lotRecipes;
        private readonly IRecipeRepository recipes;
        private readonly Func<DateTimeOffset> now;
        private readonly Dictionary<string, List<DeviceEntry>> devicesByModule = new();    // 키: 모듈 이름
        private readonly Dictionary<DeviceCommand, ActionEntry> actions = new();
        #endregion

        #region Properties
        public ToolLayout Layout => tool.Layout;            // 조립할 때 정해지고 바뀌지 않는다
        #endregion

        #region Constructor
        // connected: 장비와 통신이 붙어 있는가 (스캔 안에서 불린다)
        // now: 랏 번호에 넣을 시각. 테스트에서 고정하려고 받는다
        public ClusterSession(ClusterTool tool, ModeSelector mode, AlarmManager alarms, Func<bool> connected, IScanInvoker invoker,
                              ILotRecipeRepository lotRecipes, IRecipeRepository recipes, Func<DateTimeOffset>? now = null)
        {
            this.tool = tool;
            this.mode = mode;
            this.alarms = alarms;
            this.connected = connected;
            this.invoker = invoker;
            this.lotRecipes = lotRecipes;
            this.recipes = recipes;
            this.now = now ?? (() => DateTimeOffset.Now);

            // 로봇이 드나드는 자리 = TM에 붙은 모듈들
            List<string> stations = new() { tool.LoadLock.Name };
            stations.AddRange(tool.ProcessChambers.Select(pm => pm.Name));

            LoadLock ll = tool.LoadLock;
            Register(ll.Name, Valve(ll.AtmGate), Valve(ll.VacGate), Lift(ll));
            Register(ll.Name, Vacuum(ll.Chamber));

            TransferModule tm = tool.TransferModule;
            Register(tm.Name, Robot(tm.Robot, stations));
            Register(tm.Name, Vacuum(tm.Chamber));

            foreach (ProcessChamber pm in tool.ProcessChambers)
            {
                Register(pm.Name, Valve(pm.Gate));
                Register(pm.Name, Vacuum(pm.Chamber));
                Register(pm.Name, Heater(pm.Heater));
                Register(pm.Name, pm.GasValves.Select(Valve).ToArray());
            }
        }
        #endregion

        #region Methods
        public ClusterSnapshot Read() => invoker.Invoke(Capture);

        public CommandResult Execute(ToolCommand command) => invoker.Invoke(() =>
        {
            switch (command)
            {
                case ToolCommand.ClearFault:
                    tool.ClearFault();
                    return new CommandResult(true, "Fault 해제");
                case ToolCommand.Abort: return Result("Abort", tool.Abort());
                case ToolCommand.Home: return Result("Home", tool.Home());
                case ToolCommand.Run: return Result("Run", tool.Run());
                case ToolCommand.Stop: return Result("사이클 스톱", tool.Stop());
                default: return new CommandResult(false, $"모르는 명령 {command}");
            }
        });

        public CommandResult Execute(DeviceCommand command) => invoker.Invoke(() =>
        {
            DeviceCommand key = command with { Target = null };         // Target은 누를 때 정해지는 값이라 키에서 뺀다
            string title = Title(command);
            if (!actions.TryGetValue(key, out ActionEntry? action))
                return new CommandResult(false, $"{title} 거부: 없는 조작");

            IReadOnlyList<string> blocked = action.Blocked();
            if (blocked.Count > 0)
                return new CommandResult(false, $"{title} 거부: {string.Join(" | ", blocked)}");

            return action.Execute(command.Target)
                ? new CommandResult(true, $"{title} 수락")
                : new CommandResult(false, $"{title} 거부: 장치가 받지 않음");
        });

        // 모드 변경 규칙은 ModeSelector가 갖고 있다(Manual은 전부 Aborted, Auto는 Aborted/Homed + 정지)
        public CommandResult ChangeMode(OperationMode target) => invoker.Invoke(() =>
            mode.Change(target)
                ? new CommandResult(true, $"{target} 모드")
                : new CommandResult(false, target == OperationMode.Manual
                    ? "Manual 전환 거부: 장비가 Aborted 상태여야 함 (Abort 먼저)"
                    : $"{target} 전환 거부: 장비가 Aborted 또는 Homed 상태이고 장치가 모두 멈춰 있어야 함"));

        // 랏 번호는 투입 시각으로 매긴다
        public CommandResult LoadLot()
        {
            string lotId = $"LOT-{now().ToLocalTime():yyyyMMdd-HHmmss}";
            return invoker.Invoke(() =>
            {
                IReadOnlyList<string> blocked = tool.LoadPermissive.BlockedReasons;
                if (blocked.Count > 0) return Rejected("랏 투입", blocked);

                return tool.LoadLot(lotId) ? new CommandResult(true, $"랏 투입: {lotId}") : new CommandResult(false, "랏 투입 거부");
            });
        }

        // 레시피를 DB에서 읽는 것은 스캔 밖에서 하고(스캔을 붙잡지 않도록), 검증과 시작만 스캔 사이에 끼운다.
        // 이때 읽은 버전이 그 랏에 고정된다
        public CommandResult StartLot(string lotRecipe)
        {
            if (string.IsNullOrWhiteSpace(lotRecipe)) return new CommandResult(false, "랏 시작 거부: Lot 레시피를 고르지 않음");

            LotRecipe? recipe = lotRecipes.GetLatest(lotRecipe);
            if (recipe is null) return new CommandResult(false, $"랏 시작 거부: Lot 레시피 '{lotRecipe}' 없음");

            LotJob job = LotJob.Resolve(recipe, recipes);
            return invoker.Invoke(() =>
            {
                IReadOnlyList<string> blocked = tool.StartBlockedReasons(job);
                if (blocked.Count > 0) return Rejected("랏 시작", blocked);

                return tool.StartLot(job)
                    ? new CommandResult(true, $"랏 시작: {recipe.Name} v{recipe.Version}, 웨이퍼 {recipe.Slots.Count}매")
                    : new CommandResult(false, "랏 시작 거부");
            });
        }

        public CommandResult UnloadLot() => invoker.Invoke(() =>
        {
            IReadOnlyList<string> blocked = tool.UnloadPermissive.BlockedReasons;
            if (blocked.Count > 0) return Rejected("랏 배출", blocked);

            string lotId = tool.Cassette?.Id ?? "";
            return tool.UnloadLot() ? new CommandResult(true, $"랏 배출: {lotId}") : new CommandResult(false, "랏 배출 거부");
        });

        public CommandResult ResetLotData() => invoker.Invoke(() =>
        {
            IReadOnlyList<string> blocked = tool.ResetPermissive.BlockedReasons;
            if (blocked.Count > 0) return Rejected("데이터 리셋", blocked);

            return tool.ResetLotData()
                ? new CommandResult(true, "데이터 리셋: 랏·웨이퍼 데이터를 비웠습니다")
                : new CommandResult(false, "데이터 리셋 거부");
        });

        private static CommandResult Rejected(string name, IReadOnlyList<string> reasons) =>
            new CommandResult(false, $"{name} 거부: {string.Join(" | ", reasons)}");

        private static CommandResult Result(string name, bool accepted) =>
            new CommandResult(accepted, accepted ? $"{name} 수락" : $"{name} 거부");

        private static string Title(DeviceCommand command) => command.Action switch
        {
            DeviceAction.MoveToLoad => $"{command.Device} 로드 위치로",
            DeviceAction.MoveToSlot => $"{command.Device} 슬롯 {command.Target:F0} 위치로",
            _ => command.Station is null ? $"{command.Device} {command.Action}" : $"{command.Device} {command.Action} {command.Station}"
        };

        // 스캔 사이에서 불린다
        private ClusterSnapshot Capture()
        {
            LoadLock ll = tool.LoadLock;
            TransferModule tm = tool.TransferModule;
            Cassette? cassette = tool.Cassette;

            // 로봇이 든 웨이퍼. 장비가 집는 순간 출발지(슬롯, PM)에서 빼 두므로 그대로 그리면 된다
            Wafer? carried = tool.CarriedWafer;

            // 슬롯: 랏에 속한 웨이퍼는 꺼내 가도 번호로 찾을 수 있다
            Dictionary<int, Wafer> owned = cassette?.Wafers.ToDictionary(wafer => wafer.Id) ?? new Dictionary<int, Wafer>();
            List<SlotSnapshot> slots = new();
            for (int number = 1; number <= tool.Layout.SlotCount; number++)
            {
                if (!owned.TryGetValue(number, out Wafer? wafer))
                {
                    slots.Add(new SlotSnapshot(number, HasWafer: false, Present: false, WaferState.Unprocessed, "", ""));
                    continue;
                }

                bool present = SlotWafer(cassette, number) is not null;
                slots.Add(new SlotSnapshot(number, HasWafer: true, present, wafer.State,
                                           $"{wafer.Recipe.Name} v{wafer.Recipe.Version}", wafer.Chamber ?? "자동", wafer.ProcessedBy ?? ""));
            }

            LotSnapshot lot = new LotSnapshot(
                tool.LotState, cassette?.Id ?? "", tool.Job?.Recipe.Name ?? "", tool.Job?.Recipe.Version ?? 0, slots,
                tool.LoadPermissive.IsAllowed, tool.LoadPermissive.BlockedReasonsText,
                tool.StartPermissive.IsAllowed, tool.StartPermissive.BlockedReasonsText,
                tool.UnloadPermissive.IsAllowed, tool.UnloadPermissive.BlockedReasonsText,
                tool.Recovering, tool.ResetPermissive.IsAllowed, tool.ResetPermissive.BlockedReasonsText,
                tool.LotStartedAt, tool.LotElapsed);

            return new ClusterSnapshot(
                Connected: connected(),
                Mode: mode.Mode,
                Tool: new ToolSnapshot(tool.State, tool.CurrentStep?.Name, Describe(tool.Fault), tool.CanHome, tool.CanRun, tool.CanStop,
                                       string.Join(" | ", tool.RunBlockedReasons)),
                Lot: lot,
                LoadLock: new LoadLockSnapshot(Module(ll, ll.Chamber, null), Gate(ll.AtmGate), Gate(ll.VacGate),
                                               new LiftSnapshot(ll.Lift.State, ll.Lift.Position, ll.SlotAtTransferLevel,
                                                                    ll.AtLoadPosition, ll.Lift.Fault is not null)),
                Transfer: new TransferSnapshot(Module(tm, tm.Chamber, carried), tm.Robot.State, tm.Robot.HasWafer,
                                               tm.Robot.Fault is not null, tm.Robot.Target?.Name),
                Chambers: tool.ProcessChambers.Select(pm => new ProcessChamberSnapshot(
                    Module(pm, pm.Chamber, pm.Wafer), Gate(pm.Gate), pm.GasValves.Select(Gate).ToList(),
                    pm.Heater.Temperature, pm.Heater.Target, pm.Heater.State, pm.ProcessRequested, pm.ProcessCount, pm.Progress)).ToList(),
                Alarms: alarms.Active.OrderByDescending(alarm => alarm.Severity).ThenBy(alarm => alarm.RaisedAt).ToList());
        }

        private static Wafer? SlotWafer(Cassette? cassette, int slot) =>
            cassette is not null && slot >= 1 && slot <= cassette.SlotCount ? cassette.Slots[slot - 1] : null;

        private ModuleSnapshot Module(ModuleBase module, VacuumChamber chamber, Wafer? wafer) =>
            new ModuleSnapshot(module.Name, module.State, module.CurrentStep?.Name, Describe(module.Fault),
                               chamber.Pressure, LevelOf(chamber),
                               chamber.Pump.State, Gate(chamber.PumpValve), Gate(chamber.VentValve), wafer?.Id, wafer?.State,
                               devicesByModule[module.Name].Select(Device).ToList());

        private static VacuumLevel LevelOf(VacuumChamber chamber) =>
            double.IsNaN(chamber.Pressure) ? VacuumLevel.Unknown
            : chamber.IsAtVacuum ? VacuumLevel.HighVacuum : chamber.IsAtAtmosphere ? VacuumLevel.Atmosphere : VacuumLevel.LowVacuum;

        private static GateSnapshot Gate(IValve valve) => new GateSnapshot(valve.Name, valve.State, valve.Fault is not null);

        private static string? Describe(Fault? fault) => fault is null ? null : $"{fault.Source} {fault.Code}: {fault.Message}";

        private static DeviceSnapshot Device(DeviceEntry entry) =>
            new DeviceSnapshot(entry.Name, entry.Kind, entry.State(), Describe(entry.Fault()),
                               entry.Actions.Select(action =>
                               {
                                   IReadOnlyList<string> blocked = action.Blocked();
                                   return new DeviceActionSnapshot(action.Command, action.Label, blocked.Count == 0, string.Join(" | ", blocked));
                               }).ToList());
        #endregion

        #region Device table
        // 장치 하나를 화면에 내놓는 방법: 상태 글자, Fault, 조작 목록. 조립할 때 한 번 만들어 둔다
        private sealed record DeviceEntry(string Name, DeviceKind Kind, Func<string> State, Func<Fault?> Fault, IReadOnlyList<ActionEntry> Actions);

        // 조작 하나: 막힌 이유 목록(비어 있으면 허용)과 실행
        private sealed record ActionEntry(DeviceCommand Command, string Label, Func<IReadOnlyList<string>> Blocked, Func<double?, bool> Execute);

        private void Register(string module, params DeviceEntry[] entries)
        {
            if (!devicesByModule.TryGetValue(module, out List<DeviceEntry>? list))
                devicesByModule.Add(module, list = new List<DeviceEntry>());

            foreach (DeviceEntry entry in entries)
            {
                list.Add(entry);
                foreach (ActionEntry action in entry.Actions)
                    actions.Add(action.Command, action);
            }
        }

        // 수동 조작 공통 조건(Manual 모드, 장치 Fault 없음) + 장치 인터락(Permissive) + 조작별 추가 조건
        private ActionEntry Action(IFaultSource device, DeviceCommand command, string label, Permissive? permissive,
                                   Func<double?, bool> execute, Func<string?>? extra = null) =>
            new ActionEntry(command, label, () =>
            {
                List<string> reasons = new();
                if (mode.Mode != OperationMode.Manual) reasons.Add(NotManualReason);
                if (device.Fault is not null) reasons.Add("장치 Fault");
                if (permissive is not null) reasons.AddRange(permissive.BlockedReasons);
                if (extra?.Invoke() is string reason) reasons.Add(reason);
                return reasons;
            }, execute);

        private DeviceEntry Valve(IValve valve) =>
            new DeviceEntry(valve.Name, DeviceKind.Valve, () => valve.State.ToString(), () => valve.Fault, new[]
            {
                Action(valve, new DeviceCommand(valve.Name, DeviceAction.Open), "Open", valve.OpenPermissive, _ => valve.Open()),
                Action(valve, new DeviceCommand(valve.Name, DeviceAction.Close), "Close", valve.ClosePermissive, _ => valve.Close())
            });

        private DeviceEntry Pump(IPump pump) =>
            new DeviceEntry(pump.Name, DeviceKind.Pump, () => pump.State.ToString(), () => pump.Fault, new[]
            {
                Action(pump, new DeviceCommand(pump.Name, DeviceAction.Run), "Run", pump.RunPermissive, _ => pump.Run()),
                Action(pump, new DeviceCommand(pump.Name, DeviceAction.Stop), "Stop", pump.StopPermissive, _ => pump.Stop())
            });

        private static DeviceEntry Sensor(IAnalogSensor sensor) =>
            new DeviceEntry(sensor.Name, DeviceKind.Sensor, () => sensor.Value.ToString("G4"), () => sensor.Fault, Array.Empty<ActionEntry>());

        private DeviceEntry Heater(IHeater heater) =>
            new DeviceEntry(heater.Name, DeviceKind.Heater,
                            () => $"{heater.State} {heater.Temperature:F0}℃ (목표 {heater.Target:F0}℃)", () => heater.Fault, new[]
            {
                Action(heater, new DeviceCommand(heater.Name, DeviceAction.On), "On", heater.OnPermissive,
                       target => target is double value && heater.On(value)),
                Action(heater, new DeviceCommand(heater.Name, DeviceAction.Off), "Off", null, _ => heater.Off())
            });

        private DeviceEntry Robot(IRobot robot, IReadOnlyList<string> stations)
        {
            List<ActionEntry> list = new()
            {
                Action(robot, new DeviceCommand(robot.Name, DeviceAction.Home), "Home", robot.HomePermissive, _ => robot.Home())
            };
            string? NotReady() => robot.State == RobotState.Ready ? null : "로봇 Ready 아님 (Home 먼저)";

            foreach (string name in stations)
            {
                RobotStation station = new RobotStation(name);
                list.Add(Action(robot, new DeviceCommand(robot.Name, DeviceAction.Pick, name), $"Pick {name}", robot.AccessPermissive(station),
                                _ => robot.Pick(station), () => NotReady() ?? (robot.HasWafer ? "암에 웨이퍼 있음" : null)));
                list.Add(Action(robot, new DeviceCommand(robot.Name, DeviceAction.Place, name), $"Place {name}", robot.AccessPermissive(station),
                                _ => robot.Place(station), () => NotReady() ?? (robot.HasWafer ? null : "암에 웨이퍼 없음")));
            }

            return new DeviceEntry(robot.Name, DeviceKind.Robot,
                                   () => robot.State + (robot.HasWafer ? " (웨이퍼 있음)" : "") + (robot.Target is null ? "" : $" → {robot.Target.Name}"),
                                   () => robot.Fault, list);
        }

        // LL 카세트 리프트(Z축). 위치를 숫자로 넣지 않고 정해진 자리(로드 위치, 슬롯 n)로만 보낸다
        private DeviceEntry Lift(LoadLock ll)
        {
            IServoAxis axis = ll.Lift;
            string? NotHomed() => axis.State is AxisState.Ready or AxisState.Moving ? null : "원점 복귀 전 (Home 먼저)";

            bool MoveToSlot(double? target)
            {
                if (target is not double number || number != Math.Floor(number)) return false;
                if (number < 1 || number > ll.SlotCount) return false;
                return axis.MoveTo(ll.Positions.SlotPosition((int)number));
            }

            string State()
            {
                string position = double.IsNaN(axis.Position) ? "-" : $"{axis.Position:F1} mm";
                string place = ll.SlotAtTransferLevel is int slot ? $" (슬롯 {slot})" : ll.AtLoadPosition ? " (로드 위치)" : "";
                return $"{axis.State} {position}{place}";
            }

            return new DeviceEntry(axis.Name, DeviceKind.Axis, State, () => axis.Fault, new[]
            {
                Action(axis, new DeviceCommand(axis.Name, DeviceAction.Home), "Home", axis.MovePermissive, _ => axis.Home()),
                Action(axis, new DeviceCommand(axis.Name, DeviceAction.MoveToLoad), "로드 위치", axis.MovePermissive,
                       _ => axis.MoveTo(ll.Positions.LoadPosition), NotHomed),
                Action(axis, new DeviceCommand(axis.Name, DeviceAction.MoveToSlot), "슬롯으로", axis.MovePermissive, MoveToSlot, NotHomed),
                Action(axis, new DeviceCommand(axis.Name, DeviceAction.Stop), "Stop", null, _ => axis.Stop())
            });
        }

        private DeviceEntry[] Vacuum(VacuumChamber chamber) =>
            new[] { Pump(chamber.Pump), Valve(chamber.PumpValve), Valve(chamber.VentValve), Sensor(chamber.PressureSensor) };
        #endregion
    }
}
