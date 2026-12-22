using System.Runtime.InteropServices;

namespace Ch347.Core.Usb;

/// <summary>The bulk pipes of a CH341A: WCH's DLL on Windows, libusb elsewhere, a simulation in the tests.</summary>
public interface ICh341Bus : IDisposable
{
    /// <summary>Chip version, e.g. 0x30; 0 when it doesn't answer.</summary>
    int Version();
    /// <summary>Sends commands that have no answer.</summary>
    void Send(ReadOnlySpan<byte> packets);
    /// <summary>Sends commands (packets of 32 bytes) and receives the answer, which comes in packets of at most <paramref name="step"/> bytes.
    /// Throws when it isn't exactly as long as <paramref name="answer"/>.</summary>
    void Exchange(ReadOnlySpan<byte> packets, Span<byte> answer, int step);
}

/// <summary>CH341A "MiniProgrammer". No voltage switch: the socket gets 3.3 V, and on many boards the data pins even carry 5 V.
/// The SPI clock is fixed at about 1.5 MHz. The command packets are the ones CH341DLL sends.</summary>
public sealed class Ch341Device : ICh347Device
{
    private const int Packet = 32;
    private const byte CmdSpi = 0xA8, CmdI2c = 0xAA, CmdPins = 0xAB;
    private const byte I2cStart = 0x74, I2cStop = 0x75, I2cOut = 0x80, I2cIn = 0xC0, I2cSpeed = 0x60;
    private const byte PinsOut = 0x80, PinsDir = 0x40, PinsEnd = 0x20;
    /// <summary>The DLL passes on 4096 bytes at most, packet headers included.</summary>
    private const int MaxTransfer = 3900;

    private readonly ICh341Bus _bus;
    private byte _speed = 1;
    private byte? _noAck;
    private bool _dead, _closed;

    public DeviceInfo Info { get; }
    public int? VoltageSet { get; set; }
    public int? FixedMv => 3300;
    public bool SpeedFixed => true;
    public int MaxSpiRead => 2048;

    public Ch341Device(ICh341Bus bus, string driver)
    {
        _bus = bus;
        int v = bus.Version();
        Info = new DeviceInfo("CH341A", "-", $"{v >> 4:X}.{v & 15:X}", driver);
        SetSpeed();
    }

    /// <summary>Every byte is sent lowest bit first, so SPI data has to be turned round.</summary>
    private static readonly byte[] Reversed = [.. Enumerable.Range(0, 256).Select(i => { int r = 0; for (int b = 0; b < 8; b++) r |= (i >> b & 1) << 7 - b; return (byte)r; })];

    private void SetSpeed() => Do(() => _bus.Send([CmdI2c, (byte)(I2cSpeed | _speed), 0]));

    /// <summary>Tells an unplugged board from a failed command.</summary>
    private void Do(Action work)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        try { work(); }
        catch (ProgrammerException) when (!IsAlive()) { throw new ProgrammerException("ErrUsbGone"); }
    }

    // The clock can't be chosen.
    public void SpiConfigure(int clockIndex) => SetSpeed();

    public void SpiTransfer(ReadOnlySpan<byte> write, Span<byte> read)
    {
        int n = write.Length + read.Length;
        if (n > MaxTransfer) throw new ArgumentOutOfRangeException(nameof(read));
        // The first packet only pulls chip select (D0) low: clock low, data out high, all others inactive.
        var p = new List<byte>(Packet + n + n / 31 + 1) { CmdPins, PinsOut | 0x36, PinsDir | 0x3F, PinsEnd };
        while (p.Count < Packet) p.Add(0);
        for (int o = 0; o < n; o++)
        {
            if (o % (Packet - 1) == 0) p.Add(CmdSpi);
            p.Add(o < write.Length ? Reversed[write[o]] : (byte)0xFF);
        }
        var answer = new byte[n];
        Do(() =>
        {
            try { _bus.Exchange(CollectionsMarshal.AsSpan(p), answer, Packet - 1); }
            finally { _bus.Send([CmdPins, PinsOut | 0x37, PinsEnd]); }      // chip select high, also after a failure
        });
        for (int i = 0; i < read.Length; i++) read[i] = Reversed[answer[write.Length + i]];
    }

    public void I2cConfigure(int speedIndex)
    {
        _speed = (byte)(speedIndex & 3);
        _noAck = null;
        SetSpeed();
    }

    /// <summary>An I2C command stream: commands may not cross a packet, and every packet starts with the I2C code.</summary>
    private sealed class Stream(int speed)
    {
        public readonly List<byte> Bytes = [];
        public int Room => Bytes.Count % Packet is var u && u == 0 ? 0 : Packet - u;
        public void NextPacket() { while (Room > 0) Bytes.Add(0); }
        public void Add(params ReadOnlySpan<byte> cmd)
        {
            if (Room < cmd.Length) NextPacket();
            if (Room == 0)
            {
                bool first = Bytes.Count == 0;
                Bytes.Add(CmdI2c);
                if (first && speed == 0) Bytes.AddRange([0x4A, 0x4A]);     // the DLL waits 20 us here at 20 kHz
            }
            Bytes.AddRange(cmd);
        }
        /// <summary>START, all bytes, and the acknowledge of the last one. A chip that refuses a byte stays silent for the rest,
        /// so the last acknowledge speaks for all of them.</summary>
        public void Write(ReadOnlySpan<byte> d)
        {
            Add(I2cStart);
            for (var rest = d[..^1]; rest.Length > 0;)
            {
                if (Room < 3) { NextPacket(); Bytes.Add(CmdI2c); }
                int n = Math.Min(rest.Length, Room - 1);
                Bytes.Add((byte)(I2cOut | n));
                Bytes.AddRange(rest[..n]);
                rest = rest[n..];
            }
            Add(I2cOut, d[^1]);          // length 0: send one byte and return its acknowledge
        }
    }

    private byte WriteForAck(ReadOnlySpan<byte> write)
    {
        var s = new Stream(_speed);
        s.Write(write);
        if (s.Room != 0) s.Bytes.Add(0);
        var ack = new byte[1];
        _bus.Exchange(CollectionsMarshal.AsSpan(s.Bytes), ack, Packet);
        return ack[0];
    }

    private void Stop() => _bus.Send([CmdI2c, I2cStop, 0]);

    /// <summary>CH341StreamI2C of the DLL reports success even with an empty socket. This asks for the acknowledge.</summary>
    public bool? I2cTransfer(ReadOnlySpan<byte> write, Span<byte> read)
    {
        if (write.Length is 0 or > 300 || read.Length > 300) throw new ArgumentOutOfRangeException(nameof(write));
        var w = write.ToArray();
        var r = new byte[read.Length];
        bool ok = false;
        Do(() =>
        {
            // What does silence look like? F8h is reserved, so nothing answers there. It should be 1 in the highest bit (the data
            // line at rest); if not, the line is held low and nothing can be told apart, which then counts as "no answer".
            if (_noAck == null)
            {
                _noAck = WriteForAck([0xF8]);
                Stop();
                if ((_noAck & 0x80) == 0) DebugLog.Write($"I2C: an address nobody has gives {_noAck:X2}; the data line may be held low");
            }
            try
            {
                ok = ((WriteForAck(w) ^ _noAck.Value) & 0x80) != 0;
            }
            finally { if (!ok || r.Length == 0) Stop(); }   // never leaves the bus occupied
            if (!ok || r.Length == 0) return;
            var s = new Stream(_speed);
            s.Add(I2cStart, I2cOut | 1, (byte)(w[0] | 1));
            int left = r.Length;
            for (; left > Packet; left -= Packet) { s.Add(I2cIn | Packet); s.NextPacket(); }    // one packet asks for at most 32 bytes
            if (left > 1) s.Add((byte)(I2cIn | left - 1));
            s.Add(I2cIn);                                   // the last byte isn't acknowledged
            s.Add(I2cStop, 0);
            _bus.Exchange(CollectionsMarshal.AsSpan(s.Bytes), r, Packet);
        });
        if (ok) r.CopyTo(read);
        return ok;
    }

    // There is no pin for a voltage or a lamp.
    public (byte Dir, byte Level) GpioGet() => (0, 0);
    public void GpioSet(byte mask, byte dir, byte level) { }

    public bool IsAlive()
    {
        if (_dead || _closed) return false;
        for (int i = 0; i < 2; i++)
            try { if (_bus.Version() != 0) return true; } catch (ProgrammerException) { }
        _dead = true;
        return false;
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        // Let go of all lines, so the chip can work in its own circuit.
        try { if (!_dead) _bus.Send([CmdPins, PinsOut | 0x37, PinsDir, PinsEnd]); } catch (ProgrammerException) { }
        _bus.Dispose();
    }
}
