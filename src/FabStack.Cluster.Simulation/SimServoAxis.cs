using FabStack.Core;
using System;

namespace FabStack.Cluster.Simulation
{
    // 가짜 서보 축: 스캔마다 속도만큼 목표 위치로 다가간다. 원점은 0
    public class SimServoAxis : IServoAxis
    {
        #region Fields
        private const double HomePosition = 0;

        private readonly double speed;              // 초당 이동량 (mm/s)
        private readonly double minPosition;        // 소프트 리밋
        private readonly double maxPosition;
        private readonly TimeSpan timeoutTime;      // 예상 이동 시간에 더해 주는 여유. 이만큼 더 지나도 못 가면 에러
        private readonly TimeSpan scanPeriod;
        private readonly OnDelayTimer timer;
        private TimeSpan deadline;                  // 이번 동작의 제한 시간 (예상 이동 시간 + 여유)
        #endregion

        #region Constructor
        public SimServoAxis(string name, double initPosition, double speed, double minPosition, double maxPosition,
                            TimeSpan timeoutTime, TimeSpan scanPeriod, IClock clock, IScanCycle scanCycle)
        {
            MovePermissive = new Permissive();
            State = AxisState.Unknown;
            Position = initPosition;
            Target = initPosition;

            Name = name;
            this.speed = speed;
            this.minPosition = minPosition;
            this.maxPosition = maxPosition;
            this.timeoutTime = timeoutTime;
            this.scanPeriod = scanPeriod;

            timer = new OnDelayTimer(clock);
            scanCycle.Register(Scan);
        }
        #endregion

        #region Properties
        public string Name { get; }

        public bool RespondsToCommand { get; set; } = true;   // false면 명령을 받고도 움직이지 않는다 (이상 상황 주입)

        public Permissive MovePermissive { get; }

        public AxisState State { get; private set; }

        public double Position { get; private set; }

        public double Target { get; private set; }

        public Fault? Fault { get; private set; }

        public bool StandStill
        {
            get => State is not (AxisState.Homing or AxisState.Moving);
        }
        #endregion

        #region Methods
        public bool Home()
        {
            if (!MovePermissive.IsAllowed || Fault is not null) return false;
            if (State == AxisState.Homing) return true;
            if (State == AxisState.Moving) return false;

            Begin(AxisState.Homing, HomePosition);
            return true;
        }

        public bool MoveTo(double position)
        {
            if (!MovePermissive.IsAllowed || Fault is not null) return false;
            if (State is AxisState.Unknown or AxisState.Homing) return false;       // 원점 복귀 전에는 위치를 믿을 수 없다
            if (position < minPosition || position > maxPosition) return false;     // 소프트 리밋
            if (State == AxisState.Moving) return position == Target;               // 같은 명령 재호출만 받는다
            if (position == Position) { Target = position; return true; }           // 이미 그 자리

            Begin(AxisState.Moving, position);
            return true;
        }

        public bool Stop()
        {
            if (Fault is not null) return false;
            if (StandStill) return true;

            State = State == AxisState.Homing ? AxisState.Unknown : AxisState.Ready;
            Target = Position;
            timer.Stop();
            return true;
        }

        private void Begin(AxisState moving, double target)
        {
            State = moving;
            Target = target;
            deadline = TimeSpan.FromSeconds(Math.Abs(target - Position) / speed) + timeoutTime;
            timer.Tick();
        }

        private void Scan()
        {
            if (Fault is not null) return;
            if (State != AxisState.Homing && State != AxisState.Moving) return;

            // 1) 정상 응답: 속도만큼 다가가고, 닿으면 정지
            if (RespondsToCommand)
            {
                double step = speed * scanPeriod.TotalSeconds;
                double remaining = Target - Position;
                if (Math.Abs(remaining) > step)
                {
                    Position += Math.Sign(remaining) * step;
                    return;
                }

                Position = Target;
                State = AxisState.Ready;
                timer.Stop();
                return;
            }

            // 2) 타임아웃: 제한 시간 안에 도착하지 못하면 에러 (래칭). 위치를 믿을 수 없으므로 원점 복귀부터 다시 해야 한다
            if (timer.ElapsedTime() >= deadline)
            {
                Fault = new Fault(Name, State == AxisState.Homing ? AxisFault.HomeTimeout : AxisFault.MoveTimeout, "응답 없음");
                State = AxisState.Unknown;
            }
        }

        public void ClearFault()
        {
            Fault = null;
            timer.Stop();
        }
        #endregion
    }

    public enum AxisFault
    {
        HomeTimeout,
        MoveTimeout
    }
}
