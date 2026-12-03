using System;
using System.Buffers.Binary;
using System.IO;

namespace M57.Core.Scripts
{
    /// <summary>
    /// Legacy LVDS board binary protocol encoder and decoder.
    /// </summary>
    internal static class LegacyLvdsBoardProtocol
    {
        private const int MinChannel = 1;
        private const int MaxChannel = 3;

        private const int RequestLength = 8;
        private const int TouchReplyLength = 9;
        private const int PocReplyLength = 16;
        private const int PocChannelCount = 4;

        private const byte TouchFamily = 0x30;
        private const byte TouchSubcode = 0x0C;

        private const byte PocFamily = 0x50;
        private const byte PocSubcode = 0x07;

        internal static byte[] BuildTouchRequest(int channel)
        {
            ValidateChannel(channel);
            return BuildRequest(TouchFamily, TouchSubcode, (byte)channel);
        }

        internal static bool ParseTouchReply(ReadOnlySpan<byte> reply, int channel)
        {
            ValidateChannel(channel);
            ValidateHeaderAndChecksum(reply, TouchReplyLength, TouchFamily, TouchSubcode, (byte)channel);

            byte state = reply[7];
            if (state == 0x00)
            {
                return false;
            }

            if (state == 0x01)
            {
                return true;
            }

            throw new InvalidDataException($"Invalid touch reply state byte: 0x{state:X2}.");
        }

        internal static byte[] BuildPocRequest()
        {
            return BuildRequest(PocFamily, PocSubcode, 0x00);
        }

        internal static ushort[] ParsePocReply(ReadOnlySpan<byte> reply)
        {
            ValidateHeaderAndChecksum(reply, PocReplyLength, PocFamily, PocSubcode, 0x00);

            ushort[] voltagesMv = new ushort[PocChannelCount];
            for (int i = 0; i < PocChannelCount; i++)
            {
                voltagesMv[i] = BinaryPrimitives.ReadUInt16LittleEndian(reply.Slice(7 + (i * 2), 2));
            }

            return voltagesMv;
        }

        private static byte[] BuildRequest(byte family, byte subcode, byte channelOrZero)
        {
            byte[] frame = new byte[RequestLength];
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(0, 2), RequestLength);
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(2, 2), 0x0000);
            frame[4] = family;
            frame[5] = subcode;
            frame[6] = channelOrZero;
            frame[7] = ComputeChecksum(frame.AsSpan(0, RequestLength - 1));
            return frame;
        }

        private static void ValidateChannel(int channel)
        {
            if (channel < MinChannel || channel > MaxChannel)
            {
                throw new ArgumentOutOfRangeException(nameof(channel), channel, "Channel must be in range 1..3.");
            }
        }

        private static void ValidateHeaderAndChecksum(
            ReadOnlySpan<byte> reply,
            int expectedLength,
            byte expectedFamily,
            byte expectedSubcode,
            byte expectedChannel)
        {
            if (reply.Length != expectedLength)
            {
                throw new InvalidDataException(
                    $"Invalid reply length: expected {expectedLength}, actual {reply.Length}.");
            }

            ushort declaredLength = BinaryPrimitives.ReadUInt16LittleEndian(reply.Slice(0, 2));
            if (declaredLength != expectedLength)
            {
                throw new InvalidDataException(
                    $"Invalid header length: expected {expectedLength}, actual {declaredLength}.");
            }

            if (reply[4] != expectedFamily || reply[5] != expectedSubcode)
            {
                throw new InvalidDataException(
                    $"Unexpected command code: expected {expectedFamily:X2} {expectedSubcode:X2}, actual {reply[4]:X2} {reply[5]:X2}.");
            }

            if (reply[6] != expectedChannel)
            {
                throw new InvalidDataException(
                    $"Unexpected channel byte: expected 0x{expectedChannel:X2}, actual 0x{reply[6]:X2}.");
            }

            byte expectedChecksum = ComputeChecksum(reply.Slice(0, reply.Length - 1));
            byte actualChecksum = reply[reply.Length - 1];
            if (actualChecksum != expectedChecksum)
            {
                throw new InvalidDataException(
                    $"Checksum mismatch: expected 0x{expectedChecksum:X2}, actual 0x{actualChecksum:X2}.");
            }
        }

        private static byte ComputeChecksum(ReadOnlySpan<byte> data)
        {
            int sum = 0;
            for (int i = 0; i < data.Length; i++)
            {
                sum += data[i];
            }

            return (byte)(0xFF - (sum & 0xFF));
        }
    }
}
