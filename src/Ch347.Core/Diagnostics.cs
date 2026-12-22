using Ch347.Core.Usb;

namespace Ch347.Core;

/// <summary>For development: tries each function of the board by itself and goes on after a failure.
/// Only identifies chips and reads; no command that changes a chip, and the voltage stays as it is.</summary>
public static class Diagnostics
{
    /// <summary>Returns the number of steps the board failed. A missing chip is not a failure.</summary>
    public static int Run(ICh347Device dev, int spiClock, Action<string> print)
    {
        int failed = 0;
        void Step(string name, Func<string> f)
        {
            string r;
            try { r = f(); }
            catch (ProgrammerException e) { failed++; r = $"FAILED ({e.Key}) {e.Message}"; }
            print($"{name,-22}{r}");
        }
        static string Id(byte[] b) => DebugLog.Hex(b) + (SpiNorEngine.IsNoChip(b) ? "  (no chip answers)" : "");

        Step("Board", () => $"{dev.Info.Name}, firmware {dev.Info.Firmware}, {dev.Info.Driver}");
        Step("GPIO", () => { var (d, l) = dev.GpioGet(); return $"direction {d:X2}, level {l:X2}"; });
        Step("Voltage (25xx)", () => dev.GetVoltage() is { } v ? $"{v} mV" : "unknown (the board can't tell)");
        Step("SPI setup", () => { dev.SpiConfigure(spiClock); return "ok"; });
        for (int i = 1; i <= 3; i++) Step($"SPI ID, try {i}", () => Id(SpiNorEngine.ReadId(dev)));
        Step("SPI status", () => { var s = new byte[1]; dev.SpiTransfer([0x05], s); return DebugLog.Hex(s); });
        Step("SPI long read", () => { var b = new byte[Math.Min(4096, dev.MaxSpiRead)]; dev.SpiTransfer([0x03, 0, 0, 0], b); return DebugLog.Hex(b, 16); });
        foreach (var (speed, khz) in new[] { (0, 20), (1, 100), (2, 400) })
            Step($"I2C scan, {khz} kHz", () => I2cEepromEngine.Scan(dev, speed) switch
            {
                null => "the driver can't tell",
                { Count: 0 } => "no chip answers",
                var a => "answers at " + string.Join(' ', a.Select(x => $"{x:X2}h")),
            });
        // Current-address read: no address byte is sent, so it is right for every size of EEPROM.
        Step("I2C read", () => { dev.I2cConfigure(1); var b = new byte[8]; return dev.I2cTransfer([0xA0], b) == false ? "no chip answers" : DebugLog.Hex(b); });
        return failed;
    }
}
