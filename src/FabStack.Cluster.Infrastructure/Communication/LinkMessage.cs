using System.Collections.Generic;

namespace FabStack.Cluster.Infrastructure
{
    public enum LinkMessageType
    {
        Command,        // 제어기 → 장비: 장치 명령
        CommandAck,     // 장비 → 제어기: 명령 수용 여부 (Id로 Command와 짝을 맞춘다)
        StatusReport,   // 장비 → 제어기: 전체 장치 상태 (주기)
        Event,          // 장비 → 제어기: 요청 없이 보내는 알림 (장치 Fault 발생 등)
        Heartbeat       // 양방향: 연결 확인
    }

    // 장치 하나의 상태. 장치 종류마다 쓰는 항목만 채운다
    public sealed record DeviceStatus
    {
        public string? State { get; init; }         // 밸브·펌프·히터·로봇·축의 상태 enum 이름
        public double? Value { get; init; }         // 센서 값, 히터 현재 온도, 축 현재 위치
        public double? Setpoint { get; init; }      // 히터 목표 온도, 축 목표 위치
        public bool? HasWafer { get; init; }        // 로봇 암 웨이퍼 유무
        public string? Target { get; init; }        // 로봇이 진입 중인 스테이션 이름
        public string? Fault { get; init; }         // 장치 Fault 내용. 없으면 null
    }

    // 제어기와 장비 사이를 오가는 메시지 한 개. 종류마다 쓰는 항목만 채운다
    public sealed record LinkMessage
    {
        public LinkMessageType Type { get; init; }
        public int Id { get; init; }                                        // Command와 CommandAck를 잇는 상관관계 ID
        public string? Device { get; init; }                                // 장치 이름 (예: "LL.Vent")
        public string? Command { get; init; }                               // 명령 이름 (예: "Open")
        public string? Argument { get; init; }                              // 명령 인자 (목표 온도, 목표 위치, 스테이션 이름)
        public bool? Accepted { get; init; }                                // CommandAck: 수용 여부
        public string? Text { get; init; }                                  // Event: 내용
        public Dictionary<string, DeviceStatus>? Devices { get; init; }     // StatusReport: 전체, CommandAck: 명령 받은 장치의 명령 직후 상태

        public static LinkMessage NewCommand(int id, string device, string command, string? argument = null) =>
            new() { Type = LinkMessageType.Command, Id = id, Device = device, Command = command, Argument = argument };

        public static LinkMessage NewAck(int id, bool accepted, string device, DeviceStatus? status) =>
            new()
            {
                Type = LinkMessageType.CommandAck, Id = id, Accepted = accepted, Device = device,
                Devices = status is null ? null : new Dictionary<string, DeviceStatus> { [device] = status }
            };

        public static LinkMessage NewStatusReport(Dictionary<string, DeviceStatus> devices) =>
            new() { Type = LinkMessageType.StatusReport, Devices = devices };

        public static LinkMessage NewEvent(string device, string text) =>
            new() { Type = LinkMessageType.Event, Device = device, Text = text };

        public static LinkMessage NewHeartbeat() =>
            new() { Type = LinkMessageType.Heartbeat };
    }
}
