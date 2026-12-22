using Ch347.Core;
using Ch347.Core.Usb;

const string Help = """
    CH347 programmer, command line

      ch347cli boards                        the connected boards, and which are in use
      ch347cli info                          board, voltage and chip ID (changes nothing)
      ch347cli diag                          test each function of the board (changes nothing)
      ch347cli list [text]                   search the chip list
      ch347cli read   FILE [--start A --length N]
      ch347cli read3  FILE                   read until three readings are identical, whatever goes wrong
      ch347cli verify FILE [--start A]
      ch347cli blank
      ch347cli erase  [--start A --length N]  --yes
      ch347cli write  FILE [--start A]        --yes   (chip must be blank there, which is checked; verifies afterwards)
      ch347cli status                        write protection and status bits (changes nothing)
      ch347cli auto   FILE [--start A] [--backup FILE] --yes   (check ID, erase, write, verify)
      ch347cli update FILE [--start A]        --yes   (rewrite only the blocks that differ)
      ch347cli voltage 1.8|3.3
      ch347cli secread  FILE                 the three security registers of a 25xx chip, one behind the other
      ch347cli secwrite FILE --register 1|2|3 --yes   (keeps the old contents in a file; never locks a register)
      ch347cli spd FILE                      what the SPD of a memory module says (no board needed)
      ch347cli report --chip NAME            a report about this chip for the project; prints it, sends nothing

    Works with the CH347 boards (V2.13) and with the CH341A. If both are connected, the CH347 is used, or the one given with --board.

    Options:
      --board TEXT      which board: ch347, ch341, or its USB port as shown by “boards”, e.g. 9.4
      --chip NAME       needed for 24xx and 25/95 EEPROM and when an ID fits several different chips
      --voltage 1.8|3.3 for 25xx chips; without it the board keeps its setting. 3.3 is refused when the chip turns out to be a 1.8 V type
      --speed N         SPI clock in MHz: 60 30 15 (default) 7.5 3.75 1.875
      --no-verify       with write: don't compare afterwards
      --adapter         a 1.8 V adapter is in use: allows 1.8 V chips on a CH341A, which always gives 3.3 V
      --backup FILE     with auto: saves what the chip holds first; not over the file that is written
      --board-type T    v2.13 or other: which CH347 board this is. Only the V2.13 can switch the voltage. Asked once, then remembered
      --raw             write a file that holds HEX or S-record text as it is
      --force           go on although the chip ID differs
      --demo            simulated board
      --debug           show every command sent to the board and its answer
    Numbers are decimal, or hexadecimal with 0x.
    """;

var pos = new List<string>();
var opt = new Dictionary<string, string>();
string[] flags = ["yes", "force", "demo", "debug", "help", "no-verify", "adapter", "raw"], values = ["board", "chip", "voltage", "speed", "start", "length", "backup", "board-type", "register"];
for (int i = 0; i < args.Length; i++)
{
    if (!args[i].StartsWith("--")) { pos.Add(args[i]); continue; }
    var k = args[i][2..];
    if (flags.Contains(k)) opt[k] = "";
    else if (values.Contains(k) && i + 1 < args.Length) opt[k] = args[++i];
    else { Console.Error.WriteLine($"Unknown or incomplete option: {args[i]}"); return 2; }
}
if (pos.Count == 0 || opt.ContainsKey("help")) { Console.WriteLine(Help); return pos.Count == 0 && !opt.ContainsKey("help") ? 2 : 0; }

int Num(string key, int def)
{
    if (!opt.TryGetValue(key, out var s)) return def;
    bool ok = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
        ? int.TryParse(s.AsSpan(2), System.Globalization.NumberStyles.AllowHexSpecifier, null, out int v) : int.TryParse(s, out v);
    return ok && v >= 0 ? v : throw new ArgumentException($"--{key}: not a valid number: {s}");
}
int Mv(string s) => s switch { "1.8" => 1800, "3.3" => 3300, _ => throw new ArgumentException("Voltage must be 1.8 or 3.3") };

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
if (opt.ContainsKey("debug")) DebugLog.ToWriter(Console.Error);
var host = new ConsoleHost(cts.Token, !opt.ContainsKey("force"));
try
{
    var db = ChipDatabase.Load(ChipDatabase.UserFile);
    var cmd = pos[0];
    if (cmd == "list")
    {
        foreach (var c in db.Search(string.Join(' ', pos.Skip(1))))
            Console.WriteLine($"{c.KindName,-10} {c.Manufacturer,-14} {c.Name,-20} {c.Id,-8} {c.SizeText,8} {c.VoltageText}");
        return 0;
    }
    string[] known = ["boards", "info", "diag", "status", "read", "read3", "verify", "blank", "erase", "write", "auto", "update", "voltage", "secread", "secwrite", "spd", "report"];
    if (!known.Contains(cmd)) { Console.Error.WriteLine($"Unknown command: {cmd}\n\n{Help}"); return 2; }
    if (cmd is "erase" or "write" or "auto" or "update" or "secwrite" && !opt.ContainsKey("yes"))
        throw new ArgumentException($"“{cmd}” changes the chip. Add --yes to confirm.");
    string FileArg() => pos.Count > 1 ? pos[1] : throw new ArgumentException($"“{cmd}” needs a file name.");
    if (cmd is "read" or "read3" or "verify" or "write" or "auto" or "update" or "secread" or "secwrite" or "spd") FileArg();
    if (cmd == "spd")
    {
        if (Spd.Find(ImageFile.Load(FileArg()).Data) is not { } m) throw new ProgrammerException("SpdNone");
        Console.WriteLine($"{m.Type}{(m.Capacity > 0 ? $", {m.Capacity >> 20} MB" : "")}{(m.Speed > 0 ? $", {m.Type}-{m.Speed}" : "")}");
        if (m.Values.PartNumber != null) Console.WriteLine($"Manufacturer {m.Values.Manufacturer} {Spd.MakerName(m.Values.Manufacturer)}\nPart number  {m.Values.PartNumber}\nSerial       {m.Values.Serial}\nYear, week   {m.Values.Date}");
        foreach (var (name1, ps) in m.Values.Timings) Console.WriteLine($"{name1,-12} {ps} ps");
        Console.WriteLine(L.En(m.SumsOk ? "SpdSumOk" : "SpdSumBad"));
        return m.SumsOk ? 0 : 1;
    }
    // Before the work, not after it: a reading that can't be saved is lost, and a backup must not replace the file it is made for.
    if (cmd is "read" or "read3" or "secread") ImageFile.CheckCanSave(FileArg());
    if (opt.TryGetValue("backup", out var backupFile))
    {
        if (cmd != "auto") throw new ArgumentException($"--backup only works with auto, not with “{cmd}”.");
        if (ImageFile.SameFile(FileArg(), backupFile)) throw new ArgumentException("--backup names the file that is to be written. That would replace it; choose another name.");
        ImageFile.CheckCanSave(backupFile);
    }

    if (cmd == "boards")
    {
        var all = DeviceFinder.List();
        foreach (var b in all) Console.WriteLine(b.Name + (BoardLock.IsTaken(b.Id) ? "  in use by another program" : ""));
        if (all.Count == 0) Console.WriteLine("No board is connected.");
        return 0;
    }
    string ChosenBoard()
    {
        if (!opt.TryGetValue("board", out var t)) return "";
        var all = DeviceFinder.List();
        var fit = all.Where(b => b.Port == t || b.Name.Equals(t, StringComparison.OrdinalIgnoreCase)).ToList();
        if (fit.Count == 0 && t.StartsWith("ch34", StringComparison.OrdinalIgnoreCase) && t.Length >= 5) fit = all.Where(b => b.Kind.StartsWith(t, StringComparison.OrdinalIgnoreCase)).ToList();
        return fit.Count == 1 ? fit[0].Id : throw new ArgumentException($"--board {t}: {(fit.Count == 0 ? "no such board" : "several boards fit, give the USB port")}. Connected: {(all.Count == 0 ? "none" : string.Join(", ", all.Select(b => b.Name)))}");
    }

    using var dev = opt.ContainsKey("demo") ? SimulatedDevice.Demo() : DeviceFinder.Open(ChosenBoard())?.Device ?? throw new ProgrammerException("ErrNoDevice");
    if (opt.TryGetValue("board-type", out var model)) BoardModel.Answer = model is BoardModel.V213 or BoardModel.Other ? model : throw new ArgumentException("--board-type must be v2.13 or other");
    if (BoardModel.Answer == BoardModel.Other && dev is LoggingDevice log) log.LeavePinsAlone();
    void NeedBoardType()
    {
        if (dev is LoggingDevice { FixedMv: null } && BoardModel.Answer.Length == 0)
            throw new ArgumentException("Which CH347 board is this? Only the YaoJie V2.13 can switch the voltage; on another one a 1.8 V chip would get 3.3 V. Say it once with --board-type v2.13 or --board-type other.");
    }
    if (cmd == "voltage" || opt.ContainsKey("voltage")) NeedBoardType();
    if (cmd == "voltage")
    {
        dev.SetVoltage(Mv(pos.ElementAtOrDefault(1) ?? ""));
        Console.WriteLine($"Voltage is now {dev.GetVoltage() / 1000.0:0.0} V");
        return 0;
    }
    double mhz = opt.TryGetValue("speed", out var sp) ? double.Parse(sp) : 15;
    if (dev.FixedMv != null) Console.Error.WriteLine(L.En("LogCh341"));
    int clock = Array.IndexOf([60, 30, 15, 7.5, 3.75, 1.875], mhz);
    if (clock < 0) throw new ArgumentException("--speed must be 60, 30, 15, 7.5, 3.75 or 1.875");
    var prog = new Programmer(dev, host) { SpiClock = clock };

    ChipDef? chip = null;
    if (opt.TryGetValue("chip", out var name))
    {
        var hits = db.Chips.Where(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        chip = hits.Count > 0 ? hits[0] : throw new ArgumentException($"{name} is not in the list. Try: ch347cli list {name}");
    }
    if (opt.TryGetValue("voltage", out var vs)) { if (Mv(vs) == 3300) prog.RaiseVoltage(db, chip); else dev.SetVoltage(1800); }
    var volt = dev.GetVoltage();

    if (cmd == "diag")
    {
        int bad = Diagnostics.Run(dev, clock, Console.WriteLine);
        Console.WriteLine(bad == 0 ? "The board carried out every command." : $"{bad} steps failed. Add --debug for details.");
        return bad == 0 ? 0 : 1;
    }

    if (chip?.Kind != ChipKind.I2cEeprom24)
    {
        var d = prog.Detect(db);
        if (cmd == "info")
        {
            Console.WriteLine($"Board:    {dev.Info.Name}, S/N {dev.Info.Serial}, firmware {dev.Info.Firmware}, {dev.Info.Driver}");
            Console.WriteLine($"Voltage:  {(volt is { } v ? $"{v / 1000.0:0.0} V" : "unknown")} (25xx sockets)");
            if (d == null) Console.WriteLine("25xx:     no chip answers");
            else
            {
                Console.WriteLine($"25xx ID:  {Convert.ToHexString(d.Id)}");
                foreach (var m in d.Matches) Console.WriteLine($"          {m}, {m.SizeText}, {m.VoltageText}");
                if (d.Sfdp is { } s) Console.WriteLine($"SFDP:     {ChipDef.FormatSize(s.Size)}, page {s.PageSize}, erase {string.Join(", ", s.EraseTypes.Select(e => $"{ChipDef.FormatSize(e.Size)}:{e.Opcode:X2}h"))}");
                if (d.UniqueId != null) Console.WriteLine($"Unique:   {Convert.ToHexString(d.UniqueId)}");
            }
            var i2c = I2cEepromEngine.Scan(dev);
            if (prog.SpiEepromAnswers) Console.WriteLine("25/95:    an EEPROM without ID answers in the 25xx slot");
            Console.WriteLine("24xx:     " + (i2c == null ? "can't tell with this driver" : i2c.Count == 0 ? "no chip answers" : "answers at " + string.Join(' ', i2c.Select(x => $"{x:X2}h"))));
            return 0;
        }
        if (chip == null)
        {
            if (d == null) throw new ProgrammerException(prog.SpiEepromAnswers ? "LogSpiEepromAnswers" : "ErrNoChip");
            var kinds = d.Matches.Select(m => (m.Size, m.PageSize, m.Flags, m.VoltageMv)).Distinct().Count();
            if (kinds > 1) throw new ArgumentException($"ID {Convert.ToHexString(d.Id)} fits several chips. Add --chip with one of: {string.Join(", ", d.Matches.Select(m => m.Name).Distinct())}");
            chip = d.Matches.FirstOrDefault() ?? Programmer.FromSfdp(d.Id, d.Sfdp, volt ?? 1800) ?? throw new ProgrammerException("LogDetectedUnknown", Convert.ToHexString(d.Id));
        }
        else if (d?.Matches.FirstOrDefault(m => m.Name == chip.Name) is { } better) chip = better;
        if (chip.VoltageMv == 1800) NeedBoardType();
        if (dev.FixedMv != null && chip.VoltageMv == 1800 && !opt.ContainsKey("adapter")) throw new ArgumentException(L.En("VoltageAdapter", chip.Name) + " Add --adapter when it is there.");
        if (chip.VoltageMv == 1800 && volt == 3300 && dev.FixedMv == null)
        {
            dev.SetVoltage(1800);
            throw new ProgrammerException("VoltageRaiseStop", chip.Name);
        }
        if (chip.VoltageMv == 1800 && volt == null && !chip.IsCustom)
            throw new ArgumentException($"{chip.Name} is a 1.8 V chip and the board can't tell its voltage. Add --voltage 1.8.");
        if (chip.SocketMv == 3300 && volt == 1800) Console.Error.WriteLine($"Note: {chip.Name} is a 3.3 V chip and the board gives 1.8 V. Add --voltage 3.3 if it doesn't work.");
    }
    if (chip == null) throw new ArgumentException("Add --chip NAME.");
    if (chip.Flags.HasFlag(ChipFlags.Max3V6) && !opt.ContainsKey("force")) throw new ArgumentException(L.En(dev.FixedMv != null ? "VoltageMax36Measure" : "VoltageMax36", chip.Name) + " Add --force to go on anyway.");
    if (chip.Flags.HasFlag(ChipFlags.Needs5V)) Console.Error.WriteLine(L.En("VoltageNeeds5", chip.Name));
    Console.Error.WriteLine($"Chip: {chip}, {chip.SizeText}");

    if (cmd is "erase" or "write" or "auto" or "update" or "secwrite" && TestedChips.Level(chip) != TestLevel.Write && !opt.ContainsKey("demo"))
        Console.Error.WriteLine($"Note: nobody has reported yet that writing {chip.Name} works. Keep a backup.");

    int start = Num("start", 0);
    switch (cmd)
    {
        case "status":
            foreach (var l in prog.Status(chip)) Console.WriteLine((l.Warn ? "! " : "  ") + L.En(l.Key, l.Args));
            return 0;
        case "read":
            var data = prog.Read(chip, start, Num("length", chip.Size - start));
            Keep(FileArg(), data);
            host.Line($"Saved {data.Length} bytes, CRC32 {Checksums.Crc32(data)}");
            return 0;
        case "read3":
            var same = prog.ReadUntilSame(chip);
            Keep(FileArg(), same);
            host.Line($"Saved {same.Length} bytes, CRC32 {Checksums.Crc32(same)}");
            return 0;
        case "report":
            Console.WriteLine(ChipReport.Text(chip, dev.Info.Name, $"firmware {dev.Info.Firmware}, {dev.Info.Driver}", typeof(ChipReport).Assembly.GetName().Version!.ToString(3),
                new ChipResults(Path.Combine(ChipDatabase.UserFolder, "results.json")).Of(chip), prog.Facts(chip)));
            if (ChipReport.Repository.Length > 0) Console.Error.WriteLine($"\nNothing was sent. To send it: {ChipReport.Repository}/issues/new?template=chip_report.yml");
            return 0;
        case "secread":
            var regs = prog.ReadSecurity(chip);
            Keep(FileArg(), [.. regs.SelectMany(r => r.Data)]);
            foreach (var r in regs) host.Line($"Register {r.Number}: {r.Data.Length} bytes{(r.Locked ? ", locked for ever" : "")}{(r.Data.All(b => b == 0xFF) ? ", blank" : "")}");
            return 0;
        case "blank":
            if (prog.BlankCheck(chip) is { } at) { host.Log(LogLevel.Error, "LogBlankNo", $"{at:X}"); return 1; }
            host.Line("The chip is blank.");
            return 0;
        case "erase":
            if (opt.ContainsKey("start") || opt.ContainsKey("length"))
            {
                int length = Num("length", chip.Size - start);
                prog.EraseRange(chip, start, length);
                var (from, len) = chip.EraseUnit > 0 ? Programmer.AlignRange(chip.Size, chip.EraseUnit, start, length) : (start, length);
                host.Line($"Erased {from:X}h - {from + len - 1:X}h." + ((from, len) != (start, length) ? $" The chip erases whole blocks of {ChipDef.FormatSize(chip.EraseUnit)}, so this is more than you gave." : ""));
            }
            else { prog.Erase(chip); host.Line("Erased."); }
            return 0;
    }
    var img = ImageFile.Load(FileArg());
    if (img.NoteKey != null) host.Log(LogLevel.Info, img.NoteKey, img.NoteArgs);
    if (cmd != "verify" && ImageFile.IsText(img) && !opt.ContainsKey("raw")) throw new ArgumentException("Nothing was written. Add --raw if this text really has to go into the chip.");
    switch (cmd)
    {
        case "secwrite":
            int reg = Num("register", 0);
            if (reg is < 1 or > SecurityRegisters.Count) throw new ArgumentException("--register must be 1, 2 or 3");
            prog.WriteSecurity(chip, reg, img.Data, old =>
                host.Line("The old contents are in " + ImageFile.SaveSomewhere($"security{reg}_{DateTime.Now:yyyyMMdd_HHmmss}.bin", old, Environment.CurrentDirectory, ChipDatabase.UserFolder, Path.GetTempPath())));
            host.Line($"Security register {reg} written and verified.");
            return 0;
        case "write": return prog.Auto(chip, start, img.Data, new AutoOptions(false, false, false, true, !opt.ContainsKey("no-verify"))) ? 0 : 1;
        case "verify":
            if (!prog.ReportVerify(prog.Verify(chip, start, img.Data))) return 1;
            host.Line("The chip matches the file.");
            return 0;
        case "update":
            var (ch, total) = prog.SmartWrite(chip, start, img.Data);
            host.Line($"{ch} of {total} blocks changed and verified.");
            return 0;
        default:
            var o = AutoOptions.Default with { IdCheck = !opt.ContainsKey("force") };
            return prog.Auto(chip, start, img.Data, o, backupFile != null ? b => ImageFile.SaveChecked(backupFile, b) : null) ? 0 : 1;
    }
}
catch (OperationCanceledException) { host.Line("Stopped."); return 130; }
catch (ProgrammerException e) { DebugLog.Write(e.ToString()); host.Line("Error: " + e.Message); return 1; }
catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or FormatException) { host.Line("Error: " + e.Message); return 2; }

finally { DebugLog.Stop(); }

// The folder may have gone while the chip was read, which takes minutes.
void Keep(string path, byte[] data)
{
    try { ImageFile.Save(path, data); }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
    {
        host.Line($"Error: {e.Message}");
        throw new IOException($"The data is saved in {ImageFile.SaveSomewhere("read_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".bin", data, Environment.CurrentDirectory, Path.GetTempPath())} instead.");
    }
}

sealed class ConsoleHost(CancellationToken token, bool strict) : IOpHost
{
    private int _last = -1;
    public CancellationToken Token => token;
    public bool StrictId => strict;
    public void Log(LogLevel level, string key, params object[] args) => Line(L.En(key, args));
    public void Rescue(int address, byte[] oldData)
    {
        try
        {
            var f = ImageFile.SaveSomewhere($"rescue_{address:X}h_{DateTime.Now:yyyyMMdd_HHmmss}.bin", oldData, Environment.CurrentDirectory, ChipDatabase.UserFolder, Path.GetTempPath());
            Line($"The block at {address:X}h could not be written completely. What it held before is saved in {f}. To put it back: update \"{f}\" --start 0x{address:X} --yes");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Line("The old contents could not be saved: " + e.Message); }
    }
    public void Line(string s) { Clear(); Console.Error.WriteLine(s); }
    private void Clear() { if (_last >= 0 && !Console.IsErrorRedirected) Console.Error.Write("\r      \r"); _last = -1; }
    public void Progress(long done, long total)
    {
        int p = total > 0 ? (int)(100 * done / total) : 0;
        if (p == _last || Console.IsErrorRedirected) return;
        _last = p;
        Console.Error.Write($"\r{p,3} %");
    }
}
