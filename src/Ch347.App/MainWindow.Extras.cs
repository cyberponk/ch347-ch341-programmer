using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Ch347.Core;
using Ch347.Core.Usb;
using IOPath = System.IO.Path;

namespace Ch347.App;

/// <summary>Board type, tested chips and reports, security registers, memory modules.</summary>
public partial class MainWindow
{
    // ---------- which board ----------

    /// <summary>Asks once which CH347 board this is: on another one the voltage switch would do nothing, and the program would show 1.8 V while the
    /// chip gets 3.3 V. False when the question was closed.</summary>
    private async Task<bool> BoardKnown()
    {
        if (_demo || _dev is not LoggingDevice { FixedMv: null } d || BoardModel.Answer == BoardModel.V213) return true;
        if (await Dialogs.Ask(this, L.T("BoardAsk"), null, true) is not { } yes) return false;
        BoardModel.Answer = yes ? BoardModel.V213 : BoardModel.Other;
        if (yes || _busy || _dev != d) return !_busy && _dev == d;
        if (!await Run(d.LeavePinsAlone)) return false;
        _voltage = 3300;
        Log(LogLevel.Warning, "LogOtherBoard");
        UpdateStatus(); UpdateEnabled(); UpdateCards();
        return true;
    }

    private async Task AskBoardAgain()
    {
        if (await Dialogs.Ask(this, L.T("BoardAsk"), null, true) is not { } yes || _busy || _connecting) return;
        BoardModel.Answer = yes ? BoardModel.V213 : BoardModel.Other;
        if (_demo || _dev is not LoggingDevice || _board?.Kind != Board.Ch347) return;
        LeaveBoard();                    // connects again by itself, now with the right kind
        UpdateStatus(); UpdateEnabled(); UpdateCards();
    }

    // ---------- tested chips ----------

    private readonly ChipResults _results2 = new(IOPath.Combine(Settings.Folder, "results.json"));

    private string BoardName => _dev is not { } d ? "?" : d is LoggingDevice { NoVoltageSwitch: true } ? $"{d.Info.Name} (other board)" : d.FixedMv != null ? d.Info.Name : $"{d.Info.Name} V2.13";

    private void ShowTested(ChipDef? c)
    {
        var level = c == null ? TestLevel.None : TestedChips.Level(c);
        bool here = c != null && _results2.WorkedHere(c);
        VTested.Text = c == null ? "-" : L.T(level == TestLevel.Write ? "TestedYes" : here ? "TestedHere" : level == TestLevel.Read ? "TestedRead" : "TestedNo");
        VTested.Foreground = Brush.Parse(c == null ? "#000000" : level == TestLevel.Write || here ? "#1E8449" : "#B9770E");
        Avalonia.Controls.ToolTip.SetTip(VTested, c == null ? null : level == TestLevel.None ? L.T("TestedTip") : string.Join('\n', TestedChips.Of(c).Select(e => $"{e.Board}: {e.Level.ToString().ToLowerInvariant()}, {e.Source}")));
    }

    /// <summary>Before a type that nobody has tested is changed for the first time.</summary>
    private async Task<bool> MayModify(ChipDef c)
    {
        if (_demo || TestedChips.Level(c) == TestLevel.Write || _results2.WorkedHere(c) || _results2.IsAccepted(c)) return true;
        if (await Dialogs.Ask(this, L.T("UntestedAsk", c.Name), L.T("GoOn")) != true) return false;
        _results2.Accept(c);
        return !_busy;
    }

    /// <summary>Remembers how the work ended, and offers a report when that is news.</summary>
    /// <param name="error">Null: it worked. "DATA": what was written read back differently.</param>
    private async Task Note(ChipDef? c, string work, string? error, bool ask = true)
    {
        if (_demo || c == null || _dev == null || error != null && !ChipReport.IsChipProblem(error)) return;
        bool ok = error == null;
        var board = BoardName;
        _results2.Add(c, board, work, ok, error ?? "");
        ShowTested(_chip);
        if (!ask || !_set.AskReports || ReportTo.Length == 0 || ok && (work != ChipResults.Written || TestedChips.Of(c).Any(e => e.Level == TestLevel.Write && board.StartsWith(e.Board.Split(' ')[0])))) return;
        if (_results2.FirstAsk(c, board, ok)) await Report(c, ok, false);
    }

    /// <summary>Where reports go. The tests set their own.</summary>
    internal string ReportTo = ChipReport.Repository;
    internal Func<Uri, Task<bool>>? OpenLink = null;

    private async Task ReportChip()
    {
        if (_chip is not { } c) { Log(LogLevel.Error, "SelectChipFirst"); return; }
        await Report(c, null, true);
    }

    private async Task Report(ChipDef c, bool? ok, bool asked)
    {
        List<string> facts = [];
        if (_dev != null && !_demo && !_busy && (asked ? await Ready() != null : true))
        {
            var p = Prog();
            // Without a chip in the socket the report is still possible.
            await Run(() => { try { facts = p.Facts(c); } catch (ProgrammerException e) when (!e.Key.StartsWith("ErrUsb")) { } });
        }
        var text = ChipReport.Text(c, BoardName, _dev is { } d ? $"firmware {d.Info.Firmware}, {d.Info.Driver}" : "not connected", typeof(MainWindow).Assembly.GetName().Version!.ToString(3), _results2.Of(c), facts);
        var intro = L.T(asked ? "ReportIntro" : ok == true ? "ReportWorked" : "ReportFailed", c.Name);
        var (answer, final) = await Dialogs.Report(this, intro, text, ReportTo.Length > 0 && !_demo, asked);
        switch (answer)
        {
            case Dialogs.ReportAnswer.Never:
                _set.AskReports = false;
                _set.Save();
                _askItem.IsChecked = false;
                break;
            case Dialogs.ReportAnswer.Open:
                var link = ChipReport.Issue(ReportTo, c, ok, final);
                if (!await (OpenLink ?? Launcher.LaunchUriAsync)(link)) await Copy(final);
                break;
            case Dialogs.ReportAnswer.Copy: await Copy(final); break;
        }
    }

    private async Task Copy(string text)
    {
        try { if (Clipboard is { } b) { await b.SetTextAsync(text); Log(LogLevel.Success, "LogReportCopied"); } }
        catch (Exception e) when (e is not OutOfMemoryException) { Log(LogLevel.Error, "ErrClipboard"); }
    }

    // ---------- security registers ----------

    private async Task EditSecurity()
    {
        if (await Ready() is not { } c) return;
        List<SecurityRegister> regs = [];
        var p = Prog();
        if (!await Run(() => regs = p.ReadSecurity(c))) return;
        var res = await Dialogs.Security(this, c.Name, regs, async (d, n) =>
        {
            if (await PickSave($"{c.Name.Replace('/', '_')}_security{n}.bin", [new("BIN") { Patterns = ["*.bin"] }]) is { } path && await SaveFile(path, d)) Log(LogLevel.Success, "LogSaved", path, ChipDef.FormatSize(d.Length));
        }, async () => await PickFiles(false) is [var f, ..] ? await LoadFile(f) : null);
        if (res is not { } r || !await MayModify(c)) return;
        if (await Dialogs.Ask(this, L.T("SecAsk", r.Number, c.Name), L.T("Write")) != true || _busy) return;
        if (_dev == null) { Log(LogLevel.Error, "ErrNoDevice"); return; }
        p = Prog();
        await Run(() => p.WriteSecurity(c, r.Number, r.Data, old =>
        {
            var f = BackupFile($"security{r.Number}_");
            ImageFile.SaveChecked(f, old);
            ((IOpHost)this).Log(LogLevel.Info, "LogBackupFile", f);
        }), () => Log(LogLevel.Success, "LogSecOk", r.Number));
    }

    // ---------- memory modules ----------

    private async Task EditSpd()
    {
        var d = _buffer.Data;
        if (d.Length == 0) { Log(LogLevel.Error, "ErrNoData"); return; }
        // More than an SPD has isn't needed, and the window needn't copy a large image.
        if (Spd.Find(d.Length > 1024 ? d[..1024] : d) is not { } spd) { Log(LogLevel.Warning, "SpdNone"); return; }
        if (await Dialogs.SpdEdit(this, spd) is not { } made || _busy || _buffer.Data != d) return;
        if (made.AsSpan().SequenceEqual(d.AsSpan(0, made.Length))) return;
        _buffer.Set(0, made);
        Hex.Select(0, 1);
        Log(LogLevel.Success, "LogSpdSet");
    }
}
