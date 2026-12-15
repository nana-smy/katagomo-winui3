using System;
using System.Collections.Generic;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;

namespace KataGomoWinUI;

public class RenderOptions
{
    public int LastX = -1, LastY = -1;
    public int Rot;
    public bool Flip, ShowCoord = true, ShowNum = true, ShowLast = true;
    public List<(int x, int y, string label, bool best)> Candidates = new();
    public HashSet<(int, int)> Blocked = new();
    public List<(int x, int y)> Forbidden = new();
    public List<(int x, int y, int no, bool attacker)> SolveMarks = new();
    public (int x, int y)? Hover;
}

/// <summary>棋盘渲染器：木纹、网格、坐标、棋子、手数、候选点、算杀线路、屏蔽点、禁手点，全部画进一张位图。</summary>
public static class BoardRenderer
{
    private static readonly Random Rng = new(12345);

    private static readonly Dictionary<char, string> Font = BuildFont();

    private static Dictionary<char, string> BuildFont()
    {
        const string keys = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ%.:-+ ";
        var rows = AllGlyphRows();
        var map = new Dictionary<char, string>();
        for (int i = 0; i < keys.Length; i++) map[keys[i]] = rows[i];
        return map;
    }

    public static (int dx, int dy) ToDisplay(int x, int y, int n, int rot, bool flip)
    {
        for (int i = 0; i < rot; i++) { int nx = n - 1 - y, ny = x; x = nx; y = ny; }
        if (flip) x = n - 1 - x;
        return (x, y);
    }

    public static (int x, int y) FromDisplay(int dx, int dy, int n, int rot, bool flip)
    {
        if (flip) dx = n - 1 - dx;
        for (int i = 0; i < rot; i++) { int nx = dy, ny = n - 1 - dx; dx = nx; dy = ny; }
        return (dx, dy);
    }

    public static byte[] RenderPixels(Board board, int W, int H, RenderOptions o, out double cell, out double ox, out double oy)
    {
        int n = board.Size;
        cell = Math.Min(W / (n + 2.4), H / (n + 2.4));
        double side = cell * (n - 1);
        ox = (W - side) / 2;
        oy = (H - side) / 2;

        var buf = new byte[W * H * 4];

        // 木纹：竖向细直纹 + 轻微色带
        double[] band = new double[W];
        for (int x = 0; x < W; x++)
        {
            double u = x / (double)W;
            band[x] = Math.Sin(u * 260) * 0.5 + Math.Sin(u * 910 + 1.3) * 0.25 + Math.Sin(u * 57) * 0.25;
        }
        for (int y = 0; y < H; y++)
        {
            double drift = Math.Sin(y / (double)H * 2.3) * 0.012;
            int shift = (int)(drift * W);
            for (int x = 0; x < W; x++)
            {
                int xi = Math.Min(W - 1, Math.Max(0, x + shift));
                double t = 0.72 + band[xi] * 0.045 + Rng.NextDouble() * 0.035;
                int i = (y * W + x) * 4;
                buf[i] = (byte)Math.Clamp(118 * t + 24, 0, 255);
                buf[i + 1] = (byte)Math.Clamp(170 * t + 32, 0, 255);
                buf[i + 2] = (byte)Math.Clamp(214 * t + 36, 0, 255);
                buf[i + 3] = 255;
            }
        }

        // 边框
        var frame = Color.FromArgb(140, 96, 64, 30);
        Rect(buf, W, H, ox - cell * 0.5, oy - cell * 0.5, side + cell, side + cell, frame, false);

        // 网格（按显示坐标）
        var grid = Color.FromArgb(150, 92, 60, 28);
        for (int i = 0; i < n; i++)
        {
            int px = (int)Math.Round(ox + i * cell);
            int py = (int)Math.Round(oy + i * cell);
            VLine(buf, W, H, px, (int)oy, (int)Math.Round(oy + side), grid);
            HLine(buf, W, H, py, (int)ox, (int)Math.Round(ox + side), grid);
        }

        // 坐标
        if (o.ShowCoord)
        {
            var tc = Color.FromArgb(170, 80, 50, 20);
            int s = Math.Max(1, (int)Math.Round(cell / 16));
            for (int i = 0; i < n; i++)
            {
                int px = (int)Math.Round(ox + i * cell);
                int py = (int)Math.Round(oy + i * cell);
                var (cx, cy) = FromDisplay(i, 0, n, o.Rot, o.Flip);
                string col = GtpEngine.Letters[cx].ToString();
                DrawText(buf, W, H, px, (int)(oy - cell * 0.85), col, s, tc);
                DrawText(buf, W, H, px, (int)(oy + side + cell * 0.85), col, s, tc);
                var (_, ry) = FromDisplay(0, i, n, o.Rot, o.Flip);
                string row = (n - ry).ToString();
                DrawText(buf, W, H, (int)(ox - cell * 0.85), py, row, s, tc);
                DrawText(buf, W, H, (int)(ox + side + cell * 0.85), py, row, s, tc);
            }
        }

        // 星位
        var starC = Color.FromArgb(170, 90, 58, 26);
        foreach (var (sx, sy) in Stars(n))
        {
            var (dx, dy) = ToDisplay(sx, sy, n, o.Rot, o.Flip);
            FillCircle(buf, W, H, ox + dx * cell, oy + dy * cell, Math.Max(2, cell * 0.08), starC);
        }

        // 禁手点（红叉）
        if (o.Forbidden.Count > 0)
        {
            var fc = Color.FromArgb(200, 220, 50, 40);
            foreach (var (fx, fy) in o.Forbidden)
            {
                var (dx, dy) = ToDisplay(fx, fy, n, o.Rot, o.Flip);
                double cx = ox + dx * cell, cy = oy + dy * cell, r = cell * 0.22;
                Line(buf, W, H, cx - r, cy - r, cx + r, cy + r, fc, 2);
                Line(buf, W, H, cx - r, cy + r, cx + r, cy - r, fc, 2);
            }
        }

        // 悬停
        if (o.Hover.HasValue && board.At(o.Hover.Value.x, o.Hover.Value.y) == 0)
        {
            var (hx, hy) = ToDisplay(o.Hover.Value.x, o.Hover.Value.y, n, o.Rot, o.Flip);
            FillCircle(buf, W, H, ox + hx * cell, oy + hy * cell, cell * 0.42, Color.FromArgb(50, 0, 0, 0));
        }

        // 棋子
        double d = cell * 0.92;
        var last = o.LastX >= 0 && o.LastY >= 0 ? ToDisplay(o.LastX, o.LastY, n, o.Rot, o.Flip) : (-1, -1);
        int numScale = Math.Max(1, (int)Math.Round(cell * 0.075));
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                int st = board.At(x, y);
                if (st <= 0) continue;
                var (dx, dy) = ToDisplay(x, y, n, o.Rot, o.Flip);
                double px = ox + dx * cell, py = oy + dy * cell;
                DrawStone(buf, W, H, px, py, d, st == 1);
                if (o.ShowNum)
                {
                    int no = 0;
                    for (int k = 0; k < board.HistoryNumber.Count; k++) if (board.HistoryNumber[k] == (x, y)) { no = k + 1; break; }
                    if (no > 0)
                        DrawText(buf, W, H, (int)px, (int)py - numScale, no.ToString(), numScale,
                            st == 1 ? Color.FromArgb(255, 235, 235, 235) : Color.FromArgb(255, 30, 30, 30));
                }
                if (o.ShowLast && dx == last.Item1 && dy == last.Item2 && !o.ShowNum)
                    Ring(buf, W, H, px, py, d * 0.52, Color.FromArgb(255, 255, 200, 96), Math.Max(1.5, cell * 0.05));
            }

        // 算杀线路
        if (o.SolveMarks.Count > 0)
        {
            foreach (var (mx, my, no, attacker) in o.SolveMarks)
            {
                var (dx, dy) = ToDisplay(mx, my, n, o.Rot, o.Flip);
                double px = ox + dx * cell, py = oy + dy * cell;
                FillCircle(buf, W, H, px, py, cell * 0.46, attacker ? Color.FromArgb(235, 30, 140, 70) : Color.FromArgb(235, 230, 140, 20));
                Ring(buf, W, H, px, py, cell * 0.46, Color.FromArgb(255, 255, 255, 255), Math.Max(1.5, cell * 0.05));
                DrawText(buf, W, H, (int)px, (int)py - numScale, no.ToString(), numScale, Color.FromArgb(255, 255, 255, 255));
            }
        }

        // 分析候选点
        if (o.Candidates.Count > 0)
        {
            int cs = Math.Max(1, (int)Math.Round(cell * 0.062));
            foreach (var (cxd, cyd, label, best) in o.Candidates)
            {
                var (dx, dy) = ToDisplay(cxd, cyd, n, o.Rot, o.Flip);
                double px = ox + dx * cell, py = oy + dy * cell;
                if (string.IsNullOrEmpty(label))
                {
                    // 只有“点”：最佳点实心深蓝，其余半透明小圆点，不写字，绝不会和棋子编号叠字
                    double rr = cell * (best ? 0.30 : 0.20);
                    FillCircle(buf, W, H, px, py, rr, best ? Color.FromArgb(215, 0, 100, 190) : Color.FromArgb(130, 60, 130, 210));
                    Ring(buf, W, H, px, py, rr, Color.FromArgb(225, 255, 255, 255), Math.Max(1.2, cell * 0.045));
                }
                else
                {
                    double r = cell * (best ? 0.46 : 0.36);
                    FillCircle(buf, W, H, px, py, r, best ? Color.FromArgb(190, 0, 100, 190) : Color.FromArgb(140, 60, 130, 210));
                    Ring(buf, W, H, px, py, r, Color.FromArgb(230, 255, 255, 255), Math.Max(1.5, cell * 0.05));
                    DrawText(buf, W, H, (int)px, (int)py - cs, label, cs, Color.FromArgb(255, 255, 255, 255), Color.FromArgb(160, 0, 0, 0));
                }
            }
        }

        // 屏蔽点
        if (o.Blocked.Count > 0)
        {
            var bc = Color.FromArgb(220, 220, 40, 40);
            foreach (var (bx, by) in o.Blocked)
            {
                var (dx, dy) = ToDisplay(bx, by, n, o.Rot, o.Flip);
                double px = ox + dx * cell, py = oy + dy * cell, r = cell * 0.3;
                Line(buf, W, H, px - r, py - r, px + r, py + r, bc, Math.Max(2, cell * 0.08));
                Line(buf, W, H, px - r, py + r, px + r, py - r, bc, Math.Max(2, cell * 0.08));
            }
        }

        return buf;
    }

    private static List<(int, int)> Stars(int n)
    {
        var l = new List<(int, int)>();
        if (n >= 19) l.AddRange(new[] { (3, 3), (9, 3), (15, 3), (3, 9), (9, 9), (15, 9), (3, 15), (9, 15), (15, 15) });
        else if (n >= 15) l.AddRange(new[] { (3, 3), (11, 3), (7, 7), (3, 11), (11, 11) });
        else l.Add((n / 2, n / 2));
        return l;
    }

    private static void DrawStone(byte[] buf, int W, int H, double px, double py, double d, bool black)
    {
        double r = d / 2;
        FillCircle(buf, W, H, px + r * 0.16, py + r * 0.22, r * 1.06, Color.FromArgb(18, 40, 20, 0));
        FillCircle(buf, W, H, px + r * 0.15, py + r * 0.21, r * 1.02, Color.FromArgb(26, 40, 20, 0));
        FillCircle(buf, W, H, px + r * 0.14, py + r * 0.20, r * 0.98, Color.FromArgb(34, 40, 20, 0));

        double gx = px - r * 0.32, gy = py - r * 0.36;
        int minX = Math.Max(0, (int)(px - r)), maxX = Math.Min(W - 1, (int)(px + r));
        int minY = Math.Max(0, (int)(py - r)), maxY = Math.Min(H - 1, (int)(py + r));
        for (int y = minY; y <= maxY; y++)
            for (int x = minX; x <= maxX; x++)
            {
                double dx = x - px, dy = y - py;
                double dist = Math.Sqrt(dx * dx + dy * dy);
                if (dist > r) continue;
                double t = dist / r;
                double hdx = x - gx, hdy = y - gy;
                double hd = Math.Sqrt(hdx * hdx + hdy * hdy) / r;
                double hi = Math.Exp(-hd * hd * 3.5);
                byte rr, gg, bb;
                if (black)
                {
                    rr = (byte)Math.Clamp(14 + t * 10 + hi * 110, 0, 255);
                    gg = (byte)Math.Clamp(16 + t * 10 + hi * 110, 0, 255);
                    bb = (byte)Math.Clamp(20 + t * 12 + hi * 112, 0, 255);
                }
                else
                {
                    rr = (byte)Math.Clamp(236 - t * 22 + hi * 18, 0, 255);
                    gg = (byte)Math.Clamp(238 - t * 22 + hi * 18, 0, 255);
                    bb = (byte)Math.Clamp(242 - t * 20 + hi * 16, 0, 255);
                }
                int i = (y * W + x) * 4;
                buf[i] = bb; buf[i + 1] = gg; buf[i + 2] = rr; buf[i + 3] = 255;
            }
    }

    // ---------- 基础图元 ----------

    private static void FillCircle(byte[] buf, int W, int H, double px, double py, double r, Color c)
    {
        int minX = Math.Max(0, (int)(px - r)), maxX = Math.Min(W - 1, (int)(px + r));
        int minY = Math.Max(0, (int)(py - r)), maxY = Math.Min(H - 1, (int)(py + r));
        for (int y = minY; y <= maxY; y++)
            for (int x = minX; x <= maxX; x++)
            {
                double dx = x - px, dy = y - py;
                if (dx * dx + dy * dy > r * r) continue;
                Blend(buf, W, H, x, y, c);
            }
    }

    private static void Ring(byte[] buf, int W, int H, double px, double py, double r, Color c, double thick)
    {
        double inner = r - thick;
        int minX = Math.Max(0, (int)(px - r)), maxX = Math.Min(W - 1, (int)(px + r));
        int minY = Math.Max(0, (int)(py - r)), maxY = Math.Min(H - 1, (int)(py + r));
        for (int y = minY; y <= maxY; y++)
            for (int x = minX; x <= maxX; x++)
            {
                double dx = x - px, dy = y - py;
                double dd = dx * dx + dy * dy;
                if (dd > r * r || dd < inner * inner) continue;
                Blend(buf, W, H, x, y, c);
            }
    }

    private static void Rect(byte[] buf, int W, int H, double x0, double y0, double w, double h, Color c, bool fill)
    {
        int ax = (int)Math.Round(x0), ay = (int)Math.Round(y0), bx = (int)Math.Round(x0 + w), by = (int)Math.Round(y0 + h);
        for (int y = Math.Max(0, ay); y <= Math.Min(H - 1, by); y++)
            for (int x = Math.Max(0, ax); x <= Math.Min(W - 1, bx); x++)
            {
                if (!fill && x > ax && x < bx && y > ay && y < by) continue;
                Blend(buf, W, H, x, y, c);
            }
    }

    private static void Line(byte[] buf, int W, int H, double x0, double y0, double x1, double y1, Color c, double thick)
    {
        int steps = (int)Math.Max(Math.Abs(x1 - x0), Math.Abs(y1 - y0)) + 1;
        for (int i = 0; i <= steps; i++)
        {
            double t = steps == 0 ? 0 : i / (double)steps;
            double x = x0 + (x1 - x0) * t, y = y0 + (y1 - y0) * t;
            FillCircle(buf, W, H, x, y, thick / 2, c);
        }
    }

    private static void VLine(byte[] buf, int W, int H, int x, int y0, int y1, Color c)
    {
        for (int y = y0; y <= y1; y++) Blend(buf, W, H, x, y, c);
    }

    private static void HLine(byte[] buf, int W, int H, int y, int x0, int x1, Color c)
    {
        for (int x = x0; x <= x1; x++) Blend(buf, W, H, x, y, c);
    }

    private static void Blend(byte[] buf, int W, int H, int x, int y, Color c)
    {
        if (x < 0 || y < 0 || x >= W || y >= H) return;
        double a = c.A / 255.0;
        int i = (y * W + x) * 4;
        buf[i] = (byte)(buf[i] * (1 - a) + c.B * a);
        buf[i + 1] = (byte)(buf[i + 1] * (1 - a) + c.G * a);
        buf[i + 2] = (byte)(buf[i + 2] * (1 - a) + c.R * a);
        buf[i + 3] = 255;
    }

    // ---------- 5x7 像素字体 ----------

    private static void DrawText(byte[] buf, int W, int H, int cx, int cy, string text, int scale, Color c, Color? outline = null)
    {
        if (scale < 1 || text.Length == 0) return;
        int gw = 5 * scale, gap = scale;
        int totalW = text.Length * gw + (text.Length - 1) * gap;
        int x0 = cx - totalW / 2, y0 = cy - (7 * scale) / 2;
        for (int pass = 0; pass < (outline.HasValue ? 2 : 1); pass++)
        {
            int ox = pass == 0 && outline.HasValue ? scale : 0;
            int oy = pass == 0 && outline.HasValue ? scale : 0;
            var col = pass == 0 && outline.HasValue ? outline.Value : c;
            for (int k = 0; k < text.Length; k++)
            {
                string? g = Lookup(text[k]);
                if (g != null)
                {
                    for (int row = 0; row < 7; row++)
                        for (int colm = 0; colm < 5; colm++)
                        {
                            if (g[row * 5 + colm] != '1') continue;
                            for (int yy = 0; yy < scale; yy++)
                                for (int xx = 0; xx < scale; xx++)
                                    Blend(buf, W, H, x0 + k * (gw + gap) + colm * scale + xx + ox, y0 + row * scale + yy + oy, col);
                        }
                }
            }
        }
    }

    private static string? Lookup(char ch) =>
        Font.TryGetValue(char.ToUpperInvariant(ch), out var g) ? g : null;

    private static string[] AllGlyphRows() => new[]
    {
        "01110100011001110101110011000101110", "00100011000010000100001000010001110", "01110100010000100010001000100011111",
        "11111000100010000010000011000101110", "00010001100101010010111110001000010", "11111100001111000001000011000101110",
        "00110010001000011110100011000101110", "11111000010001000100010000100001000", "01110100011000101110100011000101110",
        "01110100011000101111000010001001100", "01110100011000111111100011000110001", "11110100011000111110100011000111110",
        "01110100011000010000100001000101110", "11110100011000110001100011000111110", "11111100001000011110100001000011111",
        "11111100001000011110100001000010000", "01110100011000010111100011000101111", "10001100011000111111100011000110001",
        "01110001000010000100001000010001110", "00111000100001000010001001001001100", "10001100101010011000101001001010001",
        "10000100001000010000100001000011111", "10001110111010110101100011000110001", "10001110011010110011100011000110001",
        "01110100011000110001100011000101110", "11110100011000111110100001000010000", "01110100011000110001101001001001101",
        "11110100011000111110101001001010001", "01111100001000001110000010001111110", "11111001000010000100001000010001000",
        "10001100011000110001100011000101110", "10001100011000110001100010101000100", "10001100011000110101101011101110001",
        "10001100010101000100010101000110001", "10001100010101000100001000010000100", "11111000010001000100010001000011111",
        "11001110100001000100010000101110011", "00000000000000000000000000110001100", "00000011000110000000011000110000000",
        "00000000000000001110000000000000000", "00000001000010011111001000010000000", "00000000000000000000000000000000000",
    };
}
