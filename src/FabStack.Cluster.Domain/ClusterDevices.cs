using System.Collections.Generic;
using FabStack.Core;

namespace FabStack.Cluster
{
    // 장비를 조립할 때 넘기는 장치 묶음. 전부 인터페이스라 모의 장치든 통신 장치든 같은 방법으로 조립한다
    public sealed record VacuumDevices(IPump Pump, IValve PumpValve, IValve VentValve, IAnalogSensor Pressure);

    public sealed record LoadLockDevices(IValve AtmGate, IValve VacGate, VacuumDevices Vacuum, IServoAxis Elevator);

    public sealed record TransferDevices(IRobot Robot, VacuumDevices Vacuum);

    public sealed record ProcessDevices(IValve Gate, VacuumDevices Vacuum, IHeater Heater, IReadOnlyList<IValve> GasValves);

    public sealed record ClusterDevices(LoadLockDevices LoadLock, TransferDevices Transfer, IReadOnlyList<ProcessDevices> Chambers);
}
