using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace Ffm.Services
{
    /// <summary>评估精度档（R93）。</summary>
    public sealed class VmafPrecisionProfile
    {
        // 🔴 属性，不是字段（下拉框 DisplayMemberPath 走反射）
        public string Id { get; set; }
        public string Label { get; set; }
        /// <summary>抽几段；0 = 全片不抽</summary>
        public int Segments { get; set; }
        /// <summary>每段多少秒（全片档忽略）</summary>
        public double SegSeconds { get; set; }
        /// <summary>
        /// 算分前缩放到**短边**多少像素（0 = 不缩放）。
        /// <para>
        /// 🔴 用小边而不是宽：竖屏 2160×3840 按宽算会缩到 1920×3417（6.5 MP，比 1080p 还大）；
        /// 按短边算才是 1080×1920，两种朝向都落在同一像素规模上。
        /// </para>
        /// </summary>
        public int EvalShortSide { get; set; }
        public string Tip { get; set; }

        public override string ToString() { return Label; }
    }

    /// <summary>
    /// 「压缩建议」的精度档（R102·3）。
    /// <para>
    /// 和上面画质评估的 <see cref="VmafPrecisionProfile"/> 不是一回事：那边是「同一个文件比两次」，
    /// 这边**每一档都要真压一遍再算分**，所以耗时 = 试压次数 × 单次成本，两个开关都得调：
    /// ① 采样段长（主开关，用户原话「短短几帧就能测出画质变化」）；
    /// ② 试压次数（副开关：砍掉中间档、少精调一轮）。
    /// </para>
    /// </summary>
    public sealed class SuggestPrecision
    {
        public string Id { get; set; }
        public string Label { get; set; }
        /// <summary>每档试压取多少秒样本</summary>
        public double SegSeconds { get; set; }
        /// <summary>
        /// 只比「原尺寸 + 有效分辨率」两档 —— 假高清本来就是降到有效分辨率最划算，
        /// 中间档（1440）多花一次试压换来的往往还是同一档结论。
        /// </summary>
        public bool TwoTierOnly { get; set; }
        /// <summary>最多精调几档（精调 = 把 CRF 推到达标线，回答「CRF 填多少」）</summary>
        public int RefineTargets { get; set; }
        /// <summary>每档最多往下推几次</summary>
        public int RefineSteps { get; set; }
        /// <summary>落线之后再往上确认几次（回答「最后一分画质值多少 MB」）</summary>
        public int ConfirmSteps { get; set; }
        /// <summary>试压总次数上限</summary>
        public int MaxProbes { get; set; }
        /// <summary>
        /// 跳过「边缘强度」佐证（超快档）。4K 全尺寸 sobel 两条要 8 秒多，比一次试压还贵，
        /// 而它只是给 RoundTrip 做个背书 —— 分得清真假 4K 的主力判据是 RoundTrip。
        /// </summary>
        public bool SkipEdgeGain { get; set; }
        /// <summary>整轮保险丝（秒）</summary>
        public double FuseSeconds { get; set; }
        public string Tip { get; set; }

        public override string ToString() { return Label; }
    }

    /// <summary>
    /// 压缩建议的精度档与耗时估算（R102·3）—— 自成一块， 不往 2300 行的 VmafService 里再塞静态成员。
    /// </summary>
    public static class SuggestPlan
    {
        /// <summary>压缩建议的精度档表（顺序 = 下拉顺序，快的在前）</summary>
        public static readonly SuggestPrecision[] Precisions =
        {
            new SuggestPrecision
            {
                Id = "turbo", Label = "超快（0.3 秒样本 · 只比两档）",
                SegSeconds = 0.3, TwoTierOnly = true, SkipEdgeGain = true,
                RefineTargets = 1, RefineSteps = 1, ConfirmSteps = 0,
                MaxProbes = 4, FuseSeconds = 120,
                Tip = "每档只压 0.3 秒（18 帧）样本，只比「原尺寸」和「有效分辨率」两档，只精调一档。\n"
                    + "4K 源约 15 秒出结果，分数误差 ±2~3 分。想先看个大概、或者嫌标准档慢就用这个。"
            },
            new SuggestPrecision
            {
                Id = "fast", Label = "快（0.5 秒样本 · 全档）",
                SegSeconds = 0.5, TwoTierOnly = false,
                RefineTargets = 1, RefineSteps = 1, ConfirmSteps = 1,
                MaxProbes = 5, FuseSeconds = 150,
                Tip = "每档压 0.5 秒（30 帧）样本，所有候选档都比一遍，精调两档各一次。\n"
                    + "4K 源约 30 秒出结果，分数误差 ±1.5 分。日常推荐。"
            },
            new SuggestPrecision
            {
                Id = "standard", Label = "标准（1 秒样本 · 全档 · 精调 2 次）",
                SegSeconds = 1.0, TwoTierOnly = false,
                RefineTargets = 2, RefineSteps = 2, ConfirmSteps = 2,
                MaxProbes = 9, FuseSeconds = 240,
                Tip = "每档压 1 秒（约 60 帧）样本，精调两档各最多两次、落线后再往上确认两档。\n"
                    + "4K 源约 1 分钟，分数误差 ±1 分。要拿来做最终决定时用。"
            }
        };

        public static SuggestPrecision Find(string id)
        {
            if (!string.IsNullOrEmpty(id))
                foreach (var p in Precisions)
                    if (string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) return p;
            return Precisions[1];        // 默认「快」
        }

        /// <summary>
        /// 估算「压缩建议」要多久。按实测两条直线在像素面积上插值
        /// （4K 源 2160×3840 一拍样本：1 秒 15.6 秒、0.5 秒 8.4 秒、0.3 秒 6.7 秒；
        /// 1080p 输出：5.8 / 3.9 / 2.8 秒）。
        /// </summary>
        public static double EstimateSeconds(SuggestPrecision p, double durationSec, int w, int h)
        {
            if (p == null || durationSec <= 0.2 || w <= 0 || h <= 0) return 0;
            double len = Math.Min(p.SegSeconds, Math.Max(0.3, durationSec * 0.5));

            // 一次试压（编码 + 算分）的实测直线：4K 输出 / 1080p 输出两条，按像素面积插值
            double t4k = 3.2 + 12.4 * len;
            double t1080 = 1.9 + 3.9 * len;
            double px = (double)w * h;
            double pxK = Math.Min(1.0, Math.Max(0.0, (px / (2160.0 * 3840.0) - 0.25) / 0.75));
            double perSrc = t1080 + (t4k - t1080) * pxK;

            // 降级档便宜：输出像素少了，但源照旧要解码 → 按 0.35 + 0.65×面积比 折算
            double kTier = Math.Min(1.0, (1920.0 * 1080.0) / px);
            double perTier = perSrc * (0.35 + 0.65 * kTier);

            bool canDownscale = Math.Min(w, h) >= 1440;
            int tiers = canDownscale ? (p.TwoTierOnly ? 2 : 3) : 1;
            // 精调次数按「实际会跑满几档」估：精调循环受 MaxProbes 与「已贴近达标线就停」双重限制，
            // 实测 1.mov 上标准档只跑了 2 次精调（不是配置写的 6 次），照配置估会虚高一倍。
            int refine = Math.Min(p.RefineTargets * p.RefineSteps + p.ConfirmSteps, tiers);

            double total = 0;
            // 真假 4K 探针：RoundTrip；边缘强度只在「需要佐证」时才跑（超快档跳过）
            if (canDownscale)
                total += 1.1 + 2.1 * len + (p.SkipEdgeGain ? 0 : 4.5);
            total += perSrc;                                    // 原尺寸粗测
            total += (tiers - 1) * perTier;                     // 其余档粗测
            total += refine * perTier;                          // 精调（几乎都落在降级档上）
            return total;
        }
    }

    /// <summary>一段抽样区间内的得分。</summary>
    public sealed class VmafSegmentScore
    {
        public int Index;
        public double StartSec;
        public double Seconds;
        public double Mean;
        public int Frames;
        public string Error;
        /// <summary>自动校正时挪了几帧（0 = 没校正过），只用于日志文案</summary>
        public double FixedFrames;
    }

    /// <summary>
    /// 无参考（no-reference）画质画像：**不依赖原版**，只凭文件自身能测出来的东西。
    /// <para>
    /// 用途：两个文件都是「二手」（各自被不同渠道压过一遍，谁都不是母版）时，
    /// VMAF 只能告诉你「两者差多少」，说不出「谁更好」。这时只能靠这些指标。
    /// </para>
    /// <para>
    /// 🔴 全部由本机 ffmpeg 计算，**不上传、不联网、不抽画面给任何模型**。
    /// </para>
    /// </summary>
    public sealed class VmafNoRefProfile
    {
        public string Path = "";
        public string Name = "";
        public string Error = "";

        public int Width, Height;
        public double Fps;
        public double Duration;
        public long Bytes;
        public string Codec = "";
        public long VideoBitrate;
        /// <summary>色彩范围是 full/pc（yuvj* 或者 color_range=pc）</summary>
        public bool FullRange;

        /// <summary>块效应（blockdetect 均分，0-100，**越低越好**）</summary>
        public double Block = -1;
        /// <summary>模糊度（blurdetect 均分，**越低越清晰**）</summary>
        public double Blur = -1;
        /// <summary>统一尺寸下的边缘强度（sobel 后 YAVG，**越高细节越多**，但块效应边界也算边缘）</summary>
        public double Edge = -1;
        /// <summary>原生尺寸下的边缘强度</summary>
        public double EdgeNative = -1;
        /// <summary>每像素比特（bits per pixel per frame），压缩强度的粗略标尺</summary>
        public double Bpp;
        /// <summary>统一到哪个尺寸算的（两个文件必须同尺寸，否则块效应/模糊度没法比）</summary>
        public int EvalW, EvalH;

        public double Mbps { get { return VideoBitrate / 1e6; } }
        public double Megapixels { get { return Width * (double)Height / 1e6; } }
    }

    /// <summary>无参考对比表的一行（UI 用 Grid 渲染，日志用文本拼）</summary>
    public sealed class VmafNoRefRow
    {
        public string Label = "";
        public string A = "";
        public string B = "";
        /// <summary>-1 = 参考侧更好；1 = 待测侧更好；0 = 差不多 / 不可比</summary>
        public int Better;
        /// <summary>这一项是「越大越好」还是「越小越好」（UI 上不加箭头，只用来排序说明）</summary>
        public string Note = "";
    }

    /// <summary>一次评估的完整结果。</summary>
    public sealed class VmafResult
    {
        public bool Ok;
        public string Error = "";
        public double Mean;
        public double Min;
        public double Max;
        public long FrameCount;
        public double ElapsedSec;
        public readonly List<VmafSegmentScore> Segments = new List<VmafSegmentScore>();
        /// <summary>逐帧分（所有精度档都收集，用于画时间轴曲线）</summary>
        public double[] FrameScores;
        /// <summary>与 <see cref="FrameScores"/> 一一对应的**时间**（秒，绝对值）。抽样档各段之间是断开的</summary>
        public double[] FrameTimes;
        /// <summary>这次评估覆盖的片长（秒），画时间轴用</summary>
        public double DurationSec;
        /// <summary>本次是否按帧序号直接配对（true = 两侧帧数一致，没做 fps 重采样）</summary>
        public bool PairedByIndex;
        /// <summary>
        /// 参考侧实际套的几何 vf（自动对齐后才有值，空 = 没套）。
        /// 成品被旋转/翻转时，参考侧不套同一段 vf 就是拿正向画面比倒着的画面。
        /// </summary>
        public string GeometryFilter = "";
        /// <summary>
        /// 学到的**起始时间差**（秒，正 = 待测比参考晚这么多）。
        /// <para>
        /// 🔴 R101：两个文件都从 0 秒开始逐帧配对，只要起点差一帧以上，每帧都错位 ——
        /// 用户实测「2.MOV 比 1.MOV 晚 0.10 秒」，对齐前 SSIM 0.858、对齐后 0.985。
        /// 0 = 没偏移（或没探测）。
        /// </para>
        /// </summary>
        public double TimeOffsetSec;
        /// <summary>色彩范围不一致时的说明（空 = 两边一致）</summary>
        public string RangeNote = "";
        /// <summary>
        /// 无法用 VMAF 互比（两个文件不是同一段内容）→ 已降级成无参考画质画像。
        /// 这时 <see cref="Mean"/> 无意义，看 <see cref="RefProfile"/> / <see cref="DisProfile"/>。
        /// </summary>
        public bool NoRefMode;
        /// <summary>无参考模式：参考侧画像</summary>
        public VmafNoRefProfile RefProfile;
        /// <summary>无参考模式：待测侧画像</summary>
        public VmafNoRefProfile DisProfile;
        /// <summary>无参考模式下的对比结论（多行纯文本，UI 直接显示）</summary>
        public string NoRefVerdict = "";
        /// <summary>无参考模式的并排表（UI 逐行渲染，保证列对齐）</summary>
        public readonly List<VmafNoRefRow> NoRefRows = new List<VmafNoRefRow>();
    }

    /// <summary>
    /// VMAF 画质评估（R93）。
    /// <para>
    /// VMAF 是**有参考**指标：源视频当基准，成品逐帧与它比，完全一致 = 100。
    /// 所以必须两个文件，单独一个文件算不出来（无参考模型要 Python + OpenCV，本项目零依赖）。
    /// </para>
    /// <para>
    /// 🔴 两个必踩的坑（实测得来）：
    /// ① **VFR 源必须先归一帧率**：按帧序号或原始 PTS 对齐都会崩（实测 300 帧里一堆 &lt;60）。
    ///    两侧统一 <c>fps=&lt;源帧率&gt;</c> 后均值 99.69、0 帧异常。
    /// ② **成品旋转过的话，参考侧必须套同一个 vf**：不套 PSNR 只有 10.9 dB。
    /// </para>
    /// <para>
    /// 🔴 R94 补的两个修正（用户报「标准档只有 68 分」查出来的）：
    /// ③ **帧率不能写死 30**：源多为 29.97（30000/1001），硬转 30 会让两侧各自丢帧、
    ///    丢的位置不同 → 整段错开。取源自己的 r_frame_rate。
    /// ④ **两侧时间戳会整片累计漂移**：重编码后同一内容的时间戳可能差到近一帧
    ///    （实测 31.9 秒差 31ms），同一个 <c>-ss</c> 起点在帧边界上会一边取到第 k 帧、
    ///    另一边取到 k-1，该段直接掉到 15~20 分（把 6 段平均成 68）。
    ///    现在成品侧起点按「漂移 × 时间比例」修正，并对离群段做 ±0.6 帧重试。
    /// </para>
    /// <para>
    /// 🔴 R95 推翻了上面 ③ 的做法（用户报「全片还是 65 分」查出来的）：
    /// ⑤ **两侧帧数一致时一律不许加 <c>fps=</c>**。同内容重编码的帧是一一对应的，
    /// cfr 重采样只会按各自的时间戳丢帧、丢的位置不同 —— 实测源标称 30000/1001
    /// 而实际平均 30.000、成品严格 29.97，32 秒的片子在**第 18 秒**整整错开一帧，
    /// 后半段从 98 掉到 15~20，均分 65。去掉 <c>fps=</c> 后同一片子 95.22。
    /// 只有帧数不同（VFR 源转 CFR）才重采样，那时才需要 ④ 的漂移修正。
    /// </para>
    /// </summary>
    public sealed class VmafService
    {
        private readonly FFmpegService _ffmpeg;
        private Process _proc;
        private volatile bool _cancelled;

        public VmafService(FFmpegService ffmpeg) { _ffmpeg = ffmpeg; }

        /// <summary>精度档表（顺序 = 下拉顺序）</summary>
        public static readonly VmafPrecisionProfile[] Precisions =
        {
            new VmafPrecisionProfile
            {
                Id = "turbo", Label = "极速（1 段 × 1 秒 · 720p）", Segments = 1, SegSeconds = 1.0, EvalShortSide = 720,
                Tip = "只抽一段、缩到 720p 算分。约 2 秒出结果，误差可达 ±5 分，只适合判断「有没有明显变糊」。"
            },
            new VmafPrecisionProfile
            {
                Id = "quick", Label = "快评（3 段 × 1 秒 · 1080p）", Segments = 3, SegSeconds = 1.0, EvalShortSide = 1080,
                Tip = "抽 3 段各 1 秒、缩到 1080p。约 4 秒出结果，误差约 ±2~3 分。日常够用。"
            },
            new VmafPrecisionProfile
            {
                Id = "standard", Label = "标准（6 段 × 2 秒 · 1080p）", Segments = 6, SegSeconds = 2.0, EvalShortSide = 1080,
                Tip = "抽 6 段各 2 秒、缩到 1080p 算分。误差约 ±1 分，会收集逐帧分用来画曲线。"
            },
            new VmafPrecisionProfile
            {
                Id = "full", Label = "全片（不抽样 · 1080p）", Segments = 0, SegSeconds = 0, EvalShortSide = 1080,
                Tip = "整片逐帧比对，结果最权威，但耗时约为片长的 2 倍（4K 源可能几分钟）。"
            }
        };

        public static VmafPrecisionProfile FindPrecision(string id)
        {
            if (!string.IsNullOrEmpty(id))
                foreach (var p in Precisions)
                    if (string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) return p;
            return Precisions[1];
        }

        /// <summary>中断正在跑的评估（杀 ffmpeg 进程树）。</summary>
        public void Cancel()
        {
            _cancelled = true;
            try { if (_proc != null && !_proc.HasExited) _proc.Kill(true); } catch { }
        }

        // ════════════════ 耗时估算 ════════════════

        /// <summary>
        /// 估算耗时（秒）。按实测标定（4K 源：1080p 算分 ≈ 1.7× 实时，原始 4K 算分 ≈ 2.4× 实时，
        /// 每段另有约 0.6 秒起停开销）。
        /// <para>
        /// 解码成本跟**源**分辨率走、VMAF 成本跟**算分尺寸**走，两者分开算 ——
        /// 只按算分尺寸折算会把 4K 源缩 1080p 的情况估便宜一半。
        /// </para>
        /// </summary>
        public static double EstimateSeconds(VmafPrecisionProfile p, double durationSec, int w, int h)
        {
            if (p == null || durationSec <= 0.1) return 0;

            int segments = p.Segments > 0 ? p.Segments : 1;
            double total = p.Segments > 0
                ? Math.Min(durationSec, p.Segments * p.SegSeconds)
                : durationSec;

            double srcPixels = Math.Max(1, (double)w * h);
            double evalPixels = srcPixels;
            if (p.EvalShortSide > 0)
            {
                int srcShort = Math.Max(1, Math.Min(w, h));
                double k = srcShort > p.EvalShortSide ? (double)p.EvalShortSide / srcShort : 1.0;
                evalPixels = srcPixels * k * k;
            }

            double srcFactor = Math.Sqrt(srcPixels / (2160.0 * 3840.0));
            double evalFactor = Math.Sqrt(evalPixels / (1920.0 * 1080.0));
            double perSec = 0.30 + 1.05 * srcFactor + 0.38 * evalFactor;

            return 0.6 * segments + total * perSec;
        }

        /// <summary>「约 4 秒 / 约 2 分 10 秒」这种人读文案</summary>
        public static string FormatDuration(double sec)
        {
            if (sec < 1) return "不到 1 秒";
            if (sec < 90) return "约 " + Math.Round(sec).ToString(CultureInfo.InvariantCulture) + " 秒";
            double m = sec / 60.0;
            return m < 10
                ? "约 " + m.ToString("0.0", CultureInfo.InvariantCulture) + " 分钟"
                : "约 " + Math.Round(m).ToString(CultureInfo.InvariantCulture) + " 分钟";
        }

        // ════════════════ 探测 ════════════════

        /// <summary>探测宽高（等比，失败返回 0×0）</summary>
        public void ProbeSize(string path, out int w, out int h)
        {
            w = h = 0;
            try
            {
                string output = _ffmpeg.RunFFProbe(
                    "-v error -select_streams v:0 -show_entries stream=width,height " +
                    "-of default=noprint_wrappers=1 \"" + path + "\"");
                if (string.IsNullOrEmpty(output)) return;
                foreach (var raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    int eq = raw.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = raw.Substring(0, eq).Trim();
                    string val = raw.Substring(eq + 1).Trim();
                    if (key == "width") int.TryParse(val, out w);
                    else if (key == "height") int.TryParse(val, out h);
                }
            }
            catch { }
        }

        public double ProbeDuration(string path)
        {
            try { return _ffmpeg.GetDurationSeconds(path); } catch { return 0; }
        }

        /// <summary>
        /// 视频轨帧数（读容器索引里的 <c>nb_frames</c>，不解码，毫秒级）。读不到返回 0。
        /// <para>
        /// 🔴 用途：判断两侧能不能**按帧序号直接配对**。同内容重编码的帧数一定相同，
        /// 这时绝对不能加 <c>fps=</c> 重采样（见 <see cref="Run"/> 里的说明）。
        /// </para>
        /// </summary>
        public long ProbeFrameCount(string path)
        {
            try
            {
                string output = _ffmpeg.RunFFProbe(
                    "-v error -select_streams v:0 -show_entries stream=nb_frames " +
                    "-of default=noprint_wrappers=1:nokey=1 \"" + path + "\"");
                long v;
                if (!string.IsNullOrWhiteSpace(output)
                    && long.TryParse(output.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v)
                    && v > 0)
                    return v;
            }
            catch { }
            return 0;
        }

        /// <summary>探测首帧时间戳（帧网格的起点，秒）</summary>
        public double ProbeStartTime(string path)        {
            try
            {
                string output = _ffmpeg.RunFFProbe(
                    "-v error -select_streams v:0 -show_entries stream=start_time " +
                    "-of default=noprint_wrappers=1:nokey=1 \"" + path + "\"");
                double v;
                if (!string.IsNullOrWhiteSpace(output)
                    && double.TryParse(output.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                    return v;
            }
            catch { }
            return 0;
        }

        /// <summary>
        /// 把取帧时间吸附到**参考侧帧的正中**。
        /// <para>
        /// 🔴 为什么要吸：<c>-ss</c> 取的是「第一个 pts ≥ 目标」的帧。目标时间如果正好压在
        /// 帧边界上（实测 30.934 秒正好是某帧的 pts），参考侧和成品侧会各取到相邻的一帧
        /// —— 差 0.8 毫秒就翻车，实测该段 VMAF 从 96 掉到 13。
        /// 吸到帧中心后两侧各有半个帧（±16ms）的容错，漂移修正只要估对 ±16ms 就稳。
        /// </para>
        /// </summary>
        public static double SnapToFrameCenter(double t, double startTime, double fps)
        {
            if (fps <= 1 || t <= 0) return t;
            double frame = 1.0 / fps;
            double phase = (t - startTime) % frame;
            if (phase < 0) phase += frame;
            return phase < frame / 2 ? t + (frame / 2 - phase) : t - (phase - frame / 2);
        }

        /// <summary>
        /// 探测帧率，返回可以直接拼给 <c>fps=</c> 的表达式（如 <c>30000/1001</c>）。
        /// <para>
        /// 🔴 只在**两侧帧数不同**时才用它重采样（见 <see cref="Run"/>）。
        /// 同帧数的情况绝不能拼 <c>fps=</c>：标称 r_frame_rate 和实际平均帧率常常对不上
        /// （实测源 r=30000/1001、avg=30.000），重采样会让两侧在中途错开一帧。
        /// </para>
        /// </summary>
        public string ProbeFpsExpr(string path, out double fps)
        {
            fps = 0;
            try
            {
                string output = _ffmpeg.RunFFProbe(
                    "-v error -select_streams v:0 -show_entries stream=r_frame_rate,avg_frame_rate " +
                    "-of default=noprint_wrappers=1 \"" + path + "\"");
                if (string.IsNullOrEmpty(output)) return "30";

                string r = null, avg = null;
                foreach (var raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    int eq = raw.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = raw.Substring(0, eq).Trim();
                    string val = raw.Substring(eq + 1).Trim();
                    if (key == "r_frame_rate") r = val;
                    else if (key == "avg_frame_rate") avg = val;
                }

                double v;
                if (TryParseRatio(r, out v) && v > 1 && v < 1000) { fps = v; return r; }
                if (TryParseRatio(avg, out v) && v > 1 && v < 1000)
                {
                    fps = v;
                    return v.ToString("0.###", CultureInfo.InvariantCulture);
                }
            }
            catch { }
            return "30";
        }

        // ════════════════ 时间对齐 / 无参考画像（R101）════════════════

        /// <summary>时间偏移探测结果</summary>
        public sealed class TimeOffsetProbe
        {
            /// <summary>起始时间差（秒，**正 = 第二个文件比第一个晚**这么多）</summary>
            public double Offset;
            /// <summary>最佳对齐处的平均指纹差（0~255 尺度，越小越像；同一段素材通常 &lt; 8）</summary>
            public double BestDist;
            /// <summary>完全不挪（0 偏移）时的平均指纹差</summary>
            public double ZeroDist;
            /// <summary>探测成功（读到了足够多的帧）</summary>
            public bool Ok;
            public string Error = "";
        }

        /// <summary>
        /// 用 16×16 灰度指纹 + 滑动互相关找两段素材的**起始时间差**。
        /// <para>
        /// 🔴 为什么必须做：VMAF 两边都从 0 秒开始逐帧配对，只要起点差一帧以上就**每帧错位**。
        /// 用户报的 1.MOV / 2.MOV 正好差 0.10 秒（30fps 的 3 帧）：对齐前 SSIM 0.858、
        /// 对齐后 0.985，VMAF 更不用说，整片直接掉到个位数。
        /// </para>
        /// <para>
        /// 指纹取 16×16 灰度、按 60Hz 重采样到统一时间网格，**两边帧率不同也能比**
        /// （用户那两个文件一个 30fps、一个 60fps）。只解码前 20 秒，全程在本机内存里算，
        /// 不落盘、不联网、不把画面交给任何外部服务。
        /// </para>
        /// </summary>
        public TimeOffsetProbe ProbeTimeOffset(string a, string b)
        {
            var r = new TimeOffsetProbe();
            const double gridHz = 60;        // 1/60 秒一格：够分辨 30fps 的相邻帧
            const double searchMax = 2.5;    // 最多找 ±2.5 秒
            const int maxSeconds = 20;

            try
            {
                double fpsA, fpsB;
                var ga = ReadThumbGrid(a, gridHz, maxSeconds, out fpsA);
                var gb = ReadThumbGrid(b, gridHz, maxSeconds, out fpsB);
                if (ga.Count < 10 || gb.Count < 10)
                {
                    r.Error = "可用指纹帧太少（" + ga.Count + " / " + gb.Count + "）";
                    return r;
                }

                // 模板取参考侧靠前但避开片头的一段（片头常有黑场/淡入，指纹没区分度）
                int win = (int)(Math.Min(2.0, ga.Count / gridHz / 3.0) * gridHz);
                if (win < 15) win = Math.Min(15, ga.Count);
                int w0 = Math.Min(Math.Max(0, ga.Count - win), (int)(ga.Count * 0.25));

                int maxShift = (int)(searchMax * gridHz);
                int bestShift = 0;
                double best = double.MaxValue, zero = double.MaxValue;
                int compared = 0;

                for (int shift = -maxShift; shift <= maxShift; shift++)
                {
                    double d = FingerprintDistance(ga, w0, win, gb, shift);
                    if (d < 0) continue;
                    compared++;
                    if (shift == 0) zero = d;
                    if (d < best) { best = d; bestShift = shift; }
                }

                if (compared < 5 || best == double.MaxValue)
                {
                    r.Error = "没有足够的重叠区间";
                    return r;
                }

                // 抛物线插值到亚格：60Hz 网格只有 16.7ms 精度，30fps 下不到半帧，
                // 不插值等于把「差半帧」当成了「对齐」。
                double peak = bestShift;
                if (bestShift > -maxShift && bestShift < maxShift)
                {
                    double dm = FingerprintDistance(ga, w0, win, gb, bestShift - 1);
                    double dp = FingerprintDistance(ga, w0, win, gb, bestShift + 1);
                    if (dm >= 0 && dp >= 0)
                    {
                        double denom = dm - 2 * best + dp;
                        if (Math.Abs(denom) > 1e-9) peak += 0.5 * (dm - dp) / denom;
                    }
                }

                r.Offset = peak / gridHz;
                r.BestDist = best;
                r.ZeroDist = zero == double.MaxValue ? best : zero;
                r.Ok = true;
                return r;
            }
            catch (Exception ex)
            {
                r.Error = ex.Message;
                return r;
            }
        }

        /// <summary>
        /// 「a 从 w0 起 win 格」与「b 从 w0+shift 起」的重叠区平均指纹差。
        /// <paramref name="shift"/> 是全局格偏移（正 = b 的内容更晚出现）。重叠不足返回 -1。
        /// </summary>
        private static double FingerprintDistance(List<float[]> a, int w0, int win,
                                                  List<float[]> b, int shift)
        {
            // a 的全局索引 i ∈ [w0, w0+win)，对应的 b 索引 = i + shift
            int iStart = Math.Max(w0, w0 - shift);
            int iEnd = Math.Min(w0 + win, w0 - shift + b.Count);
            int overlap = iEnd - iStart;
            if (overlap < Math.Max(6, win / 4)) return -1;

            double sum = 0;
            int dim = a[0].Length;
            for (int i = iStart; i < iEnd; i++)
            {
                float[] fa = a[i];
                float[] fb = b[i + shift];
                double s = 0;
                for (int k = 0; k < dim; k++) s += Math.Abs(fa[k] - fb[k]);
                sum += s / dim;
            }
            return sum / overlap;
        }

        /// <summary>
        /// 解码前 <paramref name="maxSeconds"/> 秒，缩成 16×16 灰度当「指纹」，
        /// 再按 <paramref name="gridHz"/> 重采样到统一时间网格。
        /// 每帧先 z-score（减均值、除标准差）：两边整体亮度/对比度不同也能对上。
        /// </summary>
        private List<float[]> ReadThumbGrid(string path, double gridHz, int maxSeconds, out double fps)
        {
            fps = 30;
            var raw = new List<float[]>();

            // 帧率优先用「总帧数 / 时长」反推：标称 r_frame_rate 和实际平均帧率经常对不上
            long nf = ProbeFrameCount(path);
            double durAll = ProbeDuration(path);
            if (nf > 0 && durAll > 0.1) fps = nf / durAll;
            else { double f; ProbeFpsExpr(path, out f); if (f > 1) fps = f; }
            if (fps <= 1 || fps > 1000) fps = 30;

            string args = "-hide_banner -nostdin -v error -t " + maxSeconds.ToString(CultureInfo.InvariantCulture)
                        + " -i \"" + path + "\" -vf \"scale=16:16:flags=area,format=gray\""
                        + " -fps_mode passthrough -f rawvideo -pix_fmt gray -";

            var psi = new ProcessStartInfo
            {
                FileName = _ffmpeg.FFmpegPath,
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            var p = new Process { StartInfo = psi };
            try
            {
                p.Start();
                // 🔴 stderr 必须抽干，否则 4K 源解码报错写满管道会死锁
                p.ErrorDataReceived += (o, e) => { };
                p.BeginErrorReadLine();

                const int pix = 16 * 16;
                var buf = new byte[pix];
                var stream = p.StandardOutput.BaseStream;
                while (true)
                {
                    int got = 0;
                    while (got < pix)
                    {
                        int n = stream.Read(buf, got, pix - got);
                        if (n <= 0) break;
                        got += n;
                    }
                    if (got < pix) break;

                    var f = new float[pix];
                    double mean = 0;
                    for (int k = 0; k < pix; k++) { f[k] = buf[k]; mean += buf[k]; }
                    mean /= pix;
                    double vsum = 0;
                    for (int k = 0; k < pix; k++) { double d = f[k] - mean; vsum += d * d; }
                    double sd = Math.Sqrt(vsum / pix);
                    if (sd < 1e-3) sd = 1e-3;      // 纯色帧：别把量化噪声放大成签名
                    for (int k = 0; k < pix; k++) f[k] = (float)((f[k] - mean) / sd);
                    raw.Add(f);
                }

                p.WaitForExit();
            }
            catch { }
            finally
            {
                try { if (!p.HasExited) p.Kill(true); } catch { }
                try { p.Dispose(); } catch { }
            }

            if (raw.Count == 0) return raw;

            double dur = raw.Count / fps;
            int n2 = Math.Max(1, (int)(dur * gridHz));
            var grid = new List<float[]>(n2);
            for (int i = 0; i < n2; i++)
            {
                int idx = (int)Math.Round(i / gridHz * fps);
                if (idx < 0) idx = 0;
                if (idx >= raw.Count) idx = raw.Count - 1;
                grid.Add(raw[idx]);
            }
            return grid;
        }

        /// <summary>
        /// 算**无参考画质画像**：不依赖原版，只看这个文件自身能测出来的东西。
        /// 全部本机 ffmpeg 计算，不联网、帧不外传。
        /// </summary>
        public VmafNoRefProfile AnalyzeNoRef(string path, int evalShortSide, Action<string> log)
        {
            var p = new VmafNoRefProfile { Path = path, Name = Path.GetFileName(path) };
            try
            {
                ProbeSize(path, out p.Width, out p.Height);
                p.Duration = ProbeDuration(path);
                try { p.Bytes = new FileInfo(path).Length; } catch { }
                ProbeCodecInfo(path, p);
                if (p.Width <= 0 || p.Height <= 0)
                {
                    p.Error = "读不出分辨率";
                    return p;
                }

                // 统一尺寸：短边对齐到评估档（原生更小就不放大）
                int shortSide = Math.Min(p.Width, p.Height);
                int w = p.Width, h = p.Height;
                if (evalShortSide > 0 && shortSide > evalShortSide)
                {
                    double k = (double)evalShortSide / shortSide;
                    w = (int)Math.Round(p.Width * k);
                    h = (int)Math.Round(p.Height * k);
                }
                w = Math.Max(2, w / 2 * 2);
                h = Math.Max(2, h / 2 * 2);
                p.EvalW = w; p.EvalH = h;

                string scale = "scale=" + w + ":" + h + ":flags=bicubic,setsar=1,format=yuv420p";

                // 🔴 只取 1.5 秒样本：4K 源解码 3 秒就要好几秒，两个文件叠起来能到一分钟
                //    （实测 2160×3820 那两个文件取 3 秒样本跑完 58 秒，用户等不起）。
                //    1.5 秒 × 30fps = 45 帧，块效应/模糊度的帧间波动已经够平均掉了。
                const double sample = 1.5;

                var a = new Dictionary<string, double>();
                string err;
                if (RunMetadataAverages(path, scale + ",blockdetect,blurdetect", sample,
                                        new[] { "lavfi.block", "lavfi.blur" }, out a, out err))
                {
                    if (a.ContainsKey("lavfi.block")) p.Block = a["lavfi.block"];
                    if (a.ContainsKey("lavfi.blur")) p.Blur = a["lavfi.blur"];
                }

                // 原生尺寸的边缘强度**不在这里算**：只有「分辨率差 1.5 倍以上」时才需要它
                // 判断真假 4K，算在 BuildNoRefVerdict 里按需做一次。
                p.Edge = EdgeStrength(path, scale, sample);

                // 视频轨码率：容器总码率减音频太麻烦，直接取流级；没有就按文件大小估
                if (p.VideoBitrate <= 0 && p.Bytes > 0 && p.Duration > 0.1)
                    p.VideoBitrate = (long)(p.Bytes * 8 / p.Duration);
                if (p.VideoBitrate > 0 && p.Width > 0 && p.Height > 0 && p.Fps > 0)
                    p.Bpp = p.VideoBitrate / (p.Width * (double)p.Height * p.Fps);

                log?.Invoke("　　　　　画像 " + p.Name + "：" + p.Width + "×" + p.Height
                          + " · " + p.Fps.ToString("0.##", CultureInfo.InvariantCulture) + "fps"
                          + " · " + p.Mbps.ToString("0.0", CultureInfo.InvariantCulture) + " Mbps"
                          + " · bpp " + p.Bpp.ToString("0.000", CultureInfo.InvariantCulture)
                          + "\r\n");
            }
            catch (Exception ex)
            {
                p.Error = ex.Message;
            }
            return p;
        }

        /// <summary>
        /// 是否 full range（pc）。<c>yuvj*</c> 是「JPEG 范围」的老写法，等价于 color_range=pc。
        /// </summary>
        public bool ProbeFullRange(string path)
        {
            try
            {
                string output = _ffmpeg.RunFFProbe(
                    "-v error -select_streams v:0 -show_entries stream=pix_fmt,color_range "
                    + "-of default=noprint_wrappers=1 \"" + path + "\"");
                if (string.IsNullOrEmpty(output)) return false;
                string pix = "", range = "";
                foreach (var raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    int eq = raw.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = raw.Substring(0, eq).Trim();
                    string val = raw.Substring(eq + 1).Trim();
                    if (key == "pix_fmt") pix = val;
                    else if (key == "color_range") range = val;
                }
                return range.Equals("pc", StringComparison.OrdinalIgnoreCase)
                    || pix.StartsWith("yuvj", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// <summary>ffprobe 读编码 / 码率 / 色彩范围 / 帧率到画像里</summary>
        private void ProbeCodecInfo(string path, VmafNoRefProfile p)
        {
            try
            {
                string output = _ffmpeg.RunFFProbe(
                    "-v error -select_streams v:0 -show_entries stream=codec_name,pix_fmt,color_range,bit_rate,avg_frame_rate "
                    + "-of default=noprint_wrappers=1 \"" + path + "\"");
                if (string.IsNullOrEmpty(output)) return;

                string pix = "", range = "";
                foreach (var raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    int eq = raw.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = raw.Substring(0, eq).Trim();
                    string val = raw.Substring(eq + 1).Trim();
                    if (key == "codec_name") p.Codec = val;
                    else if (key == "pix_fmt") pix = val;
                    else if (key == "color_range") range = val;
                    else if (key == "bit_rate")
                    {
                        long b;
                        if (long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out b) && b > 0)
                            p.VideoBitrate = b;
                    }
                    else if (key == "avg_frame_rate" && p.Fps <= 0)
                    {
                        double v;
                        if (TryParseRatio(val, out v) && v > 1) p.Fps = v;
                    }
                }
                // yuvj* 是「JPEG 范围」的老写法，等价于 color_range=pc
                p.FullRange = range.Equals("pc", StringComparison.OrdinalIgnoreCase)
                           || (!string.IsNullOrEmpty(pix) && pix.StartsWith("yuvj", StringComparison.OrdinalIgnoreCase));
            }
            catch { }
        }

        /// <summary>sobel 边缘强度均值（0~255 尺度）。<paramref name="seconds"/> 秒样本，够判断细节水平</summary>
        private double EdgeStrength(string path, string preFilter, double seconds)
        {
            var a = new Dictionary<string, double>();
            string err;
            if (!RunMetadataAverages(path, preFilter + ",format=gray,sobel,signalstats", seconds,
                                     new[] { "lavfi.signalstats.YAVG" }, out a, out err))
                return -1;
            double v;
            return a.TryGetValue("lavfi.signalstats.YAVG", out v) ? v : -1;
        }

        /// <summary>
        /// 跑一次 ffmpeg，把 <c>metadata=mode=print</c> 里指定的若干 key 求均值。
        /// 只解码前 <paramref name="seconds"/> 秒，避免长片把时间耗在统计上。
        /// </summary>
        private bool RunMetadataAverages(string path, string vf, double seconds,
                                         string[] keys, out Dictionary<string, double> avg, out string err)
        {
            avg = new Dictionary<string, double>();
            err = "";
            string filter = vf + ",metadata=mode=print:file=-";
            string args = "-hide_banner -nostdin -v error -t " + seconds.ToString("0.###", CultureInfo.InvariantCulture)
                        + " -i \"" + path + "\" -vf \"" + filter + "\" -f null -";

            var psi = new ProcessStartInfo
            {
                FileName = _ffmpeg.FFmpegPath,
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            var sums = new Dictionary<string, double>();
            var counts = new Dictionary<string, int>();
            var p = new Process { StartInfo = psi };
            try
            {
                p.Start();
                var sb = new StringBuilder();
                p.ErrorDataReceived += (o, e) => { if (e.Data != null) sb.AppendLine(e.Data); };
                p.BeginErrorReadLine();

                string line;
                while ((line = p.StandardOutput.ReadLine()) != null)
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    if (Array.IndexOf(keys, key) < 0) continue;

                    double v;
                    if (!double.TryParse(line.Substring(eq + 1).Trim(), NumberStyles.Float,
                                         CultureInfo.InvariantCulture, out v)) continue;
                    double s; int c;
                    sums.TryGetValue(key, out s);
                    counts.TryGetValue(key, out c);
                    sums[key] = s + v;
                    counts[key] = c + 1;
                }

                p.WaitForExit();
                err = sb.ToString();
            }
            catch (Exception ex)
            {
                err = ex.Message;
                try { if (!p.HasExited) p.Kill(true); } catch { }
                return false;
            }
            finally
            {
                try { p.Dispose(); } catch { }
            }

            foreach (var kv in sums)
                avg[kv.Key] = kv.Value / Math.Max(1, counts[kv.Key]);
            return avg.Count > 0;
        }

        private static bool TryParseRatio(string s, out double v)
        {
            v = 0;
            if (string.IsNullOrEmpty(s)) return false;
            int slash = s.IndexOf('/');
            if (slash > 0)
            {
                double a, b;
                if (!double.TryParse(s.Substring(0, slash), NumberStyles.Float, CultureInfo.InvariantCulture, out a)) return false;
                if (!double.TryParse(s.Substring(slash + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out b)) return false;
                if (b <= 0 || a <= 0) return false;
                v = a / b;
                return true;
            }
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) && v > 0;
        }

        // ════════════════ 主流程 ════════════════

        /// <summary>
        /// 跑一次评估（阻塞，调用方放后台线程）。
        /// </summary>
        /// <param name="reference">参考（源视频）</param>
        /// <param name="distorted">待测（成品）</param>
        /// <param name="precision">精度档</param>
        /// <param name="referenceFilter">参考侧额外 vf（成品旋转过时用来对齐，可为 null）</param>
        /// <param name="progress">(已完成段数, 总段数, 文字)</param>
        /// <param name="log">写进「执行日志」的一行文案（可空）</param>
        /// <param name="forceNoRef">
        /// true = 用户明确选了「非同源对比」，直接走无参考画质画像，不算 VMAF 分。
        /// false = 自动：先按同源对齐，实在对不上（所有段都低于 45 分）再自动降级。
        /// </param>
        public VmafResult Run(string reference, string distorted, VmafPrecisionProfile precision,
                              string referenceFilter, Action<int, int, string> progress,
                              Action<string> log = null, bool forceNoRef = false)
        {
            var result = new VmafResult();
            _cancelled = false;
            _timeOffset = 0;
            var sw = Stopwatch.StartNew();

            if (string.IsNullOrEmpty(reference) || !File.Exists(reference))
            { result.Error = "参考视频不存在"; return result; }
            if (string.IsNullOrEmpty(distorted) || !File.Exists(distorted))
            { result.Error = "待测视频不存在"; return result; }

            int rw, rh, dw, dh;
            ProbeSize(reference, out rw, out rh);
            ProbeSize(distorted, out dw, out dh);
            if (rw <= 0 || rh <= 0) { result.Error = "读不出参考视频的分辨率"; return result; }

            double durRef = ProbeDuration(reference);
            double durDis = ProbeDuration(distorted);
            double dur = Math.Min(durRef, durDis);
            if (dur <= 0.1) { result.Error = "读不出视频时长"; return result; }

            // 🔴 R101：色彩范围不一致会让整片偏亮/偏暗，VMAF 直接掉一大截。
            //    用户的 1.MOV 是 yuv420p + tv，2.MOV 是 yuvj420p + **pc（full）**，
            //    可两边都标着 bt709 —— 不统一就等于拿「拉伸过的对比度」去比。
            //    统一成 tv：full 的那一侧在 scale 里带 in_range=pc:out_range=tv。
            _refRangeArg = ProbeFullRange(reference) ? ":in_range=pc:out_range=tv" : "";
            _disRangeArg = ProbeFullRange(distorted) ? ":in_range=pc:out_range=tv" : "";
            if (_refRangeArg != _disRangeArg)
                result.RangeNote = _refRangeArg.Length > 0
                    ? "参考侧是 full range（pc），已统一成 tv range 再比"
                    : "待测侧是 full range（pc），已统一成 tv range 再比";

            // 用户明确选了「非同源对比」：直接出画像。VMAF 在这里算了也没意义，
            // 两个文件内容不同，分数只会在个位数附近乱跳。
            if (forceNoRef)
            {
                FillNoRefResult(result, reference, distorted, precision, log);
                result.Ok = !_cancelled;
                result.ElapsedSec = sw.Elapsed.TotalSeconds;
                progress?.Invoke(1, 1, "完成");
                return result;
            }

            double refFps;
            string fpsExpr = ProbeFpsExpr(reference, out refFps);

            // 🔴 R95：两侧帧数一致就**按帧序号直接配对**，一律不做 fps 重采样。
            //    理由（实测，用户报「全片只有 65 分」）：源标称 30000/1001，实际平均 30.000；
            //    成品是严格 29.97。给两侧都套 fps=30000/1001，fps 滤镜会各自按自己的时间戳
            //    丢帧，丢的位置不同 —— 32 秒的片子在第 18 秒就整整错开一帧，后半段全废
            //    （分数从 98 掉到 15~20，均分成 65）。去掉 fps= 后同一片子得 95.22。
            //    帧数不同（VFR 源转 CFR）时才需要重采样，那种情况照旧归一。
            long refFrames = ProbeFrameCount(reference);
            long disFrames = ProbeFrameCount(distorted);
            bool framesKnown = refFrames > 0 && disFrames > 0;
            // 🔴 读不出帧数（mkv / ts 常见）也走「按帧序号配对」：重采样的坏处是**灾难性**的
            //    （整片后半段全错），而帧数真不一样时按序号配对的坏处只是**渐变**的
            //    —— 曲线会一路往下掉，用户一眼能看出来。
            bool pairByIndex = !framesKnown || Math.Abs(refFrames - disFrames) <= 1;

            // 评估尺寸：按**短边**缩（宽高都取偶数，yuv420p 要求）。
            // 🔴 R98：基准是**成品**的宽高，不是参考的 —— 成品就是参考加了旋转/翻转的版本，
            //    参考侧套 transpose 之后宽高互换，按参考原尺寸 scale 会把画面拉伸成另一个形状。
            //    两侧同向时两者完全等价（dw==rw、dh==rh）。
            int baseW = dw > 0 ? dw : rw;
            int baseH = dh > 0 ? dh : rh;
            int evalW = baseW, evalH = baseH;
            if (precision.EvalShortSide > 0)
            {
                int srcShort = Math.Max(1, Math.Min(baseW, baseH));
                if (srcShort > precision.EvalShortSide)
                {
                    double k = (double)precision.EvalShortSide / srcShort;
                    evalW = (int)Math.Round(baseW * k);
                    evalH = (int)Math.Round(baseH * k);
                }
            }
            evalW = Math.Max(2, evalW / 2 * 2);
            evalH = Math.Max(2, evalH / 2 * 2);

            int segments = precision.Segments > 0 ? precision.Segments : 1;
            double segLen = precision.Segments > 0 ? Math.Min(precision.SegSeconds, dur) : dur;
            // 抽样起点：等分整片，最后一段贴到片尾（短视频会自动退化成一段）
            double span = Math.Max(0, dur - segLen);
            bool wholeFilm = precision.Segments == 0;
            bool resample = !pairByIndex;

            string refVf = string.IsNullOrEmpty(referenceFilter) ? "" : (referenceFilter.TrimEnd(',') + ",");

            log?.Invoke("画质评估：参考 " + Path.GetFileName(reference) + "（" + rw + "×" + rh + " · "
                      + fpsExpr + "fps · " + durRef.ToString("0.00", CultureInfo.InvariantCulture) + " 秒"
                      + (refFrames > 0 ? " · " + refFrames + " 帧" : "") + "）"
                      + "\r\n　　　　　待测 " + Path.GetFileName(distorted) + "（" + dw + "×" + dh + " · "
                      + durDis.ToString("0.00", CultureInfo.InvariantCulture) + " 秒"
                      + (disFrames > 0 ? " · " + disFrames + " 帧" : "") + "）"
                      + "\r\n　　　　　精度 " + precision.Label + "，算分尺寸 " + evalW + "×" + evalH
                      + (wholeFilm
                            ? "，全片逐帧（" + dur.ToString("0.##", CultureInfo.InvariantCulture) + " 秒）"
                            : "，共 " + segments + " 段 × " + segLen.ToString("0.##", CultureInfo.InvariantCulture) + " 秒")
                      + "\r\n　　　　　对齐 " + AlignText(pairByIndex, refFrames, disFrames)
                      + (string.IsNullOrEmpty(refVf)
                            ? ""
                            : "\r\n　　　　　几何 参考侧套 " + refVf.TrimEnd(',') + "（对齐成品的旋转/翻转）")
                      + "\r\n");
            // 🔴 每条日志都以 \r\n 收尾：AppendLog(…, withHeader:false) 是**原样拼接**，
            //    不带换行的话「第 N 段」会全挤在上一行尾巴上（--vmaftest 走 AppendLine 看不出来）。

            // 🔴 两侧时间戳会**整片累计漂移**（同一内容重编码后 CFR/VFR 处理不同）：
            //    实测一个 31.9 秒的 4K 片，成品比源晚 30ms ≈ 0.92 帧。用同一个 -ss 起点取帧，
            //    在帧边界上会一边取到第 k 帧、另一边取到 k-1 → 该段 VMAF 直接掉到 13~20 分。
            //    两层修正：① 起点吸附到参考侧帧正中（±半帧容错）② 成品侧按漂移比例后移。
            //    🔴 按帧序号配对时同样要修正：同一个内容帧在两侧的**时间**不同
            //    （源 1/30 秒一帧、成品 1/29.97 秒一帧），所以「同一个 -ss 时间」
            //    并不等于「同一帧」。实测第 4 段（17.97 秒）不修正就差了整整一帧，
            //    该段从 97.9 掉到 10.1。
            _refFps = refFps;
            _refStart = ProbeStartTime(reference);
            _driftPerSec = durRef > 0.05 ? (durDis - durRef) / durRef : 0;
            _driftCap = refFps > 1 ? 1.5 / refFps : 0.05;
            result.PairedByIndex = !resample;
            result.GeometryFilter = refVf.TrimEnd(',');

            var segs = new List<VmafSegmentScore>();
            var framePool = new List<List<double>>();

            bool geoProbed = false, timeProbed = false;
            int i = 0;
            while (i < segments)
            {
                if (_cancelled) { result.Error = "已中断"; break; }
                progress?.Invoke(i, segments, wholeFilm
                    ? "全片比对中"
                    : "第 " + (i + 1) + " / " + segments + " 段");

                double raw = segments == 1 ? 0 : span * i / (segments - 1.0);
                double start = SnapToFrameCenter(raw, _refStart, _refFps);
                segs.Add(ScoreSegment(i, start, DisStartFor(start, 0), segLen,
                                      reference, distorted, evalW, evalH, refVf,
                                      resample ? fpsExpr : null, framePool));

                // ── R101 起始时间差自动对齐（先于几何）──
                // 两个文件不是同一次导出的（不同渠道各压过），起点常常差几十毫秒到几秒。
                // 只要差一帧以上，**每一帧都错位**，分数会掉到个位数 —— 那看起来跟
                // 「画质崩了」一模一样，但其实是没对齐。用户报的 1.MOV/2.MOV 就差 0.10 秒。
                if (i == 0 && !timeProbed && segs[0].Frames > 0 && segs[0].Mean < GeoProbeTrigger)
                {
                    timeProbed = true;
                    progress?.Invoke(0, segments, "正在探测起始时间差");
                    var tp = ProbeTimeOffset(reference, distorted);
                    // 只在「挪一下明显更对得上」时才采纳：BestDist 要显著小于 0 偏移时的差，
                    // 否则就是两段不同内容，乱挪只会更差。
                    double frame = _refFps > 1 ? 1.0 / _refFps : 1.0 / 30;
                    bool adopted = tp.Ok
                                && Math.Abs(tp.Offset) > 0.45 * frame
                                && tp.BestDist < tp.ZeroDist * 0.85;
                    log?.Invoke("　　　　　时间差 探测：最佳偏移 "
                              + (tp.Ok ? tp.Offset.ToString("+0.000;-0.000;0.000", CultureInfo.InvariantCulture) + " 秒" : "失败")
                              + (tp.Ok ? "（指纹差 " + tp.BestDist.ToString("0.00", CultureInfo.InvariantCulture)
                                       + " vs 不对齐 " + tp.ZeroDist.ToString("0.00", CultureInfo.InvariantCulture) + "）" : "：" + tp.Error)
                              + (adopted ? " → 采纳，重新比对" : " → 不采纳")
                              + "\r\n");
                    if (adopted)
                    {
                        _timeOffset = tp.Offset;
                        result.TimeOffsetSec = tp.Offset;
                        segs.Clear();
                        framePool.Clear();
                        progress?.Invoke(0, segments, "时间对齐后重新比对");
                        continue;       // i 不变：换个起点从头重跑
                    }
                }

                // ── R98 几何自动对齐 ──
                // 成品被旋转/翻转时，参考侧不套同一段 vf 就是拿正向画面比倒着的画面：
                // 用户实测 180° 的成品全片 2.6 分。以前只有「一键带入」会带这个 vf，
                // 手选文件时必崩。这里按**实测**判：首段分数异常低就用 1 秒探针把
                // 候选变换各试一遍，最高分明显更好才采纳，然后整轮重跑。
                if (i == 0 && !geoProbed && segs[0].Frames > 0 && segs[0].Mean < GeoProbeTrigger)
                {
                    geoProbed = true;
                    string adopted = ProbeGeometry(reference, distorted, start, refVf, evalW, evalH, log);
                    if (adopted != null)
                    {
                        refVf = adopted;
                        result.GeometryFilter = refVf.TrimEnd(',');
                        segs.Clear();
                        framePool.Clear();
                        progress?.Invoke(0, segments, "几何对齐后重新比对");
                        continue;       // i 不变：换个几何从头重跑
                    }
                }
                i++;
            }

            // ── R101 自动降级：对齐、几何都试过还是全线低分 → 这不是同一段内容 ──
            //    强行给个 VMAF 分只会误导（两个不同视频互比永远是 5~20 分），
            //    改成给「各自的无参考画质画像」，由用户自己判断谁更好。
            double bestSeg = segs.Where(s => s.Frames > 0 && string.IsNullOrEmpty(s.Error))
                                 .Select(s => s.Mean).DefaultIfEmpty(0).Max();
            if (!_cancelled && bestSeg < GeoProbeTrigger)
            {
                log?.Invoke("　　　　　判定：对齐后最高分只有 " + bestSeg.ToString("0.0", CultureInfo.InvariantCulture)
                          + " 分 → 两个文件不是同一段内容，改用无参考画质画像\r\n");
                FillNoRefResult(result, reference, distorted, precision, log);
                result.Ok = true;
                result.ElapsedSec = sw.Elapsed.TotalSeconds;
                progress?.Invoke(1, 1, "完成");
                return result;
            }

            // ── 错位自愈：某段分数远低于其它段，基本就是起始帧差了一帧 ──
            //    判据用**最高分**而不是中位数：坏段多的时候中位数自己就被拖低了（踩过）。
            //    全片只有一段，没有「其它段」可参照，跳过。
            if (!wholeFilm)
                TryFixMisalignedSegments(segs, framePool, reference, distorted,
                                         evalW, evalH, refVf, resample ? fpsExpr : null);

            // 错位自愈跑完再统一打印，日志里只有最终分数（用户不该看到中间那个 10 分）
            foreach (var seg in segs) LogSegment(seg, wholeFilm, log);

            double sum = 0, min = double.MaxValue, max = double.MinValue;
            long frames = 0;
            var allFrames = new List<double>();
            var allTimes = new List<double>();

            for (int si = 0; si < segs.Count; si++)
            {
                var seg = segs[si];
                result.Segments.Add(seg);
                // 单段失败不当整次失败：能出几段算几段，全失败才算失败
                if (!string.IsNullOrEmpty(seg.Error)) continue;
                if (seg.Frames <= 0) continue;

                sum += seg.Mean * seg.Frames;
                frames += seg.Frames;
                if (seg.Mean < min) min = seg.Mean;
                if (seg.Mean > max) max = seg.Mean;
                if (si < framePool.Count && framePool[si] != null)
                {
                    allFrames.AddRange(framePool[si]);
                    // 逐帧时间：段内按帧序号均分该段的时长（不依赖帧率，段与段之间留真空隙）
                    double step = seg.Frames > 1 ? seg.Seconds / (seg.Frames - 1) : 0;
                    for (int k = 0; k < seg.Frames; k++)
                        allTimes.Add(seg.StartSec + k * step);
                }
            }

            result.FrameCount = frames;
            result.DurationSec = dur;
            if (frames <= 0)
            {
                if (string.IsNullOrEmpty(result.Error))
                    result.Error = "没能算出分数（检查 ffmpeg 是否带 libvmaf）";
                result.ElapsedSec = sw.Elapsed.TotalSeconds;
                log?.Invoke("画质评估失败：" + result.Error + "\r\n");
                return result;
            }

            result.Mean = sum / frames;
            result.Min = min;
            result.Max = max;
            result.FrameScores = allFrames.ToArray();
            result.FrameTimes = allTimes.ToArray();
            result.Ok = !_cancelled;
            if (_cancelled) result.Error = "已中断";
            result.ElapsedSec = sw.Elapsed.TotalSeconds;
            progress?.Invoke(Math.Min(segments, result.Segments.Count), segments, "完成");

            log?.Invoke("画质评估完成：均分 " + result.Mean.ToString("0.0", CultureInfo.InvariantCulture)
                      + " · 最低段 " + result.Min.ToString("0.0", CultureInfo.InvariantCulture)
                      + " · 最高段 " + result.Max.ToString("0.0", CultureInfo.InvariantCulture)
                      + " · " + result.FrameCount + " 帧 · 用时 "
                      + result.ElapsedSec.ToString("0.0", CultureInfo.InvariantCulture) + " 秒\r\n");
            return result;
        }

        /// <summary>本轮评估的对齐参数（同一次 Run 内复用，Run 本身不可重入）</summary>
        private double _refFps, _refStart, _driftPerSec, _driftCap;

        /// <summary>
        /// 两段素材的**起始时间差**（秒，正 = 待测比参考晚）。R101 新增：
        /// 两边都从 0 秒配对时，起点差一帧以上就每帧错位。
        /// </summary>
        private double _timeOffset;

        /// <summary>
        /// 拼在 <c>scale=W:H:flags=bicubic</c> 后面的色彩范围转换参数（空 = 不用转）。
        /// 两侧 range 不同时必须转，否则整片亮度和对比度都是歪的。
        /// </summary>
        private string _refRangeArg = "", _disRangeArg = "";

        /// <summary>首段低于这个分数就怀疑「成品转过、参考没转」（正常重编码 90+）</summary>
        private const double GeoProbeTrigger = 45;

        /// <summary>候选几何（参考侧 vf）。前四个不改宽高，最后两个是 90° 转置</summary>
        private static readonly string[] GeoTransforms =
        {
            "", "hflip", "vflip", "hflip,vflip", "transpose=1", "transpose=2"
        };

        private static string GeoLabel(string vf)
        {
            switch (vf)
            {
                case "": return "原样";
                case "hflip": return "水平翻转";
                case "vflip": return "垂直翻转";
                case "hflip,vflip": return "旋转 180°";
                case "transpose=1": return "顺时针 90°";
                case "transpose=2": return "逆时针 90°";
                default: return vf;
            }
        }

        /// <summary>
        /// 几何自动对齐（R98）。首段分数异常低时，把候选变换在**同一段 1 秒、短边 360**
        /// 上各跑一遍，选出明显更好的那个。
        /// <para>
        /// 探针规格与精度档无关（成本恒定为几百毫秒一次），只用来判断「哪一边是正的」，
        /// 分数本身不参与最终结果。返回采纳的 vf 片段（带尾逗号；<c>""</c> = 明确不套），
        /// 不采纳返回 <c>null</c>。
        /// </para>
        /// </summary>
        private string ProbeGeometry(string reference, string distorted, double start, string current,
                                     int evalW, int evalH, Action<string> log)
        {
            int pw = evalW, ph = evalH;
            int shortSide = Math.Max(1, Math.Min(evalW, evalH));
            if (shortSide > 360)
            {
                double k = 360.0 / shortSide;
                pw = (int)Math.Round(evalW * k);
                ph = (int)Math.Round(evalH * k);
            }
            pw = Math.Max(2, pw / 2 * 2);
            ph = Math.Max(2, ph / 2 * 2);

            const double len = 1.0;
            double dis0 = DisStartFor(start, 0);
            string cur = (current ?? "").TrimEnd(',');

            var cands = new List<string>();
            if (cur.Length > 0) cands.Add(cur);
            foreach (string vf in GeoTransforms)
            {
                bool dup = false;
                foreach (string c in cands)
                    if (string.Equals(c, vf, StringComparison.OrdinalIgnoreCase)) { dup = true; break; }
                if (!dup) cands.Add(vf);
            }

            var detail = new List<string>();
            string bestVf = null;
            double best = double.MinValue, curScore = double.NaN;

            foreach (string vf in cands)
            {
                if (_cancelled) return null;

                var seg = new VmafSegmentScore { Index = 0, StartSec = start, Seconds = len };
                var frames = new List<double>();
                string err = RunSegment(reference, distorted, start, dis0, len, pw, ph,
                                        string.IsNullOrEmpty(vf) ? "" : vf + ",", null, frames, seg);

                bool ok = string.IsNullOrEmpty(err) && seg.Frames > 0;
                double mean = ok ? seg.Mean : double.NaN;
                detail.Add(GeoLabel(vf) + " " + (ok ? mean.ToString("0.0", CultureInfo.InvariantCulture) : "--"));

                if (string.Equals(vf, cur, StringComparison.OrdinalIgnoreCase)) curScore = mean;
                if (ok && mean > best) { best = mean; bestVf = vf; }
            }

            if (bestVf == null) return null;
            if (string.Equals(bestVf, cur, StringComparison.OrdinalIgnoreCase)) return null;

            // 当前那一项失败（NaN）当 0 处理：只要有个能跑出分的变换，就比现在强
            double baseline = double.IsNaN(curScore) ? 0 : curScore;
            if (best < baseline + 15) return null;

            log?.Invoke("　　　　　几何 首段只有 " + baseline.ToString("0.0", CultureInfo.InvariantCulture)
                      + " 分 → 自动试对齐：" + string.Join(" / ", detail)
                      + " → 采用 " + GeoLabel(bestVf)
                      + "（参考侧套 " + (string.IsNullOrEmpty(bestVf) ? "无" : bestVf) + "）\r\n");

            return string.IsNullOrEmpty(bestVf) ? "" : bestVf + ",";
        }

        /// <summary>「对齐方式」那行日志的文案</summary>
        private static string AlignText(bool pairByIndex, long rf, long df)
        {
            if (pairByIndex && rf > 0 && df > 0)
                return "两侧帧数一致（" + rf + " / " + df + "）→ 按帧序号直接配对，不做帧率重采样";
            if (pairByIndex)
                return "读不出帧数（容器没写 nb_frames）→ 按帧序号配对；若曲线一路下滑，说明两侧帧数其实不齐";
            return "两侧帧数不同（" + rf + " / " + df + "）→ 按参考帧率重采样后配对（丢帧处可能错位，看曲线）";
        }

        /// <summary>
        /// 成品侧的取帧起点 = 参考起点 + 按时间比例分摊的漂移 + 学到的纠偏量。
        /// <para>
        /// 起点为 0 时不加任何修正：两侧都从第一帧开始，天然对齐；
        /// 加一点点偏移反而会把成品侧第一帧跳过去（踩过：第 1 段从 99 掉到 12）。
        /// </para>
        /// </summary>
        private double DisStartFor(double refStart, double extra)
        {
            // 起点为 0 且没有任何时间差时原样返回：两侧都从第一帧开始，天然对齐。
            // 但一旦探到起始时间差（用户那两个文件差 0.10 秒），起点 0 也必须挪。
            if (refStart <= 0.0005 && Math.Abs(_timeOffset) < 0.0005 && Math.Abs(extra) < 0.0005)
                return 0;
            double d = refStart * _driftPerSec + extra;
            if (d > _driftCap) d = _driftCap;
            else if (d < -_driftCap) d = -_driftCap;
            // 🔴 起始时间差**不参与** driftCap 截断：driftCap 只有 1.5 帧（50ms），
            //    而这里要修的是整整 0.1 秒（3 帧），截断就等于没修。
            return Math.Max(0, refStart + d + _timeOffset);
        }

        /// <summary>
        /// 跑一段，**不打印日志**（等错位自愈跑完再统一打，否则日志里会先出现一个 10 分、
        /// 再出现一行「重试 → 97.9」，看着像出了两次错）。
        /// </summary>
        private VmafSegmentScore ScoreSegment(int index, double start, double disStart, double len,
                                              string reference, string distorted,
                                              int evalW, int evalH, string refVf, string fpsExpr,
                                              List<List<double>> framePool)
        {
            var seg = new VmafSegmentScore { Index = index, StartSec = start, Seconds = len };
            var frames = new List<double>();

            seg.Error = RunSegment(reference, distorted, start, disStart, len,
                                   evalW, evalH, refVf, fpsExpr, frames, seg);

            if (framePool.Count <= index) framePool.Add(null);
            framePool[index] = frames;
            return seg;
        }

        /// <summary>把一段的结果打成一行日志（错位自愈之后再调）</summary>
        private static void LogSegment(VmafSegmentScore seg, bool wholeFilm, Action<string> log)
        {
            if (log == null) return;
            string head = wholeFilm ? "　全片（" : "　第 " + (seg.Index + 1) + " 段（";
            if (string.IsNullOrEmpty(seg.Error))
            {
                log(head + seg.StartSec.ToString("0.000", CultureInfo.InvariantCulture)
                    + " → " + (seg.StartSec + seg.Seconds).ToString("0.000", CultureInfo.InvariantCulture) + " 秒）→ "
                    + seg.Mean.ToString("0.0", CultureInfo.InvariantCulture) + " 分"
                    + "（" + seg.Frames + " 帧"
                    + (Math.Abs(seg.FixedFrames) >= 0.25
                        ? " · 起始帧自动校正 " + seg.FixedFrames.ToString("0.0", CultureInfo.InvariantCulture) + " 帧"
                        : "")
                    + "）\r\n");
            }
            else
            {
                log(head + seg.StartSec.ToString("0.000", CultureInfo.InvariantCulture)
                    + " 秒起）失败：" + seg.Error + "\r\n");
            }
        }

        /// <summary>
        /// 错位自愈。
        /// <para>
        /// 判据：比**最高段**低 20 分以上（用中位数不行 —— 坏段多的时候中位数自己被拖低，
        /// 9.8 / 13.3 / 99.4 这种分布会把阈值压到负数，一个都不重试）。
        /// </para>
        /// <para>
        /// 扫描顺序：先试「上次学到的纠偏量」，再试 ±半帧 / ±一帧。第一个救回来的偏移量
        /// 会被后面的段复用（错位是系统性的，同一片源基本上是同一个量），所以通常只扫一次。
        /// </para>
        /// </summary>
        private void TryFixMisalignedSegments(List<VmafSegmentScore> segs, List<List<double>> framePool,
                                              string reference, string distorted,
                                              int evalW, int evalH, string refVf, string fpsExpr)
        {
            var ok = segs.Where(s => string.IsNullOrEmpty(s.Error) && s.Frames > 0).ToList();
            if (ok.Count < 2) return;

            double top = ok.Max(s => s.Mean);
            double frame = _refFps > 1 ? 1.0 / _refFps : 1.0 / 30;
            double learned = 0;
            bool learnedOnce = false;

            foreach (var seg in ok.OrderBy(s => s.Index))
            {
                if (_cancelled) return;
                if (seg.Mean > top - 20) continue;

                double before = seg.Mean;
                double bestScore = seg.Mean;
                double bestShift = learned;
                List<double> bestFrames = framePool.Count > seg.Index ? framePool[seg.Index] : null;

                var cands = new List<double>();
                if (learnedOnce) cands.Add(learned);
                foreach (double d in new[] { -frame, -0.5 * frame, 0.5 * frame, frame })
                {
                    double c = (learnedOnce ? learned : 0) + d;
                    if (!cands.Contains(c)) cands.Add(c);
                }

                foreach (double shift in cands)
                {
                    double disStart = DisStartFor(seg.StartSec, shift);
                    var probe = new VmafSegmentScore { Index = seg.Index, StartSec = seg.StartSec, Seconds = seg.Seconds };
                    var frames = new List<double>();
                    string err = RunSegment(reference, distorted, seg.StartSec, disStart, seg.Seconds,
                                            evalW, evalH, refVf, fpsExpr, frames, probe);
                    if (!string.IsNullOrEmpty(err) || probe.Frames <= 0) continue;

                    if (probe.Mean > bestScore)
                    {
                        bestScore = probe.Mean;
                        bestFrames = frames;
                        bestShift = shift;
                        seg.Frames = probe.Frames;
                    }
                    // 已经救回正常水平就不再扫
                    if (bestScore > top - 20) break;
                }

                if (bestScore > before)
                {
                    seg.Mean = bestScore;
                    seg.FixedFrames = bestShift * _refFps;
                    learned = bestShift;
                    learnedOnce = true;
                    if (bestFrames != null && framePool.Count > seg.Index) framePool[seg.Index] = bestFrames;
                }
            }
        }

        /// <summary>跑一段，返回错误文案（空 = 成功）</summary>
        /// <param name="start">参考侧起点（秒）</param>
        /// <param name="disStart">成品侧起点（秒，重采样模式下按时间戳漂移修正）</param>
        /// <param name="fpsExpr">拼给 <c>fps=</c> 的表达式；<c>null</c> = 不重采样（按帧序号配对）</param>
        private string RunSegment(string reference, string distorted, double start, double disStart, double len,
                                  int evalW, int evalH, string refVf, string fpsExpr,
                                  List<double> collectFrames, VmafSegmentScore seg)
        {
            // 🔴 log_path 必须用**相对路径**：绝对路径里的 "D:" 冒号会被滤镜解析器吃掉
            string logName = "vmaf_tmp_" + seg.Index.ToString(CultureInfo.InvariantCulture) + ".json";
            string logFull = Path.Combine(Environment.CurrentDirectory, logName);
            try { if (File.Exists(logFull)) File.Delete(logFull); } catch { }

            string s = start.ToString("0.###", CultureInfo.InvariantCulture);
            // 成品侧起点可能因为时间戳漂移被往后挪了一点（见 CorrectedStart）
            string sd = (Math.Abs(disStart - start) < 0.0005 ? start : disStart)
                        .ToString("0.###", CultureInfo.InvariantCulture);
            string l = len.ToString("0.###", CultureInfo.InvariantCulture);
            int nt = Math.Max(1, Math.Min(Environment.ProcessorCount, 8));

            // 🔴 不要随便加 fps= 重采样：两侧帧数一致时它**只会帮倒忙** ——
            //    fps 滤镜按各自的时间戳重新丢/补帧，标称 29.97 实际 30.00 的源会在中途
            //    整整错开一帧，后半段全部对不上（实测 32 秒的片子第 18 秒崩，均分 65）。
            //    只有帧数不同（VFR 源转 CFR）才重采样，那时 fpsExpr 才非空。
            string fpsFilter = string.IsNullOrEmpty(fpsExpr) ? "" : ("fps=" + fpsExpr + ",");
            string filter =
                "[0:v]" + refVf + "setpts=PTS-STARTPTS," + fpsFilter +
                    "scale=" + evalW + ":" + evalH + ":flags=bicubic" + _refRangeArg + ",format=yuv420p[refv];" +
                "[1:v]setpts=PTS-STARTPTS," + fpsFilter +
                    "scale=" + evalW + ":" + evalH + ":flags=bicubic" + _disRangeArg + ",format=yuv420p[disv];" +
                "[disv][refv]libvmaf=log_fmt=json:log_path=" + logName +
                    ":n_threads=" + nt;

            string args =
                "-hide_banner -nostdin -ss " + s + " -t " + l + " -i \"" + reference + "\" " +
                "-ss " + sd + " -t " + l + " -i \"" + distorted + "\" " +
                "-lavfi \"" + filter + "\" -f null -";

            var psi = new ProcessStartInfo
            {
                FileName = _ffmpeg.FFmpegPath,
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            FFmpegService.LogSpawn("vmaf seg=" + seg.Index + " " + args);

            var err = new StringBuilder();
            var p = new Process { StartInfo = psi };
            try
            {
                p.Start();
                _proc = p;
                // 🔴 stderr 必须异步抽干，否则缓冲区写满会死锁
                p.ErrorDataReceived += (o, e) => { if (e.Data != null) err.AppendLine(e.Data); };
                p.BeginErrorReadLine();
                p.BeginOutputReadLine();
                p.WaitForExit();
            }
            catch (Exception ex)
            {
                try { if (p != null && !p.HasExited) p.Kill(true); } catch { }
                return "启动 ffmpeg 失败：" + ex.Message;
            }
            finally
            {
                _proc = null;
                try { p.Dispose(); } catch { }
            }

            if (_cancelled) return "已中断";

            // 解析 JSON
            try
            {
                if (!File.Exists(logFull)) return "没有生成评分日志（ffmpeg 可能不含 libvmaf）" + Tail(err);
                string json = File.ReadAllText(logFull);
                var scores = ParseFrameScores(json);
                if (scores == null || scores.Count == 0) return "评分日志为空" + Tail(err);

                // 🔴 段尾多出来的那一帧是 -t 截断的产物：两侧帧数不等时 ffmpeg 会把末帧重复一次，
                //    拿它去比就是 0~15 分（实测标准档第 5 段末尾一帧 13.9，把该段从 95.9 拖到 93.8）。
                //    按「这段该有多少帧」截掉尾巴。
                if (_refFps > 1 && len > 0)
                {
                    int nominal = (int)Math.Round(len * _refFps);
                    if (nominal > 1 && scores.Count > nominal)
                        scores.RemoveRange(nominal, scores.Count - nominal);
                }

                double sum = 0;
                foreach (var v in scores) sum += v;
                seg.Mean = sum / scores.Count;
                seg.Frames = scores.Count;
                collectFrames.AddRange(scores);
                return "";
            }
            catch (Exception ex)
            {
                return "解析评分失败：" + ex.Message;
            }
            finally
            {
                try { if (File.Exists(logFull)) File.Delete(logFull); } catch { }
            }
        }

        // ════════════════ 无参考对比（R101）════════════════

        /// <summary>
        /// 两个文件不是同一段内容（或者用户自己勾了「非同源」）时走的路径：
        /// 各测一份无参考画像，给并排表和一句人话结论。
        /// <para>
        /// 🔴 这里**不给总分**。两段不同内容之间没有「分数」可言，硬凑一个数字只会误导；
        /// 能说清的只有「谁在哪些项上更好」。分数只在同源时才由 VMAF 给。
        /// </para>
        /// </summary>
        private void FillNoRefResult(VmafResult result, string reference, string distorted,
                                     VmafPrecisionProfile precision, Action<string> log)
        {
            result.NoRefMode = true;
            log?.Invoke("无参考画质画像（两个文件都不是原版，只能比各自的编码损伤；全程本机计算，不上传）\r\n");

            // 🔴 统一尺寸固定封顶 720 短边：块效应/模糊度在这个尺寸上已经很稳定，
            //    再往上（1080）只多花一倍解码时间，判胜负的判断不会变。
            int shortSide = precision.EvalShortSide > 0
                ? Math.Min(precision.EvalShortSide, 720)
                : 720;

            result.RefProfile = AnalyzeNoRef(reference, shortSide, log);
            result.DisProfile = AnalyzeNoRef(distorted, shortSide, log);
            BuildNoRefVerdict(result, log);
            result.DurationSec = Math.Max(result.RefProfile.Duration, result.DisProfile.Duration);
        }

        /// <summary>把两份画像拼成并排表 + 一句结论，同时写进日志。</summary>
        private void BuildNoRefVerdict(VmafResult result, Action<string> log)
        {
            var a = result.RefProfile;
            var b = result.DisProfile;
            if (a == null || b == null) { result.NoRefVerdict = "画像失败。"; return; }
            if (!string.IsNullOrEmpty(a.Error) || !string.IsNullOrEmpty(b.Error))
            {
                result.NoRefVerdict = "画像失败：" + (a.Error ?? "") + " " + (b.Error ?? "");
                return;
            }

            var rows = result.NoRefRows;
            rows.Clear();

            rows.Add(new VmafNoRefRow
            {
                Label = "分辨率",
                A = a.Width + "×" + a.Height,
                B = b.Width + "×" + b.Height,
                // 🔴 分辨率**不参与画质胜负**：像素多是「信息上限高」，不等于画质好。
                //    用户这两个文件 2.MOV 像素是 1.MOV 的 9 倍，但那是放大出来的。
                Better = 0,
                Note = "像素多不等于更清楚，看「真实细节」一行"
            });
            rows.Add(new VmafNoRefRow
            {
                Label = "帧率",
                A = a.Fps.ToString("0.##", CultureInfo.InvariantCulture) + " fps",
                B = b.Fps.ToString("0.##", CultureInfo.InvariantCulture) + " fps",
                Better = 0,
                Note = "高帧率更流畅，但与画质无关"
            });
            rows.Add(new VmafNoRefRow
            {
                Label = "编码 / 码率",
                A = (a.Codec ?? "").ToUpperInvariant() + " · "
                    + a.Mbps.ToString("0.0", CultureInfo.InvariantCulture) + " Mbps",
                B = (b.Codec ?? "").ToUpperInvariant() + " · "
                    + b.Mbps.ToString("0.0", CultureInfo.InvariantCulture) + " Mbps",
                // 编码族和码率都不判胜负：HEVC 不一定比 H264 好，码率高不代表画质高
                Better = 0,
                Note = "码率只说明花了多少空间，不代表画质"
            });
            // 每像素比特只在**分辨率接近**时才有可比性：4K 的 0.046 和 720p 的 0.092
            // 不能直接说「前者压得更狠」—— 4K 的平坦区域本来就省比特。
            double mpRatio = a.Megapixels > 0 && b.Megapixels > 0 ? a.Megapixels / b.Megapixels : 1;
            bool bppComparable = mpRatio > 0.8 && mpRatio < 1.25;
            rows.Add(new VmafNoRefRow
            {
                Label = "每像素比特",
                A = a.Bpp.ToString("0.000", CultureInfo.InvariantCulture),
                B = b.Bpp.ToString("0.000", CultureInfo.InvariantCulture),
                Better = !bppComparable ? 0
                       : (a.Bpp > b.Bpp * 1.15 ? -1 : (b.Bpp > a.Bpp * 1.15 ? 1 : 0)),
                Note = bppComparable
                     ? "越高越不容易压坏（两边分辨率接近，可以直接比）"
                     : "两边分辨率差太多，这一项不判胜负"
            });
            rows.Add(new VmafNoRefRow
            {
                Label = "文件体积",
                A = MbText(a.Bytes), B = MbText(b.Bytes),
                Better = 0,
                Note = "同样内容下越小越省空间"
            });
            rows.Add(new VmafNoRefRow
            {
                Label = "块效应",
                A = Fmt(a.Block), B = Fmt(b.Block),
                Better = LowerWins(a.Block, b.Block),
                Note = "越低越好，0~100；高 = 编码把画面切成了方块"
            });
            rows.Add(new VmafNoRefRow
            {
                Label = "模糊度",
                A = Fmt(a.Blur), B = Fmt(b.Blur),
                Better = LowerWins(a.Blur, b.Blur),
                Note = "越低越清晰；两个文件统一到同一尺寸后测的"
            });
            rows.Add(new VmafNoRefRow
            {
                Label = "边缘强度",
                A = Fmt(a.Edge), B = Fmt(b.Edge),
                // 🔴 边缘强度**跨分辨率不可比**：统一到 720 时高分辨率那边被大幅缩小、
                //    统一到 1080 时低分辨率那边被放大，同一个文件能测出相反的高低
                //    （实测这两个文件：1080 下 6.83 vs 5.04，720 下 6.82 vs 7.26）。
                //    只在两边分辨率接近时才判胜负，否则只当参考数字。
                Better = bppComparable ? HigherWins(a.Edge, b.Edge) : 0,
                Note = bppComparable
                     ? "越高细节越多，但块效应边界也算边缘"
                     : "两边分辨率差太多，这一项不判胜负"
            });

            // ── 真实细节：分辨率的数字可以骗人，边缘强度骗不了 ──
            // 把**低分辨率那一方**放大到高分辨率那一方的原生尺寸，跟它原生比：
            // 真 4K 源的边缘强度会高出很多（通常 +50% 以上）；只高个零头就是放大的。
            bool fakeHi = false;
            double realGain = 0;
            var hi = a.Megapixels >= b.Megapixels ? a : b;
            var lo = a.Megapixels >= b.Megapixels ? b : a;
            if (hi.Megapixels > lo.Megapixels * 1.5 && hi.Width > 0 && hi.Height > 0)
            {
                double up = EdgeStrength(lo.Path,
                    "scale=" + hi.Width + ":" + hi.Height + ":flags=bicubic,setsar=1,format=yuv420p", 1.0);
                // 原生尺寸的边缘强度按需算一次（AnalyzeNoRef 里不算它，省一次 4K 全尺寸 sobel）
                double native = hi.EdgeNative > 0 ? hi.EdgeNative
                    : EdgeStrength(hi.Path,
                        "scale=" + hi.Width + ":" + hi.Height + ":flags=bicubic,setsar=1,format=yuv420p", 1.0);
                hi.EdgeNative = native;
                if (up > 0.01 && native > 0.01)
                {
                    realGain = (native / up - 1) * 100;
                    fakeHi = realGain < 15;
                }
            }

            int aWin = rows.Count(r => r.Better < 0);
            int bWin = rows.Count(r => r.Better > 0);

            var sb = new StringBuilder();
            sb.Append("参考 ").Append(a.Name).Append("　vs　待测 ").Append(b.Name).Append("\r\n");
            foreach (var r in rows)
                sb.Append("　").Append(r.Label.PadRight(6, '　'))
                  .Append("  ").Append(r.A.PadRight(8))
                  .Append("  ").Append(r.B.PadRight(8))
                  .Append(r.Better < 0 ? "  ← " : (r.Better > 0 ? "     →" : ""))
                  .Append("\r\n");

            string verdict;
            if (fakeHi)
            {
                // 最硬的一条证据：数字上的高分辨率是放大的 → 有效分辨率其实一样，
                // 那就该按「同尺寸下的编码损伤」判，而不是按分辨率数字判。
                string better = aWin > bWin ? a.Name : (bWin > aWin ? b.Name : "");
                verdict = "有效分辨率其实一样 —— " + hi.Name + " 的 " + hi.Width + "×" + hi.Height
                        + " 是放大出来的（只比把 " + lo.Name + " 放大到同尺寸高 "
                        + realGain.ToString("0.0", CultureInfo.InvariantCulture) + "%，没有额外细节）。";
                if (better.Length > 0)
                {
                    var w = better == a.Name ? a : b;
                    var l = better == a.Name ? b : a;
                    verdict += " 同尺寸下 " + better + " 的编码损伤更小（块效应 "
                             + Fmt(w.Block) + " vs " + Fmt(l.Block) + "），体积 "
                             + MbText(w.Bytes) + " vs " + MbText(l.Bytes) + " → 画质更好。";
                }
                else
                {
                    verdict += " 两者编码损伤接近（块效应 " + Fmt(a.Block) + " vs " + Fmt(b.Block)
                             + "），选体积小的那个就行。";
                }
            }
            else if (aWin + bWin == 0)
                verdict = "两者画质基本持平，差别只在体积 / 编码效率上。";
            else if (aWin >= bWin + 2 || bWin == 0)
                verdict = a.Name + " 画质更好（" + aWin + " 项占优，对方 " + bWin + " 项）。";
            else if (bWin >= aWin + 2 || aWin == 0)
                verdict = b.Name + " 画质更好（" + bWin + " 项占优，对方 " + aWin + " 项）。";
            else
                verdict = "各有胜负（" + a.Name + " " + aWin + " 项 / " + b.Name + " " + bWin
                       + " 项），按你在意的项目取舍。";

            result.NoRefVerdict = verdict;
            log?.Invoke(sb.ToString());
            log?.Invoke("　　　　　结论 " + verdict + "\r\n");
        }

        private static string MbText(long bytes)
        {
            if (bytes <= 0) return "--";
            double mb = bytes / 1024.0 / 1024.0;
            return mb >= 1024
                ? (mb / 1024).ToString("0.00", CultureInfo.InvariantCulture) + " GB"
                : mb.ToString("0.0", CultureInfo.InvariantCulture) + " MB";
        }

        private static string Fmt(double v)
        {
            return v < 0 ? "--" : v.ToString("0.00", CultureInfo.InvariantCulture);
        }

        /// <summary>越小越好：差 15% 以上才判胜负（噪声范围内不判）</summary>
        private static int LowerWins(double x, double y)
        {
            if (x < 0 || y < 0) return 0;
            if (x < y * 0.85) return -1;
            if (y < x * 0.85) return 1;
            return 0;
        }

        /// <summary>越大越好：差 15% 以上才判胜负</summary>
        private static int HigherWins(double x, double y)
        {
            if (x < 0 || y < 0) return 0;
            if (x > y * 1.15) return -1;
            if (y > x * 1.15) return 1;
            return 0;
        }

        /// <summary>ffmpeg stderr 的最后几行（失败时贴进日志，省得再去翻 spawn.log）</summary>
        private static string Tail(StringBuilder err)
        {
            if (err == null || err.Length == 0) return "";
            var lines = err.ToString().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            int take = Math.Min(3, lines.Length);
            var sb = new StringBuilder();
            for (int i = lines.Length - take; i < lines.Length; i++)
                sb.Append("\r\n　　　　").Append(lines[i]);
            return sb.ToString();
        }

        /// <summary>
        /// 从 libvmaf 的 JSON 里抠出逐帧 vmaf 分。
        /// 结构：{"frames":[{"frameNum":0,"metrics":{"vmaf":95.2}},...],"pooled_metrics":{...}}
        /// 不引 JSON 库（零依赖），按 "vmaf" 后面的数字扫。
        /// </summary>
        private static List<double> ParseFrameScores(string json)
        {
            var list = new List<double>();
            if (string.IsNullOrEmpty(json)) return list;

            // 只扫 "frames" 段：pooled_metrics 在它后面，那里 "vmaf" 后面跟的是 { 不是数字，
            // 但为了不依赖字段顺序，先按 pooled_metrics 截断更稳。
            int pm = json.IndexOf("\"pooled_metrics\"", StringComparison.Ordinal);
            string scan = pm > 0 ? json.Substring(0, pm) : json;

            int idx = 0;
            while (idx < scan.Length)
            {
                int k = scan.IndexOf("\"vmaf\"", idx, StringComparison.Ordinal);
                if (k < 0) break;
                int c = scan.IndexOf(':', k);
                if (c < 0) break;

                int end = c + 1;
                while (end < scan.Length && (scan[end] == ' ' || scan[end] == '\t' || scan[end] == '\r' || scan[end] == '\n')) end++;
                int startNum = end;
                while (end < scan.Length && (char.IsDigit(scan[end]) || scan[end] == '.' || scan[end] == '-' ||
                                             scan[end] == 'e' || scan[end] == 'E' || scan[end] == '+')) end++;
                if (end > startNum)
                {
                    double v;
                    if (double.TryParse(scan.Substring(startNum, end - startNum),
                                        NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                        list.Add(v);
                }
                idx = end > k ? end : k + 6;
            }
            return list;
        }

        // ═══════════════════ R102：压缩建议（单文件）═══════════════════
        // 用户问的是「这个文件该怎么压、压完多大」。不需要第二个文件，也不该让他自己
        // 一个个试参数 —— 同一档 CRF 在不同内容上能差 8~10 分（实测：本机某个 4K60 源
        // CRF24 得 92.5 分，另一个 1080p 源 CRF24 只有 87.9），套表给建议就是瞎猜。
        //
        // 做法（全部本机 ffmpeg，不联网、不抽画面给任何模型）：
        //   ① 判「有效分辨率」：把源降到 1080 再放大回原尺寸，与原片算 VMAF。
        //      真 4K 会丢掉肉眼可见的高频（通常 <95）；放大出来的 4K 几乎没有高频可丢（≥96.5）。
        //      再用边缘强度增益佐证（R101 的 +15% 判据）—— 两条都成立才判「假高清」。
        //   ② 各档分辨率各**真压 3 秒**（x265），拿实测码率 × 时长估全片体积。
        //   ③ 按实测斜率把 CRF 推到达标线上（最多精调两档，见 ⑤）—— 这才是「CRF 该填多少」。
        //   ④ 同一段与源算 VMAF —— 给的是「压完掉几分」，不是拍脑袋。
        //   ⑤ 按「达标（≥92±1）且体积最小」选一档，并把每一档的实测数据摆出来。

        /// <summary>一次「怎么压最划算」的结论（R102）。</summary>
        public sealed class CompressAdvice
        {
            public bool Ok;
            public string Error = "";
            public string Path = "";
            public string Name = "";
            public int SrcW, SrcH;
            public double SrcFps, Duration;
            public long SrcBytes, SrcBitrate;

            /// <summary>探针用的短边（0 = 源太小，没测）</summary>
            public int ProbeShortSide;
            /// <summary>降到探针短边再放大回原尺寸，与原片的 VMAF（-1 = 没测/失败）</summary>
            public double RoundTrip = -1;
            /// <summary>原生边缘强度比「放大版」高出多少 %（-1 = 没测）</summary>
            public double EdgeGain = -1;
            /// <summary>高分辨率是放大的：有效分辨率只有探针那一档</summary>
            public bool FakeHighRes;

            public int OutW, OutH;
            /// <summary>选中的目标短边（0 = 原尺寸）</summary>
            public int OutShortSide;
            public int Crf;
            /// <summary>推荐用哪个编码器（一键填入用；试压一律按这个编码器算的）</summary>
            public string EncoderId = "hevc_x265";
            public string EncoderLabel = "H.265（x265）";
            public double EstMbps;
            public long EstBytes;
            /// <summary>试压片段实测 VMAF（对源，-1 = 没测）</summary>
            public double TestVmaf = -1;
            public int Tried;          // 试了几组
            /// <summary>试压样本的起点（秒）—— 分数只代表这一段，换段会差几分</summary>
            public double SampleSec;
            /// <summary>这次用的精度档（Id / Label，结论里要照实说「快档 ±1.5 分」）</summary>
            public string PrecisionId = "fast";
            public string PrecisionLabel = "";
            /// <summary>体积系数（保留字段：实测证明只能取 1，见 Suggest 里 ③）</summary>
            public double EstFactor = 1;
            /// <summary>值得压吗（false = 省不了多少还掉画质，建议原样留着）</summary>
            public bool WorthIt = true;
            /// <summary>推荐的那档达没达到 92 分</summary>
            public bool MeetsTarget = true;
            /// <summary>试过的每一档（界面上的对照表用）</summary>
            public List<AdviceRow> Rows = new List<AdviceRow>();
            public string Advice = "";
            public double ElapsedSec;
        }

        /// <summary>界面上「试过哪几档」的一行（R102）。</summary>
        public sealed class AdviceRow
        {
            public int Side;       // 0 = 原尺寸
            public int W, H;
            public int Crf;
            public long Bytes;
            public double Vmaf;
            /// <summary>最后选的就是这一行</summary>
            public bool Chosen;
        }

        /// <summary>一档试压候选（R102）：原尺寸或某个降级档。</summary>
        private sealed class Cand
        {
            public int Side;    // 0 = 原尺寸
            public int W, H, Crf;
            public long Bytes;
            public double Vmaf;
            public double Mbps;
        }

        /// <summary>「不影响观看」的下限：92 分以下才是明显能看出差别的一档。</summary>
        private const double SuggestTarget = 92.0;

        /// <summary>
        /// 判「达标」时给的容差。样本分数本身有 ±2 分的段间波动（同一文件换一段能差 6 分），
        /// 卡死在 92.0 会让「91.9 判不达标 → 换一档 → 更差」这种抖动出现；
        /// 90 分正好也是「细看才有差别」这条线的下沿（见画质评估页的分数说明）。
        /// </summary>
        private const double TargetSlack = 2.0;

        /// <summary>
        /// 默认的 CRF→VMAF 斜率（CRF 每 +1，VMAF 掉多少）。
        /// <para>
        /// 实测（1.mov 1080p 段，x265 CRF20/23/26/29 → 87.8/83.1/77.2/69.5）：
        /// 相邻两个 3 档区间的斜率分别是 1.55 / 1.99 / 2.54，取 1.8 当中位数。
        /// 一旦手上有了第二个实测点，<see cref="PredictCrf"/> 会改用它算出的**实测斜率**。
        /// </para>
        /// </summary>
        private const double CrfVmafSlope = 1.8;

        /// <summary>CRF 每 +1 体积乘多少。实测同上：0.826 / 0.820 / 0.827。</summary>
        private const double CrfByteRatio = 0.83;

        public CompressAdvice Suggest(string path, Action<int, int, string> progress, Action<string> log)
        {
            return Suggest(path, QuerySuggestPrecision(), progress, log);
        }

        /// <summary>上次用的压缩建议精度（界面选过就记住，别每次都点一遍）</summary>
        public static SuggestPrecision QuerySuggestPrecision()
        {
            string id = null;
            try { id = AppSettings.GetString("ADVICE_PRECISION"); } catch { }
            return SuggestPlan.Find(id);
        }

        public CompressAdvice Suggest(string path, SuggestPrecision prec, Action<int, int, string> progress, Action<string> log)
        {
            if (prec == null) prec = SuggestPlan.Find(null);
            var r = new CompressAdvice();
            _cancelled = false;
            var sw = Stopwatch.StartNew();
            r.Path = path;
            try { r.Name = Path.GetFileName(path); } catch { }

            if (string.IsNullOrEmpty(path) || !File.Exists(path)) { r.Error = "文件不存在"; return r; }

            int w, h;
            ProbeSize(path, out w, out h);
            if (w <= 0 || h <= 0) { r.Error = "读不出视频分辨率"; return r; }
            r.SrcW = w; r.SrcH = h;
            r.Duration = ProbeDuration(path);
            if (r.Duration <= 0.2) { r.Error = "读不出视频时长"; return r; }
            double fps = 0;
            try { ProbeFpsExpr(path, out fps); } catch { }
            r.SrcFps = fps;
            try { r.SrcBytes = new FileInfo(path).Length; } catch { }
            if (r.SrcBytes > 0) r.SrcBitrate = (long)Math.Round(r.SrcBytes * 8.0 / r.Duration);

            int shortSide = Math.Min(w, h);
            double start = Math.Max(0, r.Duration * 0.3);
            // 🔴 段长由精度档决定（R102·3）。标定实测（1.mov 2160×3840 59fps，第 10 秒起）：
            //    · 同段切窗 VMAF 极差：1 秒 0.79 分、0.5 秒 1.11、0.3 秒 1.35 —— 都小于容差 2 分。
            //    · 体积：1 秒样本 11.32 Mbps / 3 秒 11.06 / 整片真压 11.33（段长几乎不影响码率）。
            //    · 4K 一次试压：1 秒 15.6 秒、0.5 秒 8.4 秒、0.3 秒 6.7 秒（大头是 x265 编码 + 起停）。
            //    所以「快」= 缩段长，「超快」= 缩段长 + 砍档数 + 少精调一轮。
            double len = Math.Min(prec.SegSeconds, Math.Max(0.3, r.Duration - start));
            r.SampleSec = start;
            r.PrecisionId = prec.Id;
            r.PrecisionLabel = prec.Label;

            log?.Invoke("　压缩建议　" + r.Name + "　" + w + "×" + h
                      + (fps > 0 ? "　" + fps.ToString("0.###", CultureInfo.InvariantCulture) + " fps" : "")
                      + "　" + r.Duration.ToString("0.0", CultureInfo.InvariantCulture) + " 秒　"
                      + MbText(r.SrcBytes) + "\r\n");

            // ① 有效分辨率（短边太小就没有「降级」的余地，跳过）
            if (shortSide >= 1440)
            {
                progress?.Invoke(1, 4, "判有效分辨率…");
                int cw, ch;
                ScaleToShortSide(w, h, 1080, out cw, out ch);
                r.ProbeShortSide = Math.Min(cw, ch);
                r.RoundTrip = RoundTripScore(path, w, h, cw, ch, start, len);
                // 🔴 边缘强度只在「RoundTrip 已经很像假高清」时才测：它是 4K 全尺寸 sobel，
                //    两条要 8.5 秒（0.5 秒样本），比一次 1080p 试压还贵；真 4K 的 RoundTrip
                //    通常在 70~90 分，压根用不着它背书。超快档直接跳过（RoundTrip 单独就能判）。
                bool needEdge = !prec.SkipEdgeGain && r.RoundTrip >= 95.0;
                r.EdgeGain = needEdge ? EdgeGain(path, w, h, cw, ch) : -1;
                r.FakeHighRes = r.RoundTrip >= 96.5 && (r.EdgeGain < 0 || r.EdgeGain < 30);
                log?.Invoke("　　　有效分辨率　降到 " + cw + "×" + ch + " 再放大回原尺寸，与原片 VMAF "
                          + Num1(r.RoundTrip)
                          + (needEdge ? "；边缘增益 " + Num1(r.EdgeGain) + "%" : "；边缘强度没测（用不上）")
                          + (r.FakeHighRes ? "　→ 放大的（假高清）" : "　→ 有真实细节") + "\r\n");
                if (_cancelled) { r.Error = "已中断"; return r; }
            }

            // ② 候选档：原尺寸一定有；判出「假高清」才试降级。
            //    真 4K 降下来是纯亏（细节没了，省下的还没保 4K 多），所以不给它列降级档。
            //    🔴 降级档的下限 = **有效分辨率**（探针短边）：假 4K 的有效分辨率就是 1080，
            //    再往下压到 720 是真丢细节 —— 那种「更省」不是压缩效率，是删内容。
            int floorSide = r.FakeHighRes ? r.ProbeShortSide : 0;
            var cands = new List<Cand>();
            var sides = new List<int>();
            if (r.FakeHighRes)
            {
                // 超快档只留「有效分辨率」这一档 + 原尺寸：假高清的答案八成就是它，
                // 中间档（1440）多压一次也只是给同一句结论添个对照组。
                if (prec.TwoTierOnly)
                {
                    if (floorSide > 0 && floorSide < shortSide) sides.Add(floorSide);
                }
                else
                {
                    foreach (int side in new[] { 1440, 1080, 720 })
                        if (side < shortSide && side >= floorSide) sides.Add(side);
                }
            }
            sides.Add(0);   // 0 = 原尺寸。体积最小的可能恰恰是它（4K 源每像素比特厚）

            // ③ 说明：体积就是「样本码率 × 时长」，**不做**按源码率波动的折算。
            //    🔴 R102 教训：本来按「样本段源码率 ÷ 全片平均码率」折过一次，看着很合理，
            //    实测是坑 —— 1.mov 样本段源码率 137 Mbps（全片平均 91），折算系数 0.67，
            //    预估被压到 31 MB；整片真压（4K CRF24）出来是 45 MB，而不折算的预估是 46 MB。
            //    原因：源码率的段间波动主要来自关键帧/瞬时码率控制，CRF 编码根本不跟着它走。
            r.EstFactor = 1;

            // ④ 粗测：每档先按 CRF24 压一次，看这一档大概什么水平。
            //    CRF 不是随便定的 —— 粗测只是**起点**，⑤ 会用实测斜率把它推到达标线上。
            int total = 1 + sides.Count + prec.RefineTargets * prec.RefineSteps + prec.ConfirmSteps;
            int step = 1;
            foreach (int side in sides)
            {
                if (_cancelled) break;
                int cw2, ch2;
                if (side == 0) { cw2 = w; ch2 = h; }
                else ScaleToShortSide(w, h, side, out cw2, out ch2);
                progress?.Invoke(Math.Min(step++, total),
                                 total, "试压 " + (side == 0 ? "原尺寸" : side + "p") + "…");
                var c = ProbeOne(path, side, cw2, ch2, 24, start, len, r.Duration, r.EstFactor, r, log);
                if (c != null) cands.Add(c);
            }

            if (_cancelled) { r.Error = "已中断"; return r; }
            if (cands.Count == 0) { r.Error = "试压没有产出结果"; return r; }

            // ⑤ 精调：把「最有希望胜出」的一两档的 CRF 真正走到达标线上。
            //    🔴 这一步才是回答「CRF 该填多少」的地方：固定 CRF24 只是碰巧对得上
            //    1.mov（这片 4K CRF24 实测 87.6），换个片子就谬以千里 —— 好压的片子
            //    该抬到 CRF28 省一半体积，难压的片子 CRF24 只有 83 分。
            //    为什么只调两档：4K 一次试压 ~1 分钟，四档全调要十几分钟。
            //    排序依据 = 按斜率外推「这一档达标时要多大」，最小的两档最可能最终胜出。
            double gate = SuggestTarget - TargetSlack;
            var refine = new List<Cand>();
            foreach (var c in cands)
                if (c.Vmaf >= 0 && c.Vmaf < gate) refine.Add(c);
            refine.Sort((a, b) => PredictBytesAt(a, SuggestTarget).CompareTo(PredictBytesAt(b, SuggestTarget)));
            int maxRefine = Math.Max(1, prec.RefineTargets);
            if (refine.Count > maxRefine) refine.RemoveRange(maxRefine, refine.Count - maxRefine);
            if (refine.Count == 0)
            {
                // 全都达标 → 挑 CRF 最高（体积最小）的那档往上推，把多余的体积省掉
                Cand fat = null;
                foreach (var c in cands)
                    if (c.Vmaf >= 0 && (fat == null || c.Crf > fat.Crf)) fat = c;
                if (fat != null) refine.Add(fat);
            }

            foreach (var seed in refine)
            {
                if (_cancelled) break;
                if (r.Tried >= prec.MaxProbes) break;

                // 已经有一档达标、而且比「这一档达标后估计的体积」还小 —— 调它也不可能赢
                Cand bestPass = BestPassing(cands, gate);
                if (bestPass != null && bestPass.Bytes <= PredictBytesAt(seed, SuggestTarget)) continue;

                Cand cur = seed, prev = null;
                // 4K 原尺寸一次试压要十几秒，只给一次；降级档便宜，按精度档给 1~2 次
                int maxK = (seed.Side == 0 && shortSide >= 2000) ? 1 : Math.Max(1, prec.RefineSteps);
                for (int k = 0; k < maxK; k++)
                {
                    if (_cancelled || r.Tried >= prec.MaxProbes) break;
                    if (cur.Vmaf < 0) break;
                    if (sw.Elapsed.TotalSeconds > prec.FuseSeconds) break;   // 保险丝：再调下去用户等不起了
                    int want = PredictCrf(cur, prev, SuggestTarget);
                    if (want == cur.Crf) break;
                    if (HasPoint(cands, cur.Side, want)) break;
                    progress?.Invoke(Math.Min(step++, total), total, "精调 CRF" + want + "…");
                    var nx = ProbeOne(path, cur.Side, cur.W, cur.H, want, start, len,
                                      r.Duration, r.EstFactor, r, log);
                    if (nx == null) break;
                    cands.Add(nx);
                    prev = cur; cur = nx;
                    if (Math.Abs(cur.Vmaf - SuggestTarget) <= 1.2) break;   // 已贴着线，别来回晃
                }

                // 走达标线之后**再往上一档**试试：那才是「最后一分画质值多少 MB」的答案。
                // 不在这一步省，就会出现「推荐 44.5 MB，而 37.4 MB 那档其实也够」的冤枉账。
                for (int k = 0; k < prec.ConfirmSteps && cur.Vmaf >= gate; k++)
                {
                    if (_cancelled || r.Tried >= prec.MaxProbes) break;
                    if (sw.Elapsed.TotalSeconds > prec.FuseSeconds) break;
                    int want = cur.Crf + 1;
                    if (HasPoint(cands, cur.Side, want)) break;
                    progress?.Invoke(Math.Min(step++, total), total, "确认 CRF" + want + " 还能不能省…");
                    var nx = ProbeOne(path, cur.Side, cur.W, cur.H, want, start, len,
                                      r.Duration, r.EstFactor, r, log);
                    if (nx == null || nx.Vmaf < gate) break;
                    cands.Add(nx);
                    cur = nx;
                }
            }

            if (_cancelled) { r.Error = "已中断"; return r; }
            if (cands.Count == 0) { r.Error = "试压没有产出结果"; return r; }

            // ⑥ 选：在「≥ 90 分线 - 0.5」的档里挑体积最小的。
            //    🔴 那 0.5 分是给样本噪声留的：同段 1 秒 vs 3 秒实测 89.7 vs 90.2，
            //    卡死 90 会把 CRF18（37.2 MB）判掉、推去 CRF17（44.4 MB）—— 多花 7 MB 换 1 分。
            //    `MeetsTarget` 仍按 90 分判（文案照实说「比 90 分线低 0.3 分」），
            //    但体积明显更小的擦线档优先。
            Cand pick = null;
            foreach (var c in cands)
                if (c.Vmaf >= gate - 0.5 && (pick == null || c.Bytes < pick.Bytes)) pick = c;
            r.MeetsTarget = pick != null && pick.Vmaf >= gate;
            if (pick == null)
                foreach (var c in cands)
                    if (c.Vmaf >= 0 && (pick == null || c.Vmaf > pick.Vmaf)) pick = c;
            if (pick == null) { r.Error = "试压没有产出结果"; return r; }

            r.OutW = pick.W; r.OutH = pick.H; r.Crf = pick.Crf; r.OutShortSide = pick.Side;
            r.EstBytes = pick.Bytes; r.TestVmaf = pick.Vmaf; r.EstMbps = pick.Mbps;
            progress?.Invoke(total, total, "完成");

            // ⑦ 逐档对照（界面上按这张表画，日志里也顺手打一遍）
            foreach (var c in cands)
            {
                r.Rows.Add(new AdviceRow
                {
                    Side = c.Side, W = c.W, H = c.H, Crf = c.Crf,
                    Bytes = c.Bytes, Vmaf = c.Vmaf, Chosen = ReferenceEquals(c, pick)
                });
            }

            // 结论里拿原尺寸那条做对比
            Cand keepCand = null, downBest = null;
            foreach (var c in cands)
            {
                if (c.Side == 0) { if (keepCand == null || c.Bytes < keepCand.Bytes) keepCand = c; }
                else if (downBest == null || c.Bytes < downBest.Bytes) downBest = c;
            }

            // ⑧ 结论
            double savePct = r.SrcBytes > 0 ? (1 - (double)r.EstBytes / r.SrcBytes) * 100 : 0;
            string saveText = savePct.ToString("0", CultureInfo.InvariantCulture);
            // 🔴 「省 -9%」读起来像反话：省不出来就直说「反而大 9%」
            // （真碰到过 —— 已压到位的片子再压一道，估算体积比原片还大）
            string saveWord = savePct >= 0
                ? "省 " + saveText + "%"
                : "反而大 " + Math.Abs(savePct).ToString("0", CultureInfo.InvariantCulture) + "%";
            var sb = new StringBuilder();

            if (!r.MeetsTarget && savePct < 30)
            {
                // 费半天劲省不下 30%，画质还掉到 92 以下 —— 直接劝退
                r.WorthIt = false;
                sb.Append("建议不要压：最省的一档（").Append(TargetName(pick)).Append(" · CRF").Append(pick.Crf)
                  .Append("）压完是 ").Append(MbText(pick.Bytes)).Append("（原片 ").Append(MbText(r.SrcBytes))
                  .Append("，").Append(saveWord).Append("），画质却掉到 ")
                  .Append(Num1(pick.Vmaf)).Append(" 分。这片码率是真在用，不是虚标。");
            }
            else if (r.MeetsTarget && savePct < 15)
            {
                // 能达标但省不到 15%：多一道转码不划算，原样留着更好
                r.WorthIt = false;
                sb.Append("建议不要压：压完只有 ").Append(MbText(pick.Bytes)).Append("（原片 ")
                  .Append(MbText(r.SrcBytes)).Append("，").Append(saveWord)
                  .Append("），不值得再重编码一道。");
            }
            else
            {
                sb.Append("建议");
                if (pick.Side == 0) sb.Append("保持 ").Append(w).Append("×").Append(h);
                else sb.Append("压到 ").Append(SideName(pick.Side));
                sb.Append(" + ").Append(r.EncoderLabel).Append(" CRF").Append(r.Crf)
                  .Append("，约 ").Append(MbText(pick.Bytes));
                if (r.SrcBytes > 0)
                    sb.Append("（原片 ").Append(MbText(r.SrcBytes)).Append("，").Append(saveWord).Append("）");
                sb.Append("，实测 ").Append(Num1(pick.Vmaf)).Append(" 分。");
                if (!r.MeetsTarget)
                {
                    // 擦线（差 ≤0.5 分）别吓人：这是样本噪声量级，不是画质事故
                    double shortBy = gate - pick.Vmaf;
                    if (shortBy <= 0.5)
                        sb.Append("实测比 90 分线低 ").Append(Num1(shortBy))
                          .Append(" 分，属于样本波动范围；想更稳就把 CRF 调小 1 档。");
                    else
                        sb.Append("这已经是能省最多的方案，但掉到 92 分以下了 —— 想保画质就把 CRF 往小调 2~3 档。");
                }
            }

            // 为什么是这个结论
            string edgeText = r.EdgeGain >= 0 ? "（边缘只多 " + Num1(r.EdgeGain) + "%）" : "";
            string edgeText2 = r.EdgeGain >= 0 ? "（边缘多 " + Num1(r.EdgeGain) + "%）" : "";
            if (r.FakeHighRes)
            {
                sb.Append("\r\n这个 ").Append(w).Append("×").Append(h).Append(" 是放大的：降到 1080 再放大回去，与原片只差 ")
                  .Append(Num1(100 - r.RoundTrip)).Append(" 分").Append(edgeText)
                  .Append("，有效分辨率就是 1080 —— 留着 4K 只是白占空间。");
            }
            else if (r.RoundTrip > 0)
            {
                sb.Append("\r\n这个 ").Append(w).Append("×").Append(h).Append(" 有真实细节：降到 1080 再放大回去要掉 ")
                  .Append(Num1(100 - r.RoundTrip)).Append(" 分").Append(edgeText2)
                  .Append("，所以不给它列降级档。");
            }
            else
            {
                sb.Append("\r\n分辨率不算高，没有降级的余地，只在原尺寸上调编码参数。");
            }

            // 编码器怎么选（用户明确问了「用 265 还是 264」）
            // 劝退的时候不能写「编码用 H.265」—— 前面刚说完别压，这里就成了自相矛盾
            sb.Append(r.WorthIt ? "\r\n编码用 H.265（x265）：" : "\r\n真要压还是 H.265（x265）更省：")
              .Append("同画质比 H.264 小 35~40%，比 AV1 大约 15%。")
              .Append("只有在老设备（不支持 HEVC）上才换 H.264，体积会大回去一大截。");

            // 另一条路的实测数据摆出来，免得看着像拍脑袋。
            // 先给「同尺寸换一档」—— 那才是「最后一分画质值多少 MB」的答案；
            // 再给「保持原尺寸」—— 回答「降分辨率到底值不值」。
            Cand better = null, near = null;
            foreach (var c in cands)
            {
                if (ReferenceEquals(c, pick) || c.Side != pick.Side || c.Vmaf < 0) continue;
                if (c.Vmaf >= pick.Vmaf + 1.0)
                {
                    if (better == null || c.Bytes < better.Bytes) better = c;
                }
                else if (c.Vmaf >= gate && c.Bytes < pick.Bytes * 0.9)
                {
                    if (near == null || c.Bytes < near.Bytes) near = c;
                }
            }
            string sibling = "";
            if (better != null)
                sibling = "\r\n对照：再稳一点用 CRF" + better.Crf + "（" + MbText(better.Bytes)
                        + " / " + Num1(better.Vmaf) + " 分，多 " + MbText(better.Bytes - pick.Bytes) + "）。";
            else if (near != null)
                sibling = "\r\n对照：狠一点用 CRF" + near.Crf + "，只要 " + MbText(near.Bytes)
                        + "（" + Num1(near.Vmaf) + " 分，少 " + MbText(pick.Bytes - near.Bytes) + "）。";
            sb.Append(sibling);

            if (pick.Side != 0 && keepCand != null)
                sb.Append("\r\n对照：保持原尺寸要 ").Append(MbText(keepCand.Bytes)).Append(" / ")
                  .Append(Num1(keepCand.Vmaf)).Append(" 分（CRF").Append(keepCand.Crf).Append("）。");
            else if (pick.Side == 0 && downBest != null)
                sb.Append("\r\n对照：降级最省的一档 ").Append(MbText(downBest.Bytes)).Append(" / ")
                  .Append(Num1(downBest.Vmaf)).Append(" 分（").Append(SideName(downBest.Side)).Append(" CRF")
                  .Append(downBest.Crf).Append("）。");

            // 分数是「这一段」的，别让人以为是全片均分
            sb.Append("\r\n分数按第 ").Append(start.ToString("0", CultureInfo.InvariantCulture))
              .Append(" 秒起的 ").Append(len.ToString("0.0", CultureInfo.InvariantCulture))
              .Append(" 秒样本实测（换段落会差 2~3 分）；达标线 92 分，留 2 分余量 —— 90 分以上算过关")
              .Append("（差半分以内按样本波动处理，不为了那半分多花几 MB）。")
              .Append("体积按同段码率 × 时长推算，实际会有 ±20% 出入。");

            // 精度档要写在结论里：快档的分数误差本来就比标准档大，
            // 不说明白，用户会拿「超快档的 89.6」跟「标准档的 90.2」当成两次不一样的结果。
            if (!string.Equals(prec.Id, "standard", StringComparison.Ordinal))
                sb.Append("\r\n精度「").Append(prec.SegSeconds.ToString("0.0", CultureInfo.InvariantCulture))
                  .Append(" 秒样本 × ").Append(r.Tried).Append(" 次试压」，用时 ")
                  .Append(sw.Elapsed.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)).Append(" 秒")
                  .Append(prec.Id == "turbo" ? "（只比了两档，误差约 ±2~3 分）" : "（误差约 ±1.5 分）")
                  .Append("；要更准就换「标准」再跑一次。");

            r.Advice = sb.ToString();
            r.Ok = true;
            r.ElapsedSec = sw.Elapsed.TotalSeconds;
            log?.Invoke("　　　结论 " + r.Advice.Replace("\r\n", " ") + "\r\n");
            for (int i = 0; i < r.Rows.Count; i++)
            {
                var c = r.Rows[i];
                log?.Invoke("　　　候选 " + (c.Side == 0 ? "原尺寸" : c.Side + "p") + " " + c.W + "×" + c.H
                          + " CRF" + c.Crf + "　" + MbText(c.Bytes) + "　VMAF " + Num1(c.Vmaf)
                          + (c.Chosen ? "　← 选它" : "") + "\r\n");
            }
            log?.Invoke("　　　用时 " + r.ElapsedSec.ToString("0.0", CultureInfo.InvariantCulture) + " 秒，试压 "
                      + r.Tried + " 次\r\n");
            progress?.Invoke(total, total, "完成");
            return r;
        }

        /// <summary>一次分析最多试压几次 —— 由精度档的 <see cref="SuggestPrecision.MaxProbes"/> 决定。</summary>

        /// <summary>达标的候选里体积最小的那个（没有达标的返回 <c>null</c>）。</summary>
        private static Cand BestPassing(List<Cand> cands, double gate)
        {
            Cand b = null;
            foreach (var c in cands)
                if (c.Vmaf >= gate && (b == null || c.Bytes < b.Bytes)) b = c;
            return b;
        }

        /// <summary>这一档这个 CRF 是不是已经压过（同一档同一 CRF 不重复压）。</summary>
        private static bool HasPoint(List<Cand> cands, int side, int crf)
        {
            foreach (var c in cands)
                if (c.Side == side && c.Crf == crf) return true;
            return false;
        }

        /// <summary>结论里怎么称呼这一档：<c>1080p（1080×1920）</c> / <c>原尺寸 3840×2160</c>。</summary>
        /// <summary>档位怎么念：用户嘴里是「压到 2K 还是 1080p」，只写 1440p 对不上号。</summary>
        private static string SideName(int side)
        {
            if (side == 2160) return "4K（2160p）";
            if (side == 1440) return "2K（1440p）";
            return side + "p";
        }

        private static string TargetName(Cand c)
        {
            return c.Side == 0 ? "原尺寸 " + c.W + "×" + c.H : SideName(c.Side) + "（" + c.W + "×" + c.H + "）";
        }

        /// <summary>
        /// 按实测点预测「刚好达到目标分」的 CRF。
        /// <para>
        /// 有第二个点就算实测斜率（割线法），只有第一个点就用默认 <see cref="CrfVmafSlope"/>。
        /// 斜率落在 0.5~6 之外说明这两个点本身有问题（比如评分失败返回 -1），退回默认值。
        /// </para>
        /// </summary>
        private static int PredictCrf(Cand from, Cand prev, double target)
        {
            double slope = CrfVmafSlope;
            if (prev != null && from.Vmaf >= 0 && prev.Vmaf >= 0 && prev.Crf != from.Crf)
            {
                double s = (prev.Vmaf - from.Vmaf) / (double)(prev.Crf - from.Crf);
                if (s > 0.5 && s < 6.0) slope = s;
            }
            int crf = (int)Math.Round(from.Crf - (target - from.Vmaf) / slope);
            return Math.Max(15, Math.Min(32, crf));   // x265 低于 15 是浪费，高于 32 是糊
        }

        /// <summary>按 CRF 的指数关系外推体积（<see cref="CrfByteRatio"/>）。</summary>
        private static long PredictBytes(Cand c, int crf)
        {
            if (crf == c.Crf) return c.Bytes;
            return (long)Math.Round(c.Bytes * Math.Pow(CrfByteRatio, crf - c.Crf));
        }

        /// <summary>外推「这一档如果刚好达到目标分，全片多大」—— 用来排精调优先级。</summary>
        private static long PredictBytesAt(Cand c, double target)
        {
            if (c.Vmaf < 0) return long.MaxValue;
            return PredictBytes(c, PredictCrf(c, null, target));
        }

        /// <summary>
        /// 压一小段并记账（<see cref="CompressAdvice.Tried"/> 与日志）。
        /// 失败返回 <c>null</c>，调用方跳过这一档即可 —— 单档失败不该让整次分析崩掉。
        /// </summary>
        private Cand ProbeOne(string path, int side, int ow, int oh, int crf,
                              double start, double len, double duration, double corr,
                              CompressAdvice rec, Action<string> log)
        {
            long est; double v, mb;
            if (!TryProbe(path, ow, oh, crf, start, len, duration, corr, out est, out v, out mb)) return null;
            rec.Tried++;
            log?.Invoke("　　　试压 " + ow + "×" + oh + " CRF" + crf + "　" + Num1(mb)
                      + " Mbps　预估 " + MbText(est) + "　实测 VMAF " + Num1(v) + "\r\n");
            return new Cand { Side = side, W = ow, H = oh, Crf = crf, Bytes = est, Vmaf = v, Mbps = mb };
        }


        /// <summary>
        /// 把源降到 cw×ch 再放大回原尺寸，与原片算 VMAF。
        /// 高 = 原尺寸里没有超出 cw×ch 的细节（放大出来的假高清）。
        /// </summary>
        private double RoundTripScore(string path, int w, int h, int cw, int ch, double start, double len)
        {
            int nt = Math.Max(1, Math.Min(Environment.ProcessorCount, 8));
            string logName = "vmaf_rt.json";
            string logFull = Path.Combine(Environment.CurrentDirectory, logName);
            try { if (File.Exists(logFull)) File.Delete(logFull); } catch { }

            string filter =
                "[0:v]split=2[ref][low];" +
                "[low]scale=" + cw + ":" + ch + ":flags=bicubic,setsar=1," +
                      "scale=" + w + ":" + h + ":flags=bicubic,setsar=1,format=yuv420p[down];" +
                "[ref]format=yuv420p[refv];" +
                "[down][refv]libvmaf=log_fmt=json:log_path=" + logName + ":n_threads=" + nt;

            string args = "-hide_banner -nostdin -ss " + start.ToString("0.###", CultureInfo.InvariantCulture)
                        + " -t " + len.ToString("0.###", CultureInfo.InvariantCulture)
                        + " -i \"" + path + "\" -lavfi \"" + filter + "\" -f null -";

            try
            {
                string err;
                if (!RunTool(args, out err)) return -1;
                if (!File.Exists(logFull)) return -1;
                var scores = ParseFrameScores(File.ReadAllText(logFull));
                if (scores == null || scores.Count == 0) return -1;
                double sum = 0;
                foreach (var v in scores) sum += v;
                return sum / scores.Count;
            }
            catch { return -1; }
            finally { try { if (File.Exists(logFull)) File.Delete(logFull); } catch { } }
        }

        /// <summary>原生边缘强度比「放大版」高多少 %（真 4K 通常 +50% 以上，放大出来的只有零点）。</summary>
        private double EdgeGain(string path, int w, int h, int cw, int ch)
        {
            // 只要 0.25 秒（59fps 下 15 帧）：这是整帧统计量的均值，15 帧的抖动不到 1%，
            // 而判据阈值是 30% —— 拿 1 秒只是白等四倍解码时间（4K 全尺寸 sobel 是大头，
            // 实测 0.5 秒一条要 4.2 秒）。
            double native = EdgeStrength(path,
                "scale=" + w + ":" + h + ":flags=bicubic,setsar=1", 0.25);
            double up = EdgeStrength(path,
                "scale=" + cw + ":" + ch + ":flags=bicubic,setsar=1," +
                "scale=" + w + ":" + h + ":flags=bicubic,setsar=1", 0.25);
            if (native <= 0.01 || up <= 0.01) return -1;
            return (native / up - 1) * 100;
        }

        /// <summary>压一小段样本（x265，与压缩页的编码参数一致：不给 preset，走 ffmpeg 默认）。</summary>
        private bool TryEncode(string src, string dst, int ow, int oh, int crf, double start, double len, out string err)
        {
            string vf = (ow > 0 && oh > 0) ? "-vf scale=" + ow + ":" + oh + ":flags=lanczos " : "";
            string args = "-hide_banner -nostdin -y -ss " + start.ToString("0.###", CultureInfo.InvariantCulture)
                        + " -t " + len.ToString("0.###", CultureInfo.InvariantCulture)
                        + " -i \"" + src + "\" " + vf
                        + "-an -sn -c:v libx265 -crf " + crf.ToString(CultureInfo.InvariantCulture)
                        + " -x265-params log-level=none -tag:v hvc1 \"" + dst + "\"";
            return RunTool(args, out err);
        }

        /// <summary>压一段样本 → 体积 / 码率 / 与源的 VMAF。临时文件无论成败都删。</summary>
        private bool TryProbe(string path, int ow, int oh, int crf, double start, double len,
                              double duration, double corr, out long estBytes, out double vmaf, out double mbps)
        {
            estBytes = 0; vmaf = -1; mbps = 0;
            string tmp = Path.Combine(Path.GetTempPath(), "ffm_sug_" + Guid.NewGuid().ToString("N") + ".mp4");
            try
            {
                string err;
                if (!TryEncode(path, tmp, ow, oh, crf, start, len, out err)) return false;
                long bytes = 0;
                try { bytes = new FileInfo(tmp).Length; } catch { }
                if (bytes <= 0) return false;
                // 🔴 /1e6：bytes*8/len 是 bps，对外一律说 Mbps
                mbps = bytes * 8.0 / len / 1e6;
                // 体积 = 样本码率 × 时长 × 修正系数
                //   · corr 保留为 1（见 Suggest 里 ③：按源码率波动折算已被实测推翻）
                //   · SegLenBias：短样本的码率天然偏高 —— 每段都以 IDR 开头，0.3 秒只有 18 帧，
                //     一个关键帧就能把整段码率顶上去。这是编码器结构决定的，跟内容无关，
                //     所以要折回 1 秒基准再乘时长。
                estBytes = (long)Math.Round(mbps * 1e6 / 8.0 * duration * corr / SegLenBias(len));
                vmaf = ScoreAgainstSource(path, tmp, ow, oh, start, len);
                return true;
            }
            finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
        }

        /// <summary>
        /// 短样本码率偏高多少倍（折算回 1 秒基准）。
        /// <para>
        /// 🔴 实测（1.mov 1080p CRF18）：0.3 秒样本 10.73 Mbps、0.5 秒 9.99、1 秒 9.40 ——
        /// 比值 1.14 / 1.06 / 1.00，与 1/len 几乎线性，所以取 <c>1 + 0.06·(1/len − 1)</c>。
        /// 成因是结构性的：每段都以一个 IDR 开头，0.3 秒只有 18 帧，一个关键帧就能把整段码率顶高。
        /// 不折回的话，「超快」档会把体积估高 14%（42.4 vs 37.2 MB），可能选错档。
        /// </para>
        /// </summary>
        private static double SegLenBias(double len)
        {
            if (len >= 1.0) return 1.0;
            return 1.0 + 0.06 * (1.0 / Math.Max(0.2, len) - 1.0);
        }

        /// <summary>试压片段与源的 VMAF（两边统一到试压尺寸；≥600 万像素用 4K 模型）。</summary>
        private double ScoreAgainstSource(string src, string enc, int ow, int oh, double start, double len)
        {
            int nt = Math.Max(1, Math.Min(Environment.ProcessorCount, 8));
            string logName = "vmaf_sug.json";
            string logFull = Path.Combine(Environment.CurrentDirectory, logName);
            try { if (File.Exists(logFull)) File.Delete(logFull); } catch { }

            // 🔴 算分尺寸必须**两边一致**：源是 4K、试压片段可能是 1080p，不统一就等于拿两种
            //    尺度比。（这也顺带解释了为什么「4K 成品缩到 1080 再评」会虚高 2~3 分 ——
            //    缩放本身把编码噪声低通掉了。）
            string model = (ow * (double)oh >= 6.0e6) ? ":model=version=vmaf_4k_v0.6.1" : "";
            string filter =
                "[0:v]setpts=PTS-STARTPTS,scale=" + ow + ":" + oh + ":flags=bicubic,format=yuv420p[refv];" +
                "[1:v]setpts=PTS-STARTPTS,scale=" + ow + ":" + oh + ":flags=bicubic,format=yuv420p[disv];" +
                "[disv][refv]libvmaf=log_fmt=json:log_path=" + logName + ":n_threads=" + nt + model;

            string args = "-hide_banner -nostdin -ss " + start.ToString("0.###", CultureInfo.InvariantCulture)
                        + " -t " + len.ToString("0.###", CultureInfo.InvariantCulture)
                        + " -i \"" + src + "\" -ss 0 -t " + len.ToString("0.###", CultureInfo.InvariantCulture)
                        + " -i \"" + enc + "\" -lavfi \"" + filter + "\" -f null -";

            try
            {
                string err;
                if (!RunTool(args, out err)) return -1;
                if (!File.Exists(logFull)) return -1;
                var scores = ParseFrameScores(File.ReadAllText(logFull));
                if (scores == null || scores.Count == 0) return -1;
                double sum = 0;
                foreach (var v in scores) sum += v;
                return sum / scores.Count;
            }
            catch { return -1; }
            finally { try { if (File.Exists(logFull)) File.Delete(logFull); } catch { } }
        }

        /// <summary>跑一次 ffmpeg，只关心成败（stderr 抽取），与 RunSegment 同样的防死锁写法。</summary>
        private bool RunTool(string args, out string err)
        {
            err = "";
            var psi = new ProcessStartInfo
            {
                FileName = _ffmpeg.FFmpegPath,
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            FFmpegService.LogSpawn("suggest " + args);

            var sb = new StringBuilder();
            var p = new Process { StartInfo = psi };
            int code = -1;
            try
            {
                p.Start();
                _proc = p;
                // 🔴 stderr 必须异步抽干，否则缓冲区写满会死锁（自检卡死的经典原因）
                p.ErrorDataReceived += (o, e) => { if (e.Data != null) sb.AppendLine(e.Data); };
                p.BeginErrorReadLine();
                p.BeginOutputReadLine();
                p.WaitForExit();
                code = p.ExitCode;
            }
            catch (Exception ex)
            {
                err = ex.Message;
                return false;
            }
            finally
            {
                _proc = null;
                try { p.Dispose(); } catch { }
            }
            err = Tail(sb).Trim();
            return code == 0 && !_cancelled;
        }

        /// <summary>按短边缩放到指定像素，宽高取偶数（yuv420p 要求）。</summary>
        private static void ScaleToShortSide(int w, int h, int shortSide, out int ow, out int oh)
        {
            double k = (double)shortSide / Math.Max(1, Math.Min(w, h));
            ow = Math.Max(2, (int)Math.Round(w * k));
            oh = Math.Max(2, (int)Math.Round(h * k));
            ow = ow / 2 * 2;
            oh = oh / 2 * 2;
        }

        private static string Num1(double v)
        {
            return v < 0 ? "--" : v.ToString("0.0", CultureInfo.InvariantCulture);
        }
    }
}
