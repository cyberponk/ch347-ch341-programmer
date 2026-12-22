namespace Ch347.Core;

/// <summary>The data shown in the hex view, with undo.</summary>
public sealed class ByteBuffer
{
    private sealed record Edit(int Address, byte[] Before, byte[] After);
    private const long UndoLimit = 64 << 20;

    private byte[] _data = [];
    private readonly LinkedList<Edit> _undo = new();
    private readonly Stack<Edit> _redo = new();
    private long _undoBytes;

    public event Action? Changed;
    public byte[] Data => _data;
    public int Length => _data.Length;
    public bool Modified { get; private set; }
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    /// <summary>Replaces everything (file opened, chip read).</summary>
    public void Load(byte[] data, bool modified)
    {
        _data = data;
        _undo.Clear(); _redo.Clear(); _undoBytes = 0;
        Modified = modified;
        Changed?.Invoke();
    }

    public void MarkSaved() { Modified = false; Changed?.Invoke(); }

    public void Set(int address, ReadOnlySpan<byte> bytes)
    {
        if (address < 0 || address + (long)bytes.Length > _data.Length) throw new ArgumentOutOfRangeException(nameof(address));
        if (bytes.Length == 0) return;
        var e = new Edit(address, _data.AsSpan(address, bytes.Length).ToArray(), bytes.ToArray());
        _undo.AddLast(e);
        _undoBytes += bytes.Length;
        while (_undoBytes > UndoLimit && _undo.Count > 1) { _undoBytes -= _undo.First!.Value.After.Length; _undo.RemoveFirst(); }
        _redo.Clear();
        Apply(address, e.After);
    }

    /// <summary>value = null: random bytes.</summary>
    public void Fill(int address, int length, byte? value)
    {
        if (address < 0 || length <= 0 || address + (long)length > _data.Length) throw new ProgrammerException("ErrFillRange");
        var b = new byte[length];
        if (value is { } v) b.AsSpan().Fill(v); else Random.Shared.NextBytes(b);
        Set(address, b);
    }

    public int? Undo()
    {
        if (_undo.Last is not { } n) return null;
        _undo.RemoveLast(); _undoBytes -= n.Value.After.Length;
        _redo.Push(n.Value);
        Apply(n.Value.Address, n.Value.Before);
        return n.Value.Address;
    }

    public int? Redo()
    {
        if (!_redo.TryPop(out var e)) return null;
        _undo.AddLast(e); _undoBytes += e.After.Length;
        Apply(e.Address, e.After);
        return e.Address;
    }

    private void Apply(int a, byte[] b)
    {
        b.CopyTo(_data, a);
        Modified = true;
        Changed?.Invoke();
    }

    /// <summary>"12 34 AB" or "1234AB"; null when it isn't valid hex.</summary>
    public static byte[]? ParseHex(string s)
    {
        s = string.Concat(s.Where(c => !char.IsWhiteSpace(c) && c != ','));
        if (s.Length == 0 || s.Length % 2 != 0) return null;
        try { return Convert.FromHexString(s); } catch (FormatException) { return null; }
    }

    /// <summary>A hexadecimal address, with or without 0x or H; null when invalid.</summary>
    public static int? ParseAddress(string? s)
    {
        s = (s ?? "").Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        else if (s.EndsWith('h') || s.EndsWith('H')) s = s[..^1];
        return int.TryParse(s, System.Globalization.NumberStyles.AllowHexSpecifier, null, out int v) && v >= 0 ? v : null;
    }
}
