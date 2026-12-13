using System;
using System.Collections.Generic;
using System.Linq;
using FabStack.Core;
using FabStack.Cluster;
using FabStack.Cluster.Infrastructure;

namespace FabStack.Core.Tests
{
    // 시뮬레이터와 같은 방법(SimCluster + ClusterBuilder)으로 조립한 장비가 끝까지 도는지 확인한다
    public class ClusterBuilderTest
    {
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
                SlotCount: 5);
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
            RunUntil(() => tool.LoadPermissive.IsAllowed, TimeSpan.FromSeconds(60));      // LL 문이 열리면 투입
            Assert.True(tool.LoadLot("LOT-T"));
            Assert.True(tool.StartLot(TestLots.Job(3, TestLots.Process(holdSeconds: 1))));
            RunUntil(() => tool.LotState == LotState.Completed && tool.State == OperationState.Idle, TimeSpan.FromSeconds(300));

            Assert.Equal(new ToolLayout(5, new[] { new ChamberLayout("PM1", 3), new ChamberLayout("PM2", 3) }).SlotCount, tool.Layout.SlotCount);
            Assert.Equal(new[] { new ChamberLayout("PM1", 3), new ChamberLayout("PM2", 3) }, tool.Layout.Chambers);
            Assert.Equal(3, tool.Cassette!.Wafers.Count(w => w.State == WaferState.Processed));
            Assert.Null(tool.Fault);

            // 처리 이력: 웨이퍼마다 한 건, 처리한 챔버와 시각, 레시피 버전
            Assert.Equal(new[] { 1, 2, 3 }, history.Wafers.Select(r => r.WaferId).OrderBy(id => id));
            Assert.All(history.Wafers, r =>
            {
                Assert.Equal("LOT-T", r.LotId);
                Assert.Equal(WaferResult.Processed, r.Result);
                Assert.Equal("Test", r.RecipeName);
                Assert.Equal(1, r.RecipeVersion);
                Assert.True(r.EndedAt - r.StartedAt >= TimeSpan.FromSeconds(1));   // 유지 시간 이상
                Assert.Equal(tool.Cassette.Wafers[r.WaferId - 1].ProcessedBy, r.Chamber);
            });
            Assert.Equal(LotResult.Completed, Assert.Single(history.Lots).Result);
        }

        // 시연용 레시피(ALD 사이클 공정 + 4매 랏)가 기본 장비 구성에서 검증을 통과하고, 데모 속도로 2분 안에 끝난다
        [Fact]
        public void DemoRecipes_PassValidation_AndLotFinishesWithinTwoMinutesAtDemoSpeed()
        {
            TimeSpan scan = TimeSpan.FromMilliseconds(10);
            FakeClock clock = new FakeClock();
            FakeScanCycle scanCycle = new FakeScanCycle(clock, scan);

            SimCluster sim = new SimCluster(SimTimings.Demo, chamberCount: 2, clock, scanCycle);
            ClusterSettings settings = new ClusterSettings(
                Setpoints: new VacuumSetpoints(VacuumLimit: 0.1, AtmosphereLimit: 750,
                                               PumpDownTimeout: TimeSpan.FromSeconds(20), VentTimeout: TimeSpan.FromSeconds(20)),
                ModuleTimeouts: new TransitionTimeouts(Aborting: TimeSpan.FromSeconds(5)),
                ToolTimeouts: new TransitionTimeouts(Aborting: TimeSpan.FromSeconds(10)),
                SlotCount: 10);
            CapturingHistory history = new CapturingHistory();
            ClusterTool tool = ClusterBuilder.Build(sim.Devices, settings, new ModeSelector(OperationMode.Auto), clock, scanCycle, history);

            ProcessRecipe process = DemoRecipes.Process();
            LotRecipe lot = DemoRecipes.Lot();
            Assert.Empty(RecipeRules.Validate(process, tool.Layout));
            Assert.Empty(RecipeRules.Validate(lot, name => name == process.Name ? process : null, tool.Layout));
            Assert.Equal(8, process.Steps.Count);                       // 4스텝 x 2사이클
            Assert.Equal(TimeSpan.FromSeconds(10), process.TotalTime);
            Assert.Equal(new[] { 1, 2, 3, 4 }, lot.Slots.Select(slot => slot.Slot));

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

            Assert.True(tool.Abort());
            RunUntil(() => tool.State == OperationState.Aborted, TimeSpan.FromSeconds(10));
            Assert.True(tool.Home());
            RunUntil(() => tool.State == OperationState.Homed, TimeSpan.FromSeconds(30));
            Assert.True(tool.Run());
            RunUntil(() => tool.LoadPermissive.IsAllowed, TimeSpan.FromSeconds(60));
            Assert.True(tool.LoadLot("LOT-DEMO"));

            DateTimeOffset startedAt = clock.Now;
            Assert.True(tool.StartLot(new LotJob(lot, new Dictionary<string, ProcessRecipe> { [process.Name] = process })));
            RunUntil(() => tool.LotState == LotState.Completed && tool.State == OperationState.Idle, TimeSpan.FromSeconds(300));
            TimeSpan took = clock.Now - startedAt;

            Assert.InRange(took, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(120));
            Assert.Equal(4, tool.Cassette!.Wafers.Count(w => w.State == WaferState.Processed));
            Assert.Equal(new[] { "PM1", "PM2" }, history.Wafers.Select(r => r.Chamber).Distinct().OrderBy(name => name));   // 두 챔버를 다 쓴다
            Assert.Null(tool.Fault);
        }
    }
}
