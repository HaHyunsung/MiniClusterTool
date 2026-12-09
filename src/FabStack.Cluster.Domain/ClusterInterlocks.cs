using System;
using FabStack.Core;

namespace FabStack.Cluster
{
    // 모듈과 모듈 사이의 인터락. 모듈은 서로를 모르므로, 둘 다 아는 조립 코드가 여기서 연결한다.
    public static class ClusterInterlocks
    {
        // TM과 이웃 챔버(LL/PM) 사이 게이트 하나를 연결한다. 게이트는 이웃 챔버 모듈이 소유한다.
        // 이웃 챔버 쪽 조건(그 챔버가 진공인가 등)은 그 모듈이 자기 생성자에서 등록한다.
        public static void ConnectGate(TransferModule tm, RobotStation station, IValve gate)
        {
            gate.OpenPermissive.AddCondition(() => tm.Chamber.IsAtVacuum, $"{tm.Name} 진공 아님");
            gate.ClosePermissive.AddCondition(() => tm.Robot.Target != station, $"{tm.Robot.Name} 진입 중");
            tm.Robot.AccessPermissive(station).AddCondition(() => gate.State == ValveState.Opened, $"{gate.Name} 닫힘");
            tm.Chamber.VentValve.OpenPermissive.AddCondition(() => gate.State == ValveState.Closed, $"{gate.Name} 열림");
        }

        // TM 로봇과 LL 카세트 엘리베이터(Z축)를 연결한다. 로봇 핸드가 카세트 안에 있는 동안 카세트가 움직이면 웨이퍼가 깨진다.
        // - 로봇이 LL에 들어가 있으면 Z축은 움직이지 않는다.
        // - Z축이 어느 슬롯 위치에 정지해 있지 않으면 로봇은 LL에 들어가지 않는다.
        public static void ConnectElevator(TransferModule tm, RobotStation station, LoadLock loadLock)
        {
            loadLock.Elevator.MovePermissive.AddCondition(() => tm.Robot.Target != station, $"{tm.Robot.Name} 진입 중");
            tm.Robot.AccessPermissive(station).AddCondition(() => loadLock.SlotAtTransferLevel is not null, $"{loadLock.Elevator.Name} 슬롯 위치 아님");
        }
    }
}
