using System;
using System.Collections.Generic;
using FabStack.Cluster;

namespace FabStack.Cluster.Simulation
{
    // 모의 장치의 동작 시간과 물리 모델 속도
    public sealed record SimTimings(
        TimeSpan ScanPeriod,            // 물리 모델이 한 스캔에 진행하는 시간
        TimeSpan ValveTime,             // 밸브 개폐 시간
        TimeSpan PumpTime,              // 펌프 기동·정지 시간
        TimeSpan RobotTime,             // 로봇 Home/Pick/Place 시간
        TimeSpan DeviceTimeout,         // 장치 응답 타임아웃
        double PumpRate,                // 초당 감압량
        double VentRate,                // 초당 승압량
        double HeaterRampRate,          // 초당 승온량
        double AxisSpeed)               // 서보 축 초당 이동량 (mm/s)
    {
        // 사람이 눈으로 따라갈 수 있는 속도 (실시간 데모용).
        // 펌핑은 약 5.5초(760 Torr / 200 + 1 Torr 아래 1.5초), 벤트는 약 4초, 히터 승온이 약 3.5초(175도 / 50),
        // LL Z축은 슬롯 한 칸(10 mm)에 0.2초
        public static SimTimings Demo { get; } = new(
            ScanPeriod: TimeSpan.FromMilliseconds(10),
            ValveTime: TimeSpan.FromMilliseconds(600),
            PumpTime: TimeSpan.FromSeconds(1),
            RobotTime: TimeSpan.FromSeconds(2),
            DeviceTimeout: TimeSpan.FromSeconds(3),
            PumpRate: 200, VentRate: 200, HeaterRampRate: 50, AxisSpeed: 50);
    }

    // 미니 클러스터 툴(LL 1 + TM 1 + PM N)의 모의 장치 한 벌.
    // Devices는 조립용 인터페이스 묶음이고, 나머지 속성은 이상 상황을 주입할 때 쓰는 실제 모의 객체다.
    public sealed class SimCluster
    {
        #region Fields
        private const double AtmPressure = 760;
        private const double BasePressure = 0.001;
        private const double RoomTemperature = 25;
        private const double ElevatorTravel = 200;      // LL Z축 이동 범위 (mm). 원점은 맨 아래 0

        private readonly SimTimings timings;
        private readonly IClock clock;
        private readonly IScanCycle scanCycle;
        private readonly Dictionary<string, SimValve> valves = new();
        private readonly Dictionary<string, SimPump> pumps = new();
        private readonly Dictionary<string, SimAnalogSensor> sensors = new();
        private readonly Dictionary<string, SimVacuumModel> vacuumModels = new();
        private readonly Dictionary<string, SimHeater> heaters = new();
        private readonly Dictionary<string, SimServoAxis> axes = new();
        #endregion

        #region Properties
        public ClusterDevices Devices { get; }
        public SimRobot Robot { get; }
        public IReadOnlyDictionary<string, SimValve> Valves => valves;                  // 키: 장치 이름 (예: "LL.Vent")
        public IReadOnlyDictionary<string, SimPump> Pumps => pumps;                     // 키: 장치 이름 (예: "LL.Pump")
        public IReadOnlyDictionary<string, SimAnalogSensor> Sensors => sensors;         // 키: 장치 이름 (예: "LL.Pressure")
        public IReadOnlyDictionary<string, SimVacuumModel> VacuumModels => vacuumModels;// 키: 챔버 이름 (예: "LL")
        public IReadOnlyDictionary<string, SimHeater> Heaters => heaters;               // 키: 챔버 이름 (예: "PM1")
        public IReadOnlyDictionary<string, SimServoAxis> Axes => axes;                  // 키: 장치 이름 (예: "LL.Elevator")
        public SimServoAxis Elevator { get; }                                           // LL 카세트 엘리베이터(Z축)
        #endregion

        #region Constructor
        public SimCluster(SimTimings timings, int chamberCount, IClock clock, IScanCycle scanCycle)
        {
            this.timings = timings;
            this.clock = clock;
            this.scanCycle = scanCycle;

            Elevator = new SimServoAxis("LL.Elevator", initPosition: 0, timings.AxisSpeed, minPosition: 0, maxPosition: ElevatorTravel,
                                        timings.DeviceTimeout, timings.ScanPeriod, clock, scanCycle);
            axes.Add(Elevator.Name, Elevator);
            LoadLockDevices loadLock = new LoadLockDevices(Valve("LL.AtmGate"), Valve("LL.VacGate"), Vacuum("LL"), Elevator);

            Robot = new SimRobot("TM.Robot", RobotState.Unknown, hasWafer: false,
                                 timings.RobotTime, timings.DeviceTimeout, clock, scanCycle);
            TransferDevices transfer = new TransferDevices(Robot, Vacuum("TM"));

            List<ProcessDevices> chambers = new();
            for (int i = 1; i <= chamberCount; i++)
            {
                string name = $"PM{i}";
                SimValve gate = Valve($"{name}.Gate");
                VacuumDevices vacuum = Vacuum(name);
                SimHeater heater = new SimHeater($"{name}.Heater", RoomTemperature, timings.HeaterRampRate, tolerance: 1,
                                                 timings.ScanPeriod, scanCycle);
                heaters.Add(name, heater);
                IValve[] gases = { Valve($"{name}.Gas1"), Valve($"{name}.Gas2"), Valve($"{name}.Gas3") };

                chambers.Add(new ProcessDevices(gate, vacuum, heater, gases));
            }

            Devices = new ClusterDevices(loadLock, transfer, chambers);
        }
        #endregion

        #region Methods
        private SimValve Valve(string name)
        {
            SimValve valve = new SimValve(name, ValveState.Closed, timings.ValveTime, timings.DeviceTimeout, clock, scanCycle);
            valves.Add(name, valve);
            return valve;
        }

        // 펌프·펌핑 밸브·벤트·압력 센서와 그 사이의 물리 모델. 초기 압력은 대기압
        private VacuumDevices Vacuum(string chamberName)
        {
            SimPump pump = new SimPump($"{chamberName}.Pump", PumpState.Stopped, timings.PumpTime, timings.DeviceTimeout, clock, scanCycle);
            pumps.Add(pump.Name, pump);
            SimValve pumpValve = Valve($"{chamberName}.PumpValve");
            SimValve ventValve = Valve($"{chamberName}.Vent");
            SimAnalogSensor pressure = new SimAnalogSensor($"{chamberName}.Pressure", AtmPressure, -1, 1000, scanCycle);
            sensors.Add(pressure.Name, pressure);

            vacuumModels.Add(chamberName, new SimVacuumModel(pressure, pump, pumpValve, ventValve,
                                                             timings.PumpRate, timings.VentRate, BasePressure, AtmPressure,
                                                             timings.ScanPeriod, scanCycle));

            return new VacuumDevices(pump, pumpValve, ventValve, pressure);
        }
        #endregion
    }
}
