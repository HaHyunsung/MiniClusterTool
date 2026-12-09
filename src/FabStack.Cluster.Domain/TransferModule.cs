using System;
using System.Collections.Generic;
using FabStack.Core;

namespace FabStack.Cluster
{
    // 반송 모듈. 로봇 + 진공 챔버. 게이트는 갖지 않는다(LL/PM이 자기 게이트를 소유).
    // Running은 먼저 진공까지 펌핑한 뒤, 이송 요청(RequestTransfer)을 기다렸다가 Pick → Place를 한다.
    // 게이트를 누가 여는지(핸드셰이크)는 시퀀스 엔진 단계에서 정한다. 여기서는 진입 허용을 기다리기만 한다.
    public sealed class TransferModule : ModuleBase
    {
        #region Fields
        private readonly IRobot robot;
        private readonly VacuumChamber chamber;
        private RobotStation? source;
        private RobotStation? destination;
        private bool pumping;
        #endregion

        #region Properties
        public IRobot Robot => robot;
        public VacuumChamber Chamber => chamber;
        public RobotStation? Source => source;
        public RobotStation? Destination => destination;
        public bool TransferRequested => source is not null;
        public bool Busy => pumping || TransferRequested;
        #endregion

        #region Constructor
        public TransferModule(string name, IRobot robot, VacuumChamber chamber,
                              ModeSelector mode, TransitionTimeouts timeouts, IClock clock, IScanCycle scanCycle)
            : base(name, mode, timeouts, clock, scanCycle)
        {
            this.robot = robot;
            this.chamber = chamber;

            AddComponent(robot);
            foreach (IFaultSource component in chamber.Components)
                AddComponent(component);

            // 펌핑 중이거나 이송 요청이 있을 때만 Running, 없으면 Idle
            StateMachine.RunningCondition.AddCondition(() => pumping || TransferRequested, "요청 없음");
        }
        #endregion

        #region Methods
        // 즉시 bool. 완료는 TransferRequested가 false로 돌아오는 것으로 확인
        public bool RequestTransfer(RobotStation pickFrom, RobotStation placeTo)
        {
            if (State is not (OperationState.Idle or OperationState.Running)) return false;
            if (TransferRequested) return false;
            if (pickFrom == placeTo) return false;

            source = pickFrom;
            destination = placeTo;
            return true;
        }

        private bool ClearRequest()
        {
            source = null;
            destination = null;
            return true;
        }

        private bool ClearAll()
        {
            pumping = false;
            return ClearRequest();
        }

        private bool BeginPumping()
        {
            pumping = true;
            return true;
        }

        protected override IEnumerable<Step> Aborting()
        {
            yield return new Step("요청 해제", Action: ClearAll);
            foreach (Step step in chamber.Isolate()) yield return step;
        }

        // 로봇 홈 → 챔버 격리 → 펌프 기동. 펌핑은 여기서 하지 않고 Running(Auto)에서 한다
        protected override IEnumerable<Step> Homing()
        {
            yield return new Step($"{robot.Name} 홈", Action: robot.Home, Until: () => robot.State == RobotState.Ready);
            foreach (Step step in chamber.Isolate()) yield return step;
            foreach (Step step in chamber.StartPump()) yield return step;
        }

        protected override IEnumerable<Step> Running()
        {
            // Auto 진입 시 진공까지 펌핑. 이미 진공이면 밸브만 확인하고 바로 지나간다
            yield return new Step($"{chamber.Name} 펌핑 시작", Action: BeginPumping);
            foreach (Step step in chamber.PumpDown()) yield return step;
            pumping = false;

            while (!StopRequested)
            {
                yield return new Step("이송 요청 대기", Until: () => TransferRequested || StopRequested);
                if (!TransferRequested) yield break;

                RobotStation pickFrom = source!;
                RobotStation placeTo = destination!;

                // 아직 웨이퍼를 집기 전이므로 Stop이 오면 이송을 포기하고 끝낸다
                yield return new Step($"{pickFrom.Name} 진입 허용 대기", Until: () => robot.AccessPermissive(pickFrom).IsAllowed || StopRequested);
                if (!robot.AccessPermissive(pickFrom).IsAllowed)
                {
                    ClearRequest();
                    yield break;
                }
                yield return new Step($"{pickFrom.Name} Pick", Action: () => robot.Pick(pickFrom), Until: () => robot.State == RobotState.Ready);

                // 웨이퍼를 든 뒤에는 Stop이 와도 놓을 때까지 진행한다
                yield return new Step($"{placeTo.Name} 진입 허용 대기", Until: () => robot.AccessPermissive(placeTo).IsAllowed);
                // 요청은 내려놓은 그 스캔에 해제한다. 한 스캔 늦으면 "웨이퍼는 놓았는데 이송 중"인 순간이 밖에 보인다
                yield return new Step($"{placeTo.Name} Place", Action: () => robot.Place(placeTo), Until: () => robot.State == RobotState.Ready,
                                      Then: () => ClearRequest());
            }
        }
        #endregion
    }
}
