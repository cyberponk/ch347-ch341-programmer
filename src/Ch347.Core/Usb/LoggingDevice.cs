using System.Diagnostics;

namespace Ch347.Core.Usb;

/// <summary>Passes every call on and writes it to <see cref="DebugLog"/>.</summary>
public sealed class LoggingDevice(ICh347Device inner, BoardLock? held = null) : ICh347Device
{
    public DeviceInfo Info => inner.Info;
    public int? VoltageSet { get => inner.VoltageSet; set => inner.VoltageSet = value; }
    public int MaxSpiRead => inner.MaxSpiRead;
    public int? FixedMv => NoVoltageSwitch ? 3300 : inner.FixedMv;
    /// <summary>A CH347 board without the voltage switch of the V2.13: its pins are left alone and it counts as a 3.3 V board.</summary>
    public bool NoVoltageSwitch { get; private set; }
    /// <summary>To be called when the user says so. Lets go of the pins if they were already set.</summary>
    public void LeavePinsAlone()
    {
        if (inner.FixedMv != null || NoVoltageSwitch) return;
        if (inner.VoltageSet != null) GpioSet(BoardGpio.Voltage | BoardGpio.Led, 0, 0);
        inner.VoltageSet = null;
        NoVoltageSwitch = true;
    }
    public bool SpeedFixed => inner.SpeedFixed;

    private static string Ms(long start) => $"  [{Stopwatch.GetElapsedTime(start).TotalMilliseconds.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)} ms]";

    private static void Failed(string call, Exception e, long start) =>
        DebugLog.Write($"{call} FAILED: {(e as ProgrammerException)?.Key ?? e.GetType().Name}: {e.Message}", Ms(start));

    private static void Do(string call, Action work)
    {
        long t = Stopwatch.GetTimestamp();
        try { work(); }
        catch (Exception e) { Failed(call, e, t); throw; }
        DebugLog.Write(call + " ok", Ms(t));
    }

    public void SpiConfigure(int clockIndex) => Do($"SpiConfigure clock={clockIndex}", () => inner.SpiConfigure(clockIndex));
    public void I2cConfigure(int speedIndex) => Do($"I2cConfigure speed={speedIndex}", () => inner.I2cConfigure(speedIndex));
    public void GpioSet(byte mask, byte dir, byte level) => Do($"GpioSet mask={mask:X2} dir={dir:X2} level={level:X2}", () => inner.GpioSet(mask, dir, level));

    public void SpiTransfer(ReadOnlySpan<byte> write, Span<byte> read)
    {
        if (!DebugLog.Enabled) { inner.SpiTransfer(write, read); return; }
        var call = $"SPI > {DebugLog.Hex(write)}";
        long t = Stopwatch.GetTimestamp();
        try { inner.SpiTransfer(write, read); }
        catch (Exception e) { Failed(call, e, t); throw; }
        DebugLog.Write($"{call} < {DebugLog.Hex(read)}", Ms(t));
    }

    public bool? I2cTransfer(ReadOnlySpan<byte> write, Span<byte> read)
    {
        if (!DebugLog.Enabled) return inner.I2cTransfer(write, read);
        var call = $"I2C > {DebugLog.Hex(write)}";
        long t = Stopwatch.GetTimestamp();
        bool? ack;
        try { ack = inner.I2cTransfer(write, read); }
        catch (Exception e) { Failed(call, e, t); throw; }
        DebugLog.Write($"{call} {ack switch { true => "ACK", false => "NO ACK", _ => "ack unknown" }}{(ack == false ? "" : " < " + DebugLog.Hex(read))}", Ms(t));
        return ack;
    }

    public (byte Dir, byte Level) GpioGet()
    {
        long t = Stopwatch.GetTimestamp();
        try
        {
            var r = inner.GpioGet();
            DebugLog.Write($"GpioGet dir={r.Dir:X2} level={r.Level:X2}", Ms(t));
            return r;
        }
        catch (Exception e) { Failed("GpioGet", e, t); throw; }
    }

    /// <summary>Asked every second, so only the bad news is logged.</summary>
    public bool IsAlive()
    {
        bool ok = inner.IsAlive();
        if (!ok) DebugLog.Write("IsAlive: the board is gone");
        return ok;
    }

    public void Dispose() { DebugLog.Write("Close"); inner.Dispose(); held?.Dispose(); }
}
