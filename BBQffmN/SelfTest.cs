using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Ffm.Controls;
using Ffm.Models;
using Ffm.Services;

namespace Ffm
{
    /// <summary>
    /// 命令行自检：ffm.exe --selftest "视频路径"
    /// 无界面跑一遍核心链路（探测 / 抓帧 / 关键帧 / 切片 / 智能剪辑），结果写入 selftest.log。
    /// </summary>
    internal static class SelfTest
    {
        public static void Run(string videoPath)
        {
            var log = new StringBuilder();
            var sw = Stopwatch.StartNew();

            try
            {
                AppCore core = AppCore.Instance;

                log.AppendLine("视频：" + videoPath);
                log.AppendLine("存在：" + File.Exists(videoPath));
                log.AppendLine("ffmpeg 就绪：" + core.Ffmpeg.ToolsAvailable);
                log.AppendLine();

                // ── 1. 探测 ──
                core.LoadVideo(videoPath);
                log.AppendLine("[1] 探测  " + sw.ElapsedMilliseconds + "ms");
                log.AppendLine("    时长ms = " + core.DurationMs.ToString("F3"));
                log.AppendLine("    尺寸   = " + core.VideoWidth + " x " + core.VideoHeight);

                // ── 2. 抓帧 ──
                sw.Restart();
                var frame = core.Ffmpeg.CaptureFrame(videoPath, "00:00:10.000");
                log.AppendLine("[2] 抓帧  " + sw.ElapsedMilliseconds + "ms -> "
                    + (frame == null ? "null" : frame.PixelWidth + "x" + frame.PixelHeight));

                // ── 3. 全部关键帧 ──
                sw.Restart();
                var kf = core.Probe.GetAllKeyframesMs(videoPath);
                log.AppendLine("[3] 关键帧  " + sw.ElapsedMilliseconds + "ms -> " + kf.Count + " 个"
                    + (kf.Count > 0 ? "，首=" + kf[0].ToString("F1") + " 尾=" + kf[kf.Count - 1].ToString("F1") : ""));

                // ── 4. 前后关键帧查询（含首尾边界） ──
                sw.Restart();
                var mid = core.Probe.GetKeyframesAround(videoPath, 60);
                var head = core.Probe.GetKeyframesAround(videoPath, 0);
                var tail = core.Probe.GetKeyframesAround(videoPath, core.DurationMs / 1000.0 - 0.01);
                log.AppendLine("[4] 关键帧邻域  " + sw.ElapsedMilliseconds + "ms");
                log.AppendLine("    @60s   前=" + Fmt(mid.Item1) + " 后=" + Fmt(mid.Item2));
                log.AppendLine("    @0s    前=" + Fmt(head.Item1) + " 后=" + Fmt(head.Item2));
                log.AppendLine("    @片尾  前=" + Fmt(tail.Item1) + " 后=" + Fmt(tail.Item2));

                // ── 5. 转场检测 ──
                sw.Restart();
                var cuts = core.Probe.DetectSceneCutsMs(videoPath, null);
                log.AppendLine("[5] 转场检测  " + sw.ElapsedMilliseconds + "ms -> " + cuts.Count + " 个点位");

                // ── 6. 普通剪辑（快速流复制） ──
                string cutFile = Path.Combine(Path.GetTempPath(), "ffm_selftest_cut.mp4");
                FileHelper.DeleteFile(cutFile);

                core.FastCutEnabled = true;
                core.FastCut = FastCutMode.FrameSync;
                core.Crf = -1;
                core.Rotation = -1;
                core.SetTimeRange("00:00:20.000", "00:00:35.000");

                var dto = new ProcessFileDto
                {
                    processFile = "\"" + videoPath + "\"",
                    targetFile = "\"" + cutFile + "\"",
                    beginTime = "00:00:20.000",
                    endTime = "00:00:35.000",
                    crf = "-1"
                };

                string cmd = core.ConvertCmd(dto);
                log.AppendLine("[6] 快速剪辑命令：" + cmd);

                sw.Restart();
                core.Execute(cmd);
                bool ok = File.Exists(cutFile);
                log.AppendLine("    耗时 " + sw.ElapsedMilliseconds + "ms 输出=" + ok
                    + (ok ? "，大小=" + FileHelper.FormatSize(new FileInfo(cutFile).Length)
                          + "，时长=" + core.Ffmpeg.GetDurationSeconds(cutFile).ToString("F3") + "s" : ""));

                // ── 6b. 命令参数装配（纯逻辑，不编码）──
                // 迁移时这里漏过一次：旋转值没有从界面传到 ProcessFileDto.vf，
                // 生成的命令里整条 -vf 都消失（旋转/翻转静默失效）。
                // 另外 -vf 与 -c copy 是互斥的，同时出现整条命令会被 ffmpeg 拒绝。
                var rotDto = new ProcessFileDto { crf = "-1" };
                core.Rotation = 1;
                core.AssignmentProcessFile("in.mp4", "out.mp4", rotDto);
                string rotCmd = core.ConvertCmd(rotDto);
                bool vfOk = rotCmd.Contains("-vf transpose=1");
                bool noCopyClash = !(rotCmd.Contains("-vf ") && rotCmd.Contains("-c copy"));
                log.AppendLine("[6b] 旋转参数  -vf transpose=1=" + (vfOk ? "OK" : "!! 缺失")
                    + "  流复制冲突=" + (noCopyClash ? "无" : "!! -vf 与 -c copy 同时存在"));

                core.Rotation = -1;
                core.AssignmentProcessFile("in.mp4", "out.mp4", rotDto);
                string plainCmd = core.ConvertCmd(rotDto);
                bool noVfWhenOff = !plainCmd.Contains("-vf ");
                log.AppendLine("    旋转=无时无 -vf=" + (noVfWhenOff ? "OK" : "!! 多出滤镜")
                    + "  帧同步仍走流复制=" + (plainCmd.Contains("-c copy") ? "OK" : "!! 被降级为编码"));

                // ── 7. 智能剪辑（关键帧对齐 + 边界帧精确） ──
                // 区间刻意跨 3 个 GOP，中间留一段纯流复制的完整区间：
                // 流复制段边界不准时最典型的表现就是「拼接处丢 3 帧 + 音频空洞 ≈100ms」。
                string smartFile = Path.Combine(Path.GetTempPath(), "ffm_selftest_smart.mp4");
                FileHelper.DeleteFile(smartFile);

                core.FastCut = FastCutMode.Smart;
                core.SetTimeRange("00:00:05.000", "00:00:30.000");

                var dto2 = new ProcessFileDto
                {
                    processFile = "\"" + videoPath + "\"",
                    targetFile = "\"" + smartFile + "\"",
                    beginTime = "00:00:05.000",
                    endTime = "00:00:30.000",
                    crf = "-1"
                };

                sw.Restart();
                core.SmartCut(dto2);
                long smartMs = sw.ElapsedMilliseconds;
                bool ok2 = File.Exists(smartFile);
                log.AppendLine("[7] 智能剪辑  " + smartMs + "ms 输出=" + ok2
                    + (ok2 ? "，大小=" + FileHelper.FormatSize(new FileInfo(smartFile).Length)
                          + "，时长=" + core.Ffmpeg.GetDurationSeconds(smartFile).ToString("F3") + "s"
                          : ""));

                if (ok2)
                {
                    var srcInfo = core.Probe.GetStreamInfo(videoPath);
                    var rep = InspectCut(smartFile, 25.0, srcInfo);
                    log.AppendLine("    帧数   " + rep.FrameCount + "（期望 " + rep.ExpectedFrames + "）"
                        + (rep.FrameCountOk ? "  OK" : "  !! 不等于期望"));
                    log.AppendLine("    帧间隔 " + (rep.BadIntervals == 0
                        ? "全部 = 1/帧率，无漏帧无重复帧  OK"
                        : rep.BadIntervals + " 处异常，首个 " + rep.FirstBad + "  !!"));
                    log.AppendLine("    音频   " + (rep.HasAudio
                        ? "最大包间隔 " + rep.MaxAudioGap.ToString("F6") + "s（上限 " + rep.AudioGapLimit.ToString("F6") + "s）"
                          + (rep.AudioGapOk ? "  OK 无空洞" : "  !! 存在空洞")
                        : "无音轨"));

                    // 音画内容对齐：帧数 / 包间隔全对、但音频内容取自别处（整条偏移）时，
                    // 只有这一项能抓到——上一版就是这样"全绿"却偏移了 6.5 秒。
                    if (rep.HasAudio)
                    {
                        string alignDetail;
                        rep.AudioAligned = CheckAudioContentAligned(smartFile, videoPath, 5.0, out alignDetail);
                        rep.AudioAlignDetail = alignDetail;
                        log.AppendLine("    音画对齐 " + (rep.AudioAligned ? "OK  " : "!! ") + alignDetail);
                    }

                    log.AppendLine("    边界校验 " + (rep.Ok ? "PASS" : "FAIL"));
                }

                // ── 8. 截点导入 / 导出 / 定点删除（纯逻辑，不弹文件对话框） ──
                string sliceFile = Path.Combine(Path.GetTempPath(), "ffm_selftest_slices.txt");
                File.WriteAllText(sliceFile,
                    "# 注释行应被忽略\r\n00:00:05.000\r\n\r\n0:00:12.5\r\n" +
                    "00:00:20.000, 00:00:28.750\r\n35\r\n垃圾行\r\n",
                    new UTF8Encoding(false));

                core.ClearSlicePoints();
                int added, skippedLine;
                string importErr;
                bool importOk = core.ImportSlicePoints(sliceFile, true, out added, out skippedLine, out importErr);

                string expect = "00:00:05.000, 00:00:12.500, 00:00:20.000, 00:00:28.750, 00:00:35.000";
                string got = string.Join(", ", core.SlicePoints);
                log.AppendLine("[8] 截点导入导出");
                log.AppendLine("    导入 " + added + " 个，跳过 " + skippedLine + " 行  "
                    + ((importOk && added == 5 && skippedLine == 1 && got == expect) ? "OK" : "!! " + importErr));
                log.AppendLine("    内容     " + got);

                string exportErr;
                bool exportOk = core.ExportSlicePoints(sliceFile, out exportErr);
                int added2 = 0, skipped2 = 0;
                bool roundOk = exportOk && core.ImportSlicePoints(sliceFile, true, out added2, out skipped2, out exportErr)
                               && string.Join(", ", core.SlicePoints) == expect;
                log.AppendLine("    导出→再导入一致  " + (roundOk ? "OK" : "!! " + exportErr));

                core.RemoveSlicePoints(1, 2);      // 定点删除：去掉 12.500 与 20.000
                string afterDel = string.Join(", ", core.SlicePoints);
                log.AppendLine("    定点删除索引 1,2 后  " + afterDel);
                log.AppendLine("    " + (afterDel == "00:00:05.000, 00:00:28.750, 00:00:35.000" ? "OK" : "!! 删除结果不符预期"));

                core.ClearSlicePoints();
                FileHelper.DeleteFile(sliceFile);

                FileHelper.DeleteFile(cutFile);
                FileHelper.DeleteFile(smartFile);

                log.AppendLine();
                log.AppendLine("总耗时 " + sw.ElapsedMilliseconds + "ms");
                log.AppendLine("SELFTEST OK");
            }
            catch (Exception ex)
            {
                log.AppendLine();
                log.AppendLine("SELFTEST EXCEPTION");
                log.AppendLine(ex.ToString());
            }

            try
            {
                File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "selftest.log"),
                    log.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }

        /// <summary>
        /// 预览缓存命中体检：ffm.exe --cachetest "视频" [请求数] [间隔ms]。
        /// 载入后按真实拖动的节奏（默认每 30ms 挪一个位置）扫过整片，统计每一次请求的去向
        /// （内存命中 / 磁盘命中 / 未命中 / 被出图节流丢弃）以及**画面真正刷新了多少次、间隔多大**。
        /// 结果写 cachetest.log（WinExe 没有 stdout）。
        /// </summary>
        public static void RunCacheTest(string videoPath, int count = 200, int gapMs = 30)
        {
            var log = new StringBuilder();
            var sw = Stopwatch.StartNew();

            try
            {
                AppCore core = AppCore.Instance;
                core.TakeCacheStats();
                core.LoadVideo(videoPath);

                log.AppendLine("视频：" + videoPath);
                log.AppendLine("存在：" + File.Exists(videoPath));
                log.AppendLine("时长ms = " + core.DurationMs.ToString("F3"));
                log.AppendLine("尺寸   = " + core.VideoWidth + " x " + core.VideoHeight
                               + "    降级预览 = " + (core.HeavyPreview ? "是" : "否"));
                log.AppendLine("几何   = 宽 " + core.PreviewFrameWidth + " / 桶 " + core.PreviewBucketMs
                               + "ms / 步长 " + core.PrefetchStepMs + "ms / 磁盘帧数 " + core.PreviewDiskFrameCount);
                log.AppendLine("参数   = " + core.PreviewTuningInfo);
                log.AppendLine();

                Thread.Sleep(1500);                       // 让 ApplyMedia / PrepareDiskCache / KickPrefetch 落定
                core.TakeCacheStats();                    // 载入阶段的零星请求不算

                int changes = 0;
                object last = core.LastFrame;
                double lastChangeMs = 0;
                var gaps = new List<double>();
                var devs = new List<double>();
                var t0 = Stopwatch.StartNew();

                for (int i = 0; i < count; i++)
                {
                    double ms = core.DurationMs * i / Math.Max(1, count - 1);
                    core.RequestPreview(ms);
                    Thread.Sleep(gapMs);
                    if (!ReferenceEquals(core.LastFrame, last))
                    {
                        last = core.LastFrame;
                        changes++;
                        gaps.Add(t0.ElapsedMilliseconds - lastChangeMs);
                        lastChangeMs = t0.ElapsedMilliseconds;
                    }

                    // 画面上现在这一帧，离「请求的时刻」差多少 —— 光数刷新次数会被
                    // 「拿 700ms 前的旧帧顶着」骗过去，必须量偏差。
                    double shownMs;
                    if (!string.IsNullOrEmpty(core.LastPreviewTimeText)
                        && FileHelper.TryParseTimeText(core.LastPreviewTimeText, out shownMs))
                        devs.Add(Math.Abs(shownMs - ms));
                }
                Thread.Sleep(1500);

                int[] s = core.TakeCacheStats();
                double total = t0.ElapsedMilliseconds;
                log.AppendLine("请求 " + s[0]
                               + "：内存命中 " + s[1]
                               + "，磁盘命中 " + s[2]
                               + "，未命中 " + s[3]
                               + "，被出图节流丢弃 " + s[4]
                               + "，出图 " + s[5]);
                log.AppendLine("画面刷新 " + changes + " 次 / " + total.ToString("F0") + "ms（"
                               + (changes * 1000.0 / Math.Max(1, total)).ToString("0.0") + " fps）");
                if (gaps.Count > 1)
                {
                    gaps.Sort();
                    log.AppendLine("刷新间隔 中位 " + gaps[gaps.Count / 2].ToString("0")
                                   + "ms，最大 " + gaps[gaps.Count - 1].ToString("0") + "ms");
                }
                log.AppendLine("磁盘缓存帧数（结束后）= " + core.PreviewDiskFrameCount);
                log.AppendLine("内存缓存帧数（结束后）= " + core.PreviewMemoryFrameCount);
                log.AppendLine("内存缓存范围（结束后）= " + core.PreviewMemoryRange);
                log.AppendLine("预热段统计 = " + core.PreviewStripStats);
                if (devs.Count > 0)
                {
                    devs.Sort();
                    log.AppendLine("画面时刻偏差 中位 " + devs[devs.Count / 2].ToString("0")
                                   + "ms，90% " + devs[(int)(devs.Count * 0.9)].ToString("0")
                                   + "ms，最大 " + devs[devs.Count - 1].ToString("0") + "ms"
                                   + "（应 ≤ 半个桶 = " + (core.PreviewBucketMs / 2) + "ms）");
                }
                log.AppendLine("CACHETEST OK");
            }
            catch (Exception ex)
            {
                log.AppendLine("CACHETEST EXCEPTION");
                log.AppendLine(ex.ToString());
            }

            try
            {
                File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cachetest.log"),
                    log.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }

        /// <summary>
        /// 自检的磁盘缓存隔离（R76）：把缓存目录临时指到 %TEMP% 下的独立文件夹。
        /// R76 起磁盘索引「开关没开也照样读」（内存方式也吃磁盘缓存防重复解码），
        /// 盘上残留的 .fpc 会让 MissingRuns 把预热判成「已有」→ warmtest/spantest 的
        /// 「写入 N 帧」判据全空。测试前把目录指走，与用户真实缓存彻底隔离。
        /// </summary>
        private static void IsolateCacheDir()
        {
            try
            {
                string dir = Path.Combine(Path.GetTempPath(), "ffm-selftest-cache");
                Directory.CreateDirectory(dir);
                FfmConfig.CACHE_DIR = dir;
            }
            catch { }
        }

        /// <summary>
        /// 区间预热「增量补铺」体检：ffm.exe --warmtest "视频" [第一笔ms] [第二笔ms]。
        /// <para>
        /// 复现用户那条：先在 6 秒附近铺一段，再挪到 11 秒 —— 旧实现会把 7~15 秒整窗重解一遍，
        /// 新实现只该补 10~15 秒。判据是**第二笔写入的帧数**：8 秒窗 = 80 帧，重叠 3 秒后只该剩 50 帧。
        /// 结果写入 warmtest.log。
        /// </para>
        /// </summary>
        public static void RunWarmTest(string videoPath, double firstMs = 6000, double secondMs = 11000)
        {
            var log = new StringBuilder();
            try
            {
                IsolateCacheDir();
                AppCore core = AppCore.Instance;
                core.LoadVideo(videoPath);
                Thread.Sleep(1200);

                // 整片预解码会把这整片都填满 → 关掉，单独量「区间预热」的差集行为
                core.PreviewCacheAllVideos = false;
                core.PreviewCacheEnabled = false;
                // R73：区间滑块也可能被用户拉到「全片」→ KickWarmer 全部让位给整片预解码，
                // 这里两笔预热都会被跳过。跟上面两个开关一样，测试自己把窗口钉回 8 秒。
                core.NormalMemorySpanMs = 8000;
                core.HeavyMemorySpanMs = 2000;
                core.ApplyPreviewSettings();
                Thread.Sleep(600);
                core.ClearPreviewCache();

                int step = core.PrefetchStepMs;
                int span = 8000;
                int winCount = Math.Max(2, span / Math.Max(1, step));

                log.AppendLine("视频：" + videoPath);
                log.AppendLine("尺寸：" + core.VideoWidth + " x " + core.VideoHeight
                               + "    时长 " + Math.Round(core.DurationMs / 1000.0, 2) + " 秒");
                log.AppendLine("几何：桶 " + core.PreviewBucketMs + "ms / 步长 " + step + "ms / 预热窗口 "
                               + winCount + " 帧（" + span / 1000 + " 秒）");
                log.AppendLine();

                // 第一笔：在 firstMs 铺 8 秒窗（方向未知 → 对称 [c-4s, c+4s)）
                core.ResetStripStats();
                core.WarmPreviewAt(firstMs, 0);
                WaitWarmIdle(core, 20000);
                int firstKept = core.PreviewStripKept;
                int mem1 = core.PreviewMemoryFrameCount;
                log.AppendLine("第一笔 @" + firstMs + "ms → 起点 " + Math.Round(core.PreviewLastWarmStartMs)
                               + "ms，写入 " + firstKept + " 帧，内存 "
                               + mem1 + " 帧，范围 " + core.PreviewMemoryRange);

                // 第二笔：窗口右移 5 秒，和新窗口重叠 3 秒 → 只该补剩下的部分
                core.ResetStripStats();
                core.WarmPreviewAt(secondMs, 0);
                WaitWarmIdle(core, 20000);
                int secondKept = core.PreviewStripKept;
                int mem2 = core.PreviewMemoryFrameCount;
                double secondStart = core.PreviewLastWarmStartMs;
                log.AppendLine("第二笔 @" + secondMs + "ms → 起点 "
                               + (secondStart < 0 ? "无" : Math.Round(secondStart) + "ms")
                               + "，写入 " + secondKept + " 帧，内存 " + mem2 + " 帧，范围 " + core.PreviewMemoryRange);

                int overlapFrames = (int)Math.Round((firstMs + span / 2 - (secondMs - span / 2)) / Math.Max(1, step));
                if (overlapFrames < 0) overlapFrames = 0;
                if (overlapFrames > winCount) overlapFrames = winCount;
                double gapStart = firstMs + span / 2.0;      // 前 8 秒窗的末尾 = 真正该补的起点

                // R70 判据：① 起点必须落在缺口上（不重解 7~10 秒那 3 秒）；
                // ② 写入量不超过一个整窗（缺口会被补满到一个窗口 —— 启动开销 400ms ≈ 解 3 秒视频）。
                bool pass = secondKept > 0
                            && secondKept <= winCount + 3
                            && secondStart >= gapStart - step * 1.5;
                log.AppendLine("重叠 " + overlapFrames + " 帧（前窗尾部）→ 第二笔应从 " + Math.Round(gapStart)
                               + "ms 起补，且最多补满一个窗口（" + winCount + " 帧；旧实现会从窗口头 "
                               + Math.Round(secondMs - span / 2.0) + "ms 起整窗重解）");
                log.AppendLine(pass
                    ? "增量判定：通过（从 " + Math.Round(secondStart) + "ms 起补，没有重解重叠段）"
                    : "增量判定：不通过（起点 " + Math.Round(secondStart) + "ms / 写入 " + secondKept + " 帧）");
                log.AppendLine("WARMTEST OK");
            }
            catch (Exception ex)
            {
                log.AppendLine("WARMTEST EXCEPTION");
                log.AppendLine(ex.ToString());
            }

            try
            {
                File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "warmtest.log"),
                    log.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }

        /// <summary>
        /// 整片预解码体检：ffm.exe --prefetchtest "视频" [观察秒数]。
        /// 只载入、不拖时间轴，量「普通视频也缓存」这条路的进度 / 落盘帧数 / 耗时。
        /// </summary>
        public static void RunPrefetchTest(string videoPath, int seconds = 20)
        {
            var log = new StringBuilder();
            try
            {
                AppCore core = AppCore.Instance;
                core.LoadVideo(videoPath);
                Thread.Sleep(1000);

                log.AppendLine("视频：" + videoPath);
                log.AppendLine("尺寸：" + core.VideoWidth + " x " + core.VideoHeight
                               + "    时长 " + Math.Round(core.DurationMs / 1000.0, 1) + " 秒");
                log.AppendLine("降级预览 = " + (core.HeavyPreview ? "是" : "否")
                               + "    预览缓存 = " + (core.PreviewCacheEnabled ? "开" : "关")
                               + "    普通视频也缓存 = " + (core.PreviewCacheAllVideos ? "开" : "关"));
                log.AppendLine("几何：宽 " + core.PreviewFrameWidth + " / 桶 " + core.PreviewBucketMs
                               + "ms / 步长 " + core.PrefetchStepMs + "ms");
                log.AppendLine();

                var sw = Stopwatch.StartNew();
                int lastPct = -1;
                while (sw.Elapsed.TotalSeconds < seconds)
                {
                    Thread.Sleep(500);
                    int pct = (int)Math.Round(core.PreviewPrefetchProgress * 100);
                    if (pct != lastPct && pct % 10 == 0)
                    {
                        lastPct = pct;
                        log.AppendLine(sw.ElapsedMilliseconds + "ms  " + pct + "%  磁盘 "
                                       + core.PreviewDiskFrameCount + " 帧  内存 " + core.PreviewMemoryFrameCount + " 帧");
                    }
                    if (pct >= 100) break;
                }

                log.AppendLine();
                log.AppendLine("结束：进度 " + Math.Round(core.PreviewPrefetchProgress * 100) + "%，磁盘 "
                               + core.PreviewDiskFrameCount + " 帧，内存 " + core.PreviewMemoryFrameCount + " 帧，耗时 "
                               + sw.ElapsedMilliseconds + "ms");
                log.AppendLine("预热段统计 = " + core.PreviewStripStats);
                log.AppendLine("PREFETCHTEST OK");
            }
            catch (Exception ex)
            {
                log.AppendLine("PREFETCHTEST EXCEPTION");
                log.AppendLine(ex.ToString());
            }

            try
            {
                File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "prefetchtest.log"),
                    log.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }

        /// <summary>
        /// 「全片内存缓存」两条体检：ffm.exe --memfulltest "视频"。
        /// <para>
        /// ① **拖在已缓存区域不许打断整片铺片**（R110）：原来让路判据是「有没有请求」，
        /// 每笔请求都刷新时间戳 → 铺过的片子上随便拖一下，后台整片缓存就停 900ms。
        /// 现在按「有没有真解码」判 —— 命中缓存的请求在 PreviewLoop 里直接出图，不走解码，
        /// 不该抢资源、也不该让路。
        /// </para>
        /// <para>
        /// ② **没铺完不许报「缓存就绪」**：手动拖拽抓的零散帧会顺手落盘，按「盘 ∪ 内存」
        /// 算覆盖率会把这些盘上帧顶成 100%，内存里却只有零头。
        /// </para>
        /// 场景照真实路径搭：第一遍铺满整片（顺带把 .fpc 落满盘）→ 重新载入同一部片子
        /// （等价「刚打开程序、盘上留着上次的整片缓存」）→ 铺的过程中每 250ms 发一笔
        /// 真实 RequestPreview，位置全落在**已经铺过**的区域。结果写入 memfulltest.log。
        /// </summary>
        public static void RunMemFullTest(string videoPath)
        {
            var log = new StringBuilder();
            try
            {
                IsolateCacheDir();
                AppCore core = AppCore.Instance;
                core.PreviewCacheEnabled = true;         // 磁盘那一路开着 → 铺片顺带落盘（真实默认）
                core.PreviewCacheAllVideos = true;
                core.MemoryFullAuto = true;              // 等价配置页勾上「全片内存缓存」

                log.AppendLine("视频：" + videoPath);
                core.ClearPreviewDiskCache();            // 从一张干净盘开始

                // ── 第一遍：整片铺进内存，同时把 .fpc 落满盘 ──
                core.LoadVideo(videoPath);
                Thread.Sleep(800);
                double dur = core.DurationMs;
                int step = core.PrefetchStepMs;
                int total = step > 0 ? (int)Math.Ceiling(dur / step) : 0;
                log.AppendLine("时长 " + Math.Round(dur / 1000.0, 1) + " 秒，步长 " + step
                               + "ms，应铺 " + total + " 帧；盘上 " + core.PreviewDiskFrameCount
                               + " 帧，内存 " + core.PreviewMemoryFrameCount + " 帧");
                if (dur <= 0 || total <= 0) throw new Exception("视频探测失败");

                var sw = Stopwatch.StartNew();
                while (sw.Elapsed.TotalSeconds < 180 && !core.PrefetchDoneDiag) Thread.Sleep(200);
                log.AppendLine("第一遍铺完：" + sw.ElapsedMilliseconds + "ms，done=" + core.PrefetchDoneDiag
                               + "，内存 " + core.PreviewMemoryFrameCount + " 帧，盘上 "
                               + core.PreviewDiskFrameCount + " 帧");
                if (!core.PrefetchDoneDiag) throw new Exception("第一遍都没铺完，测试前提不成立");

                // ── 第二段：盘上整片、内存为空 → 不许「一载入就报就绪」──
                // 老代码 KickPrefetch 看到盘上已铺满就 _prefetchDone = true 直接返回，铺片线程
                // 根本不启动：done=true、pct=100、内存 0 帧 —— 用户看到的就是这个假的「缓存完成」。
                core.LoadVideo(videoPath);
                int falseReady = 0, falsePct = 0, minMemAtStart = int.MaxValue;
                for (int i = 0; i < 40; i++)
                {
                    int p = core.CachePctDiag, m = core.PreviewMemoryFrameCount;
                    if (m < minMemAtStart) minMemAtStart = m;
                    if (core.PrefetchDoneDiag && m * 100L < total * 99L) falseReady++;
                    if (p >= 100 && m * 100L < total * 99L) falsePct++;
                    Thread.Sleep(10);
                }
                log.AppendLine();
                log.AppendLine("第二段（盘上整片、内存空，载入后 400ms 内密集采样）：");
                log.AppendLine("  done=true 但内存不足：" + falseReady + " 次；pct>=100 但内存不足：" + falsePct
                               + " 次；起始内存最少 " + minMemAtStart + " 帧");

                sw.Restart();
                while (sw.Elapsed.TotalSeconds < 180 && !core.PrefetchDoneDiag) Thread.Sleep(100);
                log.AppendLine("  铺完：" + sw.ElapsedMilliseconds + "ms，内存 "
                               + core.PreviewMemoryFrameCount + " 帧");

                // ── 第三段：磁盘也清掉 → 整片必须真解码（6 秒量级）→ 这期间持续拖已缓存区 ──
                // 只有真解码才铺得慢，才压得住「让路」这条判定。老逻辑按「有请求」让路，
                // 每 250ms 一笔请求会让它永远不 idle，游标原地不动。
                core.ClearPreviewDiskCache();
                core.LoadVideo(videoPath);
                Thread.Sleep(200);
                log.AppendLine();
                log.AppendLine("第三段（盘也清空，整片真解码；每 250ms 拖一笔已缓存区）：");

                var rnd = new Random(20261124);
                int violations = 0, earlyFull = 0, samples = 0, maxMem = 0, requests = 0;
                double lastCursor = core.PrefetchCursorDiag;
                double cursorAtReqStart = -1, cursorAdvanceDuringReq = 0;
                int cursorRegress = 0;
                int lastReq = 0;
                var sw3 = Stopwatch.StartNew();

                while (sw3.Elapsed.TotalSeconds < 180)
                {
                    Thread.Sleep(60);
                    int pct = core.CachePctDiag;
                    int mem = core.PreviewMemoryFrameCount;
                    double cur = core.PrefetchCursorDiag;
                    bool done = core.PrefetchDoneDiag;
                    samples++;
                    if (mem > maxMem) maxMem = mem;
                    if (cur + 1 < lastCursor) cursorRegress++;
                    lastCursor = cur;

                    // 只在「已经铺过的区域」里拖：命中内存 → 零解码，整片铺片不该停
                    if (cur > 5000 && Environment.TickCount - lastReq >= 250)
                    {
                        lastReq = Environment.TickCount;
                        double pos = 500 + rnd.NextDouble() * Math.Max(500, cur * 0.8 - 500);
                        if (cursorAtReqStart < 0) cursorAtReqStart = cur;
                        core.RequestPreview(pos);
                        requests++;
                    }
                    if (cursorAtReqStart >= 0 && cur > cursorAtReqStart) cursorAdvanceDuringReq = cur - cursorAtReqStart;

                    bool memEnough = mem * 100L >= total * 99L;
                    if (pct >= 100)
                    {
                        if (!memEnough) violations++;   // 报 100% 了，内存却没到 99% → 误报
                        if (!done) earlyFull++;         // 还没铺完就报 100% → 更硬的误报
                    }
                    if (done && pct >= 100) break;
                }

                int endMem = core.PreviewMemoryFrameCount;
                log.AppendLine("  采样 " + samples + " 次，模拟拖拽请求 " + requests + " 笔（全落在已缓存区）");
                log.AppendLine("  铺片期间游标推进：" + Math.Round(cursorAdvanceDuringReq / 1000.0, 1)
                               + " 秒（老逻辑按「有请求」让路，这里会是 0 —— 请求每 250ms 一笔，永远不 idle）");
                log.AppendLine("  游标倒退次数 " + cursorRegress + "，最大内存 " + maxMem + " 帧");
                log.AppendLine("  报 100% 但内存不足：" + violations + " 次；没铺完就报 100%：" + earlyFull + " 次");
                log.AppendLine("  结束：pct=" + core.CachePctDiag + "，done=" + core.PrefetchDoneDiag
                               + "，内存 " + endMem + " / " + total + " 帧，耗时 " + sw3.ElapsedMilliseconds + "ms");

                bool ok = violations == 0 && earlyFull == 0 && falseReady == 0 && falsePct == 0
                          && core.PrefetchDoneDiag
                          && endMem * 100L >= total * 99L && cursorAdvanceDuringReq > 0;
                log.AppendLine(ok
                    ? "MEMFULLTEST OK（拖已缓存区不打断铺片；铺完前从未报就绪；内存真铺满）"
                    : "MEMFULLTEST 不通过（载入瞬时报就绪=" + falseReady + "/" + falsePct
                      + "，铺片期误报=" + violations + "/" + earlyFull + "，done="
                      + core.PrefetchDoneDiag + "，内存 " + endMem + " / " + total
                      + "，拖拽期间游标推进 " + Math.Round(cursorAdvanceDuringReq / 1000.0, 1) + " 秒）");
            }
            catch (Exception ex)
            {
                log.AppendLine("MEMFULLTEST EXCEPTION");
                log.AppendLine(ex.ToString());
            }

            try
            {
                File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "memfulltest.log"),
                    log.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }

        /// <summary>
        /// 「全片内存缓存被打断后还接着铺吗」体检：ffm.exe --meminterrupt "视频"。
        /// <para>
        /// 复现用户那条：勾着「全片内存缓存」→ 视频拖进来 → 铺到一半被拖动打断 →
        /// 之后**再也没继续缓存**（进度停在半路，拖动照样现解码）。
        /// </para>
        /// <para>
        /// 判据：① 打断结束后游标继续前进；② 最终 done 时**按取样网格逐桶**覆盖 ≥ 99%
        /// （用帧数算会被「拖拽顺手抓的零散帧」灌高，必须有洞也看不出来）；
        /// ③ 铺到一半重新「拖入」同一部片子，照样能铺满。
        /// </para>
        /// </summary>
        public static void RunMemInterruptTest(string videoPath)
        {
            var log = new StringBuilder();
            int pass = 0, fail = 0;
            Action<string, bool, string> check = (name, ok, detail) =>
            {
                if (ok) pass++; else fail++;
                log.AppendLine("  [" + (ok ? "OK  " : "FAIL") + "] " + name
                               + (string.IsNullOrEmpty(detail) ? "" : "  → " + detail));
            };

            try
            {
                IsolateCacheDir();
                AppCore core = AppCore.Instance;
                core.PreviewCacheEnabled = false;        // 不落盘：必须真解码，才看得出「打断」
                core.PreviewCacheAllVideos = false;
                core.MemoryFullAuto = true;              // 等价配置页勾上「全片内存缓存」
                core.ClearPreviewDiskCache();

                log.AppendLine("视频：" + videoPath);

                core.LoadVideo(videoPath);
                Thread.Sleep(700);
                double dur = core.DurationMs;
                int step = core.PrefetchStepMs;
                int total = step > 0 ? (int)Math.Ceiling(dur / step) : 0;
                log.AppendLine("时长 " + Math.Round(dur / 1000.0, 1) + " 秒，步长 " + step
                               + "ms，应铺 " + total + " 帧，内存上限 " + core.NormalMemoryBudgetMb + "MB");
                if (dur <= 0 || total <= 0) throw new Exception("视频探测失败");

                // 等铺片真的起步
                var sw = Stopwatch.StartNew();
                while (sw.Elapsed.TotalSeconds < 20 && core.PrefetchCursorDiag <= 1000) Thread.Sleep(50);
                double c0 = core.PrefetchCursorDiag;
                check("全片缓存自动起步（勾选后载入即开始铺）", c0 > 0,
                      "游标 " + Math.Round(c0) + "ms");

                // ── ① 模拟用户乱拖：每 250ms 请求一个**还没缓存**的远处位置 → 真解码 → 打断 ──
                log.AppendLine();
                log.AppendLine("① 拖拽打断 8 秒（每 250ms 一笔，全落在游标前方未缓存区）");
                var rnd = new Random(20261206);
                var swDrag = Stopwatch.StartNew();
                int reqs = 0, doneDuringDrag = 0, skips = 0;
                double lastCur = core.PrefetchCursorDiag;
                while (swDrag.ElapsedMilliseconds < 8000)
                {
                    double cur = core.PrefetchCursorDiag;
                    if (cur < 0) cur = 0;
                    double pos = cur + 4000 + rnd.NextDouble() * 15000;
                    if (pos >= dur - 200) pos = Math.Max(0, dur - 200);
                    core.RequestPreview(pos);
                    reqs++;
                    if (core.PrefetchDoneDiag && core.MemoryGridCoveragePct < 99) doneDuringDrag++;

                    // 🔴 就是用户报的那条：被打断的那一段，游标被整段跳过（10 秒一个洞）。
                    //    250ms 内真解码顶多推 2~3 秒，一次跳 ≥5 秒只能是「没铺就跳过」。
                    double now = core.PrefetchCursorDiag;
                    if (now >= 0 && lastCur >= 0 && now - lastCur >= 5000) skips++;
                    if (now >= 0) lastCur = now;
                    Thread.Sleep(250);
                }
                double c1 = core.PrefetchCursorDiag;
                log.AppendLine("  打断 " + reqs + " 笔后：游标 " + Math.Round(c0) + " → " + Math.Round(c1)
                               + "ms，内存 " + core.PreviewMemoryFrameCount + " 帧，逐桶覆盖 "
                               + core.MemoryGridCoveragePct + "%，done=" + core.PrefetchDoneDiag);
                check("打断期间没有把没铺的段整段跳过（游标单次跳变 < 5 秒）", skips == 0,
                      skips + " 次跳段");
                check("打断期间没有提前报「铺完」", doneDuringDrag == 0, doneDuringDrag + " 次");

                // ── ② 松手后必须自己接着铺到片尾，且逐桶真的铺满 ──
                sw.Restart();
                while (sw.Elapsed.TotalSeconds < 150 && !core.PrefetchDoneDiag) Thread.Sleep(200);
                double cEnd = core.PrefetchCursorDiag;
                int cov1 = core.MemoryGridCoveragePct;
                int mem1 = core.PreviewMemoryFrameCount;
                log.AppendLine("  松手后：" + sw.ElapsedMilliseconds + "ms 到 done=" + core.PrefetchDoneDiag
                               + "，游标 " + Math.Round(cEnd) + "ms，内存 " + mem1 + " 帧，逐桶覆盖 " + cov1 + "%");
                check("松手后自己铺到了片尾", core.PrefetchDoneDiag,
                      "游标 " + Math.Round(cEnd) + " / 时长 " + Math.Round(dur));
                check("打断过的段没有被整段跳过（逐桶覆盖 ≥ 99%）", cov1 >= 99, cov1 + "%");

                // ── ③ 铺到一半重新「拖入」同一部片子（换片打断），再看能不能铺满 ──
                log.AppendLine();
                log.AppendLine("③ 铺到一半重新拖入同一部片子");
                core.LoadVideo(videoPath);
                sw.Restart();
                while (sw.Elapsed.TotalSeconds < 20 && core.PrefetchCursorDiag <= 1000) Thread.Sleep(50);
                core.LoadVideo(videoPath);              // 第二次拖入：打断上一次的铺片
                sw.Restart();
                while (sw.Elapsed.TotalSeconds < 150 && !core.PrefetchDoneDiag) Thread.Sleep(200);
                int cov2 = core.MemoryGridCoveragePct;
                log.AppendLine("  重新拖入后：" + sw.ElapsedMilliseconds + "ms 到 done=" + core.PrefetchDoneDiag
                               + "，内存 " + core.PreviewMemoryFrameCount + " 帧，逐桶覆盖 " + cov2 + "%");
                check("重新拖入后照样铺满", core.PrefetchDoneDiag && cov2 >= 99,
                      "done=" + core.PrefetchDoneDiag + "，覆盖 " + cov2 + "%");

                log.AppendLine();
                log.AppendLine("通过 " + pass + " 项，失败 " + fail + " 项");
                log.AppendLine(fail == 0 ? "MEMINTERRUPT OK" : "MEMINTERRUPT FAILED");
            }
            catch (Exception ex)
            {
                log.AppendLine("MEMINTERRUPT EXCEPTION");
                log.AppendLine(ex.ToString());
            }

            try
            {
                File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "meminterrupt.log"),
                    log.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }

        /// <summary>
        /// 「剪辑 / 批量任务不要打断全片缓存」体检：ffm.exe --jobcachetest "视频"。
        /// <para>
        /// 用户反馈：剪辑时全片内存缓存会跟着停，而这两件事本来无关。
        /// 根因是 <see cref="AppCore"/> 的 HandleProgressLine 把**任务输入文件**的 Duration
        /// 写进了全局 DurationMs；预览缓存按它算网格 —— 队列里跑别的（更短的）片子时，
        /// 游标瞬间「>= 时长」，PrefetchLoop 把 _prefetchDone 置上，KickPrefetch 从此永久 return。
        /// </para>
        /// <para>
        /// 判据（跑一条 3 秒短片的剪辑任务，当前载入的是 60 秒片）：
        /// ① 当前视频的时长不被任务改写；② 缓存没被误判成「铺完」；③ 游标继续前进。
        /// 结果写入 jobcachetest.log。
        /// </para>
        /// </summary>
        public static void RunJobCacheTest(string videoPath)
        {
            var log = new StringBuilder();
            int pass = 0, fail = 0;
            Action<string, bool, string> check = (name, ok, detail) =>
            {
                if (ok) pass++; else fail++;
                log.AppendLine("  [" + (ok ? "OK  " : "FAIL") + "] " + name
                               + (string.IsNullOrEmpty(detail) ? "" : "  → " + detail));
            };

            string shortVid = Path.Combine(Path.GetTempPath(), "ffm-jobcache-short.mp4");
            string outVid = Path.Combine(Path.GetTempPath(), "ffm-jobcache-out.mp4");
            try
            {
                IsolateCacheDir();
                AppCore core = AppCore.Instance;
                core.PreviewCacheEnabled = false;        // 不落盘：必须真解码才看得出铺片有没有继续
                core.PreviewCacheAllVideos = false;
                core.MemoryFullAuto = true;              // 等价配置页勾上「全片内存缓存」
                core.DelayedExecute = false;
                core.ClearPreviewDiskCache();

                log.AppendLine("视频：" + videoPath);
                core.LoadVideo(videoPath);
                Thread.Sleep(900);
                double dur = core.DurationMs;
                log.AppendLine("当前视频时长 " + Math.Round(dur / 1000.0, 1)
                               + " 秒，缓存游标 " + Math.Round(core.PrefetchCursorDiag) + "ms");
                if (dur <= 0) throw new Exception("视频探测失败");

                // 造一条 3 秒的「别的片子」——它的 Duration 比当前片短，最容易把游标判成片尾
                File.Delete(shortVid); File.Delete(outVid);
                int mk = core.Ffmpeg.RunFFmpeg(
                    "-f lavfi -i testsrc2=size=320x240:rate=25 -t 3 -c:v libx264 -preset ultrafast "
                    + "-pix_fmt yuv420p -an -y \"" + shortVid + "\"", null, false);
                check("合成 3 秒任务输入", mk == 0 && File.Exists(shortVid), "退出码 " + mk);

                double cursorBefore = core.PrefetchCursorDiag;
                double durBefore = core.DurationMs;

                // 走真实剪辑通路（RunFFmpegWithProgress → HandleProgressLine）
                core.SetTimeRange("00:00:00", "00:00:01");
                core.CurrentState = "剪辑";
                core.ConvertVideo("-i \"" + shortVid + "\" -t 1 -c:v libx264 -preset ultrafast -an \""
                                  + outVid + "\"", null);

                check("剪辑任务跑完（输出存在）", File.Exists(outVid), outVid);
                log.AppendLine("  任务后：时长 " + Math.Round(core.DurationMs) + "ms（任务前 "
                               + Math.Round(durBefore) + "ms），缓存游标 "
                               + Math.Round(core.PrefetchCursorDiag) + "ms，done=" + core.PrefetchDoneDiag);

                check("① 当前视频时长没被任务的 Duration 改写",
                      Math.Abs(core.DurationMs - durBefore) < 1.0,
                      Math.Round(core.DurationMs) + " vs " + Math.Round(durBefore));

                Thread.Sleep(2200);
                double cursorAfter = core.PrefetchCursorDiag;
                log.AppendLine("  再等 2.2 秒：游标 " + Math.Round(cursorBefore) + " → "
                               + Math.Round(cursorAfter) + "ms，done=" + core.PrefetchDoneDiag);
                check("② 缓存没被误判成「整片已铺完」", !core.PrefetchDoneDiag,
                      "done=" + core.PrefetchDoneDiag + "，游标 " + Math.Round(cursorAfter)
                      + " / 时长 " + Math.Round(dur));
                check("③ 任务结束后铺片游标继续前进", cursorAfter > cursorBefore + 500,
                      Math.Round(cursorBefore) + " → " + Math.Round(cursorAfter));

                // ── ④⑤ 任务**运行期间**铺片也得在走 ──────────────────────────────
                // 用户的原话：「剪辑是剪辑，内存缓存是内存缓存，这是 2 件事，不能互相干扰」。
                // 上面 ①②③ 只看了任务收尾后的状态；这条要证明任务还在跑的时候缓存没停。
                // 用 -re 让 ffmpeg 按实时读取，任务真的跑十几秒，采样窗口才够。
                log.AppendLine();
                log.AppendLine("④ 长任务运行期间（-re 实时转码约 12 秒），采样缓存游标");
                string longOut = Path.Combine(Path.GetTempPath(), "ffm-jobcache-long.mp4");
                File.Delete(longOut);
                double curAtStart = core.PrefetchCursorDiag;
                int memAtStart = core.PreviewMemoryFrameCount;
                var jobDone = new ManualResetEventSlim(false);
                var jobThread = new Thread(() =>
                {
                    try
                    {
                        core.SetTimeRange("00:00:00", "00:00:12");
                        core.CurrentState = "剪辑";
                        core.ConvertVideo("-re -i \"" + videoPath
                                          + "\" -t 12 -c:v libx264 -preset ultrafast -an \""
                                          + longOut + "\"", null);
                    }
                    catch { }
                    finally { jobDone.Set(); }
                });
                jobThread.IsBackground = true;

                double lastCur = curAtStart;
                int lastMem = memAtStart;
                int samples = 0, samplesAdvancing = 0;
                bool doneDuringJob = false;
                jobThread.Start();
                Thread.Sleep(900);            // 等任务真的进到 ffmpeg
                double curInJob = core.PrefetchCursorDiag;
                while (jobThread.IsAlive && !jobDone.IsSet && samples < 40)
                {
                    Thread.Sleep(400);
                    if (!jobThread.IsAlive) break;
                    double c = core.PrefetchCursorDiag;
                    int m = core.PreviewMemoryFrameCount;
                    samples++;
                    if (c > lastCur + 100 || m > lastMem) samplesAdvancing++;
                    if (core.PrefetchDoneDiag && core.MemoryGridCoveragePct < 99) doneDuringJob = true;
                    lastCur = c;
                    lastMem = m;
                }
                bool taskWasAlive = jobThread.IsAlive;
                jobDone.Wait(30000);
                jobThread.Join(30000);
                double curGrowth = lastCur - curInJob;
                int memGrowth = lastMem - memAtStart;
                log.AppendLine("  任务期间采样 " + samples + " 次，其中 " + samplesAdvancing
                               + " 次游标/帧数在涨；游标 " + Math.Round(curInJob) + " → "
                               + Math.Round(lastCur) + "ms，内存帧 " + memAtStart + " → " + lastMem
                               + "，任务结束时仍在跑=" + taskWasAlive);
                check("④-a 长任务确实跑了一段时间（采样窗口有效）",
                      samples >= 5, samples + " 次采样");
                check("④-b 剪辑任务运行期间缓存没有停下",
                      curGrowth >= 5000 || memGrowth >= 50,
                      "游标 +" + Math.Round(curGrowth) + "ms / 内存 +" + memGrowth + " 帧（"
                      + samplesAdvancing + " / " + samples + " 次采样看到变化）");
                check("⑤ 剪辑任务运行期间没有误报「缓存已铺完」", !doneDuringJob,
                      "done=" + core.PrefetchDoneDiag + "，覆盖 " + core.MemoryGridCoveragePct + "%");
                try { if (File.Exists(longOut)) File.Delete(longOut); } catch { }

                log.AppendLine();
                log.AppendLine("通过 " + pass + " 项，失败 " + fail + " 项");
                log.AppendLine(fail == 0 ? "JOBCACHE OK" : "JOBCACHE FAILED");
            }
            catch (Exception ex)
            {
                log.AppendLine("JOBCACHE EXCEPTION");
                log.AppendLine(ex.ToString());
            }
            finally
            {
                try { if (File.Exists(shortVid)) File.Delete(shortVid); } catch { }
                try { if (File.Exists(outVid)) File.Delete(outVid); } catch { }
            }

            try
            {
                File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "jobcachetest.log"),
                    log.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }

        /// <summary>
        /// 「改内存区间后是否仍增量」体检：ffm.exe --spantest "视频" [第一笔ms] [第二笔ms]。
        /// <para>
        /// 复现用户那条 R73 反馈：先按默认 8 秒区间铺一段，再把区间改成 30 秒、挪到远处预热 ——
        /// 判据：① ApplyPreviewSettings 之后内存帧数**一帧都不能少**（改区间不许清缓存）；
        /// ② 第二笔仍写入 >0 帧（继续增量，没有被「KW skip」之类的门控挡死）。
        /// 结果写入 spantest.log。
        /// </para>
        /// </summary>
        public static void RunSpanTest(string videoPath, double firstMs = 6000, double secondMs = 30000)
        {
            var log = new StringBuilder();
            try
            {
                IsolateCacheDir();
                AppCore core = AppCore.Instance;
                core.LoadVideo(videoPath);
                Thread.Sleep(1200);

                core.PreviewCacheAllVideos = false;
                core.PreviewCacheEnabled = false;
                core.NormalMemorySpanMs = 8000;
                core.HeavyMemorySpanMs = 2000;
                core.ApplyPreviewSettings();
                Thread.Sleep(600);
                core.ClearPreviewCache();

                int step = core.PrefetchStepMs;
                log.AppendLine("视频：" + videoPath);
                log.AppendLine("几何：桶 " + core.PreviewBucketMs + "ms / 步长 " + step + "ms");
                log.AppendLine();

                // 第一笔：8 秒区间，在 firstMs 铺一段
                core.WarmPreviewAt(firstMs, 0);
                WaitWarmIdle(core, 20000);
                int mem1 = core.PreviewMemoryFrameCount;
                log.AppendLine("① 区间 8 秒，预热 @" + firstMs + "ms → 内存 " + mem1
                               + " 帧，范围 " + core.PreviewMemoryRange);

                // 改区间（用户在配置页拖滑块等价的动作），缓存必须原封不动
                core.NormalMemorySpanMs = 30000;
                core.ApplyPreviewSettings();
                Thread.Sleep(600);
                int memAfter = core.PreviewMemoryFrameCount;
                bool kept = memAfter >= mem1;
                log.AppendLine("② 改区间 → 30 秒，ApplyPreviewSettings 后内存 " + memAfter
                               + " 帧（改前 " + mem1 + "）→ " + (kept ? "缓存保留" : "缓存被清了！"));

                // 第二笔：挪到远处再预热，必须继续增量
                core.ResetStripStats();
                core.WarmPreviewAt(secondMs, 0);
                WaitWarmIdle(core, 25000);
                int kept2 = core.PreviewStripKept;
                int mem2 = core.PreviewMemoryFrameCount;
                double start2 = core.PreviewLastWarmStartMs;
                log.AppendLine("③ 区间 30 秒，预热 @" + secondMs + "ms → 起点 "
                               + (start2 < 0 ? "无" : Math.Round(start2) + "ms")
                               + "，写入 " + kept2 + " 帧，内存 " + mem2 + " 帧，范围 " + core.PreviewMemoryRange);

                bool grew = mem2 > memAfter && kept2 > 0;
                log.AppendLine(kept && grew
                    ? "SPANTEST OK（改区间不清缓存、继续增量补铺）"
                    : "SPANTEST 不通过（缓存保留=" + kept + "，第二笔写入=" + kept2 + "）");

                // ── R74：把整片铺满，应报一次「缓存就绪 · 内存」（进度 100）──
                // 注意别用事件回调判定：RaiseSafe 从 warmer 线程走 Dispatcher.BeginInvoke，
                // 自检的 UI 线程堵在 Sleep 里不泵队列，回调永远轮不上 —— 用同步标志位 notified 判。
                core.WarmPreviewAt(7000, 0);            // 补 0 ~ 22 秒
                WaitWarmIdle(core, 25000);
                core.WarmPreviewAt(52000, 0);           // 补 37 ~ 60 秒 → 覆盖到头
                WaitWarmIdle(core, 25000);
                bool fullOk = core.MemoryFullRaisedDiag && core.MemoryFullNotifiedDiag;
                log.AppendLine("④ 补铺 7 秒 / 52 秒两笔 → 覆盖 " + core.MemoryCoverageText
                               + "，raised=" + core.MemoryFullRaisedDiag + " notified=" + core.MemoryFullNotifiedDiag
                               + "（GUI 里进度条此时显示「缓存就绪 · 内存」+ 存入磁盘按钮）");
                log.AppendLine(fullOk
                    ? "铺满判定：通过（整片铺满 → 报「缓存就绪 · 内存」）"
                    : "铺满判定：不通过");
            }
            catch (Exception ex)
            {
                log.AppendLine("SPANTEST EXCEPTION");
                log.AppendLine(ex.ToString());
            }

            try
            {
                File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "spantest.log"),
                    log.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }

        /// <summary>等预热线程把「这一笔 + 排队中的下一笔」都跑完（最多等 timeoutMs）。</summary>
        private static void WaitWarmIdle(AppCore core, int timeoutMs)
        {
            int t0 = Environment.TickCount;
            // 先给它 300ms 起跑，否则可能刚好在 Kick 之前就判成「空闲」
            Thread.Sleep(300);
            while (core.PreviewWarmBusy && Environment.TickCount - t0 < timeoutMs) Thread.Sleep(50);
            Thread.Sleep(200);                       // 收尾（最后几帧写缓存）
        }

        /// <summary>等预览角标变成 want（返回最终值，超时返回当下值）。</summary>
        private static string WaitPreviewText(AppCore core, string want, int timeoutMs)
        {
            int t0 = Environment.TickCount;
            while (Environment.TickCount - t0 < timeoutMs)
            {
                if (core.LastPreviewTimeText == want) return want;
                Thread.Sleep(30);
            }
            return core.LastPreviewTimeText;
        }

        /// <summary>
        /// 逐帧微调的「精确帧」体检：ffm.exe --steptest "视频" [密度]。
        /// <para>
        /// 复现用户 R80 那条：密度不是「不限」时，按左右键走一帧，右侧预览出的还是
        /// 同一缓存桶里的旧图 —— 桶宽 = 取样步长，密度 10 帧/秒 → 100ms 的桶装 6 个视频帧，
        /// 走一帧（16.7ms）仍在原桶，于是画面和角标都不动。
        /// </para>
        /// <para>
        /// 判据：① 普通请求（旧路径）确实停在桶边界 → 说明这个 bug 是真的；
        /// ② <see cref="AppCore.RequestPreviewExact"/>（逐帧微调走的就是它）必须让角标
        /// 变成**目标时刻本身**；③ 连着走两步也一样（用户按住方向键的真实用法）。
        /// 结果写入 steptest.log。
        /// </para>
        /// </summary>
        public static void RunStepTest(string videoPath, int fps = 10)
        {
            var log = new StringBuilder();
            try
            {
                IsolateCacheDir();
                AppCore core = AppCore.Instance;
                core.LoadVideo(videoPath);
                Thread.Sleep(1200);

                // 只量「单帧 + 精确帧」这条路：整片预解码 / 落盘全关，预热窗口钉回 8 秒
                core.PreviewCacheAllVideos = false;
                core.PreviewCacheEnabled = false;
                core.NormalMemorySpanMs = 8000;
                core.HeavyMemorySpanMs = 2000;
                core.NormalPreviewFps = fps;
                core.ApplyPreviewSettings();
                Thread.Sleep(500);
                core.ClearPreviewCache();

                double fd = core.FrameDurationMs;
                int bucket = core.PreviewBucketMs;
                log.AppendLine("视频：" + videoPath);
                log.AppendLine("帧率 " + core.FrameRate.ToString("0.###") + "fps → 单帧 "
                               + fd.ToString("0.##") + "ms");
                log.AppendLine("密度 " + fps + " 帧/秒 → 缓存桶 " + bucket + "ms / 步长 "
                               + core.PrefetchStepMs + "ms（一个桶装 "
                               + (bucket / Math.Max(1.0, fd)).ToString("0.#") + " 个视频帧）");
                log.AppendLine("降级预览：" + (core.HeavyPreview ? "是" : "否"));
                log.AppendLine();

                if (fd <= 0)
                {
                    log.AppendLine("STEPTEST 无法进行（帧率未知）");
                }
                else if (core.DurationMs < 6000)
                {
                    log.AppendLine("STEPTEST 无法进行（视频太短）");
                }
                else
                {
                    // 起点落在桶边界上（与时间轴逐帧微调的落点同源：帧网格 × 桶）
                    double start = Math.Ceiling(3000.0 / bucket) * bucket;
                    double next1 = start + fd;
                    double next2 = next1 + fd;
                    string startTxt = FileHelper.MsToTimeText(start);
                    string t1 = FileHelper.MsToTimeText(next1);
                    string t2 = FileHelper.MsToTimeText(next2);

                    // ① 起点这一帧先抓下来（普通请求，未命中 → 单帧抓 → 精确缓存）
                    core.RequestPreview(start);
                    string got0 = WaitPreviewText(core, startTxt, 8000);
                    log.AppendLine("起点 @" + startTxt + " → 画面 " + got0
                                   + (got0 == startTxt ? "（ok）" : "（没抓上来）"));

                    // ② 旧路径：同桶命中 → 出的是桶里那张旧图（用户看到的「按一帧画面不动」）
                    core.RequestPreview(next1);
                    Thread.Sleep(300);
                    string plain = core.LastPreviewTimeText;
                    log.AppendLine("普通请求 @" + t1 + " → 画面 " + plain
                                   + "（桶 " + startTxt + " 的旧帧"
                                   + (plain == startTxt ? "，符合预期：同桶命中" : "，未命中（已无桶可命中）") + "）");

                    // ③ 精确请求：角标必须变成目标时刻本身
                    var sw1 = Stopwatch.StartNew();
                    core.RequestPreviewExact(next1);
                    string e1 = WaitPreviewText(core, t1, 8000);
                    sw1.Stop();
                    log.AppendLine("精确请求 @" + t1 + " → 画面 " + e1
                                   + "（" + sw1.ElapsedMilliseconds + "ms）");

                    // ④ 松键 / 松手收尾那一下（R81：按住期间只走旧方案，这里验证收尾的
                    //    精确帧本身可靠 —— 连做两次都必须精确落到目标时刻，不退化成桶帧）
                    var sw2 = Stopwatch.StartNew();
                    core.RequestPreviewExact(next2);
                    string e2 = WaitPreviewText(core, t2, 8000);
                    sw2.Stop();
                    log.AppendLine("精确请求 @" + t2 + " → 画面 " + e2
                                   + "（" + sw2.ElapsedMilliseconds + "ms）");

                    bool pass = e1 == t1 && e2 == t2;
                    log.AppendLine();
                    log.AppendLine(pass
                        ? "STEPTEST OK（逐帧微调出的是精确帧，连续两步也对）"
                        : "STEPTEST 不通过（得到 " + e1 + " / " + e2 + "，期望 " + t1 + " / " + t2 + "）");
                }
            }
            catch (Exception ex)
            {
                log.AppendLine("STEPTEST EXCEPTION");
                log.AppendLine(ex.ToString());
            }

            try
            {
                File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "steptest.log"),
                    log.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }

        /// <summary>
        /// 指定区间的智能剪辑端到端体检：ffm.exe --smartcase "视频" "起点" "终点|end" "输出"。
        /// 走与界面完全相同的 SmartCut 路径，再用同一套判据检查成品，
        /// 结果写入 smartcase.log（含帧数 / 帧间隔 / 音频空洞 / 音画内容对齐）。
        /// </summary>
        public static void RunSmartCase(string videoPath, string beginText, string endText, string outFile)
        {
            var log = new StringBuilder();
            var sw = Stopwatch.StartNew();

            try
            {
                AppCore core = AppCore.Instance;
                core.LoadVideo(videoPath);

                double duration = core.DurationMs / 1000.0;
                double begin = TimeSpan.Parse(beginText).TotalSeconds;
                double end = string.Equals(endText, "end", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(endText)
                    ? duration
                    : TimeSpan.Parse(endText).TotalSeconds;
                if (end > duration) end = duration;

                log.AppendLine("视频：" + videoPath);
                log.AppendLine("时长：" + duration.ToString("F6") + "s    区间：" + begin.ToString("F6")
                    + " → " + end.ToString("F6") + "s  （" + (end - begin).ToString("F6") + "s）");
                log.AppendLine();

                FileHelper.DeleteFile(outFile);

                core.FastCutEnabled = true;
                core.FastCut = FastCutMode.Smart;
                core.Crf = -1;
                core.Rotation = -1;

                string beginHms = TimeSpan.FromSeconds(begin).ToString(@"hh\:mm\:ss\.fff");
                string endHms = TimeSpan.FromSeconds(end).ToString(@"hh\:mm\:ss\.fff");
                core.SetTimeRange(beginHms, endHms);

                var dto = new ProcessFileDto
                {
                    processFile = "\"" + videoPath + "\"",
                    targetFile = "\"" + outFile + "\"",
                    beginTime = beginHms,
                    endTime = endHms,
                    crf = "-1"
                };

                sw.Restart();
                core.SmartCut(dto);
                log.AppendLine("智能剪辑  " + sw.ElapsedMilliseconds + "ms  输出=" + File.Exists(outFile));

                if (!File.Exists(outFile))
                {
                    log.AppendLine("!! 没有生成输出文件");
                }
                else
                {
                    var srcInfo = core.Probe.GetStreamInfo(videoPath);
                    var rep = InspectCut(outFile, end - begin, srcInfo);

                    log.AppendLine("    大小   " + FileHelper.FormatSize(new FileInfo(outFile).Length)
                        + "，时长 " + core.Ffmpeg.GetDurationSeconds(outFile).ToString("F3") + "s");
                    log.AppendLine("    帧数   " + rep.FrameCount + "（期望 " + rep.ExpectedFrames + "）"
                        + (rep.FrameCountOk ? "  OK" : "  !! 不等于期望"));
                    log.AppendLine("    帧间隔 " + (rep.BadIntervals == 0
                        ? "全部 = 1/帧率，无漏帧无重复帧  OK"
                        : rep.BadIntervals + " 处异常，首个 " + rep.FirstBad + "  !!"));
                    log.AppendLine("    音频   " + (rep.HasAudio
                        ? "最大包间隔 " + rep.MaxAudioGap.ToString("F6") + "s（上限 " + rep.AudioGapLimit.ToString("F6") + "s）"
                          + (rep.AudioGapOk ? "  OK 无空洞" : "  !! 存在空洞")
                        : "无音轨"));

                    if (rep.HasAudio)
                    {
                        string alignDetail;
                        rep.AudioAligned = CheckAudioContentAligned(outFile, videoPath, begin, out alignDetail);
                        log.AppendLine("    音画对齐 " + (rep.AudioAligned ? "OK  " : "!! ") + alignDetail);
                    }

                    log.AppendLine("    边界校验 " + (rep.Ok ? "PASS" : "FAIL"));
                }
            }
            catch (Exception ex)
            {
                log.AppendLine();
                log.AppendLine("SMARTCASE EXCEPTION");
                log.AppendLine(ex.ToString());
            }

            try
            {
                File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "smartcase.log"),
                    log.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }

        // ════════════════════════════════════════════════════════════
        //  操作增强自检：ffm.exe --opstest
        //  纯逻辑、不碰 ffmpeg / 不开窗口：
        //   ① 截点行拖拽重排（成对段整块搬迁 + 落单点）
        //   ② 起点 / 终点时间框的分段滚轮调值（段定位 / 进位 / 上下限夹取）
        //  结果写入 opstest.log。
        // ════════════════════════════════════════════════════════════
        public static void RunOpsTest()
        {
            var log = new StringBuilder();
            int pass = 0, fail = 0;

            Action<string, bool, string> check = (name, ok, detail) =>
            {
                if (ok) pass++; else fail++;
                log.AppendLine((ok ? "  [PASS] " : "  [FAIL] ") + name + "   " + detail);
            };

            try
            {
                // ── ① 截点行拖拽重排 ──
                log.AppendLine("截点行重排（每行一段：成对行 2 点、落单行 1 点）");
                var pts4 = new List<string> { "A", "B", "C", "D" };
                var r = AppCore.MoveSliceBlock(pts4, 0, 1);
                check("两段互换：0→1", string.Join("", r) == "CDAB", string.Join(" ", r));

                r = AppCore.MoveSliceBlock(pts4, 1, 0);
                check("两段互换：1→0", string.Join("", r) == "CDAB", string.Join(" ", r));

                r = AppCore.MoveSliceBlock(pts4, 0, 0);
                check("原地不动 → 顺序不变", string.Join("", r) == "ABCD", string.Join(" ", r));

                r = AppCore.MoveSliceBlock(pts4, 3, 0);
                check("下标越界 → 顺序不变", string.Join("", r) == "ABCD", string.Join(" ", r));

                var pts5 = new List<string> { "A", "B", "C" };   // 第 2 行是落单点
                r = AppCore.MoveSliceBlock(pts5, 1, 0);
                check("落单行搬到最前", string.Join("", r) == "CAB", string.Join(" ", r));

                r = AppCore.MoveSliceBlock(pts5, 0, 1);
                check("成对行搬到落单行之后", string.Join("", r) == "CAB", string.Join(" ", r));

                r = AppCore.MoveSliceBlock(new List<string>(), 0, 0);
                check("空列表不崩", r.Count == 0, "count=" + r.Count);

                r = AppCore.MoveSliceBlock(new List<string> { "A" }, 0, 0);
                check("单点列表不崩", string.Join("", r) == "A", string.Join(" ", r));
                log.AppendLine();

                // ── ② 时间框分段滚轮 ──
                log.AppendLine("时间框滚轮（段定位：时 / 分 / 秒 / 毫秒）");
                string t = "00:00:12.500";
                check("段定位：时(0/1)", FileHelper.TimeFieldWeightAt(t, 0) == 3600000
                    && FileHelper.TimeFieldWeightAt(t, 1) == 3600000, "w(0)=" + FileHelper.TimeFieldWeightAt(t, 0));
                check("段定位：分(3/4)", FileHelper.TimeFieldWeightAt(t, 3) == 60000
                    && FileHelper.TimeFieldWeightAt(t, 4) == 60000, "w(3)=" + FileHelper.TimeFieldWeightAt(t, 3));
                check("段定位：秒(6/7)", FileHelper.TimeFieldWeightAt(t, 6) == 1000
                    && FileHelper.TimeFieldWeightAt(t, 7) == 1000, "w(6)=" + FileHelper.TimeFieldWeightAt(t, 6));
                check("段定位：毫秒(9/10/11)", FileHelper.TimeFieldWeightAt(t, 9) == 1
                    && FileHelper.TimeFieldWeightAt(t, 11) == 1, "w(9)=" + FileHelper.TimeFieldWeightAt(t, 9));
                check("分隔符上取左边最近数字", FileHelper.TimeFieldWeightAt(t, 2) == 3600000
                    && FileHelper.TimeFieldWeightAt(t, 5) == 60000
                    && FileHelper.TimeFieldWeightAt(t, 8) == 1000,
                    "':'(2)=" + FileHelper.TimeFieldWeightAt(t, 2) + " ':'(5)=" + FileHelper.TimeFieldWeightAt(t, 5)
                    + " '.'(8)=" + FileHelper.TimeFieldWeightAt(t, 8));

                Func<string, int, int, double, string> step =
                    (text, caret, dir, max) => FileHelper.StepTimeText(text, caret, dir, max);

                check("毫秒段 +1", step(t, 9, +1, 0) == "00:00:12.501", step(t, 9, +1, 0));
                check("秒段 +1", step(t, 6, +1, 0) == "00:00:13.500", step(t, 6, +1, 0));
                check("分段 +1", step(t, 3, +1, 0) == "00:01:12.500", step(t, 3, +1, 0));
                check("时段 +1", step(t, 0, +1, 0) == "01:00:12.500", step(t, 0, +1, 0));
                check("秒段 -1", step(t, 7, -1, 0) == "00:00:11.500", step(t, 7, -1, 0));
                check("毫秒段 -1", step(t, 11, -1, 0) == "00:00:12.499", step(t, 11, -1, 0));
                log.AppendLine();

                log.AppendLine("进位（每段显示值恒为正常时间值）");
                check("59.500 秒段 +1 → 00:01:00.500", step("00:00:59.500", 7, +1, 0) == "00:01:00.500",
                    step("00:00:59.500", 7, +1, 0));
                check("59.999 毫秒段 +1 → 00:01:00.000", step("00:00:59.999", 11, +1, 0) == "00:01:00.000",
                    step("00:00:59.999", 11, +1, 0));
                check("59:59.999 分段 +1 → 01:00:59.999", step("00:59:59.999", 4, +1, 0) == "01:00:59.999",
                    step("00:59:59.999", 4, +1, 0));
                log.AppendLine();

                log.AppendLine("上下限夹取");
                check("起点再往下 → 停在 00:00:00.000", step("00:00:00.000", 0, -1, 0) == "00:00:00.000",
                    step("00:00:00.000", 0, -1, 0));
                check("起点毫秒段再往下 → 停在 00:00:00.000", step("00:00:00.000", 9, -1, 0) == "00:00:00.000",
                    step("00:00:00.000", 9, -1, 0));
                check("不超过视频时长（20000ms）", step("00:00:19.999", 11, +1, 20000) == "00:00:20.000",
                    step("00:00:19.999", 11, +1, 20000));
                check("已在时长上限 → 不动", step("00:00:20.000", 6, +1, 20000) == "00:00:20.000",
                    step("00:00:20.000", 6, +1, 20000));
                check("时间文本上限夹到 23:59:59.999", step("23:59:59.999", 4, +1, 0) == "23:59:59.999",
                    step("23:59:59.999", 4, +1, 0));
                log.AppendLine();

                log.AppendLine("其它 / 边界");
                check("无数字文本 → 不处理", FileHelper.StepTimeText("abc", 0, +1, 0) == null
                    && FileHelper.TimeFieldWeightAt("abc", 0) == 0, "null");
                check("空文本 → 不处理", FileHelper.StepTimeText("", 0, +1, 0) == null, "null");
                check("光标越界（>=长度）取最后一字符", step("00:00:12.500", 99, +1, 0) == "00:00:12.501",
                    step("00:00:12.500", 99, +1, 0));
                check("无毫秒的三段（01:02:03）时位 +1", step("01:02:03", 0, +1, 0) == "02:02:03.000",
                    step("01:02:03", 0, +1, 0));
                check("无毫秒的三段 秒位 +1", step("01:02:03", 6, +1, 0) == "01:02:04.000",
                    step("01:02:03", 6, +1, 0));
                check("窄小时位（1:02:03.004）时位 +1", step("1:02:03.004", 0, +1, 0) == "02:02:03.004",
                    step("1:02:03.004", 0, +1, 0));
                log.AppendLine();

                // ── ③ 真控件：鼠标坐标 → 段定位 ──
                // 前面 ② 测的是「字符下标 → 段」，这里补上「坐标 → 字符下标」那一段
                //（GetCharacterIndexFromPoint 的实际行为），两条链合起来 = 滚轮完整路径。
                // 文本视图要真实布局才会生成，所以临时开一个屏幕外的小窗托管文本框；
                // 用 GetRectFromCharacterIndex 取真实字形矩形做往返，不猜字体宽度。
                log.AppendLine("真控件坐标 → 字符下标 → 段定位");
                Window host = null;
                ShutdownMode prevMode = Application.Current.ShutdownMode;
                try
                {
                    Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;

                    const string sample = "00:00:12.500";
                    var box = new TextBox
                    {
                        Text = sample,
                        FontFamily = new FontFamily("Consolas"),
                        FontSize = 13,
                        Padding = new Thickness(8, 5, 8, 5),
                        Width = 240,
                        Height = 30
                    };

                    host = new Window
                    {
                        Width = 320,
                        Height = 90,
                        Left = -4000,
                        Top = -4000,
                        ShowInTaskbar = false,
                        WindowStyle = WindowStyle.None,
                        Content = box
                    };
                    host.Show();
                    host.UpdateLayout();
                    box.UpdateLayout();

                    Func<int, int> caretsAt = ci =>
                    {
                        Rect r = box.GetRectFromCharacterIndex(ci, false);
                        return box.GetCharacterIndexFromPoint(new Point(r.Left + r.Width / 2, r.Top + r.Height / 2), true);
                    };

                    int c0 = caretsAt(0), c6 = caretsAt(6), c9 = caretsAt(9);
                    check("字形 0（时）→ 时位", FileHelper.TimeFieldWeightAt(sample, c0) == 3600000, "caret=" + c0);
                    check("字形 6（秒）→ 秒位", FileHelper.TimeFieldWeightAt(sample, c6) == 1000, "caret=" + c6);
                    check("字形 9（毫秒）→ 毫秒位", FileHelper.TimeFieldWeightAt(sample, c9) == 1, "caret=" + c9);

                    check("鼠标落在框右端空白 → 毫秒位", FileHelper.TimeFieldWeightAt(sample,
                        box.GetCharacterIndexFromPoint(new Point(box.Width - 2, box.Height / 2), true)) == 1,
                        "caret=" + box.GetCharacterIndexFromPoint(new Point(box.Width - 2, box.Height / 2), true));
                }
                catch (Exception ex)
                {
                    log.AppendLine("  [FAIL] 真控件测量不可用：" + ex.GetType().Name + " " + ex.Message);
                    fail++;
                }
                finally
                {
                    if (host != null) host.Close();
                    Application.Current.ShutdownMode = prevMode;
                }
                log.AppendLine();

                // ── ④ MP4 索引直读（帧读取方案 · 方案三）──
                // 不解复用、不解码、不碰 ffmpeg：在内存里拼一个「最小合法 MP4」，
                // 用真实文件走一遍盒解析，把 stss/stts/ctts/mdhd 的换算钉死。
                log.AppendLine("MP4 索引直读（方案三 · stss / stts / ctts / mdhd）");

                string tmpA = Path.Combine(Path.GetTempPath(), "ffm_stss_a.mp4");
                string tmpB = Path.Combine(Path.GetTempPath(), "ffm_stss_b.mp4");
                string tmpC = Path.Combine(Path.GetTempPath(), "ffm_stss_c.mp4");
                string tmpD = Path.Combine(Path.GetTempPath(), "ffm_stss_d.mp4");
                string tmpE = Path.Combine(Path.GetTempPath(), "ffm_stss_e.mp4");

                Func<System.Collections.Generic.List<double>, string> fmtList = l =>
                {
                    var sb = new StringBuilder();
                    foreach (double v in l)
                    {
                        if (sb.Length > 0) sb.Append(", ");
                        sb.Append(v.ToString("F3"));
                    }
                    return "[" + sb + "]";
                };

                System.Collections.Generic.List<double> got;
                try
                {
                    File.WriteAllBytes(tmpA, BuildMiniMp4(true, false));
                    bool ok = Mp4KeyframeIndex.TryReadKeyframeTimes(tmpA, out got);
                    check("视频轨在前 → 解析成功", ok, ok ? fmtList(got) : "false");
                    check("关键帧数 = 3", ok && got.Count == 3, ok ? got.Count.ToString() : "-");
                    check("跨 stts / ctts 游程换算正确",
                        ok && got.Count == 3
                           && Math.Abs(got[0] - 0.010) < 1e-9
                           && Math.Abs(got[1] - 0.190) < 1e-9
                           && Math.Abs(got[2] - 0.340) < 1e-9,
                        ok ? fmtList(got) : "-");

                    // 音频轨排在前面（它有 mdhd/stts、没 stss）—— 必须仍取到视频轨的值，不能串轨
                    File.WriteAllBytes(tmpB, BuildMiniMp4(true, true));
                    ok = Mp4KeyframeIndex.TryReadKeyframeTimes(tmpB, out got);
                    check("音频轨在前 → 不串轨，仍取视频轨",
                        ok && got.Count == 3 && Math.Abs(got[1] - 0.190) < 1e-9,
                        ok ? fmtList(got) : "false");

                    // edit list（elst）：ffmpeg 报告 pts_time 时会减掉 media_time，必须复刻
                    File.WriteAllBytes(tmpE, BuildMiniMp4(true, false, 10));
                    ok = Mp4KeyframeIndex.TryReadKeyframeTimes(tmpE, out got);
                    check("带 edit list（media_time=10）→ 整片减去裁剪量",
                        ok && got.Count == 3
                           && Math.Abs(got[0] - 0.000) < 1e-9
                           && Math.Abs(got[1] - 0.180) < 1e-9
                           && Math.Abs(got[2] - 0.330) < 1e-9,
                        ok ? fmtList(got) : "false");

                    File.WriteAllBytes(tmpC, BuildMiniMp4(false, false));
                    check("没有 stss → false（交给回退）",
                        !Mp4KeyframeIndex.TryReadKeyframeTimes(tmpC, out got), "false");

                    File.WriteAllBytes(tmpD, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17 });
                    check("非 MP4 垃圾字节 → false",
                        !Mp4KeyframeIndex.TryReadKeyframeTimes(tmpD, out got), "false");
                    check("文件不存在 → false",
                        !Mp4KeyframeIndex.TryReadKeyframeTimes(Path.Combine(Path.GetTempPath(), "ffm_stss_none.mp4"), out got),
                        "false");
                    check("空路径 → false", !Mp4KeyframeIndex.TryReadKeyframeTimes("", out got), "false");

                    check("回退链：旧方案只有一档",
                        FfmConfig.FrameReadChain(FfmConfig.FrameReadLegacy).Length == 1, "1 档");
                    check("回退链：方案一末档 = 旧方案",
                        FfmConfig.FrameReadChain(FfmConfig.FrameReadPacket)[1] == FfmConfig.FrameReadLegacy, "-");
                    check("回退链：方案三末档 = 旧方案",
                        FfmConfig.FrameReadChain(FfmConfig.FrameReadStss)[1] == FfmConfig.FrameReadLegacy, "-");
                    check("回退链：复合 = stss → packet → 旧方案",
                        FfmConfig.FrameReadChain(FfmConfig.FrameReadComposite).Length == 3
                        && FfmConfig.FrameReadChain(FfmConfig.FrameReadComposite)[0] == FfmConfig.FrameReadStss
                        && FfmConfig.FrameReadChain(FfmConfig.FrameReadComposite)[2] == FfmConfig.FrameReadLegacy, "-");
                }
                catch (Exception ex)
                {
                    log.AppendLine("  [FAIL] MP4 索引用例异常：" + ex.GetType().Name + " " + ex.Message);
                    fail++;
                }
                finally
                {
                    foreach (string f in new[] { tmpA, tmpB, tmpC, tmpD, tmpE })
                    {
                        try { File.Delete(f); } catch { }
                    }
                }
                log.AppendLine();

                // ── ④ 拖入文件 → 按后缀自动开关「允许加载扩展名（本地 m3u8 专用）」──
                // SetInputFile 第一行就是 FileHelper.IsM3u8Path(path)，命不中才不动配置。
                log.AppendLine("拖入处理文件 → 自动开关 m3u8 模式（按后缀判定）");
                check(".m3u8 → 勾选", FileHelper.IsM3u8Path(@"D:\x\a.m3u8"), "true");
                check(".M3U8（大写）→ 勾选", FileHelper.IsM3u8Path(@"D:\x\A.M3U8"), "true");
                check(".mp4 → 取消勾选", !FileHelper.IsM3u8Path(@"D:\x\a.mp4"), "false");
                check(".m3u8.mp4（末段不是 m3u8）→ 取消勾选", !FileHelper.IsM3u8Path(@"D:\x\a.m3u8.mp4"), "false");
                check("无扩展名 → 取消勾选", !FileHelper.IsM3u8Path(@"D:\x\a"), "false");
                check("空路径 → 取消勾选", !FileHelper.IsM3u8Path(""), "false");
                log.AppendLine();

                // ── ⑤ 「一键截点」的分段边界（R84）──
                // 边界 = 0 → 各转场 → 片尾；贴边与过近的点要丢掉，否则会切出 0 长度空段。
                log.AppendLine("转场时间戳 → 截点边界（0 / 各转场 / 片尾）");
                Func<IList<double>, string> fmtB = l =>
                {
                    var sb = new StringBuilder();
                    foreach (double v in l) sb.Append(v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)).Append(' ');
                    return "[" + sb.ToString().Trim() + "]";
                };

                var b0 = AppCore.SceneCutBounds(null, 5000);
                check("没有转场 → 只剩 0 与片尾（仍算 1 段）",
                    b0.Count == 2 && b0[0] == 0 && b0[1] == 5000, fmtB(b0));

                var b1 = AppCore.SceneCutBounds(new List<double> { 1000, 2600.4 }, 5000);
                check("两个转场 → 4 个边界 / 3 段",
                    b1.Count == 4 && b1[1] == 1000
                    && Math.Abs(b1[2] - 2600.4) < 1e-6 && b1[3] == 5000, fmtB(b1));

                var b2 = AppCore.SceneCutBounds(new List<double> { 0, 0.4, 3000, 4999.6, 5000 }, 5000);
                check("贴边（0 / 片尾）与过近的点丢掉",
                    b2.Count == 3 && b2[1] == 3000, fmtB(b2));

                var b3 = AppCore.SceneCutBounds(new List<double> { 1000 }, 0);
                check("没有时长 → 空（不生成截点）", b3.Count == 0, fmtB(b3));
                log.AppendLine();

                // ── ⑥ 编码显示名（R86 标题栏徽标）──
                // 认不出来的要原样大写返回：宁可显示 "AVS3"，也不要悄悄换成"未知"。
                log.AppendLine("ffprobe codec_name → 显示名");
                check("h264 → H.264 / AVC", AppCore.CodecDisplayName("h264") == "H.264 / AVC",
                    AppCore.CodecDisplayName("h264"));
                check("hevc → H.265 / HEVC", AppCore.CodecDisplayName("hevC") == "H.265 / HEVC",
                    AppCore.CodecDisplayName("hevC"));
                check("av1 / vp9 原义", AppCore.CodecDisplayName("av1") == "AV1"
                    && AppCore.CodecDisplayName("vp9") == "VP9", "");
                check("png → PNG（图片）", AppCore.CodecDisplayName("png") == "PNG",
                    AppCore.CodecDisplayName("png"));
                check("未知编码原样大写", AppCore.CodecDisplayName("avs3") == "AVS3",
                    AppCore.CodecDisplayName("avs3"));
                check("空编码 → 空串（徽标收起）", AppCore.CodecDisplayName(null) == ""
                    && AppCore.CodecDisplayName("  ") == "", "");
                log.AppendLine();

                // ── ⑦ 源文件编码器（R88：CPU 软编 / GPU 硬编）──
                // 依据是视频流的 encoder 标签。ffmpeg 写 "Lavc61.21.100 libx265"，
                // 前一段是库版本号要跳过，后半段才是编码器名。
                log.AppendLine("encoder 标签 → 软编 / 硬编");
                bool gpuTag;
                string n1 = AppCore.EncoderDisplayName("Lavc61.21.100 libx264", out gpuTag);
                check("Lavc… libx264 → x264 / CPU", n1 == "x264" && !gpuTag, n1);
                string n2 = AppCore.EncoderDisplayName("Lavc61.21.100 h264_nvenc", out gpuTag);
                check("Lavc… h264_nvenc → NVENC / GPU", n2 == "NVENC（GPU）" && gpuTag, n2);
                string n3 = AppCore.EncoderDisplayName("hevc_qsv", out gpuTag);
                check("hevc_qsv → QSV / GPU", n3 == "QSV（GPU）" && gpuTag, n3);
                string n4 = AppCore.EncoderDisplayName("Lavc61.21.100 libx265", out gpuTag);
                check("Lavc… libx265 → x265 / CPU", n4 == "x265" && !gpuTag, n4);
                string n5 = AppCore.EncoderDisplayName("x264 - core 164 r3095", out gpuTag);
                check("非 ffmpeg 写法（x264 - core …）→ x264", n5 == "x264" && !gpuTag, n5);
                check("纯 muxer 版本号 → 空（判不了软硬）",
                    AppCore.EncoderDisplayName("Lavf61.9.100", out gpuTag) == ""
                    && AppCore.EncoderDisplayName("", out gpuTag) == "", "");
                check("IsMuxerOnlyTag 认 Lavf/Lavc", AppCore.IsMuxerOnlyTag("Lavf61.9.100")
                    && AppCore.IsMuxerOnlyTag("Lavc61.21.100")
                    && !AppCore.IsMuxerOnlyTag("Lavc61.21.100 libx265"), "");
                string tip1;
                string bad1 = AppCore.CodecBadgeText("hevc", "Lavc61.21.100 hevc_nvenc", false, out tip1);
                check("徽标：H.265 / HEVC · NVENC（GPU）", bad1 == "H.265 / HEVC · NVENC（GPU）", bad1);
                string tip2;
                string bad2 = AppCore.CodecBadgeText("h264", "Lavc61.21.100 libx264", false, out tip2);
                check("徽标：H.264 / AVC · x264", bad2 == "H.264 / AVC · x264", bad2);
                string tip3;
                string bad3 = AppCore.CodecBadgeText("png", "Lavc61.21.100 libx264", true, out tip3);
                check("徽标：图片只写 PNG（不跟编码器）", bad3 == "PNG", bad3);
                string tip4;
                string bad4 = AppCore.CodecBadgeText("h264", "", false, out tip4);
                check("徽标：无编码器信息 → 只写编码格式", bad4 == "H.264 / AVC" && tip4.Length > 0, bad4);
                log.AppendLine();

                // ── ⑧ 输出编码 → 命令拼装（R89）──
                // 这一层最容易出「界面选了、命令里没变」的静默偏差（旧版五处硬编码 libx264）。
                log.AppendLine("输出编码 → 命令拼装");
                var ec = AppCore.Instance;
                string oldEnc = ec.VideoEncoder;
                bool oldFast = ec.FastCutEnabled;
                FastCutMode oldMode = ec.FastCut;
                int oldRot = ec.Rotation;
                double oldCrf = ec.Crf;
                string oldQuality = ec.QualityLevel;   // R92
                try
                {
                    ec.FastCutEnabled = true;
                    ec.FastCut = FastCutMode.FullEncode;
                    ec.Rotation = -1;

                    var d8 = new ProcessFileDto { crf = "-1" };
                    ec.VideoEncoder = "hevc_x265";
                    ec.AssignmentProcessFile("in.mp4", "out.mp4", d8);
                    string c8 = ec.ConvertCmd(d8);
                    check("H.265(x265) → -c:v libx265 + hvc1",
                        c8.Contains("-c:v libx265") && c8.Contains("-tag:v hvc1"), c8);

                    var d8b = new ProcessFileDto { crf = "-1" };
                    ec.AssignmentProcessFile("in.mp4", "out.mkv", d8b);
                    string c8b = ec.ConvertCmd(d8b);
                    check("H.265 输出 .mkv 时不打 hvc1（否则 ffmpeg 报错）",
                        c8b.Contains("-c:v libx265") && !c8b.Contains("-tag:v hvc1"), c8b);

                    ec.VideoEncoder = "av1_svt";
                    ec.Crf = 30;                       // 🔴 AssignmentProcessFile 会用 core.Crf 覆盖 dto.crf
                    var d8c = new ProcessFileDto { crf = "30" };
                    ec.AssignmentProcessFile("in.mp4", "out.mp4", d8c);
                    string c8c = ec.ConvertCmd(d8c);
                    check("AV1 → -c:v libsvtav1 -crf 30",
                        c8c.Contains("-c:v libsvtav1") && c8c.Contains("-crf 30"), c8c);

                    ec.VideoEncoder = "hevc_nvenc";
                    ec.Crf = 28;
                    var d8d = new ProcessFileDto { crf = "28" };
                    ec.AssignmentProcessFile("in.mp4", "out.mp4", d8d);
                    string c8d = ec.ConvertCmd(d8d);
                    check("H.265 NVENC → -cq 28（硬编不写 -crf）",
                        c8d.Contains("-c:v hevc_nvenc") && c8d.Contains("-cq 28") && !c8d.Contains("-crf"), c8d);

                    // ── R92：-1 = 不传参，交回编码器自己决定（回滚 R91 的「-1 → 高质量档」）──
                    ec.VideoEncoder = "h264_nvenc";
                    ec.Crf = -1;
                    var dq1 = new ProcessFileDto { crf = "-1" };
                    ec.AssignmentProcessFile("in.mp4", "out.mp4", dq1);
                    string cq1 = ec.ConvertCmd(dq1);
                    check("crf=-1 → 不传质量参数（NVENC 也不给 -cq）",
                        cq1.Contains("-c:v h264_nvenc") && !cq1.Contains("-cq") && !cq1.Contains("-crf"), cq1);

                    ec.VideoEncoder = "hevc_x265";
                    ec.Crf = -1;
                    var dq2 = new ProcessFileDto { crf = "-1" };
                    ec.AssignmentProcessFile("in.mp4", "out.mp4", dq2);
                    string cq2 = ec.ConvertCmd(dq2);
                    check("crf=-1 → H.265 也不传 -crf（交给 x265 默认 28）",
                        cq2.Contains("-c:v libx265") && !cq2.Contains("-crf"), cq2);

                    ec.VideoEncoder = "av1_svt";
                    ec.Crf = -1;
                    var dq3 = new ProcessFileDto { crf = "-1" };
                    ec.AssignmentProcessFile("in.mp4", "out.mp4", dq3);
                    string cq3 = ec.ConvertCmd(dq3);
                    check("crf=-1 → AV1 也不传 -crf（交给 SVT 默认 35）",
                        cq3.Contains("-c:v libsvtav1") && !cq3.Contains("-crf"), cq3);

                    // 手动填的值必须原样生效
                    ec.VideoEncoder = "hevc_x265";
                    ec.Crf = 28;
                    var dq4 = new ProcessFileDto { crf = "28" };
                    ec.AssignmentProcessFile("in.mp4", "out.mp4", dq4);
                    string cq4 = ec.ConvertCmd(dq4);
                    check("手动填 28 → 用 28",
                        cq4.Contains("-crf 28"), cq4);

                    // ── R92/R97：画质档位表（R97 三列按实测「同画质」重标）──
                    check("档位：高画质 = 23 / 24 / 31（实测跟 x264 CRF23 同画质）",
                        QualityCatalog.Find("high").H264 == 23
                        && QualityCatalog.Find("high").H265 == 24
                        && QualityCatalog.Find("high").Av1 == 31, "");

                    check("档位：极高 18/18/20 · 中 27/27/37 · 低 31/31/44",
                        QualityCatalog.Find("ultra").H264 == 18 && QualityCatalog.Find("ultra").H265 == 18
                        && QualityCatalog.Find("ultra").Av1 == 20
                        && QualityCatalog.Find("medium").H264 == 27 && QualityCatalog.Find("medium").H265 == 27
                        && QualityCatalog.Find("medium").Av1 == 37
                        && QualityCatalog.Find("low").H264 == 31 && QualityCatalog.Find("low").H265 == 31
                        && QualityCatalog.Find("low").Av1 == 44, "");

                    check("档位：编码默认 = -1（各编码族一致）",
                        QualityCatalog.Find("default").ValueFor("h264") == -1
                        && QualityCatalog.Find("default").ValueFor("hevc") == -1
                        && QualityCatalog.Find("default").ValueFor("av1") == -1, "");

                    // 🔴 厂家默认 ≠ 「高画质」：R97 前两者同值，重标后必须分开（-1 显示真值靠它）
                    check("厂家默认 CRF：h264 23 / hevc 28 / av1 35（不能从档位表里捞）",
                        QualityCatalog.VendorDefaultCrf("h264") == 23
                        && QualityCatalog.VendorDefaultCrf("hevc") == 28
                        && QualityCatalog.VendorDefaultCrf("av1") == 35
                        && QualityCatalog.Find("high").H265 != QualityCatalog.VendorDefaultCrf("hevc"), "");

                    check("档位反查：h264 23 → 高画质 / hevc 24 → 高画质（各按自己的刻度）",
                        QualityCatalog.Match(23, "h264").Id == "high"
                        && QualityCatalog.Match(24, "hevc").Id == "high"
                        && QualityCatalog.Match(31, "av1").Id == "high", "");

                    check("档位反查：hevc 28（厂家默认）不再等于「高画质」→ 自定义",
                        QualityCatalog.Match(28, "hevc").Id == QualityCatalog.CustomId, "");

                    check("档位反查：25 谁都不是 → 自定义",
                        QualityCatalog.Match(25, "h264").Id == QualityCatalog.CustomId, "");

                    check("档位反查：-1 → 编码默认",
                        QualityCatalog.Match(-1, "h264").Id == QualityCatalog.DefaultId, "");

                    // 换编码时档位跟着走：高画质 23(h264) → 24(hevc)
                    ec.VideoEncoder = "h264_x264";
                    ec.SetQualityLevel("high");
                    string crfH264 = ec.Crf.ToString();
                    ec.SetVideoEncoder("hevc_x265");
                    string crfHevc = ec.Crf.ToString();
                    check("换编码保持档位：high 在 h264 是 23、换到 hevc 变 24",
                        crfH264 == "23" && crfHevc == "24" && ec.QualityLevel == "high", crfH264 + "/" + crfHevc);

                    // 自定义档：换编码不动数字
                    ec.Crf = 25;
                    ec.QualityLevel = QualityCatalog.CustomId;
                    ec.SetVideoEncoder("h264_x264");
                    check("自定义档换编码不动数字",
                        Math.Abs(ec.Crf - 25) < 0.001, ec.Crf.ToString());

                    // 手改数字正好等于某档 → 认那档
                    ec.VideoEncoder = "hevc_x265";
                    ec.SetCrf(24);
                    check("手改 24（hevc）→ 回落到「高画质」而不是自定义",
                        ec.QualityLevel == "high", ec.QualityLevel);

                    // ── R100：「无（不传参数）」与 m3u8 的优先级 ──
                    ec.SetVideoEncoder("auto");
                    var dn = new ProcessFileDto { crf = "-1" };
                    ec.AssignmentProcessFile("in.mp4", "out.mp4", dn);
                    string cn = ec.ConvertCmd(dn);
                    check("「无」→ 命令里没有 -c:v、也没有 -crf",
                        !cn.Contains("-c:v") && !cn.Contains("-crf"), cn);
                    check("「无」→ 码率系数归 -1（界面不挂假档位）", ec.Crf < 0, ec.Crf.ToString());

                    bool oldM3 = ec.M3u8Mode;
                    try
                    {
                        // 用户实测的现场：m3u8 + 快速剪辑「全重编码」→ 冒出 -c:v libx264（慢）
                        ec.M3u8Mode = true;
                        ec.FastCutEnabled = true;
                        ec.FastCut = FastCutMode.FullEncode;
                        ec.SetVideoEncoder("h264_x264");
                        ec.Crf = 23;
                        var dm = new ProcessFileDto { crf = "23" };
                        ec.AssignmentProcessFile(@"D:\x\index.m3u8", "out.mp4", dm);
                        string cm = ec.ConvertCmd(dm);
                        check("m3u8 + 快速剪辑·全重编码 → 仍走 -c copy（秒转，不许重编码）",
                            cm.Contains("-c copy") && cm.Contains("aac_adtstoasc") && !cm.Contains("-c:v"), cm);

                        ec.SetVideoEncoder("auto");
                        var dm2 = new ProcessFileDto { crf = "-1" };
                        ec.AssignmentProcessFile(@"D:\x\index.m3u8", "out.mp4", dm2);
                        string cm2 = ec.ConvertCmd(dm2);
                        check("m3u8 + 「无」→ 同样是 -c copy，且没有任何视频参数",
                            cm2.Contains("-c copy") && !cm2.Contains("-c:v") && !cm2.Contains("-crf"), cm2);
                    }
                    finally { ec.M3u8Mode = oldM3; }

                    check("默认项 = 「无（不传参数）」，且排第一（All[0] 会被 Find 当兜底）",
                        EncoderCatalog.Find(null).Auto && EncoderCatalog.All[0].Auto
                        && EncoderCatalog.All[0].Id == EncoderCatalog.DefaultId, EncoderCatalog.All[0].Label);
                    check("未知 id 回落默认「无」",
                        EncoderCatalog.Find("no-such-id").Id == EncoderCatalog.DefaultId, "");
                    check("迁移：旧勾选框 True → h264_nvenc",
                        EncoderCatalog.MigrateFromNvencCheckbox(true) == "h264_nvenc", "");
                    check("迁移：旧勾选框 False / 缺失 → 不迁移（走默认）",
                        EncoderCatalog.MigrateFromNvencCheckbox(false) == null
                        && EncoderCatalog.MigrateFromNvencCheckbox(null) == null, "");

                    // ── R102：一键填入（画质评估页的压缩建议 → 压缩页）──
                    // 🔴 顺序坑：SetVideoEncoder 会按档位重算 Crf，先设 Crf 再换编码器会被覆盖掉
                    ec.SetVideoEncoder("h264_x264");
                    ec.SetCrf(23);
                    ec.ApplyCompressAdvice(0, "hevc_x265", 18);
                    check("一键填入：编码器与 CRF 都落地（顺序不能反）",
                        ec.VideoEncoder == "hevc_x265" && Math.Abs(ec.Crf - 18) < 0.001,
                        ec.VideoEncoder + " / " + ec.Crf);

                    // R102·2：压缩页还没载入文件（VideoWidth=0）时，填入要顺手把源尺寸认领回去 ——
                    // 否则输出下拉按源短边列不出任何降级档，刚填的 1080p 当场被清成 0
                    // （用户实测：「编码器/CRF 都填上了，输出还是原始」）。
                    {
                        var pW0 = typeof(AppCore).GetProperty("VideoWidth");
                        var pH0 = typeof(AppCore).GetProperty("VideoHeight");
                        int kw = ec.VideoWidth, kh = ec.VideoHeight;
                        try
                        {
                            pW0.SetValue(ec, 0);
                            pH0.SetValue(ec, 0);
                            ec.OutputShortSide = 0;
                            ec.ApplyCompressAdvice(1080, "hevc_x265", 18, 2160, 3840);
                            check("一键填入：源尺寸未知时一起认领，短边 1080 不被清掉",
                                ec.VideoWidth == 2160 && ec.VideoHeight == 3840
                                && ec.OutputShortSide == 1080,
                                ec.VideoWidth + "×" + ec.VideoHeight + " / 短边 " + ec.OutputShortSide);
                        }
                        finally { pW0.SetValue(ec, kw); pH0.SetValue(ec, kh); }
                    }

                    // ── R102·3：压缩建议的精度档 ──
                    {
                        var pt = SuggestPlan.Find("turbo");
                        var pf = SuggestPlan.Find("fast");
                        var ps = SuggestPlan.Find("standard");
                        check("精度档：不传就落到默认「快」",
                            SuggestPlan.Find(null).Id == "fast", SuggestPlan.Find(null).Id);
                        check("精度档：越快段长越短、试压次数越少",
                            pt.SegSeconds < pf.SegSeconds && pf.SegSeconds < ps.SegSeconds
                            && pt.MaxProbes < pf.MaxProbes && pf.MaxProbes <= ps.MaxProbes,
                            pt.SegSeconds + "/" + pf.SegSeconds + "/" + ps.SegSeconds + " 秒  "
                            + pt.MaxProbes + "/" + pf.MaxProbes + "/" + ps.MaxProbes + " 次");
                        // 预计时间必须是「超快 < 快 < 标准」，否则下拉旁边那行就是误导
                        double e1 = SuggestPlan.EstimateSeconds(pt, 60, 2160, 3840);
                        double e2 = SuggestPlan.EstimateSeconds(pf, 60, 2160, 3840);
                        double e3 = SuggestPlan.EstimateSeconds(ps, 60, 2160, 3840);
                        check("预计耗时：超快 < 快 < 标准（4K 60 秒源）",
                            e1 > 0 && e1 < e2 && e2 < e3,
                            e1.ToString("0") + " / " + e2.ToString("0") + " / " + e3.ToString("0") + " 秒");
                        check("预计耗时：小分辨率源不会比 4K 还慢",
                            SuggestPlan.EstimateSeconds(pf, 60, 854, 480)
                                < SuggestPlan.EstimateSeconds(pf, 60, 2160, 3840), "");
                        // 短样本码率折算：0.3 秒 ×1.14、0.5 秒 ×1.06、1 秒不折
                        var m = typeof(VmafService).GetMethod("SegLenBias",
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                        double b03 = (double)m.Invoke(null, new object[] { 0.3 });
                        double b05 = (double)m.Invoke(null, new object[] { 0.5 });
                        double b10 = (double)m.Invoke(null, new object[] { 1.0 });
                        check("试压体积：短样本按 1/len 折回 1 秒基准（实测 1.14 / 1.06 / 1.00）",
                            Math.Abs(b03 - 1.14) < 0.02 && Math.Abs(b05 - 1.06) < 0.02 && b10 == 1.0,
                            b03.ToString("0.00") + " / " + b05.ToString("0.00") + " / " + b10.ToString("0.00"));
                    }

                    // 输出缩放滤镜（纯函数，竖屏按宽缩 / 横屏按高缩 / 绝不放大）
                    check("竖屏 2160×3840 → 短边 1080 按**宽**缩",
                        AppCore.ScaleFilterFor(2160, 3840, 1080) == "scale=1080:-2,setsar=1",
                        AppCore.ScaleFilterFor(2160, 3840, 1080) ?? "null");
                    check("横屏 3840×2160 → 短边 1080 按**高**缩",
                        AppCore.ScaleFilterFor(3840, 2160, 1080) == "scale=-2:1080,setsar=1",
                        AppCore.ScaleFilterFor(3840, 2160, 1080) ?? "null");
                    check("目标比源还大 → 不放大",
                        AppCore.ScaleFilterFor(1920, 1080, 1440) == null, "");
                    check("短边 0 / 源未知 → 不缩放",
                        AppCore.ScaleFilterFor(3840, 2160, 0) == null
                        && AppCore.ScaleFilterFor(0, 0, 1080) == null, "");

                    // ── R102：缩放要真的进命令，且不能和流复制撞车 ──
                    // `VideoWidth` 是 private set（只由探测写入），这里用反射铺一个 4K ——
                    // 否则 `OutputScaleFilter()` 恒为 null，下面三条断言等于没测。
                    // 为什么非测这条：`-vf` 与 `-c copy` 同时出现 ffmpeg 会直接报错，
                    // 输出文件根本建不出来（R59 旋转、R100 m3u8 都是这一类）。
                    var pW = typeof(AppCore).GetProperty("VideoWidth");
                    var pH = typeof(AppCore).GetProperty("VideoHeight");
                    int bw = ec.VideoWidth, bh = ec.VideoHeight;
                    try
                    {
                        pW.SetValue(ec, 3840);
                        pH.SetValue(ec, 2160);
                        ec.OutputShortSide = 1080;
                        ec.Rotation = -1;
                        ec.FastCutEnabled = true;
                        ec.FastCut = FastCutMode.FrameSync;
                        ec.SetVideoEncoder("hevc_x265");
                        var ds = new ProcessFileDto { crf = "23" };

                        ec.AssignmentProcessFile("in.mp4", "out.mp4", ds);
                        string cs = ec.ConvertCmd(ds);
                        check("缩放 + 帧同步：滤镜进命令，且不再走 -c copy",
                            cs.Contains("-vf \"scale=-2:1080,setsar=1\"") && !cs.Contains("-c copy")
                            && cs.Contains("-c:v"), cs);

                        ec.Rotation = 1;
                        ec.AssignmentProcessFile("in.mp4", "out.mp4", ds);
                        string cs2 = ec.ConvertCmd(ds);
                        check("旋转 + 缩放：缩放排在旋转**之后**（先缩会让 transpose 坐标假设失效）",
                            cs2.Contains("-vf \"transpose=1,scale=-2:1080,setsar=1\""), cs2);

                        ec.OutputShortSide = 0;
                        ec.Rotation = -1;
                        ec.AssignmentProcessFile("in.mp4", "out.mp4", ds);
                        string cs3 = ec.ConvertCmd(ds);
                        check("不缩放时帧同步仍走 -c copy（没被误伤）",
                            cs3.Contains("-c copy") && !cs3.Contains("-vf "), cs3);
                    }
                    finally
                    {
                        pW.SetValue(ec, bw);
                        pH.SetValue(ec, bh);
                        ec.OutputShortSide = 0;
                    }
                }
                finally
                {
                    ec.VideoEncoder = oldEnc;
                    ec.FastCutEnabled = oldFast;
                    ec.FastCut = oldMode;
                    ec.Rotation = oldRot;
                    ec.Crf = oldCrf;
                    ec.QualityLevel = oldQuality;
                }
                log.AppendLine();

                log.AppendLine("通过 " + pass + " 项，失败 " + fail + " 项");
                log.AppendLine(fail == 0 ? "OPSTEST OK" : "OPSTEST FAILED");
            }
            catch (Exception ex)
            {
                log.AppendLine();
                log.AppendLine("OPSTEST EXCEPTION");
                log.AppendLine(ex.ToString());
            }

            try
            {
                File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "opstest.log"),
                    log.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }

        // ════════════════════════════════════════════════════════════
        //  画质评估（VMAF）体检：ffm.exe --vmaftest "参考" "待测" [精度id]
        //  stdout 无输出（WinExe），结果写 vmaftest.log
        // ════════════════════════════════════════════════════════════
        public static void RunVmafTest(string reference, string distorted, string precisionId)
        {
            var log = new StringBuilder();
            var sw = Stopwatch.StartNew();
            // precisionId = "noref" → 强制走无参考对比（此时精度档只借它的评估尺寸）
            bool noRef = string.Equals(precisionId, "noref", StringComparison.OrdinalIgnoreCase);
            if (noRef) precisionId = "quick";
            try
            {
                var svc = new VmafService(AppCore.Instance.Ffmpeg);
                var p = VmafService.FindPrecision(precisionId);

                int rw, rh, dw, dh;
                svc.ProbeSize(reference, out rw, out rh);
                svc.ProbeSize(distorted, out dw, out dh);
                double rDur = svc.ProbeDuration(reference);
                double dDur = svc.ProbeDuration(distorted);

                log.AppendLine("VMAF precision=" + p.Id);
                log.AppendLine("ref = " + reference);
                log.AppendLine("dis = " + distorted);
                log.AppendLine(string.Format("ref {0}x{1} {2:0.00}s / dis {3}x{4} {5:0.00}s",
                    rw, rh, rDur, dw, dh, dDur));
                log.AppendLine("estimate " + VmafService.EstimateSeconds(
                    p, Math.Min(rDur, dDur), rw, rh).ToString("0.0") + "s");

                var r = svc.Run(reference, distorted, p, null, (done, total, text) => { },
                    // 每条日志都以 \r\n 收尾（UI 侧是原样拼接），AppendLine 会因此多出空行，
                    // 这里按物理行拆开、逐行加 LOG 前缀。
                    s => { foreach (var line in s.Split('\n'))
                               if (line.TrimEnd('\r').Length > 0) log.AppendLine("LOG " + line.TrimEnd('\r')); },
                    noRef);
                log.AppendLine("mode=" + (r.NoRefMode ? "NO-REF" : "VMAF")
                    + " timeOffset=" + r.TimeOffsetSec.ToString("+0.000;-0.000;0.000"));
                if (r.NoRefMode)
                {
                    log.AppendLine("verdict " + r.NoRefVerdict);
                    foreach (var row in r.NoRefRows)
                        log.AppendLine("  ROW " + row.Label + " | " + row.A + " | " + row.B + " | better=" + row.Better);
                }
                log.AppendLine("ok=" + r.Ok + " err=" + r.Error);
                log.AppendLine(string.Format("mean={0:0.00} min={1:0.00} max={2:0.00} frames={3} elapsed={4:0.0}s",
                    r.Mean, r.Min, r.Max, r.FrameCount, r.ElapsedSec));
                foreach (var s in r.Segments)
                    log.AppendLine(string.Format("  seg{0} @{1:0.0}s mean={2:0.00} frames={3} {4}",
                        s.Index, s.StartSec, s.Mean, s.Frames, s.Error));
                if (r.FrameScores != null) log.AppendLine("frameScores=" + r.FrameScores.Length);
                if (r.FrameTimes != null) log.AppendLine("frameTimes=" + r.FrameTimes.Length
                    + " " + (r.FrameTimes.Length > 0 ? r.FrameTimes[0].ToString("0.00") : "-")
                    + "→" + (r.FrameTimes.Length > 0 ? r.FrameTimes[r.FrameTimes.Length - 1].ToString("0.00") : "-") + "s");
                log.AppendLine("pairedByIndex=" + r.PairedByIndex + " refFrames=" + svc.ProbeFrameCount(reference)
                    + " disFrames=" + svc.ProbeFrameCount(distorted));
                // 掉分的帧单独列出来：曲线上的「尖刺」到底是不是真帧
                if (r.FrameScores != null && r.FrameTimes != null)
                {
                    int bad = 0;
                    for (int i = 0; i < r.FrameScores.Length && bad < 12; i++)
                        if (r.FrameScores[i] < 60)
                        {
                            log.AppendLine(string.Format("  LOW frame#{0} @{1:0.000}s = {2:0.0}",
                                i, r.FrameTimes[i], r.FrameScores[i]));
                            bad++;
                        }
                    if (bad == 0) log.AppendLine("  LOW none");
                }
                // 时间轴走势：按帧数等分 8 段打均分，一眼看出「整体低」还是「后段掉」
                if (r.FrameScores != null && r.FrameScores.Length >= 8)
                {
                    int step = r.FrameScores.Length / 8;
                    var sb = new StringBuilder();
                    for (int i = 0; i < 8; i++)
                    {
                        int from = i * step, to = (i == 7) ? r.FrameScores.Length : from + step;
                        double acc = 0;
                        for (int k = from; k < to; k++) acc += r.FrameScores[k];
                        sb.Append((acc / (to - from)).ToString("0.0")).Append(' ');
                    }
                    log.AppendLine("trend(1/8)=" + sb.ToString().TrimEnd());
                }
            }
            catch (Exception ex)
            {
                log.AppendLine("VMAFTEST EXCEPTION");
                log.AppendLine(ex.ToString());
            }
            log.AppendLine("total " + sw.Elapsed.TotalSeconds.ToString("0.0") + "s");

            try
            {
                File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "vmaftest.log"),
                    log.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }

        // ════════════════════════════════════════════════════════════
        //  压缩建议体检：ffm.exe --advicetest "视频"
        //  stdout 无输出（WinExe），结果写 advicetest.log
        // ════════════════════════════════════════════════════════════
        public static void RunAdviceTest(string path, string precisionId = null)
        {
            var log = new StringBuilder();
            var sw = Stopwatch.StartNew();
            try
            {
                var svc = new VmafService(AppCore.Instance.Ffmpeg);
                var prec = SuggestPlan.Find(precisionId);
                log.AppendLine("precision=" + prec.Id + "  seg=" + prec.SegSeconds + "s  maxProbes=" + prec.MaxProbes);
                var a = svc.Suggest(path, prec, (d, t, txt) => { },
                    s => log.Append("LOG ").Append(s.Replace("\r\n", "\r\nLOG ")).AppendLine());

                log.AppendLine("── 结果 ──");
                log.AppendLine("ok=" + a.Ok + "  error=" + a.Error);
                log.AppendLine("src=" + a.SrcW + "x" + a.SrcH + "  fps=" + a.SrcFps.ToString("0.###")
                    + "  dur=" + a.Duration.ToString("0.00") + "  bytes=" + a.SrcBytes
                    + "  mbps=" + (a.SrcBitrate / 1e6).ToString("0.00"));
                log.AppendLine("probeShortSide=" + a.ProbeShortSide
                    + "  roundTrip=" + a.RoundTrip.ToString("0.00")
                    + "  edgeGain=" + a.EdgeGain.ToString("0.0") + "%"
                    + "  fakeHighRes=" + a.FakeHighRes);
                log.AppendLine("out=" + a.OutW + "x" + a.OutH + "  crf=" + a.Crf
                    + "  estMbps=" + a.EstMbps.ToString("0.00")
                    + "  estBytes=" + a.EstBytes + " (" + (a.EstBytes / 1048576.0).ToString("0.0") + " MiB)"
                    + "  vmaf=" + a.TestVmaf.ToString("0.00")
                    + "  tried=" + a.Tried);
                log.AppendLine("worthIt=" + a.WorthIt + "  meetsTarget=" + a.MeetsTarget
                    + "  encoder=" + a.EncoderId);
                log.AppendLine("── 候选 ──");
                foreach (var c in a.Rows)
                    log.AppendLine((c.Side == 0 ? "原尺寸" : c.Side + "p") + " " + c.W + "x" + c.H
                        + " crf=" + c.Crf + "  " + (c.Bytes / 1048576.0).ToString("0.00") + " MiB"
                        + "  vmaf=" + c.Vmaf.ToString("0.00") + (c.Chosen ? "   ← 选它" : ""));
                log.AppendLine("advice=" + a.Advice.Replace("\r\n", " / "));
            }
            catch (Exception ex)
            {
                log.AppendLine("ADVICETEST EXCEPTION");
                log.AppendLine(ex.ToString());
            }
            log.AppendLine("total " + sw.Elapsed.TotalSeconds.ToString("0.0") + "s");

            try
            {
                File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "advicetest.log"),
                    log.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }

        // ════════════════════════════════════════════════════════════
        //  内存里拼一个「最小合法 MP4」，专供方案三（stss 直读）单测
        //  结构：ftyp + moov[ mvhd, trak(音频，可选), trak(视频：mdhd/hdlr/minf/stbl[stts,ctts,stss]) ]
        //  视频轨固定：timescale=1000，stts=(3×100, 2×50)、ctts(v1)=(1×+10, 4×-10)、stss=1,3,5
        //  → 三个关键帧 PTS = 10、190、340（时间基单位）→ 0.010 / 0.190 / 0.340 秒
        // ════════════════════════════════════════════════════════════

        private static byte[] BuildMiniMp4(bool withSyncSample, bool audioFirst, int elstMediaTime = -1)
        {
            byte[] stblVideo = Mp4Box("stbl",
                Mp4Box("stts", SttsBox(3, 100, 2, 50)),
                Mp4Box("ctts", CttsBox(1, 1, 10, 4, -10)),
                withSyncSample ? Mp4Box("stss", StssBox(1, 3, 5)) : Mp4Box("stsd", new byte[8]));

            byte[] trakVideo = Mp4Box("trak",
                Mp4Box("tkhd", new byte[8]),
                // edts/elst：ffmpeg 报告 pts_time 时会减掉 media_time（此处模拟 512/15360 那种起始裁剪）
                elstMediaTime >= 0 ? Mp4Box("edts", Mp4Box("elst", ElstBox(elstMediaTime))) : new byte[0],
                Mp4Box("mdia",
                    Mp4Box("mdhd", MdhdBox(1000)),
                    Mp4Box("hdlr", HdlrBox("vide")),
                    Mp4Box("minf", stblVideo)));

            // 音频轨：有自己的 mdhd(44100) 与 stts，但没有 stss —— 用来验证解析不会「串轨」
            byte[] trakAudio = Mp4Box("trak",
                Mp4Box("tkhd", new byte[8]),
                Mp4Box("mdia",
                    Mp4Box("mdhd", MdhdBox(44100)),
                    Mp4Box("hdlr", HdlrBox("soun")),
                    Mp4Box("minf", Mp4Box("stbl", Mp4Box("stts", SttsBox(9, 1024))))));

            byte[] moov = Mp4Box("moov",
                Mp4Box("mvhd", MvhdBox(1000)),
                audioFirst ? Cat(trakAudio, trakVideo) : Cat(trakVideo, trakAudio));

            byte[] ftyp = Mp4Box("ftyp",
                Encoding.ASCII.GetBytes("isom"), Be32(512), Encoding.ASCII.GetBytes("isomiso2"));
            return Cat(ftyp, moov);
        }

        /// <summary>拼一个盒：4 字节长度 + 4 字符类型 + 载荷</summary>
        private static byte[] Mp4Box(string type, params byte[][] parts)
        {
            byte[] payload = Cat(parts);
            var buf = new byte[8 + payload.Length];
            int size = buf.Length;
            buf[0] = (byte)(size >> 24); buf[1] = (byte)(size >> 16);
            buf[2] = (byte)(size >> 8); buf[3] = (byte)size;
            Array.Copy(Encoding.ASCII.GetBytes(type), 0, buf, 4, 4);
            Array.Copy(payload, 0, buf, 8, payload.Length);
            return buf;
        }

        private static byte[] Cat(params byte[][] parts)
        {
            int n = 0;
            foreach (byte[] p in parts) n += p.Length;
            var buf = new byte[n];
            int o = 0;
            foreach (byte[] p in parts) { Array.Copy(p, 0, buf, o, p.Length); o += p.Length; }
            return buf;
        }

        private static byte[] Be32(int v)
        {
            return new byte[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v };
        }

        /// <summary>mdhd（v0）：ver/flags + creation + modification + timescale + duration + language + pre_defined</summary>
        private static byte[] MdhdBox(int timescale)
        {
            return Cat(new byte[4], new byte[4], new byte[4], Be32(timescale), new byte[4], new byte[2], new byte[2]);
        }

        /// <summary>mvhd（v0，只要前 16 字节够读电影时间基）：ver/flags + creation + modification + timescale + duration</summary>
        private static byte[] MvhdBox(int timescale)
        {
            return Cat(new byte[4], new byte[4], new byte[4], Be32(timescale), new byte[4]);
        }

        /// <summary>elst（v0）：ver/flags + count + (segment_duration, media_time, rate)</summary>
        private static byte[] ElstBox(int mediaTime)
        {
            return Cat(new byte[4], Be32(1), Be32(1000), Be32(mediaTime), Be32(65536));
        }

        /// <summary>hdlr：ver/flags + pre_defined + handler_type + reserved(12)</summary>
        private static byte[] HdlrBox(string handler)
        {
            return Cat(new byte[4], new byte[4], Encoding.ASCII.GetBytes(handler), new byte[12]);
        }

        /// <summary>stts：ver/flags + count + (count,delta)*</summary>
        private static byte[] SttsBox(params int[] countDelta)
        {
            var parts = new List<byte[]> { new byte[4], Be32(countDelta.Length / 2) };
            for (int i = 0; i + 1 < countDelta.Length; i += 2)
            {
                parts.Add(Be32(countDelta[i]));
                parts.Add(Be32(countDelta[i + 1]));
            }
            return Cat(parts.ToArray());
        }

        /// <summary>ctts：ver/flags + count + (count,offset)*（offset 按补码写，v1 才有负值）</summary>
        private static byte[] CttsBox(int version, params int[] countOffset)
        {
            var parts = new List<byte[]> { new byte[] { (byte)version, 0, 0, 0 }, Be32(countOffset.Length / 2) };
            for (int i = 0; i + 1 < countOffset.Length; i += 2)
            {
                parts.Add(Be32(countOffset[i]));
                parts.Add(Be32(countOffset[i + 1]));
            }
            return Cat(parts.ToArray());
        }

        /// <summary>stss：ver/flags + count + 同步样本号(1 基)*</summary>
        private static byte[] StssBox(params int[] sampleNumbers)
        {
            var parts = new List<byte[]> { new byte[4], Be32(sampleNumbers.Length) };
            foreach (int s in sampleNumbers) parts.Add(Be32(s));
            return Cat(parts.ToArray());
        }

        private static string Fmt(double? v)
        {
            return v.HasValue ? v.Value.ToString("F3") : "null";
        }

        // ════════════════════════════════════════════════════════════
        //  剪辑成品体检：把「接缝问题」变成可断言的数字
        // ════════════════════════════════════════════════════════════

        /// <summary>剪辑成品体检结果</summary>
        private class CutReport
        {
            public bool HasAudio;
            public long FrameCount = -1;
            public long ExpectedFrames = -1;
            public bool FrameCountOk { get { return ExpectedFrames <= 0 || FrameCount == ExpectedFrames; } }
            public int BadIntervals;
            public string FirstBad = "—";
            public double MaxAudioGap;
            public double AudioGapLimit;
            public bool AudioGapOk = true;

            /// <summary>音频内容起点是否落在切点上（抓"音视频都从 0 开始、但音频内容取自别处"的整条偏移）</summary>
            public bool AudioAligned = true;
            public string AudioAlignDetail = "";

            public bool Ok { get { return FrameCountOk && BadIntervals == 0 && AudioGapOk && AudioAligned; } }
        }

        /// <summary>
        /// 量化检查剪辑成品。三项判据：
        /// ① 总帧数 = 期望时长 × 帧率；
        /// ② 相邻帧 pts 间隔恒为 1/帧率（间隔 0 = 重复帧，2 倍 = 漏帧，都说明接缝没对齐）；
        /// ③ 音频包之间没有超过一帧的空洞（空洞就是听得出来的「背景音乐断点」）。
        /// </summary>
        private static CutReport InspectCut(string file, double expectedSeconds, StreamInfo src)
        {
            var r = new CutReport();
            var ff = AppCore.Instance.Ffmpeg;

            double fps = src != null ? src.FrameRate : 0;
            if (fps > 0) r.ExpectedFrames = (long)Math.Round(expectedSeconds * fps);

            // ── 视频帧 pts ──
            string vout = ff.RunFFProbe("-v error -select_streams v -show_entries frame=pts_time -of csv=p=0 \"" + file + "\"");
            double step = fps > 0 ? 1.0 / fps : 0;
            double prev = -1;
            long count = 0;

            foreach (string raw in (vout ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                double t;
                if (!double.TryParse(raw.Trim().TrimEnd(','), System.Globalization.NumberStyles.Float,
                                     System.Globalization.CultureInfo.InvariantCulture, out t)) continue;

                count++;
                if (prev >= 0 && step > 0)
                {
                    double d = t - prev;
                    if (Math.Abs(d - step) > step * 0.25)
                    {
                        r.BadIntervals++;
                        if (r.FirstBad == "—")
                            r.FirstBad = d.ToString("F6") + "s @ " + prev.ToString("F6") + "s";
                    }
                }
                prev = t;
            }
            r.FrameCount = count;

            // ── 音频包 pts ──
            r.HasAudio = src != null && src.HasAudio;
            if (r.HasAudio)
            {
                double aacFrame = src.AudioSampleRate > 0 ? 1024.0 / src.AudioSampleRate : 0.023;
                r.AudioGapLimit = Math.Max(0.030, aacFrame * 1.6);

                string aout = ff.RunFFProbe("-v error -select_streams a -show_packets -show_entries packet=pts_time -of csv=p=0 \"" + file + "\"");
                prev = -1;
                foreach (string raw in (aout ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    double t;
                    if (!double.TryParse(raw.Trim().TrimEnd(','), System.Globalization.NumberStyles.Float,
                                         System.Globalization.CultureInfo.InvariantCulture, out t)) continue;

                    if (prev >= 0)
                    {
                        double d = t - prev;
                        if (d > r.MaxAudioGap) r.MaxAudioGap = d;
                    }
                    prev = t;
                }
                r.AudioGapOk = r.MaxAudioGap <= r.AudioGapLimit;
            }

            return r;
        }

        /// <summary>
        /// 校验成品音频的**内容起点**是否落在用户选定的切点上——这是"音频偏移很远"的唯一便宜判据。
        /// 音频是流复制出来的，包字节原样搬运，包尺寸序列即内容指纹：
        /// 从成品里挑一段"尺寸有变化"的连续包（≈186ms）拿到**源音频全局**里找，
        /// 并要求**唯一命中**（静音/恒定包的尺寸全同，会在源里到处误命中，不能当指纹），
        /// 命中位置即音频内容的真实起点。
        /// 帧数、包间隔、音频时长全都正常但内容取自别处的情况，只有这一项能抓到。
        /// </summary>
        private static bool CheckAudioContentAligned(string outFile, string srcFile, double startSec, out string detail)
        {
            detail = "";
            var ff = AppCore.Instance.Ffmpeg;
            const int W = 8;                 // 指纹窗口：8 个连续包（≈186ms）
            const int MaxTries = 300;        // 最多尝试多少个候选窗口
            const double Tolerance = 0.1;    // 允许 ≤1 个音频包（≈23ms）的整包对齐误差

            var srcPkts = ReadAudioPackets(ff, srcFile);
            var outPkts = ReadAudioPackets(ff, outFile);
            if (srcPkts.Count < W || outPkts.Count < W) { detail = "音频包数不足"; return false; }

            int tried = 0;
            for (int w = 0; w + W <= outPkts.Count && tried < MaxTries; w++)
            {
                if (!HasSizeVariety(outPkts, w, W)) continue;   // 全同窗口（静音）不作指纹
                tried++;

                int hit = -1, hits = 0;
                for (int i = 0; i + W <= srcPkts.Count && hits <= 1; i++)
                {
                    bool same = true;
                    for (int k = 0; k < W; k++)
                    {
                        if (srcPkts[i + k].Value != outPkts[w + k].Value) { same = false; break; }
                    }
                    if (same) { hits++; hit = i; }
                }
                if (hits != 1) continue;                        // 命中多处 = 指纹不唯一，换一段

                double contentStart = srcPkts[hit].Key - outPkts[w].Key;
                double drift = contentStart - startSec;
                bool ok = Math.Abs(drift) <= Tolerance;
                detail = "内容起点 " + contentStart.ToString("F3") + "s / 切点 " + startSec.ToString("F3")
                         + "s，偏差 " + (drift * 1000).ToString("F1") + "ms"
                         + (ok ? "  （≤1 个音频包，正常）" : "  （音频整条偏移）");
                return ok;
            }

            detail = "无法判定（未找到唯一指纹窗口，按通过处理）";
            return true;
        }

        /// <summary>窗口内包尺寸是否有变化（全同 = 静音或恒定内容，不能当指纹）</summary>
        private static bool HasSizeVariety(List<KeyValuePair<double, int>> p, int start, int len)
        {
            int first = p[start].Value;
            for (int i = 1; i < len; i++)
            {
                if (p[start + i].Value != first) return true;
            }
            return false;
        }

        /// <summary>读取音频包的 (pts, size) 序列</summary>
        private static List<KeyValuePair<double, int>> ReadAudioPackets(FFmpegService ff, string file)
        {
            var list = new List<KeyValuePair<double, int>>();
            string outp = ff.RunFFProbe(
                "-v error -select_streams a -show_entries packet=pts_time,size -of csv=p=0 \"" + file + "\"");

            foreach (string raw in (outp ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] parts = raw.Trim().TrimEnd(',').Split(',');
                if (parts.Length < 2) continue;

                double pts;
                int size;
                if (!double.TryParse(parts[0].Trim(), System.Globalization.NumberStyles.Float,
                                     System.Globalization.CultureInfo.InvariantCulture, out pts)) continue;
                if (!int.TryParse(parts[1].Trim(), System.Globalization.NumberStyles.Integer,
                                  System.Globalization.CultureInfo.InvariantCulture, out size)) continue;

                list.Add(new KeyValuePair<double, int>(pts, size));
            }
            return list;
        }

        // ════════════════════════════════════════════════════════════
        //  时间轴吸附自检：ffm.exe --snaptest [视频路径]
        //  走真实 WPF 布局（Measure/Arrange/Render）算出 pxPerUnit，
        //  再驱动 DualThumbTimeline 的吸附管线，验证严格/邻近/关闭三种模式。
        // ════════════════════════════════════════════════════════════
        public static void RunSnapTest(string videoPath)
        {
            var log = new StringBuilder();
            int pass = 0, fail = 0;

            Action<string, bool, string> check = (name, ok, detail) =>
            {
                if (ok) pass++; else fail++;
                log.AppendLine((ok ? "  [PASS] " : "  [FAIL] ") + name + "   " + detail);
            };

            try
            {
                const double Max = 1300103.448;      // 与测试视频一致
                const double Gop = 8620.690;         // 关键帧间隔
                var pts = new List<double>();
                for (double t = 0; t <= Max; t += Gop) pts.Add(Math.Round(t, 3));
                pts.Add(Max);

                // ── 真实布局：宽度够大，使吸附点间距 > SnapCapturePx，便于区分模式 ──
                const double W = 4000, H = 78;
                var tl = new DualThumbTimeline { Width = W, Height = H };
                tl.Minimum = 0;
                tl.Maximum = Max;
                tl.SnapMode = SnapMode.Strict;
                tl.SetSnapPoints(pts);
                tl.Value1 = 0;
                tl.Value2 = Max;

                tl.Measure(new Size(W, H));
                tl.Arrange(new Rect(0, 0, W, H));
                tl.UpdateLayout();
                var rtb = new RenderTargetBitmap((int)W, (int)H, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(tl);                      // 触发 OnRender → 计算 _pxPerUnit

                var ctl = typeof(DualThumbTimeline);
                const BindingFlags F = BindingFlags.NonPublic | BindingFlags.Instance;
                double pxPerUnit = (double)ctl.GetField("_pxPerUnit", F).GetValue(tl);
                double leftPx = (double)ctl.GetField("_leftPx", F).GetValue(tl);
                var applySnap = ctl.GetMethod("ApplySnap", F);

                double spacingPx = Gop * pxPerUnit;
                log.AppendLine("时间轴自检（吸附 + 逐帧微调 + 大跨度跳转）");
                log.AppendLine("  视频        : " + (videoPath ?? "<未提供>"));
                log.AppendLine("  吸附点      : " + pts.Count + " 个，间隔 " + Gop.ToString("F3") + "ms");
                log.AppendLine("  布局        : " + W + " x " + H + "，pxPerUnit = " + pxPerUnit.ToString("E6")
                    + "，leftPx = " + leftPx.ToString("F1"));
                log.AppendLine("  点间距      : " + spacingPx.ToString("F2") + " px   （需 > 10 才能区分模式）");
                log.AppendLine();

                check("OnRender 已执行并算出 pxPerUnit", pxPerUnit > 0,
                    "pxPerUnit=" + pxPerUnit.ToString("E6"));
                check("pxPerUnit 与布局吻合",
                    Math.Abs(pxPerUnit - (W - 60) / Max) < 1e-12,
                    "expect=" + ((W - 60) / Max).ToString("E6"));
                check("吸附点间距大于捕获半径",
                    spacingPx > 10, spacingPx.ToString("F2") + "px > 10px");
                log.AppendLine();

                Func<double, bool, double> snap =
                    (raw, btn2) => (double)applySnap.Invoke(tl, new object[] { raw, btn2 });

                double k10 = pts[10], k11 = pts[11], k20 = pts[20], k30 = pts[30];

                // ── 严格量化：永远吸到最近点 ──
                log.AppendLine("严格量化 (Strict)");
                double st = snap(k10 + 100, false);
                check("落在点位附近 → 吸到该点", Math.Abs(st - k10) < 1e-6,
                    "raw=" + (k10 + 100).ToString("F1") + " → " + st.ToString("F1"));
                st = snap(k10 + Gop - 500, false);       // 更靠近 k11
                check("越过半程 → 吸到下一个点", Math.Abs(st - k11) < 1e-6,
                    "raw=" + (k10 + Gop - 500).ToString("F1") + " → " + st.ToString("F1"));
                st = snap(k10 + Gop / 2 + 2000, false);  // 半程之外、超过捕获半径
                check("超出捕获半径仍吸附（严格模式特征）", Math.Abs(st - k11) < 1e-6,
                    "raw=" + (k10 + Gop / 2 + 2000).ToString("F1") + " → " + st.ToString("F1"));
                log.AppendLine();

                // ── 靠近才吸附 ──
                log.AppendLine("靠近才吸附 (NearKeyframe)");
                tl.SnapMode = SnapMode.NearKeyframe;
                ctl.GetField("_stuckPoint", F).SetValue(tl, null);
                double nk = snap(k10 + 1000, false);
                check("靠近点位 → 吸附", Math.Abs(nk - k10) < 1e-6,
                    "raw=" + (k10 + 1000).ToString("F1") + " → " + nk.ToString("F1"));
                ctl.GetField("_stuckPoint", F).SetValue(tl, null);
                nk = snap(k10 + Gop / 2 + 200, false);
                check("远离点位 → 不吸附，保持原值",
                    Math.Abs(nk - (k10 + Gop / 2 + 200)) < 1e-6,
                    "raw=" + (k10 + Gop / 2 + 200).ToString("F1") + " → " + nk.ToString("F1"));
                log.AppendLine();

                // ── 关闭吸附 ──
                log.AppendLine("关闭吸附 (Off)");
                tl.SnapMode = SnapMode.Off;
                ctl.GetField("_stuckPoint", F).SetValue(tl, null);
                double off = snap(k10 + 123, false);
                check("自由拖动，值原样返回", Math.Abs(off - (k10 + 123)) < 1e-9,
                    "raw=" + (k10 + 123).ToString("F1") + " → " + off.ToString("F1"));
                log.AppendLine();

                // ── 停顿迟滞：吸附后需拖出释放半径才脱开 ──
                log.AppendLine("停顿迟滞 (SnapReleasePx)");
                tl.SnapMode = SnapMode.Strict;
                ctl.GetField("_stuckPoint", F).SetValue(tl, null);
                double a = snap(k10 + 100, false);        // 吸住 k10
                double b = snap(k10 + 3000, false);       // 3000ms*pxPerUnit ≈ 9.1px < 14px → 仍停住
                check("吸住后小幅移动 → 保持原吸附点",
                    Math.Abs(a - k10) < 1e-6 && Math.Abs(b - k10) < 1e-6,
                    "k10=" + k10.ToString("F1") + " 第二次→ " + b.ToString("F1"));
                double c = snap(k10 + Gop - 500, false);  // 远超释放半径 → 脱开并吸到 k11
                check("拖出释放半径 → 脱开并重新吸附",
                    Math.Abs(c - k11) < 1e-6, "→ " + c.ToString("F1"));
                log.AppendLine();

                // ── 不跨越另一游标 ──
                log.AppendLine("边界：不跨越另一游标");
                ctl.GetField("_stuckPoint", F).SetValue(tl, null);
                tl.Value1 = 0;
                tl.Value2 = k20;
                double d = snap(k30, false);              // 目标点已超出 Value2
                check("左游标候选点被 Value2 截断 → 取 k19",
                    Math.Abs(d - pts[19]) < 1e-6,
                    "Value2=" + k20.ToString("F1") + " raw=" + k30.ToString("F1") + " → " + d.ToString("F1"));
                log.AppendLine();

                // ── 值域钳制 ──
                log.AppendLine("数值钳制");
                tl.Value2 = Max;
                tl.Value1 = Max + 500;
                check("Value1 不超过 Maximum", Math.Abs(tl.Value1 - Max) < 1e-6,
                    "Value1=" + tl.Value1.ToString("F1"));
                tl.Value1 = -100;
                check("Value1 不低于 Minimum", Math.Abs(tl.Value1) < 1e-6,
                    "Value1=" + tl.Value1.ToString("F1"));
                log.AppendLine();

                // ── 逐帧微调（StepFrames） ──
                log.AppendLine("逐帧微调 (StepFrames)");
                const double Fd = 1000.0 / 29.0;          // 测试视频为 29 fps
                Func<double, double, bool> eq = (a, b) => Math.Abs(a - b) < 1e-6;

                var ft = new DualThumbTimeline { Width = 800, Height = 78 };
                ft.Minimum = 0;
                ft.Maximum = Max;
                ft.FrameDurationMs = Fd;
                ft.Value1 = 0;
                ft.Value2 = Max;
                ft.Measure(new Size(800, 78));
                ft.Arrange(new Rect(0, 0, 800, 78));
                ft.UpdateLayout();

                double fd = ft.FrameDurationMs;
                check("帧长换算正确", eq(fd, 34.482758620689655), "1000/29 = " + fd.ToString("F9"));

                // 帧率未知时应当整体失效
                ft.FrameDurationMs = 0;
                bool mv = ft.StepFrames(false, 1);
                check("帧率未知 → 不移动且返回 false", !mv && eq(ft.Value1, 0), "Value1=" + ft.Value1.ToString("F3"));
                ft.FrameDurationMs = fd;

                // 单帧 / 多帧
                ft.Value1 = 0;
                mv = ft.StepFrames(false, 1);
                check("+1 帧 → 恰好前进一帧", mv && eq(ft.Value1, fd), "→ " + ft.Value1.ToString("F6"));

                ft.Value1 = 0;
                for (int i = 0; i < 5; i++) ft.StepFrames(false, 1);
                check("连按 5 次 → 前进 5 帧", eq(ft.Value1, 5 * fd), "→ " + ft.Value1.ToString("F6"));

                ft.StepFrames(false, -1);
                check("再 -1 帧 → 退回 4 帧", eq(ft.Value1, 4 * fd), "→ " + ft.Value1.ToString("F6"));

                ft.Value1 = 0;
                ft.StepFrames(false, 10);
                check("一次 +10 帧", eq(ft.Value1, 10 * fd), "→ " + ft.Value1.ToString("F6"));

                // 从非帧边界起步：先吸附到网格再走，保证"一步就是一帧"
                ft.Value1 = 100;
                ft.StepFrames(false, 1);
                check("非帧边界 +1 → 落到下一个帧边界", eq(ft.Value1, 3 * fd), "100 → " + ft.Value1.ToString("F6"));

                ft.Value1 = 100;
                ft.StepFrames(false, -1);
                check("非帧边界 -1 → 落到上一个帧边界", eq(ft.Value1, 2 * fd), "100 → " + ft.Value1.ToString("F6"));

                // 边界
                ft.Value1 = 0;
                mv = ft.StepFrames(false, -1);
                check("已在起点 → -1 帧不动", !mv && eq(ft.Value1, 0), "返回 " + mv);

                ft.Value1 = Max;
                mv = ft.StepFrames(false, 1);
                check("已在终点 → +1 帧不动", !mv && eq(ft.Value1, Max), "返回 " + mv);

                // 不跨越另一游标
                ft.Value1 = 0; ft.Value2 = 5 * fd;
                ft.StepFrames(false, 100);
                check("左游标被右游标截断", eq(ft.Value1, 5 * fd), "→ " + ft.Value1.ToString("F6"));

                ft.Value1 = 5 * fd; ft.Value2 = Max;
                ft.StepFrames(true, -1000000);
                check("右游标被左游标截断", eq(ft.Value2, 5 * fd), "→ " + ft.Value2.ToString("F6"));

                // 落点必须严格落在帧网格上（反复微调不漂移）
                ft.Value1 = 0; ft.Value2 = Max;
                for (int i = 0; i < 7; i++) ft.StepFrames(false, 3);
                double n = ft.Value1 / fd;
                check("反复微调后仍严格对齐帧网格", Math.Abs(n - Math.Round(n)) < 1e-6,
                    "第 " + n.ToString("F6") + " 帧");

                // 微调的意义就是绕开吸附，否则"微调"会被吸回去
                ft.SetSnapPoints(pts);
                ft.SnapMode = SnapMode.Strict;
                ft.Value1 = 0;
                ft.StepFrames(false, 1);
                check("严格吸附模式下仍能逐帧微调（不被吸回吸附点）", eq(ft.Value1, fd),
                    "→ " + ft.Value1.ToString("F6") + "（吸附点最近为 0 / 8620.690）");

                // R81：按住期间的每一笔**只记账**，精确帧等松手 / 松键时才抓一次。
                // 这里锁住记账语义：落点被记下 → 取走 → 再取就是 -1（不会重复抓）。
                double pend1 = ft.TakePendingExactMs();
                check("微调后记下待补的精确帧落点", eq(pend1, fd), "待补 " + pend1.ToString("F3"));
                check("待补落点只能取一次", ft.TakePendingExactMs() < 0, "第二次取应为 -1");
                log.AppendLine();

                // ── 大跨度跳转（StepSnapPoint）：跳距 = 吸附间隔 ──
                log.AppendLine("大跨度跳转 (StepSnapPoint)");
                var kt = new DualThumbTimeline { Width = 800, Height = 78 };
                kt.Minimum = 0;
                kt.Maximum = Max;
                kt.FrameDurationMs = Fd;
                kt.Value1 = 0;
                kt.Value2 = Max;
                kt.Measure(new Size(800, 78));
                kt.Arrange(new Rect(0, 0, 800, 78));
                kt.UpdateLayout();
                kt.SnapMode = SnapMode.Strict;
                kt.SetSnapPoints(pts);

                kt.Value1 = 0;
                mv = kt.StepSnapPoint(false, 1);
                check("PgDn → 下一个吸附点（一次恰好一个间隔）", mv && eq(kt.Value1, Gop),
                    "0 → " + kt.Value1.ToString("F3") + "，间隔 " + Gop.ToString("F3"));

                kt.StepSnapPoint(false, 1);
                check("再 PgDn → 再跨一个间隔", eq(kt.Value1, 2 * Gop), "→ " + kt.Value1.ToString("F3"));

                kt.StepSnapPoint(false, -1);
                check("PgUp → 退回上一个吸附点", eq(kt.Value1, Gop), "→ " + kt.Value1.ToString("F3"));

                // 连按 N 次必须跨 N 个间隔——这是"按吸附间隔跳"而非"按固定值跳"的证据
                kt.Value1 = 0;
                for (int i = 0; i < 10; i++) kt.StepSnapPoint(false, 1);
                check("连按 10 次 → 恰好跨 10 个间隔", eq(kt.Value1, 10 * Gop),
                    "0 → " + kt.Value1.ToString("F3"));

                kt.Value1 = 0; kt.Value2 = 5 * Gop;
                kt.StepSnapPoint(true, -1);
                check("终点游标 PgUp → 跳到前一个吸附点", eq(kt.Value2, 4 * Gop), "→ " + kt.Value2.ToString("F3"));

                kt.Value1 = 0; kt.Value2 = 2 * Gop;
                kt.StepSnapPoint(false, 1);
                kt.StepSnapPoint(false, 1);
                mv = kt.StepSnapPoint(false, 1);
                check("大跨度跳不跨越另一游标", eq(kt.Value1, 2 * Gop) && !mv,
                    "→ " + kt.Value1.ToString("F3") + "，再跳返回 " + mv);

                // 没有吸附点（关闭吸附）时退化为约 1 秒，保证按键始终有反馈
                kt.SetSnapPoints(null);
                kt.Value1 = 0; kt.Value2 = Max;
                mv = kt.StepSnapPoint(false, 1);
                int secFrames = (int)Math.Round(1000.0 / Fd);
                check("无吸附点 → 退化为约 1 秒", mv && eq(kt.Value1, secFrames * Fd),
                    "0 → " + kt.Value1.ToString("F3") + "ms（" + secFrames + " 帧）");

                // R81：PgUp / PgDn 同样只记账，松键才补精确帧
                double pend2 = kt.TakePendingExactMs();
                check("大跨度跳转后也记下待补落点", eq(pend2, kt.Value1), "待补 " + pend2.ToString("F3"));
                log.AppendLine();

                // ── 真实视频的关键帧数量（可选） ──
                if (!string.IsNullOrEmpty(videoPath) && File.Exists(videoPath))
                {
                    var swKf = Stopwatch.StartNew();
                    var real = AppCore.Instance.Probe.GetAllKeyframesMs(videoPath);
                    swKf.Stop();
                    log.AppendLine("真实视频关键帧数：" + real.Count
                        + "，探测耗时 " + swKf.ElapsedMilliseconds + "ms"
                        + "（帧读取方案 = " + FfmConfig.FrameReadName(FfmConfig.FRAME_READ_MODE) + "）"
                        + (real.Count > 0 ? "，首=" + real[0].ToString("F1") + " 尾=" + real[real.Count - 1].ToString("F1") : ""));

                    double rfps = AppCore.Instance.Ffmpeg.GetFrameRate(videoPath);
                    check("真实视频帧率探测（分数解析）", rfps > 0,
                        rfps.ToString("F6") + " fps，帧长 " + (rfps > 0 ? (1000.0 / rfps).ToString("F6") : "—") + " ms");

                    // ── 预览抓帧性能（R52）──
                    // 拖动时间轴出图靠这两条原语：单帧抓取（缓存未命中时用）与区间预取（幕后填缓存）。
                    // 这里把两者实测出来，换方案/换机器时可直接对比。
                    double totalMs = AppCore.Instance.Ffmpeg.GetDurationSeconds(videoPath) * 1000.0;
                    double probeMs = totalMs > 40000 ? totalMs / 2 : totalMs / 4;
                    if (probeMs < 2000) probeMs = 2000;

                    var swOne = Stopwatch.StartNew();
                    byte[] one = AppCore.Instance.Ffmpeg.CapturePreviewJpeg(videoPath, probeMs, null);
                    swOne.Stop();
                    check("预览单帧抓取（JPEG 640 宽）", one != null && one.Length > 0,
                        swOne.ElapsedMilliseconds + " ms，"
                        + (one == null ? "0" : one.Length.ToString()) + " 字节");

                    double stripStart = probeMs - 4000;
                    if (stripStart < 0) stripStart = 0;
                    // 短视频放不下 32 帧，按剩余时长算期望帧数
                    int want = (int)Math.Floor((totalMs - stripStart) / 250.0);
                    if (want > 32) want = 32;
                    if (want < 1) want = 1;

                    int got = 0;
                    var swStrip = Stopwatch.StartNew();
                    bool okStrip = AppCore.Instance.Ffmpeg.CapturePreviewStrip(
                        videoPath, stripStart, want, 250, null, (i, b) => { got++; return true; });
                    swStrip.Stop();
                    check("预览区间预取（250ms 一帧 × " + want + " 帧）",
                        okStrip && Math.Abs(got - want) <= 1,
                        swStrip.ElapsedMilliseconds + " ms 共 " + got + " 帧，摊到每帧 "
                        + (got > 0 ? ((double)swStrip.ElapsedMilliseconds / got).ToString("F1") : "—") + " ms");

                    // ── 悬浮预览取帧（R52 补丁五调整语义）──
                    // 数据通路：RequestHoverFrame = 缓存命中则同步回调；未命中则登记位置，
                    // 由常驻线程按 HoverMinGapMs(100ms) 节流抓一帧（单线程顺序 ⇒ 最多一个进程在飞）。
                    // ⚠️ 补丁四那版是「未命中后等鼠标停稳 120ms 才抓」，会让缓慢移动时一帧都不出
                    //    （浮窗里时间在跳、画面却不动）—— 已按用户反馈去掉，现在未命中就抓。
                    // 所以第一回 ≈ 一次抓帧耗时；第二回同一位置直接命中缓存（同线程回调，≈0ms）。
                    byte[] hover1 = null; var ev1 = new ManualResetEvent(false);
                    var swH1 = Stopwatch.StartNew();
                    AppCore.Instance.RequestHoverFrame(videoPath, probeMs, b => { hover1 = b; ev1.Set(); });
                    bool okH1 = ev1.WaitOne(8000);
                    swH1.Stop();
                    check("悬浮预览取帧·首回（未命中即抓）", okH1 && hover1 != null && hover1.Length > 0,
                        swH1.ElapsedMilliseconds + " ms（未命中即抓），"
                        + (hover1 == null ? "0" : hover1.Length.ToString()) + " 字节");

                    byte[] hover2 = null; var ev2 = new ManualResetEvent(false);
                    var swH2 = Stopwatch.StartNew();
                    AppCore.Instance.RequestHoverFrame(videoPath, probeMs, b => { hover2 = b; ev2.Set(); });
                    bool okH2 = ev2.WaitOne(8000);
                    swH2.Stop();
                    check("悬浮预览取帧·再回（命中缓存、同步回调）", okH2 && hover2 != null && hover2.Length > 0
                        && swH2.ElapsedMilliseconds < 50,
                        swH2.ElapsedMilliseconds + " ms");

                    // ── 精确帧补抓（R52 补丁四）──
                    // 决定「停下/松手之后画面上那一帧对不对」的就是这条链路。刻意构造：
                    //   ① 先请求 bucketMs（250 的整数倍）→ 未命中 → 单帧抓取 → 缓存里这一桶的
                    //      「真实抓取时刻」就是 bucketMs；
                    //   ② 再请求 bucketMs+137 → 命中同一个桶 → 画面那帧的实际时刻还是 bucketMs
                    //      （这就是「缓存帧是 250ms 量化的」）；
                    //   ③ RequestRefineNow()（= 时间轴松手）→ 精确补抓 → 角标必须变成 bucketMs+137。
                    // 旧实现（补丁三）正是在这里翻车：拖动途中每格都起抓帧、松手那一次又常被门闩挡掉，
                    // 结果末帧停在 250 桶上（实测请求 03.999、角标 04.000）。
                    AppCore.Instance.LoadVideo(videoPath);
                    double bucketMs = Math.Floor(probeMs / 250.0) * 250 + 250;
                    // 偏移必须落在**半个桶**以内（125ms），否则 PreviewBucket 会四舍五入到下一个桶，
                    // 请求变成未命中 → 直接抓精确帧，这条「过渡帧停在桶上」的判据就失去意义了。
                    // （一直写 +137 时 137 > 125 → 落到下一个桶，本项长期假失败，R80 核对过基线一致。）
                    double exactMs = bucketMs + 60;
                    if (exactMs > totalMs - 500) { bucketMs -= 500; exactMs = bucketMs + 60; }
                    string bucketTxt = FileHelper.MsToTimeText(bucketMs);
                    string wantTxt = FileHelper.MsToTimeText(exactMs);

                    AppCore.Instance.RequestPreview(bucketMs);
                    var swWarm = Stopwatch.StartNew();
                    while (swWarm.ElapsedMilliseconds < 6000 && AppCore.Instance.LastPreviewTimeText != bucketTxt)
                        Thread.Sleep(50);

                    AppCore.Instance.RequestPreview(exactMs);
                    // 只等 40ms 就取样：RefineLoop 的静默判定是 150ms，超过它之后精确帧
                    // 就会顶上来（这台机器上单帧 ~100ms，250ms 取样已经开始偏晚）。
                    Thread.Sleep(40);                      // 命中量化的桶 → 画面先顶上过渡帧
                    string midTxt = AppCore.Instance.LastPreviewTimeText;

                    AppCore.Instance.RequestRefineNow();   // 等价于「鼠标松开」
                    string gotTxt = null;
                    var swExact = Stopwatch.StartNew();
                    while (swExact.ElapsedMilliseconds < 6000)
                    {
                        gotTxt = AppCore.Instance.LastPreviewTimeText;
                        if (gotTxt == wantTxt) break;
                        Thread.Sleep(50);
                    }
                    check("缓存帧是量化的（过渡帧停在 250ms 桶上）", midTxt == bucketTxt,
                        "请求 " + wantTxt + " → 过渡帧 " + (midTxt ?? "<none>") + "（桶 " + bucketTxt + "）");
                    check("精确帧补抓（停下来后与请求时刻逐位一致）", gotTxt == wantTxt,
                        "请求 " + wantTxt + " → 最终 " + (gotTxt ?? "<none>") + "，" + swExact.ElapsedMilliseconds + " ms");

                    log.AppendLine();
                }

                log.AppendLine("通过 " + pass + " 项，失败 " + fail + " 项");
                log.AppendLine(fail == 0 ? "SNAPTEST OK" : "SNAPTEST FAILED");
            }
            catch (Exception ex)
            {
                log.AppendLine();
                log.AppendLine("SNAPTEST EXCEPTION");
                log.AppendLine(ex.ToString());
            }

            try
            {
                File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "snaptest.log"),
                    log.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }

        /// <summary>
        /// 队列不卡 UI 体检：ffm.exe --queuetest [最长等待秒数]
        /// <para>
        /// 复现 R103 那条反馈「点开始执行后执行剪辑任务时 UI 卡死」：往队列塞一条要跑十几秒的
        /// 真 ffmpeg 任务（4K testsrc2 试压，不依赖任何素材文件），然后拿 10ms 的 DispatcherTimer
        /// 当心跳 —— 两跳之间的**最大间隔**就是 UI 线程被独占的时长。
        /// </para>
        /// <para>
        /// 判据：最大间隔 &lt; 500ms = 通过（执行体在后台）；≥ 1500ms = 卡死（执行体还在 UI 线程）。
        /// 界面本身不动也能量，因为心跳本身就是 UI 线程消息。
        /// </para>
        /// </summary>
        public static void RunQueueTest(int seconds = 40)
        {
            var log = new StringBuilder();
            AppCore core = AppCore.Instance;
            var clock = Stopwatch.StartNew();
            double maxGapMs = 0;
            double lastBeatMs = 0;
            int beats = 0;
            bool done = false;
            bool timedOut = false;

            var beat = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Normal)
            {
                Interval = TimeSpan.FromMilliseconds(10)
            };
            beat.Tick += (s, e) =>
            {
                double now = clock.Elapsed.TotalMilliseconds;
                double gap = now - lastBeatMs;
                lastBeatMs = now;
                if (gap > maxGapMs) maxGapMs = gap;
                beats++;
            };

            try
            {
                string outFile = Path.Combine(Path.GetTempPath(), "ffm_queuetest.mp4");
                try { if (File.Exists(outFile)) File.Delete(outFile); } catch { }

                // 4K / medium / 4 秒：本机大约 8~20 秒，足够长到能看出界面是不是被冻住
                string cmd = "-y -f lavfi -i testsrc2=size=3840x2160:rate=30 -t 4 -an "
                             + "-c:v libx264 -preset medium -crf 20 \"" + outFile + "\"";

                log.AppendLine("ffmpeg：" + core.Ffmpeg.FFmpegPath);
                log.AppendLine("就绪：" + core.Ffmpeg.ToolsAvailable);
                log.AppendLine("命令：" + cmd);
                log.AppendLine();

                core.QueueChanged += () => { if (core.DoneQueue.Count > 0) done = true; };

                core.Enqueue(new ExecuteProcessDto
                {
                    path = null,                       // 不给源文件，避免自检删掉用户素材
                    state = "队列自检",
                    strArgList = new LinkedList<string>(new[] { cmd }),
                    outputConvertVideo = "OutputConvertVideo",
                    timeDifference = TimeSpan.FromSeconds(4)
                });

                lastBeatMs = clock.Elapsed.TotalMilliseconds;
                beat.Start();

                double t0 = clock.Elapsed.TotalMilliseconds;
                core.StartQueue();

                // 泵消息：定时器 / RaiseSafe 的回投都靠它推进
                while (!done && clock.Elapsed.TotalSeconds < seconds)
                {
                    PumpOnce();
                    Thread.Sleep(1);
                }
                double cost = clock.Elapsed.TotalMilliseconds - t0;
                timedOut = !done;

                beat.Stop();

                double outputMb = -1;
                if (File.Exists(outFile))
                    outputMb = Math.Round(new FileInfo(outFile).Length / 1024.0 / 1024.0, 2);

                log.AppendLine("耗时：" + Math.Round(cost) + " ms"
                               + "    输出：" + (outputMb >= 0 ? outputMb + " MB" : "没生成"));
                log.AppendLine("心跳：" + beats + " 次"
                               + "    最大 UI 停顿：" + Math.Round(maxGapMs) + " ms");
                log.AppendLine("队列：待执行 " + core.PendingQueue.Count + " 条 / 已完成 " + core.DoneQueue.Count + " 条");
                log.AppendLine();

                bool ok = !timedOut && outputMb > 0 && maxGapMs < 500;
                log.AppendLine("判据：任务跑完 + 生成输出 + 最大停顿 < 500ms");
                log.AppendLine(ok ? "QUEUETEST OK" : "QUEUETEST FAILED"
                                  + (timedOut ? "（等待超时）" : ""));
            }
            catch (Exception ex)
            {
                log.AppendLine("QUEUETEST EXCEPTION");
                log.AppendLine(ex.ToString());
            }
            finally
            {
                try { beat.Stop(); } catch { }
                try { core.PauseQueue(); } catch { }
            }

            try
            {
                File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "queuetest.log"),
                    log.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }

        /// <summary>
        /// 裁剪红框定位体检：ffm.exe --croptest "视频"
        /// <para>
        /// 复现「框选后预览里的红框位置不对」：起一个真窗口（摆到屏幕外），按画面 25%~75%
        /// 走一遍用户的取点路径 <c>SetCropRectByPreviewPoints</c>，然后读**真控件的 Canvas 坐标**
        /// —— 不是重算一遍公式，用户看到的就是这个 Rectangle 画在哪。
        /// </para>
        /// <para>
        /// 素材必须是**宽 ≠ 预览帧宽**的视频（预览帧只有 160~640 宽）：320×240 的小片子
        /// 恰好让两个比例相等，旧 bug 看不出来。
        /// </para>
        /// </summary>
        public static void RunCropTest(string videoPath)
        {
            var log = new StringBuilder();
            Window host = null;
            int pass = 0, fail = 0;
            Action<string, bool, string> check = (name, ok, detail) =>
            {
                if (ok) pass++; else fail++;
                log.AppendLine("  [" + (ok ? "OK  " : "FAIL") + "] " + name
                               + (string.IsNullOrEmpty(detail) ? "" : "  → " + detail));
            };

            try
            {
                AppCore core = AppCore.Instance;
                ShutdownMode prevMode = Application.Current.ShutdownMode;
                Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;

                log.AppendLine("视频：" + videoPath);
                log.AppendLine("存在：" + File.Exists(videoPath));
                log.AppendLine();

                host = new MainWindow(videoPath, "compress")
                {
                    Left = -4000,
                    Top = -4000,
                    ShowInTaskbar = false
                };
                host.Show();

                // 等第一帧预览落下 + 布局完成（Stage 有真实尺寸）
                var stage = Field<Grid>(host, "Stage");
                var sw = Stopwatch.StartNew();
                while (sw.Elapsed.TotalMilliseconds < 20000)
                {
                    PumpOnce();
                    Thread.Sleep(15);
                    stage = Field<Grid>(host, "Stage");
                    if (stage != null && stage.Width > 40 && core.VideoWidth > 0) break;
                }

                var cropRect = Field<System.Windows.Shapes.Rectangle>(host, "CropRect");
                var frame = Field<BitmapSource>(host, "_frame");
                if (stage == null || cropRect == null || stage.Width <= 0 || frame == null)
                    throw new InvalidOperationException("窗口没起来（Stage / CropRect / 预览帧为空）");

                double stageW = stage.Width, stageH = stage.Height;
                double frameW = frame.PixelWidth, frameH = frame.PixelHeight;

                log.AppendLine("视频 " + core.VideoWidth + " x " + core.VideoHeight
                               + "    预览帧 " + frameW + " x " + frameH
                               + "    显示 " + Math.Round(stageW) + " x " + Math.Round(stageH));
                check("素材有效：视频宽度 ≠ 预览帧宽度（否则这个用例测不出问题）",
                    Math.Abs(core.VideoWidth - frameW) > 1,
                    core.VideoWidth + " vs " + frameW);
                log.AppendLine();

                // ── 走用户那条路径：预览上框选 25%~75% ──
                core.SetCropRectByPreviewPoints(stageW * 0.25, stageH * 0.25,
                                               stageW * 0.75, stageH * 0.75, stageW, stageH);
                host.UpdateLayout();
                PumpOnce();
                Thread.Sleep(80);
                PumpOnce();

                double left = Canvas.GetLeft(cropRect);
                double top = Canvas.GetTop(cropRect);
                double gotW = cropRect.Width, gotH = cropRect.Height;

                // 旧口径（错的）：用「预览帧像素 → 显示」的 _scale 直接乘原始像素
                double badScale = DoubleField(host, "_scale");

                double expLeft = stageW * 0.25, expTop = stageH * 0.25;
                double expW = stageW * 0.5, expH = stageH * 0.5;

                log.AppendLine("裁剪区：" + core.CropStartX + "," + core.CropStartY
                               + " → " + core.CropEndX + "," + core.CropEndY
                               + "   （" + core.CropWidth + " x " + core.CropHeight + "）");
                log.AppendLine("红框实际：" + FmtRect(left, top, gotW, gotH) + "   可见 " + cropRect.Visibility);
                log.AppendLine("红框期望：" + FmtRect(expLeft, expTop, expW, expH));
                if (badScale > 0)
                    log.AppendLine("旧算法会画到：" + FmtRect(core.CropStartX * badScale, core.CropStartY * badScale,
                                                          core.CropWidth * badScale, core.CropHeight * badScale)
                                   + "  （_scale=" + Math.Round(badScale, 4) + "，预览帧→显示，口径错了）");
                log.AppendLine();

                const double tol = 2.0;
                check("红框可见", cropRect.Visibility == Visibility.Visible, cropRect.Visibility.ToString());
                check("红框 left = 画面 25%", Math.Abs(left - expLeft) <= tol, Math.Round(left, 1) + " vs " + Math.Round(expLeft, 1));
                check("红框 top = 画面 25%", Math.Abs(top - expTop) <= tol, Math.Round(top, 1) + " vs " + Math.Round(expTop, 1));
                check("红框宽 = 画面 50%", Math.Abs(gotW - expW) <= tol, Math.Round(gotW, 1) + " vs " + Math.Round(expW, 1));
                check("红框高 = 画面 50%", Math.Abs(gotH - expH) <= tol, Math.Round(gotH, 1) + " vs " + Math.Round(expH, 1));

                // 再验一次反方向框选（右下 → 左上），坐标必须归一化后一样
                core.SetCropRectByPreviewPoints(stageW * 0.75, stageH * 0.75,
                                               stageW * 0.25, stageH * 0.25, stageW, stageH);
                host.UpdateLayout();
                PumpOnce();
                Thread.Sleep(80);
                PumpOnce();
                check("反向框选（右下→左上）红框不变",
                    Math.Abs(Canvas.GetLeft(cropRect) - expLeft) <= tol
                    && Math.Abs(Canvas.GetTop(cropRect) - expTop) <= tol
                    && Math.Abs(cropRect.Width - expW) <= tol,
                    FmtRect(Canvas.GetLeft(cropRect), Canvas.GetTop(cropRect), cropRect.Width, cropRect.Height));

                // 说明：红框只在换帧时重画（OnPreviewFrame）。**不在 SizeChanged 里重算** ——
                // 那会在启动阶段把窗口挤成 1060×640（R105 踩过，见 MainWindow.OnStageSizeChanged）。
                log.AppendLine();
                log.AppendLine("通过 " + pass + " 项，失败 " + fail + " 项");
                log.AppendLine(fail == 0 ? "CROPTEST OK" : "CROPTEST FAILED");
            }
            catch (Exception ex)
            {
                log.AppendLine("CROPTEST EXCEPTION");
                log.AppendLine(ex.ToString());
            }
            finally
            {
                if (host != null) { try { host.Close(); } catch { } }
            }

            try
            {
                File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "croptest.log"),
                    log.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }

        /// <summary>
        /// 马赛克体检：ffm.exe --mosaictest
        /// <para>
        /// 用户报「马赛克不是加马赛克而是被裁剪」「延迟执行也不能正确执行」。这里把三层都量出来：
        /// ① 命令是**真像素化**（split/crop/scale/overlay），不再是 delogo；
        /// ② 输出**尺寸不变** —— 选区内变粗、选区外基本没动（不是把画面裁掉）；
        /// ③ 同一目标路径连跑两次都能覆盖 —— 延迟执行队列里两条任务撞同一路径时，
        ///    旧版会停在 ffmpeg 的 "File already exists. Overwrite? [y/N]" 上秒退，
        ///    界面照样显示完成，文件还是上一份。
        /// </para>
        /// </summary>
        public static void RunMosaicTest()
        {
            var log = new StringBuilder();
            int pass = 0, fail = 0;
            Action<string, bool, string> check = (name, ok, detail) =>
            {
                if (ok) pass++; else fail++;
                log.AppendLine("  [" + (ok ? "OK  " : "FAIL") + "] " + name
                               + (string.IsNullOrEmpty(detail) ? "" : "  → " + detail));
            };

            string dir = Path.Combine(Path.GetTempPath(), "ffm_mosaic_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                Directory.CreateDirectory(dir);
                AppCore core = AppCore.Instance;
                var ff = core.Ffmpeg;

                // ── 素材：3 秒 720p，细节丰富（mandelbrot）+ 带音轨（验 -c:a copy）──
                string src = Path.Combine(dir, "src.mp4");
                string outp = Path.Combine(dir, "out.mp4");
                int genCode = ff.RunFFmpeg("-f lavfi -i mandelbrot=size=1280x720:rate=25 "
                                         + "-f lavfi -i sine=frequency=440 -t 3 "
                                         + "-c:v libx264 -crf 20 -pix_fmt yuv420p -c:a aac -shortest "
                                         + "-y \"" + src + "\"", null);
                log.AppendLine("素材：" + src + "（exit " + genCode + "）");
                check("素材生成", genCode == 0 && File.Exists(src), "exit " + genCode);
                if (!File.Exists(src))
                {
                    log.AppendLine("MATTEST FAILED（素材没生成，后面的用例无从谈起）");
                    return;
                }

                core.LoadVideo(src);
                check("载入素材 1280x720", core.VideoWidth == 1280 && core.VideoHeight == 720,
                      core.VideoWidth + " x " + core.VideoHeight);

                core.DelayedExecute = false;
                core.CurrentState = "加马赛克";

                // ── ① 命令形态 ──
                core.SetCropRect(320, 200, 800, 500);
                string cmd = core.BuildMosaicCommand(outp);
                log.AppendLine();
                log.AppendLine("命令：");
                log.AppendLine(cmd);
                log.AppendLine();
                check("是像素化（split + crop + scale + overlay）",
                      cmd.Contains("split=2") && cmd.Contains("crop=") && cmd.Contains("overlay=")
                      && cmd.Contains("flags=neighbor"), "");
                check("不再用 delogo（那个是去水印，会把选区抹成拉伸色带）",
                      !cmd.Contains("delogo"), "");
                check("crop 参数按选区走", cmd.Contains("crop=480:300:320:200"), "期望 crop=480:300:320:200");

                // R116：块大小要够「浓」。以前固定 16px，1080p 上看着只是轻微发虚。
                int block = MosaicBlockOf(cmd);
                check("马赛克块 ≥ 28px（16px 太细，用户反馈「不浓」）", block >= 28, block + "px");

                // ── ② 真跑：输出尺寸不变；选区内变、选区外几乎不动 ──
                core.ConvertVideo(cmd);
                check("第一次输出存在", File.Exists(outp),
                      File.Exists(outp) ? new FileInfo(outp).Length + " 字节" : "无文件");

                string f0 = Path.Combine(dir, "src.png"), f1 = Path.Combine(dir, "out.png");
                ff.RunFFmpeg("-ss 1 -i \"" + src + "\" -frames:v 1 -y \"" + f0 + "\"", null);
                ff.RunFFmpeg("-ss 1 -i \"" + outp + "\" -frames:v 1 -y \"" + f1 + "\"", null);

                int sw0, sh0, sw1, sh1;
                byte[] p0 = LoadBgra(f0, out sw0, out sh0);
                byte[] p1 = LoadBgra(f1, out sw1, out sh1);
                check("输出尺寸与源一致（没有把画面裁剪掉）", sw0 == sw1 && sh0 == sh1,
                      sw0 + "x" + sh0 + " vs " + sw1 + "x" + sh1);

                if (p0 != null && p1 != null && sw0 == sw1 && sh0 == sh1)
                {
                    double inside = MeanDiffRect(p0, p1, sw0, 320, 200, 800, 500);
                    double outL = MeanDiffRect(p0, p1, sw0, 0, 0, 300, 180);
                    double outR = MeanDiffRect(p0, p1, sw0, 900, 540, 1280, 720);
                    log.AppendLine("平均像素差：选区内 " + Math.Round(inside, 2)
                                   + " / 左上角 " + Math.Round(outL, 2)
                                   + " / 右下角 " + Math.Round(outR, 2) + "（0~255）");
                    check("选区内被像素化（与原始帧差异明显）", inside > 8, Math.Round(inside, 2).ToString());
                    check("选区外画面没被动过", outL < 8 && outR < 8,
                          Math.Round(outL, 2) + " / " + Math.Round(outR, 2));
                }

                // ── ③ 同一路径连跑两次（延迟执行里两条任务撞同一目标）──
                long len1 = new FileInfo(outp).Length;
                DateTime t1 = File.GetLastWriteTimeUtc(outp);
                Thread.Sleep(1200);
                core.SetCropRect(100, 100, 500, 400);
                core.ConvertVideo(core.BuildMosaicCommand(outp));
                long len2 = new FileInfo(outp).Length;
                DateTime t2 = File.GetLastWriteTimeUtc(outp);
                check("同路径第二次覆盖写入成功（缺 -y 时会静默退出）",
                      t2 > t1 || len2 != len1,
                      "时间 " + t1.ToString("HH:mm:ss.fff") + "→" + t2.ToString("HH:mm:ss.fff")
                      + "，大小 " + len1 + "→" + len2);

                // ── ④ 延迟执行：入队 → 开开关 → 队列后台执行 ──
                core.ClearQueue();
                core.SetCropRect(200, 150, 700, 450);
                core.DelayedExecute = true;
                core.ConvertVideo(core.BuildMosaicCommand(outp));
                check("延迟执行只入队（不立即动文件）", core.PendingQueue.Count == 1,
                      "待执行 " + core.PendingQueue.Count);

                core.StartQueue();
                var sw = Stopwatch.StartNew();
                while (sw.Elapsed < TimeSpan.FromSeconds(90) && core.DoneQueue.Count == 0)
                {
                    PumpOnce();
                    Thread.Sleep(30);
                }
                core.PauseQueue();
                check("队列把马赛克任务执行完了", core.DoneQueue.Count == 1 && core.PendingQueue.Count == 0,
                      "完成 " + core.DoneQueue.Count + " / 待执行 " + core.PendingQueue.Count);
                check("队列条目没有被标成失败",
                      core.DoneQueue.Count > 0 && !(core.DoneQueue[0].state ?? "").Contains("失败"),
                      core.DoneQueue.Count > 0 ? core.DoneQueue[0].state : "（空）");
                core.DelayedExecute = false;
                core.ClearQueue();

                // ── ⑤ 竖拍：编码 1280×720 + display matrix 旋转 90° → 显示 720×1280 ──
                //    ffmpeg 默认 autorotate：预览帧、crop/overlay 都在「转正后」的 720×1280 空间里。
                //    程序若还按 1280×720 记宽高，框选坐标就横向放大 1.78 倍 —— 马赛克整块打偏。
                string rotSrc = Path.Combine(dir, "rot_src.mp4");
                string rotMeta = Path.Combine(dir, "rot.mp4");
                string rotOut = Path.Combine(dir, "rot_out.mp4");
                ff.RunFFmpeg("-f lavfi -i mandelbrot=size=1280x720:rate=25 -t 2 "
                             + "-c:v libx264 -crf 20 -pix_fmt yuv420p -y \"" + rotSrc + "\"", null);
                ff.RunFFmpeg("-display_rotation 90 -i \"" + rotSrc + "\" -c copy -y \"" + rotMeta + "\"", null);

                if (!File.Exists(rotMeta) || new FileInfo(rotMeta).Length == 0)
                {
                    log.AppendLine("（跳过竖拍用例：此 ffmpeg 不支持 -display_rotation）");
                }
                else
                {
                    core.LoadVideo(rotMeta);
                    check("竖拍按显示方向记宽高（720×1280，不是编码的 1280×720）",
                          core.VideoWidth == 720 && core.VideoHeight == 1280,
                          core.VideoWidth + " x " + core.VideoHeight);

                    core.SetCropRect(200, 400, 500, 600);
                    string rotCmd = core.BuildMosaicCommand(rotOut);
                    log.AppendLine();
                    log.AppendLine("竖拍命令：");
                    log.AppendLine(rotCmd);
                    check("竖拍 crop/overlay 用显示坐标（没有被当成 1280 宽）",
                          rotCmd.Contains("crop=300:200:200:400") && rotCmd.Contains("overlay=200:400"), "");

                    core.ConvertVideo(rotCmd);
                    string rf0 = Path.Combine(dir, "rot_src.png"), rf1 = Path.Combine(dir, "rot_out.png");
                    ff.RunFFmpeg("-ss 1 -i \"" + rotMeta + "\" -frames:v 1 -y \"" + rf0 + "\"", null);
                    ff.RunFFmpeg("-ss 1 -i \"" + rotOut + "\" -frames:v 1 -y \"" + rf1 + "\"", null);

                    int rw0, rh0, rw1, rh1;
                    byte[] q0 = LoadBgra(rf0, out rw0, out rh0);
                    byte[] q1 = LoadBgra(rf1, out rw1, out rh1);
                    check("竖拍输出是正的 720×1280（旋转已烘焙进像素）",
                          rw1 == 720 && rh1 == 1280,
                          rw0 + "x" + rh0 + " → " + rw1 + "x" + rh1);

                    if (q0 != null && q1 != null && rw0 == rw1 && rh0 == rh1)
                    {
                        double inside = MeanDiffRect(q0, q1, rw1, 200, 400, 500, 600);
                        double outside = MeanDiffRect(q0, q1, rw1, 0, 0, 720, 300);
                        log.AppendLine("竖拍像素差：选区内 " + Math.Round(inside, 2)
                                       + " / 选区上方 " + Math.Round(outside, 2));
                        check("竖拍：马赛克落在选区上（位置没偏）", inside > 8, Math.Round(inside, 2).ToString());
                        check("竖拍：选区外没被动过", outside < 8, Math.Round(outside, 2).ToString());
                    }
                }

                log.AppendLine();
                log.AppendLine("通过 " + pass + " 项，失败 " + fail + " 项");
                log.AppendLine(fail == 0 ? "MOSAICTEST OK" : "MOSAICTEST FAILED");
            }
            catch (Exception ex)
            {
                log.AppendLine("MOSAICTEST EXCEPTION");
                log.AppendLine(ex.ToString());
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
                try
                {
                    File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "mosaictest.log"),
                        log.ToString(), new UTF8Encoding(false));
                }
                catch { }
            }
        }

        /// <summary>读 png/jpg 成 Bgra32 像素缓冲（自检比对用）</summary>
        private static byte[] LoadBgra(string path, out int w, out int h)
        {
            w = h = 0;
            try
            {
                if (!File.Exists(path)) return null;
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(path);
                bmp.EndInit();
                bmp.Freeze();
                var conv = new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
                w = conv.PixelWidth; h = conv.PixelHeight;
                var buf = new byte[w * h * 4];
                conv.CopyPixels(buf, w * 4, 0);
                return buf;
            }
            catch { return null; }
        }

        /// <summary>两块同尺寸 Bgra32 缓冲在矩形内的平均绝对差（0~255）</summary>
        private static double MeanDiffRect(byte[] a, byte[] b, int strideW, int x0, int y0, int x1, int y1)
        {
            if (a == null || b == null) return -1;
            double sum = 0; long n = 0;
            for (int y = y0; y < y1; y++)
            {
                int row = y * strideW * 4;
                for (int x = x0; x < x1; x++)
                {
                    int i = row + x * 4;
                    sum += Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]);
                    n += 3;
                }
            }
            return n == 0 ? 0 : sum / n;
        }

        private static string FmtRect(double l, double t, double w, double h)
        {
            return "left " + Math.Round(l, 1) + " / top " + Math.Round(t, 1)
                   + " / " + Math.Round(w, 1) + " x " + Math.Round(h, 1);
        }

        /// <summary>从马赛克命令里抠出块大小（<c>scale=ceil(iw/N)</c> 的 N）；抠不到返回 0。</summary>
        private static int MosaicBlockOf(string cmd)
        {
            const string key = "scale=ceil(iw/";
            int i = (cmd ?? "").IndexOf(key, StringComparison.Ordinal);
            if (i < 0) return 0;
            int p = i + key.Length, q = p;
            while (q < cmd.Length && char.IsDigit(cmd[q])) q++;
            int v;
            return int.TryParse(cmd.Substring(p, q - p), out v) ? v : 0;
        }

        /// <summary>反射取窗口里的 x:Name 字段（自检要摸真控件）</summary>
        private static T Field<T>(object obj, string name) where T : class
        {
            if (obj == null) return null;
            FieldInfo f = obj.GetType().GetField(name,
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            return f?.GetValue(obj) as T;
        }

        /// <summary>反射取 double 字段（值类型不能用上面的 as）</summary>
        private static double DoubleField(object obj, string name)
        {
            FieldInfo f = obj?.GetType().GetField(name,
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            object v = f?.GetValue(obj);
            return v is double d ? d : 0;
        }

        /// <summary>
        /// 启动布局体检：ffm.exe --layouttest ["视频"]
        /// <para>
        /// 用户反馈「刚打开是乱的，点一下极简再点普通模式就正常」。这里把启动后的窗口尺寸、
        /// 三列实际宽度、预览卡尺寸逐项打出来，然后**载入视频**、**切极简再切回普通**，
        /// 各拍一次快照 —— 三组数字放在一起，哪一步变了、变了多少一目了然。
        /// </para>
        /// <para>量的是真窗口真控件（反射读 x:Name 字段），不是重算公式。</para>
        /// </summary>
        public static void RunLayoutTest(string videoPath)
        {
            var log = new StringBuilder();
            Window host = null;

            double ColW(string name)
            {
                ColumnDefinition cd = Field<ColumnDefinition>(host, name);
                return cd == null ? -1 : Math.Round(cd.ActualWidth, 1);
            }
            double ElemW(string name)
            {
                FrameworkElement e = Field<FrameworkElement>(host, name);
                return e == null ? -1 : Math.Round(e.ActualWidth, 1);
            }
            void Snap(string label)
            {
                double scale = 1;
                PresentationSource src = PresentationSource.FromVisual(host);
                if (src?.CompositionTarget != null) scale = src.CompositionTarget.TransformToDevice.M11;

                Grid stage = Field<Grid>(host, "Stage");
                log.AppendLine("── " + label);
                log.AppendLine("   窗口 " + Math.Round(host.ActualWidth, 1) + " x " + Math.Round(host.ActualHeight, 1)
                               + " DIP = 物理 " + Math.Round(host.ActualWidth * scale) + " x " + Math.Round(host.ActualHeight * scale)
                               + "   (DPI 缩放 " + scale + ")");
                log.AppendLine("   属性 Width=" + host.Width + " Height=" + host.Height
                               + "   Min=" + host.MinWidth + "x" + host.MinHeight
                               + "   State=" + host.WindowState
                               + "   _compact=" + Field<object>(host, "_compact")
                               + "   Video=" + AppCore.Instance.VideoWidth + "x" + AppCore.Instance.VideoHeight
                               + "   FrameFit=" + AppCore.Instance.FrameFitWindow);
                log.AppendLine("   列宽  导航 " + ColW("NavCol") + "  主 " + ColW("MainCol")
                               + "  预览 " + ColW("PreviewCol") + "  截点 " + ColW("SlicesCol"));
                log.AppendLine("   预览卡宽 " + ElemW("CardPreview") + "  画面框 " + ElemW("StageHost")
                               + "  画面 " + (stage == null ? -1 : Math.Round(stage.Width, 1)) + " x "
                               + (stage == null ? -1 : Math.Round(stage.Height, 1)));
                log.AppendLine();
            }

            try
            {
                AppCore core = AppCore.Instance;
                ShutdownMode prevMode = Application.Current.ShutdownMode;
                Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;

                log.AppendLine("普通窗口常量：1144 x 759（NavCol 140 / MainCol * / PreviewCol 264）");
                log.AppendLine("极简窗口常量：651 x 418");
                log.AppendLine();

                // 自检 CLI 走早退分支，默认**不加载配置**；「图框适应」在注册表 CHECKBOX1 里，
                // 不读就等于永远 false，量出来的"图框适应"是假的。按真实启动的路径读一次。
                try { Ffm.Views.ConfigView.LoadOptionsIntoCore(core); } catch { }
                log.AppendLine("图框适应（FrameFitWindow）= " + core.FrameFitWindow);
                log.AppendLine();

                host = new MainWindow(null, "compress")
                {
                    Left = -4000,
                    Top = -4000,
                    ShowInTaskbar = false
                };
                host.Show();
                PumpFor(2600);
                Snap("① 刚打开（无视频）");

                if (!string.IsNullOrEmpty(videoPath) && File.Exists(videoPath))
                {
                    core.LoadVideo(videoPath);
                    PumpFor(5000);
                    Snap("② 载入视频后（" + core.VideoWidth + "x" + core.VideoHeight + "）");
                }

                var btn = Field<System.Windows.Controls.Primitives.ToggleButton>(host, "BtnCompact");
                if (btn != null)
                {
                    btn.IsChecked = true;
                    PumpFor(1200);
                    Snap("③ 极简");

                    btn.IsChecked = false;
                    PumpFor(1200);
                    Snap("④ 切回普通");
                }

                log.AppendLine("判据：④ 应当与 ① 完全一致；② 若预览列变宽，窗口宽度应同步 +156（图框适应）。");
                log.AppendLine("LAYOUTTEST DONE");
            }
            catch (Exception ex)
            {
                log.AppendLine("LAYOUTTEST EXCEPTION");
                log.AppendLine(ex.ToString());
            }
            finally
            {
                if (host != null) { try { host.Close(); } catch { } }
            }

            try
            {
                File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "layouttest.log"),
                    log.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }

        /// <summary>
        /// 输出文件夹体检：ffm.exe --outdirtest "视频"
        /// <para>
        /// 用户要的是「配置里的输出文件夹优先级高于剪辑页目标文件的文件夹路径」。
        /// 这里起真窗口、走真控件：载入视频 → 开配置 → 看**目标框里真正显示的字符串**。
        /// 断言用的是 TxtOutput.Text（不是重算一遍公式），避免公式写错时自证清白。
        /// </para>
        /// </summary>
        public static void RunOutputDirTest(string videoPath)
        {
            var log = new StringBuilder();
            Window host = null;
            int pass = 0, fail = 0;
            Action<string, bool, string> check = (name, ok, detail) =>
            {
                if (ok) pass++; else fail++;
                log.AppendLine("  [" + (ok ? "OK  " : "FAIL") + "] " + name
                               + (string.IsNullOrEmpty(detail) ? "" : "  → " + detail));
            };

            bool oldEnabled = FfmConfig.OUTPUT_DIR_ENABLED;
            string oldDir = FfmConfig.OUTPUT_DIR;
            string tempDir = Path.Combine(Path.GetTempPath(), "ffm_outdir_test");

            try
            {
                AppCore core = AppCore.Instance;
                Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;

                log.AppendLine("视频：" + videoPath);
                log.AppendLine("测试输出文件夹：" + tempDir);
                log.AppendLine();

                // 起窗口前先把配置关掉 —— 要验"默认不生效"那一档
                FfmConfig.OUTPUT_DIR_ENABLED = false;
                FfmConfig.OUTPUT_DIR = tempDir;

                host = new MainWindow(videoPath, "compress") { Left = -4000, Top = -4000, ShowInTaskbar = false };
                host.Show();

                var compress = Field<object>(host, "_compress");
                if (compress == null) throw new InvalidOperationException("压缩页没建出来");

                var txtOut = Field<TextBox>(compress, "TxtOutput");
                if (txtOut == null) throw new InvalidOperationException("目标文件框没找到");

                // 等目标框被载入流程写好（探测视频可能几百毫秒）
                var sw = Stopwatch.StartNew();
                while (sw.Elapsed.TotalMilliseconds < 15000 && string.IsNullOrEmpty(txtOut.Text))
                {
                    PumpOnce();
                    Thread.Sleep(20);
                }

                string natural = FileHelper.CoverPath(videoPath, "_", true, core.SuffixToMp4, core.SuffixToJpg);
                string name = Path.GetFileName(natural);

                log.AppendLine("期望的自然路径：" + natural);
                log.AppendLine("目标框实际      ：" + txtOut.Text);
                log.AppendLine();

                check("① 未启用时目标框 = 源文件同目录（旧行为）",
                    string.Equals(txtOut.Text, natural, StringComparison.OrdinalIgnoreCase),
                    txtOut.Text);

                // ── 启用 ──
                FfmConfig.OUTPUT_DIR_ENABLED = true;
                var reapply = compress.GetType().GetMethod("ReapplyOutputDir");
                if (reapply == null) throw new InvalidOperationException("ReapplyOutputDir 不存在");
                reapply.Invoke(compress, null);
                PumpOnce();

                string expectOn = Path.Combine(tempDir, name);
                log.AppendLine("启用后目标框：" + txtOut.Text);
                check("② 启用后文件夹换成配置目录、文件名不变",
                    string.Equals(txtOut.Text, expectOn, StringComparison.OrdinalIgnoreCase),
                    txtOut.Text + "  vs  " + expectOn);
                check("③ 只换了文件夹（文件名逐字相同）",
                    string.Equals(Path.GetFileName(txtOut.Text), name, StringComparison.OrdinalIgnoreCase),
                    Path.GetFileName(txtOut.Text));
                check("④ 磁盘上没有被偷偷建出目录（目录运算不碰磁盘）",
                    !Directory.Exists(tempDir), Directory.Exists(tempDir) ? "已创建（不该）" : "未创建");

                // ── 取消启用 → 回到源目录 ──
                FfmConfig.OUTPUT_DIR_ENABLED = false;
                reapply.Invoke(compress, null);
                PumpOnce();
                check("⑤ 取消启用后回到源文件同目录",
                    string.Equals(txtOut.Text, natural, StringComparison.OrdinalIgnoreCase),
                    txtOut.Text);

                // ── 手改目标框（等价另存为）后，配置不该顶掉用户的选择 ──
                string manual = Path.Combine(Path.GetTempPath(), "manual_pick.mp4");
                txtOut.Text = manual;
                PumpOnce();
                FfmConfig.OUTPUT_DIR_ENABLED = true;
                reapply.Invoke(compress, null);
                PumpOnce();
                check("⑥ 手填 / 另存为选的路径不被配置顶掉",
                    string.Equals(txtOut.Text, manual, StringComparison.OrdinalIgnoreCase),
                    txtOut.Text);

                // ── 拖放提取目录（纯函数，等价拖一个文件夹进来） ──
                // 必须先真建出目录：拖放靠 Directory.Exists 判"这是文件夹还是文件"，
                // 传一个不存在的路径会走"取父目录"分支（那就测成另一回事了）。
                Directory.CreateDirectory(tempDir);
                string dropDir = FileDropHelper.DirFromDrop(new[] { tempDir });
                check("⑦ 拖文件夹 → 提取文件夹路径", string.Equals(dropDir, tempDir, StringComparison.OrdinalIgnoreCase),
                    dropDir);
                // 末尾带 \ 的写法（资源管理器有时就这么给）也要归一化掉
                string dropTrail = FileDropHelper.DirFromDrop(new[] { tempDir + "\\" });
                check("⑦-b 拖进来带尾部反斜杠也能归一",
                    string.Equals(dropTrail, tempDir, StringComparison.OrdinalIgnoreCase), dropTrail);
                string dropFile = FileDropHelper.DirFromDrop(new[] { videoPath });
                check("⑧ 拖文件 → 提取它所在目录",
                    string.Equals(dropFile, Path.GetDirectoryName(videoPath), StringComparison.OrdinalIgnoreCase),
                    dropFile);
                try { Directory.Delete(tempDir, true); } catch { }

                log.AppendLine();
                log.AppendLine("通过 " + pass + " 项，失败 " + fail + " 项");
                log.AppendLine(fail == 0 ? "OUTDIRTEST OK" : "OUTDIRTEST FAILED");
            }
            catch (Exception ex)
            {
                log.AppendLine("OUTDIRTEST EXCEPTION");
                log.AppendLine(ex.ToString());
            }
            finally
            {
                FfmConfig.OUTPUT_DIR_ENABLED = oldEnabled;
                FfmConfig.OUTPUT_DIR = oldDir;
                if (host != null) { try { host.Close(); } catch { } }
            }

            try
            {
                File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "outdirtest.log"),
                    log.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }

        /// <summary>泵消息若干毫秒</summary>
        private static void PumpFor(int ms)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms) { PumpOnce(); Thread.Sleep(10); }
        }

        /// <summary>泵一次消息循环（等价 DoEvents）：让 DispatcherTimer / BeginInvoke 有机会执行</summary>
        private static void PumpOnce()
        {
            var frame = new System.Windows.Threading.DispatcherFrame();
            System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.Background,
                new Action(() => frame.Continue = false));
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        }
    }
}
