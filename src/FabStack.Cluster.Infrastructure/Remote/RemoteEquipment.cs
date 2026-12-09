using System;
using System.Collections.Generic;
using FabStack.Core;

namespace FabStack.Cluster.Infrastructure
{
    // 통신 건너편 장비의 스캔 쪽 창구. 원격 장치(RemoteValve 등)는 전부 이 객체를 통해 명령을 보내고 상태를 읽는다.
    // 스캔마다 수신 큐를 비워 최신 상태를 갱신한다. 원격 장치보다 먼저 만들어야(= 먼저 스캔되어야) 한다.
    public sealed class RemoteEquipment
    {
        #region Fields
        private static readonly TimeSpan HeartbeatPeriod = TimeSpan.FromSeconds(1);

        private readonly ILink link;
        private readonly IClock clock;
        private readonly TimeSpan linkTimeout;
        private readonly Dictionary<int, bool> acks = new();            // 아직 장치가 가져가지 않은 응답 (Id → 수용 여부)
        private Dictionary<string, DeviceStatus> statuses = new();      // 장치 이름 → 마지막으로 받은 상태
        private DateTimeOffset? lastReceive;
        private DateTimeOffset? lastHeartbeat;
        private DateTimeOffset? firstScan;                              // 기동 후 첫 스캔 시각 (첫 접속을 기다려 주는 기준)
        private bool everConnected;
        private int lastId;
        #endregion

        #region Properties
        // 연결되어 있고 최근 linkTimeout 안에 무언가 받았는가
        public bool Connected { get; private set; }

        // 통신 단절로 판정했는가: 붙어 있다가 끊겼거나, 기동 후 linkTimeout이 지나도록 한 번도 붙지 못했다.
        // 기동 직후 접속이 맺어지기 전의 짧은 시간은 단절이 아니다(켜자마자 알람이 뜨지 않게)
        public bool LinkDown { get; private set; }
        #endregion

        #region Events
        // 장비가 요청 없이 보낸 알림. 스캔 스레드에서 불린다
        public event Action<LinkMessage>? EventReceived;
        #endregion

        #region Constructor
        public RemoteEquipment(ILink link, TimeSpan linkTimeout, IClock clock, IScanCycle scanCycle)
        {
            this.link = link;
            this.linkTimeout = linkTimeout;
            this.clock = clock;

            scanCycle.Register(Scan);
        }
        #endregion

        #region Methods
        public DeviceStatus? GetStatus(string device) => statuses.TryGetValue(device, out DeviceStatus? status) ? status : null;

        // 명령을 송신 큐에 넣고 상관관계 ID를 돌려준다. 응답은 TryTakeAck로 확인
        public int Send(string device, string command, string? argument = null)
        {
            int id = ++lastId;
            link.Send(LinkMessage.NewCommand(id, device, command, argument));
            return id;
        }

        public bool TryTakeAck(int id, out bool accepted) => acks.Remove(id, out accepted);

        private void Scan()
        {
            DateTimeOffset now = clock.Now;
            firstScan ??= now;

            while (link.TryReceive(out LinkMessage? message))
            {
                lastReceive = now;
                switch (message.Type)
                {
                    case LinkMessageType.StatusReport:
                        if (message.Devices is not null) statuses = message.Devices;
                        break;
                    case LinkMessageType.CommandAck:
                        acks[message.Id] = message.Accepted ?? false;
                        if (message.Devices is not null)                // 명령 직후 상태. 다음 주기 보고를 기다리지 않는다
                            foreach (KeyValuePair<string, DeviceStatus> pair in message.Devices)
                                statuses[pair.Key] = pair.Value;
                        break;
                    case LinkMessageType.Event:
                        EventReceived?.Invoke(message);
                        break;
                }
            }

            if (!link.IsConnected) lastReceive = null;                  // 다시 붙어도 첫 수신 전까지는 연결로 보지 않는다
            bool connected = lastReceive is not null && now - lastReceive.Value < linkTimeout;
            if (Connected && !connected) acks.Clear();
            Connected = connected;
            if (connected) everConnected = true;
            LinkDown = !connected && (everConnected || now - firstScan.Value >= linkTimeout);

            if (link.IsConnected && (lastHeartbeat is null || now - lastHeartbeat.Value >= HeartbeatPeriod))
            {
                link.Send(LinkMessage.NewHeartbeat());
                lastHeartbeat = now;
            }
        }
        #endregion
    }
}
