using System;
using System.Collections.Generic;
using FabStack.Core;

namespace FabStack.Cluster
{
    // 장비 조립에 필요한 설정값
    public sealed record ClusterSettings(
        VacuumSetpoints Setpoints,              // 모든 챔버 공통
        TransitionTimeouts ModuleTimeouts,
        TransitionTimeouts ToolTimeouts,
        int SlotCount,                          // 카세트 슬롯 수
        ElevatorSetpoints? Elevator = null);    // LL Z축 위치. 주지 않으면 기본값

    // 장치 묶음으로 모듈과 장비를 조립한다.
    // 스캔은 등록 순서대로 돌기 때문에 장치 → 모듈 → 장비 순서로 만들어야 한다.
    // 그래서 장치는 이 메서드를 부르기 전에 이미 만들어져 있어야 한다.
    public static class ClusterBuilder
    {
        public static ClusterTool Build(ClusterDevices devices, ClusterSettings settings,
                                        ModeSelector mode, IClock clock, IScanCycle scanCycle,
                                        IProcessHistoryLog? history = null)
        {
            LoadLock loadLock = new LoadLock("LL", devices.LoadLock.AtmGate, devices.LoadLock.VacGate,
                                             Chamber("LL", devices.LoadLock.Vacuum, settings),
                                             devices.LoadLock.Elevator, settings.Elevator ?? ElevatorSetpoints.Default, settings.SlotCount,
                                             mode, settings.ModuleTimeouts, clock, scanCycle);

            TransferModule transferModule = new TransferModule("TM", devices.Transfer.Robot,
                                                               Chamber("TM", devices.Transfer.Vacuum, settings),
                                                               mode, settings.ModuleTimeouts, clock, scanCycle);

            List<ProcessChamber> processChambers = new();
            for (int i = 0; i < devices.Chambers.Count; i++)
            {
                ProcessDevices pm = devices.Chambers[i];
                string name = $"PM{i + 1}";
                processChambers.Add(new ProcessChamber(name, pm.Gate, Chamber(name, pm.Vacuum, settings), pm.Heater, pm.GasValves,
                                                       mode, settings.ModuleTimeouts, clock, scanCycle));
            }

            return new ClusterTool("Tool", loadLock, transferModule, processChambers, settings.SlotCount,
                                   mode, settings.ToolTimeouts, clock, scanCycle, history);
        }

        private static VacuumChamber Chamber(string name, VacuumDevices vacuum, ClusterSettings settings) =>
            new VacuumChamber(name, vacuum.Pump, vacuum.PumpValve, vacuum.VentValve, vacuum.Pressure, settings.Setpoints);
    }
}
