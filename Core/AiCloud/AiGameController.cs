// AI 执行循环：
//   1. BitBlt 截网易云游戏客户端窗口（Win7 兼容，~5ms）
//   2. 本地 NCC 识别用户配置的虚拟按键（~15ms，不消耗 token）
//   3. 云端 AI 低频宏观决策（每 3~5 秒一次，只发关键画面省 token）
//   4. SendInput 点击 AI 给出的像素坐标（Fischless.WindowsInput，~1ms）
// 响应节奏：本地识别每帧跑（快），云端 AI 只做"下一步做什么"（慢但省 token）。
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.AiCloud;
using Fischless.WindowsInput;

namespace BetterGenshinImpact.Core.AiCloud
{
    /// <summary>AI 玩原神的主循环控制器。</summary>
    public sealed class AiGameController : IDisposable
    {
        private readonly IntPtr _gameHwnd;
        private readonly CloudAiService _ai;
        private readonly VirtualButtonStore _buttons;
        private readonly InputSimulator _sim = new InputSimulator();
        private CancellationTokenSource _cts;
        private Task _loop;
        private volatile bool _running;

        public bool IsRunning => _running;
        public string LastStatus { get; private set; } = "";

        public AiGameController(IntPtr gameHwnd, AiProviderConfig aiConfig, VirtualButtonStore buttons)
        {
            _gameHwnd = gameHwnd;
            _ai = new CloudAiService(aiConfig);
            _buttons = buttons;
        }

        public void Start()
        {
            if (_running) return;
            _cts = new CancellationTokenSource();
            _running = true;
            _loop = Task.Run(() => Run(_cts.Token));
        }

        public void Stop()
        {
            if (!_running) return;
            _cts.Cancel();
            _running = false;
        }

        private async Task Run(CancellationToken ct)
        {
            var history = new System.Text.StringBuilder();
            int aiDecisionGapMs = 4000;   // AI 每 4 秒决策一次（省 token）
            long nextAiCall = 0;
            int aiFailStreak = 0;        // 连续失败计数（熔断器）

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    // 1) 截图（BitBlt，Win7 兼容）
                    var bmp = CaptureWindow(_gameHwnd);
                    if (bmp == null) { LastStatus = "截图失败"; Thread.Sleep(200); continue; }

                    var frameBytes = BitmapToBgrBytes(bmp);
                    int w = bmp.Width, h = bmp.Height;

                    // 2) 本地识别虚拟按键（每轮都跑，快）
                    var hits = _buttons.MatchAll(frameBytes, w, h);
                    if (hits.Count > 0)
                    {
                        LastStatus = $"识别到 {hits.Count} 个虚拟按键";
                        // 本地识别到按键 = 可点击状态，喂给 AI 的提示里带上坐标
                    }

                    // 3) 云端 AI 低频宏观决策（4 秒一次，只发关键信息省 token）
                    long now = Environment.TickCount;
                    if (now >= nextAiCall)
                    {
                        nextAiCall = now + aiDecisionGapMs;
                        aiFailStreak = 0; // 决策成功即复位熔断计数

                        // 截图压缩成 512px 宽（视觉 token 减半）
                        var small = ResizeTo(bmp, 512);
                        byte[] smallBytes = BitmapToJpegBytes(small, 60);

                        var action = await _ai.DecideAsync(smallBytes, history.ToString(), ct);

                        // 4) SendInput 执行（本地 1ms）
                        ExecuteAction(action);
                        history.AppendLine($"[{DateTime.Now:HH:mm:ss}] {action.Kind}@{action.X},{action.Y}");
                        if (history.Length > 400)
                            history.Remove(0, history.Length - 400); // 固定截断到 400 字符上限
                        LastStatus = $"AI 决策：{action.Kind} @({action.X},{action.Y})";
                    }
                    else
                    {
                        // 非决策分支：固定 50ms 节流（截图+匹配约 60~90ms 一轮 ≈ 12~16fps）
                        Thread.Sleep(50);
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    aiFailStreak++;
                    if (aiFailStreak >= 5)
                    {
                        // 熔断：连续失败 5 次 → 冷却 10 秒，避免 API 挂掉时空转重试
                        aiFailStreak = 0;
                        nextAiCall = Environment.TickCount + 10000;
                        LastStatus = "AI 连续失败，已熔断冷却 10 秒：" + ex.Message;
                        Thread.Sleep(2000);
                    }
                    else
                    {
                        LastStatus = "出错：" + ex.Message;
                        Thread.Sleep(500);
                    }
                }
            }
        }

        /// <summary>BitBlt 截窗口客户区（失败回退 PrintWindow，Win7 兼容）。</summary>
        private static Bitmap CaptureWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return null;
            if (!Win32Api.GetClientRect(hwnd, out var rc)) return null;
            int w = rc.right - rc.left, h = rc.bottom - rc.top;
            if (w <= 0 || h <= 0) return null;
            var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            var g = Graphics.FromImage(bmp);
            IntPtr hdc = g.GetHdc();
            bool ok = Win32Api.BitBlt(hdc, 0, 0, w, h, Win32Api.GetDC(hwnd), 0, 0, 0x00CC0020);
            g.ReleaseHdc(hdc);
            g.Dispose();
            if (!ok || IsBlack(bmp)) return PrintWindowFallback(hwnd, w, h);
            return bmp;
        }

        private static Bitmap PrintWindowFallback(IntPtr hwnd, int w, int h)
        {
            var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            var g = Graphics.FromImage(bmp);
            IntPtr hdc = g.GetHdc();
            Win32Api.PrintWindow(hwnd, hdc, 0);
            g.ReleaseHdc(hdc);
            g.Dispose();
            return bmp;
        }

        private static bool IsBlack(Bitmap bmp)
        {
            long dark = 0;
            for (int y = 0; y < bmp.Height; y += Math.Max(1, bmp.Height / 16))
                for (int x = 0; x < bmp.Width; x += Math.Max(1, bmp.Width / 16))
                    if (bmp.GetPixel(x, y).ToArgb() < 0x202020) dark++;
            return dark > 0 && dark * 3 >= 32;
        }

        private static byte[] BitmapToBgrBytes(Bitmap bmp)
        {
            var bd = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height),
                ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            var bytes = new byte[bmp.Width * bmp.Height * 3];
            System.Runtime.InteropServices.Marshal.Copy(bd.Scan0, bytes, 0, bytes.Length);
            bmp.UnlockBits(bd);
            return bytes;
        }

        private static byte[] BitmapToJpegBytes(Bitmap bmp, int quality)
        {
            using var ms = new MemoryStream();
            var enc = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders()[1]; // JPEG
            var parms = new EncoderParameters(1);
            parms.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
            bmp.Save(ms, enc, parms);
            return ms.ToArray();
        }

        private static Bitmap ResizeTo(Bitmap src, int targetW)
        {
            int targetH = (int)(src.Height * ((double)targetW / src.Width));
            var dst = new Bitmap(targetW, targetH);
            using (var g = Graphics.FromImage(dst))
                g.DrawImage(src, 0, 0, targetW, targetH);
            return dst;
        }

        /// <summary>执行单个动作（用户指令拆解后的原子动作）。</summary>
        public void ExecuteOne(AiAction action) => ExecuteAction(action);

        private void ExecuteAction(AiAction action)
        {
            switch (action.Kind)
            {
                case "click":
                    {
                        int x = action.X, y = action.Y;
                        ClientToScreen(ref x, ref y);
                        _sim.Mouse.MoveMouseTo(x * 65535f / ScreenW(), y * 65535f / ScreenH())
                             .LeftButtonClick();
                    }
                    break;
                case "wait":
                    Thread.Sleep(Math.Max(100, action.DurationMs));
                    break;
                case "drag":
                    {
                        int x = action.X, y = action.Y;
                        ClientToScreen(ref x, ref y);
                        _sim.Mouse.MoveMouseTo(x * 65535f / ScreenW(), y * 65535f / ScreenH())
                             .LeftButtonDown();
                        Thread.Sleep(120);
                        _sim.Mouse.LeftButtonUp();
                    }
                    break;
            }
        }

        private void ClientToScreen(ref int x, ref int y)
        {
            Win32Api.ClientToScreen(_gameHwnd, ref x, ref y);
        }

        private static int ScreenW() => Win32Api.GetSystemMetrics(0);
        private static int ScreenH() => Win32Api.GetSystemMetrics(1);

        public void Dispose()
        {
            Stop();
            _ai.Dispose();
        }
    }

    /// <summary>Win32 P/Invoke 集中点（BitBlt / PrintWindow / ClientToScreen）。</summary>
    internal static class Win32Api
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern IntPtr GetDC(IntPtr hWnd);

        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        public static extern bool BitBlt(IntPtr hdc, int xDest, int yDest, int w, int h, IntPtr hdcSrc, int xSrc, int ySrc, int rop);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, int nFlags);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool ClientToScreen(IntPtr hWnd, ref int x, ref int y);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern int GetSystemMetrics(int nIndex);

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        public struct RECT { public int left, top, right, bottom; }
    }
}
