using System;
using System.Collections.Generic;
using System.Text;

namespace FabStack.Core.Tests
{
    public class SimValveTest
    {
        #region Fields
        private readonly SimValve valve;
        private readonly FakeClock clock;
        private readonly FakeScanCycle scanCycle;

        #endregion

        #region Constructor
        public SimValveTest()
        {
            clock = new FakeClock();
            scanCycle = new FakeScanCycle(clock, TimeSpan.FromMilliseconds(10));
            valve = new SimValve("Test Valve", ValveState.Closed, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(1000), clock, scanCycle);
        }
        #endregion

        #region Properties
        #endregion

        #region Methods
        [Fact]
        public void ValveOpen()
        {
            valve.Open();
            scanCycle.RunScans(TimeSpan.FromMilliseconds(100));
            Assert.Equal(ValveState.Opened, valve.State);
        }

        [Fact]
        public void ValveTimeout()
        {
            valve.RespondsToCommand = false;
            valve.Open();
            scanCycle.RunScans(TimeSpan.FromMilliseconds(1100));
            Assert.Equal(ValveState.Unknown, valve.State);
            Assert.True(valve.Fault is not null);
            Assert.Equal(ValveFault.OpenTimeout, valve.Fault.Code);
        }
        #endregion
    }
}
