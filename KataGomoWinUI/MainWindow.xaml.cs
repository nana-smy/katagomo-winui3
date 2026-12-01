using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace KataGomoWinUI;

public sealed partial class MainWindow : Window
{
    private const string Letters = "ABCDEFGHJKLMNOPQRST";

    private readonly GtpEngine _engine = new();
    private readonly ObservableCollection<string> _moveItems = new();

    private Board _board = new(15);
    private RuleKind _rule = RuleKind.Freestyle;
    private int _human = 1;          // 1 黑, 2 白, 0 双 AI
    private int _perMoveMs = 3000;
    private bool _busy;
    private bool _over;
    private string _result = "";

    private double _cell, _ox, _oy;

    public MainWindow()
    {
        InitializeComponent();
        MoveList.ItemsSource = _moveItems;

        _engine.NoteChanged += n => DispatcherQueue.TryEnqueue(() => EngineText.Text = n);

        Root.Loaded += async (_, _) =>
        {
            Redraw();
            Status();
            await StartEngineAsync();
            Status();
        };
    }

    private async Task StartEngineAsync()
    {
        await _engine.StartAsync(_board.Size, _rule);
        await _engine.NewGameAsync(_board.Size, _rule);
    }

    private void NewGame_Click(object sender, RoutedEventArgs e)
    {
        _ = ShowNewGameDialogAsync();
    }

    private async Task ShowNewGameDialogAsync()
    {
        var sizeBox = new ComboBox { MinWidth = 200, Header = "棋盘" };
        for (int n = 10; n <= 22; n++)
        {
            sizeBox.Items.Add(new ComboBoxItem { Content = n + " 路", Tag = n });
        }
        sizeBox.SelectedIndex = _board.Size - 10;

        var ruleBox = new ComboBox { MinWidth = 200, Header = "规则" };
        ruleBox.Items.Add(new ComboBoxItem { Content = "无禁手（自由规则）", Tag = 0 });
        ruleBox.Items.Add(new ComboBoxItem { Content = "六不胜（连六不算赢）", Tag = 1 });
        ruleBox.Items.Add(new ComboBoxItem { Content = "有禁手（黑方三三 / 四四 / 长连判负）", Tag = 2 });
        ruleBox.SelectedIndex = (int)_rule;

        var sideBox = new ComboBox { MinWidth = 200, Header = "你执" };
        sideBox.Items.Add(new ComboBoxItem { Content = "黑（先行）", Tag = 1 });
        sideBox.Items.Add(new ComboBoxItem { Content = "白（后行）", Tag = 2 });
        sideBox.Items.Add(new ComboBoxItem { Content = "双 AI 对下", Tag = 0 });
        sideBox.SelectedIndex = _human == 1 ? 0 : _human == 2 ? 1 : 2;

        var timeBox = new ComboBox { MinWidth = 200, Header = "每步限时" };
        foreach (var ms in new[] { 1000, 3000, 5000, 10000 })
        {
            timeBox.Items.Add(new ComboBoxItem { Content = (ms / 1000) + " 秒", Tag = ms });
        }
        timeBox.SelectedIndex = Array.IndexOf(new[] { 1000, 3000, 5000, 10000 }, _perMoveMs) is var i && i >= 0 ? i : 1;

        var panel = new StackPanel { Spacing = 12, MinWidth = 300 };
        panel.Children.Add(sizeBox);
        panel.Children.Add(ruleBox);
        panel.Children.Add(sideBox);
        panel.Children.Add(timeBox);

        var dlg = new ContentDialog
        {
            Title = "新局",
            PrimaryButtonText = "开始",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            Content = panel,
            XamlRoot = Root.XamlRoot,
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        int size = (int)((ComboBoxItem)sizeBox.SelectedItem).Tag;
        _rule = (RuleKind)(int)((ComboBoxItem)ruleBox.SelectedItem).Tag;
        _human = (int)((ComboBoxItem)sideBox.SelectedItem).Tag;
        _perMoveMs = (int)((ComboBoxItem)timeBox.SelectedItem).Tag;

        _board = new Board(size);
        _moveItems.Clear();
        _over = false;
        _result = "";

        await StartEngineAsync();
        Redraw();
        Status();

        if (_human != 1) await AiMoveAsync();
    }

    private void Undo_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_board.History.Count == 0) return;
        _board.Undo();
        _ = _engine.CmdAsync("undo");
        while (_board.History.Count > 0 && _human != 0 && _board.History[^1].Side != _human)
        {
            _board.Undo();
            _ = _engine.CmdAsync("undo");
        }
        _over = false;
        _result = "";
        RebuildMoveList();
        Redraw();
        Status();
    }

    private void Resign_Click(object sender, RoutedEventArgs e)
    {
        if (_over) return;
        _over = true;
        _result = "你认输了";
        Status();
    }

    private async void Ai_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _over) return;
        await AiMoveAsync();
    }

    private async void Board_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_busy || _over) return;
        var n = _board.Size;
        if (_cell <= 0) return;
        var p = e.GetCurrentPoint(BoardHost).Position;
        int x = (int)Math.Round((p.X - _ox) / _cell);
        int y = (int)Math.Round((p.Y - _oy) / _cell);
        if (x < 0 || y < 0 || x >= n || y >= n) return;
        if (_board.Cells[y, x] != 0) return;

        int side = _board.History.Count % 2 == 0 ? 1 : 2;
        if (_human != 0 && side != _human) return;

        if (_rule == RuleKind.Renju && side == 1 && _board.IsForbidden(x, y))
        {
            Status("禁手点，换个地方");
            return;
        }

        _board.Place(x, y, side);
        AddMoveItem(side, x, y);
        await _engine.CmdAsync("play " + (side == 1 ? "black " : "white ") + GtpPoint(x, y));

        if (CheckEnd(x, y, side)) return;
        Redraw();
        Status();

        if (_human == 1) await AiMoveAsync();
    }

    private async Task AiMoveAsync()
    {
        if (_busy || _over) return;
        if (_board.History.Count >= _board.Size * _board.Size) return;

        _busy = true;
        Status();
        try
        {
            await _engine.CmdAsync($"time_settings 0 {Math.Max(1, _perMoveMs / 1000)} 0");
            int side = NextSide();
            var rep = await _engine.CmdAsync("genmove " + (side == 1 ? "b" : "w"), _perMoveMs * 4 + 120_000);
            if (rep.StartsWith("?"))
            {
                Status("引擎这一步没给出着法：" + rep);
                return;
            }
            var pt = ParseGtpPoint(rep);
            if (pt == null)
            {
                Status("引擎返回了 pass 或无法解析的着法：" + rep);
                return;
            }
            if (!_board.Place(pt.Value.x, pt.Value.y, side)) return;
            AddMoveItem(side, pt.Value.x, pt.Value.y);
            if (!CheckEnd(pt.Value.x, pt.Value.y, side))
            {
                Redraw();
                Status();
            }
        }
        finally
        {
            _busy = false;
        }
    }

    private int NextSide() => _board.History.Count % 2 == 0 ? 1 : 2;

    private string GtpPoint(int x, int y) => Letters[x] + (y + 1).ToString();

    private (int x, int y)? ParseGtpPoint(string s)
    {
        s = s.Trim().ToUpperInvariant();
        if (s.Length < 2) return null;
        int idx = Letters.IndexOf(s[0]);
        if (idx < 0) return null;
        if (!int.TryParse(s[1..].Trim(), out var row)) return null;
        var y = row - 1;
        if (y < 0 || y >= _board.Size) return null;
        return (idx, y);
    }

    private bool CheckEnd(int x, int y, int side)
    {
        if (!_board.IsWin(x, y, side, _rule)) return false;
        _over = true;
        _result = side == 1 ? "黑胜" : "白胜";
        if (_human != 0) _result += side == _human ? "（你赢了）" : "（你输了）";
        Redraw();
        Status();
        return true;
    }

    private void AddMoveItem(int side, int x, int y)
    {
        int no = _board.History.Count;
        _moveItems.Add($"{no}. {Letters[x]}{y + 1} {(side == 1 ? "●" : "○")}");
    }

    private void RebuildMoveList()
    {
        _moveItems.Clear();
        for (int i = 0; i < _board.History.Count; i++)
        {
            var m = _board.History[i];
            _moveItems.Add($"{i + 1}. {Letters[m.X]}{m.Y + 1} {(m.Side == 1 ? "●" : "○")}");
        }
    }

    private void Status(string? flash = null)
    {
        if (_over)
        {
            TurnText.Text = "对局结束";
            StatusText.Text = _result;
            return;
        }
        var side = NextSide();
        var mine = _human != 0 && side == _human;
        TurnText.Text = _busy ? "电脑思考中…" : (mine ? "轮到你落子" : (_human == 0 ? "AI 对局中" : "等电脑落子"));
        StatusText.Text = flash
            ?? $"{(_rule == RuleKind.Freestyle ? "无禁手" : _rule == RuleKind.Standard ? "六不胜" : "有禁手")} · "
               + $"{_board.Size} 路 · 第 {_board.History.Count} 手";
        ClockText.Text = $"每步 {_perMoveMs / 1000.0:0.0}s" + (mine ? " · 你的回合" : "");
    }

    private void BoardHost_SizeChanged(object sender, SizeChangedEventArgs e) => Redraw();

    private static Brush WoodBrush()
    {
        var b = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(1, 1) };
        b.GradientStops.Add(new GradientStop { Offset = 0.0, Color = Color.FromArgb(255, 233, 195, 148) });
        b.GradientStops.Add(new GradientStop { Offset = 0.45, Color = Color.FromArgb(255, 216, 174, 120) });
        b.GradientStops.Add(new GradientStop { Offset = 1.0, Color = Color.FromArgb(255, 199, 155, 100) });
        return b;
    }

    private static Brush StoneBrush(int side)
    {
        var b = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0.2, 0.1), EndPoint = new Windows.Foundation.Point(0.9, 1.0) };
        if (side == 1)
        {
            b.GradientStops.Add(new GradientStop { Offset = 0, Color = Color.FromArgb(255, 60, 63, 70) });
            b.GradientStops.Add(new GradientStop { Offset = 0.45, Color = Color.FromArgb(255, 28, 30, 34) });
            b.GradientStops.Add(new GradientStop { Offset = 1, Color = Color.FromArgb(255, 10, 11, 13) });
        }
        else
        {
            b.GradientStops.Add(new GradientStop { Offset = 0, Color = Color.FromArgb(255, 255, 255, 255) });
            b.GradientStops.Add(new GradientStop { Offset = 0.5, Color = Color.FromArgb(255, 246, 247, 250) });
            b.GradientStops.Add(new GradientStop { Offset = 1, Color = Color.FromArgb(255, 214, 219, 228) });
        }
        return b;
    }

    private void Redraw()
    {
        BoardHost.Children.Clear();
        double w = BoardHost.ActualWidth, h = BoardHost.ActualHeight;
        if (w < 80 || h < 80) return;

        int n = _board.Size;
        _cell = Math.Min(w / (n + 2.6), h / (n + 2.6));
        double boardSide = _cell * (n - 1);
        _ox = (w - boardSide) / 2;
        _oy = (h - boardSide) / 2;

        var wood = new Rectangle
        {
            Width = boardSide + _cell * 2.2,
            Height = boardSide + _cell * 2.2,
            RadiusX = 10,
            RadiusY = 10,
            Fill = WoodBrush(),
        };
        Canvas.SetLeft(wood, _ox - _cell * 1.1);
        Canvas.SetTop(wood, _oy - _cell * 1.1);
        BoardHost.Children.Add(wood);

        var gridBrush = new SolidColorBrush(Color.FromArgb(150, 90, 60, 30));
        for (int i = 0; i < n; i++)
        {
            double px = _ox + i * _cell;
            double py = _oy + i * _cell;
            BoardHost.Children.Add(MakeLine(px, _oy, px, _oy + boardSide, gridBrush));
            BoardHost.Children.Add(MakeLine(_ox, py, _ox + boardSide, py, gridBrush));
        }

        var stars = new List<(int, int)>();
        if (n >= 19) { stars.AddRange(new[] { (3, 3), (9, 3), (15, 3), (3, 9), (9, 9), (15, 9), (3, 15), (9, 15), (15, 15) }); }
        else if (n >= 15) { stars.AddRange(new[] { (3, 3), (11, 3), (7, 7), (3, 11), (11, 11) }); }
        else { stars.Add((n / 2, n / 2)); }

        foreach (var (sx, sy) in stars)
        {
            if (sx >= n || sy >= n) continue;
            var dot = new Ellipse { Width = _cell * 0.16, Height = _cell * 0.16, Fill = new SolidColorBrush(Color.FromArgb(160, 80, 52, 24)) };
            Canvas.SetLeft(dot, _ox + sx * _cell - _cell * 0.08);
            Canvas.SetTop(dot, _oy + sy * _cell - _cell * 0.08);
            BoardHost.Children.Add(dot);
        }

        double fs = Math.Max(9, _cell * 0.42);
        for (int i = 0; i < n; i++)
        {
            var t = new TextBlock { Text = Letters[i].ToString(), FontSize = fs, Foreground = new SolidColorBrush(Color.FromArgb(220, 84, 56, 26)) };
            t.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(t, _ox + i * _cell - t.DesiredSize.Width / 2);
            Canvas.SetTop(t, _oy - _cell * 1.0 - t.DesiredSize.Height / 2 + _cell * 0.35);
            BoardHost.Children.Add(t);

            var r = new TextBlock { Text = (i + 1).ToString(), FontSize = fs, Foreground = new SolidColorBrush(Color.FromArgb(220, 84, 56, 26)) };
            r.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(r, _ox - _cell * 1.0 - r.DesiredSize.Width / 2 + _cell * 0.3);
            Canvas.SetTop(r, _oy + i * _cell - r.DesiredSize.Height / 2);
            BoardHost.Children.Add(r);
        }

        double d = _cell * 0.94;
        for (int y = 0; y < n; y++)
        {
            for (int x = 0; x < n; x++)
            {
                int side = _board.Cells[y, x];
                if (side == 0) continue;
                BoardHost.Children.Add(MakeStone(x, y, side, d));
            }
        }

        if (_board.Last is { } lastMove)
        {
            var ring = new Ellipse
            {
                Width = d * 1.06,
                Height = d * 1.06,
                Stroke = new SolidColorBrush(Color.FromArgb(255, 255, 198, 92)),
                StrokeThickness = Math.Max(1.5, _cell * 0.045),
            };
            Canvas.SetLeft(ring, _ox + lastMove.X * _cell - d * 0.53);
            Canvas.SetTop(ring, _oy + lastMove.Y * _cell - d * 0.53);
            BoardHost.Children.Add(ring);
        }
    }

    private Line MakeLine(double x1, double y1, double x2, double y2, Brush stroke)
    {
        return new Line { X1 = x1, Y1 = y1, X2 = x2, Y2 = y2, Stroke = stroke, StrokeThickness = 1 };
    }

    private Ellipse MakeStone(int x, int y, int side, double d)
    {
        var e = new Ellipse { Width = d, Height = d, Fill = StoneBrush(side) };
        Canvas.SetLeft(e, _ox + x * _cell - d / 2);
        Canvas.SetTop(e, _oy + y * _cell - d / 2);
        return e;
    }
}
