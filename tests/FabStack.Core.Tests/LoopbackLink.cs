using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using FabStack.Cluster.Infrastructure;

namespace FabStack.Core.Tests
{
    // 소켓 없이 양 끝을 메모리로 이은 통로. 보낸 메시지는 실제와 같이 바이트로 바꿨다가 되돌려서 건넨다.
    public sealed class LoopbackLink : ILink
    {
        #region Fields
        private readonly Queue<LinkMessage> inbox = new();
        private readonly Wire wire;
        private LoopbackLink peer = null!;
        #endregion

        #region Properties
        public bool IsConnected => wire.Connected;
        #endregion

        #region Constructor
        private LoopbackLink(Wire wire)
        {
            this.wire = wire;
        }
        #endregion

        #region Methods
        public static (LoopbackLink Near, LoopbackLink Far, Wire Wire) CreatePair()
        {
            Wire wire = new Wire();
            LoopbackLink near = new LoopbackLink(wire);
            LoopbackLink far = new LoopbackLink(wire);
            near.peer = far;
            far.peer = near;
            wire.Ends = new[] { near, far };
            return (near, far, wire);
        }

        public void Send(LinkMessage message)
        {
            if (!wire.Connected) return;

            byte[] frame = LinkCodec.Encode(message);
            peer.inbox.Enqueue(LinkCodec.Decode(frame.AsSpan(LinkCodec.HeaderLength)));
        }

        public bool TryReceive([MaybeNullWhen(false)] out LinkMessage message) => inbox.TryDequeue(out message);
        #endregion

        // 양 끝이 같이 보는 선. Connected를 false로 하면 끊기고 가던 메시지도 사라진다
        public sealed class Wire
        {
            private bool connected = true;

            internal LoopbackLink[] Ends { get; set; } = Array.Empty<LoopbackLink>();

            public bool Connected
            {
                get => connected;
                set
                {
                    connected = value;
                    if (!value)
                        foreach (LoopbackLink end in Ends)
                            end.inbox.Clear();
                }
            }
        }
    }
}
