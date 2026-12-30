using System;
using System.Collections.Generic;
using LiteNetLib.Utils;
using MultiplayerCore.Networking.Attributes;

namespace BeatVoiceChat.Networking
{
    /// <summary>
    /// Plaintext µ-law voice frame (used only when NO room passphrase is configured).
    /// Deserialization is strictly bounded and NEVER throws: malformed packets yield DataLength = 0 / SampleRate = 0
    /// so the receive callback rejects them without desynchronizing the MultiplayerCore packet stream.
    /// </summary>
    [PacketID("BeatVoiceChat.VoicePacket")]
    public class VoicePacket : INetSerializable
    {
        public const int MaxFrameBytes = 480;
        public const int MinSampleRate = 8000;
        public const int MaxSampleRate = 48000;

        public uint Sequence { get; set; }
        public ushort SampleRate { get; set; } = 16000;
        public byte[] Data { get; set; } = Array.Empty<byte>();
        public int DataLength { get; set; }

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(Sequence);
            writer.Put(SampleRate);
            int available = Data != null ? Data.Length : 0;
            int len = DataLength < 0 ? 0 : DataLength;
            if (len > MaxFrameBytes) len = MaxFrameBytes;
            if (len > available) len = available;
            writer.Put((ushort)len);
            if (len > 0 && Data != null)
                writer.Put(Data, 0, len);
        }

        public void Deserialize(NetDataReader reader)
        {
            DataLength = 0;
            SampleRate = 0;
            if (reader.AvailableBytes < 8) return;

            uint seq = reader.GetUInt();
            ushort rate = reader.GetUShort();
            int len = reader.GetUShort();
            if (len > MaxFrameBytes || len > reader.AvailableBytes)
            {
                // Consume what we can so the reader stays aligned, but reject the frame
                int skip = Math.Min(len, reader.AvailableBytes);
                if (skip > 0) reader.SkipBytes(skip);
                return;
            }

            byte[] buf = len > 0 ? new byte[len] : Array.Empty<byte>();
            if (len > 0) reader.GetBytes(buf, len);

            Sequence = seq;
            Data = buf;
            DataLength = len;
            SampleRate = rate;
        }
    }

    /// <summary>
    /// End-to-end encrypted voice frame (AES-256-CBC + HMAC-SHA256 envelope, see VoiceCrypto).
    /// Sent only while a shared room passphrase is active. Separate PacketID => strict no-downgrade policy.
    /// </summary>
    [PacketID("BeatVoiceChat.VoicePacketE2EE")]
    public class EncryptedVoicePacket : INetSerializable
    {
        public uint Sequence { get; set; }
        public ushort SampleRate { get; set; } = 16000;
        public byte[] Data { get; set; } = Array.Empty<byte>();
        public int DataLength { get; set; }

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(Sequence);
            writer.Put(SampleRate);
            int available = Data != null ? Data.Length : 0;
            int len = DataLength < 0 ? 0 : DataLength;
            if (len > VoiceCrypto.MaxEnvelopeBytes) len = VoiceCrypto.MaxEnvelopeBytes;
            if (len > available) len = available;
            writer.Put((ushort)len);
            if (len > 0 && Data != null)
                writer.Put(Data, 0, len);
        }

        public void Deserialize(NetDataReader reader)
        {
            DataLength = 0;
            SampleRate = 0;
            if (reader.AvailableBytes < 8) return;

            uint seq = reader.GetUInt();
            ushort rate = reader.GetUShort();
            int len = reader.GetUShort();
            if (len > VoiceCrypto.MaxEnvelopeBytes || len > reader.AvailableBytes)
            {
                int skip = Math.Min(len, reader.AvailableBytes);
                if (skip > 0) reader.SkipBytes(skip);
                return;
            }

            byte[] buf = len > 0 ? new byte[len] : Array.Empty<byte>();
            if (len > 0) reader.GetBytes(buf, len);

            Sequence = seq;
            Data = buf;
            DataLength = len;
            SampleRate = rate;
        }
    }

    /// <summary>
    /// Per-sender flood protection + 64-packet sliding-window anti-replay / duplicate filter.
    /// </summary>
    internal sealed class SenderGuard
    {
        private const int MaxPacketsPerSecondPerSender = 100; // normal rate = 50 pkt/s (20 ms frames)
        private const int MaxTrackedSenders = 64;
        private const double RateWindowSeconds = 1.0;

        private sealed class State
        {
            public double WindowStart;
            public int WindowCount;
            public bool HasSeq;
            public uint HighestSeq;
            public ulong ReplayMask;
        }

        private readonly Dictionary<string, State> _states = new(StringComparer.Ordinal);

        private static double Now() =>
            System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

        public void Clear() => _states.Clear();

        public void Remove(string? userId)
        {
            if (!string.IsNullOrEmpty(userId)) _states.Remove(userId);
        }

        public bool AllowRate(string userId)
        {
            double now = Now();
            if (!_states.TryGetValue(userId, out var s))
            {
                if (_states.Count >= MaxTrackedSenders) return false;
                s = new State { WindowStart = now };
                _states[userId] = s;
            }

            if (now - s.WindowStart >= RateWindowSeconds)
            {
                s.WindowStart = now;
                s.WindowCount = 1;
                return true;
            }

            if (s.WindowCount >= MaxPacketsPerSecondPerSender) return false;
            s.WindowCount++;
            return true;
        }

        public bool IsSequenceAcceptable(string userId, uint seq)
        {
            if (!_states.TryGetValue(userId, out var s)) return false;
            if (!s.HasSeq) return true;

            int diff = unchecked((int)(seq - s.HighestSeq));
            if (diff > 0) return true;
            if (diff == 0) return false;

            int behind = -diff;
            if (behind >= 64) return false;
            return (s.ReplayMask & (1UL << behind)) == 0;
        }

        public void RecordSequence(string userId, uint seq)
        {
            if (!_states.TryGetValue(userId, out var s)) return;

            if (!s.HasSeq)
            {
                s.HasSeq = true;
                s.HighestSeq = seq;
                s.ReplayMask = 1UL;
                return;
            }

            int diff = unchecked((int)(seq - s.HighestSeq));
            if (diff > 0)
            {
                s.ReplayMask = diff >= 64 ? 1UL : (s.ReplayMask << diff) | 1UL;
                s.HighestSeq = seq;
            }
            else if (diff < 0)
            {
                int behind = -diff;
                if (behind < 64)
                    s.ReplayMask |= 1UL << behind;
            }
        }
    }
}
