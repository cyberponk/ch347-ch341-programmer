using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Ch347.App;
using Ch347.App.Tests;
using Ch347.Core;
using Ch347.Core.Usb;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(TestAppBuilder))]
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Ch347.App.Tests;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    [ModuleInitializer]
    public static void Init()
    {
        Environment.SetEnvironmentVariable("CH347_CONFIG", Path.Combine(Path.GetTempPath(), "ch347-test-" + Guid.NewGuid().ToString("N")));
        DeviceFinder.List = () => [];            // "Disconnected" makes the window look for a real board
    }
}

public class UiTests
{
    // One test for all: the headless platform doesn't survive being started a second time.
    [AvaloniaFact]
    public async Task AllScenarios()
    {
        var failed = new List<string>();
        // UI_PART=2/3 runs every third scenario, from the second: for several processes at the same time. Without it all of them run.
        var part = Environment.GetEnvironmentVariable("UI_PART")?.Split('/').Select(int.Parse).ToArray() ?? [1, 1];
        foreach (var m in typeof(Scenarios).GetMethods().Where(m => m.DeclaringType == typeof(Scenarios) && m.Name != "Dispose").Where((_, i) => i % part[1] == part[0] - 1))
        {
            using var s = new Scenarios();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try { if (m.Invoke(s, null) is Task t) await t; }
            catch (Exception e) { failed.Add($"{m.Name}: {(e.InnerException ?? e)}"); }
            Console.WriteLine($"{m.Name}: {sw.ElapsedMilliseconds} ms");
        }
        Assert.True(failed.Count == 0, string.Join("\n\n", failed));
    }
}

/// <summary>Drives the real window with the simulated board, as a person would.</summary>
public sealed class Scenarios : IDisposable
{
    readonly MainWindow _w;
    readonly string _file = Path.GetTempFileName() + ".bin";
    readonly byte[] _data = new byte[100_000];

    public Scenarios()
    {
        if (Directory.Exists(Settings.Folder)) Directory.Delete(Settings.Folder, true);
        L.Set("en");
        new Random(9).NextBytes(_data);
        File.WriteAllBytes(_file, _data);
        _w = new MainWindow(["--demo", _file]);
        _w.Show();
        for (int i = 0; i < 3000 && Buf.Length == 0; i++) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(1); }       // the file is loaded in the background
    }

    /// <summary>A hidden window goes on looking for boards, and would take the ones of the next scenarios.</summary>
    static void PutAway(MainWindow w)
    {
        ((DispatcherTimer)typeof(MainWindow).GetField("_timer", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(w)!).Stop();
        w.Hide();
    }

    public void Dispose() { PutAway(_w); File.Delete(_file); L.Set("en"); }

    T C<T>(string name) where T : Control => _w.FindControl<T>(name)!;
    HexView Hex => C<HexView>("Hex");
    string Log => string.Concat(C<SelectableTextBlock>("LogBox").Inlines!.Select(i => i is Avalonia.Controls.Documents.Run r ? r.Text : "\n"));
    ByteBuffer Buf => (ByteBuffer)typeof(MainWindow).GetField("_buffer", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(_w)!;

    static async Task Until(Func<bool> ok, string what)
    {
        for (int i = 0; i < 1000; i++) { Dispatcher.UIThread.RunJobs(); if (ok()) return; await Task.Delay(10); }
        Assert.Fail("Timed out: " + what);
    }

    Task LogHas(string s) => Until(() => Log.Contains(s), $"log “{s}”. Log:\n{Log}");
    static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    void Tool(string text) => Click(C<WrapPanel>("ToolBar").Children.OfType<Button>().Single(b => ((StackPanel)b.Content!).Children.OfType<TextBlock>().Single().Text == text));

    void Menu(string top, string item)
    {
        var m = C<Menu>("MainMenu").Items.OfType<MenuItem>().Single(x => (string)x.Header! == top).Items.OfType<MenuItem>().Single(x => (string?)x.Header == item);
        Assert.True(m.IsEnabled, item);
        m.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }

    async Task<Window> Dialog() { await Until(() => _w.OwnedWindows.Count == 1, "dialog"); return _w.OwnedWindows[0]; }

    async Task Answer(string button, Action<Window>? before = null)
    {
        var d = await Dialog();
        before?.Invoke(d);
        Dispatcher.UIThread.RunJobs();
        Click(d.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == button));
        await Until(() => !_w.OwnedWindows.Contains(d), "dialog closed: " + string.Join(" / ", d.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text)));
    }

    static ToggleSwitch Switch(Window d, string name) => d.GetVisualDescendants().OfType<ToggleSwitch>().Single(t => t.Name == name);
    object? Call(string method, params object?[] args) => typeof(MainWindow).GetMethod(method, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(_w, args);
    static string Texts(Window d) => string.Join("\n", d.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));

    static void Type(Window d, params string[] texts)
    {
        var boxes = d.GetVisualDescendants().OfType<TextBox>().ToList();
        for (int i = 0; i < texts.Length; i++) boxes[i].Text = texts[i];
    }

    async Task PickChip(string name)
    {
        Click(C<Button>("FindChipButton"));
        await Answer("OK", d => Type(d, name));
        await LogHas(name);
    }

    public async Task WholeAutoRun()
    {
        Click(C<Button>("DetectButton"));
        var d = await Dialog();
        Assert.Equal(6, d.GetVisualDescendants().OfType<ListBox>().Single().ItemCount);
        await Answer("OK");
        await Answer("3.3 V");
        await LogHas("Voltage for 25xx chips: 3.3 V.");
        Assert.True(C<RadioButton>("V33").IsChecked);
        // never configured: asks what to do, then warns; Cancel in either does nothing
        Tool("Auto");
        await Answer("Cancel");
        Tool("Auto");
        await Answer("Start", d => Assert.Equal(6, d.GetVisualDescendants().OfType<CheckBox>().Count()));
        await Answer("Cancel");
        Assert.DoesNotContain("Erasing", Log);
        Tool("Auto");                                     // configured now: only the warning
        await Answer("Start");
        await LogHas("Auto finished");
        await Until(() => C<TextBlock>("CountText").Text!.StartsWith("Good: 1"), "counter");
        string[] order = ["The chip ID is right", "Erased.", "Written.", "Verified:", "Auto finished"];
        var at = order.Select(o => Log.IndexOf(o)).ToArray();
        Assert.True(at.All(i => i > 0) && at.SequenceEqual(at.Order()), Log);
        Assert.Equal(_data, Buf.Data[.._data.Length]);     // the file survived choosing a chip

        // change one byte in the hex view, see it fail, undo, see it pass
        Hex.Select(0x123, 1);
        Hex.Focus();
        _w.KeyTextInput("0"); _w.KeyTextInput("0");
        Assert.Equal(0, Buf.Data[0x123]);
        Tool("Verify");
        await LogHas("Bytes that differ: 1. First at 123h");
        Menu("_Buffer", "Undo"); Menu("_Buffer", "Undo");
        Assert.Equal(_data, Buf.Data);
        Tool("Verify");
        await Until(() => Log.Split("Verified:").Length == 3, "second verify");

        // smart write of a small change, then read it back
        Buf.Set(0x5000, [1, 2, 3]);
        Menu("_Operation", "Write changed blocks only");
        await LogHas("1 of 25 blocks changed");
        Menu("_Operation", "Read a range...");
        await Answer("OK", x => Type(x, "4FFF", "5"));
        await Answer("Yes");                              // unsaved change
        await LogHas("Read 5 B.");
        Assert.Equal(new byte[] { _data[0x4FFF], 1, 2, 3, _data[0x5003] }, Buf.Data);

        // erase: Cancel does nothing
        Tool("Erase");
        await Answer("Cancel");
        Tool("Blank check");
        await LogHas("not blank: first data at address 0h");
        Tool("Erase");
        await Answer("Erase");
        await Until(() => Log.Split("Erased.").Length == 3, "erased");
        Tool("Blank check");
        await LogHas("The chip is blank.");
    }

    public async Task NoChipNoData()
    {
        Tool("Auto");
        await LogHas("Select a chip first.");
        await PickChip("24C256");
        Buf.Load([], false);
        Tool("Write");
        await LogHas("There is no data to write");
        Tool("Fill");
        await Answer("OK", d => Type(d, "10", "20", "5A"));
        Assert.Equal(32768, Buf.Length);
        Assert.Equal((0xFF, 0x5A, 0x5A, 0xFF), (Buf.Data[0xF], Buf.Data[0x10], Buf.Data[0x2F], Buf.Data[0x30]));
        Tool("Auto");
        await Answer("Start");
        await Answer("Start");
        await LogHas("Auto finished");
    }

    public async Task WrongChipIsRefused()
    {
        await PickChip("W25Q64FV");
        Tool("Read");
        await Answer("No");
        await LogHas("has ID EF4016");
        Assert.Equal(_data, Buf.Data);
        await PickChip("24C01");
        Tool("Write");
        await Answer("Cancel");                           // file bigger than the chip
        Assert.DoesNotContain("Written", Log);
    }

    public async Task LowVoltageChipAtHighVoltageIsStopped()
    {
        await PickChip("W25Q32");
        Click(C<RadioButton>("V33"));
        await Until(() => C<RadioButton>("V33").IsChecked == true && Log.Contains("3.3 V."), "3.3 V");
        await PickChip("W25Q32FW");                       // going down is safe and happens at once
        await Until(() => C<RadioButton>("V18").IsChecked == true, "1.8 V");
        Click(C<RadioButton>("V33"));
        await Answer("3.3 V");
        await Until(() => C<RadioButton>("V33").IsChecked == true, "3.3 V again");
        Tool("Read");
        await Answer("Cancel");
        await LogHas("is a 1.8 V chip and the board gives 3.3 V");
        Assert.DoesNotContain("Reading", Log);
    }

    public async Task HighVoltageAsksWhenTheChipIsUnknown()
    {
        Click(C<RadioButton>("V33"));
        await Answer("Cancel");
        Assert.True(C<RadioButton>("V18").IsChecked);
    }

    public async Task FindAndGoTo()
    {
        Menu("_Buffer", "Find...");
        await Answer("Find next", d => Type(d, Convert.ToHexString(_data.AsSpan(0x4321, 6))));
        Assert.Equal((0x4321, 6), Hex.SelectedRange);
        Menu("_Buffer", "Go to...");
        await Answer("OK", d => Type(d, "1869F"));
        Assert.Equal(0x1869F, Hex.Cursor);
        Menu("_Buffer", "Go to...");
        var dlg = await Dialog();
        Type(dlg, "186A0");                               // one past the end
        Click(dlg.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "OK"));
        Assert.Contains(dlg.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "That is not a valid address." && t.IsVisible);
        await Answer("Cancel");
    }

    public async Task SeriesStops()
    {
        await PickChip("W25Q32");
        Menu("_Operation", "Series: Auto for each new chip");
        await Answer("3.3 V");
        await Answer("Start");
        await Answer("Start");
        await LogHas("Take the chip out.");
        Tool("Stop");
        await LogHas("Stopped.");
        await Until(() => C<TextBlock>("CountText").Text!.StartsWith("Good: 1"), "counter");
        Assert.True(C<Button>("DetectButton").IsEnabled);
    }

    public async Task CardsFollowTheType()
    {
        await PickChip("24C256");
        Assert.True(C<RadioButton>("V50").IsVisible);
        Assert.False(C<Grid>("VoltChoice").IsVisible || C<Border>("SpeedCard").IsVisible);
        await PickChip("AT24C02D");
        Assert.Contains("3.6 V", C<TextBlock>("VoltNote").Text);
        Tool("Read");
        await Answer("Cancel");
        Assert.DoesNotContain("Reading", Log);
        await PickChip("W25Q32BV");
        Assert.True(C<Grid>("VoltChoice").IsVisible && C<Border>("SpeedCard").IsVisible && !C<RadioButton>("V50").IsVisible);
        Assert.Equal("Recommended for W25Q32BV: 3.3 V", C<TextBlock>("VoltNote").Text);
        await PickChip("25LC256");
        Assert.True(C<TextBlock>("SpeedNote").IsVisible && !C<ComboBox>("SpeedBox").IsVisible);
        C<ComboBox>("SpeedBox").SelectedIndex = 4;
        Assert.Equal(4, Settings.Load().SpiClock);
        Assert.Equal("Connected to Demo (v0.00)", C<TextBlock>("OnlineText").Text);
    }

    public async Task SearchInTheLists()
    {
        C<ComboBox>("TypeBox").SelectedItem = ChipDatabase.Type25;
        var m = C<SearchList>("ManufBox");
        Assert.True(m.ItemsSource!.Cast<object>().Count() > 40);
        m.Focus();
        _w.KeyTextInput("w");
        Assert.True(m.IsOpen);
        _w.KeyTextInput("inb");
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(["WINBOND"], m.Shown);
        _w.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Assert.False(m.IsOpen);
        Assert.Equal("WINBOND", m.SelectedItem);
        var n = C<SearchList>("NameBox");
        n.Open("q32 bv");
        Assert.Equal(["W25Q32BV"], n.Shown.Select(x => x.ToString()));
        n.Accept();
        await LogHas("Chip: WINBOND W25Q32BV");
        n.Open("nothing like this");
        n.Accept();
        Assert.Equal("W25Q32BV", n.SelectedItem!.ToString());
    }

    public async Task ReadThreeTimes()
    {
        await PickChip("W25Q32");
        Tool("Read 3x");
        await Answer("3.3 V");
        await LogHas("Three identical readings");
        Assert.Contains("Reading number 3...", Log);
        Assert.Equal(4 << 20, Buf.Length);
        await LogHas("Everything read is FF");
    }

    public void EveryRibbonButtonHasAHint() => Assert.All(C<WrapPanel>("ToolBar").Children.OfType<Button>(), b => Assert.True(ToolTip.GetTip(b) is string { Length: > 10 } t && !t.StartsWith("Hint")));

    public async Task PartitionsAreWrittenAlone()
    {
        var img = new byte[4 << 20];
        new Random(2).NextBytes(img);
        System.Text.Encoding.ASCII.GetBytes("mtdparts=sfc:256k(boot),1024k(kernel),-(root)\0").CopyTo(img, 0x100);
        await PickChip("W25Q32");
        Buf.Load(img, false);
        var info = C<InfoPanel>("Info");
        await Until(() => info.Info?.Partitions.Count == 3, "partitions");
        Dispatcher.UIThread.RunJobs();
        var write = info.GetVisualDescendants().OfType<Button>().Where(b => b.Tag is Partition && b is not HyperlinkButton).ToList();
        Assert.Equal(["boot", "kernel", "root"], write.Select(b => ((Partition)b.Tag!).Name));
        Click(write[1]);
        await Answer("3.3 V");
        await Answer("Cancel");
        Assert.DoesNotContain("Writing “kernel”", Log);
        Click(write[1]);
        await Answer("Write");
        await LogHas("“kernel” written and verified: 256 of 256 blocks changed");
        Buf.MarkSaved();
        Tool("Read");
        await LogHas("Read 4 MB");
        var want = new byte[4 << 20];
        want.AsSpan().Fill(0xFF);
        img.AsSpan(0x40000, 0x100000).CopyTo(want.AsSpan(0x40000));
        Assert.True(want.AsSpan().SequenceEqual(Buf.Data));
        Assert.Null(info.Info);                           // the old partitions are gone at once

        // a file put into a partition stays inside it
        Buf.Load(img, false);
        await Until(() => info.Info?.Partitions.Count == 3, "partitions again");
        var kernel = info.Info!.Partitions[1];
        var replace = (Task)typeof(MainWindow).GetMethod("ReplacePart", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(_w, [kernel, _file, Buf.Data])!;
        await Answer("Yes");
        await replace;
        Assert.True(Buf.Data.AsSpan(0x40000, _data.Length).SequenceEqual(_data));
        Assert.All(Buf.Data[(0x40000 + _data.Length)..0x140000], b => Assert.Equal(0xFF, b));
        Assert.Equal(img[0x140000], Buf.Data[0x140000]);
        Assert.Equal(img[0x3FFFF], Buf.Data[0x3FFFF]);
    }

    double Priv(string method, params object[] a) => (double)typeof(HexView).GetMethod(method, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(Hex, a)!;
    double CharWidth => (double)typeof(HexView).GetField("_cw", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(Hex)!;
    void Resize(double width, double height = 800) { _w.Width = width; _w.Height = height; Dispatcher.UIThread.RunJobs(); }

    public void HexRowsFillTheWidth()
    {
        var seen = new SortedSet<int>();
        for (int w = 900; w <= 3000; w += 37)
        {
            Resize(w);
            int n = Hex.Columns;
            seen.Add(n);
            Assert.Equal(0, n % 8);
            Assert.True(Priv("AscX", n) <= Hex.Bounds.Width, $"{w}: {n} columns are cut off");
            Assert.True(Priv("AscX", n) + 33 * CharWidth + 4 > Hex.Bounds.Width, $"{w}: there was room for more than {n}");
        }
        Assert.True(seen.Min == (CharWidth < 7.5 ? 16 : 8) && seen.Count >= 5, string.Join(' ', seen));      // the fonts of Linux are wider than Consolas

        // resizing back and forth returns to the same place, and to the very end
        Resize(1080);
        Hex.Select(50_000, 1, true);
        long top = Hex.TopAddress;
        Assert.Equal(50_000 / Hex.Columns * Hex.Columns, top);
        Hex.Select(50_000, 1);
        for (int w = 900; w <= 2500; w += 100) { Resize(w); Assert.InRange(50_000, Hex.TopAddress, Hex.TopAddress + 2 * Hex.Columns - 1); }
        Resize(1080);
        Assert.Equal(top, Hex.TopAddress);

        // keys and mouse use the same rows as the picture
        Resize(1500);
        int cols = Hex.Columns;
        Hex.Select(cols * 2 + 3, 1, true);
        Hex.Focus();
        _w.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
        Assert.Equal(cols * 3 + 3, Hex.Cursor);
        _w.KeyPressQwerty(PhysicalKey.End, RawInputModifiers.None);
        Assert.Equal(cols * 4 - 1, Hex.Cursor);
        _w.KeyPressQwerty(PhysicalKey.Home, RawInputModifiers.None);
        Assert.Equal(cols * 3, Hex.Cursor);
        foreach (int col in new[] { 0, 7, 8, cols - 1 })
            foreach (var x in new[] { "HexX", "AscX" })
            {
                var at = Hex.TranslatePoint(new Point(Priv(x, col) + 3, 24), _w)!.Value;       // first row below the header
                _w.MouseDown(at, MouseButton.Left); _w.MouseUp(at, MouseButton.Left);
                Assert.Equal(Hex.TopAddress + col, Hex.Cursor);
            }
    }

    public async Task PartitionNameGoesToItsStart()
    {
        var img = new byte[4 << 20];
        System.Text.Encoding.ASCII.GetBytes("mtdparts=sfc:256k(boot),1024k(kernel),-(root)\0").CopyTo(img, 0x100);
        Buf.Load(img, false);
        var info = C<InfoPanel>("Info");
        await Until(() => info.Info?.Partitions.Count == 3, "partitions");
        Dispatcher.UIThread.RunJobs();
        var names = info.GetVisualDescendants().OfType<HyperlinkButton>().ToList();
        Assert.Equal(["boot", "kernel", "root"], names.Select(b => ((TextBlock)b.Content!).Text));
        Click(names[1]);
        Assert.Equal((0x40000, 0x100000), Hex.SelectedRange);
        Assert.InRange(0x40000, Hex.TopAddress, Hex.TopAddress + Hex.Columns - 1);
        Assert.True(Hex.IsFocused);
        foreach (var b in info.GetVisualDescendants().OfType<Button>()) if (b.Flyout is MenuFlyout f) Assert.Equal(["Save as a file...", "Load a file into it..."], f.Items.OfType<MenuItem>().Select(m => (string)m.Header!));
    }

    public async Task PartOfAChipGoesBackToItsPlace()
    {
        await PickChip("W25Q32");
        Click(C<RadioButton>("V33"));
        await LogHas("3.3 V.");
        Menu("_Operation", "Read a range...");
        await Answer("OK", d => Type(d, "10000", "1000"));
        await LogHas("Read 4 KB");
        Buf.Set(0x20, [0x42]);
        Tool("Write");
        await Answer("Yes");                              // at 10000h
        await Answer("Write", d => Switch(d, "WriteVerify").IsChecked = false);
        await LogHas("Written.");
        Assert.DoesNotContain("Verifying", Log);
        Tool("Verify");
        await Answer("No");                               // at 0: differs, and the mark is where the byte is
        await LogHas("First at 20h");
        Tool("Verify");
        await Answer("Yes");
        await LogHas("Verified:");
        Tool("Write");
        await Answer("Cancel");
        Buf.MarkSaved();
        Tool("Read");
        await LogHas("Read 4 MB");
        Assert.Equal((0xFF, 0x42), (Buf.Data[0x20], Buf.Data[0x10020]));
        Tool("Verify");                                   // a whole chip: no question
        await Until(() => Log.Split("Verified:").Length == 3, "verified without asking");
    }

    public async Task SlowServerDoesNotFreezeTheWindow()
    {
        var work = typeof(MainWindow).GetMethod("FileWork", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.MakeGenericMethod(typeof(string));
        using var gate = new ManualResetEventSlim();
        var before = Buf.Data;
        var t = (Task<string?>)work.Invoke(_w, ["server", () => { gate.Wait(); return "late"; }, true])!;
        Assert.False(t.IsCompleted);                      // the window has its thread back
        await LogHas("Waiting for server");
        await (Task)Call("OpenFile", _file)!;             // locked meanwhile
        Assert.Same(before, Buf.Data);
        Tool("Stop");
        await Until(() => t.IsCompleted, "stopped");
        Assert.Null(await t);
        gate.Set();
        Assert.Contains("Stopped", Log);
        await (Task)Call("OpenFile", _file)!;
        Assert.NotSame(before, Buf.Data);

        var gone = Path.Combine(Settings.Folder, "gone", "x.bin");
        await (Task)Call("SaveTo", gone)!;
        Assert.Equal(_data, Buf.Data);
        Assert.False(File.Exists(gone));
    }

    public void NullsInTheSettings()
    {
        Directory.CreateDirectory(Settings.Folder);
        File.WriteAllText(Path.Combine(Settings.Folder, "settings.json"), """{"Language":null,"LastFolder":null,"ChipType":null,"Manufacturer":null,"ChipName":null,"Board":null}""");
        var w = new MainWindow([]);
        w.Show(); Dispatcher.UIThread.RunJobs(); PutAway(w);
        L.Set(null); L.Set("en");
    }

    public async Task SpdWindow()
    {
        var d = new byte[512];
        new byte[] { 0x23, 0x11, 0x0C, 0x02, 0x85, 0x21 }.CopyTo(d, 0);
        (d[12], d[13], d[18]) = (1, 3, 5);
        System.Text.Encoding.ASCII.GetBytes("OLD-PART            ").CopyTo(d, 329);
        Buf.Load(new byte[512], false);
        Menu("_Tools", "Memory module (SPD)...");
        await LogHas("doesn't begin with the SPD");
        Buf.Load(d, false);
        Menu("_Tools", "Memory module (SPD)...");
        await Answer("Apply", w =>
        {
            Assert.Contains("DDR4-3200", Texts(w)); Assert.Contains("8 GB", Texts(w));
            var boxes = w.GetVisualDescendants().OfType<TextBox>().ToList();
            Assert.Equal("OLD-PART", boxes[1].Text);
            boxes[1].Text = "NEW-PART"; boxes[2].Text = "0BADCAFE";
        });
        await LogHas("SPD in the buffer was changed");
        var n = Spd.Find(Buf.Data)!;
        Assert.True(n.SumsOk);
        Assert.Equal(("NEW-PART", "0BADCAFE"), (n.Values.PartNumber, n.Values.Serial));
        Call("OnBufferChanged");
        Buf.Undo();
        Assert.Equal(d, Buf.Data);
    }

    public async Task SecurityWindow()
    {
        var c = ChipDatabase.Load().Chips.First(x => x.Name == "W25Q128JV-IM");
        var f = new SimFlash([0xEF, 0x70, 0x18], 16 << 20);
        f.Security[0][0] = 0x11; f.Sr2 = 0x20;
        Call("Disconnected"); Call("Connected", new SimulatedDevice { Flash = f, VoltageSet = 3300, FixedMv = 3300 }, 3300);
        Call("SelectChip", c);
        Menu("_Tools", "Security registers...");
        await Answer("Write", w =>
        {
            var box = w.GetVisualDescendants().OfType<TextBox>().Single(b => b.AcceptsReturn);
            var write = w.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Write");
            Assert.StartsWith("11 FF", box.Text); Assert.False(write.IsEnabled);
            var which = w.GetVisualDescendants().OfType<ComboBox>().Single();
            which.SelectedIndex = 2; Dispatcher.UIThread.RunJobs(); Assert.True(box.IsReadOnly && !write.IsEnabled);
            which.SelectedIndex = 0;
            box.Text = "1"; Dispatcher.UIThread.RunJobs(); Assert.False(write.IsEnabled);
            box.Text = "22 33"; Dispatcher.UIThread.RunJobs(); Assert.True(write.IsEnabled);
        });
        await Answer("Write");
        await LogHas("Security register 1 written and verified");
        Assert.Equal([0x22, 0x33, 0xFF], f.Security[0][..3]);
        Assert.Contains("security1_", Log);
        foreach (var x in Directory.GetFiles(Settings.BackupFolder, "security1_W25Q128JV-IM_*.bin").Where(x => File.GetCreationTime(x) > DateTime.Now.AddMinutes(-1))) File.Delete(x);
    }

    public async Task UntestedChipAndReport()
    {
        typeof(MainWindow).GetField("_demo", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(_w, false);
        BoardModel.Answer = "";
        var sim = new SimulatedDevice { Flash = new SimFlash([0xEF, 0x40, 0x16], 4 << 20) };
        Call("Disconnected"); Call("Connected", new Ch347.Core.Usb.LoggingDevice(sim), 1800);
        _w.ReportTo = "https://github.com/a/b";
        var opened = new List<Uri>();
        _w.OpenLink = u => { opened.Add(u); return Task.FromResult(true); };
        Call("SelectChip", ChipDatabase.Load().Chips.First(x => x.Id == "EF4016"));
        Assert.Equal("not yet", C<TextBlock>("VTested").Text);

        Tool("Write");
        await Answer("No", w => Assert.Contains("YaoJie V2.13", Texts(w)));            // another board: no voltage switch from now on
        await LogHas("without a voltage switch");
        Assert.Equal(BoardModel.Other, BoardModel.Answer);
        Assert.Equal(0, sim.GpioGet().Dir & 0x40);
        await Answer("Go on", w => Assert.Contains("Nobody has reported yet", Texts(w)));
        await Answer("Write");
        await Answer("Open GitHub", w => { Assert.Contains("sends nothing", Texts(w)); Assert.Empty(opened); });
        await Until(() => opened.Count == 1, "browser");
        Assert.Contains("works", opened[0].AbsoluteUri); Assert.Contains("%28other%20board%29", opened[0].AbsoluteUri);
        Assert.Equal("worked here", C<TextBlock>("VTested").Text);

        Tool("Write");                                                                   // neither question comes twice
        await Answer("Cancel", w => Assert.Contains("Write", Texts(w)));
        Assert.Empty(_w.OwnedWindows);

        Menu("_Tools", "Report this chip...");                                          // any time, by the user
        await Answer("Copy", w => Assert.DoesNotContain("Don't ask again", Texts(w)));
        Assert.Single(opened);
        BoardModel.Answer = "";
    }

    public async Task HexFileStaysAHexFile()
    {
        var dir = Path.Combine(Settings.Folder, "hex");
        Directory.CreateDirectory(dir);
        var f = Path.Combine(dir, "a.ihx");
        File.WriteAllText(f, ImageFile.ToHex(_data));
        await (Task)Call("OpenFile", f)!;
        Buf.Set(5, [0x77]);
        Menu("_File", "Save");
        await LogHas("Saved");
        Assert.StartsWith(":", File.ReadAllText(f));
        Assert.Equal(Buf.Data, ImageFile.Load(f).Data);
    }

    public async Task ListRowsCanBeClicked()
    {
        C<ComboBox>("TypeBox").SelectedItem = ChipDatabase.Type25;
        var m = C<SearchList>("ManufBox");
        m.Open("winbond");
        Dispatcher.UIThread.RunJobs();
        var list = (ListBox)typeof(SearchList).GetField("_list", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(m)!;
        await Until(() => list.GetVisualDescendants().OfType<ListBoxItem>().Any(), "rows");
        var row = list.GetVisualDescendants().OfType<ListBoxItem>().First();
        var top = TopLevel.GetTopLevel(row)!;
        var at = row.TranslatePoint(new Point(20, row.Bounds.Height / 2), top)!.Value;
        top.MouseDown(at, MouseButton.Left); top.MouseUp(at, MouseButton.Left);
        Assert.False(m.IsOpen);
        Assert.Equal("WINBOND", m.SelectedItem);
    }

    public async Task AnUnforeseenErrorKeepsTheWindow()
    {
        App.KeepRunning(_w);
        async void Bad() { await Task.Yield(); throw new InvalidOperationException("test mistake"); }
        Bad();
        await LogHas("Unexpected error: test mistake");
        var run = typeof(MainWindow).GetMethod("Run", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        Assert.False(await (Task<bool>)run.Invoke(_w, [(Action)(() => throw new OutOfMemoryException("test memory")), null, false])!);
        await LogHas("test memory");
        Assert.True(C<Button>("DetectButton").IsEnabled);
        Assert.Equal(_data, Buf.Data);
        Assert.Contains("test memory", File.ReadAllText(Settings.CrashLogFile));
    }

    public async Task AboutNamesTheAuthor()
    {
        Menu("_Help", "About");
        await Answer("Close", d => Assert.Contains(d.GetVisualDescendants().OfType<HyperlinkButton>(), h => h.NavigateUri!.ToString() == "https://github.com/cyberponk"));
    }

    public void Languages()
    {
        foreach (var lang in new[] { "zh-CN", "zh-TW" })
        {
            L.Set(lang);
            Dispatcher.UIThread.RunJobs();
            var all = C<Menu>("MainMenu").Items.OfType<MenuItem>().SelectMany(m => m.Items.OfType<MenuItem>().Prepend(m)).Select(m => (string)m.Header!)
                .Except(L.Languages.Select(l => l.Name));
            Assert.All(all, t => Assert.Contains(t, c => c >= 0x4E00));
        }
        L.Set("pt-BR");
        Assert.Equal("Conectado a Demo (v0.00)", C<TextBlock>("OnlineText").Text);
    }

    public async Task WriteAsksForEraseAndVerify()
    {
        await PickChip("W25Q32");
        Click(C<RadioButton>("V33"));
        await LogHas("3.3 V.");
        Tool("Write");
        await Answer("Cancel", d => Assert.True(Switch(d, "WriteErase").IsChecked == true && Switch(d, "WriteVerify").IsChecked == true));
        Assert.DoesNotContain("Erasing", Log);
        Tool("Write");
        await Answer("Write");
        await LogHas("Verified:");
        Assert.True(Log.IndexOf("Erased.") < Log.IndexOf("Written."));
        // Without erase on a chip that holds other data: refused, nothing is written. The choice is remembered.
        Buf.Set(0, [(byte)~_data[0]]);
        Tool("Write");
        await Answer("Write", d => Switch(d, "WriteErase").IsChecked = false);
        await LogHas("has to be erased first");
        Tool("Write");
        await Answer("Cancel", d => { Assert.False(Switch(d, "WriteErase").IsChecked); Assert.Contains("Only works where the chip is blank", Texts(d)); });
        Menu("_Buffer", "Undo");
        Tool("Verify");
        await Until(() => Log.Split("Verified:").Length == 3, "chip unchanged");
        await PickChip("24C512");                         // an EEPROM has nothing to erase
        Buf.Load(new byte[1000], false);
        Tool("Write");
        await Answer("Cancel", d => Assert.Single(d.GetVisualDescendants().OfType<ToggleSwitch>()));
    }

    public async Task IdleBoardGoesBackToLowVoltage()
    {
        var limit = MainWindow.IdleLimit;
        try
        {
            var flash = new SimFlash([0xEF, 0x40, 0x16], 4 << 20);
            var dev = new SimulatedDevice { Flash = flash, VoltageSet = 1800 };
            Call("Disconnected"); Call("Connected", dev, 1800);
            await PickChip("W25Q32");
            Click(C<RadioButton>("V33"));
            await Until(() => C<RadioButton>("V33").IsChecked == true, "3.3 V");
            flash.StuckBusy = true;                       // a chip that still erases keeps its voltage
            flash.Transfer([0x06], []); flash.Transfer([0xC7], []);
            MainWindow.IdleLimit = TimeSpan.Zero;
            for (int i = 0; i < 250; i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(10); }
            Assert.True(C<RadioButton>("V33").IsChecked);
            flash.StuckBusy = false;
            await LogHas("the voltage is back at 1.8 V");
            Assert.True(C<RadioButton>("V18").IsChecked);
            Assert.Equal(0x40, dev.GpioLevel & 0x40);
            Tool("Read");
            await Answer("3.3 V");                        // asked again
            await LogHas("Read 4 MB");
        }
        finally { MainWindow.IdleLimit = limit; }
    }

    public async Task BoardWithoutVoltageSwitch()
    {
        Call("Disconnected"); Call("Connected", new SimulatedDevice { Flash = new SimFlash([0xEF, 0x60, 0x16], 4 << 20), FixedMv = 3300 }, 3300);
        await LogHas("This board can't switch the voltage");
        Assert.False(C<Grid>("VoltChoice").IsVisible);
        Assert.Equal("3.3 V (fixed)", C<RadioButton>("V50").Content);
        Assert.Equal("About 1.5 MHz, fixed on this board", C<TextBlock>("SpeedNote").Text);
        await PickChip("W25Q32FW");                       // 1.8 V: only with an adapter
        Assert.Contains("1.8 V adapter", C<TextBlock>("VoltNote").Text);
        Tool("Read");
        await Answer("Cancel");
        Assert.DoesNotContain("Reading", Log);
        Tool("Read");
        await Answer("Yes");
        await LogHas("Read 4 MB");
        Tool("Read");                                     // not asked twice
        await Until(() => Log.Split("Read 4 MB").Length == 3 || _w.OwnedWindows.Count > 0, "second read");
        if (_w.OwnedWindows.Count > 0) { Assert.Contains("aren't saved", Texts(_w.OwnedWindows[0])); await Answer("Cancel"); }
        Buf.MarkSaved();
    }

    public async Task FindAllAndBookmarks()
    {
        var d = new byte[0x10000];
        foreach (int a in new[] { 0x100, 0x5000, 0xFFF0 }) System.Text.Encoding.ASCII.GetBytes("Kernel").CopyTo(d, a);
        File.WriteAllBytes(_file, d);
        await (Task)Call("OpenFile", _file)!;
        Menu("_Buffer", "Find...");
        await Answer("Find all", w => { Type(w, "kernel"); var r = w.GetVisualDescendants().OfType<RadioButton>().ToList(); r[1].IsChecked = true; w.GetVisualDescendants().OfType<CheckBox>().Single().IsChecked = true; });
        var res = await Dialog();
        Assert.Contains("Found: 3", Texts(res));
        Assert.Equal((0x100, 6), Hex.SelectedRange);
        res.GetVisualDescendants().OfType<ListBox>().Single().SelectedIndex = 1;
        Assert.Equal((0x5000, 6), Hex.SelectedRange);
        Menu("_Buffer", "Find next"); Assert.Equal(0xFFF0, Hex.SelectedRange.Start);
        Menu("_Buffer", "Find next"); Assert.Equal(0x100, Hex.SelectedRange.Start);
        Menu("_Buffer", "Find previous"); Assert.Equal(0xFFF0, Hex.SelectedRange.Start);
        res.Close();
        await Until(() => _w.OwnedWindows.Count == 0, "results closed");

        Menu("_Buffer", "Bookmark...");
        await Answer("OK", w => Type(w, "My kernel"));
        var info = C<InfoPanel>("Info");
        List<Button> Marks() => info.GetVisualDescendants().OfType<Button>().Where(b => b.Tag is Bookmark).ToList();
        await Until(() => Marks().Count == 2, "bookmark shown");
        Assert.Equal(new Bookmark("My kernel", 0xFFF0, 6), Marks()[0].Tag);
        Hex.Select(0, 1);
        Click(Marks()[0]);
        Assert.Equal((0xFFF0, 6), Hex.SelectedRange);
        Buf.MarkSaved();
        await (Task)Call("OpenFile", _file)!;                          // still there when the file is opened again
        Dispatcher.UIThread.RunJobs();
        await Until(() => Marks().Count == 2, "bookmark remembered");
        Click(Marks()[1]);
        await Until(() => Marks().Count == 0, "bookmark removed");
        await (Task)Call("OpenFile", _file)!;
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(Marks());
    }

    public async Task UBootSettingsAreEdited()
    {
        Menu("_Tools", "U-Boot settings...");
        await LogHas("No U-Boot settings recognized");
        var d = new byte[0x20000];
        d.AsSpan().Fill(0xFF);
        d.AsSpan(0x10004, 0x1000 - 4).Clear();
        System.Text.Encoding.ASCII.GetBytes("bootdelay=0\0bootcmd=run x\0").CopyTo(d, 0x10004);
        BitConverter.TryWriteBytes(d.AsSpan(0x10000), System.IO.Hashing.Crc32.HashToUInt32(d.AsSpan(0x10004, 0xFFC)));
        Buf.Load((byte[])d.Clone(), false);
        var info = C<InfoPanel>("Info");
        Button? Edit() => info.GetVisualDescendants().OfType<Button>().SingleOrDefault(b => b.Content as string == "Edit as text...");
        await Until(() => Edit() != null, "Edit button");
        Click(Edit()!);
        await Answer("OK", w => Assert.Equal("bootdelay=0\nbootcmd=run x", w.GetVisualDescendants().OfType<TextBox>().First().Text));
        Assert.Equal(d, Buf.Data);                        // unchanged text, unchanged bytes
        Click(Edit()!);
        await Answer("OK", w => { Type(w, "broken"); Dispatcher.UIThread.RunJobs(); Assert.False(w.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "OK").IsEnabled); Type(w, "bootdelay=3\nbootcmd=run x"); });
        await LogHas("checksum corrected");
        Assert.Equal(("bootdelay", "3"), Assert.Single(UBootEnv.Find(Buf.Data)).Vars[0]);
        Menu("_Buffer", "Undo");
        Assert.Equal(d, Buf.Data);
    }

    InfoPanel Panel => C<InfoPanel>("Info");
    Button CardButton(string text, int n = 0) => Panel.GetVisualDescendants().OfType<Button>().Where(b => b.Content as string == text).ElementAt(n);
    TextBox? Setting(string name) => Panel.GetVisualDescendants().OfType<TextBox>().SingleOrDefault(t => t.Tag as string == name);

    public async Task BootSettingsInTheCard()
    {
        var d = new byte[0x20000];
        System.Text.Encoding.ASCII.GetBytes("U-Boot 2013.07 (test)").CopyTo(d, 0x500);
        System.Text.Encoding.ASCII.GetBytes("bootargs=quiet\0bootdelay=1\0\0").CopyTo(d, 0x1000);
        Buf.Load((byte[])d.Clone(), false);
        await Until(() => Setting("bootdelay") != null, "settings in the card");
        Assert.False(CardButton("Apply").IsEnabled);
        Setting("bootdelay")!.Text = "300";                         // one byte too long in total? no room at all in a built-in list
        Dispatcher.UIThread.RunJobs();
        Assert.False(CardButton("Apply").IsEnabled);
        Assert.Contains(Panel.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Too long by 2 bytes." && t.IsVisible);
        Setting("bootdelay")!.Text = "0";
        Dispatcher.UIThread.RunJobs();
        Panel.Draw();                                               // typed values survive a redraw
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("0", Setting("bootdelay")!.Text);
        Assert.Equal(d, Buf.Data);
        await PickChip("W25Q32");
        Tool("Verify");
        await Answer("3.3 V");
        await Answer("Cancel", w => Assert.Contains("aren't applied", Texts(w)));
        Click(CardButton("Apply"));
        await Answer("Cancel", w => Assert.Contains("part of the U-Boot program", Texts(w)));
        Assert.Equal(d, Buf.Data);
        Click(CardButton("Apply"));
        await Answer("Apply");
        await LogHas("checksum corrected");
        var want = (byte[])d.Clone(); want[0x1000 + "bootargs=quiet\0bootdelay=".Length] = (byte)'0';
        Assert.Equal(want, Buf.Data);
        await Until(() => !CardButton("Apply").IsEnabled, "nothing pending");
        Assert.Equal("0", Setting("bootdelay")!.Text);
        Menu("_Buffer", "Undo");
        await Until(() => Setting("bootdelay")?.Text == "1", "undo reaches the card");
        Setting("bootargs")!.Text = "x";
        Click(CardButton("Discard"));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("quiet", Setting("bootargs")!.Text);
        var link = Panel.GetVisualDescendants().OfType<HyperlinkButton>().Single(b => b.Tag is BootLoader);
        Click(link);
        Assert.Equal(0x500, Hex.SelectedRange.Start);
        // Changed in the hex view after it was shown: never written over
        Setting("bootdelay")!.Text = "5";
        Dispatcher.UIThread.RunJobs();
        Buf.Set(0x1002, [(byte)'X']);
        Click(CardButton("Apply"));
        await Answer("Apply");
        await LogHas("has changed in the meantime");
        Buf.Load(new byte[100], false);
        Dispatcher.UIThread.RunJobs();
        Assert.False(Panel.HasPending);
    }

    public async Task Esp32SettingsInTheCard()
    {
        var b = new List<byte> { 0xE9, 1, 2, 0x2F, 0, 0, 0, 0, 0xEE, 0, 0, 0, 9, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 8, 0, 0, 0, 1, 1, 1, 1, 1, 1, 1, 1 };
        while (b.Count % 16 != 15) b.Add(0);
        b.Add(0xEF);
        b.AddRange(System.Security.Cryptography.SHA256.HashData(b.ToArray()));
        b.AddRange(new byte[500]);
        Buf.Load([.. b], false);
        ComboBox? Combo(string n) => Panel.GetVisualDescendants().OfType<ComboBox>().SingleOrDefault(c => c.Name == n);
        await Until(() => Combo("EspSize") != null, "ESP settings");
        Assert.Equal(("DIO", "4 MB", "80 MHz"), (Combo("EspMode")!.SelectedItem, Combo("EspSize")!.SelectedItem, Combo("EspFreq")!.SelectedItem));
        Combo("EspSize")!.SelectedIndex = 4;
        Click(CardButton("Apply"));
        await LogHas("hash corrected");
        Assert.Equal(4, EspBoot.Find(Buf.Data)!.SizeCode);
        Menu("_Buffer", "Undo");
        Assert.Equal(b, Buf.Data);
    }

    public void OverviewScrollsAndFollows()
    {
        var map = C<Overview>("Map");
        foreach (double scale in new[] { 1, 1.25, 1.5, 2 })
        {
            TestScaling.Set(_w, scale);
            foreach (int size in new[] { 0x800000, 0x1800, 100, 1 })
            {
                Buf.Load(new byte[size], false);
                Resize(1100); Resize(1140);
                Assert.Equal(Math.Round(map.LineHeight * scale), map.LineHeight * scale, 6);     // whole screen pixels
                void Inside() { var b = map.ViewBox; Assert.True(b.Y >= 0 && b.Height > 0 && b.Bottom <= map.Bounds.Height + 2, $"{size}: {b} in {map.Bounds}"); }
                Hex.ScrollTo(0); Inside(); Assert.Equal(0, map.ViewBox.Y);
                Hex.ScrollTo(long.MaxValue / 2); Inside();
                if (Hex.Rows > 1000) Assert.InRange(map.ViewBox.Bottom, map.Bounds.Height - 3, map.Bounds.Height + 1);
                _w.CaptureRenderedFrame();
            }
        }
        TestScaling.Set(_w, 1);
        Buf.Load(new byte[0x800000], false);
        Dispatcher.UIThread.RunJobs();
        Hex.ScrollTo(0);
        var o = map.TranslatePoint(new Point(20, 0), _w)!.Value;
        void Move(double y) => _w.MouseMove(o + new Point(0, y));
        double y = map.Bounds.Height - 40;
        // A click shows that place, a little movement of the hand changes nothing.
        _w.MouseDown(o + new Point(0, y), MouseButton.Left);
        long top = (long)(y / 2) - Hex.VisibleRows / 2;
        Assert.Equal(top, Hex.TopRow);
        Move(y + 2);
        Assert.Equal(top, Hex.TopRow);
        Move(-2000);
        Assert.Equal(0, Hex.TopRow);
        _w.MouseUp(o, MouseButton.Left);
        Move(50);
        Assert.Equal(0, Hex.TopRow);
        // Dragged, the box stays under the mouse all the way, in both directions and in buffers of any size.
        foreach (int size in new[] { 0x800000, 0x8000, 0x1800, 0x400 })
        {
            Buf.Load(new byte[size], false);
            Dispatcher.UIThread.RunJobs();
            Hex.ScrollTo(0);
            double run = Math.Min(map.Bounds.Height, Hex.Rows * map.LineHeight) - map.ViewBox.Height, grab = 5;
            _w.MouseDown(o + new Point(0, grab), MouseButton.Left);
            foreach (double at in Enumerable.Range(2, (int)run - 2).Concat(Enumerable.Range(2, (int)run - 2).Reverse()).Select(v => (double)v))
            {
                Move(grab + at);
                Assert.True(Math.Abs(map.ViewBox.Y - at) <= 2.5, $"{size}: mouse {at}, box {map.ViewBox.Y}");
                if ((int)at % 20 == 0) _w.CaptureRenderedFrame();
            }
            Move(grab + run + 300); Assert.Equal(Hex.Rows - Hex.VisibleRows, Hex.TopRow);
            _w.MouseUp(o + new Point(0, grab), MouseButton.Left);

            // The scroll bar and the box go along evenly.
            Hex.ScrollTo(0);
            Dispatcher.UIThread.RunJobs();
            var bar = C<Avalonia.Controls.Primitives.ScrollBar>("HexBar");
            var thumb = bar.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.Thumb>().Single();
            var t = thumb.TranslatePoint(new Point(thumb.Bounds.Width / 2, thumb.Bounds.Height / 2), _w)!.Value;
            _w.MouseMove(t); _w.MouseDown(t, MouseButton.Left);
            double before = 0, barRun = bar.Bounds.Height;
            for (int k = 1; k < 100; k++)
            {
                _w.MouseMove(t + new Point(0, k)); Dispatcher.UIThread.RunJobs();
                Assert.InRange(map.ViewBox.Y - before, -2.1, 6);
                before = map.ViewBox.Y;
            }
            Assert.True(before > 20 || size <= 0x400, $"{size}: {before}");
            _w.MouseUp(t + new Point(0, 99), MouseButton.Left);
        }
        Buf.Load(new byte[0x800000], false);
        Hex.ScrollTo(0);
        _w.MouseWheel(o + new Point(0, 50), new Vector(0, -1));
        Assert.Equal(3, Hex.TopRow);

        // It takes only width the hex view has no use for.
        foreach (int w in new[] { 900, 1000, 1080, 1140, 1300, 1900 })
        {
            Resize(w);
            Assert.InRange(map.Bounds.Width, HexPanel.MinMap, HexPanel.MaxMap);
            Assert.Equal(HexView.ColumnsFor(Hex.Bounds.Width + map.Bounds.Width - HexPanel.MinMap, CharWidth), Hex.Columns);
        }
        double widest = 0;                      // at which width depends on the font
        for (int w = 900; w <= 1300; w += 10) { Resize(w); widest = Math.Max(widest, map.Bounds.Width); }
        Assert.Equal(HexPanel.MaxMap, widest);
        Resize(1000);

        foreach (int cols in new[] { 8, 16, 24, 48, 256 })
            foreach (int width in new[] { 1, 60, 150, 300 })
            {
                var x = Overview.Across(width, cols);
                Assert.Equal(width, x.Length);
                Assert.All(x, v => Assert.InRange(v, -1, cols * 3 - 1));
                if (width >= cols * 3) Assert.Equal(Enumerable.Range(0, cols), x.Where(v => v >= 0).Select(v => v / 3).Distinct());
            }
        Buf.Load([], false);
        _w.MouseDown(o, MouseButton.Left); _w.MouseUp(o, MouseButton.Left);
        _w.CaptureRenderedFrame();
    }

    public async Task SocketShowsWhereTheChipGoes()
    {
        var socket = C<SocketView>("Socket");
        string Note() => C<TextBlock>("SocketNote").Text!;
        foreach (var (name, place, note) in new[] { ("W25Q32BV", SocketPlace.Half25, "away from the lever"), ("AT24C256B", SocketPlace.Half24, "beside the lever"), ("AT45DB321B", SocketPlace.Empty, "adapter") })
        {
            var chip = ChipDatabase.Load().Chips.First(c => c.Name == name);
            Call("SelectChip", chip);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal((place, name), (socket.Place, socket.Name1));
            Assert.Contains(note, Note());
        }
        // Every kind has its place, also before a chip is chosen.
        foreach (var (type, place) in ChipDatabase.Types.Zip([SocketPlace.Half25, SocketPlace.Half24, SocketPlace.Half25, SocketPlace.Half25, SocketPlace.Empty]))
        {
            C<ComboBox>("TypeBox").SelectedItem = type;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(place, socket.Place);
            _w.CaptureRenderedFrame();
        }
        await Task.CompletedTask;
    }

    public async Task WindowAndSplittersAreRemembered()
    {
        await Task.CompletedTask;
        Assert.Equal(WindowState.Maximized, _w.WindowState);                    // the first time
        var w = _w;
        w.WindowState = WindowState.Normal;
        Resize(1111, 777);
        w.Position = new PixelPoint(30, 40);
        var rows = C<Grid>("Rows"); var lower = C<Grid>("Lower");
        rows.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star); rows.RowDefinitions[2].Height = new GridLength(1, GridUnitType.Star);
        lower.ColumnDefinitions[0].Width = new GridLength(3, GridUnitType.Star); lower.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
        Dispatcher.UIThread.RunJobs();
        Call("RememberWindow");
        w.WindowState = WindowState.Maximized;
        Call("RememberWindow");
        var set = (Settings)typeof(MainWindow).GetField("_set", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(w)!;
        set.Save();
        var again = Settings.Load();
        Assert.True(again.Maximized);
        Assert.Equal((1111, 777, 30, 40), (again.Width, again.Height, again.X, again.Y));
        Assert.InRange(again.LowerShare, 0.49, 0.51);
        Assert.InRange(again.LogShare, 0.74, 0.76);
        var second = new MainWindow(["--demo"]);
        second.Show();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(WindowState.Maximized, second.WindowState);
        var r2 = second.FindControl<Grid>("Rows")!;
        Assert.InRange(r2.RowDefinitions[2].ActualHeight / r2.RowDefinitions[0].ActualHeight, 0.97, 1.03);
        PutAway(second);
    }

    public async Task OnlyWhatIsPossibleIsEnabled()
    {
        bool M(string top, string item) => C<Menu>("MainMenu").Items.OfType<MenuItem>().Single(x => (string)x.Header! == top).Items.OfType<MenuItem>().Single(x => (string?)x.Header == item).IsEnabled;
        bool B(string text) => C<WrapPanel>("ToolBar").Children.OfType<Button>().Single(b => ((StackPanel)b.Content!).Children.OfType<TextBlock>().Single().Text == text).IsEnabled;
        string[] bufferButtons = ["Save", "Fill", "Write", "Verify", "Auto", "Find"];
        (string, string)[] bufferItems = [("_File", "Save"), ("_File", "Save as..."), ("_Buffer", "Fill..."), ("_Buffer", "Find..."), ("_Buffer", "Go to..."),
            ("_Buffer", "Bookmark..."), ("_Operation", "Auto"), ("_Operation", "Write"), ("_Operation", "Verify"), ("_Operation", "Write changed blocks only")];
        (string, string)[] boardItems = [("_Operation", "Read"), ("_Operation", "Read 3x"), ("_Operation", "Erase"), ("_Operation", "Blank check"), ("_Operation", "Detect")];
        Buf.Load([], false);
        Assert.All(bufferButtons, n => Assert.False(B(n), n));
        Assert.All(bufferItems, n => Assert.False(M(n.Item1, n.Item2), n.Item2));
        Assert.All(boardItems, n => Assert.True(M(n.Item1, n.Item2), n.Item2));
        Assert.False(M("_Operation", "Stop"));
        Buf.Load(new byte[4], false);
        Assert.All(bufferButtons, n => Assert.True(B(n), n));
        Assert.All(bufferItems, n => Assert.True(M(n.Item1, n.Item2), n.Item2));

        // What the chip type has no use for.
        foreach (var (type, speed, id) in new[] { (ChipDatabase.Type25, true, true), (ChipDatabase.Type24, false, false), (ChipDatabase.Type95, false, false), (ChipDatabase.TypeNand, true, true) })
        {
            C<ComboBox>("TypeBox").SelectedItem = type;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal((speed, id), (M("_Operation", L.T("SpiSpeed")), M("_Auto options", L.T("IdCheck"))));
            Assert.Equal(type != ChipDatabase.Type24, M("_Operation", L.T("StatusDots")));
        }

        // Without a board nothing that needs one; it comes back by itself.
        Call("Disconnected");
        Assert.All(boardItems, n => Assert.False(M(n.Item1, n.Item2), n.Item2));
        Assert.False(B("Read") || B("Write") || B("Verify") || C<Button>("DetectButton").IsEnabled);
        Assert.True(B("Save") && M("_File", "Save"));
        await Task.CompletedTask;
    }

    public void ChipCardHeights()
    {
        Assert.Equal(new[] { 30.0, 30, 30, 30, 30 }, new Control[] { C<ComboBox>("TypeBox"), C<SearchList>("ManufBox"), C<SearchList>("NameBox"), C<Button>("DetectButton"), C<Button>("FindChipButton") }.Select(c => c.Bounds.Height));
    }

    public async Task FindAndBookmarkStepsNeedSomethingToGoTo()
    {
        await Until(() => Buf.Length > 0, "file");
        string[] find = ["Find next", "Find previous"], marks = ["Next bookmark", "Previous bookmark"];
        void Are(string[] names, bool on)
        {
            Dispatcher.UIThread.RunJobs();
            foreach (var n in names)
            {
                Assert.True(on == C<WrapPanel>("ToolBar").Children.OfType<Button>().Single(b => ((StackPanel)b.Content!).Children.OfType<TextBlock>().Single().Text == n).IsEnabled, "button " + n);
                Assert.True(on == C<Menu>("MainMenu").Items.OfType<MenuItem>().SelectMany(m => m.Items.OfType<MenuItem>()).Single(m => (string?)m.Header == n).IsEnabled, "menu " + n);
            }
            var at = Hex.TranslatePoint(new Point(120, 45), _w)!.Value;
            _w.MouseDown(at, MouseButton.Right); _w.MouseUp(at, MouseButton.Right); Dispatcher.UIThread.RunJobs();
            Assert.True(Hex.ContextMenu!.IsOpen);
            foreach (var m in Hex.ContextMenu.Items.OfType<MenuItem>()) if (names.Contains((string)m.Header!)) Assert.True(on == m.IsEnabled, "right click " + m.Header);
            Hex.ContextMenu.Close(); Dispatcher.UIThread.RunJobs();
        }
        Are(find, false); Are(marks, false);
        Hex.Focus();
        _w.KeyPressQwerty(PhysicalKey.F3, RawInputModifiers.None); _w.KeyPressQwerty(PhysicalKey.F2, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(_w.OwnedWindows);

        Menu("_Buffer", "Find...");
        await Answer("Find next", d => Type(d, Convert.ToHexString(_data.AsSpan(0x4321, 6))));
        Are(find, true); Are(marks, false);
        Hex.Select(0x100, 4);
        Menu("_Buffer", "Bookmark...");
        await Answer("OK", _ => { });
        Are(marks, true);
        Click(C<InfoPanel>("Info").GetVisualDescendants().OfType<Button>().Single(b => b.Tag is Bookmark && b.Content is "×"));
        Are(marks, false); Are(find, true);
    }

    public async Task ProgrammerMenu()
    {
        Board a = new(Board.Ch347, "ui-a", "9.4"), c = new(Board.Ch341, "ui-c", "9.3");
        IReadOnlyList<Board> there = [a, c];
        var (list, opener) = (DeviceFinder.List, DeviceFinder.Opener);
        var other = BoardLock.Take(c.Id);
        try
        {
            DeviceFinder.List = () => there;
            DeviceFinder.Opener = b => b == a ? new SimulatedDevice() : new SimulatedDevice { FixedMv = 3300 };
            Assert.Equal(["_File", "_Programmer"], C<Menu>("MainMenu").Items.OfType<MenuItem>().Take(2).Select(m => (string)m.Header!));
            (string, bool, bool)[] Items() { Call("ListBoards"); return [.. ((MenuItem)C<Menu>("MainMenu").Items[1]!).Items.OfType<MenuItem>().Select(m => ((string)m.Header!, m.IsEnabled, m.IsChecked))]; }
            string Chosen() => Settings.Load().Board;
            Assert.Equal([("CH347 (USB 9.4)", true, false), ("CH341A (USB 9.3) (locked)", false, false)], Items());      // still the demo

            Menu("_Programmer", "CH347 (USB 9.4)");
            await Until(() => Items()[0].Item3, "CH347 in use");
            Assert.False((bool)typeof(MainWindow).GetField("_demo", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(_w)!);
            Assert.True(BoardLock.IsTaken(a.Id));
            Assert.Equal(a.Id, Chosen());
            Assert.Equal(("CH341A (USB 9.3) (locked)", false, false), Items()[1]);

            other.Dispose();
            Assert.Equal(("CH341A (USB 9.3)", true, false), Items()[1]);
            Menu("_Programmer", "CH341A (USB 9.3)");
            await Until(() => Items() is [(_, true, false), (_, true, true)], "CH341A in use");
            Assert.False(BoardLock.IsTaken(a.Id));                              // let go
            Assert.True(BoardLock.IsTaken(c.Id));
            Assert.Equal(c.Id, Chosen());

            // Unplugged: the CH347 is not used instead. Back in another port it is found again.
            there = [a];
            Call("Disconnected");
            await LogHas("The chosen programmer (CH341A) is not connected.");
            Assert.Equal([("CH347 (USB 9.4)", true, false), ("CH341A (not connected)", false, false)], Items());
            var moved = c with { Path = "ui-d", Port = "2" };
            there = [a, moved];
            await Until(() => Items()[1] == ("CH341A (USB 2)", true, true), "CH341A in the other port");
            Assert.Equal(moved.Id, Chosen());
            BoardLock.Forget(c.Id);
            there = [];
            Call("Disconnected");
            Assert.Equal([("CH341A (not connected)", false, false)], Items());
            BoardLock.Forget(moved.Id);
        }
        finally { other.Dispose(); (DeviceFinder.List, DeviceFinder.Opener) = (list, opener); }
        BoardLock.Forget(a.Id);
    }

    public void ToolBarIsOneRow()
    {
        Resize(1000);
        foreach (var lang in L.Languages)
        {
            L.Set(lang.Code);
            Dispatcher.UIThread.RunJobs();
            Assert.True(C<WrapPanel>("ToolBar").Children.All(c => c.Bounds.Y < 20), lang.Code);
        }
    }

    public async Task BookmarkColorsAndButtons()
    {
        Buf.Load(new byte[0x20000], false);
        Dispatcher.UIThread.RunJobs();
        static List<RadioButton> Colors(Window w) => w.GetVisualDescendants().OfType<RadioButton>().ToList();
        async Task Mark(int start, int length, int? color, int proposed)
        {
            Hex.Select(start, length);
            Menu("_Buffer", "Bookmark...");
            await Answer("OK", w => { Assert.Equal(proposed, Colors(w).FindIndex(c => c.IsChecked == true)); if (color is { } i) Colors(w)[i].IsChecked = true; });
        }
        await Mark(0x40, 4, null, 0);                       // every new one gets another colour
        await Mark(0x10000, 0x20, 4, 1);
        await Mark(0x8000, 8, null, 1);
        Assert.Equal([(0x40, 0), (0x8000, 1), (0x10000, 4)], Hex.Marks.Select(m => (m.Start, m.Color)));

        Hex.Select(0, 1);
        Tool("Next bookmark"); Assert.Equal((0x40, 4), Hex.SelectedRange);
        Tool("Next bookmark"); Assert.Equal((0x8000, 8), Hex.SelectedRange);
        Hex.Select(0x9000, 1);
        Tool("Next bookmark"); Assert.Equal((0x10000, 0x20), Hex.SelectedRange);
        Tool("Next bookmark"); Assert.Equal(0x40, Hex.SelectedRange.Start);
        Tool("Previous bookmark"); Assert.Equal(0x10000, Hex.SelectedRange.Start);
        Tool("Previous bookmark"); Assert.Equal(0x8000, Hex.SelectedRange.Start);
        Menu("_Buffer", "Previous bookmark"); Assert.Equal(0x40, Hex.SelectedRange.Start);
        Menu("_Buffer", "Next bookmark"); Assert.Equal(0x8000, Hex.SelectedRange.Start);

        // The colour in the list opens the bookmark for changing.
        await Until(() => Panel.GetVisualDescendants().OfType<Button>().Count(b => b.Name == "MarkColor") == 3, "colours in the list");
        Click(Panel.GetVisualDescendants().OfType<Button>().Last(b => b.Name == "MarkColor"));
        await Answer("OK", w => { Assert.True(Colors(w)[4].IsChecked); Colors(w)[2].IsChecked = true; });
        Assert.Equal(new Bookmark("10000h", 0x10000, 0x20, 2), Hex.Marks[2]);

        // Kept in the file's list; old lists without colours and wrong ones are yellow.
        BookmarkStore.Save("x.bin", [new("a", 1, 2, 5), new("b", 4, 2, 99)]);
        Assert.Equal([5, 0], BookmarkStore.Load("x.bin", 100).Select(m => m.Color));
        File.WriteAllText(Path.Combine(Settings.Folder, "bookmarks.json"), "[{\"File\":\"x.bin\",\"Marks\":[{\"Name\":\"old\",\"Start\":1,\"Length\":2}]}]");
        Assert.Equal(new Bookmark("old", 1, 2, 0), BookmarkStore.Load("x.bin", 100).Single());
    }

    public async Task RightClickMenuAndSelections()
    {
        var d = new byte[0x3000];
        foreach (int a in new[] { 0x40, 0x900, 0x2000 }) new byte[] { 0xDE, 0xAD, 0xBE }.CopyTo(d, a);
        Buf.Load(d, false);
        Dispatcher.UIThread.RunJobs();
        var menu = Hex.ContextMenu!;
        Assert.Equal(["Bookmark...", "Find...", "Find next", "Find previous", "Go to...", "Fill..."], menu.Items.OfType<MenuItem>().Select(m => (string)m.Header!));
        void Pick(string item) => menu.Items.OfType<MenuItem>().Single(m => (string)m.Header! == item).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        // A right click inside the selection keeps it, outside it moves the cursor.
        var origin = Hex.TranslatePoint(new Point(0, 0), _w)!.Value;
        Hex.Select(0, Hex.Columns * 3);
        void Right(double x, double y) { _w.MouseDown(origin + new Point(x, y), MouseButton.Right); _w.MouseUp(origin + new Point(x, y), MouseButton.Right); Dispatcher.UIThread.RunJobs(); }
        Right(120, 45);
        Assert.Equal((0, Hex.Columns * 3), Hex.SelectedRange);
        Assert.True(menu.IsOpen);
        menu.Close();
        Right(120, 130);
        Assert.Equal(1, Hex.SelectedRange.Length);
        Assert.True(Hex.SelectedRange.Start >= Hex.Columns * 3);
        menu.Close();

        Hex.Select(0x40, 3);
        Pick("Find...");                                            // the selected bytes are already there, and it isn't its own result
        await Answer("Find next", w => Assert.Equal("DE AD BE", w.GetVisualDescendants().OfType<TextBox>().First().Text));
        Assert.Equal((0x900, 3), Hex.SelectedRange);
        Tool("Find next"); Assert.Equal(0x2000, Hex.SelectedRange.Start);
        Tool("Find previous"); Pick("Find previous"); Assert.Equal(0x40, Hex.SelectedRange.Start);
        Hex.Select(0x40, 1);
        Tool("Find");                                               // one byte: the last search stays
        await Answer("Cancel", w => Assert.Equal("DE AD BE", w.GetVisualDescendants().OfType<TextBox>().First().Text));

        Hex.Select(0x100, 0x20);
        Pick("Bookmark...");
        await Answer("OK", w => Assert.Equal(["100h", "100", "20"], w.GetVisualDescendants().OfType<TextBox>().Select(t => t.Text)));
        await Until(() => Panel.GetVisualDescendants().OfType<Button>().Any(b => b.Tag is Bookmark { Start: 0x100, Length: 0x20 }), "bookmark of a range");
        Pick("Fill...");
        await Answer("OK", w => { var t = w.GetVisualDescendants().OfType<TextBox>().ToList(); Assert.Equal(("100", "20"), (t[0].Text, t[1].Text)); t[2].Text = "5A"; });
        Assert.Equal(0x20, Buf.Data.Count(x => x == 0x5A));
        Assert.Equal((0, 0x5A, 0x5A, 0), (Buf.Data[0xFF], Buf.Data[0x100], Buf.Data[0x11F], Buf.Data[0x120]));
        Hex.Select(0x200, 1);
        Pick("Fill...");                                            // one byte: not the whole buffer
        await Answer("Cancel", w => Assert.Equal("200", w.GetVisualDescendants().OfType<TextBox>().First().Text));
        Buf.Load([], false);
        Right(120, 45);
        Assert.False(menu.IsOpen);
    }

    public async Task StatusWindow()
    {
        await PickChip("W25Q32");
        Click(C<RadioButton>("V33"));
        await LogHas("3.3 V.");
        Menu("_Operation", "Protection and status...");
        await Answer("Close", w => { var t = Texts(w); Assert.Contains("SR1 = 00h (00000000)", t); Assert.Contains("Nothing is write-protected.", t); });
    }

    public async Task ClosingAsksAboutUnsavedData()
    {
        Buf.Set(0, [1]);
        bool closed = false;
        _w.Closed += (_, _) => closed = true;
        _w.Close();
        await Answer("Cancel");
        Assert.False(closed);
        _w.Close();
        await Answer("Yes");
        await Until(() => closed, "closed");
        Assert.True(File.Exists(Path.Combine(Settings.Folder, "settings.json")));
    }
}
