using System;
using System.Collections.Generic;
using FabStack.Core;

namespace FabStack.Cluster.Infrastructure
{
    // 미니 클러스터 툴(LL 1 + TM 1 + PM N)의 원격 장치 한 벌을 만든다.
    // 장치 이름은 장비(시뮬레이터) 쪽과 같아야 한다: "LL.Vent", "LL.Elevator", "TM.Robot", "PM1.Gas1" 등
    public static class RemoteCluster
    {
        public static ClusterDevices Create(RemoteEquipment equipment, int chamberCount, TimeSpan deviceTimeout,
                                            IClock clock, IScanCycle scanCycle)
        {
            RemoteValve Valve(string name) => new RemoteValve(name, equipment, deviceTimeout, clock, scanCycle);

            VacuumDevices Vacuum(string chamber) => new VacuumDevices(
                new RemotePump($"{chamber}.Pump", equipment, deviceTimeout, clock, scanCycle),
                Valve($"{chamber}.PumpValve"),
                Valve($"{chamber}.Vent"),
                new RemoteAnalogSensor($"{chamber}.Pressure", equipment, deviceTimeout, clock, scanCycle));

            LoadLockDevices loadLock = new LoadLockDevices(Valve("LL.AtmGate"), Valve("LL.VacGate"), Vacuum("LL"),
                                                           new RemoteServoAxis("LL.Elevator", equipment, deviceTimeout, clock, scanCycle));

            TransferDevices transfer = new TransferDevices(
                new RemoteRobot("TM.Robot", equipment, deviceTimeout, clock, scanCycle), Vacuum("TM"));

            List<ProcessDevices> chambers = new();
            for (int i = 1; i <= chamberCount; i++)
            {
                string name = $"PM{i}";
                chambers.Add(new ProcessDevices(
                    Valve($"{name}.Gate"),
                    Vacuum(name),
                    new RemoteHeater($"{name}.Heater", equipment, deviceTimeout, clock, scanCycle),
                    new IValve[] { Valve($"{name}.Gas1"), Valve($"{name}.Gas2"), Valve($"{name}.Gas3") }));
            }

            return new ClusterDevices(loadLock, transfer, chambers);
        }
    }
}
