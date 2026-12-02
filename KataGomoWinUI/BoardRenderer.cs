using System;
using System.Collections.Generic;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;

namespace KataGomoWinUI;

/// <summary>
/// 把棋盘画成一张 WriteableBitmap：木纹底、网格、星位、棋子（高光+投影）、最后一手标记。
/// 比每步重建几百个 Shape 更快，也能做出渐变、噪声、阴影。
/// </summary>
public static class BoardRenderer
{
    private static readonly Random Rng = new(12345);

    public static WriteableBitmap Render(Board board, int pixelWidth, int pixelHeight, out double cell, out double ox, out double oy,
        int lastX = -1, int lastY = -1)
    {
        int n = board.Size;
        int W = Math.Max(64, pixelWidth);
        int H = Math.Max(64, pixelHeight);

        cell = Math.Min(W / (n + 2.4), H / (n + 2.4));
        double boardSide = cell * (n - 1);
        ox = (W - boardSide) / 2;
        oy = (H - boardSide) / 2;

        var bmp = new WriteableBitmap(W, H);
        var buf = new byte[W * H * 4];

        // 木纹：横向年轮 + 纵向纹理 + 噪声
        for (int y = 0; y < H; y++)
        {
            double v = y / (double)H;
            double ringPhase = Math.Sin(v * 7.5) * 2.2;
            for (int x = 0; x < W; x++)
            {
                double u = x / (double)W;
                double ring = Math.Sin(u * 38 + ringPhase + Math.Sin(u * 11 + v * 3) * 0.6);
                double grain = Math.Sin(u * 180 + Math.Sin(v * 40) * 1.5) * 0.5 + 0.5;
                double t = 0.62 + ring * 0.07 + grain * 0.05 + Rng.NextDouble() * 0.05;

                byte r = (byte)Math.Clamp(236 * t + 24, 0, 255);
                byte g = (byte)Math.Clamp(196 * t + 18, 0, 255);
                byte b = (byte)Math.Clamp(146 * t + 10, 0, 255);

                int i = (y * W + x) * 4;
                buf[i] = b; buf[i + 1] = g; buf[i + 2] = r; buf[i + 3] = 255;
            }
        }

        // 网格
        var grid = Color.FromArgb(150, 92, 60, 28);
        for (int i = 0; i < n; i++)
        {
            int px = (int)Math.Round(ox + i * cell);
            int py = (int)Math.Round(oy + i * cell);
            VLine(buf, W, H, px, (int)oy, (int)(oy + boardSide), grid);
            HLine(buf, W, H, py, (int)ox, (int)(ox + boardSide), grid);
        }

        // 星位
        var starC = Color.FromArgb(170, 90, 58, 26);
        foreach (var (sx, sy) in Stars(n))
            FillCircle(buf, W, H, ox + sx * cell, oy + sy * cell, Math.Max(2, cell * 0.08), starC);

        // 棋子
        double d = cell * 0.92;
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                int side = board.Cells[y, x];
                if (side == 0) continue;
                DrawStone(buf, W, H, ox + x * cell, oy + y * cell, d, side == 1);
            }

        // 最后一手
        if (lastX >= 0 && lastY >= 0)
            Ring(buf, W, H, ox + lastX * cell, oy + lastY * cell, d * 0.52,
                Color.FromArgb(255, 255, 200, 96), Math.Max(1.5, cell * 0.05));

        using (var s = bmp.PixelBuffer.AsStream()) s.Write(buf, 0, buf.Length);
        return bmp;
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
        FillCircle(buf, W, H, px + r * 0.18, py + r * 0.22, r * 1.02, Color.FromArgb(60, 0, 0, 0));

        double gx = px - r * 0.32, gy = py - r * 0.36;
        int minX = Math.Max(0, (int)(px - r));
        int maxX = Math.Min(W - 1, (int)(px + r));
        int minY = Math.Max(0, (int)(py - r));
        int maxY = Math.Min(H - 1, (int)(py + r));

        for (int y = minY; y <= maxY; y++)
        {
            for (int x = minX; x <= maxX; x++)
            {
                double dx = x - px, dy = y - py;
                double dist = Math.Sqrt(dx * dx + dy * dy);
                if (dist > r) continue;
                double t = dist / r;

                double hdx = x - gx, hdy = y - gy;
                double hd = Math.Sqrt(hdx * hdx + hdy * hdy) / r;
                double hi = Math.Exp(-hd * hd * 2.2);

                byte rr, gg, bb;
                if (black)
                {
                    rr = (byte)Math.Clamp(34 + t * 18 + hi * 90, 0, 255);
                    gg = (byte)Math.Clamp(36 + t * 18 + hi * 90, 0, 255);
                    bb = (byte)Math.Clamp(40 + t * 20 + hi * 90, 0, 255);
                }
                else
                {
                    rr = (byte)Math.Clamp(236 - t * 22 + hi * 18, 0, 255);
                    gg = (byte)Math.Clamp(238 - t * 22 + hi * 18, 0, 255);
                    bb = (byte)Math.Clamp(242 - t * 20 + hi * 16, 0, 255);
                }
                Set(buf, W, x, y, Color.FromArgb(255, rr, gg, bb));
            }
        }
    }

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

    private static void VLine(byte[] buf, int W, int H, int x, int y0, int y1, Color c)
    {
        for (int y = y0; y <= y1; y++) Blend(buf, W, H, x, y, c);
    }

    private static void HLine(byte[] buf, int W, int H, int y, int x0, int x1, Color c)
    {
        for (int x = x0; x <= x1; x++) Blend(buf, W, H, x, y, c);
    }

    private static void Set(byte[] buf, int W, int x, int y, Color c)
    {
        int i = (y * W + x) * 4;
        buf[i] = c.B; buf[i + 1] = c.G; buf[i + 2] = c.R; buf[i + 3] = c.A;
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
}
