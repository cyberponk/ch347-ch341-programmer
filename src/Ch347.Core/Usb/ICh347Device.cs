namespace Ch347.Core.Usb;

public sealed record DeviceInfo(string Name, string Serial, string Firmware, string Driver);

/// <summary>What the programmer needs from the CH347. Every call throws <see cref="ProgrammerException"/> on a USB error.</summary>
public interface ICh347Device : IDisposable
{
    DeviceInfo Info { get; }
    /// <summary>0=60 1=30 2=15 3=7.5 4=3.75 5=1.875 MHz ... SPI mode 3, MSB first, CS1 active low.</summary>
    void SpiConfigure(int clockIndex);
    /// <summary>Most bytes to ask for in one <see cref="SpiTransfer"/>.</summary>
    int MaxSpiRead { get; }
    /// <summary>CS low, send <paramref name="write"/>, receive <paramref name="read"/>, CS high.</summary>
    void SpiTransfer(ReadOnlySpan<byte> write, Span<byte> read);
    /// <summary>0=20 1=100 2=400 3=750 kHz.</summary>
    void I2cConfigure(int speedIndex);
    /// <summary>START, write, (repeated START, read), STOP. Returns false when the chip did not acknowledge,
    /// null when the driver can't tell (old Windows DLLs).</summary>
    bool? I2cTransfer(ReadOnlySpan<byte> write, Span<byte> read);
    /// <summary>Direction (1 = output) and level bits of GPIO0..7.</summary>
    (byte Dir, byte Level) GpioGet();
    void GpioSet(byte mask, byte dir, byte level);
    /// <summary>The voltage last set through this object, for <see cref="BoardGpio"/>; null when it was never set.</summary>
    int? VoltageSet { get; set; }
    /// <summary>The voltage of a board that can't switch it (CH341A); null when the program sets it.</summary>
    int? FixedMv => null;
    /// <summary>True when the SPI clock can't be chosen.</summary>
    bool SpeedFixed => false;
    /// <summary>False once the board has been unplugged.</summary>
    bool IsAlive();
}

public static class BoardGpio
{
    public const byte Led = 0x10;      // GPIO4: low = on
    public const byte Voltage = 0x40;  // GPIO6: high = 1.8 V, low = 3.3 V

    public static void SetVoltage(this ICh347Device d, int mv)
    {
        if (d.FixedMv is { } only) { if (mv == only) return; throw new ProgrammerException("ErrVoltageFixed", d.Info.Name, $"{only / 1000.0:0.0}"); }
        d.VoltageSet = null;
        d.GpioSet(Voltage, Voltage, mv == 1800 ? Voltage : (byte)0);
        var (dir, level) = d.GpioGet();
        if ((dir & Voltage) == 0)
        {
            if (mv != 1800) d.GpioSet(Voltage, Voltage, Voltage);
            throw new ProgrammerException("ErrVoltage");
        }
        // The level can't be used as proof: on a real V2.13 board this pin still reads high after it was set low.
        // The original program sends the same command and never reads the pin.
        if ((level & Voltage) != 0 != (mv == 1800)) DebugLog.Write($"Voltage set to {mv} mV; the pin reads back as the other level, which this board is known to do");
        d.VoltageSet = mv;
    }

    /// <summary>1800 or 3300; null when it is unknown. A pin that reads high proves nothing (see <see cref="SetVoltage"/>),
    /// so 1800 is only returned when it was set through this object.</summary>
    public static int? GetVoltage(this ICh347Device d)
    {
        if (d.FixedMv != null) return d.FixedMv;
        var (dir, level) = d.GpioGet();
        return (dir & Voltage) == 0 ? null : (level & Voltage) == 0 ? 3300 : d.VoltageSet;
    }

    public static void SetLed(this ICh347Device d, bool on) { if (d.FixedMv == null) d.GpioSet(Led, Led, on ? (byte)0 : Led); }
}
