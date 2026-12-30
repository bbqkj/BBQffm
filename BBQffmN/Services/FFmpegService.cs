using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Media.Imaging;

namespace Ffm.Services
{
    /// <summary>ffmpeg / ffprobe 进程封装</summary>
    public class FFmpegService
    {
        // ── 进程账本（spawn.log）──────────────────────────────────────────────
        // 「拖预览时 CPU 打满」这类问题，唯一可靠的证据是「同一时刻起了几个 ffmpeg、参数是什么」。
        // 这里把所有 spawn 的**参数**与**持续时长**追加到 exe 目录下的 spawn.log（超过 1MB 自动清空）。
        // 开销只有一行字符串，平时可以一直开着；排查时直接看时间重叠就知道是不是并发。
        private static readonly object _spawnLock = new object();

        internal static void LogSpawn(string s)
        {
            try
            {
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "spawn.log");
                lock (_spawnLock)
                {
                    var fi = new FileInfo(path);
                    if (fi.Exists && fi.Length > 1000000) File.WriteAllText(path, "");
                    File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss.fff") + " " + s + "\r\n");
                }
            }
            catch { }
        }

        /// <summary>ffmpeg.exe 完整路径（与主程序同目录）</summary>
        public string FFmpegPath { get; }

        /// <summary>ffprobe.exe 完整路径（与主程序同目录）</summary>
        public string FFprobePath { get; }

        public FFmpegService()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            FFmpegPath = Path.Combine(baseDir, "ffmpeg.exe");
            FFprobePath = Path.Combine(baseDir, "ffprobe.exe");
        }

        /// <summary>外部工具是否就位</summary>
        public bool ToolsAvailable
        {
            get { return File.Exists(FFmpegPath) && File.Exists(FFprobePath); }
        }

        /// <summary>
        /// 把网络代理写进 ffmpeg / ffprobe 子进程的环境变量。
        /// <para>
        /// 等价于在 cmd 里先 <c>set http_proxy=http://127.0.0.1:7897</c> 再启动 ffmpeg ——
        /// ffmpeg 的 http/https 协议会读 <c>http_proxy</c> 环境变量（libavformat/http.c），
        /// 因此「本地 m3u8 → 远端分片」以及各种远程输入都会自动走代理，
        /// <b>不需要往命令行里加任何参数</b>（命令行保持与旧工程逐参数一致）。
        /// </para>
        /// 未启用代理时什么都不做：<see cref="ProcessStartInfo.EnvironmentVariables"/> 默认
        /// 已继承当前进程环境。
        /// </summary>
        private static void ApplyProxy(ProcessStartInfo psi)
        {
            if (psi == null || psi.UseShellExecute) return;   // UseShellExecute=true 时该属性不可用

            string proxy = FfmConfig.EffectiveProxy;
            if (string.IsNullOrEmpty(proxy)) return;

            // 小写才是 ffmpeg 认的那份；大写一并写上，兼容只读大写的其他命令行工具
            psi.EnvironmentVariables["http_proxy"] = proxy;
            psi.EnvironmentVariables["https_proxy"] = proxy;
            psi.EnvironmentVariables["HTTP_PROXY"] = proxy;
            psi.EnvironmentVariables["HTTPS_PROXY"] = proxy;
            psi.EnvironmentVariables["no_proxy"] = FfmConfig.PROXY_BYPASS;
            psi.EnvironmentVariables["NO_PROXY"] = FfmConfig.PROXY_BYPASS;
        }

        /// <summary>同步执行一次 ffmpeg，可挂接 stderr 回调（旧工程 ExecuteProcess）</summary>
        /// <param name="job">
        /// true = 这是**用户任务**（剪辑 / 转换 / 合并 / 切片）用的进程，可被
        /// <see cref="CancelJob"/> 掐断，且在已取消时直接不启动。
        /// 预览抓帧 / 预解码一律传 false —— 中断剪辑时不许把这些后台进程一起杀掉。
        /// </param>
        /// <returns>
        /// ffmpeg 进程退出码（0 = 成功）。被中断而"根本没启动"时返回 -1。
        /// <para>🔴 调用方**必须**看这个值：以前这里返回 void，ffmpeg 因为
        /// "File already exists. Overwrite? [y/N] Not overwriting - exiting" 直接退出时，
        /// 界面照样显示"完成"、输出文件还是上一份 —— 用户看到的就是"任务没生效"。</para>
        /// </returns>
        public int RunFFmpeg(string arguments, DataReceivedEventHandler onErrorLine, bool job = false)
        {
            // 上一步被中断了：后续步骤（智能剪辑的音频提取、合成…）直接跳过，
            // 别让"中断"变成"换个进程继续干"。
            if (job && _jobCancelled) return -1;

            var psi = new ProcessStartInfo
            {
                FileName = FFmpegPath,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                RedirectStandardInput = true,
                CreateNoWindow = true,
                StandardErrorEncoding = Encoding.UTF8
            };
            ApplyProxy(psi);

            using (var p = new Process { StartInfo = psi })
            {
                // 关键：即使调用方不关心 stderr，也必须把管道抽干，
                // 否则 ffmpeg 写满管道缓冲区后会永久阻塞（长任务尤其明显）。
                p.ErrorDataReceived += onErrorLine ?? ((s, e) => { });
                p.Start();
                if (job) { lock (_jobLock) _jobProc = p; }
                p.BeginErrorReadLine();

                // stdout 同样要抽干（正常情况下 ffmpeg 不往 stdout 写媒体数据）
                DrainAsync(p.StandardOutput);

                p.WaitForExit();

                if (job) { lock (_jobLock) { if (ReferenceEquals(_jobProc, p)) _jobProc = null; } }

                try { return p.ExitCode; } catch { return -1; }
            }
        }

        // ════════════════ 任务级中断（R99） ════════════════
        // 用户点「中断」时要立刻停掉正在编码的 ffmpeg。只登记 job 进程 —— 预览/预解码
        // 那些后台 ffmpeg 不参与，否则中断剪辑会顺带把预览弄花（还要重抓）。

        private readonly object _jobLock = new object();
        private Process _jobProc;
        private volatile bool _jobCancelled;

        /// <summary>本次任务已被要求中断（任务收尾时用它决定「完成」还是「已中断」）</summary>
        public bool JobCancelled { get { return _jobCancelled; } }

        /// <summary>开始一次可中断任务</summary>
        public void BeginJob()
        {
            _jobCancelled = false;
            lock (_jobLock) _jobProc = null;
        }

        /// <summary>任务收尾（<see cref="JobCancelled"/> 仍保留，调用方要读它判断结果）</summary>
        public void EndJob()
        {
            lock (_jobLock) _jobProc = null;
        }

        /// <summary>
        /// 中断当前任务：置标志 + 掐死正在跑的 ffmpeg。
        /// 标志不会自动复位（下一次 <see cref="BeginJob"/> 才清），
        /// 这样智能剪辑等「多步任务」的后续步骤也不会偷偷把活干完。
        /// </summary>
        public void CancelJob()
        {
            _jobCancelled = true;
            Process p;
            lock (_jobLock) p = _jobProc;
            if (p == null) return;
            try { if (!p.HasExited) p.Kill(true); } catch { }
        }

        /// <summary>后台把流读空，避免子进程因管道写满而阻塞</summary>
        private static void DrainAsync(StreamReader reader)
        {
            if (reader == null) return;
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    char[] buf = new char[4096];
                    while (reader.Read(buf, 0, buf.Length) > 0) { }
                }
                catch { }
            });
        }

        /// <summary>
        /// 执行 ffmpeg 并逐行回吐 stderr（用于场景检测这类需要读进度或抓关键字的场景）。
        /// 返回退出码；被 Kill 时返回非 0。
        /// </summary>
        public int RunFFmpegStream(string arguments, Action<string> onLine, Action<Process> onStarted)
        {
            int exitCode = -1;
            var psi = new ProcessStartInfo
            {
                FileName = FFmpegPath,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                RedirectStandardInput = true,
                CreateNoWindow = true,
                StandardErrorEncoding = Encoding.UTF8
            };
            ApplyProxy(psi);

            using (var p = new Process { StartInfo = psi })
            {
                p.Start();
                onStarted?.Invoke(p);
                DrainAsync(p.StandardOutput);

                string line;
                while ((line = p.StandardError.ReadLine()) != null)
                {
                    onLine?.Invoke(line);
                }

                p.WaitForExit();
                exitCode = p.ExitCode;
            }
            return exitCode;
        }

        /// <summary>
        /// 执行 ffprobe，返回标准输出。
        /// <paramref name="onStarted"/> 是可选钩子：进程刚起来时回调一次，供调用方
        /// （关键帧探测）留一份句柄以便中途 Kill 掉。不传时行为与原来完全一致 ——
        /// 其余调用方（流参数 / 时长 / 帧率）一律不传，探测语义不受影响。
        /// </summary>
        public string RunFFProbe(string arguments, Action<Process> onStarted = null)
        {
            var psi = new ProcessStartInfo
            {
                FileName = FFprobePath,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            ApplyProxy(psi);

            using (var p = new Process { StartInfo = psi })
            {
                p.Start();
                onStarted?.Invoke(p);
                DrainAsync(p.StandardError);          // 忽略 ffprobe 的版本横幅 / 日志
                string output = p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                return output;
            }
        }

        /// <summary>获取视频总时长（秒）；失败返回 0</summary>
        public double GetDurationSeconds(string inputFile)
        {
            if (string.IsNullOrEmpty(inputFile) || !File.Exists(inputFile)) return 0;
            try
            {
                string output = RunFFProbe(
                    "-v error -show_entries format=duration -of default=noprint_wrappers=1:nokey=1 \"" + inputFile + "\"");
                double seconds;
                if (double.TryParse(output.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out seconds) && seconds > 0)
                    return seconds;
            }
            catch { }
            return 0;
        }

        /// <summary>
        /// 获取视频帧率（帧/秒）；失败返回 0。
        /// 变帧率（VFR）以 avg_frame_rate 为准，它才是"平均每帧占多长时间"的真实依据。
        /// </summary>
        public double GetFrameRate(string inputFile)
        {
            if (string.IsNullOrEmpty(inputFile) || !File.Exists(inputFile)) return 0;
            try
            {
                // 带键输出，不依赖 ffprobe 的字段顺序
                string output = RunFFProbe(
                    "-v error -select_streams v:0 -show_entries stream=r_frame_rate,avg_frame_rate " +
                    "-of default=noprint_wrappers=1 \"" + inputFile + "\"");

                if (string.IsNullOrEmpty(output)) return 0;

                double r = 0, avg = 0;
                foreach (var raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string line = raw.Trim();
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;

                    string key = line.Substring(0, eq).Trim();
                    double fps = ParseFrameRate(line.Substring(eq + 1));
                    if (key == "r_frame_rate") r = fps;
                    else if (key == "avg_frame_rate") avg = fps;
                }

                if (avg > 0) return avg;
                return r > 0 ? r : 0;
            }
            catch { }
            return 0;
        }

        /// <summary>解析 ffprobe 的帧率写法："30000/1001" 或 "25"；无法解析返回 0</summary>
        private static double ParseFrameRate(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            string s = text.Trim();
            if (s.Length == 0) return 0;

            try
            {
                int slash = s.IndexOf('/');
                if (slash > 0)
                {
                    double num = double.Parse(s.Substring(0, slash), NumberStyles.Float, CultureInfo.InvariantCulture);
                    double den = double.Parse(s.Substring(slash + 1), NumberStyles.Float, CultureInfo.InvariantCulture);
                    if (den <= 0 || num <= 0) return 0;
                    return num / den;
                }

                double v = double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
                return v > 0 ? v : 0;
            }
            catch { return 0; }
        }

        /// <summary>
        /// 用 ffmpeg 抓取指定时间点的一帧，返回已冻结的 BitmapSource。
        /// <para>
        /// 两条路径（对应旧工程 <c>CaptureScreenshot3</c> + <c>CaptureScreenshot</c> 的兜底关系）：
        /// ① 主路径 PNG 管道 —— 无 JPEG 解码兼容问题，优先用；
        /// ② 兜底路径 MJPEG 管道 —— 一些从网上下载、索引损坏的文件 PNG 取帧会失败，旧版靠这条出图。
        /// 两条都失败返回 null。
        /// </para>
        /// <paramref name="videoFilter"/> 会拼成 <c>-vf</c>，用于让预览图跟着「旋转 / 翻转」设置一起变
        /// （与成品命令里的滤镜同源，所见即所得）。
        /// </summary>
        public BitmapSource CaptureFrame(string videoPath, string timeText, string videoFilter = null,
                                         int decodeThreads = 0, int maxWidth = 0)
        {
            if (string.IsNullOrEmpty(videoPath) || !File.Exists(videoPath)) return null;

            // ① PNG 管道（主用）
            byte[] png = RunFramePipe(videoPath, timeText, "png", null, videoFilter, decodeThreads, maxWidth);
            if (png != null && png.Length > 0)
            {
                var bmp = DecodeImage(png);
                if (bmp != null) return bmp;
            }

            // ② MJPEG 管道（兜底）：只在 PNG 完全取不到帧时才跑，正常文件不会多付一次 ffmpeg 开销
            byte[] jpg = RunFramePipe(videoPath, timeText, "mjpeg", "-q:v 2", videoFilter, decodeThreads, maxWidth);
            if (jpg == null || jpg.Length == 0) return null;

            // MJPEG 解出来是半截 JPEG 的概率更高，解码器内部带损坏流修复
            return DecodeImage(jpg);
        }

        /// <summary>
        /// 跑一次 ffmpeg 抓帧管道，把图片字节读进内存。8 秒超时（旧工程 5 秒，下载文件偏慢故放宽）。
        /// 失败 / 超时 / 空输出返回 null。
        /// <para>
        /// ⚠️ 这条是「JPEG 预览拿不到」时的兜底路径，原来既**不限线程**也**不缩放** ——
        /// 4K 素材走这里就是「12 个线程 + 4K PNG 编码」，一条就能把整机顶满。
        /// 现在和预览主路径同口径：给 <paramref name="decodeThreads"/> 限线程、给 <paramref name="maxWidth"/> 缩放。
        /// </para>
        /// </summary>
        private byte[] RunFramePipe(string videoPath, string timeText, string codec, string extraArgs,
                                    string videoFilter = null, int decodeThreads = 0, int maxWidth = 0)
        {
            string vf = string.IsNullOrEmpty(videoFilter) ? "" : videoFilter;
            if (maxWidth > 0)
            {
                string scale = "scale=" + maxWidth.ToString(CultureInfo.InvariantCulture) + ":-2";
                vf = string.IsNullOrEmpty(vf) ? scale : vf + "," + scale;
            }
            string arguments = string.Format(CultureInfo.InvariantCulture,
                "{0}-ss {1} -i \"{2}\" -vframes 1 {3}{4}-f image2pipe -vcodec {5} -",
                ThreadOptions(decodeThreads), timeText, videoPath,
                string.IsNullOrEmpty(vf) ? "" : "-vf " + vf + " ",
                extraArgs ?? "", codec);
            return RunPipe(arguments, 8000);
        }

        // ── 预览专用抓帧 ─────────────────────────────────────────────────────
        //
        // 拖动时间轴时每动一下都要出新图，而每次抓帧都是一次「ffmpeg 进程启动(约 65ms) + seek
        // + 解码到目标帧」，单帧实测约 140ms —— 拖动过程中根本跟不上，画面会「卡住不动」
        // （旧逻辑在"已有更新请求"时会丢弃刚抓到的帧，于是拖动期间几乎永远不出图）。
        //
        // 这里补两个更快的原语，配合 AppCore 里的内存缓存把拖动变成「多数时候零延迟」：
        //   ① CapturePreviewJpeg —— 单帧：缩到预览宽度 + JPEG。比全分辨率 PNG 省了解码与传输
        //      （实测 1080p PNG 163ms → 640 宽 JPEG 140ms，且字节量小一个数量级）。
        //   ② CapturePreviewStrip —— 一段：一次进程连抓 N 帧。实测 ±4 秒 / 250ms 一帧（32 帧）
        //      只要约 300~400ms，摊到每帧约 10ms，比逐帧抓快一个数量级。
        //      流是首尾成对的连续 JPEG（FFD8…FFD9，实测零残留），按标记切分即可。
        // 注意：seek 必须在 -i 之前（输入 seek，约 140ms）；放在 -i 之后（输出 seek）实测要 26 秒。

        /// <summary>预览帧的输出宽度。预览列最宽 420，放大后仍有余量；再大纯属浪费。</summary>
        public const int PreviewWidth = 640;

        /// <summary>预览帧的 JPEG 质量（ffmpeg `-q:v`，2 最好 31 最差）。4 ≈ 高质量。</summary>
        public const int PreviewJpegQuality = 4;

        /// <summary>
        /// 当前正在跑的区间预取进程。给 <see cref="CancelPreviewStrip"/> 用 —— 预取被要求让路时
        /// 必须**立刻**掐死它：只是「把 version 改掉」的话，它要等下一个 JPEG 分帧出来才发现，
        /// 而这段时间（实测最长 1.2 秒）它还在拿 12 个线程解 4K，跟新的单帧抓取抢核 ——
        /// 4K 上两条并发能直接把整机 CPU 顶到 100%。
        /// </summary>
        private volatile Process _stripProc;

        /// <summary>立刻终止正在跑的区间预取（没有在跑就什么都不做）。</summary>
        public void CancelPreviewStrip()
        {
            Process p = _stripProc;
            if (p == null) return;
            try { if (!p.HasExited) p.Kill(); } catch { }
        }

        /// <summary>
        /// 限线程参数。解码线程用 <paramref name="decodeThreads"/>；**滤镜线程也必须限**
        /// （`-filter_threads` 默认 = 逻辑核数，`scale` 会按切片铺满所有核）——
        /// 只限解码不限滤镜，一条进程照样能把 6C/12T 的机器画满 12 格。
        /// </summary>
        private static string ThreadOptions(int decodeThreads)
        {
            if (decodeThreads <= 0) return "";
            // 滤镜线程固定压到 2（`scale` 默认按逻辑核切片，只限解码根本压不住）；
            // 解码只给 1 条时滤镜也就不该给 2 条，跟着降到 1。
            int ft = decodeThreads < 2 ? 1 : 2;
            return "-threads " + decodeThreads.ToString(CultureInfo.InvariantCulture)
                 + " -filter_threads " + ft.ToString(CultureInfo.InvariantCulture) + " ";
        }

        /// <summary>把旋转/翻转滤镜与缩放拼成 <c>-vf</c>（先转再缩）。</summary>
        private static string PreviewFilter(string videoFilter, int width)
        {
            string scale = "scale=" + width.ToString(CultureInfo.InvariantCulture) + ":-2";
            return string.IsNullOrEmpty(videoFilter) ? scale : videoFilter + "," + scale;
        }

        /// <summary>
        /// 抓一帧预览图（JPEG 字节）。失败 / 超时返回 null。
        /// <paramref name="decodeThreads"/> &gt; 0 时给解码器限线程（轻量预览用）：
        /// 4K HEVC 默认会开满所有核，单帧就能把整机顶到 38%，限到 6 线程实测只慢 10%、峰值降到 13%。
        /// </summary>
        public byte[] CapturePreviewJpeg(string videoPath, double ms, string videoFilter, int decodeThreads = 0,
                                         int width = PreviewWidth, int jpegQuality = PreviewJpegQuality)
        {
            if (string.IsNullOrEmpty(videoPath) || !File.Exists(videoPath)) return null;
            if (width <= 0) width = PreviewWidth;
            if (jpegQuality <= 0) jpegQuality = PreviewJpegQuality;

            string sec = (ms / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
            string arguments = string.Format(CultureInfo.InvariantCulture,
                "{0}-ss {1} -i \"{2}\" -an -sn -vframes 1 -vf {3} -f image2pipe -vcodec mjpeg -q:v {4} -",
                ThreadOptions(decodeThreads), sec, videoPath, PreviewFilter(videoFilter, width), jpegQuality);
            return RunPipe(arguments, 8000);
        }

        /// <summary>
        /// 抓一段预览图（流式）：从 <paramref name="startMs"/> 起，每 <paramref name="stepMs"/> 一帧，
        /// 共 <paramref name="count"/> 帧。每解出一帧回调一次，回调返回 <c>false</c> 立即中止
        /// （用于「用户又拖到别处了」时快速让路）。
        /// </summary>
        /// <returns>是否至少产出过一帧。</returns>
        public bool CapturePreviewStrip(string videoPath, double startMs, int count, int stepMs,
                                        string videoFilter, Func<int, byte[], bool> onFrame, int decodeThreads = 0,
                                        int width = PreviewWidth, int jpegQuality = PreviewJpegQuality)
        {
            if (string.IsNullOrEmpty(videoPath) || !File.Exists(videoPath)) return false;
            if (count <= 0 || stepMs <= 0) return false;
            if (width <= 0) width = PreviewWidth;
            if (jpegQuality <= 0) jpegQuality = PreviewJpegQuality;

            double startSec = startMs / 1000.0;
            if (startSec < 0) startSec = 0;
            double durSec = count * stepMs / 1000.0;
            double fps = 1000.0 / stepMs;

            string arguments = string.Format(CultureInfo.InvariantCulture,
                "{0}-ss {1} -t {2} -i \"{3}\" -an -sn -vf fps={4},{5} -f image2pipe -vcodec mjpeg -q:v {6} -",
                ThreadOptions(decodeThreads),
                startSec.ToString("0.###", CultureInfo.InvariantCulture),
                durSec.ToString("0.###", CultureInfo.InvariantCulture),
                videoPath,
                fps.ToString("0.####", CultureInfo.InvariantCulture),
                PreviewFilter(videoFilter, width),
                jpegQuality);

            var psi = new ProcessStartInfo
            {
                FileName = FFmpegPath,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            ApplyProxy(psi);

            int index = 0;
            bool stop = false;                       // 被调用方要求让路（见 finally 里的立即终止）
            var p = new Process { StartInfo = psi };
            try
            {
                p.Start();
                _stripProc = p;                      // 登记：让 CancelPreviewStrip() 能立刻掐死它
                LogSpawn("start pid=" + p.Id + " " + arguments);

                // 必须异步抽干 stderr，否则缓冲区写满会死锁
                var err = new StringBuilder();
                p.ErrorDataReceived += (s, e) => { if (e.Data != null) err.AppendLine(e.Data); };
                p.BeginErrorReadLine();

                var stream = p.StandardOutput.BaseStream;
                byte[] buf = new byte[64 * 1024];
                byte[] pending = new byte[0];

                while (!stop)
                {
                    int n;
                    try { n = stream.Read(buf, 0, buf.Length); }
                    catch { break; }
                    if (n <= 0) break;

                    // 追加到未处理尾巴
                    byte[] data = new byte[pending.Length + n];
                    if (pending.Length > 0) Buffer.BlockCopy(pending, 0, data, 0, pending.Length);
                    Buffer.BlockCopy(buf, 0, data, pending.Length, n);

                    int consumed = 0;
                    int from = 0;
                    while (true)
                    {
                        int so = IndexOf(data, 0xFF, 0xD8, from);       // SOI
                        if (so < 0) break;
                        int eo = IndexOf(data, 0xFF, 0xD9, so + 2);     // EOI
                        if (eo < 0) break;

                        byte[] frame = new byte[eo + 2 - so];
                        Buffer.BlockCopy(data, so, frame, 0, frame.Length);
                        consumed = eo + 2;
                        from = eo + 2;

                        bool keepGoing = true;
                        try { keepGoing = onFrame == null || onFrame(index, frame); }
                        catch { keepGoing = false; }
                        index++;
                        if (!keepGoing) { stop = true; break; }
                    }

                    if (stop) break;

                    if (consumed > 0)
                    {
                        byte[] rest = new byte[data.Length - consumed];
                        if (rest.Length > 0) Buffer.BlockCopy(data, consumed, rest, 0, rest.Length);
                        pending = rest;
                    }
                    else
                    {
                        pending = data;
                    }
                }
            }
            catch { }
            finally
            {
                // 让路（stop = 调用方又拖到别处去了）→ 立刻杀：留着它只会每 1.5 秒里继续吃四五个核，
                // 而这段解码出来的帧一张都用不上（4K 上尤其明显：明明已经切换了画面，后台还在啃旧的那段）。
                // 正常读完（EOF）→ 它本来就该退了，给 1.5 秒收尾。
                if (stop)
                {
                    try { if (!p.HasExited) p.Kill(); } catch { }
                }
                else
                {
                    try { if (!p.WaitForExit(1500)) p.Kill(); } catch { try { p.Kill(); } catch { } }
                }
                if (ReferenceEquals(_stripProc, p)) _stripProc = null;
                LogSpawn("end   strip " + arguments);
                try { p.Dispose(); } catch { }
            }

            return index > 0;
        }

        /// <summary>在字节数组里找形如 <c>FF xx</c> 的双字节标记，从 <paramref name="from"/> 处开始。</summary>
        private static int IndexOf(byte[] data, byte b0, byte b1, int from)
        {
            int last = data.Length - 2;
            for (int i = from < 0 ? 0 : from; i <= last; i++)
            {
                if (data[i] == b0 && data[i + 1] == b1) return i;
            }
            return -1;
        }

        /// <summary>把一段完整参数跑一次 ffmpeg 管道，读回全部字节。失败 / 超时 / 空输出返回 null。</summary>
        private byte[] RunPipe(string arguments, int timeoutMs)
        {
            var psi = new ProcessStartInfo
            {
                FileName = FFmpegPath,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            ApplyProxy(psi);

            var clock = Stopwatch.StartNew();
            try
            {
                using (var p = new Process { StartInfo = psi })
                {
                    p.Start();
                    LogSpawn("start pid=" + p.Id + " " + arguments);

                    // 必须异步抽干 stderr，否则缓冲区写满会死锁
                    var err = new StringBuilder();
                    p.ErrorDataReceived += (s, e) => { if (e.Data != null) err.AppendLine(e.Data); };
                    p.BeginErrorReadLine();

                    using (var ms = new MemoryStream())
                    {
                        p.StandardOutput.BaseStream.CopyTo(ms);

                        if (!p.WaitForExit(timeoutMs))
                        {
                            try { p.Kill(); } catch { }
                            return null;
                        }
                        if (ms.Length == 0) return null;
                        return ms.ToArray();
                    }
                }
            }
            catch
            {
                return null;
            }
            finally
            {
                LogSpawn("end   " + clock.ElapsedMilliseconds + "ms " + arguments);
            }
        }

        /// <summary>
        /// 把图片字节解码成已冻结的 BitmapSource。
        /// <para>
        /// 先走内存流解码；失败再把字节落到临时文件用 UriSource 重读一遍 ——
        /// 这是旧工程 <c>CreateImageFromStream</c> 的思路（ffmpeg 偶尔会吐半截 JPEG，
        /// 流式解码直接失败，落盘让解码器按文件头重新识别往往能救回来）。
        /// 与旧版不同的是：临时文件用完即删，不再留在 %TEMP%。
        /// </para>
        /// </summary>
        private static BitmapSource DecodeImage(byte[] data)
        {
            if (data == null || data.Length == 0) return null;

            try
            {
                using (var ms = new MemoryStream(data))
                {
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
                    bmp.StreamSource = ms;
                    bmp.EndInit();
                    bmp.Freeze();
                    return bmp;
                }
            }
            catch
            {
                // 落到下面的"落盘重读"修复路径
            }

            string tmp = null;
            try
            {
                tmp = Path.Combine(Path.GetTempPath(), "ffm_frame_" + Guid.NewGuid().ToString("N") + ".img");
                File.WriteAllBytes(tmp, data);

                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
                bmp.UriSource = new Uri(tmp, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (tmp != null) { try { File.Delete(tmp); } catch { } }
            }
        }

        /// <summary>把抓到的图片字节解成已冻结的 BitmapSource（供预览缓存复用同一条解码/修复路径）。</summary>
        public static BitmapSource DecodeFrame(byte[] data)
        {
            return DecodeImage(data);
        }

        /// <summary>抓一帧并写入 jpg 文件（旧工程 GetPicBase）</summary>
        public void CaptureFrameToFile(string videoPath, string timeText, string outPathWithoutExt)
        {
            FileHelper.DeleteFile(outPathWithoutExt + ".jpg");
            string arguments = string.Format(CultureInfo.InvariantCulture,
                "-ss {0} -i \"{1}\" -vframes 1 -q:v 2 -y \"{2}.jpg\" ",
                timeText, videoPath, outPathWithoutExt);
            RunFFmpeg(arguments, null);
        }
    }
}
