using System;
using System.Collections.Generic;
using System.Globalization;
using FabStack.Core;

namespace FabStack.Cluster.Infrastructure
{
    public sealed class RemoteValve : RemoteDevice, IValve
    {
        #region Fields
        private ValveState moving = ValveState.Unknown;     // 응답 대기 중에 보여 줄 상태
        #endregion

        #region Properties
        public Permissive OpenPermissive { get; } = new();
        public Permissive ClosePermissive { get; } = new();
        public ValveState State => Fault is not null ? ValveState.Unknown : AwaitingAck ? moving : ReportedState(ValveState.Unknown);
        public bool StandStill => State is not (ValveState.Opening or ValveState.Closing);
        #endregion

        #region Constructor
        public RemoteValve(string name, RemoteEquipment equipment, TimeSpan timeout, IClock clock, IScanCycle scanCycle)
            : base(name, equipment, timeout, clock, scanCycle) { }
        #endregion

        #region Methods
        public bool Open()
        {
            if (!OpenPermissive.IsAllowed || Fault is not null) return false;
            if (State is ValveState.Opened or ValveState.Opening) return true;
            if (!Send("Open", completion: () => ReportedState(ValveState.Unknown) == ValveState.Opened)) return false;

            moving = ValveState.Opening;
            return true;
        }

        public bool Close()
        {
            if (!ClosePermissive.IsAllowed || Fault is not null) return false;
            if (State is ValveState.Closed or ValveState.Closing) return true;
            if (!Send("Close", completion: () => ReportedState(ValveState.Unknown) == ValveState.Closed)) return false;

            moving = ValveState.Closing;
            return true;
        }
        #endregion
    }

    public sealed class RemotePump : RemoteDevice, IPump
    {
        #region Fields
        private PumpState moving = PumpState.Unknown;
        #endregion

        #region Properties
        public Permissive RunPermissive { get; } = new();
        public Permissive StopPermissive { get; } = new();
        public PumpState State => Fault is not null ? PumpState.Unknown : AwaitingAck ? moving : ReportedState(PumpState.Unknown);
        public bool StandStill => State is not (PumpState.Starting or PumpState.Stopping);
        #endregion

        #region Constructor
        public RemotePump(string name, RemoteEquipment equipment, TimeSpan timeout, IClock clock, IScanCycle scanCycle)
            : base(name, equipment, timeout, clock, scanCycle) { }
        #endregion

        #region Methods
        public bool Run()
        {
            if (!RunPermissive.IsAllowed || Fault is not null) return false;
            if (State is PumpState.Running or PumpState.Starting) return true;
            if (!Send("Run", completion: () => ReportedState(PumpState.Unknown) == PumpState.Running)) return false;

            moving = PumpState.Starting;
            return true;
        }

        public bool Stop()
        {
            if (!StopPermissive.IsAllowed || Fault is not null) return false;
            if (State is PumpState.Stopped or PumpState.Stopping) return true;
            if (!Send("Stop", completion: () => ReportedState(PumpState.Unknown) == PumpState.Stopped)) return false;

            moving = PumpState.Stopping;
            return true;
        }
        #endregion
    }

    // 명령이 없는 장치. 값을 아직 못 받았으면 NaN(어떤 비교도 참이 되지 않는다)
    public sealed class RemoteAnalogSensor : RemoteDevice, IAnalogSensor
    {
        #region Properties
        public double RawValue => Value;
        public double Value => Reported?.Value ?? double.NaN;
        #endregion

        #region Constructor
        public RemoteAnalogSensor(string name, RemoteEquipment equipment, TimeSpan timeout, IClock clock, IScanCycle scanCycle)
            : base(name, equipment, timeout, clock, scanCycle) { }
        #endregion
    }

    public sealed class RemoteHeater : RemoteDevice, IHeater
    {
        #region Fields
        private double commandedTarget;
        #endregion

        #region Properties
        public Permissive OnPermissive { get; } = new();
        // 응답 대기 중에는 켜는 중이든 끄는 중이든 Ramping으로 보여 준다(도달도 꺼짐도 아직 아님)
        public HeaterState State => Fault is not null ? HeaterState.Unknown : AwaitingAck ? HeaterState.Ramping : ReportedState(HeaterState.Unknown);
        public double Temperature => Reported?.Value ?? double.NaN;
        public double Target => AwaitingAck ? commandedTarget : Reported?.Setpoint ?? commandedTarget;
        #endregion

        #region Constructor
        public RemoteHeater(string name, RemoteEquipment equipment, TimeSpan timeout, IClock clock, IScanCycle scanCycle)
            : base(name, equipment, timeout, clock, scanCycle) { }
        #endregion

        #region Methods
        // 승온 시간은 공정 스텝 타임아웃이 감시하므로 여기서는 완료 조건을 걸지 않는다
        public bool On(double target)
        {
            if (!OnPermissive.IsAllowed || Fault is not null) return false;
            if (!Send("On", target.ToString("R", CultureInfo.InvariantCulture))) return false;

            commandedTarget = target;
            return true;
        }

        public bool Off()
        {
            if (Fault is not null) return false;
            if (State == HeaterState.Off) return true;

            return Send("Off");
        }
        #endregion
    }

    public sealed class RemoteRobot : RemoteDevice, IRobot
    {
        #region Fields
        private readonly Dictionary<RobotStation, Permissive> accessPermissives = new();
        private RobotState moving = RobotState.Unknown;
        private RobotStation? commandedTarget;
        #endregion

        #region Properties
        public Permissive HomePermissive { get; } = new();
        public RobotState State => Fault is not null ? RobotState.Unknown : AwaitingAck ? moving : ReportedState(RobotState.Unknown);
        public bool HasWafer => Reported?.HasWafer ?? false;
        public RobotStation? Target => AwaitingAck ? commandedTarget : Reported?.Target is string name ? new RobotStation(name) : null;
        public bool StandStill => State is not (RobotState.Homing or RobotState.Moving);
        #endregion

        #region Constructor
        public RemoteRobot(string name, RemoteEquipment equipment, TimeSpan timeout, IClock clock, IScanCycle scanCycle)
            : base(name, equipment, timeout, clock, scanCycle) { }
        #endregion

        #region Methods
        // 진입 허용 조건은 제어기 쪽에서 판단한다(게이트 열림 등). 스테이션마다 하나, 처음 물어볼 때 만든다
        public Permissive AccessPermissive(RobotStation station)
        {
            if (!accessPermissives.TryGetValue(station, out Permissive? permissive))
            {
                permissive = new Permissive();
                accessPermissives.Add(station, permissive);
            }
            return permissive;
        }

        public bool Home()
        {
            if (!HomePermissive.IsAllowed || Fault is not null) return false;
            if (State is RobotState.Homing or RobotState.Ready) return true;
            if (State == RobotState.Moving) return false;
            if (!Send("Home", completion: IsReady)) return false;

            moving = RobotState.Homing;
            commandedTarget = null;
            return true;
        }

        public bool Pick(RobotStation station, int slot = 1)
        {
            if (HasWafer) return false;
            return Move("Pick", station, slot);
        }

        public bool Place(RobotStation station, int slot = 1)
        {
            if (!HasWafer) return false;
            return Move("Place", station, slot);
        }

        // 명령 인자는 "스테이션:슬롯" (예: "LL:3")
        private bool Move(string command, RobotStation station, int slot)
        {
            if (Fault is not null || State != RobotState.Ready) return false;
            if (slot < 1) return false;
            if (!AccessPermissive(station).IsAllowed) return false;
            if (!Send(command, $"{station.Name}:{slot}", completion: IsReady)) return false;

            moving = RobotState.Moving;
            commandedTarget = station;
            return true;
        }

        private bool IsReady() => ReportedState(RobotState.Unknown) == RobotState.Ready;
        #endregion
    }
}
