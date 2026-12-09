using System;
using System.Linq;
using FabStack.Core;
using FabStack.Cluster;

namespace FabStack.Core.Tests
{
    // 시뮬레이터와 같은 방법(SimCluster + ClusterBuilder)으로 조립한 장비가 끝까지 도는지 확인한다
    public class ClusterBuilderTest
    {
        [Fact]
        public void BuiltFromSimCluster_ThreeWafers_AllProcessed()
        {
            TimeSpan scan = TimeSpan.FromMilliseconds(10);
            FakeClock clock = new FakeClock();
            FakeScanCycle scanCycle = new FakeScanCycle(clock, scan);

            SimCluster sim = new SimCluster(SimTimings.Demo, chamberCount: 2, clock, scanCycle);
            ClusterSettings settings = new ClusterSettings(
                Setpoints: new VacuumSetpoints(VacuumLimit: 0.1, AtmosphereLimit: 750,
                                               PumpDownTimeout: TimeSpan.FromSeconds(10), VentTimeout: TimeSpan.FromSeconds(10)),
                ModuleTimeouts: new TransitionTimeouts(Aborting: TimeSpan.FromSeconds(5)),
                ToolTimeouts: new TransitionTimeouts(Aborting: TimeSpan.FromSeconds(10)),
                Recipe: new ProcessRecipe("Test", Temperature: 200, GasOpen: new[] { true, false, true },
                                          HoldTime: TimeSpan.FromSeconds(1), RampTimeout: TimeSpan.FromSeconds(10)),
                WaferCount: 3);
            ClusterTool tool = ClusterBuilder.Build(sim.Devices, settings, new ModeSelector(OperationMode.Auto), clock, scanCycle);

            void RunUntil(Func<bool> condition, TimeSpan max)
            {
                TimeSpan elapsed = TimeSpan.Zero;
                while (!condition() && elapsed < max)
                {
                    scanCycle.RunScans(scan);
                    elapsed += scan;
                }
                Assert.True(condition(), $"조건 미충족. Tool={tool.State}/{tool.CurrentStep?.Name}, Fault={tool.Fault}");
            }

            Assert.Equal(2, tool.ProcessChambers.Count);
            Assert.Equal("PM2", tool.ProcessChambers[1].Name);

            Assert.True(tool.Abort());
            RunUntil(() => tool.State == OperationState.Aborted, TimeSpan.FromSeconds(10));
            Assert.True(tool.Home());
            RunUntil(() => tool.State == OperationState.Homed, TimeSpan.FromSeconds(30));
            Assert.True(tool.Run());
            RunUntil(() => tool.Cassette.IsComplete && tool.State == OperationState.Idle, TimeSpan.FromSeconds(300));

            Assert.Equal(3, tool.Cassette.Wafers.Count(w => w.State == WaferState.Processed));
            Assert.Null(tool.Fault);
        }
    }
}
