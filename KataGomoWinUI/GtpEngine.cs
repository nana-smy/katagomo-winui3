using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace KataGomoWinUI;

public class EngineCfg
{
    public int Threads { get; set; } = 8;
    public int CachePow { get; set; } = 21;
    public int Batch { get; set; } = 8;
    public int MaxVisits { get; set; }
    public string Style { get; set; } = "normal";
}

public class MoveInfo
{
    public string Move = "";
    public int Visits;
    public double Winrate, Score;
    public List<string> PV = new();
    public override string ToString() => Move;
}

public class Analysis
{
    public int Visits;
    public double Winrate, Score;   // 引擎视角（当前行棋方）
    public List<MoveInfo> Moves = new();
    public bool Busy;
    public long At;
}

/// <summary>GTP 会话：KataGomo OpenCL 进程，按行收发，单条命令串行，分析 info 行异步解析。</summary>
public class GtpEngine
{
    public const string Letters = "ABCDEFGHJKLMNOPQRST";

    private Process? _proc;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentQueue<string> _lines = new();
    private readonly SemaphoreSlim _lineSignal = new(0, int.MaxValue);
    private int _timeSec = -1;
    private List<string> _posTags;
    private int _posSize = -1;
    private readonly object _posLock = new();
    private string _key = "";
    private Analysis _ana = new();
    private readonly object _anaLock = new();

    public EngineCfg Cfg { get; set; } = new();
    public string Note { get; private set; } = "";
    public event Action<string>? NoteChanged;
    public event Action? AnalysisChanged;
    public string LastError { get; private set; } = "";
    public string LastGenInfo { get; private set; } = "";

    /// <summary>上一手 genmove 自己的搜索结论（行棋方视角）。KataGo 的 genmove 不回报估值，
    /// 所以走的是 kata-genmove_analyze：移动照常下，info 行顺手给出这一手真正的胜率/目数，
    /// 不用再另开一次分析，也不会取到别的局面的残留行。</summary>
    public (double Winrate, double Score, int Visits)? LastGenEval { get; private set; }
    private volatile bool _captureGen;
    private (double Winrate, double Score, int Visits)? _genEvalTmp;
    private readonly object _genLock = new();
    private long _anaEpochStartTicks;
    private long _genCaptureAt;

    public bool Running => _proc is { HasExited: false };
    public Analysis Ana { get { lock (_anaLock) return _ana; } }
    public static string KataGomoDir => Path.Combine(AppContext.BaseDirectory, "katagomo");

    private void SetNote(string s)
    {
        Note = s;
        NoteChanged?.Invoke(s);
    }

    private static string RuleName(RuleKind r) => r switch
    {
        RuleKind.Standard => "STANDARD",
        RuleKind.Renju => "RENJU",
        _ => "FREESTYLE",
    };

    /// <summary>卡罗规则引擎里没有专门的 basicRule，用自由规则 + “六子永不赢”实现。</summary>
    private static IEnumerable<string> RuleOverrides(RuleKind r)
    {
        if (r == RuleKind.Caro) yield return "sixWinRule=SIXWINRULE_NEVER";
    }

    public static string GtpPoint(int x, int y, int size) => x < 0 || y < 0 || x >= size || x >= Letters.Length ? "" : Letters[x].ToString() + (size - y);

    public static (int x, int y)? ParseGtpPoint(string s, int size)
    {
        s = s.Trim().TrimStart('=').Trim();
        // kata-genmove_analyze 的应答是 "play E6"（有时带前导 =），把动词剥掉再解析
        if (s.StartsWith("play ", StringComparison.OrdinalIgnoreCase)) s = s[5..].Trim();
        if (s.Length == 0 || s.Equals("pass", StringComparison.OrdinalIgnoreCase) || s.Equals("resign", StringComparison.OrdinalIgnoreCase)) return null;
        int col = -1, i = 0;
        for (; i < s.Length; i++)
        {
            char c = char.ToUpperInvariant(s[i]);
            int idx = Letters.IndexOf(c);
            if (idx < 0) break;
            col = idx;
        }
        if (col < 0) return null;
        if (!int.TryParse(s[i..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int row)) return null;
        int y = size - row;
        return y < 0 || y >= size ? null : (col, y);
    }

    /// <summary>启动引擎；同一尺寸/规则/参数下已运行则直接复用。</summary>
    private readonly SemaphoreSlim _startGate = new(1, 1);

    public async Task StartAsync(int size, RuleKind rule)
    {
        await _startGate.WaitAsync();
        try { await StartCoreAsync(size, rule); }
        finally { _startGate.Release(); }
    }

    private async Task StartCoreAsync(int size, RuleKind rule)
    {
        var dir = KataGomoDir;
        string exe = Path.Combine(dir, "engine", size <= 15 ? "gom15x_opencl.exe" : "gom20x_opencl.exe");
        string cfg = Path.Combine(dir, "engine.cfg");
        string weight = Path.Combine(dir, "weights", "tworule_20x_b18.bin.gz");
        string key = $"{exe}|{size}|{rule}|{Cfg.Threads}|{Cfg.CachePow}|{Cfg.Batch}|{Cfg.Style}|{Cfg.MaxVisits}";

        if (Running && _key == key) return;
        Stop();

        if (!File.Exists(exe))
        {
            SetNote("找不到引擎 " + exe + " —— 把 Go 版的 katagomo 目录整个拷到程序旁边。");
            LastError = "engine missing";
            return;
        }

        var over = new List<string> { "basicRule=" + RuleName(rule) };
        over.AddRange(RuleOverrides(rule));
        if (Cfg.Threads > 0) over.Add($"numSearchThreads={Cfg.Threads}");
        // kata-analyze / kata-genmove_analyze 走的是「分析线程」，默认 1 条；不设它的话
        // numSearchThreads 对分析通道完全无效，探针和实时分析都只有单线程速度。
        if (Cfg.Threads > 0) over.Add($"numAnalysisThreads={Cfg.Threads}");
        if (Cfg.CachePow > 0) over.Add($"nnCacheSizePowerOfTwo={Cfg.CachePow}");
        if (Cfg.Batch > 0) over.Add($"nnMaxBatchSize={Cfg.Batch}");
        if (Cfg.Style == "solid") over.AddRange(new[] { "cpuctExploration=0.45", "rootPolicyTemperature=1.0" });
        else if (Cfg.Style == "sharp") over.AddRange(new[] { "cpuctExploration=0.95", "rootPolicyTemperature=1.6" });
        if (Cfg.MaxVisits > 0) over.Add($"maxVisits={Cfg.MaxVisits}");
        // 让它把每步的设定时间用满。KataGo 在胜率看起来稳定时只肯用 40% 的时间，
        // 15 路核显上常常 1.6 秒就停，访问量太少，容易漏看活三这类基本战术。
        // 注意：searchFactorAfterOnePass / searchFactorAfterTwoPass 在 KataGo 里根本不是合法键
        // （engine_stderr.log 会报 Unused key），真正起作用的是下面这两个键。
        over.Add("searchFactorWhenWinning=1.0");
        over.Add("searchFactorWhenWinningThreshold=0.99");
        // 读秒时给网络传输/排队留的余量。留太大等于白扣时间（设 3 秒只搜 2 秒），
        // 15 路核显上 0.05 秒足够，基本能把设定的时间用满。
        over.Add("lagBuffer=0.05");
        // 固定调优缓存目录：解压到不同文件夹也不再重新 autotune（省 40-60 秒）
        try
        {
            string home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KataGomoStudio");
            Directory.CreateDirectory(home);
            over.Add("homeDataDir=" + home.Replace('\\', '/'));
        }
        catch { }

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = $"gtp -config \"{cfg}\" -model \"{weight}\" -override-config {string.Join(",", over)}",
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
        }
        catch (Exception ex)
        {
            SetNote("引擎启动失败：" + ex.Message);
            LastError = ex.Message;
            return;
        }
        _proc = proc;
        _key = key;
        _lines.Clear();
        _posTags = null;
        _posSize = -1;
        _timeSec = -1;
        lock (_anaLock) _ana = new Analysis();

        _ = Task.Run(() => ReadStdoutAsync(proc));
        _ = Task.Run(() => ReadStderrAsync(proc));

        SetNote("引擎启动中：首次 OpenCL 调优 1-3 分钟（只做一次）…");
        var sw = Stopwatch.StartNew();
        var nameTask = CmdAsync("name", 360_000);
        while (!nameTask.IsCompleted)
        {
            await Task.WhenAny(nameTask, Task.Delay(10_000));
            if (!nameTask.IsCompleted)
                SetNote($"引擎初始化中… 已等 {sw.Elapsed.Seconds} 秒（首次调优可能 1-3 分钟，别关窗口）");
        }
        string name = await nameTask;
        if (name.StartsWith("?"))
        {
            SetNote("引擎没有应答（" + name + "），看 engine_stderr.log。");
            LastError = name;
            return;
        }
        SetNote("引擎就绪 · " + RuleName(rule) + (rule == RuleKind.Caro ? "（卡罗）" : "") + " · " + Cfg.Threads + " 线程");
    }

    private async Task ReadStdoutAsync(Process proc)
    {
        try
        {
            while (!proc.HasExited)
            {
                var line = await proc.StandardOutput.ReadLineAsync();
                if (line == null) break;
                line = line.TrimEnd('\r');
                if (line.StartsWith("info ")) { ParseInfo(line); continue; }
                // 空行不能丢：GTP 用空行标记“这条应答结束”，showboard / list_commands 这种
                // 多行应答全靠它收尾。以前这里把空行 continue 掉，结果多行应答只能读到第一行，
                // 剩下的棋盘行还留在队列里，被下一条 play/genmove 当成自己的应答吃掉。
                // 行内的前导空格也要保留，showboard 的棋盘靠它对齐。
                _lines.Enqueue(line);
                _lineSignal.Release();
            }
        }
        catch { }
        finally
        {
            _lines.Enqueue("? engine closed");
            _lineSignal.Release();
        }
    }

    private async Task ReadStderrAsync(Process proc)
    {
        try
        {
            using var w = new StreamWriter(Path.Combine(AppContext.BaseDirectory, "engine_stderr.log"), append: true) { AutoFlush = true };
            while (!proc.HasExited)
            {
                var line = await proc.StandardError.ReadLineAsync();
                if (line == null) break;
                w.WriteLine(DateTime.Now.ToString("HH:mm:ss ") + line);
            }
        }
        catch { }
    }

    public long InfoLines;

    /// <summary>单行 info 的根访问数上限；超过就当作残留行丢掉（核显 3 秒最多一两千访问）。</summary>
    public const int VisitSaneCap = 5_000;

    /// <summary>
    /// 给探针/分析用的硬上限。kata-genmove_analyze 走的是时钟预算，一旦时钟被
    /// time_settings 改乱（比如探针前后要清时钟）就可能变成“不限时间”，
    /// 表现是某一步突然跑十几秒、访问数冲到百万级。设一个访问上限就等于给它加保险丝。
    /// </summary>
    public async Task SetMaxVisitsAsync(int n)
    {
        if (!Running) return;
        // 引擎不接受 0（回 "? Invalid value for maxVisits, must be integer from 1 to 2^50"）。
        // 以前“取消上限”就是发 0，于是每次落子都刷一条 rejected，上限还一直卡在
        // 上一次设的 800 上 —— 实时分析永远只能搜 800 个节点。取消上限要发一个大数。
        long v = n > 0 ? n : 1_000_000_000L;
        var r = await CmdAsync($"kata-set-param maxVisits {v}", 3000);
        if (r.StartsWith("?")) App.Log($"[engine] kata-set-param maxVisits {v} rejected: {r}");
    }

    private void ParseInfo(string line)
    {
        if (++InfoLines % 200 == 1) App.Log($"info lines {InfoLines} busy -> ui");
        var a = new Analysis { At = DateTime.UtcNow.Ticks, Busy = true };
        MoveInfo? cur = null;
        bool inPV = false;
        var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 1; i < f.Length; i++)
        {
            switch (f[i])
            {
                case "move":
                    if (i + 1 < f.Length)
                    {
                        cur = new MoveInfo { Move = f[i + 1] };
                        a.Moves.Add(cur);
                        inPV = false;
                        i++;
                    }
                    break;
                case "visits":
                    if (i + 1 < f.Length && int.TryParse(f[i + 1], out int v))
                    {
                        if (cur == null) a.Visits = v; else cur.Visits = v;
                        i++;
                    }
                    break;
                case "winrate":
                    if (i + 1 < f.Length && double.TryParse(f[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out double wr))
                    {
                        if (cur == null) a.Winrate = wr; else cur.Winrate = wr;
                        i++;
                    }
                    break;
                case "scoreMean":
                    if (i + 1 < f.Length && double.TryParse(f[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out double sc))
                    {
                        if (cur == null) a.Score = sc; else cur.Score = sc;
                        i++;
                    }
                    break;
                case "pv":
                    inPV = true;
                    break;
                default:
                    if (inPV && cur != null && f[i].Length >= 2 && f[i][0] is >= 'A' and <= 'T') cur.PV.Add(f[i]);
                    break;
            }
        }
        if (a.Moves.Count > 0) { a.Winrate = a.Moves[0].Winrate; a.Score = a.Moves[0].Score; }
        long sum = 0; foreach (var m in a.Moves) sum += m.Visits; a.Visits = (int)Math.Min(int.MaxValue, sum);
        // 实测：15 路核显上每秒只跑得动 40 个左右访问，3 秒理应一两百。一旦某行访问数
        // 冲到几十万上百万，那不是真的搜了这么多，而是“局面已被判定（连五/必胜）”时
        // KataGo 把终局节点的访问数整片传上来（同一条 info 行里 utility=1、winrate=1）。
        // 这种行的胜率是真的，不能丢；但访问数不能照抄，否则界面上的“访问”会变得毫无意义。
        if (a.Visits > VisitSaneCap)
        {
            App.Log($"[info] 终局/异常行 visits={a.Visits} wr={a.Winrate:0.0000} (访问数已截断)");
            a.Visits = VisitSaneCap;
        }

        if (_captureGen)
        {
            // 只收这一手自己发出来的 info：刚开始那 80ms 里流进来的一定是上一条 analyze
            // 没吐完的残留行（那些行是新局面还没算、旧局面的结论），直接丢。
            if (Environment.TickCount64 - _genCaptureAt >= 80 && a.Visits > 0)
                lock (_genLock) _genEvalTmp = (a.Winrate, a.Score, a.Visits);
            return;
        }
        // 分析刚开始的 250ms 内同样可能是上一局面的尾巴，丢掉，别污染胜率
        if (Environment.TickCount64 - _anaEpochStartTicks < 250) return;

        lock (_anaLock) _ana = a;
        AnalysisChanged?.Invoke();
    }

    /// <summary>
    /// 取“整块”应答（showboard / list_commands 这种多行输出）。GTP 的应答格式是
    /// <c>= 第一行</c> + 若干续行 + 一个空行收尾，所以必须一直读到空行才停。
    /// 只读第一行（CmdAsync）时，后面的续行会留在管道里，被下一条 play/genmove 当成
    /// 自己的应答，整套命令从此错开一格 —— AI 会对着错误的应答“看不见活三”。
    /// </summary>
    public async Task<string> CmdBlockAsync(string cmd, int timeoutMs = 30_000)
    {
        if (_proc == null) return "? engine not started";
        var proc = _proc;
        await _gate.WaitAsync();
        try
        {
            while (_lines.TryDequeue(out _)) { }
            while (_lineSignal.Wait(0)) { }
            await QuietAsync();
            await proc.StandardInput.WriteLineAsync(cmd);
            await proc.StandardInput.FlushAsync();

            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            var sb = new StringBuilder();
            bool inBlock = false;
            while (DateTime.UtcNow < deadline)
            {
                while (_lines.TryDequeue(out var raw))
                {
                    var t = raw.Trim();
                    if (t.StartsWith("?")) return "? " + t.TrimStart('?', ' ').Trim();
                    if (t.Length == 0)
                    {
                        if (inBlock && sb.Length > 0) return sb.ToString();
                        // 空块（“=”后直接空行）：可能这条命令本来就没内容，也可能是
                        // showboard 前面那一个空 “=”，等一小会儿看有没有后续块。
                        inBlock = false; sb.Clear();
                        if (!await _lineSignal.WaitAsync(150)) return "";
                        continue;
                    }
                    if (t == "=") { inBlock = true; sb.Clear(); continue; }
                    if (t.StartsWith("="))
                    {
                        inBlock = true; sb.Clear();
                        sb.Append(t.TrimStart('=', ' ').TrimEnd());
                        continue;
                    }
                    if (inBlock && sb.Length > 0) sb.Append('\n');
                    sb.Append(raw);
                    inBlock = true;
                }
                if (proc.HasExited) return "? engine exited";
                int remain = (int)Math.Min(200, (deadline - DateTime.UtcNow).TotalMilliseconds);
                if (remain <= 0) break;
                try { await _lineSignal.WaitAsync(remain); } catch { await Task.Delay(remain); }
            }
            return sb.Length > 0 ? sb.ToString() : "? timeout: " + cmd;
        }
        catch (Exception ex)
        {
            return "? " + ex.Message;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>等管道安静一小会儿：上一条命令的应答可能还在路上，抢在它前面发新命令就会串位。</summary>
    private async Task QuietAsync()
    {
        var quietUntil = DateTime.UtcNow.AddMilliseconds(8);
        while (DateTime.UtcNow < quietUntil)
        {
            int waitMs = (int)Math.Max(1, (quietUntil - DateTime.UtcNow).TotalMilliseconds);
            if (!await _lineSignal.WaitAsync(waitMs)) break;
            while (_lines.TryDequeue(out _)) { }
            while (_lineSignal.Wait(0)) { }
            quietUntil = DateTime.UtcNow.AddMilliseconds(8);
        }
    }

    public async Task<string> CmdAsync(string cmd, int timeoutMs = 60_000)
    {
        if (_proc == null) return "? engine not started";
        var proc = _proc;
        await _gate.WaitAsync();
        try
        {
            // 只有真正独占引擎时才丢弃残留回复；拿锁前清空会吃掉别的命令仍在等的回复，
            // 那条命令便一直等到超时，并把它占用的锁拖住（表现为整步卡一分钟）。
            while (_lines.TryDequeue(out _)) { }
            while (_lineSignal.Wait(0)) { }
            // 再等管道安静一小会儿：上一条命令的应答可能还在路上，
            // 抢在它前面发新命令，就会把它当成自己的应答（整套应答从此错开一格）。
            var quietUntil = DateTime.UtcNow.AddMilliseconds(8);
            while (DateTime.UtcNow < quietUntil)
            {
                int waitMs = (int)Math.Max(1, (quietUntil - DateTime.UtcNow).TotalMilliseconds);
                if (!await _lineSignal.WaitAsync(waitMs)) break;
                while (_lines.TryDequeue(out _)) { }
                while (_lineSignal.Wait(0)) { }
                quietUntil = DateTime.UtcNow.AddMilliseconds(8);
            }
            await proc.StandardInput.WriteLineAsync(cmd);
            await proc.StandardInput.FlushAsync();
            var t0 = DateTime.UtcNow;
            if (cmd.StartsWith("kata-analyze")) return "";   // 分析命令不等回复，靠 info 行驱动

            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            bool twoLine = cmd.StartsWith("kata-genmove_analyze");
            while (DateTime.UtcNow < deadline)
            {
                while (_lines.TryDequeue(out var line))
                {
                    var t = line.Trim();
                    if (t == "=")
                    {
                        // kata-genmove_analyze 的应答是两行：先一个空 "="，再一行 "play E5"。
                        // 注意这条空 "=" 也可能是上一条命令迟到的应答，绝不能拿它当结果返回
                        // （以前就是这么串位的：走子读成空、下一条命令又吃掉这一手的应答，
                        //  整套 play/genmove 从此错开一格，AI 就像看不见活三）。
                        if (!twoLine) return "";
                        continue;
                    }
                    if (t.StartsWith("="))
                    {
                        var payload = t.TrimStart('=', ' ').Trim();
                        if (payload.Length > 0) return payload;
                        continue;
                    }
                    if (t.StartsWith("?")) return "? " + t.TrimStart('?', ' ').Trim();
                    if (t == "") continue;
                    // 两行应答模式下，真正的内容行没有 "=" 前缀，形如 "play J11"
                    if (twoLine) return t;
                }
                if (proc.HasExited) return "? engine exited";
                if ((DateTime.UtcNow - t0).TotalSeconds > 3) App.Log($"slow cmd '{cmd}' {(DateTime.UtcNow - t0).TotalSeconds:0.0}s");
                int remain = (int)Math.Min(300, (deadline - DateTime.UtcNow).TotalMilliseconds);
                if (remain <= 0) break;
                try { await _lineSignal.WaitAsync(remain); } catch { await Task.Delay(remain); }
            }
            return "? timeout: " + cmd;
        }
        catch (Exception ex)
        {
            return "? " + ex.Message;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>增量摆局：只把新增的几手 play 进去；局面回退或换棋盘大小时才 clear_board 重放。</summary>
    public async Task PositionIncrementalAsync(int size, IEnumerable<MoveRec> moves)
    {
        var tags = new List<string>();
        foreach (var m in moves) tags.Add(GtpPoint(m.X, m.Y, size));
        int common = 0;
        List<string>? known;
        lock (_posLock) { known = _posTags; }
        if (known == null)
        {
            // 缓存未知（PositionAsync / 刚启动 / 上一手是 genmove 探针）时必须整盘重摆。
            // 以前这里漏了这条，known==null 时 common 停在 0、不清盘，只往后追加 play，
            // 于是引擎局面越叠越多子 —— 屏幕 2 子、引擎里却还是上一局的十几个子，
            // 胜率算出来当然对不上，AI 也会对着一个“不存在的棋盘”下棋（不堵活三就是这么来的）。
            common = -1;
        }
        else if (_posSize == size && known.Count <= tags.Count)
        {
            while (common < known.Count && known[common] == tags[common]) common++;
            if (common < known.Count) common = -1;
        }
        else
        {
            common = -1;
        }
        if (common < 0)
        {
            await CmdAsync("clear_board", 20_000);
            if (size != 15 && size != 20) await CmdAsync($"boardsize {size}", 20_000);
            await CmdAsync("komi 0", 20_000);
            common = 0;
        }
        for (int i = common; i < tags.Count; i++)
        {
            var r = await CmdAsync($"play {(i % 2 == 0 ? "b" : "w")} {tags[i]}", 20_000);
            if (r.StartsWith("?"))
            {
                // 缓存与引擎局面不一致：整体重摆一次
                await CmdAsync("clear_board", 20_000);
                if (size != 15 && size != 20) await CmdAsync($"boardsize {size}", 20_000);
                await CmdAsync("komi 0", 20_000);
                for (int j = 0; j < tags.Count; j++)
                    await CmdAsync($"play {(j % 2 == 0 ? "b" : "w")} {tags[j]}", 20_000);
                break;
            }
        }
        lock (_posLock) { _posTags = tags; _posSize = size; }
    }

    /// <summary>强制重摆：清空缓存后走增量路径（= clear_board + 全量 play）。</summary>
    public async Task PositionAsync(int size, IEnumerable<MoveRec> moves)
    {
        lock (_posLock) { _posTags = null; _posSize = -1; }
        await PositionIncrementalAsync(size, moves);
    }

    /// <summary>记录引擎自己刚落下的一手（genmove 会改变引擎内部局面，增量缓存必须跟上）。</summary>
    public void NotePlayed(int x, int y, int size)
    {
        lock (_posLock) { if (_posTags != null && _posSize == size) _posTags.Add(GtpPoint(x, y, size)); }
    }

    public async Task<string> GenMoveAsync(int side, double sec)
    {
        if (sec < 1) sec = 1;
        int secInt = (int)Math.Round(sec);
        // time_settings <mainTime> <byoYomiTime> <byoYomiStones>：第三个参数是读秒里的
        // “每 N 子”石子数，必须是整数。以前这里写 0.1/1 都被引擎当参数错误整条拒掉
        // （回 "? Expected int for byo-yomi overtime stones"），于是每步根本没时钟，
        // 引擎按自己的默认预算跑 —— 设 3 秒走 6 秒、设 1 秒也走 6 秒，就是这个问题。
        // 想少扣时间用 engine.cfg 的 lagBuffer，不要动这里的石子数。
        if (secInt != _timeSec)
        {
            var ts = await CmdAsync($"time_settings 0 {secInt} 1");
            if (ts.StartsWith("?")) App.Log($"[engine] time_settings rejected: {ts}");
            else _timeSec = secInt;
        }
        LastGenInfo = "";
        LastGenEval = null;
        lock (_genLock) _genEvalTmp = null;
        _genCaptureAt = Environment.TickCount64;
        _captureGen = true;
        try
        {
            // kata-genmove_analyze：照样下一手，同时每 200ms 吐一行 info。
            // 最后一行就是这一手决策时对“当前这个局面”的估值（行棋方视角），
            // 正好拿来画胜率曲线——不用再单开分析引擎复算一遍。
            return await CmdAsync("kata-genmove_analyze " + (side == 1 ? "b" : "w") + " 20", (int)((sec + 90) * 1000));
        }
        finally
        {
            _captureGen = false;
            lock (_genLock) LastGenEval = _genEvalTmp;
        }
    }

    /// <summary>genmove 会真的改变引擎局面，增量缓存必须作废，下次整盘重摆。</summary>
    public void InvalidatePosition()
    {
        lock (_posLock) { _posTags = null; _posSize = -1; }
    }

    public Task<string> StartAnalysisAsync(int intervalMs)
    {
        // 换局面/重新开始分析时先清空上一次的分析快照，
        // 否则调用方第一帧读到的还是上一个局面的 visits / winrate（曲线会滞后一手，数值也对不上）。
        lock (_anaLock) _ana = new Analysis();
        _anaEpochStartTicks = Environment.TickCount64;
        int centi = Math.Clamp(intervalMs / 10, 5, 100);
        return CmdAsync($"kata-analyze {centi} maxmoves 12");
    }

    /// <summary>把时钟调到“基本不限”，让 kata-analyze 不会被之前探针留下的 1 秒时钟掐掉。</summary>
    public async Task ClearClockAsync()
    {
        if (!Running) return;
        await CmdAsync("time_settings 0 86400 1", 5000);
        _timeSec = -1;
    }

    public async Task StopAnalysisAsync()
    {
        if (!Running) return;
        await CmdAsync("version", 2000);
        // kata-analyze 被任何新命令打断时都会额外吐一个 "=" 空响应，
        // 这里留一段时间让它进入待读队列，下一条命令拿锁时会先清空队列，避免串位。
        await Task.Delay(40);
        lock (_anaLock) _ana.Busy = false;
    }

    public void Stop()
    {
        try
        {
            if (_proc is { HasExited: false })
            {
                try { _proc.StandardInput.WriteLine("quit"); _proc.StandardInput.Flush(); } catch { }
                if (!_proc.WaitForExit(2000)) _proc.Kill();
            }
        }
        catch { }
        finally
        {
            _proc?.Dispose();
            _proc = null;
            _key = "";
        }
    }
}
