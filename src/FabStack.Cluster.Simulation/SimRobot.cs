using FabStack.Core;
using System;
using System.Collections.Generic;

namespace FabStack.Cluster.Simulation
{
    public class SimRobot : IRobot
    {
        #region Fields
        private enum Motion { None, Pick, Place }

        private readonly TimeSpan workingTime;
        private readonly TimeSpan timeoutTime;
        private readonly OnDelayTimer timer;
        private readonly Dictionary<RobotStation, Permissive> accessPermissives = new();
        private Motion motion = Motion.None;
        #endregion

        #region Constructor
        public SimRobot(string name, RobotState initState, bool hasWafer, TimeSpan workingTime, TimeSpan timeoutTime, IClock clock, IScanCycle scanCycle)
        {
            HomePermissive = new Permissive();
            State = initState;
            HasWafer = hasWafer;

            Name = name;
            this.workingTime = workingTime;
            this.timeoutTime = timeoutTime;

            timer = new OnDelayTimer(clock);
            scanCycle.Register(Scan);
        }
        #endregion

        #region Properties
        public string Name { get; }

        public bool RespondsToCommand { get; set; } = true;   // false면 명령을 받고도 응답하지 않는다 (이상 상황 주입)

        public Permissive HomePermissive { get; }

        public RobotState State { get; private set; }

        public bool HasWafer { get; private set; }

        public RobotStation? Target { get; private set; }

        public int Slot { get; private set; } = 1;            // 마지막으로 명령받은 슬롯 번호

        public Fault? Fault { get; private set; }

        public bool StandStill
        {
            get => State is not (RobotState.Homing or RobotState.Moving);
        }
        #endregion

        #region Methods
        // 스테이션마다 Permissive 하나. 처음 물어볼 때 만든다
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
            if (State == RobotState.Homing || State == RobotState.Ready) return true;
            if (State == RobotState.Moving) return false;

            State = RobotState.Homing;
            timer.Tick();

            return true;
        }

        // 운전자가 암 위의 웨이퍼를 손으로 꺼낸 상황 (시뮬레이터에서 주입)
        public void RemoveWafer() => HasWafer = false;

        public bool Pick(RobotStation station, int slot = 1) => StartMotion(Motion.Pick, station, slot);

        public bool Place(RobotStation station, int slot = 1) => StartMotion(Motion.Place, station, slot);

        private bool StartMotion(Motion requested, RobotStation station, int slot)
        {
            if (Fault is not null) return false;
            if (slot < 1) return false;
            if (State == RobotState.Moving && motion == requested && Target == station && Slot == slot) return true;   // 같은 명령 재호출
            if (State != RobotState.Ready) return false;
            if (requested == Motion.Pick && HasWafer) return false;
            if (requested == Motion.Place && !HasWafer) return false;
            if (!AccessPermissive(station).IsAllowed) return false;

            State = RobotState.Moving;
            motion = requested;
            Target = station;
            Slot = slot;
            timer.Tick();

            return true;
        }

        private void Scan()
        {
            if (Fault is not null) return;
            if (State != RobotState.Homing && State != RobotState.Moving) return;

            TimeSpan elapsed = timer.ElapsedTime();

            // 1) 정상 응답: 동작 시간이 지나면 완료
            if (RespondsToCommand && elapsed >= workingTime)
            {
                if (State == RobotState.Moving)
                    HasWafer = motion == Motion.Pick;

                motion = Motion.None;
                Target = null;
                State = RobotState.Ready;
                timer.Stop();
                return;
            }

            // 2) 타임아웃: 에러 래칭. Target은 남겨 둔다(암이 스테이션 안에 있을 수 있으므로 게이트를 닫으면 안 됨)
            if (elapsed >= timeoutTime)
            {
                Fault = new Fault(Name, State == RobotState.Homing ? RobotFault.HomeTimeout : RobotFault.MotionTimeout, "응답 없음");
                State = RobotState.Unknown;
                motion = Motion.None;
            }
        }

        public void ClearFault()
        {
            Fault = null;
            timer.Stop();
        }
        #endregion
    }

    public enum RobotFault
    {
        HomeTimeout,
        MotionTimeout
    }
}
