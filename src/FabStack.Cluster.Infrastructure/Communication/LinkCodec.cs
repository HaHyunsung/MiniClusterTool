using System;
using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FabStack.Cluster.Infrastructure
{
    // 메시지 ↔ 바이트. 프레임 = 길이 4바이트(빅 엔디안, 본문 길이) + 본문(UTF-8 JSON)
    public static class LinkCodec
    {
        public const int HeaderLength = 4;
        public const int MaxPayloadLength = 1024 * 1024;

        private static readonly JsonSerializerOptions Options = new()
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter() }
        };

        // 헤더까지 붙인 프레임 하나를 만든다
        public static byte[] Encode(LinkMessage message)
        {
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message, Options);
            byte[] frame = new byte[HeaderLength + payload.Length];
            BinaryPrimitives.WriteInt32BigEndian(frame, payload.Length);
            payload.CopyTo(frame, HeaderLength);
            return frame;
        }

        // 헤더를 뗀 본문을 메시지로 바꾼다
        public static LinkMessage Decode(ReadOnlySpan<byte> payload) =>
            JsonSerializer.Deserialize<LinkMessage>(payload, Options) ?? throw new InvalidDataException("빈 메시지");
    }

    // 수신 바이트를 모아 프레임 단위로 잘라 준다.
    // TCP는 경계가 없는 바이트 흐름이라 한 번의 수신에 프레임이 반만 오거나(부분 수신) 여러 개가 붙어 올 수 있다(병합).
    public sealed class FrameBuffer
    {
        #region Fields
        private byte[] buffer = new byte[4096];
        private int count;
        #endregion

        #region Methods
        public void Append(ReadOnlySpan<byte> data)
        {
            if (count + data.Length > buffer.Length)
                Array.Resize(ref buffer, Math.Max(buffer.Length * 2, count + data.Length));

            data.CopyTo(buffer.AsSpan(count));
            count += data.Length;
        }

        // 완성된 프레임이 있으면 본문을 꺼낸다. 아직 덜 왔으면 false
        public bool TryRead(out byte[] payload)
        {
            payload = Array.Empty<byte>();
            if (count < LinkCodec.HeaderLength) return false;

            int length = BinaryPrimitives.ReadInt32BigEndian(buffer);
            if (length <= 0 || length > LinkCodec.MaxPayloadLength)
                throw new InvalidDataException($"잘못된 프레임 길이: {length}");

            int frameLength = LinkCodec.HeaderLength + length;
            if (count < frameLength) return false;

            payload = buffer.AsSpan(LinkCodec.HeaderLength, length).ToArray();
            Buffer.BlockCopy(buffer, frameLength, buffer, 0, count - frameLength);
            count -= frameLength;
            return true;
        }
        #endregion
    }
}
