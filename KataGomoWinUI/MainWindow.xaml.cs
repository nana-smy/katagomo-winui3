using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace KataGomoWinUI;

public sealed partial class MainWindow : Window
{
    private const string Letters = "ABCDEFGHJKLMNOPQRST";

    private readonly GtpEngine _engine = new();
    private readonly ObservableCollection<string> _moveItems = new();

    private Board _board = new(15);
    private RuleKind _rule = RuleKind.Freestyle;
    private int _human = 1;
    private int _perMoveMs = 3000;
    private bool _busy;
    private bool _over;
    private string _result = "";

    private double _cell, _ox, _oy;
    private int _bmpW, _bmpH;

    public MainWindow()
    {
        InitializeComponent();
        MoveList.ItemsSource = _moveItems;

        _engine.NoteChanged += n => DispatcherQueue.TryEnqueue(() =>
        {
            EngineText.Text = n;
            EngineDot.Fill = n.StartsWith("引擎就绪")
                ? (Brush)Application.Current.Resources["SystemFillColorSuccessBrush"]
                : (Brush)Application.Current.Resources["SystemFillColorCautionBrush"];
        });

        Root.Loaded += async (_, _) =>
        {
            Redraw();
            UpdateStatus();
            await StartEngineAsync();
            UpdateStatus();
        };

        Closed += (_, _) => _engine.Stop();
    }

    private async Task StartEngineAsync()
    {
        await _engine.StartAsync(_board.Size, _rule);
        await _engine.NewGameAsync(_board.Size, _rule);
    }

    private void NewGame_Click(object sender, RoutedEventArgs e) => _ = ShowNewGameDialogAsync();

    private async Task ShowNewGameDialogAsync()
    {
        var sizeBox = new ComboBox { MinWidth = 220, Header = "棋盘" };
        for (int n = 10; n <= 22; n++)
            sizeBox.Items.Add(new ComboBoxItem { Content = $"{n} 路", Tag = n });
        sizeBox.SelectedIndex = _board.Size - 10;

        var ruleBox = new ComboBox { MinWidth = 220, Header = "规则" };
        ruleBox.Items.Add(new ComboBoxItem { Content = "无禁手", Tag = 0 });
        ruleBox.Items.Add(new ComboBoxItem { Content = "六不胜", Tag = 1 });
        ruleBox.Items.Add(new ComboBoxItem { Content = "有禁手", Tag = 2 });
        ruleBox.SelectedIndex = (int)_rule;

        var sideBox = new ComboBox { MinWidth = 220, Header = "你执" };
        sideBox.Items.Add(new ComboBoxItem { Content = "黑（先行）", Tag = 1 });
        sideBox.Items.Add(new ComboBoxItem { Content = "白（后行）", Tag = 2 });
        sideBox.Items.Add(new ComboBoxItem { Content = "双 AI 对下", Tag = 0 });
        sideBox.SelectedIndex = _human == 1 ? 0 : _human == 2 ? 1 : 2;

        var timeBox = new ComboBox { MinWidth = 220, Header = "每步限时" };
        foreach (var ms in new[] { 1000, 3000, 5000, 10000 })
            timeBox.Items.Add(new ComboBoxItem { Content = $"{ms / 1000} 秒", Tag = ms });
        timeBox.SelectedIndex = _perMoveMs switch { 1000 => 0, 5000 => 2, 10000 => 3, _ => 1 };

        var panel = new StackPanel
        {
            Spacing = 14,
            MinWidth = 320,
            Children = { sizeBox, ruleBox, sideBox, timeBox },
        };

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

        _board = new Board((int)((ComboBoxItem)sizeBox.SelectedItem).Tag);
        _rule = (RuleKind)(int)((ComboBoxItem)ruleBox.SelectedItem).Tag;
        _human = (int)((ComboBoxItem)sideBox.SelectedItem).Tag;
        _perMoveMs = (int)((ComboBoxItem)timeBox.SelectedItem).Tag;

        _moveItems.Clear();
        _over = false;
        _result = "";

        await StartEngineAsync();
        Redraw();
        UpdateStatus();

        if (_human != 1) await AiMoveAsync();
    }

    private void Undo_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _board.History.Count == 0) return;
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
        UpdateStatus();
    }

    private void Resign_Click(object sender, RoutedEventArgs e)
    {
        if (_over) return;
        _over = true;
        _result = "你认输了";
        UpdateStatus();
    }

    private async void Ai_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _over) return;
        await AiMoveAsync();
    }

    private async void Board_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_busy || _over || _cell <= 0) return;
        var p = e.GetCurrentPoint(BoardImage).Position;
        int x = (int)Math.Round((p.X - _ox) / _cell);
        int y = (int)Math.Round((p.Y - _oy) / _cell);
        if (x < 0 || y < 0 || x >= _board.Size || y >= _board.Size) return;
        if (_board.Cells[y, x] != 0) return;

        int side = NextSide();
        if (_human != 0 && side != _human) return;

        if (_rule == RuleKind.Renju && side == 1 && _board.IsForbidden(x, y))
        {
            Flash("禁手点，换个地方");
            return;
        }

        _board.Place(x, y, side);
        AddMoveItem(side, x, y);
        await _engine.CmdAsync("play " + (side == 1 ? "black " : "white ") + GtpPoint(x, y));
        if (CheckEnd(x, y, side)) return;

        Redraw();
        UpdateStatus();
        if (_human != 0) await AiMoveAsync();
    }

    private async Task AiMoveAsync()
    {
        if (_busy || _over) return;
        _busy = true;
        UpdateStatus();
        try
        {
            await _engine.CmdAsync($"time_settings 0 {Math.Max(1, _perMoveMs / 1000)} 0");
            int side = NextSide();
            var rep = await _engine.CmdAsync("genmove " + (side == 1 ? "b" : "w"), _perMoveMs * 4 + 120_000);
            if (rep.StartsWith("?")) { Flash("引擎没有应答：" + rep); return; }
            var pt = ParseGtpPoint(rep);
            if (pt == null) { Flash("引擎返回 " + rep); return; }
            if (!_board.Place(pt.Value.x, pt.Value.y, side)) return;
            AddMoveItem(side, pt.Value.x, pt.Value.y);
            if (!CheckEnd(pt.Value.x, pt.Value.y, side))
            {
                Redraw();
                UpdateStatus();
            }
        }
        finally
        {
            _busy = false;
            UpdateStatus();
        }
    }

    private int NextSide() => _board.History.Count % 2 == 0 ? 1 : 2;

    private string GtpPoint(int x, int y) => Letters[x] + (y + 1);

    private (int x, int y)? ParseGtpPoint(string s)
    {
        s = s.Trim().ToUpperInvariant();
        if (s.Length < 2) return null;
        int idx = Letters.IndexOf(s[0]);
        if (idx < 0 || !int.TryParse(s[1..], out var row)) return null;
        int y = row - 1;
        return y < 0 || y >= _board.Size ? null : (idx, y);
    }

    private bool CheckEnd(int x, int y, int side)
    {
        if (!_board.IsWin(x, y, side, _rule)) return false;
        _over = true;
        _result = side == 1 ? "黑胜" : "白胜";
        if (_human != 0) _result += side == _human ? " · 你赢了" : " · 你输了";
        Redraw();
        UpdateStatus();
        return true;
    }

    private void UpdateStatus()
    {
        if (_over)
        {
            TurnText.Text = "对局结束";
            StatusPill.Text = _result;
            ThinkBar.Visibility = Visibility.Collapsed;
            return;
        }
        int side = NextSide();
        bool mine = _human != 0 && side == _human;
        TurnText.Text = _busy ? "电脑思考中…" : mine ? "轮到你落子" : _human == 0 ? "AI 对局" : "等电脑落子";
        RuleText.Text = $"{RuleName(_rule)} · {_board.Size} 路 · 第 {_board.History.Count} 手 · 每步 {_perMoveMs / 1000.0:0.0}s";
        StatusPill.Text = _busy ? "思考中" : mine ? "你的回合" : "进行中";
        ThinkBar.Visibility = _busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string RuleName(RuleKind r) => r switch
    {
        RuleKind.Standard => "六不胜",
        RuleKind.Renju => "有禁手",
        _ => "无禁手",
    };

    private void Flash(string msg)
    {
        StatusPill.Text = msg;
        Task.Delay(2200).ContinueWith(_ => DispatcherQueue.TryEnqueue(UpdateStatus));
    }

    private void BoardImage_SizeChanged(object sender, SizeChangedEventArgs e) => Redraw();

    private void Redraw()
    {
        double w = BoardImage.ActualWidth, h = BoardImage.ActualHeight;
        if (w < 80 || h < 80) return;
        double scale = BoardImage.XamlRoot?.RasterizationScale ?? 1.0;
        int pw = (int)Math.Round(w * scale), ph = (int)Math.Round(h * scale);

        var last = _board.Last;
        var bmp = BoardRenderer.Render(_board, pw, ph, out _cell, out _ox, out _oy,
            last?.X ?? -1, last?.Y ?? -1);
        _cell /= scale; _ox /= scale; _oy /= scale;
        BoardImage.Source = bmp;
        _bmpW = pw; _bmpH = ph;
    }

    private void AddMoveItem(int side, int x, int y)
    {
        int no = _board.History.Count;
        _moveItems.Add($"{no}. {Letters[x]}{y + 1}  {(side == 1 ? "●" : "○")}");
    }

    private void RebuildMoveList()
    {
        _moveItems.Clear();
        for (int i = 0; i < _board.History.Count; i++)
        {
            var m = _board.History[i];
            _moveItems.Add($"{i + 1}. {Letters[m.X]}{m.Y + 1}  {(m.Side == 1 ? "●" : "○")}");
        }
    }
}
