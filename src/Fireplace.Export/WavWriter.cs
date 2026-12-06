namespace Fireplace.Export;

/// <summary>Writes a 16-bit PCM WAV file incrementally (the header sizes are patched on close).</summary>
internal sealed class WavWriter : IDisposable
{
    private readonly FileStream _fs;
    private readonly int _rate, _channels;
    private long _dataBytes;
    private bool _closed;

    public WavWriter(string path, int rate, int channels)
    {
        _fs = File.Create(path);
        _rate = rate;
        _channels = channels;
        _fs.Write(new byte[44]);   // placeholder for the 44-byte RIFF/WAVE header
    }

    /// <summary>Convert float samples (-1..1) to signed 16-bit (x 32767), clamping, little-endian.</summary>
    public void WriteFloat(ReadOnlySpan<float> samples)
    {
        var buf = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            short s = (short)Math.Clamp(samples[i] * 32767f, -32768f, 32767f);
            buf[2 * i] = (byte)s;
            buf[2 * i + 1] = (byte)(s >> 8);
        }
        _fs.Write(buf);
        _dataBytes += buf.Length;
    }

    public void Dispose()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        using var bw = new BinaryWriter(_fs, System.Text.Encoding.ASCII, leaveOpen: false);
        bw.Seek(0, SeekOrigin.Begin);
        bw.Write("RIFF"u8);
        bw.Write((int)(36 + _dataBytes));
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);                  // fmt chunk is 16 bytes for plain PCM
        bw.Write((short)1);                                // format 1 = PCM
        bw.Write((short)_channels);
        bw.Write(_rate);
        bw.Write(_rate * _channels * 2);                   // bytes per second
        bw.Write((short)(_channels * 2));                  // bytes per sample frame
        bw.Write((short)16);                               // bits per sample
        bw.Write("data"u8);
        bw.Write((int)_dataBytes);
    }
}
