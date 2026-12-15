using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Security.Cryptography;
using System.Runtime.InteropServices.WindowsRuntime;

namespace KataGomoWinUI;

// ---------- 持久化 ----------

public class Settings
{
    public int Rot { get; set; }
    public bool Flip { get; set; }
    public bool ShowCoord { get; set; } = true;
    public bool ShowNum { get; set; } = true;
    public bool ShowForb { get; set; } = true;
    public bool Dark { get; set; }
    public int PerMoveMs { get; set; } = 3000;
    public int TotalMs { get; set; }
    public int Human { get; set; } = 1;
    public EngineCfg Engine { get; set; } = new();
}

public class BookEntry { public int X, Y, Wins, Loss; }
public class RecordRec
{
    public int Id { get; set; }
    public string Title { get; set; } = "";
    public long Saved { get; set; }
    public int Size { get; set; }
    public int Rule { get; set; }
    public int Human { get; set; }
    public string Result { get; set; } = "";
    public List<MoveRec> Moves { get; set; } = new();
}

public class HashRec
{
    public int Size { get; set; }
    public int Rule { get; set; }
    public List<MoveRec> Moves { get; set; } = new();
    public string Result { get; set; } = "";
    public string Hash { get; set; } = "";
}

public sealed partial class MainWindow : Window
{
    private readonly GtpEngine _engine = new();   // 专职走子：只跑 clear_board / play / genmove
    private readonly GtpEngine _ana = new();      // 专职分析：只跑 kata-analyze，独立进程独立通道
    private readonly Dictionary<int, double> _wrByPly = new();   // 每手的黑方胜率，画曲线用
    private readonly Dictionary<int, int> _wrVisits = new();     // 该手胜率背后的搜索访问数（可信度）
    private readonly Game _game = new();
    private readonly ObservableCollection<string> _moveItems = new();
    private readonly ObservableCollection<string> _candItems = new();
    private readonly ObservableCollection<string> _solveItems = new();
    private readonly ObservableCollection<string> _recordItems = new();
    private readonly HashSet<(int, int)> _blocked = new();
    private List<(int, int)> _forbidden = new();
    private List<SolverStep> _solveLines = new();
    private (int x, int y)? _balancePt;

    private Settings _settings = LoadSettings();
    private Dictionary<string, List<BookEntry>> _book = LoadBook();
    private List<RecordRec> _records = LoadRecords();

    private bool _busy, _anaOn = false, _anaRunning, _syncing, _rendering, _renderDirty;
    private readonly SemaphoreSlim _anaGate = new(1, 1);   // 分析引擎串行闸：实时分析 / 逐手记录 二选一
    private string _anaPosKey = "";
    private int _renderVersion;
    private long _lastAnaUi;
    private int _mode;                       // 0 落子 1 摆黑 2 摆白 3 清除 4 屏蔽
    private (int x, int y)? _hover;
    private double _cell, _ox, _oy;
    private string _lastAiText = "";

    /// <summary>实测每秒访问数（走一步后用真实耗时/访问数更新）。核显上 b18c384 大约 60。</summary>
    private double _visitsPerSec = 60;
    private static string DataDir => AppContext.BaseDirectory;

    public MainWindow()
    {
        InitializeComponent();
        MoveList.ItemsSource = _moveItems;
        CandList.ItemsSource = _candItems;
        SolveList.ItemsSource = _solveItems;
        RecordList.ItemsSource = _recordItems;

        _game.PerMoveMs = _settings.PerMoveMs;
        _game.TotalMs = _settings.TotalMs;
        _game.Human = _settings.Human;
        _engine.Cfg = _settings.Engine;
        // 分析引擎单独一份配置：少线程、小缓存，尽量减少和走子引擎抢核显
        _ana.Cfg = new EngineCfg { Threads = 8, CachePow = 20, Batch = 8, MaxVisits = 0, Style = _settings.Engine.Style };
        ThreadsBox.Value = _engine.Cfg.Threads;
        CachePowBox.Value = _engine.Cfg.CachePow;
        BatchBox.Value = _engine.Cfg.Batch;
        MaxVisitsBox.Value = _engine.Cfg.MaxVisits;
        StyleBox.SelectedIndex = _engine.Cfg.Style == "solid" ? 0 : _engine.Cfg.Style == "sharp" ? 2 : 1;
        PerMoveBox.SelectedIndex = _settings.PerMoveMs switch
        {
            1000 => 0, 5000 => 2, 8000 => 3, 10000 => 4, 15000 => 5, 20000 => 6, _ => 1
        };
        TotalBox.SelectedIndex = _settings.TotalMs switch { 600_000 => 1, 1_200_000 => 2, 1_800_000 => 3, _ => 0 };
        ShowCoordSw.IsOn = _settings.ShowCoord;
        ShowNumSw.IsOn = _settings.ShowNum;
        ShowForbSw.IsOn = _settings.ShowForb;
        ThemeSw.IsOn = _settings.Dark;
        FlipBtn.IsChecked = _settings.Flip;
        Root.RequestedTheme = _settings.Dark ? ElementTheme.Dark : ElementTheme.Light;

        SetWinrateUi(50, false);
        ResizeToWorkArea();
        _engine.NoteChanged += n => DispatcherQueue.TryEnqueue(() => { EngineText.Text = n; });
        _engine.AnalysisChanged += () => DispatcherQueue.TryEnqueue(UpdateAnalysisUi);
        _ana.AnalysisChanged += () => DispatcherQueue.TryEnqueue(UpdateAnalysisUi);

        Root.Loaded += async (_, _) =>
        {
            App.Log("window loaded, board card " + BoardCard.ActualWidth + "x" + BoardCard.ActualHeight);
            DispatcherQueue.TryEnqueue(() => Redraw());
            RefreshAll(false);
            await StartEngineAsync();
            if (_game.Human != 1 && !_game.Over) await AiMoveAsync();
            if (_anaOn) _ = RunAnalysisAsync();
        };
        Closed += (_, _) => { SaveSettings(); _engine.Stop(); _ana.Stop(); };
    }

    // ---------- 引擎 ----------

    private async Task StartEngineAsync()
    {
        await _engine.StartAsync(_game.Size, _game.Rule);
        EngineText.Text = _engine.Note;
        _anaPosKey = "";                       // 就绪后重新分析当前局面
        _ = StartAnaEngineAsync();             // 分析引擎后台起，不拖慢首手
    }

    private async Task StartAnaEngineAsync()
    {
        try
        {
            await _ana.StartAsync(_game.Size, _game.Rule);
            _anaPosKey = "";
            if (_anaOn && !_busy && !_game.Over) _ = RunAnalysisAsync();
        }
        catch { }
    }

    // ---------- 新局 ----------

    private void DrawerGame_Click(object sender, RoutedEventArgs e) => OpenDrawer("对局设置", DrawerGamePanel);
    private void DrawerEngine_Click(object sender, RoutedEventArgs e) => OpenDrawer("引擎设置", DrawerEnginePanel);
    private void DrawerSolve_Click(object sender, RoutedEventArgs e) => OpenDrawer("算杀", DrawerSolvePanel);
    private void DrawerLib_Click(object sender, RoutedEventArgs e) => OpenDrawer("库", DrawerLibPanel);

    private void OpenDrawer(string title, FrameworkElement panel)
    {
        DrawerTitle.Text = title;
        DrawerGamePanel.Visibility = panel == DrawerGamePanel ? Visibility.Visible : Visibility.Collapsed;
        DrawerEnginePanel.Visibility = panel == DrawerEnginePanel ? Visibility.Visible : Visibility.Collapsed;
        DrawerSolvePanel.Visibility = panel == DrawerSolvePanel ? Visibility.Visible : Visibility.Collapsed;
        DrawerLibPanel.Visibility = panel == DrawerLibPanel ? Visibility.Visible : Visibility.Collapsed;
        DrawerHost.Visibility = Visibility.Visible;
    }

    private void DrawerClose_Click(object sender, RoutedEventArgs e) => DrawerHost.Visibility = Visibility.Collapsed;
    private void DrawerMask_Pressed(object sender, PointerRoutedEventArgs e) => DrawerHost.Visibility = Visibility.Collapsed;

    private void NewGame_Click(object sender, RoutedEventArgs e) => _ = ShowNewGameDialogAsync();

    private async Task ShowNewGameDialogAsync()
    {
        if (_busy) return;
        var sizeBox = new ComboBox { MinWidth = 220, Header = "棋盘" };
        for (int n = 10; n <= 22; n++) sizeBox.Items.Add(new ComboBoxItem { Content = $"{n} 路", Tag = n });
        sizeBox.SelectedIndex = _game.Size - 10;

        var ruleBox = new ComboBox { MinWidth = 220, Header = "规则" };
        ruleBox.Items.Add(new ComboBoxItem { Content = "自由规则（长连也算赢）", Tag = 0 });
        ruleBox.Items.Add(new ComboBoxItem { Content = "标准规则（黑长连禁手）", Tag = 1 });
        ruleBox.Items.Add(new ComboBoxItem { Content = "连珠规则（三三 / 四四 / 长连禁手）", Tag = 2 });
        ruleBox.Items.Add(new ComboBoxItem { Content = "卡罗规则（六子以上不算赢）", Tag = 3 });
        ruleBox.SelectedIndex = (int)_game.Rule;

        var sideBox = new ComboBox { MinWidth = 220, Header = "你执" };
        sideBox.Items.Add(new ComboBoxItem { Content = "黑（先行）", Tag = 1 });
        sideBox.Items.Add(new ComboBoxItem { Content = "白（后行）", Tag = 2 });
        sideBox.Items.Add(new ComboBoxItem { Content = "双 AI 对下", Tag = 0 });
        sideBox.SelectedIndex = _game.Human == 1 ? 0 : _game.Human == 2 ? 1 : 2;

        var panel = new StackPanel { Spacing = 14, MinWidth = 320, Children = { sizeBox, ruleBox, sideBox } };
        var dlg = new ContentDialog
        {
            Title = "新局", PrimaryButtonText = "开始", CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary, Content = panel, XamlRoot = Root.XamlRoot,
        };
        // 默认的 ContentDialog 用半透明亚克力底色，棋盘格线会透过来
        try
        {
            dlg.Background = new SolidColorBrush(_settings.Dark
                ? Windows.UI.Color.FromArgb(255, 34, 36, 40)
                : Windows.UI.Color.FromArgb(255, 249, 249, 250));
        }
        catch { }
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        await _ana.StopAnalysisAsync();
        _anaPosKey = "";
        _wrByPly.Clear();
        _wrVisits.Clear();
        DrawWrChart();
        _game.Reset((int)((ComboBoxItem)sizeBox.SelectedItem).Tag, (RuleKind)(int)((ComboBoxItem)ruleBox.SelectedItem).Tag,
            (int)((ComboBoxItem)sideBox.SelectedItem).Tag, _settings.PerMoveMs, _settings.TotalMs);
        _game.BlackLeft = _game.WhiteLeft = _settings.TotalMs;
        _blocked.Clear(); _solveLines.Clear(); _balancePt = null; _solveItems.Clear();
        SolveText.Text = "尚未搜索";
        _mode = 0; ModeButtons.SelectedIndex = 0;
        // 尺寸/规则不变时复用已在跑的引擎，避免每开一局都重新加载网络
        _anaPosKey = "";
        ResetAnalysisPanel();
        RefreshAll();
        await StartEngineAsync();
        if (_game.Human != 1) await AiMoveAsync();
    }

    /// <summary>
    /// 开新局 / 换规则时把右侧分析面板清干净。以前只清了曲线数据，
    /// 标题、胜率条、候选列表、“AI 上一步 3.0 秒 · 189 访问”还挂着上一局的数值。
    /// </summary>
    private void ResetAnalysisPanel()
    {
        _candItems.Clear();
        _lastAiText = "";
        SetWinrateUi(50, false);
        AnaHead.Text = "黑胜率 — · 访问 —";
        DrawWrChart();
        Redraw();
    }

    /// <summary>终局后立刻停掉分析：不然核显会被一个已经没有意义的局面继续占着。</summary>
    private async Task StopAnalysisOnEndAsync()
    {
        try { await _ana.StopAnalysisAsync(); } catch { }
        _candItems.Clear();
        DispatcherQueue.TryEnqueue(Redraw);
    }

    // ---------- 落子 / AI ----------

    private (int x, int y)? PointFromScreen(double sx, double sy)
    {
        if (_cell <= 0) return null;
        int dx = (int)Math.Round((sx - _ox) / _cell), dy = (int)Math.Round((sy - _oy) / _cell);
        int n = _game.Size;
        if (dx < 0 || dy < 0 || dx >= n || dy >= n) return null;
        var (x, y) = BoardRenderer.FromDisplay(dx, dy, n, _settings.Rot, _settings.Flip);
        return (x, y);
    }

    private async void Board_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(BoardImage).Position;
        var pt = PointFromScreen(p.X, p.Y);
        if (pt == null) return;
        int x = pt.Value.x, y = pt.Value.y;
        // 复盘时盘面必须是“看到的那一手”，不能用整盘的最终局面：
        // 否则回退到第 0 手也会被后面的子挡住（点了没反应），禁手点也会按错局面算。
        var board = _game.BuildBoard(_game.Ply);

        if (_mode == 4)
        {
            if (!_blocked.Remove((x, y))) _blocked.Add((x, y));
            Redraw();
            return;
        }
        if (_mode is 1 or 2 or 3)
        {
            if (_busy) return;
            _game.Editing = true;
            _game.Edit(x, y, _mode == 1 ? 1 : _mode == 2 ? 2 : 0);
            RefreshAll();
            return;
        }

        bool reviewing = _game.Ply < _game.Moves.Count;
        if (_busy) return;
        if (_game.Over && !reviewing) { Flash("对局已结束；先点“上一步”回到历史再落子"); return; }
        int side = _game.Side;
        if (_game.Human != 0 && side != _game.Human) { Flash("还没轮到你"); return; }
        if (reviewing)
        {
            _game.Moves.RemoveRange(_game.Ply, _game.Moves.Count - _game.Ply);
            PruneWrAfter(_game.Ply);
            if (_game.Over) { _game.Result = ""; _solveLines.Clear(); _balancePt = null; }
        }
        if ((_game.Rule == RuleKind.Renju || _game.Rule == RuleKind.Standard) && side == 1 && board.Forbidden(x, y, _game.Rule).forbidden)
        { Flash("禁手点：" + board.Forbidden(x, y, _game.Rule).why); return; }
        if (board.At(x, y) != 0) return;

        var err = _game.Apply(x, y);
        if (err != null) { Flash(err); return; }
        RecordBookResult();
        _ = RecordPlyAsync(_game.Moves.Count);
        RefreshAll();
        if (_game.Over) _ = StopAnalysisOnEndAsync();
        if (!_game.Over && _game.Human != 0) await AiMoveAsync();
    }

    private void Board_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(BoardImage).Position;
        var pt = PointFromScreen(p.X, p.Y);
        bool changed = (pt == null) != (_hover == null) || (pt != null && _hover != null && pt.Value != _hover.Value);
        _hover = pt;
        if (changed) Redraw();
    }

    private void Board_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_hover != null) { _hover = null; Redraw(); }
    }

    private async Task AiMoveAsync()
    {
        if (_busy || _game.Over) { App.Log($"[aimove] skipped busy={_busy} over={_game.Over}"); Flash("上一步还没走完"); return; }
        _busy = true;
        var swAll = Stopwatch.StartNew();
        App.Log("[aimove] begin");
        UpdateStatus();
        try
        {
            if (!_engine.Running)
            {
                _ = StartEngineAsync();
                Flash("引擎还在初始化，就绪后再点一次 AI 走");
                return;
            }
            // 关键：走子前必须把 kata-analyze 彻底停掉。分析在跑时它自己会不断输出
            // info 行，并且被打断时也会吐一个 "=" 空响应，这个空响应会被下一条 play
            // 当成自己的应答，导致 play 失败（illegal）检测失灵 —— 引擎局面悄悄少子，
            // AI 就像“看不见活三”一样乱下。
            await _ana.StopAnalysisAsync();
            await Task.Delay(20);   // 让 analyze 的收尾输出排空，随后由 CmdAsync 丢弃
            int countAtStart = _game.Moves.Count;
            var tPos = Stopwatch.StartNew();
            // 每步全量重摆：宁可多几十毫秒，也保证引擎局面与屏幕完全一致
            await _engine.PositionAsync(_game.Size, _game.Moves);
            long posMs = tPos.ElapsedMilliseconds;
            App.Log($"[aimove] positioned {posMs}ms");
            int side = _game.Side;
            var sw = Stopwatch.StartNew();
            var rep = await _engine.GenMoveAsync(side, _settings.PerMoveMs / 1000.0);
            App.Log($"[aimove] engine {_game.Moves.Count} stones, genmove {sw.ElapsedMilliseconds}ms '{rep}'");
            if (rep.StartsWith("?")) { Flash("引擎没有应答：" + rep); return; }
            var pt = GtpEngine.ParseGtpPoint(rep, _game.Size);
            if (pt == null)
            {
                // 应答解析不出来时重来一手，别把整盘棋卡死在“等电脑落子”
                App.Log($"[aimove] 解析失败 rep='{rep}'，重试一次");
                rep = await _engine.GenMoveAsync(side, _settings.PerMoveMs / 1000.0);
                pt = GtpEngine.ParseGtpPoint(rep, _game.Size);
                App.Log($"[aimove] 重试应答 '{rep}'");
            }
            if (pt == null) { Flash("引擎返回 " + rep); return; }
            int x = pt.Value.x, y = pt.Value.y;
            if (_blocked.Contains((x, y)))
            {
                await _ana.StartAnalysisAsync(120);
                await Task.Delay(800);
                await _ana.StopAnalysisAsync();
                foreach (var mv in _ana.Ana.Moves)
                {
                    var q = GtpEngine.ParseGtpPoint(mv.Move, _game.Size);
                    if (q != null && !_blocked.Contains(q.Value) && _game.BuildBoard(_game.Moves.Count).At(q.Value.x, q.Value.y) == 0)
                    { x = q.Value.x; y = q.Value.y; break; }
                }
            }
            if (_game.Moves.Count != countAtStart) return;
            long ms = sw.ElapsedMilliseconds;
            App.Log($"timing pos={posMs}ms gen={ms}ms moves={_game.Moves.Count} total={swAll.ElapsedMilliseconds}ms v64");
            int plyBefore = _game.Moves.Count;
            var genEval = _engine.LastGenEval;
            var err = _game.Apply(x, y);
            if (err != null) return;
            _engine.NotePlayed(x, y, _game.Size);   // genmove 已改变引擎局面，缓存同步
            _ = RecordPlyAsync(_game.Moves.Count);
            _game.Moves[^1].Ms = ms;

            // 这一手的胜率直接取引擎自己决策时的估值：行棋方视角，转成黑方视角存进曲线。
            // 以前这里读 _ana.Ana（分析引擎上一次的残留值），所以画出来的胜率跟棋局完全对不上。
            if (genEval is { } ge && ge.Winrate > 0)
            {
                double bwr = side == 1 ? ge.Winrate : 1 - ge.Winrate;
                bwr = Math.Clamp(bwr, 0, 1);
                _wrByPly[plyBefore] = bwr;
                _wrVisits[plyBefore] = ge.Visits;
                App.Log($"[wr] ply{plyBefore} black {bwr * 100:0.0}% (visits {ge.Visits})");
                if (!_anaOn)
                {
                    SetWinrateUi(bwr * 100, true);
                    AnaHead.Text = $"胜率 {bwr * 100:0.0}% · 引擎搜索 · 访问 {ge.Visits:N0}";
                    DispatcherQueue.TryEnqueue(DrawWrChart);
                }
            }
            string vis = genEval is { } gv && gv.Visits > 0 ? gv.Visits.ToString("N0") : "?";
            App.Log($"aimove {ms} ms, visits {vis}, perMove {_settings.PerMoveMs} ms");
            if (ms > 300 && genEval is { } gvv && gvv.Visits > 0 && gvv.Visits < GtpEngine.VisitSaneCap)
            {
                _visitsPerSec = gvv.Visits * 1000.0 / ms;
                if (_visitsPerSec < 1) _visitsPerSec = 60;
                SearchRateText.Text = $"本机约 {_visitsPerSec:0} 访问/秒：每步 {_settings.PerMoveMs / 1000.0:0.#} 秒 ≈ {_settings.PerMoveMs / 1000.0 * _visitsPerSec:0} 访问";
            }
            _lastAiText = genEval is { } gA && gA.Visits > 0
                ? $"AI 上一步 {ms / 1000.0:0.0} 秒 · {gA.Visits:N0} 访问"
                : $"AI 上一步 {ms / 1000.0:0.0} 秒";
            DispatcherQueue.TryEnqueue(UpdateStatus);
            if (_game.TotalMs > 0)
            {
                if (side == 1) _game.BlackLeft -= ms; else _game.WhiteLeft -= ms;
                // 结果串记“超时的那一方”：黑方超时就是 B-timeout（=白超时胜）。
                if (_game.BlackLeft <= 0) _game.Result = "B-timeout";
                if (_game.WhiteLeft <= 0) _game.Result = "W-timeout";
            }
            RecordBookResult();
            var swRef = Stopwatch.StartNew();
            RefreshAll(false);
            App.Log($"[aimove] refresh {swRef.ElapsedMilliseconds}ms");
            if (_game.Over) _ = StopAnalysisOnEndAsync();
            if (!_game.Over && _game.Human == 0)
            {
                await Task.Delay(500);
                _busy = false;
                await AiMoveAsync();
                return;
            }
        }
        finally { _busy = false; UpdateStatus(); }
        if (_anaOn && !_game.Over) _ = RunAnalysisAsync();
    }

    private void Ai_Click(object sender, RoutedEventArgs e)
    {
        App.Log($"[click] ai busy={_busy} over={_game.Over}");
        _ = AiMoveAsync();
    }

    private void Undo_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _game.Undo();
        if (_game.Human != 0 && _game.Moves.Count > 0 && _game.Side != _game.Human) _game.Undo();
        _solveLines.Clear(); _balancePt = null;
        RefreshAll();
        _ = ResyncEngineAsync();
    }

    private void Redo_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _game.Redo();
        if (_game.Human != 0 && _game.Side != _game.Human) _game.Redo();
        RefreshAll();
        _ = ResyncEngineAsync();
    }

    private async Task ResyncEngineAsync()
    {
        if (!_engine.Running) return;
        // 只打断正在跑的分析，绝不能把用户的分析开关关掉：
        // 以前这里调 SetAnalysisAsync(false)，一复盘分析就被静默关闭，
        // 胜率条、曲线、目差药丸还挂着上一局的旧数值。
        await _ana.StopAnalysisAsync();
        _anaPosKey = "";
        await _engine.PositionAsync(_game.Size, _game.Moves);
        SyncWrFromHistory(_game.ViewCount);
        if (_anaOn) await RunAnalysisAsync();
    }

    private void Resign_Click(object sender, RoutedEventArgs e)
    {
        if (_game.Over || _busy) return;
        // 认输的是“人”这一方：执黑认输就是黑方认输（结果串是“认输方+reason”）。
        // 以前这里写反了，执黑点认输会显示“黑中盘胜”。
        int loser = _game.Human != 0 ? _game.Human : _game.Side;
        _game.Result = loser == 1 ? "B+resign" : "W+resign";
        RecordBookResult();
        RefreshAll();
        _ = StopAnalysisOnEndAsync();
    }

    private void Draw_Click(object sender, RoutedEventArgs e)
    {
        if (_game.Over || _busy) return;
        _game.Result = "draw";
        RefreshAll();
        _ = StopAnalysisOnEndAsync();
    }

    // ---------- 复盘 ----------

    private void PlySlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_syncing) return;
        int v = (int)Math.Round(e.NewValue);
        if (v == _game.Ply && !_game.Editing) return;
        _game.Ply = v; _game.Editing = false;
        _solveLines.Clear(); _balancePt = null;
        RefreshAll();
        SyncWrFromHistory(v);
        _ = ResyncEngineAsync();
    }

    private void MoveList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MoveList.SelectedIndex < 0 || _syncing) return;
        _game.Ply = MoveList.SelectedIndex + 1;
        UpdateStatus(); Redraw();
    }

    private void PlyPrev_Click(object sender, RoutedEventArgs e) { SetPly(_game.Ply - 1); }
    private void PlyNext_Click(object sender, RoutedEventArgs e) { SetPly(_game.Ply + 1); }
    private void PlyStart_Click(object sender, RoutedEventArgs e) { SetPly(0); }
    private void PlyEnd_Click(object sender, RoutedEventArgs e) { SetPly(_game.Moves.Count); }

    private void SetPly(int v)
    {
        v = Math.Clamp(v, 0, _game.Moves.Count);
        if (v == _game.Ply && !_game.Editing) return;
        _game.Ply = v; _game.Editing = false;
        _solveLines.Clear(); _balancePt = null;
        RefreshAll();
        SyncWrFromHistory(v);
        _ = ResyncEngineAsync();
    }

    /// <summary>复盘到某一手时，把右侧胜率切回那一手的记录值（没记录就显示均势）。</summary>
    private void SyncWrFromHistory(int ply)
    {
        if (_anaOn) return;                    // 实时分析开着时由分析结果覆盖
        if (_wrByPly.TryGetValue(ply, out double v) && ply > 0)
        {
            SetWinrateUi(v, true);
            AnaHead.Text = $"胜率 {v:0.0}% · 复盘第 {ply} 手";
        }
        else
        {
            SetWinrateUi(50, false);
            AnaHead.Text = "黑胜率 — · 访问 —";
        }
    }

    /// <summary>从某手继续时，丢掉后面分支的胜率点。</summary>
    private void PruneWrAfter(int ply)
    {
        foreach (var k in _wrByPly.Keys.Where(k => k > ply).ToList()) _wrByPly.Remove(k);
        foreach (var k in _wrVisits.Keys.Where(k => k > ply).ToList()) _wrVisits.Remove(k);
        DrawWrChart();
    }

    // ---------- 模式 / 执子 / 用时 ----------

    private void ModeButtons_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, ModeButtons)) return;
        _mode = Math.Max(0, ModeButtons.SelectedIndex);
        SetBoardHint(_mode switch
        {
            1 => "摆子模式：点空白处放黑子",
            2 => "摆子模式：点空白处放白子",
            3 => "摆子模式：点棋子移除",
            4 => "屏蔽模式：点棋盘切换屏蔽点",
            _ => "",
        });
    }

    /// <summary>摆子/屏蔽提示写成棋盘下方一整条，不再浮在棋盘图像上叠字。</summary>
    private void SetBoardHint(string? text)
    {
        if (BoardHint == null || BoardHintHost == null) return;
        BoardHint.Text = text ?? "";
        BoardHintHost.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void EditDone_Click(object sender, RoutedEventArgs e)
    {
        _game.Editing = false;
        _game.Ply = _game.Moves.Count;
        _mode = 0; ModeButtons.SelectedIndex = 0;
        RefreshAll();
        _ = ResyncEngineAsync();
        if (_game.Human != 0 && _game.Side != _game.Human) _ = AiMoveAsync();
    }

    private void HumanBlack_Click(object sender, RoutedEventArgs e) => SetHuman(1);
    private void HumanWhite_Click(object sender, RoutedEventArgs e) => SetHuman(2);
    private void HumanBoth_Click(object sender, RoutedEventArgs e) => SetHuman(0);
    private void Swap_Click(object sender, RoutedEventArgs e) => SetHuman(_game.Human == 1 ? 2 : 1);

    private void SetHuman(int h)
    {
        _game.Human = h;
        _settings.Human = h; SaveSettings();
        UpdateStatus();
        if (!_game.Over && !_busy && h != 0 && _game.Side != h && _game.Ply == _game.Moves.Count) _ = AiMoveAsync();
        if (!_game.Over && !_busy && h == 0) _ = AiMoveAsync();
    }

    private bool _ruleSyncing;

    /// <summary>抽屉里换规则：四种规则都从空盘重开一局（规则只在开局时生效）。</summary>
    private void RuleBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_ruleSyncing || RuleBox.SelectedIndex < 0) return;
        if ((int)_game.Rule == RuleBox.SelectedIndex) return;
        _ = ApplyRuleAsync((RuleKind)RuleBox.SelectedIndex);
    }

    private async Task ApplyRuleAsync(RuleKind rule)
    {
        if (_busy) { Flash("AI 正在思考，稍后再换规则"); SyncRuleBox(); return; }
        App.Log($"rule -> {rule}");
        await _ana.StopAnalysisAsync();
        _anaPosKey = "";
        _wrByPly.Clear(); _wrVisits.Clear();
        DrawWrChart();
        _game.Reset(_game.Size, rule, _game.Human, _settings.PerMoveMs, _settings.TotalMs);
        _game.BlackLeft = _game.WhiteLeft = _settings.TotalMs;
        _blocked.Clear(); _solveLines.Clear(); _balancePt = null; _solveItems.Clear();
        SolveText.Text = "尚未搜索";
        _mode = 0; ModeButtons.SelectedIndex = 0;
        ResetAnalysisPanel();
        RefreshAll();
        await StartEngineAsync();
        if (_game.Human != 1) await AiMoveAsync();
    }

    private void SyncRuleBox()
    {
        if (RuleBox == null) return;
        _ruleSyncing = true;
        RuleBox.SelectedIndex = (int)_game.Rule;
        _ruleSyncing = false;
    }

    private void PerMoveBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PerMoveBox.SelectedIndex < 0) return;
        _settings.PerMoveMs = new[] { 1000, 3000, 5000, 8000, 10000, 15000, 20000 }[PerMoveBox.SelectedIndex];
        _game.PerMoveMs = _settings.PerMoveMs; SaveSettings(); UpdateStatus();
    }

    private void TotalBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TotalBox.SelectedIndex < 0) return;
        _settings.TotalMs = new[] { 0, 600_000, 1_200_000, 1_800_000 }[TotalBox.SelectedIndex];
        SaveSettings(); UpdateStatus();
    }

    private void Rotate_Click(object sender, RoutedEventArgs e) { _settings.Rot = (_settings.Rot + 1) % 4; SaveSettings(); Redraw(); }
    private void FlipBtn_Click(object sender, RoutedEventArgs e) { _settings.Flip = FlipBtn.IsChecked == true; SaveSettings(); Redraw(); }

    // ---------- 分析 ----------

    private void AnaToggle_Click(object sender, RoutedEventArgs e)
    {
        _ = SetAnalysisAsync(AnaToggle.IsChecked == true);
    }

    private async Task SetAnalysisAsync(bool on)
    {
        _anaOn = on;
        _syncing = true; AnaToggle.IsChecked = on; _syncing = false;
        if (!on)
        {
            await _ana.StopAnalysisAsync();
            _candItems.Clear();
            AnaHead.Text = "黑胜率 — · 访问 —";
            // 关掉分析后，胜率条 / 曲线 / 药丸要立刻回到“当前这一手”的记录值，不能留旧局面的数
            SyncWrFromHistory(_game.ViewCount);
            DrawWrChart();
            Redraw();
        }
        else await RunAnalysisAsync();
    }

    private async Task RunAnalysisAsync()
    {
        if (!_anaOn || _anaRunning || _busy) return;
        _anaRunning = true;
        await _anaGate.WaitAsync();
        try
        {
            string key = $"{_game.Size}|{_game.ViewCount}|{string.Join(",", _game.Moves.Take(_game.ViewCount).Select(m => m.X + "," + m.Y))}";
            if (_anaPosKey == key && _ana.Running) return;
            if (!_ana.Running) { AnaHead.Text = "分析引擎准备中…"; return; }
            _anaPosKey = key;
            await _ana.StopAnalysisAsync();
            await _ana.PositionAsync(_game.Size, _game.Moves.Take(_game.ViewCount));
            var r = await _ana.StartAnalysisAsync(150);
            App.Log("analysis start -> " + (r.Length == 0 ? "sent" : r));
        }
        finally { _anaGate.Release(); _anaRunning = false; }
    }

    /// <summary>
    /// 逐手胜率记录：实时分析关闭时，用分析引擎对“刚落子后的局面”算一帧，写进曲线。
    /// 做法是让它自己下（kata-genmove_analyze，1 秒预算）—— 这条命令有明确的应答，
    /// 读到的 info 行只可能属于这个局面；以前用 kata-analyze 边跑边取，取到的经常是
    /// 上一个局面的尾巴，曲线和百分比就整片是错的。
    /// </summary>
    private async Task RecordPlyAsync(int ply)
    {
        if (_anaOn || ply <= 0 || !_ana.Running || ply > _game.Moves.Count) return;
        if (_wrByPly.ContainsKey(ply)) return;
        // AI 正在思考（另一个引擎进程在跑 genmove）时不要抢核显，等它走完再补记
        for (int w = 0; w < 300 && _busy; w++) await Task.Delay(100);
        await _anaGate.WaitAsync();
        try
        {
            if (_anaOn || !_ana.Running || ply > _game.Moves.Count) return;
            await _ana.StopAnalysisAsync();
            await _ana.PositionAsync(_game.Size, _game.Moves.Take(ply));
            int side = ply % 2 == 0 ? 1 : 2;          // 该局面轮到谁走
            // 探针必须有时长保险丝：只看时钟的话，ClearClockAsync 刚把时钟放宽到 86400 秒，
            // 一旦 time_settings 没生效，这一步就会跑几十秒、访问数冲到百万级。
            // 加一个访问上限（800 访问在核显上约 1~2 秒），无论时钟怎么变都跑不飞。
            await _ana.SetMaxVisitsAsync(800);
            try { await _ana.GenMoveAsync(side, 1); }
            finally { await _ana.SetMaxVisitsAsync(0); }
            _ana.InvalidatePosition();                // 探针真的挪了引擎局面
            var ge = _ana.LastGenEval;
            if (ge is { } e && e.Winrate > 0)
            {
                double bwr = Math.Clamp(side == 1 ? e.Winrate : 1 - e.Winrate, 0, 1);
                _wrByPly[ply] = bwr;
                _wrVisits[ply] = e.Visits;
                App.Log($"[probe] ply{ply} side{(side == 1 ? "b" : "w")} wr={e.Winrate:0.0000} black={bwr * 100:0.0}% visits={e.Visits}");
            }
            else App.Log($"[probe] ply{ply} 没有取到估值 {(ge == null ? "null" : ge.Value.Winrate.ToString("0.0000"))}");
            await _ana.ClearClockAsync();
        }
        catch { }
        finally { _anaGate.Release(); }
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_anaOn && ply == _game.Moves.Count && _wrByPly.TryGetValue(ply, out double cur))
            {
                _wrVisits.TryGetValue(ply, out int vv);
                SetWinrateUi(cur * 100, true);      // _wrByPly 存的是 0~1，界面要百分比
                AnaHead.Text = $"胜率 {cur * 100:0.0}% · 曲线记录 · 访问 {vv:N0}" + (vv < 120 ? "（估算）" : "");
            }
            DrawWrChart();
        });
    }

    private void UpdateAnalysisUi()
    {
        if (!_anaOn) return;
        long now = DateTime.UtcNow.Ticks;
        if (now - _lastAnaUi < TimeSpan.FromMilliseconds(900).Ticks) return;
        _lastAnaUi = now;
        var a = _ana.Ana;
        int side = _game.ViewCount % 2 == 0 ? 1 : 2;
        double blackWr = side == 1 ? a.Winrate : 1 - a.Winrate;
        // 这个 gomoku 权重的 scoreMean 在五子棋里没有“目”的含义：实测必胜局面 scoreMean
        // 6.6e-12、必败局面 0、均势 0.0166，全是接近 0 的噪声；以前拿它当“目数”显示，
        // 就出现了「黑胜率 0.9% · 黑目数 +0.8」这种自相矛盾。直接不显示。
        AnaHead.Text = $"黑胜率 {blackWr * 100:0.0}% · 访问 {a.Visits}"
                        + (a.Visits < 120 ? "（估算）" : "");
        if (a.Visits >= 120)      // 访问太少时别把噪声写进曲线
        {
            _wrByPly[_game.ViewCount] = blackWr;
            _wrVisits[_game.ViewCount] = a.Visits;
        }
        DrawWrChart();
        SetWinrateUi(blackWr * 100, true);
        _candItems.Clear();
        int ci = 0;
        foreach (var m in a.Moves.Take(12))
        {
            ci++;
            double wr = side == 1 ? m.Winrate : 1 - m.Winrate;
            _candItems.Add($"{ci,2}. {m.Move,-4} 胜率{wr * 100,5:0.0}% 访问{m.Visits,6}  {string.Join(" ", m.PV.Take(8))}");
        }
        Redraw();
    }

    /// <summary>
    /// 默认窗口按屏幕工作区开，占 92%。窗口偏小时右侧分析卡会被压扁（曲线、对分条挤在一起），
    /// 以前只能靠用户自己最大化。
    /// </summary>
    private void ResizeToWorkArea()
    {
        try
        {
            var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(AppWindow.Id,
                Microsoft.UI.Windowing.DisplayAreaFallback.Nearest).WorkArea;
            int w = Math.Max(1280, (int)(area.Width * 0.92));
            int h = Math.Max(820, (int)(area.Height * 0.92));
            if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter p)
            {
                p.Restore();
                AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(
                    area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h));
            }
        }
        catch { }
    }

    private void WrChart_SizeChanged(object sender, SizeChangedEventArgs e) => DrawWrChart();

    /// <summary>胜率曲线：x = 手数，y = 黑方胜率（上高下低），50% 处一条虚线。</summary>
    private void DrawWrChart()
    {
        var c = WrChart;
        if (c == null) return;
        c.Children.Clear();
        double w = c.ActualWidth, h = c.ActualHeight;
        if (w < 40 || h < 24) return;
        // Canvas 默认不裁剪子元素：面板被压扁时，曲线/竖线会画到下面的对分条上（叠字 bug）
        c.Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, w, h) };

        bool dark = _settings.Dark;
        double padT = 10, padB = 10;
        // 15 路自由规则下这版权重几乎全程判“黑方 99%+”，线性刻度画出来就是一条贴着顶边的
        // 直线（以前的“曲线一直平直”）。改成 logit 压缩刻度：50% 仍在正中，两端被放大，
        // 99.0% → 99.9% 这种一分上下的波动才画得出来。
        const double LMax = 6.9;              // ≈ 99.9% / 0.1%
        double L(double pct)
        {
            double p = Math.Clamp(pct, 0.1, 99.9) / 100.0;
            if (p < 0.001) p = 0.001;
            if (p > 0.999) p = 0.999;
            return Math.Log(p / (1 - p));
        }
        double Y(double pct) => padT + (1 - (L(pct) + LMax) / (2 * LMax)) * (h - padT - padB);

        var mid = new SolidColorBrush(Windows.UI.Color.FromArgb(dark ? (byte)70 : (byte)55, 128, 128, 128));
        var curveC = dark ? Windows.UI.Color.FromArgb(255, 242, 242, 242) : Windows.UI.Color.FromArgb(255, 38, 38, 42);
        var curve = new SolidColorBrush(curveC);

        // 50% 均势基线
        c.Children.Add(new Microsoft.UI.Xaml.Shapes.Line
        {
            X1 = 0, X2 = w, Y1 = Y(50), Y2 = Y(50),
            Stroke = mid, StrokeThickness = 1,
            StrokeDashArray = new DoubleCollection { 4, 4 },
        });
        // 90% / 10% 参考线：压缩刻度下这两条线离中线不远，用来判断“优势有多大”
        foreach (double g in new[] { 10.0, 90.0 })
            c.Children.Add(new Microsoft.UI.Xaml.Shapes.Line
            {
                X1 = 0, X2 = w, Y1 = Y(g), Y2 = Y(g),
                Stroke = mid, StrokeThickness = 1, Opacity = 0.5,
                StrokeDashArray = new DoubleCollection { 2, 6 },
            });

        var known = new SortedDictionary<int, double>(_wrByPly);
        // 只画到当前这一手：复盘往回走时，后面的点不能还挂在图上（会显示上一局的走势）
        int maxPly = Math.Max(1, _game.ViewCount);
        int span = Math.Max(10, maxPly);
        double X(int ply) => ply / (double)span * w;

        var pts = new PointCollection();
        double last = 50.0;
        for (int i = 0; i <= maxPly; i++)
        {
            if (known.TryGetValue(i, out double v)) last = v;
            pts.Add(new Point(X(i), Y(last)));

            // 恶手标记：落子方胜率掉 8 个点以上，标一个小红竖线（好手标绿）
            if (i > 0 && known.ContainsKey(i) && known.TryGetValue(i - 1, out double prev))
            {
                double d = (i % 2 == 1) ? v - prev : -(v - prev);   // 当前落子方的视角
                if (Math.Abs(d) >= 8)
                {
                    var col = d < 0 ? Windows.UI.Color.FromArgb(235, 214, 69, 62) : Windows.UI.Color.FromArgb(220, 62, 169, 106);
                    double yy = Y(v);
                    c.Children.Add(new Microsoft.UI.Xaml.Shapes.Line
                    {
                        X1 = X(i), X2 = X(i), Y1 = yy - 2, Y2 = yy + 7,
                        Stroke = new SolidColorBrush(col), StrokeThickness = 2,
                    });
                }
            }
        }
        if (pts.Count >= 2)
            c.Children.Add(new Microsoft.UI.Xaml.Shapes.Polyline
            {
                Stroke = curve, StrokeThickness = 1.6, Points = pts,
                StrokeLineJoin = PenLineJoin.Round,
            });

        // 当前手竖线 + 落点
        int cur = Math.Clamp(_game.ViewCount, 0, span);
        double curVal = known.TryGetValue(cur, out double cv) ? cv : last;
        double xc = X(cur), yc = Y(curVal);
        var orange = new SolidColorBrush(Windows.UI.Color.FromArgb(230, 224, 122, 57));
        c.Children.Add(new Microsoft.UI.Xaml.Shapes.Line
        {
            X1 = xc, X2 = xc, Y1 = 0, Y2 = h, Stroke = orange, StrokeThickness = 1,
        });
        var dot = new Microsoft.UI.Xaml.Shapes.Ellipse
        {
            Width = 6, Height = 6, Fill = new SolidColorBrush(curveC),
            Stroke = new SolidColorBrush(dark ? Windows.UI.Color.FromArgb(255, 30, 30, 34) : Windows.UI.Color.FromArgb(255, 250, 250, 250)),
            StrokeThickness = 1,
        };
        Canvas.SetLeft(dot, xc - 3); Canvas.SetTop(dot, yc - 3);
        c.Children.Add(dot);

        // 这里以前还画一个“目差 +0.8”的药丸，压在曲线上；scoreMean 在五子棋权重下是噪声，
        // 药丸跟着一起去掉。
    }

    /// <summary>右侧黑白胜率对分条 + 数值。</summary>
    private void SetWinrateUi(double blackPct, bool hasData)
    {
        blackPct = Math.Clamp(blackPct, 0, 100);
        double whitePct = 100 - blackPct;
        WrBlackCol.Width = new GridLength(Math.Max(0.001, blackPct), GridUnitType.Star);
        WrWhiteCol.Width = new GridLength(Math.Max(0.001, whitePct), GridUnitType.Star);
        WrBlackPct.Text = hasData ? $"黑 {blackPct:0.0}%" : "黑 —";
        WrWhitePct.Text = hasData ? $"{whitePct:0.0}% 白" : "白 —";
    }

    private void AnaClear_Click(object sender, RoutedEventArgs e) { _balancePt = null; Redraw(); }

    private async void Balance_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true; UpdateStatus();
        try
        {
            AnaHead.Text = "正在寻找平衡点…";
            await _engine.StartAsync(_game.Size, _game.Rule);
            await _ana.PositionAsync(_game.Size, _game.Moves.Take(_game.ViewCount));
            await _ana.StopAnalysisAsync();
            await _ana.StartAnalysisAsync(100);
            await Task.Delay(2500);
            await _ana.StopAnalysisAsync();
            var a = _ana.Ana;
            MoveInfo? best = null; double bd = 9;
            foreach (var m in a.Moves)
            {
                double d = Math.Abs(m.Winrate - 0.5);
                if (d < bd) { bd = d; best = m; }
            }
            if (best == null) { AnaHead.Text = "没有拿到分析结果"; return; }
            var pt = GtpEngine.ParseGtpPoint(best.Move, _game.Size);
            if (pt != null) _balancePt = pt;
            AnaHead.Text = $"平衡点 {best.Move} · 黑胜率 {(best.Winrate * 100):0.0}%（最接近 50%）";
            Redraw();
            if (_anaOn) await RunAnalysisAsync();
        }
        finally { _busy = false; UpdateStatus(); }
    }

    // ---------- 算杀 ----------

    private void Vcf_Click(object sender, RoutedEventArgs e) => _ = SolveAsync("vcf");
    private void Vct_Click(object sender, RoutedEventArgs e) => _ = SolveAsync("vct");

    private async Task SolveAsync(string mode)
    {
        int attacker = SolveSideBox.SelectedIndex == 1 ? 1 : SolveSideBox.SelectedIndex == 2 ? 2 : (_game.ViewCount % 2 == 0 ? 1 : 2);
        double sec = SolveSecBox.Value;
        var board = _game.ViewBoard();
        var blocked = new HashSet<(int, int)>(_blocked);
        SolveText.Text = "搜索中…";
        var sw = Stopwatch.StartNew();
        var result = await Task.Run(() =>
        {
            var s = new Solver(board, attacker, blocked);
            bool ok = s.Solve(mode, 14, sec, out var lines);
            return (ok, lines, s.Nodes);
        });
        sw.Stop();
        _solveLines = result.lines;
        _solveItems.Clear();
        int no = 0;
        foreach (var st in result.lines)
        {
            if (st.Kind == "win") continue;
            no++;
            string who = st.Kind == "block" ? "防" : (attacker == 1 ? "黑" : "白");
            string kind = st.Kind switch { "five" => "成五", "four" => "冲四", "three" => "活三", "block" => "必防", _ => st.Kind };
            _solveItems.Add($"{no}. {who} {GtpEngine.GtpPoint(st.X, st.Y, _game.Size),-4} {kind}");
        }
        SolveText.Text = result.ok
            ? $"{(attacker == 1 ? "黑" : "白")}方 {(mode == "vcf" ? "VCF" : "VCT")} 必胜！{no} 步 · {result.Nodes} 节点 · {sw.ElapsedMilliseconds} ms"
            : $"未找到 {(mode == "vcf" ? "VCF" : "VCT")} 胜（{sw.ElapsedMilliseconds} ms，{result.Nodes} 节点）";
        Redraw();
    }

    private void SolveClear_Click(object sender, RoutedEventArgs e) { _solveLines.Clear(); _solveItems.Clear(); SolveText.Text = "尚未搜索"; Redraw(); }

    // ---------- 显示设置 ----------

    private void ShowCoord_Toggled(object sender, RoutedEventArgs e) { _settings.ShowCoord = ShowCoordSw.IsOn; SaveSettings(); Redraw(); }
    private void ShowNum_Toggled(object sender, RoutedEventArgs e) { _settings.ShowNum = ShowNumSw.IsOn; SaveSettings(); Redraw(); }
    private void ShowForb_Toggled(object sender, RoutedEventArgs e) { _settings.ShowForb = ShowForbSw.IsOn; SaveSettings(); RefreshForbidden(); Redraw(); }
    private void Theme_Toggled(object sender, RoutedEventArgs e) { _settings.Dark = ThemeSw.IsOn; SaveSettings(); Root.RequestedTheme = _settings.Dark ? ElementTheme.Dark : ElementTheme.Light; }

    private void EngineApply_Click(object sender, RoutedEventArgs e)
    {
        _engine.Cfg.Threads = (int)ThreadsBox.Value;
        _engine.Cfg.CachePow = (int)CachePowBox.Value;
        _engine.Cfg.Batch = (int)BatchBox.Value;
        _engine.Cfg.MaxVisits = (int)MaxVisitsBox.Value;
        _engine.Cfg.Style = StyleBox.SelectedIndex == 0 ? "solid" : StyleBox.SelectedIndex == 2 ? "sharp" : "normal";
        _settings.Engine = _engine.Cfg; SaveSettings();
        _ = EngineApplyAsync();
    }

    private async Task EngineApplyAsync()
    {
        await _ana.StopAnalysisAsync();
        _engine.Stop();
        _ana.Stop();
        await StartEngineAsync();
        if (_anaOn) await RunAnalysisAsync();
    }

    private void GtpBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter) { GtpSend_Click(sender, e); e.Handled = true; }
    }

    private async void GtpSend_Click(object sender, RoutedEventArgs e)
    {
        string cmd = GtpBox.Text.Trim();
        if (cmd.Length == 0) return;
        if (!_engine.Running) await StartEngineAsync();
        // 多行命令（showboard / list_commands / kata-list-params）必须整块读，
        // 只读第一行的话棋盘那十几行会留在管道里，被后面某条 play 当成自己的应答。
        var rep = await _engine.CmdBlockAsync(cmd, 30_000);
        var body = string.Join("\n", rep.Split('\n')
            .Select(t => t.TrimEnd('\r'))
            .Where(t => t.Trim().Length > 0 && t.Trim() != "="));
        GtpLog.Text = "> " + cmd + "\n" + body + "\n\n" + GtpLog.Text;
        if (GtpLog.Text.Length > 20000) GtpLog.Text = GtpLog.Text[..20000];
    }

    // ---------- 开局库 ----------

    private void RefreshBookText()
    {
        BookInfo.Text = $"{_book.Count} 个局面";
        var b = _game.ViewBoard();
        if (_book.TryGetValue(b.Hash().ToString(), out var list) && list.Count > 0)
        {
            var best = list.OrderByDescending(e => (double)e.Wins / (e.Wins + e.Loss + 1)).First();
            BookText.Text = $"开局库：{GtpEngine.GtpPoint(best.X, best.Y, _game.Size)}（胜 {best.Wins} / 负 {best.Loss}）";
        }
        else BookText.Text = "";
    }

    private void BookAdd(Board before, int x, int y, bool win)
    {
        string k = before.Hash().ToString();
        if (!_book.TryGetValue(k, out var list)) { list = new List<BookEntry>(); _book[k] = list; }
        var e = list.FirstOrDefault(t => t.X == x && t.Y == y);
        if (e == null) { e = new BookEntry { X = x, Y = y }; list.Add(e); }
        if (win) e.Wins++; else e.Loss++;
    }

    private void RecordBookResult()
    {
        if (!_game.Over || _game.Moves.Count == 0) return;
        var last = _game.Moves[^1];
        bool win = (_game.Result.StartsWith("B+") && last.Side == 1) || (_game.Result.StartsWith("W+") && last.Side == 2);
        BookAdd(_game.BuildBoard(_game.Moves.Count - 1), last.X, last.Y, win);
        SaveBook();
    }

    private void BookCommit_Click(object sender, RoutedEventArgs e)
    {
        var moves = _game.Moves.ToList();
        for (int i = 0; i < moves.Count - 1; i++)
        {
            var bb = new Board(_game.Size);
            for (int j = 0; j < i; j++) bb.Place(moves[j].X, moves[j].Y, moves[j].Side);
            bool win = (_game.Result.StartsWith("B+") && moves[i].Side == 1) || (_game.Result.StartsWith("W+") && moves[i].Side == 2);
            BookAdd(bb, moves[i].X, moves[i].Y, win);
        }
        SaveBook(); RefreshBookText();
    }

    private void BookClear_Click(object sender, RoutedEventArgs e) { _book.Clear(); SaveBook(); RefreshBookText(); }

    // ---------- 棋谱库 ----------

    private void RefreshRecordList()
    {
        _recordItems.Clear();
        foreach (var r in _records) _recordItems.Add($"{r.Id}. {r.Title} · {r.Size} 路 · {r.Moves.Count} 手 · {r.Result}");
    }

    private void RecordSave_Click(object sender, RoutedEventArgs e)
    {
        int id = _records.Count == 0 ? 1 : _records.Max(r => r.Id) + 1;
        _records.Add(new RecordRec
        {
            Id = id, Title = string.IsNullOrWhiteSpace(RecordTitle.Text) ? DateTime.Now.ToString("MM-dd HH:mm") : RecordTitle.Text.Trim(),
            Saved = DateTime.Now.Ticks, Size = _game.Size, Rule = (int)_game.Rule, Human = _game.Human,
            Result = _game.Result, Moves = _game.Moves.Select(m => new MoveRec(m.X, m.Y, m.Side, m.Ms)).ToList(),
        });
        SaveRecords(); RefreshRecordList();
    }

    private void RecordLoad_Click(object sender, RoutedEventArgs e)
    {
        int idx = RecordList.SelectedIndex;
        if (idx < 0 || idx >= _records.Count) return;
        var r = _records[idx];
        _game.Reset(r.Size, (RuleKind)r.Rule, r.Human, _settings.PerMoveMs, _settings.TotalMs);
        _game.Moves = r.Moves.Select(m => new MoveRec(m.X, m.Y, m.Side, m.Ms)).ToList();
        _game.Ply = _game.Moves.Count; _game.Result = r.Result;
        _solveLines.Clear(); _balancePt = null;
        RefreshAll();
        _ = ResyncEngineAsync();
    }

    private void RecordDelete_Click(object sender, RoutedEventArgs e)
    {
        int idx = RecordList.SelectedIndex;
        if (idx < 0) return;
        _records.RemoveAt(idx); SaveRecords(); RefreshRecordList();
    }

    // ---------- 局面 ----------

    private string HashDir => Path.Combine(DataDir, "hash");

    private void RefreshHashList()
    {
        HashList.Items.Clear();
        try
        {
            if (Directory.Exists(HashDir))
                foreach (var f in Directory.GetFiles(HashDir, "*.json").OrderBy(Path.GetFileName))
                    HashList.Items.Add(Path.GetFileNameWithoutExtension(f));
        }
        catch { }
    }

    private void HashSave_Click(object sender, RoutedEventArgs e)
    {
        string name = Regex.Replace(string.IsNullOrWhiteSpace(HashName.Text) ? "position1" : HashName.Text.Trim(), @"[\\/]", "_");
        try
        {
            Directory.CreateDirectory(HashDir);
            var rec = new HashRec { Size = _game.Size, Rule = (int)_game.Rule, Result = _game.Result,
                Moves = _game.Moves.Select(m => new MoveRec(m.X, m.Y, m.Side)).ToList(), Hash = _game.BuildBoard(_game.Moves.Count).Hash().ToString() };
            File.WriteAllText(Path.Combine(HashDir, name + ".json"), JsonSerializer.Serialize(rec, new JsonSerializerOptions { WriteIndented = true }));
            RefreshHashList();
            HashList.SelectedItem = name;
            Flash("已保存局面 " + name);
        }
        catch (Exception ex) { Flash("保存失败：" + ex.Message); }
    }

    private void HashLoad_Click(object sender, RoutedEventArgs e)
    {
        string name = HashList.SelectedItem as string ?? HashName.Text.Trim();
        string p = Path.Combine(HashDir, name + ".json");
        if (!File.Exists(p)) { Flash("没有这个局面：" + name); return; }
        try
        {
            var rec = JsonSerializer.Deserialize<HashRec>(File.ReadAllText(p));
            if (rec == null || rec.Size < 10) { Flash("文件内容不对"); return; }
            _game.Reset(rec.Size, (RuleKind)rec.Rule, _game.Human, _settings.PerMoveMs, _settings.TotalMs);
            _game.Moves = rec.Moves; _game.Ply = rec.Moves.Count; _game.Result = rec.Result;
            RefreshAll(); _ = ResyncEngineAsync();
        }
        catch (Exception ex) { Flash("载入失败：" + ex.Message); }
    }

    // ---------- 导入导出 ----------

    private string BuildSgf()
    {
        var sb = new StringBuilder();
        sb.Append("(;GM[4]FF[4]CA[UTF-8]AP[KataGomoStudio]SZ[").Append(_game.Size).Append("]KM[0]");
        if (_game.Over) sb.Append("RE[").Append(_game.Result).Append(']');
        sb.Append(')');
        foreach (var m in _game.Moves)
            sb.Append(';').Append(m.Side == 1 ? 'B' : 'W').Append('[').Append((char)('a' + m.X)).Append((char)('a' + m.Y)).Append(']');
        sb.Append(')');
        return sb.ToString();
    }

    private void SgfExport_Click(object sender, RoutedEventArgs e)
    {
        ImportBox.Text = BuildSgf();
        Flash("SGF 已生成到下方文本框，可复制保存");
    }

    private void SgfImport_Click(object sender, RoutedEventArgs e) => ImportText(ImportBox.Text);

    private void ImportText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) { Flash("没有内容"); return; }
        int size = 15, rule = (int)_game.Rule;
        var msz = Regex.Match(text, @"SZ\[(\d+)\]");
        if (msz.Success) size = int.Parse(msz.Groups[1].Value);
        var moves = new List<MoveRec>();
        bool sgf = text.Contains(";B[") || text.Contains(";W[");
        if (sgf)
        {
            foreach (Match m in Regex.Matches(text, @";\s*([BW])\s*\[([a-z])([a-z])\]"))
            {
                int x = m.Groups[2].Value[0] - 'a', y = m.Groups[3].Value[0] - 'a';
                if (x < 0 || y < 0 || x >= size || y >= size) continue;
                moves.Add(new MoveRec(x, y, m.Groups[1].Value == "B" ? 1 : 2));
            }
        }
        else
        {
            foreach (var line in text.Split('\n'))
            {
                var l = line.Trim();
                if (l.Length == 0 || l.StartsWith('#')) continue;
                if (l.StartsWith("size="))
                {
                    foreach (var kv in l.Split(' '))
                    {
                        var p = kv.Split('=');
                        if (p.Length != 2) continue;
                        if (p[0] == "size" && int.TryParse(p[1], out int sz)) size = sz;
                        if (p[0] == "rule" && int.TryParse(p[1], out int rl)) rule = rl;
                    }
                    continue;
                }
                var parts = l.Split(',');
                if (parts.Length != 3) continue;
                if (int.TryParse(parts[0], out int x) && int.TryParse(parts[1], out int y) && int.TryParse(parts[2], out int s)
                    && x >= 0 && y >= 0 && x < size && y < size)
                    moves.Add(new MoveRec(x, y, s));
            }
        }
        if (moves.Count == 0) { Flash("没有解析到着法"); return; }
        _game.Reset(size, (RuleKind)rule, _game.Human, _settings.PerMoveMs, _settings.TotalMs);
        _game.Moves = moves; _game.Ply = moves.Count;
        RefreshAll(); _ = ResyncEngineAsync();
        Flash($"已导入 {moves.Count} 手");
    }

    private void CopyMoves_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
            dp.SetText(BuildSgf());
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
            Flash("SGF 已复制到剪贴板");
        }
        catch (Exception ex) { Flash("复制失败：" + ex.Message); }
    }

    // ---------- 刷新 / 绘制 ----------

    private void RefreshForbidden()
    {
        _forbidden.Clear();
        if (_settings.ShowForb && (_game.Rule == RuleKind.Renju || _game.Rule == RuleKind.Standard)
            && !_game.Over && _game.ViewCount % 2 == 0)
            _forbidden = _game.ViewBoard().ForbiddenPoints(60, _game.Rule);
    }

    private void RefreshAll(bool withAnalysis = true)
    {
        SyncRuleBox();
        RefreshForbidden();
        _syncing = true;
        _moveItems.Clear();
        for (int i = 0; i < _game.Moves.Count; i++)
        {
            var m = _game.Moves[i];
            _moveItems.Add($"{i + 1,3}. {(m.Side == 1 ? "●" : "○")} {GtpEngine.GtpPoint(m.X, m.Y, _game.Size),-4}");
        }
        MoveList.SelectedIndex = _game.ViewCount - 1;
        _syncing = false;
        UpdateStatus();
        RefreshBookText();
        Redraw();
        DrawWrChart();
        if (withAnalysis && _anaOn) _ = RunAnalysisAsync();
    }

    private void UpdateStatus()
    {
        if (_game.Over && _game.Ply >= _game.Moves.Count)
        {
            TurnText.Text = "对局结束 · " + _game.ResultText();
            StatusPill.Text = _game.ResultText();
            ThinkBar.Visibility = Visibility.Collapsed;
        }
        else
        {
            int side = _game.Side;
            bool mine = _game.Human != 0 && side == _game.Human;
            TurnText.Text = _game.Editing ? "摆子中" : _busy ? "电脑思考中…" : _game.Human == 0 ? "AI 对局" : mine ? "轮到你落子" : "等电脑落子";
            StatusPill.Text = _busy ? "思考中" : _game.Ply < _game.Moves.Count ? "复盘中" : mine ? "你的回合" : "进行中";
            ThinkBar.Visibility = _busy ? Visibility.Visible : Visibility.Collapsed;
        }
        RuleText.Text = $"{RuleName(_game.Rule)} · {_game.Size} 路 · "
            + (_game.ViewCount < _game.Moves.Count
                ? $"第 {_game.ViewCount} / {_game.Moves.Count} 手（复盘）"
                : $"第 {_game.Moves.Count} 手")
            + $" · 每步 {_settings.PerMoveMs / 1000.0:0}s";
        ClockText.Text = (_settings.TotalMs > 0 ? $"剩余  黑 {Time(_game.BlackLeft)}   白 {Time(_game.WhiteLeft)}" : "") + (string.IsNullOrEmpty(_lastAiText) ? "" : "   ·   " + _lastAiText);
        _syncing = true;
        PlySlider.Maximum = _game.Moves.Count;
        PlySlider.Value = _game.ViewCount;
        _syncing = false;
        PlyText.Text = $"{_game.ViewCount} / {_game.Moves.Count}";
    }

    private static string Time(long ms) => TimeSpan.FromMilliseconds(Math.Max(0, ms)).ToString(@"mm\:ss");

    public static string RuleName(RuleKind r) => r switch
    {
        RuleKind.Standard => "标准规则",
        RuleKind.Renju => "连珠规则",
        RuleKind.Caro => "卡罗规则",
        _ => "自由规则",
    };

    private void Flash(string msg)
    {
        StatusPill.Text = msg;
        Task.Delay(2500).ContinueWith(_ => DispatcherQueue.TryEnqueue(UpdateStatus));
    }

    private void BoardImage_SizeChanged(object sender, SizeChangedEventArgs e) => Redraw();

    private void Redraw()
    {
        _renderDirty = true;
        if (_rendering) return;
        _ = RenderLoopAsync();
    }

    private async Task RenderLoopAsync()
    {
        _rendering = true;
        try
        {
            while (_renderDirty)
            {
                _renderDirty = false;
                int version = ++_renderVersion;
                await Task.Delay(40);
                if (version != _renderVersion) continue;
                await RenderOnceAsync(version);
            }
        }
        catch (Exception ex) { App.Log("render loop: " + ex); }
        finally { _rendering = false; }
    }

    private async Task RenderOnceAsync(int version)
    {
        double w = BoardCard.ActualWidth, h = BoardCard.ActualHeight;
        if (w < 80 || h < 80) { App.Log($"board too small {w}x{h}"); return; }
        double scale = BoardCard.XamlRoot?.RasterizationScale ?? 1.0;
        int sq = (int)Math.Round(Math.Min(w, h) * scale);
        int pw = sq, ph = sq;

        var board = _game.ViewBoard();
        var last = board.HistoryNumber.Count > 0 ? board.HistoryNumber[^1] : (-1, -1);
        var o = new RenderOptions
        {
            LastX = last.Item1, LastY = last.Item2, Rot = _settings.Rot, Flip = _settings.Flip,
            ShowCoord = _settings.ShowCoord, ShowNum = _settings.ShowNum, ShowLast = true,
            Blocked = _blocked, Forbidden = _forbidden, Hover = _hover,
        };
        if (_anaOn && _ana.Ana.Busy)
        {
            // 棋盘点上的候选标记只画“点”，不再写名次数字：棋盘上已经有一层手数编号，
            // 再叠一层数字会和棋子、和相邻候选点糊在一起（截图里像乱码）。名次和胜率
            // 都留在右侧候选列表里看。相邻候选点（间距 < 2 格）只保留靠前那个。
            var picked = new List<(int x, int y)>();
            foreach (var m in _ana.Ana.Moves.Take(12))
            {
                var pt = GtpEngine.ParseGtpPoint(m.Move, _game.Size);
                if (pt == null || board.At(pt.Value.x, pt.Value.y) != 0) continue;
                if (picked.Any(q => Math.Max(Math.Abs(q.x - pt.Value.x), Math.Abs(q.y - pt.Value.y)) < 2)) continue;
                picked.Add(pt.Value);
                o.Candidates.Add((pt.Value.x, pt.Value.y, "", picked.Count == 1));
                if (picked.Count >= 5) break;
            }
        }
        if (_balancePt.HasValue && board.At(_balancePt.Value.x, _balancePt.Value.y) == 0)
            o.Candidates.Add((_balancePt.Value.x, _balancePt.Value.y, "50", true));
        int no = 0;
        foreach (var st in _solveLines)
        {
            if (st.Kind == "win") continue;
            no++;
            o.SolveMarks.Add((st.X, st.Y, no, st.Kind != "block"));
        }

        double cell = 0, ox = 0, oy = 0; var boardRef = board; var oRef = o;
        var swR = Stopwatch.StartNew();
        byte[] buf = await Task.Run(() => BoardRenderer.RenderPixels(boardRef, pw, ph, oRef, out cell, out ox, out oy));
        if (swR.ElapsedMilliseconds > 250) App.Log($"[render] pixels {pw}px {swR.ElapsedMilliseconds}ms");
        _cell = cell / scale; _ox = ox / scale; _oy = oy / scale;

        try
        {
            var buffer = CryptographicBuffer.CreateFromByteArray(buf);
            var sb = SoftwareBitmap.CreateCopyFromBuffer(buffer, BitmapPixelFormat.Bgra8, pw, ph, BitmapAlphaMode.Ignore);
            var src = new SoftwareBitmapSource();
            await src.SetBitmapAsync(sb);
            if (version != _renderVersion) return;
            BoardImage.Source = src;
        }
        catch (Exception ex)
        {
            App.Log("SoftwareBitmapSource failed: " + ex.Message);
            try
            {
                var wb = new WriteableBitmap(pw, ph);
                using (var s = wb.PixelBuffer.AsStream()) s.Write(buf, 0, buf.Length);
                BoardImage.Source = wb;
            }
            catch (Exception ex2) { App.Log("WriteableBitmap failed: " + ex2.Message); SetBoardHint("棋盘渲染失败，见 winui.log"); }
        }
    }

    // ---------- 文件 ----------

    private static T? LoadJson<T>(string file, T def)
    {
        try
        {
            string p = Path.Combine(DataDir, file);
            if (!File.Exists(p)) return def;
            var v = JsonSerializer.Deserialize<T>(File.ReadAllText(p));
            return v ?? def;
        }
        catch { return def; }
    }

    private static void SaveJson<T>(string file, T v)
    {
        try { File.WriteAllText(Path.Combine(DataDir, file), JsonSerializer.Serialize(v, new JsonSerializerOptions { WriteIndented = true })); } catch { }
    }

    private static Settings LoadSettings()
    {
        var s = LoadJson("settings.json", new Settings()) ?? new Settings();
        s.Engine ??= new EngineCfg();
        return s;
    }

    private void SaveSettings()
    {
        _settings.Engine = _engine.Cfg;
        SaveJson("settings.json", _settings);
    }

    private static Dictionary<string, List<BookEntry>> LoadBook() => LoadJson("book.json", new Dictionary<string, List<BookEntry>>()) ?? new();
    private void SaveBook() => SaveJson("book.json", _book);
    private static List<RecordRec> LoadRecords() => LoadJson("records.json", new List<RecordRec>()) ?? new();
    private void SaveRecords() => SaveJson("records.json", _records);
}
