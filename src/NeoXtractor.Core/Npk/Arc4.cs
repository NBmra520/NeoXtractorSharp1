namespace NeoXtractor.Core.Npk;

/// <summary>
/// Minimal RC4 (ARC4) implementation, replacement of the Python "arc4" package.
/// </summary>
public sealed class Arc4
{
    private readonly byte[] _state = new byte[256];
    private int _i;
    private int _j;

    public Arc4(string key) : this(System.Text.Encoding.UTF8.GetBytes(key))
    {
    }

    public Arc4(ReadOnlySpan<byte> key)
    {
        for (var i = 0; i < 256; i++)
        {
            _state[i] = (byte)i;
        }

        var j = 0;
        for (var i = 0; i < 256; i++)
        {
            j = (j + _state[i] + key[i % key.Length]) & 0xFF;
            (_state[i], _state[j]) = (_state[j], _state[i]);
        }
    }

    private Arc4(Arc4 source)
    {
        source._state.CopyTo(_state, 0);
        _i = source._i;
        _j = source._j;
    }

    internal Arc4 Copy() => new(this);

    public byte[] Decrypt(ReadOnlySpan<byte> data) => Process(data);

    public byte[] Encrypt(ReadOnlySpan<byte> data) => Process(data);

    private byte[] Process(ReadOnlySpan<byte> data)
    {
        var i = _i;
        var j = _j;
        var result = new byte[data.Length];
        for (var k = 0; k < data.Length; k++)
        {
            i = (i + 1) & 0xFF;
            j = (j + _state[i]) & 0xFF;
            (_state[i], _state[j]) = (_state[j], _state[i]);
            result[k] = (byte)(data[k] ^ _state[(_state[i] + _state[j]) & 0xFF]);
        }
        _i = i;
        _j = j;
        return result;
    }
}
