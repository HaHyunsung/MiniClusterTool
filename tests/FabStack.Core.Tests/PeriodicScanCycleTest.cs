using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FabStack.Cluster.Infrastructure;

namespace FabStack.Core.Tests
{
    // 실제 시간으로 도는 스캔 사이클. 타이밍에 기대지 않도록 "언젠가 도달"만 확인한다
    public class PeriodicScanCycleTest
    {
        private static async Task WaitUntil(Func<bool> condition)
        {
            DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (!condition() && DateTime.UtcNow < deadline)
                await Task.Delay(10);
            Assert.True(condition());
        }

        [Fact]
        public async Task Start_CallsRegisteredScans_InOrder_EveryCycle()
        {
            PeriodicScanCycle scanCycle = new PeriodicScanCycle(TimeSpan.FromMilliseconds(10));
            List<string> calls = new();
            scanCycle.Register(() => calls.Add("A"));
            scanCycle.Register(() => calls.Add("B"));

            scanCycle.Start();
            await WaitUntil(() => scanCycle.ScanCount >= 3);
            await scanCycle.StopAsync();

            Assert.True(calls.Count >= 6);
            for (int i = 0; i < calls.Count; i++)
                Assert.Equal(i % 2 == 0 ? "A" : "B", calls[i]);

            long stoppedAt = scanCycle.ScanCount;                       // 정지 후에는 더 돌지 않는다
            await Task.Delay(50);
            Assert.Equal(stoppedAt, scanCycle.ScanCount);
        }

        [Fact]
        public async Task Register_AfterStart_Throws()
        {
            PeriodicScanCycle scanCycle = new PeriodicScanCycle(TimeSpan.FromMilliseconds(10));
            scanCycle.Start();

            Assert.Throws<InvalidOperationException>(() => scanCycle.Register(() => { }));
            Assert.Throws<InvalidOperationException>(() => scanCycle.Start());

            await scanCycle.StopAsync();
        }

        [Fact]
        public async Task Invoke_NeverOverlapsWithScan()
        {
            PeriodicScanCycle scanCycle = new PeriodicScanCycle(TimeSpan.FromMilliseconds(1));
            bool inside = false;
            bool overlapped = false;
            scanCycle.Register(() =>
            {
                if (inside) overlapped = true;
                inside = true;
                Thread.SpinWait(2000);
                inside = false;
            });

            scanCycle.Start();
            for (int i = 0; i < 200; i++)
            {
                scanCycle.Invoke(() =>
                {
                    if (inside) overlapped = true;
                    inside = true;
                    Thread.SpinWait(2000);
                    inside = false;
                });
            }
            await WaitUntil(() => scanCycle.ScanCount >= 3);
            await scanCycle.StopAsync();

            Assert.False(overlapped);
            Assert.Null(scanCycle.Failure);
        }

        [Fact]
        public async Task ScanThrows_StopsAndKeepsFailure()
        {
            PeriodicScanCycle scanCycle = new PeriodicScanCycle(TimeSpan.FromMilliseconds(10));
            scanCycle.Register(() => throw new InvalidOperationException("boom"));

            scanCycle.Start();
            await WaitUntil(() => scanCycle.Failure is not null);

            Assert.IsType<InvalidOperationException>(scanCycle.Failure);
            Assert.Equal(0, scanCycle.ScanCount);
            await scanCycle.StopAsync();
        }
    }
}
