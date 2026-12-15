using System;
using System.Collections.Generic;

namespace KataGomoWinUI;

public enum RuleKind { Freestyle = 0, Standard = 1, Renju = 2, Caro = 3 }

/// <summary>纯棋盘：落子、连五、禁手、候选点。坐标 (x=列, y=行)，原点左上。</summary>
public class Board
{
    public int Size { get; }
    public readonly sbyte[] Cells;
    /// <summary>按落子顺序记录的点（用于显示手数）。</summary>
    public readonly List<(int x, int y)> HistoryNumber = new();

    public Board(int size)
    {
        Size = size;
        Cells = new sbyte[size * size];
    }

    public bool Place(int x, int y, int side)
    {
        if (At(x, y) != 0) return false;
        Set(x, y, side);
        HistoryNumber.Add((x, y));
        return true;
    }

    public int At(int x, int y) => x < 0 || y < 0 || x >= Size || y >= Size ? -1 : Cells[y * Size + x];
    public void Set(int x, int y, int v) => Cells[y * Size + x] = (sbyte)v;
    public bool Empty(int x, int y) => At(x, y) == 0;

    public static readonly (int dx, int dy)[] Dirs = { (1, 0), (0, 1), (1, 1), (1, -1) };

    public int RunLen(int x, int y, int dx, int dy, int c)
    {
        int n = 1;
        for (int k = 1; At(x + dx * k, y + dy * k) == c; k++) n++;
        for (int k = 1; At(x - dx * k, y - dy * k) == c; k++) n++;
        return n;
    }

    /// <summary>
    /// 四种规则的成五判定：
    /// 自由 Freestyle —— 五连及以上都算赢；
    /// 标准 Standard —— 五连算赢，白方可长连取胜，黑方长连是禁手（不算赢）；
    /// 连珠 Renju —— 五连算赢，白方可长连取胜，黑方另有长连 / 四四 / 三三禁手；
    /// 卡罗 Caro —— 只有正好五连算赢，六子及以上谁都不算赢。
    /// </summary>
    public bool IsWin(int x, int y, int c, RuleKind rule)
    {
        foreach (var d in Dirs)
        {
            int l = RunLen(x, y, d.dx, d.dy, c);
            switch (rule)
            {
                case RuleKind.Freestyle:
                    if (l >= 5) return true;
                    break;
                case RuleKind.Caro:
                    if (l == 5) return true;
                    break;
                default:                      // Standard / Renju
                    if (l == 5) return true;
                    if (l > 5 && c == 2) return true;
                    break;
            }
        }
        return false;
    }

    public bool Overline(int x, int y)
    {
        foreach (var d in Dirs)
            if (RunLen(x, y, d.dx, d.dy, 1) >= 6) return true;
        return false;
    }

    /// <summary>方向 d 上"再落一子即恰好成五"的空点数（黑棋视角）。</summary>
    private int FivePoints(int x, int y, int dx, int dy)
    {
        int cnt = 0;
        for (int k = -4; k <= 4; k++)
        {
            if (k == 0) continue;
            int px = x + dx * k, py = y + dy * k;
            if (At(px, py) != 0) continue;
            Set(px, py, 1);
            int l = RunLen(px, py, dx, dy, 1);
            Set(px, py, 0);
            if (l == 5) cnt++;
        }
        return cnt;
    }

    /// <summary>黑棋禁手：标准规则只禁长连，连珠规则另外禁四四 / 三三。</summary>
    public (bool forbidden, string why) Forbidden(int x, int y, RuleKind rule = RuleKind.Renju)
    {
        if (At(x, y) != 0) return (false, "");
        Set(x, y, 1);
        int fours = 0, threes = 0;
        foreach (var d in Dirs)
        {
            int n = FivePoints(x, y, d.dx, d.dy);
            if (n >= 1) fours++;
            else
            {
                bool open3 = false;
                for (int k = -4; k <= 4 && !open3; k++)
                {
                    if (k == 0) continue;
                    int px = x + d.dx * k, py = y + d.dy * k;
                    if (At(px, py) != 0) continue;
                    Set(px, py, 1);
                    if (FivePoints(px, py, d.dx, d.dy) >= 2 && RunLen(px, py, d.dx, d.dy, 1) == 4) open3 = true;
                    Set(px, py, 0);
                }
                if (open3) threes++;
            }
        }
        bool over = Overline(x, y);
        Set(x, y, 0);
        if (over) return (true, "长连");
        if (rule == RuleKind.Renju)
        {
            if (fours >= 2) return (true, "四四");
            if (threes >= 2) return (true, "三三");
        }
        return (false, "");
    }

    public bool NearStone(int x, int y, int r)
    {
        for (int dy = -r; dy <= r; dy++)
            for (int dx = -r; dx <= r; dx++)
            {
                int v = At(x + dx, y + dy);
                if (v == 1 || v == 2) return true;
            }
        return false;
    }

    public List<(int x, int y)> ForbiddenPoints(int limit, RuleKind rule = RuleKind.Renju)
    {
        var outp = new List<(int, int)>();
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
            {
                if (At(x, y) != 0 || !NearStone(x, y, 2)) continue;
                if (Forbidden(x, y, rule).forbidden)
                {
                    outp.Add((x, y));
                    if (limit > 0 && outp.Count >= limit) return outp;
                }
            }
        return outp;
    }

    public List<(int x, int y)> CandidateMoves()
    {
        var cs = new List<(int x, int y, int w)>();
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
            {
                if (At(x, y) != 0 || !NearStone(x, y, 2)) continue;
                int w = 0;
                for (int dy = -2; dy <= 2; dy++)
                    for (int dx = -2; dx <= 2; dx++)
                        if (At(x + dx, y + dy) != 0) w += 3 - Math.Abs(dx) - Math.Abs(dy);
                cs.Add((x, y, w));
            }
        cs.Sort((a, b) => b.w.CompareTo(a.w));
        var outp = new List<(int x, int y)>();
        foreach (var c in cs) outp.Add((c.x, c.y));
        return outp;
    }

    /// <summary>简易 Zobrist 哈希，用于开局库键。</summary>
    private static ulong[]? _zob;
    private static ulong[] Zobrist()
    {
        if (_zob != null) return _zob;
        _zob = new ulong[2 * 25 * 25];
        ulong x = 0x9E3779B97F4A7C15UL;
        for (int i = 0; i < _zob.Length; i++)
        {
            x ^= x << 13; x ^= x >> 7; x ^= x << 17;
            _zob[i] = x;
        }
        return _zob;
    }

    public ulong Hash()
    {
        var z = Zobrist();
        ulong h = 0;
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
            {
                int v = At(x, y);
                if (v > 0) h ^= z[(v - 1) * 625 + y * 25 + x];
            }
        return h;
    }
}
