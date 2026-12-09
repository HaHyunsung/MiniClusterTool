using System.Diagnostics.CodeAnalysis;

namespace FabStack.Cluster.Infrastructure
{
    // 메시지를 주고받는 통로. 스캔 스레드는 이 인터페이스만 본다.
    // Send는 송신 큐에 넣기만 하고, 실제 송수신은 구현체의 통신 스레드가 한다. 둘 다 기다리지 않는다.
    public interface ILink
    {
        bool IsConnected { get; }
        void Send(LinkMessage message);                                         // 끊겨 있으면 버린다
        bool TryReceive([MaybeNullWhen(false)] out LinkMessage message);        // 받은 것이 없으면 false
    }
}
