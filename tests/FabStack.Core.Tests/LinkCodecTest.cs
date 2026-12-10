using System;
using System.Collections.Generic;
using System.IO;
using FabStack.Cluster.Infrastructure;

namespace FabStack.Core.Tests
{
    public class LinkCodecTest
    {
        private static LinkMessage Sample(int id) => LinkMessage.NewCommand(id, "LL.Vent", "Open", "인자");

        [Fact]
        public void EncodeDecode_RoundTrips_AllFields()
        {
            LinkMessage report = LinkMessage.NewStatusReport(new Dictionary<string, DeviceStatus>
            {
                ["PM1.Heater"] = new DeviceStatus { State = "Ramping", Value = 123.5, Setpoint = 200 },
                ["TM.Robot"] = new DeviceStatus { State = "Moving", HasWafer = true, Target = "PM1", Fault = "MotionTimeout: 응답 없음" }
            });

            byte[] frame = LinkCodec.Encode(report);
            LinkMessage decoded = LinkCodec.Decode(frame.AsSpan(LinkCodec.HeaderLength));

            Assert.Equal(LinkMessageType.StatusReport, decoded.Type);
            Assert.Equal(report.Devices!["PM1.Heater"], decoded.Devices!["PM1.Heater"]);
            Assert.Equal(report.Devices["TM.Robot"], decoded.Devices["TM.Robot"]);

            LinkMessage command = LinkCodec.Decode(LinkCodec.Encode(Sample(7)).AsSpan(LinkCodec.HeaderLength));
            Assert.Equal(Sample(7), command);
        }

        [Fact]
        public void FrameBuffer_PartialReceive_WaitsUntilFrameCompletes()
        {
            byte[] frame = LinkCodec.Encode(Sample(1));
            FrameBuffer buffer = new FrameBuffer();

            // 한 바이트씩 넣는다. 마지막 바이트 전까지는 프레임이 나오면 안 된다
            for (int i = 0; i < frame.Length - 1; i++)
            {
                buffer.Append(frame.AsSpan(i, 1));
                Assert.False(buffer.TryRead(out _));
            }
            buffer.Append(frame.AsSpan(frame.Length - 1, 1));

            Assert.True(buffer.TryRead(out byte[] payload));
            Assert.Equal(Sample(1), LinkCodec.Decode(payload));
            Assert.False(buffer.TryRead(out _));
        }

        [Fact]
        public void FrameBuffer_MergedReceive_SplitsIntoFrames()
        {
            // 프레임 3개가 한 번에, 마지막 것은 반만 온 경우
            byte[] first = LinkCodec.Encode(Sample(1));
            byte[] second = LinkCodec.Encode(Sample(2));
            byte[] third = LinkCodec.Encode(Sample(3));
            int half = third.Length / 2;

            byte[] merged = new byte[first.Length + second.Length + half];
            first.CopyTo(merged, 0);
            second.CopyTo(merged, first.Length);
            Array.Copy(third, 0, merged, first.Length + second.Length, half);

            FrameBuffer buffer = new FrameBuffer();
            buffer.Append(merged);

            Assert.True(buffer.TryRead(out byte[] payload1));
            Assert.True(buffer.TryRead(out byte[] payload2));
            Assert.False(buffer.TryRead(out _));
            Assert.Equal(1, LinkCodec.Decode(payload1).Id);
            Assert.Equal(2, LinkCodec.Decode(payload2).Id);

            buffer.Append(third.AsSpan(half));
            Assert.True(buffer.TryRead(out byte[] payload3));
            Assert.Equal(3, LinkCodec.Decode(payload3).Id);
        }

        [Fact]
        public void FrameBuffer_InvalidLength_Throws()
        {
            FrameBuffer buffer = new FrameBuffer();
            buffer.Append(new byte[] { 0x7F, 0xFF, 0xFF, 0xFF });       // 길이 약 2GB

            Assert.Throws<InvalidDataException>(() => { buffer.TryRead(out _); });
        }
    }
}
