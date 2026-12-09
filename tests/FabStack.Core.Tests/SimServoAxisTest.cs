using System;

namespace FabStack.Core.Tests
{
    public class SimServoAxisTest
    {
        #region Fields
        private readonly SimServoAxis axis;
        private readonly FakeClock clock;
        private readonly FakeScanCycle scanCycle;
        #endregion

        #region Constructor
        public SimServoAxisTest()
        {
            clock = new FakeClock();
            scanCycle = new FakeScanCycle(clock, TimeSpan.FromMilliseconds(10));
            // 100 mm/s, 범위 0~200 mm, 시작 위치 35 mm (원점 복귀 전)
            axis = new SimServoAxis("Test Axis", initPosition: 35, speed: 100, minPosition: 0, maxPosition: 200,
                                    TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(10), clock, scanCycle);
        }
        #endregion

        #region Methods
        private void Home()
        {
            Assert.True(axis.Home());
            scanCycle.RunScans(TimeSpan.FromMilliseconds(400));
            Assert.Equal(AxisState.Ready, axis.State);
        }

        [Fact]
        public void BeforeHoming_MoveRejected_HomeGoesToZero()
        {
            Assert.Equal(AxisState.Unknown, axis.State);
            Assert.False(axis.MoveTo(50));                              // 원점 복귀 전에는 위치를 믿을 수 없다

            Assert.True(axis.Home());
            Assert.Equal(AxisState.Homing, axis.State);
            Assert.False(axis.StandStill);
            Assert.False(axis.MoveTo(50));                              // 원점 복귀 중에도 거부

            scanCycle.RunScans(TimeSpan.FromMilliseconds(400));         // 35 mm / 100 mm/s = 0.35초
            Assert.Equal(AxisState.Ready, axis.State);
            Assert.Equal(0, axis.Position);
        }

        [Fact]
        public void MoveTo_TravelsAtSpeed_ThenReadyAtTarget()
        {
            Home();

            Assert.True(axis.MoveTo(50));
            Assert.Equal(AxisState.Moving, axis.State);
            Assert.Equal(50, axis.Target);
            Assert.True(axis.MoveTo(50));                               // 같은 명령 재호출은 받는다
            Assert.False(axis.MoveTo(80));                              // 이동 중 다른 목표는 거부

            scanCycle.RunScans(TimeSpan.FromMilliseconds(200));         // 0.2초면 20 mm
            Assert.Equal(AxisState.Moving, axis.State);
            Assert.InRange(axis.Position, 19, 21);

            scanCycle.RunScans(TimeSpan.FromMilliseconds(400));
            Assert.Equal(AxisState.Ready, axis.State);
            Assert.Equal(50, axis.Position);                            // 목표 위치에 정확히 선다

            Assert.True(axis.MoveTo(50));                               // 이미 그 자리면 바로 완료
            Assert.Equal(AxisState.Ready, axis.State);
        }

        [Fact]
        public void MoveTo_OutOfSoftLimit_Rejected()
        {
            Home();

            Assert.False(axis.MoveTo(-1));
            Assert.False(axis.MoveTo(200.5));
            Assert.Equal(AxisState.Ready, axis.State);
            Assert.Null(axis.Fault);
        }

        [Fact]
        public void MovePermissive_Blocked_RejectsHomeAndMove()
        {
            bool allowed = false;
            axis.MovePermissive.AddCondition(() => allowed, "인터락");

            Assert.False(axis.Home());
            allowed = true;
            Home();
            allowed = false;
            Assert.False(axis.MoveTo(50));
            Assert.Equal(0, axis.Position);
        }

        [Fact]
        public void Stop_WhileMoving_HoldsPosition_WhileHoming_BackToUnknown()
        {
            Home();
            Assert.True(axis.MoveTo(100));
            scanCycle.RunScans(TimeSpan.FromMilliseconds(300));

            Assert.True(axis.Stop());
            Assert.Equal(AxisState.Ready, axis.State);
            double stoppedAt = axis.Position;
            Assert.InRange(stoppedAt, 29, 31);
            scanCycle.RunScans(TimeSpan.FromMilliseconds(300));
            Assert.Equal(stoppedAt, axis.Position);
            Assert.Equal(stoppedAt, axis.Target);

            Assert.True(axis.Home());
            scanCycle.RunScans(TimeSpan.FromMilliseconds(100));
            Assert.True(axis.Stop());
            Assert.Equal(AxisState.Unknown, axis.State);                // 원점 복귀를 마치지 못했다
        }

        [Fact]
        public void NoResponse_MoveTimeout_Fault_ThenNeedsHomingAgain()
        {
            Home();
            axis.RespondsToCommand = false;

            Assert.True(axis.MoveTo(50));
            scanCycle.RunScans(TimeSpan.FromMilliseconds(900));         // 예상 0.5초 + 여유 0.5초 전
            Assert.Null(axis.Fault);
            scanCycle.RunScans(TimeSpan.FromMilliseconds(200));

            Assert.NotNull(axis.Fault);
            Assert.Equal(AxisFault.MoveTimeout, axis.Fault.Code);
            Assert.Equal(AxisState.Unknown, axis.State);
            Assert.False(axis.MoveTo(50));                              // Fault 중 거부

            axis.RespondsToCommand = true;
            axis.ClearFault();
            Assert.False(axis.MoveTo(50));                              // 해제해도 원점 복귀 전
            Home();
            Assert.True(axis.MoveTo(50));
        }
        #endregion
    }
}
