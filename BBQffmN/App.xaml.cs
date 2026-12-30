using System;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using Ffm.Services;

namespace Ffm
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            // 无界面自检：ffm.exe --selftest "视频路径"
            if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--selftest", StringComparison.OrdinalIgnoreCase))
            {
                SelfTest.Run(e.Args[1]);
                Shutdown(0);
                return;
            }

            // 指定区间智能剪辑端到端体检：ffm.exe --smartcase "视频" "起点" "终点|end" "输出"
            if (e.Args.Length >= 5 && string.Equals(e.Args[0], "--smartcase", StringComparison.OrdinalIgnoreCase))
            {
                SelfTest.RunSmartCase(e.Args[1], e.Args[2], e.Args[3], e.Args[4]);
                Shutdown(0);
                return;
            }

            // 时间轴吸附自检：ffm.exe --snaptest ["视频路径"]（路径可省略）
            if (e.Args.Length >= 1 && string.Equals(e.Args[0], "--snaptest", StringComparison.OrdinalIgnoreCase))
            {
                SelfTest.RunSnapTest(e.Args.Length >= 2 ? e.Args[1] : null);
                Shutdown(0);
                return;
            }

            // 操作增强（截点行重排 / 时间框滚轮）纯逻辑自检：ffm.exe --opstest
            if (e.Args.Length >= 1 && string.Equals(e.Args[0], "--opstest", StringComparison.OrdinalIgnoreCase))
            {
                SelfTest.RunOpsTest();
                Shutdown(0);
                return;
            }

            // 画质评估（VMAF）体检：ffm.exe --vmaftest "参考视频" "待测视频" [精度id]
            if (e.Args.Length >= 3 && string.Equals(e.Args[0], "--vmaftest", StringComparison.OrdinalIgnoreCase))
            {
                SelfTest.RunVmafTest(e.Args[1], e.Args[2],
                    e.Args.Length >= 4 ? e.Args[3] : "quick");
                Shutdown(0);
                return;
            }

            // 压缩建议体检：ffm.exe --advicetest "视频" [turbo|fast|standard]
            // （单文件，判有效分辨率 + 试压估体积；不传精度就用上次界面上选的那档）
            if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--advicetest", StringComparison.OrdinalIgnoreCase))
            {
                SelfTest.RunAdviceTest(e.Args[1], e.Args.Length >= 3 ? e.Args[2] : null);
                Shutdown(0);
                return;
            }

            // 预览缓存命中体检：ffm.exe --cachetest "视频" [请求数] [间隔ms]
            if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--cachetest", StringComparison.OrdinalIgnoreCase))
            {
                int n = 200, gap = 30;
                if (e.Args.Length >= 3) int.TryParse(e.Args[2], out n);
                if (e.Args.Length >= 4) int.TryParse(e.Args[3], out gap);
                // 自检 CLI 走的是「早退分支」，默认不会加载配置 —— 但这里必须测用户真实的
                // 宽度 / 预解帧密度 / 线程，否则量出来的是默认 640/4，跟用户看到的现象对不上。
                try { Ffm.Views.ConfigView.LoadOptionsIntoCore(AppCore.Instance); } catch { }
                SelfTest.RunCacheTest(e.Args[1], n, gap);
                Shutdown(0);
                return;
            }

            // 整片预解码体检：ffm.exe --prefetchtest "视频" [观察秒数]
            if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--prefetchtest", StringComparison.OrdinalIgnoreCase))
            {
                int sec = 20;
                if (e.Args.Length >= 3) int.TryParse(e.Args[2], out sec);
                try { Ffm.Views.ConfigView.LoadOptionsIntoCore(AppCore.Instance); } catch { }
                SelfTest.RunPrefetchTest(e.Args[1], sec);
                Shutdown(0);
                return;
            }

            // 全片内存缓存体检：ffm.exe --memfulltest "视频"
            if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--memfulltest", StringComparison.OrdinalIgnoreCase))
            {
                try { Ffm.Views.ConfigView.LoadOptionsIntoCore(AppCore.Instance); } catch { }
                SelfTest.RunMemFullTest(e.Args[1]);
                Shutdown(0);
                return;
            }

            // 全片内存缓存「被打断后还接不接着铺」体检：ffm.exe --meminterrupt "视频"
            if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--meminterrupt", StringComparison.OrdinalIgnoreCase))
            {
                try { Ffm.Views.ConfigView.LoadOptionsIntoCore(AppCore.Instance); } catch { }
                SelfTest.RunMemInterruptTest(e.Args[1]);
                Shutdown(0);
                return;
            }

            // 剪辑任务不该打断全片缓存：ffm.exe --jobcachetest "视频"
            if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--jobcachetest", StringComparison.OrdinalIgnoreCase))
            {
                SelfTest.RunJobCacheTest(e.Args[1]);
                Shutdown(0);
                return;
            }

            // 区间预热「增量补铺」体检：ffm.exe --warmtest "视频" [第一笔ms] [第二笔ms]
            if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--warmtest", StringComparison.OrdinalIgnoreCase))
            {
                double a = 6000, b = 11000;
                if (e.Args.Length >= 3) double.TryParse(e.Args[2], out a);
                if (e.Args.Length >= 4) double.TryParse(e.Args[3], out b);
                try { Ffm.Views.ConfigView.LoadOptionsIntoCore(AppCore.Instance); } catch { }
                SelfTest.RunWarmTest(e.Args[1], a, b);
                Shutdown(0);
                return;
            }

            // 改「内存区间」后是否仍增量：ffm.exe --spantest "视频" [第一笔ms] [第二笔ms]
            if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--spantest", StringComparison.OrdinalIgnoreCase))
            {
                double a = 6000, b = 30000;
                if (e.Args.Length >= 3) double.TryParse(e.Args[2], out a);
                if (e.Args.Length >= 4) double.TryParse(e.Args[3], out b);
                try { Ffm.Views.ConfigView.LoadOptionsIntoCore(AppCore.Instance); } catch { }
                SelfTest.RunSpanTest(e.Args[1], a, b);
                Shutdown(0);
                return;
            }

            // 逐帧微调的精确帧体检：ffm.exe --steptest "视频" [密度]
            if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--steptest", StringComparison.OrdinalIgnoreCase))
            {
                int fps = 10;
                if (e.Args.Length >= 3) int.TryParse(e.Args[2], out fps);
                try { Ffm.Views.ConfigView.LoadOptionsIntoCore(AppCore.Instance); } catch { }
                SelfTest.RunStepTest(e.Args[1], fps);
                Shutdown(0);
                return;
            }

            // 队列不卡 UI 体检：ffm.exe --queuetest [最长等待秒数]
            // （塞一条十几秒的真 ffmpeg 任务进队列，量 UI 线程最长被独占多久）
            if (e.Args.Length >= 1 && string.Equals(e.Args[0], "--queuetest", StringComparison.OrdinalIgnoreCase))
            {
                int sec = 40;
                if (e.Args.Length >= 2) int.TryParse(e.Args[1], out sec);
                SelfTest.RunQueueTest(sec);
                Shutdown(0);
                return;
            }

            // 启动布局体检：ffm.exe --layouttest ["视频"]
            // （量启动 / 载入视频 / 切极简往返 三个阶段的窗口与三列实际宽度）
            if (e.Args.Length >= 1 && string.Equals(e.Args[0], "--layouttest", StringComparison.OrdinalIgnoreCase))
            {
                SelfTest.RunLayoutTest(e.Args.Length >= 2 ? e.Args[1] : null);
                Shutdown(0);
                return;
            }

            // 马赛克体检：ffm.exe --mosaictest
            // （命令是不是真像素化 / 输出有没有被裁剪 / 同路径覆盖 / 延迟执行队列）
            if (e.Args.Length >= 1 && string.Equals(e.Args[0], "--mosaictest", StringComparison.OrdinalIgnoreCase))
            {
                SelfTest.RunMosaicTest();
                Shutdown(0);
                return;
            }

            // 裁剪红框定位体检：ffm.exe --croptest "视频"（素材宽度要 ≠ 预览帧宽度）
            if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--croptest", StringComparison.OrdinalIgnoreCase))
            {
                SelfTest.RunCropTest(e.Args[1]);
                Shutdown(0);
                return;
            }

            // 输出文件夹体检：ffm.exe --outdirtest "视频"
            // （配置启用 → 目标框文件夹换成配置目录、文件名不变；取消 → 回源目录）
            if (e.Args.Length >= 2 && string.Equals(e.Args[0], "--outdirtest", StringComparison.OrdinalIgnoreCase))
            {
                SelfTest.RunOutputDirTest(e.Args[1]);
                Shutdown(0);
                return;
            }

            // 带文件启动：ffm.exe --open "视频路径"（也支持直接把文件拖到 exe 上）
            // --page <名称>：直接打开某一页（调试 / 自动化用），可与 --open 组合
            string openPath = null;
            string openPage = null;
            for (int i = 0; i < e.Args.Length; i++)
            {
                string a = e.Args[i];
                if (string.Equals(a, "--open", StringComparison.OrdinalIgnoreCase) && i + 1 < e.Args.Length)
                    openPath = e.Args[++i];
                else if (string.Equals(a, "--page", StringComparison.OrdinalIgnoreCase) && i + 1 < e.Args.Length)
                    openPage = e.Args[++i];
                else if (openPath == null && File.Exists(a))
                    openPath = a;
            }

            DispatcherUnhandledException += OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += (s, args) =>
            {
                WriteCrash(args.ExceptionObject as Exception, "AppDomain");
            };

            try
            {
                // 先把可配置快捷键读进内存（界面与时间轴都依赖这张表）
                Hotkeys.Load();

                // **关键**：启动即把全部配置读进 AppCore。
                // 配置页是懒加载的（切到「配置」才 new），而「启动 → 直接拖入文件 → 开始剪辑」
                // 这条路径根本不会经过它 —— 以前只有配置页构造时才 PushToCore()，
                // 导致启动即拖入时 SuffixToMp4 / M3u8Mode / UseNvenc 等全是默认值 false，
                // 目标名不改 .mp4、命令里也没有 -allowed_extensions ALL（用户反馈"参数没带上"）。
                // 旧工程没这毛病：构造函数里立刻 IniCache() 回填控件，命令构造时直接读控件状态。
                Ffm.Views.ConfigView.LoadOptionsIntoCore(AppCore.Instance);

                // R96：日志默认实时落盘（每条 AppendLog 立刻写文件，关掉程序也不丢）。
                // 启动这一步顺手把过大的旧日志裁到 1MB 以内，再写一行「启动」分隔，
                // 这样跨会话累积的日志才分得清哪几行是这次写的。
                AppCore.Instance.BeginLogSession();

                // **关键**：队列定时器必须在启动期就常驻启动 —— 对应旧版 Form1() 构造里的
                // InitializeScheduler()。旧版的「开始执行/暂停执行」只是个开关，真正的执行体
                // 由这个 100ms 定时器反复驱动；定时器从开机起就在跑（开关没开时什么都不干）。
                // 因此"勾延迟执行 → 剪辑一次入队 → 不必再点任何按钮，下个周期自动执行"才成立。
                AppCore.Instance.EnsureQueueTicker();

                var win = new MainWindow(openPath, openPage);
                MainWindow = win;
                ShutdownMode = ShutdownMode.OnMainWindowClose;
                win.Show();
            }
            catch (Exception ex)
            {
                WriteCrash(ex, "Startup");
                MessageBox.Show("启动失败：\r\n" + Describe(ex), "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
            }
        }

        private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            WriteCrash(e.Exception, "Dispatcher");
            MessageBox.Show("操作失败：\r\n" + Describe(e.Exception), "错误", MessageBoxButton.OK, MessageBoxImage.Warning);
            e.Handled = true;
        }

        /// <summary>把异常链展开成可读文本</summary>
        internal static string Describe(Exception ex)
        {
            if (ex == null) return "未知错误";

            var sb = new StringBuilder();
            Exception cur = ex;
            int depth = 0;
            while (cur != null && depth < 6)
            {
                sb.AppendLine("[" + cur.GetType().Name + "] " + cur.Message);
                cur = cur.InnerException;
                depth++;
            }
            return sb.ToString();
        }

        /// <summary>把完整异常写入主程序目录下的 crash.log，便于排查</summary>
        internal static void WriteCrash(Exception ex, string source)
        {
            try
            {
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "crash.log");
                var sb = new StringBuilder();
                sb.AppendLine("==================== " + DateTime.Now + " (" + source + ") ====================");
                sb.AppendLine(ex?.ToString() ?? "null");
                sb.AppendLine();
                File.AppendAllText(path, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }
    }
}
