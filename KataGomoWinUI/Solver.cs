using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace KataGomoWinUI;

public class SolverStep
{
    public int X, Y;
    public string Kind = "";   // five / four / three / block / win
    public SolverStep(int x, int y, string kind) { X = x; Y = y; Kind = kind; }
}

/// <summary>本地算杀：VCF（连续冲四）与 VCT-lite（含活三的连续威胁）。</summary>
public class Solver
{
    private readonly Board _b;
    private readonly int _att;
    private readonly HashSet<(int, int)> _blocked;
    private readonly Dictionary<ulong, int> _seen = new();
    private readonly Stopwatch _sw = new();
    private int _maxNodes = 400_000;
    private long _budgetMs;

    public int Nodes;
    public List<SolverStep> Lines = new();

    public Solver(Board b, int attacker, HashSet<(int, int)>? blocked)
    {
        _b = b;
        _att = attacker;
        _blocked = blocked ?? new HashSet<(int, int)>();
    }

    public bool Solve(string mode, int depth, double seconds, out List<SolverStep> lines)
    {
        if (seconds <= 0) seconds = 3;
        _budgetMs = (long)(seconds * 1000);
        _sw.Restart();
        Lines.Clear();
        if (mode == "vct") depth = 6;
        bool ok = Search(depth, mode);
        lines = Lines;
        return ok;
    }

    private bool OutOfBudget() => Nodes > _maxNodes || _sw.ElapsedMilliseconds > _budgetMs;

    private List<(int, int)> Candidates()
    {
        var cs = _b.CandidateMoves();
        cs.RemoveAll(c => _blocked.Contains(c));
        return cs;
    }

    /// <summary>调用前 (x,y) 已落攻击方子：返回"再补一子即成五"的空点。</summary>
    private List<(int, int)> ThreatPoints(int x, int y)
    {
        var outp = new List<(int, int)>();
        var seen = new HashSet<(int, int)>();
        for (int dy = -5; dy <= 5; dy++)
            for (int dx = -5; dx <= 5; dx++)
            {
                int qx = x + dx, qy = y + dy;
                if (_b.At(qx, qy) != 0 || seen.Contains((qx, qy))) continue;
                _b.Set(qx, qy, _att);
                bool w = false;
                foreach (var d in Board.Dirs)
                    if (_b.RunLen(qx, qy, d.dx, d.dy, _att) == 5) { w = true; break; }
                _b.Set(qx, qy, 0);
                if (w) { seen.Add((qx, qy)); outp.Add((qx, qy)); }
            }
        return outp;
    }

    /// <summary>调用前 (x,y) 已落攻击方子：返回"补上即成双五点"的空点。</summary>
    private List<(int, int)> OpenThreePoints(int x, int y)
    {
        var outp = new List<(int, int)>();
        var seen = new HashSet<(int, int)>();
        for (int dy = -5; dy <= 5; dy++)
            for (int dx = -5; dx <= 5; dx++)
            {
                int qx = x + dx, qy = y + dy;
                if (_b.At(qx, qy) != 0 || seen.Contains((qx, qy))) continue;
                _b.Set(qx, qy, _att);
                int n = ThreatPoints(qx, qy).Count;
                _b.Set(qx, qy, 0);
                if (n >= 2) { seen.Add((qx, qy)); outp.Add((qx, qy)); }
            }
        return outp;
    }

    private bool FiveAfter(int x, int y)
    {
        foreach (var d in Board.Dirs)
            if (_b.RunLen(x, y, d.dx, d.dy, _att) == 5) return true;
        return false;
    }

    private bool Search(int depth, string mode)
    {
        Nodes++;
        if (OutOfBudget()) return false;
        ulong h = _b.Hash();
        if (_seen.TryGetValue(h, out int v) && v >= depth) return false;
        _seen[h] = depth;

        foreach (var (x, y) in Candidates())
        {
            _b.Set(x, y, _att);
            if (FiveAfter(x, y))
            {
                Lines.Add(new SolverStep(x, y, "five"));
                Lines.Add(new SolverStep(x, y, "win"));
                _b.Set(x, y, 0);
                return true;
            }
            var q = ThreatPoints(x, y);
            var q3 = mode == "vct" ? OpenThreePoints(x, y) : null;
            if (q.Count >= 2)
            {
                Lines.Add(new SolverStep(x, y, "four"));
                Lines.Add(new SolverStep(q[0].Item1, q[0].Item2, "block"));
                Lines.Add(new SolverStep(q[1].Item1, q[1].Item2, "five"));
                Lines.Add(new SolverStep(x, y, "win"));
                _b.Set(x, y, 0);
                return true;
            }
            if (q.Count == 1)
            {
                if (depth <= 1) { _b.Set(x, y, 0); continue; }
                int qx = q[0].Item1, qy = q[0].Item2;
                _b.Set(qx, qy, 3 - _att);
                int mark = Lines.Count;
                Lines.Add(new SolverStep(x, y, "four"));
                Lines.Add(new SolverStep(qx, qy, "block"));
                if (Search(depth - 1, mode))
                {
                    _b.Set(qx, qy, 0);
                    _b.Set(x, y, 0);
                    return true;
                }
                Lines.RemoveRange(mark, Lines.Count - mark);
                _b.Set(qx, qy, 0);
                _b.Set(x, y, 0);
                continue;
            }
            if (mode == "vct" && q3 != null && q3.Count > 0 && depth > 2)
            {
                Lines.Add(new SolverStep(x, y, "three"));
                Lines.Add(new SolverStep(q3[0].Item1, q3[0].Item2, "block"));
                Lines.Add(new SolverStep(q3[1].Item1, q3[1].Item2, "four"));
                Lines.Add(new SolverStep(x, y, "win"));
                _b.Set(x, y, 0);
                return true;
            }
            _b.Set(x, y, 0);
        }
        return false;
    }
}
