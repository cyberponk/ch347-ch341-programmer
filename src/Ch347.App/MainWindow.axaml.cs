using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Ch347.Core;
using Ch347.Core.Usb;
using IOPath = System.IO.Path;

namespace Ch347.App;

public partial class MainWindow : Window, IOpHost
{
    private readonly Settings _set = Settings.Load();
    private readonly ChipDatabase _db;
    private readonly ByteBuffer _buffer = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly HashSet<string> _keepVoltage = [];
    private readonly List<Action> _texts = [];
    private readonly List<Control> _needIdle = [];
    /// <summary>Menu items and buttons that need more than an idle program, by text key.</summary>
    private readonly List<(string Key, Control Control)> _needMore = [];
    private ICh347Device? _dev;
    private ChipDef? _chip;
    private CancellationTokenSource _cts = new();
    private bool _busy, _connecting, _demo, _filling, _closing;
    private string _connectError = "";
    private int _good, _bad, _tick;
    private long _done, _total;
    private string? _file;
    private (string Text, TextKind Kind, bool IgnoreCase) _find = ("", TextKind.Hex, false);
    private ByteSearch? _lastFind;
    private Window? _results;
    private List<Bookmark> _marks = [];
    /// <summary>When the board last did something for the user.</summary>
    private long _lastUse = Environment.TickCount64;
    private int? _voltage;

    public MainWindow() : this([]) { }

    public MainWindow(string[] args)
    {
        InitializeComponent();
        L.Set(_set.Language);
        if (_set.DebugLog) DebugLog.ToFile(Settings.DebugLogFile);
        PlaceWindow();
        _set.SpiClock = Math.Clamp(_set.SpiClock, 0, Speeds.Length - 1);
        string? listError = null;
        try { _db = ChipDatabase.Load(Settings.UserChips); }
        catch (Exception e) when (e is ProgrammerException or IOException) { listError = $"{Settings.UserChips}: {Message(e)}"; _db = ChipDatabase.Load(); }

        Hex.Attach(_buffer, HexBar);
        Map.Attach(Hex);
        Hex.CursorMoved += UpdateStatus;
        Hex.Notice += key => Log(LogLevel.Warning, key);
        Info.Source = () => _file != null ? IOPath.GetFileName(_file) : _readFrom != null ? L.T("InfoChip", _readFrom) : "";
        Info.Chip = () => _chip;
        Info.Attach(_buffer);
        Info.Write += async p => await WritePart(p);
        Info.ShowPart += p => { Hex.Select(p.Start, p.Length, true); Hex.Focus(); };
        Info.SavePart += async p => await SavePart(p);
        Info.LoadPart += async p => await LoadPart(p);
        Info.EditEnv += async () => await EditEnv();
        Info.ApplyEnv += async (e, v) => await ApplyEnv(e, v);
        Info.ApplyEsp += ApplyEsp;
        Info.ShowPlace += (a, n) => { Hex.Select(a, n, true); Hex.Focus(); };
        Info.Marks = () => _marks;
        Info.ShowMark += m => { Hex.Select(m.Start, m.Length, true); Hex.Focus(); };
        Info.EditMark += async m => { if (_busy) return; Hex.Select(m.Start, m.Length, true); await AddBookmark(); };
        Info.RemoveMark += m => SetMarks([.. _marks.Where(x => x != m)], true);
        _buffer.Changed += OnBufferChanged;
        BuildMenu();
        BuildToolBar();
        BuildHexMenu();
        Text(LChip, "Chip"); Text(LType, "Type"); Text(LManuf, "Manufacturer"); Text(LName, "Name"); Text(LSocket, "Socket"); Text(LInfo, "ChipInfo");
        Text(LSize, "Size"); Text(LPage, "PageSize"); Text(LVolt, "Voltage"); Text(LId, "ChipId"); Text(LTested, "Tested"); Text(LVoltSwitch, "VoltageSwitch"); Text(LSpeed, "SpiSpeed");
        _texts.Add(() =>
        {
            DetectButton.Content = L.T("Detect"); FindChipButton.Content = L.T("Find"); ClearCounts.Content = L.T("Clear");
            TypeBox.PlaceholderText = L.T("SelectType"); ManufBox.PlaceholderText = L.T("SelectManufacturer"); NameBox.PlaceholderText = L.T("SelectChip");
            foreach (var (box, key) in new (Control, string)[] { (TypeBox, "Type"), (ManufBox, "Manufacturer"), (NameBox, "Name") })
            {
                ToolTip.SetTip(box, L.T(key).TrimEnd(':', '：'));
                Avalonia.Automation.AutomationProperties.SetName(box, L.T(key).TrimEnd(':', '：'));
            }
            UpdateCards();
            ShowTested(_chip);
            Info.Draw();
            ToolTip.SetTip(Map, L.T("MapHint"));
        });
        L.Changed += ApplyTexts;
        ApplyTexts();

        TypeBox.ItemsSource = ChipDatabase.Types;
        TypeBox.SelectionChanged += (_, _) => { if (!_filling) { FillManufacturers(); SelectedChipChanged(null); } };
        ManufBox.SelectionChanged += () => { if (!_filling) { FillNames(); SelectedChipChanged(null); } };
        NameBox.SelectionChanged += () => { if (!_filling && NameBox.SelectedItem is ChipName n) SelectedChipChanged(n.Chip); };
        DetectButton.Click += async (_, _) => await Detect();
        FindChipButton.Click += async (_, _) => { if (await Dialogs.PickChip(this, L.T("FindChip"), _db.Search, true) is { } c) SelectChip(c); };
        ClearCounts.Click += (_, _) => { _good = _bad = 0; UpdateStatus(); };
        V18.Click += async (_, _) => await SwitchVoltage(1800, false);
        V33.Click += async (_, _) => await SwitchVoltage(3300, false);
        SpeedBox.ItemsSource = Speeds;
        SpeedBox.SelectedIndex = _set.SpiClock;
        SpeedBox.SelectionChanged += (_, _) => SetSpeed(SpeedBox.SelectedIndex);
        foreach (var c in new Control[] { SpeedBox, TypeBox, ManufBox, NameBox, DetectButton, FindChipButton, V18, V33 }) _needIdle.Add(c);

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, (_, e) => e.DragEffects = _busy ? DragDropEffects.None : DragDropEffects.Copy);
        AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            var f = e.DataTransfer.TryGetFiles()?.OfType<IStorageFile>().FirstOrDefault()?.TryGetLocalPath();
            if (f != null && !_busy && await MayDiscard()) await OpenFile(f);
        });
        KeyDown += (_, e) => { if (e.Key == Key.Escape && _busy) { _cts.Cancel(); e.Handled = true; } };

        if (_db.Chips.FirstOrDefault(c => c.KindName == _set.ChipType && c.Manufacturer == _set.Manufacturer && c.Name == _set.ChipName) is { } last) SelectChip(last);
        if (listError != null) AddLog(LogLevel.Error, listError);
        if (args.Contains("--demo")) _ = SetDemo(true);
        _timer.Tick += (_, _) => OnTimer();
        _timer.Start();
        if (args.FirstOrDefault(a => !a.StartsWith("--")) is { } file) Opened += async (_, _) => await OpenFile(file);
        Closing += OnClosing;
        UpdateStatus();
        UpdateEnabled();
    }

    // ---------- window and splitters ----------

    private void PlaceWindow()
    {
        Width = Math.Clamp(_set.Width, MinWidth, 10_000); Height = Math.Clamp(_set.Height, MinHeight, 10_000);
        // Only where a part of the title bar can be grabbed: the screen it was on may be gone.
        if (_set is { X: { } x, Y: { } y } && Screens.All.Any(s => s.WorkingArea.Intersects(new PixelRect(x + 20, y + 5, 200, 20))))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint(x, y);
        }
        if (_set.Maximized) WindowState = WindowState.Maximized;
        static GridLength Star(double share) => new(Math.Clamp(double.IsFinite(share) ? share : 0.5, 0.05, 0.95) * 100, GridUnitType.Star);
        Rows.RowDefinitions[0].Height = Star(1 - _set.LowerShare); Rows.RowDefinitions[2].Height = Star(_set.LowerShare);
        Lower.ColumnDefinitions[0].Width = Star(_set.LogShare); Lower.ColumnDefinitions[2].Width = Star(1 - _set.LogShare);
    }

    /// <summary>Also called now and then: when the window closes maximized, its normal size and place are no longer known.</summary>
    private void RememberWindow()
    {
        if (!IsVisible || WindowState is not (WindowState.Normal or WindowState.Maximized)) return;
        _set.Maximized = WindowState == WindowState.Maximized;
        if (!_set.Maximized) (_set.Width, _set.Height, _set.X, _set.Y) = (Width, Height, Position.X, Position.Y);
        double upper = Rows.RowDefinitions[0].ActualHeight, lower = Rows.RowDefinitions[2].ActualHeight, log = Lower.ColumnDefinitions[0].ActualWidth, info = Lower.ColumnDefinitions[2].ActualWidth;
        if (upper + lower > 0) _set.LowerShare = lower / (upper + lower);
        if (log + info > 0) _set.LogShare = log / (log + info);
    }

    private sealed record ChipName(ChipDef Chip, string Text) { public override string ToString() => Text; }

    // ---------- menu, tool bar, texts ----------

    private void Text(TextBlock t, string key) => _texts.Add(() => t.Text = L.T(key));

    private void ApplyTexts()
    {
        foreach (var a in _texts) a();
        UpdateTitle();
        UpdateStatus();
        Hex.InvalidateVisual();
    }

    private MenuItem Item(string key, Func<Task>? run = null, KeyGesture? gesture = null, bool idle = true, params object[] children)
    {
        var m = new MenuItem();
        _texts.Add(() => m.Header = L.T(key));
        if (run != null) m.Click += async (_, _) => await run();
        if (gesture != null)
        {
            m.InputGesture = gesture;
            KeyDown += async (_, e) => { if (!e.Handled && gesture.Matches(e) && m.IsEffectivelyEnabled) { e.Handled = true; await run!(); } };
        }
        if (idle && children.Length == 0) { _needIdle.Add(m); _needMore.Add((key, m)); }
        foreach (var c in children) m.Items.Add(c);
        return m;
    }

    private MenuItem Toggle(string key, Func<bool> get, Action<bool> set)
    {
        var m = new MenuItem { ToggleType = MenuItemToggleType.CheckBox, StaysOpenOnClick = true, IsChecked = get() };
        _texts.Add(() => m.Header = L.T(key));
        m.Click += (_, _) => { set(m.IsChecked); _set.Save(); UpdateEnabled(); };
        _needIdle.Add(m);
        _needMore.Add(("Step" + key, m));
        return m;
    }

    private MenuItem _demoItem = null!, _undo = null!, _redo = null!, _stopItem = null!, _speedMenu = null!;
    private static readonly string[] Speeds = ["60 MHz", "30 MHz", "15 MHz", "7.5 MHz", "3.75 MHz", "1.875 MHz"];
    private readonly List<MenuItem> _speedItems = [];

    /// <summary>The menu and the card show the same setting.</summary>
    private void SetSpeed(int i)
    {
        if (i < 0) return;
        _set.SpiClock = i;
        _set.Save();
        SpeedBox.SelectedIndex = i;
        for (int k = 0; k < _speedItems.Count; k++) _speedItems[k].IsChecked = k == i;
    }

    /// <summary>The Auto steps in the order in which they run.</summary>
    private (string Key, Func<bool> Get, Action<bool> Set)[] AutoSteps =>
    [
        ("IdCheck", () => _set.AutoId, v => _set.AutoId = v), ("BackupFirst", () => _set.AutoBackup, v => _set.AutoBackup = v),
        ("Erase", () => _set.AutoErase, v => _set.AutoErase = v), ("Blank", () => _set.AutoBlank, v => _set.AutoBlank = v),
        ("Write", () => _set.AutoWrite, v => _set.AutoWrite = v), ("Verify", () => _set.AutoVerify, v => _set.AutoVerify = v),
    ];
    private readonly List<MenuItem> _autoItems = [];

    private void BuildMenu()
    {
        static Func<Task> A(Action a) => () => { a(); return Task.CompletedTask; };
        static KeyGesture K(Key k, KeyModifiers m = KeyModifiers.Control) => new(k, m);
        var speed = _speedMenu = Item("SpiSpeed", children: [.. Speeds.Select((s, i) =>
        {
            var m = new MenuItem { Header = s, ToggleType = MenuItemToggleType.Radio, GroupName = "spi", IsChecked = _set.SpiClock == i };
            m.Click += (_, _) => SetSpeed(i);
            _speedItems.Add(m);
            _needIdle.Add(m);
            return (object)m;
        })]);
        var langs = new MenuItem();
        _texts.Add(() => langs.Header = L.T("MenuLanguage"));
        foreach (var (code, name) in L.Languages)
        {
            var m = new MenuItem { Header = name, ToggleType = MenuItemToggleType.Radio, GroupName = "lang", IsChecked = L.Current == code };
            m.Click += (_, _) => { L.Set(code); _set.Language = code; _set.Save(); };
            langs.Items.Add(m);
        }
        _demoItem = new MenuItem { ToggleType = MenuItemToggleType.CheckBox };
        _texts.Add(() => _demoItem.Header = L.T("Demo"));
        _demoItem.Click += async (_, _) => await SetDemo(_demoItem.IsChecked);
        _needIdle.Add(_demoItem);
        _undo = Item("Undo", A(() => { if (_buffer.Undo() is { } a) Hex.Select(a, 1); }), K(Key.Z));
        _redo = Item("Redo", A(() => { if (_buffer.Redo() is { } a) Hex.Select(a, 1); }), K(Key.Y));
        var stop = _stopItem = Item("Stop", A(() => _cts.Cancel()), idle: false);

        foreach (var m in new[]
        {
            Item("MenuFile", children: [Item("OpenDots", OpenDialog, K(Key.O)), Item("Save", Save, K(Key.S)), Item("SaveAs", SaveAs, K(Key.S, KeyModifiers.Control | KeyModifiers.Shift)),
                new Separator(), Item("Insert", InsertFile), Item("Merge", MergeFiles), new Separator(), Item("Exit", A(Close), idle: false)]),
            _boardMenu = Item("MenuProgrammer", idle: false),
            Item("MenuBuffer", children: [_undo, _redo, new Separator(), Item("FillDots", Fill), new Separator(),
                Item("FindDots", FindBytes, K(Key.F)), Item("FindNext", () => FindAgain(false), K(Key.F3, KeyModifiers.None)), Item("FindPrevious", () => FindAgain(true), K(Key.F3, KeyModifiers.Shift)),
                Item("Goto", GoTo, K(Key.G)), new Separator(), Item("BookmarkDots", AddBookmark, K(Key.B)),
                Item("NextBookmark", () => GoToMark(false), K(Key.F2, KeyModifiers.None)), Item("PrevBookmark", () => GoToMark(true), K(Key.F2, KeyModifiers.Shift))]),
            Item("MenuOperation", children: [Item("Auto", Auto, K(Key.F5, KeyModifiers.None)), new Separator(), Item("Blank", BlankCheck), Item("Erase", Erase), Item("Write", Write),
                Item("Read", Read), Item("Read3", Read3), Item("Verify", Verify), stop, new Separator(), Item("SmartWrite", SmartWrite), Item("ReadRange", ReadRange), Item("EraseRange", EraseRange), Item("Series", Series),
                new Separator(), Item("Detect", Detect, K(Key.D)), Item("StatusDots", ShowStatus), speed]),
            Item("MenuAutoOptions", children: [.. AutoSteps.Select(s =>
            {
                var m = Toggle(s.Key, s.Get, v => { s.Set(v); _set.AutoConfigured = true; });
                _autoItems.Add(m);
                return (object)m;
            })]),
            Item("MenuTools", children: [Item("Compare", Compare), Item("Checksums", ShowChecksums), Item("EnvDots", EditEnv), Item("SpdDots", EditSpd), Item("SecDots", EditSecurity), new Separator(), Item("DeviceInfo", ShowDeviceInfo), Item("BoardDots", AskBoardAgain), Item("UserChips", ShowUserChips), _demoItem,
                new Separator(), Item("ReportDots", ReportChip), _askItem = Toggle("AskReports", () => _set.AskReports, v => _set.AskReports = v),
                new Separator(), Toggle("IdleVoltage", () => _set.IdleVoltage, v => _set.IdleVoltage = v), Toggle("DebugLog", () => _set.DebugLog, SetDebugLog), Item("OpenDebugLog", OpenDebugLog, idle: false)]),
            langs,
            Item("MenuHelp", children: [Item("Manual", () => Dialogs.Show(this, L.T("Manual"), L.T("ManualText"), 620), K(Key.F1, KeyModifiers.None), false),
                Item("About", () => Dialogs.About(this, typeof(MainWindow).Assembly.GetName().Version!.ToString(3)), idle: false)]),
        }) MainMenu.Items.Add(m);
        _boardMenu.SubmenuOpened += (_, e) => { if (e.Source == _boardMenu) ListBoards(); };
        _texts.Add(ListBoards);
    }

    private Button _stopButton = null!;
    private MenuItem _askItem = null!;

    private void BuildToolBar()
    {
        const string dark = "#2F3B47", chipShape = "M5,8 h22 v16 h-22 z M8,3 h2 v5 h-2 z M15,3 h2 v5 h-2 z M22,3 h2 v5 h-2 z M8,24 h2 v5 h-2 z M15,24 h2 v5 h-2 z M22,24 h2 v5 h-2 z";
        Button Add(string key, Func<Task> run, bool idle, params (string Data, string Color)[] shapes)
        {
            var c = new Canvas { Width = 32, Height = 32 };
            foreach (var (d, col) in shapes) c.Children.Add(new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse(d), Fill = Brush.Parse(col) });
            var t = new TextBlock { FontSize = 12, LineHeight = 15, MaxWidth = 64, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            var b = new Button { Content = new StackPanel { Spacing = 2, Children = { c, t } } };
            b.Classes.Add("tool");
            _texts.Add(() => { t.Text = L.T(key); ToolTip.SetTip(b, L.T("Hint" + key) + (key == "Open" ? " (Ctrl+O)" : key == "Save" ? " (Ctrl+S)" : key == "Auto" ? " (F5)" : key == "Stop" ? " (Esc)" : key == "Find" ? " (Ctrl+F)" : key == "FindNext" ? " (F3)" : key == "FindPrevious" ? " (Shift+F3)" : key == "NextBookmark" ? " (F2)" : key == "PrevBookmark" ? " (Shift+F2)" : "")); });
            ToolTip.SetShowOnDisabled(b, true);
            b.Click += async (_, _) => await run();
            if (idle) { _needIdle.Add(b); _needMore.Add((key is "Fill" or "Find" ? key + "Dots" : key, b)); }
            ToolBar.Children.Add(b);
            return b;
        }
        void Sep() => ToolBar.Children.Add(new Border { Width = 1, Background = Brush.Parse("#D4D7DC"), Margin = new Thickness(4, 6) });
        Add("Open", OpenDialog, true, ("M3,6 h10 l3,3 h13 v17 h-26 z", "#D9A441"), ("M3,26 l4,-13 h24 l-3,13 z", "#F3C669"));
        Add("Save", Save, true, ("M4,4 h20 l4,4 v20 h-24 z", "#5B6FB5"), ("M9,4 h12 v8 h-12 z M8,17 h16 v11 h-16 z", "#FFFFFF"), ("M17,5 h3 v6 h-3 z", "#5B6FB5"));
        Add("Fill", Fill, true, ("M13,4 l11,11 l-10,10 l-11,-11 z", dark), ("M27,17 q5,7 0,9 q-5,-2 0,-9 z", "#3498DB"), ("M12,1 h3 v9 h-3 z", dark));
        Sep();
        Add("Auto", Auto, true, ("M8,4 l19,12 l-19,12 z", "#27AE60"));
        Add("Blank", BlankCheck, true, ("M20,4 a9,9 0 1 0 0.1,0 z M20,7 a6,6 0 1 1 -0.1,0 z", dark), ("M25,19 l6,7 l-3,2 l-6,-7 z", dark), ("M2,6 h7 v3 h-7 z M2,13 h6 v3 h-6 z M2,20 h9 v3 h-9 z", dark));
        Add("Erase", Erase, true, ("M18,5 l10,8 l-11,13 h-8 l-5,-4 z", "#E07A5F"), ("M11,14 l10,8 l-4,4 h-8 l-5,-4 z", "#F4D6CC"), ("M4,28 h24 v2 h-24 z", dark));
        Add("Write", Write, true, (chipShape, dark), ("M14,11 h4 v5 h4 l-6,6 l-6,-6 h4 z", "#F5B041"));
        Add("Read", Read, true, (chipShape, dark), ("M14,21 h4 v-5 h4 l-6,-6 l-6,6 h4 z", "#5DADE2"));
        Add("Read3", Read3, true, (chipShape, dark), ("M14,21 h4 v-5 h4 l-6,-6 l-6,6 h4 z", "#5DADE2"));
        Add("Verify", Verify, true, (chipShape, dark), ("M10,16 l2,-2 l3,3 l6,-7 l2,2 l-8,9 z", "#58D68D"));
        Sep();
        _stopButton = Add("Stop", () => { _cts.Cancel(); return Task.CompletedTask; }, false, ("M16,3 a13,13 0 1 0 0.1,0 z", "#D63031"), ("M11,11 h10 v10 h-10 z", "#FFFFFF"));
        Sep();
        const string lens = "M12,3 a10,10 0 1 0 0.1,0 z M12,6 a7,7 0 1 1 -0.1,0 z", handle = "M18,20 l3,-3 l8,9 l-3,3 z";
        Add("Find", FindBytes, true, (lens, dark), (handle, dark));
        Add("FindPrevious", () => FindAgain(true), true, (lens, dark), (handle, dark), ("M7,13 l6,-5 v10 z", "#3498DB"));
        Add("FindNext", () => FindAgain(false), true, (lens, dark), (handle, dark), ("M17,13 l-6,-5 v10 z", "#3498DB"));
        const string ribbon = "M7,3 h18 v26 l-9,-7 l-9,7 z";
        Add("PrevBookmark", () => GoToMark(true), true, (ribbon, "#F2B632"), ("M11,12 l8,-6 v12 z", dark));
        Add("NextBookmark", () => GoToMark(false), true, (ribbon, "#F2B632"), ("M21,12 l-8,-6 v12 z", dark));
    }

    /// <summary>The menu on the right mouse button. The shortcuts are only shown here; the main menu handles them.</summary>
    private void BuildHexMenu()
    {
        var menu = new ContextMenu();
        void Add(string key, KeyGesture? shortcut, Func<Task> run)
        {
            var m = new MenuItem { InputGesture = shortcut, Tag = key };
            _texts.Add(() => m.Header = L.T(key));
            m.Click += async (_, _) => await run();
            menu.Items.Add(m);
        }
        Add("BookmarkDots", new(Key.B, KeyModifiers.Control), AddBookmark);
        menu.Items.Add(new Separator());
        Add("FindDots", new(Key.F, KeyModifiers.Control), FindBytes);
        Add("FindNext", new(Key.F3), () => FindAgain(false));
        Add("FindPrevious", new(Key.F3, KeyModifiers.Shift), () => FindAgain(true));
        Add("Goto", new(Key.G, KeyModifiers.Control), GoTo);
        menu.Items.Add(new Separator());
        Add("FillDots", null, () => Fill(true));
        menu.Opening += (_, e) =>
        {
            e.Cancel = _busy || _buffer.Length == 0;
            foreach (var m in menu.Items.OfType<MenuItem>()) m.IsEnabled = Possible((string)m.Tag!);
        };
        Hex.ContextMenu = menu;
    }

    // ---------- status ----------

    private void UpdateTitle()
    {
        var name = _file == null ? "" : IOPath.GetFileName(_file) + (_buffer.Modified ? " *" : "") + " - ";
        Title = name + L.T("AppTitle") + (_demo ? " [DEMO]" : "");
    }

    private uint _sum;
    private bool _sumDirty;

    private void OnBufferChanged()
    {
        _sumDirty = true;
        UpdateTitle();
        UpdateEnabled();
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        if (_sumDirty && !_busy) { _sum = Checksums.Sum(_buffer.Data); _sumDirty = false; }
        OnlineText.Text = _dev is { } dev ? L.T("OnlineTo", dev.Info.Name, dev.Info.Firmware) : L.T(_connectError == "ErrUsbBusy" ? "OnlineBusy" : "Offline");
        OnlineDot.Fill = Brush.Parse(_dev != null ? "#27AE60" : "#C0392B");
        CursorText.Text = L.T("Cursor", Hex.Cursor.ToString("X8"));
        SizeText.Text = L.T("BufferSize", ChipDef.FormatSize(_buffer.Length));
        ChecksumText.Text = L.T("Checksum", _sum.ToString("X8"));
        CountText.Text = L.T("Counts", _good, _bad);
        V18.IsChecked = _voltage == 1800;
        V33.IsChecked = _voltage == 3300;
    }

    /// <summary>24xx chips aren't on the SPI bus; 25/95 EEPROMs and the CH341A have a fixed speed.</summary>
    private bool SpeedMatters => TypeBox.SelectedItem as string is not (ChipDatabase.Type24 or ChipDatabase.Type95) && _dev is not { SpeedFixed: true };

    /// <summary>Whether a command makes sense with this buffer, board and chip type.</summary>
    private bool Possible(string key)
    {
        bool data = _buffer.Length > 0, board = _dev != null;
        return key switch
        {
            "Save" or "SaveAs" or "FillDots" or "FindDots" or "Goto" or "BookmarkDots"
                or "Compare" or "Checksums" or "EnvDots" or "SpdDots" => data,
            "FindNext" or "FindPrevious" => data && _lastFind != null,
            "NextBookmark" or "PrevBookmark" => data && _marks.Count > 0,
            "Write" or "Verify" or "SmartWrite" => data && board,
            "Auto" or "Series" => board && (data || !(_set.AutoWrite || _set.AutoVerify)),
            "Blank" or "Erase" or "Read" or "Read3" or "ReadRange" or "EraseRange" or "Detect" or "DeviceInfo" => board,
            "SecDots" => board && (_chip == null || SecurityRegisters.Possible(_chip)),
            "StatusDots" => board && TypeBox.SelectedItem as string != ChipDatabase.Type24,
            "StepIdCheck" => TypeBox.SelectedItem as string is not (ChipDatabase.Type24 or ChipDatabase.Type95),
            "StepIdleVoltage" => _dev is not { FixedMv: not null },
            _ => true,
        };
    }

    private void UpdateEnabled()
    {
        foreach (var c in _needIdle) c.IsEnabled = !_busy;
        V18.IsEnabled = V33.IsEnabled = !_busy && _dev is { FixedMv: null };
        if (_dev is { SpeedFixed: true }) SpeedBox.IsEnabled = false;
        _undo.IsEnabled = !_busy && _buffer.CanUndo;
        _redo.IsEnabled = !_busy && _buffer.CanRedo;
        _stopButton.IsEnabled = _busy;
        _stopItem.IsEnabled = _busy;
        if (!_busy) foreach (var (key, c) in _needMore) c.IsEnabled = Possible(key);
        DetectButton.IsEnabled = !_busy && _dev != null;
        _speedMenu.IsEnabled = !_busy && SpeedMatters;
        Hex.ReadOnly = _busy;
        Info.SetBusy(_busy);
    }

    private void AddLog(LogLevel level, string text)
    {
        DebugLog.Write($"[{level}] {text}");
        var inl = LogBox.Inlines ??= [];
        while (inl.Count > 1500) inl.RemoveAt(0);
        inl.Add(new Run($"{DateTime.Now:HH:mm:ss}  ") { Foreground = Brush.Parse("#8A9099") });
        inl.Add(new Run(text) { Foreground = Brush.Parse(level switch { LogLevel.Error => "#C0392B", LogLevel.Warning => "#B9770E", LogLevel.Success => "#1E8449", _ => "#22303C" }) });
        inl.Add(new LineBreak());
        Dispatcher.UIThread.Post(LogScroll.ScrollToEnd, DispatcherPriority.Background);
    }

    private static string Message(Exception e) => e is ProgrammerException p ? p.Localized : e.Message;

    // IOpHost, called from the worker thread
    void IOpHost.Log(LogLevel level, string key, params object[] args) => Dispatcher.UIThread.Post(() => AddLog(level, L.T(key, args)));
    void IOpHost.Progress(long done, long total) { Interlocked.Exchange(ref _total, total); Interlocked.Exchange(ref _done, done); }
    CancellationToken IOpHost.Token => _cts.Token;
    bool IOpHost.StrictId => _strictId;
    private volatile bool _strictId = true;

    void IOpHost.Rescue(int address, byte[] oldData)
    {
        IOpHost h = this;
        try
        {
            // The only copy of what the chip held: when the backup folder is gone, any other place will do.
            var f = ImageFile.SaveSomewhere($"rescue_{address:X}h_{SafeChipName}_{DateTime.Now:yyyyMMdd_HHmmss}.bin", oldData,
                Settings.BackupFolder, Settings.Folder, Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), IOPath.GetTempPath());
            h.Log(LogLevel.Warning, "LogRescue", $"{address:X}", f);
        }
        catch (Exception e) { h.Log(LogLevel.Error, "LogFail", e.Message); }
    }

    private string SafeChipName => string.Concat((_chip?.Name ?? "chip").Select(ch => IOPath.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));

    /// <summary>A new name in the backup folder.</summary>
    private string BackupFile(string prefix)
    {
        Directory.CreateDirectory(Settings.BackupFolder);
        var name = IOPath.Combine(Settings.BackupFolder, $"{prefix}{SafeChipName}_{DateTime.Now:yyyyMMdd_HHmmss}");
        var f = name + ".bin";
        for (int i = 2; File.Exists(f); i++) f = $"{name}_{i}.bin";
        return f;
    }

    private void Log(LogLevel level, string key, params object[] args) => AddLog(level, L.T(key, args));

    private void OnTimer()
    {
        long t = Interlocked.Read(ref _total), d = Interlocked.Read(ref _done);
        double v = t > 0 ? Math.Min(1000, 1000.0 * d / t) : 0;
        Bar.Value = v;
        BarText.Text = t > 0 ? $"{(int)(v / 10)} %" : "";
        // Someone reading a question is about to use the board: the voltage must not change right after the answer.
        if (Asking) _lastUse = Environment.TickCount64;
        if (++_tick % 10 == 0) RememberWindow();
        if (_tick % 10 == 0 && _boardMenu.IsSubMenuOpen) ListBoards();
        if (_tick % 10 != 0 || _busy || _connecting) return;
        if (IdleTooLong) LowerWhenIdle(); else CheckConnection();
    }

    // ---------- the board ----------

    /// <summary>How long the board may stay at 3.3 V without being used.</summary>
    public static TimeSpan IdleLimit = TimeSpan.FromMinutes(2);

    private bool Asking => _picking || OwnedWindows.Any(w => w != _results);
    private bool IdleTooLong => _set.IdleVoltage && _voltage == 3300 && _dev is { FixedMv: null } && !Asking
        && Environment.TickCount64 - _lastUse > IdleLimit.TotalMilliseconds;

    /// <summary>The next chip put in may be a 1.8 V one, so 3.3 V isn't left on for no reason.</summary>
    private async void LowerWhenIdle()
    {
        _connecting = true;
        try
        {
            var d = _dev!;
            bool done = await Task.Run(() =>
            {
                // After Stop a chip goes on erasing by itself. It needs its voltage until that is finished.
                d.SpiConfigure(3);
                if (SpiNorEngine.IsBusy(d)) return false;
                d.SetVoltage(1800);
                return true;
            });
            _lastUse = Environment.TickCount64;
            if (!done || _dev != d) return;
            _voltage = 1800;
            Log(LogLevel.Info, "LogIdleVoltage");
        }
        catch (ProgrammerException e)
        {
            DebugLog.Write("Idle: " + e);
            _voltage = _dev?.VoltageSet;
            _lastUse = Environment.TickCount64;
        }
        finally { _connecting = false; }
        UpdateStatus();
    }

    // ---------- the choice of the board ----------

    private MenuItem _boardMenu = null!;
    private Board? _board;
    private string _boardsShown = "-";
    /// <summary>The boards that were there together with the one in use: none of them is that one in another USB port.</summary>
    private IReadOnlyCollection<string> _seenTogether = [];

    /// <summary>Fills the Programmer menu. Done when it opens, and while it is open.</summary>
    private void ListBoards()
    {
        IReadOnlyList<Board> boards;
        try { boards = DeviceFinder.List(); }
        catch (ProgrammerException e) { DebugLog.Write("Listing the boards: " + e.Message); boards = []; }
        var l = boards.Select(b => (Board: (Board?)b, Text: b.Name, Used: _board?.Id == b.Id, Locked: _board?.Id != b.Id && BoardLock.IsTaken(b.Id))).ToList();
        for (int i = 0; i < l.Count; i++) if (l[i].Locked) l[i] = l[i] with { Text = l[i].Text + " " + L.T("BoardLocked") };
        if (_board == null && _set.Board.Length > 0 && DeviceFinder.Candidates(boards, _set.Board, _seenTogether).Count == 0)
            l.Add((null, Board.KindOf(_set.Board) + " " + L.T("BoardAway"), false, true));
        if (l.Count == 0) l.Add((null, L.T("BoardNone"), false, true));

        var now = string.Join('\n', l.Select(x => $"{x.Board?.Id}|{x.Text}|{x.Used}|{_busy}"));
        if (now == _boardsShown) return;                // don't take an item away from under the mouse
        _boardsShown = now;
        _boardMenu.Items.Clear();
        foreach (var (board, text, used, locked) in l)
        {
            var m = new MenuItem { Header = text, ToggleType = MenuItemToggleType.Radio, GroupName = "board", IsChecked = used, IsEnabled = board != null && !locked && !_busy };
            if (board != null) m.Click += async (_, _) => await UseBoard(board);
            _boardMenu.Items.Add(m);
        }
    }

    private async Task UseBoard(Board b)
    {
        while (_connecting) await Task.Delay(20);       // another thread is talking to the board
        if (_busy || _closing) { _boardsShown = "-"; return; }
        _set.Board = b.Id;
        _set.Save();
        if (_board?.Id != b.Id)
        {
            _demo = false;
            _demoItem.IsChecked = false;
            LeaveBoard();
            _seenTogether = []; _connectError = "";
            UpdateTitle(); UpdateStatus(); UpdateEnabled(); UpdateCards();
            CheckConnection();
        }
        _boardsShown = "-";                             // a click has moved the mark; what is really used decides
        ListBoards();
    }

    private async void CheckConnection()
    {
        _connecting = true;
        try
        {
            if (_dev != null)
            {
                var d = _dev;
                var (alive, all) = await Task.Run(() => (d.IsAlive(), _board == null ? null : DeviceFinder.List()));
                if (!alive && !_busy && _dev == d) Disconnected();
                else if (alive && all != null && _dev == d) _seenTogether = [.. all.Select(b => b.Id)];
                return;
            }
            var (chosen, seen) = (_set.Board, _seenTogether);
            var (dev, volt, board) = await Task.Run(() =>
            {
                if (DeviceFinder.Open(chosen, seen) is not var (n, b)) return ((ICh347Device?)null, (int?)null, (Board?)null);
                // Always start at the voltage that can't hurt any chip, like the original.
                try { if (BoardModel.Answer == BoardModel.Other && n is LoggingDevice l) l.LeavePinsAlone(); if (n.FixedMv == null) n.SetVoltage(1800); n.SetLed(false); return ((ICh347Device?)n, n.GetVoltage(), (Board?)b); }
                catch { n.Dispose(); throw; }
            });
            if (dev == null) { _connectError = ""; UpdateStatus(); return; }
            if (_dev != null || _closing) { dev.Dispose(); return; }
            _board = board;
            if (_set.Board.Length > 0 && board != null && _set.Board != board.Id) { _set.Board = board.Id; _set.Save(); }      // now in another USB port
            Connected(dev, volt);
        }
        catch (ProgrammerException e)
        {
            if (_connectError != e.Key) Log(LogLevel.Error, e.Key, e.Args);
            _connectError = e.Key;
            UpdateStatus();
        }
        finally { _connecting = false; }
    }

    private void Connected(ICh347Device dev, int? volt)
    {
        _dev = dev; _voltage = volt; _connectError = "";
        Log(LogLevel.Success, "LogConnected", dev.Info.Name, dev.Info.Serial);
        Log(LogLevel.Info, "LogVoltage", VoltText(volt));
        if (dev is LoggingDevice { NoVoltageSwitch: true }) Log(LogLevel.Warning, "LogOtherBoard");
        else if (dev.FixedMv != null) Log(LogLevel.Warning, "LogCh341");
        _keepVoltage.Clear();                   // what was answered for another board
        UpdateStatus(); UpdateEnabled(); UpdateCards();
    }

    private void Disconnected()
    {
        _dev?.Dispose();
        _dev = null; _voltage = null; _board = null;
        UpdateCards();
        Log(LogLevel.Error, "LogDisconnected");
        UpdateStatus(); UpdateEnabled();
    }

    /// <summary>Leaves the board safe for the next chip, whichever program is used then.</summary>
    private void LeaveBoard()
    {
        if (_dev is { FixedMv: null } && _voltage != 1800) try { _dev.SetVoltage(1800); } catch (ProgrammerException) { }
        _dev?.Dispose();
        _dev = null; _voltage = null; _board = null;
    }

    private static string VoltText(int? mv) => mv == 1800 ? "1.8 V" : mv == 3300 ? "3.3 V" : "?";

    private async Task SetDemo(bool on)
    {
        while (_connecting) await Task.Delay(20);       // another thread is talking to the board
        if (_busy) { _demoItem.IsChecked = _demo; return; }
        _demo = on;
        _demoItem.IsChecked = on;
        LeaveBoard();
        if (on) { Connected(SimulatedDevice.Demo(), 1800); Log(LogLevel.Warning, "LogDemo"); }
        UpdateTitle(); UpdateStatus(); UpdateEnabled();
    }

    private async Task<bool> SwitchVoltage(int mv, bool confirmed)
    {
        if (_dev is not { } dev || _voltage == mv) { UpdateStatus(); return _voltage == mv; }
        if (!await BoardKnown()) { UpdateStatus(); return false; }
        if (_dev != dev || dev.FixedMv != null) { UpdateStatus(); return _voltage == mv; }
        bool known33 = _chip is { SocketMv: 3300 };
        if (mv == 3300 && !confirmed && !known33 && await Dialogs.Ask(this, L.T("VoltageUpAsk"), "3.3 V") != true) { UpdateStatus(); return false; }
        if (_busy || _dev != dev) { UpdateStatus(); return false; }
        if (await Run(() => dev.SetVoltage(mv), () => { _voltage = mv; Log(mv == 3300 ? LogLevel.Warning : LogLevel.Info, "LogVoltage", VoltText(mv)); })) return true;
        // It may or may not have switched: don't go on believing in the old voltage.
        if (_dev == dev) _voltage = dev.VoltageSet;
        UpdateStatus();
        return false;
    }

    /// <summary>Runs work on a background thread with the window locked. Returns true when it finished without an error.</summary>
    private async Task<bool> Run(Action work, Action? done = null, bool failedCounts = false)
    {
        _failed = "";
        if (_busy) return false;
        while (_connecting) await Task.Delay(20);
        if (_busy) return false;
        if (_dev == null) { Log(LogLevel.Error, "ErrNoDevice"); return false; }
        _cts = new CancellationTokenSource();
        _busy = true;
        _strictId = _set.AutoId;
        _total = _done = 0;
        UpdateEnabled();
        bool ok = false, gone = false;
        try
        {
            try { await Task.Run(work); }
            finally { await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background); }   // let the worker's log lines appear first
            ok = true;
        }
        catch (OperationCanceledException) { Log(LogLevel.Warning, "LogStopped"); }
        catch (Exception e) when (e is ProgrammerException or IOException or UnauthorizedAccessException)
        {
            Log(LogLevel.Error, "LogFail", Message(e));
            DebugLog.Write(e.ToString());
            _failed = (e as ProgrammerException)?.Key ?? "";
            gone = _failed == "ErrUsbGone";
            if (failedCounts) _bad++;
        }
        catch (Exception e)
        {
            // A mistake in this program, or no memory left. The window and the data in it must survive that.
            ReportCrash(e);
            if (failedCounts) _bad++;
        }
        finally
        {
            _busy = false;
            _lastUse = Environment.TickCount64;
            if (!ok) _total = _done = 0;
        }
        if (gone) Disconnected();
        if (ok) done?.Invoke();
        UpdateStatus(); UpdateEnabled();
        return ok;
    }

    /// <summary>Why the last <see cref="Run"/> failed; empty when it didn't, or not because of the board or the chip.</summary>
    private string _failed = "";

    /// <summary>File work on a background thread with the window locked: a server that doesn't answer takes half a minute to fail.
    /// Null when it failed or was stopped; the log says why.</summary>
    /// <param name="leave">Stop returns at once and lets the work end by itself. Not for saving: that would go on unseen.</param>
    private async Task<T?> FileWork<T>(string path, Func<T> work, bool leave = true) where T : class
    {
        if (_busy) return null;
        var stop = _cts = new CancellationTokenSource();
        _busy = true;
        UpdateEnabled();
        try
        {
            var t = Task.Run(work);
            if (await Task.WhenAny(t, Task.Delay(1000, stop.Token)) != t) Log(LogLevel.Info, "LogFileWait", path);
            return await (leave ? t.WaitAsync(stop.Token) : t);
        }
        catch (OperationCanceledException) { Log(LogLevel.Warning, "LogStopped"); }
        catch (Exception e) when (e is ProgrammerException or IOException or UnauthorizedAccessException) { Log(LogLevel.Error, "LogFail", Message(e)); }
        catch (Exception e) { ReportCrash(e); }
        finally
        {
            _busy = false;
            _lastUse = Environment.TickCount64;
            UpdateStatus(); UpdateEnabled();
        }
        return null;
    }

    private async Task<bool> SaveFile(string path, byte[] data) => await FileWork(path, () => { ImageFile.Save(path, data); return path; }, false) != null;

    /// <summary>Something unforeseen went wrong. Written to a file and shown, instead of closing the program.</summary>
    public void ReportCrash(Exception e)
    {
        Settings.WriteCrashLog(e);
        DebugLog.Write(e.ToString());
        Log(LogLevel.Error, "ErrUnexpected", e.Message, Settings.CrashLogFile);
    }

    private Programmer Prog() => new(_dev!, this) { SpiClock = _set.SpiClock };

    // ---------- chip choice ----------

    private void FillManufacturers()
    {
        var t = TypeBox.SelectedItem as string;
        ManufBox.ItemsSource = _db.Chips.Where(c => c.KindName == t).Select(c => c.Manufacturer).Distinct().Order(StringComparer.OrdinalIgnoreCase).ToList();
        NameBox.ItemsSource = null;
    }

    private void FillNames()
    {
        string? t = TypeBox.SelectedItem as string, m = ManufBox.SelectedItem as string;
        var l = _db.Chips.Where(c => c.KindName == t && c.Manufacturer == m).ToList();
        var twice = l.GroupBy(c => c.Name).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        NameBox.ItemsSource = l.Select(c => new ChipName(c, twice.Contains(c.Name) ? $"{c.Name} ({c.Id}, {c.SizeText}, {c.VoltageText})" : c.Name)).ToList();
    }

    private void SelectChip(ChipDef c)
    {
        _filling = true;
        TypeBox.SelectedItem = c.KindName; FillManufacturers();
        ManufBox.SelectedItem = c.Manufacturer; FillNames();
        NameBox.SelectedItem = NameBox.ItemsSource?.OfType<ChipName>().FirstOrDefault(n => n.Chip with { EraseTypes = c.EraseTypes } == c);
        if (NameBox.SelectedItem == null) { ManufBox.PlaceholderText = c.Manufacturer; NameBox.PlaceholderText = c.Name; }
        _filling = false;
        SelectedChipChanged(c);
    }

    /// <summary>The buffer stays as it is. (The original emptied it here, even when a file was open.)</summary>
    private void SelectedChipChanged(ChipDef? c)
    {
        _chip = c;
        VSize.Text = c?.SizeText ?? "-";
        VPage.Text = c == null ? "-" : $"{c.PageSize} B";
        VVolt.Text = c?.VoltageText ?? "-";
        VVolt.Foreground = c?.VoltageMv == 1800 ? Brushes.Firebrick : Brushes.Black;
        VId.Text = c == null || c.Id.Length == 0 ? "-" : c.Id;
        ShowTested(c);
        UpdateCards();
        Info.Draw();
        if (c == null) return;
        Log(LogLevel.Info, "LogSelected", c.Manufacturer, c.Name, c.SizeText);
        if (_buffer.Length > c.Size) Log(LogLevel.Warning, "LogTooBig", ChipDef.FormatSize(_buffer.Length), c.SizeText);
        if (!c.IsCustom || _db.Chips.Contains(c)) { _set.ChipType = c.KindName; _set.Manufacturer = c.Manufacturer; _set.ChipName = c.Name; _set.Save(); }
        if (c.Flags.HasFlag(ChipFlags.Max3V6) && _dev is not { FixedMv: not null }) Log(LogLevel.Warning, "VoltageMax36", c.Name);
        if (c.Flags.HasFlag(ChipFlags.Needs5V)) Log(LogLevel.Warning, "VoltageNeeds5", c.Name);
        if (c.Kind == ChipKind.DataFlash45) Log(LogLevel.Warning, "DataFlashPins");
        // Going down to 1.8 V can't hurt any chip, so that is done at once. Going up is always asked (VoltageOk).
        if (c.SocketMv == 1800 && _voltage == 3300 && _dev is { FixedMv: null }) _switching = SwitchVoltage(1800, true);
    }

    /// <summary>The voltage and speed cards show what the chosen type can use.</summary>
    private void UpdateCards()
    {
        var type = TypeBox.SelectedItem as string;
        bool i2c = type == ChipDatabase.Type24, slow = type == ChipDatabase.Type95;
        bool only33 = _dev is { FixedMv: not null };
        VoltChoice.IsVisible = !i2c && !only33;
        V50.IsVisible = i2c || only33;
        V50.Content = L.T(only33 ? "VoltageOnly33" : "VoltageFixed");
        SpeedCard.IsVisible = !i2c;
        bool oneSpeed = _dev is { SpeedFixed: true };
        SpeedBox.IsVisible = !slow && !oneSpeed;
        SpeedNote.IsVisible = slow || oneSpeed;
        SpeedNote.Text = L.T(oneSpeed ? "SpeedCh341" : "SpeedFixed");
        var c = _chip;
        bool warn = c != null && (c.Flags.HasFlag(ChipFlags.Max3V6) || c.Flags.HasFlag(ChipFlags.Needs5V) || c.Kind == ChipKind.DataFlash45);
        var rec = c == null ? "" : L.T("Recommended", c.Name, VoltText(c.SocketMv));
        VoltNote.Text = i2c ? c != null && warn ? L.T("VoltageMax36", c.Name) : L.T("VoltageFixedNote")
            : c == null ? "" : c.Flags.HasFlag(ChipFlags.Needs5V) ? L.T("VoltageNeeds5", c.Name) : c.Kind == ChipKind.DataFlash45 ? rec + "\n" + L.T("DataFlashPins") : rec;
        if (only33)
        {
            warn |= c?.SocketMv == 1800;
            VoltNote.Text = c?.SocketMv == 1800 ? L.T("VoltageAdapter", c.Name) : L.T("VoltageCh341Note")
                + (c == null ? "" : c.Flags.HasFlag(ChipFlags.Needs5V) ? "\n" + L.T("VoltageNeeds5", c.Name) : c.Kind == ChipKind.DataFlash45 ? "\n" + L.T("DataFlashPins") : "");
        }
        VoltNote.IsVisible = VoltNote.Text.Length > 0;
        UpdateEnabled();
        VoltNote.Foreground = Brush.Parse(warn ? "#C0392B" : "#5A6068");
        // AT45 has other pins: showing it in the socket would invite putting it there.
        bool other = type == ChipDatabase.Type45;
        Socket.Show(type == null || other ? SocketPlace.Empty : i2c ? SocketPlace.Half24 : SocketPlace.Half25, c?.Name ?? type?.Split(' ')[0] + "xx");
        SocketNote.Text = L.T(type == null ? "SocketChoose" : other ? "SocketAdapter" : i2c ? "Socket24" : "Socket25");
        SocketNote.Foreground = Brush.Parse(other ? "#C0392B" : "#5A6068");
        V33.FontWeight = c?.SocketMv == 3300 ? FontWeight.Bold : FontWeight.Normal;
        V18.FontWeight = c?.SocketMv == 1800 ? FontWeight.Bold : FontWeight.Normal;
    }

    /// <summary>The automatic switch down to 1.8 V, which nobody waits for when it starts.</summary>
    private Task _switching = Task.CompletedTask;

    /// <summary>Waits for what goes on by itself. False when there is no board to work with.</summary>
    private async Task<bool> BoardReady()
    {
        await _switching;
        while (_connecting) await Task.Delay(20);
        if (_dev == null) Log(LogLevel.Error, "ErrNoDevice");
        return _dev != null && !_busy && await BoardKnown() && _dev != null && !_busy;
    }

    private async Task Detect()
    {
        if (!await BoardReady()) return;
        DetectResult? r = null;
        List<byte>? i2c = null;
        var p = Prog();
        var dev = _dev!;
        if (!await Run(() => { r = p.Detect(_db); if (r == null) i2c = I2cEepromEngine.Scan(dev); })) return;
        if (r == null)
        {
            if (p.SpiEepromAnswers) { Log(LogLevel.Success, "LogSpiEepromAnswers"); if (_chip?.Kind != ChipKind.SpiEeprom95) TypeBox.SelectedItem = ChipDatabase.Type95; }
            else if (i2c is { Count: > 0 }) { Log(LogLevel.Success, "LogEepromAnswers"); if (_chip?.Kind != ChipKind.I2cEeprom24) TypeBox.SelectedItem = ChipDatabase.Type24; }
            else Log(LogLevel.Error, _voltage == 1800 ? "LogNoChip18" : "ErrNoChip");
            return;
        }
        var id = Convert.ToHexString(r.Id);
        ChipDef? c;
        if (r.Matches.Count == 0)
        {
            c = Programmer.FromSfdp(r.Id, r.Sfdp, _voltage ?? 1800);
            if (c == null) { Log(LogLevel.Error, "LogDetectedUnknown", id); return; }
            Log(LogLevel.Success, "LogDetectedSfdp", id, c.SizeText);
        }
        else
        {
            c = r.Matches.FirstOrDefault(m => m.Name == _chip?.Name && m.Manufacturer == _chip.Manufacturer) ?? (r.Matches.Count == 1 ? r.Matches[0] : null);
            if (c == null)
            {
                Log(LogLevel.Info, "LogDetectedMany", id, r.Matches.Count);
                c = await Dialogs.PickChip(this, L.T("ChooseChip"), _ => r.Matches, false);
                if (c == null) return;
            }
            Log(LogLevel.Success, "LogDetected", c.Manufacturer, c.Name, c.SizeText, id);
            if (r.Sfdp is { } s && s.Size != c.Size) Log(LogLevel.Warning, "LogSizeDiffers", ChipDef.FormatSize(s.Size), c.SizeText);
        }
        if (r.UniqueId != null) Log(LogLevel.Info, "LogUniqueId", Convert.ToHexString(r.UniqueId));
        SelectChip(c);
        await _switching;                        // choosing a 1.8 V chip may just have switched the voltage down
        await VoltageOk(c);
    }

    /// <summary>Chip and board voltage must fit. False = don't go on.</summary>
    private async Task<bool> VoltageOk(ChipDef c)
    {
        if (_dev is { FixedMv: not null })
        {
            var ask = c.SocketMv == 1800 ? "VoltageAdapterAsk" : c.Flags.HasFlag(ChipFlags.Max3V6) ? "VoltageMax36Measure" : null;
            if (ask == null || _keepVoltage.Contains(c.ToString())) return true;
            if (await Dialogs.Ask(this, L.T(ask, c.Name)) != true) return false;
            _keepVoltage.Add(c.ToString());
            return true;
        }
        if (c.Flags.HasFlag(ChipFlags.Max3V6) && !_keepVoltage.Contains(c.ToString()))
        {
            if (await Dialogs.Ask(this, L.T("VoltageMax36Ask", c.Name)) != true) return false;
            _keepVoltage.Add(c.ToString());
        }
        if (c.Kind == ChipKind.I2cEeprom24 || c.SocketMv == _voltage) return true;
        if (_voltage == null && c.SocketMv == 1800) return await SwitchVoltage(1800, true);     // unknown after a failed switch
        if (c.SocketMv == 1800)
        {
            if (await Dialogs.Ask(this, L.T("VoltageHighAsk", c.Name)) == true) return await SwitchVoltage(1800, true);
            Log(LogLevel.Error, "LogFail", L.T("VoltageHighStop", c.Name));
            return false;
        }
        if (_keepVoltage.Contains(c.ToString())) return true;
        switch (await Dialogs.Ask(this, L.T("VoltageLowAsk", c.Name), "3.3 V", true))
        {
            case true: return await SwitchVoltage(3300, true);
            case false: _keepVoltage.Add(c.ToString()); return true;
            default: return false;
        }
    }

    private async Task<ChipDef?> Ready()
    {
        if (!await BoardReady()) return null;
        if (_chip == null) { Log(LogLevel.Error, "SelectChipFirst"); return null; }
        return await VoltageOk(_chip) ? _chip : null;
    }

    /// <summary>The data to write or compare and its place in the chip. Asks when it is longer than the chip, and where it belongs
    /// when it is a part that was read from somewhere else than address 0.</summary>
    private async Task<(byte[] Data, int At)?> DataFor(ChipDef c)
    {
        if (_buffer.Length == 0) { Log(LogLevel.Error, "ErrNoData"); return null; }
        if (!await PendingOk()) return null;
        int at = 0;
        if (_base > 0 && (long)_base + _buffer.Length <= c.Size)
            switch (await Dialogs.Ask(this, L.T("BaseAsk", $"{_base:X}"), null, true))
            {
                case true: at = _base; break;
                case null: return null;
            }
        if (_buffer.Length <= c.Size) return ((byte[])_buffer.Data.Clone(), at);
        return await Dialogs.Ask(this, L.T("TooBigAsk", ChipDef.FormatSize(_buffer.Length), c.SizeText)) == true ? (_buffer.Data[..c.Size], 0) : null;
    }

    // ---------- operations ----------

    private async Task<bool> Op(string key, Action<Programmer> work, Func<object[]>? okArgs = null, Action? done = null, params object[] startArgs)
    {
        if (_busy) return false;
        if (_dev == null) { Log(LogLevel.Error, "ErrNoDevice"); return false; }     // unplugged while a question was open
        Log(LogLevel.Info, key, startArgs);
        var sw = Stopwatch.StartNew();
        var (p, c) = (Prog(), _chip);
        bool ok = await Run(() => work(p), () =>
        {
            done?.Invoke();
            if (okArgs != null) Log(LogLevel.Success, key + "Ok", [Programmer.Seconds(sw), .. okArgs()]);
        });
        var name = key switch { "LogRead" or "LogRead3" => "read", "LogErase" or "LogEraseRange" => "erase", "LogSmart" or "LogPart" => ChipResults.Written, _ => "" };
        if (name.Length > 0 && (ok || _failed.Length > 0)) await Note(c, name, ok ? null : _failed);
        return ok;
    }

    private async Task Read()
    {
        if (await Ready() is not { } c || !await MayDiscard()) return;
        byte[] d = [];
        await Op("LogRead", p => d = p.Read(c, 0, c.Size), () => [ChipDef.FormatSize(d.Length)], () => FromChip(c, d, 0));
    }

    /// <summary>Reads until three readings are identical; keeps trying whatever goes wrong, until Stop.</summary>
    private async Task Read3()
    {
        if (await Ready() is not { } c || !await MayDiscard()) return;
        byte[] d = [];
        if (_dev == null) { Log(LogLevel.Error, "ErrNoDevice"); return; }
        var sw = Stopwatch.StartNew();
        var p = Prog();
        await Run(() => d = p.ReadUntilSame(c), () =>
        {
            FromChip(c, d, 0);
            Log(LogLevel.Success, "LogRead3Ok", Programmer.Seconds(sw), ChipDef.FormatSize(d.Length));
        });
    }

    private string? _readFrom;
    /// <summary>Chip address of the first byte in the buffer: not 0 after reading a range.</summary>
    private int _base;

    private void FromChip(ChipDef c, byte[] d, int start)
    {
        var from = start == 0 && d.Length == c.Size ? c.Name : $"{c.Name}, {start:X}h";
        if (from != _readFrom || d.Length != _buffer.Length) SetMarks([], false);       // the same chip again: the bookmarks stay
        (_file, _readFrom, _base) = (null, from, start);
        NewContents();
        _buffer.Load(d, true);
        if (d.AsSpan().IndexOfAnyExcept((byte)0xFF) < 0) Log(LogLevel.Warning, "LogReadBlank");
    }

    // ---------- partitions ----------

    private async Task WritePart(Partition part)
    {
        if (_busy || !await PendingOk() || await Ready() is not { } c || part.End > _buffer.Length) return;
        int at = _base + part.Start;
        if ((long)at + part.Length > c.Size) { Log(LogLevel.Error, "ErrRange", c.SizeText); return; }
        if (!await MayModify(c)) return;
        var ask = L.T("PartWriteAsk", part.Name, $"{at:X}", $"{at + part.Length - 1:X}", ChipDef.FormatSize(part.Length), c.Name);
        if (_base == 0 && _buffer.Length != c.Size) ask += "\n\n" + L.T("PartSizeWarn", ChipDef.FormatSize(_buffer.Length), c.SizeText);
        if (await Dialogs.Ask(this, ask, L.T("Write")) != true) return;
        var d = _buffer.Data.AsSpan(part.Start, part.Length).ToArray();
        (int Changed, int Total) r = default;
        await Op("LogPart", p => r = p.SmartWrite(c, at, d), () => [r.Changed, r.Total, part.Name], null, part.Name, $"{at:X}", $"{at + part.Length - 1:X}");
    }

    private async Task SavePart(Partition part)
    {
        if (part.End > _buffer.Length) return;
        var safe = string.Concat(part.Name.Select(ch => IOPath.GetInvalidFileNameChars().Contains(ch) || ch == ' ' ? '_' : ch));
        var name = $"{IOPath.GetFileNameWithoutExtension(_file) ?? _chip?.Name.Replace('/', '_') ?? "data"}_{safe}.bin";
        if (await PickSave(name, [new("BIN") { Patterns = ["*.bin"] }]) is not { } path || part.End > _buffer.Length) return;
        if (!await SaveFile(path, _buffer.Data.AsSpan(part.Start, part.Length).ToArray())) return;
        _set.LastFolder = IOPath.GetDirectoryName(path) ?? "";
        Log(LogLevel.Success, "LogPartSaved", part.Name, path);
    }

    /// <summary>Puts a file in the place of a partition, in the buffer only. Can be undone.</summary>
    private async Task LoadPart(Partition part)
    {
        var was = _buffer.Data;
        if (await PickFiles(false) is not [var f, ..]) return;
        await ReplacePart(part, f, was);
    }

    private async Task ReplacePart(Partition part, string file, byte[] was)
    {
        if (await LoadFile(file) is not { } d || _buffer.Data != was) return;
        if (d.Length > part.Length) { Log(LogLevel.Error, "PartTooBig", ChipDef.FormatSize(d.Length), part.Name, ChipDef.FormatSize(part.Length)); return; }
        var full = _buffer.Data.AsSpan(part.Start, part.Length).ToArray();
        if (d.Length < part.Length)
            switch (await Dialogs.Ask(this, L.T("PartSmallAsk", ChipDef.FormatSize(d.Length), part.Name, ChipDef.FormatSize(part.Length)), null, true))
            {
                case true: full.AsSpan(d.Length).Fill(0xFF); break;
                case null: return;
            }
        if (_busy || _buffer.Data != was) return;       // other data was opened in the meantime
        d.CopyTo(full, 0);
        _buffer.Set(part.Start, full);
        Hex.Select(part.Start, part.Length);
        Log(LogLevel.Success, "LogPartLoaded", part.Name, IOPath.GetFileName(file));
    }

    private async Task BlankCheck()
    {
        if (await Ready() is not { } c) return;
        int? at = null;
        var sw = Stopwatch.StartNew();
        await Op("LogBlank", p => at = p.BlankCheck(c), null, () =>
        {
            if (at is { } a) Log(LogLevel.Warning, "LogBlankNo", $"{a:X}"); else Log(LogLevel.Success, "LogBlankOk", Programmer.Seconds(sw));
        });
    }

    private async Task Erase()
    {
        if (await Ready() is not { } c || !await MayModify(c) || await Dialogs.Ask(this, L.T("EraseAsk"), L.T("Erase")) != true) return;
        await Op("LogErase", p => p.Erase(c), () => []);
    }

    private async Task Write()
    {
        if (await Ready() is not { } c || await DataFor(c) is not { } d || !await MayModify(c)) return;
        bool canErase = c.EraseUnit > 1;
        if (await Dialogs.WriteOptions(this, L.T("WriteAsk", ChipDef.FormatSize(d.Data.Length), $"{c} ({c.SizeText})", $"{d.At:X}"), canErase ? _set.WriteErase : null, _set.WriteVerify) is not { } o || _busy) return;
        if (_dev == null) { Log(LogLevel.Error, "ErrNoDevice"); return; }
        if (canErase) _set.WriteErase = o.Erase;
        _set.WriteVerify = o.Verify;
        _set.Save();
        var p = Prog();
        bool ok = false;
        bool ran = await Run(() => ok = p.Auto(c, d.At, d.Data, new AutoOptions(false, o.Erase, false, true, o.Verify)), () => { if (p.LastVerify is { } v) ShowDifferences(v, d.At); });
        if (o.Verify) await NoteWritten(c, ran, ok);
    }

    private async Task Verify()
    {
        if (await Ready() is not { } c || await DataFor(c) is not { } d) return;
        CompareResult? r = null;
        var sw = Stopwatch.StartNew();
        await Op("LogVerify", p => { r = p.Verify(c, d.At, d.Data); p.ReportVerify(r); }, null, () =>
        {
            ShowDifferences(r!, d.At);
            if (r!.Count == 0) Log(LogLevel.Success, "LogVerifyOk", Programmer.Seconds(sw));
        });
    }

    private void ShowDifferences(CompareResult r, int at)
    {
        Hex.SetDifferences(r.First.Select(d => d.Address - at));
        if (r.Count > 0) Hex.Select(r.First[0].Address - at, 1);
    }

    private async Task SmartWrite()
    {
        if (await Ready() is not { } c || await DataFor(c) is not { } d || !await MayModify(c)) return;
        (int Changed, int Total) r = default;
        await Op("LogSmart", p => r = p.SmartWrite(c, d.At, d.Data), () => [r.Changed, r.Total]);
    }

    /// <summary>First time: asks what Auto has to do. Always: asks before anything in the chip is changed.</summary>
    private async Task<bool> AutoAllowed(ChipDef c, bool series)
    {
        var steps = AutoSteps;
        if (!_set.AutoConfigured || steps.All(s => !s.Get()))
        {
            if (!await Dialogs.AutoSteps(this, steps)) return false;
            _set.AutoConfigured = true;
            _set.Save();
            for (int i = 0; i < steps.Length; i++) _autoItems[i].IsChecked = steps[i].Get();
        }
        if (!_set.AutoErase && !_set.AutoWrite) return true;
        if (!await MayModify(c)) return false;
        var ask = L.T("AutoAsk", $"{c} ({c.SizeText})", string.Join(", ", steps.Where(s => s.Get()).Select(s => L.T(s.Key))));
        if (!_set.AutoBackup) ask += "\n\n" + L.T("AutoAskNoBackup");
        if (series) ask += "\n\n" + L.T("SeriesAsk");
        return await Dialogs.Ask(this, ask, L.T("Start")) == true && !_busy;
    }

    private async Task Auto()
    {
        if (await Ready() is not { } c || !await AutoAllowed(c, false) || _dev == null) return;
        (byte[] Data, int At)? d = null;
        if ((_set.AutoWrite || _set.AutoVerify) && (d = await DataFor(c)) == null) return;
        if (_dev == null) { Log(LogLevel.Error, "ErrNoDevice"); return; }
        var sw = Stopwatch.StartNew();
        var p = Prog();
        bool ok = false;
        bool ran = await Run(() => ok = AutoOnce(p, c, d), () => CountAuto(p, ok, sw, d?.At ?? 0), true);
        UpdateStatus();
        if (_set.AutoWrite && _set.AutoVerify) await NoteWritten(c, ran, ok);
    }

    private async Task NoteWritten(ChipDef c, bool ran, bool ok)
    {
        if (ran || _failed.Length > 0) await Note(c, ChipResults.Written, ran ? ok ? null : "DATA" : _failed);
    }

    private bool AutoOnce(Programmer p, ChipDef c, (byte[] Data, int At)? d) => p.Auto(c, d?.At ?? 0, d?.Data, _set.Auto, _set.AutoBackup ? b =>
    {
        var f = BackupFile("");
        ImageFile.SaveChecked(f, b);
        ((IOpHost)this).Log(LogLevel.Info, "LogBackupFile", f);
    } : null);

    private void CountAuto(Programmer p, bool ok, Stopwatch sw, int at)
    {
        if (ok) { _good++; Log(LogLevel.Success, "LogAutoOk", Programmer.Seconds(sw)); } else _bad++;
        if (p.LastVerify is { } v) ShowDifferences(v, at);
        UpdateStatus();
    }

    /// <summary>Runs Auto for every new chip put in the socket. The original had this, but hidden.</summary>
    private async Task Series()
    {
        if (await Ready() is not { } c || !await AutoAllowed(c, true) || _dev == null) return;
        (byte[] Data, int At)? d = null;
        if ((_set.AutoWrite || _set.AutoVerify) && (d = await DataFor(c)) == null) return;
        if (_dev is not { } dev) { Log(LogLevel.Error, "ErrNoDevice"); return; }
        IOpHost h = this;
        await Run(() =>
        {
            bool Present()
            {
                if (c.Kind == ChipKind.I2cEeprom24) return (I2cEepromEngine.Scan(dev) ?? throw new ProgrammerException("ErrUsbDll")).Count > 0;
                dev.SpiConfigure(c.Kind == ChipKind.SpiEeprom95 ? SpiEepromEngine.SpiClock : _set.SpiClock);
                if (c.Kind == ChipKind.SpiEeprom95) return SpiEepromEngine.Answers(dev);
                return SpiNorEngine.ReadAllIds(dev).Any(i => !SpiNorEngine.IsNoChip(i));
            }
            void WaitFor(bool there)
            {
                for (int same = 0; same < 5;)     // half a second without change: seated, not just touching
                {
                    h.Token.ThrowIfCancellationRequested();
                    same = Present() == there ? same + 1 : 0;
                    Thread.Sleep(100);
                }
            }
            while (true)
            {
                h.Log(LogLevel.Info, "LogWaiting");
                h.Progress(0, 0);
                WaitFor(true);
                var p = new Programmer(dev, this) { SpiClock = _set.SpiClock };
                var sw = Stopwatch.StartNew();
                bool ok = false;
                try { ok = AutoOnce(p, c, d); }
                catch (ProgrammerException e) when (!e.Key.StartsWith("ErrUsb")) { h.Log(LogLevel.Error, "LogFail", e.Localized); }
                Dispatcher.UIThread.Post(() => CountAuto(p, ok, sw, d?.At ?? 0));
                h.Log(ok ? LogLevel.Success : LogLevel.Error, "LogRemoveChip");
                WaitFor(false);
            }
        });
    }

    private async Task<(int Start, int Length)?> AskRange(string title, ChipDef c)
    {
        var (s0, n0) = Hex.SelectedRange;
        s0 += _base;                              // the hex view counts from 0, also for a part of the chip
        if (n0 <= 1 || (long)s0 + n0 > c.Size) (s0, n0) = (0, c.Size);
        TextBox a = new() { Text = $"{s0:X}" }, n = new() { Text = $"{n0:X}" };
        int start = 0, len = 0;
        return await Dialogs.Form(this, title, [(L.T("StartAddress"), a), (L.T("Length"), n)], () =>
        {
            if (ByteBuffer.ParseAddress(a.Text) is not { } x || ByteBuffer.ParseAddress(n.Text) is not { } y) return L.T("BadAddress");
            if (y == 0 || (long)x + y > c.Size) return L.T("ErrRange", c.SizeText);
            (start, len) = (x, y);
            return null;
        }) ? (start, len) : null;
    }

    private async Task ReadRange()
    {
        if (await Ready() is not { } c || await AskRange(L.T("ReadRange"), c) is not { } r || !await MayDiscard()) return;
        byte[] d = [];
        await Op("LogRead", p => d = p.Read(c, r.Start, r.Length), () => [ChipDef.FormatSize(d.Length)], () => FromChip(c, d, r.Start));
    }

    private async Task EraseRange()
    {
        if (await Ready() is not { } c || await AskRange(L.T("EraseRange"), c) is not { } r || !await MayModify(c)) return;
        int unit = c.EraseUnit;
        var (s, n) = Programmer.AlignRange(c.Size, unit, r.Start, r.Length);
        if (await Dialogs.Ask(this, L.T("EraseRangeAsk", $"{s:X}", $"{s + n - 1:X}"), L.T("Erase")) != true) return;
        await Op("LogEraseRange", p => p.EraseRange(c, s, n), () => [], null, $"{s:X}", $"{s + n - 1:X}");
    }

    // ---------- files ----------

    private static readonly FilePickerFileType Images = new("BIN / ROM / HEX / CAP") { Patterns = ["*.bin", "*.rom", "*.hex", "*.cap", "*.BIN", "*.ROM", "*.HEX", "*.CAP", "*.fd", "*.img"] };

    private async Task<IStorageFolder?> StartFolder()
    {
        var folder = _set.LastFolder;
        var there = Task.Run(() => Directory.Exists(folder));       // slow when it is on a server that is gone
        return await Task.WhenAny(there, Task.Delay(2000)) == there && await there ? await StorageProvider.TryGetFolderFromPathAsync(folder) : null;
    }

    private bool _picking;

    /// <summary>On Windows in a process of its own, see <see cref="FilePicker"/>. Null: it has to be the dialog in this process.</summary>
    private async Task<string[]?> PickOutside(bool save, bool many, string name, params FilePickerFileType[] types)
    {
        var over = OwnedWindows.LastOrDefault(w => w != _results) ?? this;
        if (over.TryGetPlatformHandle() is not { HandleDescriptor: "HWND" } h) return null;
        return await FilePicker.Show(new(save, many, h.Handle, _set.LastFolder, name, save ? "bin" : "",
            [.. types.Select(t => new[] { t.Name, string.Join(';', t.Patterns!.Distinct(StringComparer.OrdinalIgnoreCase)) })]));
    }

    private async Task<IReadOnlyList<string>> PickFiles(bool many)
    {
        if (_picking) return [];            // the dialog takes a moment to appear
        _picking = true;
        try
        {
            if (await PickOutside(false, many, "", Images, FilePickerFileTypes.All) is { } files) return files;
            var l = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                { AllowMultiple = many, FileTypeFilter = [Images, FilePickerFileTypes.All], SuggestedStartLocation = await StartFolder() });
            return l.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
        }
        finally { _picking = false; }
    }

    private async Task<string?> PickSave(string name, FilePickerFileType[] types)
    {
        if (_picking) return null;
        _picking = true;
        try
        {
            if (await PickOutside(true, false, name, types) is { } files) return files.FirstOrDefault();
            var f = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                { SuggestedStartLocation = await StartFolder(), DefaultExtension = "bin", ShowOverwritePrompt = true, SuggestedFileName = name, FileTypeChoices = types });
            return f?.TryGetLocalPath();
        }
        finally { _picking = false; }
    }

    private async Task<bool> MayDiscard() => !_buffer.Modified || _buffer.Length == 0 || await Dialogs.Ask(this, L.T("UnsavedAsk"), L.T("Yes")) == true;

    private async Task OpenDialog()
    {
        if (!await MayDiscard()) return;
        if (await PickFiles(false) is [var f, ..]) await OpenFile(f);
    }

    private async Task<byte[]?> LoadFile(string path) => (await LoadImage(path))?.Data;

    private async Task<LoadedImage?> LoadImage(string path)
    {
        if (await FileWork(path, () => ImageFile.Load(path)) is not { } i) return null;
        _set.LastFolder = IOPath.GetDirectoryName(IOPath.GetFullPath(path)) ?? "";
        Log(LogLevel.Info, "LogOpened", path, ChipDef.FormatSize(i.Data.Length));
        if (i.NoteKey != null) Log(LogLevel.Warning, i.NoteKey, i.NoteArgs);
        return i;
    }

    private async Task OpenFile(string path)
    {
        path = IOPath.GetFullPath(path);
        if (await LoadImage(path) is not { } i) return;
        var d = i.Data;
        (_file, _readFrom, _base) = (path, null, 0);
        _notWhole = i.NoteKey is "LogCapHeader" or "LogHexOrigin";
        NewContents();
        SetMarks(BookmarkStore.Load(path, d.Length), false);
        _buffer.Load(d, false);
        Hex.Select(0, 1);
        if (_chip != null && d.Length > _chip.Size) Log(LogLevel.Warning, "LogTooBig", ChipDef.FormatSize(d.Length), _chip.SizeText);
    }

    /// <summary>The open file held something the buffer doesn't: a capsule header, or the start address of a HEX file.</summary>
    private bool _notWhole;

    /// <summary>Such a file is never overwritten.</summary>
    private Task Save() => _file == null || _notWhole || IOPath.GetExtension(_file).Equals(".cap", StringComparison.OrdinalIgnoreCase) ? SaveAs() : SaveTo(_file);

    private async Task SaveAs()
    {
        if (_buffer.Length == 0) { Log(LogLevel.Error, "ErrNoData"); return; }
        var name = _file != null ? IOPath.GetFileNameWithoutExtension(_file) + ".bin" : (_chip?.Name.Replace('/', '_') ?? "data") + ".bin";
        if (await PickSave(name, [new("BIN") { Patterns = ["*.bin"] }, new("ROM") { Patterns = ["*.rom"] }, new("Intel HEX") { Patterns = ["*.hex"] }]) is { } p) await SaveTo(p);
    }

    private async Task SaveTo(string path)
    {
        if (!await PendingOk()) return;
        if (!await SaveFile(path, _buffer.Data)) return;       // nothing can change the buffer meanwhile
        _file = path; _notWhole = false;
        _set.LastFolder = IOPath.GetDirectoryName(path) ?? "";
        _buffer.MarkSaved();
        BookmarkStore.Save(path, _marks);
        Log(LogLevel.Success, "LogSaved", path, ChipDef.FormatSize(_buffer.Length));
    }

    private async Task InsertFile()
    {
        if (await PickFiles(false) is not [var f, ..] || await LoadFile(f) is not { } d) return;
        var a = new TextBox { Text = Hex.Cursor.ToString("X") };
        int at = 0;
        if (!await Dialogs.Form(this, L.T("Insert").TrimEnd('.'), [(L.T("StartAddress"), a)], () =>
        {
            if (ByteBuffer.ParseAddress(a.Text) is not { } x) return L.T("BadAddress");
            if ((long)x + d.Length > ImageFile.MaxSize) return L.T("ErrFileTooBig");
            at = x;
            return null;
        })) return;
        if (at + d.Length <= _buffer.Length) _buffer.Set(at, d);
        else
        {
            var n = new byte[at + d.Length];
            n.AsSpan().Fill(0xFF);
            _buffer.Data.CopyTo(n, 0);
            d.CopyTo(n, at);
            NewContents();
            _buffer.Load(n, true);
        }
        Hex.Select(at, d.Length);
    }

    private async Task MergeFiles()
    {
        if (!await MayDiscard()) return;
        if (await Dialogs.Merge(this, () => PickFiles(true)) is not { } m) return;
        if (await FileWork(m.Parts[0].Path, () => ImageFile.Merge(m.Parts, m.Fill)) is not { } d) return;
        (_file, _readFrom, _base) = (null, null, 0);
        NewContents();
        SetMarks([], false);
        _buffer.Load(d, true);
        Log(LogLevel.Success, "LogMerged", m.Parts.Count, ChipDef.FormatSize(d.Length));
    }

    private async Task Compare()
    {
        if (_buffer.Length == 0) { Log(LogLevel.Error, "ErrNoData"); return; }
        if (await PickFiles(false) is not [var f, ..] || await LoadFile(f) is not { } d) return;
        var diff = new List<int>();
        long n = Math.Abs((long)d.Length - _buffer.Length);
        int common = Math.Min(d.Length, _buffer.Length), first = -1;
        for (int i = 0; i < common; i++) if (d[i] != _buffer.Data[i]) { n++; if (first < 0) first = i; if (diff.Count < 1_000_000) diff.Add(i); }
        if (first < 0) first = common;
        Hex.SetDifferences(diff);
        if (n == 0) { Log(LogLevel.Success, "LogCompareSame"); return; }
        Log(LogLevel.Warning, "LogCompareDiff", n, $"{first:X}");
        Hex.Select(Math.Min(first, _buffer.Length - 1), 1);
    }

    private async Task ShowChecksums()
    {
        if (_buffer.Length == 0) { Log(LogLevel.Error, "ErrNoData"); return; }
        var d = _buffer.Data;
        await Dialogs.Show(this, L.T("Checksums").TrimEnd('.'), $"SUM32    {Checksums.Sum(d):X8}\nCRC32    {Checksums.Crc32(d)}\nMD5      {Checksums.Md5(d)}\nSHA-256  {Checksums.Sha256(d)}", 640);
    }

    // ---------- buffer ----------

    private Task Fill() => Fill(false);

    /// <param name="here">From the hex view: with one byte selected, start there instead of offering the whole buffer.</param>
    private async Task Fill(bool here)
    {
        if (_buffer.Length == 0)
        {
            if (_chip == null) { Log(LogLevel.Error, "SelectChipFirst"); return; }
            var ff = new byte[_chip.Size];
            ff.AsSpan().Fill(0xFF);
            (_readFrom, _base) = (null, 0);
            SetMarks([], false);
            _buffer.Load(ff, false);
        }
        var (s0, n0) = Hex.SelectedRange;
        if (n0 <= 1 && !here) (s0, n0) = (0, _buffer.Length);
        TextBox a = new() { Text = $"{s0:X}" }, n = new() { Text = $"{n0:X}" }, v = new() { Text = "FF", MaxLength = 2 };
        var rnd = new CheckBox { Content = L.T("Random") };
        rnd.IsCheckedChanged += (_, _) => v.IsEnabled = rnd.IsChecked != true;
        await Dialogs.Form(this, L.T("Fill"), [(L.T("StartAddress"), a), (L.T("Length"), n), (L.T("FillValue"), v), ("", rnd)], () =>
        {
            if (ByteBuffer.ParseAddress(a.Text) is not { } x || ByteBuffer.ParseAddress(n.Text) is not { } y) return L.T("BadAddress");
            byte? val = null;
            if (rnd.IsChecked != true)
            {
                if (ByteBuffer.ParseHex((v.Text ?? "").Trim().PadLeft(2, '0')) is not { Length: 1 } b) return L.T("BadHex");
                val = b[0];
            }
            try { _buffer.Fill(x, y, val); } catch (ProgrammerException e) { return e.Localized; }
            Hex.Select(x, y);
            return null;
        });
    }

    /// <summary>Other data comes in: what was marked in the old data means nothing any more.</summary>
    private void NewContents() { Hex.SetDifferences([]); _results?.Close(); }

    private const int MaxResults = 1000;

    /// <summary>Longest selection that is put in the search box.</summary>
    private const int MaxFindBytes = 1024;

    private async Task FindBytes()
    {
        if (_buffer.Length == 0) return;
        var (at, n) = Hex.SelectedRange;
        // Selected bytes are what to look for, unless they are what the last search found.
        if (n is > 1 and <= MaxFindBytes && _lastFind?.IsAt(_buffer.Data, at, n) != true)
            _find = (string.Join(' ', _buffer.Data.AsSpan(at, n).ToArray().Select(b => b.ToString("X2"))), TextKind.Hex, _find.IgnoreCase);
        await Dialogs.Find(this, _find.Text, _find.Kind, _find.IgnoreCase, (text, kind, ignore, action) =>
        {
            if (ByteSearch.Parse(text, kind, ignore) is not { } w) return L.T(kind == TextKind.Hex ? "BadHex" : "BadText");
            var (from, len) = Hex.SelectedRange;
            bool here = w.IsAt(_buffer.Data, from, len);        // the selection itself isn't the next one
            var hits = action == Dialogs.FindAction.All ? w.All(_buffer.Data, MaxResults + 1) : [];
            int i = action switch { Dialogs.FindAction.Next => w.Next(_buffer.Data, here ? from + 1 : from), Dialogs.FindAction.Previous => w.Previous(_buffer.Data, from), _ => hits.FirstOrDefault(-1) };
            _find = (text, kind, ignore);
            _lastFind = w;
            UpdateEnabled();
            if (i < 0) return L.T("NotFound");
            if (here && i == from && hits.Count == 0) return L.T("FoundOnly");
            Hex.Select(i, w.Bytes.Length);
            if (hits.Count > 0) ShowResults(w, hits);
            return null;
        });
    }

    private void ShowResults(ByteSearch w, List<int> hits)
    {
        _results?.Close();
        var d = _buffer.Data;
        var rows = hits.Take(MaxResults).Select(a => (a, string.Concat(d.Skip(Math.Max(0, a - 8)).Take(44).Where(b => b != 0 || w.Bytes.Length < 2 || w.Bytes[1] != 0).Select(b => b is >= 32 and < 127 ? (char)b : '.')))).ToList();
        var r = Dialogs.Results(this, hits.Count > MaxResults ? L.T("FoundLimit", MaxResults) : L.T("FoundMany", hits.Count), rows, a => Hex.Select(a, w.Bytes.Length));
        _results = r;
        r.Closed += (_, _) => { if (_results == r) _results = null; };
    }

    private Task FindAgain(bool back)
    {
        if (_lastFind == null || _buffer.Length == 0) return Task.CompletedTask;
        int at = Hex.SelectedRange.Start, i = back ? _lastFind.Previous(_buffer.Data, at) : _lastFind.Next(_buffer.Data, at + 1);
        if (i < 0) Log(LogLevel.Info, "NotFound"); else Hex.Select(i, _lastFind.Bytes.Length);
        return Task.CompletedTask;
    }

    private void SetMarks(List<Bookmark> marks, bool store)
    {
        _marks = marks;
        Hex.SetMarks(marks);
        UpdateEnabled();
        if (store && _file != null) BookmarkStore.Save(_file, marks);
        Info.Draw();
    }

    /// <summary>From the selected place on, and after the last one the first again.</summary>
    private Task GoToMark(bool back)
    {
        int at = Hex.SelectedRange.Start;
        if (_marks.Count == 0) return Task.CompletedTask;
        var m = back ? _marks.LastOrDefault(m => m.Start < at) ?? _marks[^1] : _marks.FirstOrDefault(m => m.Start > at) ?? _marks[0];
        Hex.Select(m.Start, m.Length);
        Hex.Focus();
        return Task.CompletedTask;
    }

    /// <summary>For the selected bytes. At a place that already has one, it is changed.</summary>
    private async Task AddBookmark()
    {
        if (_buffer.Length == 0) return;
        var (s0, n0) = Hex.SelectedRange;
        var old = _marks.FirstOrDefault(m => m.Start == s0);
        TextBox name = new() { Text = old?.Name ?? $"{s0:X}h", MaxLength = 60 }, a = new() { Text = $"{s0:X}" }, n = new() { Text = $"{(n0 > 1 || old == null ? n0 : old.Length):X}" };
        var colors = new Avalonia.Controls.Primitives.UniformGrid { Columns = 4 };
        int color = old?.Color ?? MarkColors.Next(_marks);
        for (int i = 0; i < MarkColors.Swatch.Count; i++)
            colors.Children.Add(new RadioButton { GroupName = "color", IsChecked = i == color, MinWidth = 0, Content = new Border { Width = 28, Height = 16, CornerRadius = new CornerRadius(3), Background = MarkColors.Swatch[i] } });
        await Dialogs.Form(this, L.T("BookmarkDots").TrimEnd('.'), [(L.T("BookmarkName"), name), (L.T("StartAddress"), a), (L.T("Length"), n), (L.T("BookmarkColor"), colors)], () =>
        {
            if (ByteBuffer.ParseAddress(a.Text) is not { } x || ByteBuffer.ParseAddress(n.Text) is not { } y || y == 0 || (long)x + y > _buffer.Length) return L.T("BadAddress");
            var m = new Bookmark(string.IsNullOrWhiteSpace(name.Text) ? $"{x:X}h" : name.Text.Trim(), x, y, Math.Max(0, colors.Children.ToList().FindIndex(c => ((RadioButton)c).IsChecked == true)));
            SetMarks([.. _marks.Where(k => k != old && k.Start != x).Append(m).OrderBy(k => k.Start)], true);
            return null;
        });
        Hex.Focus();
    }

    private async Task GoTo()
    {
        if (_buffer.Length == 0) return;
        var a = new TextBox { Text = Hex.Cursor.ToString("X") };
        await Dialogs.Form(this, L.T("Goto").TrimEnd('.'), [(L.T("GotoAddress"), a)], () =>
        {
            if (ByteBuffer.ParseAddress(a.Text) is not { } x || x >= _buffer.Length) return L.T("BadAddress");
            Hex.Select(x, 1);
            return null;
        });
        Hex.Focus();
    }

    // ---------- tools ----------

    /// <summary>All U-Boot settings as text; also to add and remove some.</summary>
    private async Task EditEnv()
    {
        var d = _buffer.Data;
        if (d.Length == 0) { Log(LogLevel.Error, "ErrNoData"); return; }
        if (!await PendingOk()) return;
        var envs = await Task.Run(() => UBootEnv.FindAll(d));
        if (_busy || _buffer.Data != d) return;
        if (envs.Count == 0) { Log(LogLevel.Warning, "EnvNone"); return; }
        if (await Dialogs.Env(this, envs) is { } r) await ApplyEnv(r.Env, r.Vars);
    }

    /// <summary>Puts U-Boot settings in the buffer, with the checksums around them. Can be undone.</summary>
    private async Task ApplyEnv(UBootEnv env, List<(string Name, string Value)> vars)
    {
        if (_busy || vars.SequenceEqual(env.Vars)) return;
        if (env.BuiltIn && await Dialogs.Ask(this, L.T("EnvBuiltInAsk"), L.T("BootApply")) != true) return;
        if (_busy) return;
        if (!env.IsStillIn(_buffer.Data)) { Stale(); return; }
        var (at, bytes) = BootInfo.WithImageChecksums(_buffer.Data, env.Start, env.Build(vars));
        Info.DropPending();
        _buffer.Set(at, bytes);
        Info.Refresh();
        Hex.Select(env.Start, 1);
        Log(LogLevel.Success, "LogEnvSet");
    }

    private void ApplyEsp(EspBoot e)
    {
        if (_busy) return;
        // The same loader must still be there, whatever its settings are now.
        if (EspBoot.Find(_buffer.Data) is not { } now || (now.Start, now.Length, now.ChipId) != (e.Start, e.Length, e.ChipId)) { Stale(); return; }
        Info.DropPending();
        _buffer.Set(e.Start, e.Build(_buffer.Data));
        Info.Refresh();
        Hex.Select(e.Start, 4);
        Log(LogLevel.Success, "LogEspSet");
    }

    private void Stale() { Info.DropPending(); Info.Draw(); Log(LogLevel.Warning, "BootStale"); }

    /// <summary>Values typed in the boot loader card but not applied aren't in the buffer: easy to forget.</summary>
    private async Task<bool> PendingOk() => !Info.HasPending || await Dialogs.Ask(this, L.T("BootPendingAsk")) == true;

    private async Task ShowStatus()
    {
        if (await Ready() is not { } c) return;
        List<StatusLine> l = [];
        var p = Prog();
        if (await Run(() => l = p.Status(c))) await Dialogs.Status(this, L.T("StatusHead", c), l);
    }

    private async Task ShowDeviceInfo()
    {
        if (_dev is not { } d) { Log(LogLevel.Error, "ErrNoDevice"); return; }
        await Dialogs.Show(this, L.T("DeviceInfo").TrimEnd('.'), L.T("InfoText", d.Info.Name, d.Info.Serial, d.Info.Firmware, d.Info.Driver, VoltText(_voltage)));
    }

    private void SetDebugLog(bool on)
    {
        _set.DebugLog = on;
        if (on) DebugLog.ToFile(Settings.DebugLogFile); else DebugLog.Stop();
    }

    private async Task OpenDebugLog()
    {
        if (!File.Exists(Settings.DebugLogFile) || !await Launcher.LaunchFileInfoAsync(new FileInfo(Settings.DebugLogFile)))
            AddLog(LogLevel.Info, Settings.DebugLogFile);
    }

    private async Task ShowUserChips()
    {
        try
        {
            Directory.CreateDirectory(Settings.Folder);
            if (!File.Exists(Settings.UserChips))
                await File.WriteAllTextAsync(Settings.UserChips, """
                    # type,manufacturer,name,id,size,page,voltage_mv,flags,otp,erase_ms
                    # id: what command 9F returns, in hex (empty for 24 EEPROM). size and page in bytes. voltage: 1800, 3300 or 5000.
                    # type: 25 FLASH, 24 EEPROM, 25/95 EEPROM, SPI NAND or 45 FLASH
                    # flags, added up: 1 = SST byte AAI, 2 = SST word AAI, 4 = enter 4-byte mode, 8 = 4-byte commands, 16 = locked at power-up, 32 = chip erase is C7,
                    #        64 = made for 5 V (25/95 EEPROM), 128 = rated for 3.6 V (24 EEPROM)
                    # Example, without the # in front:
                    # 25 FLASH,WINBOND,MyChip,EF4018,16777216,256,3300,0,0,0

                    """);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log(LogLevel.Error, "LogFail", e.Message); return; }
        await Dialogs.Show(this, L.T("UserChips"), L.T("UserChipsText", Settings.UserChips), 560);
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closing) return;
        e.Cancel = true;
        if (_closeAsked) return;
        _closeAsked = true;
        try { if (!await MayClose()) return; }
        finally { _closeAsked = false; }
        _closing = true;
        _timer.Stop();
        RememberWindow();
        _set.Save();
        while (_connecting) await Task.Delay(20);
        LeaveBoard();
        DebugLog.Stop();
        Close();
    }

    private bool _closeAsked;

    private async Task<bool> MayClose()
    {
        if (_busy)
        {
            // Finish the current command, so a chip isn't left half-way through one.
            _cts.Cancel();
            for (int i = 0; i < 100 && _busy; i++) await Task.Delay(50);
            if (_busy) return false;
        }
        return await MayDiscard();
    }
}
