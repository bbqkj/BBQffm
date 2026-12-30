using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Ffm.Models;
using Ffm.Services;

namespace Ffm
{
    /// <summary>快速剪辑模式（对应旧工程 radioButton1/2/3）</summary>
    public enum FastCutMode
    {
        /// <summary>帧同步（粗略-极速，流复制）</summary>
        FrameSync = 0,

        /// <summary>全段编码（精确-略慢，libx264/nvenc）</summary>
        FullEncode = 1,

        /// <summary>智能编码（关键帧对齐，精确-略快）</summary>
        Smart = 2
    }

    /// <summary>
    /// 应用核心：持有配置、服务、当前媒体状态、日志、命令队列与预览调度。
    /// 相当于旧工程 Form1 中与界面解耦的那部分逻辑。
    /// </summary>
    public sealed class AppCore
    {
        public static AppCore Instance { get; } = new AppCore();

        // ════════════════════════ 服务 ════════════════════════

        public FFmpegService Ffmpeg { get; }
        public MediaProbeService Probe { get; }

        private AppCore()
        {
            Ffmpeg = new FFmpegService();
            Probe = new MediaProbeService(Ffmpeg);
        }

        // ════════════════════════ 事件 ════════════════════════

        /// <summary>日志追加（参数为本次新增的文本片段）</summary>
        public event Action<string> LogAppended;

        /// <summary>进度变化：进度值(0-100)、百分比文字、明细文字</summary>
        public event Action<int, string, string> ProgressChanged;

        /// <summary>状态栏文字（耗时等）</summary>
        public event Action<string> StatusChanged;

        /// <summary>预览帧就绪</summary>
        public event Action<BitmapSource> PreviewFrameReady;

        /// <summary>开始载入新媒体（参数为路径）。界面据此清空旧预览并显示「正在处理」</summary>
        public event Action<string> MediaLoading;

        /// <summary>预览处理中状态变化（抓帧进行中为 true）。用来驱动预览框的转圈动画</summary>
        public event Action<bool> PreviewBusyChanged;

        /// <summary>吸附状态提示变化</summary>
        public event Action<string> SnapInfoChanged;

        /// <summary>吸附点位加载完成（毫秒，升序）</summary>
        public event Action<IList<double>> SnapPointsReady;

        /// <summary>视频信息加载完成（路径、时长ms、宽、高）</summary>
        public event Action<string, double, int, int> VideoLoaded;

        /// <summary>命令队列变化（待执行 / 已完成）</summary>
        public event Action QueueChanged;

        /// <summary>批处理跳过某项（路径、原因）。用于「失败 / 跳过列表」记录目标已存在这类情况</summary>
        public event Action<string, string> BatchSkipped;

        /// <summary>裁剪区域变化</summary>
        public event Action CropChanged;

        /// <summary>时间选区变化（起点文本、终点文本）</summary>
        public event Action<string, string> SelectionChanged;

        /// <summary>
        /// 预览策略变化（true = 已降级为「轻量预览」）。换视频时也会抛一次 false。
        /// 界面据此显示 / 收起预览框左上角那个提示徽标。
        /// </summary>
        public event Action<bool> PreviewStrategyChanged;

        /// <summary>
        /// ApplyPreviewSettings 跑完（R74）。宿主（压缩页）收到后**立刻**重拉一次时间轴的
        /// 「已缓存区段」—— 不用等 700ms 定时那一拍：改完「内存区间」回到压缩页，深色区段
        /// 应该马上反映当前缓存，而不是停留在切走之前的那一帧。
        /// </summary>
        public event Action PreviewSettingsApplied;

        /// <summary>当前视频是否走「轻量预览」（大像素率 / 单帧解码很贵时自动切换）。</summary>
        public bool HeavyPreview { get { return _heavyPreview; } }

        /// <summary>
        /// 预览缓存填充进度（0~100；-1 = 没有缓存 / 已关闭）。
        /// 由整片预解码那一路推 —— 界面右下角显示「缓存 42%」。
        /// </summary>
        public event Action<int> PreviewCacheProgressChanged;

        /// <summary>「降级预览」总开关（配置页勾选）。关掉后永远走普通策略。</summary>
        public bool HeavyPreviewEnabled { get; set; } = true;

        /// <summary>
        /// 「大视频磁盘缓存」（原「预览缓存」，配置页勾选，默认开）——**只管大视频（降级后）**：
        /// 空闲时把整片预解码落盘到 cache 目录，下次打开直接读盘。
        /// </summary>
        public bool PreviewCacheEnabled { get; set; } = true;

        /// <summary>
        /// 「普通视频磁盘缓存」（原「普通视频也缓存」，配置页勾选，默认开）——**只管普通视频**：
        /// 空闲时后台铺满整片落盘，之后拖动零解码。
        /// <para>
        /// 以前整片预解码只给「降级预览」（4K 那种）用，普通视频永远靠 8 秒预热段 + 现场单帧抓，
        /// 拖起来就是 2~3 帧/秒。但普通片铺满整片比 4K 便宜得多（实测 mid1440 60s 顺序解码 4.9s，
        /// 4K 17.1s），而「随手拖十几下」花掉的现场解码成本就够铺一整片了 —— 所以默认打开：
        /// 打开视频后空闲时后台铺满，之后拖动零解码。
        /// </para>
        /// 关掉的场合：片长很长（1 小时 4K ≈ 十几分钟后台解码）又不愿意让它占 CPU。
        /// </summary>
        public bool PreviewCacheAllVideos { get; set; } = true;

        // ══════════════ 内存缓存区间（R72，R73 改离散档位）══════════════
        //
        // 预热窗口的跨度原来写死（普通 8 秒 / 大视频 2 秒）；R72 给两块各一根滑块；
        // R73 按用户要求改成**离散档位**（不再 1 秒一格连续拉）：
        //   100ms / 200ms / 500ms —— 用来做「拖动跟手」的小窗口；
        //   1~10 秒（1 秒步进）—— 原有默认区间；
        //   20 / 30 / 60 / 120 / 240 / 300 / 600 秒 —— 10 秒以后的细档全部删掉，只留这些；
        //   滑块最左 = 1 帧（窗口只有一个取样点，等于不做区间预热）；
        //   滑块最右 = 全片 —— 整片全部铺进内存，走整片预解码那一路（类似磁盘缓存），
        //             右下角出现缓存进度条并带「·内存」后缀（磁盘那路显示「·磁盘」）。
        //
        // 存储格式（注册表 PREVIEW_MEMSPAN / HEAVY_MEMSPAN）：**毫秒**；0 = 1 帧；-1 = 全片。
        // 旧值是「秒」编码（600=全片、1~599=N 秒）—— LoadOptionsIntoCore 里做一次性迁移。

        /// <summary>内存区间的可选档位（毫秒，滑块从左到右；不含两端的「1 帧」「全片」）。</summary>
        public static readonly int[] MemorySpanChoices =
        {
            100, 200, 500,
            1000, 2000, 3000, 4000, 5000, 6000, 8000, 10000,
            20000, 30000, 60000, 120000, 240000, 300000, 600000
        };

        /// <summary>普通视频内存区间默认 8 秒（与 R68 之前写死的值一致）。</summary>
        public const int DefaultNormalMemSpanMs = 8000;
        /// <summary>大视频内存区间默认 2 秒（降级后预热窗口缩短，与旧版一致）。</summary>
        public const int DefaultHeavyMemSpanMs = 2000;

        /// <summary>普通视频的内存缓存区间（毫秒；0=1帧，-1=全片）。</summary>
        public int NormalMemorySpanMs { get; set; } = DefaultNormalMemSpanMs;
        /// <summary>大视频（降级后）的内存缓存区间（毫秒；0=1帧，-1=全片）。</summary>
        public int HeavyMemorySpanMs { get; set; } = DefaultHeavyMemSpanMs;

        /// <summary>当前模式（降级与否）的内存区间毫秒数。</summary>
        private int MemorySpanMsNow { get { return _heavyPreview ? HeavyMemorySpanMs : NormalMemorySpanMs; } }

        /// <summary>
        /// 「全片内存缓存」按钮（R76）的**会话级**需求开关：拖拽条上零散拖出来的缓存总有
        /// 小缺口（悬浮单帧彼此隔很远，合并显示看不出来），点一下就把整片剩下的缺口按
        /// 取样网格全部铺进内存（复用整片预解码那一路，用户一动就让路）。
        /// 不持久化 —— 换视频自动复位；区间档位拉到「全片」时它没有意义（本来就全片）。
        /// </summary>
        public bool MemoryFullDemand { get; set; }

        /// <summary>当前模式是否「内存缓存区间 = 全片」（整片铺进内存，走预解码进度条那一路）。
        /// R76 起包含「全片内存缓存」按钮的会话级需求。</summary>
        private bool MemoryFullWanted
        {
            get { return DurationMs > 0 && (MemorySpanMsNow < 0 || MemoryFullDemand); }
        }

        /// <summary>「全片内存缓存」按钮该不该显示：有视频、没在整片铺（档位全片或已点过按钮）、
        /// 内存也还没铺满过 —— 在铺/已满时按钮没意义，藏掉。</summary>
        public bool MemoryFullButtonVisible
        {
            get { return DurationMs > 0 && !MemoryFullWanted && !MemoryFullRaisedDiag; }
        }

        /// <summary>「全片内存缓存」按钮（R76）：把整片剩余缺口铺进内存。立即生效。</summary>
        public void StartMemoryFullCache()
        {
            if (DurationMs <= 0) return;
            MemoryFullDemand = true;
            AppendLog("预览缓存：全片内存缓存开始（把整片按取样网格铺进内存）", true, "缓存进度");
            ApplyPreviewSettings();
        }

        /// <summary>
        /// 配置页「全片内存缓存」勾选框（R108，注册表键 <c>CHECKBOX18</c>）——**持久**行为：
        /// 勾上以后每打开一部片子都自动把整片按取样网格铺进内存（等价每次都按一下
        /// <see cref="StartMemoryFullCache"/>），铺完拖动零解码。
        /// <para>
        /// 与 <see cref="MemoryFullDemand"/> 的分工：这个属性只表示「用户要不要」，
        /// 换片时不动；Demand 是「这一部片子现在要不要铺」，换片会被
        /// <see cref="ResetPreviewForNewFile"/> 清掉 → 所以载入完成时必须由
        /// <see cref="ApplyMedia"/> 按本属性重新提出要求（否则「自动」只在第一部片子上生效）。
        /// </para>
        /// </summary>
        public bool MemoryFullAuto { get; set; }

        /// <summary>
        /// 配置里「全片内存缓存」开关变化后立刻生效（配置页每次勾 / 取消都调）。
        /// <para>
        /// 没载入视频时什么都不做 —— 只记着，等 <see cref="ApplyMedia"/> 载入时自动铺。
        /// 取消勾选只是**停铺**：已经铺进内存的帧留着（它们照样加速拖动，扔掉没好处），
        /// 也不会碰「缓存区间」滑块 —— 滑块拉到「全片」时本来就该全片，与这个勾选框无关。
        /// </para>
        /// </summary>
        public void ApplyMemoryFullAuto()
        {
            if (DurationMs <= 0) return;
            if (MemoryFullDemand == MemoryFullAuto) return;
            MemoryFullDemand = MemoryFullAuto;
            if (MemoryFullAuto)
                AppendLog("预览缓存：全片内存缓存开始（配置已勾选，整片按取样网格铺进内存）", true, "缓存进度");
            ApplyPreviewSettings();
        }

        // ── 滑块下标 ↔ 毫秒 互转（配置页与核心共用一套档位表）──
        // 滑块下标：0 = 1 帧；1..Choices.Length = 对应档位；Choices.Length+1 = 全片。

        /// <summary>滑块下标 → 毫秒（0=1帧，-1=全片）。</summary>
        public static int SpanMsFromIndex(int idx)
        {
            if (idx <= 0) return 0;
            if (idx > MemorySpanChoices.Length) return -1;
            return MemorySpanChoices[idx - 1];
        }

        /// <summary>毫秒 → 最近的滑块下标（配置里存的是毫秒，滑块只能落在档位上）。</summary>
        public static int SpanIndexFromMs(int ms)
        {
            if (ms < 0) return MemorySpanChoices.Length + 1;
            if (ms == 0) return 0;
            int best = 1; long bestGap = long.MaxValue;
            for (int i = 0; i < MemorySpanChoices.Length; i++)
            {
                long gap = Math.Abs((long)MemorySpanChoices[i] - ms);
                if (gap < bestGap) { bestGap = gap; best = i + 1; }
            }
            return best;
        }

        /// <summary>滑块下标 → 显示文字（读数标签）。</summary>
        public static string SpanLabelOfIndex(int idx)
        {
            int ms = SpanMsFromIndex(idx);
            if (ms < 0) return "全片";
            if (ms == 0) return "1 帧";
            if (ms < 1000) return ms + "ms";
            return (ms / 1000) + " 秒";
        }

        /// <summary>
        /// 当前模式要不要开磁盘缓存 —— **两块各自独立、互不限制**：
        /// 大视频看「大视频磁盘缓存」，普通视频看「普通视频磁盘缓存」。
        /// </summary>
        private bool DiskCacheWantedNow
        {
            get { return _heavyPreview ? PreviewCacheEnabled : PreviewCacheAllVideos; }
        }

        // （CacheProgressKind 已挪到 ComputeCachePct 旁边 —— R76 起后缀与覆盖率同拍计算，
        //   见 _lastPctKind / CacheProgressKind 那一份。）

        /// <summary>当前预览缓存目录（绝对路径）。配置页改动后立即生效。</summary>
        public string PreviewCacheDir
        {
            get { return FfmConfig.CacheDirFull; }
        }

        // ══════════════ 两套预览参数（R70）══════════════
        //
        // 普通视频和大视频（降级后）的「宽度 / 预解帧密度 / 解码线程」各自独立：
        //   普通片解码便宜 → 默认 640 宽 · 10 帧/秒 · 线程不限；
        //   大视频单帧就要 1 秒 → 默认 640 宽 · 4 帧/秒 · 4 线程（旧版的档位）。
        // 这三个数同时决定预热网格、桶宽、内存缓存键和磁盘文件名 —— 所以切模式时必须
        // 整表作废内存缓存、重建磁盘索引（缓存文件名里带宽度和步长，天然落到另一个 .fpc）。

        /// <summary>普通视频的预览图宽度（160~640）。</summary>
        public int NormalPreviewWidth { get; set; } = FFmpegService.PreviewWidth;   // 640
        /// <summary>大视频（降级后）的预览图宽度（160~640）。</summary>
        public int HeavyPreviewWidth { get; set; } = FFmpegService.PreviewWidth;    // 640

        /// <summary>
        /// 当前**生效**的预览图宽度：降级时用大视频那套，否则用普通那套。
        /// 窄图 = 缓存文件小、JPEG 解码快、铺得快；代价是拖动时画面糊。
        /// </summary>
        public int PreviewFrameWidth
        {
            get
            {
                int w = _heavyPreview ? HeavyPreviewWidth : NormalPreviewWidth;
                if (w < 160) w = 160;
                if (w > 640) w = 640;
                return w;
            }
        }

        /// <summary>
        /// 预览帧 JPEG 质量（ffmpeg `-q:v`，越小越好）。**跟着宽度自动降**：
        /// 图越小越不需要高码率（160 宽用 q4 纯属浪费），这样"低分辨率"那一端是真的省。
        /// </summary>
        public int PreviewJpegQuality
        {
            get
            {
                int w = PreviewFrameWidth;
                if (w <= 200) return 14;
                if (w <= 280) return 11;
                if (w <= 360) return 9;
                if (w <= 480) return 7;
                if (w <= 560) return 5;
                return FFmpegService.PreviewJpegQuality;   // 4
            }
        }

        /// <summary>滑块最右一格 = 不限（R69）。</summary>
        public const int PreviewFpsUnlimited = 11;
        /// <summary>「预解帧密度」的默认档（帧/秒）。</summary>
        public const int DefaultPrefetchFps = 10;
        /// <summary>大视频（降级后）默认密度：R79 起与普通一致 = 10 帧/秒（旧版 4）。</summary>
        public const int DefaultHeavyFps = 10;
        /// <summary>大视频（降级后）默认解码线程：R79 起与普通一致 = 不限（旧版 4）。</summary>
        public static readonly int DefaultHeavyThreads = Math.Max(1, Environment.ProcessorCount);

        /// <summary>
        /// 预解帧密度（配置页滑块，1~10，**11 = 不限**）。
        /// <para>
        /// 实测过：同一段 8 秒 4K，`fps=4` 出 32 张用 5115ms，`fps=60` 出 480 张用 5360ms ——
        /// 耗时由「解多少帧」决定，取样密度几乎不要钱（`fps` 滤镜在解码之后才筛）。
        /// 所以「不限」不是奢侈选项，它就是「反正都解了，不如全留下」。
        /// </para>
        /// <para>
        /// 代价在**内存/磁盘**和**片长**上：30 帧/秒 × 12 分钟 = 21600 帧。内存有 256MB 预算、
        /// 磁盘单个视频 2GB 上限，都比帧数松得多，所以真正要防的只是「为整片付一次完整解码」。
        /// </para>
        /// </summary>
        /// <summary>普通视频的预解帧密度（1~10，11 = 不限）。默认 10。</summary>
        public int NormalPreviewFps { get; set; } = DefaultPrefetchFps;
        /// <summary>大视频（降级后）的预解帧密度（1~10，11 = 不限）。默认 4（旧版档位）。</summary>
        public int HeavyPreviewFps { get; set; } = DefaultHeavyFps;

        /// <summary>当前生效的密度滑块值（11 = 不限）。</summary>
        public int PreviewPrefetchFps
        {
            get
            {
                int f = _heavyPreview ? HeavyPreviewFps : NormalPreviewFps;
                if (f < 1) f = 1;
                if (f > PreviewFpsUnlimited) f = PreviewFpsUnlimited;
                return f;
            }
        }

        /// <summary>
        /// 实际取样帧率：<see cref="PreviewFpsUnlimited"/> = 跟视频自身帧率一致。
        /// 视频还没探测出来时按 30 算（`ApplyMedia` 里会再刷一次几何）。
        /// </summary>
        public int EffectivePrefetchFps
        {
            get
            {
                int f = PreviewPrefetchFps;
                if (f < PreviewFpsUnlimited) return f < 1 ? 1 : f;

                double src = FrameRate > 0 ? FrameRate : 30;
                int n = (int)Math.Round(src);
                if (n < 1) n = 1;
                if (n > 60) n = 60;
                return n;
            }
        }

        /// <summary>普通视频的解码线程数（1 ~ 逻辑核数，拉满 = 不限）。默认不限。</summary>
        public int NormalPreviewThreads { get; set; } = Environment.ProcessorCount;
        /// <summary>大视频（降级后）的解码线程数。R79 起默认不限（与普通一致；旧版 4）。</summary>
        public int HeavyPreviewThreads { get; set; } = DefaultHeavyThreads;

        /// <summary>当前生效的解码线程数（逻辑核数 = 不限）。</summary>
        public int PreviewDecodeThreads
        {
            get
            {
                int n = _heavyPreview ? HeavyPreviewThreads : NormalPreviewThreads;
                if (n < 1) n = 1;
                if (n > Environment.ProcessorCount) n = Environment.ProcessorCount;
                return n;
            }
        }

        /// <summary>
        /// 真正传给 ffmpeg 的 `-threads`：0 = 不传（不限，旧版行为）。
        /// 滑块拉到逻辑核数就是 0 —— 用户要的就是「往上拉，最高达到旧的值」。
        /// </summary>
        public int DecodeThreadOption
        {
            get
            {
                int n = PreviewDecodeThreads;
                if (n <= 0 || n >= Environment.ProcessorCount) return 0;
                return n;
            }
        }

        /// <summary>
        /// 预解码那一路的线程数：默认仍比交互抓帧更低（10 秒一段是持续解码，线程一多整机就满）；
        /// 但「不限」那一档跟随用户（= 0），否则滑块拉到最大就没意义了。
        /// </summary>
        public int PrefetchThreadOption
        {
            get
            {
                int d = DecodeThreadOption;
                if (d <= 0) return 0;
                return Math.Min(d, 2);
            }
        }

        /// <summary>
        /// 预解码的取样间隔（毫秒）与缓存桶宽（毫秒）—— 由 <see cref="RefreshPreviewGeometry"/> 算出来。
        /// 桶宽恒 ≤ 250（普通视频的预热网格就是 250，不能比它粗），密度大于 4 帧/秒时跟着变细。
        /// </summary>
        public int PrefetchStepMs { get { return _prefetchStepMs; } }

        /// <summary>
        /// 当前**实际生效**的缓存桶宽（R68 起恒等于「预解帧密度」推出来的取样步长）。
        /// <para>
        /// 历史：R65 曾让它「普通恒 250」，因为当时预热网格写死 250，而密度把桶改小 → 帧落不到桶里、
        /// 精确命中率崩到 40%；R67 让网格也跟着密度走；R68 把「步长 = 桶宽」定死 ——
        /// 三者（取样间隔 / 桶宽 / 预热网格，见 <see cref="WarmStepMs"/>）永远是同一个数，
        /// 于是查询可以只要**精确命中**，不需要任何「邻近帧兜底」。
        /// </para>
        /// </summary>
        public int PreviewBucketMs { get { return ActiveBucketMs; } }

        private int ActiveBucketMs
        {
            get
            {
                int b = _previewBucketMs;
                return b > 0 ? b : PreviewWarmStepMs;
            }
        }
        private int _prefetchStepMs = 250;
        private int _previewBucketMs = 250;
        /// <summary>
        /// 预览几何版本号：宽度或桶宽一变就 +1。<see cref="ApplyPreviewSettings"/> 拿它判断
        /// 「内存缓存里的帧还能不能用」—— 不能用就整表作废（键的语义已经变了）。
        /// </summary>
        private int _geoVersion;
        private int _geoApplied;

        /// <summary>
        /// 把「预解帧密度」翻译成 桶宽 + 取样间隔。
        /// <para>
        /// 约束：取样间隔必须是桶宽的整数倍，否则相邻两帧会落进同一个桶**互相覆盖**
        /// （3 帧/秒 → 333ms，落桶 0/250/500 就乱了）。所以桶宽取 min(250, 间隔)，
        /// 再把间隔向上取到桶宽的整数倍：1fps→1000（桶 250×4）、4fps→250、
        /// 6fps→167（桶 167）、10fps→100（桶 100）。
        /// </para>
        /// 桶宽变了必须作废内存缓存（键的语义变了），调用方负责。
        /// </summary>
        private void RefreshPreviewGeometry()
        {
            int fps = EffectivePrefetchFps;          // 11 = 不限 → 视频自身帧率
            if (fps < 1) fps = 1;
            if (fps > 60) fps = 60;

            int step = (int)Math.Round(1000.0 / fps);
            if (step < 10) step = 10;                // 60 帧/秒也有 16ms；10 只是防 0

            // R68：桶宽 == 取样步长，**不再套 250 上限**。
            // 原来桶宽恒 ≤250，密度调到 1~3 帧/秒时（步长 1000/500/333）网格比桶粗，
            // 只能靠「邻近帧兜底」把中间的桶糊过去 —— 那个兜底正是「画面不动、1 秒才换一张」的根源。
            // 现在两者同一个数，缓存里每一帧都正好落在自己的桶上，查询只认「精确命中」也不会漏。
            int bucket = step;
            if (bucket == _previewBucketMs && step == _prefetchStepMs) return;
            _previewBucketMs = bucket;
            _prefetchStepMs = step;
            _geoVersion++;
        }

        // ════════════════════════ 选项（对应旧工程配置页勾选项） ════════════════════════

        public bool FrameFitWindow { get; set; }
        /// <summary>日志是否实时写入文件（默认 <c>true</c>：R96 起一关就丢的问题不再有）</summary>
        public bool LogPersist { get; set; } = true;
        public bool RecycleSource { get; set; }
        public bool DelayedExecute { get; set; }
        public bool SuffixToMp4 { get; set; }
        public bool UniformResolution { get; set; }
        public bool SuffixToJpg { get; set; }
        public bool M3u8Mode { get; set; }
        public bool FastCutEnabled { get; set; }

        /// <summary>
        /// 输出视频编码的 id（见 <see cref="EncoderCatalog"/>）。
        /// <para>
        /// R89：取代旧版的 <c>UseNvenc</c> 布尔量。旧版把「h264 软编 / h264 硬编」写死在五处命令拼装里，
        /// 现在统一走这张表 —— 命令拼装只调 <see cref="VideoEncoderArgs"/> / <see cref="VideoQualityArgs"/>。
        /// </para>
        /// </summary>
        public string VideoEncoder { get; set; } = EncoderCatalog.DefaultId;

        /// <summary>
        /// 「记住拖拽吸附选项」（配置页 → 常规）。
        /// <para>
        /// 勾选：压缩页那个「拖拽吸附」谁下拉的档位跨视频、跨重启都保持 —— 载入新视频时**不**重置，
        /// 启动时按存档恢复。<br/>
        /// 不勾选（默认，与旧版一致）：每载入一个新视频都回到「关闭吸附」。
        /// </para>
        /// 只影响档位本身，不影响吸附行为（吸附点的探测与快照仍按所选档位走）。
        /// </summary>
        public bool RememberSnap { get; set; }
        public FastCutMode FastCut { get; set; } = FastCutMode.FullEncode;

        /// <summary>旋转选项值（对应 comboBox1 的 SelectedValue）</summary>
        public int Rotation { get; set; } = -1;

        /// <summary>
        /// 输出画质档位的 id（见 <see cref="QualityCatalog"/>）。
        /// <para>
        /// R92：CRF / CQ 是各编码器私有刻度，同一个数字在 x264 / x265 上是两个画质。
        /// 档位是「跨编码器同画质」的那一层抽象 —— 换编码时 <see cref="ApplyQualityLevel"/>
        /// 会把 <see cref="Crf"/> 重算成新编码对应的值，档位本身不变。
        /// 手改数字后落到 <see cref="QualityCatalog.CustomId"/>。
        /// </para>
        /// </summary>
        public string QualityLevel { get; set; } = QualityCatalog.DefaultId;

        /// <summary>
        /// 固定码率系数（<c>-1</c> = 不拼 <c>-crf</c> / <c>-cq</c>，交给编码器自己决定）。
        /// <para>
        /// 🔴 R92 起以它为准：<see cref="QualityLevel"/> 只是它的「档位视图」，
        /// 命令拼装永远只读这个值，不看档位。
        /// </para>
        /// </summary>
        public double Crf { get; set; } = -1;

        // ════════════════════════ 当前媒体 ════════════════════════

        public string InputPath { get; private set; } = "";
        public string OutputPath { get; set; } = "";
        public double DurationMs { get; private set; }
        public int VideoWidth { get; private set; }
        public int VideoHeight { get; private set; }

        /// <summary>
        /// 主视频轨的 codec_name（ffprobe 原始名：h264 / hevc / av1 / png …）。探测不出为空。
        /// 只用来显示（标题栏编码徽标），不参与任何命令拼装。
        /// </summary>
        public string SourceCodec { get; private set; } = "";

        /// <summary>当前载入的是图片（不是视频）。图片没有「视频编码器」这条线，徽标只写编码族名。</summary>
        public bool InputIsImage { get; private set; }

        /// <summary>
        /// 主视频轨记录的**编码器名**（ffprobe 的 <c>encoder</c> 标签原始值，如
        /// <c>Lavc61.21.100 h264_nvenc</c> / <c>Lavc61.21.100 libx265</c>）。
        /// 文件里没写这个标签时为空 —— 那就只能显示编码族，不猜软硬。
        /// </summary>
        public string SourceEncoder { get; private set; } = "";

        /// <summary>视频帧率（帧/秒）；未知为 0</summary>
        public double FrameRate { get; private set; }

        /// <summary>单帧时长（毫秒）；未知为 0。游标逐帧微调依赖它</summary>
        public double FrameDurationMs
        {
            get { return FrameRate > 0 ? 1000.0 / FrameRate : 0; }
        }

        /// <summary>是否支持逐帧微调</summary>
        public bool CanStepFrame { get { return FrameDurationMs > 0; } }

        /// <summary>当前任务描述（写日志用）</summary>
        public string CurrentState { get; set; }

        // ── 裁剪区域：起点 ──
        public int CropStartX { get; private set; }
        public int CropStartY { get; private set; }

        // ── 裁剪区域：终点 ──
        public int CropEndX { get; private set; }
        public int CropEndY { get; private set; }

        public int CropWidth { get { return CropEndX - CropStartX; } }
        public int CropHeight { get { return CropEndY - CropStartY; } }

        /// <summary>
        /// 输出短边（R102）：0 = 不缩放，保持原始分辨率；否则按**短边**缩到这个像素数。
        /// <para>
        /// 🔴 用短边而不是宽：竖屏 2160×3840 按宽缩到 1920 会得到 1920×3413（不是 1080p），
        /// 按短边缩才是 1080×1920，横竖两种朝向落在同一像素规模上（VMAF 评估也是这么算的）。
        /// </para>
        /// </summary>
        public int OutputShortSide { get; set; }

        /// <summary>
        /// 输出缩放的 vf 片段；不需要缩放返回 <c>null</c>。
        /// <para>
        /// 目标比源还大时**不放大**（放大只会变糊 + 浪费码率），直接返回 null。
        /// </para>
        /// </summary>
        public string OutputScaleFilter()
        {
            return ScaleFilterFor(VideoWidth, VideoHeight, OutputShortSide);
        }

        /// <summary>
        /// 缩放滤镜的**纯函数**版本（自检友好）：给定源宽高与目标短边，算出 vf 片段。
        /// <para>
        /// 竖屏（高 &gt; 宽）按宽缩、横屏按高缩 —— 因为「短边」在竖屏里就是宽。
        /// 用 <c>-2</c> 让 ffmpeg 按比例算另一边（保证偶数，yuv420p 要求）。
        /// </para>
        /// </summary>
        public static string ScaleFilterFor(int vw, int vh, int shortSide)
        {
            if (shortSide <= 0 || vw <= 0 || vh <= 0) return null;
            if (Math.Min(vw, vh) <= shortSide) return null;   // 不放大
            return vw <= vh
                ? "scale=" + shortSide + ":-2,setsar=1"
                : "scale=-2:" + shortSide + ",setsar=1";
        }

        /// <summary>重置裁剪区域</summary>
        public void ResetCrop()
        {
            CropStartX = CropStartY = 0;
            CropEndX = VideoWidth;
            CropEndY = VideoHeight;
            CropChanged?.Invoke();
        }

        /// <summary>设置裁剪起点（像素坐标，基于原始视频）</summary>
        public void SetCropStart(int x, int y)
        {
            x = Clamp(x, 0, VideoWidth);
            y = Clamp(y, 0, VideoHeight);

            // 终点还没建立（刚载入时是 0,0）：先把终点铺满整幅
            if (CropEndX <= 0) CropEndX = VideoWidth;
            if (CropEndY <= 0) CropEndY = VideoHeight;

            // 起点必须落在终点左上方：越界就把**起点**收回来，
            // 而不是反过来把终点弹回全画幅（那会把用户设好的终点清掉）。
            if (x >= CropEndX) x = Math.Max(0, CropEndX - 1);
            if (y >= CropEndY) y = Math.Max(0, CropEndY - 1);

            CropStartX = x; CropStartY = y;
            CropChanged?.Invoke();
        }

        /// <summary>设置裁剪终点（像素坐标，基于原始视频）</summary>
        public void SetCropEnd(int x, int y)
        {
            x = Clamp(x, 0, VideoWidth);
            y = Clamp(y, 0, VideoHeight);

            // 终点必须落在起点右下方：越界就把**终点**钳到起点之后，绝不反向修改起点。
            // （原实现在这里把 CropStartX/Y 归零，导致在预览上「取终点」点偏一下
            //   就把刚取好的起点清零 —— 用户反馈的"取终点起点会归零"。）
            if (x <= CropStartX) x = Math.Min(VideoWidth, CropStartX + 1);
            if (y <= CropStartY) y = Math.Min(VideoHeight, CropStartY + 1);

            CropEndX = x; CropEndY = y;
            CropChanged?.Invoke();
        }

        /// <summary>
        /// 一次设定整个裁剪矩形（框选）：两个角点由调用方随意给，这里自动归一化
        /// （左上→起点、右下→终点）。
        /// <para>
        /// 关键是**不与旧值做任何交叉钳制**：框选是"整体替换"，旧起点/终点无论落在哪里
        /// 都不该影响新框。若改用 SetCropStart + SetCropEnd 两步走，把框拖到旧起点左边时
        /// 第二步会被"终点必须大于起点"的守卫改掉（反之亦然），框就不是用户拖的那个了。
        /// </para>
        /// 保证宽高至少 1 像素，避免出现零面积裁剪区。
        /// </summary>
        public void SetCropRect(int x1, int y1, int x2, int y2)
        {
            int sx = Clamp(Math.Min(x1, x2), 0, VideoWidth);
            int sy = Clamp(Math.Min(y1, y2), 0, VideoHeight);
            int ex = Clamp(Math.Max(x1, x2), 0, VideoWidth);
            int ey = Clamp(Math.Max(y1, y2), 0, VideoHeight);

            if (ex <= sx) ex = Math.Min(VideoWidth, sx + 1);
            if (ey <= sy) ey = Math.Min(VideoHeight, sy + 1);

            CropStartX = sx; CropStartY = sy;
            CropEndX = ex; CropEndY = ey;
            CropChanged?.Invoke();
        }

        /// <summary>预览显示坐标 → 视频原始像素坐标（换算失败返回 false）</summary>
        private bool PreviewToVideo(double px, double py, double shownWidth, double shownHeight,
                                    out int x, out int y)
        {
            x = y = 0;
            if (VideoWidth <= 0 || VideoHeight <= 0 || shownWidth <= 0 || shownHeight <= 0) return false;

            x = (int)Math.Round(px * VideoWidth / shownWidth);
            y = (int)Math.Round(py * VideoHeight / shownHeight);
            return true;
        }

        /// <summary>手动设置裁剪矩形</summary>
        public void SetCrop(int sx, int sy, int ex, int ey)
        {
            CropStartX = Clamp(sx, 0, VideoWidth);
            CropStartY = Clamp(sy, 0, VideoHeight);
            CropEndX = Clamp(ex, 0, VideoWidth);
            CropEndY = Clamp(ey, 0, VideoHeight);
            CropChanged?.Invoke();
        }

        private static int Clamp(int v, int lo, int hi)
        {
            if (v < lo) return lo;
            if (v > hi) return hi;
            return v;
        }

        // ════════════════════════ 日志 ════════════════════════

        private readonly StringBuilder _logBuffer = new StringBuilder();
        private const int MaxLogChars = 400_000;

        public string LogText { get { return _logBuffer.ToString(); } }

        /// <summary>
        /// 追加日志（自动带时间戳与当前任务描述，并按需落盘）。
        /// <para>
        /// <paramref name="state"/> 为 null 时用 <see cref="CurrentState"/>；两者都空就用「空闲」——
        /// 否则空闲时打出来的行是 <c>【】</c>，用户看到就是一对方括号（R95）。
        /// </para>
        /// </summary>
        public void AppendLog(string arg, bool withHeader = true, string state = null)
        {
            if (string.IsNullOrEmpty(arg)) return;

            string log = withHeader
                ? DateTime.Now + " 【" + StateText(state) + "】 \r\n" + arg + " \r\n"
                : arg;

            if (_logBuffer.Length > MaxLogChars)
                _logBuffer.Remove(0, _logBuffer.Length - MaxLogChars / 2);

            _logBuffer.Append(log);

            if (LogPersist) WriteLogFile(log);
            RaiseSafe(() => LogAppended?.Invoke(log));
        }

        /// <summary>日志头里方括号的内容（绝不返回空串）</summary>
        private string StateText(string state)
        {
            string s = state;
            if (string.IsNullOrWhiteSpace(s)) s = CurrentState;
            return string.IsNullOrWhiteSpace(s) ? "空闲" : s.Trim();
        }

        /// <summary>清空显示面板（不清日志文件）</summary>
        public void ClearLogBuffer()
        {
            _logBuffer.Clear();
            RaiseSafe(() => LogAppended?.Invoke(null));
        }

        /// <summary>
        /// 读取日志文件内容（历史 + 本次会话都在里面）。
        /// <para>文件超过 4MB 时只读末尾 1.5MB：日志现在是**常开落盘**（R96），
        /// 跨会话一直追加，整读会把界面顶住。</para>
        /// </summary>
        public string ReadLogFile()
        {
            try
            {
                string filePath = LogFilePath;
                if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return "";

                var fi = new FileInfo(filePath);
                if (fi.Length <= 4L * 1024 * 1024)
                    return File.ReadAllText(filePath, Encoding.UTF8);

                using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    fs.Seek(-(long)(1.5 * 1024 * 1024), SeekOrigin.End);
                    using (var sr = new StreamReader(fs, Encoding.UTF8))
                    {
                        string tail = sr.ReadToEnd();
                        int nl = tail.IndexOf('\n');     // 第一行可能是半行，丢掉
                        return "（日志文件较大，只显示最近的部分）" + Environment.NewLine
                             + (nl >= 0 && nl + 1 < tail.Length ? tail.Substring(nl + 1) : tail);
                    }
                }
            }
            catch { }
            return "";
        }

        public string LogFilePath
        {
            get
            {
                string p = FfmConfig.LOG_PATH;
                return Path.IsPathRooted(p) ? p : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, p ?? "");
            }
        }

        /// <summary>日志文件写入锁 —— 画质评估的日志回调在后台线程，界面日志在主线程</summary>
        private readonly object _logFileLock = new object();

        /// <summary>
        /// 追加一段文本到日志文件（即时写盘：关掉程序也不丢）。
        /// <para>🔴 必须加锁：画质评估的回调走后台线程，两个 <see cref="FileStream"/> 同时以
        /// Append 打开会抛共享冲突，那一行就被 catch 悄悄吞掉（日志缺行最难查）。</para>
        /// </summary>
        private void WriteLogFile(string text)
        {
            if (string.IsNullOrEmpty(text)) return;

            try
            {
                string path = LogFilePath;
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

                lock (_logFileLock)
                {
                    // 统一换行：调用方传进来的多半已带 \r\n，不再额外加空行
                    File.AppendAllText(path, text.TrimEnd('\r', '\n') + "\r\n", new UTF8Encoding(false));
                }
            }
            catch { }
        }

        /// <summary>
        /// 开始一次记录：裁掉过大的历史文件，再写一行会话分隔。
        /// <para>日志默认常开落盘（R96），不裁的话文件会跨年无限长；分隔行让人分得清
        /// 哪几行是这次启动写的。</para>
        /// </summary>
        public void BeginLogSession()
        {
            if (!LogPersist) return;

            TrimLogFile();
            WriteLogFile("──────── " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " 启动 ────────");
        }

        /// <summary>日志文件超过 4MB 就只留末尾 1MB（按行对齐），返回是否裁过</summary>
        public bool TrimLogFile(long maxBytes = 4L * 1024 * 1024, long keepBytes = 1024 * 1024)
        {
            try
            {
                string path = LogFilePath;
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;

                var fi = new FileInfo(path);
                if (fi.Length <= maxBytes) return false;

                string tail;
                lock (_logFileLock)
                {
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        fs.Seek(-keepBytes, SeekOrigin.End);
                        using (var sr = new StreamReader(fs, Encoding.UTF8))
                        {
                            tail = sr.ReadToEnd();
                        }
                    }
                }

                int nl = tail.IndexOf('\n');
                if (nl >= 0 && nl + 1 < tail.Length) tail = tail.Substring(nl + 1);
                tail = "（更早的日志已省略）\r\n" + tail;

                lock (_logFileLock)
                {
                    File.WriteAllText(path, tail, new UTF8Encoding(false));
                }
                return true;
            }
            catch { return false; }
        }

        public void DeleteLogFile()
        {
            FileHelper.DeleteToRecycleBin(LogFilePath);
            FileHelper.DeleteFile(LogFilePath);
        }

        // ════════════════════════ 状态 / 进度 ════════════════════════

        private void RaiseSafe(Action action)
        {
            if (action == null) return;
            Dispatcher dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess()) action();
            else dispatcher.BeginInvoke(action);
        }

        public void ReportProgress(int value, string percent, string detail)
        {
            RaiseSafe(() => ProgressChanged?.Invoke(value, percent, detail));
        }

        public void ReportStatus(string text)
        {
            RaiseSafe(() => StatusChanged?.Invoke(text));
        }

        public void ReportSnapInfo(string text)
        {
            RaiseSafe(() => SnapInfoChanged?.Invoke(text));
        }

        // ════════════════════════ 预览 ════════════════════════
        //
        // 拖动时间轴时每动一下都要出新图，而每次抓帧 = ffmpeg 进程启动(约 65ms) + seek + 解码到
        // 目标帧，单帧实测约 140ms —— 拖动过程中根本跟不上，画面会「卡住不动」。
        //
        // 这里用「内存缓存 + 后台区间预热」把它压下去：
        //   · 后台以当前点为中心一次抓一整段（±4 秒 / 250ms 一帧 = 32 帧，实测约 300~400ms，
        //     摊到每帧约 10ms，比逐帧抓快一个数量级），切好后按 250ms 粒度放进缓存；
        //   · 前台请求先查缓存，命中就直接出图（零进程开销）—— 同一个区域来回拖就是「跟手」的；
        //   · 没命中才退回单帧抓取（约 140ms），抓到的帧同样进缓存，下次经过即命中。
        // 缓存只存 JPEG 字节（640 宽约 17KB/帧），显示时才解码；1200 帧约 20MB，可随时整体清空。
        //
        // ⚠️ 缓存是按 250ms 一档「量化」的，命中拿到的不一定是游标所指的那一帧（最多偏半档 ~125ms，
        //    退取邻近帧时更多）。所以**停下来之后还要补抓一帧精确的**（见 RefineLoop）。
        //    抓帧本身（`-ss` 在 `-i` 之前 = 输入定位）是帧精确的：ffmpeg 会退到前一个关键帧再
        //    往前解码丢弃，直到刚好落在请求的时刻上 —— 不是「逐关键帧」，两种方案都一样。
        //
        // 🔴 进程预算（R52 补丁四）：这块的**唯一**昂贵资源是「同时有几个 ffmpeg 在跑」——
        //    每个进程都是启动 + seek + 解码，而且是拿同一块磁盘在跟区间预热抢。
        //    因此三条铁律：
        //      ① 拖动 / 连发期间**一个进程都不起**（命中只吃缓存），只在停下来之后补精确帧；
        //      ② 任何"顺手抓一帧"的代码都必须先问「此刻是不是真的停下来了」；
        //      ③ 代际号只能作废**结果**，进程照样跑完 —— 想省资源只能少起进程。

        /// <summary>
        /// 缓存粒度（毫秒）：每个桶一帧。实际值由「预解帧密度」推出来（见 <see cref="RefreshPreviewGeometry"/>），
        /// 上限 250 —— 普通视频的预热网格就是 250ms，桶比它粗就会把相邻两帧挤进同一桶。
        /// </summary>
        /// <summary>
        /// 内存预览缓存的**字节预算**（R67，取代原来写死的 1200 帧）。
        /// <para>
        /// 写死帧数说不清「能存多久」：160 宽一帧才 2KB，1200 帧只占 2.5MB —— 等于白扔掉 99% 的可用内存；
        /// 640 宽一帧 31KB，1200 帧 37MB 又偏紧。按字节算才对得上真实容量。
        /// </para>
        /// <para>R73 起可在配置页自定义（两块各一个「内存上限」滑块，32MB~2GB，默认 256MB）：
        /// 普通/大视频各管各的，LRU 淘汰按当前模式取那份。</para>
        /// </summary>
        public const int DefaultMemoryBudgetMb = 256;
        /// <summary>内存上限滑块的下限 / 上限（MB）。</summary>
        public const int MemoryBudgetMinMb = 32;
        public const int MemoryBudgetMaxMb = 2048;

        /// <summary>普通视频的内存缓存上限（MB）。</summary>
        public int NormalMemoryBudgetMb { get; set; } = DefaultMemoryBudgetMb;
        /// <summary>大视频（降级后）的内存缓存上限（MB）。</summary>
        public int HeavyMemoryBudgetMb { get; set; } = DefaultMemoryBudgetMb;

        /// <summary>当前模式（降级与否）生效的内存缓存字节预算。</summary>
        private long MemoryBudgetBytesNow
        {
            get { return (long)(_heavyPreview ? HeavyMemoryBudgetMb : NormalMemoryBudgetMb) * 1024L * 1024L; }
        }
        /// <summary>帧数兜底：极小帧也别无限涨（防异常数据把字典撑爆）。</summary>
        private const int PreviewCacheMinFrames = 200;
        /// <summary>预热窗口的**时间跨度**（毫秒）—— 帧数由它除以步长得出，见 <see cref="WarmCount"/>。
        /// R72 起由配置页「内存缓存区间」滑块决定（普通默认 8 秒 / 大视频默认 2 秒），
        /// 这里只留 1 秒当「滑块没初始化」的兜底。</summary>
        private const int PreviewWarmSpanMs = 1000;
        /// <summary>
        /// 区间预热段的解码线程数（普通视频）。**故意压到 2**：
        /// 预热是后台锦上添花，用户拖拽时的单帧抓取才是第一优先。实测（1440p60）不限线程的预热段
        /// 会把 12 个逻辑核铺满，同期的单帧抓取从 300ms 掉到 2.7 秒 —— 画面反而更卡。
        /// </summary>
        private const int WarmStripThreads = 2;
        /// <summary>网格步长的**默认值**（毫秒）。真正的步长跟着「预解帧密度」走，见 <see cref="WarmStepMs"/>。</summary>
        private const int PreviewWarmStepMs = 250;
        /// <summary>
        /// 「处理中」遮罩的停稳判定窗口：抓帧开始后等这么久，期间没有新请求、又还没出图才举遮罩
        /// （见 <see cref="ArmBusyIfSettled"/>）。拖动途中鼠标事件间隔通常 &lt;50ms，所以不会误举。
        /// </summary>
        private const int PreviewSettleMs = 150;
        /// <summary>
        /// 悬浮预览两次抓帧之间的最小间隔。到点就直接抓 —— **不再「等鼠标停稳」**：
        /// 全片缩放下鼠标几乎一直处在移动中，等停稳等于永远不出图（浮窗里时间在跳、图却不动，
        /// 正是用户报的「悬浮比右侧预览卡很多」）。限流靠「单线程顺序执行 + 这个间隔」，
        /// 所以任意时刻最多一个 ffmpeg 在飞。
        /// </summary>
        private const int HoverMinGapMs = 100;

        // ── 自适应预览策略（R59：「重视频」自动降级）─────────────────────────────
        //
        // 背景：同样一套「单帧 + 8 秒预取」的命令，在 720p 上是 140ms / 0.3s，在
        // 2160×3840@60fps + 12 个关键帧的片子上是 1000ms / 2.5~4s —— 因为 `-vf fps=4`
        // 必须把 8 秒内的 480 帧全部解出来，而且每次定位都得从上一个关键帧追 300~420 帧。
        // 于是拖动时三条 ffmpeg（单帧 + 预取 + 精确补抓）叠在一起，把 12 个核全占了。
        //
        // 这里做的是「按实测成本降级」，不是按分辨率写死阈值：
        //   ① 载入时先按像素率静态预判一次（4K60 = 497 MPx/s，够快直接降级，不必等实测）；
        //   ② 之后每抓一帧记一次耗时，最近 N 笔的中位数超过阈值就降级 —— 长 GOP 的
        //      1080p 也能被抓到，而正常文件（实测 130~180ms）永远够不到阈值。
        // 降级只改三件事：预热窗口 8s→2s、预取给单帧让路、界面出「轻量预览」提示。
        // **命令本身一个字都没改**（取帧语义不变，只是少起几个进程、每段少抓几帧）。

        /// <summary>降级后预热窗口的时间跨度（2 秒）—— 帧数由它除以 <see cref="WarmStepMs"/> 得出。</summary>
        private const int HeavyWarmCount = 8;
        /// <summary>单帧耗时中位数达到它 → 认定这台机器上解这个片很贵。
        /// R78：350 → 700 —— 实测普通 1440p 随机抓一帧就要 300~400ms（追半个 GOP），
        /// 350 的门槛恰好卡在普通片的正常耗时上，悬浮几笔就误降级；且恢复门槛比它还低，
        /// 降进去就爬不出来。700 仍能接住真 4K（单帧 0.8~1.7s，且静态像素率门先拦一轮）。</summary>
        private const int HeavyFrameCostMs = 700;
        /// <summary>至少攒够这么多笔实测才做判定（避免第一笔冷启动把正常片误判）。</summary>
        private const int HeavySampleCount = 4;
        /// <summary>像素率（宽 × 高 × 帧率）达到它就直接降级：4K60 ≈ 497 MPx/s，1080p60 ≈ 124 MPx/s。</summary>
        private const double HeavyPixelRate = 250e6;
        /// <summary>轻量预览下，预热要等「这么久没有新请求」才开工（真停下才铺，别跟用户抢核）。</summary>
        private const int HeavyWarmIdleMs = 400;
        /// <summary>动态降级后，连续这么多笔干净样本都 &lt; 500ms 就退回普通策略（恢复门槛）。
        /// R78：220 → 500 —— 必须高于普通 1440p 的正常单帧耗时（300~400ms），
        /// 否则误降级进去的片子永远凑不齐恢复样本。</summary>
        private const int HeavyRecoverMs = 500;
        /// <summary>
        /// 轻量预览下给解码器限的线程数 —— 现在由配置页滑块决定（<see cref="DecodeThreadOption"/>）：
        /// 默认 4（4K HEVC 默认会开满 12 核），拉到逻辑核数就是不限（旧版行为）。
        /// </summary>
        private int HeavyDecodeThreads { get { return DecodeThreadOption; } }

        /// <summary>
        /// 区间预热段的线程数（R71）。
        /// <para>
        /// 大视频沿用 <see cref="HeavyDecodeThreads"/>（旧版就是 4）；普通视频取「用户滑块 与 2 的较小值」——
        /// 预热是后台锦上添花，R68 实测不限线程的预热段会把前台单帧从 300ms 饿到 2.7 秒，
        /// 所以这里**必须**限住；但用户把滑块拉到 1 时要真的变成 1（原来写死 <see cref="WarmStripThreads"/>，
        /// 滑块设 1 对预热段完全无效）。
        /// </para>
        /// </summary>
        private int WarmThreadOption
        {
            get
            {
                if (_heavyPreview) return HeavyDecodeThreads;
                int d = DecodeThreadOption;
                return d <= 0 ? WarmStripThreads : Math.Min(d, WarmStripThreads);
            }
        }
        /// <summary>
        /// R63：降级模式下**不再按时间节流出图**，改成「同一桶不重复刷、换桶立刻刷」。
        /// 原因：桶 100ms 的高密度档上，原来那层 100ms 时间闸门叠上 30~60ms 的请求粒度，
        /// 实测只剩 6.2 帧/秒 —— 比缓存自身的密度还低，用户看到的就是「缓存 100% 了拖动还卡」。
        /// 命中缓存时每帧只是一次 160~640 宽的 JPEG 解码（0.5~4ms），没必要再压。
        /// </summary>
        /// <summary>
        /// 降级模式下「缓存里这一帧离目标时刻多近，就不用再补抓精确帧」。
        /// 预解码网格是 250ms，最远差 125ms（肉眼在预览尺寸上看不出来），
        /// 但省下的是「每停一次就一条 4 线程 ffmpeg 跑 1 秒」。
        /// </summary>
        /// <summary>
        /// 「缓存里这一帧离目标时刻多近，就不用再补抓精确帧」—— 跟着缓存密度走：
        /// 250ms 档 → 130ms，500ms 档 → 255ms，1000ms 档 → 505ms（= 半格 + 5ms）。
        /// 否则低密度档下每次停下都会因为"超过 130ms"而补抓，把 CPU 又拉起来。
        /// </summary>
        private int RefineSkipMs { get { return PrefetchStepMs / 2 + 5; } }

        private readonly object _strategyLock = new object();
        private readonly Queue<int> _frameCosts = new Queue<int>();
        /// <summary>本视频是否已降级为「轻量预览」。volatile：三个取帧线程都会读。</summary>
        private volatile bool _heavyPreview;
        /// <summary>降级是「像素率静态判定」还是「实测动态判定」—— 静态的（真 4K）不允许自动恢复。</summary>
        private bool _heavyStatic;
        /// <summary>当前在飞的单帧抓取数（预热给它让路用）。</summary>
        private int _grabsInFlight;
        /// <summary>当前在飞的预取条数（判断一帧的耗时样本是否「干净」用）。</summary>
        private int _stripsInFlight;
        /// <summary>预热段里收到的帧数 / 真正写进缓存的帧数（排查「预热白跑」用，--cachetest 打印）。</summary>
        private int _stripFramesSeen, _stripFramesKept;
        /// <summary>预热段被「拖到别处」作废的次数。</summary>
        private int _stripAborts;
        /// <summary>上一次真正把画面换掉的时刻（降级模式下判断「同一桶要不要重复刷」用）。</summary>
        private int _lastShowTick;

        /// <summary>
        /// 上一次推上画面的缓存桶号（-1 = 还没有）。
        /// 降级模式下「同一桶不重复出图、换桶立刻出图」靠它 —— 见 PreviewLoop 的缓存命中分支。
        /// </summary>
        private long _lastShownBucket = -1;

        // ── 预览缓存命中诊断（只在 FFM_DBG=1 时开，每秒汇总一行到 spawn.log）──
        // 拖动时「到底是内存命中、磁盘命中还是没命中」光看现象分不清，必须数出来。
        private static readonly bool DbgOn = Environment.GetEnvironmentVariable("FFM_DBG") == "1";
        private int _dbgReq, _dbgMem, _dbgDisk, _dbgMiss, _dbgThrottle, _dbgShown;

        /// <summary>最近一笔请求到达的时刻（算「请求 → 出图」延迟用）。</summary>
        private int _pendingTick;

        /// <summary>诊断开关（界面侧也要写日志时用它判断）。</summary>
        public static bool DbgEnabled { get { return DbgOn; } }

        /// <summary>诊断日志（只在 FFM_DBG=1 时写 spawn.log）。</summary>
        public static void DbgLog(string s) { Dbg(s); }

        // 每秒一行的性能汇总（FFM_DBG=1）。**绝不能每帧写日志** ——
        // File.AppendAllText 每次都要 open/close，实测能把一次「纯内存命中」的循环迭代
        // 从 1ms 拖到 65ms，测出来的数全是日志的账。
        private int _perfReq, _perfIter, _perfShow, _perfMiss, _perfThrottle;
        private long _perfIterMs, _perfLookupMs, _perfDecodeMs, _perfUiMs;
        private int _perfUiCount, _perfTick;
        private readonly object _perfLock = new object();

        /// <summary>界面侧（MainWindow.OnPreviewFrame）每帧处理耗时。</summary>
        public void NoteUiFrame(int costMs)
        {
            if (!DbgOn) return;
            Interlocked.Add(ref _perfUiMs, costMs);
            Interlocked.Increment(ref _perfUiCount);
        }

        /// <summary>预览流水线每秒汇总：请求 / 迭代 / 出图 / 未命中 / 丢弃 + 各段耗时。</summary>
        private void PerfFlush(bool force = false)
        {
            if (!DbgOn) return;
            int now = Environment.TickCount;
            lock (_perfLock)
            {
                if (_perfTick == 0) { _perfTick = now; return; }
                if (!force && now - _perfTick < 1000) return;
                if (_perfReq + _perfIter + _perfShow + _perfMiss == 0) { _perfTick = now; return; }

                Dbg("PERF req=" + _perfReq + " iter=" + _perfIter + " show=" + _perfShow
                    + " miss=" + _perfMiss + " drop=" + _perfThrottle
                    + " iterMs=" + (_perfIter == 0 ? 0 : _perfIterMs / _perfIter)
                    + " lookMs=" + (_perfIter == 0 ? 0 : _perfLookupMs / _perfIter)
                    + " decMs=" + (_perfShow == 0 ? 0 : _perfDecodeMs / Math.Max(1, _perfShow))
                    + " uiN=" + _perfUiCount
                    + " uiMs=" + (_perfUiCount == 0 ? 0 : _perfUiMs / _perfUiCount)
                    + " bucket=" + _previewBucketMs);

                _perfReq = _perfIter = _perfShow = _perfMiss = _perfThrottle = 0;
                _perfIterMs = _perfLookupMs = _perfDecodeMs = 0;
                _perfUiMs = 0; _perfUiCount = 0;
                _perfTick = now;
            }
        }
        /// <summary>上一次 TryGetCachedAny 的来源：1 = 内存，2 = 磁盘。</summary>
        private int _dbgSrc;

        private void DbgCount(int kind)
        {
            switch (kind)
            {
                case 0: _dbgReq++; _perfIter++; break;
                case 1: _dbgMem++; break;
                case 2: _dbgDisk++; break;
                case 3: _dbgMiss++; _perfMiss++; break;
                case 4: _dbgThrottle++; _perfThrottle++; break;
                case 5: _dbgShown++; break;
            }
            PerfFlush();
        }

        /// <summary>
        /// 取一次缓存命中统计并清零（供 --cachetest 用）。
        /// 返回 [请求数, 内存命中, 磁盘命中, 未命中, 被出图节流丢弃, 实际出图]。
        /// </summary>
        public int[] TakeCacheStats()
        {
            var r = new[] { _dbgReq, _dbgMem, _dbgDisk, _dbgMiss, _dbgThrottle, _dbgShown };
            _dbgReq = _dbgMem = _dbgDisk = _dbgMiss = _dbgThrottle = _dbgShown = 0;
            return r;
        }

        /// <summary>
        /// 轻量预览下的 ffmpeg 闸门（全局只允许 **1 个** 解码进程）。
        /// <para>
        /// 前面那些「让路」条件都是**合作式**的（各自判断该不该上），但真实鼠标拖拽时请求
        /// 来得又密又碎，「谁先看到空闲谁上」之间总有缝：实测抓到一个采样点上
        /// `ffmpeg × 2`、整机 67%（12 线程两路并发，任务管理器看着就是 100%）。
        /// 这里改成**强制互斥**：拿不到就等（单帧优先，等之前先 CancelWarm 把预取掐死），
        /// 预取拿不到就直接放弃这一轮。宁可少抓一帧，也不允许两路解码同时跑。
        /// </para>
        /// </summary>
        private readonly SemaphoreSlim _ffmGate = new SemaphoreSlim(1, 1);
        /// <summary>单帧等闸门的上限（预取被掐死后通常几十毫秒就放行；超时也不再让用户干等）。</summary>
        private const int HeavyGateWaitMs = 4000;

        private readonly object _previewLock = new object();
        private string _previewPending;
        private double _previewPendingMs = -1;
        /// <summary>
        /// 这一笔请求要的是**精确帧**（R80，逐帧微调专用）。
        /// <para>
        /// 为什么需要：缓存是按桶存的（桶宽 = 取样步长），密度 10 帧/秒时 6 个视频帧共用一个
        /// 100ms 的桶 —— 按一下右键（16.7ms）仍然命中同一个桶，出的是**上一帧那张图**，
        /// 角标也跟着跳回桶边界。用户看到的就是「按一帧，画面纹丝不动」。
        /// 精确请求跳过「同桶过渡帧」这条捷径，直接要「就是这个时刻」的单帧帧；
        /// 已经精确缓存过的立刻出图（零解码），没有就交给单飞抓帧线程。
        /// </para>
        /// </summary>
        private bool _previewExact;
        private bool _previewRunning;
        private bool _previewBusy;
        /// <summary>当前这一笔请求是否已经出过图（出过就没必要再顶着「处理中」遮罩）。</summary>
        private bool _previewShown;
        /// <summary>抓帧代际号：每笔请求 +1，让上一轮在飞的「停稳判定」自动作废。</summary>
        private int _previewEpoch;
        private BitmapSource _lastFrame;

        private readonly object _frameCacheLock = new object();
        private readonly Dictionary<long, byte[]> _frameCache = new Dictionary<long, byte[]>();
        /// <summary>桶 → 该帧的**真实抓取时刻**（徽标按它显示，别再拿桶号当时间，桶号是被量化过的）。</summary>
        private readonly Dictionary<long, double> _frameCacheAt = new Dictionary<long, double>();
        /// <summary>
        /// 「这一桶装的是**单帧精确帧**」的桶集合。
        /// <para>
        /// 预取段是 `-ss` + `fps=4` 出来的，第 k 帧并不落在 start + k×250 上（实测偏 66.7ms），
        /// 所以它**永远不能当权威**；只有单帧抓的那张才是「这个时间点的确切画面」。
        /// 记住来源是为了让 <see cref="RefineLoop"/> 能安全跳过「同一时间点刚抓过」的重复劳动 ——
        /// 这条对所有视频都成立，且不损失任何精度。
        /// </para>
        /// </summary>
        private readonly HashSet<long> _frameCacheExact = new HashSet<long>();
        private readonly LinkedList<long> _frameCacheOrder = new LinkedList<long>();
        /// <summary>当前缓存里所有帧字节数之和（R67 按字节预算淘汰，见 <see cref="MemoryBudgetBytesNow"/>）。</summary>
        private long _frameCacheBytes;
        private string _frameCacheFilter;

        // ── R74：内存覆盖率（「拖拽条全部填满 → 缓存就绪 · 内存」用）──
        //
        // 区间不是全片时，整片预解码那一路不跑、进度条一直收着；但用户可以靠悬浮 / 拖动把
        // 整片一段段预热满 —— 铺满那一刻也应该像磁盘/全片那两路一样报「缓存就绪 · 内存」，
        // 并让「存入磁盘」按钮可用。这里维护一个 O(1) 的覆盖计数，不用每次全表扫。
        /// <summary>内存里落在 [0, 总桶数) 范围内的**去重桶数**（LRU 淘汰 / 清缓存时递减）。</summary>
        private long _memCovered;
        /// <summary>「内存铺满整片」这个条件已经成立了吗（粘住；LRU 淘汰后也不撤「就绪」标）。</summary>
        private bool _memFullRaised;
        /// <summary>「缓存就绪 · 内存」这条进度已经发出去了吗（只发一次）。</summary>
        private bool _memFullNotified;

        private readonly object _warmLock = new object();
        private string _warmPath;
        private double _warmMs = double.NaN;
        private string _warmFilter;
        private int _warmVersion;
        private int _warmDir;
        private bool _warmThreadStarted;
        /// <summary>
        /// 上一次**真正启动**预热的位置与时刻：同一段范围内不重复 Kick。
        /// 快速拖动时每笔未命中都 Kick 会把正在铺的段反复作废（永远铺不完，还不停起 ffmpeg）。
        /// </summary>
        private double _warmKickMs = -1;
        private int _warmKickTick;
        /// <summary>
        /// 最近一轮预热里**最早那个解码起点**（ms；-1 = 没跑过）。
        /// `--warmtest` 靠它证明「第二笔没有重解重叠段」——只看写入帧数是区分不出来的
        /// （R70 起缺口会被补满到一个整窗，帧数照样是一个窗口）。
        /// </summary>
        private double _lastWarmStartMs = -1;
        /// <summary>预热段是否正在跑（R68：跑着的时候新位置只排队，不打断）。</summary>
        private bool _warmBusy;
        /// <summary>预热段跑着期间，用户挪到的新位置（一段结束后接管）。</summary>
        private string _warmPendingPath;
        private double _warmPendingMs;
        private string _warmPendingFilter;
        private int _warmPendingDir;

        /// <summary>上一笔有效请求的毫秒值（算拖动方向用）。</summary>
        private double _lastReqMs = double.NaN;
        /// <summary>上一笔请求的时刻（<see cref="Environment.TickCount"/>）。隔太久说明是新的一段操作，方向要作废。</summary>
        private int _lastReqTick;
        /// <summary>
        /// 最后一次**真的要起 ffmpeg 解码一帧**的时刻（<see cref="Environment.TickCount"/>）。
        /// <para>
        /// 整片预解码（含「全片内存缓存」）的让路判据用这个，**不用** <see cref="_lastReqTick"/>。
        /// 区别就是 R110 要解决的事：拖在**已经缓存**的区域时，请求在 <see cref="PreviewLoop"/> 里
        /// 命中缓存直接出图，一帧都不用解、也抢不到后台铺片的 CPU / 闸门 —— 没有理由把它停掉。
        /// 原来按「有请求」判，只要在铺过的片子上拖一下，后台整片缓存就停 900ms，拖得勤一点
        /// 能一直停到松手之后（用户实感：「一拖拽就暂停自动缓存」）。
        /// </para>
        /// 只在真正去解码的两条路上刷新：<see cref="RequestAsyncGrab"/>（未命中缓存）与
        /// 时间解析失败的兜底同步抓帧。
        /// </summary>
        private volatile int _lastGrabTick;
        /// <summary>最近拖动方向：+1 往后 / -1 往前 / 0 未知。预热窗口按它非对称铺。</summary>
        private int _dragDir;

        // ── 精确补抓（停下来才抓） ─────────────────────────────────────────────
        // ⚠️ 血泪教训（R52 补丁三 → 补丁四）：**绝对不要在「每一次缓存命中」时去起一次抓帧**。
        //    拖动途中每一格都是命中，那样等于全程常驻一个 ffmpeg 在抓「注定被丢弃」的帧 ——
        //    实测 120 次按键的拖动（7.9 秒）起了 45 个进程，而它要抢的正是区间预热的那块磁盘。
        //    正确形态：拖动/连发期间**一个进程都不起**，只在「连续 PreviewSettleMs 没有新请求」
        //    之后抓一帧（或由时间轴拖拽结束事件直接唤醒，见 RequestRefineNow）。
        private readonly object _refineStartLock = new object();
        private bool _refineStarted;
        /// <summary>松手即抓：下一次补抓跳过静默等待，立刻开始（拖动结束事件用）。</summary>
        private bool _refineImmediate;

        // ── 悬浮预览取帧（停住才抓） ───────────────────────────────────────────
        private readonly object _hoverLock = new object();
        private bool _hoverStarted;
        /// <summary>最近一次悬浮想要的位置（-1 = 没有）。</summary>
        private double _hoverWantMs = -1;
        /// <summary>与 <see cref="_hoverWantMs"/> 配套的文件路径（抓帧线程用它，别在抓的时候再去读 InputPath）。</summary>
        private string _hoverWantPath;
        private Action<byte[]> _hoverOnFrame;
        /// <summary>悬浮预览的代际号（每次请求 +1）。⚠️ <see cref="HoverLoop"/> 已**不再**用它作废结果
        /// （原因见那里的注释）—— 仅留给「换文件 / 鼠标离开时间轴」这类需要整体作废的场合。</summary>
        private int _hoverSeq;
        /// <summary>上一次悬浮抓帧的起始时刻（<see cref="Environment.TickCount"/>），配合 <see cref="HoverMinGapMs"/> 节流。</summary>
        private int _hoverLastGrabTick;
        /// <summary>上一次悬浮已经抓过的位置：同一个位置只抓一次，不重复抓。</summary>
        private double _hoverLastGrabMs = -1;

        // ── 右侧预览的「单帧抓取」线程（R68）────────────────────────────────────
        //
        // 原来单帧抓取是**在 PreviewLoop 里同步**做的：抓一帧 100~200ms（4K 0.9~1.6s），
        // 这段时间里后续所有请求都只能排队 —— 哪怕它们全都能命中缓存。用户看到的就是
        // 「右边预览一顿一顿，反而时间轴上的悬浮小图更顺」（悬浮是命中就同步回调、抓帧另有线程）。
        // 现在拆开：PreviewLoop 只负责「查缓存 / 命中就出图」，抓帧交给这条线程，
        // 永远只抓**最新**的那个位置，单飞（任意时刻最多一个 ffmpeg）。
        private readonly object _grabLock = new object();
        private double _grabWantMs = -1;
        private string _grabWantPath;
        private string _grabWantFilter;
        private int _grabWantDir;
        /// <summary>抓完这一帧要不要顺手铺区间预热（逐帧微调不带 —— 见 <see cref="RequestPreviewExact"/>）。</summary>
        private bool _grabWantWarm = true;
        private bool _grabStarted;

        public BitmapSource LastFrame { get { return _lastFrame; } }

        /// <summary>最近一帧成功抓取的时间点文本（预览区右上角显示用）</summary>
        public string LastPreviewTimeText { get; private set; }

        public void RequestPreview(double ms)
        {
            RequestPreviewText(FileHelper.MsToTimeText(ms), ms);
        }

        /// <summary>
        /// 请求某一时间点的**精确帧**（R80 引入、R81 改为只在交互结束时调）。
        /// <para>
        /// 与 <see cref="RequestPreview(double)"/> 的区别只有一个：**不许拿同一桶里的旧帧顶上**。
        /// 缓存桶宽 = 取样步长（密度 10 帧/秒 → 100ms），一个桶装 6 个视频帧，走一帧只有
        /// 16.7ms —— 普通请求会一路命中同一个桶，画面看着完全不动。这里直取「就是这一刻」的
        /// 那一帧：已精确缓存过就零成本出图，否则抓一次。
        /// </para>
        /// <para>
        /// ⚠️ 一次帧精确 seek 就是 0.35~0.55s（1440p）/ 约 1s（4K），所以**只能用于
        /// 松手 / 松键的那一下**。按住方向键时每步都调它 = ffmpeg 闸门被占死，
        /// 同时刻的悬浮 / 拖动帧只能排队（R81 用户报的「悬浮变卡」）。
        /// 按住期间走 <see cref="RequestPreview(double)"/>（旧方案），松手再收尾。
        /// </para>
        /// </summary>
        public void RequestPreviewExact(double ms)
        {
            RequestPreviewText(FileHelper.MsToTimeText(ms), ms, true);
        }

        /// <summary>
        /// 请求某一时间点的预览帧。"最新请求优先"：拖拽过程中只渲染最后一帧，避免请求堆积导致的卡顿。
        /// </summary>
        public void RequestPreviewText(string timeText)
        {
            RequestPreviewText(timeText, -1);
        }

        /// <summary>带上毫秒值的请求（毫秒可用时走缓存，否则退化为直接抓帧）。</summary>
        private void RequestPreviewText(string timeText, double ms)
        {
            RequestPreviewText(timeText, ms, false);
        }

        /// <param name="exact">
        /// true = 这一笔要精确帧（逐帧微调，见 <see cref="_previewExact"/>）。
        /// </param>
        private void RequestPreviewText(string timeText, double ms, bool exact)
        {
            if (string.IsNullOrEmpty(InputPath)) return;

            bool startLoop = false;
            lock (_previewLock)
            {
                _previewPending = timeText;
                _previewPendingMs = ms;
                _previewExact = exact;
                _pendingTick = Environment.TickCount;
                if (DbgOn) _perfReq++;
                if (ms >= 0)
                {
                    // 记拖动方向：预热窗口按它非对称铺（往后拖就把后面的段备好），见 KickWarmer。
                    // 差 1ms 以内的抖动不改方向，免得原地微调把方向洗成 0；
                    // 隔了超过 1 秒才来的这一笔算「新的一段」→ 方向作废，回到对称铺法。
                    int now = Environment.TickCount;
                    bool sameRun = !double.IsNaN(_lastReqMs) && (now - _lastReqTick) <= 1000;
                    if (sameRun)
                    {
                        double d = ms - _lastReqMs;
                        if (d > 1) _dragDir = 1;
                        else if (d < -1) _dragDir = -1;
                    }
                    else
                    {
                        _dragDir = 0;
                    }
                    _lastReqMs = ms;
                    _lastReqTick = now;
                }
                if (!_previewRunning) { _previewRunning = true; startLoop = true; }
                // 唤醒所有等在 _previewLock 上的判定 —— 有新请求就说明还在动：
                // ① 停稳判定的等待者要让遮罩继续等；② 精确补抓的等待者要重新计时。
                // 必须用 PulseAll：现在有两个等待者，Pulse 只唤醒一个，另一个要等超时才醒。
                Monitor.PulseAll(_previewLock);
            }

            EnsureRefineLoop();   // 精确补抓的常驻判定线程（懒启动，只置一次标志）

            // ⚠️ 这里刻意**不举**「处理中」遮罩：拖时间轴时每一格都会走这条路，
            //    一举手遮罩就陪着整个拖拽全程闪，挡视线。
            //    真正的举手点在抓帧那一路 —— 只有「停稳了、却还没等到图」才举，
            //    见 ArmBusyIfSettled：拖动途中请求不停来，永远不会举。
            if (startLoop) Task.Run(new Action(PreviewLoop));
        }

        private void SetPreviewBusy(bool busy)
        {
            if (_previewBusy == busy) return;
            _previewBusy = busy;
            RaiseSafe(() => PreviewBusyChanged?.Invoke(busy));
        }

        // ── 预览帧缓存 ───────────────────────────────────────────────────────

        /// <summary>把毫秒量化到缓存桶（桶宽见 <see cref="ActiveBucketMs"/>：普通 250 / 降级按密度）。</summary>
        private long PreviewBucket(double ms)
        {
            int b = ActiveBucketMs;
            return (long)Math.Round(ms / b) * b;
        }

        /// <summary>
        /// 缓存键的「语境」变了就整表作废：滤镜（旋转/翻转）、帧宽度、网格步长。
        /// <para>
        /// 🔴 宽度必须算进去（R70）：普通视频和大视频是两套独立的宽度/密度，切模式时
        /// 桶号可能恰好相同，但里面的 JPEG 尺寸完全不同 —— 不清表就会出现「大图小图混着闪」。
        /// 步长同理：桶号是「毫秒 / 步长」，步长一变，同一个桶号指向的画面就变了。
        /// </para>
        /// 在缓存锁内调用。
        /// </summary>
        /// <summary>
        /// 内存缓存的「语境键」：滤镜 + 帧宽 + 网格步长。
        /// 🔴 三处必须用同一个算法（这里 / <see cref="PutCache"/> / <see cref="HasExactCached"/>）：
        ///    R70 只改了这里、没改另两处，结果 PutCache 的 `_frameCacheFilter == 纯 filter` 永远不等
        ///    → **预取写进来的帧全被丢掉**（--warmtest 报「写入 470 帧 / 内存 0 帧」）。
        /// </summary>
        private string CacheKeyOf(string filter)
        {
            return (filter ?? "")
                   + "|w" + PreviewFrameWidth.ToString(CultureInfo.InvariantCulture)
                   + "|s" + WarmStepMs.ToString(CultureInfo.InvariantCulture);
        }

        private void EnsureCacheFilterLocked(string filter)
        {
            string f = CacheKeyOf(filter);
            if (string.Equals(_frameCacheFilter, f, StringComparison.Ordinal)) return;
            _frameCache.Clear();
            _frameCacheAt.Clear();
            _frameCacheExact.Clear();
            _frameCacheOrder.Clear();
            _frameCacheBytes = 0;
            _frameCacheFilter = f;
            _memCovered = 0;
            _memFullRaised = false;
            _memFullNotified = false;
        }

        /// <summary>
        /// 只认「内存里正好是这一桶」的命中（不做邻近帧兜底）。
        /// 冷启动（刚打开视频 / 刚换档，内存缓存是空的）时，**必须先问它**：
        /// 否则邻近帧兜底会把 ±750ms 的范围整个挡住，磁盘上明明有精确帧也永远读不到。
        /// </summary>
        private bool TryGetCachedExact(double ms, out byte[] data, out double frameMs)
        {
            data = null; frameMs = 0;
            long bucket = PreviewBucket(ms);
            lock (_frameCacheLock)
            {
                if (!_frameCache.TryGetValue(bucket, out data)) return false;
                TouchCacheLocked(bucket);
                double at;
                frameMs = _frameCacheAt.TryGetValue(bucket, out at) ? at : bucket;
                return true;
            }
        }

        /// <summary>
        /// 内存里没有就看磁盘（上次运行留下的缓存）。命中即放进内存 —— 后续拖动走内存，更快。
        /// 只在「预览滤镜为空」时读盘：磁盘上的帧都是不带旋转/翻转的原始画面。
        /// <para>
        /// R76：**不再看磁盘开关** —— 只要这份 .fpc 的索引在（内存方式下也照常打开索引，
        /// 见 <see cref="PrepareDiskCache"/>），盘上有就拿，绝不重新解码；内存永远先查（两级顺序不变）。
        /// </para>
        /// </summary>
        private bool TryGetCachedFromDisk(double ms, string filter, out byte[] data)
        {
            data = null;
            if (!string.IsNullOrEmpty(filter)) return false;
            if (!DiskTryLoad(ms, out data)) return false;
            PutCache(ms, data, filter, false);
            return true;
        }

        /// <summary>
        /// 内存 → 磁盘两级查找（拖动时用的就是它）。**只认「正好这一桶」**，没有任何兜底。
        /// <para>
        /// 🔴 R68：删除「拿最近的一帧顶上」这条兜底（容差一度是 750ms，后来收到一个桶宽）。
        /// 它带来的是纯负面：请求 20350、缓存里只有 20100 时，它把 20100 那张填给界面 →
        /// 画面**看起来没动**（用户量到「很慢地移、隔 1 秒才刷一张」全靠它），
        /// 而出图去重又按桶判断，连「重复刷」都识别不出来 → 一整片区域看起来僵住。
        /// 现在的行为是：查不到就是查不到 → 调用方保持上一帧不动 + 让后台把这一带铺上，
        /// 铺好之前**宁可短暂停在旧画面**，也不塞一张时间不对的图。
        /// 前提：取样步长 == 桶宽（见 <see cref="RefreshPreviewGeometry"/>），网格上的帧一定落得进桶。
        /// </para>
        /// </summary>
        private bool TryGetCachedAny(double ms, string filter, out byte[] data, out double frameMs)
        {
            long bucket = PreviewBucket(ms);

            // ① 内存里正好这一桶
            if (TryGetCachedExact(ms, out data, out frameMs))
            {
                _dbgSrc = 1;
                return true;
            }

            // ② 磁盘上正好这一桶（冷启动走的就是这条）
            if (TryGetCachedFromDisk(ms, filter, out data))
            {
                _dbgSrc = 2;
                frameMs = bucket;
                DiskWarmWindow(bucket, filter);
                return true;
            }

            _dbgSrc = 0;
            data = null;
            frameMs = 0;
            return false;
        }

        // ── 冷启动的磁盘窗口预热 ──────────────────────────────────────────
        //
        // 刚打开视频时内存缓存是空的，拖动每一笔都要 read 一次磁盘。单次约 0.3~1ms 不算慢，
        // 但一次拖动几十上百笔就没必要了 —— 顺手把请求前后各 12 桶（10 帧/秒下 = ±1.2 秒）
        // 一口气读进内存，接下来这一片全是内存命中。
        private int _diskWarmBusy, _diskWarmLastTick;

        private void DiskWarmWindow(long centerBucket, string filter)
        {
            if (string.IsNullOrEmpty(InputPath)) return;
            if (!string.IsNullOrEmpty(filter)) return;
            lock (_diskLock) { if (_disk == null) return; }      // R76：有索引就读（不再要求开关）
            if (Environment.TickCount - _diskWarmLastTick < 120) return;
            if (Interlocked.CompareExchange(ref _diskWarmBusy, 1, 0) != 0) return;
            _diskWarmLastTick = Environment.TickCount;

            int step = ActiveBucketMs;
            Task.Run(() =>
            {
                try
                {
                    const int radius = 12;
                    for (int i = -radius; i <= radius; i++)
                    {
                        long b = centerBucket + (long)i * step;
                        if (b < 0) continue;
                        byte[] d;
                        if (!DiskTryLoadBucket(b, out d)) continue;
                        PutCache(b, d, filter, false);
                    }
                }
                catch { }
                finally { Interlocked.Exchange(ref _diskWarmBusy, 0); }
            });
        }

        private void TouchCacheLocked(long bucket)
        {
            _frameCacheOrder.Remove(bucket);
            _frameCacheOrder.AddFirst(bucket);
        }

        /// <summary>
        /// 把一段帧写进缓存（自动淘汰最久未用的）。
        /// <paramref name="ms"/> 是这一帧的真实抓取时刻（桶号由它量化出来，但显示要用它本身）。
        /// <paramref name="expectFilter"/> 用于挡住「跑到一半滤镜被换了」的旧帧 —— 对不上直接丢弃。
        /// <paramref name="exactFrame"/> true = 单帧精确抓取（可当权威，也让精确补抓能跳过）；
        /// false = 预取段里挑出来的一帧（时间有 66.7ms 级偏差，只当过渡）。
        /// </summary>
        private void PutCache(double ms, byte[] data, string expectFilter, bool exactFrame)
        {
            if (data == null || data.Length == 0) return;
            lock (_frameCacheLock)
            {
                if (!string.Equals(_frameCacheFilter, CacheKeyOf(expectFilter), StringComparison.Ordinal)) return;

                long bucket = PreviewBucket(ms);

                // 预取帧**不许盖掉**同一桶里已有的单帧精确帧：那张更准（差 0 毫秒而不是 66.7 毫秒），
                // 而且精确补抓正是靠这个「已经精确」的标记跳过重复抓取 —— 被预取帧一盖，标记就没了。
                if (!exactFrame && _frameCacheExact.Contains(bucket)) { TouchCacheLocked(bucket); return; }

                // R74：只有**新增**桶才推进覆盖计数 —— 解码抖动会让多帧落进同一个桶
                // （实测一段 300 帧的段有 300+ 次重复写），覆盖已有桶时 ++ 会把计数吹到总桶数之上。
                bool added = !_frameCache.ContainsKey(bucket);
                if (added) _frameCacheOrder.AddFirst(bucket);
                else { TouchCacheLocked(bucket); _frameCacheBytes -= _frameCache[bucket].Length; }
                _frameCache[bucket] = data;
                _frameCacheBytes += data.Length;
                _frameCacheAt[bucket] = ms;
                if (exactFrame) _frameCacheExact.Add(bucket);
                else _frameCacheExact.Remove(bucket);
                if (added && InMemoryCoverRange(bucket)) _memCovered++;

                // R67：按**字节预算**淘汰，不再按帧数 —— 160 宽一帧 2KB、640 宽 31KB，
                // 同样 1200 帧能差 15 倍内存，按帧数限等于让宽的片子吃亏、窄的白占。
                while (_frameCacheBytes > MemoryBudgetBytesNow
                       && _frameCache.Count > PreviewCacheMinFrames
                       && _frameCacheOrder.Count > 0)
                {
                    long last = _frameCacheOrder.Last.Value;
                    _frameCacheOrder.RemoveLast();
                    byte[] gone;
                    if (_frameCache.TryGetValue(last, out gone) && gone != null) _frameCacheBytes -= gone.Length;
                    _frameCache.Remove(last);
                    _frameCacheAt.Remove(last);
                    _frameCacheExact.Remove(last);
                    if (InMemoryCoverRange(last)) _memCovered--;
                }

                // R74/R75：内存把整片铺满（磁盘那路 / 全片那路都没在跑时，铺片全靠悬浮拖动的预热段）
                // → 报一次「缓存就绪 · 内存」，让「存入磁盘」按钮可用（与另两路同一套表现）。
                // R75：判定改用**合并覆盖**（与拖拽条画深色完全同一套语义）——
                // 原来要求「每个桶都有帧」，但快速拖动时悬浮单帧彼此隔 100ms 以上，
                // 桶与桶之间必有缺口；拖拽条靠 250ms 合并把缝糊掉显示成「全部变色」，
                // 逐桶计数却永远到不了 100% → 条已经全黑、就绪永远不出现（用户实测）。
                if (!_memFullRaised && MemoryMergedFullLocked()) _memFullRaised = true;
            }
            if (_memFullRaised && !_memFullNotified && !DiskCacheWantedNow && !MemoryFullWanted)
            {
                _memFullNotified = true;
                _lastPctKind = "内存";               // 这条 100% 数的是内存，别让后缀错挂成磁盘
                RaiseSafe(() => PreviewCacheProgressChanged?.Invoke(100));
            }
        }

        /// <summary>内存覆盖率总桶数：视频时长 ÷ 当前桶宽（时长或桶宽未知 → 0 = 不判定）。</summary>
        private long MemoryTotalBuckets()
        {
            if (DurationMs <= 0) return 0;
            int b = ActiveBucketMs;
            if (b <= 0) return 0;
            return (long)Math.Ceiling(DurationMs / (double)b);
        }

        /// <summary>这一桶算不算「整片覆盖」的范围。桶号是**毫秒值**（PreviewBucket 返回量化后的时刻），
        /// 上限 = 总桶数 × 桶宽（ceil 到网格），不是桶数本身。</summary>
        private bool InMemoryCoverRange(long bucket)
        {
            if (DurationMs <= 0) return false;
            int b = ActiveBucketMs;
            if (b <= 0) return false;
            long lastBucket = (long)Math.Ceiling(DurationMs / (double)b) * b;
            return bucket >= 0 && bucket < lastBucket;
        }

        // R75：铺满判定 = 合并覆盖。拖拽条上的深色区段怎么画的（PreviewCachedRanges 的 250ms 合并），
        // 这里就怎么判 —— 条上看已经连成一片从 0 到片尾，就该报「缓存就绪 · 内存」。
        // 只统计**内存**桶（磁盘上本来就落好了，不需要「存入磁盘」）。
        // 锁内调用（_frameCacheLock）。
        private bool MemoryMergedFullLocked()
        {
            if (DurationMs <= 0) return false;
            int step = ActiveBucketMs > 0 ? ActiveBucketMs : PreviewWarmStepMs;
            if (step <= 0 || _frameCache.Count == 0) return false;

            // 便宜预过滤：n 帧最多连成 n×(步长+250ms) 的链（每帧往前最多伸 250ms 的缝），
            // 链长不够片长就绝不可能满 —— 免得每写一帧都白排一次序（预热段写入很密）。
            if ((long)_frameCache.Count * (step + 250) < (long)DurationMs) return false;

            var keys = new List<long>(_frameCache.Keys);
            keys.Sort();
            const long mergeGap = 250;
            long chainStart = keys[0], chainEnd = keys[0] + step;
            for (int i = 1; i < keys.Count; i++)
            {
                long b = keys[i];
                if (b - chainEnd <= mergeGap)
                {
                    if (b + step > chainEnd) chainEnd = b + step;
                }
                else
                {
                    if (chainStart <= mergeGap && chainEnd >= DurationMs - mergeGap) return true;
                    chainStart = b; chainEnd = b + step;
                }
            }
            return chainStart <= mergeGap && chainEnd >= DurationMs - mergeGap;
        }

        /// <summary>
        /// 立刻重算一次「内存铺满」并按需补发「缓存就绪 · 内存」（R75）。
        /// PutCache 只在**写帧那一刻**判定 —— 如果用户是在磁盘缓存开着时拖满的（那时不通知），
        /// 之后才关掉磁盘开关，此后再没有新帧写入就永远错过；设置一应用就补查一次堵住这个缝。
        /// </summary>
        private void CheckMemoryFullNow()
        {
            if (DiskCacheWantedNow || MemoryFullWanted) return;
            bool raised = false;
            lock (_frameCacheLock)
            {
                if (!_memFullRaised && MemoryMergedFullLocked()) { _memFullRaised = true; raised = true; }
            }
            if (raised && !_memFullNotified)
            {
                _memFullNotified = true;
                _lastPctKind = "内存";
                RaiseSafe(() => PreviewCacheProgressChanged?.Invoke(100));
            }
        }

        /// <summary>内存覆盖率诊断：「已覆盖桶 / 总桶」（--spantest 用）。</summary>
        public string MemoryCoverageText
        {
            get
            {
                long total = MemoryTotalBuckets();
                long covered;
                lock (_frameCacheLock) covered = _memCovered;
                return covered + " / " + total;
            }
        }

        /// <summary>「内存铺满」标志位现状（--spantest 排查用）。</summary>
        public bool MemoryFullRaisedDiag { get { lock (_frameCacheLock) return _memFullRaised; } }

        /// <summary>当前进度条百分比（诊断用：--memfulltest 靠它抓「提前报 100%」）。</summary>
        public int CachePctDiag { get { return ComputeCachePct(); } }

        /// <summary>整片铺完标志（诊断用）。</summary>
        public bool PrefetchDoneDiag { get { lock (_prefetchLock) return _prefetchDone; } }

        /// <summary>整片预解码游标（毫秒，诊断用：--memfulltest 靠它看「铺片有没有被打断」）。</summary>
        public double PrefetchCursorDiag { get { lock (_prefetchLock) return _prefetchCursorMs; } }

        /// <summary>
        /// 「全片内存缓存」的**逐桶**覆盖率（0~100；没视频 / 没步长返回 -1）。
        /// <para>
        /// 与 <see cref="ComputeCachePct"/> 的口径不同：那里是「内存帧数 × 步长 ÷ 时长」，
        /// 用户拖拽顺手抓的零散帧、解码抖动对同一桶的重复写入都会把帧数灌高 —— 有洞也报 100%。
        /// 这里按取样网格逐桶点名，才是「拖到哪儿真的都有图」。给自检与补漏判定用。
        /// </para>
        /// </summary>
        public int MemoryGridCoveragePct
        {
            get
            {
                double dur = DurationMs;
                int step = PrefetchStepMs;
                int bucketMs = ActiveBucketMs;
                if (dur <= 0 || step <= 0 || bucketMs <= 0) return -1;

                int total = (int)Math.Ceiling(dur / step);
                if (total <= 0) return -1;

                // 网格点先归到真实缓存桶上（PreviewBucket 的量化规则）：步长比桶宽还小时，
                // 几个网格点会落进同一个桶，不去重就会把覆盖率算小、假报缺口。
                var keys = new HashSet<long>();
                for (int i = 0; i < total; i++)
                {
                    double at = i * (double)step;
                    keys.Add((long)Math.Round(at / bucketMs) * bucketMs);
                }

                int have = 0;
                lock (_frameCacheLock)
                {
                    foreach (long key in keys)
                        if (_frameCache.ContainsKey(key)) have++;
                }
                return ClampPct(have * 100.0 / keys.Count);
            }
        }

        /// <summary>「缓存就绪 · 内存」事件已发出标志位（--spantest 排查用）。</summary>
        public bool MemoryFullNotifiedDiag { get { return _memFullNotified; } }

        /// <summary>
        /// 缓存里是否已有一张「就是 <paramref name="ms"/> 这个时间点」的**单帧精确帧**。
        /// 只认单帧抓的（<see cref="_frameCacheExact"/>），预取帧永远不算 —— 精确补抓的意义就在于
        /// 把预取那点 66.7ms 的偏差补正，不能因为「桶号相同」就跳过。
        /// </summary>
        private bool HasExactCached(double ms, string filter)
        {
            lock (_frameCacheLock)
            {
                if (!string.Equals(_frameCacheFilter, CacheKeyOf(filter), StringComparison.Ordinal)) return false;
                long bucket = PreviewBucket(ms);
                double at;
                return _frameCacheExact.Contains(bucket)
                       && _frameCache.ContainsKey(bucket)
                       && _frameCacheAt.TryGetValue(bucket, out at)
                       && Math.Abs(at - ms) < 0.5;
            }
        }

        /// <summary>
        /// 取消正在跑的预热。轻量预览下单帧抓取之前先叫一声：4K 上「预取 + 单帧」两条并发
        /// 谁也快不了（实测单帧从 300~600ms 掉到 2237ms，整机 CPU 直接顶到 99%）。
        /// <para>
        /// ⚠️ 只把 version 改掉**不够**：预取要等到下一个 JPEG 分帧出来才发现自己该让路，
        /// 实测最长还能再啃 1.2 秒 4K。所以这里必须把进程本身掐死（<see cref="FFmpegService.CancelPreviewStrip"/>）。
        /// </para>
        /// </summary>
        private void CancelWarm()
        {
            lock (_warmLock) { _warmVersion++; _warmPath = null; _warmPendingPath = null; }
            Ffmpeg.CancelPreviewStrip();
        }

        /// <summary>换文件 / 换滤镜时整表清空。</summary>
        public void ClearPreviewCache()
        {
            _lastShownBucket = -1;
            lock (_frameCacheLock)
            {
                _frameCache.Clear();
                _frameCacheAt.Clear();
                _frameCacheExact.Clear();
                _frameCacheOrder.Clear();
                _frameCacheFilter = null;
                _frameCacheBytes = 0;
                _memCovered = 0;
                _memFullRaised = false;
                _memFullNotified = false;
            }
        }

        // ── 磁盘预览缓存（R61：单文件打包）──────────────────────────────────
        //
        // 内存缓存（LRU 1200 帧）只在本次运行有效，关掉程序就没了 —— 所以每个 4K 片子都要重新预解码。
        // 这里把预解码出来的帧顺手落盘，下次打开同一文件直接读盘：**零进程、零解码**，进度一载入就是 100%。
        //
        // 存储：**一个视频一个文件** `<缓存目录>\<视频名>_<8位指纹>.fpc`，
        //   记录 = [bucket:int64][len:int32][jpeg]，追加写；打开时扫一遍记录头建偏移索引，
        //   之后读一帧 = 一次 Seek + 一次 Read（比「一帧一个 jpg」少了几十次 open/close 和目录枚举）。
        //   只在「预览滤镜为空」（没开旋转/翻转）时落盘 —— 滤镜一变画面就全不一样。
        // 单个视频的缓存超过 <see cref="DiskCacheMaxBytes"/> 就只读不写。

        /// <summary>单个视频的磁盘缓存上限（超过就不再写新帧，只读已有的）。</summary>
        private const long DiskCacheMaxBytes = 2L * 1024 * 1024 * 1024;

        private readonly object _diskLock = new object();
        /// <summary>当前视频的磁盘缓存（null = 不可用）。</summary>
        private PreviewDiskCache _disk;
        /// <summary>建这份缓存时用的宽度 / 密度 —— 一变，旧文件里的帧尺寸和间隔就不对了，得重铺。</summary>
        private int _diskWidthUsed;
        private int _diskFpsUsed;
        /// <summary>已上报的缓存进度（避免同一个百分比反复刷界面）。</summary>
        private int _cachePct = -1;
        /// <summary>
        /// 上次给预解码（整片铺那一路）生效的设置签名（R73）。= 磁盘开关 + 全片开关 + 宽度 + 桶宽 + 缓存目录。
        /// <para>
        /// 🔴 为什么需要：ApplyPreviewSettings 每次都 CancelPrefetch（游标归 0、done 置 false），
        /// 改「内存区间」滑块也会走这里 —— 结果预解码从 0 重扫一遍、进度条归零重新爬，
        /// 用户看到的就是「明明是增量缓存，怎么改个滑块就重新缓存了」。签名没变就什么都不重置。
        /// </para>
        /// </summary>
        private string _prefetchSig;

        /// <summary>当前会影响整片预解码的设置签名（见 <see cref="_prefetchSig"/>）。</summary>
        private string PrefetchSignature()
        {
            return (DiskCacheWantedNow ? "D" : "") + (MemoryFullWanted ? "M" : "")
                 + "|" + PreviewFrameWidth + "|" + _previewBucketMs
                 + "|" + FfmConfig.CacheDirFull;
        }

        /// <summary>换视频时调用：打开（或创建）缓存文件、建索引、把「已缓存」报给界面。</summary>
        /// <param name="force">true = 磁盘那路没开也照样建（「存入磁盘」按钮用：内存铺好了想手动落盘）。</param>
        private void PrepareDiskCache(string path, bool force = false)
        {
            lock (_diskLock) { _disk = null; }
            _cachePct = -1;
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            // R76：磁盘那路没开也把**索引**打开（构造只扫索引，不建文件、不写盘）——
            // 盘上有旧缓存就拿来读（内存 → 磁盘两级，避免重复解码）；写盘另有开关把着
            //（DiskSave 看当前模式的磁盘开关，「存入磁盘」按钮走显式 force）。
            // 原来 `(!DiskCacheWantedNow && !force)` 直接 return → 内存方式下盘上有缓存也当没有，
            // 悬浮 / 拖动全靠现场解码（用户实测「内存缓存方式重复解码」就是它）。

            try
            {
                // 宽度 / 密度写进文件名：换档位就换一份缓存文件，绝不会把 640 宽的帧和 200 宽的帧混在一起。
                // （旧档位的文件留在目录里不删，用户可用「清空预览缓存」一次性清掉。）
                string file = Path.Combine(FfmConfig.CacheDirFull,
                    PreviewDiskCache.KeyFor(path)
                    + "_w" + PreviewFrameWidth.ToString(CultureInfo.InvariantCulture)
                    + "_s" + PrefetchStepMs.ToString(CultureInfo.InvariantCulture) + ".fpc");
                var cache = new PreviewDiskCache(file);

                // 兜一次「exe 同级 cache」：日志路径在旧版里就是相对名（ffm-log.txt），
                // 解析出来跟着**当前工作目录**走。从快捷方式 / 别的目录启动时 CWD 不是 exe 目录，
                // 上次那份缓存就"看不见"了 → 每条路都重新解码 4K，用户体感就是「复用缓存还是卡」。
                // 只读兜底，不搬文件、不改路径语义。
                if (cache.Count == 0 && string.IsNullOrEmpty(FfmConfig.CACHE_DIR))
                {
                    try
                    {
                        string alt = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                            FfmConfig.CACHE_DIR_DEFAULT, Path.GetFileName(file));
                        if (!string.Equals(alt, file, StringComparison.OrdinalIgnoreCase) && File.Exists(alt))
                            cache = new PreviewDiskCache(alt);
                    }
                    catch { }
                }

                // 档位变了 → 内存里那批是旧尺寸 / 旧间隔，一并作废（否则拖起来大小帧混着闪）
                // _diskWidthUsed == 0 表示本进程第一次建索引，此时内存缓存本来就是空的，别误报「已改动」
                if (_diskWidthUsed != 0 && (_diskWidthUsed != PreviewFrameWidth || _diskFpsUsed != EffectivePrefetchFps))
                {
                    ClearPreviewCache();
                    AppendLog("预览缓存：宽度/预解帧密度已改动，按新档重新铺（"
                              + PreviewFrameWidth + " 宽 / " + (1000.0 / PrefetchStepMs).ToString("0.#", CultureInfo.InvariantCulture) + " 帧每秒）", true, "缓存进度");
                }
                _diskWidthUsed = PreviewFrameWidth;
                _diskFpsUsed = EffectivePrefetchFps;

                lock (_diskLock) { _disk = cache; }
            }
            catch { }
        }

        /// <summary>
        /// 把当前内存缓存里的帧全部写入磁盘 .fpc（R73，右下角「存入磁盘」按钮）。
        /// <para>
        /// 使用场景：内存区间拉到全片、磁盘那路没开 → 整片已经铺进内存（进度条「·内存」），
        /// 此时点一下就能把这份缓存落盘，下次打开同一视频直接读盘、零解码。
        /// </para>
        /// 返回写入的帧数；当前带滤镜（旋转/翻转）时返回 -1（磁盘帧必须是不带滤镜的原始画面）。
        /// </summary>
        public int SaveMemoryCacheToDisk()
        {
            if (string.IsNullOrEmpty(InputPath)) return -1;
            // 磁盘上存的是「不带旋转/翻转的原始画面」，带滤镜的帧不能落盘
            if (!string.IsNullOrEmpty(PreviewVideoFilter())) return -1;

            // 磁盘那路没开也要建 .fpc（这正是这个按钮的意义：手动把内存的成果保存下来）
            PrepareDiskCache(InputPath, force: true);
            PreviewDiskCache cache;
            lock (_diskLock) { cache = _disk; }
            if (cache == null) return -1;

            int n = 0;
            lock (_frameCacheLock)
            {
                foreach (var kv in _frameCache)
                {
                    long bucket = kv.Key;
                    byte[] jpg = kv.Value;
                    if (jpg == null || jpg.Length == 0) continue;
                    if (cache.Contains(bucket)) continue;      // 磁盘已有这桶（上次存过）→ 跳过
                    if (cache.Append(bucket, jpg)) n++;
                }
            }
            if (n > 0) AppendLog("预览缓存：已把内存里的 " + n + " 帧存入磁盘（" + Path.GetFileName(cache.FilePath) + "）", true, "缓存进度");
            RaiseCacheProgress(true);
            return n;
        }

        /// <summary>把一帧落盘（预解码那一路调用；失败静默）。
        /// R76：**磁盘开关没开绝不写** —— 内存方式 / 「全片内存缓存」只铺内存，盘上不堆新帧
        ///（读盘不看开关，见 TryGetCachedFromDisk；写盘必须看，两件事分开）。</summary>
        private void DiskSave(double ms, byte[] jpg)
        {
            if (jpg == null || jpg.Length == 0) return;
            if (!DiskCacheWantedNow) return;
            PreviewDiskCache cache;
            lock (_diskLock) { cache = _disk; }
            if (cache == null) return;
            if (cache.Bytes > DiskCacheMaxBytes) return;      // 只读模式：不再往磁盘里堆
            cache.Append(PreviewBucket(ms), jpg);
        }

        /// <summary>
        /// 内存里没有时从磁盘取（命中即顺手放进内存，后续拖动就更快）。
        /// <para>
        /// 磁盘上的桶是**建这份缓存时**的桶（降级下按「预解帧密度」算，可能 100/167/250）。
        /// 如果当前按 250 的普通桶去查一份 100 网格的缓存，会几乎全 miss —— 明明磁盘里有
        /// 偏差 ≤50ms 的帧却读不到，普通模式就退化成「全靠现场抓帧」。所以精确桶 miss 之后，
        /// 再用建盘时那个桶试一次。
        /// </para>
        /// </summary>
        private bool DiskTryLoad(double ms, out byte[] data)
        {
            data = null;
            PreviewDiskCache cache;
            lock (_diskLock) { cache = _disk; }
            if (cache == null) return false;

            if (cache.TryGet(PreviewBucket(ms), out data)) return true;

            int diskBucket = _previewBucketMs > 0 ? _previewBucketMs : PreviewWarmStepMs;
            if (diskBucket != ActiveBucketMs)
            {
                long b = (long)Math.Round(ms / diskBucket) * diskBucket;
                if (cache.TryGet(b, out data)) return true;
            }
            return false;
        }

        /// <summary>按桶号直接读磁盘（窗口预热用；桶号已经是网格值，不再量化）。</summary>
        private bool DiskTryLoadBucket(long bucket, out byte[] data)
        {
            data = null;
            PreviewDiskCache cache;
            lock (_diskLock) { cache = _disk; }
            return cache != null && cache.TryGet(bucket, out data);
        }

        /// <summary>磁盘缓存里有多少帧（-1 = 没有可用缓存文件）。给 --cachetest 诊断用。</summary>
        public int PreviewDiskFrameCount
        {
            get
            {
                lock (_diskLock) return _disk == null ? -1 : _disk.Count;
            }
        }

        /// <summary>内存缓存里有多少帧。给 --cachetest / 排查「预热到底写没写进去」用。</summary>
        public int PreviewMemoryFrameCount
        {
            get { lock (_frameCacheLock) return _frameCache.Count; }
        }

        /// <summary>
        /// 当前「已经有预览帧」的时间区段，给时间轴画深色区段用（R71）。
        /// 内存 + 磁盘取并集 —— 磁盘上有的也算「拖过去能立刻出图」（冷启动时内存是空的）。
        /// <para>
        /// 返回半开区间 <c>[startMs, endMs)</c>：<c>start</c> 是桶时刻，<c>end</c> = 末桶时刻 + 一个桶宽。
        /// 相邻缺口 ≤ 2 个桶的直接并成一段（界面上缺一帧不值得留个缝）。
        /// <paramref name="fingerprint"/> 是这批区段的指纹：宿主每秒来问一次，指纹没变就不用重画。
        /// </para>
        /// </summary>
        public List<long[]> PreviewCachedRanges(out int fingerprint)
        {
            fingerprint = 17;
            var buckets = new List<long>(512);
            lock (_frameCacheLock) { foreach (long b in _frameCache.Keys) buckets.Add(b); }
            lock (_diskLock) { if (_disk != null) _disk.CopyBuckets(buckets); }
            if (buckets.Count == 0) return new List<long[]>();

            buckets.Sort();
            int step = ActiveBucketMs > 0 ? ActiveBucketMs : PreviewWarmStepMs;
            // 🔴 R71：合并阈值不能用「2 个桶宽」—— 桶宽跟着密度走，密度拉到 60fps 时
            // 桶只有 17ms，2 桶 = 34ms。悬浮扫过时间轴时，HoverLoop 每 100ms 抓一帧（单帧，
            // 节流 HoverMinGapMs=100），这些帧彼此隔 ~100ms >> 34ms，于是**每帧都单独成一段**，
            // 在 60 秒片缩到 1300px 的轨道上，17ms ≈ 0.4px —— 用户看到的就是「一条条看不见的细线」。
            // 改成**固定 250ms 时间阈值**：够把 100ms 间隔的扫过单帧连成可见区段；
            // 但不能再大（600ms 试过，会把相隔半秒多的零散帧也连成一大片，整条轨道糊成黑色）。
            long mergeGap = 250;
            var ranges = new List<long[]>();
            foreach (long b in buckets)
            {
                if (b < 0) continue;
                int n = ranges.Count;
                if (n > 0 && b - ranges[n - 1][1] <= mergeGap) ranges[n - 1][1] = b + step;
                else ranges.Add(new long[] { b, b + step });
            }

            unchecked
            {
                foreach (long[] r in ranges)
                {
                    fingerprint = fingerprint * 31 + (int)r[0];
                    fingerprint = fingerprint * 31 + (int)r[1];
                }
            }
            return ranges;
        }

        /// <summary>内存缓存覆盖的桶范围（诊断用）。</summary>
        public string PreviewMemoryRange
        {
            get
            {
                lock (_frameCacheLock)
                {
                    if (_frameCache.Count == 0) return "空";
                    long lo = long.MaxValue, hi = long.MinValue;
                    foreach (long k in _frameCache.Keys) { if (k < lo) lo = k; if (k > hi) hi = k; }
                    return lo + " ~ " + hi + "（" + _frameCache.Count + " 帧）";
                }
            }
        }

        /// <summary>预热段统计：收到帧 / 写入缓存 / 被作废（--cachetest 打印）。</summary>
        public string PreviewStripStats
        {
            get { return "段帧 收到 " + Volatile.Read(ref _stripFramesSeen) + " / 写入 " + Volatile.Read(ref _stripFramesKept) + " / 作废 " + Volatile.Read(ref _stripAborts); }
        }

        /// <summary>本轮预热实际写进缓存的帧数（--warmtest 用）。</summary>
        public int PreviewStripKept { get { return Volatile.Read(ref _stripFramesKept); } }

        public void ResetStripStats()
        {
            Interlocked.Exchange(ref _stripFramesSeen, 0);
            Interlocked.Exchange(ref _stripFramesKept, 0);
            Interlocked.Exchange(ref _stripAborts, 0);
            lock (_warmLock) { _lastWarmStartMs = -1; }
        }

        /// <summary>最近一轮预热最早从哪一刻开始解（ms；-1 = 没跑过）。--warmtest 用。</summary>
        public double PreviewLastWarmStartMs { get { lock (_warmLock) return _lastWarmStartMs; } }

        /// <summary>当前生效的两套参数快照（自检日志用）。</summary>
        public string PreviewTuningInfo
        {
            get
            {
                return "普通 " + NormalPreviewWidth + "宽/" + NormalPreviewFps + "fps/" + NormalPreviewThreads + "线程"
                     + " · 大视频 " + HeavyPreviewWidth + "宽/" + HeavyPreviewFps + "fps/" + HeavyPreviewThreads + "线程"
                     + " · 当前 " + (PreviewFrameWidth) + "宽/" + (1000.0 / Math.Max(1, WarmStepMs)).ToString("0.#", CultureInfo.InvariantCulture)
                     + "fps/预热 " + WarmCount + " 帧/降级=" + (_heavyPreview ? "是" : "否");
            }
        }

        /// <summary>预热线程是否还有活（--warmtest 用它等待「这一笔铺完」）。</summary>
        public bool PreviewWarmBusy
        {
            get { lock (_warmLock) return _warmBusy || _warmPath != null || _warmPendingPath != null; }
        }

        /// <summary>
        /// 自检用：在指定时刻触发一次区间预热（等价于悬浮 / 拖动停下后的「补铺这一带」）。
        /// 只给 <see cref="SelfTest.RunWarmTest"/> 调，界面路径走 <see cref="KickWarmer"/>。
        /// </summary>
        public void WarmPreviewAt(double ms, int dir)
        {
            if (string.IsNullOrEmpty(InputPath)) return;
            KickWarmer(InputPath, ms, PreviewVideoFilter(), dir);
        }

        /// <summary>最近一次覆盖率计算用的后缀（「内存」/「磁盘」）：进度条 percentage 和后缀
        /// 必须**同一拍**算出来才不会错配 —— 事件只带 pct，后缀由界面随后读这个属性。</summary>
        private volatile string _lastPctKind = "内存";

        /// <summary>进度条后缀（R72 引入、R76 改随覆盖率一起算）：这批百分比数的是内存还是磁盘。</summary>
        public string CacheProgressKind { get { return _lastPctKind; } }

        /// <summary>内存缓存里现有多少帧（R77：「存入磁盘」按钮只在**内存里真有货**时显示）。</summary>
        public int MemoryCacheFrameCount { get { lock (_frameCacheLock) return _frameCache.Count; } }

        /// <summary>「全片内存缓存」是不是正在铺（区间=全片或点了按钮，还没铺完）。
        /// 铺的半路上「存入磁盘」没意义（后面还在补帧）→ 界面把它藏掉，铺完报
        /// 「缓存就绪 · 内存」后再给。</summary>
        public bool MemoryFillInProgress
        {
            get { return PrefetchWanted && !DiskCacheWantedNow && !_prefetchDone; }
        }

        /// <summary>当前缓存覆盖率（0~100；-1 = 没视频 / 什么都没有）。
        /// R76：空闲时（两路预解码都不在铺）也照常报。
        /// R77 重写：覆盖率**统一按「盘 ∪ 内存」的桶数**算 —— 两条铺路都做差集，桶数就是真实覆盖。
        /// 这样点「全片内存缓存」把游标拽回 0 重走时，百分比**不再打回 0 重爬**（已缓存的部分
        /// 一帧都不重解，百分比也不该倒退重走一遍 —— 用户看到的「好像全量重缓存了」就是游标
        /// 制百分比在重走）。铺完（_prefetchDone）钉在 100，内存被 LRU 淘汰几帧也不倒退。</summary>
        private int ComputeCachePct()
        {
            double dur = DurationMs;
            if (dur <= 0) return -1;

            int diskCount;
            lock (_diskLock) { diskCount = _disk == null ? 0 : _disk.Count; }

            // 后缀先定 —— 这批百分比数的是什么：
            // ① 全片内存缓存 / 区间=全片 → 「内存」（R110：这时百分比**只数内存**，见下）；
            // ② 磁盘那路在写（开关开着）→ 「磁盘」；
            // ③ 空闲 → 盘上有货就说「磁盘」（存入磁盘后「就绪」跟着变 ·磁盘），否则「内存」。
            if (MemoryFullWanted) _lastPctKind = "内存";
            else if (DiskCacheWantedNow) _lastPctKind = "磁盘";
            else _lastPctKind = diskCount > 0 ? "磁盘" : "内存";

            // 一帧代表「一个取样间隔」的时间跨度：密度 1 帧/秒时桶仍是 250ms，但每帧覆盖
            // 1000ms，用桶宽算会把覆盖率算小 4 倍。
            int step = PrefetchStepMs > 0 ? PrefetchStepMs : ActiveBucketMs;
            if (step <= 0) return _prefetchDone ? 100 : -1;

            // 🔴 R110：「全片内存缓存」铺的时候，百分比**只能数内存**。
            // 原来所有模式统一按「盘 ∪ 内存」算 —— 手动拖拽抓的帧会顺手落盘，只要盘上凑够一批，
            // union 就能被顶到 100%，界面立刻报「缓存就绪」，可内存里只铺了个零头、后台还在解码。
            // 这正是「有的时候还没缓存完就显示缓存完了，手动拖拽介入后触发」。
            // 全片内存要的是「内存里真有」，所以 100 只能由「游标走完 + 内存覆盖」给出。
            if (MemoryFullWanted)
            {
                int memCount;
                lock (_frameCacheLock) memCount = _frameCache.Count;
                int memPct = ClampPct(memCount * (double)step * 100.0 / dur);
                if (memPct >= 100 && _prefetchDone) return 100;   // 真铺满（游标走完 + 每桶都有帧）
                return memPct > 99 ? 99 : memPct;                 // 没铺完 → 封顶 99，不报「就绪」
            }

            if (_prefetchDone) return 100;

            // 盘上帧数 + 内存里**盘上没有**的桶数（按桶求并集：悬浮命中盘的帧会复制进内存，
            // 直接相加会重复计数）。
            long union = diskCount;
            List<long> memKeys;
            lock (_frameCacheLock) { memKeys = new List<long>(_frameCache.Keys); }
            PreviewDiskCache disk;
            lock (_diskLock) { disk = _disk; }
            if (disk != null)
            {
                foreach (long b in memKeys)
                    if (!disk.Contains(b)) union++;
            }
            else union += memKeys.Count;

            return ClampPct(union * (double)step * 100.0 / dur);
        }

        private static int ClampPct(double v)
        {
            int pct = (int)Math.Round(v);
            if (pct < 0) pct = 0;
            if (pct > 100) pct = 100;
            return pct;
        }

        private void RaiseCacheProgress(bool force = false)
        {
            int pct = ComputeCachePct();
            if (!force && pct == _cachePct) return;
            if (!force && _cachePct >= 0 && Math.Abs(pct - _cachePct) < 2 && pct < 100) return;
            _cachePct = pct;
            RaiseSafe(() => PreviewCacheProgressChanged?.Invoke(pct));
        }

        /// <summary>给宿主的定时刷新用（R76）：空闲内存覆盖的百分比会随悬浮/拖动慢慢涨，
        /// 没有人定时来问就永远不变。内部自带去重（百分比没动就不发事件）。</summary>
        public void RefreshCacheProgress()
        {
            RaiseCacheProgress();
        }

        /// <summary>给配置页用：整个预览缓存目录的占用（字节）。</summary>
        public long PreviewCacheDiskBytes
        {
            get
            {
                try
                {
                    string root = FfmConfig.CacheDirFull;
                    if (!Directory.Exists(root)) return 0;
                    long total = 0;
                    foreach (string f in Directory.EnumerateFiles(root, "*.fpc", SearchOption.AllDirectories))
                    {
                        try { total += new FileInfo(f).Length; } catch { }
                    }
                    return total;
                }
                catch { return 0; }
            }
        }

        // ── 自适应预览策略（重视频降级） ───────────────────────────────────────

        /// <summary>
        /// 预热 / 缓存网格的步长（R67）= 当前密度步长；R68 起**不再套 250 上限**——
        /// 必须与桶宽完全相等，否则低密度档（1~3 帧/秒）的帧会落在桶与桶之间，只能靠兜底糊。
        /// 原来这里写死 <see cref="PreviewWarmStepMs"/>，于是「预解帧密度」滑块只对降级模式的
        /// 整片预解码生效 —— 普通视频和悬浮预览永远是 4 帧/秒，密度调到 10 也没反应。
        /// </summary>
        private int WarmStepMs
        {
            get
            {
                int b = _previewBucketMs;
                return b > 0 ? b : PreviewWarmStepMs;
            }
        }

        /// <summary>
        /// 本视频预热一次抓多少帧：跨度 = 配置页「内存缓存区间」滑块（R73 离散档位；默认普通 8 秒 / 大视频 2 秒），
        /// 帧数 = 跨度 ÷ 步长。1 帧档时窗口只剩一个取样点 —— 等于不做区间预热；
        /// 全片档时跨度 = 视频长度（整片铺满由整片预解码那一路负责，见 <see cref="PrefetchWanted"/>）。
        /// </summary>
        private int WarmCount
        {
            get
            {
                long spanMs;
                int ms = MemorySpanMsNow;
                if (ms < 0) spanMs = Math.Max(1, (long)DurationMs);   // 全片
                else if (ms == 0) spanMs = 0;                          // 1 帧
                else spanMs = ms;
                int n = (int)Math.Min(int.MaxValue / 2, spanMs / WarmStepMs);
                return n < 1 ? 1 : n;
            }
        }

        /// <summary>
        /// 换视频时把判定清干净（<see cref="ResetPreviewForNewFile"/> 调）。
        /// 必须先清「已降级」再让下一次请求重新测 —— 否则上一个片子的结论会污染下一个。
        /// </summary>
        private void ResetPreviewStrategy()
        {
            lock (_strategyLock) { _frameCosts.Clear(); _heavyStatic = false; }
            if (!_heavyPreview) return;
            _heavyPreview = false;
            RaiseSafe(() => PreviewStrategyChanged?.Invoke(false));
        }

        /// <summary>
        /// 载入后按「像素率」静态预判一次：宽 × 高 × 帧率。
        /// 目的是让 4K 这种片子**第一笔抓帧之前**就降级（否则要等 4 笔实测，早就卡了一轮）。
        /// </summary>
        private void ApplyStaticPreviewStrategy()
        {
            if (_heavyPreview) return;
            if (!HeavyPreviewEnabled) return;          // 配置页关掉了「降级预览」→ 永远走普通策略
            if (VideoWidth <= 0 || VideoHeight <= 0) return;
            double fps = FrameDurationMs > 0 ? 1000.0 / FrameDurationMs : 0;
            if (fps <= 0) return;
            double rate = (double)VideoWidth * VideoHeight * fps;
            if (rate < HeavyPixelRate) return;
            EnterHeavyMode(string.Format(CultureInfo.InvariantCulture,
                "{0}×{1} @ {2:0.##}fps（{3:0} MPx/s）", VideoWidth, VideoHeight, fps, rate / 1e6), true);
        }

        /// <summary>切到轻量预览（只切一次，抛事件给界面显示提示）。</summary>
        private void EnterHeavyMode(string why, bool byStaticGate)
        {
            int beforeBucket = ActiveBucketMs;
            int beforeWidth = PreviewFrameWidth;
            lock (_strategyLock)
            {
                if (_heavyPreview) return;
                _heavyPreview = true;
                _heavyStatic = byStaticGate;
            }
            // R70：切模式要**换一套参数**（大视频那套宽度/密度/线程），所以几何得按新密度重算。
            RefreshPreviewGeometry();
            bool geoChanged = beforeBucket != ActiveBucketMs || beforeWidth != PreviewFrameWidth;
            _lastShownBucket = -1;               // 出图去重的状态不能跨模式带过去
            AppendLog("预览策略：已切换为轻量模式（" + why + "）—— 预热窗口缩短为 2 秒，抓帧期间不再叠预取");
            RaiseSafe(() => PreviewStrategyChanged?.Invoke(true));
            if (geoChanged)
            {
                // 内存里那些键的语义已经不一样（宽度/步长都换了），整表作废；
                // 磁盘上要换成「大视频」那份 .fpc（文件名带宽度和步长），否则会往普通那份里写错尺寸的帧。
                CancelPrefetch();
                ClearPreviewCache();
                if (!string.IsNullOrEmpty(InputPath)) PrepareDiskCache(InputPath);
                _prefetchSig = PrefetchSignature();
            }
            KickPrefetch();                      // 开始整片预解码（空闲时才铺，铺完拖动零解码）
        }

        /// <summary>
        /// 记一笔单帧抓取耗时，攒够样本按中位数判定。
        /// <para>
        /// <b>⚠️ 只认「干净样本」</b>：抓这一帧的时候没有任何别的 ffmpeg 在跑（`inflight == 1` 且
        /// 全程 `_stripsInFlight == 0`）。原因很实在 —— 用户快速来回拖时，预取和单帧会短暂撞在一起，
        /// 两条 4K 解码互相抢核，单帧从 250ms 涨到 900~1700ms；把这种「我们自己造成的慢」算进判定，
        /// 就会把一部正常的片子误判成重视频（实测就是这样被误降级的）。
        /// </para>
        /// <para>
        /// 反向恢复：动态判定进去的片子，如果之后连续 6 笔干净样本都 &lt; 500ms，说明刚才的慢纯属
        /// 并发噪声，自动退回普通策略。**静态判定的（真 4K）不恢复**，免得来回跳。
        /// </para>
        /// </summary>
        private void NoteFrameCost(int costMs, bool clean)
        {
            if (costMs <= 0 || !clean) return;
            if (!HeavyPreviewEnabled) return;          // 关掉「降级预览」时连动态判定也不做

            string enterWhy = null, leaveWhy = null;
            lock (_strategyLock)
            {
                _frameCosts.Enqueue(costMs);
                while (_frameCosts.Count > 8) _frameCosts.Dequeue();   // 只留最近 8 笔
                int[] arr = _frameCosts.ToArray();

                if (!_heavyPreview)
                {
                    if (arr.Length < HeavySampleCount) return;
                    int[] sorted = (int[])arr.Clone();
                    Array.Sort(sorted);
                    int median = sorted[sorted.Length / 2];
                    if (median < HeavyFrameCostMs) return;
                    enterWhy = "单帧取图中位数 " + median + "ms";
                }
                else if (!_heavyStatic)
                {
                    if (arr.Length < 6) return;
                    for (int i = 0; i < arr.Length; i++) if (arr[i] >= HeavyRecoverMs) return;
                    leaveWhy = "连续 " + arr.Length + " 笔干净样本都 < " + HeavyRecoverMs + "ms";
                }
            }

            if (enterWhy != null) EnterHeavyMode(enterWhy, false);
            if (leaveWhy != null) ExitHeavyMode(leaveWhy);
        }

        /// <summary>退回普通策略（只给「动态判定进去、后来证明没那么贵」的片子用）。</summary>
        private void ExitHeavyMode(string why)
        {
            int beforeBucket = ActiveBucketMs;
            int beforeWidth = PreviewFrameWidth;
            lock (_strategyLock)
            {
                if (!_heavyPreview || _heavyStatic) return;
                _heavyPreview = false;
                _frameCosts.Clear();
            }
            // R70：回到普通那套参数 → 几何按普通密度重算，缓存整表作废、磁盘换回普通那份 .fpc。
            RefreshPreviewGeometry();
            if (beforeBucket != ActiveBucketMs || beforeWidth != PreviewFrameWidth)
            {
                CancelPrefetch();
                ClearPreviewCache();
                if (!string.IsNullOrEmpty(InputPath)) PrepareDiskCache(InputPath);
                _prefetchSig = PrefetchSignature();
            }
            _lastShownBucket = -1;
            AppendLog("预览策略：已恢复普通模式（" + why + "）");
            RaiseSafe(() => PreviewStrategyChanged?.Invoke(false));
            KickPrefetch();
        }

        /// <summary>
        /// 配置页改了「降级预览 / 预览缓存 / 缓存路径 / 宽度 / 预解帧密度 / 线程」之后立即生效
        /// （不要求重开程序）。
        /// </summary>
        public void ApplyPreviewSettings()
        {
            // 宽度 / 密度 / 线程先落到几何参数上：桶宽一变，内存缓存的键就没了意义 → 整表作废
            RefreshPreviewGeometry();
            if (_geoApplied != _geoVersion)
            {
                _geoApplied = _geoVersion;
                ClearPreviewCache();
            }

            if (!HeavyPreviewEnabled)
            {
                bool was;
                int beforeBucket = ActiveBucketMs;
                int beforeWidth = PreviewFrameWidth;
                lock (_strategyLock)
                {
                    was = _heavyPreview;
                    _heavyPreview = false;
                    _heavyStatic = false;
                    _frameCosts.Clear();
                }
                RefreshPreviewGeometry();       // 回到普通那套密度 → 桶宽/步长重算
                if (beforeBucket != ActiveBucketMs || beforeWidth != PreviewFrameWidth)
                    ClearPreviewCache();        // 宽度/桶宽回落 → 旧键失效
                if (was) AppendLog("预览策略：降级预览已被关闭（走普通预览）");
                RaiseSafe(() => PreviewStrategyChanged?.Invoke(false));
                // R72：不再在这里提前 return —— 普通视频磁盘缓存 / 内存区间与「降级预览」开关
                // 相互独立，往下走统一的门控（该铺照铺、该收照收）。
            }

            string path = InputPath;
            bool hasVideo = !string.IsNullOrEmpty(path) && File.Exists(path);
            // R72：磁盘缓存两块独立 —— 当前模式的磁盘开关，或「内存区间=全片」任一开着就铺
            // R73：预解码加签名 —— 只有真正影响它的设置变了（磁盘开关 / 宽度 / 密度 / 缓存目录）
            //      才重置重扫；只改「内存区间」滑块不碰游标、不归零进度（增量缓存就该是增量）。
            if (!DiskCacheWantedNow && !MemoryFullWanted)
            {
                Dbg("APS off: disk=" + DiskCacheWantedNow + " full=" + MemoryFullWanted + " sigNull=" + (_prefetchSig == null));
                if (_prefetchSig != null)
                {
                    CancelPrefetch();
                    // R76：不再报 -1（把进度条藏掉）—— 空闲时右下角常驻「缓存 xx% · 内存/磁盘」，
                    // 悬浮拖出来的零散缓存也要有统计。没视频时 ComputeCachePct 自己会返回 -1。
                    RaiseCacheProgress(true);
                    _prefetchSig = null;
                }
            }
            else if (hasVideo)
            {
                string sig = PrefetchSignature();
                if (sig != _prefetchSig)
                {
                    // 缓存目录可能换了 / 档位变了 → 重建索引，按新设置重新铺
                    CancelPrefetch();
                    lock (_prefetchLock) { _prefetchDone = false; }
                    PrepareDiskCache(path);
                    RaiseCacheProgress(true);
                    _prefetchSig = sig;
                }
            }

            ApplyStaticPreviewStrategy();
            if ((DiskCacheWantedNow || MemoryFullWanted) && hasVideo) KickPrefetch();

            // R75：设置一应用就补查「内存是否已经铺满」—— 铺满判定只在写帧时做，
            // 「磁盘开着时拖满 → 关掉磁盘缓存」这条路径之后再没有新帧写入，必须在这里补发。
            CheckMemoryFullNow();

            RaiseSafe(() => PreviewSettingsApplied?.Invoke());
        }

        /// <summary>清空磁盘预览缓存（配置页按钮）。返回删掉的文件数。</summary>
        public int ClearPreviewDiskCache()
        {
            int n = 0;
            try
            {
                string root = FfmConfig.CacheDirFull;
                if (!Directory.Exists(root)) return 0;
                foreach (string f in Directory.EnumerateFiles(root, "*.fpc", SearchOption.AllDirectories))
                {
                    try { File.Delete(f); n++; } catch { }
                }
                // 老版本（R60）留下的一帧一个 jpg 也顺手清掉
                foreach (string f in Directory.EnumerateFiles(root, "*.jpg", SearchOption.AllDirectories))
                {
                    try { File.Delete(f); } catch { }
                }
                lock (_diskLock) { if (_disk != null) _disk.Delete(); }
                _cachePct = -1;
                _prefetchSig = null;         // R73：缓存清了 → 下次 ApplyPreviewSettings 重建索引重铺
            }
            catch { }
            return n;
        }

        /// <summary>
        /// 单帧抓取的唯一入口：统一计时（供上面的自适应判定用）并记「有抓取在飞」。
        /// 预热看到有人在飞就让路 —— 4K 上两条 ffmpeg 同时解码正是「CPU 100%」的来源。
        /// </summary>
        private byte[] GrabPreviewFrame(string path, double ms, string filter)
        {
            // 轻量预览：先掐掉在跑的预取，再抢全局闸门 —— 保证整机同时只有一个 ffmpeg 在解这个片
            bool gate = false;
            if (_heavyPreview)
            {
                // ① 让整片预解码立刻让路：一条 10 秒段能把闸门占好几秒，用户松手后就得干等
                //   （只改代际号不够 —— 它要等下一个 JPEG 分帧才发现。这里直接推让路时刻 + 杀进程）
                _prefetchYieldUntil = Environment.TickCount + 1500;
                CancelWarm();
                // ② 抢闸门
                gate = _ffmGate.Wait(HeavyGateWaitMs);
            }

            int inflight = Interlocked.Increment(ref _grabsInFlight);
            int stripsAtStart = Volatile.Read(ref _stripsInFlight);
            var sw = Stopwatch.StartNew();
            byte[] jpg = null;
            try
            {
                // 🔴 R71：线程数**必须两种模式都传**。原来普通模式这里写死 0（= 不传 -threads/-filter_threads），
                // 于是「普通视频 · 线程」滑块怎么拉都不生效 —— 快速来回拖时每笔单帧抓取都开满所有核
                // （`scale` 的 filter_threads 默认 = 逻辑核数），任务管理器就是 100%。
                // 宽度/质量同理：写死 640/q4 会让「普通视频宽度」只影响缓存、不影响现场抓的那一帧。
                jpg = Ffmpeg.CapturePreviewJpeg(path, ms, filter, DecodeThreadOption,
                                                 PreviewFrameWidth, PreviewJpegQuality);
            }
            catch { }
            finally
            {
                sw.Stop();
                Interlocked.Decrement(ref _grabsInFlight);
                if (gate) { try { _ffmGate.Release(); } catch { } }
            }
            int stripsAtEnd = Volatile.Read(ref _stripsInFlight);
            if (jpg != null && jpg.Length > 0)
            {
                // 「干净样本」= 抓的时候旁边没有别的 ffmpeg 在跑（否则耗时里混进了抢核的成本）
                bool clean = inflight == 1 && stripsAtStart == 0 && stripsAtEnd == 0;
                NoteFrameCost((int)sw.ElapsedMilliseconds, clean);
            }
            return jpg;
        }

        // ── 后台区间预热 ─────────────────────────────────────────────────────

        /// <summary>
        /// 告诉后台「把这一带抓一段存起来」，随后立刻返回（不阻塞）。
        /// 窗口按拖动方向非对称铺：往后拖（<paramref name="dir"/>=+1）就备
        /// [当前, 当前+8s]，往前拖（-1）备 [当前-8s, 当前]，方向未知（0）才对称 ±4s
        /// —— 用户继续往同方向拖时，脚下永远有现成的帧。
        /// </summary>
        private void KickWarmer(string path, double ms, string filter, int dir)
        {
            if (string.IsNullOrEmpty(path)) return;
            // R79：删掉「降级模式直接返回」—— 降级缓存的逻辑从这一刻起**完全复刻普通视频**：
            // 悬浮/拖动同样按「缓存区间」铺一段（WarmStrip 自带让路纪律：单帧优先、段内
            // 被请求就掐、恒 2 线程），不再只有单帧和整片预解码两路。
            // 旧拦截的理由（预热段和预解码抢同一个 ffmpeg 闸门）已经不成立：普通模式同一套
            // 纪律跑了十几轮都没出事，而且 WarmCount 大视频走自己的「缓存区间」（默认 2 秒），
            // 段比普通还短。
            // R72：内存区间 = 全片时，铺片全部交给 PrefetchLoop（空闲时铺、带进度条）——
            // 这里的窗口会变成整片长，一悬浮就按整片起一段大解码，跟预解码互相打架。
            if (MemoryFullWanted) { Dbg("KW skip: full"); return; }
            lock (_warmLock)
            {
                // 同一片已经启动过预热、而且还在跑 → **不要打断**。
                // 快速拖动时每一笔未命中都会走到这里，`_warmVersion++` 会让正在铺的那一段立刻作废，
                // 于是从头到尾一条段都铺不完，却不停地起 ffmpeg 跟单帧抢核 ——
                // 表现就是「普通视频快速拖起来卡卡的」。整段（WarmCount 帧）范围内不重复 Kick。
                double span = WarmCount * (double)WarmStepMs;
                if (_warmKickMs >= 0
                    && Math.Abs(ms - _warmKickMs) < span / 2
                    && Environment.TickCount - _warmKickTick < 2000)
                    return;

                _warmKickMs = ms;
                _warmKickTick = Environment.TickCount;

                // 🔴 R68：**正在铺的那一段不打断**，只把新位置记在「下一段」。
                // `--cachetest` 实测过：快速拖动时每次 Kick 都 `_warmVersion++`，而 ffmpeg
                // 出第一帧要 ~470ms（1440p，seek + 解到第一个取样点），于是每段都在第 1~2 帧被掐死 ——
                // 统计是「段帧 收到 12 / 写入 2 / 作废 10」，等于**一整轮预热白跑**，缓存永远不涨。
                // 现在的纪律：一段（最多 ~700ms）跑完再接受新位置，每段都能落下几十帧真货。
                if (_warmBusy)
                {
                    _warmPendingPath = path;
                    _warmPendingMs = ms;
                    _warmPendingFilter = filter;
                    _warmPendingDir = dir;
                    return;
                }

                _warmPath = path;
                _warmMs = ms;
                _warmFilter = filter;
                _warmDir = dir;
                _warmVersion++;

                if (!_warmThreadStarted)
                {
                    _warmThreadStarted = true;
                    var t = new Thread(WarmerLoop) { IsBackground = true, Name = "ffm-preview-warmer" };
                    t.Start();
                }
                Monitor.Pulse(_warmLock);
            }
        }

        // ── 整片预解码（轻量预览专用）────────────────────────────────────────
        //
        // 为什么要有这一层：4K 的片子每抓一帧都要「从上一个关键帧追 300~400 帧」，单帧 0.9~1.6 秒，
        // 拖来拖去就是**不停地解码 4K**——CPU 一定是满的，除非根本不解码。
        // 这里改成：**用户不动的间隙里，把整片按 4 帧/秒预解码一次**（10 秒一段），全部塞进缓存。
        // 铺完以后再拖动就是纯读缓存：零进程、零解码、瞬间出图。
        //
        // 三条纪律：
        //   ① 只在「静默 600ms 且闸门空闲」时才铺一段 —— 用户一动，这一段被杀掉，绝不抢 CPU；
        //   ② 每段 10 秒（40 帧），这样被杀掉最多浪费 10 秒的解码，而不是整片；
        //   ③ 换视频 / 关窗口直接作废（代际号），不写缓存。

        private const int PrefetchChunkMs = 10000;
        private const int PrefetchIdleMs = 900;
        /// <summary>
        /// 预解码专用的线程数：**默认故意比交互抓帧更低**（<see cref="PrefetchThreadOption"/>）。
        /// 10 秒一段是持续解码，线程一多就会把物理核全占满；但配置页把「解码线程」拉到最大时
        /// 这里也跟着放开（= 0），否则那个滑块拉满就没意义了。
        /// </summary>
        private int PrefetchThreads { get { return PrefetchThreadOption; } }

        private readonly object _prefetchLock = new object();
        private int _prefetchGen;
        private bool _prefetchStarted;
        private double _prefetchCursorMs = -1;
        private int _prefetchLoggedPct;
        /// <summary>本视频已经整片铺完（铺完就不再重来，避免重复解码）。</summary>
        private bool _prefetchDone;
        /// <summary>
        /// 预解码让路截止时刻（<see cref="Environment.TickCount"/>）。用户要一帧精确图时
        /// 先把它推到未来并**直接杀掉在跑的那一段**，否则一条 10 秒段能把闸门占住好几秒，
        /// 用户松手后要干等。
        /// </summary>
        private int _prefetchYieldUntil;

        /// <summary>
        /// 铺到片尾后「回头补缺口」已经补了几轮（R117）。只补有限轮，防止内存上限装不下时
        /// 变成死循环重解码。
        /// </summary>
        private int _prefetchRepairPass;

        /// <summary>整片预解码进度 0~1（界面上没暴露，日志里能看到）。</summary>
        public double PreviewPrefetchProgress
        {
            get
            {
                double dur = DurationMs;
                double cur = _prefetchCursorMs;
                if (dur <= 0 || cur < 0) return 0;
                return Math.Min(1.0, cur / dur);
            }
        }

        /// <summary>
        /// 这一部片子到底要不要整片预解码：**当前模式的磁盘缓存开关**（大视频 / 普通视频两块独立、
        /// 互不限制）或「内存缓存区间 = 全片」（整片只铺内存，进度条带「·内存」后缀）。
        /// </summary>
        private bool PrefetchWanted
        {
            get
            {
                if (DurationMs <= 0) return false;
                return DiskCacheWantedNow || MemoryFullWanted;
            }
        }

        private void KickPrefetch()
        {
            // R69：整片预解码不再只给「降级预览」（4K）用 —— 配置页「普通视频也缓存」打开时
            // 普通视频同样铺满（实测 1440p 60 秒整片顺序解码 4.9s，比随手拖十几下还便宜）。
            if (!PrefetchWanted) return;
            // 无界面自检（--snaptest / --selftest / --opstest）不做预解码：它会跟自检自己的抓帧抢闸门
            //（--open 是正常启动，不能挡）
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i] ?? "";
                if (a.Equals("--snaptest", StringComparison.OrdinalIgnoreCase)
                    || a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)
                    || a.Equals("--opstest", StringComparison.OrdinalIgnoreCase)) return;
            }

            // 磁盘上已经铺满（上次运行留下的）→ 直接算完成，一次都不解码
            // 🔴 R110：只在**不铺内存**时成立。全片内存缓存要的是「内存里有帧」—— 盘上再全，
            // 也得让 PrefetchLoop 走一遍（它每段先把 .fpc 提升进内存，读盘比解码便宜三个数量级）。
            // 原来这里无条件 _prefetchDone = true 并返回 → 线程根本不启动 → 内存一帧没有，
            // 界面却按「盘已满」报 100%（「还没缓存完就显示缓存完了」的另一条入口）。
            if (!_prefetchDone && !MemoryFullWanted)
            {
                double need = DurationMs;
                int have;
                lock (_diskLock) { have = _disk == null ? 0 : _disk.Count; }
                if (have > 0 && have * (double)PrefetchStepMs >= need - 1000)
                {
                    _prefetchDone = true;
                    AppendLog("预览缓存：命中磁盘缓存（" + have + " 帧），本片不再预解码", true, "缓存进度");
                }
            }
            RaiseCacheProgress(true);
            if (_prefetchDone) return;

            lock (_prefetchLock)
            {
                // ⚠️ 已经在跑就别把游标拽回 0：`ApplyPreviewSettings` 每次改设置都会 Kick 一次，
                //    原来无条件 `_prefetchCursorMs = 0` → 整片从头再铺一遍（前面铺的全白干）。
                //    只有「被取消过」（cursor < 0）才需要重新起跑。
                _prefetchLoggedPct = 0;
                if (_prefetchCursorMs < 0)
                {
                    _prefetchGen++;                 // 让还在睡的那一轮醒来后用新游标
                    _prefetchCursorMs = 0;
                    _prefetchRepairPass = 0;         // 新的一轮铺片，补漏轮次重新计
                }
                if (_prefetchStarted) return;
                _prefetchStarted = true;
            }
            var t = new Thread(PrefetchLoop) { IsBackground = true, Name = "ffm-prefetch" };
            t.Start();
        }

        private void CancelPrefetch()
        {
            Dbg("CANCEL prefetch gen=" + _prefetchGen + " -> " + (_prefetchGen + 1));
            lock (_prefetchLock)
            {
                _prefetchGen++; _prefetchCursorMs = -1; _prefetchLoggedPct = 0; _prefetchDone = false;
                _prefetchRepairPass = 0;
            }
        }

        /// <summary>
        /// 取样网格上**第一个还没有帧**的时刻（毫秒）；全都有返回 -1。
        /// 只给「铺到片尾后回头补漏」用：逐桶点名，帧数多少骗不了它。
        /// </summary>
        private double FirstMissingGridMs()
        {
            double dur = DurationMs;
            int step = PrefetchStepMs;
            int bucketMs = ActiveBucketMs;
            if (dur <= 0 || step <= 0 || bucketMs <= 0) return -1;

            int total = (int)Math.Ceiling(dur / step);
            lock (_frameCacheLock)
            {
                for (int i = 0; i < total; i++)
                {
                    double at = i * (double)step;
                    long key = (long)Math.Round(at / bucketMs) * bucketMs;
                    if (!_frameCache.ContainsKey(key)) return at;
                }
            }
            return -1;
        }

        /// <summary>内存缓存是不是已经顶到字节预算（顶到了就有 LRU 淘汰，补漏也补不满）。</summary>
        private bool MemoryAtBudget()
        {
            lock (_frameCacheLock) return _frameCacheBytes >= MemoryBudgetBytesNow * 9 / 10;
        }

        private void PrefetchLoop()
        {
            while (true)
            {
                string path; string filter; double cursor; double dur; int gen;
                lock (_prefetchLock)
                {
                    gen = _prefetchGen;
                    cursor = _prefetchCursorMs;
                }
                path = InputPath;
                dur = DurationMs;
                filter = PreviewVideoFilter();

                // R79（互窜防护）：换视频自动伴随 CancelPrefetch，但**原地切模式 / 改开关**
                // （比如降级进出了、磁盘开关翻转）不会 —— 此时两路都可能已经不想铺，
                // 老游标还在，这条循环会照解不误（往已经没人要的模式里堆帧）。
                // 挂起但不作废：游标保留，哪一路想铺了 KickPrefetch 一叫就接着跑。
                if (!PrefetchWanted)
                {
                    Thread.Sleep(400);
                    continue;
                }

                if (string.IsNullOrEmpty(path) || cursor < 0 || dur <= 0 || cursor >= dur)
                {
                    if (cursor >= dur && dur > 0 && !_prefetchDone)
                    {
                        // 🔴 R117：游标走完 ≠ 真的铺满。铺片被拖动打断时（让路），这一段的帧
                        //    一帧都没写，游标却按「整段走完」跳过去 —— 10 秒一个洞；洞留着，
                        //    done 一置就把整片铺片永久关掉（KickPrefetch 直接 return），用户看到的
                        //    就是「被打断后再也不继续缓存」，拖到那段还是现解码。
                        //    这里按取样网格逐桶点名（帧数会被零散抓帧灌高，桶数骗不了人），
                        //    发现缺口就把游标拽回去补，最多两轮；内存顶到预算（有 LRU 淘汰）时补不满，不折腾。
                        if (MemoryFullWanted && _prefetchRepairPass < 2 && !MemoryAtBudget())
                        {
                            double gap = FirstMissingGridMs();
                            if (gap >= 0)
                            {
                                _prefetchRepairPass++;
                                lock (_prefetchLock) { _prefetchCursorMs = gap; }
                                AppendLog("预览缓存：发现缺口，从 " + FileHelper.MsToTimeText(gap)
                                          + " 回头补铺（第 " + _prefetchRepairPass + " 轮）", true, "缓存进度");
                                continue;
                            }
                        }

                        _prefetchDone = true;                              // 整片铺完，收工
                        AppendLog("预览缓存：已完成（" + Math.Round(dur / 1000.0, 1) + " 秒，"
                                  + (1000.0 / PrefetchStepMs).ToString("0.#", CultureInfo.InvariantCulture) + " 帧/秒，" + PreviewFrameWidth + " 宽）", true, "缓存进度");
                        // R110：全片内存缓存收工时把「内存真实装下多少」写进日志 —— 片子长、
                        // 内存上限不够时 LRU 会把前面的帧淘汰掉，进度条会停在真实值（不再谎报就绪），
                        // 日志里得有一句能解释为什么。
                        if (MemoryFullWanted)
                        {
                            int mem;
                            lock (_frameCacheLock) mem = _frameCache.Count;
                            int memPct = ClampPct(mem * (double)PrefetchStepMs * 100.0 / dur);
                            AppendLog(memPct >= 99
                                ? "预览缓存：整片已进内存（" + mem + " 帧）"
                                : "预览缓存：整片已扫完，但内存上限只装得下约 " + memPct + "%（" + mem
                                  + " 帧）—— 其余部分拖动时按需读盘 / 解码（调大「内存上限」可改善）",
                                true, "缓存进度");
                        }
                        RaiseCacheProgress(true);
                    }
                    Thread.Sleep(400);
                    continue;
                }

                // ① 用户停下、且没有别的 ffmpeg 在跑，才铺这一段
                //    + 刚有人要精确帧（_prefetchYieldUntil）→ 让路，别占着闸门让人干等
                //    🔴 R110：判据是「最近有没有**真解码**」而不是「有没有请求」——
                //    拖在同一段已缓存的区域（命中缓存直接出图）不会打断整片铺片。
                if (Environment.TickCount - _prefetchYieldUntil < 0) { Thread.Sleep(150); continue; }
                bool idle;
                lock (_previewLock) { idle = _previewPending == null && Environment.TickCount - _lastGrabTick >= PrefetchIdleMs; }
                if (!idle || !_ffmGate.Wait(0)) { Thread.Sleep(200); continue; }

                int resumeIdx = -1;                   // 下一个**还没写进缓存**的网格下标（断点续铺用）
                int chunkCount = PrefetchChunkMs / PrefetchStepMs;
                Interlocked.Increment(ref _stripsInFlight);
                try
                {
                    int stepMs = PrefetchStepMs;

                    // R108：勾了「全片内存缓存」而盘上已经有这份缓存时，MissingRuns 会把
                    // 「盘上有」当成「已经有了」→ 整片跑完、内存却是空的（界面只显示「·磁盘」，
                    // 看起来像勾了没生效）。这里先把这一段从 .fpc 读进内存 ——
                    // 读盘比重新解码便宜三个数量级，几毫秒就能灌完这一段。
                    if (MemoryFullWanted && string.IsNullOrEmpty(filter))
                        PromoteRangeFromDisk(cursor, chunkCount);

                    // 🔴 R69：这一段也做差集 —— 悬浮 / 拖动已经铺过的地方（含上次运行留下的磁盘缓存）
                    // 一帧都不重解。否则「用户先随手拖过中间 20 秒」这条缓存永远要从 0 再铺一遍。
                    // 🔴 R110：全片内存缓存时**盘上有不算有** —— 上面的 promote 已经把能读的读进内存，
                    // 剩下的（读不出来 / 索引缺帧）必须老实解码补。否则差集把整段判成「已经有了」、
                    // 一帧不解就跳过去，游标照样走完、报「缓存就绪」，内存里却还是空的。
                    bool includeDisk = !MemoryFullWanted;
                    List<int[]> runs = MissingRuns(cursor, chunkCount, filter, includeDisk, WarmMergeGapMs);
                    bool stop = false;
                    foreach (int[] run in runs)
                    {
                        if (stop) break;
                        lock (_prefetchLock) { if (gen != _prefetchGen) { stop = true; break; } }

                        int n = run[1] - run[0];
                        if (n <= 0) continue;
                        int from = run[0];
                        double runStart = cursor + from * (double)stepMs;
                        Ffmpeg.CapturePreviewStrip(path, runStart, n, stepMs, filter,
                            (idx, bytes) =>
                            {
                                lock (_prefetchLock) { if (gen != _prefetchGen) { stop = true; return false; } }
                                // 用户又**真去解码**了（拖到没缓存的位置 / 悬浮未命中）→ 立刻收工让路，
                                // 这一帧之后就不再解。命中缓存的拖动走不到这儿（R110）：那种情况
                                // 前台一帧都不解，跟后台铺片抢不到 CPU，没必要停。
                                // 原来按「有请求」判 —— 在铺过的片子上拖一下就停，用户实感就是
                                // 「一拖拽自动缓存就暂停」。
                                // 断点游标会落在最后一帧上，下一轮从那儿接着铺，不会白解。
                                // 🔴 R117：断点必须是「这一帧没写进去」的位置。原来只有 lastIdx
                                //    （写成功的最后一帧），被打断在第一帧之前时 lastIdx 还是 -1 →
                                //    游标被推进整整一段（10 秒），那 10 秒的帧一个都没有，
                                //    拖过去照样现解码（用户报的「被打断后没有继续缓存」）。
                                if (Environment.TickCount - _lastGrabTick < PrefetchIdleMs)
                                {
                                    stop = true;
                                    resumeIdx = from + idx;   // 这一帧没写 → 下次从它重来
                                    return false;
                                }
                                double at = runStart + idx * (double)stepMs;
                                PutCache(at, bytes, filter, false);
                                DiskSave(at, bytes);                      // 顺手落盘：下次打开这个片不用再解码
                                if (from + idx + 1 > resumeIdx) resumeIdx = from + idx + 1;
                                return true;
                            }, PrefetchThreads, PreviewFrameWidth, PreviewJpegQuality);
                    }
                }
                catch { }
                finally
                {
                    Interlocked.Decrement(ref _stripsInFlight);
                    try { _ffmGate.Release(); } catch { }
                }

                // ② 游标按「实际铺到第几帧」前进：中途被用户打断就接着断点继续，别重解一遍
                lock (_prefetchLock)
                {
                    if (gen != _prefetchGen) continue;
                    // 整段都已缓存（一帧都不用出）→ 直接跳过这一段，否则会原地死循环
                    _prefetchCursorMs = resumeIdx >= 0
                        ? cursor + resumeIdx * (double)PrefetchStepMs
                        : cursor + chunkCount * (double)PrefetchStepMs;
                }
                RaiseCacheProgress();

                int pct = (int)(PreviewPrefetchProgress * 100);
                if (pct >= _prefetchLoggedPct + 25)
                {
                    _prefetchLoggedPct = pct / 25 * 25;
                    AppendLog("预览缓存：已铺 " + (pct / 25 * 25) + "%（" + FileHelper.MsToTimeText(cursor) + "）", true, "缓存进度");
                }
            }
        }

        /// <summary>
        /// 把 [startMs, startMs + count×步长) 这一段的帧从磁盘缓存**提升进内存**（R108）。
        /// <para>
        /// 只给「全片内存缓存」用：平时盘上有的帧按需读就够，不必占内存；但用户明确要
        /// 「全片进内存」时，盘上有不等于内存有，得搬一遍。盘上没有 / 读失败的桶原样留给
        /// 后面的解码补，不在这里报错。
        /// </para>
        /// </summary>
        private void PromoteRangeFromDisk(double startMs, int count)
        {
            int step = PrefetchStepMs;
            if (step <= 0 || count <= 0) return;

            for (int k = 0; k < count; k++)
            {
                double at = startMs + k * (double)step;
                long bucket = PreviewBucket(at);
                lock (_frameCacheLock) { if (_frameCache.ContainsKey(bucket)) continue; }

                byte[] data;
                if (DiskTryLoad(at, out data) && data != null && data.Length > 0)
                    PutCache(at, data, "", false);
            }
        }

        /// <summary>排查用的轻量日志（只在需要时打开；默认不写，避免拖慢拖动）。</summary>
        private static void Dbg(string s)
        {
            if (Environment.GetEnvironmentVariable("FFM_DBG") != "1") return;
            try { FFmpegService.LogSpawn("DBG " + s); } catch { }
        }

        private void WarmerLoop()
        {
            while (true)
            {
                string path; double ms; string filter; int version; int dir;
                lock (_warmLock)
                {
                    path = _warmPath; ms = _warmMs; filter = _warmFilter; version = _warmVersion; dir = _warmDir;
                    _warmPath = null;
                    if (path == null) { Monitor.Wait(_warmLock, 30000); continue; }
                    _warmBusy = true;
                }

                try { WarmStrip(path, ms, filter, version, dir); }
                catch { }
                finally
                {
                    // 一段铺完 → 才把「这期间用户挪到的新位置」接管过来（见 KickWarmer 里的说明）。
                    bool again = false;
                    lock (_warmLock)
                    {
                        _warmBusy = false;
                        if (_warmPendingPath != null)
                        {
                            _warmPath = _warmPendingPath; _warmMs = _warmPendingMs;
                            _warmFilter = _warmPendingFilter; _warmDir = _warmPendingDir;
                            _warmPendingPath = null;
                            _warmVersion++;              // 上一段已经结束，这里加一不会误杀任何东西
                            again = true;
                        }
                    }
                    if (again) lock (_warmLock) Monitor.Pulse(_warmLock);
                }
            }
        }

        /// <summary>相邻缺失段之间短于这个空隙就合并 —— 解码没法跳帧，拆成两段反而多一次 seek。</summary>
        private const int WarmMergeGapMs = 2000;
        /// <summary>一次预热最多起几个 ffmpeg（多段补齐时防止连环起进程）。</summary>
        private const int WarmMaxRunsPerPass = 4;

        /// <summary>
        /// 找出 [startMs, startMs + count×step) 里**还缺的连续段**（R69 增量缓存的核心）。
        /// 返回的是**下标区间** [from, to)，调用方按 step 换算回时间。
        /// <para>
        /// 「有」= 内存里这一桶有帧，或（<paramref name="includeDisk"/> 时）磁盘缓存里有这一桶
        /// —— 磁盘上有就等于不用再解码，读一次文件比解 60 帧便宜三个数量级。
        /// </para>
        /// <para>
        /// 🔴 为什么必须做差集：悬浮到 6 秒铺了 2~10 秒，再挪到 11 秒时窗口是 7~15 秒 ——
        /// 7~10 秒整段已经在缓存里，却会跟着一起再解一遍；4K 上 3 秒 ≈ 180 帧 ≈ 0.7 秒白卡。
        /// 用户的原话：「应该做到增量缓存，只需补足未缓存即可」—— 就是这里。
        /// </para>
        /// </summary>
        private List<int[]> MissingRuns(double startMs, int count, string filter, bool includeDisk, int mergeGapMs)
        {
            var runs = new List<int[]>();
            int stepMs = WarmStepMs;
            if (count <= 0 || stepMs <= 0) return runs;

            // 先在锁内一次性把「内存里有没有」快照下来（别在循环里反复进锁）
            var haveMem = new bool[count];
            lock (_frameCacheLock)
            {
                EnsureCacheFilterLocked(filter);
                for (int k = 0; k < count; k++)
                    haveMem[k] = _frameCache.ContainsKey(PreviewBucket(startMs + k * stepMs));
            }

            // 磁盘只在「滤镜为空」且**这份 .fpc 的索引已经打开**时才有意义（R76：内存方式下
            // 索引也照常打开 —— 盘上有就等于不用再解码，读一次文件比解 60 帧便宜三个数量级；
            // 开关只管「要不要往盘上写」，见 DiskSave）。
            // 网格和建盘时不一致也不会出错：Contains 只是查不到 → 当作缺失，宁可多解一次。
            PreviewDiskCache disk = null;
            if (includeDisk && string.IsNullOrEmpty(filter))
                lock (_diskLock) disk = _disk;

            int gap = mergeGapMs > 0 ? Math.Max(1, mergeGapMs / stepMs) : 1;
            int runFrom = -1, lastMissing = -1;
            for (int k = 0; k < count; k++)
            {
                bool have = haveMem[k];
                if (!have && disk != null) have = disk.Contains(PreviewBucket(startMs + k * stepMs));
                if (have) continue;

                if (runFrom < 0) runFrom = k;
                else if (k - lastMissing > gap)
                {
                    runs.Add(new[] { runFrom, lastMissing + 1 });
                    runFrom = k;
                }
                lastMissing = k;
            }
            if (runFrom >= 0) runs.Add(new[] { runFrom, lastMissing + 1 });
            return runs;
        }

        /// <summary>
        /// 把「太短的缺口」延长到一整个窗口，并合并因此产生的重叠段（R70）。
        /// <para>
        /// 实测（mid1440，2 线程，160 宽，10 帧/秒）：3 秒段 800ms、5 秒段 1095ms、8 秒段 1512ms，
        /// 拟合出「固定开销 ≈ 400ms + 每秒视频 ≈ 140ms」。启动开销相当于白解 3 秒。
        /// 用户原话：「取 5s 会比 8s 更省吗？如果没有更快 取 10~18 当然更好」—— 他说得对：
        /// 5→8 秒只多花 420ms，却省掉下一次「再启动一次」的 400ms + 那 3 秒的 420ms。
        /// </para>
        /// 允许延伸到窗口之外（预热本来就是「这一带」，不必卡死在 ±4 秒）。
        /// </summary>
        private List<int[]> ExtendShortRuns(List<int[]> runs, int windowFrames)
        {
            if (runs == null || runs.Count == 0 || windowFrames <= 0) return runs;
            for (int i = 0; i < runs.Count; i++)
            {
                if (runs[i][1] - runs[i][0] >= windowFrames) continue;
                runs[i][1] = runs[i][0] + windowFrames;
            }

            // 扩展后可能互相重叠 → 并成一段（同一段解一遍就够，别让两个进程各解一半）
            for (int i = runs.Count - 1; i > 0; i--)
            {
                if (runs[i][0] > runs[i - 1][1]) continue;
                if (runs[i][1] > runs[i - 1][1]) runs[i - 1][1] = runs[i][1];
                runs.RemoveAt(i);
            }
            return runs;
        }

        private void WarmStrip(string path, double centerMs, string filter, int version, int dir)
        {            int count = WarmCount;

            // 轻量预览（大像素率 / 单帧很贵）时，预热给「用户请求」让路：
            // 三个条件同时成立才开工 —— ① 没有单帧抓取在飞；② **没有排队等着抓的请求**
            // （有 = 用户还在拖，抓完这一帧马上要抓下一帧）；③ 距离上一笔请求已过 400ms。
            // 目的只有一个：任何时刻**只有一个 ffmpeg 在解这个 4K 片**。
            // ⚠️ 少了 ② 就会出事：一帧要 900ms，抓完时「距上一笔请求」早就 > 400ms 了，
            //    于是判定为「闲了」开始铺 2 秒，下一笔请求紧接着到 —— 两条 4K 解码撞在一起，
            //    整机 CPU 直接 99%（实测）。
            if (_heavyPreview)
            {
                for (int i = 0; i < 30; i++)
                {
                    lock (_warmLock) { if (version != _warmVersion) return; }
                    bool pending; int since;
                    lock (_previewLock)
                    {
                        pending = _previewPending != null;
                        since = Environment.TickCount - _lastReqTick;
                    }
                    if (!pending && Volatile.Read(ref _grabsInFlight) == 0 && since >= HeavyWarmIdleMs) break;
                    Thread.Sleep(100);
                }
                lock (_warmLock) { if (version != _warmVersion) return; }
                bool stillPending;
                lock (_previewLock) { stillPending = _previewPending != null; }
                if (stillPending || Volatile.Read(ref _grabsInFlight) != 0) return;   // 还没停稳 → 这一轮不铺了
            }

            double span = count * (double)WarmStepMs;
            double startMs = centerMs - span / 2;                     // 方向未知：对称 ±(span/2)
            if (dir > 0) startMs = centerMs;                          // 往后拖：备 [c, c+span)
            else if (dir < 0) startMs = centerMs - span;              // 往前拖：备 [c-span, c)
            if (startMs < 0) startMs = 0;

            // ── R69：**只补缺的段**，不再整窗重解 ────────────────────────────────
            // 原来这里无条件 `CapturePreviewStrip(path, startMs, count, ...)`：
            // 悬浮到 6 秒铺了 2~10 秒，再挪到 11 秒就重铺 7~15 秒 —— 7~10 秒那 3 秒明明已经在缓存里，
            // 照样解一遍（4K 上一秒 ≈ 60 帧 ≈ 0.25 秒），用户看到的就是「怎么又卡一下」。
            // 现在先做差集：内存 / 磁盘已有的桶全部跳过，只把**连续缺失段**交给 ffmpeg；
            // 短于 WarmMergeGapMs 的空隙合并（解码没法跳帧，拆成两个进程各 seek 一次更贵）。
            List<int[]> runs = MissingRuns(startMs, count, filter, true, WarmMergeGapMs);
            if (runs.Count == 0) { Dbg("WARM skip: all cached @" + centerMs + " count=" + count); return; }   // 这一带全都有 → 一帧都不用解

            // R70：缺口不足一整个窗口就补满 —— 「启动一次 ffmpeg」的固定开销约 400ms，
            // 等于 3 秒视频的解码钱（实测 3s/800ms、5s/1095ms、8s/1512ms）。
            // 只补 5 秒看着省 400ms，下一次拖动再启一次就全吐回去了。
            runs = ExtendShortRuns(runs, count);

            // 离游标最近的段先铺：用户就在那儿，铺完立刻有感
            double centerIdx = (centerMs - startMs) / WarmStepMs;
            runs.Sort((a, b) =>
            {
                double da = Math.Abs((a[0] + a[1]) / 2.0 - centerIdx);
                double db = Math.Abs((b[0] + b[1]) / 2.0 - centerIdx);
                return da.CompareTo(db);
            });

            // 诊断：这一轮最早从哪一刻开始解（--warmtest 用它验证没重解重叠段）
            double earliest = double.MaxValue;
            foreach (int[] r0 in runs)
            {
                double s0 = startMs + r0[0] * (double)WarmStepMs;
                if (s0 < earliest) earliest = s0;
            }
            lock (_warmLock) { _lastWarmStartMs = earliest; }

            // 记「有一条预取在跑」：单帧抓取要靠它判断自己这一笔耗时是不是「干净样本」
            //（旁边有别的 ffmpeg 时耗时里混了抢核成本，不能拿来判定视频轻重）
            // 轻量预览下还要抢同一个全局闸门：抢不到说明单帧正在跑 → 这一轮预取直接放弃
            //（不排队、不等待 —— 预取是纯锦上添花，绝不能为此推迟用户要看的那一帧）。
            bool gate = false;
            if (_heavyPreview)
            {
                if (!_ffmGate.Wait(0)) return;
                gate = true;
            }

            Interlocked.Increment(ref _stripsInFlight);
            try
            {
                int done = 0;
                foreach (int[] run in runs)
                {
                    if (done >= WarmMaxRunsPerPass) break;
                    lock (_warmLock) { if (version != _warmVersion) break; }
                    int n = run[1] - run[0];
                    if (n <= 0) continue;

                    double runStart = startMs + run[0] * (double)WarmStepMs;
                    done++;
                    Ffmpeg.CapturePreviewStrip(path, runStart, n, WarmStepMs, filter,
                        (idx, bytes) =>
                        {
                            Interlocked.Increment(ref _stripFramesSeen);
                            // 换视频 / 换滤镜才会走到这里（拖动**不再**打断预热，见 KickWarmer）
                            lock (_warmLock) { if (version != _warmVersion) { Interlocked.Increment(ref _stripAborts); return false; } }
                            PutCache(runStart + idx * (double)WarmStepMs, bytes, filter, false);
                            Interlocked.Increment(ref _stripFramesKept);
                            return true;
                        }, WarmThreadOption,
                           PreviewFrameWidth, PreviewJpegQuality);
                }
            }
            finally
            {
                Interlocked.Decrement(ref _stripsInFlight);
                if (gate) { try { _ffmGate.Release(); } catch { } }
            }
        }

        /// <summary>把一帧（JPEG 字节）解码并推给界面，并记下它的真实时间。</summary>
        private void ShowFrame(byte[] jpg, double atMs)
        {
            int dec0 = Environment.TickCount;
            BitmapSource bmp = FFmpegService.DecodeFrame(jpg);
            if (DbgOn)
            {
                Interlocked.Add(ref _perfDecodeMs, Environment.TickCount - dec0);
                _perfShow++;
            }
            _lastShowTick = Environment.TickCount;    // 同一桶不重复刷
            ShowBitmap(bmp, FileHelper.MsToTimeText(atMs));
        }

        /// <summary>
        /// 预览抓帧用的视频滤镜，让预览图跟着「旋转 / 翻转」设置一起变（所见即所得）。
        /// 取值与成品命令完全同源 —— 见 <see cref="AssignmentProcessFile"/> 的 vf 映射：
        /// -1 / 6 = 不处理，4 = 水平翻转，5 = 垂直翻转，7 = 旋转 180°（hflip,vflip），其余 = transpose=N。
        /// </summary>
        public string PreviewVideoFilter()
        {
            int rot = Rotation;
            if (rot == -1 || rot == 6) return null;
            if (rot == 4) return "hflip";
            if (rot == 5) return "vflip";
            if (rot == 7) return "hflip,vflip";
            return "transpose=" + rot.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// <summary>
        /// 这一笔请求出图了：把「处理中」遮罩收掉，并让在飞的停稳判定作废（已经有图，不必再举）。
        /// </summary>
        private void MarkPreviewShown()
        {
            lock (_previewLock) { _previewShown = true; _previewEpoch++; }
            SetPreviewBusy(false);
        }

        /// <summary>
        /// 抓帧开始后武装一次「停稳判定」——三个条件同时成立才举起「处理中」遮罩：
        ///   ① <see cref="PreviewSettleMs"/> 内没有更新的请求（用户没在拖了）；
        ///   ② 这一抓还没结束（代际号没变）；
        ///   ③ 这一抓还没出过图（画面里还是旧的）。
        /// 拖动途中请求不停来 → ① 不成立，永远不举；命中缓存的快路径已在出图前标过出图 → ③ 不成立。
        /// 所以遮罩只在「停下来了、却还迟迟等不到图」时出现（远距离 seek、网络源、索引异常等）。
        /// 判定与举手都在同一把锁里完成，避免「刚出图又被举起来」导致遮罩下不去。
        /// </summary>
        private void ArmBusyIfSettled(int epoch)
        {
            Task.Run(() =>
            {
                lock (_previewLock)
                {
                    if (epoch != _previewEpoch || _previewShown || _previewPending != null) return;
                    Monitor.Wait(_previewLock, PreviewSettleMs);
                    if (epoch != _previewEpoch || _previewShown || _previewPending != null) return;
                    SetPreviewBusy(true);
                }
            });
        }

        /// <summary>
        /// 时间轴上的拖拽/平移结束了（鼠标松开）。此时游标不会再动，可以让精确补抓**跳过静默等待**
        /// 立刻开工 —— 用户松手到画面变成精确帧就只剩「一次抓帧」的耗时（实测约 150~190ms），
        /// 而不是「先等 150ms 判定停稳，再抓」。
        /// <para>拖动途中一次都不抓（见 <see cref="RefineLoop"/>），所以这个「立即」不会造成浪费。</para>
        /// </summary>
        public void RequestRefineNow()
        {
            if (string.IsNullOrEmpty(InputPath)) return;
            lock (_previewLock) { _refineImmediate = true; Monitor.PulseAll(_previewLock); }
            EnsureRefineLoop();
        }

        private void EnsureRefineLoop()
        {
            lock (_refineStartLock)
            {
                if (_refineStarted) return;
                _refineStarted = true;
                var t = new Thread(RefineLoop) { IsBackground = true, Name = "ffm-preview-refine" };
                t.Start();
            }
        }

        /// <summary>
        /// 精确补抓（常驻判定线程）：只在「用户停下来了」之后才抓，抓「游标最后停在的那一帧」。
        /// <para>
        /// 形态：① 先睡到「有新请求」为止（<see cref="Monitor.Wait(object)"/> 无超时，零 CPU）；
        /// ② 再等「连续 <see cref="PreviewSettleMs"/> 没有新请求」（被 Pulse 唤醒就重新计时）；
        /// ③ 抓一帧，抓完验收 —— 期间代际号没变（确实停在原地）才写缓存并顶到画面上。
        /// </para>
        /// <para>
        /// 关键：**拖动途中一次都不抓**。旧实现是「每一次缓存命中都立刻起一次抓帧」，拖动时
        /// 每格都命中 ⇒ 全程常驻一个 ffmpeg 抓注定被丢弃的帧，与区间预热抢磁盘（实测同一段拖动
        /// 从 0 个进程涨到 45 个）。抓帧本身与旧版逐帧抓取是同一个原语（`-ss` 在 `-i` 前 = 帧精确）。
        /// </para>
        /// </summary>
        private void RefineLoop()
        {
            int done = int.MinValue;
            while (true)
            {
                bool immediate;
                lock (_previewLock)
                {
                    // ① 这一代已经处理过了 → 睡到下一次请求（不占 CPU、不空转）
                    while (_previewEpoch == done && !_refineImmediate) Monitor.Wait(_previewLock);
                    immediate = _refineImmediate;
                    _refineImmediate = false;
                }

                // ② 等静默
                if (!immediate)
                {
                    lock (_previewLock)
                    {
                        while (true)
                        {
                            int e = _previewEpoch;
                            if (Monitor.Wait(_previewLock, PreviewSettleMs)) continue;  // 有新请求 → 重新计时
                            if (_previewEpoch == e) break;                              // 整整一段没变 → 静默
                        }
                    }
                }

                double ms; int epoch; string path;
                lock (_previewLock)
                {
                    ms = _lastReqMs;
                    epoch = _previewEpoch;
                    path = InputPath;
                }
                done = epoch;                             // 这一代只抓一次（抓失败也不重试，避免打转）
                if (double.IsNaN(ms) || ms < 0 || string.IsNullOrEmpty(path)) continue;

                string filter = PreviewVideoFilter();

                // ③ 同一时刻只允许一个 ffmpeg 在解这个片：预览那一路（或悬浮）还在抓 → 先等它收工。
                //    4K 上两条并发不是「更快」，而是互相抢核、两条都慢一倍
                //    （实测 20283 那一帧有并发时 2384ms，独占时 300~600ms）。
                //    等完再看缓存，多半就白等了 —— 见下一条。
                if (Volatile.Read(ref _grabsInFlight) > 0)
                {
                    for (int i = 0; i < 100 && Volatile.Read(ref _grabsInFlight) > 0; i++) Thread.Sleep(20);
                    lock (_previewLock) { if (_previewEpoch != epoch) continue; }   // 等的工夫用户又动了
                    lock (_frameCacheLock) { EnsureCacheFilterLocked(filter); }
                }

                // ④ 缓存里已经有一张「就是这个时间点」的单帧精确帧（预览那一路刚抓的同一处）
                //    → 画面不用动，这一抓纯属重复劳动。4K 上这一笔就是 1 秒解码 + 一条进程。
                //    ⚠️ 只认单帧精确帧；预取段那些偏 66.7ms 的帧不算（见 HasExactCached）。
                if (HasExactCached(ms, filter)) continue;

                // ④-b 降级模式：缓存里已经有**这一桶**的帧（预解码网格的一格）就不再抓。
                //     画面上看不出来（偏差 ≤ 半个桶），但每次停下都补一抓就是「一条 4 线程 ffmpeg 跑 1 秒」。
                //     普通视频不走这条（行为与旧版完全一致）。
                if (_heavyPreview)
                {
                    byte[] near; double nearAt;
                    if (TryGetCachedAny(ms, filter, out near, out nearAt)
                        && Math.Abs(nearAt - ms) <= RefineSkipMs)
                    {
                        continue;
                    }
                }

                byte[] jpg = GrabPreviewFrame(path, ms, filter);
                if (jpg == null || jpg.Length == 0) continue;

                bool adopt;
                lock (_previewLock) { adopt = _previewEpoch == epoch; }
                if (!adopt) continue;                     // 抓的过程中用户又动了 → 作废，循环自然会重来

                PutCache(ms, jpg, filter, true);
                ShowFrame(jpg, ms);
                MarkPreviewShown();     // 降级模式下这一帧是 PreviewLoop 让出来、由这里补的 → 遮罩得在这里收
            }
        }

        /// <summary>悬浮预览取帧（用当前载入的文件）。</summary>
        public void RequestHoverFrame(double ms, Action<byte[]> onFrame)
        {
            RequestHoverFrame(InputPath, ms, onFrame);
        }

        /// <summary>
        /// 悬浮预览取帧：<b>缓存命中直接同步回调</b>（零成本，占绝大多数 —— 拖过 / 悬停过的地方
        /// 都在缓存里）；未命中只记下「想要哪一个位置」，交给 <see cref="HoverLoop"/> 按节流抓一帧
        /// （单线程顺序 ⇒ 任意时刻最多一个 ffmpeg 在飞）。
        /// <para>
        /// ⚠️ 曾经（R52 补丁四）这里是「未命中只记位置、**等鼠标停稳 120ms** 才抓」。那版虽然把
        /// 空转抓帧降到了 0，却让缓慢移动时一帧都不出 —— 浮窗里时间标签在跳、画面却不动，
        /// 正是用户报的「悬浮比右侧预览卡很多」。现在改成与右侧预览同构：**未命中就抓**，
        /// 限流完全交给 <see cref="HoverMinGapMs"/> 节流 + 单线程顺序执行。
        /// </para>
        /// </summary>
        public void RequestHoverFrame(string path, double ms, Action<byte[]> onFrame)
        {
            if (string.IsNullOrEmpty(path) || onFrame == null) return;
            string filter = PreviewVideoFilter();
            lock (_frameCacheLock) { EnsureCacheFilterLocked(filter); }

            // 推一次代际号；命中路径直接回调并返回，未命中则登记位置交给 HoverLoop
            Interlocked.Increment(ref _hoverSeq);

            byte[] cached; double atMs;
            if (TryGetCachedAny(ms, filter, out cached, out atMs))
            {
                onFrame(cached);
                return;
            }

            bool wake = false;
            lock (_hoverLock)
            {
                _hoverWantMs = ms;
                _hoverWantPath = path;
                _hoverOnFrame = onFrame;
                if (_hoverStarted) wake = true;
                else _hoverStarted = true;
            }
            if (wake) lock (_hoverLock) Monitor.Pulse(_hoverLock);
            else
            {
                var t = new Thread(HoverLoop) { IsBackground = true, Name = "ffm-preview-hover" };
                t.Start();
            }
        }

        /// <summary>
        /// 悬浮预览取帧线程。策略与右侧预览（<see cref="PreviewLoop"/>）同构：<b>未命中就抓</b>，
        /// 不再「等鼠标停稳」—— 全片缩放下鼠标几乎一直在移动，等停稳等于永远出不来图，
        /// 表现就是浮窗里时间在跳、画面不动（用户报的「悬浮比右侧预览卡很多」）。
        /// <para>
        /// 限流靠两点：① 单线程顺序执行 ⇒ 悬浮这一路任意时刻最多一个 ffmpeg 在飞；
        /// ② 两次抓帧至少隔 <see cref="HoverMinGapMs"/>，且同一个位置只抓一次。
        /// 抓到的帧同样进主缓存；每笔抓帧后**无条件**预热这一带（与拖拽条 GrabLoop 同构，
        /// R71 起）—— 防重复/不打断/增量补铺由 <see cref="KickWarmer"/> 的纪律兜着。
        /// </para>
        /// </summary>
        private void HoverLoop()
        {
            while (true)
            {
                double ms; string path; Action<byte[]> cb;
                lock (_hoverLock)
                {
                    // 等到「有一个还没抓过的位置」且「距上次抓帧已过 HoverMinGapMs」。超时唤醒是为了
                    // 在鼠标**持续移动**时也按节流节奏出图；Pulse 唤醒只是让判定更及时（条件不够就继续睡）。
                    while (true)
                    {
                        bool wantNew = _hoverWantMs >= 0 && _hoverWantMs != _hoverLastGrabMs;
                        bool gapOk = Environment.TickCount - _hoverLastGrabTick >= HoverMinGapMs;
                        if (wantNew && gapOk) break;
                        // 有新位置但节流还没到 → 最多等 HoverMinGapMs（超时后重新判定）；
                        // 没有新位置（鼠标停着不动）→ 无限期睡到下次请求 Pulse 唤醒，零 CPU。
                        Monitor.Wait(_hoverLock, wantNew ? HoverMinGapMs : Timeout.Infinite);
                    }
                    ms = _hoverWantMs;
                    path = _hoverWantPath;
                    cb = _hoverOnFrame;
                    _hoverLastGrabMs = ms;                                 // 记账：这个位置不再重抓
                    _hoverLastGrabTick = Environment.TickCount;
                }
                if (ms < 0 || string.IsNullOrEmpty(path) || cb == null) continue;

                string filter = PreviewVideoFilter();
                // R110：悬浮未命中同样要真解码 → 这一笔期间后台整片预解码让路（与 GrabLoop 同口径）。
                _lastGrabTick = Environment.TickCount;
                byte[] jpg = GrabPreviewFrame(path, ms, filter);
                if (jpg == null || jpg.Length == 0) continue;

                // ⚠️ 这里**不**再用 _hoverSeq 严格作废：全片缩放下鼠标动 1 像素就对应好几秒位置差，
                //    严格作废会让「移动中」永远出不来图（那正是要修的症状）。只丢弃「鼠标已划出时间轴」
                //    的帧 —— 小幅移动晚到的那帧照常显示，它只是过渡画面，停下后自然被精确帧顶掉。
                lock (_hoverLock) { if (_hoverWantMs < 0) continue; }

                PutCache(ms, jpg, filter, true);
                cb(jpg);

                // 🔴 R71：跟拖拽条（GrabLoop）同构 —— 每笔抓帧后**无条件** KickWarmer。
                // 原来这里有个「没走远」判据（|ms - 上次预热中心| ≤ 窗口一半才铺），而且中心点
                // 只在真正 Kick 时才更新 —— 结果是一旦扫出窗口外，**直到回到旧中心之前永远不再预热**，
                // 悬浮扫过的位置只留下稀疏单帧（时间轴上就是一条条细线）。更糟的是副作用：
                // 段不在飞 ⇒ 每笔随机 seek 的单帧都被记成「干净样本」喂给 NoteFrameCost，
                // 中位数 ≥350ms 就**误触发降级**（拖拽条因为每笔都 Kick、段在飞、样本不干净，
                // 所以同样的片子拖拽游标不降级 —— 用户实测的两条差异就是这两行代码造成的）。
                // 现在无条件 Kick，防重复由 KickWarmer 自己的纪律兜着：±span/2 且 2s 内不重复、
                // 正在铺的一段不打断（跑完再接受新位置）、R69 增量补铺只解缺的段 ——
                // 「扫过白起进程」的老担心已经被这套纪律解决了。
                KickWarmer(path, ms, filter, 0);
            }
        }

        /// <summary>
        /// 登记「抓一帧」的请求（不阻塞调用线程）。队列只有一格：新位置直接盖掉旧的，
        /// 所以拖动再快也只会去抓**最后停下的那个位置**，不会排一串注定作废的抓帧。
        /// </summary>
        private void RequestAsyncGrab(string path, double ms, string filter, int dir, bool warm = true)
        {
            if (string.IsNullOrEmpty(path)) return;
            bool first = false;
            lock (_grabLock)
            {
                _grabWantMs = ms;
                _grabWantPath = path;
                _grabWantFilter = filter;
                _grabWantDir = dir;
                _grabWantWarm = warm;
                if (!_grabStarted) { _grabStarted = true; first = true; }
                else Monitor.Pulse(_grabLock);
            }
            if (first)
            {
                var t = new Thread(GrabLoop) { IsBackground = true, Name = "ffm-preview-grab" };
                t.Start();
            }
        }

        /// <summary>
        /// 右侧预览的单帧抓取线程。抓到就出图（不做「位置已经过时」的严格作废 ——
        /// 与悬浮同理：它只是过渡画面，松手后 <see cref="RefineLoop"/> 会补精确帧；
        /// 严格作废会让「一直在拖」时永远出不来图）。
        /// </summary>
        private void GrabLoop()
        {
            while (true)
            {
                double ms; string path, filter; int dir; bool warm;
                lock (_grabLock)
                {
                    while (_grabWantMs < 0) Monitor.Wait(_grabLock);
                    ms = _grabWantMs; path = _grabWantPath; filter = _grabWantFilter; dir = _grabWantDir;
                    warm = _grabWantWarm;
                    _grabWantMs = -1;
                }
                if (ms < 0 || string.IsNullOrEmpty(path)) continue;

                // R110：走到这儿才是「真的要起 ffmpeg 解码一帧」—— 后台整片预解码只在这之后让路。
                // 命中缓存的那一路在 PreviewLoop 里就出图了，根本到不了这里（见 _lastGrabTick）。
                _lastGrabTick = Environment.TickCount;
                byte[] jpg = GrabPreviewFrame(path, ms, filter);
                if (jpg != null && jpg.Length > 0)
                {
                    PutCache(ms, jpg, filter, true);
                    // 逐帧微调（R80）不铺预热：一帧 16.7ms 的步进全靠单帧抓，
                    // 预热段（按桶宽取样）在这里帮不上忙，只会跟下一笔单帧抢核 ——
                    // 实测同一个位置带上预热 601ms、不带 361ms。
                    if (warm) KickWarmer(path, ms, filter, dir);
                    ShowFrame(jpg, ms);
                    MarkPreviewShown();
                    continue;
                }

                // JPEG 通路拿不到（索引损坏等少见情况）：退回原来的 PNG / MJPEG 双通道
                if (!string.Equals(path, InputPath, StringComparison.OrdinalIgnoreCase)) continue;
                BitmapSource png = Ffmpeg.CaptureFrame(path, FileHelper.MsToTimeText(ms), filter, 0, 0);
                ShowBitmap(png, FileHelper.MsToTimeText(ms));
                if (png != null) MarkPreviewShown();
            }
        }

        private void PreviewLoop()
        {
            while (true)
            {
                string timeText;
                double pendingMs;
                int epoch;
                bool exact;
                lock (_previewLock)
                {
                    timeText = _previewPending;
                    pendingMs = _previewPendingMs;
                    exact = _previewExact;
                    _previewPending = null;
                    _previewPendingMs = -1;
                    _previewExact = false;
                    if (timeText == null) { _previewRunning = false; break; }
                    _previewShown = false;                  // 新的一笔：还没有图
                    epoch = ++_previewEpoch;                // 上一笔的「停稳判定」作废
                }

                string path = InputPath;
                // 预览滤镜每帧重取：用户在「旋转 / 翻转」下拉里换了值，下一次拖动就生效
                string filter = PreviewVideoFilter();

                int itStart = Environment.TickCount;
                try
                {

                double ms = pendingMs;
                if (ms < 0 && !FileHelper.TryParseTimeText(timeText, out ms)) ms = -1;
                DbgCount(0);

                if (ms < 0)
                {
                    // 时间解析不出来（URL / 异常格式）：维持原来的 PNG / MJPEG 双通道抓帧。
                    // 这条路上画面也是「旧的」，同样只在停稳后还没出图时才举遮罩。
                    ArmBusyIfSettled(epoch);
                    _lastGrabTick = Environment.TickCount;   // R110：兜底同步抓帧也要真解码 → 让预解码让路
                    BitmapSource fallback = Ffmpeg.CaptureFrame(path, timeText, filter, DecodeThreadOption, PreviewFrameWidth);
                    ShowBitmap(fallback, timeText);
                    if (fallback != null) MarkPreviewShown();
                    continue;
                }

                lock (_frameCacheLock) { EnsureCacheFilterLocked(filter); }

                // ⓪ 精确帧请求（R80 引入、R81 只在松手 / 松键时发）：
                //    **不许**拿「同一桶里的旧帧」顶上。桶宽 = 取样步长，密度 10 帧/秒 →
                //    桶 100ms 装 6 个视频帧；走一帧 16.7ms 仍在同一桶里，走下面那条捷径
                //    就会把上一帧的图连同角标（桶边界）一起再刷一遍 —— 画面看着不动。
                //    这里只认「就是这一刻」的单帧精确帧：缓存里已有 → 立刻出图（零解码）；
                //    没有 → 交给单飞抓帧线程按精确时刻抓（中途保持上一帧不动，不塞过渡帧）。
                if (exact)
                {
                    byte[] ex = null; double exAt = ms;
                    bool haveExact = HasExactCached(ms, filter)
                                     && TryGetCachedExact(ms, out ex, out exAt) && ex != null;
                    if (haveExact)
                    {
                        MarkPreviewShown();
                        ShowFrame(ex, exAt);
                        DbgCount(1);
                    }
                    else
                    {
                        ArmBusyIfSettled(epoch);
                        // 带预热（与旧版 GrabLoop 一致）：这是**交互结束**的那一下，
                        // 用户停在这儿了，接着铺一段区间正好加速后续悬浮 / 拖动。
                        // （按住期间的连续微调早已不在这个分支，见 R81。）
                        RequestAsyncGrab(path, ms, filter, _dragDir);
                        DbgCount(3);
                    }
                    continue;
                }

                // ① 缓存命中：直接出图，零进程开销 —— 拖动「跟手」就靠这条。
                //    ⚠️ 这里出的图**一律只当过渡**，哪怕桶号跟请求时间一模一样也不能当真：
                //    预取段是 `-ss` + `fps=` 出来的，实测它的第 k 帧并不落在 startMs + k*250 上
                //    （探测器上 26.0→30.0 那一段，名义 30.000 实际是 30.0667，差 2 帧 66.7ms，
                //    而且偏移随 seek 落点/关键帧位置变，不是个能补的常数）。所以停稳之后就补抓。
                byte[] cached;
                double atMs;
                int lk0 = Environment.TickCount;
                bool hit = TryGetCachedAny(ms, filter, out cached, out atMs);
                if (DbgOn) Interlocked.Add(ref _perfLookupMs, Environment.TickCount - lk0);
                if (hit)
                {
                    DbgCount(_dbgSrc == 2 ? 2 : 1);

                    // 降级模式：缓存帧按**桶**去重，不再按时间节流。
                    //   同一桶的画面字节是同一份 → 重复刷纯属空转，跳过；
                    //   不同桶立刻刷 —— 这才是「缓存里有多少密度就出多少图」。
                    // ⚠️ 原来这里是 `TickCount - _lastShowTick < 150ms 与桶宽取小`：
                    //    10 帧/秒档（桶 100ms）叠上 100ms 闸门 + 30~60ms 的请求粒度，
                    //    实测只剩 6.2 帧/秒，比缓存自身的密度还低 —— 用户看到的就是
                    //    「明明缓存 100% 了，拖动还是卡」，而悬浮（不走这条循环）却是顺的。
                    long shownBucket = PreviewBucket(atMs);
                    if (_heavyPreview && shownBucket == _lastShownBucket
                        && Environment.TickCount - _lastShowTick < Math.Max(2 * _previewBucketMs, 120))
                    {
                        DbgCount(4);
                        continue;
                    }
                    _lastShownBucket = shownBucket;

                    // 命中 = 立刻有图 → 顺带把可能还挂着的遮罩收掉（它不该出现在这条路上）
                    MarkPreviewShown();
                    ShowFrame(cached, atMs);
                    DbgCount(5);

                    // ⚠️ 这里**绝不能**顺手起一次精确补抓（R52 补丁三的错就错在这）：
                    //    拖动途中每一格都是命中，那样等于全程常驻一个 ffmpeg 在抓注定被丢弃的帧。
                    //    精确帧由 RefineLoop 在「停下来之后」抓，见那里的大段注释。
                    continue;
                }

                // ② 没命中 → **交给抓帧线程**（R68），本循环立刻回去处理下一笔请求。
                //    ⚠️ R67 及以前这里分两条路：普通视频同步抓一帧（100~400ms 全堵在这条循环里），
                //    降级（4K）则干脆一帧都不抓、只等停稳后由 RefineLoop 补 —— 前者让命中也要排队，
                //    后者让拖动时画面完全不动。用户对比出来的「右边预览不如悬浮小图顺」就是这个：
                //    悬浮是命中就同步回调、抓帧另有线程，任何时刻都不被一次解码挡住。
                //    现在两边同构：本循环只查缓存 + 出图，抓帧交给单飞线程（任意时刻最多一个 ffmpeg）。
                //    画面在抓回来之前保持上一帧不动 —— 不再拿「差几百毫秒的邻近帧」糊弄（R68 删了兜底）。
                ArmBusyIfSettled(epoch);              // 停稳后还没图才举「加载中」
                RequestAsyncGrab(path, ms, filter, _dragDir);
                KickWarmer(path, ms, filter, _dragDir);   // 顺手把这一带铺上（降级模式内部直接返回）
                DbgCount(3);

                }
                finally
                {
                    if (DbgOn)
                    {
                        Interlocked.Add(ref _perfIterMs, Environment.TickCount - itStart);
                        PerfFlush();
                    }
                }
            }

            SetPreviewBusy(false);
        }

        /// <summary>把一帧已解码的图推给界面（时间文本按调用方给的写）。</summary>
        private void ShowBitmap(BitmapSource frame, string timeText)
        {
            if (frame == null) return;
            _lastFrame = frame;
            LastPreviewTimeText = timeText;
            RaiseSafe(() => PreviewFrameReady?.Invoke(frame));
        }

        // ════════════════════════ 加载视频 ════════════════════════

        /// <summary>媒体探测结果</summary>
        private struct MediaInfo
        {
            public double DurationMs;
            public double FrameRate;

            /// <summary>
            /// **显示方向**的宽高：已经按 rotation 摆正过的值（见 <see cref="ProbeMedia"/>）。
            /// 命令拼装、预览红框、取点换算只能用它。
            /// </summary>
            public int Width;
            public int Height;

            /// <summary>容器里**编码像素**的宽高（未摆正）。只用于日志/自检对照，不参与坐标换算。</summary>
            public int CodedWidth;
            public int CodedHeight;

            /// <summary>显示矩阵旋转角（ffprobe <c>rotation</c>，-90 / 90 / 180；0 = 无旋转）</summary>
            public int Rotation;
            /// <summary>主视频/图片轨的 codec_name（ffprobe 原始名，如 h264 / hevc / png）</summary>
            public string Codec;
            /// <summary>
            /// 主视频轨的 <c>encoder</c> 元数据标签（**编码器名**，如 <c>Lavc61.21.100 h264_nvenc</c>）——
            /// 这才是判「CPU 软编 / GPU 硬编」的依据，<see cref="Codec"/> 只说编码族。
            /// </summary>
            public string Encoder;
        }

        private int _loadGeneration;

        /// <summary>同步探测：时长 / 帧率 / 宽高（阻塞调用线程）</summary>
        private MediaInfo ProbeMedia(string path)
        {
            var info = new MediaInfo();
            try
            {
                info.DurationMs = Ffmpeg.GetDurationSeconds(path) * 1000.0;
                info.FrameRate = Ffmpeg.GetFrameRate(path);

                // 多要一个 encoder 标签：stream_tags 是「视频流自己写的」编码器名（真答案），
                // format_tags 是容器 muxer 写的（通常是 Lavf 版本号，只能当兜底）。
                // 两个都问，输出顺序是 stream 在前、format 在后 → 先拿到的那个就是流级标签。
                // R116：再要 stream_side_data=rotation —— 手机竖拍视频是 1920×1080 的编码像素
                // 外加 display matrix（rotation=±90），**显示**出来是 1080×1920。
                string output = Ffmpeg.RunFFProbe(
                    "-v error -select_streams v:0 -show_entries " +
                    "stream=codec_name,width,height:stream_side_data=rotation:" +
                    "stream_tags=encoder:format_tags=encoder " +
                    "-of default=noprint_wrappers=1 \"" + path + "\"");
                if (!string.IsNullOrEmpty(output))
                {
                    // 带 key 解析（不靠行序）：多探一个 codec_name 不会把宽高的取位搞错
                    int w = 0, h = 0, rot = 0;
                    string encStream = null, encFormat = null;
                    foreach (var raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        int eq = raw.IndexOf('=');
                        if (eq <= 0) continue;
                        string key = raw.Substring(0, eq).Trim();
                        string val = raw.Substring(eq + 1).Trim();
                        if (key == "codec_name") info.Codec = val;
                        else if (key == "width") int.TryParse(val, out w);
                        else if (key == "height") int.TryParse(val, out h);
                        // displaymatrix 的十六进制多行输出不会被问到；这里只会出现 row=rotation=±90
                        else if (key == "rotation") int.TryParse(val, out rot);
                        // MP4 写小写 encoder，MKV 写大写 ENCODER → 键名不区分大小写
                        else if (key.Equals("TAG:encoder", StringComparison.OrdinalIgnoreCase))
                        {
                            if (encStream == null) encStream = val;   // 第一处 = 视频流级
                            else encFormat = val;                     // 第二处 = 容器级
                        }
                    }

                    info.CodedWidth = w;
                    info.CodedHeight = h;
                    info.Rotation = rot;

                    // 🔴 90 / 270 度：宽高必须对调。ffmpeg 默认开 autorotate（项目里没有任何
                    //    -noautorotate），预览抓帧、crop、overlay 滤镜拿到的都是**转正之后**的画面，
                    //    所以程序内记录的坐标空间也必须是显示方向 —— 记成 1920×1080 会让框选坐标
                    //    横向放大 1.78 倍、纵向压扁，马赛克/裁剪全都打偏。
                    bool quarterTurn = ((rot % 180) + 180) % 180 != 0;
                    info.Width = quarterTurn ? h : w;
                    info.Height = quarterTurn ? w : h;

                    // 流级标签优先；没有就退回容器级，但纯 "Lavf61.9.100" 只是 muxer 版本，
                    // 说明不了用什么编码器 → 丢掉，别把版本号当成编码器显示。
                    info.Encoder = !string.IsNullOrWhiteSpace(encStream) ? encStream
                                 : (!string.IsNullOrWhiteSpace(encFormat) && !IsMuxerOnlyTag(encFormat) ? encFormat : null);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("ProbeMedia 失败: " + ex.Message);
            }
            return info;
        }

        /// <summary>把探测结果写入状态并通知界面（须在 UI 线程调用）</summary>
        private void ApplyMedia(string path, MediaInfo info)
        {
            DurationMs = info.DurationMs;
            FrameRate = info.FrameRate;
            VideoWidth = info.Width;
            VideoHeight = info.Height;

            // 手机竖拍视频（display matrix 旋转）打一行日志：坐标空间已经按**显示方向**摆正，
            // 排查「马赛克/裁剪位置偏了」时直接看这一行就知道宽高是哪边。
            if (info.Rotation != 0 && info.CodedWidth > 0 &&
                (info.CodedWidth != VideoWidth || info.CodedHeight != VideoHeight))
            {
                AppendLog("视频带旋转 " + info.Rotation + "°：编码像素 " + info.CodedWidth + "×" +
                          info.CodedHeight + "，按显示方向记 " + VideoWidth + "×" + VideoHeight +
                          "（预览、框选、滤镜都用这个坐标）");
            }
            SourceCodec = info.Codec ?? "";
            SourceEncoder = info.Encoder ?? "";
            InputIsImage = IsImageFile(path);

            CropStartX = CropStartY = 0;
            CropEndX = VideoWidth;
            CropEndY = VideoHeight;

            // 「不限」档的取样步长要等帧率探测出来才算得准 → 这里按真实帧率再刷一次几何。
            // 换片时内存缓存本来就被 ResetPreviewForNewFile 清空了，所以这里连带作废不会有副作用。
            RefreshPreviewGeometry();
            _geoApplied = _geoVersion;

            // 像素率预判放在 VideoLoaded 之前：界面收到事件时就能按最终策略画那个提示徽标，
            // 不会出现「先没有、过一会儿冒出来」的闪动。
            // 磁盘缓存索引也在这里建：KickPrefetch 要靠它判断「上次已经铺满了」。
            // R108：配置勾了「全片内存缓存」→ 换片后重新提出整片铺内存的要求。
            // ResetPreviewForNewFile 刚把 Demand 清掉（会话级语义），不在这里按配置补回来，
            // 「自动」就只在第一部片子上生效、第二部又退回普通区间。
            if (MemoryFullAuto && DurationMs > 0)
            {
                MemoryFullDemand = true;
                AppendLog("预览缓存：全片内存缓存开始（配置已勾选，整片按取样网格铺进内存）", true, "缓存进度");
            }

            PrepareDiskCache(path);
            _prefetchSig = PrefetchSignature();
            ApplyStaticPreviewStrategy();
            RaiseCacheProgress(true);        // 命中磁盘缓存时，界面立刻显示 100%
            KickPrefetch();                  // 「普通视频也缓存」打开时，普通片在这里开始铺

            RaiseSafe(() =>
            {
                VideoLoaded?.Invoke(path, DurationMs, VideoWidth, VideoHeight);
                CropChanged?.Invoke();
            });
        }

        /// <summary>
        /// 把 ffprobe 的 <c>codec_name</c> 换成人能读的规范名：h264 → H.264 / AVC、hevc → H.265 / HEVC …
        /// 认不出来的原样大写返回（不猜，也不吞）。纯函数，供标题栏徽标与自检共用。
        /// </summary>
        public static string CodecDisplayName(string codec)
        {
            if (string.IsNullOrEmpty(codec)) return "";
            string c = codec.Trim();
            switch (c.ToLowerInvariant())
            {
                case "h264": return "H.264 / AVC";
                case "hevc":
                case "h265": return "H.265 / HEVC";
                case "av1": return "AV1";
                case "vp9": return "VP9";
                case "vp8": return "VP8";
                case "mpeg4": return "MPEG-4 Part 2";
                case "mpeg2video": return "MPEG-2";
                case "mpeg1video": return "MPEG-1";
                case "h263": return "H.263";
                case "vc1": return "VC-1";
                case "wmv3": return "WMV9 / VC-1";
                case "prores": return "ProRes";
                case "dnxhd": return "DNxHD / DNxHR";
                case "mjpeg": return "Motion JPEG";
                case "theora": return "Theora";
                case "png": return "PNG";
                case "jpeg":
                case "jpg": return "JPEG";
                case "bmp": return "BMP";
                case "webp": return "WebP";
                case "gif": return "GIF";
                case "rawvideo": return "RAW";
                default: return c.ToUpperInvariant();
            }
        }

        /// <summary>
        /// 只有 muxer 版本号的标签（如 <c>Lavf61.9.100</c>）—— 它只说「这个文件是 ffmpeg 封装出来的」，
        /// 不含编码器名，判不了软硬，当没有处理。
        /// </summary>
        public static bool IsMuxerOnlyTag(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return true;
            foreach (var tok in tag.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string t = tok.Trim().ToLowerInvariant();
                if (t.StartsWith("lavf") || t.StartsWith("lavc")) continue;   // 库版本号
                return false;                                                  // 还有别的字 → 里面带编码器名
            }
            return true;
        }

        /// <summary>
        /// 把文件里记录的**编码器名**翻成人能读的短标签，并告诉调用方这是不是 GPU 硬件编码。
        /// <para>
        /// 依据是 ffmpeg 自己的命名规则：带硬件厂商后缀的（<c>*_nvenc</c> / <c>*_qsv</c> / <c>*_amf</c> /
        /// <c>*_vaapi</c> / <c>*_videotoolbox</c> …）是 GPU 编码；<c>libx264</c> / <c>libx265</c> /
        /// <c>libvpx</c> 这些 lib* 是 CPU 软件编码。认不出来的原样大写返回（不猜）。
        /// </para>
        /// 纯函数，供标题栏徽标与自检共用。空值 → 空串。
        /// </summary>
        public static string EncoderDisplayName(string encoder, out bool gpu)
        {
            gpu = false;
            if (string.IsNullOrWhiteSpace(encoder)) return "";

            // ffmpeg 写的是 "Lavc61.21.100 libx265"：前一段是 libavcodec 版本号，没用，跳过；
            // 别的工具可能写 "x264 - core 164 r3095"、"HandBrake 1.6.0 …"，取第一段有效词。
            string id = null;
            foreach (var tok in encoder.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string t = tok.Trim().ToLowerInvariant();
                if (t.StartsWith("lavf") || t.StartsWith("lavc")) continue;
                id = t;
                break;
            }
            if (string.IsNullOrEmpty(id)) return "";      // 只有库版本号 → 没有编码器信息

            if (id.Contains("nvenc")) { gpu = true; return "NVENC（GPU）"; }
            if (id.Contains("_qsv")) { gpu = true; return "QSV（GPU）"; }
            if (id.Contains("_amf")) { gpu = true; return "AMF（GPU）"; }
            if (id.Contains("videotoolbox")) { gpu = true; return "VideoToolbox（GPU）"; }
            if (id.Contains("vaapi")) { gpu = true; return "VAAPI（GPU）"; }
            if (id.Contains("mediacodec") || id.Contains("v4l2m2m") || id.Contains("_omx") ||
                id.Contains("_mf") || id.Contains("d3d11") || id.Contains("dxva") || id.Contains("_vulkan"))
            { gpu = true; return "硬编（GPU）"; }

            if (id.Contains("libx264") || id == "x264") return "x264";
            if (id.Contains("libx265") || id == "x265") return "x265";
            if (id.Contains("svt")) return "SVT-AV1";
            if (id.Contains("libaom")) return "libaom";
            if (id.Contains("libvpx")) return "libvpx";
            if (id.Contains("handbrake")) return "HandBrake";
            if (id.StartsWith("lib")) return id;           // 其它 lib* 库名，小写更好认
            return id.ToUpperInvariant();                  // 认不出来的原样（不猜、不吞）
        }

        /// <summary>
        /// 标题栏编码徽标的最终文字（纯函数，自检可测）：
        /// <c>H.264 / AVC · x264</c>、<c>H.265 / HEVC · NVENC（GPU）</c>；图片只写 <c>PNG</c>。
        /// <see cref="tip"/> 给出原始编码器串，界面拿去当悬浮提示。
        /// </summary>
        public static string CodecBadgeText(string codec, string encoder, bool isImage, out string tip)
        {
            string name = CodecDisplayName(codec);
            tip = "";
            if (name.Length == 0) return "";
            if (isImage) return name;                      // 图片没有「视频编码器」这条线

            bool gpu;
            string label = EncoderDisplayName(encoder, out gpu);
            if (label.Length == 0)
            {
                tip = "文件里没有记录编码器信息 → 只能显示编码格式，判断不了软编 / 硬编。";
                return name;
            }
            tip = (gpu ? "GPU 硬件编码：" : "CPU 软件编码：") + (encoder ?? "").Trim();
            return name + " · " + label;
        }

        /// <summary>换文件：预览帧缓存整表作废，并让正在跑的区间预热 / 精确补抓 / 悬浮取帧收工。</summary>
        private void ResetPreviewForNewFile()
        {
            ResetPreviewStrategy();          // 上一个片子的「轻量预览」结论不能带到下一个
            CancelPrefetch();                // 整片预解码作废（换视频）
            MemoryFullDemand = false;        // R76：「全片内存缓存」是会话级需求，换片复位
            ResetSceneCuts();                // R84：转场时间戳是上一部片子的，别让「一键截点」拿错
            lock (_diskLock) { _disk = null; }
            _cachePct = -1;
            lock (_warmLock) { _warmVersion++; _warmPath = null; _warmKickMs = -1; _warmKickTick = 0; }
            lock (_previewLock)
            {
                _lastReqMs = double.NaN;
                _lastGrabTick = 0;        // R110：上一部片子的解码时刻不能压着下一部片子的整片铺片
                _dragDir = 0;
                _previewEpoch++;          // 在飞的精确补抓作废（代际号对不上就不会写缓存/出图）
                _refineImmediate = false;
                Monitor.PulseAll(_previewLock);
            }
            lock (_hoverLock)
            {
                _hoverWantMs = -1;
                _hoverWantPath = null;
                _hoverOnFrame = null;
                Monitor.Pulse(_hoverLock);
            }
            Interlocked.Increment(ref _hoverSeq);   // 在飞的悬浮取帧作废
            ClearPreviewCache();
        }

        /// <summary>探测视频时长与宽高，并重置裁剪区域（同步版，供自检使用）</summary>
        public void LoadVideo(string path)
        {
            _loadGeneration++;
            InputPath = path;
            ResetPreviewForNewFile();
            DurationMs = 0;
            VideoWidth = 0;
            VideoHeight = 0;
            FrameRate = 0;
            SourceCodec = "";
            SourceEncoder = "";
            InputIsImage = false;

            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

            SetPreviewBusy(true);
            MediaInfo info = ProbeMedia(path);
            // 先收掉探测的「处理中」（只剩自检走这条路；界面上走 LoadVideoAsync）
            SetPreviewBusy(false);
            ApplyMedia(path, info);
        }

        /// <summary>
        /// 异步载入：ffprobe 放到后台线程，界面不冻。
        /// 探测期间保持「处理中」：这里举起后要等第一帧抓出来（MarkPreviewShown）才收回，
        /// 所以转圈会一直转到画面里真的有图为止。
        /// </summary>
        public void LoadVideoAsync(string path)
        {
            int gen = ++_loadGeneration;
            InputPath = path;
            ResetPreviewForNewFile();
            DurationMs = 0;
            VideoWidth = 0;
            VideoHeight = 0;
            FrameRate = 0;
            SourceCodec = "";
            SourceEncoder = "";
            InputIsImage = false;
            CropStartX = CropStartY = 0;
            CropEndX = CropEndY = 0;

            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

            RaiseSafe(() => MediaLoading?.Invoke(path));
            SetPreviewBusy(true);

            Task.Run(() =>
            {
                MediaInfo info = ProbeMedia(path);
                RaiseSafe(() =>
                {
                    // 期间又载入了别的文件，这次结果作废
                    if (gen != _loadGeneration) return;
                    ApplyMedia(path, info);
                });
            });
        }

        /// <summary>把预览图上的点击坐标换算成视频原始像素坐标并写入裁剪区域</summary>
        public void SetCropByPreviewPoint(double px, double py, double shownWidth, double shownHeight, bool isStart)
        {
            int x, y;
            if (!PreviewToVideo(px, py, shownWidth, shownHeight, out x, out y)) return;

            if (isStart) SetCropStart(x, y);
            else SetCropEnd(x, y);
        }

        /// <summary>
        /// 框选：给出矩形的两个对角（预览显示坐标），换算成原始像素后**整体替换**裁剪区。
        /// </summary>
        public void SetCropRectByPreviewPoints(double px1, double py1, double px2, double py2,
                                               double shownWidth, double shownHeight)
        {
            int x1, y1, x2, y2;
            if (!PreviewToVideo(px1, py1, shownWidth, shownHeight, out x1, out y1)) return;
            if (!PreviewToVideo(px2, py2, shownWidth, shownHeight, out x2, out y2)) return;

            SetCropRect(x1, y1, x2, y2);
        }

        // ════════════════════════ 吸附点 ════════════════════════

        private int _snapGeneration;

        // ── 转场时间戳的"最近一份"（R84：「一键截点」按钮用）──
        // 选中「转场 · …」档位后 RefreshSnapPoints 会在后台解码全片做检测（边检测边回调 partial），
        // 这里留一份快照 + 一个"跑完了"的信号：按钮只等结果，绝不另起一个 ffmpeg 重复解码。
        private readonly object _sceneCutsLock = new object();
        private List<double> _sceneCuts = new List<double>();
        private readonly System.Threading.ManualResetEventSlim _sceneCutsDone =
            new System.Threading.ManualResetEventSlim(false);

        /// <summary>
        /// 等「当前文件的转场检测」跑完（最多 <paramref name="timeoutMs"/> 毫秒），
        /// 返回转场时间戳（升序，毫秒）。超时 / 压根没在检测 → null。
        /// <para>
        /// 选中转场吸附档位时检测本来就会跑，所以这里只等、不重复起进程；可在后台线程调用。
        /// </para>
        /// </summary>
        public List<double> WaitSceneCuts(int timeoutMs)
        {
            if (!_sceneCutsDone.Wait(timeoutMs)) return null;
            lock (_sceneCutsLock) return new List<double>(_sceneCuts);
        }

        /// <summary>清空转场时间戳快照并复位"跑完了"信号（换文件 / 换档位 / 关吸附时）。</summary>
        private void ResetSceneCuts()
        {
            lock (_sceneCutsLock) _sceneCuts = new List<double>();
            _sceneCutsDone.Reset();
        }

        /// <summary>更新转场时间戳快照；<paramref name="done"/> = true 时放行等待方。</summary>
        private void PublishSceneCuts(List<double> cuts, bool done)
        {
            lock (_sceneCutsLock)
                _sceneCuts = cuts == null ? new List<double>() : new List<double>(cuts);
            if (done) _sceneCutsDone.Set();
        }

        /// <summary>
        /// 把转场时间戳整理成「分段边界」：0 → 每个转场 → 片尾（纯函数，便于自检）。
        /// <para>
        /// 贴边的点（≤1ms / 距片尾 &lt;1ms）不当切点 —— 切出来是 0 长度的空段；
        /// 与上一个边界相距 &lt;1ms 的也丢掉（同一处转场重复报）。
        /// </para>
        /// </summary>
        public static List<double> SceneCutBounds(IList<double> cuts, double durationMs)
        {
            var bounds = new List<double>();
            if (durationMs <= 0) return bounds;

            bounds.Add(0);
            if (cuts != null)
            {
                foreach (double c in cuts)
                {
                    double v = c;
                    if (v <= 1 || v >= durationMs - 1) continue;
                    if (v - bounds[bounds.Count - 1] < 1) continue;
                    bounds.Add(v);
                }
            }
            bounds.Add(durationMs);
            return bounds;
        }

        /// <summary>
        /// 「一键截点」：用转场时间戳把截点列表整体替换成「按转场分段」（R84）。
        /// <para>
        /// 每段显式写成一对（起,止），所以「切片并合并 / 单独切片」能把整片按转场切干净 ——
        /// 「相邻两点为一段」这条语义下，只丢转场点会漏掉开头结尾，也会漏掉奇数段。
        /// 返回生成的段数；0 = 没有转场 / 没有视频。
        /// </para>
        /// </summary>
        public int BuildSlicesFromSceneCuts(IList<double> cuts)
        {
            List<double> bounds = SceneCutBounds(cuts, DurationMs);
            if (bounds.Count < 2) return 0;

            var pts = new List<string>(bounds.Count * 2);
            for (int i = 0; i + 1 < bounds.Count; i++)
            {
                pts.Add(FileHelper.MsToTimeText(bounds[i]));
                pts.Add(FileHelper.MsToTimeText(bounds[i + 1]));
            }
            ReplaceSlicePoints(pts);
            return bounds.Count - 1;
        }

        /// <summary>下拉选项 3/4/5/6 需要转场点</summary>
        public static bool SnapUsesSceneCuts(int sel) { return sel >= 3; }

        /// <summary>下拉选项 1/2 用关键帧，5/6 两者合并</summary>
        public static bool SnapUsesKeyframes(int sel) { return sel == 1 || sel == 2 || sel >= 5; }

        public static string SnapSourceLabel(int sel)
        {
            if (sel >= 5) return "关键帧+转场";
            if (sel >= 3) return "转场";
            return "关键帧";
        }

        /// <summary>
        /// 吸附来源配色。全项目唯一来源 —— 时间轴控件的默认色、压缩页设置的游标标记色、
        /// 以及顶部信息带的标签色都从这里取，避免旧版"信息带与滑块标记各写一份 RGB 导致不同步"。
        /// </summary>
        public static readonly System.Windows.Media.Color SnapKeyframeColor = System.Windows.Media.Color.FromRgb(0, 110, 200);    // 蓝：关键帧

        /// <summary>转场吸附色（橙）</summary>
        public static readonly System.Windows.Media.Color SnapSceneCutColor = System.Windows.Media.Color.FromRgb(225, 105, 20);

        /// <summary>关键帧 + 转场合配色（紫）</summary>
        public static readonly System.Windows.Media.Color SnapMixedColor = System.Windows.Media.Color.FromRgb(150, 60, 190);

        public static System.Windows.Media.Color SnapSourceColor(int sel)
        {
            if (sel >= 5) return SnapMixedColor;      // 紫：两者合并
            if (sel >= 3) return SnapSceneCutColor;   // 橙：转场
            return SnapKeyframeColor;                 // 蓝：关键帧
        }

        /// <summary>
        /// 把吸附点（关键帧 + 可选转场）排序、去重、夹进时长范围后推给界面。
        /// 关键帧与转场是分两批到达的（转场检测中每前进 5% 还会再来一批），
        /// 所以这个方法要能被反复调用；可在后台线程调用。
        /// </summary>
        private void PublishSnapPoints(List<double> keyframes, List<double> sceneCuts)
        {
            var merged = new List<double>((keyframes?.Count ?? 0) + (sceneCuts?.Count ?? 0));
            if (keyframes != null) merged.AddRange(keyframes);
            if (sceneCuts != null) merged.AddRange(sceneCuts);
            merged.Sort();

            double max = DurationMs;
            var valid = new List<double>(merged.Count);
            foreach (double v in merged)
            {
                double cv = v < 0 ? 0 : v;
                if (max > 0 && cv > max) cv = max;
                if (valid.Count == 0 || Math.Abs(cv - valid[valid.Count - 1]) > 0.5) valid.Add(cv);
            }

            RaiseSafe(() => SnapPointsReady?.Invoke(valid));
        }

        /// <summary>
        /// 刷新吸附点：关键帧探测约 1 秒，转场检测需解码全片（十几秒），都放后台线程，
        /// 用递增代际号做校验，避免切换文件或改选项后旧结果覆盖新状态。
        /// 两者都要时先出关键帧，转场边检测边增量补（见 <see cref="PublishSnapPoints"/>）。
        /// </summary>
        public void RefreshSnapPoints(int sel)
        {
            int gen = ++_snapGeneration;
            if (sel < 0) sel = 0;

            // 选项变了：上一次可能还在跑的关键帧探测与转场检测一律直接掐掉。
            // 二者都是「起子进程同步跑」的活儿，旧的不杀掉会和新探测抢 I/O、占满线程池，
            // 用户来回切换吸附选项时就会表现为界面卡死。
            Probe.AbortKeyframeDetect();
            Probe.AbortSceneDetect();

            if (sel == 0)
            {
                ResetSceneCuts();
                RaiseSafe(() =>
                {
                    SnapPointsReady?.Invoke(null);
                    SnapInfoChanged?.Invoke("");
                });
                return;
            }

            string path = InputPath;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                ResetSceneCuts();
                RaiseSafe(() =>
                {
                    SnapPointsReady?.Invoke(null);
                    SnapInfoChanged?.Invoke("");
                });
                return;
            }

            bool wantKeyframe = SnapUsesKeyframes(sel);
            bool wantCut = SnapUsesSceneCuts(sel);

            // R84：转场时间戳快照跟着这一轮走。要转场就清空重等（新的一轮检测马上开始）；
            // 不要转场也清掉 —— 否则「一键截点」会拿到上一档位/上一部片子的旧时间戳。
            ResetSceneCuts();

            if (wantCut) ReportSnapInfo("检测转场…");
            else ReportSnapInfo("读取关键帧…");

            Task.Run(() =>
            {
                var keyframes = new List<double>();
                if (wantKeyframe) keyframes.AddRange(Probe.GetAllKeyframesMs(path));
                int keyCount = keyframes.Count;

                // 关键帧只要读索引（约 1 秒），转场要解码全片（十几秒）。
                // 两者都要时先把关键帧画出来，不用对着空白时间轴干等转场跑完。
                if (wantKeyframe && wantCut)
                {
                    if (gen != _snapGeneration) return;
                    PublishSnapPoints(keyframes, null);
                    ReportSnapInfo(keyCount + " 个关键帧 · 转场检测中…");
                }

                if (wantCut)
                {
                    List<double> cuts = Probe.DetectSceneCutsMs(path,
                        ratio =>
                        {
                            if (gen == _snapGeneration)
                                ReportSnapInfo("检测中 " + (ratio * 100).ToString("0") + "%");
                        },
                        // 转场点边检测边显示：已经找到的点先画上去，不必等全片跑完
                        partial =>
                        {
                            if (gen != _snapGeneration) return;   // 换文件 / 改选项后旧结果作废
                            PublishSnapPoints(keyframes, partial);
                            PublishSceneCuts(partial, false);     // 快照也边收边更新（但还不算"跑完"）
                        });

                    if (gen != _snapGeneration) return;

                    ReportSnapInfo(cuts.Count == 0 ? "未检测到转场" : (cuts.Count + " 个转场"));
                    PublishSnapPoints(keyframes, cuts);
                    PublishSceneCuts(cuts, true);      // 放行「一键截点」的等待方
                    return;
                }

                if (gen != _snapGeneration) return;
                ReportSnapInfo(keyCount + " 个关键帧");
                PublishSnapPoints(keyframes, null);
            });
        }

        // ════════════════════════ 命令队列 ════════════════════════

        public ObservableCollection<ExecuteProcessDto> PendingQueue { get; } = new ObservableCollection<ExecuteProcessDto>();
        public ObservableCollection<ExecuteProcessDto> DoneQueue { get; } = new ObservableCollection<ExecuteProcessDto>();

        /// <summary>切片截点列表（时间文本，成对出现代表一段）</summary>
        public ObservableCollection<string> SlicePoints { get; } = new ObservableCollection<string>();

        /// <summary>把一个时间点加入截点列表</summary>
        public void AddSlicePoint(string timeText)
        {
            if (string.IsNullOrWhiteSpace(timeText)) return;
            RaiseSafe(() => SlicePoints.Add(timeText.Trim()));
        }

        public void ClearSlicePoints()
        {
            RaiseSafe(() => SlicePoints.Clear());
        }

        /// <summary>
        /// 按索引删除截点。传多个索引时会先去重、再按从大到小删，避免删掉前面的之后索引位移。
        /// 界面上的「定点删除」用它：成对的行删两个索引，落单的行删一个。
        /// </summary>
        public void RemoveSlicePoints(params int[] indices)
        {
            if (indices == null || indices.Length == 0) return;

            var targets = new List<int>();
            foreach (int i in indices)
                if (i >= 0 && i < SlicePoints.Count && !targets.Contains(i)) targets.Add(i);
            if (targets.Count == 0) return;

            targets.Sort();
            RaiseSafe(() =>
            {
                for (int i = targets.Count - 1; i >= 0; i--) SlicePoints.RemoveAt(targets[i]);
            });
        }

        /// <summary>
        /// 截点行拖拽重排（纯函数，便于自检）：把「一段一行」表示下的第 <paramref name="from"/> 行
        /// 整块搬到第 <paramref name="to"/> 行，返回新的扁平截点串。
        /// 成对的行 = 2 个点的块、落单的行 = 1 个点的块；下标越界或原地不动时原样返回。
        /// </summary>
        public static List<string> MoveSliceBlock(IList<string> points, int from, int to)
        {
            var flat = new List<string>();
            if (points == null) return flat;

            var blocks = new List<List<string>>();
            for (int i = 0; i + 1 < points.Count; i += 2)
                blocks.Add(new List<string> { points[i], points[i + 1] });
            if (points.Count % 2 == 1)
                blocks.Add(new List<string> { points[points.Count - 1] });

            if (from < 0 || from >= blocks.Count || to < 0 || to >= blocks.Count || from == to)
            {
                foreach (var b in blocks) flat.AddRange(b);
                return flat;
            }

            List<string> moved = blocks[from];
            blocks.RemoveAt(from);
            blocks.Insert(to, moved);

            foreach (var b in blocks) flat.AddRange(b);
            return flat;
        }

        /// <summary>
        /// 用新的顺序整体替换截点列表（截点行拖拽重排用）。
        /// 一次性替换而不是逐条 Move，避免中间态触发多次列表重建。
        /// 传进来的顺序必须与界面「一段一行」的显示顺序一致：相邻两点仍为一段。
        /// </summary>
        public void ReplaceSlicePoints(IList<string> points)
        {
            if (points == null) return;
            RaiseSafe(() =>
            {
                SlicePoints.Clear();
                foreach (string p in points) SlicePoints.Add(p);
            });
        }

        /// <summary>
        /// 把一行文本规范成 <c>hh:mm:ss.fff</c>；无法识别返回 null。
        /// 没有冒号时按「秒」理解（"5.5" = 5.5 秒）—— TimeSpan.TryParse 会把裸数字当成「天」，
        /// 直接用它会把 5 变成 120 小时，所以这里先分流。
        /// </summary>
        public static string NormalizeSlicePoint(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            string s = text.Trim();

            double seconds;
            if (s.IndexOf(':') < 0)
            {
                if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds) || seconds < 0)
                    return null;
            }
            else
            {
                TimeSpan ts;
                if (!TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out ts) || ts < TimeSpan.Zero) return null;
                seconds = ts.TotalSeconds;
            }

            var t = TimeSpan.FromSeconds(Math.Round(seconds, 3));
            return string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00}.{3:000}",
                (long)t.TotalHours, t.Minutes, t.Seconds, t.Milliseconds);
        }

        /// <summary>
        /// 导出截点列表。
        /// 每行一段（起点 + 终点，空格分隔），落单的截点单独一行；行首带 <c>#</c> 的注释行会被导入器忽略。
        /// </summary>
        public bool ExportSlicePoints(string path, out string error)
        {
            error = null;
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("# ffm 截点列表：每行一段（第一个时间是起点、第二个是终点）");
                sb.AppendLine("# 也支持每行只写一个时间点（相邻两点为一段）；时间可写 00:00:05.000 或 5.5（秒）");
                sb.AppendLine("# 导出时间 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));

                for (int i = 0; i < SlicePoints.Count; i += 2)
                {
                    if (i + 1 < SlicePoints.Count) sb.AppendLine(SlicePoints[i] + "  " + SlicePoints[i + 1]);
                    else sb.AppendLine(SlicePoints[i]);
                }

                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));   // 带 BOM，记事本不乱码
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// 导入截点。容错格式：
        /// <list type="bullet">
        /// <item>每行一个时间点（本程序导出的格式）</item>
        /// <item>一行里写多个（空格 / 逗号 / 分号 / 制表符分隔），如 <c>00:00:05.000,00:00:12.500</c></item>
        /// <item>空行与 # 开头的注释行忽略</item>
        /// </list>
        /// </summary>
        public bool ImportSlicePoints(string path, bool replaceExisting,
                                     out int added, out int skippedLines, out string error)
        {
            added = 0;
            skippedLines = 0;
            error = null;

            var parsed = new List<string>();
            try
            {
                foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line[0] == '#') continue;

                    int hits = 0;
                    foreach (string token in line.Split(new[] { ' ', '\t', ',', ';', '|' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        string norm = NormalizeSlicePoint(token);
                        if (norm == null) continue;
                        parsed.Add(norm);
                        hits++;
                    }
                    if (hits == 0) skippedLines++;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }

            if (parsed.Count == 0)
            {
                error = "文件里没有识别到任何时间点";
                return false;
            }

            added = parsed.Count;
            RaiseSafe(() =>
            {
                if (replaceExisting) SlicePoints.Clear();
                foreach (string p in parsed) SlicePoints.Add(p);
            });
            return true;
        }

        /// <summary>请求跳转到某个时间点的预览</summary>
        public void PreviewAt(string timeText) { RequestPreviewText(timeText); }

        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions { WriteIndented = false };

        // ════════════════ 队列执行 = 常驻定时器（严格对齐旧版） ════════════════
        //
        // 旧版结构（Form1.cs）：
        //   · `button20_Click`(481) **只切换按钮文字**「开始执行」↔「暂停执行」，一行其它逻辑都没有；
        //   · 真正的执行体 `ExecuteTask`(493) 由**构造里** `InitializeScheduler()`(82) 建的
        //     `TaskScheduler`（`System.Timers.Timer`，**100ms** 周期，跑完自动重启下一次）反复驱动。
        //   所以按钮与命令是**解耦的**：它就是个开关，定时器每个周期看一次开关状态再决定干不干活。
        //   关键推论 —— **入队之前定时器就已经在跑**；勾「延迟执行」点一次剪辑把命令塞进队列后，
        //   不用再点任何按钮，下一个 100ms 周期就会自己把它执行掉。
        //
        // 旧版 `ExecuteTask` 的一次周期语义（逐行照搬）：
        //   1. `if ("暂停执行".Equals(button20.Text))` 为假 → 整轮什么都不做（只有这一条门槛）；
        //   2. 快照 `new ArrayList(listBox4.Items)` 后遍历；
        //   3. 每个 item 内先再查一次开关，变为「开始执行」就 `break`（暂停可打断当前批次）；
        //   4. 反序列化 → `ExecuteProcess(singleArg, OutputGetPicBase)` 执行每条 strArgList；
        //   5. 删 `deleteFileList` 里的文件；
        //   6. `listBox4.Remove` → `listBox5.Add`（待执行 → 完成列表）；
        //   7. `DeleteFileRecycleWithSetting(path, true)`（isForce=true，绕过「延迟执行」那层拦截）。
        /// <summary>
        /// 后台批次是否正在跑（0 = 空闲，1 = 跑着）。
        /// <para>🔴 这里原来是把整轮执行体 `Monitor.TryEnter` 在 UI 线程里跑完的 —— 因为执行体里有
        /// `p.WaitForExit()`，等于拿 UI 线程去等 ffmpeg。串行语义保留，但改成"后台线程持有批次"。</para>
        /// </summary>
        private int _queueBusy;

        /// <summary>
        /// 队列开关（对应旧版 `button20.Text == "暂停执行"` 这个"开"状态）。
        /// 注意极性：true = 正在跑；false = 暂停。旧版初值是按钮文字「开始执行」→ 开局是暂停态。
        /// <para>volatile：暂停开关由 UI 线程写、执行体在后台线程读，不加就可能读到旧值
        /// （点了「暂停执行」当前这条还在跑，旧版也是这个语义，但不该连下一条都拦不住）。</para>
        /// </summary>
        private volatile bool _queueSwitchOn;

        /// <summary>定时器是否已启动（等价旧版 `InitializeScheduler()` 只调一次）</summary>
        private bool _queueTickerStarted;

        /// <summary>把一条命令加入延迟执行队列</summary>
        public void Enqueue(ExecuteProcessDto dto)
        {
            RaiseSafe(() =>
            {
                PendingQueue.Add(dto);
                QueueChanged?.Invoke();
            });
        }

        public void ClearQueue()
        {
            RaiseSafe(() =>
            {
                PendingQueue.Clear();
                DoneQueue.Clear();
                QueueChanged?.Invoke();
            });
        }

        /// <summary>
        /// 打开队列开关（对应旧版把按钮文字切成「暂停执行」）。
        /// 幂等：旧版连点也只是反复把文字设成同一个值。返回当前是否处于"开"。
        /// </summary>
        public bool StartQueue()
        {
            _queueSwitchOn = true;
            EnsureQueueTicker();
            return true;
        }

        /// <summary>关掉队列开关（对应旧版把按钮文字切回「开始执行」）。</summary>
        public void PauseQueue()
        {
            _queueSwitchOn = false;
        }

        public bool IsQueueRunning { get { return _queueSwitchOn; } }

        /// <summary>
        /// 启动常驻定时器 —— 对应旧版 `Form1()` 构造里无条件调用的 `InitializeScheduler()`。
        /// 必须**构造期**就起好，不能等第一次点「开始执行」才起：旧版定时器从开机起就在轮询，
        /// 只是开关没开时什么都不干，这样"入队后无需再点按钮即自动执行"才成立。
        /// </summary>
        public void EnsureQueueTicker()
        {
            if (_queueTickerStarted) return;
            _queueTickerStarted = true;

            // 旧版用 System.Timers.Timer(100)，构造里 AutoReset=true；
            // TimerElapsed 进场先 Stop、finally 再 Start —— 即"上一轮跑完才计时下一轮"，
            // 天然串行、不会重入。这里用 DispatcherTimer 复刻同一节奏。
            _queueTicker = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(100)
            };
            _queueTicker.Tick += (s, e) => QueueTick();
            _queueTicker.Start();
        }

        private DispatcherTimer _queueTicker;

        /// <summary>
        /// 定时器一个周期 —— 对应旧版 `ExecuteTask()`。
        /// <para>🔴 R103：**这个定时器是 DispatcherTimer，Tick 跑在 UI 线程**，而执行体里是
        /// `Ffmpeg.RunFFmpeg(...)` → `p.WaitForExit()` 同步等 ffmpeg 跑完。旧版用的是
        /// `System.Timers.Timer`（线程池），直接把执行体搬进 WPF 定时器 = 一条几十分钟的
        /// 任务把整个窗口冻住：进度不走、按钮点不动，连「中断」都按不下去。
        /// 所以这里在 UI 线程只做三件轻活 —— 判开关、判空、拍快照，执行体一律丢后台。</para>
        /// </summary>
        private void QueueTick()
        {
            // 旧版唯一的门槛就是这个开关；开关没开时整轮直接返回
            if (!_queueSwitchOn) return;

            // 没待执行就不起线程：定时器 100ms 一次，空轮次不值得一遍遍开 Task
            if (PendingQueue.Count == 0) return;

            // 旧版没加锁，但它的 TimerElapsed 先 Stop 再 Start，天然不会重入；
            // 这里用 busy 标志保证同一时刻只有**一批**在处理（效果等同，且不占 UI 线程）。
            if (Interlocked.Exchange(ref _queueBusy, 1) == 1) return;

            ExecuteProcessDto[] snapshot;
            try
            {
                // 旧版：ArrayList items = new ArrayList(listBox4.Items) —— 先快照再遍历，
                // 遍历中队列被改动（新入队 / 被清空）不影响本轮这一份快照。
                // 🔴 快照必须在这里（UI 线程）拍：ObservableCollection 不是线程安全的，
                // 后台线程遍历碰上 UI 线程的 Add/Remove 会直接抛 InvalidOperationException。
                snapshot = PendingQueue.ToArray();
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _queueBusy, 0);
                AppendLog("队列取任务失败：" + ex.Message);
                return;
            }

            Task.Run(() =>
            {
                try { RunQueueBatch(snapshot); }
                catch (Exception ex) { AppendLog("队列执行异常：" + ex.Message); }
                finally { Interlocked.Exchange(ref _queueBusy, 0); }
            });
        }

        /// <summary>
        /// 真正跑一批（后台线程）。旧版 `ExecuteTask` 里 `foreach + 执行 + 挪列表` 那段，
        /// 逐行照搬，只是换了线程。会碰界面的地方全部走 <see cref="RaiseSafe"/>。
        /// </summary>
        private void RunQueueBatch(ExecuteProcessDto[] snapshot)
        {
            // 🔴 R99 的中断标志是"下一次 BeginJob 才清"的：上一条剪辑被用户中断过，
            // 残留的 cancelled 会让队列里的 ffmpeg 命令**一条都不启动**却照样显示"完成"。
            // 所以队列自成一个任务（与 EditVideo 同一套 owner 写法）；已有任务在跑就不抢。
            bool owner = !JobRunning;
            if (owner) BeginJob();
            try
            {
                foreach (ExecuteProcessDto dto in snapshot)
                {
                    // 旧版：每个 item 前再查一次开关，被暂停就 break 掉整轮
                    if (!_queueSwitchOn) break;

                    CurrentState = "批量执行 " + dto.state;
                    ReportProgress(0, "0%", "");

                    try
                    {
                        // 旧版这里写死 OutputGetPicBase 处理器；进度输出仍走本类统一管线
                        int code = 0;
                        if (dto.strArgList != null && dto.strArgList.Count > 0)
                        {
                            foreach (string arg in dto.strArgList)
                            {
                                int c = RunFFmpegWithProgress(arg, dto, dto.outputConvertVideo == "OutputGetPicBase");
                                // 一条 dto 可能带多步命令（抓帧 + 合成）：任何一步失败都算这条任务失败，
                                // 只记第一条非 0（退出码本身不叠加）。
                                if (c != 0 && code == 0) code = c;
                            }
                        }

                        // 🔴 失败不能装成功：以前不读退出码，ffmpeg 秒退（拒绝覆盖 / 参数错 /
                        // 输入打不开）也照样进「已完成」，用户只看到"队列跑完了但文件没变"。
                        // 失败时**不删源文件**（删了就真丢了），条目挪到完成区并标失败 ——
                        // 留在待执行里会被 100ms 的定时器反复重启成死循环。
                        if (code != 0)
                        {
                            bool aborted = Ffmpeg.JobCancelled;
                            string mark = aborted ? "已中断 " : "✗ 失败 ";
                            AppendLog("队列任务" + (aborted ? "被中断：" : "失败：") + dto.state + "（退出码 " + code + "）");
                            RaiseSafe(() =>
                            {
                                PendingQueue.Remove(dto);
                                dto.state = mark + dto.state;
                                DoneQueue.Add(dto);
                                QueueChanged?.Invoke();
                            });
                            continue;
                        }

                        if (dto.deleteFileList != null && dto.deleteFileList.Count > 0)
                        {
                            foreach (string f in dto.deleteFileList)
                            {
                                Console.WriteLine("删除 " + f);
                                FileHelper.DeleteFile(f);
                            }
                        }

                        ReportProgress(100, "100%", "");

                        // 旧版：listBox4.Remove → listBox5.Add（待执行 → 完成列表），
                        // 放在 try 内、紧跟进度 100% 之后 —— 中途抛异常就不会挪，保持原样。
                        RaiseSafe(() =>
                        {
                            PendingQueue.Remove(dto);
                            DoneQueue.Add(dto);
                            QueueChanged?.Invoke();
                        });

                        // 旧版：DeleteFileRecycleWithSetting(executeProcessDto.path, true)
                        // isForce=true —— 绕过「延迟执行」那层拦截，队列真跑完才回收源文件。
                        DeleteSourceWithSetting(dto.path, true);
                    }
                    catch (Exception ex)
                    {
                        AppendLog("执行失败：" + ex.Message);
                    }
                }
            }
            finally
            {
                if (owner) EndJob();
            }
        }

        public string SerializeQueueItem(ExecuteProcessDto dto)
        {
            return JsonSerializer.Serialize(dto, JsonOpts);
        }

        // ════════════════════════ ffmpeg 执行 ════════════════════════

        /// <summary>
        /// 走了代理就顺手记一行。代理是通过子进程环境变量注入的，命令行里看不见它，
        /// 所以"到底有没有带上"只能靠这行日志确认（排查网络流失败时很有用）。
        /// </summary>
        private void LogProxyNote()
        {
            string proxy = FfmConfig.EffectiveProxy;
            if (!string.IsNullOrEmpty(proxy)) AppendLog("[网络代理] " + proxy);
        }

        /// <summary>
        /// 执行一条 ffmpeg 命令并按 outputConvertVideo 派发进度回调。
        /// <returns>ffmpeg 退出码（0 = 成功；被中断或没启动 = -1）</returns>
        /// </summary>
        private int RunFFmpegWithProgress(string arg, ExecuteProcessDto dto, bool isPicBase)
        {
            // 顺序必须和实际行为一致：先把代理环境变量配好（ApplyProxy 在 RunFFmpeg 里注入
            // http_proxy/https_proxy），再执行命令 —— 所以日志也要先打代理、后打命令。
            LogProxyNote();
            arg = EnsureOverwrite(arg);
            AppendLog(arg);
            Console.WriteLine("执行命令 " + arg);

            int code = Ffmpeg.RunFFmpeg(arg, (s, e) =>
            {
                if (e.Data == null) return;
                if (isPicBase) return;
                HandleProgressLine(e.Data, dto);
            }, true);

            // 🔴 失败必须留痕：FFmpeg 拒绝覆盖 / 参数错 / 输入打不开时是"秒退"，
            // 以前这里什么都不打，界面依旧走到 100%「完成」，用户只能看到文件没变。
            if (code != 0)
            {
                AppendLog((Ffmpeg.JobCancelled ? "ffmpeg 已被中断（退出码 " : "ffmpeg 执行失败（退出码 ")
                        + code + "）：本条命令没有产出新文件，详见上方命令与 stderr。", false);
            }
            return code;
        }

        /// <summary>
        /// 给"要写文件"的任务命令补上 <c>-y</c>。
        /// <para>
        /// 🔴 旧工程靠 <c>ExistsFile()</c> 在界面层拦重复输出，但**队列（延迟执行）里没有这道拦截**：
        /// 两条任务的目标路径相同时，后一条会在 ffmpeg 的
        /// <c>File '…' already exists. Overwrite? [y/N]</c> 上读到 EOF → 直接退出，
        /// 输出文件仍是上一条的结果（用户看到的就是"马赛克变成了上一次的裁剪"）。
        /// <c>-y</c> 是全局选项，放末尾不会被当成某个输入/输出选项的参数。
        /// </para>
        /// </summary>
        private static string EnsureOverwrite(string arg)
        {
            if (string.IsNullOrEmpty(arg)) return arg;
            if (arg.IndexOf(" -y ", StringComparison.Ordinal) >= 0
                || arg.TrimEnd().EndsWith(" -y", StringComparison.Ordinal))
                return arg;
            return arg.TrimEnd() + " -y ";
        }

        private void HandleProgressLine(string line, ExecuteProcessDto dto)
        {
            if (line.Contains("Duration: "))
            {
                string total = FileHelper.GetValueBetween(line, "Duration: ", ",");
                _lastDuration = total;
                // 🔴 R118：**绝不能**把 DurationMs 改成任务输入文件的时长。
                // DurationMs 是「预览里这部片子的时长」——预览缓存按它算网格、百分比和「铺完」；
                // 队列里跑的是别的片子（批量剪辑 / 批量压缩），它们的 Duration 一来就把
                // DurationMs 改小，PrefetchLoop 一看「游标 >= 时长」立刻判整片铺完（_prefetchDone=true，
                // 之后 KickPrefetch 直接 return）→ 用户在剪辑 / 批量任务期间看到的就是
                // 「自动缓存停了」。状态栏的时长也会跟着变成别的片子的。
                // 本任务自己的总时长用 _lastDuration（只做进度文案），不要外溢成全局状态。
            }

            if (line.Contains("time=") && line.Contains("bitrate="))
            {
                string value = FileHelper.GetValueBetween(line, "time=", " ");
                try
                {
                    TimeSpan time = TimeSpan.Parse(value);
                    double ms = time.TotalMilliseconds;
                    double total = dto.timeDifference.TotalMilliseconds;
                    if (total <= 0) return;

                    int pct = (int)(ms * 100 / total);
                    string detail = "进度:" + value + " ~ " + dto.timeDifference.ToString("hh\\:mm\\:ss\\.fff")
                                    + " / " + _lastDuration + " ";
                    ReportProgress(pct, Math.Round(ms * 100 / total, 2) + "%", detail);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("解析进度失败：" + ex.Message);
                }
            }
        }

        private string _lastDuration = "";

        /// <summary>同步执行一条 ffmpeg 命令（对外）。算任务进程，可被「中断」掐断。</summary>
        public int Execute(string strArg)
        {
            LogProxyNote();
            strArg = EnsureOverwrite(strArg);
            AppendLog(strArg);
            int code = Ffmpeg.RunFFmpeg(strArg, null, true);
            if (code != 0)
                AppendLog("ffmpeg 执行失败（退出码 " + code + "），详见上方命令与 stderr。", false);
            return code;
        }

        // ════════════════════════ 任务中断（R99） ════════════════════════

        /// <summary>本次/上一次任务是否被用户中断（任务收尾时读它决定文案）</summary>
        public bool LastJobCancelled { get; private set; }

        private int _jobDepth;

        /// <summary>是否有任务正在跑（可重入计数：批量 = 一次外层 + N 次内层）</summary>
        public bool JobRunning { get { return _jobDepth > 0; } }

        /// <summary>
        /// 开始一次可中断任务（剪辑 / 切片 / 批量）。
        /// 🔴 只有最外层会真清中断标志 —— 批量里每处理一个文件都清，等于「中断了还在继续」。
        /// </summary>
        public void BeginJob()
        {
            _jobDepth++;
            if (_jobDepth != 1) return;
            LastJobCancelled = false;
            Ffmpeg.BeginJob();
        }

        /// <summary>中断当前任务：掐掉正在跑的 ffmpeg，后续步骤也不会再启动</summary>
        public void CancelJob()
        {
            Ffmpeg.CancelJob();
            LastJobCancelled = true;
            AppendLog(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + "用户中断了当前任务，正在停止…\r\n", false);
        }

        /// <summary>任务收尾（<see cref="LastJobCancelled"/> 保留，界面要读它显示结果）</summary>
        public void EndJob()
        {
            if (_jobDepth > 0) _jobDepth--;
            if (_jobDepth == 0) Ffmpeg.EndJob();
        }

        /// <summary>耗时的人话（12.3 秒 / 2 分 05 秒）</summary>
        public static string FormatElapsed(TimeSpan t)
        {
            if (t.TotalSeconds < 60) return t.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " 秒";
            return ((int)t.TotalMinutes).ToString(CultureInfo.InvariantCulture) + " 分 "
                 + t.Seconds.ToString("00", CultureInfo.InvariantCulture) + " 秒";
        }

        // ════════════════════════ 剪辑（普通 / 智能） ════════════════════════

        /// <summary>
        /// 剪辑入口：智能编码走 SmartCut，其余走普通命令拼接。
        /// <para>R99：外面包一层任务生命周期 —— 没人在跑就自己开一次，跑完关掉（可中断）。</para>
        /// </summary>
        public void EditVideo(string path1, string path2, bool batch)
        {
            bool owner = !JobRunning;
            if (owner) BeginJob();
            try { EditVideoCore(path1, path2, batch); }
            finally { if (owner) EndJob(); }
        }

        private void EditVideoCore(string path1, string path2, bool batch)
        {
            if (string.IsNullOrEmpty(path1)) { AppendLog("未选择处理文件"); return; }

            if (File.Exists(path2))
            {
                if (batch)
                {
                    AppendLog("已存在目标文件，跳过：" + path2);
                    // 让界面把"跳过"记进失败列表（旧版批处理让冲突项进失败列表，这里恢复该语义）
                    RaiseSafe(() => BatchSkipped?.Invoke(path1, "目标已存在"));
                }
                else
                {
                    RaiseSafe(() => MessageBox.Show("目标路径存在文件", "警告", MessageBoxButton.OK, MessageBoxImage.Information));
                }
                return;
            }

            var sw = Stopwatch.StartNew();
            var dto = new ProcessFileDto();
            AssignmentProcessFile(path1, path2, dto);

            // R89：纯流复制（帧同步快速剪辑 / m3u8 模式）根本不会重新编码 → 输出编码必然
            // 等于源编码。用户选了别的编码时直接挡住，避免「选了 H.265 出来还是 H.264」这种
            // 没有任何提示的偏差（用户可选：改输出编码，或改成整段编码）。
            if (!IsImageFile(path1) && !OutputCodecMatchesSource()
                && ((FastCutEnabled && FastCut == FastCutMode.FrameSync) || M3u8Mode))
            {
                string mode = M3u8Mode ? "m3u8 模式" : "快速剪辑 · 帧同步";
                string why = "「" + mode + "」是纯流复制，不会重新编码，\r\n" +
                             "输出编码只能跟着源文件的 " + CodecDisplayName(SourceCodec) +
                             "，没法输出「" + Encoder.Label + "」。\r\n\r\n" +
                             "请改选「整段编码」或关闭快速剪辑；或者把「输出编码」改成与源文件一致的编码。";
                if (batch)
                {
                    AppendLog("输出编码不可用（" + mode + "）：源 " + CodecDisplayName(SourceCodec) +
                              " / 目标 " + Encoder.Label);
                    RaiseSafe(() => BatchSkipped?.Invoke(path1, "输出编码与源编码不一致"));
                    return;
                }
                RaiseSafe(() => MessageBox.Show(why, "输出编码不可用",
                    MessageBoxButton.OK, MessageBoxImage.Information));
                return;
            }

            // R99：任务可能被中断（用户点「中断」→ Ffmpeg.CancelJob 掐掉正在跑的 ffmpeg）。
            // 中断时 ffmpeg 是被 kill 的，输出是半截文件，绝不能走「删除源文件进回收站」那条路。
            string outName = Path.GetFileName((path2 ?? "").Trim('"'));
            try
            {
                if (FastCut == FastCutMode.Smart && !IsImageFile(path1))
                    SmartCut(dto);
                else
                    ConvertVideo(ConvertCmd(dto), path1);
            }
            catch (Exception ex)
            {
                sw.Stop();
                if (Ffmpeg.JobCancelled)
                {
                    AppendLog("剪辑已中断：" + outName + "（已用 " + FormatElapsed(sw.Elapsed) + "）\r\n", false);
                    ReportProgress(0, "0%", "已中断");
                    return;
                }
                AppendLog("剪辑失败：" + outName + "，" + ex.Message
                        + "（已用 " + FormatElapsed(sw.Elapsed) + "）\r\n", false);
                throw;
            }

            sw.Stop();
            if (Ffmpeg.JobCancelled)
            {
                // 半截产物留着只会让下次「目标路径存在文件」——直接清掉
                try { FileHelper.DeleteFile((path2 ?? "").Trim('"')); } catch { }
                AppendLog("剪辑已中断：" + outName + "（已用 " + FormatElapsed(sw.Elapsed) + "）\r\n", false);
                ReportProgress(0, "0%", "已中断");
                return;
            }

            ReportStatus("耗时：" + sw.ElapsedMilliseconds + " ms");
            AppendLog("剪辑完成：" + outName + "，总耗时 " + FormatElapsed(sw.Elapsed) + "\r\n", false);
            DeleteSourceWithSetting(path1);
        }

        private static bool IsImageFile(string path)
        {
            return FileHelper.IsAppointFileByFileName(path, FfmConfig.IMAGE_EXTENSIONS);
        }

        /// <summary>
        /// 选中的输出编码族是否与源视频一致。**源编码探测不出来时按「一致」处理**（不拦），
        /// 免得在网络流 / 异常文件上莫名挡住用户。
        /// </summary>
        private bool OutputCodecMatchesSource()
        {
            if (string.IsNullOrEmpty(SourceCodec)) return true;
            // 「无」= 交给 ffmpeg 按容器决定：m3u8 / 帧同步下会走 -c copy（输出就是源编码），
            // 其它情况是 libx264，与源是否一致不是用户能指定的 —— 一律放行，别弹框拦。
            if (Encoder.Auto) return true;
            return string.Equals(Encoder.Codec, SourceCodec, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>当前选中的输出编码器（<see cref="EncoderCatalog.Find"/> 永不为 null）</summary>
        public VideoEncoderProfile Encoder { get { return EncoderCatalog.Find(VideoEncoder); } }

        /// <summary>输出编码族：h264 / hevc / av1。判「能不能流复制 / 能不能智能剪辑」用它</summary>
        public string OutputCodecFamily { get { return Encoder.Codec; } }

        /// <summary><c>-c:v xxx </c>。所有重编码分支统一走这里，别再写死 libx264 / h264_nvenc。</summary>
        public string VideoEncoderArgs() { return Encoder.EncoderArgs(); }

        /// <summary>
        /// 质量参数：软编 <c>-crf</c> / 硬编 <c>-cq</c>。
        /// <para>
        /// 🔴 <c>-1</c> / 空 = <b>什么都不拼</b>，交给编码器自己的默认（R92 回滚 R91）。
        /// R91 曾把 <c>-1</c> 映射成各编码器的「接近无损档」（x264 20 / x265 22），
        /// 等于用户没动任何设置、画质和体积却变了 —— 已按用户要求撤回。
        /// 想提高画质请用画质档位（<see cref="QualityCatalog"/>），不要在这里偷偷改语义。
        /// </para>
        /// </summary>
        public string VideoQualityArgs(string crf)
        {
            if (string.IsNullOrEmpty(crf) || crf == "-1") return "";
            return Encoder.QualityArgs(crf);
        }

        // ════════════════ 画质档位（R92）════════════════

        /// <summary>当前档位（<see cref="QualityCatalog.Find"/> 永不为 null）</summary>
        public QualityProfile Quality { get { return QualityCatalog.Find(QualityLevel); } }

        /// <summary>
        /// 把 <see cref="QualityLevel"/> 落到 <see cref="Crf"/> 上（当前编码族的取值）。
        /// 「自定义」不动 —— 那是用户手填的数字，档位无权覆盖。
        /// </summary>
        public void ApplyQualityLevel()
        {
            var q = Quality;
            if (q.IsCustom) return;
            Crf = q.ValueFor(OutputCodecFamily);
        }

        /// <summary>换画质档位（同时修正 <see cref="Crf"/>）</summary>
        public void SetQualityLevel(string id)
        {
            QualityLevel = QualityCatalog.Find(id).Id;
            ApplyQualityLevel();
        }

        /// <summary>
        /// 换输出编码器。<b>档位跟着走</b>：原来选「高画质」，H.264→H.265 时 CRF 从 23 变 28，
        /// 而不是留在 23（那在 x265 上是「极高画质」，体积会白涨一截）。
        /// 「自定义」不动数字。
        /// </summary>
        public void SetVideoEncoder(string id)
        {
            var p = EncoderCatalog.Find(id);
            VideoEncoder = p.Id;
            // R100「无」：既然一个画质参数都不传，界面就别再挂着一个「高画质 23」骗人
            // —— 档位归到「编码默认」，码率系数回 -1（显示「码率系数」，不带括号真值）。
            if (p.Auto)
            {
                QualityLevel = QualityCatalog.DefaultId;
                Crf = -1;
                return;
            }
            ApplyQualityLevel();
        }

        /// <summary>
        /// 用户手改了码率系数。正好等于某个档位的值就认那个档位，否则落到「自定义」。
        /// </summary>
        public void SetCrf(double crf)
        {
            Crf = crf;
            QualityLevel = crf < 0
                ? QualityCatalog.DefaultId
                : QualityCatalog.Match((int)Math.Round(crf), OutputCodecFamily).Id;
        }

        /// <summary>
        /// 把「压缩建议」一次性落到当前参数上（R102 一键填入）。
        /// <para>
        /// 🔴 顺序不能反：<see cref="SetVideoEncoder"/> 内部会按画质档重算 <see cref="Crf"/>，
        /// 先设 Crf 再换编码器会被覆盖回档位默认值（H.264 23 → H.265 28 那套换算）。
        /// </para>
        /// </summary>
        public void ApplyCompressAdvice(int outputShortSide, string encoderId, int crf,
                                        int srcW = 0, int srcH = 0)
        {
            // 🔴 R102·2：压缩页还没载入任何文件时 VideoWidth 是 0，输出下拉按「源短边」
            //    列档位就一个都列不出来，刚填进来的 1080p 会被当成非法值清成 0
            //    （用户实测：编码器/CRF 填上了，输出还是「原始」）。
            //    分析的就是压缩页要处理的那一份，尺寸直接认领；真载入文件时会被重新探测覆盖。
            if (srcW > 0 && srcH > 0 && VideoWidth <= 0)
            {
                VideoWidth = srcW;
                VideoHeight = srcH;
            }

            SetVideoEncoder(string.IsNullOrEmpty(encoderId) ? "hevc_x265" : encoderId);
            if (crf > 0) SetCrf(crf);
            OutputShortSide = Math.Max(0, outputShortSide);
        }

        /// <summary>
        /// 重编码时的完整编码参数：<c>-c:v xxx </c> + 必要的 tag。
        /// <para>
        /// HEVC 进 mp4 / mov 必须打 <c>-tag:v hvc1</c>（ffmpeg 默认写 hev1，Apple 系 / QuickTime
        /// 会当成不认识的格式）。但 <c>-tag:v hvc1</c> 配 h264 或 mkv 会直接报错，
        /// 所以只在「HEVC + mp4/mov」这一种组合下给。
        /// </para>
        /// </summary>
        public string VideoEncodeArgs(string targetPath)
        {
            string s = Encoder.EncoderArgs();
            if (!Encoder.Hvc1InMp4) return s;
            string ext = "";
            try { ext = Path.GetExtension((targetPath ?? "").Trim('"')).ToLowerInvariant(); } catch { }
            if (ext == ".mp4" || ext == ".mov") s += "-tag:v hvc1 ";
            return s;
        }

        /// <summary>
        /// 当前旋转选项对应的 vf 片段（无旋转返回 <c>null</c>）。
        /// <para>
        /// R93 从 <see cref="AssignmentProcessFile"/> 里提出来做**唯一来源**：
        /// 画质评估页比对「旋转过的成品 vs 原始源」时，参考侧必须套同一段 vf，
        /// 否则两边几何对不上（实测 PSNR 只有 10.9 dB）。
        /// </para>
        /// </summary>
        public string RotationFilter()
        {
            if (Rotation == -1 || Rotation == 6) return null;
            if (Rotation == 4) return "hflip";
            if (Rotation == 5) return "vflip";
            if (Rotation == 7) return "hflip,vflip";
            return "transpose=" + Rotation.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>按当前界面选项填充任务参数</summary>
        public void AssignmentProcessFile(string path1, string path2, ProcessFileDto processFile)
        {
            processFile.processFile = "\"" + path1 + "\"";
            processFile.targetFile = "\"" + path2 + "\"";

            processFile.vf = RotationFilter();

            processFile.crf = Crf.ToString(CultureInfo.InvariantCulture);
            processFile.beginTime = _time1Text;
            processFile.endTime = _time2Text;
        }

        private string _time1Text = "";
        private string _time2Text = "";

        /// <summary>由界面同步当前选择的时间范围</summary>
        public void SetTimeRange(string beginText, string endText)
        {
            _time1Text = beginText ?? "";
            _time2Text = endText ?? "";
            RaiseSafe(() => SelectionChanged?.Invoke(_time1Text, _time2Text));
        }

        /// <summary>拼接普通剪辑的 ffmpeg 命令</summary>
        public string ConvertCmd(ProcessFileDto processFile)
        {
            bool isImage = FileHelper.IsAppointFileByFileName(processFile.processFile, FfmConfig.IMAGE_EXTENSIONS);
            string strArg = "";

            if (M3u8Mode) strArg += "-allowed_extensions ALL ";

            // 本次是否会给视频轨挂滤镜（旋转 / 翻转 / 裁剪）。
            // 流复制（-c copy）与滤镜在 ffmpeg 里互斥：同时出现会直接
            // "Filtering and streamcopy cannot be used together" 报错、输出文件根本建不出来，
            // 所以凡是需要滤镜的组合都不能再选流复制。
            bool needsVideoFilter = !M3u8Mode && !isImage
                && (!string.IsNullOrEmpty(processFile.vf)
                    || (CropWidth > 0 && CropHeight > 0 && !(CropWidth == VideoWidth && CropHeight == VideoHeight))
                    || OutputScaleFilter() != null);

            // 帧同步（纯流复制）时用帧数而不是结束时间定尾边界：
            // -to 在流复制下会多带几帧，单条剪辑表现为多出 100ms 尾巴，
            // 「切片并合并」时这些多出来的帧会和下一段重叠，接缝处画面停顿 + 音频断点。
            // 有滤镜时不再走流复制，帧数封顶也就无从谈起（-to 才是对的）。
            bool frameSyncCopy = FastCut == FastCutMode.FrameSync && !needsVideoFilter;
            long copyFrames = 0;
            if (FastCutEnabled && frameSyncCopy && !isImage
                && !string.IsNullOrEmpty(processFile.beginTime) && !string.IsNullOrEmpty(processFile.endTime))
            {
                copyFrames = ComputeCopyFrames(processFile.processFile, processFile.beginTime, processFile.endTime);
            }

            // m3u8 模式下 **`-allowed_extensions ALL` 必须是 `-i` 之前的第一项且不能有别的输入选项**。
            // 旧版把两者排得很巧：m3u8 分支里根本不会同时出现 `-ss/-to`
            // （下面 `checkBox10.Checked` 那段在 m3u8 之前就把"-ss"拼掉了）。
            // 早期新版把 `-ss/-to` 无条件提到 `-i` 前面，就变成
            //   -allowed_extensions ALL -ss 0 -to 10 -i ...
            // ffmpeg 会把 `-allowed_extensions` 解析成"下一个输入文件的选项"→
            // "Option allowed_extensions not found / Error opening input files"，
            // **输出文件一个都建不出来**。所以这里按模式分流：
            //   m3u8         → 只有 -allowed_extensions 在 -i 前，-ss/-to 挪到 -i 后
            //   其余（快速剪辑等）→ 保持 -ss/-to 在 -i 前的精确 seek 语义
            bool needSeek = FastCutEnabled && !isImage
                && !string.IsNullOrEmpty(processFile.beginTime) && processFile.endTime != null;
            bool seekAfterInput = needSeek && M3u8Mode;   // m3u8 必须让位给 -allowed_extensions

            if (needSeek && !seekAfterInput)
            {
                strArg += "-ss " + processFile.beginTime + " ";
                if (copyFrames <= 0) strArg += "-to " + processFile.endTime + " ";
            }

            strArg += "-i " + processFile.processFile + " ";

            if (seekAfterInput)
            {
                strArg += "-ss " + processFile.beginTime + " -to " + processFile.endTime + " ";
            }

            if (!M3u8Mode && !isImage)
            {
                // 滤镜链顺序：先旋转（processFile.vf）或裁剪，最后缩放到输出尺寸。
                // 缩放必须排在几何操作之后 —— 先缩再转会让 transpose 的坐标假设失效。
                string vfText = null;
                if (!string.IsNullOrEmpty(processFile.vf))
                    vfText = processFile.vf;
                else if (CropWidth > 0 && CropHeight > 0
                         && !(CropWidth == VideoWidth && CropHeight == VideoHeight))
                    vfText = "crop=" + CropWidth + ":" + CropHeight + ":" + CropStartX + ":" + CropStartY;

                string scaleVf = OutputScaleFilter();   // R102：输出分辨率
                if (!string.IsNullOrEmpty(scaleVf))
                    vfText = string.IsNullOrEmpty(vfText) ? scaleVf : vfText + "," + scaleVf;

                if (!string.IsNullOrEmpty(vfText))
                    strArg += "-vf \"" + vfText + "\" ";
            }

            bool hasCrf = !string.IsNullOrEmpty(processFile.crf) && processFile.crf != "" && processFile.crf != "-1";

            // R91：视频**即使留 -1 也要给**质量参数（映射到该编码器的高质量档）。
            // 图片仍只在显式填了值时才给 -q:v —— 图片默认 q=2 已经很高，再往上没意义。
            // 纯流复制（-c copy）不重编码，质量参数只会被 ffmpeg 忽略，直接跳过。
            if (!M3u8Mode)
            {
                if (isImage)
                {
                    if (hasCrf) strArg += "-q:v " + processFile.crf + " ";
                }
                else if (!frameSyncCopy)
                {
                    strArg += VideoQualityArgs(processFile.crf);
                }
            }

            if (isImage && !string.IsNullOrEmpty(_cropEndText))
            {
                string wide = _cropEndText.Split(',')[0];
                strArg += "-vf \"scale = " + wide + ":-1\" ";
            }

            // 🔴 R100：m3u8 必须**最先判**，优先级高于「快速剪辑」。
            //    本地 m3u8 → mp4 的语义就是「换容器」= 纯流复制；旧版把 checkBox10 排在前面，
            //    用户只要开着「快速剪辑 · 全重编码」，命令就变成 `-c:v libx264`（还因为 m3u8
            //    分支不给质量参数，连 -crf 都没有）—— 用户实测报「本来是秒转，现在重新编码了」。
            //    另外 EditVideo 里那条守卫一直是按「m3u8 = 纯流复制」写的，分支顺序必须跟它一致。
            if (!isImage && M3u8Mode)
            {
                strArg += "-c copy -bsf:a aac_adtstoasc ";
                // 帧同步带的时间区间仍然是「按帧数封尾」，流复制下 -to 会多带几帧
                if (copyFrames > 0) strArg += "-frames:v " + copyFrames + " ";
            }
            else if (!isImage && FastCutEnabled)
            {
                if (frameSyncCopy)
                {
                    strArg += "-c copy ";
                    strArg += "-avoid_negative_ts make_zero ";
                    if (copyFrames > 0) strArg += "-frames:v " + copyFrames + " ";
                }
                else if (FastCut == FastCutMode.FullEncode)
                {
                    strArg += VideoEncodeArgs(processFile.targetFile);
                }
                else if (needsVideoFilter)
                {
                    // 选了帧同步（或没选模式）却又要旋转 / 裁剪：流复制带不了滤镜，
                    // 只能改成重编码视频轨，音频仍保持复制，尽量少动用户原来的参数。
                    strArg += VideoEncodeArgs(processFile.targetFile);
                    strArg += "-c:a copy ";
                }
                else
                {
                    strArg += "-c copy ";
                }
            }
            else if (!isImage && !string.IsNullOrEmpty(processFile.beginTime))
            {
                strArg += VideoEncodeArgs(processFile.targetFile);
                strArg += "-acodec copy -ss " + processFile.beginTime + " -to " + processFile.endTime + " ";
            }
            else if (!isImage)
            {
                // 没开快速剪辑、也没有时间区间：旧版这里**不带任何 -c:v**，交给 ffmpeg 默认
                // （= libx264）。R89 起必须显式给编码器，否则「选了 H.265」会静默输出 H.264。
                strArg += VideoEncodeArgs(processFile.targetFile);
            }

            strArg += processFile.targetFile + " ";
            return strArg;
        }

        private string _cropEndText = "";

        /// <summary>由界面同步"终点"坐标文本（图片缩放用）</summary>
        public void SetCropEndText(string text) { _cropEndText = text ?? ""; }

        /// <summary>
        /// 根据勾选项决定是否把源文件送进回收站。
        /// 与旧工程 <c>DeleteFileRecycleWithSetting(path, isForce)</c> 的条件完全对齐：
        /// 文件存在 且 勾选「删除原视频进回收站」且（<paramref name="isForce"/> 或「延迟执行」未勾选）才真正回收。
        /// <para>
        /// 「延迟执行」这一层很关键：队列模式下命令只是入队尚未执行，此时若把源文件回收掉，
        /// 等队列真正跑起来时输入已经没了。旧版靠这个条件挡住，新版此前漏掉了。
        /// </para>
        /// </summary>
        public void DeleteSourceWithSetting(string path, bool isForce = false)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            if (!RecycleSource) return;
            if (DelayedExecute && !isForce) return;
            FileHelper.DeleteToRecycleBin(path);
        }

        /// <summary>
        /// 智能剪辑（2026-10-04 v3 架构）：**视频与音频彻底分离**。
        /// <para>
        /// 视频：重编码头 [begin→关键帧) + 流复制中段 [关键帧→关键帧/文件尾) + 重编码尾 [关键帧→end)，
        /// 分段**只含视频轨**，全部落在帧网格上，拼接是纯帧级拼接，天然无缝。
        /// </para>
        /// <para>
        /// 音频：不再跟着分段拼接（旧架构把音频留在分段里 concat，接缝处跨段的音频包会被
        /// concat demuxer 撕成 1 采样的碎片包——这才是"背景音乐断点/杂音"的真正根源，
        /// 之前按帧数修边界只治好了视频一半）。改为对源文件**一次性整轨流复制**
        /// （永远在源包网格上，结构上不存在接缝），最后与视频轨 mux。
        /// 音频起点必须锚在用户选的精确切点（输出侧 <c>-ss</c>，误差 ≤ 1 个音频包）；
        /// 曾用 concat <c>inpoint</c> 定点，实测会反向寻位到切点之前（本例 -6.56s）——
        /// 视频对、音频整条前移，即"音频偏移很远"。
        /// </para>
        /// </summary>
        public void SmartCut(ProcessFileDto processFile)
        {
            string rawInput = processFile.processFile.Trim('"');
            string rawOutput = processFile.targetFile.Trim('"');
            double startSeconds = TimeSpan.Parse(processFile.beginTime).TotalSeconds;
            double endSeconds = TimeSpan.Parse(processFile.endTime).TotalSeconds;

            if (endSeconds <= startSeconds)
            {
                RaiseSafe(() => MessageBox.Show("起止时间不合法，无法完成智能剪辑", "警告", MessageBoxButton.OK, MessageBoxImage.Information));
                return;
            }

            // 帧率 / 像素格式：流复制段按帧数切、重编码段对齐源参数
            var info = Probe.GetStreamInfo(rawInput);

            // ── 格式守卫：智能剪辑靠"中段流复制 + 头尾同编码重编码"再拼接，
            //    源视频必须与重编码段同编码（H.264），否则 SPS/PPS 不同、拼接必然损坏。
            //    条件不满足时直接拒绝，绝不回退整段重编码。──
            // R89：输出编码也必须是 H.264 —— 头尾两段用的是「选中的输出编码」，
            //     选了 HEVC / AV1 时中段仍是源的 H.264，拼起来必坏。
            if (!Encoder.Auto && !string.Equals(Encoder.Codec, "h264", StringComparison.OrdinalIgnoreCase))
            {
                RaiseSafe(() => MessageBox.Show(
                    "智能剪辑只能输出 H.264。\r\n" +
                    "当前输出编码是「" + Encoder.Label + "」—— 分段无损拼接要求头尾重编码段\r\n" +
                    "与中段流复制的源视频同为 H.264，否则拼不起来。\r\n" +
                    "请把「输出编码」改回 H.264，或改用普通剪辑。", "智能剪辑不可用",
                    MessageBoxButton.OK, MessageBoxImage.Warning));
                return;
            }
            if (info == null || !string.Equals(info.VideoCodec, "h264", StringComparison.OrdinalIgnoreCase))
            {
                string codec = (info != null && !string.IsNullOrEmpty(info.VideoCodec)) ? info.VideoCodec : "未知";
                RaiseSafe(() => MessageBox.Show(
                    "智能剪辑不支持此视频编码（" + codec + "）。\r\n" +
                    "分段无损拼接要求源视频为 H.264，HEVC / AV1 等格式无法拼接。\r\n" +
                    "请改用普通剪辑。", "智能剪辑不可用", MessageBoxButton.OK, MessageBoxImage.Warning));
                return;
            }
            if (info.FrameRate <= 0)
            {
                RaiseSafe(() => MessageBox.Show(
                    "智能剪辑要求恒定帧率视频（当前帧率未知或为可变帧率）。\r\n请改用普通剪辑。",
                    "智能剪辑不可用", MessageBoxButton.OK, MessageBoxImage.Warning));
                return;
            }
            if ((!M3u8Mode && !string.IsNullOrEmpty(processFile.vf)) ||
                (!M3u8Mode && CropWidth > 0 && CropHeight > 0
                 && !(CropWidth == VideoWidth && CropHeight == VideoHeight)))
            {
                RaiseSafe(() => MessageBox.Show(
                    "智能剪辑不支持与缩放 / 裁剪同时使用（滤镜无法作用于流复制段）。\r\n请改用普通剪辑。",
                    "智能剪辑不可用", MessageBoxButton.OK, MessageBoxImage.Warning));
                return;
            }

            var plan = BuildSmartCutVideoParts(rawInput, startSeconds, endSeconds, processFile, info);
            if (plan == null || plan.VideoParts.Count == 0)
            {
                // 中断导致的空计划不该弹「失败」框（用户自己停的）
                if (Ffmpeg.JobCancelled) return;
                RaiseSafe(() => MessageBox.Show("智能剪辑失败：关键帧定位或分段生成失败", "警告", MessageBoxButton.OK, MessageBoxImage.Information));
                return;
            }

            var temps = new List<string>(plan.VideoParts);
            try
            {
                // ── 视频：分段拼接（每段只有视频轨，帧网格对齐 → 帧级无缝）──
                string videoFile;
                if (plan.VideoParts.Count == 1)
                {
                    videoFile = plan.VideoParts[0];
                }
                else
                {
                    videoFile = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + "_v.mp4");
                    ConcatSegments(plan.VideoParts, videoFile);
                    temps.Add(videoFile);
                }
                ReportProgress(60, "60%", "");

                // ── 音频：整轨一次性流复制（在源包网格上，不存在任何接缝）──
                bool wantAudio = info == null || info.HasAudio;
                string audioFile = wantAudio ? ExtractAudioRangeCopy(rawInput, startSeconds, endSeconds) : null;
                if (audioFile != null) temps.Add(audioFile);

                if (wantAudio && audioFile == null && (info == null || info.HasAudio))
                {
                    // 音轨无法流复制（PCM 等容器不兼容）：直接拒绝，不回退整段重编码
                    foreach (string t in temps) FileHelper.DeleteFile(t);
                    temps.Clear();
                    RaiseSafe(() => MessageBox.Show(
                        "智能剪辑无法处理该音轨（需为可流复制的编码，如 AAC）。\r\n请改用普通剪辑。",
                        "智能剪辑不可用", MessageBoxButton.OK, MessageBoxImage.Warning));
                    ReportProgress(100, "100%", "");
                    return;
                }

                // ── 合成 ──
                if (audioFile != null)
                {
                    Execute("-i \"" + videoFile + "\" -i \"" + audioFile +
                            "\" -map 0:v:0 -map 1:a:0 -c copy \"" + rawOutput + "\"");
                    if (!File.Exists(rawOutput)) throw new Exception("音视频合成失败");
                }
                else
                {
                    File.Move(videoFile, rawOutput);
                }
                ReportProgress(90, "90%", "");
            }
            finally
            {
                foreach (string t in temps) FileHelper.DeleteFile(t);
            }

            ReportProgress(100, "100%", "");
        }

        /// <summary>智能剪辑视频分段计划：分段文件 + 总帧数（切片合并时用于计算音画漂移）</summary>
        private class SmartCutPlan
        {
            public readonly List<string> VideoParts = new List<string>();
            public long TotalFrames;
        }

        /// <summary>
        /// 生成 [startSeconds, endSeconds) 的智能剪辑**视频分段**（每段只含视频轨）。
        /// 前置条件（H.264 / 恒定帧率 / 无滤镜）由 <see cref="SmartCut"/> 的格式守卫保证；
        /// 此处不满足只返回 null，**不回退整段重编码**。
        /// 返回 null = 无法完成（起止非法 / 条件不满足 / 分段命令失败）。
        /// </summary>
        private SmartCutPlan BuildSmartCutVideoParts(string rawInput, double startSeconds, double endSeconds,
                                                     ProcessFileDto processFile, StreamInfo info)
        {
            if (endSeconds <= startSeconds) return null;

            double fps = info != null ? info.FrameRate : 0;
            bool hasVf = (!M3u8Mode && !string.IsNullOrEmpty(processFile.vf)) ||
                         (!M3u8Mode && CropWidth > 0 && CropHeight > 0
                          && !(CropWidth == VideoWidth && CropHeight == VideoHeight));
            if (fps <= 0 || hasVf) return null;   // 防御性拒绝，不回退整段重编码

            // ── 关键帧定位（沿用边界补全：游标落在全视频首/尾关键帧区间之外时补齐另一侧）──
            var startPair = Probe.GetKeyframesAround(rawInput, startSeconds);
            var endPair = Probe.GetKeyframesAround(rawInput, endSeconds);
            double? kfBeforeStart = startPair.Item1, kfAfterStart = startPair.Item2;
            double? kfBeforeEnd = endPair.Item1, kfAfterEnd = endPair.Item2;

            if (!kfBeforeStart.HasValue && kfAfterStart.HasValue) kfBeforeStart = 0;
            if (!kfBeforeEnd.HasValue && kfAfterEnd.HasValue) kfBeforeEnd = 0;
            if (!kfAfterEnd.HasValue && kfBeforeEnd.HasValue)
            {
                double videoDuration = Ffmpeg.GetDurationSeconds(rawInput);
                if (videoDuration > 0) kfAfterEnd = Math.Max(videoDuration, endSeconds);
            }

            // ── 帧索引（fps 网格；与普通重编码剪辑的帧数语义一致）──
            long firstFrame = (long)Math.Ceiling(startSeconds * fps - 1e-6);                    // 含
            long endFrame = (long)Math.Round(endSeconds * fps, MidpointRounding.AwayFromZero);  // 不含
            double duration = Ffmpeg.GetDurationSeconds(rawInput);
            if (duration > 0 && endSeconds > duration - 0.001)
                endFrame = (long)Math.Round(duration * fps, MidpointRounding.AwayFromZero);
            if (endFrame <= firstFrame) return null;

            // 复制段起点：begin 恰好在关键帧上 → 从该关键帧直接流复制（全程无损）；
            // 否则重编码 [begin → 下一个关键帧)；begin 之后没有关键帧 → 整段重编码
            const double kfEps = 0.001;
            bool beginOnKf = kfBeforeStart.HasValue && Math.Abs(kfBeforeStart.Value - startSeconds) < kfEps;
            long headEnd;
            double copyStart = -1;
            if (beginOnKf)
            {
                copyStart = kfBeforeStart.Value;
                headEnd = FrameToIndex(kfBeforeStart.Value, fps);
            }
            else if (kfAfterStart.HasValue)
            {
                copyStart = kfAfterStart.Value;
                headEnd = FrameToIndex(kfAfterStart.Value, fps);
            }
            else
            {
                headEnd = endFrame;
            }
            if (headEnd > endFrame) headEnd = endFrame;

            // 尾段：end 落在关键帧区间内部、或落在文件尾（末关键帧之后）→ 该区间开头到 end 重编码。
            // 恰好收在关键帧上：流复制收在关键帧边界是安全的，不会撕开 B 帧的前向参考（此时 tailAnchor == endFrame，尾段为空）。
            // 注：end 在文件尾时若走中段流复制直通 EOF，末帧的 sample duration 在 concat 阶段会丢失（容器时长少 1 帧），
            //     故用 <= 让"结束点 = 末关键帧之后到文件尾"的切片也走尾段重编码（实测容器时长与普通剪辑完全一致）。
            long tailAnchor = kfBeforeEnd.HasValue ? FrameToIndex(kfBeforeEnd.Value, fps) : endFrame;
            long nextKfAfterEnd = kfAfterEnd.HasValue ? FrameToIndex(kfAfterEnd.Value, fps) : long.MaxValue;
            long tailStart = endFrame;
            if (headEnd < endFrame && endFrame <= nextKfAfterEnd && endFrame > tailAnchor)
                tailStart = tailAnchor;

            long nHead = headEnd - firstFrame;
            long nMid = Math.Max(0, tailStart - headEnd);
            long nTail = endFrame - tailStart;

            var plan = new SmartCutPlan { TotalFrames = endFrame - firstFrame };

            if (nHead > 0)
            {
                string part = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + "_h.mp4");
                Execute(BuildVideoEncodeCommand(rawInput, startSeconds, 0, nHead, part, processFile, info));
                if (Ffmpeg.JobCancelled) return null;
                if (!File.Exists(part)) return null;
                plan.VideoParts.Add(part);
            }
            if (nMid > 0)
            {
                string part = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + "_m.mp4");
                Execute(string.Format(CultureInfo.InvariantCulture,
                    "-ss {0:F9} -i \"{1}\" -map 0:v:0 -c copy -frames:v {2} \"{3}\"",
                    copyStart, rawInput, nMid, part));
                if (Ffmpeg.JobCancelled) return null;
                if (!File.Exists(part)) return null;
                plan.VideoParts.Add(part);
            }
            if (nTail > 0)
            {
                string part = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + "_t.mp4");
                Execute(BuildVideoEncodeCommand(rawInput, kfBeforeEnd.Value, 0, nTail, part, processFile, info));
                if (Ffmpeg.JobCancelled) return null;
                if (!File.Exists(part)) return null;
                plan.VideoParts.Add(part);
            }

            return plan.VideoParts.Count > 0 ? plan : null;
        }

        private static long FrameToIndex(double seconds, double fps)
        {
            return (long)Math.Round(seconds * fps, MidpointRounding.AwayFromZero);
        }

        /// <summary>
        /// 视频轨重编码命令（智能剪辑头 / 尾 / 整段兜底共用）。
        /// 输入侧 <c>-ss</c>：重编码时是帧精确寻位，首帧就是 &gt;= startSec 的第一个源帧。
        /// <paramref name="capSeconds"/> &gt; 0 加 <c>-to</c> 封时长（帧率未知时用）；
        /// <paramref name="frames"/> &gt; 0 加 <c>-frames:v</c> 封帧数（恒定帧率时用，边界精确到帧）。
        /// </summary>
        private string BuildVideoEncodeCommand(string input, double startSec, double capSeconds, long frames,
                                                string output, ProcessFileDto processFile, StreamInfo info)
        {
            string s = string.Format(CultureInfo.InvariantCulture,
                "-ss {0:F9} -i \"{1}\" -map 0:v:0 ", startSec, input);
            s += VideoEncodeArgs(output);

            if (info != null && !string.IsNullOrEmpty(info.PixFmt) && EncodablePixFmts.Contains(info.PixFmt))
                s += "-pix_fmt " + info.PixFmt + " ";
            if (info != null && info.FrameRate > 0)
                s += "-r " + info.FrameRate.ToString("0.####", CultureInfo.InvariantCulture) + " ";

            // R91：-1 也走（映射到该编码器的高质量档）。这里是智能剪辑的头尾重编码，
            // 一定是真编码，不存在"流复制忽略质量参数"的问题。
            if (!M3u8Mode)
            {
                s += VideoQualityArgs(processFile.crf);
            }

            if (!M3u8Mode && !string.IsNullOrEmpty(processFile.vf))
                s += "-vf " + processFile.vf + " ";
            else if (!M3u8Mode && CropWidth > 0 && CropHeight > 0
                     && !(CropWidth == VideoWidth && CropHeight == VideoHeight))
                s += "-vf crop=" + CropWidth + ":" + CropHeight + ":" + CropStartX + ":" + CropStartY + " ";

            if (capSeconds > 0) s += "-to " + capSeconds.ToString("F9", CultureInfo.InvariantCulture) + " ";
            if (frames > 0) s += "-frames:v " + frames + " ";
            s += "\"" + output + "\" ";
            return s;
        }

        /// <summary>
        /// 把 [targetSeconds, endSec] 的音频一次性流复制为临时 m4a，失败返回 null。
        /// 音频始终留在源文件的包网格上 → 之后与视频轨合成不存在接缝。
        /// <para>
        /// 实现要点（修正）：<c>-ss</c>/<c>-t</c> 必须放在 **输出侧**。
        /// 输入侧 <c>-ss</c> 在 mp4 上会按 chunk 反向寻位、连出一整块预滚音频（实测首包 pts 到 -1.0s）；
        /// 而 concat demuxer 的 <c>inpoint</c> 虽设想是"整包丢弃"，实测会反向寻位到目标之前约 6.5s
        /// 并把中间的包原样输出，导致音频整条前移——这正是"音频偏移很远"的成因。
        /// 输出侧 <c>-ss</c> 按包 pts 顺序丢弃，起点误差 ≤ 1 个音频包（≈23ms），且实测 200ms 内完成。
        /// </para>
        /// </summary>
        private string ExtractAudioRangeCopy(string rawInput, double targetSeconds, double endSec)
        {
            string outFile = null;
            try
            {
                double len = Math.Max(0.01, endSec - targetSeconds);
                outFile = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + "_a.m4a");

                Execute(string.Format(CultureInfo.InvariantCulture,
                    "-i \"{0}\" -map 0:a:0 -c copy -ss {1:F9} -t {2:F9} -avoid_negative_ts make_zero \"{3}\"",
                    rawInput, targetSeconds, len, outFile));

                if (File.Exists(outFile) && new FileInfo(outFile).Length > 1024) return outFile;

                FileHelper.DeleteFile(outFile);
                return null;
            }
            catch
            {
                if (outFile != null) FileHelper.DeleteFile(outFile);
                return null;
            }
        }

        /// <summary>时长换算成帧数；帧率不可用时返回 0</summary>
        private static long RoundToFrameCount(double seconds, double fps)
        {
            if (fps <= 0 || seconds <= 0) return 0;
            double frames = Math.Round(seconds * fps, MidpointRounding.AwayFromZero);
            return frames >= 1 ? (long)frames : 0;
        }

        /// <summary>
        /// 流复制剪辑（帧同步模式）应该切多少帧。源必须是恒定帧率，否则返回 0（调用方退回按时间切）。
        /// 注意起点：ffmpeg 的输入侧 <c>-ss</c> 是从「不超过起点时间的最后一个关键帧」开始输出的，
        /// 所以帧数要按 (终点 - 该关键帧) 算，而不是按用户给的时间差算。
        /// </summary>
        private long ComputeCopyFrames(string processFileToken, string beginTime, string endTime)
        {
            try
            {
                string file = (processFileToken ?? "").Trim('"');
                if (file.Length == 0 || !File.Exists(file)) return 0;

                var info = Probe.GetStreamInfo(file);
                if (info.FrameRate <= 0) return 0;

                double begin = TimeSpan.Parse(beginTime).TotalSeconds;
                double end = TimeSpan.Parse(endTime).TotalSeconds;
                if (end <= begin) return 0;

                var pair = Probe.GetKeyframesAround(file, begin);
                double realStart = pair.Item1 ?? begin;

                return RoundToFrameCount(end - realStart, info.FrameRate);
            }
            catch { return 0; }
        }

        /// <summary>
        /// 按顺序把已切好的片段拼成一个文件。纯流复制，不重编码。
        /// 前提：各段的编码参数与帧边界都已经对齐（见 BuildSmartCutVideoParts / BuildVideoEncodeCommand），
        /// 否则接缝处可能出现丢帧、重复帧或音频空洞。
        /// </summary>
        private void ConcatSegments(IList<string> parts, string output)
        {
            FileHelper.DeleteFile(output);

            if (parts.Count == 1)
            {
                File.Move(parts[0], output);
                return;
            }

            string concatList = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".txt");
            using (var sw = new StreamWriter(concatList, false, new UTF8Encoding(false)))
            {
                foreach (string f in parts)
                    sw.WriteLine("file '" + f.Replace("\\", "\\\\") + "'");
            }

            Execute("-f concat -safe 0 -i \"" + concatList + "\" -c copy \"" + output + "\"");
            FileHelper.DeleteFile(concatList);
        }

        /// <summary>重编码 x264 能吃的像素格式白名单，避免把源格式原样传下去导致编码失败</summary>
        private static readonly HashSet<string> EncodablePixFmts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "yuv420p", "yuv422p", "yuv444p",
            "yuvj420p", "yuvj422p", "yuvj444p",
            "yuv420p10le", "yuv422p10le", "yuv444p10le",
            "nv12", "nv16"
        };

        // ════════════════════════ 输出（可延迟执行） ════════════════════════

        /// <summary>执行输出命令；勾选"延迟执行"时改为入队</summary>
        public void ConvertVideo(string strArg, string delPath, LinkedList<string> deleteFileList = null)
        {
            var dto = new ExecuteProcessDto();
            if (!string.IsNullOrEmpty(_time2Text) && !string.IsNullOrEmpty(_time1Text))
                dto.timeDifference = TimeSpan.Parse(_time2Text).Subtract(TimeSpan.Parse(_time1Text));

            dto.strArgList = new LinkedList<string>(new[] { strArg });
            dto.deleteFileList = deleteFileList;
            dto.outputConvertVideo = "OutputConvertVideo";
            dto.state = CurrentState;
            dto.path = delPath;

            if (DelayedExecute)
            {
                Enqueue(dto);
                ReportProgress(100, "100%", "");
                return;
            }

            RunFFmpegWithProgress(strArg, dto, false);
            ReportProgress(100, "100%", "");
        }

        public void ConvertVideo(string strArg) { ConvertVideo(strArg, null, null); }

        public void ConvertVideo(string strArg, LinkedList<string> deleteFileList) { ConvertVideo(strArg, null, deleteFileList); }

        // ════════════════════════ 截图 / 封面 / 马赛克 ════════════════════════

        /// <summary>按时间点抓帧保存到文件（旧工程 GetPicBase）</summary>
        public void CaptureToFile(string timeText, string pathWithoutExt)
        {
            string strArg = " -ss " + timeText + " -i \"" + InputPath + "\""
                          + " -vframes 1 -q:v 2 -y \"" + pathWithoutExt + ".jpg\" ";
            FileHelper.DeleteFile(pathWithoutExt + ".jpg");

            if (DelayedExecute)
            {
                var dto = new ExecuteProcessDto
                {
                    strArgList = new LinkedList<string>(new[] { strArg }),
                    outputConvertVideo = "OutputGetPicBase",
                    state = CurrentState,
                    path = pathWithoutExt
                };
                Enqueue(dto);
            }
            else
            {
                Task.Run(() =>
                {
                    Ffmpeg.RunFFmpeg(strArg, null);
                    RaiseSafe(() =>
                    {
                        try
                        {
                            if (File.Exists(pathWithoutExt + ".jpg"))
                            {
                                var bmp = new BitmapImage();
                                bmp.BeginInit();
                                bmp.CacheOption = BitmapCacheOption.OnLoad;
                                bmp.UriSource = new Uri(pathWithoutExt + ".jpg", UriKind.RelativeOrAbsolute);
                                bmp.EndInit();
                                bmp.Freeze();
                                PreviewFrameReady?.Invoke(bmp);
                            }
                        }
                        catch { }
                    });
                    FileHelper.DeleteFile(pathWithoutExt + ".jpg");
                });
            }
        }

        /// <summary>
        /// 马赛克命令：**真·像素化**，只作用在框选区域上。
        /// <para>
        /// 🔴 以前用的是 <c>delogo</c> —— 那是「去水印」滤镜，拿周围像素往区域里插值，
        /// 大区域会拉出一条条色带、边界发虚，看着像"这块被裁掉了"，根本不是马赛克。
        /// 现在：把选区 crop 出来 → 缩到 1/16（area 取平均）→ 按 neighbor 放大回原尺寸
        /// （块边缘保持硬边），再 overlay 回原画面，其余画面一个像素都不动。
        /// </para>
        /// <para>
        /// 尺寸一律**偶数化**：yuv420p 是 2×2 色度采样，crop 的 w/h 给奇数会直接报错，
        /// x/y 给奇数会让色度错位（选区边缘发绿/发紫）。偶数化最多偏 1 像素。
        /// </para>
        /// </summary>
        public string BuildMosaicCommand(string targetPath)
        {
            int w = Math.Max(2, CropWidth & ~1);
            int h = Math.Max(2, CropHeight & ~1);
            int x = Math.Max(0, CropStartX & ~1);
            int y = Math.Max(0, CropStartY & ~1);
            // 偶数化后可能顶出画面：把起点收回来（宽高不动）
            if (VideoWidth > 0 && x + w > VideoWidth) x = Math.Max(0, VideoWidth - w);
            if (VideoHeight > 0 && y + h > VideoHeight) y = Math.Max(0, VideoHeight - h);

            // R89：编码跟着「输出编码」走（旧版这里写死 libx264）。
            // `-preset veryfast` 只对 x264 / x265 有意义 —— NVENC 用 p1~p7、SVT-AV1 用数字 0~13，
            // 塞 veryfast 会直接报参数错，所以只在 x264/x265 上给。
            bool x26x = Encoder.FfmpegName == "libx264" || Encoder.FfmpegName == "libx265";
            string preset = x26x ? "-preset veryfast " : "";

            // 🔴 R116：块大小随选区自适应。以前固定 16px，用户在 1080p/大选区上反馈「不浓」——
            //    16px 在预览缩放下只有几个屏幕像素，看着像轻微发虚。
            //    规则：选区短边切成约 6 块（下限 28px、上限 240px），块越大越糊。
            //    选区小于 28px 时 ceil 仍得 1 块（整块被平均 = 彻底糊掉），不会「没效果」。
            int minSide = Math.Min(w, h);
            int block = (int)Math.Round(minSide / 6.0);
            if (block < 28) block = 28;
            if (block > 240) block = 240;
            block &= ~1;
            if (block < 4) block = 4;

            string filter = "[0:v]split=2[bg][fg];"
                          + "[fg]crop=" + w + ":" + h + ":" + x + ":" + y + ","
                          + "scale=ceil(iw/" + block + "):ceil(ih/" + block + "):flags=area,"
                          + "scale=" + w + ":" + h + ":flags=neighbor[mz];"
                          + "[bg][mz]overlay=" + x + ":" + y;

            string strArg = "-i \"" + InputPath + "\" -filter_complex \"" + filter + "\" "
                          + VideoEncodeArgs(targetPath) + preset
                          // R91：马赛克以前完全不给质量参数 = 吃各编码器默认（x265 会是 CRF 28）。
                          + VideoQualityArgs(Crf.ToString(CultureInfo.InvariantCulture))
                          + "-c:a copy -movflags +faststart \"";
            strArg += targetPath + "\" ";
            return strArg;
        }

        /// <summary>旧名（R115 之前叫 delogo，实现已换成真正的像素化，见 <see cref="BuildMosaicCommand"/>)</summary>
        public string BuildDelogoCommand(string targetPath) { return BuildMosaicCommand(targetPath); }

        /// <summary>设置封面：抓帧 + 合成</summary>
        public void SetCover(string frameTimeText, string targetPath)
        {
            string pic = FfmConfig.PIC_PATH + "-1";
            Ffmpeg.CaptureFrameToFile(InputPath, frameTimeText, pic);

            string strArg = "-i \"" + InputPath + "\" -i " + FfmConfig.PIC_PATH + "-1.jpg " +
                            "-map 1 -map 0 -c copy -disposition:0 attached_pic \"" + targetPath + "\" ";

            var del = new LinkedList<string>();
            del.AddLast(FfmConfig.PIC_PATH + "-1.jpg");

            CurrentState = "设置封面-合成";
            ConvertVideo(strArg, null, del);
            FileHelper.DeleteFile(FfmConfig.PIC_PATH + "-1.jpg");
            DeleteSourceWithSetting(InputPath);
        }

        // ════════════════════════ 合并 ════════════════════════

        /// <summary>把文件列表写入 concat 清单并合并</summary>
        public void MergeVideo(IEnumerable<string> inputs, string outputPath)
        {
            // 包一层任务生命周期：上一次任务被中断后 cancelled 标志还在，
            // 不重置的话这次 Execute 会「静默不启动」（R99 加的取消标志不能变成哑弹）。
            bool owner = !JobRunning;
            if (owner) BeginJob();
            try { MergeVideoCore(inputs, outputPath); }
            finally { if (owner) EndJob(); }
        }

        private void MergeVideoCore(IEnumerable<string> inputs, string outputPath)
        {
            var sw = Stopwatch.StartNew();
            string listPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".txt");
            using (var w = new StreamWriter(listPath, false, new UTF8Encoding(false)))
            {
                foreach (string p in inputs)
                {
                    if (p != null && !p.Contains(".mp3"))
                        w.WriteLine("file '" + p.Replace("'", "'\\''") + "'");
                }
            }

            string strArg = "-f concat -safe 0 -i \"" + listPath + "\" -c copy \"" + outputPath + "\" ";
            Execute(strArg);
            ReportProgress(100, "100%", "");
            FileHelper.DeleteFile(listPath);

            sw.Stop();
            AppendLog((Ffmpeg.JobCancelled ? "合并已中断：" : "合并完成：")
                    + Path.GetFileName(outputPath) + "，总耗时 " + FormatElapsed(sw.Elapsed) + "\r\n", false);
        }

        public void MergeAudioVideo(IEnumerable<string> inputs, string audioPath, string outputPath, bool useVideoDuration)
        {
            string mp4tmp = FileHelper.CoverPath(outputPath, "_tmp", false, false, false);
            MergeVideo(inputs, mp4tmp);

            double dur = useVideoDuration
                ? Ffmpeg.GetDurationSeconds(mp4tmp)
                : Ffmpeg.GetDurationSeconds(audioPath);

            CurrentState = "合并音视频";
            string strArg = "-stream_loop -1 -i \"" + mp4tmp + "\" -i \"" + audioPath + "\" " +
                            "-map 0:v -map 1:a -c:v copy -c:a aac -t " +
                            dur.ToString("F9", CultureInfo.InvariantCulture) + " \"" + outputPath + "\"";

            var dto = new ExecuteProcessDto
            {
                strArgList = new LinkedList<string>(new[] { strArg }),
                outputConvertVideo = "OutputConvertVideo",
                state = CurrentState,
                path = null
            };
            RunFFmpegWithProgress(strArg, dto, false);

            FileHelper.DeleteFile(mp4tmp);
        }

        // ════════════════════════ 切片并合并 / 切片单独生成 ════════════════════════

        /// <summary>截点列表必须非空且成对出现</summary>
        private bool CheckSlicePoints(IList<string> points)
        {
            if (points != null && points.Count > 0 && points.Count % 2 == 0) return true;

            RaiseSafe(() => MessageBox.Show("截点不符规范", "警告", MessageBoxButton.OK, MessageBoxImage.Information));
            return false;
        }

        /// <summary>
        /// 剪辑单个片段并写盘。抽出来给「切片并合并」和「切片单独生成」共用，
        /// 保证两条路径的快速剪辑 / 智能剪辑行为完全一致。失败抛异常，由调用方统一处理。
        /// </summary>
        private void CutOneSegment(string inputFile, string startTimeStr, string endTimeStr,
                                  string outFile, Func<ProcessFileDto, string> cmdBuilder)
        {
            var dto = new ProcessFileDto
            {
                processFile = "\"" + inputFile + "\"",
                targetFile = "\"" + outFile + "\"",
                beginTime = startTimeStr,
                endTime = endTimeStr,
                vf = BuildFilterString(),
                crf = Crf.ToString(CultureInfo.InvariantCulture)
            };

            if (FastCut == FastCutMode.Smart && !IsImageFile(inputFile))
            {
                SmartCut(dto);
            }
            else
            {
                Execute(cmdBuilder(dto));
            }

            if (!File.Exists(outFile))
                throw new Exception("片段 " + startTimeStr + " - " + endTimeStr + " 剪辑失败");
        }

        /// <summary>
        /// 目标文件同目录下的分片路径：<c>名字_01.mp4</c>、<c>名字_02.mp4</c>……
        /// 目标名常以「_」结尾（如 <c>name_.mp4</c>），此时不再补下划线，避免出现双下划线。
        /// </summary>
        private static string BuildSlicePath(string outputFile, int index)
        {
            string dir = Path.GetDirectoryName(outputFile);
            string name = Path.GetFileNameWithoutExtension(outputFile);
            string ext = Path.GetExtension(outputFile);
            if (string.IsNullOrEmpty(ext)) ext = ".mp4";

            char last = name.Length > 0 ? name[name.Length - 1] : '\0';
            string sep = (last == '_' || last == '-' || last == ' ' || last == '.') ? "" : "_";

            string file = name + sep + index.ToString("00") + ext;
            return string.IsNullOrEmpty(dir) ? file : Path.Combine(dir, file);
        }

        /// <summary>按截点列表（起止成对）切片后合并为一个文件</summary>
        public void MergeSliceVideo(IList<string> points, string inputFile, string outputFile,
                                    Func<ProcessFileDto, string> cmdBuilder)
        {
            bool owner = !JobRunning;
            if (owner) BeginJob();
            try { MergeSliceVideoCore(points, inputFile, outputFile, cmdBuilder); }
            finally { if (owner) EndJob(); }
        }

        private void MergeSliceVideoCore(IList<string> points, string inputFile, string outputFile,
                                         Func<ProcessFileDto, string> cmdBuilder)
        {
            if (!CheckSlicePoints(points)) return;

            var sw = Stopwatch.StartNew();
            var tempFiles = new List<string>();

            try
            {
                for (int i = 1; i <= points.Count; i += 2)
                {
                    if (Ffmpeg.JobCancelled) break;
                    string tempFile = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".mp4");
                    CutOneSegment(inputFile, points[i - 1], points[i], tempFile, cmdBuilder);
                    tempFiles.Add(tempFile);
                }

                if (Ffmpeg.JobCancelled)
                {
                    sw.Stop();
                    AppendLog("切片已中断（已用 " + FormatElapsed(sw.Elapsed) + "，源文件保留）\r\n", false);
                    ReportProgress(0, "0%", "已中断");
                    return;
                }

                FileHelper.DeleteFile(outputFile);
                ConcatSegments(tempFiles, outputFile);
            }
            catch (Exception ex)
            {
                if (Ffmpeg.JobCancelled)
                {
                    sw.Stop();
                    AppendLog("切片已中断（已用 " + FormatElapsed(sw.Elapsed) + "，源文件保留）\r\n", false);
                    ReportProgress(0, "0%", "已中断");
                    return;
                }
                string msg = ex.Message;
                RaiseSafe(() => MessageBox.Show("剪辑失败：" + msg, "错误", MessageBoxButton.OK, MessageBoxImage.Error));
                AppendLog("剪辑失败：" + msg);
            }
            finally
            {
                foreach (string f in tempFiles) FileHelper.DeleteFile(f);
            }

            sw.Stop();
            ReportStatus("耗时：" + sw.ElapsedMilliseconds + " ms");
            AppendLog("切片并合并完成：" + (points.Count / 2) + " 段，总耗时 " + FormatElapsed(sw.Elapsed) + "\r\n", false);
            ReportProgress(100, "100%", "");
        }

        /// <summary>
        /// 按截点列表（起止成对）逐段单独生成，**不做合并**。
        /// 每段写到目标文件所在目录，命名 <c>名字_01.mp4</c>、<c>名字_02.mp4</c>……（按截点顺序）。
        /// 返回实际生成的片段路径列表（失败时返回已成功的那部分）。
        /// </summary>
        public IList<string> SplitSliceVideo(IList<string> points, string inputFile, string outputFile,
                                             Func<ProcessFileDto, string> cmdBuilder)
        {
            bool owner = !JobRunning;
            if (owner) BeginJob();
            try { return SplitSliceVideoCore(points, inputFile, outputFile, cmdBuilder); }
            finally { if (owner) EndJob(); }
        }

        private IList<string> SplitSliceVideoCore(IList<string> points, string inputFile, string outputFile,
                                                  Func<ProcessFileDto, string> cmdBuilder)
        {
            var produced = new List<string>();
            if (!CheckSlicePoints(points)) return produced;

            var sw = Stopwatch.StartNew();
            int total = points.Count / 2;
            string folder = Path.GetDirectoryName(outputFile);

            try
            {
                for (int i = 1, idx = 1; i <= points.Count; i += 2, idx++)
                {
                    if (Ffmpeg.JobCancelled) break;
                    string sliceFile = BuildSlicePath(outputFile, idx);

                    FileHelper.DeleteFile(sliceFile);
                    CutOneSegment(inputFile, points[i - 1], points[i], sliceFile, cmdBuilder);
                    produced.Add(sliceFile);

                    AppendLog(string.Format(CultureInfo.InvariantCulture,
                        "切片 {0}/{1}：{2} - {3} → {4}", idx, total, points[i - 1], points[i], Path.GetFileName(sliceFile)));

                    int pct = (int)(idx * 100.0 / total);
                    ReportProgress(pct, pct + "%", Path.GetFileName(sliceFile));
                }
            }
            catch (Exception ex)
            {
                if (!Ffmpeg.JobCancelled)
                {
                    string msg = ex.Message;
                    RaiseSafe(() => MessageBox.Show("切片失败：" + msg, "错误", MessageBoxButton.OK, MessageBoxImage.Error));
                    AppendLog("切片失败：" + msg);
                }
            }

            sw.Stop();
            string where = string.IsNullOrEmpty(folder) ? "" : " → " + folder;
            if (Ffmpeg.JobCancelled)
            {
                AppendLog("切片已中断：已生成 " + produced.Count + "/" + total + " 个片段，已用 "
                        + FormatElapsed(sw.Elapsed) + "\r\n", false);
                ReportProgress(0, "0%", "已中断");
                return produced;
            }
            ReportStatus("已生成 " + produced.Count + "/" + total + " 个片段" + where + "，耗时：" + sw.ElapsedMilliseconds + " ms");
            AppendLog("切片完成：已生成 " + produced.Count + "/" + total + " 个片段，总耗时 "
                    + FormatElapsed(sw.Elapsed) + "\r\n", false);
            ReportProgress(100, "100%", "");
            return produced;
        }

        /// <summary>根据勾选项构建缩放 / 填充滤镜（切片合并专用）</summary>
        public string BuildFilterString()
        {
            if (UniformResolution && !string.IsNullOrEmpty(_resolutionText))
            {
                string resolution = _resolutionText.Replace(",", ":");
                return "scale=" + resolution + ":force_original_aspect_ratio=decrease,pad=" + resolution +
                       ":(ow-iw)/2:(oh-ih)/2,setsar=1";
            }
            return null;
        }

        private string _resolutionText = "";

        public void SetResolutionText(string text) { _resolutionText = text ?? ""; }

        /// <summary>拼接切片合并（旧版：单条 filter_complex 命令）</summary>
        public string BuildSliceMergeOldCommand(IList<string> points, string inputFile, string outputFile)
        {
            string strArg = "-i \"" + inputFile + "\" -filter_complex \"";
            string strArg2 = "";

            for (int i = 1; i <= points.Count; i += 2)
            {
                string a = FileHelper.ParseTimeToSeconds(points[i - 1]).ToString("F9", CultureInfo.InvariantCulture);
                string b = FileHelper.ParseTimeToSeconds(points[i]).ToString("F9", CultureInfo.InvariantCulture);

                strArg += "[0:v]trim=start=" + a + ":end=" + b + ",setpts=PTS-STARTPTS";

                if (UniformResolution)
                    strArg += ",scale=" + _resolutionText.Replace(",", ":") +
                              ":force_original_aspect_ratio=decrease,pad=" + _resolutionText.Replace(",", ":") +
                              ":(ow-iw)/2:(oh-ih)/2,setsar=1";

                strArg += "[v" + (i / 2 + 1) + "];" +
                          "[0:a]atrim=start=" + a + ":end=" + b + ",asetpts=PTS-STARTPTS[a" + (i / 2 + 1) + "];";
                strArg2 += "[v" + (i / 2 + 1) + "][a" + (i / 2 + 1) + "]";
            }

            strArg += strArg2 + "concat=n=" + (points.Count / 2) + ":v=1:a=1[outv][outa]\"";
            strArg += " -map \"[outv]\" -map \"[outa]\" ";
            strArg += VideoEncodeArgs(outputFile);
            strArg += "\"" + outputFile + "\"";
            return strArg;
        }
    }
}
