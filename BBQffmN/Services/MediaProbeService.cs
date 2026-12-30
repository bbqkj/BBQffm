using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace Ffm.Services
{
    /// <summary>
    /// 关键帧 / 转场点探测（带按文件路径的缓存），对应旧工程 Form1.event.cs 中的探测逻辑。
    /// </summary>
    public class MediaProbeService
    {
        private readonly FFmpegService _ffmpeg;

        /// <summary>关键帧时间缓存（毫秒，升序）</summary>
        private readonly Dictionary<string, List<double>> _keyframeCacheMs =
            new Dictionary<string, List<double>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>转场点缓存（毫秒，升序）</summary>
        private readonly Dictionary<string, List<double>> _sceneCutCacheMs =
            new Dictionary<string, List<double>>(StringComparer.OrdinalIgnoreCase);

        private readonly object _keyframeLock = new object();
        private readonly object _sceneLock = new object();

        /// <summary>场景切换检测阈值：相邻帧差异大于该值即视为一次转场</summary>
        public const double SceneCutThreshold = 0.3;

        /// <summary>当前正在运行的场景检测进程（切换视频或关闭吸附时要中止）</summary>
        private Process _sceneDetectProcess;

        /// <summary>当前正在运行的关键帧探测进程（切换吸附选项 / 换文件 / 关窗口时要中止）</summary>
        private Process _keyframeDetectProcess;

        private readonly object _keyframeProcLock = new object();

        /// <summary>
        /// 关键帧探测代际号：每次「中止」都 +1。被中止的那次探测据此判定结果已作废，
        /// 既不再补首尾点、也不写缓存 —— 否则下次会拿到一份残缺的关键帧表。
        /// </summary>
        private int _detectEpoch;

        /// <summary>场景检测代际号：作用同上，且用于「起进程前就被中止」的竞态（进程一启动即自杀）</summary>
        private int _sceneEpoch;

        public MediaProbeService(FFmpegService ffmpeg)
        {
            _ffmpeg = ffmpeg;
        }

        /// <summary>目标时间点附近关键帧的缓存（键 = 文件 + 目标时间），一次剪辑会问好几遍同一个点</summary>
        private readonly Dictionary<string, Tuple<double?, double?>> _aroundCache =
            new Dictionary<string, Tuple<double?, double?>>(StringComparer.OrdinalIgnoreCase);

        private readonly object _aroundLock = new object();

        /// <summary>流参数缓存（拼接对齐用）</summary>
        private readonly Dictionary<string, StreamInfo> _streamInfoCache =
            new Dictionary<string, StreamInfo>(StringComparer.OrdinalIgnoreCase);

        private readonly object _streamLock = new object();

        /// <summary>清空全部缓存（更换视频时可选择调用）</summary>
        public void ClearCache()
        {
            lock (_keyframeLock) _keyframeCacheMs.Clear();
            lock (_sceneLock) _sceneCutCacheMs.Clear();
            lock (_streamLock) _streamInfoCache.Clear();
            lock (_aroundLock) _aroundCache.Clear();
        }

        // ───────────────────────────── 关键帧 ─────────────────────────────

        /// <summary>获取视频全部关键帧时间点（毫秒，升序，含视频首尾）。结果按路径缓存。</summary>
        public List<double> GetAllKeyframesMs(string inputFile)
        {
            if (string.IsNullOrEmpty(inputFile) || !File.Exists(inputFile)) return new List<double>();

            lock (_keyframeLock)
            {
                List<double> cached;
                if (_keyframeCacheMs.TryGetValue(inputFile, out cached)) return cached;
            }

            int epoch = System.Threading.Volatile.Read(ref _detectEpoch);
            var result = new List<double>();
            try
            {
                // 按「帧读取方案」取关键帧原始时间（秒）；返回 null = 探测被中止
                List<double> raw = ProbeKeyframesByScheme(inputFile, epoch);
                if (raw == null) return result;   // 中止：残缺结果不补首尾点、不写缓存

                foreach (double seconds in raw) result.Add(seconds * 1000.0);

                // 视频首尾本身也作为可停靠点位，保证能选中整段视频
                double durationMs = _ffmpeg.GetDurationSeconds(inputFile) * 1000.0;
                if (epoch != System.Threading.Volatile.Read(ref _detectEpoch)) return result;

                if (durationMs > 0) result.Add(durationMs);
                result.Add(0);

                result = SortAndDedup(result, 0.5);
            }
            catch (Exception ex)
            {
                Console.WriteLine("GetAllKeyframesMs 失败: " + ex.Message);
            }

            if (epoch != System.Threading.Volatile.Read(ref _detectEpoch)) return result;
            lock (_keyframeLock) _keyframeCacheMs[inputFile] = result;
            return result;
        }

        // ──────────────────── 关键帧探测：按「帧读取方案」分发 ────────────────────
        //
        // 三条路拿到的关键帧时间完全一致（实测 4.6GB / 1080p60 长片逐值 md5 相同），
        // 区别只在「从哪儿读」：stss 索引（毫秒级）→ packet 标志（约快 3~4 倍）→ 帧层（基线）。
        // 每一档失败（不是 mp4 / 没有 stss / 探测失败 / 空结果）都返回 null 交给下一档，
        // 链条最后一档恒为旧方案 —— 所以任何设置下都不会「探测不出来」。

        /// <summary>
        /// 按 <see cref="FfmConfig.FRAME_READ_MODE"/> 的尝试链依次探测，返回关键帧原始时间（秒）。
        /// 返回 <c>null</c> 表示探测被中止（调用方据此丢弃结果、不写缓存）。
        /// </summary>
        private List<double> ProbeKeyframesByScheme(string inputFile, int epoch)
        {
            foreach (int scheme in FfmConfig.FrameReadChain(FfmConfig.FRAME_READ_MODE))
            {
                List<double> raw;
                switch (scheme)
                {
                    case FfmConfig.FrameReadStss:
                        raw = ProbeKeyframesStss(inputFile);
                        break;
                    case FfmConfig.FrameReadPacket:
                        raw = ProbeKeyframesPacket(inputFile);
                        break;
                    default:
                        raw = ProbeKeyframesLegacy(inputFile);
                        break;
                }

                if (epoch != System.Threading.Volatile.Read(ref _detectEpoch)) return null;   // 被中止
                if (raw != null) return raw;                                                   // 该档成功
            }
            return null;
        }

        /// <summary>旧方案：帧层 + -skip_frame nokey（与旧工程逐参数一致）。恒返回非 null（哪怕 0 个）。</summary>
        private List<double> ProbeKeyframesLegacy(string inputFile)
        {
            string output = RunDetectProbe(
                "-v quiet -skip_frame nokey -select_streams v -show_entries frame=pts_time " +
                "-of default=noprint_wrappers=1:nokey=1 \"" + inputFile + "\"");

            var list = new List<double>();
            if (!string.IsNullOrEmpty(output))
            {
                foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    double seconds;
                    if (double.TryParse(line.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out seconds))
                        list.Add(seconds);
                }
            }
            return list;
        }

        /// <summary>
        /// 方案一：只读 packet 层的 flags，含 K 的即关键帧（不解帧，仅解复用）。
        /// 一个关键帧都没拿到时返回 <c>null</c>（交给下一档）。
        /// </summary>
        private List<double> ProbeKeyframesPacket(string inputFile)
        {
            string output = RunDetectProbe(
                "-v error -select_streams v:0 -show_entries packet=pts_time,flags " +
                "-of csv=print_section=0 \"" + inputFile + "\"");

            var list = new List<double>();
            if (!string.IsNullOrEmpty(output))
            {
                foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    int comma = line.IndexOf(',');
                    if (comma <= 0) continue;
                    if (line.IndexOf('K', comma + 1) < 0) continue;   // flags 含 K = 关键帧

                    double seconds;
                    if (double.TryParse(line.Substring(0, comma).Trim(), NumberStyles.Float,
                                        CultureInfo.InvariantCulture, out seconds))
                        list.Add(seconds);
                }
            }
            return list.Count > 0 ? list : null;
        }

        /// <summary>
        /// 方案三：直读 MP4 的 stss 索引（不解复用 / 不解码，与文件大小无关）。
        /// 非 mp4 / 无 stss / 结构异常时返回 <c>null</c>（交给下一档）。
        /// </summary>
        private List<double> ProbeKeyframesStss(string inputFile)
        {
            List<double> seconds;
            if (!Mp4KeyframeIndex.TryReadKeyframeTimes(inputFile, out seconds)) return null;
            return seconds.Count > 0 ? seconds : null;
        }

        /// <summary>
        /// 跑一次 ffprobe 探测，并把进程登记进 <c>_keyframeDetectProcess</c> ——
        /// 这样切吸附选项 / 换文件 / 关窗口时 <see cref="AbortKeyframeDetect"/> 才杀得掉它。
        /// 返回后立刻注销（只注销自己那一份，避免并发时误清掉后来者的句柄）。
        /// </summary>
        private string RunDetectProbe(string arguments)
        {
            Process mine = null;
            try
            {
                return _ffmpeg.RunFFProbe(arguments, p =>
                {
                    mine = p;
                    lock (_keyframeProcLock) _keyframeDetectProcess = p;
                });
            }
            finally
            {
                lock (_keyframeProcLock)
                {
                    if (mine != null && ReferenceEquals(_keyframeDetectProcess, mine)) _keyframeDetectProcess = null;
                }
            }
        }

        /// <summary>获取目标时间点前后最近的关键帧（Tuple&lt;之前, 之后&gt;）。结果按「文件 + 目标时间」缓存。</summary>
        public Tuple<double?, double?> GetKeyframesAround(string inputFile, double targetSeconds)
        {
            string key = inputFile + "|" + targetSeconds.ToString("F6", CultureInfo.InvariantCulture);

            lock (_aroundLock)
            {
                Tuple<double?, double?> hit;
                if (_aroundCache.TryGetValue(key, out hit)) return hit;
            }

            var pair = ProbeKeyframesAround(inputFile, targetSeconds, 30);

            // 只有前侧、没有后侧：可能目标落在长 GOP（>30s）内部，也可能确实已到文件尾。
            // 用 600s 大窗口再试一次来区分这两种情况 —— 长 GOP 视频只有这样才拿得到后侧关键帧
            // （旧工程 GetKeyframesAround 的同名兜底逻辑）。
            if (pair.Item1.HasValue && !pair.Item2.HasValue)
                pair = ProbeKeyframesAround(inputFile, targetSeconds, 600);

            lock (_aroundLock) _aroundCache[key] = pair;
            return pair;
        }

        private Tuple<double?, double?> ProbeKeyframesAround(string inputFile, double targetSeconds, int windowSeconds)
        {
            string timeSec = targetSeconds.ToString("F9", CultureInfo.InvariantCulture);
            string arguments = "-skip_frame nokey -select_streams v -show_entries frame=pts_time " +
                               "-of default=noprint_wrappers=1:nokey=1 -read_intervals \"" +
                               timeSec + "%+" + windowSeconds + "\" \"" + inputFile + "\"";

            string output = _ffmpeg.RunFFProbe(arguments);
            if (string.IsNullOrEmpty(output)) return Tuple.Create<double?, double?>(null, null);

            var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            double? before = null, after = null;

            foreach (var line in lines)
            {
                double seconds;
                if (double.TryParse(line.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out seconds))
                {
                    if (seconds <= targetSeconds) before = seconds;
                    else if (!after.HasValue) after = seconds;
                }
            }
            return Tuple.Create(before, after);
        }

        // ───────────────────────────── 转场检测 ─────────────────────────────

        /// <summary>中止正在进行的场景检测（如果有）</summary>
        public void AbortSceneDetect()
        {
            System.Threading.Interlocked.Increment(ref _sceneEpoch);

            Process p;
            lock (_sceneLock)
            {
                p = _sceneDetectProcess;
                _sceneDetectProcess = null;
            }
            if (p == null) return;

            try
            {
                if (!p.HasExited) p.Kill();
            }
            catch (Exception ex)
            {
                Console.WriteLine("中止场景检测失败: " + ex.Message);
            }
        }

        /// <summary>
        /// 中止正在运行的关键帧探测（如果有）。
        /// <para>
        /// 关键帧探测是「同步 ffprobe 读索引」，本身约 1 秒；但用户反复切换吸附选项时，
        /// 旧探测不掐掉就会和新探测抢 I/O、把残缺结果写进缓存，同步阻塞还会把线程池占满，
        /// 表现为界面卡死。所以与场景检测同样处理：递增代际号 + 直接 Kill 进程。
        /// </para>
        /// </summary>
        public void AbortKeyframeDetect()
        {
            System.Threading.Interlocked.Increment(ref _detectEpoch);

            Process p;
            lock (_keyframeProcLock)
            {
                p = _keyframeDetectProcess;
                _keyframeDetectProcess = null;
            }
            if (p == null) return;

            try
            {
                if (!p.HasExited) p.Kill();
            }
            catch (Exception ex)
            {
                Console.WriteLine("中止关键帧探测失败: " + ex.Message);
            }
        }

        /// <summary>中止全部后台探测（关键帧 + 转场）。切换吸附选项、换文件、关窗口时调用。</summary>
        public void AbortAllDetect()
        {
            AbortKeyframeDetect();
            AbortSceneDetect();
        }

        /// <summary>
        /// 用 ffmpeg 的场景切换检测找出转场点（毫秒，升序）。结果按路径缓存。
        /// 需要解码全片，务必在后台线程调用；被 AbortSceneDetect 中止时不写缓存。
        /// <paramref name="onPartial"/> 会在检测过程中（每前进 5%）收到一份"已找到的转场点"快照，
        /// 供界面边检测边画点 —— 全片解码很慢，不能等全跑完才显示。
        /// </summary>
        public List<double> DetectSceneCutsMs(string inputFile, Action<double> onProgress,
                                              Action<List<double>> onPartial = null)
        {
            if (string.IsNullOrEmpty(inputFile) || !File.Exists(inputFile)) return new List<double>();

            lock (_sceneLock)
            {
                List<double> cached;
                if (_sceneCutCacheMs.TryGetValue(inputFile, out cached)) return cached;
            }

            int sceneEpoch = System.Threading.Volatile.Read(ref _sceneEpoch);
            var result = new List<double>();
            bool ok = false;
            double durationSec = 0;
            double lastPartialRatio = 0;
            const double PartialStep = 0.05;

            try
            {
                durationSec = _ffmpeg.GetDurationSeconds(inputFile);

                string arguments =
                    "-hide_banner -nostdin -i \"" + inputFile + "\" " +
                    "-vf \"select='gt(scene," + SceneCutThreshold.ToString(CultureInfo.InvariantCulture) + ")',metadata=print\" " +
                    "-an -f null -";

                int exitCode = _ffmpeg.RunFFmpegStream(arguments,
                    line =>
                    {
                        int i = line.IndexOf("pts_time:", StringComparison.Ordinal);
                        if (i >= 0)
                        {
                            int start = i + 9;
                            int end = line.IndexOf(' ', start);
                            string s = end < 0 ? line.Substring(start) : line.Substring(start, end - start);

                            double sec;
                            if (double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out sec))
                                result.Add(sec * 1000.0);
                        }
                        else if (onProgress != null && durationSec > 0)
                        {
                            int t = line.IndexOf("time=", StringComparison.Ordinal);
                            if (t < 0) return;

                            int start = t + 5;
                            int end = line.IndexOf(' ', start);
                            string ts = end < 0 ? line.Substring(start) : line.Substring(start, end - start);

                            double cur = FileHelper.ParseTimeToSeconds(ts);
                            if (cur <= 0) return;

                            double ratio = cur / durationSec;
                            if (ratio > 1) ratio = 1;
                            onProgress(ratio);

                            // 边检测边把已找到的转场点交出去（快照，避免调用方读到正在变动的集合）
                            if (onPartial != null && ratio - lastPartialRatio >= PartialStep)
                            {
                                lastPartialRatio = ratio;
                                onPartial(new List<double>(result));
                            }
                        }
                    },
                    p =>
                    {
                        // 起进程前若已被要求中止（典型：卡在 GetDurationSeconds 时用户又切了选项），
                        // 让进程一启动就自杀，别白解码十几秒还把结果写进缓存。
                        if (sceneEpoch != System.Threading.Volatile.Read(ref _sceneEpoch))
                        {
                            try { if (!p.HasExited) p.Kill(); } catch { }
                            return;
                        }
                        lock (_sceneLock) { _sceneDetectProcess = p; }
                    });

                ok = exitCode == 0;   // 被 Kill 时退出码非 0，据此避免把空结果写进缓存
            }
            catch (Exception ex)
            {
                Console.WriteLine("DetectSceneCutsMs 中断: " + ex.Message);
            }
            finally
            {
                lock (_sceneLock) { _sceneDetectProcess = null; }
            }

            if (!ok) return result;

            // 与关键帧一致：视频首尾也当成可停靠点位
            if (durationSec > 0) result.Add(durationSec * 1000.0);
            result.Add(0);

            var dedup = SortAndDedup(result, 1.0);
            lock (_sceneLock) _sceneCutCacheMs[inputFile] = dedup;
            return dedup;
        }

        // ───────────────────────────── 流参数 ─────────────────────────────

        /// <summary>探测容器的流参数（带缓存）。失败返回空对象而不是 null，调用方少写判空。</summary>
        public StreamInfo GetStreamInfo(string inputFile)
        {
            if (string.IsNullOrEmpty(inputFile) || !File.Exists(inputFile)) return new StreamInfo();

            lock (_streamLock)
            {
                StreamInfo cached;
                if (_streamInfoCache.TryGetValue(inputFile, out cached)) return cached;
            }

            var info = new StreamInfo();
            try
            {
                string output = _ffmpeg.RunFFProbe(
                    "-v error -show_entries stream=codec_name,codec_type,time_base,r_frame_rate,avg_frame_rate," +
                    "pix_fmt,sample_rate,channels,bit_rate -of default=noprint_wrappers=0 \"" + inputFile + "\"");

                bool inStream = false;
                bool isVideo = false;
                bool codecTaken = false;   // VideoCodec 只取第一个视频流（仅智能剪辑守卫用），不影响其它字段的原有解析
                string curCodec = null;    // 当前流块内的 codec_name（输出在 codec_type 之前）
                foreach (var raw in (output ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string line = raw.Trim();
                    if (line == "[STREAM]") { inStream = true; isVideo = false; curCodec = null; continue; }
                    if (line == "[/STREAM]")
                    {
                        inStream = false;
                        continue;
                    }
                    if (!inStream) continue;

                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;

                    string key = line.Substring(0, eq).Trim();
                    string val = line.Substring(eq + 1).Trim();

                    if (key == "codec_name") { curCodec = val; continue; }

                    if (key == "codec_type")
                    {
                        if (val == "video")
                        {
                            info.HasVideo = true;
                            isVideo = true;
                            // VideoCodec 只记第一个视频流（末尾的 mjpeg 封面会把它覆盖成 mjpeg）
                            if (!codecTaken) { codecTaken = true; info.VideoCodec = curCodec; }
                        }
                        else
                        {
                            isVideo = false;
                            if (val == "audio") info.HasAudio = true;
                        }
                        continue;
                    }

                    if (isVideo)
                    {
                        if (key == "r_frame_rate") info.FrameRateR = ParseFrameRateValue(val);
                        else if (key == "avg_frame_rate") info.FrameRateAvg = ParseFrameRateValue(val);
                        else if (key == "pix_fmt") info.PixFmt = val;
                        else if (key == "time_base") info.VideoTimescale = ParseTimeBaseDen(val);
                    }
                    else if (key == "sample_rate") info.AudioSampleRate = ParseIntValue(val);
                    else if (key == "channels") info.AudioChannels = ParseIntValue(val);
                    else if (key == "bit_rate") info.AudioBitRate = ParseIntValue(val);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("GetStreamInfo 失败: " + ex.Message);
            }

            lock (_streamLock) _streamInfoCache[inputFile] = info;
            return info;
        }

        /// <summary>解析 "30000/1001" 或 "25" 形式的帧率</summary>
        private static double ParseFrameRateValue(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            string s = text.Trim();
            int slash = s.IndexOf('/');
            try
            {
                if (slash > 0)
                {
                    double num = double.Parse(s.Substring(0, slash), NumberStyles.Float, CultureInfo.InvariantCulture);
                    double den = double.Parse(s.Substring(slash + 1), NumberStyles.Float, CultureInfo.InvariantCulture);
                    return (den > 0 && num > 0) ? num / den : 0;
                }
                double v = double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
                return v > 0 ? v : 0;
            }
            catch { return 0; }
        }

        /// <summary>解析 "1/14848" 取分母</summary>
        private static int ParseTimeBaseDen(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            int slash = text.IndexOf('/');
            if (slash <= 0) return 0;
            return ParseIntValue(text.Substring(slash + 1));
        }

        private static int ParseIntValue(string text)
        {
            int v;
            return int.TryParse((text ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : 0;
        }

        // ───────────────────────────── 工具 ─────────────────────────────

        /// <summary>升序 + 按最小间距去重</summary>
        public static List<double> SortAndDedup(List<double> values, double minGap)
        {
            values.Sort();
            var dedup = new List<double>(values.Count);
            foreach (double v in values)
            {
                if (dedup.Count == 0 || v - dedup[dedup.Count - 1] > minGap)
                    dedup.Add(v);
            }
            return dedup;
        }
    }

    /// <summary>
    /// 容器的流参数。智能剪辑要靠它做两件事：
    /// ① 恒定帧率时用「帧数」而不是「时间」来切流复制段 —— 时间边界在流复制下会多带几帧；
    /// ② 重编码首尾段时对齐源的像素格式 / 帧率，保证拼接的各段编码参数一致。
    /// </summary>
    public class StreamInfo
    {
        /// <summary>标称帧率（r_frame_rate）</summary>
        public double FrameRateR;

        /// <summary>平均帧率（avg_frame_rate）</summary>
        public double FrameRateAvg;

        /// <summary>主视频轨编码名（codec_name），如 h264 / hevc。智能剪辑只支持 h264。</summary>
        public string VideoCodec;

        /// <summary>像素格式，如 yuv420p</summary>
        public string PixFmt;

        /// <summary>视频轨时间基分母（mp4 的 track timescale）</summary>
        public int VideoTimescale;

        public bool HasVideo;
        public bool HasAudio;

        public int AudioSampleRate;
        public int AudioChannels;
        public int AudioBitRate;

        /// <summary>恒定帧率（标称与平均一致且有值）。变帧率时不能按帧数切，只能退回按时间切。</summary>
        public bool IsCfr
        {
            get { return FrameRateR > 0 && Math.Abs(FrameRateR - FrameRateAvg) < 0.001; }
        }

        /// <summary>可用于算帧的帧率；变帧率为 0（表示"不可用"）</summary>
        public double FrameRate
        {
            get { return IsCfr ? FrameRateAvg : 0; }
        }
    }
}
