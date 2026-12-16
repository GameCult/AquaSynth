using System.Text;
using AquaSynth.Dsl;

namespace AquaSynth.Faust;

public enum AquaSynthWavFormat
{
    Float32,
    Pcm16
}

public static class AquaSynthWavWriter
{
    private static readonly byte[] RiffHeader = Encoding.ASCII.GetBytes("RIFF");
    private static readonly byte[] WaveFmtHeader = Encoding.ASCII.GetBytes("WAVEfmt ");
    private static readonly byte[] DataHeader = Encoding.ASCII.GetBytes("data");

    public static void Write(
        string path,
        float[][] channels,
        int sampleRate,
        AquaSynthWavFormat format = AquaSynthWavFormat.Float32)
    {
        NetStandard21Compat.ThrowIfNullOrWhiteSpace(path, nameof(path));
        NetStandard21Compat.ThrowIfNull(channels, nameof(channels));
        if (channels.Length == 0)
        {
            throw new ArgumentException("At least one audio channel is required.", nameof(channels));
        }

        if (sampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "Sample rate must be positive.");
        }

        var frameCount = channels[0].Length;
        for (var ch = 1; ch < channels.Length; ch++)
        {
            if (channels[ch].Length != frameCount)
            {
                throw new ArgumentException("All audio channels must have the same frame count.", nameof(channels));
            }
        }

        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var channelCount = channels.Length;
        var bitsPerSample = format == AquaSynthWavFormat.Float32 ? (short)32 : (short)16;
        var bytesPerSample = bitsPerSample / 8;
        var blockAlign = (short)(channelCount * bytesPerSample);
        var byteRate = sampleRate * blockAlign;
        var dataBytes = checked(frameCount * blockAlign);
        var formatTag = format == AquaSynthWavFormat.Float32 ? (short)3 : (short)1;

        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        writer.Write(RiffHeader);
        writer.Write(36 + dataBytes);
        writer.Write(WaveFmtHeader);
        writer.Write(16);
        writer.Write(formatTag);
        writer.Write((short)channelCount);
        writer.Write(sampleRate);
        writer.Write(byteRate);
        writer.Write(blockAlign);
        writer.Write(bitsPerSample);
        writer.Write(DataHeader);
        writer.Write(dataBytes);

        if (format == AquaSynthWavFormat.Float32)
        {
            for (var frame = 0; frame < frameCount; frame++)
            {
                for (var ch = 0; ch < channelCount; ch++)
                {
                    writer.Write(channels[ch][frame]);
                }
            }
        }
        else
        {
            for (var frame = 0; frame < frameCount; frame++)
            {
                for (var ch = 0; ch < channelCount; ch++)
                {
                    var sample = Math.Clamp(channels[ch][frame], -1.0f, 1.0f);
                    var pcm = (short)Math.Round(sample * 32767.0f);
                    writer.Write(pcm);
                }
            }
        }
    }

    public static void WriteInterleaved(
        string path,
        float[] interleavedSamples,
        int channels,
        int sampleRate,
        AquaSynthWavFormat format = AquaSynthWavFormat.Float32)
    {
        NetStandard21Compat.ThrowIfNull(interleavedSamples, nameof(interleavedSamples));
        if (channels <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(channels), "Channel count must be positive.");
        }

        if (interleavedSamples.Length % channels != 0)
        {
            throw new ArgumentException("Interleaved sample length must be a multiple of the channel count.", nameof(interleavedSamples));
        }

        var frameCount = interleavedSamples.Length / channels;
        var split = new float[channels][];
        for (var ch = 0; ch < channels; ch++)
        {
            split[ch] = new float[frameCount];
        }

        for (var frame = 0; frame < frameCount; frame++)
        {
            var baseOffset = frame * channels;
            for (var ch = 0; ch < channels; ch++)
            {
                split[ch][frame] = interleavedSamples[baseOffset + ch];
            }
        }

        Write(path, split, sampleRate, format);
    }
}
