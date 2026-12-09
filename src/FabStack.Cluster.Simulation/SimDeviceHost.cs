using System;
using System.Collections.Generic;
using System.Globalization;
using FabStack.Cluster.Infrastructure;

namespace FabStack.Cluster.Simulation
{
    // 모의 장치를 통신 건너편(제어기)에 내어 주는 창구. 스캔마다 받은 명령을 장치에 전달하고 상태를 보고한다.
    // 모의 장치보다 나중에 만들어야(= 나중에 스캔되어야) 이번 스캔의 결과를 보고한다.
    public sealed class SimDeviceHost
    {
        #region Fields
        private static readonly TimeSpan HeartbeatPeriod = TimeSpan.FromSeconds(1);

        private readonly ILink link;
        private readonly IClock clock;
        private readonly TimeSpan reportPeriod;
        private readonly Dictionary<string, Func<string, string?, bool>> commands = new();     // 장치 이름 → (명령, 인자) 실행
        private readonly Dictionary<string, Func<DeviceStatus>> reporters = new();             // 장치 이름 → 상태 읽기
        private readonly Dictionary<string, IFaultSource> faultSources = new();
        private readonly HashSet<string> faulted = new();                                      // 이미 Event를 보낸 Fault
        private DateTimeOffset? lastReport;
        private DateTimeOffset? lastHeartbeat;
        private bool wasConnected;
        #endregion

        #region Constructor
        public SimDeviceHost(SimCluster sim, ILink link, TimeSpan reportPeriod, IClock clock, IScanCycle scanCycle)
        {
            this.link = link;
            this.reportPeriod = reportPeriod;
            this.clock = clock;

            foreach (SimValve valve in sim.Valves.Values)
                Add(valve.Name, valve,
                    (command, _) => command switch
                    {
                        "Open" => valve.Open(),
                        "Close" => valve.Close(),
                        _ => false
                    },
                    () => new DeviceStatus { State = valve.State.ToString(), Fault = Describe(valve.Fault) });

            foreach (SimPump pump in sim.Pumps.Values)
                Add(pump.Name, pump,
                    (command, _) => command switch
                    {
                        "Run" => pump.Run(),
                        "Stop" => pump.Stop(),
                        _ => false
                    },
                    () => new DeviceStatus { State = pump.State.ToString(), Fault = Describe(pump.Fault) });

            foreach (SimAnalogSensor sensor in sim.Sensors.Values)
                Add(sensor.Name, sensor,
                    (_, _) => false,
                    () => new DeviceStatus { Value = sensor.Value, Fault = Describe(sensor.Fault) });

            foreach (SimHeater heater in sim.Heaters.Values)
                Add(heater.Name, heater,
                    (command, argument) => command switch
                    {
                        "On" => double.TryParse(argument, NumberStyles.Float, CultureInfo.InvariantCulture, out double target) && heater.On(target),
                        "Off" => heater.Off(),
                        _ => false
                    },
                    () => new DeviceStatus
                    {
                        State = heater.State.ToString(), Value = heater.Temperature, Setpoint = heater.Target, Fault = Describe(heater.Fault)
                    });

            foreach (SimServoAxis axis in sim.Axes.Values)
                Add(axis.Name, axis,
                    (command, argument) => command switch
                    {
                        "Home" => axis.Home(),
                        "Move" => double.TryParse(argument, NumberStyles.Float, CultureInfo.InvariantCulture, out double position) && axis.MoveTo(position),
                        "Stop" => axis.Stop(),
                        _ => false
                    },
                    () => new DeviceStatus
                    {
                        State = axis.State.ToString(), Value = axis.Position, Setpoint = axis.Target, Fault = Describe(axis.Fault)
                    });

            SimRobot robot = sim.Robot;
            Add(robot.Name, robot,
                (command, argument) => command switch
                {
                    "Home" => robot.Home(),
                    "Pick" => !string.IsNullOrEmpty(argument) && robot.Pick(new RobotStation(argument)),
                    "Place" => !string.IsNullOrEmpty(argument) && robot.Place(new RobotStation(argument)),
                    _ => false
                },
                () => new DeviceStatus
                {
                    State = robot.State.ToString(), HasWafer = robot.HasWafer, Target = robot.Target?.Name, Fault = Describe(robot.Fault)
                });

            scanCycle.Register(Scan);
        }
        #endregion

        #region Methods
        private void Add(string name, IFaultSource device, Func<string, string?, bool> execute, Func<DeviceStatus> report)
        {
            commands.Add(name, execute);
            reporters.Add(name, report);
            faultSources.Add(name, device);
        }

        private static string? Describe(Fault? fault) => fault is null ? null : $"{fault.Code}: {fault.Message}";

        // ClearFault는 모든 장치 공통. Fault가 없는 장치는 건드리지 않는다(동작 중인 타이머를 지우지 않도록)
        private bool Execute(string device, string command, string? argument)
        {
            if (!commands.TryGetValue(device, out Func<string, string?, bool>? execute)) return false;

            if (command == "ClearFault")
            {
                IFaultSource source = faultSources[device];
                if (source.Fault is not null) source.ClearFault();
                return true;
            }

            return execute(command, argument);
        }

        private void Scan()
        {
            if (!link.IsConnected)
            {
                while (link.TryReceive(out _)) { }
                wasConnected = false;
                return;
            }

            DateTimeOffset now = clock.Now;
            if (!wasConnected)
            {
                wasConnected = true;
                lastReport = null;          // 붙자마자 한 번 보고
                lastHeartbeat = null;
            }

            // 1) 명령 처리. 응답에는 그 장치의 명령 직후 상태를 싣는다
            while (link.TryReceive(out LinkMessage? message))
            {
                if (message.Type != LinkMessageType.Command || message.Device is null || message.Command is null) continue;

                bool accepted = Execute(message.Device, message.Command, message.Argument);
                DeviceStatus? status = reporters.TryGetValue(message.Device, out Func<DeviceStatus>? report) ? report() : null;
                link.Send(LinkMessage.NewAck(message.Id, accepted, message.Device, status));
            }

            // 2) 새로 생긴 Fault는 주기 보고를 기다리지 않고 알린다
            foreach (KeyValuePair<string, IFaultSource> pair in faultSources)
            {
                Fault? fault = pair.Value.Fault;
                if (fault is null) faulted.Remove(pair.Key);
                else if (faulted.Add(pair.Key)) link.Send(LinkMessage.NewEvent(pair.Key, Describe(fault)!));
            }

            // 3) 주기 상태 보고
            if (lastReport is null || now - lastReport.Value >= reportPeriod)
            {
                Dictionary<string, DeviceStatus> devices = new();
                foreach (KeyValuePair<string, Func<DeviceStatus>> pair in reporters)
                    devices.Add(pair.Key, pair.Value());
                link.Send(LinkMessage.NewStatusReport(devices));
                lastReport = now;
            }

            if (lastHeartbeat is null || now - lastHeartbeat.Value >= HeartbeatPeriod)
            {
                link.Send(LinkMessage.NewHeartbeat());
                lastHeartbeat = now;
            }
        }
        #endregion
    }
}
