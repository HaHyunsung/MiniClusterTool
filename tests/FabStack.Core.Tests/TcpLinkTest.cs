using System;
using System.Threading.Tasks;
using FabStack.Cluster.Infrastructure;

namespace FabStack.Core.Tests
{
    // 실제 소켓(로컬 루프백)으로 접속, 송수신, 끊김 후 자동 재접속을 확인한다
    public class TcpLinkTest
    {
        private static async Task WaitUntil(Func<bool> condition)
        {
            DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!condition() && DateTime.UtcNow < deadline)
                await Task.Delay(10);
            Assert.True(condition());
        }

        // 받을 때까지 기다렸다가 Id가 일치하는 메시지를 돌려준다
        private static async Task<LinkMessage> Receive(ILink link, int id)
        {
            LinkMessage? found = null;
            await WaitUntil(() =>
            {
                while (found is null && link.TryReceive(out LinkMessage? message))
                    if (message.Id == id) found = message;
                return found is not null;
            });
            return found!;
        }

        [Fact]
        public async Task ClientAndServer_Connect_ExchangeMessages_AndReconnectAfterDrop()
        {
            TimeSpan idle = TimeSpan.FromSeconds(5);
            TimeSpan retry = TimeSpan.FromMilliseconds(100);

            await using TcpServerLink server = new TcpServerLink(port: 0, idle, retry);
            server.Start();
            await using TcpClientLink client = new TcpClientLink("127.0.0.1", server.Port, idle, retry);
            client.Start();

            await WaitUntil(() => server.IsConnected && client.IsConnected);

            // 제어기 → 장비
            client.Send(LinkMessage.NewCommand(1, "LL.Vent", "Open"));
            LinkMessage command = await Receive(server, 1);
            Assert.Equal("LL.Vent", command.Device);
            Assert.Equal("Open", command.Command);

            // 장비 → 제어기
            server.Send(LinkMessage.NewAck(1, accepted: true, "LL.Vent", new DeviceStatus { State = "Opening" }));
            LinkMessage ack = await Receive(client, 1);
            Assert.True(ack.Accepted);
            Assert.Equal("Opening", ack.Devices!["LL.Vent"].State);

            // 장비 쪽에서 끊으면 제어기가 다시 붙는다. 붙은 뒤 보낸 것이 도착해야 한다
            server.DropConnection();
            LinkMessage? afterReconnect = null;
            await WaitUntil(() =>
            {
                client.Send(LinkMessage.NewCommand(2, "LL.Vent", "Close"));
                while (afterReconnect is null && server.TryReceive(out LinkMessage? message))
                    if (message.Id == 2) afterReconnect = message;
                return afterReconnect is not null;
            });
            Assert.Equal("Close", afterReconnect!.Command);
        }
    }
}
