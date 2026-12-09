using System;
using System.IO;
using System.Text;
using UnityEngine;

/// <summary>
/// Converts between Unity audio data and raw byte formats used by the OpenAI audio endpoints.
/// </summary>
public static class WavUtility
{
    /// <summary>
    /// Encodes float samples (-1..1) as a 16-bit PCM WAV file.
    /// </summary>
    public static byte[] FromSamples(float[] samples, int sampleRate, int channels = 1)
    {
        using MemoryStream stream = new();
        using BinaryWriter writer = new(stream);

        int bytesPerSample = 2;
        int dataSize = samples.Length * bytesPerSample;
        int byteRate = sampleRate * channels * bytesPerSample;

        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataSize);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));

        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);                                  // fmt chunk size
        writer.Write((short)1);                            // PCM
        writer.Write((short)channels);
        writer.Write(sampleRate);
        writer.Write(byteRate);
        writer.Write((short)(channels * bytesPerSample));  // block align
        writer.Write((short)16);                           // bits per sample

        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(dataSize);

        foreach (float sample in samples)
            writer.Write((short)(Mathf.Clamp(sample, -1f, 1f) * short.MaxValue));

        writer.Flush();
        return stream.ToArray();
    }

    /// <summary>
    /// Builds an AudioClip from raw 16-bit little-endian mono PCM (the format OpenAI TTS returns for response_format "pcm").
    /// </summary>
    public static AudioClip FromPcm16(byte[] pcm, int sampleRate, string clipName)
    {
        int sampleCount = pcm.Length / 2;
        float[] data = new float[sampleCount];

        for (int i = 0; i < sampleCount; i++)
            data[i] = BitConverter.ToInt16(pcm, i * 2) / 32768f;

        AudioClip clip = AudioClip.Create(clipName, sampleCount, 1, sampleRate, false);
        clip.SetData(data, 0);
        return clip;
    }
}
