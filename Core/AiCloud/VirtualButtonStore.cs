// 虚拟按键数据：用户在网易云游戏客户端画面上框选附着的虚拟按键。
// 每个按键 = 模板图（用于本地识别）+ 点击位置（识别命中后 SendInput 点击）。
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Threading;

namespace BetterGenshinImpact.Core.AiCloud
{
    /// <summary>一个框选出来的虚拟按键。</summary>
    public sealed class VirtualButton
    {
        public string Name { get; set; } = "按键";
        public byte[] Template { get; set; } = Array.Empty<byte>(); // BGR 数组（模板像素）
        public int Width { get; set; }
        public int Height { get; set; }
        public Point ClickOffset { get; set; } = new Point(0, 0); // 点击位置相对模板左上角的偏移

        /// <summary>按键所在窗口句柄（客户区坐标换算用）。</summary>
        public IntPtr FrameHwnd { get; set; }

        /// <summary>命中后的冷却防止连点（默认 800ms）。</summary>
        public int CooldownMs { get; set; } = 800;
        private long _lastHit;

        public bool IsCoolingDown()
        {
            var now = Environment.TickCount;
            return _lastHit != 0 && now - _lastHit < CooldownMs;
        }

        public void MarkHit() => _lastHit = Environment.TickCount;
    }

    /// <summary>虚拟按键清单（本地模板匹配识别，AI 决策时可用这些像素坐标）。</summary>
    public sealed class VirtualButtonStore
    {
        private readonly List<VirtualButton> _buttons = new List<VirtualButton>();
        private readonly ReaderWriterLockSlim _lock = new ReaderWriterLockSlim();

        public IReadOnlyList<VirtualButton> All
        {
            get { _lock.EnterReadLock(); try { return _buttons.ToArray(); } finally { _lock.ExitReadLock(); } }
        }

        public void Add(VirtualButton btn)
        {
            _lock.EnterWriteLock();
            try { _buttons.Add(btn); } finally { _lock.ExitWriteLock(); }
        }

        public void Clear()
        {
            _lock.EnterWriteLock();
            try { _buttons.Clear(); } finally { _lock.ExitWriteLock(); }
        }

        /// <summary>
        /// 在一帧 BGR 截图里找所有虚拟按键（归一化互相关 NCC，纯 C# unsafe，10~30ms 一帧）。
        /// 返回 {(button, point)}，point 为模板左上角在截图中的像素坐标。
        /// </summary>
        public List<MatchResult> MatchAll(byte[] bgrFrame, int frameW, int frameH, double threshold = 0.90)
        {
            var results = new List<MatchResult>();
            _lock.EnterReadLock();
            try
            {
                foreach (var btn in _buttons)
                {
                    if (btn.IsCoolingDown()) continue;
                    var hit = MatchSingle(bgrFrame, frameW, frameH, btn, threshold);
                    if (hit != null) results.Add(hit);
                }
            }
            finally { _lock.ExitReadLock(); }
            return results;
        }

        private static unsafe MatchResult MatchSingle(byte[] frame, int fw, int fh, VirtualButton btn, double threshold)
        {
            int tw = btn.Width, th = btn.Height;
            if (tw < 6 || th < 6 || tw > fw || th > fh) return null;

            // 灰度化（帧 + 模板）
            var greyFrame = new byte[fw * fh];
            var greyTpl = new byte[tw * th];
            fixed (byte* f = frame)
            fixed (byte* t = btn.Template)
            {
                for (int y = 0; y < fh; y++)
                    for (int x = 0; x < fw; x++)
                    {
                        byte* p = f + (y * fw + x) * 3;
                        greyFrame[y * fw + x] = (byte)((p[0] * 114 + p[1] * 587 + p[2] * 299) / 1000);
                    }
                for (int y = 0; y < th; y++)
                    for (int x = 0; x < tw; x++)
                    {
                        byte* p = t + (y * tw + x) * 3;
                        greyTpl[y * tw + x] = (byte)((p[0] * 114 + p[1] * 587 + p[2] * 299) / 1000);
                    }
            }

            // 模板统计量
            double tSum = 0;
            for (int i = 0; i < greyTpl.Length; i++) tSum += greyTpl[i];
            double tMean = tSum / greyTpl.Length;
            double tVar = 0;
            for (int i = 0; i < greyTpl.Length; i++) { double d = greyTpl[i] - tMean; tVar += d * d; }
            if (tVar < 1e-6) return null;
            double tStd = Math.Sqrt(tVar);

            MatchResult best = null;
            int step = tw > 48 || th > 48 ? 2 : 1;
            for (int oy = 0; oy <= fh - th; oy += step)
                for (int ox = 0; ox <= fw - tw; ox += step)
                {
                    double sum = 0, sumSq = 0, sumT = 0;
                    for (int y = 0; y < th; y++)
                    {
                        int rowF = (oy + y) * fw + ox;
                        int rowT = y * tw;
                        for (int x = 0; x < tw; x++)
                        {
                            byte b = greyFrame[rowF + x];
                            double t = greyTpl[rowT + x] - tMean;
                            sum += b; sumSq += (double)b * b; sumT += t * b;
                        }
                    }
                    double n = tw * th;
                    double sMean = sum / n;
                    double sVar = sumSq / n - sMean * sMean;
                    if (sVar < 1e-6) continue;
                    double sStd = Math.Sqrt(sVar);
                    double denom = sStd * tStd * n;
                    if (denom < 1e-6) continue;
                    double ncc = (sumT - sMean * tMean * n) / denom;
                    if (best == null || ncc > best.Score) best = new MatchResult { Score = ncc, Button = btn, Point = new Point(ox, oy) };
                }

            if (best == null || best.Score < threshold) return null;
            btn.MarkHit();
            return best;
        }
    }

    public sealed class MatchResult
    {
        public double Score;
        public VirtualButton Button;
        public Point Point;
    }
}
