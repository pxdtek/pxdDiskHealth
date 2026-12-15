using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using pxdDiskHealth.Core;

namespace pxdDiskHealth.Views;

/// <summary>
/// The whole app: the drives down the left with their verdicts, and the picked drive on the right: verdict and why,
/// what to do, the key numbers, its volumes' free space and every SMART attribute or NVMe health field. Built in code,
/// pxd neon theme.
/// </summary>
public sealed class MainWindow : Window
{
    internal static IBrush Brush(string c) => new SolidColorBrush(Color.Parse(c));
    internal static readonly IBrush Muted = Brush("#8A92A6");
    internal static readonly IBrush Good = Brush("#19F58C");
    internal static readonly IBrush Warn = Brush("#F5B14C");
    internal static readonly IBrush Bad = Brush("#F2666A");
    internal static readonly IBrush Info = Brush("#00C8FF");
    internal static readonly IBrush TextB = Brush("#E8EAF0");
    internal static readonly FontFamily Mono = new("Cascadia Mono, Consolas, monospace");

    private List<DiskInfo> _disks = [];
    private readonly StackPanel _driveList = new() { Spacing = 8 };
    private readonly Dictionary<int, Border> _driveCards = [];
    private readonly ContentControl _detail = new();
    private readonly Border _notice = new() { Classes = { "notice" }, IsVisible = false, Margin = new Thickness(0, 0, 0, 12) };
    private readonly TextBlock _noticeText = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _noticeAction = new() { Classes = { "primary" }, MinHeight = 28, Padding = new Thickness(12, 2), Margin = new Thickness(8, 0, 0, 0), IsVisible = false };
    private Action? _noticeDo;
    private readonly TextBlock _status = new() { Classes = { "muted" }, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ProgressBar _progress = new() { Width = 180, IsIndeterminate = true, IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _rescan = new() { Content = "Rescan", HorizontalAlignment = HorizontalAlignment.Stretch };
    private ScrollViewer? _scroll;
    private bool _live;
    private int _selected = -1;
    private bool _busy;

    /// <summary>Whether this run has administrator rights (the self-test sets it for screenshots).</summary>
    public bool Elevated { get; set; } = Scanner.IsElevated;

    public IReadOnlyList<DiskInfo> Disks => _disks;
    public DiskInfo? Selected => _selected >= 0 && _selected < _disks.Count ? _disks[_selected] : null;
    public bool NoticeShowing => _notice.IsVisible;
    public string NoticeText => _noticeText.Text ?? "";

    public MainWindow() : this(null)
    {
    }

    /// <param name="disks">A fixed list (self-test, screenshots); null reads this PC's drives when the window opens.</param>
    public MainWindow(List<DiskInfo>? disks, bool? elevated = null)
    {
        if (elevated.HasValue) Elevated = elevated.Value;
        Title = "pxd Disk Health";
        Icon = BrandIcon.Window();
        Width = 1180;
        Height = 800;
        MinWidth = 940;
        MinHeight = 600;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("280,*") };
        body.Children.Add(BuildSidebar());
        var main = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(22, 16, 22, 10) };
        Grid.SetColumn(main, 1);
        body.Children.Add(main);

        var ng = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        ng.Children.Add(_noticeText);
        _noticeAction.Click += (_, _) =>
        {
            var act = _noticeDo;
            _notice.IsVisible = false;
            act?.Invoke();
        };
        Grid.SetColumn(_noticeAction, 1);
        ng.Children.Add(_noticeAction);
        var dismiss = new Button { Content = "Dismiss", Classes = { "ghost" }, MinHeight = 28, Padding = new Thickness(10, 2), Margin = new Thickness(8, 0, 0, 0) };
        dismiss.Click += (_, _) => _notice.IsVisible = false;
        Grid.SetColumn(dismiss, 2);
        ng.Children.Add(dismiss);
        _notice.Child = ng;
        main.Children.Add(_notice);

        var scroll = _scroll = new ScrollViewer { Content = _detail, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 8, 0) };
        Grid.SetRow(scroll, 1);
        main.Children.Add(scroll);

        var bar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 10, 0, 0) };
        bar.Children.Add(_status);
        Grid.SetColumn(_progress, 1);
        bar.Children.Add(_progress);
        Grid.SetRow(bar, 2);
        main.Children.Add(bar);

        Content = pxdStandard.pxdChrome.Wrap(this, body, Title, BrandIcon.Render(36));
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.F5) _ = LoadAsync();
            else if (e.Key is Key.Down or Key.Up && _disks.Count > 0)
                Select(Math.Clamp(_selected + (e.Key == Key.Down ? 1 : -1), 0, _disks.Count - 1));
        };

        if (!Elevated)
            ShowNotice("Running without administrator rights: NVMe health and Windows' health status are read, but error counters and the SMART attributes of SATA drives need administrator rights.",
                "Restart as administrator", RestartElevated);

        _live = disks is null;
        if (disks is not null)
        {
            SetDisks(disks);
        }
        else
        {
            _detail.Content = Placeholder("Reading your drives…");
            _status.Text = "Reading your drives…";
            Opened += async (_, _) => await LoadAsync();
        }
    }

    // ---------- Shell ----------

    private Control BuildSidebar()
    {
        var dock = new DockPanel { Background = Brush("#0B0E13") };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(16, 16, 16, 16) };
        head.Children.Add(new Image { Source = BrandIcon.Render(72), Width = 36, Height = 36 });
        var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        names.Children.Add(new TextBlock { Text = "pxd", FontSize = 13, FontWeight = FontWeight.Bold, LetterSpacing = 1.4, Classes = { "neon" } });
        names.Children.Add(new TextBlock { Text = "DISK HEALTH", FontSize = 13, FontWeight = FontWeight.Bold, LetterSpacing = 1.4, Classes = { "neon" } });
        head.Children.Add(names);
        DockPanel.SetDock(head, Dock.Top);
        dock.Children.Add(head);

        var foot = new StackPanel { Spacing = 8, Margin = new Thickness(12, 8, 12, 14) };
        ToolTip.SetTip(_rescan, "Read every drive again (F5).");
        _rescan.Click += async (_, _) => await LoadAsync();
        foot.Children.Add(_rescan);
        var copy = new Button { Content = "Copy report", HorizontalAlignment = HorizontalAlignment.Stretch };
        ToolTip.SetTip(copy, "Copy every drive's verdict, numbers and SMART attributes as text (for a ticket or a forum post).");
        copy.Click += async (_, _) =>
        {
            if (Clipboard is { } cb && _disks.Count > 0)
            {
                await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(cb, Report.Text(_disks, Elevated));
                _status.Text = "Report copied.";
            }
        };
        foot.Children.Add(copy);
        var save = new Button { Content = "Save report…", HorizontalAlignment = HorizontalAlignment.Stretch };
        save.Click += async (_, _) => await SaveReportAsync();
        foot.Children.Add(save);
        if (!Elevated)
        {
            var admin = new Button { Content = "Restart as administrator", Classes = { "primary" }, HorizontalAlignment = HorizontalAlignment.Stretch };
            ToolTip.SetTip(admin, "Read the error counters and SATA SMART attributes too. Windows asks first.");
            admin.Click += (_, _) => RestartElevated();
            foot.Children.Add(admin);
        }

        var feedback = new Button { Content = "Send feedback", Classes = { "ghost" }, HorizontalAlignment = HorizontalAlignment.Stretch };
        ToolTip.SetTip(feedback, "Report a problem, ask a question or suggest an idea. You get a ticket to follow.");
        feedback.Click += (_, _) => Feedback.Show(this);
        foot.Children.Add(feedback);
        DockPanel.SetDock(foot, Dock.Bottom);
        dock.Children.Add(foot);

        var label = new TextBlock { Text = "DRIVES", Classes = { "label" }, Margin = new Thickness(16, 0, 16, 8) };
        DockPanel.SetDock(label, Dock.Top);
        dock.Children.Add(label);
        dock.Children.Add(new ScrollViewer { Content = _driveList, Padding = new Thickness(12, 0, 12, 8) });
        return new Border { BorderBrush = Brush("#1B2030"), BorderThickness = new Thickness(0, 0, 1, 0), Child = dock };
    }

    private void RestartElevated()
    {
        SingleInstance.Release();
        var why = Elevation.RestartElevated();
        if (why is null)
        {
            Close();
            return;
        }

        SingleInstance.Claim(SingleInstance.Name(Program.AppId), []);
        ShowNotice(why == "cancelled" ? "The Windows prompt was cancelled; still running without administrator rights." : $"Couldn't restart as administrator: {why}");
    }

    public void ShowNotice(string text, string? action = null, Action? act = null)
    {
        _noticeText.Text = text;
        _noticeAction.Content = action;
        _noticeAction.IsVisible = action is not null;
        _noticeDo = act;
        _notice.IsVisible = true;
    }

    private async Task LoadAsync()
    {
        if (_busy || !_live) return;
        _busy = true;
        _rescan.IsEnabled = false;
        _progress.IsVisible = true;
        _status.Text = "Reading your drives…";
        var sw = Stopwatch.StartNew();
        try
        {
            var disks = await Task.Run(Scanner.Scan);
            SetDisks(disks);
            _status.Text = $"{disks.Count} drive{(disks.Count == 1 ? "" : "s")} read in {sw.Elapsed.TotalSeconds:0.0} s, {DateTime.Now:HH:mm}." + (Elevated ? "" : "  Some details need administrator rights.");
        }
        catch (Exception ex)
        {
            _status.Text = "Couldn't read the drives: " + ex.Message;
        }
        finally
        {
            _busy = false;
            _rescan.IsEnabled = true;
            _progress.IsVisible = false;
        }
    }

    public void SetDisks(List<DiskInfo> disks)
    {
        var keep = Selected?.Number;
        _disks = disks;
        _driveList.Children.Clear();
        _driveCards.Clear();
        for (var i = 0; i < disks.Count; i++)
        {
            var card = DriveCard(disks[i], i);
            _driveCards[i] = card;
            _driveList.Children.Add(card);
        }

        if (disks.Count == 0)
        {
            _detail.Content = Placeholder("No drives found. Windows didn't list any physical drives.");
            return;
        }

        var again = keep is { } k ? disks.FindIndex(d => d.Number == k) : -1;
        // Start on the drive that needs attention most.
        Select(again >= 0 ? again : disks.IndexOf(disks.OrderBy(d => d.Verdict switch { Verdict.Bad => 0, Verdict.Caution => 1, Verdict.Unknown => 3, _ => 2 }).ThenBy(d => d.Number).First()));
        if (_status.Text is null or "" or "Reading your drives…")
            _status.Text = $"{disks.Count} drive{(disks.Count == 1 ? "" : "s")}.";
    }

    public static IBrush VerdictBrush(Verdict v) => v switch
    {
        Verdict.Good => Good,
        Verdict.Caution => Warn,
        Verdict.Bad => Bad,
        _ => Muted,
    };

    private static string VerdictClass(Verdict v) => v switch
    {
        Verdict.Good => "good",
        Verdict.Caution => "warn",
        Verdict.Bad => "bad",
        _ => "info",
    };

    private Border DriveCard(DiskInfo d, int index)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto") };
        var dot = new Ellipse { Width = 10, Height = 10, Fill = VerdictBrush(d.Verdict), Margin = new Thickness(0, 5, 10, 0), VerticalAlignment = VerticalAlignment.Top };
        if (d.Verdict is Verdict.Bad or Verdict.Caution) dot.Classes.Add("pulse");
        Grid.SetRowSpan(dot, 3);
        g.Children.Add(dot);
        var title = new TextBlock { Text = d.Model.Length > 0 ? d.Model : "Unknown drive", FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(title, 1);
        g.Children.Add(title);
        var sub = new TextBlock { Text = $"Disk {d.Number}  ·  {Report.Size(d.Size)}  ·  {string.Join(" ", new[] { d.Media, d.Bus }.Where(x => x.Length > 0))}", Classes = { "muted" }, FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) };
        Grid.SetColumn(sub, 1);
        Grid.SetRow(sub, 1);
        g.Children.Add(sub);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 7, 0, 0) };
        row.Children.Add(Pill(Health.Word(d.Verdict), VerdictClass(d.Verdict)));
        if (d.TemperatureC is { } t) row.Children.Add(Pill($"{t} °C", t >= (d.Media == "HDD" ? Health.HddHot : Health.SsdHot) ? "warn" : null));
        if (d.PercentUsed is { } u) row.Children.Add(Pill($"{u} % used", null));
        else if (d.LifeLeft is { } l) row.Children.Add(Pill($"{l} % life", null));
        Grid.SetColumn(row, 1);
        Grid.SetRow(row, 2);
        g.Children.Add(row);

        var card = new Border { Classes = { "card" }, Padding = new Thickness(12, 10), CornerRadius = new CornerRadius(10), Child = g, Cursor = new Cursor(StandardCursorType.Hand) };
        card.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(card).Properties.IsLeftButtonPressed) Select(index);
        };
        return card;
    }

    private static Border Pill(string text, string? cls)
    {
        var b = new Border { Classes = { "pill" }, Child = new TextBlock { Text = text } };
        if (cls is not null) b.Classes.Add(cls);
        return b;
    }

    public void Select(int index)
    {
        if (index < 0 || index >= _disks.Count) return;
        _selected = index;
        foreach (var (i, c) in _driveCards)
        {
            c.BorderBrush = i == index ? Brush("#19F58C") : null;
            c.Background = i == index ? Brush("#14211E") : null;
        }

        _detail.Content = Details(_disks[index]);
        _scroll?.ScrollToHome();
    }

    /// <summary>Scrolls the drive's page to its end (the attribute table), for the screenshots.</summary>
    public void ScrollToEnd()
    {
        _scroll?.UpdateLayout();
        _scroll?.ScrollToEnd();
    }

    private static Control Placeholder(string text) => new TextBlock
    {
        Text = text, Classes = { "muted" }, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(30, 80, 30, 30), TextAlignment = TextAlignment.Center,
    };

    // ---------- Drive details ----------

    private Control Details(DiskInfo d)
    {
        var page = new StackPanel { Spacing = 14 };
        page.Children.Add(VerdictCard(d));
        page.Children.Add(Tiles(d));
        if (d.Volumes.Count > 0) page.Children.Add(VolumesCard(d));
        if (d.Nvme is not null) page.Children.Add(NvmeCard(d.Nvme));
        if (d.Smart.Count > 0) page.Children.Add(SmartCard(d));
        if (d.ReadErrorsTotal.HasValue || d.WriteErrorsTotal.HasValue) page.Children.Add(CountersCard(d));
        page.Children.Add(AboutCard(d));
        return page;
    }

    private static TextBlock Label(string text) => new() { Text = text, Classes = { "label" }, Margin = new Thickness(0, 0, 0, 8) };

    private Control VerdictCard(DiskInfo d)
    {
        var brush = VerdictBrush(d.Verdict);
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };

        var left = new StackPanel { Width = 190, Margin = new Thickness(0, 0, 22, 0) };
        left.Children.Add(new TextBlock { Text = "HEALTH", Classes = { "label" } });
        var colour = ((ISolidColorBrush)brush).Color;
        left.Children.Add(new TextBlock
        {
            Text = Health.Word(d.Verdict), FontSize = 40, FontWeight = FontWeight.Bold, Foreground = brush,
            Effect = new DropShadowEffect { BlurRadius = 18, OffsetX = 0, OffsetY = 0, Color = Color.FromArgb(0x90, colour.R, colour.G, colour.B) },
        });
        var life = d.PercentUsed is { } u ? Math.Max(0, 100 - u) : d.LifeLeft;
        if (life is { } lf)
        {
            left.Children.Add(new TextBlock { Text = $"{lf} % life left", Classes = { "muted" }, Margin = new Thickness(0, 2, 0, 6) });
            left.Children.Add(new ProgressBar { Value = lf, Maximum = 100, Foreground = lf <= 10 ? Bad : lf <= 30 ? Warn : Good, Height = 6 });
        }

        g.Children.Add(left);

        var right = new StackPanel { Spacing = 4 };
        right.Children.Add(new TextBlock { Text = d.Title, FontSize = 20, FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap });
        var facts = new[] { d.Media, d.Bus, d.Size > 0 ? Report.Size(d.Size) : "", d.SpindleRpm is { } rpm ? $"{rpm:N0} rpm" : "", d.Firmware.Length > 0 ? "firmware " + d.Firmware : "", d.Serial.Length > 0 ? "serial " + d.Serial : "" };
        right.Children.Add(new TextBlock { Text = string.Join("  ·  ", facts.Where(x => x.Length > 0)), Classes = { "muted" }, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });

        right.Children.Add(new TextBlock { Text = "WHY", Classes = { "label" }, Margin = new Thickness(0, 4, 0, 2) });
        foreach (var f in d.Findings)
            right.Children.Add(Bullet(f.Text, f.Level switch { Level.Bad => Bad, Level.Caution => Warn, Level.Note => Info, _ => d.Verdict == Verdict.Unknown ? Muted : Good }));
        right.Children.Add(new TextBlock { Text = "WHAT TO DO", Classes = { "label" }, Margin = new Thickness(0, 10, 0, 2) });
        foreach (var a in d.Advice)
            right.Children.Add(Bullet(a, d.Verdict switch { Verdict.Bad => Bad, Verdict.Caution => Warn, _ => Info }, "→"));
        if (d.NeedsAdmin.Count > 0)
        {
            right.Children.Add(new TextBlock { Text = "NEEDS ADMINISTRATOR RIGHTS", Classes = { "label" }, Margin = new Thickness(0, 10, 0, 2) });
            foreach (var n in d.NeedsAdmin)
                right.Children.Add(Bullet(n + " (not read)", Muted, "–"));
        }

        Grid.SetColumn(right, 1);
        g.Children.Add(right);
        var card = new Border { Classes = { "card" }, Child = g };
        if (d.Verdict is Verdict.Bad or Verdict.Caution)
            card.BorderBrush = d.Verdict == Verdict.Bad ? Brush("#7A2A2E") : Brush("#7A5A1A");
        return card;
    }

    private static Control Bullet(string text, IBrush brush, string? glyph = null)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("18,*"), Margin = new Thickness(0, 1, 0, 1) };
        if (glyph is null)
            g.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = brush, VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(1, 7, 0, 0) });
        else
            g.Children.Add(new TextBlock { Text = glyph, Foreground = brush, FontSize = 13, VerticalAlignment = VerticalAlignment.Top });
        var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        Grid.SetColumn(t, 1);
        g.Children.Add(t);
        return g;
    }

    private Control Tiles(DiskInfo d)
    {
        var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
        void Tile(string label, string value, string? sub, IBrush? colour = null, string? tip = null)
        {
            var s = new StackPanel { Spacing = 2 };
            s.Children.Add(new TextBlock { Text = label.ToUpperInvariant(), Classes = { "label" } });
            s.Children.Add(new TextBlock { Text = value, FontSize = 22, FontWeight = FontWeight.Bold, Foreground = colour ?? TextB });
            if (sub is not null) s.Children.Add(new TextBlock { Text = sub, Classes = { "muted" }, FontSize = 11.5 });
            var b = new Border { Classes = { "card" }, Padding = new Thickness(14, 10), Width = 172, Margin = new Thickness(0, 0, 10, 10), Child = s };
            if (tip is not null) ToolTip.SetTip(b, tip);
            wrap.Children.Add(b);
        }

        if (d.TemperatureC is { } t)
        {
            var hot = d.WarnTempC ?? (d.Media == "HDD" ? Health.HddHot : Health.SsdHot);
            Tile("Temperature", $"{t} °C", d.TemperatureMaxC is { } mx ? $"highest {mx} °C" : $"limit about {hot} °C", t >= hot ? Warn : Good);
        }

        if (d.PowerOnHours is { } h)
            Tile("Powered on", $"{h:N0} h", h >= 48 ? (h / 24.0 / 365.25 >= 1 ? $"{h / 24.0 / 365.25:0.#} years" : $"{h / 24.0:0} days") : null);
        if (d.PowerCycles is { } pc)
            Tile("Power cycles", pc.ToString("N0"), "times switched on");
        if (d.PercentUsed is { } used)
            Tile("Life used", $"{used} %", "of rated endurance", used >= 90 ? (used >= 100 ? Bad : Warn) : null, "How much of the write endurance the maker rates the drive for is used up.");
        else if (d.LifeLeft is { } left)
            Tile("Life left", $"{left} %", "from the SSD's own counter", left <= 10 ? Warn : null);
        if (d.Nvme is { } n)
        {
            Tile("Available spare", $"{n.AvailableSpare} %", $"safe level {n.SpareThreshold} %", n.AvailableSpare <= n.SpareThreshold ? Bad : n.AvailableSpare <= n.SpareThreshold + 10 ? Warn : null,
                "Spare flash the drive uses to replace worn-out blocks.");
            Tile("Media errors", n.MediaErrors.ToString("N0"), "data it couldn't read back", n.MediaErrors > 0 ? Warn : null);
            Tile("Data written", Report.Size(n.BytesWritten), $"read {Report.Size(n.BytesRead)}");
        }

        if (d.Smart.Count > 0)
        {
            long C(byte id) => Smart.Find(d.Smart, id) is { } a ? Smart.Count(a) : -1;
            void Count(string label, byte id, string sub)
            {
                var c = C(id);
                if (c >= 0) Tile(label, c.ToString("N0"), sub, c > 0 ? Warn : null, Smart.Names[id].Meaning);
            }

            Count("Reallocated", 0x05, "sectors swapped out");
            Count("Pending", 0xC5, "sectors waiting");
            Count("Uncorrectable", 0xC6, "sectors");
            if (C(0xC7) is var crc and >= 0) Tile("Cable errors", crc.ToString("N0"), "CRC (cable, not drive)", crc > 0 ? Info : null, Smart.Names[0xC7].Meaning);
        }

        return wrap;
    }

    private Control VolumesCard(DiskInfo d)
    {
        var s = new StackPanel { Spacing = 10 };
        s.Children.Add(Label("VOLUMES ON THIS DRIVE"));
        foreach (var v in d.Volumes)
        {
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("150,*,220") };
            var name = new StackPanel();
            name.Children.Add(new TextBlock { Text = v.Name, FontWeight = FontWeight.SemiBold });
            name.Children.Add(new TextBlock { Text = string.Join("  ·  ", new[] { v.Label, v.FileSystem }.Where(x => x.Length > 0)), Classes = { "muted" }, FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis });
            g.Children.Add(name);
            var full = v.UsedFraction;
            var bar = new ProgressBar { Value = full * 100, Maximum = 100, Height = 8, VerticalAlignment = VerticalAlignment.Center, Foreground = full >= 0.95 ? Bad : full >= 0.85 ? Warn : Info, Margin = new Thickness(0, 0, 16, 0) };
            Grid.SetColumn(bar, 1);
            g.Children.Add(bar);
            var free = new TextBlock { Text = $"{Report.Space(v.Free)} free of {Report.Space(v.Size)}", VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, Foreground = full >= 0.95 ? Bad : TextB };
            Grid.SetColumn(free, 2);
            g.Children.Add(free);
            s.Children.Add(g);
        }

        if (d.Volumes.Any(v => v.Size > 0 && v.UsedFraction >= 0.9))
            s.Children.Add(new TextBlock { Text = "A nearly full volume slows Windows down and leaves no room for updates. Free some space or move files elsewhere.", Classes = { "muted" }, TextWrapping = TextWrapping.Wrap });
        return new Border { Classes = { "card" }, Child = s };
    }

    private static Grid Table(string columns) => new() { ColumnDefinitions = new ColumnDefinitions(columns) };

    private static void Cell(Grid g, int row, int col, string text, IBrush? fg = null, bool mono = false, bool right = false, string? tip = null, bool bold = false, bool wrap = false)
    {
        while (g.RowDefinitions.Count <= row) g.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        var t = new TextBlock
        {
            Text = text, Foreground = fg ?? TextB, Margin = new Thickness(0, 3, 12, 3), TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis, TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            HorizontalAlignment = right ? HorizontalAlignment.Right : HorizontalAlignment.Left, FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
        };
        if (mono)
        {
            t.FontFamily = Mono;
            t.FontSize = 12;
        }

        if (tip is not null) ToolTip.SetTip(t, tip);
        Grid.SetRow(t, row);
        Grid.SetColumn(t, col);
        g.Children.Add(t);
    }

    private static void Header(Grid g, params string[] names)
    {
        for (var i = 0; i < names.Length; i++)
        {
            while (g.RowDefinitions.Count < 1) g.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var t = new TextBlock { Text = names[i], Classes = { "label" }, Margin = new Thickness(0, 0, 12, 6), HorizontalAlignment = i >= 2 && i <= 4 && names.Length == 7 ? HorizontalAlignment.Right : HorizontalAlignment.Left };
            Grid.SetColumn(t, i);
            g.Children.Add(t);
        }
    }

    private Control NvmeCard(NvmeHealth n)
    {
        var s = new StackPanel();
        s.Children.Add(Label("NVME HEALTH LOG"));
        var g = Table("260,160,*");
        var r = 0;
        void Row(string name, string value, string meaning, IBrush? fg = null)
        {
            Cell(g, r, 0, name, bold: true);
            Cell(g, r, 1, value, fg, mono: true);
            Cell(g, r, 2, meaning, Muted, wrap: true);
            r++;
        }

        Row("Critical warning", n.CriticalWarning == 0 ? "None" : $"0x{n.CriticalWarning:X2}", n.CriticalWarning == 0 ? "The drive reports no critical problems." : string.Join(" ", Smart.CriticalWarnings(n.CriticalWarning).Select(f => f.Text)), n.CriticalWarning == 0 ? Good : Bad);
        Row("Composite temperature", $"{n.TemperatureC} °C", n.Sensors.Count > 0 ? "Sensors: " + string.Join(", ", n.Sensors.Select(x => x + " °C")) : "The controller's overall temperature.");
        Row("Available spare", $"{n.AvailableSpare} %", "Spare flash left for replacing worn-out blocks.", n.AvailableSpare <= n.SpareThreshold ? Bad : null);
        Row("Available spare threshold", $"{n.SpareThreshold} %", "Below this the drive raises a critical warning.");
        Row("Percentage used", $"{n.PercentUsed} %", "Rated write endurance used. 100 % means the rated life is used up.", n.PercentUsed >= 90 ? Warn : null);
        Row("Data units written", Report.Size(n.BytesWritten), $"{n.DataUnitsWritten:N0} units of 512,000 bytes.");
        Row("Data units read", Report.Size(n.BytesRead), $"{n.DataUnitsRead:N0} units of 512,000 bytes.");
        Row("Host write commands", n.HostWrites.ToString("N0"), "Write commands from the PC.");
        Row("Host read commands", n.HostReads.ToString("N0"), "Read commands from the PC.");
        Row("Controller busy time", $"{n.BusyMinutes:N0} min", "Time spent working on commands.");
        Row("Power cycles", n.PowerCycles.ToString("N0"), "Times the drive was switched on.");
        Row("Power-on hours", $"{n.PowerOnHours:N0} h", "Total hours powered on.");
        Row("Unsafe shutdowns", n.UnsafeShutdowns.ToString("N0"), "Power cut without a clean shutdown.");
        Row("Media and data integrity errors", n.MediaErrors.ToString("N0"), "Data the drive could not read back correctly. Should be 0.", n.MediaErrors > 0 ? Warn : Good);
        Row("Error log entries", n.ErrorLogEntries.ToString("N0"), "Errors logged by the controller (often harmless unsupported commands).");
        Row("Warning temperature time", $"{n.WarningTempMinutes:N0} min", "Time spent above the warning temperature.", n.WarningTempMinutes > 0 ? Warn : null);
        Row("Critical temperature time", $"{n.CriticalTempMinutes:N0} min", "Time spent above the critical temperature.", n.CriticalTempMinutes > 0 ? Warn : null);
        s.Children.Add(g);
        return new Border { Classes = { "card" }, Child = s };
    }

    private Control SmartCard(DiskInfo d)
    {
        var s = new StackPanel();
        s.Children.Add(Label("SMART ATTRIBUTES"));
        var g = Table("40,*,70,70,70,140,90");
        Header(g, "ID", "ATTRIBUTE", "CURRENT", "WORST", "LIMIT", "RAW", "STATUS");
        var r = 1;
        foreach (var a in d.Smart)
        {
            var fg = a.Status switch { Level.Bad => Bad, Level.Caution => Warn, Level.Note => Info, _ => (IBrush?)null };
            Cell(g, r, 0, a.Hex, Muted, mono: true);
            Cell(g, r, 1, a.Name, fg, tip: a.Meaning, bold: a.Status >= Level.Caution);
            Cell(g, r, 2, a.Current.ToString(), mono: true, right: true);
            Cell(g, r, 3, a.Worst.ToString(), mono: true, right: true);
            Cell(g, r, 4, a.Threshold < 0 ? "–" : a.Threshold.ToString(), Muted, mono: true, right: true, tip: a.Threshold < 0 ? "Thresholds need administrator rights." : null);
            Cell(g, r, 5, a.Display, fg, mono: true);
            Cell(g, r, 6, a.Status switch { Level.Bad => "Failed", Level.Caution => "Caution", Level.Note => "Note", _ => "OK" }, fg ?? Good);
            r++;
        }

        s.Children.Add(g);
        s.Children.Add(new TextBlock
        {
            Text = "Current and worst are the drive's own 1–253 scores (higher is better); an attribute fails when current drops to its limit. Raw is the actual count. Hover a name for what it means.",
            Classes = { "muted" }, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0),
        });
        return new Border { Classes = { "card" }, Child = s };
    }

    private Control CountersCard(DiskInfo d)
    {
        var s = new StackPanel();
        s.Children.Add(Label("WINDOWS ERROR COUNTERS"));
        var g = Table("260,160,*");
        var r = 0;
        void Row(string name, long? total, long? unc)
        {
            if (!total.HasValue && !unc.HasValue) return;
            Cell(g, r, 0, name, bold: true);
            Cell(g, r, 1, $"{total ?? 0:N0}", mono: true);
            Cell(g, r, 2, $"{unc ?? 0:N0} uncorrected", unc > 0 ? Warn : Muted);
            r++;
        }

        Row("Read errors", d.ReadErrorsTotal, d.ReadErrorsUncorrected);
        Row("Write errors", d.WriteErrorsTotal, d.WriteErrorsUncorrected);
        if (d.LoadUnloadCycles is { } lu)
        {
            Cell(g, r, 0, "Load/unload cycles", bold: true);
            Cell(g, r, 1, lu.ToString("N0"), mono: true);
            r++;
        }

        s.Children.Add(g);
        return new Border { Classes = { "card" }, Child = s };
    }

    private static Control AboutCard(DiskInfo d)
    {
        var s = new StackPanel { Spacing = 2 };
        s.Children.Add(new TextBlock { Text = "Read from: " + (d.Sources.Count > 0 ? string.Join(", ", d.Sources.Distinct()) : "nothing could be read"), Classes = { "muted" }, FontSize = 11.5, TextWrapping = TextWrapping.Wrap });
        if (d.OperationalStatus.Count > 0 || d.WindowsHealth.Length > 0)
            s.Children.Add(new TextBlock { Text = $"Windows says: {(d.WindowsHealth.Length > 0 ? d.WindowsHealth : "unknown")}{(d.OperationalStatus.Count > 0 ? ", " + string.Join(", ", d.OperationalStatus) : "")}", Classes = { "muted" }, FontSize = 11.5 });
        return new Border { Padding = new Thickness(4, 0, 4, 8), Child = s };
    }

    // ---------- Report ----------

    private async Task SaveReportAsync()
    {
        if (_disks.Count == 0) return;
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save report",
                SuggestedFileName = $"disk-health-{DateTime.Now:yyyyMMdd-HHmm}.txt",
                FileTypeChoices = [new FilePickerFileType("Text") { Patterns = ["*.txt"] }],
            });
            if (file?.TryGetLocalPath() is not { } path) return;
            await File.WriteAllTextAsync(path, Report.Text(_disks, Elevated));
            _status.Text = "Report saved to " + path;
        }
        catch (Exception ex)
        {
            ShowNotice("Couldn't save the report: " + ex.Message);
        }
    }
}
