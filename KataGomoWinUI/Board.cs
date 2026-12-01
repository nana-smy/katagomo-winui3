using System.Collections.Generic;

namespace KataGomoWinUI;

public enum RuleKind { Freestyle = 0, Standard = 1, Renju = 2 }

public class Board
{
    public int Size { get; }
    public readonly sbyte[,] Cells;
    public readonly List<(int X, int Y, int Side)> History = new();

    public Board(int size)
    {
        Size = size;
        Cells = new sbyte[size, size];
    }

    public void Clear() { System.Array.Clear(Cells); History.Clear(); }

    public bool Place(int x, int y, int side)
    {
        if (x < 0 || y < 0 || x >= Size || y >= Size) return false;
        if (Cells[y, x] != 0) return false;
        Cells[y, x] = (sbyte)side;
        History.Add((x, y, side));
        return true;
    }

    public (int X, int Y, int Side)? Last => History.Count == 0 ? null : History[^1];

    public bool Undo()
    {
        if (History.Count == 0) return false;
        var m = History[^1];
        Cells[m.Y, m.X] = 0;
        History.RemoveAt(History.Count - 1);
        return true;
    }

    private static readonly (int dx, int dy)[] Dirs = { (1, 0), (0, 1), (1, 1), (1, -1) };

    private int CountDir(int x, int y, int dx, int dy, int side)
    {
        int n = 0;
        int cx = x + dx, cy = y + dy;
        while (cx >= 0 && cy >= 0 && cx < Size && cy < Size && Cells[cy, cx] == side)
        { n++; cx += dx; cy += dy; }
        return n;
    }

    public bool IsWin(int x, int y, int side, RuleKind rule)
    {
        foreach (var d in Dirs)
        {
            int len = 1 + CountDir(x, y, d.dx, d.dy, side) + CountDir(x, y, -d.dx, -d.dy, side);
            if (rule == RuleKind.Standard)
            {
                if (len > 5) continue;
                if (len == 5) return true;
            }
            else
            {
                if (len >= 5) return true;
            }
        }
        return false;
    }

    /// <summary>简化的禁手判断（有禁手规则下的黑方）：长连 / 双四 / 双三。</summary>
    public bool IsForbidden(int x, int y)
    {
        foreach (var d in Dirs)
        {
            int len = 1 + CountDir(x, y, d.dx, d.dy, 1) + CountDir(x, y, -d.dx, -d.dy, 1);
            if (len >= 6) return true;
        }
        return CountFours(x, y) >= 2 || CountThrees(x, y) >= 2;
    }

    private int CountFours(int x, int y)
    {
        int cnt = 0;
        foreach (var d in Dirs)
        {
            int a = CountDir(x, y, d.dx, d.dy, 1);
            int b = CountDir(x, y, -d.dx, -d.dy, 1);
            if (a + b + 1 == 5) cnt++;
        }
        return cnt;
    }

    private int CountThrees(int x, int y)
    {
        int cnt = 0;
        foreach (var d in Dirs)
        {
            int a = CountDir(x, y, d.dx, d.dy, 1);
            int b = CountDir(x, y, -d.dx, -d.dy, 1);
            if (a + b + 1 == 4) cnt++;
        }
        return cnt;
    }
}
