using System;
using FabStack.Core;

namespace FabStack.Cluster.Simulation
{
    // 가짜 물리: 스캔마다 펌프·밸브 상태를 보고 압력 센서 값을 바꾼다.
    // 펌프 Running AND 펌핑 밸브 Opened AND 벤트 Closed → 감압. 벤트 Opened → 승압.
    // 감압은 1 Torr까지는 일정한 속도로, 그 아래는 일정 시간마다 한 자릿수씩 내려간다(실제 펌핑 곡선처럼 끝이 길다).
    // 테스트와 시뮬레이터가 같이 쓴다.
    public sealed class SimVacuumModel
    {
        #region Fields
        private const double RoughingLimit = 1.0;   // 이 압력 아래부터 자릿수 단위로 내려간다

        private readonly SimAnalogSensor sensor;
        private readonly IPump pump;
        private readonly IValve pumpValve;
        private readonly IValve ventValve;
        private readonly double pumpRate;        // 초당 감압량
        private readonly double ventRate;        // 초당 승압량
        private readonly double basePressure;    // 최저 도달 압력
        private readonly double atmPressure;     // 대기압
        private readonly TimeSpan scanPeriod;
        private readonly double decadeFactor;    // 1 Torr 아래에서 한 스캔마다 곱하는 값
        #endregion

        #region Properties
        public bool PumpEffective { get; set; } = true;    // false면 펌핑해도 압력이 안 내려감 (압력 도달 실패)
        #endregion

        #region Constructor
        public SimVacuumModel(SimAnalogSensor sensor, IPump pump, IValve pumpValve, IValve ventValve,
                               double pumpRate, double ventRate, double basePressure, double atmPressure,
                               TimeSpan scanPeriod, IScanCycle scanCycle)
        {
            this.sensor = sensor;
            this.pump = pump;
            this.pumpValve = pumpValve;
            this.ventValve = ventValve;
            this.pumpRate = pumpRate;
            this.ventRate = ventRate;
            this.basePressure = basePressure;
            this.atmPressure = atmPressure;
            this.scanPeriod = scanPeriod;

            // 1 Torr 아래: (100 / 감압 속도)초마다 1/10. 감압 속도 200 Torr/s면 0.5초에 한 자릿수
            double decadeSeconds = 100 / pumpRate;
            decadeFactor = Math.Pow(10, -scanPeriod.TotalSeconds / decadeSeconds);

            scanCycle.Register(Scan);
        }
        #endregion

        #region Methods
        private void Scan()
        {
            double dt = scanPeriod.TotalSeconds;

            if (ventValve.State == ValveState.Opened)
                sensor.Value = Math.Min(atmPressure, sensor.Value + ventRate * dt);
            else if (PumpEffective && pump.State == PumpState.Running && pumpValve.State == ValveState.Opened)
                sensor.Value = Math.Max(basePressure, sensor.Value > RoughingLimit + pumpRate * dt ? sensor.Value - pumpRate * dt
                                                      : sensor.Value > RoughingLimit ? RoughingLimit
                                                      : sensor.Value * decadeFactor);
        }
        #endregion
    }
}
