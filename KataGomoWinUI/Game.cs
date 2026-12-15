using System;
using System.Collections.Generic;

namespace KataGomoWinUI;

public class MoveRec
{
    public int X, Y, Side;
    public long Ms;
    public MoveRec(int x, int y, int side, long ms = 0) { X = x; Y = y; Side = side; Ms = ms; }
}

/// <summary>一局棋：手数列表、复盘位置、重做栈、执子、计时、结果。</summary>
public class Game
{
    public int Size = 15;
    public RuleKind Rule = RuleKind.Freestyle;
    public int Human = 1;                 // 1 人执黑 2 人执白 0 双 AI
    public List<MoveRec> Moves = new();
    public List<MoveRec> RedoStack = new();
    public string Result = "";
    public int Ply;                       // 复盘显示到第几手
    public bool Editing;                  // 摆子 / 屏蔽模式
    public int PerMoveMs = 3000, TotalMs;
    public long BlackLeft, WhiteLeft;

    public int Side => Moves.Count % 2 == 0 ? 1 : 2;
    public int ViewCount => Editing ? Moves.Count : Math.Min(Ply, Moves.Count);
    public bool Over => Result != "";

    public Board BuildBoard(int upto)
    {
        var b = new Board(Size);
        int n = Math.Min(upto, Moves.Count);
        for (int i = 0; i < n; i++) { var m = Moves[i]; b.Place(m.X, m.Y, m.Side); }
        return b;
    }

    public Board ViewBoard() => BuildBoard(ViewCount);

    public void Reset(int size, RuleKind rule, int human, int perMoveMs, int totalMs)
    {
        Size = size; Rule = rule; Human = human;
        Moves.Clear(); RedoStack.Clear(); Result = ""; Ply = 0; Editing = false;
        PerMoveMs = perMoveMs; TotalMs = totalMs;
        BlackLeft = WhiteLeft = totalMs;
    }

    /// <summary>落子，返回错误信息或 null。</summary>
    public string? Apply(int x, int y)
    {
        if (Over) return "对局已结束";
        var b = BuildBoard(Moves.Count);
        if (b.At(x, y) != 0) return "这里已有棋子";
        int side = Side;
        if ((Rule == RuleKind.Renju || Rule == RuleKind.Standard) && side == 1)
        {
            var (f, why) = b.Forbidden(x, y, Rule);
            if (f) return "禁手：" + why;
        }
        Moves.Add(new MoveRec(x, y, side));
        Ply = Moves.Count;
        RedoStack.Clear();
        if (b.IsWin(x, y, side, Rule)) Result = side == 1 ? "B+" : "W+";
        return null;
    }

    public bool Undo()
    {
        if (Moves.Count == 0) return false;
        var m = Moves[^1];
        Moves.RemoveAt(Moves.Count - 1);
        RedoStack.Add(m);
        Ply = Moves.Count;
        Result = "";
        return true;
    }

    public bool Redo()
    {
        if (RedoStack.Count == 0) return false;
        var m = RedoStack[^1];
        RedoStack.RemoveAt(RedoStack.Count - 1);
        Moves.Add(m);
        Ply = Moves.Count;
        if (BuildBoard(Moves.Count).IsWin(m.X, m.Y, m.Side, Rule)) Result = m.Side == 1 ? "B+" : "W+";
        return true;
    }

    /// <summary>摆子：side=0 表示清除该点。</summary>
    public void Edit(int x, int y, int side)
    {
        Ply = Moves.Count;
        if (side == 0)
        {
            for (int i = Moves.Count - 1; i >= 0; i--)
                if (Moves[i].X == x && Moves[i].Y == y) { Moves.RemoveAt(i); break; }
        }
        else if (BuildBoard(Moves.Count).At(x, y) == 0)
            Moves.Add(new MoveRec(x, y, side));
        Result = "";
        RedoStack.Clear();
    }

    public string ResultText()
    {
        if (string.IsNullOrEmpty(Result)) return "";
        return Result switch
        {
            "B+" => "黑胜（连五）",
            "W+" => "白胜（连五）",
            "B+resign" => "白中盘胜",
            "W+resign" => "黑中盘胜",
            "B-timeout" => "白超时胜",
            "W-timeout" => "黑超时胜",
            "draw" => "和棋",
            _ => Result,
        };
    }
}
