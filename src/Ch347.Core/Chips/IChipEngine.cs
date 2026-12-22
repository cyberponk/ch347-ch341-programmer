namespace Ch347.Core;

public enum LogLevel { Info, Success, Warning, Error }

/// <summary>Where an operation reports to.</summary>
public interface IOpHost
{
    void Log(LogLevel level, string key, params object[] args);
    void Progress(long done, long total);
    CancellationToken Token { get; }
    /// <summary>False: a different or missing chip ID is only a warning.</summary>
    bool StrictId => true;
    /// <summary>Something failed after a block was erased and before its data was back. Saves what it held.</summary>
    void Rescue(int address, byte[] oldData) { }
}

/// <summary>One chip family. Addresses are byte offsets in the chip.</summary>
public interface IChipEngine
{
    int Size { get; }
    int ReadChunk { get; }
    int WriteChunk { get; }
    /// <summary>Smallest erasable block; 0 when bytes can simply be overwritten (24xx).</summary>
    int EraseUnit { get; }
    /// <summary>True when a block must be erased before any change (NAND); NOR flash can clear single bits.</summary>
    bool RewriteNeedsErase => false;
    /// <summary>A block the maker or a wear check marked as unusable (NAND). Reported once per operation.</summary>
    bool IsBad(int addr) => false;
    /// <summary>Checks that the chip answers and gets it ready (address mode, write protection).</summary>
    void Begin(bool modify);
    /// <summary>Leaves the chip as a target board expects it. Never throws.</summary>
    void End();
    void Read(int addr, Span<byte> dst);
    /// <summary>Writes up to WriteChunk bytes that don't cross a WriteChunk boundary.</summary>
    void Write(int addr, ReadOnlySpan<byte> data);
    void EraseAll();
    /// <summary>addr and length are multiples of EraseUnit.</summary>
    void EraseRange(int addr, int length, bool progress = true);
    /// <summary>Throws when the chip no longer answers. Reading alone can't tell: an open line reads as FF.</summary>
    void CheckPresent();
}
