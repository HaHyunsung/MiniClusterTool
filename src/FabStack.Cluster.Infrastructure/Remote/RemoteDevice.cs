using System;
using System.Collections.Generic;
using FabStack.Core;

namespace FabStack.Cluster.Infrastructure
{
    public enum RemoteFault
    {
        LinkDown,           // 통신 단절
        CommandRejected,    // 장비가 명령을 거부
        ResponseTimeout,    // 명령 응답 또는 동작 완료가 시간 안에 오지 않음
        DeviceReported      // 장비 쪽 장치가 보고한 Fault
    }

    // 원격 장치 공통부. 명령은 송신 큐에 넣고 바로 돌아오고, 결과는 이후 스캔에서 확인한다.
    //
    // 상태를 믿는 규칙: 명령을 보낸 뒤 그 명령의 응답(CommandAck)이 오기 전까지는 받은 상태가 명령 이전 것일 수 있다.
    // 그래서 응답 대기 중(AwaitingAck)에는 받은 상태를 쓰지 않고, 파생 클래스가 "동작 중" 상태를 대신 보여 준다.
    public abstract class RemoteDevice : IFaultSource
    {
        #region Fields
        private readonly RemoteEquipment equipment;
        private readonly OnDelayTimer timer;                // 마지막 명령부터의 경과 시간
        private readonly TimeSpan timeout;
        private readonly HashSet<int> pending = new();      // 응답을 기다리는 명령 ID
        private Func<bool>? completion;                     // 마지막 명령의 완료 조건. null이면 감시 안 함
        #endregion

        #region Properties
        public string Name { get; }
        public Fault? Fault { get; private set; }

        protected DeviceStatus? Reported => equipment.GetStatus(Name);
        protected bool AwaitingAck => pending.Count > 0;
        #endregion

        #region Constructor
        protected RemoteDevice(string name, RemoteEquipment equipment, TimeSpan timeout, IClock clock, IScanCycle scanCycle)
        {
            Name = name;
            this.equipment = equipment;
            this.timeout = timeout;
            timer = new OnDelayTimer(clock);

            scanCycle.Register(Scan);
        }
        #endregion

        #region Methods
        public void ClearFault()
        {
            if (Fault is null) return;

            Fault = null;
            if (!equipment.Connected) return;               // 끊겨 있으면 다음 스캔에 LinkDown이 다시 걸린다

            pending.Add(equipment.Send(Name, "ClearFault"));
            completion = null;
            timer.Tick();
        }

        // 명령 송신. completion을 주면 timeout 안에 충족되는지 감시한다
        protected bool Send(string command, string? argument = null, Func<bool>? completion = null)
        {
            if (Fault is not null || !equipment.Connected) return false;

            pending.Add(equipment.Send(Name, command, argument));
            this.completion = completion;
            timer.Tick();
            return true;
        }

        // 받은 상태 문자열을 enum으로. 받은 것이 없거나 모르는 값이면 fallback
        protected T ReportedState<T>(T fallback) where T : struct, Enum =>
            Enum.TryParse(Reported?.State, out T state) ? state : fallback;

        private void Raise(RemoteFault code, string message)
        {
            Fault ??= new Fault(Name, code, message);
            completion = null;
            timer.Stop();
        }

        private void Scan()
        {
            if (!equipment.Connected)
            {
                pending.Clear();
                if (equipment.LinkDown) Raise(RemoteFault.LinkDown, "통신 단절");     // 기동 후 첫 접속을 기다리는 동안은 Fault가 아니다
                return;
            }

            // 1) 명령 응답 확인
            foreach (int id in new List<int>(pending))
            {
                if (!equipment.TryTakeAck(id, out bool accepted)) continue;

                pending.Remove(id);
                if (!accepted) Raise(RemoteFault.CommandRejected, "장비가 명령을 거부");
            }

            if (Fault is not null) return;

            if (AwaitingAck)
            {
                if (timer.ElapsedTime() >= timeout)
                {
                    pending.Clear();
                    Raise(RemoteFault.ResponseTimeout, "명령 응답 없음");
                }
                return;
            }

            // 2) 여기부터는 받은 상태가 마지막 명령 이후의 것이다
            if (Reported?.Fault is string reported)
            {
                Raise(RemoteFault.DeviceReported, reported);
                return;
            }

            // 3) 동작 완료 감시
            if (completion is null)
                timer.Stop();
            else if (completion())
            {
                completion = null;
                timer.Stop();
            }
            else if (timer.ElapsedTime() >= timeout)
                Raise(RemoteFault.ResponseTimeout, "동작 완료 응답 없음");
        }
        #endregion
    }
}
