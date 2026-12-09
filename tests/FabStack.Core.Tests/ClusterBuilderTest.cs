using System;
using System.Collections.Generic;
using System.Linq;
using FabStack.Core;
using FabStack.Cluster;

namespace FabStack.Core.Tests
{
    // 시뮬레이터와 같은 방법(SimCluster + ClusterBuilder)으로 조립한 장비가 끝까지 도는지 확인한다
    public class ClusterBuilderTest
    {
        private sealed class CapturingHistory : IWaferHistoryLog
        {
            public List<WaferProcessRecord> Records { get; } = new();
            public void Record(WaferProcessRecord record) => Records.Add(record);
        }

        [Fact]
        public void BuiltFromSimCluster_ThreeWafers_AllProcessed_AndRecorded()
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
                WaferCount: 3,
                CassetteId: "CST-T");
            CapturingHistory history = new CapturingHistory();
            ClusterTool tool = ClusterBuilder.Build(sim.Devices, settings, new ModeSelector(OperationMode.Auto), clock, scanCycle, history);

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

            // 처리 이력: 웨이퍼마다 한 건, 처리한 챔버와 시각, 레시피 버전
            Assert.Equal(new[] { 1, 2, 3 }, history.Records.Select(r => r.WaferId).OrderBy(id => id));
            Assert.All(history.Records, r =>
            {
                Assert.Equal("CST-T", r.CassetteId);
                Assert.Equal(WaferResult.Processed, r.Result);
                Assert.Equal("Test", r.RecipeName);
                Assert.Equal(1, r.RecipeVersion);
                Assert.True(r.EndedAt - r.StartedAt >= TimeSpan.FromSeconds(1));   // 유지 시간 이상
                Assert.Equal(tool.Cassette.Wafers[r.WaferId - 1].ProcessedBy, r.Chamber);
            });
        }
    }
}
