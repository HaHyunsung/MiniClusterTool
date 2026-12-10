using FabStack.Core;
using System;

namespace FabStack.Cluster.Simulation
{
    // 가짜 히터: 스캔마다 승온율만큼 목표 온도로 접근한다. 꺼지면 같은 속도로 상온까지 식는다.
    public class SimHeater : IHeater
    {
        #region Fields
        private readonly double ambient;         // 상온 (초기 온도)
        private readonly double rampRate;        // 초당 온도 변화량
        private readonly double tolerance;       // 도달 판정 허용 오차
        private readonly TimeSpan scanPeriod;
        #endregion

        #region Constructor
        public SimHeater(string name, double initTemperature, double rampRate, double tolerance, TimeSpan scanPeriod, IScanCycle scanCycle)
        {
            OnPermissive = new Permissive();
            State = HeaterState.Off;
            Temperature = initTemperature;

            Name = name;
            ambient = initTemperature;
            this.rampRate = rampRate;
            this.tolerance = tolerance;
            this.scanPeriod = scanPeriod;

            scanCycle.Register(Scan);
        }
        #endregion

        #region Properties
        public string Name { get; }

        public bool HeatEffective { get; set; } = true;    // false면 켜도 온도가 안 올라감 (승온 실패)

        public Permissive OnPermissive { get; }

        public HeaterState State { get; private set; }

        public double Temperature { get; private set; }

        public double Target { get; private set; }

        public Fault? Fault { get; private set; }
        #endregion

        #region Methods
        public bool On(double target)
        {
            if (!OnPermissive.IsAllowed || Fault is not null) return false;

            Target = target;
            State = IsAtTarget ? HeaterState.AtTarget : HeaterState.Ramping;
            return true;
        }

        public bool Off()
        {
            if (Fault is not null) return false;

            State = HeaterState.Off;
            return true;
        }

        private bool IsAtTarget => Math.Abs(Temperature - Target) <= tolerance;

        private void Scan()
        {
            if (Fault is not null) return;

            double step = rampRate * scanPeriod.TotalSeconds;

            if (State == HeaterState.Off)
            {
                Temperature = Math.Max(ambient, Temperature - step);
                return;
            }

            if (State != HeaterState.Ramping && State != HeaterState.AtTarget) return;

            if (HeatEffective)
            {
                if (Temperature < Target) Temperature = Math.Min(Target, Temperature + step);
                else if (Temperature > Target) Temperature = Math.Max(Target, Temperature - step);
            }

            State = IsAtTarget ? HeaterState.AtTarget : HeaterState.Ramping;
        }

        public void ClearFault()
        {
            Fault = null;
        }
        #endregion
    }
}
